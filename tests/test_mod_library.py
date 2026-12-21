"""tools/mods.py: conflicts between turned-on mods, and shareable mod lists (export-list / import-list)."""
import json
import os
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "tools"))
import mods  # noqa: E402


def make_mod(tree, name, files, **meta):
    for rel in files:
        path = os.path.join(tree.mods, name, *rel.split("/"))
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "wb") as f:
            f.write(b"x")
    state = tree.load()
    state["mods"][name] = dict({"enabled": True}, **meta)
    tree.save(state)


class ModLibrary(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.tree = mods.Tree(self.tmp.name)

    def tearDown(self):
        self.tmp.cleanup()

    def test_conflicts_name_the_mod_the_game_reads(self):
        make_mod(self.tree, "a", ["fighter/mario/model/body/c00/def_mario_001_col.nutexb", "ui/message/msg_name.msbt"])
        make_mod(self.tree, "b", ["fighter/mario/model/body/c00/def_mario_001_col.nutexb"])
        make_mod(self.tree, "c", ["ui/message/msg_name.msbt"], enabled=False)
        state = self.tree.load()
        state["order"] = ["a", "b", "c"]
        self.tree.save(state)
        found = mods.conflicts(self.tree)
        self.assertEqual(len(found), 1)
        self.assertEqual(found[0]["mods"], ["a", "b"])
        self.assertEqual(found[0]["wins"], "b")

    def test_list_round_trip_keeps_order_and_switches(self):
        make_mod(self.tree, "one", ["ui/a.bntx"], title="One")
        make_mod(self.tree, "two", ["ui/b.bntx"], title="Two")
        state = self.tree.load()
        state["mods"]["two"]["enabled"] = False
        state["order"] = ["two", "one"]
        self.tree.save(state)
        path = os.path.join(self.tmp.name, "list.json")
        mods.export_list(self.tree, path)
        with open(path, encoding="utf-8") as f:
            data = json.load(f)
        self.assertEqual(data["format"], mods.LIST_FORMAT)
        self.assertEqual([m["name"] for m in data["mods"]], ["two", "one"])
        state = self.tree.load()
        state["order"] = ["one", "two"]
        state["mods"]["two"]["enabled"] = True
        self.tree.save(state)
        got = mods.import_list(self.tree, path, log=lambda s: None)
        self.assertEqual(sorted(got["already"]), ["one", "two"])
        state = self.tree.load()
        self.assertEqual(state["order"][:2], ["two", "one"])
        self.assertFalse(state["mods"]["two"]["enabled"])

    def test_a_list_without_sources_reports_what_is_missing(self):
        path = os.path.join(self.tmp.name, "list.json")
        with open(path, "w", encoding="utf-8") as f:
            json.dump({"format": mods.LIST_FORMAT, "version": 1, "mods": [{"name": "elsewhere", "enabled": True}]}, f)
        got = mods.import_list(self.tree, path, log=lambda s: None)
        self.assertEqual(got["missing"], ["elsewhere"])

    def test_a_code_carries_the_list(self):
        make_mod(self.tree, "one", ["ui/a.bntx"], title="One", gamebanana=123, file_id=456)
        make_mod(self.tree, "two", ["ui/b.bntx"])
        state = self.tree.load()
        state["mods"]["two"]["enabled"] = False
        state["order"] = ["two", "one"]
        self.tree.save(state)
        code = mods.list_code([dict(state["mods"][n], name=n) for n in state["order"]])
        self.assertTrue(code.startswith(mods.LIST_CODE))
        self.assertNotIn("\n", code)
        # (a chat wraps a long line: the breaks and spaces it adds do not matter)
        data = mods.read_list_code("  " + code[:20] + "\n " + code[20:] + "\r\n")
        self.assertEqual(data["mods"], [{"name": "two", "enabled": False},
                                        {"name": "one", "enabled": True, "gamebanana": 123, "file_id": 456, "title": "One"}])
        path = os.path.join(self.tmp.name, "pasted.txt")
        with open(path, "w", encoding="utf-8") as f:
            f.write(code)
        state["order"] = ["one", "two"]
        self.tree.save(state)
        got = mods.import_list(self.tree, path, log=lambda s: None)
        self.assertEqual(sorted(got["already"]), ["one", "two"])
        self.assertEqual(self.tree.load()["order"][:2], ["two", "one"])

    def test_a_code_cut_short_or_not_one(self):
        code = mods.list_code([{"name": "one", "enabled": True}])
        for bad in (code[:-4], "hello", mods.LIST_CODE + "!!!!", mods.LIST_CODE):
            with self.assertRaises(mods.Error):
                mods.read_list_code(bad)

    def test_a_code_that_unpacks_too_large_is_refused(self):
        import base64
        import zlib
        bomb = mods.LIST_CODE + base64.urlsafe_b64encode(zlib.compress(b" " * (mods.LIST_CODE_MAX * 4), 9)).decode()
        with self.assertRaises(mods.Error):
            mods.read_list_code(bomb)

    def test_plan_says_what_an_import_would_do_and_changes_nothing(self):
        make_mod(self.tree, "here", ["ui/a.bntx"])
        path = os.path.join(self.tmp.name, "list.json")
        with open(path, "w", encoding="utf-8") as f:
            json.dump({"format": mods.LIST_FORMAT, "version": 1, "mods": [
                {"name": "here", "enabled": False}, {"name": "there", "title": "There", "gamebanana": 7, "file_id": 8},
                {"name": "elsewhere"}]}, f)
        before = self.tree.load()
        self.assertEqual(mods.plan_list(self.tree, path), {"install": ["There"], "already": ["here"], "missing": ["elsewhere"]})
        self.assertEqual(self.tree.load(), before)

    def test_a_mod_that_does_not_download_does_not_stop_the_rest(self):
        path = os.path.join(self.tmp.name, "list.json")
        with open(path, "w", encoding="utf-8") as f:
            json.dump({"format": mods.LIST_FORMAT, "version": 1, "mods": [
                {"name": "gone", "title": "Gone", "gamebanana": 1, "file_id": 1},
                {"name": "fine", "title": "Fine", "gamebanana": 2, "file_id": 2, "enabled": False}]}, f)

        def fake(tree, mod_id, file_id=None, progress=None):   # (no network: GameBanana's answer, made up)
            if int(mod_id) == 1:
                raise mods.Error("this mod has no files to download on GameBanana")
            make_mod(tree, "fine", ["ui/a.bntx"], gamebanana=2, file_id=2)
            state = tree.load()
            state["order"].append("fine")
            tree.save(state)
            return ["fine"]
        real, mods.gamebanana_install = mods.gamebanana_install, fake
        try:
            got = mods.import_list(self.tree, path, log=lambda s: None)
        finally:
            mods.gamebanana_install = real
        self.assertEqual(got["failed"], ["Gone"])
        self.assertEqual(got["installed"], ["fine"])
        self.assertFalse(self.tree.load()["mods"]["fine"]["enabled"])

    def test_not_a_list(self):
        path = os.path.join(self.tmp.name, "x.json")
        with open(path, "w", encoding="utf-8") as f:
            f.write("{}")
        with self.assertRaises(mods.Error):
            mods.import_list(self.tree, path, log=lambda s: None)


if __name__ == "__main__":
    unittest.main()
