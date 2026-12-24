"""tools/shader_aot.py drop_pack: the programs' pack goes once a preparation made everything, and only then."""
import argparse
import os
import sys
import tempfile
import threading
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

    def drop(self, linux=False, wait=0.3, **env):
        with mock.patch.dict(os.environ), mock.patch.object(S, "HOST_LINUX", linux):
            for n in ("SSBU_SHADER_PACK_KEEP", "SSBU_SHADER_SHARE", "OPENSMASH_SAVE_DISK_DEFAULT"):
                os.environ.pop(n, None)
            os.environ.update(env)
            return S.drop_pack(self.tree, self.pack, self.said.append, wait)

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
        self.said.clear()
        with open(self.pack, "rb"):
            self.assertEqual(self.drop(wait=0), 0)
        self.assertEqual(self.said, [])   # (the run's end tries again, and says it then)

    @unittest.skipUnless(sys.platform == "win32", "Windows refuses to remove an open file")
    def test_a_file_open_for_a_moment_is_waited_for(self):
        f = open(self.pack, "rb")
        threading.Timer(0.6, f.close).start()
        self.assertGreater(self.drop(wait=5.0), 0)
        self.assertEqual(self.left(), [])

    def left_by_an_older_version(self, complete=True):
        cache = os.path.join(self.tree, "dump", "shadercache")
        os.makedirs(cache, exist_ok=True)
        if complete:
            Path(cache, "complete.txt").write_text("version 10\nspirv g1003.1\n")
        with mock.patch.dict(os.environ), mock.patch.object(S, "HOST_LINUX", False):
            for n in ("SSBU_SHADER_PACK_KEEP", "SSBU_SHADER_SHARE"):
                os.environ.pop(n, None)
            S.forget_stale_marker(self.tree, "g1003.1", log=self.said.append)
        return self.left()

    def test_after_an_update_a_complete_install_gives_it_back(self):
        self.assertEqual(self.left_by_an_older_version(complete=False), list(NAMES))
        lock = S.PrepareLock(os.path.join(self.tree, "dump", "shadercache"))
        self.assertTrue(lock.acquire())   # (a preparation at work: nothing is taken from it)
        self.assertEqual(self.left_by_an_older_version(), list(NAMES))
        lock.release()
        self.assertEqual(self.left_by_an_older_version(), [])
        self.assertEqual(os.listdir(os.path.join(self.tree, "dump", "shadercache")), ["complete.txt"])


class Prepare(unittest.TestCase):
    """prepare() with everything around it made up: when it calls drop_pack."""
    def run_it(self, ok, linux=False, complete=False, **args):
        a = argparse.Namespace(dry=False, early=False, menus=False, parts=False, priority="low", jobs=1, no_warm=True, rewarm=False)
        vars(a).update(args)
        with tempfile.TemporaryDirectory() as d:
            for n in ("dump/modules", "dump/shadercache"):
                os.makedirs(os.path.join(d, n))
            Path(d, "dump/modules/romfs.cfg").write_text("x")
            marker = Path(d, "dump/shadercache/complete.txt")
            if complete:
                marker.write_text("x")
            calls = []
            says = {"find_programs": ([(0, b"code", {1})], 0), "store_pack": None, "build_tool": None, "spirv_names": "g1.0", "discover": ([], 0),
                    "forget_vulkan_ready": None, "run_queue": ok, "vulkan_part_only": complete, "marker_text": "done", "cache_version": "1",
                    "dxbc_version": "1", "write_vulkan_ready": None, "d3d11_first_warm": "", "store_shaders": None, "game_running": False}
            made_up = {n: mock.Mock(return_value=v) for n, v in says.items()}
            made_up["drop_pack"] = lambda _tree, pack, _log, wait=5.0: calls.append((os.path.exists(pack), marker.exists(), wait > 0))
            with mock.patch.multiple(S, HOST_LINUX=linux, LINUX=False, SPIRV=None, PREP=None, **made_up), \
                    mock.patch.object(S.A, "Arc"), mock.patch("builtins.print"):
                S.prepare(a, d, os.path.join(d, "dump", "shadercache"), time.time())
            return calls

    def test_after_a_whole_one_only(self):
        both = [(True, True, False), (True, True, True)]   # (complete.txt is written first; at once, and at the run's end)
        self.assertEqual(self.run_it(True), both)
        self.assertEqual(self.run_it(True, linux=True), both)
        self.assertEqual(self.run_it(False), [])                       # (a worker died)
        self.assertEqual(self.run_it(None), [])                        # (a game's own: the Vulkan part alone)
        self.assertEqual(self.run_it(None, complete=True), both[1:])   # (the same, the launcher's preparation done before)
        self.assertEqual(self.run_it(None, early=True), [])
        self.assertEqual(self.run_it(None, linux=True, menus=True), [])
        self.assertEqual(self.run_it(True, dry=True), [])


if __name__ == "__main__":
    unittest.main()
