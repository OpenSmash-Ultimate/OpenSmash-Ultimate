"""The game's own reader (runtime/hle_fs.c rom_crypt_open, rom_src_read) against each list the launcher's Relink can leave behind
(OpenSmash.Core/GameSource.cs), and against lists that are wrong: the game's data is read right, or refused with a message. Never
encrypted bytes taken for the game's: a region decrypted twice is encrypted again."""
import os
import random
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest
import zlib
from unittest import mock

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, 'tools'))
import aes_ctr  # noqa: E402
import cc  # noqa: E402
import nca  # noqa: E402

WIN = sys.platform == 'win32'
CLANG = shutil.which(cc.CLANG) or not WIN and (shutil.which('clang') or shutil.which('cc'))
MAIN = r'''
#ifdef _WIN32
#include <windows.h>
#else   /* the few calls of Windows the reader makes (the game's own stand-ins: runtime/linux/win32.c, runtime/macos/platform.c) */
#include <fcntl.h>
#include <strings.h>
#include <unistd.h>
typedef void *HANDLE; typedef unsigned DWORD; typedef struct { DWORD Offset, OffsetHigh; } OVERLAPPED;
#define INVALID_HANDLE_VALUE ((HANDLE)-1L)
#define _strnicmp strncasecmp
#define CreateFileA(path, ...) ((HANDLE)(long)open(path, O_RDONLY))
#define CloseHandle(h) close((int)(long)(h))
typedef unsigned long long ULONGLONG; static ULONGLONG GetTickCount64(void) { return 0; }
static int ReadFile(HANDLE h, void *p, DWORD n, DWORD *got, OVERLAPPED *o) {
    long r = pread((int)(long)h, p, n, (off_t)((unsigned long)o->OffsetHigh << 32 | o->Offset));
    *got = r > 0 ? (DWORD)r : 0;
    return r >= 0;
}
#endif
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
void watch_stamp(const void *p, u64 n) { (void)p; (void)n; }   /* (gpu_watch.c's) */
int main(int argc, char **argv) {
    unsigned long long at, n;
    rt_data_dir = argv[1];
    rom_open();
    while (scanf("%%llu %%llu", &at, &n) == 2) {
        u8 *p = malloc(n + 1);
        if (!rom_read(at, p, n)) { printf("no\n"); continue; }
        u32 crc = ~0u;
        for (u64 i = 0; i < n; i++) { crc ^= p[i]; for (int k = 0; k < 8; k++) crc = crc >> 1 ^ (0xEDB88320u & (0u - (crc & 1))); }
        printf("%%08x\n", ~crc);
        free(p);
    }
    return 0;
}
'''


@unittest.skipUnless(CLANG, 'needs a C compiler')
class RomCryptLines(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.built = tempfile.TemporaryDirectory()
        cls.addClassCleanup(cls.built.cleanup)
        with open(os.path.join(ROOT, 'runtime', 'hle_fs.c'), encoding='utf-8') as f:
            s = f.read()
        src, cls.exe = os.path.join(cls.built.name, 'rom.c'), os.path.join(cls.built.name, 'rom.exe')
        with open(src, 'w', encoding='utf-8') as f:
            f.write(MAIN % s[s.index('/* ---- the RomFS ----'):s.index('static RomDir *rom_dir(u32 off)')])
        arch = ['--target=x86_64-pc-windows-msvc'] if WIN else ['-D_GNU_SOURCE', *(['-mcpu=apple-m1'] if sys.platform == 'darwin' else [])]
        subprocess.run([CLANG, *arch, '-O2', '-w', src, '-o', cls.exe], check=True)

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.temp, r = temp.name, random.Random(5)
        self.file, self.gone = os.path.join(self.temp, 'Moved', 'A Game.xci'), os.path.join(self.temp, 'Games', 'A Game.xci')
        self.plain, self.region = bytearray(r.randbytes(200_000)), (0x4000, 0x4000 + 200_000 // 16 * 16)
        struct.pack_into('<10Q', self.plain, 0, 0x50, 0, 0, 0x50, 64, 0, 0, 0x90, 64, 0x200)
        self.key, self.counter = r.randbytes(16), r.randbytes(8)
        os.mkdir(os.path.dirname(self.file))
        with open(self.file, 'wb') as f:   # (the image 0x100 into the encrypted region, as a set-up's cfg has it)
            f.write(bytes(0x4000) + aes_ctr.crypt(self.key, self.counter + bytes(8), bytes(0x100) + bytes(self.plain)))
        self.region = (0x4000, 0x4100 + len(self.plain))

    def line(self, path=None, region=None, key=None):
        a, b = region or self.region
        return f'{path or self.file}\t{a}\t{b}\t{0x4000}\t{(key or self.key).hex()}\t{self.counter.hex()}'

    def game(self, lines, named=None, layered=False):
        """what the game says, its exit code and whether what it read is the game's data"""
        named, reads = named or self.file, [(0, 80), (7, 100_001), (4096, 65536), (0, len(self.plain))]
        with open(os.path.join(self.temp, 'romfs.crypt'), 'w', newline='\n') as f:
            f.writelines(l + '\n' for l in lines)
        with open(os.path.join(self.temp, 'romfs.layers'), 'wb') as f:   # (at, offset, source: the file's image cut in two, with the place each half has in it)
            f.write(struct.pack('<8sQII', b'SSBUROM1', len(self.plain), 2, 0) + struct.pack('<QQII', 0, 0x4100, 0, 0) + struct.pack('<QQII', 5000, 0x4100 + 5000, 0, 0))
        with open(os.path.join(self.temp, 'romfs.cfg'), 'w', newline='\n') as f:
            f.write(f'layered\n{os.path.join(self.temp, "romfs.layers")}\n{named}\n' if layered else f'{named}\n{0x4100}\n')
        r = subprocess.run([self.exe, self.temp], input=''.join(f'{a} {n}\n' for a, n in reads), capture_output=True, text=True)
        return r.returncode, r.stdout.split() == [f'{zlib.crc32(self.plain[a:a + n]):08x}' for a, n in reads], r.stdout

    def right(self, *a, **k):
        for layered in (False, True):
            code, same, said = self.game(*a, layered=layered, **k)
            self.assertTrue(code == 0 and same, (layered, code, said[-300:]))

    def refused(self, word, *a, **k):
        for layered in (False, True):
            code, _, said = self.game(*a, layered=layered, **k)
            self.assertEqual(code, 3, (layered, said[-300:]))
            self.assertIn(word, said)

    def test_a_move_cut_short(self):
        self.right([self.line()])
        both = [self.line(self.gone), self.line()]
        for lines in (both, both[::-1], both + [self.line(os.path.join(self.temp, 'Again', 'A Game.xci'))]):
            self.right(lines)   # romfs.cfg names the new place already
            self.refused('needs this file and can\'t open it', lines, named=self.gone)   # romfs.cfg still names the old one: asked for, not read

    def test_a_line_there_twice(self):
        def turned(path):
            return path.replace('\\', '/') if WIN else path.replace('/', '\\')
        other = [turned(self.file), self.file.upper(), turned(self.file.lower())]
        for again in [self.file, *other]:
            self.right([self.line(), self.line(again)])
            self.right([self.line(again), self.line(), self.line(again)])
            img = nca.RomfsImage(os.path.join(self.temp, 'romfs.cfg'))   # (and the set-up's reader)
            self.assertTrue(img.read(0, len(self.plain)) == self.plain)
            img.close()
            self.right([self.line(again)])
            if WIN:   # (elsewhere the game's own stand-in for CreateFile finds it, not this test's)
                self.right([self.line()], named=again)

    def test_two_that_differ(self):
        a, b = self.region
        for wrong in (self.line(key=bytes(16)), self.line(region=(a, b - 16)), self.line(region=(a + 0x1000, a + 0x2000)), self.line(self.file.upper().replace('\\', '/'), key=bytes(16))):
            self.refused('two different lines for the same part', [self.line(), wrong])
            self.refused('two different lines for the same part', [wrong, self.line()])
            self.refused('two different lines for the same part', [self.line(), self.line(), wrong])

    def test_side_by_side(self):
        a, b = self.region
        for cuts in ([a, a + 0x3000, b], [a, a + 16, a + 0x8000, b]):
            lines = [self.line(region=r) for r in zip(cuts, cuts[1:])]
            self.right(lines)
            self.right(lines[::-1] + lines)

    def test_the_set_up_writes_it_whole(self):
        cfg, name, held = os.path.join(self.temp, 'romfs.cfg'), os.path.join(self.temp, 'romfs.crypt'), [PermissionError(13, 'open in a scanner')] * 3
        nca.add_crypt(cfg, self.gone, 0, 64, 0, bytes(16), bytes(8))
        with open(name, 'rb') as f:
            before = f.read()
        with mock.patch('os.fsync', side_effect=OSError(28, 'No space left on device')), self.assertRaises(OSError):
            nca.add_crypt(cfg, self.file, *self.region, 0x4000, self.key, self.counter)
        with open(name, 'rb') as f:
            self.assertEqual(f.read(), before)
        real = os.replace
        with mock.patch('os.replace', lambda a, b: (_ for _ in ()).throw(held.pop()) if held else real(a, b)):
            nca.add_crypt(cfg, self.file, *self.region, 0x4000, self.key, self.counter)
        with open(name, encoding='utf-8') as f:
            lines = f.read().splitlines()
        self.assertEqual((sum(not l.startswith('#') for l in lines), held, os.path.exists(name + '.partial')), (2, [], False))
        self.right(lines)


if __name__ == '__main__':
    unittest.main()
