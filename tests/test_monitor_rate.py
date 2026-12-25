"""runtime/monitor_rate.h: the monitor's refresh rate asked on a thread of its own (gpu_display.c, SSBU_MONITOR_RATE_THREAD).
A made-up monitor that takes 400 ms to answer: the thread that shows the pictures never waits for it, a slow call is said
in the log, a change is seen, many questions at once are few calls. No game files."""
from pathlib import Path
import os
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))

if os.name == 'nt':
    import cc  # noqa: E402
    HAVE = os.path.exists(cc.CLANG)
else:
    HAVE = False

SOURCE = r'''#include "monitor_rate.h"
#define CHECK(x) do { if (!(x)) { printf("failed: %s (line %d)\n", #x, __LINE__); return 1; } } while (0)
static volatile LONG calls, answer_hz = 60, answer_ms = 400;
static int slow_monitor(void) { InterlockedIncrement(&calls); int hz = answer_hz; Sleep(answer_ms); return hz; }
static int wait_for(volatile LONG *v, LONG want, int ms) { for (; ms > 0 && *v < want; ms -= 5) Sleep(5); return *v >= want; }
int main(void) {
    static MonitorRate m = {.again_ms = 1500, .gap_ms = 50};
    LARGE_INTEGER f, a, b;
    double worst = 0;
    monitor_rate_ask(&m);   /* (a window message before the thread is there: nothing) */
    QueryPerformanceFrequency(&f);
    QueryPerformanceCounter(&a);
    CHECK(monitor_rate_start(&m, slow_monitor));
    QueryPerformanceCounter(&b);
    CHECK((b.QuadPart - a.QuadPart) * 1000 / f.QuadPart < 200 && m.hz == -1);   /* (no answer yet, and nobody waited for one) */
    CHECK(wait_for(&m.answers, 1, 3000) && m.hz == 60 && calls == 1 && m.slow == 1);
    /* the window dragged to a 144 Hz monitor: 200 messages in some 300 ms, the caller never waits, few calls */
    answer_hz = 144;
    for (int i = 0; i < 200; i++) {
        QueryPerformanceCounter(&a);
        monitor_rate_ask(&m);
        QueryPerformanceCounter(&b);
        double ms = (double)(b.QuadPart - a.QuadPart) * 1000 / f.QuadPart;
        if (ms > worst) worst = ms;
        Sleep(1);
    }
    CHECK(worst < 200);
    CHECK(wait_for(&m.answers, 2, 3000) && m.hz == 144);
    Sleep(900);
    CHECK(calls <= 12);
    /* a change nobody told of is seen by the thread's own look, and counts as an answer; the same rate again does not */
    answer_ms = 0;
    Sleep(700);
    LONG n = m.answers, c = calls;
    answer_hz = 165;
    CHECK(wait_for(&m.answers, n + 1, 5000) && m.hz == 165);
    c = calls;
    CHECK(wait_for(&calls, c + 1, 5000));
    Sleep(50);
    CHECK(m.answers == n + 1);
    puts("ok");
    return 0;
}
'''


@unittest.skipUnless(HAVE, 'Windows with clang-cl only')
class MonitorRate(unittest.TestCase):
    def test_slow_monitor(self):
        with tempfile.TemporaryDirectory(prefix='monitor rate ') as tmp:
            src, exe = os.path.join(tmp, 'rate.c'), os.path.join(tmp, 'rate.exe')
            Path(src).write_text(SOURCE)
            r = subprocess.run([cc.CLANG, '/nologo', *cc.LINK_FLAGS, '/I', str(ROOT / 'runtime'), src, '/Fe' + exe,
                                '/Fo' + tmp + os.sep, '/link', *cc.LINK_OPTIONS], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            r = subprocess.run([exe], capture_output=True, text=True, timeout=60)
            self.assertEqual((r.returncode, r.stdout.strip()), (0, 'ok'), r.stdout + r.stderr)
            self.assertIn("ms to say the monitor's rate (60 Hz)", r.stderr)


if __name__ == '__main__':
    unittest.main()
