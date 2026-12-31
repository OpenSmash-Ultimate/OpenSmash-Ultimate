"""Linux: a crash whose report crashes too (the walk of a ruined stack, runtime/host.c's on_fault) still leaves the first
fault's signal, place, address, stack words and what lies where, in the log and in the report file (runtime/crash_torn.h).
The planted fault is the game's own (SSBU_CRASH_TEST=<seconds>,stack), the handler here goes host.c's way: the walk first."""
from pathlib import Path
import platform
import re
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
CC = shutil.which('clang') or shutil.which('gcc')

SRC = r'''
#define _GNU_SOURCE 1
#include <execinfo.h>
#include <signal.h>
#include <stdlib.h>
#include <ucontext.h>
#include "crash_torn.h"
static int report;
static TornFault first;
static volatile int inside, torn;
static void on(int sig, siginfo_t *si, void *u) {
    greg_t *r = ((ucontext_t *)u)->uc_mcontext.gregs;
    unsigned long long pc = (unsigned long long)r[REG_RIP], addr = (unsigned long long)(uintptr_t)si->si_addr;
    if (inside && !torn) { torn = 1; torn_report(2, report, &first, 7, pc, sig, addr, "abc123"); }
    if (inside) _exit(6);
    inside = 1;
    first = (TornFault){pc, addr, (unsigned long long)r[REG_RSP], (unsigned long long)r[REG_RBP], sig};
    void *f[64];
    backtrace(f, 64);
    _exit(5);
}
int main(int argc, char **argv) {
    static char room[256 << 10];
    stack_t ss = {.ss_sp = room, .ss_size = sizeof room};
    struct sigaction sa = {0};
    void *warm[4];
    sigaltstack(&ss, NULL);
    sa.sa_sigaction = on; sa.sa_flags = SA_SIGINFO | SA_ONSTACK | SA_NODEFER;
    sigaction(SIGSEGV, &sa, NULL);
    backtrace(warm, 4);
    report = open(argv[1], O_WRONLY | O_CREAT, 0600);
    printf("%llx\n", (unsigned long long)(uintptr_t)torn_test); fflush(stdout);
    if (argc > 2) *(volatile int *)8 = 0;   /* (a sound stack: the usual report) */
    if (argc == 2) torn_test();
    return 0;
}
'''


@unittest.skipUnless(sys.platform == 'linux' and platform.machine() == 'x86_64' and CC, 'Linux on x86-64 with a C compiler')
class TornReportTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory(prefix='torn ')
        cls.addClassCleanup(cls.tmp.cleanup)
        cls.dir = Path(cls.tmp.name)
        (cls.dir / 't.c').write_text(SRC)
        subprocess.run([CC, '-O2', '-Wall', '-Wextra', '-Werror', '-Wno-array-bounds', '-I', str(ROOT / 'runtime'), '-o', str(cls.dir / 'the program'), str(cls.dir / 't.c')], check=True)

    def run_it(self, *more):
        report = self.dir / f'report{len(more)}.txt'
        r = subprocess.run([str(self.dir / 'the program'), str(report), *more], capture_output=True, text=True, timeout=30)
        return r, report.read_text()

    def test_a_ruined_stack(self):
        r, said = self.run_it()
        self.assertEqual(r.returncode, 6)
        self.assertEqual(said, r.stderr)   # (the log and the report file: the same)
        place = int(r.stdout, 16)
        pc = int(re.search(r'\(signal 11\) at host pc 0x([0-9a-f]+), address 0x10, sp 0x[0-9a-f]+, bp 0x1000, thread 7\n', said)[1], 16)
        self.assertTrue(place < pc < place + 32, (hex(place), hex(pc)))
        self.assertRegex(said, r'its report failed: signal 11 at host pc 0x[0-9a-f]+, address 0x100[08]\n')
        self.assertIn('build commit: abc123\n', said)
        self.assertRegex(said, r'\nstack from sp:( [0-9a-f]+){64}\n')
        lies = [(int(a, 16), int(b, 16), m, n) for a, b, m, n in re.findall(r'^  ([0-9a-f]+)-([0-9a-f]+) (\S+) [0-9a-f]+ (.*)$', said, re.M)]
        self.assertEqual([n for a, b, m, n in lies if a <= pc < b], ['the program'])
        self.assertTrue(any(n == '[stack]' for _a, _b, _m, n in lies))
        self.assertNotIn(str(self.dir), said)   # (names, no folders)

    def test_a_sound_stack(self):
        r, said = self.run_it('x')
        self.assertEqual((r.returncode, said), (5, ''))

    def test_the_game_uses_it(self):
        host = (ROOT / 'runtime' / 'host.c').read_text(encoding='utf-8')
        handler = host[host.index('static void on_fault(int sig'):]
        self.assertLess(handler.index('torn_report('), handler.index('backtrace(frames, 64)'))
        self.assertLess(handler.index('first = (TornFault)'), handler.index('backtrace(frames, 64)'))


if __name__ == '__main__':
    unittest.main()
