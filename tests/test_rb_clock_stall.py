"""runtime/kernel.c SSBU_RB_CLOCK_STALL: the rollback's fixed clock runs for the other threads while the main thread is
stuck in a kernel wait mid-frame (a DLC Final Smash movie froze online rollback fights). Checked against the source:
the stall needs the game (it was reproduced and checked with Sephiroth's Final Smash, see the commit)."""
from pathlib import Path
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc
K = (ROOT / 'runtime' / 'kernel.c').read_text(encoding='utf-8')


def body(name):
    i = K.index(name)
    j = K.index('\n}\n', i)
    return K[i:j]


class ClockStall(unittest.TestCase):
    def test_switch(self):
        self.assertIn('getenv("SSBU_RB_CLOCK_STALL")', K)
        self.assertRegex(K, r'clock_stall_ms = e && \*e \? atoi\(e\) : 100;')   # default 100 ms, 0 off

    def test_ticks(self):
        t = body('u64 rt_ticks(void) {')
        self.assertIn('if (!rb_clock_fixed) return real_ticks() + (u64)rb_clock_off;', t)   # off a fight: as before
        self.assertIn('rb_vtick + rb_stall_add + tick_reads++', t)
        # only while the main thread is in a kernel wait, never for the main thread itself, past the bound
        self.assertIn('rb_main_wait_since && clock_stall_now() && GetCurrentThreadId() != rb_sp_tid', t)
        self.assertIn('rb_sp_ns + (u64)ms * 1000000', t)
        # a movie playing (a video engine job in the last 2 s): the shorter bound
        self.assertIn('h && now - h < 2000000000ull ? clock_stall_movie_ms : clock_stall_ms', t)
        self.assertIn('getenv("SSBU_RB_CLOCK_STALL_MOVIE")', K)
        self.assertIn('host1x_last_ns = rt_clock_ns();', (ROOT / 'runtime' / 'gpu_host1x.c').read_text(encoding='utf-8'))

    def test_safe_point(self):
        f = body('void rb_clock_frame(int fight, u64 gpu_now) {')
        # what a stall handed out is kept (never a step back), the safe point's time and thread taken
        self.assertLess(f.index('InterlockedExchange64(&rb_stall_lead, 0)'), f.index('rb_sp_ns = now_ns(); rb_sp_tid = GetCurrentThreadId();'))
        self.assertIn('rb_stall_add += (u64)lead;', f)
        self.assertIn('rb_stall_add = 0;', f)                                  # a new fight starts from nothing
        self.assertRegex(f, r'rb_vtick \+= rb_stall_add; rb_stall_add = 0;')   # the fight's end goes on from it

class ClockStallSync(unittest.TestCase):
    """SSBU_RB_CLOCK_STALL_SYNC (default 1): a stall's time is handed out within the frame only (at most 7/8 of a pass,
    not kept), so the clock stays the same function of the logic frame on both games of a pair; 0 = as above."""
    def test_switch(self):
        self.assertIn('getenv("SSBU_RB_CLOCK_STALL_SYNC")', K)
        self.assertIn("clock_stall_sync = !(y && *y == '0');", K)
        self.assertIn('static int clock_stall_sync = 1;', K)

    def test_cap(self):
        self.assertIn('return (LONG64)(320000 / (m > 1 ? (u64)m : 1)) * 7 / 8;', body('static LONG64 rb_stall_cap(void)'))

    def test_ticks(self):
        t = body('u64 rt_ticks(void) {')
        s = t[t.index('if (clock_stall_sync) {'):t.index('} else {')]
        self.assertIn('lead = cap;', s)                                     # in the frame: up to the cap
        self.assertIn('rb_stall_max(&rb_stall_inframe, lead);', s)          # (counted, not kept)
        # kept (rb_stall_lead -> rb_stall_add) only past the cap and SSBU_RB_CLOCK_STALL ms more: a real freeze
        self.assertIn('u64 late = from + (u64)cap * 625 / 12 + (u64)clock_stall_ms * 1000000;', s)
        self.assertIn('if (over > 0) rb_stall_max(&rb_stall_lead, over);', s)
        old = t[t.index('} else {'):]
        self.assertIn('rb_stall_max(&rb_stall_lead, lead);', old)          # SYNC=0: every stall kept, as before

    def test_safe_point(self):
        f = body('void rb_clock_frame(int fight, u64 gpu_now) {')
        self.assertIn('InterlockedExchange64(&rb_stall_inframe, 0)', f)
        self.assertNotIn('rb_stall_add += (u64)inf', f)                     # the in-frame time never goes in the clock


class ClockMovieReal(unittest.TestCase):
    """SSBU_RB_CLOCK_MOVIE_REAL (default 1 with SYNC): while a movie plays in a fixed-clock fight the other threads read
    real time (continued from the fixed clock, never below it), the main thread the fixed clock; after it they never
    read less than the most they had."""
    def test_switch(self):
        self.assertIn('getenv("SSBU_RB_CLOCK_MOVIE_REAL")', K)
        self.assertIn("clock_movie_real = clock_stall_sync && !(r && *r == '0');", K)   # SYNC=0: off too

    def test_ticks(self):
        t = body('u64 rt_ticks(void) {')
        m = t[t.index('if (rb_movie_hi && GetCurrentThreadId() != rb_sp_tid) {'):t.index('if (rb_main_wait_since')]
        self.assertIn('u64 r = real_ticks() + (u64)rb_movie_off;', m)
        self.assertIn('if (r > v) v = r;', m)                       # never below the fixed clock
        self.assertIn('if (v < hi) return hi + tick_reads;', m)      # after the movie: never back

    def test_safe_point(self):
        f = body('void rb_clock_frame(int fight, u64 gpu_now) {')
        self.assertIn('int on = fight && rb_clock_fixed && h && h + 2000000000ull > rb_sp_ns;', f)
        self.assertIn('rb_movie_off = (i64)(at - real_ticks());', body('static void movie_begin(void) {'))
        self.assertIn('if (!fight || !rb_clock_fixed) rb_movie_hi = 0;', f)


M = (ROOT / 'runtime' / 'hle_rb_movie.c').read_text(encoding='utf-8')
MH = (ROOT / 'runtime' / 'hle_rb_movie.h').read_text(encoding='utf-8')


class MovieFrames(unittest.TestCase):
    """SSBU_RB_MOVIE_FRAMES (hle_rb_movie.c, default 1 with SYNC): in a fight with the fixed clock the fighter manager's
    is_prepared_movie / is_end_movie answer by the logic frames since prepare_movie / start_movie, not by the decoder."""
    def test_switch(self):
        self.assertIn('getenv("SSBU_RB_MOVIE_FRAMES")', M)
        self.assertIn("movie_frames = !(e && *e == '0') && !(s && *s == '0');", M)   # SYNC=0 turns it off too
        self.assertIn('prep_frames = 30, end_frames = 300', M)

    def test_hooks(self):
        for a in ('0x7102141890ull, prepare_hook', '0x71021418a0ull, prepared_hook', '0x71021418f0ull, start_hook',
                  '0x7102141900ull, start_2d_hook', '0x7102141910ull, end_hook'):
            self.assertIn(a, M)
        self.assertIn('#define MOVIE_LOGIC_FRAME 0x71052c5184ull', M)

    def test_answers(self):
        self.assertIn('det = at >= 0 && f >= at && f - at >= prep_frames;', M)
        self.assertIn('end = movie.start_2d ? end_2d_frames : end_frames, det = at >= 0 && f >= at && f - at >= end;', M)
        self.assertIn('end_2d_frames = 400;', M)   # Steve's movie
        self.assertEqual(M.count('c->x[0] = (u64)det;'), 2)
        self.assertEqual(M.count('if (!rb_clock_fixed) return;'), 2)   # outside such a fight: the game's own answer

    def test_movie_now(self):
        self.assertIn('int kernel_rb_movie_now(void) {', K)
        self.assertIn('if (w > h) h = w;', body('void rb_clock_frame(int fight, u64 gpu_now) {'))


# hle_rb_movie.c as it is, compiled beside stand-ins for the two headers of the runtime it includes: which hooks go in is the test's
READY_HOST = r'''
#pragma once
#include <stdlib.h>
typedef unsigned long long u64; typedef unsigned u32;
typedef struct { u64 x[31]; } Cpu; typedef void GuestFn(Cpu *);
static u64 missing;   /* (the function that is not where it should be) */
static int asked;
static u64 ld64(u64 a) { return a ? 0 : 0; }
static u32 frame;     /* (the logic frame) */
static u32 ld32(u64 a) { return a == 0x71052c5184ull ? frame : 0; }
static void none(Cpu *c) { c->x[0] = 0; }   /* (the game's own answer: this PC's decoder is never ready and never over) */
static u64 rt_native(GuestFn *f, const char *n) { return f && n ? 1 : 0; }
static u64 rt_hook_function(u64 at, u64 by) { asked++; return at == missing || !by ? 0 : at; }
static GuestFn *rt_lookup(u64 a) { return a ? none : NULL; }
'''
READY_HOOKS = r'''
#pragma once
enum { FRAME_HOOK_END, FRAME_ORDER_NETPLAY = 150 };
typedef void FrameHookFn(Cpu *, const u64 *, void *);
static FrameHookFn *frame_end;
static int frame_hook_add(int p, int o, FrameHookFn *b, FrameHookFn *a, void *x) { (void)p; (void)o; (void)a; (void)x; frame_end = b; return 1; }
'''
READY_WINDOWS = r'''
#pragma once
typedef int LONG;
#define InterlockedExchange(p, v) __atomic_exchange_n(p, v, __ATOMIC_SEQ_CST)
static u64 GetTickCount64(void) { return 0; }
static void Sleep(int ms) { (void)ms; }
'''
READY_MAIN = r'''
#include "hle_rb_movie.c"
volatile int rb_clock_fixed;
int kernel_rb_switch(void) { return 1; }
int kernel_rb_movie_now(void) { return 0; }
int main(int argc, char **argv) {   /* the missing function's address or 0; prints: ready before the first frame, after it, hooks asked for */
    missing = argc > 1 ? strtoull(argv[1], NULL, 16) : 0;
    int before = rb_movie_ready();
    for (int i = 0; i < 3 && frame_end; i++) frame_end(NULL, NULL, NULL);
    printf("%d %d %d\n", before, rb_movie_ready(), asked);
    if (argc < 3 || !rb_movie_ready()) return 0;
    /* a movie prepared at 100 and started at 130; at 200 a frame run on a wrong guess prepares another; a load takes that frame back, if
     * asked to (argv[2] 1; 2: the first movie is Steve's, started the other way, and the wrong guess starts the second one too). Prints: the
     * state's two frames, those after the wrong guess, those after the load, over one frame before its end and at it */
    int steve = atoi(argv[2]) == 2, end = steve ? 530 : 430;
    Cpu c = {{0}}; RbMovie kept, now; rb_clock_fixed = 1;
    frame = 100; prepare_hook(&c); frame = 129; prepared_hook(&c); printf("%d", (int)c.x[0]); frame = 130; prepared_hook(&c); printf(" %d", (int)c.x[0]);
    if (steve) start_2d_hook(&c); else start_hook(&c);
    frame = 199; rb_movie_save(&kept); printf(" %lld %lld", kept.prep_at, kept.start_at);
    frame = 200; prepare_hook(&c); if (steve) start_hook(&c);
    rb_movie_save(&now); printf(" %lld %lld", now.prep_at, now.start_at);
    if (atoi(argv[2])) rb_movie_load(&kept);
    rb_movie_save(&now); printf(" %lld %lld", now.prep_at, now.start_at);
    frame = end - 1; end_hook(&c); printf(" %d", (int)c.x[0]); frame = end; end_hook(&c); printf(" %d\n", (int)c.x[0]);
    return 0;
}
'''


CC = cc.CLANG if os.name == 'nt' else 'cc'
HAVE_CC = os.path.exists(CC) or shutil.which(CC) is not None


class MovieHooksMissing(unittest.TestCase):
    """A game whose movie hooks did not all go in would answer from its own decoder and go out of step: it offers no rollback."""
    @unittest.skipUnless(HAVE_CC, 'no C compiler')
    def test_ready(self):
        with tempfile.TemporaryDirectory() as tmp:
            d = Path(tmp)
            for name, text in (('host.h', READY_HOST), ('frame_hooks.h', READY_HOOKS), ('windows.h', READY_WINDOWS), ('main.c', READY_MAIN),
                               ('hle_rb_movie.c', M), ('hle_rb_movie.h', MH)):
                (d / name).write_text(text, encoding='utf-8')
            exe = d / ('t.exe' if os.name == 'nt' else 't')
            args = ['/nologo', '/O1', *cc.LINK_FLAGS, '/I' + tmp, str(d / 'main.c'), '/Fo' + str(d / 't.obj'), '/Fe' + str(exe),
                    '/link', *cc.LINK_OPTIONS] if os.name == 'nt' else ['-O1', '-I', tmp, str(d / 'main.c'), '-o', str(exe)]
            r = subprocess.run([CC, *args], capture_output=True, text=True, errors='replace')
            self.assertEqual(r.returncode, 0, r.stdout[-1000:] + r.stderr[-2000:])

            def run(missing='0', *more, **switches):
                e = {k: v for k, v in os.environ.items() if not k.startswith('SSBU_RB_')}
                e.update(switches)
                r = subprocess.run([str(exe), missing, *more], capture_output=True, text=True, env=e, timeout=30)
                return r.stdout.strip(), r.stderr
            self.assertEqual(run()[0], '0 1 5')   # not before the hooks are in; then yes
            for a in ('7102141890', '71021418a0', '71021418f0', '7102141900', '7102141910'):
                out, log = run(a)
                self.assertEqual(out, '0 0 5', a)   # any one missing: no
                self.assertIn('no rollback online in this session', log)
            self.assertEqual(run(SSBU_RB_MOVIE_FRAMES='0')[0], '1 1 0')   # switched off by hand (tests): as before
            self.assertEqual(run(SSBU_RB_CLOCK_STALL_SYNC='0')[0], '1 1 0')
            # a second movie prepared on a wrong guess while one plays: the load puts the first one's frames back, and it ends at 130 + 300
            self.assertEqual(run('0', '1')[0].splitlines()[1], '0 1 100 130 200 -1 100 130 0 1')
            self.assertEqual(run('0', '0')[0].splitlines()[1], '0 1 100 130 200 -1 200 -1 0 0')   # without the load's part it never ends
            # Steve's: over at 130 + 400, not at 399, though the frame taken back had started one of the other kind
            self.assertEqual(run('0', '2')[0].splitlines()[1], '0 1 100 130 200 200 100 130 0 1')

    def test_part_of_a_state(self):
        """kept with each save and put back by each load, whole: a value beside the struct would be left out"""
        s = (ROOT / 'runtime' / 'hle_rb_state.c').read_text(encoding='utf-8')
        self.assertEqual((s.count('rb_movie_save(&s->movie);'), s.count('rb_movie_load(&s->movie);')), (1, 1))
        self.assertLess(s.index('kernel_rb_load(s->kernel);'), s.index('rb_movie_load(&s->movie);'))
        self.assertIn('static RbMovie movie = {-1, -1, 0};', M)
        self.assertNotIn('volatile long long', M)

    def test_asked_at_the_set_up(self):
        core = (ROOT / 'runtime' / 'hle_rb_core.c').read_text(encoding='utf-8')
        s = core[core.index('static int online_setup_try(u64 st) {'):]
        s = s[:s.index('\n}\n')]
        ready = s.index('if (!rb_movie_ready()) {')
        self.assertLess(s.index('played here alone'), ready)   # a match with no other game is no matter of netcode
        self.assertLess(ready, s.index('if (peers != 1) {'))
        self.assertLess(ready, s.index('rbl_relay_online('))
        self.assertIn('|| !rb_movie_ready() || !rt_ww_whole()) return;', core)   # and no HERE, so the other game does not wait on


if __name__ == '__main__':
    unittest.main()
