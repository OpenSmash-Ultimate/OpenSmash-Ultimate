"""C++ exceptions into lifted code, run: a function with a landing pad is lifted from hand-assembled words
and compiled as the game's files are, with the runtime's own unwinder step (runtime/hle_unwind.c) and, off
Windows, its host exception (runtime/linux/eh.cpp). The frame an exception names takes it, with the registers
the unwinder set, and no other does (runtime/recomp.h rt_call_pad, tools/regcache.py)."""
import os
from pathlib import Path
import struct
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import lift  # noqa: E402
from test_hook_list import MOV_X19_5, RET, bl  # noqa: E402
from test_isa import CAN_RUN_X86, WHY_NOT, compile_x86, link_x86, run_x86  # noqa: E402

SUB_SP, ADD_SP = 0xD10083FF, 0x910083FF   # sub / add sp, sp, #0x20
CALLEE = 0x100


def frame(at):
    """x19 = 5 and x21 = 7, a frame, a call of the callee, which returns to `+ x19` or lands in the pad
    (at + 0x1c): x0 = x19 + x21 + x1."""
    return [SUB_SP, MOV_X19_5, 0xD28000F5, bl(at + 12, CALLEE), 0x8B130000, ADD_SP, RET,   # add x0, x0, x19
            0x8B150260, 0x8B010000, ADD_SP, RET]                                           # add x0, x19, x21; add x0, x0, x1


# (the second one's pad sets its own sp, so it takes whatever sp the exception names: recomp.adr_landing_pads)
FUNCS = {0: frame(0), 0x80: frame(0x80), CALLEE: [RET]}
PADS = {0: [(12, 16, 0x1C)], 0x80: [(0x8C, 0x90, 0x9C | lift.ANY_SP)]}

HARNESS = r'''#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include "recomp.h"

GuestFn f_7100000000, f_7100000080;
void rt_unwind_jumpto(Cpu *c);
_Noreturn void rt_fatal(const char *fmt, ...) {
    va_list a;
    va_start(a, fmt);
    vprintf(fmt, a);
    puts("");
    fflush(stdout);
    _Exit(3);
}
const char *rt_describe(u64 at, char *buf, size_t n) { snprintf(buf, n, "%llx", (unsigned long long)at); return buf; }

static int mode, depth, inner_returned;
static u64 outer_sp;

/* what the guest's libunwind does: the registers of the frame to resume, then its last step */
static void throw_to(Cpu *c, u64 pad, u64 sp) {
    static u64 r[0x210 / 8];
    r[19] = 50; r[21] = 70; r[1] = 3;
    r[0xF8 / 8] = sp;
    r[0x100 / 8] = pad;
    c->x[0] = (u64)(size_t)r - RT_MEMBASE;   /* (its guest address: elsewhere than the host's on macOS) */
    rt_unwind_jumpto(c);
}

void f_7100000100(Cpu *c) {   /* the callee */
    if (++depth == 1) outer_sp = c->sp;
    c->x[1] = 1000;   /* (caller-saved: whatever it likes) */
    switch (mode) {
    case 0: c->x[0] = 100; return;                                        /* returns */
    case 1: throw_to(c, 0x710000001Cull, c->sp); return;                  /* to its caller's pad */
    case 2:                                                               /* past a second frame of the same function */
        if (depth == 1) { f_7100000000(c); inner_returned = 1; return; }
        throw_to(c, 0x710000001Cull, outer_sp); return;
    case 3:                                                               /* the second frame takes it; the first goes on */
        if (depth == 1) { u64 kept = c->x[19]; f_7100000000(c); c->x[19] = kept; inner_returned = 1; return; }
        throw_to(c, 0x710000001Cull, c->sp); return;
    case 4: throw_to(c, 0x710000009Cull, c->sp - 0x1000); return;         /* a pad that sets its own sp */
    }
}

int main(void) {
    static Cpu cpu;
    for (mode = 0; mode < 5; mode++) {
        depth = inner_returned = 0;
        cpu.sp = 0x7700001000ull;
        (mode == 4 ? f_7100000080 : f_7100000000)(&cpu);
        printf("%d: %llu depth %d inner returned %d sp %#llx\n", mode, (unsigned long long)cpu.x[0], depth, inner_returned,
               (unsigned long long)cpu.sp);
    }
    return 0;
}
'''
WANT = '''0: 105 depth 1 inner returned 0 sp 0x7700001000
1: 123 depth 1 inner returned 0 sp 0x7700001000
2: 123 depth 2 inner returned 0 sp 0x7700001000
3: 128 depth 2 inner returned 1 sp 0x7700001000
4: 123 depth 1 inner returned 0 sp 0x7700000000
'''


def lifted(regcache):
    image = bytearray(0x200)
    for off, words in FUNCS.items():
        struct.pack_into(f'<{len(words)}I', image, off, *words)
    lifter = lift.Lifter(bytes(image), set(FUNCS), pads=PADS)
    out = ['#include "recomp.h"', 'GuestFn f_7100000100;']
    with mock.patch.object(lift, 'REGCACHE', regcache):
        for off in (0, 0x80):
            text, reasons, _callees = lifter.lift_function(off, 4 * len(FUNCS[off]))
            assert not reasons, reasons
            out.append(text)
    return '\n'.join(out) + '\n'


class LandingSiteTests(unittest.TestCase):
    def test_one_handler_for_a_files_landing_sites(self):
        """No handler is written at the calls themselves: each would be a function of its own to compile."""
        for regcache in (True, False):
            text = lifted(regcache)
            self.assertEqual(text.count('rt_call_pad('), 2)
            self.assertIn(', RT_ANY_SP, 0x710000009Cull)', text)
            self.assertNotIn('__try', text)

    @unittest.skipUnless(CAN_RUN_X86, WHY_NOT)
    def test_the_frame_named_takes_the_exception(self):
        runtime = ROOT / 'runtime'
        nt = os.name == 'nt'
        cxx = ['-x', 'c++', '-std=gnu++20', '-fexceptions']
        with tempfile.TemporaryDirectory() as tmp:
            d = Path(tmp)
            (d / 'harness.c').write_text(HARNESS)
            (d / 'g_cxx.cpp').write_text('#include "recomp.h"\nextern "C" {\n#include "g.c"\n}\n')
            compile_x86(d / 'harness.c', d / 'harness.o', 'x86-64-v2')
            if not nt:   # (runtime/host.h includes it for HANDLE; the runtime's own needs DXVK's headers)
                (d / 'windows.h').write_text('typedef void *HANDLE;\n')
            compile_x86(runtime / 'hle_unwind.c', d / 'unwind.o', 'x86-64-v2', *([] if nt else ['-I', str(d)]))
            objs = [d / 'harness.o', d / 'unwind.o', d / 'g.o']
            if not nt:
                compile_x86(runtime / 'linux' / 'eh.cpp', d / 'eh.o', 'x86-64-v2', *cxx)
                objs += [d / 'eh.o', '-lc++' if sys.platform == 'darwin' else '-lstdc++']
            for regcache in (True, False):
                (d / 'g.c').write_text(lifted(regcache))
                for opt in ('-O2', '-O1', '-Od' if nt else '-O0'):
                    with self.subTest(regcache=regcache, opt=opt):
                        compile_x86(d / ('g.c' if nt else 'g_cxx.cpp'), d / 'g.o', 'x86-64-v2', *([] if nt else cxx), opt=opt)
                        link_x86(objs, d / 'landing.exe')
                        r = run_x86(d / 'landing.exe')
                        self.assertEqual((r.returncode, r.stdout), (0, WANT), r.stderr)


if __name__ == '__main__':
    unittest.main()
