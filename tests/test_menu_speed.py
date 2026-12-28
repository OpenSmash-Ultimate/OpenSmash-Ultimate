"""The menus' speed when the PC draws fewer pictures than frame_rate says (the character select ran in slow motion at 240):
hle_frame_rate.c's own lines with a copy of the game's scheduler (main+0x374a0e8, main+0x374cbf0 in 13.0.5), which runs extra
logic frames for the refreshes it missed only in fights. And: no copies of memory while a select screen is up."""
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CLANG = shutil.which('clang')


def src(name):
    return (ROOT / 'runtime' / name).read_text(encoding='utf-8')


def part(s, start, end):
    i = s.index(start)
    return s[i:s.index(end, i)]


def program(old):
    f = src('hle_frame_rate.c')
    report = part(f, '    if (m > 1 && args[2]) {   /* the missed', '    {   /* (2026-12-04, the motion research')
    late = part(f, '    u32 refreshes = 1;   /*', '    /* (2026-12-07, a stage full')
    if old:
        i, j = late.index('int fight ='), late.index('if (fight) late')
        late = late[:i] + 'if (r > 1.2 || r < 0.8) late += r - 1;\n        ' + late[j + len('if (fight) '):]   # (as it was)
    step = part(f, '    u32 total = rest + own * 60 * refreshes', '    if (hz != 60 * m) {')
    return r'''
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
typedef uint8_t u8; typedef uint32_t u32; typedef uint64_t u64; typedef int32_t i32;
#define FR_STEP 1
#define FR_CATCHES_UP 2
static u32 fr_step = 15, rest; static float rt_ui_step; static i32 counter = 60; static int in_fight, written; volatile int rt_passes_short;
static u64 report_n, missed, made_up, slow_passes, slow_n, slow_wall, slow_busy, slow_max;
static void st32(u64 a, u32 v) { if (a == FR_STEP) fr_step = v; }
static u32 ld32(u64 a) { return 0; }
static u8 ld8(u64 a) { return (u8)in_fight; }
static u64 ld64(u64 a) { return report_n; }
static void st64(u64 a, u64 v) { report_n = v; }
int game_fight_on(void) { return in_fight; }
int net_match_now(void) { return 0; }
static u32 sched(void) {   /* (the scheduler, then what the end of the main loop adds) */
    counter -= (i32)fr_step;
    u32 ran = 0;
    while (counter <= 0) { ran++; counter += 60; }
    return ran + (in_fight ? (u32)report_n : 0);
}
static void end_of_pass(u64 took, u64 n) {
    u32 m = 4, hz = 240, own = 60; int ahead_gate = 0, behind_gate = 0; u64 busy_ns = 0, reported = n;
    u64 args[3] = {0, 0, 1};
    report_n = n;
''' + report + late + step + r'''
}
int main(void) {
    /* (ms a pass, each fourth longer: the select screen as logged - 5.7 on average -, on time, half the rate) */
    static const double plan[][2] = {{4.2, 10.2}, {4.1667, 4.1667}, {8.4, 8.4}, {5.0, 5.0}, {4.3, 4.9}, {4.1709, 4.1709}, {3.6, 5.86}};
    for (int fight = 0; fight < 2; fight++)
        for (int p = 0; p < 7; p++) {
            in_fight = fight; fr_step = 15; rest = 0; counter = 60; missed = 0; report_n = 0;
            double t = 0, shown = 0; u64 frames = 0; int early = 0;
            for (int i = 0; t < 60e3; i++) {
                double took = plan[p][i % 4 == 3];
                t += took;
                u64 at = (u64)(t / (1000.0 / 240)), n = 0;
                if ((double)at - shown > 1) n = at - (u64)shown - 1;   /* (refreshes since the last picture, less one) */
                shown = (double)at;
                end_of_pass((u64)(took * 1e6), n);
                early += fr_step != 15;
                frames += sched();
            }
            printf("%d %d %.2f\n", fight, p, frames / (t / 1e3));
            if (!fight && (p == 1 || p == 5) && early) return 1;
        }
    return 0;
}
'''


@unittest.skipUnless(CLANG, 'needs clang')
class MenuSpeed(unittest.TestCase):
    def run_it(self, old):
        with tempfile.TemporaryDirectory() as tmp:
            c = Path(tmp, 't.c')
            c.write_text(program(old))
            exe = Path(tmp, 't.exe')
            r = subprocess.run([CLANG, '-O1', '-w', str(c), '-o', str(exe)], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stderr)
            r = subprocess.run([str(exe)], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0)   # (on time, or a display at 239.76: not one step of another length)
            out = r.stdout
        return {(int(a), int(b)): float(v) for a, b, v in (line.split() for line in out.splitlines())}

    def test_speed(self):
        new, old = self.run_it(False), self.run_it(True)
        print(old, new, sep='\n')
        self.assertLess(old[0, 0], 50)                       # (the bug: slow motion on the select screen)
        for p in range(7):
            self.assertAlmostEqual(new[0, p], 60, delta=0.7)   # the menus at 60 logic frames a second
        for p in range(7):
            self.assertEqual(new[1, p], old[1, p])             # fights as they were

    def test_no_copies_on_the_select_screens(self):
        s = part(src('hle_rb_core.c'), 'int ra_pre_point(Cpu *c, u64 frame) {', '\n}\n')
        self.assertLess(s.index('if (up) return 1;'), s.index('rb_save(c, frame)'))


if __name__ == '__main__':
    unittest.main()
