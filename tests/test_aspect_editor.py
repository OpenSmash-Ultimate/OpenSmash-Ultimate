"""The stage editor's line, grid and marks on a wider picture (runtime/gpu_aspect.c, aspect_draw): 3D drawn without a depth test
keeps its full width there, the game's flat 2D is squeezed into the middle as ever. The real file, compiled with stand-ins."""
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CC = shutil.which('clang')

MAIN = r'''
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include <math.h>
typedef uint8_t u8; typedef uint32_t u32; typedef uint64_t u64; typedef int32_t i32;
static float asp; static int editor;
float display_aspect(void) { return asp; }
int display_view(void) { return 0; }
int aspect_native(void) { return 1; }
int hud_wide_on(void) { return 0; }
float hud_reach_most(void) { return 2; }
int menu_two_find(u64 a, float *b, float *c, float *d, float *e) { return 0; }
u64 gpu_va_to_guest(u64 v) { return v; }
void menu_two_miss(u64 c) {}
int game_fight_on(void) { return 0; }
int stage_editor_on(void) { return editor; }
u64 gfx_stat_presented;
#include "aspect.c"
static float bank[64];
static void rd(u64 va, u32 n, void *dst) { memcpy(dst, (char *)bank + (va - 0x1000), n); }
static void camera(float a, float turn) {   /* (row vectors: the view, two others, the projection) */
    memset(bank, 0, sizeof bank);
    float c = cosf(turn), s = sinf(turn), v[16] = {c, 0, s, 0, 0, 1, 0, 0, -s, 0, c, 0, -7, -30, -180, 1}, f = 3.7320508f;
    memcpy(bank, v, 64);
    for (int i = 0; i < 4; i++) bank[16 + 5 * i] = bank[32 + 5 * i] = 1;
    bank[48] = f / a; bank[53] = f; bank[58] = -1.0001f; bank[59] = -1; bank[62] = -0.2f;
}
static void flat(void) {   /* (the 2D's: the screen's mapping, an element's place, whatever follows) */
    camera(asp, 0);
    float m[32] = {2 / 1920.f, 0, 0, -0.4f, 0, -2 / 1080.f, 0, 0.2f, 0, 0, 1, 0, 0, 0, 0, 1, 1, 0, 0, 300, 0, 1, 0, 20, 0, 0, 1, 0, 0, 0, 0, 1};
    memcpy(bank, m, sizeof m);
}
static void draw(const char *what, u32 size, int depth) {
    AspectDraw d = {asp / (16.0f / 9), 1920, 2, depth, 0, 0, 0, 0, bank, bank, "vs", "ps", size ? 0x1000 : 0, size, rd};
    AspectDecision o;
    aspect_draw(&d, &o);
    printf("%s %.3f %d\n", what, o.fix0, o.clip);
}
int main(void) {
    static const float a[3] = {32 / 9.f, 21 / 9.f, 16 / 9.f};
    for (int i = 0; i < 3; i++) for (editor = 1; editor >= 0; editor--) {
        asp = a[i];
        printf("== %d %d\n", i, editor);
        camera(asp, 0); draw("line", 0x600, 0); draw("nobank", 0, 0); draw("small", 0x90, 0); draw("solid", 0x600, 1);
        camera(asp, 0.7f); draw("turned", 0x600, 0);
        camera(16 / 9.f, 0); draw("narrow", 0x600, 0);
        flat(); draw("flat", 0x600, 0);
        for (int k = 0; k < 64; k++) bank[k] = NAN;
        draw("nan", 0x600, 0);
    }
    return 0;
}
'''


@unittest.skipUnless(CC, 'clang')
class AspectEditor(unittest.TestCase):
    def test_what_is_squeezed(self):
        text = (ROOT / 'runtime' / 'gpu_aspect.c').read_text(encoding='utf-8')
        head = (ROOT / 'runtime' / 'gpu_aspect.h').read_text(encoding='utf-8')
        with tempfile.TemporaryDirectory() as d:
            d = Path(d)
            (d / 'aspect.c').write_text(text.replace('#include "display.h"', 'enum { VIEW_WIDE = 9 };'))
            (d / 'gpu_aspect.h').write_text('\n'.join(l for l in head.split('\n') if not l.startswith('#include "')))
            (d / 'main.c').write_text(MAIN)
            r = subprocess.run([CC, '-w', '-O1', '-I', str(d), str(d / 'main.c'), '-lm', '-o', str(d / 'a')], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stderr[-1500:])
            out = subprocess.run([str(d / 'a')], capture_output=True, text=True, check=True).stdout
        got = {}
        for line in out.split('\n'):
            w = line.split()
            if not w: continue
            if w[0] == '==': at = (int(w[1]), int(w[2])); got[at] = {}
            else: got[at][w[0]] = (w[1], w[2])
        for i, squeeze in ((0, '0.500'), (1, '0.762')):
            full, flat = ('1.000', '0'), (squeeze, '1')
            for editor in (0, 1):
                line = full if editor else flat
                self.assertEqual(got[i, editor], {'line': line, 'turned': line, 'solid': full, 'flat': flat, 'narrow': flat, 'nobank': flat, 'small': flat, 'nan': flat}, (i, editor))
        for editor in (0, 1):
            self.assertEqual(set(got[2, editor].values()), {('1.000', '0')})


if __name__ == '__main__':
    unittest.main()
