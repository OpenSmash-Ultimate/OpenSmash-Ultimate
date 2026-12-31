"""The launcher's "Save disk space" setting (config/save_disk.txt, OpenSmash.Core DiskSpace.cs) as the build reads it
(tools/build_game.py save_disk_apply; tools/install_opensmash.ps1 reads the same file for the disk it asks for)."""
from pathlib import Path
import os
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import build_game as B  # noqa: E402

IN_PLACE = {"SSBU_UPDATE_IN_PLACE": "new"} if sys.platform == "win32" else {}   # (the update's data: only on Windows so far)


def modules(root, crypt):
    m = os.path.join(root, "dump", "modules")
    os.makedirs(m, exist_ok=True)
    Path(m, "romfs.cfg").write_text("layered\n", encoding="utf-8")
    if crypt:
        Path(m, "romfs.crypt").write_text("x\t0\t16\t0\t" + "0" * 32 + "\t" + "0" * 16 + "\n", encoding="utf-8")


def tree(text):
    d = tempfile.TemporaryDirectory()
    if text is not None:
        os.makedirs(os.path.join(d.name, "config"))
        Path(d.name, "config", "save_disk.txt").write_text(text, encoding="utf-8")
    return d


def package(tree, folder, name="Update", where="", src=True):
    """An .nsz in the player's game folder, its plain copy in dump/nsz with what tools/nsz.py writes beside it, and the set-up's record."""
    import nsz
    game, cache = Path(folder, "game", where), Path(tree, "dump", "nsz")
    for d in (game, cache):
        d.mkdir(parents=True, exist_ok=True)
    p = game / (name + ".nsz")
    p.write_bytes(b"PFS0" + name.encode())
    (cache / (name + ".nsp")).write_bytes(b"x")
    if src:
        (cache / (name + ".nsp.src")).write_text(nsz.stamp_of(str(p)) + "\n", encoding="utf-8")
    Path(tree, "dump", "build_folders.txt").write_text(f"game={Path(folder, 'game')}\nkeys=k\n", encoding="utf-8")
    return p


class SaveDiskTests(unittest.TestCase):
    def test_off_when_it_says_off(self):
        for text in ("off\n", "", "no\n"):
            with tree(text) as d:
                env = {}
                self.assertFalse(B.save_disk_setting(d))
                self.assertEqual(B.save_disk_apply(d, env), {})
                self.assertEqual(env, {})

    def test_on_by_default_in_a_new_install(self):
        with mock.patch.dict(os.environ, {}):
            os.environ.pop("OPENSMASH_SAVE_DISK_DEFAULT", None)
            with tree(None) as d:
                self.assertTrue(B.save_disk_setting(d))
                self.assertFalse(os.path.exists(os.path.join(d, "config", "save_disk.txt")))   # (nothing written)
                # (data read in place already: romfs.cfg with romfs.crypt - on too)
                modules(d, crypt=True)
                self.assertTrue(B.save_disk_setting(d))
            with tree(None) as d, mock.patch.dict(os.environ, {"OPENSMASH_SAVE_DISK_DEFAULT": "off"}):
                self.assertFalse(B.save_disk_setting(d))

    def test_on_in_an_older_install_and_its_data_copy_stays(self):
        # (0.6.3 with Save disk off: romfs.cfg, no romfs.crypt - on like any other, nothing written; what its player said stays)
        import trim
        with mock.patch.dict(os.environ, {}), mock.patch.object(trim.subprocess, "run", return_value=mock.Mock(returncode=0)):
            os.environ.pop("OPENSMASH_SAVE_DISK_DEFAULT", None)
            with tree(None) as d, tempfile.TemporaryDirectory() as mine:
                modules(d, crypt=False)
                copy = [Path(d, "dump", "modules", "program-01006a800016e000.nca"), Path(d, "dump", "nsz", "Game.nsp"), Path(d, "dump", "modules", "romfs_patch.bin")]
                for p in copy:
                    p.parent.mkdir(parents=True, exist_ok=True)
                    p.write_bytes(b"x")
                package(d, mine)
                Path(d, "dump", "modules", "romfs.cfg").write_text("".join(f"{p}\n0\n" for p in copy), encoding="utf-8")
                self.assertTrue(B.save_disk_setting(d))
                self.assertFalse(os.path.exists(os.path.join(d, "config", "save_disk.txt")))
                trim.trim(d, set(trim.WHAT), log=lambda _m: None)
                self.assertEqual([p.is_file() for p in copy], [True] * 3)   # (the data the game reads)
                self.assertFalse(Path(d, "dump", "nsz", "Update.nsp").exists())
            with tree("off\n") as d:
                modules(d, crypt=False)
                self.assertFalse(B.save_disk_setting(d))

    def test_on_is_data_in_place_and_the_trim(self):
        for text in ("on\n", "ON \r\n", "on"):
            with tree(text) as d:
                env = {"PATH": "x"}
                self.assertTrue(B.save_disk_setting(d))
                made = B.save_disk_apply(d, env)
                on = {"SSBU_DATA_IN_PLACE": "1", **IN_PLACE, "SSBU_TRIM": "c,nsp,map,img", "SSBU_LINK_MAP": "0"}
                self.assertEqual(made, on)
                self.assertEqual(env, {"PATH": "x", **on})

    def test_a_variable_set_by_hand_wins(self):
        with tree("on\n") as d:
            env = {"SSBU_DATA_IN_PLACE": "0", "SSBU_TRIM": "", "SSBU_LINK_MAP": "1"}   # (no copy of the game: nor of its update)
            self.assertEqual(B.save_disk_apply(d, env), {})
            self.assertEqual(env, {"SSBU_DATA_IN_PLACE": "0", "SSBU_TRIM": "", "SSBU_LINK_MAP": "1"})
            env = {"SSBU_TRIM": "map", "SSBU_LINK_MAP": "1"}
            self.assertEqual(B.save_disk_apply(d, env), {"SSBU_DATA_IN_PLACE": "1", **IN_PLACE})
            self.assertEqual(env["SSBU_TRIM"], "map")

    def test_the_trim_names_are_trims_own(self):
        import trim
        self.assertEqual(set(B.SAVE_DISK["SSBU_TRIM"].split(",")), set(trim.WHAT))

    def test_the_copy_the_game_reads_stays(self):
        # (the game itself as an .nsz, its data read in place: that place is its plain copy)
        import trim
        with tempfile.TemporaryDirectory() as d, tempfile.TemporaryDirectory() as mine, \
                mock.patch.object(trim.subprocess, "run", return_value=mock.Mock(returncode=0)):
            cache = Path(d, "dump", "nsz")
            package(d, mine, "Game")
            package(d, mine)
            (cache / "Update.nsp.split").write_bytes(b"x")
            modules(d, crypt=True)
            Path(d, "dump", "modules", "romfs.crypt").write_text(f"{cache / 'Game.nsp'}\t0\t16\t0\t{'0' * 32}\t{'0' * 16}\n", encoding="utf-8")
            self.assertEqual(trim.trim_nsp(d)[1], 3)
            self.assertEqual(sorted(p.name for p in cache.iterdir()), ["Game.nsp", "Game.nsp.src"])
            modules(d, crypt=True)
            self.assertEqual(trim.trim_nsp(d)[1], 2)

    def test_a_copy_that_may_be_the_last_stays(self):
        import nsz
        import trim
        ready = mock.patch.object(trim.subprocess, "run", return_value=mock.Mock(returncode=0))

        def left(change, **made):
            with tempfile.TemporaryDirectory() as d, tempfile.TemporaryDirectory() as mine, ready:
                modules(d, crypt=False)
                p = package(d, mine, **made)
                change(Path(d), p)
                _freed, count, why = trim.trim_nsp(d)
                self.assertEqual(bool(why), not count)
                if why:
                    self.assertIn("update.nsp", why)
                return sorted(x.name for x in Path(d, "dump", "nsz").iterdir())
        both = ["Update.nsp", "Update.nsp.src"]
        nothing = lambda _d, _p: None   # noqa: E731
        self.assertEqual(left(nothing), [])                                                         # (there: made again when needed)
        self.assertEqual(left(nothing, where="updates"), [])                                        # (one folder down, as the set-up looks)
        self.assertEqual(left(lambda d, p: Path(d, "dump", "nsz", "Update.nsp.src").write_text(     # (a split copy's says more: Linux)
            nsz.stamp_of(str(p)) + " 0-1-2 split\n", encoding="utf-8")), [])
        self.assertEqual(left(lambda _d, p: p.unlink()), both)                                      # (the player deleted it)
        self.assertEqual(left(lambda _d, p: p.write_bytes(b"PFS0another one")), both)               # (another file by its name)
        self.assertEqual(left(lambda _d, p: p.write_bytes(bytes(len(p.read_bytes())))), both)       # (its size, not a package)
        self.assertEqual(left(nothing, where="a/b"), both)                                          # (where the set-up does not look)
        self.assertEqual(left(nothing, src=False), ["Update.nsp"])                                  # (put there by the player)
        self.assertEqual(left(lambda d, _p: Path(d, "dump", "build_folders.txt").unlink()), both)   # (where it was is not known)
        self.assertEqual(left(lambda d, _p: Path(d, "dump", "build_folders.txt").write_text("game=\n", encoding="utf-8")), both)

    def test_one_stays_and_the_other_goes(self):
        import trim
        with tempfile.TemporaryDirectory() as d, tempfile.TemporaryDirectory() as mine, \
                mock.patch.object(trim.subprocess, "run", return_value=mock.Mock(returncode=0)):
            modules(d, crypt=False)
            package(d, mine, "Dlc").unlink()
            package(d, mine)
            Path(d, "dump", "nsz", "Update.nsp.partial").write_bytes(b"x")
            self.assertEqual(trim.trim_nsp(d)[1:], (3, None))
            self.assertEqual(sorted(p.name for p in Path(d, "dump", "nsz").iterdir()), ["Dlc.nsp", "Dlc.nsp.src"])

    def test_the_installer_and_the_launcher_read_the_same_file(self):
        ps1 = (ROOT / "tools" / "install_opensmash.ps1").read_text(encoding="utf-8-sig")
        core = (ROOT / "OpenSmash.Core" / "DiskSpace.cs").read_text(encoding="utf-8")
        self.assertEqual(B.SAVE_DISK_FILE.replace("\\", "/"), "config/save_disk.txt")
        self.assertIn("'save_disk.txt'", ps1)
        self.assertIn("$env:SSBU_TRIM = 'c,nsp,map,img'", ps1)
        self.assertIn("$env:SSBU_DATA_IN_PLACE = '1'", ps1)
        self.assertIn("$env:SSBU_LINK_MAP = '0'", ps1)
        self.assertIn("Test-SaveDisk", ps1)                  # (the same default rule: tools/save_disk.py)
        self.assertIn("OPENSMASH_SAVE_DISK_DEFAULT", ps1)
        self.assertIn('SettingFile = "save_disk.txt"', core)
        self.assertIn('TrimWhat = "c,nsp,map,img"', core)


if __name__ == "__main__":
    unittest.main()
