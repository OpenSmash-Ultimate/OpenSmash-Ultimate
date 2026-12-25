"""Windows: nothing that writes the game's memory keeps data in the upper halves of ymm0-15 (runtime/upper_halves.h). A page
fault's handler here looks at the very instruction that faulted, as the rollback's page handler gets it: with the mend no copy or
fill of the C library's, and none the compiler makes with the game's flags, is a 32-byte one; without it they are, so the test
would see one. And the bytes come out right both ways. No game."""
import os
import re
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
sys.path.insert(0, str(ROOT / 'tests'))
import cc
import game_dll
from test_rb_net import HAVE_CLANG

SOURCE = r'''
#include <windows.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "upper_halves.h"
static unsigned char *page; static volatile LONG faults, wide;
static LONG CALLBACK on_fault(EXCEPTION_POINTERS *e) {
    EXCEPTION_RECORD *r = e->ExceptionRecord; DWORD old;
    if (r->ExceptionCode != EXCEPTION_ACCESS_VIOLATION || r->ExceptionInformation[0] != 1 || r->ExceptionInformation[1] - (ULONG_PTR)page >= 0x10000) return EXCEPTION_CONTINUE_SEARCH;
    const unsigned char *i = (const unsigned char *)e->ContextRecord->Rip; faults++;
    if ((i[0] == 0xC5 && i[1] & 4) || (i[0] == 0xC4 && i[2] & 4)) wide++;   /* (VEX.L: a 32-byte one) */
    VirtualProtect(page, 0x10000, PAGE_READWRITE, &old); return EXCEPTION_CONTINUE_EXECUTION;
}
typedef struct { unsigned long long a, b; } Q;
__declspec(noinline) void pair(unsigned long long *x) { Q p = *(Q *)x[0], q = *(Q *)(x[0] + 16); *(Q *)x[1] = p; *(Q *)(x[1] + 16) = q; }   /* (ldp and stp of two q registers, as the game's C has them) */
__declspec(noinline) void block(void *restrict d, const void *restrict s) { __builtin_memcpy(d, s, 96); }
__declspec(noinline) void each(unsigned *restrict d, const unsigned *restrict s, int n) { for (int i = 0; i < n; i++) d[i] = s[i] + 1; }
int main(int argc, char **argv) {
    static unsigned char was[0x10000], src[0x10000]; int bad = 0; DWORD old; int what = atoi(argv[1]);
    void *(*volatile move)(void *, const void *, size_t) = memmove; void *(*volatile copy)(void *, const void *, size_t) = memcpy; void *(*volatile fill)(void *, int, size_t) = memset;
    page = VirtualAlloc(NULL, 0x10000, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE); AddVectoredExceptionHandler(1, on_fault);
    for (int i = 0; i < 0x10000; i++) src[i] = (unsigned char)(i * 37 + i / 251 + 1);
    static const int N[] = {33, 64, 96, 0x100, 0x101, 0x528, 0x1000, 0x5000};
    for (int k = 0; k < 8; k++) for (int at = 0; at < 0x100; at += 24) {
        int n = N[k]; memcpy(page, src, 0x10000); memcpy(was, src, 0x10000); VirtualProtect(page, 0x10000, PAGE_READONLY, &old);
        if (what == 0) { for (int i = 0; i < n; i++) was[at + i] = src[at + 8 + i]; move(page + at, page + at + 8, n); }
        if (what == 1) { for (int i = 0; i < n; i++) was[at + i] = src[0x6000 + i]; copy(page + at, src + 0x6000, n); }
        if (what == 2) { for (int i = 0; i < n; i++) was[at + i] = 0x5a; fill(page + at, 0x5a, n); }
        if (what == 3) { unsigned long long x[2] = {(unsigned long long)src + 0x6000, (unsigned long long)page + at}; for (int i = 0; i < 32; i++) was[at + i] = src[0x6000 + i]; pair(x); }
        if (what == 4) { for (int i = 0; i < 96; i++) was[at + i] = src[0x6000 + i]; block(page + at, src + 0x6000); }
        if (what == 5) { n &= ~3; for (int i = 0; i < n; i += 4) *(unsigned *)(was + at + i) = *(unsigned *)(src + 0x6000 + i) + 1; each((unsigned *)(page + at), (unsigned *)(src + 0x6000), n / 4); }
        bad += memcmp(page, was, 0x10000) != 0;
    }
    printf("faults %ld wide %ld wrong %d\n", faults, wide, bad); return 0;
}
'''


@unittest.skipUnless(os.name == 'nt' and HAVE_CLANG, "Windows' C library, with clang-cl")
class UpperHalves(unittest.TestCase):
    def build(self, folder, narrow):
        src, exe = os.path.join(folder, 't.c'), os.path.join(folder, f't{narrow}.exe')
        Path(src).write_text(SOURCE, encoding='utf-8')
        wide = [f for f in cc.GAME_CFLAGS if f not in cc.NARROW]
        flags = [*wide, *cc.NARROW] if narrow else wide
        r = subprocess.run([cc.CLANG, '/nologo', '/O2', *cc.LINK_FLAGS, *flags, '/I', str(ROOT / 'runtime'), src, '/Fe' + exe, '/Fo' + folder + os.sep,
                            '/link', *cc.LINK_OPTIONS], capture_output=True, text=True)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        return exe

    def run_one(self, exe, what, before):
        env = {k: v for k, v in os.environ.items() if k != 'SSBU_UPPER_HALVES'}
        if before:
            env['SSBU_UPPER_HALVES'] = '1'
        r = subprocess.run([exe, str(what)], capture_output=True, text=True, timeout=60, env=env)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        faults, wide, wrong = map(int, re.fullmatch(r'faults (\d+) wide (\d+) wrong (\d+)', r.stdout.strip()).groups())
        self.assertEqual((faults, wrong), (88, 0), r.stdout)
        return wide

    @unittest.skipUnless(cc.ISA == 'avx2', 'a build for AVX2')
    def test_no_wide_write(self):
        with tempfile.TemporaryDirectory(prefix='upperhalves ') as folder:
            now, was = self.build(folder, 1), self.build(folder, 0)
            for what, name in enumerate(('memmove', 'memcpy', 'memset', 'a pair of q registers', 'a block', 'a loop')):
                with self.subTest(name):
                    self.assertEqual(self.run_one(now, what, before=False), 0)
                    before = self.run_one(was, what, before=True)
                    if what != 3:   # (the test sees a wide one; a pair of q registers clang writes as two of 16 bytes anyway)
                        self.assertGreater(before, 0)

    def test_wired(self):
        self.assertEqual(cc.NARROW, ['/clang:-mprefer-vector-width=128', '/clang:-fno-slp-vectorize'])
        for flags in (cc.GAME_CFLAGS, cc.CFLAGS):
            self.assertEqual([f for f in flags if f in cc.NARROW], cc.NARROW)
        self.assertIn('#include "upper_halves.h"\n', (ROOT / 'runtime' / 'host.c').read_text(encoding='utf-8'))
        self.assertIn('#include "upper_halves.h"', game_dll.tables_text(str(ROOT / 'runtime')))


if __name__ == '__main__':
    unittest.main()
