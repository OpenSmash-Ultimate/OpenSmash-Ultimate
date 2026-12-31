"""The mods' plugins with a compiler older than cc.MIN_CLANG (tools/skyline.py warn_old_compiler): skyline.py build runs by
itself, without build_game.py's check of the compiler, and a plugin that did not compile gave no reason."""
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import cc
import recomp
import skyline


@unittest.skipUnless(os.name == "nt", "macOS and Linux have no plugin DLLs")
class OldCompilerTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(prefix="plugin old compiler ")
        self.addCleanup(self.tmp.cleanup)
        self.tree = Path(self.tmp.name)
        for name in ("made_up_a", "made_up_b"):
            folder = self.tree / "build/nro" / name
            folder.mkdir(parents=True)
            (folder / "manifest.tsv").write_text("", encoding="utf-8")
        (self.tree / "dump/skyline").mkdir(parents=True)
        self.lines, self.asked, self.compiled = [], [], []

    def cache(self, version, current=False, env=None):
        """cache_mod_plugins with two made-up mods whose plugins do not compile; its lines."""
        self.lines, self.asked, self.compiled = [], [], []

        def said(clang):
            self.asked.append(clang)
            return version, f"clang version {version}.0.6"
        with mock.patch.object(skyline, "turned_on", lambda tree: [("Mod A", "a.nro"), ("Mod B", "b.nro")]), \
                mock.patch.object(skyline, "load_record", lambda p: {}), \
                mock.patch.object(skyline, "module_of", lambda p, source, record, slug: ("id", "made_up_" + source[0])), \
                mock.patch.object(skyline, "dll_current", lambda tree, name: current), \
                mock.patch.object(recomp, "compile_dir", lambda folder, jobs: self.compiled.append(folder)), \
                mock.patch.object(cc, "CLANG", sys.executable), mock.patch.object(cc, "clang_version", said), \
                mock.patch.dict(os.environ, env or {}):
            if not env:
                os.environ.pop("SSBU_CLANG", None)
            skyline.cache_mod_plugins(str(self.tree), 1, self.lines.append)
        return "\n".join(self.lines)

    def test_an_old_one_is_said_before_the_first_compile(self):
        said = self.cache(16)
        self.assertEqual(said.count("WARNING: "), 1)   # (once, for two plugins)
        self.assertEqual((len(self.asked), len(self.compiled)), (1, 2))   # (and it goes on, as before)
        for words in ("clang version 16.0.6", "clang 17", "open Setup and press Set up and build again"):
            self.assertIn(words, self.lines[0])
        self.assertEqual(said.count("the compiler is too old: the WARNING above"), 2)

    def test_one_the_player_named(self):
        self.assertIn("remove the setting SSBU_CLANG", self.cache(16, env={"SSBU_CLANG": "C:\\mine\\clang-cl.exe"}))

    def test_nothing_is_said_otherwise(self):
        said = self.cache(17)
        self.assertNotIn("WARNING", said)
        self.assertNotIn("too old", said)
        self.assertIn("did not compile, so its mod will not run", said)
        self.assertNotIn("WARNING", self.cache(16, current=True))   # (nothing to compile: not even looked at)
        self.assertEqual(self.asked, [])

    def test_before_the_game_is_linked_again(self):
        order = []
        with mock.patch.multiple(skyline, sync=mock.DEFAULT, cache_mod_plugins=mock.DEFAULT, probe_and_apply=mock.DEFAULT, _note_left=mock.DEFAULT,
                                 game_link_reason=lambda tree: "made up", link_commands=lambda tree, jobs: [["link"]],
                                 run_logged=lambda cmd, log, later=0: order.append("link") or 1), \
                mock.patch.object(cc, "CLANG", sys.executable), mock.patch.object(cc, "clang_version", lambda clang: (16, "clang version 16.0.6")):
            self.assertEqual(skyline.build(str(self.tree), 1, order.append), 1)
        self.assertEqual([("WARNING" if "WARNING" in x else x) for x in order][-3:], ["WARNING", "link", "link"])


if __name__ == "__main__":
    unittest.main()
