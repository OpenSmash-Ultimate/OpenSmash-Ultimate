"""gpu_vk.c's heap_give_back (Linux, glibc), compiled out of the source with a clock of the test's own: malloc_trim, which holds
malloc's locks, runs only early in a match's loading - never in a fight, near one's start or with an online match set up - or
with no match at all (clean_idle_tick). And when that one is due (clean_idle_due), a frame at a time."""
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent

HEAD = r'''
#include <stdio.h>
#include <stdlib.h>
typedef int LONG; typedef unsigned long long u64;
static u64 now, fight_at, net_at, evicted_at, trimmed_at;   /* (ms on the test's clock; 0: never) */
static u64 rt_clock_ns(void) { return now * 1000000; }
static double pc_drop_mb;
static u64 private_bytes(void) { return (trimmed_at ? 100ull : 450ull) << 20; }   /* (350 MB go back) */
static void Sleep(int ms) { now += ms; }
static int game_fight_on_vk(void) { return fight_at && now >= fight_at; }
static int net_match_now(void) { return net_at && now >= net_at; }
static u64 match_at;
static int match_under_way(void) { return match_at && now >= match_at; }
static volatile LONG clean_idle;
#define evict_pending (evicted_at > now)
#define malloc_trim(n) (trimmed_at = now)
'''
MAIN = r'''
/* when it trims (0: not at all): it comes to run at `at`, the loading having begun at 1000 */
static int dropped;
static u64 run(u64 at, u64 evicted, u64 fight, u64 net) {
    clean_began = 1000000000ull; now = at; evicted_at = evicted; fight_at = fight; net_at = net; trimmed_at = 0;
    heap_give_back(dropped);
    return trimmed_at;
}
#define WANT(x) do { if (!(x)) { printf("line %d: %s (%llu)\n", __LINE__, #x, trimmed_at); return 1; } } while (0)
int main(void) {
    WANT(run(1100, 0, 0, 0) == 1100);            /* the usual case: at once */
    WANT(run(1100, 1400, 0, 0) == 1400);         /* once the older matches' pipelines are destroyed */
    WANT(run(1100, 99999, 0, 0) == 3510);        /* they take long: without them, still before the limit */
    WANT(run(4000, 0, 0, 0) == 4000);
    WANT(run(4010, 0, 0, 0) == 0);               /* its thread came to run late: not near the fight's start */
    WANT(run(4010, 99999, 0, 0) == 0);
    WANT(run(2000, 0, 1900, 0) == 0);            /* in a fight */
    WANT(run(1100, 1400, 1300, 0) == 0);         /* a fight that starts while it waits */
    WANT(run(1100, 0, 0, 1050) == 0);            /* an online match set up */
    WANT(run(1100, 1400, 0, 1300) == 0);         /* ... while it waits */
    WANT(pc_drop_mb == 0);                       /* no cache let go: not counted as its memory */
    dropped = 1;
    WANT(run(1100, 0, 0, 0) == 1100 && pc_drop_mb == 350);
    WANT(run(4010, 0, 0, 0) == 0 && pc_drop_mb == 350);   /* (nothing given back) */
    setenv("SSBU_VK_CLEAN_NET", "1", 1);
    WANT(run(1100, 0, 0, 1050) == 1100);
    unsetenv("SSBU_VK_CLEAN_NET");
    clean_idle = 1;                              /* outside a match: no loading to be early in, online too */
    WANT(run(9000, 0, 0, 1050) == 9000);
    match_at = 8999;
    WANT(run(9000, 0, 0, 1050) == 0);            /* ... unless one was set up meanwhile */
    match_at = 0;
    WANT(run(9000, 0, 8000, 0) == 0);
    setenv("SSBU_HEAP_TRIM", "0", 1);
    WANT(run(1100, 0, 0, 0) == 0);
    puts("ok");
    return 0;
}
'''

DUE = r'''
#include <stdio.h>
typedef int LONG; typedef unsigned int u32;
static LONG pc_saves, pc_backs, pc_state, match, fight;
static int match_under_way(void) { return match; }
static int fight_now(void) { return fight; }
'''
DUE_MAIN = r'''
static int runs(int frames, int busy) { int n = 0; while (frames--) n += clean_idle_due(busy); return n; }
#define WANT(x) do { if (!(x)) { printf("line %d: %s\n", __LINE__, #x); return 1; } } while (0)
int main(void) {
    WANT(runs(500, 1) == 0);                     /* something still loads */
    WANT(runs(CLEAN_QUIET - 1, 0) == 0 && runs(1, 0) == 1);   /* the loading is over */
    pc_state = 2;
    WANT(runs(5000, 0) == 0);                    /* dropped: once */
    match = 1; fight = 1; WANT(runs(5000, 0) == 0);
    fight = 0; WANT(runs(5000, 0) == 0);         /* the results: the match is not over yet */
    match = 0; WANT(runs(5000, 0) == 1);         /* over */
    WANT(runs(5000, 0) == 0);
    match = 1; runs(10, 0); match = 0; WANT(runs(5000, 0) == 1);
    pc_state = 3; WANT(runs(100, 1) == 0);       /* a pipeline was made: the cache is read back */
    pc_state = 0; pc_backs++; WANT(runs(5000, 0) == 1);   /* tried, its file has not all of it */
    WANT(runs(5000, 0) == 0);
    pc_saves++; WANT(runs(5000, 0) == 1);        /* saved */
    for (int k = 0; k < 20; k++) { pc_saves++; pc_backs++; runs(100, 0); }
    pc_saves++; WANT(runs(5000, 0) == 0);        /* not again and again */
    match = 1; WANT(runs(5000, 0) == 0);
    match = 0; WANT(runs(5000, 0) == 1);
    puts("ok");
    return 0;
}
'''


def run_c(text):
    with tempfile.TemporaryDirectory() as tmp:
        c, exe = Path(tmp) / 't.c', Path(tmp) / 't'
        c.write_text(text, encoding='utf-8')
        subprocess.run(['cc', '-O1', '-Wall', '-Wextra', '-Werror', str(c), '-o', str(exe)], check=True)
        run = subprocess.run([str(exe)], capture_output=True, text=True)
        return run.returncode, run.stdout


@unittest.skipUnless(sys.platform.startswith('linux'), 'glibc only')
class HeapTrim(unittest.TestCase):
    def test_only_early_in_the_loading(self):
        source = (ROOT / 'runtime/gpu_vk.c').read_text(encoding='utf-8')
        start = source.index('#define HEAP_TRIM_WITHIN_MS')
        part = source[start:source.index('\n}\n', source.index('static void heap_give_back(int dropped) {')) + 3]
        self.assertEqual(run_c('#define _GNU_SOURCE\n' + HEAD + part + MAIN), (0, 'ok\n'))

    def test_outside_a_match(self):
        source = (ROOT / 'runtime/gpu_vk.c').read_text(encoding='utf-8')
        start = source.index('#define CLEAN_QUIET')
        part = source[start:source.index('\n}\n', source.index('static int clean_idle_due(int busy) {')) + 3]
        self.assertEqual(run_c(DUE + part + DUE_MAIN), (0, 'ok\n'))


if __name__ == '__main__':
    unittest.main()
