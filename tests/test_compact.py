"""tools/compact.py: the install's read-mostly files stored compressed by Windows (SSBU_COMPACT, "Save disk space")."""
from pathlib import Path
import hashlib
import os
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import compact as C  # noqa: E402
import disk_room  # noqa: E402


def digest(f):
    h = hashlib.sha256()
    while block := f.read(1 << 20):
        h.update(block)
    return h.hexdigest()


def tree(save_disk=None):
    d = tempfile.TemporaryDirectory()
    if save_disk is not None:
        os.makedirs(os.path.join(d.name, "config"))
        Path(d.name, "config", "save_disk.txt").write_text(save_disk, encoding="utf-8")
    return d


class CompactSettingTests(unittest.TestCase):
    def test_names(self):
        self.assertEqual(C.wanted(""), set())
        self.assertEqual(C.wanted("0"), set())
        self.assertEqual(C.wanted("obj, shaders"), {"obj", "shaders"})
        self.assertEqual(C.wanted("all"), set(C.ALL))
        self.assertNotIn("dll", C.wanted("all"))          # (the game library only by name: it costs at each start)
        self.assertEqual(C.wanted("all dll"), set(C.ALL) | {"dll"})
        self.assertEqual(C.wanted("bogus"), set())

    def test_save_disk_sets_it_and_by_hand_wins(self):
        with mock.patch.dict(os.environ, {}, clear=False):
            os.environ.pop("SSBU_COMPACT", None)
            with tree() as d:   # (0.6.4: on by default in a new install)
                self.assertEqual(C.setting(d), {"obj", "deps", "shaders", "nro", "images", "dll"})
            with tree("off\n") as d:
                self.assertEqual(C.setting(d), set())
            with tree("on\n") as d:
                self.assertEqual(C.setting(d), C.wanted(C.SAVE_DISK))
                self.assertEqual(C.setting(d), {"obj", "deps", "shaders", "nro", "images", "dll"})
                os.environ["SSBU_COMPACT"] = ""
                self.assertEqual(C.setting(d), set())
                os.environ["SSBU_COMPACT"] = "obj"
                self.assertEqual(C.setting(d), {"obj"})

    def test_batches_are_small_and_by_folder(self):
        with tempfile.TemporaryDirectory() as d:
            files = []
            for sub in ("a", "b"):
                os.makedirs(os.path.join(d, sub))
                for i in range(C.BATCH_FILES + 5):
                    p = os.path.join(d, sub, f"f{i:04}.spv")
                    with open(p, "wb") as f:
                        f.write(b"x" * (C.MIN_SIZE if i else 10))   # (the first is too small to be worth it)
                    files.append(p)
            out = C.batches(files)
            self.assertEqual(len(out), 4)
            self.assertTrue(all(len(names) <= C.BATCH_FILES for _f, names in out))
            self.assertEqual(sum(len(n) for _f, n in out), 2 * (C.BATCH_FILES + 4))
            self.assertEqual({f for f, _n in out}, {os.path.join(d, "a"), os.path.join(d, "b")})

    def test_jobs(self):
        with mock.patch.dict(os.environ, {"SSBU_COMPACT_JOBS": "3"}):
            self.assertEqual(C.jobs(), 3)
        with mock.patch.dict(os.environ, {"SSBU_COMPACT_JOBS": "x"}):
            self.assertTrue(1 <= C.jobs() <= 8)

    def test_the_quick_way_unless_told(self):
        """xpress16k for everything; SSBU_COMPACT_ALGO names another."""
        used = []
        with tree() as d, mock.patch.object(C, "files_of", lambda folder, _p, _r: [folder]), \
                mock.patch.object(C, "sizes", lambda files: (0, 0)), mock.patch.object(C, "can_store", lambda _p: True), \
                mock.patch.object(C, "compress", lambda files, algo, **_k: used.append(algo)), mock.patch.object(C.sys, "platform", "win32"):
            C.compact(d, {"obj", "deps", "dll", "shaders"}, log=lambda _m: None)
            self.assertEqual(used, ["xpress16k"] * 4)
            used.clear()
            with mock.patch.dict(os.environ, {"SSBU_COMPACT": "obj,dll", "SSBU_COMPACT_ALGO": "lzx"}):
                C.run_from_env(d, log=lambda _m: None)
            self.assertEqual(used, ["lzx", "lzx"])

    @unittest.skipUnless(sys.platform == "win32", "Windows only")
    def test_beside_the_shaders_the_library_first_and_never_under_a_game(self):
        calls, before = [], C.PRIORITY
        try:
            with tree() as d, mock.patch.object(C, "run_from_env", lambda t, only=None, busy=None: calls.append((only, busy, C.PRIORITY))):
                with mock.patch.object(sys, "argv", ["compact.py", "--tree", d, "--setting", "--beside"]):
                    self.assertEqual(C.main(), 0)
                C.PRIORITY = before
                with mock.patch.object(sys, "argv", ["compact.py", "--tree", d, "--setting"]):
                    self.assertEqual(C.main(), 0)
                os.makedirs(os.path.join(d, "build"))
                C.leave_for_later(d)
                with mock.patch.object(sys, "argv", ["compact.py", "--tree", d, "--setting", "--later"]):
                    self.assertEqual(C.main(), 0)
                self.assertFalse(os.path.exists(os.path.join(d, C.LATER)))
        finally:
            C.PRIORITY = before
        self.assertEqual([(only, prio) for only, _busy, prio in calls],
                         [(("dll",), 0x40), (("obj", "c", "deps", "nro", "images"), 0x40), (("obj", "c", "deps", "nro", "images", "dll"), 0x4000),
                          (("dll",), 0x40), (("obj", "c", "deps", "nro", "images", "shaders"), 0x40)])   # (later: what a slow preparation left, too)
        self.assertEqual([busy is not None for _only, busy, _prio in calls], [True, True, False, True, True])

    def test_targets_name_what_the_docstring_says(self):
        for name in C.WHAT:
            self.assertTrue(C.targets("x", name))

    def test_nothing_happens_without_a_setting(self):
        with mock.patch.dict(os.environ, {"SSBU_COMPACT": ""}):
            with tree("on\n") as d:
                self.assertEqual(C.run_from_env(d, log=lambda _m: None), 0)

    def test_after_a_build_on_a_mac(self):
        """build_game.py mac_disk_space: the modules' images and the fighters' files, then an older version's shader texts; off,
        neither. What goes wrong is said, no more."""
        import build_game as B
        import shader_aot as S
        did, said = [], []
        with mock.patch.object(C, "files_of", lambda folder, _p, _r: [folder]), mock.patch.object(C, "sizes", lambda files: (0, 0)), \
                mock.patch.object(C, "compress", lambda files, algo, flush, **_k: did.append(os.path.basename(files[0]) if flush else "not flushed")), \
                mock.patch.object(S, "drop_old_versions", lambda cache, log: did.append(os.path.basename(cache))), \
                mock.patch.object(B, "log", said.append), mock.patch.dict(os.environ):
            for name in ("SSBU_COMPACT", "SSBU_SHADER_DROP_UNUSED"):
                os.environ.pop(name, None)
            for setting, system, want in (("on\n", "darwin", ["nro", "modules", "shadercache"]), ("off\n", "darwin", [])):
                did.clear()
                with tree(setting) as d, mock.patch.object(C.sys, "platform", system):
                    os.makedirs(os.path.join(d, "dump", "shadercache"), exist_ok=True)
                    B.mac_disk_space(d)
                self.assertEqual(did, want, (setting, system))
            with tree("on\n") as d, mock.patch.object(C.sys, "platform", "darwin"), mock.patch.object(S, "drop_unused_on", side_effect=OSError("no")):
                os.makedirs(os.path.join(d, "dump", "shadercache"), exist_ok=True)
                B.mac_disk_space(d)
            self.assertIn("  (disk space: no)", said)


@unittest.skipUnless(sys.platform == "win32", "NTFS compression is Windows only")
class CompactDriveTests(unittest.TestCase):
    """(0.6.4) A drive that cannot store files compressed: compact.exe is not run over every file for nothing."""
    EXFAT, NTFS = ("exFAT", 0x20006), ("NTFS", 0x3E72EFF)

    def on(self, volume):
        return mock.patch.object(disk_room, "volume", return_value=volume)

    def test_the_drives_flag_decides_and_ntfs_always_counts(self):
        for volume, can in ((self.EXFAT, False), (("FAT32", 0x6), False), (self.NTFS, True), (("NTFS", 0), True),
                            (("Other", C.FILE_COMPRESSION), True), (None, True)):   # (None: Windows did not say, tried as before)
            with self.subTest(volume), self.on(volume):
                self.assertEqual(C.can_store("x"), can)

    def test_this_pcs_drive_is_asked(self):
        with tempfile.TemporaryDirectory() as d:
            name, flags = disk_room.volume(d)
            self.assertTrue(name)
            if name == "NTFS":
                self.assertTrue(C.can_store(d) and disk_room.stores_compressed(d))
                self.assertEqual(disk_room.volume(os.path.join(d, "not", "there")), (name, flags))
        self.assertIsNone(disk_room.volume("\\\\?\\Volume{00000000-0000-0000-0000-000000000000}\\x"))

    def test_on_exfat_nothing_is_run_nor_listed_and_it_is_said_once(self):
        with tree("on\n") as d, mock.patch.dict(os.environ, {}, clear=False):
            os.environ.pop("SSBU_COMPACT", None)
            spv = Path(d, "dump", "shadercache", "a.spv")
            spv.parent.mkdir(parents=True)
            spv.write_bytes(b"shader " * 9000)
            for volume, runs in ((self.EXFAT, 0), (self.NTFS, 1)):
                said = []
                with self.subTest(volume), self.on(volume), mock.patch.object(C.subprocess, "run") as run, \
                        mock.patch.object(C, "files_of", side_effect=C.files_of) as listed:
                    self.assertEqual(bool(C.setting(d)), bool(runs))
                    self.assertTrue(C.chosen(d))
                    self.assertEqual(C.run_from_env(d, only=("shaders",), log=said.append), 0)
                    self.assertEqual((run.call_count, bool(listed.call_count)), (runs, bool(runs)))
                    self.assertEqual(sum("cannot store them compressed" in s for s in said), 1 - runs)
                    C.compact(d, {"shaders"}, log=said.append)   # (named by hand)
                    self.assertEqual(run.call_count, 2 * runs)

    def test_a_build_there_does_not_wait_nor_leave_a_note(self):
        import tidy
        with tree("on\n") as d, mock.patch.dict(os.environ, {}, clear=False):
            for name in ("SSBU_COMPACT", "SSBU_TIDY"):
                os.environ.pop(name, None)
            with self.on(self.EXFAT):
                self.assertFalse(tidy.from_env(d).objects)
            with self.on(self.NTFS):
                self.assertTrue(tidy.from_env(d).objects)


@unittest.skipUnless(sys.platform == "win32", "NTFS compression is Windows only")
class CompactWindowsTests(unittest.TestCase):
    def test_a_file_keeps_its_bytes_size_and_date_and_takes_less(self):
        with tempfile.TemporaryDirectory() as d:
            obj = Path(d, "build", "main", "a.obj")
            obj.parent.mkdir(parents=True)
            data = b"OpenSmash object file " * 20000 + os.urandom(4096)
            obj.write_bytes(data)
            os.utime(obj, (1_000_000_000, 1_000_000_000))
            before = C.allocated(str(obj))
            freed = C.compact(d, {"obj"}, log=lambda _m: None)
            self.assertEqual(obj.read_bytes(), data)
            self.assertEqual(obj.stat().st_size, len(data))
            self.assertEqual(int(obj.stat().st_mtime), 1_000_000_000)
            if freed:   # (a file system without compression, FAT or ReFS, gives nothing back and changes nothing)
                self.assertLess(C.allocated(str(obj)), before)
                obj.write_bytes(b"new")   # (written again: plain, and still right)
                self.assertEqual(obj.read_bytes(), b"new")

    def test_a_stored_file_is_left_out_and_nothing_starts_while_a_game_runs(self):
        with tempfile.TemporaryDirectory() as d:
            files = [os.path.join(d, n) for n in ("a.spv", "b.spv")]
            for p in files:
                Path(p).write_bytes(b"OpenSmash shader " * 5000)
            looks = []

            def busy():   # (a game for the first two looks)
                looks.append(C.stored(files[0]))
                return len(looks) < 3
            with mock.patch.object(C.time, "sleep") as sleep:
                C.compress(files[:1], "xpress16k", busy=busy)
            self.assertEqual((looks, sleep.call_count), ([False] * 3, 2))
            if C.stored(files[0]):   # (a disk that can)
                with mock.patch.object(C.subprocess, "run") as run:
                    C.compress(files, "xpress16k")
                self.assertEqual(run.call_args.args[0][-1], "b.spv")

    def test_the_modules_images_stay_the_same_and_can_be_made_plain_again(self):
        """dump\\modules: the images alone are stored; same bytes and date (tools/recomp.py makes an older one again), and
        `compact /U /EXE` gives the plain file back."""
        with tempfile.TemporaryDirectory() as d:
            mods = Path(d, "dump", "modules")
            mods.mkdir(parents=True)
            img, other = mods / "main.reloc.bin", mods / "romfs_patch.bin"
            for p in (img, other):
                p.write_bytes(b"".join(i.to_bytes(4, "little") * 8 for i in range(40_000)))
            whole, date = img.read_bytes(), img.stat().st_mtime_ns
            self.assertGreater(C.compact(d, C.wanted(C.SAVE_DISK), log=lambda _m: None), 0)
            self.assertEqual((C.stored(str(img)), C.stored(str(other))), (True, False))
            self.assertEqual((img.read_bytes(), img.stat().st_mtime_ns), (whole, date))
            subprocess.run(["compact.exe", "/U", "/EXE", "/Q", img.name], cwd=mods, stdout=subprocess.DEVNULL, check=True)
            self.assertFalse(C.stored(str(img)))
            self.assertEqual((img.read_bytes(), img.stat().st_mtime_ns), (whole, date))

    def test_a_game_that_starts_stops_a_file_half_way_and_it_stays_whole(self):
        with tempfile.TemporaryDirectory() as d:
            pack = os.path.join(d, "programs.pack")
            block = os.urandom(512) + bytes(1536)
            with open(pack, "wb") as f:
                for i in range(100_000):   # (200 MB: about a second's work)
                    f.write(i.to_bytes(4, "little") + block[4:])
            with open(pack, "rb") as f:
                whole = digest(f)
            looks, stored = [], []

            def busy():   # (no game at first, one at the second look, which then never ends)
                looks.append(1)
                if len(looks) > 2:
                    stored.append(C.stored(pack))
                    raise InterruptedError("a game started")
                return len(looks) == 2
            with mock.patch.object(C.subprocess.Popen, "wait", autospec=True, side_effect=self.short_wait(C.subprocess.Popen.wait)), \
                    mock.patch.object(C.time, "sleep"), self.assertRaises(InterruptedError):
                C.compress([pack], "xpress16k", workers=1, busy=busy)
            with open(pack, "rb") as f:
                self.assertEqual(digest(f), whole)
            C.compress([pack], "xpress16k", busy=lambda: False)   # (and the next run does it)
            with open(pack, "rb") as f:
                self.assertEqual(digest(f), whole)

    @staticmethod
    def short_wait(real):
        return lambda self, timeout=None: real(self, 0.05 if timeout == 0.5 else timeout)


if __name__ == "__main__":
    unittest.main()
