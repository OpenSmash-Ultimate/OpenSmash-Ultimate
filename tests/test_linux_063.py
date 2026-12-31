"""0.6.3 on Linux, from the first players' reports: the build's memory budget, its commit, one quiet exit."""
from pathlib import Path
import os
import sys
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path[:0] = [str(ROOT / "tools"), str(ROOT / "tests")]
import build_game as B  # noqa: E402
from own_toolchain import toolchain_of  # noqa: E402


class BuildTests(unittest.TestCase):
    def commands(self, **kw):
        ran = []
        tc = mock.Mock(VKD3D_BUILD="/nowhere", ISA="x")
        with mock.patch.object(B, "run", lambda cmd, _why: ran.append(cmd)), mock.patch.object(B, "linux_toolchain", return_value=tc), \
                toolchain_of("linux"):   # (tools/linux on sys.path, as linux_toolchain leaves it)
            B.build_linux_program(8, **kw)
        return [cmd[cmd.index("--jobs") + 1] for cmd in ran if "--jobs" in cmd]

    def test_the_writers_and_the_compilers_have_their_own_number(self):
        self.assertEqual(self.commands(gen_jobs=4), ["4", "8"])
        self.assertEqual(self.commands(), ["8", "8"])

    def test_a_steam_deck_uses_every_thread(self):
        self.assertEqual(B.jobs_for_pc(14.5, 8, True), (8, 4))
        self.assertEqual(B.jobs_for_pc(14.5, 8, False), (4, 4))

    def test_linux_compiles_within_the_memory_budget(self):
        try:
            with toolchain_of("linux"), mock.patch.object(sys, "argv", ["build_linux.py"]):
                import build_linux
        except SystemExit as e:
            self.skipTest(str(e))
        with mock.patch.dict(os.environ, {"SSBU_COMPILE_MEMORY_MB": "5000"}):
            self.assertEqual(build_linux.new_ladder().memory, 5000)
        with mock.patch.dict(os.environ, {"SSBU_COMPILE_MEMORY_MB": "0"}):
            self.assertIsNone(build_linux.new_ladder().memory)


if __name__ == "__main__":
    unittest.main()
