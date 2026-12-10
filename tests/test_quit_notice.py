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
#define STEP(last, now) quit_notice_step(end, last, now, 3000, 20000, 10000, 60000)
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
