"""The smoothing between logic frames on the 2D (runtime/gpu_motion.c, host.c's ui_pic_say): a row of icons all drawn alike keeps
each its own place as one drawn before them goes elsewhere (the stage select's frame round the icon under the hand), where
known by their count each would slide by its neighbour's step."""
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
SIM = r"""
#define SRWLOCK_INIT {0}
#define AcquireSRWLockExclusive(x) ((void)(x))
#define ReleaseSRWLockExclusive(x) ((void)(x))
#include "gpu_motion.c"
#include <stdarg.h>
static volatile u32 menu_frame = 100;
@@TABLE@@
volatile LONG rt_refresh_mult = 4, rt_refresh_hz = 240;
volatile float rt_passes_per_logic = 4;
volatile int rt_replay_game, rt_frame_native;
u64 rt_clock_ns(void) { return 0; }
int display_motion(void) { return 2; }   /* (extrapolate, as in the clip) */
int display_motion_fighters(void) { return 1; }
void camera_hunt_watch(u64 g) {}
static int known, up, flat;
static u8 mem[1 << 20];
u64 gpu_va_to_guest(u64 va) { return va; }
int sel_any_up(void) { return up; }
static void rd(u64 va, u32 n, void *to) { memcpy(to, mem + va, n); }
int main(int argc, char **argv) {
    known = atoi(argv[1]); up = atoi(argv[2]); float step = atof(argv[3]); flat = argc > 4 ? atoi(argv[4]) : 0;
    enum { N = 40 };
    double worst = 0; int asked = 0, blends = 0;
    active = 1; rt_passes_per_logic = 4; rt_refresh_mult = 4; logic_phase = -1;
    for (int pic = 0; pic < 400; pic++) {
        int away = pic / 4 & 1 ? 5 : 11;   /* (the one drawn last: another at each logic frame, the hand moving on) */
        menu_frame++; pictures++; gen++; active = 1;
        for (int k = 0; k < N; k++) {
            int i = k == N - 1 ? away : k < away ? k : k + 1;   /* (the order they are drawn in) */
            u64 va = 0x1000 + ((u64)(pic % 3) * N + (u64)k) * 0x400;   /* (a new place each picture, in the order laid out) */
            float m[0x60 / 4] = {1, 0, 0, i * step, 0, 1, 0, 40, 0, 0, 1, 0};
            /* (what its bank starts with: a camera's view, or the flat screen's mapping, as text has) */
            float head[16] = {flat ? 2 / 1920.f : 1, 0, 0, 0, 0, flat ? -2 / 1080.f : 1, 0, 0, 0, 0, 1, 0, 0, 0, flat ? 0 : -300, 1};
            memset(mem + va, 0, 0x230); memcpy(mem + va, head, sizeof head); memcpy(mem + va + 0x40, m, sizeof m);
            if (known) ui_pic_say(va, 0x1000000 + (u64)i * 0x100);
            motion_draw(77, 88, 0x99, 4, 0x55, va, rd);
            const float *o = motion_block(0, 3, 8, va, 0x230, rd);
            asked++;
            if (o) { blends++; double off = fabs(o[0x40 / 4 + 3] - i * step); if (off > worst) worst = off; }
        }
    }
    printf("%d %.1f\n", blends, worst);
    return 0;
}
"""


@unittest.skipUnless(CLANG and sys.platform.startswith('linux'), 'clang on Linux')
class Motion2D(unittest.TestCase):
    def test_icons_stay_their_own(self):
        host = (ROOT / 'runtime/host.c').read_text()
        a = host.index('enum { UP_N = 32768'); b = host.index('/* the box a stretched picture is given')
        with tempfile.TemporaryDirectory() as d:
            d = Path(d)
            (d / 'windows.h').write_text(WINDOWS)
            (d / 'sim.c').write_text(SIM.replace('@@TABLE@@', host[a:b]))
            r = subprocess.run([CLANG, '-O1', '-w', '-D_GNU_SOURCE', '-I', str(d), '-I', str(ROOT / 'runtime'), str(d / 'sim.c'), '-lm', '-no-pie', '-Wl,--unresolved-symbols=ignore-all', '-o', str(d / 'sim')], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stderr[-3000:])
            def run(*a):
                r = subprocess.run([str(d / 'sim'), *map(str, a)], capture_output=True, text=True, timeout=30)
                self.assertEqual(r.returncode, 0, r.stderr)
                return float(r.stdout.split()[1])
            self.assertGreater(run(0, 0, 82), 20)   # (known by their count: they slide - what was seen)
            self.assertEqual(run(1, 0, 82), 0)      # (by their panes: each stays)
            self.assertEqual(run(1, 1, 82), 0)
            self.assertEqual(run(0, 1, 82), 0)      # (on the select screens no other is moved)
            self.assertEqual(run(0, 0, 82, 1), 0)   # (text, no pane known for it, on any menu: its words stay where they are)


if __name__ == '__main__':
    unittest.main()
