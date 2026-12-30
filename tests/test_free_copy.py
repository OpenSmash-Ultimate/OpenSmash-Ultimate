"""tools/free_copy.py: an install that reads its decrypted copy of the game's data, taken to the player's own file, and the copy deleted.
A made-up game (keys, an NCA, a package) the size of a few hundred KB: every reason to leave the copy, SSBU Arena old and new, and a run
killed at each of its steps, after which the data must still read right and the next run must finish. No game files, no network."""
import json
import os
import random
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest
from concurrent.futures import ThreadPoolExecutor
from unittest import mock

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path[:0] = [os.path.join(ROOT, "tools"), os.path.join(ROOT, "tests")]
from Cryptodome.Cipher import AES  # noqa: E402

import aes_ctr  # noqa: E402
import drives  # noqa: E402
import free_copy as F  # noqa: E402
import nca as N  # noqa: E402

NAME = "base-01006a800016e000.nca"
START, DATA, SIZE = 0x4000, 0x200, 0x60000   # the RomFS section in the NCA, the image in the section, the section
KEYS = {"header_key": bytes(range(32)), "key_area_key_application_00": b"k" * 16}
OLD_LINK = "MAGIC = b'SSBUARCL'\n"
NEW_LINK = OLD_LINK + "ALSO = b'SSBUARCK'\n"
RELINK = r'''
import json, os, struct, sys
build, root = sys.argv[2:4]
if os.path.exists(os.path.join(build, "refuse")):
    print(json.dumps({"ok": False, "why": "not today"})); sys.exit(1)
with open(os.path.join(root, "dump", "modules", "romfs.cfg"), encoding="utf-8") as f:
    files = f.read().split("\n")[2:-1]
names = [os.path.abspath(p).encode() for p in files]
with open(os.path.join(build, "dump_shared", "romfs", "data.arcl"), "wb") as f:
    f.write(b"SSBUARCK" + struct.pack("<QII", 9, len(names), 0) + b"".join(struct.pack("<QQI", 1, 1, len(n)) + n for n in names))
print(json.dumps({"ok": True}))
'''


def xts_encrypt(key32, data):
    k1, k2, out = AES.new(key32[:16], AES.MODE_ECB), AES.new(key32[16:], AES.MODE_ECB), bytearray()
    for s in range(len(data) // 0x200):
        t = int.from_bytes(k2.encrypt(s.to_bytes(16, "big")), "little")
        for b in range(s * 0x200, (s + 1) * 0x200, 16):
            c = k1.encrypt((int.from_bytes(data[b:b + 16], "little") ^ t).to_bytes(16, "little"))
            out += (int.from_bytes(c, "little") ^ t).to_bytes(16, "little")
            t <<= 1
            if t >> 128:
                t = t & (1 << 128) - 1 ^ 0x87
    return bytes(out)


def make_nca(image, key=b"b" * 16, counter=b"c" * 8):
    """An encrypted program NCA with this RomFS image."""
    head = bytearray(0xC00)
    head[0x200:0x204], head[0x205] = b"NCA3", 0
    struct.pack_into("<QQ", head, 0x208, START + SIZE, 0x01006A800016E000)
    struct.pack_into("<II", head, 0x240, START // 0x200, (START + SIZE) // 0x200)
    head[0x300:0x340] = AES.new(KEYS["key_area_key_application_00"], AES.MODE_ECB).encrypt(b"\0" * 32 + key + b"\0" * 16)
    head[0x402:0x405] = bytes([0, 3, 3])
    struct.pack_into("<QQ", head, 0x400 + 0x18 + 5 * 0x18, DATA, len(image))
    head[0x540:0x548] = counter[::-1]
    section = (b"\7" * DATA + image).ljust(SIZE, b"\0")
    return xts_encrypt(KEYS["header_key"], bytes(head)) + bytes(START - 0xC00) + bytes(aes_ctr.crypt(key, counter + (START >> 4).to_bytes(8, "big"), section))


def make_nsp(path, nca_bytes, before=b"x" * 0x1230):
    """A package with the NCA after another file."""
    names = [("a.txt", before), ("0" * 32 + ".nca", nca_bytes)]
    strings, table, at = b"", b"", 0
    for name, data in names:
        table += struct.pack("<QQII", at, len(data), len(strings), 0)
        strings, at = strings + name.encode() + b"\0", at + len(data)
    with open(path, "wb") as f:
        f.write(b"PFS0" + struct.pack("<III", len(names), len(strings), 0) + table + strings + before + nca_bytes)


class Install:
    """An install as 0.6.3 left it: the copy by tools/nca.py decrypt, romfs_base.cfg, the update's data, the map and romfs.cfg."""

    def __init__(self, top, layered=True, mods=False):
        r = random.Random(4)
        self.root, self.games, self.keys = (os.path.join(top, n) for n in ("Open Smash", "My Gamés", "keys"))
        self.modules = os.path.join(self.root, "dump", "modules")
        for d in (self.modules, self.games, self.keys, os.path.join(self.root, "config"), os.path.join(self.root, "build")):
            os.makedirs(d)
        with open(os.path.join(self.keys, "prod.keys"), "w") as f:
            f.writelines(f"{k} = {v.hex()}\n" for k, v in KEYS.items())
        with open(os.path.join(self.root, "dump", "build_folders.txt"), "w", encoding="utf-8") as f:
            f.write(f"game={self.games}\nkeys={self.keys}\n")
        image = struct.pack("<Q", 0x50) + bytes(0x48) + r.randbytes(SIZE - DATA - 0x1050)
        self.game, self.copy = os.path.join(self.games, "The Game.nsp"), os.path.join(self.modules, NAME)
        self.nca = make_nca(image)
        make_nsp(self.game, self.nca)
        with open(os.path.join(self.keys, "one.nca"), "wb") as f:
            f.write(self.nca)
        one = N.Nca(f.name, self.keys)
        with open(os.devnull, "w") as null, mock.patch.object(sys, "stderr", null):
            N.decrypt_nca(one, self.copy)
        one.f.close()
        os.remove(f.name)
        plain = f"{self.copy}\n{START + DATA}\n"
        self.write("romfs_base.cfg", plain)
        if not layered:
            os.remove(os.path.join(self.modules, "romfs_base.cfg"))
            self.write("romfs.cfg", plain)
        else:
            patch, self.map = os.path.join(self.modules, "romfs_patch.bin"), os.path.join(self.modules, "romfs.layers")
            with open(patch, "wb") as f:
                f.write(r.randbytes(200_000))
            entries, at = [(0, 0, START + DATA)], 0x1000
            while at < 300_000:
                src = r.choice([0, 0, 1, N.LAYER_ZERO])
                entries.append((at, src, 0 if src == N.LAYER_ZERO else r.randrange(150_000) + (START if src == 0 else 0)))
                at += r.randrange(500, 9000)
            N.write_layers(self.map, 301_000, entries)
            self.write("romfs.cfg", f"layered\n{self.map}\n{self.copy}\n{patch}\n")
            if mods:
                shutil.copyfile(self.path("romfs.cfg"), self.path("romfs_vanilla.cfg"))
                extra, its = os.path.join(self.modules, "overlay.bin"), self.path("romfs_mods.layers")
                with open(extra, "wb") as f:
                    f.write(b"mod!" * 5000)
                N.write_layers(its, 311_000, [*entries, (301_000, 2, 8)])
                self.write("romfs.cfg", f"layered\n{its}\n{self.copy}\n{patch}\n{extra}\n")
        self.before = self.images()

    def path(self, name):
        return os.path.join(self.modules, name)

    def write(self, name, text):
        with open(self.path(name), "w", encoding="utf-8", newline="\n") as f:
            f.write(text)

    def images(self):
        """What each cfg reads, whole."""
        out = {}
        for name in F.CFGS:
            if os.path.exists(self.path(name)):
                image = N.RomfsImage(self.path(name))
                out[name] = image.read(0, SIZE - DATA if image.entries is None else image.size)
                image.close()
        return out

    def arena(self, link):
        """SSBU Arena beside it, its link reading the copy."""
        folder = os.path.join(os.path.dirname(self.root), "SSBU Arena")
        shared = os.path.join(folder, "build", "dump_shared")
        for d in (os.path.join(shared, "romfs"), os.path.join(folder, "scripts"), os.path.join(folder, "tools", "nro")):
            os.makedirs(d)
        name = self.copy.encode()
        for path, data in ((os.path.join(shared, "romfs", "data.arcl"), b"SSBUARCL" + struct.pack("<QII", 9, 1, 0) + struct.pack("<QQI", 1, 1, len(name)) + name),
                           (os.path.join(shared, "shared_from.json"), json.dumps({"root": self.root}).encode()),
                           (os.path.join(folder, "build", "python_path.txt"), sys.executable.encode()),
                           (os.path.join(folder, "scripts", "shared_gamedata.py"), RELINK.encode()),
                           (os.path.join(folder, "tools", "nro", "arc_file.py"), link.encode())):
            with open(path, "wb") as f:
                f.write(data)
        return folder


def stand_ins(install, starts=lambda _root: ""):
    """The game, the PC's drives and the setting, as the tests need them."""
    return [mock.patch.object(F, "starts", starts), mock.patch.object(F, "playing", lambda _root: False), mock.patch.object(F, "PAUSE", 0.01),
            mock.patch.object(F, "PIECE", 0x30000), mock.patch.object(drives, "not_sure", lambda _path: None),
            mock.patch.object(F.build_game, "log", lambda *_a: None), mock.patch.object(F.update, "log", lambda *_a: None),
            mock.patch.dict(os.environ, {"OPENSMASH_ARENA_INSTALL_PATH_FILE": os.path.join(install.root, "none"), "OPENSMASH_SAVE_DISK_DEFAULT": "",
                                         "OPENSMASH_FREE_COPY": ""})]


class Base(unittest.TestCase):
    def install(self, **how):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.it = Install(os.path.realpath(temp.name), **how)
        for one in stand_ins(self.it):
            one.start()
            self.addCleanup(one.stop)
        return self.it

    def left(self):
        """The files beside the cfgs, with their bytes."""
        return {n: F.open_bytes(self.it.path(n)) for n in os.listdir(self.it.modules)}

    def gone(self, it, said):
        self.assertEqual(said, {"state": "done", "freed": said["freed"], "file": it.game})
        self.assertGreater(said["freed"], 0)
        self.assertFalse(os.path.exists(it.copy))
        self.assertEqual({k: v for k, v in it.images().items() if k in it.before}, it.before)
        self.assertEqual([n for n in os.listdir(it.modules) if n.endswith((".partial", F.BEFORE, ".look", ".was"))], [])
        self.assertTrue(os.path.exists(it.game))
        self.assertEqual(F.run(it.root), {"state": "nothing"})


class Freed(Base):
    def test_the_players_file_is_read_and_the_copy_goes(self):
        for how in ({}, {"layered": False}, {"mods": True}):
            with self.subTest(how):
                it = self.install(**how)
                self.gone(it, F.run(it.root))
                self.assertEqual(F.lines_of(F.read_text(it.path("romfs.cfg"))).count(it.game), 1)
                if how.get("mods"):   # (tools/mods.py knows by the name of the map that mods are on)
                    self.assertIn("romfs_mods.layers", F.read_text(it.path("romfs.cfg")))
                    self.assertNotIn("romfs_mods.layers", F.read_text(it.path("romfs_vanilla.cfg")))

    def test_the_games_own_reader_reads_the_same(self):
        import test_rom_crypt as rom
        rom.RomCryptTests.setUpClass()
        self.addCleanup(rom.RomCryptTests.tearDownClass)
        if not rom.RomCryptTests.exe:
            self.skipTest("needs clang on Windows")
        it = self.install()

        def read():
            pieces = "".join(f"{at} 1000\n" for at in range(0, 300_000, 3001))
            return subprocess.run([rom.RomCryptTests.exe, it.modules], input=pieces, capture_output=True, text=True, check=True).stdout
        before = read()
        self.gone(it, F.run(it.root))
        self.assertEqual(read(), before)

    def test_as_a_new_install_would_name_it(self):
        it = self.install(layered=False)
        F.run(it.root)
        mine, fresh = self.left(), os.path.join(it.root, "fresh", "romfs.cfg")
        subprocess.run([sys.executable, os.path.join(ROOT, "tools", "nca.py"), "romfs-cfg", it.game, "--inner", "0" * 32 + ".nca", "--keys", it.keys,
                        "--out", fresh, "--in-place"], check=True, capture_output=True, env=dict(os.environ, PYTHONUTF8="1"))
        for name in ("romfs.cfg", "romfs.crypt"):
            self.assertEqual(F.open_bytes(os.path.join(os.path.dirname(fresh), name)).replace(b"\r\n", b"\n"), mine[name])

    def test_other_lines_of_romfs_crypt_stay(self):
        it = self.install()
        other = os.path.join(it.games, "Update.nsp") + "\t16\t32\t0\t" + "0" * 32 + "\t" + "0" * 16
        stale = it.game + "\t0\t999999\t0\t" + "1" * 32 + "\t" + "1" * 16   # (a file that had this name before: nothing reads it)
        N.write_crypt(it.path("romfs.crypt"), [other, stale])
        self.gone(it, F.run(it.root))
        lines = N.crypt_lines(it.path("romfs.crypt"))
        self.assertIn(other, lines)
        self.assertNotIn(stale, lines)
        self.assertEqual(len(lines), 2)

    def test_a_decryption_cut_short(self):
        it = self.install()
        self.gone(it, F.run(it.root))
        with open(it.copy + ".partial", "wb") as f:
            f.write(b"x" * 50_000)
        self.assertEqual(F.run(it.root)["state"], "done")
        self.assertFalse(os.path.exists(it.copy + ".partial"))

    @unittest.skipUnless(os.name == "nt", "Windows' code page")
    def test_a_cfg_in_windows_own_code_page(self):
        it = self.install(layered=False)
        moved = os.path.join(os.path.dirname(it.root), "Pokémon")
        try:
            "é".encode("mbcs", "strict")
        except UnicodeEncodeError:
            self.skipTest("no é in this PC's code page")
        os.rename(it.root, moved)
        it.root, it.modules = moved, os.path.join(moved, "dump", "modules")
        it.copy = it.path(NAME)
        with open(it.path("romfs.cfg"), "wb") as f:
            f.write(f"{it.copy}\r\n{START + DATA}\r\n".encode("mbcs"))
        self.gone(it, F.run(it.root))

    def test_a_moved_install(self):
        it = self.install()
        moved = it.root + " 2"
        os.rename(it.root, moved)
        it.root, it.modules = moved, os.path.join(moved, "dump", "modules")
        it.copy = it.path(NAME)
        self.gone(it, F.run(it.root))


class Stays(Base):
    """The copy stays, and the cfgs are to the byte what they were."""

    def kept(self, why, it=None, **how):
        it = it or self.install(**how)
        before, dates = self.left(), {n: os.stat(it.path(n)).st_mtime_ns for n in F.CFGS if os.path.exists(it.path(n))}
        said = F.run(it.root, how.get("arena", ()))
        self.assertEqual((said["state"], said.get("why")), ("kept", why))
        self.assertEqual(self.left(), before)
        self.assertEqual({n: os.stat(it.path(n)).st_mtime_ns for n in dates}, dates)   # (SSBU Arena's link goes by them)
        self.assertEqual(F.read_state(it.root)["why"], why)
        return said

    def later(self, it):
        before = self.left()
        with self.assertRaises(F.Later):
            F.run(it.root)
        self.assertEqual(self.left(), before)

    def test_the_setting_off(self):
        it = self.install()
        before = self.left()
        with open(os.path.join(it.root, "config", "save_disk.txt"), "w") as f:
            f.write("off\n")
        self.assertEqual(F.run(it.root), {"state": "nothing"})
        os.remove(f.name)
        with mock.patch.dict(os.environ, {"OPENSMASH_FREE_COPY": "0"}):
            self.assertEqual(F.run(it.root), {"state": "nothing"})
        self.assertEqual(self.left(), before)

    def test_the_players_file(self):
        it = self.install()
        away = it.game + ".away"
        os.rename(it.game, away)
        self.kept("no_file", it)
        shutil.copyfile(away, it.game[:-4] + ".nsz")   # (compressed: not read in place, whatever is in it)
        self.kept("compressed", it)
        os.remove(it.game[:-4] + ".nsz")
        with open(away, "rb") as f, open(it.game, "wb") as out:
            out.write(f.read()[:-0x1000])
        self.kept("cut", it)
        os.remove(it.game)
        os.makedirs(os.path.join(it.modules, "sub"))
        self.assertFalse(os.path.exists(it.game))
        os.rmdir(os.path.join(it.modules, "sub"))
        os.rename(away, it.game)
        with mock.patch.object(drives, "not_sure", lambda _path: "it is on a network drive"):
            self.kept("drive", it)
        with mock.patch.object(F.gamefiles, "emulator_store", lambda _folder: "ryujinx"):
            self.kept("emulator", it)
        os.rename(it.keys, it.keys + "2")
        self.kept("keys", it)
        os.rename(it.keys + "2", it.keys)
        shutil.rmtree(it.games)
        self.kept("no_file", it)

    def test_another_byte(self):
        it = self.install()
        data = F.open_bytes(it.game)
        with open(it.game, "wb") as f:   # (in the last piece of the game's data)
            f.write(data[:-5] + bytes([data[-5] ^ 1]) + data[-4:])
        self.kept("different", it)
        with mock.patch.object(F, "compare", side_effect=AssertionError("compared again")):   # (not every start of the launcher)
            self.kept("different", it)
        make_nsp(it.game, it.nca)
        self.gone(it, F.run(it.root))

    def test_a_game_that_does_not_start(self):
        for how in ({}, {"layered": False}, {"mods": True}):
            with self.subTest(how):
                it = self.install(**how)
                with mock.patch.object(F, "starts", lambda _root: "no save after 300 s"):
                    self.kept("start", it)
                with mock.patch.object(F, "starts", side_effect=AssertionError("tried again")):
                    self.kept("start", it)
                with mock.patch.object(F, "version", lambda: "the next one"):
                    self.gone(it, F.run(it.root))

    def test_what_is_not_ours(self):
        it = self.install()
        it.write("mine.cfg", f"{it.copy}\n0\n")
        self.kept("other", it)
        os.remove(it.path("mine.cfg"))
        os.link(it.copy, os.path.join(it.games, "a second name.nca"))
        self.kept("other", it)
        os.remove(os.path.join(it.games, "a second name.nca"))
        lines = N.write_crypt(it.path("romfs.crypt"), ["x\t0\t16\t0\t" + "0" * 32 + "\t" + "0" * 16]) or F.open_bytes(it.path("romfs.crypt"))
        with open(it.path("romfs.crypt"), "wb") as f:
            f.write(lines.replace(b"16", b"17"))
        self.later(it)
        os.remove(it.path("romfs.crypt"))
        self.gone(it, F.run(it.root))

    def test_a_link_in_the_copys_place(self):
        it = self.install()
        real = os.path.join(it.games, "real.bin")
        os.rename(it.copy, real)
        try:
            os.symlink(real, it.copy)
        except OSError:
            self.skipTest("this account may not make links")
        self.assertEqual(F.run(it.root)["why"], "other")
        self.assertTrue(os.path.exists(real))

    @unittest.skipUnless(os.name == "nt", "junctions")
    def test_modules_behind_a_junction(self):
        it = self.install()
        real = os.path.join(it.games, "elsewhere")
        os.rename(it.modules, real)
        subprocess.run(["cmd", "/c", "mklink", "/J", it.modules, real], check=True, capture_output=True)
        try:
            self.assertEqual(F.run(it.root), {"state": "nothing"})
            self.assertTrue(os.path.exists(os.path.join(real, NAME)))
        finally:
            os.rmdir(it.modules)

    @unittest.skipUnless(os.name == "nt", "junctions")
    def test_dump_moved_to_another_drive(self):
        """tools/data_location.py: the player's own choice, still this install's folder."""
        it = self.install()
        dump, real = os.path.join(it.root, "dump"), os.path.join(os.path.dirname(it.root), "Big drive")
        os.rename(dump, real)
        subprocess.run(["cmd", "/c", "mklink", "/J", dump, real], check=True, capture_output=True)
        try:
            self.gone(it, F.run(it.root))
        finally:
            os.rmdir(dump)

    def test_not_now(self):
        it = self.install()
        with mock.patch.object(F, "playing", lambda _root: True):
            self.later(it)
        it.write(F.update.VERIFY_PENDING, "x")
        self.later(it)
        os.remove(it.path(F.update.VERIFY_PENDING))
        with open(it.copy, "rb"):   # (the game, or SSBU Arena, reads it)
            if os.name == "nt" or sys.platform == "linux":
                self.later(it)
        with F.alone(it.root):
            self.later(it)
        self.gone(it, F.run(it.root))

    def test_a_program_opens_it_at_the_last_moment(self):
        it = self.install()
        looks = iter([False])
        with mock.patch.object(F, "held", lambda _path: next(looks, True)):
            with self.assertRaises(F.Later):
                F.run(it.root)
        self.assertTrue(os.path.exists(it.copy))
        self.assertEqual({k: v for k, v in it.images().items() if k in it.before}, it.before)
        with mock.patch.object(F, "starts", side_effect=AssertionError("proved already")):
            self.gone(it, F.run(it.root))


class WithArena(Base):
    def test_an_old_one_keeps_the_copy(self):
        it = self.install()
        folder, before = it.arena(OLD_LINK), self.left()
        with mock.patch.object(F, "compare", side_effect=AssertionError("compared")):
            said = F.run(it.root, [folder])
        self.assertEqual(said, {"state": "kept", "why": "arena_old", "detail": folder})
        self.assertEqual(self.left(), before)
        with open(os.path.join(folder, "tools", "nro", "arc_file.py"), "w") as f:   # (updated: the next start of the launcher frees it)
            f.write(NEW_LINK)
        self.gone(it, F.run(it.root, [folder]))
        self.assertFalse(any(F.same(p, it.copy) for p in F.Arena(folder).sources()))

    def test_one_that_does_not_go_along(self):
        it = self.install()
        folder, before = it.arena(NEW_LINK), self.left()
        with open(os.path.join(folder, "build", "refuse"), "w"):
            pass
        link = F.open_bytes(os.path.join(folder, "build", "dump_shared", "romfs", "data.arcl"))
        dates = os.stat(it.path("romfs.cfg")).st_mtime_ns
        said = F.run(it.root, [folder])
        self.assertEqual((said["why"], said["detail"]), ("arena", "not today"))
        self.assertEqual((self.left(), os.stat(it.path("romfs.cfg")).st_mtime_ns), (before, dates))
        self.assertEqual(F.open_bytes(os.path.join(folder, "build", "dump_shared", "romfs", "data.arcl")), link)

    def test_one_with_its_own_data(self):
        it = self.install()
        folder = it.arena(OLD_LINK)
        shutil.rmtree(os.path.join(folder, "build", "dump_shared"))
        self.gone(it, F.run(it.root, [folder]))

    def test_found_without_the_launcher(self):
        it = self.install()
        folder, said = it.arena(OLD_LINK), os.path.join(it.root, "install_path.txt")
        with open(said, "w", encoding="utf-8") as f:
            f.write(folder + "\n")
        with mock.patch.dict(os.environ, {"OPENSMASH_ARENA_INSTALL_PATH_FILE": said}):
            self.assertEqual(F.run(it.root)["why"], "arena_old")


class Killed(unittest.TestCase):
    """The process ended at each step, as a power cut or the Task Manager would (os._exit: nothing of it runs any more)."""

    def child(self, top, at, *how):
        r = subprocess.run([sys.executable, os.path.abspath(__file__), "--child", top, str(at), *how], capture_output=True, text=True)
        self.assertIn(r.returncode, (0, 9), r.stderr)
        return r.returncode, r.stdout.strip().splitlines()[-1]

    def one(self, top, it, at, how):
        """Killed at step `at`, whose name it returns; then a run that nothing stops."""
        code, name = self.child(top, at, *how)
        self.assertEqual(code, 9, name)
        self.assertEqual({k: v for k, v in it.images().items() if k in it.before}, it.before, name)   # (the game starts all the same)
        self.assertTrue(os.path.exists(it.game))
        code, _ = self.child(top, 0, *(h for h in how if h != "fail"))
        self.assertEqual(code, 0, name)
        self.assertEqual({k: v for k, v in it.images().items() if k in it.before}, it.before, name)
        self.assertFalse(os.path.exists(it.copy), name)
        self.assertEqual(F.read_state(it.root)["state"], "done", name)
        self.assertGreater(F.read_state(it.root)["freed"], 0, name)
        self.assertEqual([n for n in os.listdir(it.modules) if n.endswith((".partial", F.BEFORE, ".look", ".was"))], [], name)
        return name

    def each(self, must, *how, **made):
        with tempfile.TemporaryDirectory() as d, ThreadPoolExecutor(6) as pool:
            def new(k):
                top = os.path.join(os.path.realpath(d), str(k))
                it = Install(top, **made)
                if "arena" in how:
                    it.arena(NEW_LINK)
                return top, it
            steps = int(self.child(new(0)[0], 0, *how)[1])   # (how many there are)
            installs = [new(k) for k in range(1, steps + 1)]
            names = list(pool.map(lambda k: self.one(*installs[k - 1], k, how), range(1, steps + 1)))
            for name in must:
                self.assertIn(name, names)

    def test_with_mods_and_arena(self):
        self.each(["crypt", "maps", "wrote romfs_base.cfg", "wrote romfs_vanilla.cfg", "wrote romfs.cfg", "switched", "proved", "relinked", "deleting", "deleted"],
                  "arena", mods=True)

    def test_one_file(self):
        self.each(["crypt", "wrote romfs.cfg", "deleting", "deleted"], layered=False)

    def test_on_the_way_back(self):
        """the game did not start with the player's file: killed while the cfgs are put back"""
        self.each(["switched", "undid romfs.cfg", "undid romfs_vanilla.cfg", "undid romfs_base.cfg"], "fail", mods=True)


class Starts(Base):
    """The test start of the game, with a stand-in for it."""

    def start(self, body):
        it = self.install()
        script, game = os.path.join(it.root, "game.py"), os.path.join(it.root, "game.cmd" if os.name == "nt" else "game.sh")
        with open(script, "w", encoding="utf-8") as f:
            f.write("import os, sys, time\ndata = os.environ['SSBU_DATA_ROOT']\nassert os.environ['SSBU_HEADLESS'] == '1' and 'SSBU_ODD' not in os.environ\n" + body)
        with open(game, "w") as f:
            f.write(f'@"{sys.executable}" "{script}"\n' if os.name == "nt" else f'#!/bin/sh\nexec "{sys.executable}" "{script}"\n')
        os.chmod(game, 0o755)
        mock.patch.stopall()
        with mock.patch.object(F, "game_program", lambda _root: game), mock.patch.object(F, "PATIENCE", 6.0), mock.patch.dict(os.environ, {"SSBU_ODD": "1"}):
            why = F.starts(it.root)
        self.assertFalse(os.path.exists(os.path.join(it.root, "build", "free_copy_test")))
        return why

    SAVES = f"d = os.path.join(data, 'save', 'u', 'save_data'); os.makedirs(d); open(os.path.join(d, 'system_data.bin'), 'wb').write(bytes({F.SAVE_SIZE}))\n"
    SAYS = "print('[fs] RomFS: 1 encrypted region of the game\\'s own file read in place, decrypted as read (x)', flush=True)\n"

    def test_it_reads_and_saves(self):
        self.assertEqual(self.start(self.SAYS + self.SAVES + "time.sleep(60)\n"), "")

    def test_it_reads_something_else(self):
        self.assertIn("did not read", self.start(self.SAVES + "time.sleep(60)\n"))

    def test_it_ends(self):
        self.assertIn("ended first (exit 3)", self.start(self.SAYS + "sys.exit(3)\n"))

    def test_it_hangs(self):
        self.assertIn("no save", self.start(self.SAYS + "time.sleep(60)\n"))

    def test_the_line_is_the_games(self):
        with open(os.path.join(ROOT, "runtime", "hle_fs.c"), encoding="utf-8") as f:
            self.assertIn('"[fs] RomFS: %u encrypted region%s of the game\'s own file read in place', f.read())


class Drives(unittest.TestCase):
    def test_a_disk_inside_a_linux_pc(self):
        with tempfile.TemporaryDirectory() as d:
            def disk(name, removable, under=()):
                folder = os.path.join(d, "class", name)
                os.makedirs(os.path.join(folder, "slaves"))
                for u in under:
                    os.makedirs(os.path.join(folder, "slaves", u))
                with open(os.path.join(folder, "removable"), "w") as f:
                    f.write(removable)
            disk("sda", "0")
            disk("sdb", "1")
            disk("dm-0", "0", ["sda"])
            disk("dm-1", "0", ["sdb"])

            def inside(system, source):
                mounts = os.path.join(d, "mounts")
                with open(mounts, "w") as f:
                    f.write(f"1 0 0:5 / / rw - {system} {source} rw\n")
                with mock.patch.object(os.path, "realpath", lambda p, **_k: p), mock.patch.object(drives, "_mount", lambda _p, _l: ("0:5", system)):
                    return drives._inside_linux("/x", mounts, os.path.join(d, "class"))
            self.assertTrue(inside("ext4", "/dev/sda"))
            self.assertTrue(inside("btrfs", "/dev/dm-0"))
            for system, source in (("ext4", "/dev/sdb"), ("btrfs", "/dev/dm-1"), ("nfs4", "pc:/x"), ("overlay", "overlay"), ("ext4", "/dev/none")):
                self.assertFalse(inside(system, source), (system, source))

    def test_what_cannot_be_told_is_none(self):
        with mock.patch.object(drives, "why_not", lambda _p: None):
            for name in ("_bus", "_inside_linux", "_inside_mac"):
                mock.patch.object(drives, name, lambda *_a: None).start()
            self.addCleanup(mock.patch.stopall)
            self.assertEqual(drives.not_sure(__file__), drives.UNKNOWN)


def child(top, at, how):
    """The tool on the install in `top`, killed at its step number `at` (0: not at all; says how many there were)."""
    it = Install.__new__(Install)
    it.root = os.path.join(top, "Open Smash")
    for one in stand_ins(it, lambda _root: "it does not start" if "fail" in how else ""):
        one.start()
    count = [0]

    def step(name):
        count[0] += 1
        if count[0] == at:
            print(name, flush=True)
            os._exit(9)
    F.step = step
    said = F.run(it.root, [os.path.join(top, "SSBU Arena")] if "arena" in how else [])
    print(said, count[0], sep="\n")
    return 0 if said["state"] == ("kept" if "fail" in how else "done") else 1


if __name__ == "__main__":
    if sys.argv[1:2] == ["--child"]:
        sys.exit(child(sys.argv[2], int(sys.argv[3]), sys.argv[4:]))
    unittest.main()
