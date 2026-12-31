"""A folder set up already reads the game folder's .nsz as it is (its NCZ headers and metadata), without the 4 GB
plain copy in dump/nsz (tools/build_game.py find_program quick: usable_folders, the steps 4 and 7 of a set-up folder)."""
from pathlib import Path
import os
import sys
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import build_game as B  # noqa: E402
import gamefiles  # noqa: E402


class QuickLookTests(unittest.TestCase):
    def setUp(self):
        self.calls = []
        prog = {"title_id": "01006A800016E000", "path": "x.nsz", "name": "a.nca", "container": "x.nsz"}

        def scan(folder, keys, depth=2, convert_nsz=True):
            self.calls.append(convert_nsz)
            return {"contents": [prog], "unread": []}
        self.patches = [mock.patch.object(gamefiles, "scan", scan),
                        mock.patch.object(gamefiles, "summary", lambda r: []),
                        mock.patch.object(gamefiles, "pick_program", lambda c: c[0]),
                        mock.patch.object(gamefiles, "where", lambda r: r["name"]),
                        mock.patch.object(B, "log", lambda *_a, **_k: None)]
        for p in self.patches:
            p.start()

    def tearDown(self):
        for p in self.patches:
            p.stop()

    def test_quick_reads_the_nsz_as_it_is(self):
        B.find_program("g", "k", quick=True)
        self.assertEqual(self.calls, [False])

    def test_a_first_set_up_makes_the_plain_copy(self):
        B.find_program("g", "k")
        self.assertEqual(self.calls, [True])

    def test_switch_back_to_the_copy(self):
        with mock.patch.dict(os.environ, {"SSBU_NSZ_QUICK_LOOK": "0"}):
            B.find_program("g", "k", quick=True)
        self.assertEqual(self.calls, [True])


if __name__ == "__main__":
    unittest.main()
