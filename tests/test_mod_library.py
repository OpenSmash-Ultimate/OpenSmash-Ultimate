"""tools/mods.py: conflicts between turned-on mods, and shareable mod lists (export-list / import-list)."""
import json
import os
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "tools"))
import mods  # noqa: E402
sys.path.insert(0, os.path.join(os.path.dirname(mods.__file__), "modmanager"))
import describe  # noqa: E402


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

    def test_a_mods_kind_comes_from_its_files(self):
        for name, files, kind in (
                ("skin", ["fighter/marth/model/body/c02/a.nutexb", "ui/replace/chara/x.bntx"], "skins"),
                ("moveset", ["fighter/marth/model/body/c02/a.nutexb", "fighter/marth/plugin.nro"], "moves"),
                ("stage", ["stage/battlefield/a.bin", "stream;/sound/bgm/a.nus3audio", "ui/a.bntx"], "stages"),
                ("music", ["stream;/sound/bgm/a.nus3audio"], "audio"),
                ("sparks", ["effect/system/a.eff"], "effects"),
                ("menus", ["ui/layout/a.arc"], "ui"),
                ("code", ["plugin.nro"], "")):
            make_mod(self.tree, name, files)
            self.assertEqual(describe.kind(os.path.join(self.tree.mods, name)), kind, name)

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
        self.assertEqual(mods.plan_list(self.tree, path), {"install": ["There"], "already": ["here"], "missing": ["elsewhere"],
                                                           "others": []})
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


SUIT = "Red Suit"


class SharedListVersions(unittest.TestCase):
    """A friend's list over mods that are here already in another version or with other parts: what is on afterwards is
    what the friend has, not both beside each other. Downloads are made up: {file id: (file name, {part: files})}."""
    FILES = {1: ("red_suit_v1.zip", {"Body": ["fighter/mario/a.bin"]}),
             2: ("red_suit_v2.zip", {"Body": ["fighter/mario/a.bin"]}),
             3: ("red_suit_pack.zip", {"Body": ["fighter/mario/a.bin"], "Voice": ["sound/a.bin"]}),
             4: ("blue_suit.zip", {"Body": ["fighter/mario/a.bin"]})}

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.tree = mods.Tree(os.path.join(self.tmp.name, "tree"))
        self.downloads = []
        self.real, mods.gamebanana_install = mods.gamebanana_install, self.download

    def tearDown(self):
        mods.gamebanana_install = self.real
        self.tmp.cleanup()

    def download(self, tree, mod_id, file_id=None, progress=None):
        self.downloads.append(int(file_id))
        if int(file_id) not in self.FILES:
            raise mods.Error(f"the mod has no file {file_id}")
        name, parts = self.FILES[int(file_id)]
        top = os.path.join(self.tmp.name, f"unpacked{len(self.downloads)}")
        for part, files in parts.items():
            for rel in files:
                path = os.path.join(top, part, *rel.split("/"))
                os.makedirs(os.path.dirname(path), exist_ok=True)
                with open(path, "wb") as f:
                    f.write(name.encode())
        return mods.install(tree, top, SUIT, {"gamebanana": int(mod_id), "file_id": int(file_id), "file": name, "title": SUIT})

    def list_of(self, *rows):
        path = os.path.join(self.tmp.name, "list.txt")
        with open(path, "w", encoding="utf-8") as f:   # (a code: it says no file names)
            f.write(mods.list_code([{"name": n, "enabled": on, "gamebanana": 5, "file_id": i, "title": SUIT} for n, on, i in rows]))
        return path

    def imported(self, *rows):
        path = self.list_of(*rows)
        self.plan = mods.plan_list(self.tree, path)
        self.downloads.clear()
        self.got = mods.import_list(self.tree, path, log=lambda s: None)
        return {n: (m["enabled"], m["file_id"]) for n, m in self.tree.load()["mods"].items()}

    def test_the_lists_version_takes_the_place_of_the_one_here(self):
        self.download(self.tree, 5, 1)
        self.assertEqual(self.imported((SUIT, True, 2)), {SUIT: (True, 2)})   # (it was "already here", and stayed the old one)
        self.assertEqual((self.plan["install"], self.plan["already"], self.plan["others"]), ([SUIT], [], [SUIT]))
        with open(os.path.join(self.tree.mods, SUIT, "fighter", "mario", "a.bin")) as f:
            self.assertEqual(f.read(), "red_suit_v2.zip")
        self.assertEqual(self.imported((SUIT, True, 2)), {SUIT: (True, 2)})   # (the list once more: nothing to do)
        self.assertEqual((self.downloads, self.plan["others"]), ([], []))

    def test_another_file_of_the_page_is_turned_off_not_deleted(self):
        self.download(self.tree, 5, 4)
        self.assertEqual(self.imported((SUIT, True, 2)), {SUIT: (False, 4), SUIT + " (2)": (True, 2)})

    def test_both_versions_here_leaves_the_lists_on(self):
        self.download(self.tree, 5, 1)
        self.download(self.tree, 5, 2)
        self.assertEqual(self.imported((SUIT, True, 2)), {SUIT: (False, 1), SUIT + " (2)": (True, 2)})
        self.assertEqual(self.downloads, [])

    def test_a_list_with_two_files_of_a_page_keeps_both(self):
        self.download(self.tree, 5, 1)
        self.assertEqual(self.imported((SUIT + " (2)", True, 2), (SUIT, True, 1)), {SUIT: (True, 1), SUIT + " (2)": (True, 2)})
        self.assertEqual(self.plan["others"], [])

    def test_a_part_the_sharer_took_out_is_off(self):
        on = {SUIT + " - Body": (True, 3), SUIT + " - Voice": (False, 3)}
        self.assertEqual(self.imported((SUIT + " - Body", True, 3)), on)   # (it comes with the download)
        state = self.tree.load()
        state["mods"][SUIT + " - Voice"]["enabled"] = True
        self.tree.save(state)
        self.assertEqual(self.imported((SUIT + " - Body", True, 3)), on)   # (it was here before)
        self.assertEqual((self.downloads, self.plan["others"]), ([], [SUIT]))

    def test_a_version_that_does_not_download_leaves_the_one_here(self):
        self.download(self.tree, 5, 1)
        self.assertEqual(self.imported((SUIT, True, 9)), {SUIT: (True, 1)})
        self.assertEqual(self.got["failed"], [SUIT])

    def test_a_mod_that_is_not_in_the_list_stays_on(self):
        make_mod(self.tree, "mine", ["ui/a.bntx"], gamebanana=6, file_id=1)
        self.assertTrue(self.imported((SUIT, True, 2))["mine"][0])


if __name__ == "__main__":
    unittest.main()
