"""The menus' backgrounds at their own speed (runtime/hle_menu_bg.c): how often their script runs, its panes going on
evenly at every picture at any frame rate, the layouts' own background animations - and nothing else slowed. The real code on memory made here."""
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
#include <sys/mman.h>
#include "hle_menu_bg.c"
static int fight;
volatile float rt_ui_step = 1;
static float got;
int game_fight_on(void) { return fight; }
const char *display_ini_path(void) { return ""; }
int settings_ini_get(const char *p, const char *s, const char *k, char *o, int n) { return 0; }
u64 rt_native(GuestFn *f, const char *n) { return 0; }
u64 rt_hook_function(u64 a, u64 b) { return 0; }
GuestFn *rt_lookup(u64 a) { return 0; }
void rt_call(Cpu *c, u64 a) {}
static void moved_on(Cpu *c) { got = c->v[0].f[0]; }
static int jump(const float *a, const float *b) { return fabsf(a[0] - b[0]) > 700; }
static float step_of(const char *name, int frames, int loop) {   /* (an animation as the layouts' files have them) */
    u64 m = ALIAS_BASE + 0x1000, a = ALIAS_BASE + 0x100;
    memset((void *)m, 0, 0x400);
    memcpy((void *)m, "FLAN", 4); memcpy((void *)(m + 0x14), "pat1", 4); st32(m + 0x18, 0x50); st32(m + 0x20, 0x20);
    strcpy((char *)m + 0x34, name);
    memcpy((void *)(m + 0x64), "pai1", 4); st16(m + 0x6c, (u16)frames);
    st64(a + 0x18, m + 0x64); st32(a + 0x40, (u32)loop);
    static Cpu c;
    c.x[0] = a; c.v[0].f[0] = 1;
    bg_step(&c);
    return got;
}
int main(void) {
    mmap((void *)ALIAS_BASE, 1 << 20, 3, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    anim_orig = moved_on;
    static const int pcts[] = {95, 90, 75, 50, 30, 25, 5}, rates[] = {60, 120, 144, 240, 360, -240};   /* (-: some pictures slow) */
    for (int r = 0; r < 6; r++) for (int k = 0; k < 7; k++) {
        int hz = abs(rates[r]), rest = 0, left = 60;
        menu_bg_speed_set(pcts[k]);
        float at = 0, menu = 0, last = 0, off = 0;
        int runs = 0, menu_left = 1, turns = 0, calls = 0, pictures = 0;
        for (int i = 0; i < 40; i++) menu_bg_frame();
        for (int i = 0; i < 12 * hz; i++) {
            int slow = rates[r] < 0 && i % 7 == 3 ? 2 : 1;      /* (the pass's start: the scheduler's step, hle_frame_rate.c) */
            int total = rest + 3600 * slow, step = total / hz;
            rest = total - step * hz;
            rt_ui_step = step / 60.0f;
            menu_bg_frame();
            float x = 100 - at, wrap = fmodf(at, 2000);         /* (one that goes one way for good, one that starts again) */
            float own[11] = {wrap}, two[11] = {menu}, v[11] = {0};
            int back;
            x = wrap;
            if (menu_bg_active()) {                             /* (the 2D laid out, before the logic) */
                if (menu_bg_pane(0x1000, own, v, jump, &back) > 0) x = v[0];
                if (menu_bg_pane(0x2000, two, v, jump, &back) > 0) menu_left = 0;
            }
            if (i >= 4 * hz) {
                float d = x - last;
                if (d < -1000) d += 2000, turns++;
                off = fmaxf(off, fabsf(d - 4 * pcts[k] / 100.0f * rt_ui_step));
                pictures++;
            }
            last = x;
            left -= step;
            if (left <= 0) {                                    /* (a logic frame: the menu's script) */
                left += 60;
                calls++;
                if (bg_due()) { at += 4; runs++; }
                bg_due();   /* (called twice in a picture: once is what counts) */
                menu += 3;
            }
        }
        printf("%d %d %.3f %.4f %d %d\n", rates[r], pcts[k], (double)runs / calls, off, menu_left, turns);
    }
    menu_bg_speed_set(100);
    printf("%d %d\n", bg_due(), menu_bg_active());
    menu_bg_speed_set(25);
    printf("%.2f %.2f %.2f %.2f %.2f %.2f\n", step_of("bg_anime", 1600, 1), step_of("locus_00_speed_03", 120, 0), step_of("", 100, 1),
           step_of("SelectOn", 50, 1), step_of("", 71, 1), step_of("appear_melee_top", 20, 0));
    fight = 1;
    printf("%.2f %d\n", step_of("bg_anime", 1600, 1), menu_bg_active());
    return 0;
}
'''


@unittest.skipUnless(CLANG and sys.platform.startswith('linux'), 'clang on Linux')
class MenuBackground(unittest.TestCase):
    def test_it(self):
        with tempfile.TemporaryDirectory() as t:
            d = Path(t)
            (d / 'windows.h').write_text(WINDOWS)
            (d / 'sim.c').write_text(SIM)
            r = subprocess.run([CLANG, '-O1', '-w', '-D_GNU_SOURCE', '-I', t, '-I', str(ROOT / 'runtime'), str(d / 'sim.c'), '-lm', '-o', str(d / 'sim')], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stderr[-1500:])
            out = subprocess.run([str(d / 'sim')], capture_output=True, text=True, timeout=20).stdout.split('\n')
        for line in out[:42]:
            rate, pct, ran, off, left, _ = line.split()
            with self.subTest(rate=rate, pct=pct):
                self.assertAlmostEqual(float(ran), int(pct) / 100, delta=0.01)
                self.assertLess(float(off), 0.02)   # (as far on at every picture as its time says, of 4 a run)
                self.assertEqual(left, '1')         # (what the menu itself moves is not touched)
        self.assertTrue(any(line.split()[5] != '0' for line in out[:42]))   # (art that starts again was among them)
        self.assertEqual(out[42], '1 0')
        self.assertEqual(out[43], '0.25 0.25 0.25 1.00 1.00 1.00')
        self.assertEqual(out[44], '1.00 0')   # (a fight: as it is)


if __name__ == '__main__':
    unittest.main()
