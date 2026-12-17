"""The opponent-quit notice (runtime/quit_notice.h's rules and hle_rb_core.c's QUIT_NOTICE_062 / QUIT_NOTICE_063 blocks; runtime/hle_rb_core.c quit_watch): after a 1-on-1 rollback
fight that ended normally, the other game silent for a few seconds, its silence begun at or soon after the end, gets a
message; a game gone before the end, or still heard after the window, gets none. SSBU_QUIT_NOTICE=0 arms nothing. The
header is built alone with clang (clang-cl on Windows), with the 0.6.2 rules taken from hle_rb_core.c (kept out of the
header so an update compiles only the changed runtime files); the wiring is read as text."""
from pathlib import Path
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc  # noqa: E402

if os.name == 'nt':
    HAVE_CLANG = os.path.exists(cc.CLANG) or shutil.which(cc.CLANG) is not None
else:
    HAVE_CLANG = shutil.which('clang') is not None

SOURCE = r'''#include <stdio.h>
#include "quit_notice.h"
@@QUIT_NOTICE_062@@
@@QUIT_NOTICE_063@@
#define CHECK(x) do { if (!(x)) { printf("failed: %s (line %d)\n", #x, __LINE__); return 1; } } while (0)
#define STEPL(last, now, link) quit_notice_step(end, last, now, 3000, 20000, 10000, 60000, link)
#define STEP(last, now) STEPL(last, now, 300)
int main(void) {
    double end = 100000;
    /* the other game closed at the last KO, 1 s before this game's fight ended: shown once 3 s silent */
    CHECK(STEP(end - 1000, end + 500) == QUIT_NOTICE_WAIT);
    CHECK(STEP(end - 1000, end + 1999) == QUIT_NOTICE_WAIT);
    CHECK(STEP(end - 1000, end + 2000) == QUIT_NOTICE_SHOW);
    /* closed 5 s into the results */
    CHECK(STEP(end + 5000, end + 7000) == QUIT_NOTICE_WAIT);
    CHECK(STEP(end + 5000, end + 8000) == QUIT_NOTICE_SHOW);
    /* a normal end: heard all along, and past the window: nothing */
    for (double t = end; t < end + 20000; t += 200) CHECK(STEP(t - 16, t) == QUIT_NOTICE_WAIT);
    CHECK(STEP(end + 20100, end + 20116) == QUIT_NOTICE_STOP);
    /* a game that left later (its results over, a new search): nothing */
    CHECK(STEP(end + 30000, end + 34000) == QUIT_NOTICE_STOP);
    /* gone before the end (the fight's own box) or never heard: nothing */
    CHECK(STEP(end - 15000, end + 100) == QUIT_NOTICE_STOP);
    CHECK(STEP(0, end + 100) == QUIT_NOTICE_STOP);
    /* the watch ends a minute after the end */
    CHECK(STEP(end + 19000, end + 21000) == QUIT_NOTICE_WAIT);
    CHECK(STEP(end + 60000, end + 60100) == QUIT_NOTICE_STOP);
    /* this game's own relay link in doubt (silent 2.6 s, or not joined): never "Opponent disconnected", waits, gives up at 60 s */
    CHECK(STEPL(end - 1000, end + 4000, 2600) == QUIT_NOTICE_WAIT);
    CHECK(STEPL(end - 1000, end + 4000, -1) == QUIT_NOTICE_WAIT);
    CHECK(STEPL(end - 1000, end + 60100, 9000) == QUIT_NOTICE_STOP);
    CHECK(STEPL(end - 1000, end + 9000, 400) == QUIT_NOTICE_SHOW);   /* (link back: shown) */
    /* SSBU_QUIT_NOERR: the game's error from its fight netcode's end, only after the notice, only codes -0x3e1 / -0x3de */
    CHECK(quit_notice_drop_error(end + 15000, end, -0x3e1, 1) == 1);
    CHECK(quit_notice_drop_error(end + 15000, end, -0x3de, 1) == 1);
    CHECK(quit_notice_drop_error(end + 15000, end, -0x3dd, 1) == 1);
    CHECK(quit_notice_drop_error(end + 15000, 0, -0x3e1, 1) == 0);
    CHECK(quit_notice_drop_error(end + 15000, end, -0x3e1, 0) == 0);
    CHECK(quit_notice_drop_error(end + 15000, end, -0x3e0, 1) == 0);
    CHECK(quit_notice_drop_error(end + 121000, end, -0x3e1, 1) == 0);
    /* (10/12 night) THE ORDER: the other game gone 0.4 s after the end, the station handler's -989 at 0.45 s (run qn_key_rb),
     * the notice decided only at 3.4 s. The error is held, then dropped at the decision: never queued. */
    {   double gone = end + 400, err = end + 450;
        CHECK(STEP(gone, err) == QUIT_NOTICE_WAIT);                    /* not decided when the error comes */
        CHECK(quit_notice_drop_error(err, 0, -0x3dd, 1) == 0);          /* (the rule alone let it through: the failure) */
        CHECK(quit_notice_hold(err, end, 0, -0x3dd, 1, 300) == 1);      /* held */
        int dropped = 0;
        for (double t = err; t < err + 8000 && !dropped; t += 16) {   /* the game's frame ends; the watch decides meanwhile */
            int d = STEP(gone, t), h = quit_notice_held(t, err, gone, d, 3000);
            CHECK(h != QUIT_HELD_QUEUE);
            if (h == QUIT_HELD_DROP) { dropped = 1; CHECK(t >= gone + 3000 && t < gone + 3100); }
        }
        CHECK(dropped);
    }
    /* the other game still up (the game queued -989 because the other closed its session): heard after the hold, queued */
    {   double err = end + 450; int queued = 0;
        CHECK(quit_notice_hold(err, end, 0, -0x3dd, 1, 300) == 1);
        for (double t = err; t < err + 8000 && !queued; t += 16) {
            int d = STEP(t - 50, t), h = quit_notice_held(t, err, t - 50, d, 3000);
            CHECK(h != QUIT_HELD_DROP);
            if (h == QUIT_HELD_QUEUE) { queued = 1; CHECK(t <= err + 600); }
        }
        CHECK(queued);
    }
    /* this game's own link: in doubt at the error, never held; lost after the hold, the notice waits and the error is queued */
    CHECK(quit_notice_hold(end + 450, end, 0, -0x3dd, 1, 2600) == 0);
    CHECK(quit_notice_hold(end + 450, end, 0, -0x3dd, 1, -1) == 0);
    {   double gone = end + 400, err = end + 450; int queued = 0;
        for (double t = err; t < err + 8000 && !queued; t += 16) {
            int d = STEPL(gone, t, 9000), h = quit_notice_held(t, err, gone, d, 3000);
            CHECK(h != QUIT_HELD_DROP);
            if (h == QUIT_HELD_QUEUE) { queued = 1; CHECK(t > err + 6000); }
        }
        CHECK(queued);
    }
    /* given up (STOP) or a watch ended: queued; held only for those codes, those callers, in the window, before a decision */
    CHECK(quit_notice_held(end + 1000, end + 450, end + 400, QUIT_NOTICE_STOP, 3000) == QUIT_HELD_QUEUE);
    CHECK(quit_notice_held(end + 1000, end + 450, end + 400, QUIT_NOTICE_SHOW, 3000) == QUIT_HELD_DROP);
    CHECK(quit_notice_hold(end + 450, end, 0, -0x3e0, 1, 300) == 0);
    CHECK(quit_notice_hold(end + 450, end, 0, -0x3dd, 0, 300) == 0);
    CHECK(quit_notice_hold(end + 450, end, 1, -0x3dd, 1, 300) == 0);
    CHECK(quit_notice_hold(end + 450, 0, 0, -0x3dd, 1, 300) == 0);         /* (no watch: a mid-match quit, no notice armed) */
    CHECK(quit_notice_hold(end - 100, end, 0, -0x3dd, 1, 300) == 0);       /* (before the fight's end) */
    CHECK(quit_notice_hold(end + 20100, end, 0, -0x3dd, 1, 300) == 0);     /* (past the window) */
    CHECK(quit_notice_hold(end + 19000, end, 0, -0x3e1, 1, 300) == 1);
    /* (0.6.2) armed only for a Quickplay 1-on-1: not a Battle Arena's (20), not a Local Wireless room's */
    CHECK(quit_notice_armed_for(14, 0) == 1);
    CHECK(quit_notice_armed_for(20, 0) == 0);
    CHECK(quit_notice_armed_for(14, 1) == 0);
    CHECK(quit_notice_armed_for(1, 1) == 0);
    /* (0.6.2) the game's own netcode: the silence must begin within 5 s (a 0.6.0 Quickplay log: begun 11.5 s after the end,
     * the other game up, "Opponent disconnected" shown): nothing then; a game closed at the last KO still shown */
    CHECK(quit_notice_step(end, end + 11500, end + 14700, 3000, QUIT_NOTICE_LATE_GN_MS, 1500, 60000, 235) == QUIT_NOTICE_STOP);
    CHECK(quit_notice_step(end, end + 400, end + 3400, 3000, QUIT_NOTICE_LATE_GN_MS, 1500, 60000, 235) == QUIT_NOTICE_SHOW);
    /* (0.6.2) a Battle Arena's session-end error (-984, 0.5 s after the fight's normal end in the 0.6.0 logs): dropped only
     * then - that caller, that code, within 10 s, this game's own link alive, after such an end */
    CHECK(quit_notice_room_end_drop(end + 500, end, -0x3d8, 1, 125) == 1);
    CHECK(quit_notice_room_end_drop(end + 500, 0, -0x3d8, 1, 125) == 0);       /* (no Battle Arena fight ended: as before) */
    CHECK(quit_notice_room_end_drop(end + 500, end, -0x3d8, 0, 125) == 0);     /* (another caller) */
    CHECK(quit_notice_room_end_drop(end + 500, end, -0x3dd, 1, 125) == 0);     /* (another code) */
    CHECK(quit_notice_room_end_drop(end + 10100, end, -0x3d8, 1, 125) == 0);   /* (too late: a real loss later in the arena) */
    CHECK(quit_notice_room_end_drop(end - 100, end, -0x3d8, 1, 125) == 0);     /* (before the end: mid-fight) */
    CHECK(quit_notice_room_end_drop(end + 500, end, -0x3d8, 1, 2600) == 0);    /* (this game's own link in doubt: a real error) */
    CHECK(quit_notice_room_end_drop(end + 500, end, -0x3d8, 1, -1) == 0);
    /* (0.6.3, SSBU_RB_QP_END_DROP) a Quickplay rollback match's end (0.6.2 player log, every rollback match): the station
     * handler's -989 0.02-0.05 s after the end, held, the other game heard again ~0.5 s on and up in its results - 0.6.2 queued
     * it ("Connection error", no rematch). Its LEFT at the same end frame: dropped, never queued. */
    {   double err = end + 40; unsigned ef = 13677; int dropped = 0;
        CHECK(quit_notice_hold(err, end, 0, -0x3dd, 1, 656) == 1);
        for (double t = err; t < err + 8000 && !dropped; t += 16) {
            double last = t - 50;
            int d = STEP(last, t), h = quit_notice_held(t, err, last, d, 3000);
            int r = quit_notice_qp_end(h, t, end, err, -0x3dd, 1, 1, ef, end + 80, ef, last, 300);
            CHECK(r != QUIT_HELD_QUEUE);
            if (r == QUIT_HELD_DROP) { dropped = 1; CHECK(h == QUIT_HELD_QUEUE && t > err + 500 && t <= err + 600); }
        }
        CHECK(dropped);
        /* (0.6.2 behaviour, the switch at 0: the same match queued - the test above's "other game still up") */
        CHECK(quit_notice_held(err + 560, err, err + 550, QUIT_NOTICE_WAIT, 3000) == QUIT_HELD_QUEUE);
        /* its LEFT a little later (a high ping): held on, dropped once it comes */
        CHECK(quit_notice_qp_end(QUIT_HELD_QUEUE, err + 600, end, err, -0x3dd, 1, 1, ef, 0, 0, err + 590, 300) == QUIT_HELD_KEEP);
        CHECK(quit_notice_qp_end(QUIT_HELD_QUEUE, err + 900, end, err, -0x3dd, 1, 1, ef, err + 850, ef + 1, err + 890, 300) == QUIT_HELD_DROP);
        /* ... never: queued after QUIT_QP_LEFT_WAIT_MS, as 0.6.2 */
        CHECK(quit_notice_qp_end(QUIT_HELD_QUEUE, err + 1499, end, err, -0x3dd, 1, 1, ef, 0, 0, err + 1490, 300) == QUIT_HELD_KEEP);
        CHECK(quit_notice_qp_end(QUIT_HELD_QUEUE, err + 1500, end, err, -0x3dd, 1, 1, ef, 0, 0, err + 1490, 300) == QUIT_HELD_QUEUE);
        /* a LEFT of another fight (its frame far off, or from an earlier match): not this end */
        CHECK(quit_notice_qp_end(QUIT_HELD_QUEUE, err + 1600, end, err, -0x3dd, 1, 1, ef, end + 80, ef - 600, err + 1590, 300) == QUIT_HELD_QUEUE);
        CHECK(quit_notice_qp_end(QUIT_HELD_QUEUE, err + 1600, end, err, -0x3dd, 1, 1, ef, end - 2500, ef, err + 1590, 300) == QUIT_HELD_QUEUE);
        CHECK(quit_notice_qp_end(QUIT_HELD_QUEUE, err + 600, end, err, -0x3dd, 1, 1, ef + 30, end + 80, ef, err + 590, 300) == QUIT_HELD_DROP);
        CHECK(quit_notice_qp_end(QUIT_HELD_QUEUE, err + 1600, end, err, -0x3dd, 1, 1, ef + 31, end + 80, ef, err + 1590, 300) == QUIT_HELD_QUEUE);
        /* a real disconnect: the other game silent after its LEFT - held (KEEP), then "Opponent disconnected" (DROP by the
         * notice): the rule leaves both as they are, and never drops what the notice queues */
        {   double gone = end + 100; int shown = 0;
            for (double t = err; t < err + 8000 && !shown; t += 16) {
                int d = STEP(gone, t), h = quit_notice_held(t, err, gone, d, 3000);
                int r = quit_notice_qp_end(h, t, end, err, -0x3dd, 1, 1, ef, end + 80, ef, gone, 300);
                CHECK(r == h && r != QUIT_HELD_QUEUE);
                if (r == QUIT_HELD_DROP) { shown = 1; CHECK(d == QUIT_NOTICE_SHOW); }
            }
            CHECK(shown);
        }
        CHECK(quit_notice_qp_end(QUIT_HELD_QUEUE, err + 4000, end, err, -0x3dd, 1, 1, ef, end + 80, ef, end + 30, 300) == QUIT_HELD_QUEUE); /* (not heard after the error: the notice given up, its error queued) */
        /* only then: a rollback end (not the game's own netcode, no watch), that code, the station handler, at the end, own link alive */
        CHECK(quit_notice_qp_end(QUIT_HELD_QUEUE, err + 600, end, err, -0x3dd, 1, 0, ef, end + 80, ef, err + 590, 300) == QUIT_HELD_QUEUE);
        CHECK(quit_notice_qp_end(QUIT_HELD_QUEUE, err + 600, 0, err, -0x3dd, 1, 1, ef, end + 80, ef, err + 590, 300) == QUIT_HELD_QUEUE);
        CHECK(quit_notice_qp_end(QUIT_HELD_QUEUE, err + 600, end, err, -0x3e1, 1, 1, ef, end + 80, ef, err + 590, 300) == QUIT_HELD_QUEUE);
        CHECK(quit_notice_qp_end(QUIT_HELD_QUEUE, err + 600, end, err, -0x3dd, 0, 1, ef, end + 80, ef, err + 590, 300) == QUIT_HELD_QUEUE);
        CHECK(quit_notice_qp_end(QUIT_HELD_QUEUE, end + 2700, end, end + 2100, -0x3dd, 1, 1, ef, end + 80, ef, end + 2690, 300) == QUIT_HELD_QUEUE);  /* (outside the end's window) */
        CHECK(quit_notice_qp_end(QUIT_HELD_QUEUE, end + 600, end, end - 10, -0x3dd, 1, 1, ef, end + 80, ef, end + 590, 300) == QUIT_HELD_QUEUE);     /* (mid-fight) */
        CHECK(quit_notice_qp_end(QUIT_HELD_QUEUE, err + 600, end, err, -0x3dd, 1, 1, ef, end + 80, ef, err + 590, 2600) == QUIT_HELD_QUEUE);         /* (own link in doubt) */
        CHECK(quit_notice_qp_end(QUIT_HELD_QUEUE, err + 600, end, err, -0x3dd, 1, 1, ef, end + 80, ef, err + 590, -1) == QUIT_HELD_QUEUE);
    }
    puts("ok");
    return 0;
}
'''


def read(rel):
    return (ROOT / rel).read_text(encoding='utf-8-sig')


def block_062():
    """hle_rb_core.c's 0.6.2 rules (armed_for, LATE_GN, room_end_drop), between its QUIT_NOTICE_062 markers."""
    core = read('runtime/hle_rb_core.c')
    a = core.index('/* QUIT_NOTICE_062 begin')
    return core[a:core.index('/* QUIT_NOTICE_062 end */', a)]


def block_063():
    """hle_rb_core.c's 0.6.3 rule (qp_end: SSBU_RB_QP_END_DROP), between its QUIT_NOTICE_063 markers."""
    core = read('runtime/hle_rb_core.c')
    a = core.index('/* QUIT_NOTICE_063 begin')
    return core[a:core.index('/* QUIT_NOTICE_063 end */', a)]


@unittest.skipUnless(HAVE_CLANG, 'needs clang-cl on Windows (deps\\llvm, or Visual Studio\'s C++ Clang tools), or clang')
class QuitNoticeRules(unittest.TestCase):
    def test_rules(self):
        with tempfile.TemporaryDirectory(prefix='quitnotice ') as tmp:
            src = os.path.join(tmp, 'quitnotice.c')
            Path(src).write_text(SOURCE.replace('@@QUIT_NOTICE_062@@', block_062()).replace('@@QUIT_NOTICE_063@@', block_063()))
            if os.name == 'nt':
                exe = os.path.join(tmp, 'quitnotice.exe')
                cmd = [cc.CLANG, '/nologo', *cc.LINK_FLAGS, '/I', str(ROOT / 'runtime'), src, '/Fe' + exe, '/Fo' + tmp + os.sep,
                       '/link', *cc.LINK_OPTIONS]
            else:
                exe = os.path.join(tmp, 'quitnotice')
                cmd = ['clang', '-O1', '-w', '-I', str(ROOT / 'runtime'), src, '-o', exe]
            r = subprocess.run(cmd, capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            r = subprocess.run([exe], capture_output=True, text=True, timeout=30)
            self.assertEqual((r.returncode, r.stdout.strip()), (0, 'ok'), r.stdout)


class QuitNoticeWiring(unittest.TestCase):
    def test_text_only_opponent_disconnected(self):
        self.assertIn('#define QUIT_NOTICE_TEXT "Opponent disconnected"\n', read('runtime/quit_notice.h'))

    def test_062_rules_after_the_header(self):
        """(0.6.2) The 0.6.2 rules sit in hle_rb_core.c right after the header (none of them in it: no runtime header changed)."""
        core = read('runtime/hle_rb_core.c')
        self.assertLess(core.index('#include "quit_notice.h"'), core.index('/* QUIT_NOTICE_062 begin'))
        b = block_062()
        for name in ('static int quit_notice_armed_for(', '#define QUIT_NOTICE_LATE_GN_MS', 'static int quit_notice_room_end_drop('):
            self.assertIn(name, b)
            self.assertNotIn(name, read('runtime/quit_notice.h'))

    def test_error_hook_narrow(self):
        """SSBU_QUIT_NOERR: the error queue hook drops only calls from the fight netcode's end, after the notice; else the original."""
        core = read('runtime/hle_rb_core.c')
        hook = core[core.index('static void quit_errq_hook(Cpu *c) {'):]
        hook = hook[:hook.index('\n}\n')]
        self.assertIn('(lr >= QUIT_FIGHT_END_LO && lr < QUIT_FIGHT_END_HI) || lr == QUIT_STATION_GONE_1', hook)
        self.assertIn('quit_notice_drop_error(now_ms(), gone, code, from_end)', hook)
        self.assertIn('getenv("SSBU_QUIT_NOERR")', hook)
        self.assertTrue(hook.rstrip().endswith('quit_errq_orig(c);'))
        self.assertIn('quit_hold(c, gen, code)) return;', hook)

    def test_held_error_back_on_the_game_thread(self):
        """The hold: a held error goes back to the game's queue from the frame end (the game's thread), on a copy of its context."""
        core = read('runtime/hle_rb_core.c')
        fe = core[core.index('static void frame_end_after(Cpu *c, const u64 args[8], void *ctx) {'):]
        fe = fe[:fe.index('\n}\n')]
        self.assertIn('quit_held_tick(c);', fe)
        self.assertLess(fe.index('quit_held_tick(c);'), fe.index('if (!rb_on'))
        tick = core[core.index('static void quit_held_tick(Cpu *c) {'):]
        tick = tick[:tick.index('\n}\n')]
        self.assertIn('if (!quit_held_n) return;', tick.split('\n')[1])
        self.assertIn('Cpu t = *c;', tick)
        self.assertIn('quit_errq_orig(&t);', tick)
        self.assertIn('quit_notice_held(now,', tick)
        self.assertIn('#define QUIT_ERRQ 0x710167ebf0ull', core)
        inst = core[core.index('static void quit_errq_install(void) {'):]
        self.assertLess(inst.index('getenv("SSBU_QUIT_NOERR")'), inst.index('rt_hook_function(QUIT_ERRQ'))
        self.assertIn('double net_link_heard_ms(void);', read('runtime/net.h'))

    def test_switch_first(self):
        """SSBU_QUIT_NOTICE=0: the arm returns before any watch (only the test switch comes before it)."""
        core = read('runtime/hle_rb_core.c')
        body = core[core.index('static void quit_watch_arm(void) {'):]
        body = body[:body.index('\n}\n')]
        self.assertLess(body.index('getenv("SSBU_QUIT_NOTICE")'), body.index('CreateThread(NULL, 0, quit_watch,'))
        self.assertIn("if (e && *e == '0') return;", body)

    def test_armed_at_the_fight_end_and_ended_with_the_results(self):
        core = read('runtime/hle_rb_core.c')
        restore = core[core.index('static void online_restore(void) {'):]
        self.assertTrue(restore.split('\n')[2].strip() == 'quit_watch_arm();', restore[:200])
        forget = core[core.index('static void online_forget(const char *why) {'):]
        forget = forget[:forget.index('\n}\n')]
        self.assertIn('InterlockedIncrement(&quit_gen);', forget)

    def test_rooms_not_watched(self):
        """(0.6.2) No watch in a Battle Arena or a Local Wireless room (both games fall silent after every normal end); a
        Battle Arena 1-on-1's end noted for its session-end error; SSBU_QUIT_NOTICE_ROOMS=1 as before."""
        core = read('runtime/hle_rb_core.c')
        body = core[core.index('static void quit_watch_arm(void) {'):]
        body = body[:body.index('\n}\n')]
        self.assertIn('quit_notice_armed_for(online_hdr[0], online_lw)', body)
        self.assertIn('getenv("SSBU_QUIT_NOTICE_ROOMS")', body)
        self.assertLess(body.index('quit_notice_armed_for('), body.index('CreateThread(NULL, 0, quit_watch,'))
        self.assertIn('quit_room_end_ms = now_ms();', body)
        gn = core[core.index('static void quit_watch_arm_gn(void) {'):]
        gn = gn[:gn.index('\n}\n')]
        self.assertIn('quit_notice_armed_for(mode, 0)', gn)
        self.assertIn('quit_late_ms = QUIT_NOTICE_LATE_GN_MS', gn)
        self.assertLess(gn.index('quit_notice_armed_for('), gn.index('CreateThread(NULL, 0, quit_watch,'))
        hook = core[core.index('static void quit_errq_hook(Cpu *c) {'):]
        hook = hook[:hook.index('\n}\n')]
        self.assertIn('if (lr == QUIT_ARENA_STATION_LEFT) {', hook)
        self.assertIn('quit_notice_room_end_drop(now, end, code, 1, link)', hook)
        self.assertIn('getenv("SSBU_ARENA_END_NOERR")', hook)
        self.assertIn('#define QUIT_ARENA_STATION_LEFT 0x71016b3d18ull', core)
        forget = core[core.index('static void online_forget(const char *why) {'):]
        forget = forget[:forget.index('\n}\n')]
        self.assertIn('quit_room_end_ms = 0;', forget)

    def test_qp_end_drop_wiring(self):
        """(0.6.3) SSBU_RB_QP_END_DROP: applied on the held error at the frame end, after 0.6.2's rule, default on (0 = off);
        armed only by the rollback end (quit_watch_arm), never by the game's own netcode's; the other game's LEFT noted
        with its frame; the rule kept out of quit_notice.h."""
        core = read('runtime/hle_rb_core.c')
        self.assertLess(core.index('/* QUIT_NOTICE_062 end */'), core.index('/* QUIT_NOTICE_063 begin'))
        self.assertIn('static int quit_notice_qp_end(', block_063())
        self.assertNotIn('quit_notice_qp_end', read('runtime/quit_notice.h'))
        tick = core[core.index('static void quit_held_tick(Cpu *c) {'):]
        tick = tick[:tick.index('\n}\n')]
        self.assertIn('getenv("SSBU_RB_QP_END_DROP")', tick)
        self.assertIn("qp = !(q && *q == '0');", tick)
        self.assertLess(tick.index('quit_notice_held(now,'), tick.index('quit_notice_qp_end(r,'))
        self.assertIn('if (qp) {', tick)
        self.assertIn('lr == QUIT_STATION_GONE_1 || lr == QUIT_STATION_GONE_2 || lr == QUIT_STATION_GONE_3', tick)
        self.assertIn('same && quit_rb_end && net_n == 2', tick)
        arm = core[core.index('static void quit_watch_arm(void) {'):]
        arm = arm[:arm.index('\n}\n')]
        self.assertIn('quit_rb_end = 0;', arm)
        self.assertLess(arm.index('quit_notice_armed_for('), arm.index('quit_rb_end = 1;'))
        self.assertLess(arm.index('quit_end_frame = ld32(LOGIC_FRAME);'), arm.index('CreateThread(NULL, 0, quit_watch,'))
        gn = core[core.index('static void quit_watch_arm_gn(void) {'):]
        gn = gn[:gn.index('\n}\n')]
        self.assertIn('quit_rb_end = 0;', gn)
        self.assertNotIn('quit_rb_end = 1;', gn)
        left = core[core.index('static int net_left_take(const u8 *buf, int len) {'):]
        left = left[:left.index('\n}\n')]
        self.assertLess(left.index('net_left_heard_ms[l.player] = now_ms();'), left.index('if (!S.in_fight) {'))
        hold = core[core.index('static int quit_hold(Cpu *c, LONG gen, int code) {'):]
        self.assertIn('quit_held_e[k].lr = c->x[30];', hold[:hold.index('\n}\n')])

    def test_record_hook_named_for_the_watchdog(self):
        """(0.6.2) The match set-up's record hook names each wait for a freeze report (watchdog_note)."""
        core = read('runtime/hle_rb_core.c')
        rb = core[core.index('static void record_before(Cpu *c, const u64 args[8], void *ctx) {'):]
        rb = rb[:rb.index('\n}\n')]
        self.assertIn('record_before_steps(c);', rb)
        self.assertTrue(rb.rstrip().endswith('watchdog_note(NULL);'))
        self.assertIn('watchdog_note("rollback: record_before -> online_setup', core)
        wd = read('runtime/debug_watchdog.c')
        self.assertIn('void watchdog_note(const char *what) {', wd)
        self.assertIn("The game's thread, as the runtime names it:", wd)

    def test_heard_from_every_arrival(self):
        net = read('runtime/hle_net.c')
        deliver = net[net.index('void vsock_deliver(u32 src_ip'):]
        self.assertEqual(deliver.split('\n')[1].strip(), 'heard_note(src_ip);')
        self.assertIn('double net_heard_ago(u32 ip);', read('runtime/net.h'))
        self.assertIn('void menu_toast_for(const char *text, unsigned ms)', read('runtime/gpu_menu.c'))


if __name__ == '__main__':
    unittest.main()
