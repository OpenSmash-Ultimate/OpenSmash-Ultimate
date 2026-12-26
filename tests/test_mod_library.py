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
        self.assertEqual(mods.plan_list(self.tree, path), {"install": ["There"], "already": ["here"], "missing": ["elsewhere"],
                                                           "update": [], "replace": [], "off": []})
        self.assertEqual(self.tree.load(), before)

    def test_a_mod_that_does_not_download_does_not_stop_the_rest(self):
        path = os.path.join(self.tmp.name, "list.json")
        with open(path, "w", encoding="utf-8") as f:
            json.dump({"format": mods.LIST_FORMAT, "version": 1, "mods": [
                {"name": "gone", "title": "Gone", "gamebanana": 1, "file_id": 1},
                {"name": "fine", "title": "Fine", "gamebanana": 2, "file_id": 2, "enabled": False}]}, f)

        def fake(tree, mod_id, file_id=None, progress=None, **_more):   # (no network: GameBanana's answer, made up)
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


# ---- installing over a copy already here, and a shared list made to match its sharer's ------------------------------
SHADOW = "Shadow The Hedgehog (Moveset)"


def make_pack(top, parts):
    """A download unpacked: {part folder: [game files]} under `top` (as GameBanana's archives lay them out)."""
    for part, files in parts.items():
        for rel in files:
            path = os.path.join(top, "ultimate", "mods", part, *rel.split("/"))
            os.makedirs(os.path.dirname(path), exist_ok=True)
            with open(path, "wb") as f:
                f.write(part.encode())
    return top


SHADOW_PARTS = {"{Moveset} Shadow": ["fighter/shadow/model/body/c00/model.numdlb"],
                "{Assist Trophy} Shadow Android": ["assist/shadowandroid/model/body.numdlb"]}


class InstallOver(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.tree = mods.Tree(os.path.join(self.tmp.name, "tree"))
        self.n = 0

    def tearDown(self):
        self.tmp.cleanup()

    def pack(self, parts):
        self.n += 1
        return make_pack(os.path.join(self.tmp.name, f"pack{self.n}"), parts)

    def names(self):
        return sorted(self.tree.load()["mods"])

    def test_the_same_file_again_replaces_its_copy(self):
        meta = {"gamebanana": 578451, "file_id": 1, "md5": "a"}
        first = mods.install(self.tree, self.pack(SHADOW_PARTS), SHADOW, meta)
        state = self.tree.load()
        state["mods"][first[1]]["enabled"] = False
        state["order"] = list(reversed(state["order"]))
        self.tree.save(state)
        again = mods.install(self.tree, self.pack(SHADOW_PARTS), SHADOW, dict(meta, md5="b"))   # (same file, re-uploaded)
        self.assertEqual(sorted(again), sorted(first))
        self.assertEqual(self.names(), sorted(first))   # (no "(2)" copies)
        state = self.tree.load()
        self.assertFalse(state["mods"][first[1]]["enabled"])
        self.assertEqual(state["order"], list(reversed(first)))
        self.assertFalse([n for n in os.listdir(self.tree.mods) if n.startswith(".replacing-")])

    def test_an_update_takes_the_old_versions_place(self):
        old = mods.install(self.tree, self.pack({"{Moveset} Shadow": ["fighter/shadow/a.bin"], "{Extra} Old part": ["ui/x.bntx"]}),
                           SHADOW, {"gamebanana": 578451, "file_id": 1, "md5": "a"})
        state = self.tree.load()
        moveset = next(n for n in old if "Moveset_" in n)
        state["mods"][moveset]["enabled"] = False
        self.tree.save(state)
        new = mods.install(self.tree, self.pack(SHADOW_PARTS), SHADOW, {"gamebanana": 578451, "file_id": 2, "md5": "b"},
                           replace=old)
        self.assertEqual(self.names(), sorted(new))   # (the old version's own part, gone with it)
        self.assertFalse(self.tree.load()["mods"][moveset]["enabled"])   # (its part kept its switch)

    def test_a_download_that_does_not_unpack_leaves_the_old_copy(self):
        old = mods.install(self.tree, self.pack(SHADOW_PARTS), SHADOW, {"gamebanana": 578451, "file_id": 1, "md5": "a"})
        empty = os.path.join(self.tmp.name, "empty")
        os.makedirs(os.path.join(empty, "readme"))
        with self.assertRaises(mods.Error):
            mods.install(self.tree, empty, SHADOW, {"gamebanana": 578451, "file_id": 2}, replace=old)
        self.assertEqual(self.names(), sorted(old))
        self.assertTrue(all(self.tree.load()["mods"][n].get("file_id") == 1 for n in old))


class SharedListMatches(unittest.TestCase):
    """A friend's list installed: the mods match the sharer's, part for part (a Shadow of two parts is not three)."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.tree = mods.Tree(os.path.join(self.tmp.name, "tree"))
        self.downloads = []
        self.real = mods.gamebanana_install

        def fake(tree, mod_id, file_id=None, progress=None, replace=(), newest_if_gone=False, info=None):
            self.downloads.append((int(mod_id), file_id))
            if info is not None:
                info.update(file_id=file_id, newer=False)
            top = make_pack(os.path.join(self.tmp.name, f"dl{len(self.downloads)}"), SHADOW_PARTS)
            return mods.install(tree, top, SHADOW, {"gamebanana": int(mod_id), "file_id": int(file_id or 9), "md5": "m",
                                                    "title": SHADOW}, replace)
        mods.gamebanana_install = fake

    def tearDown(self):
        mods.gamebanana_install = self.real
        self.tmp.cleanup()

    def write(self, rows):
        path = os.path.join(self.tmp.name, "list.json")
        with open(path, "w", encoding="utf-8") as f:
            json.dump({"format": mods.LIST_FORMAT, "version": 1, "mods": rows}, f)
        return path

    def row(self, part, enabled=True, file_id=1447744):
        return {"name": f"{SHADOW} - {part}", "enabled": enabled, "gamebanana": 578451, "file_id": file_id, "title": SHADOW}

    def test_a_pack_is_one_download_and_each_part_gets_its_own_switch(self):
        path = self.write([self.row("Moveset_ Shadow", True), self.row("Assist Trophy_ Shadow Android", False)])
        self.assertEqual(mods.plan_list(self.tree, path)["install"], [SHADOW])   # (one download, not two)
        got = mods.import_list(self.tree, path, log=lambda s: None)
        self.assertEqual(len(self.downloads), 1)
        state = self.tree.load()
        self.assertEqual(state["order"], [f"{SHADOW} - Moveset_ Shadow", f"{SHADOW} - Assist Trophy_ Shadow Android"])
        self.assertTrue(state["mods"][f"{SHADOW} - Moveset_ Shadow"]["enabled"])
        self.assertFalse(state["mods"][f"{SHADOW} - Assist Trophy_ Shadow Android"]["enabled"])
        self.assertEqual(sorted(got["installed"]), sorted(state["mods"]))

    def test_a_part_the_sharer_took_out_is_not_installed(self):
        path = self.write([self.row("Moveset_ Shadow")])
        got = mods.import_list(self.tree, path, log=lambda s: None)
        self.assertEqual(sorted(self.tree.load()["mods"]), [f"{SHADOW} - Moveset_ Shadow"])
        self.assertEqual(got["installed"], [f"{SHADOW} - Moveset_ Shadow"])

    def test_another_version_here_is_replaced_by_the_lists(self):
        # (the friend's Shadow: an older file, one folder - the list's two parts go in its place, not beside it)
        top = make_pack(os.path.join(self.tmp.name, "old"), {"{Moveset} Shadow": ["fighter/shadow/old.bin"]})
        mods.install(self.tree, top, SHADOW, {"gamebanana": 578451, "file_id": 111, "md5": "old"})
        path = self.write([self.row("Moveset_ Shadow"), self.row("Assist Trophy_ Shadow Android")])
        plan = mods.plan_list(self.tree, path)
        self.assertEqual(plan["update"], [SHADOW])
        self.assertEqual(plan["replace"], [SHADOW])
        got = mods.import_list(self.tree, path, log=lambda s: None)
        self.assertEqual(got["updated"], [SHADOW])
        self.assertEqual(sorted(self.tree.load()["mods"]), sorted([f"{SHADOW} - Moveset_ Shadow", f"{SHADOW} - Assist Trophy_ Shadow Android"]))

    def test_a_part_here_the_list_does_not_have_is_turned_off(self):
        mods.gamebanana_install(self.tree, 578451, 1447744)   # (the friend installed the whole pack themselves)
        self.downloads.clear()
        path = self.write([self.row("Moveset_ Shadow")])
        self.assertEqual(mods.plan_list(self.tree, path)["off"], [f"{SHADOW} - Assist Trophy_ Shadow Android"])
        mods.import_list(self.tree, path, log=lambda s: None)
        self.assertEqual(self.downloads, [])
        self.assertFalse(self.tree.load()["mods"][f"{SHADOW} - Assist Trophy_ Shadow Android"]["enabled"])

    def test_the_same_file_under_another_title_is_already_here(self):
        mods.gamebanana_install(self.tree, 578451, 1447744)
        self.downloads.clear()
        rows = [dict(self.row("Moveset_ Shadow"), name="Shadow (old title) - Moveset_ Shadow"),
                dict(self.row("Assist Trophy_ Shadow Android", False), name="Shadow (old title) - Assist Trophy_ Shadow Android")]
        got = mods.import_list(self.tree, self.write(rows), log=lambda s: None)
        self.assertEqual(self.downloads, [])
        self.assertEqual(len(got["already"]), 2)
        self.assertFalse(self.tree.load()["mods"][f"{SHADOW} - Assist Trophy_ Shadow Android"]["enabled"])

    def test_hdr_is_not_in_a_shared_list(self):
        make_mod(self.tree, "hdr", ["fighter/mario/a.bin"])
        make_mod(self.tree, "mine", ["ui/a.bntx"])
        path = os.path.join(self.tmp.name, "out.json")
        self.assertEqual([m["name"] for m in mods.export_list(self.tree, path)], ["mine"])


class Updates(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.tree = mods.Tree(self.tmp.name)
        self.real = mods.gamebanana_get

    def tearDown(self):
        mods.gamebanana_get = self.real
        self.tmp.cleanup()

    def page(self, files):
        mods.gamebanana_get = lambda path: ({"_aFiles": files}, None)

    def test_one_update_for_a_pack_and_an_add_on_is_not_one(self):
        for part in ("A", "B"):
            make_mod(self.tree, f"Pack - {part}", ["ui/" + part], gamebanana=5, file_id=1, file="pack_v1.zip")
        self.page([{"_idRow": 1, "_sFile": "pack_v1.zip", "_tsDateAdded": 10},
                   {"_idRow": 2, "_sFile": "pack_voice_addon.zip", "_tsDateAdded": 20}])
        self.assertEqual(mods.updates(self.tree), [])   # (only an add-on is newer)
        self.page([{"_idRow": 1, "_sFile": "pack_v1.zip", "_tsDateAdded": 10},
                   {"_idRow": 3, "_sFile": "Pack v1.2 fixed.zip", "_tsDateAdded": 30}])
        found = mods.updates(self.tree)
        self.assertEqual(len(found), 1)   # (one for the pack's two parts)
        self.assertEqual((found[0]["file_id"], found[0]["replaces"], len(found[0]["names"])), (3, 1, 2))

    def test_a_file_the_page_no_longer_lists_updates_to_its_newest_version(self):
        make_mod(self.tree, "Pack", ["ui/a"], gamebanana=5, file_id=1, file="pack_v1.zip")
        self.page([{"_idRow": 2, "_sFile": "pack_v2.zip", "_tsDateAdded": 20},
                   {"_idRow": 4, "_sFile": "other_thing.zip", "_tsDateAdded": 40}])
        self.assertEqual(mods.updates(self.tree)[0]["file_id"], 2)
