"""tools/shader_aot.py drop_pack: the programs' pack goes once a preparation made everything, and only then."""
import argparse
import os
import re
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
        with mock.patch.dict(os.environ), mock.patch.multiple(S, HOST_LINUX=False, game_running=lambda _cache: False):
            for n in ("SSBU_SHADER_PACK_KEEP", "SSBU_SHADER_SHARE", "SSBU_SHADER_DROP_UNUSED", "OPENSMASH_SAVE_DISK_DEFAULT"):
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


class OldVersions(unittest.TestCase):
    TAIL = "_%s_00000000000000%02x_00000001_0000000000000000"

    def setUp(self):
        d = tempfile.TemporaryDirectory()
        self.addCleanup(d.cleanup)
        self.cache = d.name
        v, d = S.cache_version() * 100 + int(S.SPV_VERSION.search(Path(
            S.ROOT, "runtime", "gpu_shader_cache.h").read_text(encoding="utf-8")).group(1)), S.dxbc_version()
        t, m = self.TAIL, int(S.cache_version()) * 100 + int(S.MSL_VERSION.search(Path(
            S.ROOT, "runtime", "gpu_shader_cache.h").read_text(encoding="utf-8")).group(1))
        self.keep = [f"g{v + n}.01100600{t % ('vs', 1)}.spv" for n in (0, 20, 50, 70)] + [
            f"g{v}.01110000{t % ('ps', 2)}.spv",   # (another glslang's: not told apart by age)
            f"g{v + 1}.01100600{t % ('cs', 3)}.spv", f"v{d}{t % ('ps', 4)}.dxbc", f"v{d + 1}{t % ('ps', 4)}.dxbc",   # (newer: the player went back a version)
            f"m{m}{t % ('vs', 1)}.metal", f"m{m + 1}{t % ('ps', 2)}.metal", f"ahead_m{m}.pack", f"ahead_m{m - 1}.pack", "metal_made.bin",
            "metal_pipelines.warm", "complete.txt", "vulkan_1002_73bf.pipelines", "g999.spv", "warm_picks.txt", "vulkan_1002_73bf.warm"]
        self.old = [f"g{v - 1 + n}.01100600{t % ('vs', 5)}.spv" for n in (0, 20, 50, 70)] + [
            f"g{v - 100}.01100600{t % ('ps', 6)}.spv", f"v{d - 1}{t % ('vs', 7)}.dxbc",
            f"m{m - 1}{t % ('vs', 8)}.metal", f"m{m - 100}{t % ('cs', 9)}.metal"]
        for n in self.keep + self.old:
            Path(self.cache, n).write_bytes(b"x" * 100)

    def test_only_what_an_older_version_made(self):
        said = []
        self.assertEqual(S.drop_old_versions(self.cache, said.append), (len(self.old), 100 * len(self.old)))
        self.assertEqual(sorted(os.listdir(self.cache)), sorted(self.keep))
        self.assertEqual(S.drop_old_versions(self.cache, said.append), (0, 0))
        self.assertEqual(len(said), 1)

    def test_an_unreadable_header_makes_nothing_old(self):
        with mock.patch.object(S, "SPV_VERSION", S.re.compile("not there")):
            self.assertEqual(S.drop_old_versions(self.cache), (0, 0))

    def test_a_revision_as_high_as_a_step(self):
        header = (Path(S.ROOT) / "runtime" / "gpu_shader_cache.h").read_text(encoding="utf-8")
        for revision in (20, 50):
            with tempfile.TemporaryDirectory() as d:
                Path(d, "runtime").mkdir()
                Path(d, "runtime", "gpu_shader_cache.h").write_text(re.sub(r"(SHADER_CACHE_VERSION \* 100 \+ )\d+", rf"\g<1>{revision}", header), encoding="utf-8")
                major, cache = S.cache_version(), Path(d, "cache")
                cache.mkdir()
                name = "g{}.01100600_vs_0123456789abcdef_00000001_0000000000000000.spv"
                now = [name.format(int(major) * 100 + revision + step) for step in (0, 20, 50, 70)]
                for n in [*now, name.format(int(major) * 100 + 3)]:
                    (cache / n).write_bytes(b"x")
                with mock.patch.object(S, "ROOT", d):
                    self.assertEqual(S.drop_old_versions(str(cache), lambda _m: None)[0], 1)
                self.assertEqual(sorted(os.listdir(cache)), sorted(now))

    def test_stops_for_a_game_and_after_its_time(self):
        for k in range(600):
            Path(self.cache, f"g1.01100600_vs_{k:016x}_00000001_0000000000000000.spv").write_bytes(b"")
        self.assertEqual(S.drop_old_versions(self.cache, lambda _m: None, seconds=-1)[0], 255)
        self.assertEqual(S.drop_old_versions(self.cache, lambda _m: None, busy=lambda: True)[0], 255)

    @unittest.skipUnless(sys.platform == "win32", "Windows stores files compressed")
    def test_the_end_of_a_preparation_has_two_minutes(self):
        """A mechanical disk: the removing and the storing stop in time, long before the launcher takes the run for a stuck one, and
        the storing is left to the launcher."""
        import compact
        now, said = [1000.0], []
        for k in range(600):
            Path(self.cache, f"g1.01100600_vs_{k:016x}_00000001_0000000000000000.spv").write_bytes(b"")
        with tempfile.TemporaryDirectory() as tree:
            Path(tree, "build").mkdir()

            def run(removed_in, stored_in):   # (seconds each file takes to remove; the storing's)
                remove = os.remove

                def slow(p):
                    now[0] += removed_in
                    remove(p)

                def store(_tree, only, log, busy):
                    now[0] += stored_in
                    try:
                        busy()
                    except InterruptedError as e:
                        log(f"nothing: {e}")
                with mock.patch.object(S.time, "time", lambda: now[0]), mock.patch.object(S.os, "remove", slow), mock.patch.object(S, "drop_unused_on", return_value=True), \
                        mock.patch.object(compact, "run_from_env", store), mock.patch.object(compact, "chosen", return_value={"shaders"}), \
                        mock.patch.object(S, "stored_as", return_value=""):   # (the files are stored after them all; as they are made: below)
                    began = now[0]
                    self.assertTrue(S.store_shaders(tree, self.cache, said.append, lambda: False))
                return now[0] - began, os.path.exists(os.path.join(tree, compact.LATER))
            self.assertEqual(run(0.5, 1), (128.5, True))   # (255 files gone, the rest at the next time)
            self.assertIn("nothing: 120 seconds are over", said)
            os.remove(os.path.join(tree, compact.LATER))
            took, later = run(0.01, 5)
            self.assertEqual((round(took), later), (9, False))
            self.assertEqual(sorted(os.listdir(self.cache)), sorted(self.keep))

    def test_files_stored_as_they_are_made_have_two_minutes_too(self):
        """Only what was not stored as it was made is looked at, and it is noted as seen to only when all of it was: what the two
        minutes cut short is looked at again the next time."""
        import compact
        from shaders import stored
        now, said, given = [1000.0], [], []
        Path(self.cache, "v1_ps_0000000000000001_00000000_0000000000000000.dxbc").write_bytes(b"x")
        with tempfile.TemporaryDirectory() as tree:
            Path(tree, "build").mkdir()
            pack = Path(tree, "dump", "aot", "programs.pack")
            pack.parent.mkdir(parents=True)
            pack.write_bytes(b"x")

            def run(takes, game=lambda: False):
                def compress(files, how, busy):
                    given.append([os.path.basename(f) for f in files])
                    now[0] += takes
                    busy()
                with mock.patch.object(S.time, "time", lambda: now[0]), mock.patch.object(S, "drop_unused_on", return_value=False), \
                        mock.patch.object(S, "stored_as", return_value="xpress16k"), mock.patch.object(compact, "compress", compress), mock.patch.object(S.sys, "platform", "win32"):
                    worked = S.store_shaders(tree, self.cache, said.append, game)
                return worked, os.path.exists(os.path.join(tree, compact.LATER)), os.path.exists(os.path.join(self.cache, stored.NOTE))
            self.assertEqual(run(500), (True, True, False))
            self.assertIn("programs.pack", given[-1])
            self.assertIn("v1_ps_0000000000000001_00000000_0000000000000000.dxbc", given[-1])
            os.remove(os.path.join(tree, compact.LATER))

            def started():
                raise InterruptedError("a game started")
            self.assertEqual(run(1, started), (False, False, False))
            self.assertEqual(run(1), (True, False, True))

    def test_the_names_are_the_games(self):
        # (runtime/gpu_shader_cache.h's formats: what this takes for a shader file)
        header = (Path(S.ROOT) / "runtime" / "gpu_shader_cache.h").read_text(encoding="utf-8")
        self.assertIn('"%s/v%u_%s_%016llx_%08x_%016llx.dxbc"', header)
        self.assertIn('"%s/g%u.%08x_%s_%016llx_%08x_%016llx.spv"', header)
        self.assertIn('"%s/m%u_%s_%016llx_%08x_%016llx.metal"', header)

    def test_on_and_off_with_the_others(self):
        text = (Path(S.ROOT) / "tools" / "shader_aot.py").read_text(encoding="utf-8")
        self.assertEqual(text.count("drop_old_versions(cache"), 5)   # (itself, and four callers that ask drop_unused_on)


class SlowDrive(unittest.TestCase):
    """exFAT and FAT32: an older version's files go before the new ones are made; elsewhere at the end, as before."""
    def run_it(self, volume, saving=True, game=False, **args):
        a = argparse.Namespace(dry=False, early=False, menus=False, parts=False, priority="low", jobs=1, no_warm=True, rewarm=False)
        vars(a).update(args)
        with tempfile.TemporaryDirectory() as d:
            cache = os.path.join(d, "dump", "shadercache")
            for n in ("dump/modules", "dump/shadercache"):
                os.makedirs(os.path.join(d, n))
            Path(d, "dump/modules/romfs.cfg").write_text("x")
            old, new = "g1.01100600_vs_0000000000000005_00000001_0000000000000000.spv", "complete.txt.keep"
            for n in (old, new):
                Path(cache, n).write_bytes(b"x")
            seen = []
            says = {"find_programs": ([(0, b"code", {1})], 0), "store_pack": None, "build_tool": None, "spirv_names": "g1.0", "discover": ([], 0),
                    "keep_list": None, "forget_vulkan_ready": None, "vulkan_part_only": False, "marker_text": "done", "write_vulkan_ready": None,
                    "d3d11_first_warm": "", "store_shaders": None, "drop_pack": None, "game_running": game, "drop_unused_on": saving}
            made_up = {n: mock.Mock(return_value=v) for n, v in says.items()}
            made_up["run_queue"] = lambda *_a, **_k: seen.append(sorted(os.listdir(cache))) or True
            with mock.patch.multiple(S, HOST_LINUX=False, LINUX=False, SPIRV=None, PREP=None, **made_up), mock.patch.object(S.A, "Arc"), \
                    mock.patch.object(S.sys, "platform", "win32"), mock.patch("disk_room.volume", return_value=volume), mock.patch("builtins.print") as said:
                S.prepare(a, d, cache, time.time())
            return seen == [[new]], any("5 times longer" in str(c.args[0]) for c in said.call_args_list if c.args)

    def test_only_there_and_only_with_the_switch(self):
        exfat, ntfs = ("exFAT", 0x20006), ("NTFS", 0x3E72EFF)
        self.assertEqual(self.run_it(exfat), (True, True))
        self.assertEqual(self.run_it(("FAT32", 6)), (True, True))
        self.assertEqual(self.run_it(ntfs), (False, False))
        self.assertEqual(self.run_it(None), (False, False))
        self.assertEqual(self.run_it(exfat, saving=False), (False, True))   # ("Save disk space" off: they stay)
        self.assertEqual(self.run_it(exfat, early=True), (False, False))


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
                    "dxbc_version": "1", "write_vulkan_ready": None, "d3d11_first_warm": "", "store_shaders": None, "drop_old_versions": None, "game_running": False}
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
