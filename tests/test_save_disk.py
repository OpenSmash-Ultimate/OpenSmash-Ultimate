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
            with tree(None) as d:
                modules(d, crypt=False)
                copy = [Path(d, "dump", "modules", "program-01006a800016e000.nca"), Path(d, "dump", "nsz", "Game.nsp"), Path(d, "dump", "modules", "romfs_patch.bin")]
                for p in copy:
                    p.parent.mkdir(parents=True, exist_ok=True)
                    p.write_bytes(b"x")
                Path(d, "dump", "nsz", "Update.nsp").write_bytes(b"x")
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
                on = {"SSBU_DATA_IN_PLACE": "1", "SSBU_TRIM": "c,nsp,map,img", "SSBU_LINK_MAP": "0"}
                self.assertEqual(made, on)
                self.assertEqual(env, {"PATH": "x", **on})

    def test_a_variable_set_by_hand_wins(self):
        with tree("on\n") as d:
            env = {"SSBU_DATA_IN_PLACE": "0", "SSBU_TRIM": "", "SSBU_LINK_MAP": "1"}
            self.assertEqual(B.save_disk_apply(d, env), {})
            self.assertEqual(env, {"SSBU_DATA_IN_PLACE": "0", "SSBU_TRIM": "", "SSBU_LINK_MAP": "1"})
            env = {"SSBU_TRIM": "map", "SSBU_LINK_MAP": "1"}
            self.assertEqual(B.save_disk_apply(d, env), {"SSBU_DATA_IN_PLACE": "1"})
            self.assertEqual(env["SSBU_TRIM"], "map")

    def test_the_trim_names_are_trims_own(self):
        import trim
        self.assertEqual(set(B.SAVE_DISK["SSBU_TRIM"].split(",")), set(trim.WHAT))

    def test_the_copy_the_game_reads_stays(self):
        # (the game itself as an .nsz, its data read in place: that place is its plain copy)
        import trim
        with tempfile.TemporaryDirectory() as d, mock.patch.object(trim.subprocess, "run", return_value=mock.Mock(returncode=0)):
            cache = Path(d, "dump", "nsz")
            cache.mkdir(parents=True)
            for n in ("Game.nsp", "Game.nsp.src", "Update.nsp", "Update.nsp.src", "Update.nsp.split"):
                (cache / n).write_bytes(b"x")
            modules(d, crypt=True)
            Path(d, "dump", "modules", "romfs.crypt").write_text(f"{cache / 'Game.nsp'}\t0\t16\t0\t{'0' * 32}\t{'0' * 16}\n", encoding="utf-8")
            self.assertEqual(trim.trim_nsp(d)[1], 3)
            self.assertEqual(sorted(p.name for p in cache.iterdir()), ["Game.nsp", "Game.nsp.src"])
            modules(d, crypt=True)
            self.assertEqual(trim.trim_nsp(d)[1], 2)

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
