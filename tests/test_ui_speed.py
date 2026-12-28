"""The 2D animations at their own speed above 60 pictures a second (runtime/hle_ui_speed.c): from one logic frame to the next
they go on by one of their frames at any rate, slow pictures too, those of a layout inside another as well, and a text that
scrolls; the game's other calls are left as they are. The real code on memory made here."""
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tests'))
from test_select_screens import WINDOWS  # noqa: E402

CLANG = shutil.which('clang')
SIM = r'''
#include <math.h>
#include <sys/mman.h>
#include "hle_ui_speed.c"
volatile float rt_ui_step = 1;
u64 rt_native(GuestFn *f, const char *n) { return 0; }
u64 rt_hook_function(u64 a, u64 b) { return 0; }
GuestFn *rt_lookup(u64 a) { return 0; }
#define TEXT (ALIAS_BASE + 0x100)
static float outer, inner, place, speed_was;
static void game_layout(Cpu *c) {   /* (AnimateAndUpdate: its own animations, then the layouts inside with the same s0) */
    float s0 = c->v[0].f[0];
    if (c->x[0] == 2) { inner += s0; return; }
    outer += s0;
    u64 back = c->x[30];
    c->x[0] = 2; c->x[30] = 0x710004b890ull; c->v[0].f[0] = s0;
    layout(c);
    c->x[30] = back;
}
static void game_text(Cpu *c) { u32 v = ld32(TEXT + 0x5c); float f; memcpy(&f, &v, 4); place -= f; }
int main(void) {
    mmap((void *)ALIAS_BASE, 1 << 16, 3, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    layout_orig = game_layout; text_orig = game_text;
    static Cpu c;
    static const int rates[] = {60, 75, 120, 144, 165, 240, 360, -240};
    float two = 2;
    memcpy((void *)(TEXT + 0x5c), &two, 4);
    for (int r = 0; r < 8; r++) {
        int hz = abs(rates[r]), rest = 0, left = 60, logic = 0, pictures = 0;
        float off = 0, most = 0;
        outer = inner = place = 0;
        for (int i = 0; i < 5 * hz; i++) {
            int slow = rates[r] < 0 && i % 5 == 2 ? 3 : 1, total = rest + 3600 * slow, step = total / hz;
            if (step > 60) step = 60;
            rest = total - step * hz;
            rt_ui_step = step / 60.0f;
            float was = outer;
            c.x[0] = 1; c.x[30] = 0x710375ef14ull; c.v[0].f[0] = 1; layout(&c);
            c.x[0] = TEXT; c.x[30] = 0x710375ef78ull; text(&c);
            most = fmaxf(most, outer - was);
            pictures++;
            left -= step;
            if (left <= 0) { left += 60; logic++; off = fmaxf(off, fabsf(outer - logic)); }
        }
        memcpy(&speed_was, (void *)(TEXT + 0x5c), 4);
        printf("%d %.3f %.3f %d %d %.1f\n", rates[r], off, most, fabsf(inner - outer) < 0.01f, fabsf(place + 2 * outer) < 0.02f, speed_was);
    }
    rt_ui_step = 0.25f;
    outer = 0; c.x[0] = 1; c.x[30] = 0x7103780e08ull; c.v[0].f[0] = 1; layout(&c);
    place = 0; c.x[0] = TEXT; c.x[30] = 0x7100001000ull; text(&c);
    printf("%.2f %.2f\n", outer, place);
    return 0;
}
'''


@unittest.skipUnless(CLANG and sys.platform.startswith('linux'), 'clang on Linux')
class UiSpeed(unittest.TestCase):
    def test_it(self):
        with tempfile.TemporaryDirectory() as t:
            d = Path(t)
            (d / 'windows.h').write_text(WINDOWS)
            (d / 'sim.c').write_text(SIM)
            r = subprocess.run([CLANG, '-O1', '-w', '-D_GNU_SOURCE', '-I', t, '-I', str(ROOT / 'runtime'), str(d / 'sim.c'), '-lm', '-o', str(d / 'sim')], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stderr[-1500:])
            out = subprocess.run([str(d / 'sim')], capture_output=True, text=True, timeout=20).stdout.split('\n')
        for line in out[:8]:
            rate, off, most, inside, text, speed = line.split()
            hz = int(rate)
            with self.subTest(rate=hz):
                self.assertLess(float(off), 0.01 if hz in (60, 120, 240, 360) else 1)   # (a logic frame comes up to a picture late at the others)
                self.assertLess(float(most), 60 / abs(hz) * (3.05 if hz < 0 else 1.05))
                self.assertEqual((inside, text, speed), ('1', '1', '2.0'))
        self.assertEqual(out[8], '1.00 -2.00')   # (the game's other calls: as they are)

    def test_the_scheduler_gives_the_step(self):
        s = (ROOT / 'runtime/hle_frame_rate.c').read_text()
        end = s[s.index('static void frame_end_after('):]
        self.assertLess(end.index('if (m <= 1) rt_ui_step = 1;'), end.index('if (m > 1 && !checked()) return;'))   # (60 a second, or not this game's: 1)
        self.assertIn('rt_ui_step = (float)(step ? step : 1) / (float)own;\n    st32(FR_STEP, step ? step : 1);', end)


if __name__ == '__main__':
    unittest.main()
