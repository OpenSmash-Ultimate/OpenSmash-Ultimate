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

    def test_menus_end_with_their_pipelines(self):
        """Linux, --menus: the known shaders, the menus' pipelines, and no more: the player plays, a later run makes the rest."""
        keys, made = [S.Key("vs", "00", None, 9), S.Key("ps", "01", "02", 7)], []
        with mock.patch.object(S, "SPIRV", "g1.0"), mock.patch.object(S, "LINUX", False), mock.patch.object(S, "drawn_keys", lambda c: []), \
                mock.patch.object(S, "known_first", lambda c, k: (k[:1], k[1:])), \
                mock.patch.object(S, "start_compute", lambda *a: lambda: None), \
                mock.patch.object(S, "run_spirv_pass", lambda e, p, c, k, j, rest=False: made.append((k, rest)) or True), \
                mock.patch.object(S, "write_vulkan_ready", lambda *a: None), \
                mock.patch.object(S, "pipeline_warm", lambda c, first=False, menus=False: made.append((first, menus)) or True):
            self.assertIsNone(S.run_queue("exe", "pack", "cache", 4, False, (keys, 0), menus=True))
        self.assertEqual(made, [(keys[:1], False), (True, True)])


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


@unittest.skipUnless(sys.platform.startswith("linux"), "Linux's own build")
class StartLinux(unittest.TestCase):
    def test_beside_the_compile_of_a_first_install(self):
        """tools/linux/build_linux.py early_shaders: when asked, once, not over a game that is there, never with little memory."""
        import ast
        import subprocess
        text = (ROOT / "tools" / "linux" / "build_linux.py").read_text(encoding="utf-8")
        tree = ast.parse(text)
        code = next(ast.get_source_segment(text, n) for n in tree.body if getattr(n, "name", "") == "early_shaders")
        with tempfile.TemporaryDirectory() as d, mock.patch("subprocess.Popen") as popen, mock.patch.dict(os.environ):
            room = {"os": os, "sys": sys, "subprocess": subprocess, "OUT": d, "PORT": d}
            exec(code, room)   # (the module itself looks for the build's compiler at its import)
            os.environ.pop("SSBU_SHADERS_EARLY", None)
            room["early_shaders"]()
            self.assertFalse(popen.called)
            memory = "MemTotal: %d kB\nMemFree: 1 kB\nMemAvailable: %d kB\n"
            for total, free, there, starts in ((16000000, 4 << 20, False, 0), (16000000, 8 << 20, True, 0), ((12 << 20) - 1, 8 << 20, False, 0),
                                               (8 << 20, 7 << 20, False, 0), (12 << 20, 8 << 20, False, 1), (16000000, 5 << 20, False, 2)):
                os.environ["SSBU_SHADERS_EARLY"] = "1"
                if there:
                    Path(d, "ssbu").write_bytes(b"")
                else:
                    Path(d, "ssbu").unlink(missing_ok=True)
                real = open
                room["open"] = lambda p, *a, **k: __import__("io").StringIO(memory % (total, free)) if p == "/proc/meminfo" else real(p, *a, **k)
                room["early_shaders"]()
                room["early_shaders"]()   # (asked once)
                self.assertEqual(popen.call_count, starts)
            self.assertIn("--early", popen.call_args.args[0])


if __name__ == "__main__":
    unittest.main()
