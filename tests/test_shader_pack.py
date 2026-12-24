"""tools/shader_aot.py drop_pack: the programs' pack goes once a preparation made everything, and only then."""
import argparse
import os
import sys
import tempfile
import time
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent.parent / "tools"))
import shader_aot as S  # noqa: E402

NAMES = ("programs.pack", "programs_compute.pack", "programs.json")


class DropPack(unittest.TestCase):
    def setUp(self):
        d = tempfile.TemporaryDirectory()
        self.addCleanup(d.cleanup)
        self.tree, self.work, self.said = d.name, os.path.join(d.name, "dump", "aot"), []
        os.makedirs(self.work)
        self.pack = os.path.join(self.work, NAMES[0])
        for n in (*NAMES, "compile_times.txt", "list.json"):
            Path(self.work, n).write_bytes(b"x" * 9000)

    def left(self):
        return [n for n in NAMES if os.path.exists(os.path.join(self.work, n))]

    def drop(self, linux=False, **env):
        with mock.patch.dict(os.environ), mock.patch.object(S, "HOST_LINUX", linux):
            for n in ("SSBU_SHADER_PACK_KEEP", "SSBU_SHADER_SHARE", "OPENSMASH_SAVE_DISK_DEFAULT"):
                os.environ.pop(n, None)
            os.environ.update(env)
            return S.drop_pack(self.tree, self.pack, self.said.append)

    def save_disk(self, word):
        os.makedirs(os.path.join(self.tree, "config"), exist_ok=True)
        Path(self.tree, "config", "save_disk.txt").write_text(word)

    def test_goes_with_its_note_and_nothing_else(self):
        self.assertGreater(self.drop(), 0)
        self.assertEqual(self.left(), [])
        self.assertEqual(sorted(os.listdir(self.work)), ["compile_times.txt", "list.json"])
        self.assertEqual(len(self.said), 1)
        self.assertEqual(self.drop(), 0)   # (nothing there: nothing said)
        self.assertEqual(len(self.said), 1)

    def test_kept_by_hand_and_where_runs_are_not_shared(self):
        self.assertEqual(self.drop(SSBU_SHADER_PACK_KEEP="1"), 0)
        self.assertEqual(self.drop(SSBU_SHADER_SHARE="0"), 0)
        self.assertEqual(self.left(), list(NAMES))

    def test_linux_only_with_save_disk_space(self):
        self.save_disk("off\n")
        self.assertEqual(self.drop(linux=True), 0)
        self.assertEqual(self.left(), list(NAMES))
        self.save_disk("on\n")
        self.assertGreater(self.drop(linux=True), 0)
        self.assertEqual(self.left(), [])

    def test_windows_whatever_the_setting(self):
        self.save_disk("off\n")
        self.assertGreater(self.drop(), 0)

    @unittest.skipUnless(sys.platform == "win32", "Windows refuses to remove an open file")
    def test_a_file_in_use_stays_and_fails_nothing(self):
        with open(self.pack, "rb"):
            self.drop()
        self.assertIn(NAMES[0], self.left())
        self.assertNotIn(NAMES[2], self.left())   # (never the note alone)
        self.assertIn("stays", self.said[-1])


class Prepare(unittest.TestCase):
    """prepare() with everything around it made up: when it calls drop_pack."""
    def run_it(self, ok, linux=False, **args):
        a = argparse.Namespace(dry=False, early=False, menus=False, parts=False, priority="low", jobs=1, no_warm=True, rewarm=False)
        vars(a).update(args)
        with tempfile.TemporaryDirectory() as d:
            for n in ("dump/modules", "dump/shadercache"):
                os.makedirs(os.path.join(d, n))
            Path(d, "dump/modules/romfs.cfg").write_text("x")
            calls = []
            says = {"find_programs": ([(0, b"code", {1})], 0), "store_pack": None, "build_tool": None, "spirv_names": "g1.0", "discover": ([], 0),
                    "forget_vulkan_ready": None, "run_queue": ok, "vulkan_part_only": False, "marker_text": "done", "cache_version": "1",
                    "dxbc_version": "1", "write_vulkan_ready": None, "d3d11_first_warm": "", "store_shaders": None, "game_running": False}
            made_up = {n: mock.Mock(return_value=v) for n, v in says.items()}
            made_up["drop_pack"] = lambda _tree, pack, _log: calls.append(os.path.exists(pack))
            with mock.patch.multiple(S, HOST_LINUX=linux, LINUX=False, SPIRV=None, PREP=None, **made_up), \
                    mock.patch.object(S.A, "Arc"), mock.patch("builtins.print"):
                S.prepare(a, d, os.path.join(d, "dump", "shadercache"), time.time())
            return calls

    def test_after_a_whole_one_only(self):
        self.assertEqual(self.run_it(True), [True])
        self.assertEqual(self.run_it(True, linux=True), [True])
        self.assertEqual(self.run_it(False), [])                       # (a worker died)
        self.assertEqual(self.run_it(None), [])                        # (a game's own: the Vulkan part alone)
        self.assertEqual(self.run_it(None, early=True), [])
        self.assertEqual(self.run_it(None, linux=True, menus=True), [])
        self.assertEqual(self.run_it(True, dry=True), [])


if __name__ == "__main__":
    unittest.main()
