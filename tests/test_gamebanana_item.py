"""What "Browse mods" installs and removes: a sound or a tool is asked for in its own section of GameBanana, and
removing or updating a mod takes every folder that came with it. A made-up GameBanana: nothing is downloaded."""
import io
import json
import os
import sys
import tempfile
import unittest
import zipfile
from contextlib import redirect_stdout
from unittest import mock

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "tools"))
import mods  # noqa: E402
import os_mods  # noqa: E402


class Answer(io.BytesIO):
    headers = {}


class Install(unittest.TestCase):
    def install(self, item):
        """(the page asked for, what is noted about the mod)"""
        asked, noted = [], []
        data = {"_sName": "Bell", "_aFiles": [{"_idRow": 7, "_sFile": "bell.zip", "_sDownloadUrl": "https://example.invalid/bell"}]}
        with mock.patch.object(mods, "gamebanana_get", lambda path: (asked.append(path), (data, None))[1]), \
                mock.patch.object(mods.urllib.request, "urlopen", lambda *a, **k: Answer(b"zip")), \
                mock.patch.object(mods, "install", lambda tree, path, name, meta: noted.append(meta) or ["Bell"]):
            self.assertEqual(mods.gamebanana_install(None, item, "7"), ["Bell"])
        return asked[0].split("?")[0], noted[0]

    def test_a_mod(self):
        for item in (123, "123"):   # (the other callers have a number)
            page, meta = self.install(item)
            self.assertEqual(page, "/Mod/123")
            self.assertEqual(meta["gamebanana"], 123)
            self.assertNotIn("gamebanana_item", meta)

    def test_a_sound_has_a_number_of_its_own(self):
        page, meta = self.install("Sound/123")
        self.assertEqual(page, "/Sound/123")
        self.assertEqual(meta["gamebanana_item"], "Sound/123")
        self.assertNotIn("gamebanana", meta)   # (or update checks would ask for mod 123)

    def test_anything_else_is_refused(self):
        for item in ("Member/1", "../1", "Sound/", ""):
            with self.assertRaises(mods.Error):
                mods.gamebanana_install(None, item)


class Remove(unittest.TestCase):
    def test_every_folder_of_the_mod(self):
        with tempfile.TemporaryDirectory() as root:
            folder = os.path.join(root, "mods")
            state = {"Pack - One": {"gamebanana": 5}, "Pack - Two": {"gamebanana": 5}, "Other": {"gamebanana": 6},
                     "Bell": {"gamebanana_item": "Sound/5"}}
            for name in state:
                os.makedirs(os.path.join(folder, name))
            with open(os.path.join(folder, "mods.json"), "w", encoding="utf-8") as f:
                json.dump({"order": list(state), "mods": state}, f)
            with mock.patch.object(os_mods, "ROOT", root), mock.patch.object(mods, "apply"), redirect_stdout(io.StringIO()) as said:
                self.assertEqual(os_mods.main(["os_mods.py", "remove-id", "5"]), 0, said)
                self.assertEqual(sorted(n for n in os.listdir(folder) if not n.startswith("mods.json")), ["Bell", "Other"])
                self.assertEqual(os_mods.main(["os_mods.py", "remove-id", "Sound/5"]), 0)
                self.assertEqual(os_mods.main(["os_mods.py", "remove-id", "Sound/5"]), 1)
            self.assertEqual(sorted(n for n in os.listdir(folder) if not n.startswith("mods.json")), ["Other"])

    @unittest.skipIf(os.name == "nt", "a link needs rights there")
    def test_a_linked_folder_is_only_unlinked(self):
        with tempfile.TemporaryDirectory() as root:
            own, link = os.path.join(root, "own"), os.path.join(root, "link")
            os.makedirs(own)
            os.symlink(own, link)
            mods.remove_folder(link)
            self.assertEqual(os.listdir(root), ["own"])


class Update(unittest.TestCase):
    """A page with files, and the mods of it installed for real from made-up .zip files."""
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.tree = mods.Tree(temporary.name)
        os.makedirs(self.tree.mods)
        self.files = {}

    def page(self, number, name, date, *paths):
        packed = io.BytesIO()
        with zipfile.ZipFile(packed, "w") as z:
            for path in paths or ("fighter/mario/a.nutexb",):
                z.writestr(path, str(number))
        self.files[number] = ({"_idRow": number, "_sFile": name, "_tsDateAdded": date,
                               "_sDownloadUrl": f"https://example.invalid/{number}"}, packed.getvalue())

    def run_with_page(self, what):
        listed = {"_sName": "Red Suit", "_aFiles": [f for f, _ in self.files.values()]}
        with mock.patch.object(mods, "gamebanana_get", lambda path: (listed, None)), \
                mock.patch.object(mods.urllib.request, "urlopen", lambda r, **k: Answer(self.files[int(r.full_url.rsplit("/", 1)[1])][1])):
            return what()

    def test_the_newer_file_takes_the_place_of_the_older(self):
        self.page(5, "red_suit_v1.zip", 1)
        self.run_with_page(lambda: mods.gamebanana_install(self.tree, 1, 5))
        os.makedirs(os.path.join(self.tree.mods, "Last"))
        state = self.tree.load()
        state["mods"]["Red Suit"]["enabled"] = False
        self.tree.save(state)
        self.page(9, "red_suit_v1.1_3f2a1.zip", 2)
        found = self.run_with_page(lambda: mods.updates(self.tree))
        self.assertEqual([(u["name"], u["file_id"]) for u in found], [("Red Suit", 9)])
        self.assertEqual(self.run_with_page(lambda: mods.gamebanana_update(self.tree, ["Red Suit"], "9")), ["Red Suit"])
        state = self.tree.load()
        self.assertEqual(state["order"], ["Red Suit", "Last"])
        self.assertEqual((state["mods"]["Red Suit"]["file_id"], state["mods"]["Red Suit"]["enabled"]), (9, False))
        with open(os.path.join(self.tree.mods, "Red Suit", "fighter", "mario", "a.nutexb")) as f:
            self.assertEqual(f.read(), "9")
        self.assertEqual(self.run_with_page(lambda: mods.updates(self.tree)), [])

    def test_a_pack_with_other_parts(self):
        self.page(5, "pack.zip", 1, "One/fighter/mario/a.nutexb", "Two/stage/b.nutexb")
        old = self.run_with_page(lambda: mods.gamebanana_install(self.tree, 1, 5))
        self.assertEqual(old, ["Red Suit - One", "Red Suit - Two"])
        self.page(9, "pack.zip", 2, "One/fighter/mario/a.nutexb", "Three/sound/c.nutexb")
        new = self.run_with_page(lambda: mods.gamebanana_update(self.tree, old, "9"))
        self.assertEqual(sorted(new), ["Red Suit - One", "Red Suit - Three"])
        self.assertEqual(sorted(self.tree.load()["mods"]), sorted(new))

    def test_another_choice_is_not_an_update(self):
        self.page(5, "red.zip", 1)
        self.page(9, "blue.zip", 2)
        self.run_with_page(lambda: mods.gamebanana_install(self.tree, 1, 5))
        self.assertEqual(self.run_with_page(lambda: mods.updates(self.tree)), [])

    def test_a_shared_pack_keeps_its_switches_and_order(self):
        self.page(5, "pack.zip", 1, "One/fighter/mario/a.nutexb", "Two/stage/b.nutexb", "Three/sound/c.nutexb")
        self.run_with_page(lambda: mods.gamebanana_install(self.tree, 1, 5))
        state = self.tree.load()
        state["order"] = ["Red Suit - Three", "Red Suit - One", "Red Suit - Two"]
        state["mods"]["Red Suit - One"]["enabled"] = False
        self.tree.save(state)
        with tempfile.TemporaryDirectory() as away:
            listed = os.path.join(away, "list.json")
            mods.export_list(self.tree, listed)
            friend = mods.Tree(os.path.join(away, "friend"))
            os.makedirs(friend.mods)
            self.assertEqual(len(mods.plan_list(friend, listed)["install"]), 1)
            got = self.run_with_page(lambda: mods.import_list(friend, listed, log=lambda *a: None))
            self.assertEqual((len(got["installed"]), got["already"]), (3, []))
            self.assertEqual(friend.load()["order"], state["order"])
            self.assertEqual([friend.load()["mods"][n]["enabled"] for n in state["order"]], [True, False, True])
            again = mods.import_list(friend, listed, log=lambda *a: None)   # (nothing is asked for again)
            self.assertEqual((again["installed"], again["already"]), ([], state["order"]))

    def test_a_failed_download_changes_nothing(self):
        self.page(5, "red.zip", 1)
        self.run_with_page(lambda: mods.gamebanana_install(self.tree, 1, 5))
        before = self.tree.load()
        with self.assertRaises(mods.Error):
            self.run_with_page(lambda: mods.gamebanana_update(self.tree, ["Red Suit"], "77"))
        self.assertEqual(self.tree.load(), before)

    def test_names_without_their_version(self):
        for name in ("red_suit.zip", "red_suit_v1.zip", "Red Suit v1.2.7z", "red_suit_2_3f2a1.rar", "red-suit-ver3.zip"):
            self.assertEqual(mods.file_stem(name), "redsuit", name)
        self.assertNotEqual(mods.file_stem("red_suit.zip"), mods.file_stem("blue_suit.zip"))


if __name__ == "__main__":
    unittest.main()
