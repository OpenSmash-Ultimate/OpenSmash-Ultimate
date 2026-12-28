"""The select screens' animations left out where they change nothing (runtime/hle_ui_anim.c): what is drawn is, at every
picture, what the game's own work at every picture gives. The real code on memory made here. And ipc_vi.c's wait for a
picture still being drawn, in the menus."""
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
#define InterlockedCompareExchange(p, v, c) __sync_val_compare_and_swap(p, c, v)
#define InterlockedExchange(p, v) __sync_lock_test_and_set(p, v)
#define InterlockedExchange64(p, v) __sync_lock_test_and_set(p, v)
#define InterlockedIncrement64(p) __sync_add_and_fetch(p, 1)
#include "hle_ui_anim.c"
volatile u32 rt_pass_no, rt_logic_pass;
volatile LONG rt_refresh_mult = 4;
int sel_any_up(void) { return 1; }
u64 rt_native(GuestFn *f, const char *n) { return 0; }
u64 rt_hook_function(u64 a, u64 b) { return 0; }
GuestFn *rt_lookup(u64 a) { return 0; }
enum { N = 40 };
#define ANIM(i) (ALIAS_BASE + 0x10000 + 0x100 * (u64)(i))
#define BIND(i) (ALIAS_BASE + 0x20000 + 0x100 * (u64)(i))
#define CURVES(i) (ALIAS_BASE + 0x30000 + 0x100 * (u64)(i))
#define PANE(i) (ALIAS_BASE + 0x40000 + 0x200 * (u64)(i))
#define MEM(i) (ALIAS_BASE + 0x60000 + 0x200 * (u64)(i))
static int calls;
static void game(Cpu *c) {   /* (Animate: the frame's values into what is bound) */
    u64 a = c->x[0], b = ld64(a + 0x30);
    u32 v = ld32(a + 0x20) * 7 + ld32(a + 0x40);
    calls++;
    for (u32 i = 0; i < ld16(a + 0x38); i++) {
        u64 to = ld64(b + 16 * i), k = ld64(b + 16 * i + 8);
        if (ld8(k + 0x1d)) st32(ld64(to + 8) + 4, v);
        else { st32(to + 0x30, v); st8(to + 0x58, ld8(to + 0x58) | 0x10); }
    }
}
int main(int argc, char **argv) {
    int before = argc > 1;   /* (the 2D laid out before the pass's logic, as the game does; or after it) */
    mmap((void *)ALIAS_BASE, 1 << 20, 3, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    mmap((void *)0x710523d000ull, 0x1000, 3, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    mmap((void *)0x710593b000ull, 0x1000, 3, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE, -1, 0);
    animate_orig = game;
    static Cpu c;
    for (int i = 0; i < N; i++) {   /* (0..: a pane each; 30, 31: the same pane; 32: a curve of a kind not known; 33: a material) */
        u64 pane = PANE(i == 31 ? 30 : i);
        st8(ANIM(i) + 0x24, 1); st16(ANIM(i) + 0x38, 1); st64(ANIM(i) + 0x30, BIND(i)); st32(ANIM(i) + 0x40, (u32)i);
        st64(BIND(i), pane); st64(BIND(i) + 8, CURVES(i));
        st8(CURVES(i) + 0x1c, 1); st8(CURVES(i) + 0x1d, i == 33); st32(CURVES(i) + 0x20, 0x40);
        memcpy((void *)(CURVES(i) + 0x40), i == 32 ? "FLXX" : i == 33 ? "FLMC" : "FLPA", 4);
        st64(PANE(33) + 8, MEM(33)); st64(PANE(33) + 0x18, MEM(33) + 0x100);
    }
    unsigned r = 1;
    int wrong = 0, n = 0, late32 = 0;
    for (int pass = 1; pass < 8000; pass++) {
        rt_pass_no = (u32)pass;
        r = r * 1103515245 + 12345;
        int gap = pass % 997 > 900 ? 3 : 4, logic = pass % gap == 0;
        st32(0x710523d000ull, (u32)logic);
        for (int half = 0; half < 2; half++) {
            if (half == before) {   /* the pass's logic */
                if (logic) for (int i = 0; i < N; i++) {
                    if ((r >> 8) % 5 != 0 || i % 3) st32(ANIM(i) + 0x20, ld32(ANIM(i) + 0x20) + (pass % 3000 < 2000));   /* (a while with nothing moving) */
                    if ((r >> (i % 16)) % 11 == 0) st32(PANE(i) + 0x30, r);   /* (it writes over a pane) */
                    if (pass % 1600 == 0) st64(BIND(i), PANE(i == 31 ? 30 : i) + (i < 20 ? 0x8000 * ((u64)pass / 1600 % 2) : 0));   /* (bound to another) */
                }
                continue;
            }
            int was = calls;
            for (int i = 0; i < N; i++) { c.x[0] = ANIM(i); animate(&c); }
            if (pass > 4000) n += calls - was;
            for (int i = 0; i < N; i++) {   /* (what every animation at every picture gives) */
                u32 have = i == 33 ? ld32(MEM(33) + 4) : ld32(ld64(BIND(i)) + 0x30);
                u32 want = ld32(ANIM(i == 30 ? 31 : i) + 0x20) * 7 + (u32)(i == 30 ? 31 : i);
                wrong += have != want;
            }
        }
        if (logic) rt_logic_pass = (u32)pass;
    }
    printf("%d %d\n", wrong, n * 100 / (N * 3999));
    return 0;
}
'''

READY = r'''
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
typedef uint64_t u64; typedef uint32_t u32; typedef int64_t LONG64; typedef int LONG;
typedef struct { LONG64 QuadPart; } LARGE_INTEGER;
enum { SLOTS = 3, QUEUED = 1 };
static struct { struct { int state; u64 queued_at; } slots[SLOTS]; } queue;
static u64 now = 1000000000ull, done;
static int fight;
static u64 job_ends;   /* (when the picture's work has run; 0: never submitted) */
u64 rt_now_ns(void) { return now; }
static void tick(void) { now += 20000; if (job_ends && now >= job_ends) done = 7; }
#define SwitchToThread() tick()
#define QueryPerformanceFrequency(f) ((f)->QuadPart = 1000000000)
#define QueryPerformanceCounter(f) ((f)->QuadPart = (LONG64)now)
#define queue_lock()
#define queue_unlock()
static u64 gpu_queue_done_count(void) { return done; }
int rb_on = 1;
int rb_online_match_now(void) { return 0; }
int rb_net_fight_now(void) { return 0; }
int game_fight_on(void) { return fight; }
volatile LONG rt_refresh_hz = 240;
#define fprintf(...)
static int ready_on = 1; static double ready_poll_ms = 12;
static volatile u64 ready_mark[SLOTS];
static void ready_init(void) {}
%s
/* how many refreshes the picture before stays, for work that ends so many ms after it was queued; and the longest wait */
static void run(double ms, int submitted) {
    u64 t0 = now; int stays = 0; double most = 0;
    done = 0;
    queue.slots[0].state = QUEUED; queue.slots[0].queued_at = now;
    ready_mark[0] = submitted ? 7 : 0; job_ends = submitted ? now + (u64)(ms * 1e6) : 0;
    for (;; stays++) {
        u64 a = now; int skip = vi_ready_skip();
        if ((now - a) / 1e6 > most) most = (now - a) / 1e6;
        if (!skip) break;
        while (now < a + 4166667) tick();
    }
    printf("%%d %%d %%.1f\n", stays, !submitted || done == 7, most);
}
int main(void) {
    run(0, 1); run(1.5, 1); run(6, 1); run(100, 1); run(0, 0);
    fight = 1; run(100, 1);
    return 0;
}
'''


def compiled(code, *args):
    with tempfile.TemporaryDirectory() as tmp:
        (Path(tmp) / 'windows.h').write_text(WINDOWS)
        c = Path(tmp, 't.c')
        c.write_text(code)
        exe = Path(tmp, 't')
        r = subprocess.run([CLANG, '-O1', '-w', '-I', tmp, '-I', str(ROOT / 'runtime'), str(c), '-lm', '-o', str(exe)], capture_output=True, text=True)
        assert r.returncode == 0, r.stderr
        return subprocess.run([str(exe), *args], capture_output=True, text=True).stdout.split()


@unittest.skipUnless(CLANG and sys.platform.startswith('linux'), 'needs clang, on Linux')
class UiAnim(unittest.TestCase):
    def test_the_same_pictures(self):
        for order in ([], ['before']):
            wrong, worked = compiled(SIM, *order)
            self.assertEqual(wrong, '0', order)      # (never a value but the game's own)
            self.assertLess(int(worked), 65, order)  # (and a good part of the work left out)

    def test_no_picture_half_drawn(self):
        s = (ROOT / 'runtime' / 'ipc_vi.c').read_text(encoding='utf-8')
        i, j = s.index('static int vi_slot_drawn('), s.index('/* Under the queue\'s lock: the oldest queued')
        out = compiled(READY % s[i:j])
        rows = [out[k:k + 3] for k in range(0, len(out), 3)]
        self.assertEqual([r[1] for r in rows[:5]], ['1'] * 5)               # (shown once drawn)
        self.assertEqual([int(r[0]) for r in rows[:2]], [0, 0])             # (drawn, or soon: this refresh)
        self.assertEqual(int(rows[2][0]), 1)
        self.assertLessEqual(max(float(r[2]) for r in rows[:5]), 2.6)       # (the refresh kept)
        self.assertLessEqual(int(rows[4][0]), 2)                            # (nothing submitted: a load is not held up)
        self.assertEqual(rows[5][1], '0')                                   # (a fight's own rule, as it was: 50 ms)


if __name__ == '__main__':
    unittest.main()
