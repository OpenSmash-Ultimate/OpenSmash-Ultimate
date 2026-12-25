"""PLAY VANILLA (tools/mods.py play_vanilla) runs OpenSmash's own plugins alone - a mod's, HDR's or one put in by hand stays
out, whatever its name - and the next start with mods has every one again."""
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import mods
import os_mods
import paramconfig
import skyline
import std_plugins

OWN = ["libarcropolis.nro", "libnro_hook.nro", "libsmashline_plugin.nro"]


class VanillaTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        for target, kw in (("hook_lists", {}), ("seed_lists", {}), ("prune_patches", {}), ("generate_image", {"return_value": False}),
                           ("write_c", {}), ("cache_mod_plugins", {}), ("built_in", {"return_value": True}),
                           ("module_of", {"side_effect": lambda _p, source, _r, _f=None: (Path(source).stem.upper(), Path(source).stem.removeprefix("lib").replace("-", "_"))})):
            self.enterContext(mock.patch.object(skyline, target, **kw))
        self.enterContext(mock.patch.object(paramconfig, "write"))
        self.enterContext(mock.patch.object(mods, "select_screen_arcropolis"))
        self.enterContext(mock.patch.object(mods, "missing_shares"))   # (it reads the game's own data)
        (self.root / "dump" / "skyline").mkdir(parents=True)
        (self.root / "dump" / "modules").mkdir()
        (self.root / "dump" / "modules" / "romfs.cfg").write_text("romfs.bin\n0\n")
        for name in OWN:
            self.put("skyline/plugins/" + name)
        self.tree = mods.Tree(str(self.root))
        self.said = []

    def put(self, rel):
        path = self.root / rel
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(b"synthetic")

    def mod(self, name, file, on=True):
        """A mod with a plugin of that name, and a file for the game."""
        self.put(f"mods/{name}/atmosphere/contents/01006A800016E000/romfs/skyline/plugins/{file}")
        self.put(f"mods/{name}/fighter/mario/x.bin")
        state = self.tree.load()
        state["mods"][name] = {"enabled": on}
        self.tree.save(state)

    def modded(self):
        mods.apply(self.tree, self.said.append)
        return self.list()

    def vanilla(self):
        mods.play_vanilla(self.tree, self.said.append)
        return self.list()

    def list(self):
        return (self.root / "dump/skyline/plugins.txt").read_text().split()

    def mounted(self):
        return (self.root / "dump/skyline/mods.txt").read_text().split()

    MARK = "dump/skyline/plugins_vanilla.txt"

    def test_a_mods_plugin_stays_out_and_comes_back(self):
        """HDR's launcher for the console, as a mod's own file: it stopped the game in PLAY VANILLA too."""
        own = [n[3:-4] for n in OWN]
        self.mod("HDR beta", "hdr-launcher.nro")
        self.assertEqual(self.modded(), own + ["hdr_launcher"])
        self.assertEqual(self.mounted(), ["HDR", "beta"])   # (one folder, "HDR beta")
        self.assertFalse((self.root / self.MARK).exists())
        self.assertEqual(self.vanilla(), own)
        self.assertEqual(self.mounted(), [])
        self.assertTrue((self.root / self.MARK).exists())
        self.assertTrue(any("hdr_launcher" in line for line in self.said))
        self.assertEqual(self.vanilla(), own)   # (twice in a row: the same)
        self.assertTrue(self.tree.load()["mods"]["HDR beta"]["enabled"])   # (no switch touched)
        self.assertEqual(self.modded(), own + ["hdr_launcher"])
        self.assertEqual(self.mounted(), ["HDR", "beta"])
        self.assertFalse((self.root / self.MARK).exists())

    def test_one_put_in_by_hand(self):
        """...or put among OpenSmash's own (skyline/plugins), with no mod at all."""
        own = [n[3:-4] for n in OWN]
        self.put("skyline/plugins/hdr-launcher.nro")
        self.put("skyline/plugins/libstage_alts.nro")   # (HDR's, tools/hdr.py stage_plugins)
        every = self.modded()
        self.assertEqual(sorted(every), sorted(own + ["hdr_launcher", "stage_alts"]))
        self.assertEqual(self.vanilla(), own)
        self.assertTrue((self.root / self.MARK).exists())   # (what tells the Windows launcher to apply, though no mod is on)
        self.assertEqual(self.modded(), every)

    def test_nothing_to_leave_out(self):
        """Without such a plugin the list stays as it was, and no start with mods is made to apply for it."""
        before = self.modded()
        self.assertEqual(self.vanilla(), before)
        self.assertFalse((self.root / self.MARK).exists())

    def test_through_os_mods(self):
        self.mod("Moveset", "libmoveset.nro")
        every = self.modded()
        with mock.patch.object(os_mods, "ROOT", str(self.root)), mock.patch("sys.stdout"):
            self.assertEqual(os_mods.main(["os_mods.py", "vanilla"]) or 0, 0)
        self.assertNotIn("moveset", self.list())
        self.assertIn("moveset", every)

    def test_an_install_from_before(self):
        """No plugins_all.txt yet (before 0.6.2): the list is left as it is, and Vanilla still starts."""
        (self.root / "dump/skyline/plugins.txt").write_text("arcropolis\n")
        self.assertEqual(self.vanilla(), ["arcropolis"])

    def test_every_plugin_of_ours_counts_as_ours(self):
        for name in std_plugins.PLUGINS:
            self.assertTrue(skyline.is_own("(standard) " + name), name)
        for owner in ("", "HDR beta", "(standard) hdr-launcher.nro", "(standard) libtraining_modpack.nro", "libarcropolis.nro"):
            self.assertFalse(skyline.is_own(owner), owner)


if __name__ == "__main__":
    unittest.main()
