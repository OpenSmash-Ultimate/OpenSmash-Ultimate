"""The update's own data read from the player's package where it lies (tools/update.py write_data, SSBU_UPDATE_IN_PLACE=1) against the copy
of it: the same image for the tools and for the game, another file under its name refused, and the copy still made where it has to be."""
import os
import random
import struct
import sys
import tempfile
import types
import unittest
import zlib
from unittest import mock

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, 'tools'))
sys.path.insert(0, os.path.join(ROOT, 'tests'))
import aes_ctr  # noqa: E402
import nca  # noqa: E402
import test_rom_crypt as rom  # noqa: E402
import update  # noqa: E402

BASE, SECTION, SECURE = 0x4300, 0x4000, 7   # the update's NCA in its package, its RomFS section in the NCA
END, REGIONS = 3_000_000, 700


def setUpModule():
    rom.RomCryptTests.setUpClass()


def tearDownModule():
    rom.RomCryptTests.tearDownClass()


def open_bytes(path):
    with open(path, 'rb') as f:
        return f.read()


class InPlaceTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.top, self.r = temp.name, random.Random(11)
        self.dump, self.games = os.path.join(self.top, 'install', 'dump'), os.path.join(self.top, 'games')
        self.modules = os.path.join(self.dump, 'modules')
        os.makedirs(self.modules)
        os.makedirs(self.games)
        self.base = os.path.join(self.games, 'base.bin')
        with open(self.base, 'wb') as f:
            f.write(self.r.randbytes(500_000))
        said = mock.patch.object(update, 'log', self.log)
        said.start()
        self.addCleanup(said.stop)
        self.said = []

    def log(self, msg):
        self.said.append(msg)

    def patch(self, path, encrypted=True, split=None):
        """an update's package: its data in regions with a counter each, as a BKTR section has them; two neighbours can have the same"""
        plain, key = self.r.randbytes(END + 5000), self.r.randbytes(16)
        cuts = [0, *sorted(x * 16 for x in self.r.sample(range(1, END // 16), REGIONS - 1))]
        ctr = [(at, 0, k // 2 + 3) for k, at in enumerate(cuts)]
        stored = bytearray(self.r.randbytes(BASE + SECTION))
        for (a, _, gen), b in zip(ctr, [*cuts[1:], len(plain)]):
            counter = struct.pack('>II', SECURE, gen) + ((SECTION + a) >> 4).to_bytes(8, 'big')
            stored += aes_ctr.crypt(key, counter, plain[a:b]) if encrypted else plain[a:b]
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, 'wb') as f:
            f.write(stored + self.r.randbytes(700))
        owner = types.SimpleNamespace(path=path, base=BASE, split=split, plaintext=not encrypted, body_key=key)
        return types.SimpleNamespace(nca=owner, sec=types.SimpleNamespace(nca=owner, start=SECTION, enc_type=4), secure=SECURE, ctr=ctr,
                                     cv=cuts, cend=len(plain), l6size=2_000_000, storage=lambda off, n: plain[off:off + n], plain=plain)

    def layers(self):
        """(image offset, source, offset): the base (0), the update (1) and zeros, up to the update's last byte"""
        at, out = 0, []
        while at < 2_000_000:
            src = self.r.choice([0, 1, 1, nca.LAYER_ZERO])
            size = min(self.r.randrange(1, 30_000), 2_000_000 - at)
            out.append((at, src, 0 if src == nca.LAYER_ZERO else self.r.randrange(500_000 - size if src == 0 else END - size)))
            at += size
        head = [(0, 1, 0x2000)]   # (the image's header, in the update's own data)
        return head + [(max(a, 0x1000), s, o) for a, s, o in out if a >= 0x1000]

    def write(self, patch, layers, on=True):
        with mock.patch.dict(os.environ, {'SSBU_UPDATE_IN_PLACE': '1' if on else ''}):
            return update.write_data(patch, self.base, layers, END, self.dump, True)

    def image(self, cfg):
        img = nca.RomfsImage(cfg)
        try:
            return img.read(0, img.size), img.paths
        finally:
            img.close()

    def game(self, reads=()):
        """the game's own reader on this install"""
        import subprocess
        r = subprocess.run([rom.RomCryptTests.exe, self.modules], input=''.join(f'{a} {n}\n' for a, n in reads), capture_output=True, text=True, encoding='utf-8')
        return r.returncode, r.stdout.split('\n')[:-1], r.stderr

    def header(self, patch):
        plain = bytearray(patch.plain)
        struct.pack_into('<10Q', plain, 0x2000, 0x50, 0, 0, 0x50, 64, 0, 0, 0x90, 64, 0x200)
        return bytes(plain)

    def test_the_same_image_as_from_the_copy(self):
        for encrypted in (True, False):
            with self.subTest(encrypted=encrypted):
                path = os.path.join(self.games, f'The update {encrypted}.nsp')
                patch, layers = self.patch(path, encrypted), self.layers()
                copied, paths = self.image(self.write(patch, layers, on=False))
                own = os.path.join(self.modules, 'romfs_patch.bin')
                self.assertEqual(paths, [self.base, own])
                cfg = self.write(patch, layers)
                read, paths = self.image(cfg)
                self.assertEqual(paths, [self.base, path])
                self.assertTrue(read == copied and len(read) == 2_000_000)
                self.assertEqual(len(nca.read_crypt(cfg)), 1 if encrypted else 0)
                self.assertTrue(os.path.exists(own))   # (until the data is checked)
                update.drop_copy(self.modules)
                self.assertFalse(os.path.exists(own))
                self.assertTrue(os.path.exists(path))
                os.remove(nca.crypt_file(cfg))

    def test_names_in_any_language(self):
        """(0.6.4: "Super Smash Bros.\u2122 Ultimate ....nsp" stopped the set-up on Windows, with every name that is not plain English letters)"""
        for name in ('Bros.\u2122', 'Vid\u00e9o jeux', '\u672c\u4f53', '\u0418\u0433\u0440\u044b'):
            with self.subTest(name=ascii(name)):
                path, self.base = os.path.join(self.games, name, 'update.nsp'), os.path.join(self.games, name, 'base.bin')
                patch, layers = self.patch(path), self.layers()
                with open(self.base, 'wb') as f:
                    f.write(self.r.randbytes(500_000))
                read, paths = self.image(self.write(patch, layers))
                self.assertEqual((paths, len(read)), ([self.base, path], 2_000_000))
                out, self.sec = os.path.join(self.modules, 'romfs_base.cfg'), types.SimpleNamespace(enc_type=1, start=0x200, data_off=0x40)
                with mock.patch.object(nca, 'Nca', lambda *_: types.SimpleNamespace(plaintext=True, section=lambda _: self.sec)), \
                        mock.patch.object(sys, 'argv', ['nca.py', 'romfs-cfg', self.base, '--keys', self.games, '--out', out]), \
                        mock.patch('builtins.print'):
                    nca.main()
                self.assertEqual(open_bytes(out).decode('utf-8').split(), [*f'{self.base} 576'.split()])

    @unittest.skipUnless(rom.CLANG, 'needs clang')
    def test_the_game_reads_it_and_refuses_another_file(self):
        for encrypted in (True, False):
            with self.subTest(encrypted=encrypted):
                path = os.path.join(self.games, f'game {encrypted}.nsp')
                patch, layers = self.patch(path, encrypted), self.layers()
                plain = self.header(patch)   # (a header the game accepts)
                with open(path, 'r+b') as f:
                    crypted = plain
                    if encrypted:
                        k = next(k for k in reversed(range(REGIONS)) if patch.cv[k] <= 0x2000)
                        self.assertGreaterEqual(patch.cv[k + 1], 0x2050)
                        counter = struct.pack('>II', SECURE, patch.ctr[k][2]) + ((SECTION + 0x2000) >> 4).to_bytes(8, 'big')
                        crypted = plain[:0x2000] + bytes(aes_ctr.crypt(patch.nca.body_key, counter, plain[0x2000:0x2050]))
                    f.seek(BASE + SECTION + 0x2000)
                    f.write(crypted[0x2000:0x2050])
                patch.storage = lambda off, n: plain[off:off + n]
                cfg = self.write(patch, layers)
                want, _ = self.image(cfg)
                reads = [(a, self.r.randrange(1, min(n, 2_000_000 - a) + 1)) for n in (40, 5000, 300_000) for a in self.r.sample(range(1_999_999), 100)]
                code, said, err = self.game(reads)
                self.assertEqual((code, said), (0, [f'{zlib.crc32(want[a:a + n]):08x}' for a, n in reads]))
                self.assertIn('samples of the files read in place are right', err)
                with open(path, 'rb') as f:
                    whole = f.read()
                sample = [l.split('\t') for l in nca.crypt_lines(nca.crypt_file(cfg)) if '\t=\t' in l][20]
                at = int(sample[2]) + 9
                for what, data in {'one byte changed': whole[:at] + bytes([whole[at] ^ 1]) + whole[at + 1:], 'cut short': whole[:-20_000],
                                   'another file': self.r.randbytes(len(whole))}.items():
                    with self.subTest(what):
                        with open(path, 'wb') as f:
                            f.write(data)
                        code, said, _ = self.game()
                        self.assertEqual(code, 3)
                        self.assertIn('is not the file OpenSmash was set up with any more', said[-1])
                os.remove(nca.crypt_file(cfg))

    def test_where_a_copy_is_still_made(self):
        kept = types.SimpleNamespace(take=lambda path, end: False, close=lambda: None)
        store = os.path.join(self.top, 'ryujinx', 'bis', 'user', 'Contents', 'registered', 'x.nca', '00')
        for what, path, split, on in (('off', os.path.join(self.games, 'a.nsp'), None, False), ('our own copy', os.path.join(self.dump, 'nsz', 'a.nsp'), None, True),
                                      ("an .nsz's plain parts", os.path.join(self.games, 'b.nsz'), kept, True), ("an emulator's", store, None, True)):
            with self.subTest(what):
                patch = self.patch(path, split=split)
                _, paths = self.image(self.write(patch, self.layers(), on=on))
                own = os.path.join(self.modules, 'romfs_patch.bin')
                self.assertEqual(paths[1], own)
                self.assertFalse(os.path.exists(os.path.join(self.modules, nca.CRYPT_FILE)))
                update.drop_copy(self.modules)
                self.assertTrue(os.path.exists(own))   # (it is read)

    def test_the_setting_keeps_a_copy_that_is_there_or_was_asked_for(self):
        path, own = os.path.join(self.games, 'a.nsp'), os.path.join(self.modules, 'romfs_patch.bin')
        patch, layers = self.patch(path), self.layers()

        def new():
            with mock.patch.dict(os.environ, {'SSBU_UPDATE_IN_PLACE': 'new'}):
                paths = self.image(update.write_data(patch, self.base, layers, END, self.dump, True))[1]
            update.drop_copy(self.modules)
            return paths[1]
        self.write(patch, layers, on=False)
        self.assertEqual(new(), own)   # (its player may have deleted the update's file, or be about to)
        for name in ('romfs.cfg', 'romfs_patch.bin'):
            os.remove(os.path.join(self.modules, name))
        self.assertEqual(new(), path)
        self.assertEqual(new(), path)   # (a repair)
        with mock.patch('drives.why_not', return_value='it is on a network drive'):
            self.assertEqual(new(), own)
        self.assertIn('it is on a network drive, so the update', ' '.join(self.said))
        os.remove(os.path.join(self.modules, 'romfs.cfg'))
        self.assertEqual(new(), path)
        os.remove(os.path.join(self.modules, update.VERIFY_PENDING))
        self.assertTrue(update.own_copy(self.modules, self.log))
        os.remove(os.path.join(self.modules, 'romfs.cfg'))   # (set up again: the choice stays)
        self.assertEqual(new(), own)

    def ready(self, name='a.nsp', mods=False, layers=None):
        """an install that reads the update in place, checked; mods: a mod's cfg over it, as tools/mods.py writes one"""
        patch = self.patch(os.path.join(self.games, name))
        patch.plain = self.header(patch)
        patch.storage = lambda off, n: patch.plain[off:off + n]
        self.store(patch)
        cfg = self.write(patch, layers or self.layers())
        os.remove(os.path.join(self.modules, update.VERIFY_PENDING))
        update.drop_copy(self.modules)
        if mods:
            vanilla, extra, mapped = (os.path.join(self.modules, n) for n in ('romfs_vanilla.cfg', 'mod.bin', 'romfs_mods.layers'))
            os.replace(cfg, vanilla)
            with open(vanilla, encoding='utf-8') as f:
                lines = f.read().splitlines()
            size, entries = nca.read_layers(lines[1])
            with open(extra, 'wb') as f:
                f.write(self.r.randbytes(5000))
            nca.write_layers(mapped, size + 5000, [*entries, (size, 2, 0)])
            with open(cfg, 'w', encoding='utf-8') as f:
                f.write('\n'.join(['layered', mapped, *lines[2:], extra]) + '\n')
        return patch, cfg

    def store(self, patch):
        """the package written for patch.plain as it is now"""
        with open(patch.nca.path, 'rb') as f:
            stored = bytearray(f.read(patch.nca.base + SECTION))
        for k, at in enumerate(patch.cv):
            stop = patch.cv[k + 1] if k + 1 < len(patch.cv) else patch.cend
            stored += aes_ctr.crypt(patch.nca.body_key, struct.pack('>II', SECURE, patch.ctr[k][2]) + ((SECTION + at) >> 4).to_bytes(8, 'big'), patch.plain[at:stop])
        with open(patch.nca.path, 'wb') as f:
            f.write(stored)

    def test_my_own_copy(self):
        for mods in (False, True):
            with self.subTest(mods=mods):
                patch, cfg = self.ready(mods=mods)
                was = self.image(cfg)[0]
                self.assertTrue(update.own_copy(self.modules, self.log))
                os.remove(patch.nca.path)   # (what it is for)
                now, paths = self.image(cfg)
                self.assertTrue(now == was)
                self.assertEqual(paths[1], os.path.join(self.modules, 'romfs_patch.bin'))
                self.assertEqual((nca.read_crypt(cfg), [n for n in os.listdir(self.modules) if n.endswith('.partial')]), ({}, []))
                if mods:
                    self.assertEqual(self.image(os.path.join(self.modules, 'romfs_vanilla.cfg'))[1], paths[:2])
                if rom.RomCryptTests.exe:
                    reads = [(0, 0x50), (12_345, 400_000)]
                    self.assertEqual(self.game(reads)[:2], (0, [f'{zlib.crc32(now[a:a + n]):08x}' for a, n in reads]))
                self.assertFalse(update.own_copy(self.modules, self.log))   # (asked for again)
                self.assertTrue(self.image(cfg)[0] == was)
                for name in os.listdir(self.modules):
                    os.remove(os.path.join(self.modules, name))

    def test_my_own_copy_of_an_update_in_the_games_package(self):
        """One file holds the game and its update: no copy, as the game goes on being read from it, and nothing is changed."""
        patch, cfg = self.ready()
        package = patch.nca.path
        key, plain, at = self.r.randbytes(16), self.r.randbytes(500_000), (os.path.getsize(package) + 15) // 16 * 16
        with open(package, 'r+b') as f:
            f.seek(at)
            f.write(aes_ctr.crypt(key, bytes(8) + (0).to_bytes(8, 'big'), plain))
        nca.add_crypts(os.path.join(self.modules, 'x.cfg'), package, at, at + 500_000, [])   # (its samples go with every change: written below)
        start = BASE + SECTION
        nca.add_crypts(cfg, package, at, at + 500_000, [(at, at + 500_000, at, key, bytes(8))])
        nca.add_crypts(cfg, package, start, start + END, update.patch_regions(patch, start, END), update.patch_samples(patch, start, END, update.patch_regions(patch, start, END)))
        with open(cfg, encoding='utf-8') as f:
            lines = f.read().splitlines()
        size, entries = nca.read_layers(lines[1])
        nca.write_layers(lines[1], size, [(a, s, o + at if s == 0 else o) for a, s, o in entries])
        lines[2] = package
        with open(cfg, 'w', encoding='utf-8') as f:
            f.write('\n'.join(lines) + '\n')
        was = self.image(cfg)[0]
        self.refused(cfg, was)

    def refused(self, cfg, was):
        before = {n: open_bytes(os.path.join(self.modules, n)) for n in os.listdir(self.modules)}
        with self.assertRaisesRegex(update.NoCopy, 'it has to stay'):
            update.own_copy(self.modules, self.log)
        self.assertEqual({n: open_bytes(os.path.join(self.modules, n)) for n in os.listdir(self.modules)}, before)
        self.assertTrue(self.image(cfg)[0] == was)

    def test_no_own_copy_of_a_file_that_may_hold_the_game(self):
        """The base's list names it; the base is another name of the same file; a file that can't be looked at."""
        patch, cfg = self.ready()
        was, base_cfg = self.image(cfg)[0], os.path.join(self.modules, 'romfs_base.cfg')
        link = os.path.join(self.games, 'the game.xci')
        os.link(patch.nca.path, link)
        for what, line in (('named', patch.nca.path), ('a link', link), ('not there', os.path.join(self.games, 'gone.xci'))):
            with self.subTest(what):
                with open(base_cfg, 'w', encoding='utf-8') as f:
                    f.write(f'{line}\n16\n')
                self.refused(cfg, was)
        with open(base_cfg, 'w', encoding='utf-8') as f:
            f.write(f'{self.base}\n16\n')
        self.assertTrue(update.own_copy(self.modules, self.log))

    def test_another_file_under_the_same_name(self):
        """The game refuses it; so the set-up must not call the data done, and cut short anywhere it leaves the data to be set up, never the map of
        before with the file of now. The two steps of a Repair: the base's (`romfs-cfg`), then the update's."""
        import build_game
        cfg, base_cfg = os.path.join(self.modules, 'romfs.cfg'), os.path.join(self.modules, 'romfs_base.cfg')
        path, layers = os.path.join(self.games, 'a.nsp'), self.layers()
        done = mock.patch.object(build_game, 'log', self.log)
        done.start()
        self.addCleanup(done.stop)
        for encrypted in (True, False):
            for mods in (False, True):
                old = self.patch(path, encrypted)
                was = open_bytes(path)
                new = self.patch(path, encrypted)
                new.nca.base += 0x700   # (its data at another place)
                now = open_bytes(path)
                now = self.r.randbytes(0x700) + now
                base = types.SimpleNamespace(plaintext=False, base=0, body_key=bytes(16), section=lambda k: types.SimpleNamespace(
                    enc_type=3, start=0, end=400_000, data_off=0, ctr_hi=bytes(8)))

                def write(data):
                    with open(path, 'wb') as f:
                        f.write(data)

                def base_step():
                    with mock.patch.object(nca, 'Nca', lambda *a: base), mock.patch.object(nca, 'is_plain_romfs', lambda p: False), mock.patch('builtins.print'), \
                            mock.patch.object(sys, 'argv', ['nca.py', 'romfs-cfg', self.base, '--keys', 'k', '--out', base_cfg, '--in-place']):
                        nca.main()
                real, gone, cuts = os.replace, os.remove, 0
                for step in range(1, 30):
                    write(was)
                    base_step()
                    self.write(old, layers)
                    self.assertTrue(build_game.romfs_cfg_ok(cfg))
                    if mods:
                        with open(os.path.join(self.modules, 'romfs_vanilla.cfg'), 'w', encoding='utf-8') as f:
                            f.write(open_bytes(cfg).decode())
                    write(now)
                    self.assertFalse(build_game.romfs_cfg_ok(cfg))
                    count, cut = [0], False

                    def then(do):
                        def one(*a):
                            do(*a)
                            count[0] += 1
                            if count[0] == step:
                                raise KeyboardInterrupt
                        return one
                    with self.subTest(encrypted=encrypted, mods=mods, step=step):
                        with mock.patch('os.replace', then(real)), mock.patch('os.remove', then(gone)):
                            try:
                                base_step()
                                self.write(new, layers)
                            except KeyboardInterrupt:
                                cut = True
                        for name in ('romfs.cfg', 'romfs_vanilla.cfg'):   # (there: the new data, or refused by the samples)
                            one = os.path.join(self.modules, name)
                            if os.path.exists(one) and not nca.replaced(one):
                                self.assertTrue(self.right(one, new, layers))
                        cuts += cut
                        base_step()
                        self.write(new, layers)
                        self.assertTrue(build_game.romfs_cfg_ok(cfg))
                        self.assertTrue(self.right(cfg, new, layers))
                    if not cut:
                        break
                self.assertGreaterEqual(cuts, 5 if mods else 4)
                for name in os.listdir(self.modules):
                    os.remove(os.path.join(self.modules, name))

    def right(self, cfg, patch, layers):
        """the pieces that come from the update are this package's"""
        img = nca.RomfsImage(cfg)
        try:
            ends = [a for a, _, _ in layers[1:]] + [patch.l6size]
            return all(img.read(a, min(e - a, 500)) == patch.plain[o:o + min(e - a, 500)] for (a, s, o), e in zip(layers, ends) if s == 1)
        finally:
            img.close()

    def test_a_repair_with_the_same_file_keeps_the_data(self):
        """Nothing goes when the package is the one it was: cut short, the game can still be played."""
        patch, cfg = self.ready()
        want = self.image(cfg)[0]
        nca.add_crypt(cfg, self.base, 0, 0, 0, bytes(16), bytes(8))   # (the base's step takes the samples away)
        with mock.patch('os.remove', side_effect=AssertionError('removed')):
            self.assertTrue(self.image(self.write(patch, self.layers()))[0] != want)
            self.write(patch, self.layers())

    def test_my_own_copy_killed_at_any_write(self):
        """Just before and just after each rename, with a full disk at each flush, and in the middle of the copy: the game reads the same
        data, and the next run ends the work, without a second copy where the first was whole."""
        real, sync, cuts = os.replace, os.fsync, 0
        for mods in (False, True):
            for how in ('before', 'after', 'full disk', 'while it is copied'):
                for step in range(1, 9):
                    _, cfg = self.ready(mods=mods)
                    was, count = self.image(cfg)[0], [0]

                    def hit():
                        count[0] += 1
                        return count[0] == step

                    def replace(x, y):
                        now = hit()
                        if now and how == 'before':
                            raise KeyboardInterrupt
                        real(x, y)
                        if now and how == 'after':
                            raise KeyboardInterrupt

                    def flush(f):
                        if how == 'full disk' and hit():
                            raise OSError(28, 'No space left on device')
                        sync(f)

                    def say(m):
                        if how == 'while it is copied' and hit():
                            raise KeyboardInterrupt
                    cut = False
                    with self.subTest(mods=mods, how=how, step=step):
                        with mock.patch('os.fsync', flush), mock.patch('os.replace', replace if how in ('before', 'after') else real):
                            try:
                                update.own_copy(self.modules, say)
                            except (KeyboardInterrupt, OSError):
                                cut = True
                        cuts += cut
                        self.assertTrue(self.image(cfg)[0] == was)
                        if mods:
                            nca.RomfsImage(os.path.join(self.modules, 'romfs_vanilla.cfg')).close()
                        update.own_copy(self.modules, self.log)
                        now, paths = self.image(cfg)
                        self.assertTrue(now == was)
                        self.assertEqual(paths[1], os.path.join(self.modules, 'romfs_patch.bin'))
                    for name in os.listdir(self.modules):
                        os.remove(os.path.join(self.modules, name))
                    if not cut:
                        break
        self.assertGreaterEqual(cuts, 20)

    def test_no_copy_of_the_wrong_file_or_without_room(self):
        patch, cfg = self.ready()
        with open(patch.nca.path, 'rb') as f:
            whole = f.read()
        with open(cfg, 'rb') as f:
            before = f.read()
        import shutil
        room = mock.patch.object(shutil, 'disk_usage', return_value=types.SimpleNamespace(free=END + (50 << 20)))
        with room, self.assertRaisesRegex(update.NoCopy, 'Not enough free space'):
            update.own_copy(self.modules, self.log)
        for what, data in (('another file', whole[:9] + self.r.randbytes(len(whole) - 9)), ('cut short', whole[:len(whole) // 2]), ('gone', None)):
            with self.subTest(what):
                if data is None:
                    os.remove(patch.nca.path)
                else:
                    with open(patch.nca.path, 'wb') as f:
                        f.write(data)
                with self.assertRaises(update.NoCopy):
                    update.own_copy(self.modules, self.log)
                with open(cfg, 'rb') as f:
                    self.assertEqual(f.read(), before)
                self.assertFalse(os.path.exists(os.path.join(self.modules, 'romfs_patch.bin')))

    def test_which_drives(self):
        import drives
        self.assertIsNone(drives.why_not(os.path.join(self.top, 'not there')))
        mounts = ['22 1 259:2 / / rw - ext4 /dev/nvme0n1p2 rw', '40 22 8:17 / /run/media/deck/My\\040Disk rw - ext4 /dev/sdb1 rw',
                  '41 22 0:50 / /mnt/nas rw - cifs //nas/games rw']
        self.assertEqual(drives._mount('/home/x/a.nsp', mounts), ('259:2', 'ext4'))
        self.assertEqual(drives._mount('/run/media/deck/My Disk/a.nsp', mounts), ('8:17', 'ext4'))
        self.assertEqual(drives._mount('/mnt/nas/a.nsp', mounts), ('0:50', 'cifs'))
        self.assertEqual(drives._mount('/mnt/nasty/a.nsp', mounts), ('259:2', 'ext4'))

    def test_an_old_copy_is_kept_while_anything_names_one(self):
        own, cfg, path = os.path.join(self.modules, 'romfs_patch.bin'), os.path.join(self.modules, 'romfs.cfg'), os.path.join(self.games, 'a.nsp')
        layers = os.path.join(self.modules, 'romfs.layers')
        for name in (own, path, layers):
            with open(name, 'wb') as f:
                f.write(b'x')
        for what, text in {'read': f'layered\n{layers}\n{self.base}\n{own}\n', 'read, before the folder was moved': f'layered\nX:\\old\\romfs.layers\n{self.base}\nX:\\old\\romfs_patch.bin\n',
                           'the package is gone': f'layered\n{layers}\n{self.base}\n{path}x\n', 'not layered': f'{self.base}\n0\n', 'empty': ''}.items():
            with self.subTest(what):
                with open(cfg, 'w', newline='\n') as f:
                    f.write(text)
                update.drop_copy(self.modules)
                self.assertTrue(os.path.exists(own))

    def test_killed_at_any_write(self):
        """From one way to the other, to another package, or a copy over a copy, and with a full disk: at each step that is seen on the disk, just before it and just after it,
        the data romfs.cfg names is the one of before or the new one, whole; the next set-up ends the work."""
        a, b = (self.patch(os.path.join(self.games, n + '.nsp')) for n in 'ab')
        b.plain, b.storage = a.plain, a.storage   # (the same update in another package: other keys, another place in it)
        b.nca.base = BASE + 0x700
        stored = bytearray(self.r.randbytes(b.nca.base + SECTION))
        for k, at in enumerate(b.cv):
            stop = b.cv[k + 1] if k + 1 < len(b.cv) else b.cend
            counter = struct.pack('>II', SECURE, b.ctr[k][2]) + ((SECTION + at) >> 4).to_bytes(8, 'big')
            stored += aes_ctr.crypt(b.nca.body_key, counter, b.plain[at:stop])
        with open(b.nca.path, 'wb') as f:
            f.write(stored)
        c = self.patch(os.path.join(self.games, 'c.nsp'))   # (another update)
        one, two = self.layers(), self.layers()   # (the maps differ too, so that a mixture shows)
        same = os.path.join(self.games, 'same.nsp')   # (a, then b, under one name)
        whole = {n: open_bytes(p.nca.path) for n, p in (('a', a), ('b', b))}

        def named(p, n):
            q = types.SimpleNamespace(**{**vars(p), 'nca': types.SimpleNamespace(**{**vars(p.nca), 'path': same})})
            q.sec = types.SimpleNamespace(nca=q.nca, start=SECTION, enc_type=4)

            def way(l):
                with open(same, 'wb') as f:
                    f.write(whole[n])
                return self.write(q, l)
            return way
        ways = {'a, one name': named(a, 'a'), 'b, one name': named(b, 'b'), 'copy': lambda l: self.write(a, l, on=False), 'a': lambda l: self.write(a, l), 'b': lambda l: self.write(b, l),
                'other copy': lambda l: self.write(c, l, on=False)}
        cfg, own = os.path.join(self.modules, 'romfs.cfg'), os.path.join(self.modules, 'romfs_patch.bin')
        real, sync, done, full = os.replace, os.fsync, 0, 0
        for first, then in (('a, one name', 'b, one name'), ('b, one name', 'a, one name'),
                            ('copy', 'a'), ('a', 'copy'), ('a', 'b'), ('b', 'a'), ('copy', 'other copy')):
            for how in ('before', 'after', 'full disk'):
                for step in range(1, 9):
                    ways[first](one)
                    update.drop_copy(self.modules)
                    was, count = self.image(cfg)[0], [0]

                    def replace(x, y):
                        count[0] += 1
                        if count[0] == step and how == 'before':
                            raise KeyboardInterrupt
                        real(x, y)
                        if count[0] == step:
                            raise KeyboardInterrupt

                    def no_room(f):
                        count[0] += 1
                        if count[0] == step:
                            raise OSError(28, 'No space left on device')
                        sync(f)
                    with self.subTest(first=first, then=then, step=step, how=how):
                        cut = False
                        with mock.patch('os.fsync', no_room) if how == 'full disk' else mock.patch('os.replace', replace):
                            try:
                                ways[then](two)
                            except (KeyboardInterrupt, OSError):
                                cut = True
                        now = self.image(cfg)[0] if os.path.exists(cfg) else None
                        if now is None:   # (not set up: only where one file takes the other's place)
                            self.assertTrue(cut and then in ('other copy', 'a, one name', 'b, one name'))
                        elif cut and 'one name' in then:   # (the file of before is not there any more)
                            self.assertNotEqual(now, was)
                        new = self.image(ways[then](two))[0]
                        self.assertNotEqual(was, new)
                        self.assertIn(now, (was, new, None) if cut else (new,))
                        done, full = done + cut, full + (cut and how == 'full disk')
                    if not cut:
                        break
        self.assertGreaterEqual(done, 30)
        self.assertGreaterEqual(full, 8)
        with mock.patch.object(c, 'storage', side_effect=OSError(28, 'No space left on device')), self.assertRaises(OSError):
            ways['other copy'](one)   # (while the 3.8 GB are written: nothing of before is touched)
        self.assertEqual(self.image(cfg)[0], new)
        self.assertTrue(os.path.exists(own + '.partial'))
        update.drop_copy(self.modules)
        self.assertEqual(sorted(n for n in os.listdir(self.modules) if n.endswith(('.layers', '.partial', '.bin'))), ['romfs.layers', 'romfs_patch.bin'])
        ways['a'](one)
        update.drop_copy(self.modules)
        self.assertEqual([n for n in os.listdir(self.modules) if n.endswith(('.layers', '.partial', '.bin'))], [os.path.basename(update.map_of(self.modules))])

    def test_samples_of_before_go(self):
        """Kept, they would refuse at every start a package later put under the same name."""
        path = os.path.join(self.games, 'both.nsp')
        patch, layers = self.patch(path), self.layers()

        def samples():
            return [l for l in nca.crypt_lines(os.path.join(self.modules, 'romfs.crypt')) if '\t=\t' in l]
        cfg = self.write(patch, layers)
        n = len(samples())
        self.assertGreater(n, 60)
        patch.nca.base += 0x100000   # (another package, its update at another place)
        self.write(patch, layers)
        self.assertLessEqual(len(samples()), n + 1)
        self.assertGreaterEqual(min(int(l.split('\t')[2]) for l in samples()), patch.nca.base + SECTION)
        self.write(patch, layers, on=False)
        self.assertEqual(samples(), [])
        self.write(patch, layers)
        nca.add_crypt(cfg, path, 0, 100, 0, bytes(16), bytes(8))   # (the game set up again from the same package, before the update)
        self.assertEqual(samples(), [])

    def test_a_damaged_list_is_not_begun_anew(self):
        path = os.path.join(self.games, 'a.nsp')
        patch, layers = self.patch(path), self.layers()
        name = os.path.join(self.modules, 'romfs.crypt')
        nca.add_crypt(os.path.join(self.modules, 'romfs.cfg'), self.base, 0, 100, 0, bytes(16), bytes(8))
        with open(name, 'r+b') as f:
            f.truncate(os.path.getsize(name) - 3)
        with self.assertRaises(nca.CryptDamaged):
            self.write(patch, layers)

    def test_a_damaged_list_and_repair(self):
        """romfs.crypt cut in half, then the set-up's two steps, twice, over a base that is a plain file and over one read in place. Stopped
        after any file it takes away, no cfg is left that names an encrypted file without its lines."""
        path = os.path.join(self.games, 'a.nsp')
        patch, layers = self.patch(path), self.layers()
        name, cfg, base_cfg = (os.path.join(self.modules, n) for n in ('romfs.crypt', 'romfs.cfg', 'romfs_base.cfg'))
        for plain in (True, False):
            base = types.SimpleNamespace(plaintext=plain, base=0, body_key=bytes(16), section=lambda k: types.SimpleNamespace(
                enc_type=1 if plain else 3, start=0, end=400_000, data_off=0, ctr_hi=bytes(8)))

            def repair():
                with mock.patch.object(nca, 'Nca', lambda *a: base), mock.patch.object(nca, 'is_plain_romfs', lambda p: False), mock.patch('builtins.print'), \
                        mock.patch.object(sys, 'argv', ['nca.py', 'romfs-cfg', self.base, '--keys', 'k', '--out', base_cfg, *([] if plain else ['--in-place'])]):
                    nca.main()
                nca.RomfsImage(base_cfg).close()   # (as `update.py apply` opens it)
                self.write(patch, layers)
                return self.image(cfg)[0]
            with self.subTest(plain=plain):
                want = repair()
                for _ in range(2):
                    with open(name, 'r+b') as f:
                        f.truncate(os.path.getsize(name) // 2)
                    self.assertRaises(nca.CryptDamaged, self.image, cfg)
                    self.assertTrue(repair() == want)
                    self.assertTrue(repair() == want)
                for step in range(1, 9):
                    with open(name, 'r+b') as f:
                        f.truncate(os.path.getsize(name) // 2)
                    left, real = [step], os.remove

                    def remove(p):
                        real(p)
                        left[0] -= 1
                        if not left[0]:
                            raise KeyboardInterrupt
                    with mock.patch('os.remove', remove):
                        try:
                            repair()
                        except KeyboardInterrupt:
                            pass
                    if os.path.exists(cfg):   # (then the list is there, whole or known to be damaged)
                        self.assertTrue(os.path.exists(name))
                    self.assertTrue(repair() == want)
                    if left[0] > 0:
                        break
                self.assertGreater(step, 3)

    def test_a_file_held_for_a_moment(self):
        """(Windows) A scanner has the new file open: the rename is refused, and tried again."""
        path, real, held = os.path.join(self.games, 'a.nsp'), os.replace, []

        def replace(a, b):
            if held.count(b) < 2:
                held.append(b)
                raise PermissionError(13, 'Access is denied')
            real(a, b)
        patch, layers = self.patch(path), self.layers()
        want = self.image(self.write(patch, layers))[0]
        with mock.patch('os.replace', replace), mock.patch('time.sleep'):
            self.assertTrue(self.image(self.write(patch, layers))[0] == want)
        self.assertEqual(sorted({os.path.basename(b).split('_')[0] for b in held}), ['romfs', 'romfs.cfg', 'romfs.crypt'])
        with mock.patch('os.replace', side_effect=PermissionError(13, 'Access is denied')), mock.patch('time.sleep') as slept, self.assertRaises(PermissionError):
            self.write(patch, layers)
        self.assertEqual(slept.call_count, 20)   # (and it ends, after a second)

    def test_a_block_is_found_in_the_decrypted_bytes(self):
        path = os.path.join(self.games, 'a.nsp')
        patch = self.patch(path)
        cfg = self.write(patch, self.layers())
        at = 1_234_567
        looked = types.SimpleNamespace()
        with mock.patch.object(update, 'block_size_at', lambda p, b: 0x4000), \
                mock.patch.object(update, 'block_matches', lambda p, b, data: data == patch.plain[at:at + 0x4000]):
            wanted = {5: [(100, patch.plain[at + 100:at + 100 + update.ANCHOR])]}
            self.assertEqual(update.find_blocks(looked, [self.base, path], wanted, nca.read_crypt(cfg)), {5: (1, BASE + SECTION + at)})
            self.assertEqual(update.find_blocks(looked, [self.base, path], wanted, {}), {})


if __name__ == '__main__':
    unittest.main()
