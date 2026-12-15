"""tools/nup.py: a .nup (the NX Package, unencrypted: no keys) read for the build - its packages as the game files'
records, the program's ExeFS, the game's data as a RomFS image pieced together over the .nup (romfs.cfg, layered), the
DLC. The .nup files here are made up in the test (a few bytes per file), packed as the format's SPEC.md says."""
import hashlib
import io
import json
import os
import struct
import subprocess
import sys
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "tools"))
import gamefiles  # noqa: E402
import nup  # noqa: E402
from nca import RomfsImage, romfs_entries  # noqa: E402

APP = 0x01006A800016E000
UPDATE_VERSION = 0x1F0000   # (the 13.0.5 update's title version: game_version.UPDATE_TITLE_VERSION)


def zstd(data):
    try:
        from compression.zstd import compress
        return compress(data)
    except ImportError:
        import zstandard
        return zstandard.ZstdCompressor().compress(data)


def pack(path, packages, packed=()):
    """A .nup at `path`: packages [(title id, kind, version, flags, tree)], a tree {name: bytes or {sub tree}}; the
    files named in `packed` stored zstd-compressed, the others raw."""
    dirs, files = [], []

    def add_dir(name, tree):
        i = len(dirs)
        dirs.append([name, []])
        for k in sorted(tree, key=lambda n: n.encode()):
            if isinstance(tree[k], dict):
                dirs[i][1].append(("d", add_dir(k, tree[k])))
            else:
                files.append([k, tree[k]])
                dirs[i][1].append(("f", len(files) - 1))
        return i

    recs = []
    for title, kind, version, flags, tree in packages:
        root = add_dir("", tree)
        sub = {dirs[i][0]: i for t, i in dirs[root][1] if t == "d"}
        recs.append((title, root, sub.get("exefs", 0xFFFFFFFF), sub.get("romfs", 0xFFFFFFFF), version, kind, flags))
    pool = bytearray()
    names = {}

    def s(name):
        b = name.encode()
        if b not in names:
            names[b] = len(pool)
            pool.extend(b)
        return names[b], len(b)

    children = []
    dir_recs = []
    for name, kids in dirs:
        off, ln = s(name)
        dir_recs.append(struct.pack("<IIIIQ", off, ln, len(children), len(kids), 0))
        children += [i if t == "d" else len(dirs) + i for t, i in kids]
    file_names = [s(n) for n, _d in files]
    toc_size = 0x30 + 0x40 * len(recs) + 0x18 * len(dirs) + 0x50 * len(files) + 4 * len(children) + len(pool)
    blob_off = (0x80 + toc_size + 15) & ~15
    blob, file_recs = bytearray(), []
    for (name, data), (off, ln) in zip(files, file_names):
        stored, codec = (zstd(data), 1) if name in packed else (data, 0)
        while len(blob) % 16:
            blob.append(0)
        eoff = blob_off + len(blob) if data else 0
        blob += stored if data else b""
        file_recs.append(struct.pack("<IIQQQ32sBBH", off, ln, len(data), eoff, len(stored) if data else 0,
                                     hashlib.sha256(data).digest(), codec if data else 0, 0, 0) + bytes(12))
    pool_off = toc_size - len(pool)
    toc = (struct.pack("<4sIQQQQQ", b"TOC\x01", len(recs), len(dirs), len(files), pool_off, len(pool), 0)
           + b"".join(struct.pack("<QIIIIBBHIQI", *r, 0, 0, 0, 0) + bytes(20) for r in recs)
           + b"".join(dir_recs) + b"".join(file_recs) + struct.pack(f"<{len(children)}I", *children) + bytes(pool))
    assert len(toc) == toc_size
    size = blob_off + len(blob)
    head = (b"NUP\x01" + struct.pack("<HHQQ", 0x80, 1, 0x80, toc_size) + hashlib.sha256(toc).digest()
            + struct.pack("<QQII", blob_off, size, len(recs), 0) + bytes(16) + bytes(32))
    with open(path, "wb") as f:
        f.write(head + toc + bytes(blob_off - 0x80 - toc_size) + bytes(blob))
    return path


def main_nso(tag):
    return b"NSO0" + bytes(0x3C) + hashlib.sha256(tag).digest() + bytes(0x40)


BASE = (APP, 0, 0, 0, {"exefs": {"main": main_nso(b"base"), "main.npdm": b"META", "rtld": b"r", "sdk": b"s",
                                 "subsdk0": b"u"},
                       "romfs": {"data.arc": b"BASE-ARC" * 100, "stream;": {"a.bin": b"base a", "b.bin": b"base b"},
                                 "empty.txt": b""}})
UPDATE = (APP + 0x800, 1, UPDATE_VERSION, 0, {"exefs": {"main": main_nso(b"13.0.5"), "main.npdm": b"META",
                                                       "rtld": b"r", "sdk": b"s", "subsdk0": b"u"},
                                             "romfs": {"data.arc": b"NEW-ARC!" * 300, "stream;": {"b.bin": b"new b" * 50,
                                                                                                "c.bin": b"new c"}}})
DLC = (APP + 0x1000 + 3, 2, 0x10000, 0, {"romfs": {"dlc.txt": b"dlc"}})


def image_files(cfg):
    image = RomfsImage(cfg)
    try:
        return {p: image.read(off, size) for p, off, size in romfs_entries(image)}
    finally:
        image.close()


class Nup(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.dir = Path(self.tmp.name)

    def tearDown(self):
        self.tmp.cleanup()

    def test_game_update_and_dlc_in_one(self):
        path = pack(self.dir / "game.nup", [BASE, UPDATE, DLC], packed={"c.bin", "b.bin"})
        result = nup.scan(nup.find(str(path)))
        self.assertEqual(result["unread"], [])
        program = gamefiles.pick_program(result["contents"])
        self.assertEqual((program["kind"], program["romfs"], program["version"]), ("update", "nup", UPDATE_VERSION))
        self.assertIsNone(__import__("game_version").scan_problem(program))
        self.assertIn("in a .nup, readable in place, no keys needed", " ".join(gamefiles.summary(result)))

        out = self.dir / "exefs"
        self.assertEqual(sorted(nup.extract_exefs(program, str(out))), ["main", "main.npdm", "rtld", "sdk", "subsdk0"])
        self.assertEqual((out / "main").read_bytes(), main_nso(b"13.0.5"))

        cfg = self.dir / "modules" / "romfs.cfg"
        nup.write_romfs_cfg(result["nups"], program, str(cfg), log=lambda *_: None)
        files = image_files(str(cfg))
        self.assertEqual(files, {"data.arc": b"NEW-ARC!" * 300, "empty.txt": b"", "stream;/a.bin": b"base a",
                                 "stream;/b.bin": b"new b" * 50, "stream;/c.bin": b"new c"})
        lines = cfg.read_text(encoding="utf-8").split()
        self.assertEqual(lines[0], "layered")
        self.assertIn(str(path), lines)   # (the raw files read where they are, in the .nup)
        self.assertTrue((self.dir / "modules" / nup.DATA_FILE).is_file())   # (the compressed ones unpacked once)

        aoc = self.dir / "modules" / "aoc.cfg"
        self.assertEqual(nup.write_aoc_cfg(result["contents"], APP, str(aoc)), 1)
        self.assertIn(f"3 {APP + 0x1003:016X} v1", aoc.read_text())

    def test_game_alone_and_its_update_in_a_second_nup(self):
        base = pack(self.dir / "base.nup", [BASE])
        update = pack(self.dir / "update.nup", [UPDATE[:3] + (nup.STANDALONE_UPDATE,) + UPDATE[4:]])
        alone = nup.scan(nup.find(str(base)))
        program = gamefiles.pick_program(alone["contents"])
        self.assertEqual(program["kind"], "base")
        both = nup.scan(nup.find(str(base), [str(update)]))
        program = gamefiles.pick_program(both["contents"])
        self.assertEqual(program["kind"], "update")
        cfg = self.dir / "romfs.cfg"
        nup.write_romfs_cfg(both["nups"], program, str(cfg), log=lambda *_: None)
        self.assertEqual(image_files(str(cfg))["stream;/a.bin"], b"base a")   # (the base's, under the update's)
        self.assertEqual(image_files(str(cfg))["data.arc"], b"NEW-ARC!" * 300)

    def test_the_update_without_the_game_is_refused(self):
        update = pack(self.dir / "update.nup", [UPDATE[:3] + (nup.STANDALONE_UPDATE,) + (
            {"exefs": UPDATE[4]["exefs"], "romfs": {"stream;": {"c.bin": b"new c"}}},)])
        result = nup.scan([str(update)])
        program = gamefiles.pick_program(result["contents"])
        with self.assertRaisesRegex(nup.Error, "without the game itself"):
            nup.write_romfs_cfg(result["nups"], program, str(self.dir / "romfs.cfg"), log=lambda *_: None)

    def test_found_in_the_game_folder_by_content(self):
        folder = self.dir / "games"
        (folder / "sub").mkdir(parents=True)
        pack(folder / "sub" / "Smash [01006A800016E000].nup", [BASE])
        (folder / "notes.nup").write_bytes(b"not a package")
        (folder / "game.nsp").write_bytes(b"PFS0")
        self.assertEqual([Path(p).name for p in nup.find(str(folder))], ["Smash [01006A800016E000].nup"])
        self.assertEqual(nup.find(str(folder / "game.nsp")), [])
        self.assertEqual(nup.find(str(self.dir / "nothing-here")), [])
        with self.assertRaisesRegex(nup.Error, "not a .nup"):
            nup.find(str(folder), [str(folder / "notes.nup")])

    def test_damaged_files_are_refused(self):
        path = pack(self.dir / "game.nup", [BASE, UPDATE])
        data = bytearray(path.read_bytes())
        toc = bytearray(data)
        toc[0x90] ^= 1   # (inside the table of contents)
        (self.dir / "toc.nup").write_bytes(bytes(toc))
        with self.assertRaisesRegex(nup.Error, "SHA-256"):
            nup.Nup(str(self.dir / "toc.nup"))
        (self.dir / "short.nup").write_bytes(bytes(data[:-16]))
        with self.assertRaisesRegex(nup.Error, "should be"):
            nup.Nup(str(self.dir / "short.nup"))
        at = bytes(data).index(b"NEW-ARC!")
        data[at] ^= 1   # (a file's bytes: found out when it is checked)
        (self.dir / "bytes.nup").write_bytes(bytes(data))
        result = nup.scan([str(self.dir / "bytes.nup")])
        program = gamefiles.pick_program(result["contents"])
        with self.assertRaisesRegex(nup.Error, "SHA-256"):
            nup.write_romfs_cfg(result["nups"], program, str(self.dir / "romfs.cfg"), log=lambda *_: None)
        self.assertFalse((self.dir / "romfs.cfg").exists())

    def test_names_are_never_paths(self):
        path = pack(self.dir / "game.nup", [(APP, 0, 0, 0, {"romfs": {"..": {"x": b"1"}}})])
        with nup.Nup(str(path)) as n:
            with self.assertRaises(nup.Error):
                list(n.walk(n.packages[0].romfs))

    def test_gamefiles_reads_a_nup_without_keys(self):
        path = pack(self.dir / "game.nup", [BASE, UPDATE])
        out = subprocess.run([sys.executable, str(ROOT / "tools" / "gamefiles.py"), str(path), "--json"],
                             capture_output=True, text=True, cwd=str(ROOT))
        self.assertEqual(out.returncode, 0, out.stderr)
        scan = json.loads(out.stdout)
        self.assertEqual(scan["program"]["kind"], "update")
        self.assertIsNone(scan["problem"])

    def test_build_takes_a_nup_as_the_game(self):
        import build_game
        path = pack(self.dir / "game.nup", [BASE])
        self.assertIsNone(build_game.FOLDERS["game"][2](str(path)))
        (self.dir / "other.bin").write_bytes(b"x")
        self.assertIn("not a .nup", build_game.FOLDERS["game"][2](str(self.dir / "other.bin")))
        self.assertEqual(build_game.game_nups(str(path)), [str(path)])
        with redirect_stdout(io.StringIO()):
            _path, title, rec, _result = build_game.find_nup_program([str(path)])
        self.assertEqual((title, rec["kind"]), (APP, "base"))

    def test_the_update_nup_is_remembered_for_the_next_build(self):
        """--update is saved in build_folders.txt: a rebuild without it (the launcher's, rebuild-all.ps1) reads the
        base .nup with its separate update .nup again; another game drops it; a moved update says so."""
        import build_game
        base = str(pack(self.dir / "base.nup", [BASE]))
        update = str(pack(self.dir / "update.nup", [UPDATE[:3] + (nup.STANDALONE_UPDATE,) + UPDATE[4:]]))
        saved_file = self.dir / "build_folders.txt"
        old = build_game.SAVED
        build_game.SAVED = str(saved_file)
        try:
            saved = {"game": base}
            got = build_game.game_update(update, base, None, saved)   # (the setup: --update given)
            build_game.save_update(got, build_game.game_nups(base, got), saved)
            self.assertIn(f"update={update}", saved_file.read_text())

            saved = build_game.load_saved()   # (the next build: no --update)
            got = build_game.game_update(None, base, saved["game"], saved)
            self.assertEqual(got, update)
            with redirect_stdout(io.StringIO()):
                _path, _title, rec, _result = build_game.find_nup_program(build_game.game_nups(base, got))
            self.assertEqual(rec["kind"], "update")

            whole = str(pack(self.dir / "game.nup", [BASE, UPDATE]))   # (another game: the saved update not used)
            self.assertIsNone(build_game.game_update(None, whole, saved["game"], saved))
            build_game.save_update(None, build_game.game_nups(whole), saved)
            self.assertNotIn("update=", saved_file.read_text())

            saved["update"] = str(self.dir / "moved" / "update.nup")   # (moved or deleted since)
            with self.assertRaises(build_game.Failed) as e:
                build_game.game_update(None, base, base, saved)
            self.assertIn("update .nup is not at", str(e.exception))
            self.assertIn("moved or deleted", str(e.exception))
        finally:
            build_game.SAVED = old

    def test_romfs_tables_are_linked(self):
        head, data_off, places = nup.romfs_tables({"a/x": 3, "a/y": 0, "b": 20, "a/c/z": 5})
        self.assertEqual(struct.unpack_from("<Q", head)[0], 0x50)
        self.assertEqual(struct.unpack_from("<Q", head, 0x48)[0], data_off)
        self.assertTrue(all(off % 16 == 0 for off in places.values()))

        class Image:
            start = data_off = 0
            enc_type = 1

            def read(self, off, size):
                blob = head + bytes(64)
                return blob[off:off + size]
        self.assertEqual(sorted(p for p, _o, _s in romfs_entries(Image())), ["a/c/z", "a/x", "a/y", "b"])


if __name__ == "__main__":
    unittest.main()
