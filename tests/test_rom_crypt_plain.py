"""The game's encrypted data read by a processor without AES instructions, or with them turned off by the BIOS or a virtual machine
(runtime/hle_fs.c rom_aes_plain_*; 0.6.4-rc.5 stopped there at every start): the standards' own examples, the same bytes as the
instructions give for keys, places and lengths of every alignment, and the game's reader with the one and the other."""
import os
import platform
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, 'tools'))
sys.path.insert(0, os.path.join(ROOT, 'tests'))
import test_rom_crypt as packages  # noqa: E402
import test_rom_crypt_lines as lines  # noqa: E402

X86 = platform.machine().lower() in ('amd64', 'x86_64')
MAIN = lines.MAIN[:lines.MAIN.index('int main(')] + r'''
#include <time.h>
static u32 seed = 7;
static u32 any(u32 below) { seed = seed * 1664525u + 1013904223u; return (u32)((u64)seed * below >> 32); }
static void bytes(const char *s, void *p) { for (u8 *q = p; *s; s += 2, q++) { unsigned v; sscanf(s, "%%2x", &v); *q = (u8)v; } }
static int is(const char *s, const void *p) { u8 want[64]; bytes(s, want); return !memcmp(p, want, strlen(s) / 2); }
static void example(const char *what, const char *key, const char *last, const char *in, const char *out) {
    u8 k[16], rk[11][16]; u32 w[11][4], s[4];
    bytes(key, k); rom_aes_plain_key(k, rk); memcpy(w, rk, sizeof w);
    bytes(in, s); rom_aes_plain_block(w, s);
    printf("%%s %%s\n", what, is(last, rk[10]) && is(out, s) ? "right" : "WRONG");
}
static u8 a[70000], b[70000], was[70000];
int main(void) {
    const char *key = "2b7e151628aed2a6abf7158809cf4f3c", *last = "d014f9a8c9ee2589e13f0cc8b6630ca6";   /* (FIPS-197 A.1) */
    rom_aes_plain_tables();
    example("FIPS-197 C.1", "000102030405060708090a0b0c0d0e0f", "13111d7fe3944a17f307a78b4d2b30c5", "00112233445566778899aabbccddeeff", "69c4e0d86a7b0430d8cdb78070b4c55a");
    example("FIPS-197 B", key, last, "3243f6a8885a308d313198a2e0370734", "3925841d02dc09fbdc118597196a0b32");
    /* (SP 800-38A F.5.1: the counter blocks and the output blocks; the counters are past what a place in a file can give) */
    example("SP 800-38A 1", key, last, "f0f1f2f3f4f5f6f7f8f9fafbfcfdfeff", "ec8cdf7398607cb0f2d21675ea9ea1e4");
    example("SP 800-38A 2", key, last, "f0f1f2f3f4f5f6f7f8f9fafbfcfdff00", "362b7c3c6773516318a077d7fc5073ae");
    example("SP 800-38A 3", key, last, "f0f1f2f3f4f5f6f7f8f9fafbfcfdff01", "6a2cc3787889374fbeb4c81b17ba6c44");
    example("SP 800-38A 4", key, last, "f0f1f2f3f4f5f6f7f8f9fafbfcfdff02", "e89c399ff0f198c6d40a31db156cabfe");
    if (!rom_aes_ok()) { printf("no instructions\n"); return 0; }
    for (int i = 0; i < 40000; i++) {
        RomCrypt c, d;
        u8 k[16];
        memset(&c, 0, sizeof c);
        for (int j = 0; j < 16; j++) k[j] = (u8)any(256);
        for (int j = 0; j < 8; j++) c.ctr[j] = (u8)any(256);
        d = c;
        rom_aes_key(k, c.rk); rom_aes_plain_key(k, d.rk);
        if (memcmp(&c, &d, sizeof c)) { printf("keys differ\n"); return 1; }
        u32 at = any(64), n = i %% 50 ? any(300) : any(60000);
        u64 pos = i %% 3 ? (u64)any(~0u) * any(64) + any(16) : ((u64)(any(3) + 1) << 36) - any(2000);   /* (and across 2^32 blocks) */
        for (u32 j = 0; j < at + n + 16; j++) was[j] = a[j] = b[j] = (u8)any(256);
        rom_aes_ctr(&c, pos, a + at, n);
        rom_aes_plain_ctr(&d, pos, b + at, n);
        if (memcmp(a, b, at + n + 16) || memcmp(b, was, at) || memcmp(b + at + n, was + at + n, 16)) {
            printf("differ at %%llu, %%u bytes\n", (unsigned long long)pos, n);
            return 1;
        }
    }
    printf("same\n");
    RomCrypt c = {0};   /* (how much slower: said, not asked for) */
    for (int way = 0; way < 2; way++) {
        clock_t t = clock();
        for (int i = 0; i < 2000; i++) if (way) rom_aes_plain_ctr(&c, 0, a, 65536); else rom_aes_ctr(&c, 0, a, 65536);
        fprintf(stderr, "%%s: %%.0f MB/s\n", way ? "plain C" : "instructions", 131.072 / ((double)(clock() - t + 1) / CLOCKS_PER_SEC));
    }
    return 0;
}
'''


@unittest.skipUnless(X86 and lines.CLANG, 'an x86-64 processor and a C compiler')
class RomCryptPlain(unittest.TestCase):
    def test_the_standards_and_the_instructions(self):
        with open(os.path.join(ROOT, 'runtime', 'hle_fs.c'), encoding='utf-8') as f:
            s = f.read()
        with tempfile.TemporaryDirectory() as temp:
            src, exe = os.path.join(temp, 'aes.c'), os.path.join(temp, 'aes.exe')
            with open(src, 'w', encoding='utf-8') as f:
                f.write(MAIN % s[s.index('/* ---- the RomFS ----'):s.index('static RomDir *rom_dir(u32 off)')])
            arch = ['--target=x86_64-pc-windows-msvc'] if lines.WIN else ['-D_GNU_SOURCE']
            subprocess.run([lines.CLANG, *arch, '-O2', '-w', src, '-o', exe], check=True)
            r = subprocess.run([exe], capture_output=True, text=True)
        print(r.stderr.strip().replace('\n', ', '), file=sys.stderr)
        said = r.stdout.splitlines()
        self.assertEqual((r.returncode, [x.split()[-1] for x in said[:-1]]), (0, ['right'] * 6), said)
        self.assertIn(said[-1], ('same', 'no instructions'))

    def test_asked_once_before_the_first_key(self):
        """No instruction may run before the processor was asked, and none stops the game any more."""
        with open(os.path.join(ROOT, 'runtime', 'hle_fs.c'), encoding='utf-8') as f:
            s = f.read()
        o = s[s.index('static void rom_crypt_open(void) {'):s.index('/* Read image bytes [at, at + size). */')]
        self.assertLess(o.index('rom_crypt_choose();'), o.index('rom_crypt_key('))
        self.assertLess(o.index('rom_crypt_choose();'), o.index('rom_samples_check(samples'))
        self.assertNotIn('rom_aes_', o)
        self.assertEqual(s.count('rom_crypt_choose();'), 1)

    def test_said_once(self):
        """the switch, and what the game's log says of it"""
        LinesPlain.setUpClass()
        self.addCleanup(LinesPlain.doClassCleanups)
        case = LinesPlain('test_side_by_side')
        self.addCleanup(case.doCleanups)
        case.setUp()
        case.right([case.line()])
        for value, count in (('0', 1), ('1', 0), ('', 0)):
            r = subprocess.run([case.exe, case.temp], input='', capture_output=True, text=True, env={**os.environ, 'SSBU_ROM_AES': value})
            self.assertEqual((r.returncode, r.stderr.count('SSBU_ROM_AES=0'), r.stderr.count('encrypted region of')), (0, count, 1), r.stderr)


class Plain:
    """the same tests of the game's reader, as if the processor had no AES instructions"""
    def setUp(self):
        change = mock.patch.dict(os.environ, SSBU_ROM_AES='0')
        change.start()
        self.addCleanup(change.stop)
        super().setUp()


@unittest.skipUnless(X86, 'an x86-64 processor')
class LinesPlain(Plain, lines.RomCryptLines):
    pass


@unittest.skipUnless(X86, 'an x86-64 processor')
class PackagesPlain(Plain, packages.RomCryptTests):
    pass


if __name__ == '__main__':
    unittest.main()
