"""tools/shader_aot.py --early and its kept list, started by tools/recomp.py at the link of a first install."""
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import modcache  # noqa: E402
import recomp  # noqa: E402
import shader_aot as S  # noqa: E402


class KeptList(unittest.TestCase):
    def test_taken_once_and_only_for_the_same_game(self):
        with tempfile.TemporaryDirectory() as d:
            for name in ("dump/modules/romfs.cfg", "dump/modules/main.reloc.bin", "dump/aot/programs.pack", "build/shaderaot.exe"):
                os.makedirs(os.path.join(d, os.path.dirname(name)), exist_ok=True)
                Path(d, name).write_bytes(name.encode())
            pack, exe = os.path.join(d, "dump/aot/programs.pack"), os.path.join(d, "build/shaderaot.exe")
            keys = [S.Key("vs", "00", None, 9), S.Key("ps", "01", "02", 7)]
            self.assertIsNone(S.kept_list(d, pack, exe))
            S.keep_list(d, pack, exe, keys, 3, 2)
            self.assertEqual(S.kept_list(d, pack, exe), (keys, 3, 2))
            self.assertIsNone(S.kept_list(d, pack, exe))   # (once)
            S.keep_list(d, pack, exe, keys, 3, 2)
            Path(d, "dump/modules/romfs.cfg").write_bytes(b"another game")
            self.assertIsNone(S.kept_list(d, pack, exe))


class Queue(unittest.TestCase):
    def test_early_makes_the_known_ones_and_no_pipelines(self):
        keys = [S.Key("vs", "00", None, 9), S.Key("ps", "01", "02", 7)]
        passes = []
        with mock.patch.object(S, "SPIRV", "g1.0"), mock.patch.object(S, "LINUX", False), mock.patch.object(S, "drawn_keys", lambda c: []), \
                mock.patch.object(S, "discover", side_effect=AssertionError("listed again")), \
                mock.patch.object(S, "known_first", lambda c, k: (k[:1], k[1:])), \
                mock.patch.object(S, "run_spirv_pass", lambda e, p, c, k, j, rest=False: passes.append((k, rest)) or True), \
                mock.patch.object(S, "write_vulkan_ready", lambda *a: None), \
                mock.patch.object(S, "pipeline_warm", side_effect=AssertionError("pipelines")):
            self.assertIsNone(S.run_queue("exe", "pack", "cache", 4, False, (keys, 0), True))
            with mock.patch.object(S, "SPIRV", None):
                self.assertIsNone(S.run_queue("exe", "pack", "cache", 4, False, (keys, 0), True))
        self.assertEqual(passes, [(keys[:1], False)])


class Start(unittest.TestCase):
    def test_only_when_asked_and_once(self):
        with tempfile.TemporaryDirectory() as d, mock.patch.object(recomp, "ROOT", d), mock.patch.object(sys, "platform", "win32"), \
                mock.patch("subprocess.Popen") as popen:
            os.makedirs(os.path.join(d, "build"))
            with mock.patch.dict(os.environ):
                os.environ.pop("SSBU_SHADERS_EARLY", None)
                recomp.early_shaders()
                self.assertFalse(popen.called)
                os.environ["SSBU_SHADERS_EARLY"] = "1"
                recomp.early_shaders()
                recomp.early_shaders()
        self.assertEqual(popen.call_count, 1)
        self.assertIn("--early", popen.call_args[0][0])

    def test_it_does_not_change_the_generated_c(self):
        self.assertIn("early_shaders", modcache.DRIVER_ONLY["recomp.py"])


if __name__ == "__main__":
    unittest.main()
