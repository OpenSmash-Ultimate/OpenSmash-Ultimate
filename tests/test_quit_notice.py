"""The opponent-quit notice (runtime/quit_notice.h's rules; runtime/hle_rb_core.c quit_watch): after a 1-on-1 rollback
fight that ended normally, the other game silent for a few seconds, its silence begun at or soon after the end, gets a
message; a game gone before the end, or still heard after the window, gets none. SSBU_QUIT_NOTICE=0 arms nothing. The
header is built alone with clang (clang-cl on Windows); the wiring is read as text."""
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
    puts("ok");
    return 0;
}
'''


def read(rel):
    return (ROOT / rel).read_text(encoding='utf-8-sig')


@unittest.skipUnless(HAVE_CLANG, 'needs clang-cl on Windows (deps\\llvm, or Visual Studio\'s C++ Clang tools), or clang')
class QuitNoticeRules(unittest.TestCase):
    def test_rules(self):
        with tempfile.TemporaryDirectory(prefix='quitnotice ') as tmp:
            src = os.path.join(tmp, 'quitnotice.c')
            Path(src).write_text(SOURCE)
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

    def test_heard_from_every_arrival(self):
        net = read('runtime/hle_net.c')
        deliver = net[net.index('void vsock_deliver(u32 src_ip'):]
        self.assertEqual(deliver.split('\n')[1].strip(), 'heard_note(src_ip);')
        self.assertIn('double net_heard_ago(u32 ip);', read('runtime/net.h'))
        self.assertIn('void menu_toast_for(const char *text, unsigned ms)', read('runtime/gpu_menu.c'))


if __name__ == '__main__':
    unittest.main()
