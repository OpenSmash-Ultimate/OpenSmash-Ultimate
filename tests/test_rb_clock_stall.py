"""runtime/kernel.c SSBU_RB_CLOCK_STALL: the rollback's fixed clock runs for the other threads while the main thread is
stuck in a kernel wait mid-frame (a DLC Final Smash movie froze online rollback fights). Checked against the source:
the stall needs the game (it was reproduced and checked with Sephiroth's Final Smash, see the commit)."""
from pathlib import Path
import re
import unittest

ROOT = Path(__file__).resolve().parent.parent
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


class MovieFrames(unittest.TestCase):
    """SSBU_RB_MOVIE_FRAMES (hle_rb_movie.c, default 1 with SYNC): in a fight with the fixed clock the fighter manager's
    is_prepared_movie / is_end_movie answer by the logic frames since prepare_movie / start_movie, not by the decoder."""
    def test_switch(self):
        self.assertIn('getenv("SSBU_RB_MOVIE_FRAMES")', M)
        self.assertIn("movie_frames = !(e && *e == '0') && !(s && *s == '0');", M)   # SYNC=0 turns it off too
        self.assertIn('prep_frames = 30, end_frames = 300', M)

    def test_hooks(self):
        for a in ('0x7102141890ull, prepare_hook', '0x71021418a0ull, prepared_hook', '0x71021418f0ull, start_hook',
                  '0x7102141910ull, end_hook'):
            self.assertIn(a, M)
        self.assertIn('#define MOVIE_LOGIC_FRAME 0x71052c5184ull', M)

    def test_answers(self):
        self.assertIn('det = at >= 0 && f >= at && f - at >= prep_frames;', M)
        self.assertIn('det = at >= 0 && f >= at && f - at >= end_frames;', M)
        self.assertEqual(M.count('c->x[0] = (u64)det;'), 2)
        self.assertEqual(M.count('if (!rb_clock_fixed) return;'), 2)   # outside such a fight: the game's own answer

    def test_movie_now(self):
        self.assertIn('int kernel_rb_movie_now(void) {', K)
        self.assertIn('if (w > h) h = w;', body('void rb_clock_frame(int fight, u64 gpu_now) {'))


if __name__ == '__main__':
    unittest.main()
