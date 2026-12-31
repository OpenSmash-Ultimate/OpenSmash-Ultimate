"""runtime/fp_mode.h: a thread of the game's whose floating point mode was changed (by a driver, an overlay) is told and put back to the
console's: round to nearest, small numbers kept, nothing trapped. Built with this system's compiler, warnings as errors, and run."""
from pathlib import Path
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
if os.name == 'nt':
    sys.path.insert(0, str(ROOT / 'tools'))
    import cc  # noqa: E402
    CLANG = cc.CLANG if os.path.exists(cc.CLANG) or shutil.which(cc.CLANG) else None
else:
    CLANG = shutil.which('clang')

TEST = r'''
#include <stdio.h>
#include "fp_mode.h"
#if defined(__aarch64__) || defined(_M_ARM64)
static const uint32_t odd[] = {1u << 24, 1u << 22, 2u << 22, 3u << 22, 1u << 25, 1u << 24 | 1u << 22};   /* FZ, up, down, to zero, DN, two of them */
#else
static const uint32_t odd[] = {0x9F80, 0x1FC0, 0x9FC0, 0x3F80, 0x5F80, 0x7F80};   /* FTZ, DAZ, both, down, up, to zero */
#endif
static volatile float tiny = 1e-30f, one = 1.0f, small = 2e-8f, sub;   /* (small: under half a step below 1, so that down and to zero show) */
static uint32_t bits(float f) { union { float f; uint32_t u; } x; x.f = f; return x.u; }
int main(void) {
    int bad = 0;
#define WANT(c) do { if (!(c)) { printf("line %d: %s\n", __LINE__, #c); bad++; } } while (0)
    WANT(fp_mode_check(1) == 0);   /* (a thread as the system starts it: the usual mode) */
    uint32_t product = bits(tiny * 1e-10f), minus = bits(one - small), plus = bits(one + small);
    WANT(product != 0 && product < 0x00800000u);   /* (below the normal range, and kept) */
    sub = tiny * 1e-10f; uint32_t back = bits(sub * 1e10f);   /* (a number below the normal range read back: DAZ alone shows here) */
    WANT(back != 0);
    int changed = 0;
    for (unsigned i = 0; i < sizeof odd / sizeof *odd; i++) {
        fp_mode_set((fp_mode_get() & ~FP_MODE_MASK) | odd[i]);
        if (bits(tiny * 1e-10f) != product || bits(one - small) != minus || bits(one + small) != plus || bits(sub * 1e10f) != back) changed++;
        WANT(fp_mode_check(0) == (odd[i] | FP_MODE_ODD));                       /* told, left as it is */
        WANT((fp_mode_get() & FP_MODE_MASK) == odd[i]);
        WANT(fp_mode_check(1) == (odd[i] | FP_MODE_ODD));                       /* told, put back */
        WANT((fp_mode_get() & FP_MODE_MASK) == FP_MODE_USUAL);
        WANT(fp_mode_check(1) == 0);
        WANT(bits(tiny * 1e-10f) == product && bits(one - small) == minus && bits(one + small) == plus && bits(sub * 1e10f) == back);
    }
    /* every mode changes a result, else this would prove nothing (Arm's DN alone only changes what a NaN looks like) */
#if defined(__aarch64__) || defined(_M_ARM64)
    WANT(changed >= 5);
#else
    WANT(changed == 6);
#endif
#if !defined(__aarch64__) && !defined(_M_ARM64)
    fp_mode_set(0x9FC0u | 0x21u);                                               /* the flags of what has happened stay */
    WANT(fp_mode_check(1) && fp_mode_get() == (0x1F80u | 0x21u));
    fp_mode_set(0x1F80u | 0x3Fu);
    WANT(fp_mode_check(1) == 0 && fp_mode_get() == (0x1F80u | 0x3Fu));          /* flags alone are no other mode */
#endif
    printf("%s, %d of the modes change a result\n", bad ? "FAILED" : "ok", changed);
    return bad != 0;
}
'''


class FpMode(unittest.TestCase):
    @unittest.skipIf(CLANG is None, 'needs clang')
    def test_told_and_put_back(self):
        with tempfile.TemporaryDirectory() as d:
            src, exe = os.path.join(d, 't.c'), os.path.join(d, 't.exe')
            Path(src).write_text(TEST)
            if os.name == 'nt':
                cmd = [CLANG, '/nologo', '/O2', '/W4', '/WX', *cc.LINK_FLAGS, '/I', str(ROOT / 'runtime'), src, '/Fe' + exe, '/link', *cc.LINK_OPTIONS]
            else:
                cmd = [CLANG, '-std=gnu11', '-O2', '-Wall', '-Wextra', '-Werror', '-I', str(ROOT / 'runtime'), src, '-o', exe]
            r = subprocess.run(cmd, capture_output=True, text=True, cwd=d, timeout=120)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            r = subprocess.run([exe], capture_output=True, text=True, timeout=60)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_the_runtime_looks_at_each_place(self):
        kernel = (ROOT / 'runtime' / 'kernel.c').read_text(encoding='utf-8')
        self.assertIn('fp_look(c->thread, "system call", n);', kernel)
        self.assertRegex(kernel, r'    system_call\(c, n\);[\s\S]{0,600}?fp_look\(c->thread, "the end of system call", n\);\s+}')  # (what a driver left goes before the game computes)
        self.assertEqual((ROOT / 'runtime' / 'hle_fiber.c').read_text(encoding='utf-8').count('fp_look('), 3)  # (its declaration, a fiber's start, one going on)
        self.assertRegex(kernel, r'fp_look\(t, "its start[^\n]*\n(?:    (?:else )?if \(t->entry == TEST_[^\n]*\n)*    (?:else )?rt_call\(t->cpu, t->entry\);')
        self.assertIn('fp_look(c->thread, "logic frame", key);', (ROOT / 'runtime' / 'hle_rb_core.c').read_text(encoding='utf-8'))


if __name__ == '__main__':
    unittest.main()
