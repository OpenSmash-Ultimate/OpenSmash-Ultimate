"""romfs.crypt, the list of a file's encrypted regions (tools/nca.py, runtime/hle_fs.c): thousands of them read right by every reader, a
damaged list refused by every reader, and one package holding the game and its update."""
import os
import random
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest
import zlib

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, 'tools'))
import aes_ctr  # noqa: E402
import cc  # noqa: E402
import nca  # noqa: E402

CLANG = sys.platform == 'win32' and (os.path.exists(cc.CLANG) or shutil.which(cc.CLANG))
MAIN = r'''
#include <windows.h>
#include <stdarg.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
typedef uint8_t u8; typedef uint32_t u32; typedef uint64_t u64;
const char *rt_data_dir; char rt_romfs_warning[400]; unsigned rt_romfs_blocks_open;
_Noreturn void rt_fatal(const char *fmt, ...) { va_list a; va_start(a, fmt); vprintf(fmt, a); printf("\n"); fflush(stdout); exit(3); }
void rb_guest_writing(void *p, u64 n) { (void)p; (void)n; }
%s
int main(int argc, char **argv) {
    unsigned long long at, n;
    rt_data_dir = argv[1];
    rom_open();
    while (scanf("%%llu %%llu", &at, &n) == 2) {
        char *p = malloc(n + 1);
        if (!rom_read(at, p, n)) printf("no\n"); else printf("%%08x\n", rom_crc32(0, p, n));
        free(p);
    }
    return 0;
}
'''


def game_part():
    """the game's own reader, cut out of its source"""
    with open(os.path.join(ROOT, 'runtime', 'hle_fs.c'), encoding='utf-8') as f:
        s = f.read()
    return s[s.index('/* ---- the RomFS ----'):s.index('static RomDir *rom_dir(u32 off)')]


class RomCryptTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.built = tempfile.TemporaryDirectory()
        cls.exe = None
        if CLANG:
            src, cls.exe = os.path.join(cls.built.name, 'rom.c'), os.path.join(cls.built.name, 'rom.exe')
            with open(src, 'w', encoding='utf-8') as f:
                f.write(MAIN % game_part())
            subprocess.run([cc.CLANG, '--target=x86_64-pc-windows-msvc', '-O2', '-w', src, cc.manifest_res(src + '.res'), '-o', cls.exe], check=True)

    @classmethod
    def tearDownClass(cls):
        cls.built.cleanup()

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.temp, self.r = temp.name, random.Random(5)
        self.cfg = os.path.join(self.temp, 'romfs.cfg')

    def package(self, count, size):
        """a file of `count` encrypted regions side by side, as an update's; its plain bytes and its lines"""
        plain = bytearray(self.r.randbytes(size))
        struct.pack_into('<10Q', plain, 0, 0x50, 0, 0, 0x50, 64, 0, 0, 0x90, 64, 0x200)
        cuts = [0, *sorted(x * 16 for x in self.r.sample(range(1, size // 16), count - 1)), size]
        stored, lines, path = bytearray(), [], os.path.join(self.temp, 'a game.nsp')
        for a, b in zip(cuts, cuts[1:]):
            key, counter = self.r.randbytes(16), self.r.randbytes(8)
            stored += aes_ctr.crypt(key, counter + (a >> 4).to_bytes(8, 'big'), bytes(plain[a:b]))
            lines.append(f'{path}\t{a}\t{b}\t0\t{key.hex()}\t{counter.hex()}')
        with open(path, 'wb') as f:
            f.write(stored)
        with open(self.cfg, 'w', newline='\n') as f:
            f.write(f'{path}\n0\n')
        self.r.shuffle(lines)
        return bytes(plain), lines

    def game(self, reads=()):
        r = subprocess.run([self.exe, self.temp], input=''.join(f'{a} {n}\n' for a, n in reads), capture_output=True, text=True, encoding='utf-8')
        return r.returncode, r.stdout.split('\n')[:-1]

    def test_thousands_of_regions(self):
        plain, lines = self.package(3000, 6_000_000)
        nca.write_crypt(nca.crypt_file(self.cfg), lines)
        reads = [(a, self.r.randrange(1, min(n, len(plain) - a) + 1)) for n in (40, 5000, 900_000) for a in self.r.sample(range(len(plain) - 1), 200)]
        img = nca.RomfsImage(self.cfg)
        self.assertTrue(img.f.regions.apart)
        for a, n in reads:
            self.assertTrue(img.read(a, n) == plain[a:a + n], (a, n))
        img.close()
        if self.exe:
            self.assertEqual(self.game(reads), (0, [f'{zlib.crc32(plain[a:a + n]):08x}' for a, n in reads]))

    def test_a_damaged_list_is_refused(self):
        plain, lines = self.package(300, 300_000)
        name = nca.crypt_file(self.cfg)
        nca.write_crypt(name, lines)
        with open(name, 'rb') as f:
            whole = f.read()
        first = whole.index(b'\n') + 1
        digit = whole.index(b'\t', first) + 1
        cases = {'cut in the middle of a line': whole[:len(whole) // 2], 'cut after a line': whole[:whole.rindex(b'\n', 0, len(whole) - 1) + 1],
                 'its first line only': whole[:first], 'one digit changed': whole[:digit] + bytes([whole[digit] ^ 1]) + whole[digit + 1:],
                 'its first line cut': whole[:first - 5] + b'\n' + whole[first:]}
        for what, data in cases.items():
            with self.subTest(what):
                with open(name, 'wb') as f:
                    f.write(data)
                with self.assertRaises(nca.CryptDamaged):
                    nca.RomfsImage(self.cfg)
                if self.exe:
                    code, said = self.game()
                    self.assertEqual(code, 3)
                    self.assertIn('romfs.crypt is damaged', said[-1])
        for what, data in {'another place, as the launcher writes it': whole.replace(b'a game.nsp', b'a game.nsp'.upper()), 'Windows line ends': whole.replace(b'\n', b'\r\n')}.items():
            with self.subTest(what):
                with open(name, 'wb') as f:
                    f.write(data)
                self.assertEqual(len(nca.crypt_lines(name)), 300)
                if self.exe:
                    self.assertEqual(self.game([(7, 200_000)]), (0, [f'{zlib.crc32(plain[7:200_007]):08x}']))

    def test_an_older_installs_list(self):
        plain, lines = self.package(3, 100_000)
        with open(nca.crypt_file(self.cfg), 'w', newline='\n') as f:
            f.write('\n'.join(lines) + '\n')
        img = nca.RomfsImage(self.cfg)
        self.assertTrue(img.read(0, 100_000) == plain)
        img.close()
        if self.exe:
            self.assertEqual(self.game([(0, 100_000)]), (0, [f'{zlib.crc32(plain):08x}']))

    def test_one_package_with_game_and_update(self):
        path, other, name = os.path.join(self.temp, 'both.xci'), os.path.join(self.temp, 'x.nca'), nca.crypt_file(self.cfg)
        def add(p, a, b):
            nca.add_crypt(self.cfg, p, a, b, 0, bytes(16), bytes(8))
            return sorted((os.path.basename(l.split('\t')[0]), *map(int, l.split('\t')[1:3])) for l in nca.crypt_lines(name))
        add(other, 0, 64)
        add(path, 0x1000, 0x2000)
        self.assertEqual(add(path, 0x2000, 0x3000), [('both.xci', 0x1000, 0x2000), ('both.xci', 0x2000, 0x3000), ('x.nca', 0, 64)])
        self.assertEqual(add(path, 0x1000, 0x2000), [('both.xci', 0x1000, 0x2000), ('both.xci', 0x2000, 0x3000), ('x.nca', 0, 64)])
        self.assertEqual(add(path, 0x1800, 0x2800), [('both.xci', 0x1800, 0x2800), ('x.nca', 0, 64)])


if __name__ == '__main__':
    unittest.main()
