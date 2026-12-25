"""Linux: a crash report ends with the processor's registers, the guest's, and the memory the guest's stack pointer and x19 to
x28 point to (runtime/crash_guest.h); a pointer that leads nowhere is said, not followed."""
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
#include <stdio.h>
#include <string.h>
#define GUEST_OUT printf
#include "crash_guest.h"
#include <sys/mman.h>
int main(void) {
    static unsigned long long list[4] = {0x1111, 0xc60b9f1f400, 0x3333, 4}, stack[16];
    unsigned long long host[16], x[31] = {0};
    unsigned char *page = mmap(NULL, 8192, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    munmap(page + 4096, 4096);
    for (int i = 0; i < 16; i++) { host[i] = 0xa00u + (unsigned)i; stack[i] = 0xb00u + (unsigned)i; }
    x[19] = (unsigned long long)(uintptr_t)list; x[20] = 0xc60b9f1f400; x[21] = 7; x[30] = 0x30;
    guest_report(host, x, (unsigned long long)(uintptr_t)stack);
    puts("== the end of a page");
    guest_bytes("sp", (unsigned long long)(uintptr_t)(page + 4096 - 32), 16);   /* (one line, then nothing) */
    puts("== not the game's");
    guest_report(host, NULL, 0);
    return 0;
}
'''


@unittest.skipUnless(sys.platform == 'linux' and platform.machine() == 'x86_64' and CC, 'Linux on x86-64 with a C compiler')
class GuestReportTests(unittest.TestCase):
    def test_what_is_said(self):
        with tempfile.TemporaryDirectory(prefix='guest ') as d:
            (Path(d) / 't.c').write_text(SRC)
            subprocess.run([CC, '-O2', '-Wall', '-Wextra', '-Werror', '-I', str(ROOT / 'runtime'), '-o', f'{d}/t', f'{d}/t.c'], check=True)
            said = subprocess.run([f'{d}/t'], capture_output=True, text=True, timeout=30, check=True).stdout
        game, rest = said.split('== the end of a page\n')
        edge, other = rest.split("== not the game's\n")
        self.assertIn('  rax a00  rbx a01  rcx a02  rdx a03\n', game)
        self.assertIn('  r12 a0c  r13 a0d  r14 a0e  r15 a0f\n', game)
        self.assertEqual(len(re.findall(r'  x\d+ [0-9a-f]+', game.split('memory there')[0])), 31)
        self.assertRegex(game, r'  x30 30  sp [0-9a-f]+\n')
        self.assertRegex(game, r'  x19 0x[0-9a-f]+: 0000000000001111 00000c60b9f1f400 0000000000003333 0000000000000004\n')
        self.assertIn('  x20 0xc60b9f1f400: cannot be read\n', game)
        self.assertNotIn('x21 0x', game)   # (a small number is no pointer)
        self.assertEqual(len(re.findall(r'^  sp 0x', game, re.M)), 4)   # (0x80 bytes)
        self.assertIn('0000000000000b0c 0000000000000b0d 0000000000000b0e 0000000000000b0f\n', game)
        self.assertEqual(edge.count('\n'), 1)
        self.assertNotIn('guest registers', other)

    def test_the_game_uses_it(self):
        host = (ROOT / 'runtime' / 'host.c').read_text(encoding='utf-8')
        handler = host[host.index('static void on_fault(int sig'):]
        end = handler[:handler.index('_exit(5)')]
        self.assertLess(end.index('print_frames('), end.index('guest_report('))   # (last: a fault in it loses nothing)
        state = (ROOT / 'runtime' / 'hle_rb_state.c').read_text(encoding='utf-8')
        self.assertIn('rt_crash_state_hook = crash_state;', state)


class WindowsReportTests(unittest.TestCase):
    def test_how_the_rollback_stood(self):
        host = (ROOT / 'runtime' / 'host.c').read_text(encoding='utf-8')
        report = host[host.index('static _Noreturn void crash_report('):host.index('static DWORD WINAPI crash_reporter(')]
        self.assertLess(report.index('print_frames(frames, nframes, 1)'), report.index('rt_crash_state_hook(state'))
        fault = host[host.index('static LONG WINAPI on_fault('):]
        self.assertLess(fault.index('fault.cpu = rt_fiber_cpu()'), fault.index('SetEvent(fault.go)'))   # (asked on the faulting thread, before the reporter goes)


if __name__ == '__main__':
    unittest.main()
