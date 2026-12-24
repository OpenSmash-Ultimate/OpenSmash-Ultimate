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
            self.assertEqual(update.find_blocks(looked, [self.base, path], wanted), {})


if __name__ == '__main__':
    unittest.main()
