"""display.ini's aspect = window (runtime/gpu_display.c): the picture takes the window's shape, wider than 32:9 too, never
narrower than 16:9 ; the other settings still stop at 32:9."""
import re
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CC = shutil.which('clang') or shutil.which('gcc')

HEAD = r'''
#include <stdio.h>
#include <stdlib.h>
#include <strings.h>
#include <math.h>
#define _stricmp strcasecmp
#define InterlockedExchange(p, v) (*(p) = (v))
typedef long LONG; typedef unsigned long long u64;
enum {MODE_WINDOWED, MODE_BORDERLESS};
static struct { char aspect[32]; float render_scale; int mode, width, height; } cfg = {"window", 1, MODE_BORDERLESS, 1920, 1080};
static float mon = 32.0f / 9;
float rt_monitor_shape(void) { return mon; }
static void load(void) {}
static u64 rt_now_ns(void) { return 1; }
static int display_shape_locked(void) { return 0; }
'''
MAIN = r'''
int main(void) {
    printf("%.4f\n", shape_of("window"));                      /* full screen, no window yet: the monitor's */
    cfg.mode = MODE_WINDOWED; cfg.width = 5760; printf("%.4f\n", shape_of("window"));   /* windowed: the size set */
    note_inside(7000, 1000); printf("%.4f\n", shape_of("window"));
    note_inside(1000, 1000); printf("%.4f\n", shape_of("window"));
    note_inside(16000, 400); printf("%.4f\n", shape_of("window"));
    cfg.render_scale = 4; note_inside(7000, 1000); printf("%.4f\n", shape_of("window"));
    printf("%.4f\n", shape_of("64:9"));
    printf("%.4f\n", shape_of("auto"));
    return 0;
}
'''


@unittest.skipUnless(CC, 'a C compiler')
class WindowShape(unittest.TestCase):
    def test_shapes(self):
        text = (ROOT / 'runtime/gpu_display.c').read_text(encoding='utf-8')
        a = text.index('static float shape_for(')
        b = text.index('/* The shape drawn now, and the one asked for')
        with tempfile.TemporaryDirectory() as d:
            c, exe = Path(d) / 't.c', Path(d) / 't'
            c.write_text(HEAD + '#undef _WIN32\n#define __linux__ 1\n' + text[a:b] + MAIN, encoding='utf-8')
            subprocess.run([CC, '-w', '-o', str(exe), str(c), '-lm'], check=True)
            got = [float(x) for x in re.findall(r'\S+', subprocess.run([str(exe)], capture_output=True, text=True, check=True).stdout)]
        wide = 32 / 9
        for have, want in zip(got, [wide, 5760 / 1080, 7.0, 16 / 9, 16000 / 540, 7.0, wide, wide], strict=True):
            self.assertAlmostEqual(have, want, delta=0.001)


if __name__ == '__main__':
    unittest.main()
