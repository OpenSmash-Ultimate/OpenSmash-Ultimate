"""tools/build_game.py write_romfs_cfg with "Save disk space" on: the game's data set up again in an install that has the decrypted
copy of an older version reads that copy, and in any other the game's own file. Made-up files, no game files."""
from pathlib import Path
import os
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import build_game as B  # noqa: E402
import game_version  # noqa: E402
import gamefiles  # noqa: E402

GAME = {"kind": "program", "title_id": "01006A800016E000", "size": 100, "name": "g.nca", "container": True, "path": "Game.xci", "romfs": "encrypted"}
UPDATE = {**GAME, "kind": "update", "title_id": "01006A800016E800", "name": "u.nca", "path": "Update.nsp", "romfs": "patch"}


class DataCopyStays(unittest.TestCase):
    def commands(self, program, copy=None, in_place="1", nsz=False):
        with tempfile.TemporaryDirectory() as d:
            modules = os.path.join(d, "dump", "modules")
            os.makedirs(modules)
            if copy is not None:
                Path(modules, "program-01006a800016e000.nca").write_bytes(b"x" * copy)
            # (nsz: the game was an .nsz, and is read from the plain copy of it in dump/nsz)
            game = {**GAME, "path": os.path.join(d, "dump", "nsz", "Game.nsp")} if nsz else GAME
            program = game if program is GAME else program
            ran = []
            with mock.patch.multiple(B, MODULES=modules, ROOT=d, log=lambda *_a: None, romfs_checked=lambda: True,
                                     run=lambda argv, _why, **_k: ran.append(argv)), \
                    mock.patch.object(game_version, "scan_problem", return_value=None), \
                    mock.patch.object(gamefiles, "base_program", return_value=game), \
                    mock.patch.object(gamefiles, "where", side_effect=lambda r: r["path"]), \
                    mock.patch.object(B.DataCheck, "wanted", return_value=False), \
                    mock.patch.dict(os.environ, {"SSBU_DATA_IN_PLACE": in_place or ""}):
                B.write_romfs_cfg(d, "keys", lambda: (program["path"], "", program, {"contents": []}))
            return [("decrypt" if "decrypt" in a else "in place" if "--in-place" in a else "copy" if str(a[3]).endswith("e000.nca") else "other")
                    for a in ran if a[1].endswith("nca.py")]

    def test_with_the_copy_there_it_is_read(self):
        for program in (GAME, UPDATE):
            self.assertEqual(self.commands(program, copy=100), ["copy"])

    def test_without_it_the_games_own_file_is(self):
        for program in (GAME, UPDATE):
            self.assertEqual(self.commands(program), ["in place"])
            self.assertEqual(self.commands(program, copy=99), ["in place"])   # (one cut short is none)

    def test_off_a_copy_is_made(self):
        for program in (GAME, UPDATE):
            self.assertEqual(self.commands(program, in_place="0"), ["decrypt", "copy"])
            self.assertEqual(self.commands(program, copy=100, in_place="0"), ["copy"])

    def test_off_the_plain_copy_of_an_nsz_is_read_and_no_second_one_made(self):
        for program in (GAME, UPDATE):
            self.assertEqual(self.commands(program, in_place=None), ["decrypt", "copy"])               # (an .xci: as ever)
            self.assertEqual(self.commands(program, in_place=None, nsz=True), ["in place"])
            self.assertEqual(self.commands(program, copy=100, in_place=None, nsz=True), ["copy"])      # (made already: read)
            self.assertEqual(self.commands(program, in_place="0", nsz=True), ["decrypt", "copy"])      # (by hand)


if __name__ == "__main__":
    unittest.main()
