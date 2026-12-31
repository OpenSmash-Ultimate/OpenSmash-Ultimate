"""runtime/hle_rb_state.c, the copy threads at work while the pages are still being listed (SSBU_RB_COPY_EARLY): the code itself, taken from
the source, with its threads, on made-up pages (no game files). Some thousand lists of random length, with compares, plain copies and copies
with an undo entry (a whole page's, or some of its 256-byte blocks), the listing thread stopping now and then: every page ends as the list says, every comparison's answer is right, each job is
done exactly once, and no copy thread goes to the list or is still at it after jobs_run (one woken late may count itself at the closed
gate for a moment and go back to sleep). Lists longer than the array (it moves) and the closed lists of before too."""
from pathlib import Path
import os
import subprocess
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))
import test_rb_shadow_drop as base  # noqa: E402
import rb_code  # noqa: E402
from test_rb_shadow_drop import body, line  # noqa: E402

STATE = base.STATE


def cut(a, b):
    i = STATE.index(a)
    return STATE[i:STATE.index(b, i)]


STUBS = r'''
#include <windows.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <emmintrin.h>
#include <smmintrin.h>
#include <wmmintrin.h>
typedef unsigned char u8; typedef unsigned short u16; typedef unsigned int u32; typedef unsigned long long u64;
#define CHECK(x) do { if (!(x)) { printf("line %d: %s\n", __LINE__, #x); exit(1); } } while (0)
@OWN@enum { wk_pub = 0 };
typedef struct Undo { u8 *data; u16 *part; } Undo;   /* (one run of pages here; its blocks: tests/test_rb_undo_pool.py) */
static u8 *undo_page(const Undo *u, u32 i) { return u->data + ((size_t)i << 12); }
static Undo undo_rec, *undo_to = &undo_rec;
static u32 nscan; static u64 *scan_dirty, scan_stamp, (*scan_ranges)[2];
static void watch_rb_scan(u64 lo, u64 hi, u64 s, void **p) { (void)lo; (void)hi; (void)s; (void)p; }
static void watch_rb_dirty_scan(u64 lo, u64 hi, u64 *b, void **p) { (void)lo; (void)hi; (void)b; (void)p; }
static int jobs_nt, undo_nt = -1;
static u64 *ph_hash; static u32 *ph_tag, ph_seq = 1; static LONG64 ph_n[4];
static u64 sm_hash[1]; static u8 sm_hv[1], sm_hepoch;
static u64 sm_page_hash(const u8 *p) { (void)p; return 0; }
static volatile LONG list_on, astray;   /* (list_on: from before a list is shown until jobs_run is back; astray: a copy thread came to a list or left it outside that) */
static u32 rt_cpu_count(void) { return CPUS; }
static u32 ld32(u64 a) { (void)a; return 0; }
static void rt_fatal(const char *s) { puts(s); exit(3); }
static double now_ms(void) { LARGE_INTEGER c, f; QueryPerformanceCounter(&c); QueryPerformanceFrequency(&f); return c.QuadPart * 1e3 / f.QuadPart; }
'''.replace('@OWN@', line('#define NO_SLOT ') + line('#define UNDO_ALL '))   # (the source's own)

MAIN = r'''
static u64 rs = 88172645463325252ull;
static u32 rnd(u32 n) { rs ^= rs << 13; rs ^= rs >> 7; rs ^= rs << 17; return (u32)(rs % n); }
#define PAGES 20000
int main(void) {
    u8 *a = VirtualAlloc(NULL, (size_t)PAGES << 12, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE), *b = VirtualAlloc(NULL, (size_t)PAGES << 12, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    undo_rec.data = VirtualAlloc(NULL, (size_t)PAGES << 12, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    static u8 same[PAGES], kind[PAGES]; static u64 was[PAGES]; static u16 part[PAGES];
    undo_rec.part = part;
    CHECK(a && b && undo_rec.data);
    long long opened = 0;
    for (int round = 0; round < ROUNDS; round++) {
        u32 n = round % 100 == 99 ? 9000 + rnd(10000) : rnd(8) ? rnd(700) : rnd(4);
        int open = rnd(4) != 0;
        if (round % 10 == 9) { jobs = NULL; jobs_cap = 0; }                         /* (no thread is at a list now; the array grows again, see MOVES) */
        for (u32 i = 0; i < n; i++) {
            u8 *x = a + ((size_t)i << 12), *y = b + ((size_t)i << 12);
            u64 v = ((u64)round << 32) + i;
            *(u64 *)(x + 4088) = v; was[i] = *(u64 *)(y + 4088);
            kind[i] = (u8)rnd(4); same[i] = 9;
            if (kind[i] == 1 || rnd(3) == 0) *(u64 *)(y + 4088) = was[i] = v;      /* (alike already) */
        }
        u32 before = rnd(3) ? 0 : rnd(n + 1) % 100;                                 /* (some listed before the list is opened) */
        for (u32 i = 0; i < n; i++) {
            if (open && i == before) { InterlockedExchange(&list_on, 1); jobs_start(); if (js_open) opened++; }
            u8 *x = a + ((size_t)i << 12), *y = b + ((size_t)i << 12);
            if (kind[i] == 3) part[i] = (u16)(rnd(2) ? UNDO_ALL : rnd(0x8000) | 0x8000);   /* (the page's last block, where `v` is, always among them) */
            job_add(NULL, NULL, NULL, NULL, kind[i] == 3 ? i : NO_SLOT);                                /* (as the source does: added, then filled in) */
            if (open && !rnd(300)) for (u32 k = rnd(3000); k; k--) YieldProcessor();
            jobs[njobs - 1].d2 = y; jobs[njobs - 1].s2 = x;
            if (kind[i] <= 1) { jobs[njobs - 1].same = &same[i]; jobs[njobs - 1].cmp_only = 1; }
            if (kind[i] == 2) { jobs[njobs - 1].same = &same[i]; }
            if (kind[i] == 3) jobs[njobs - 1].s1 = y;
        }
        InterlockedExchange(&list_on, 1);
        jobs_run();
        InterlockedExchange(&list_on, 0);
        CHECK(!njobs && !js_open);
#ifdef COPY_GATE
        CHECK(jobs_gate >= 0 && jobs_gate < JOBS_OPEN);                             /* (closed; not always 0: one woken late counts itself, and goes) */
#endif
        for (u32 i = 0; i < n; i++) {
            u64 v = ((u64)round << 32) + i, now = *(u64 *)(b + ((size_t)i << 12) + 4088);
            if (kind[i] <= 2) CHECK(same[i] == (was[i] == v));
            CHECK(now == (kind[i] <= 1 ? was[i] : v));
            if (kind[i] == 3) CHECK(*(u64 *)(undo_rec.data + ((size_t)i << 12) + __builtin_popcount(part[i]) * 256 - 8) == was[i]);   /* (once: a second time would find v there) */
        }
        for (u32 i = 0; i < n; i++) memset(a + ((size_t)i << 12) + 4088, 0xEE, 8);   /* (a thread still at the list would read this) */
        CHECK(!astray);
    }
    CHECK(opened > ROUNDS / 2 && nworkers == THREADS);
    puts("ok");
    return 0;
}
'''


# the copy threads' own way to the list (the listing thread calls jobs_work too, from jobs_finish), watched
WATCHED = '''static void thread_at_list(void) {
    if (!list_on) InterlockedIncrement(&astray);
    jobs_work();
    if (!list_on) InterlockedIncrement(&astray);
}
'''


def threads_code():
    worker = cut('static DWORD WINAPI jobs_worker(void *p) {', '/* the copy threads called')
    code = cut('static void jobs_work(void) {', '/* (hle_rb_core.c rb_pin)')
    assert code.count(worker) == 1 and worker.count('jobs_work();') == 3
    return code.replace(worker, WATCHED + worker.replace('jobs_work();', 'thread_at_list();'))


# The list's array when it grows: always to a new place, the old one emptied and kept. (realloc may leave the array where it is, or, on macOS, the old
# place with its bytes still good: a copy thread at work there then does no harm, and the break "the array moved under them" stays unseen. And from 256
# jobs on, not 8192, begun again every tenth list: it grows some hundred times with the threads at work, not twice in all.)
GROWS = 'jobs = realloc(jobs, sizeof *jobs * (jobs_cap = jobs_cap ? jobs_cap * 2 : 8192));'
MOVES = '''{ CopyJob *old = jobs; size_t had = sizeof *jobs * jobs_cap;
            jobs_cap = jobs_cap ? jobs_cap * 2 : 256;
            CopyJob *to = malloc(sizeof *jobs * jobs_cap);
            if (to && had) memcpy(to, old, had);
            jobs = to;
            if (had) memset(old, 0, had); }'''


def lists_code():
    code = cut('typedef struct CopyJob {', '/* (a load beside the GPU')
    assert code.count(GROWS) == 1
    return code.replace(GROWS, MOVES)


@unittest.skipUnless(rb_code.HAVE, rb_code.NEEDS)
class Early(unittest.TestCase):
    def run_it(self, change=lambda c: c, rounds=3000, limit=120, cpus=8, threads=4, main=None, env=None):
        code = STUBS.replace('CPUS', str(cpus)) + body(STATE, 'static void blocks_pack(u8 *d, const u8 *s, u32 part, int nt) {') + lists_code() + cut('#if defined(__x86_64__) || defined(_M_X64)\n__attribute__((target("aes,sse4.1")))', 'static int ph_init(void) {') + \
            body(STATE, 'static void page_copy_as(u8 *d, const u8 *s, int nt) {') + body(STATE, 'static void page_put(u8 *d, const u8 *s) {') + \
            body(STATE, 'static void blocks_put(u8 *d, u8 *e, const u8 *s, u32 part, u32 mk) {') + \
            'static void page_copy(u8 *d, const u8 *s) { page_copy_as(d, s, jobs_nt); }\n' + threads_code() + (main or MAIN.replace('ROUNDS', str(rounds)).replace('THREADS', str(threads)))
        with tempfile.TemporaryDirectory(prefix='copy early ') as tmp:
            r, exe = rb_code.build(change(code), tmp, 'early')
            self.assertEqual(r.returncode, 0, (r.stdout + r.stderr)[-3000:])
            try:
                return subprocess.run([exe], capture_output=True, text=True, timeout=limit, env={**{k: v for k, v in os.environ.items() if k != 'SSBU_RB_COPY_THREADS'}, **(env or {})})
            except subprocess.TimeoutExpired:
                return subprocess.CompletedProcess(exe, 99, 'stood still', '')

    def test_every_list_done_once(self):
        r = self.run_it()
        self.assertEqual((r.returncode, r.stdout.strip()), (0, 'ok'), r.stdout + r.stderr[-2000:])

    def test_every_list_done_once_with_two_threads(self):   # (a computer with 4 processors)
        r = self.run_it(cpus=4, threads=2)
        self.assertEqual((r.returncode, r.stdout.strip()), (0, 'ok'), r.stdout + r.stderr[-2000:])

    def test_how_many_threads(self):
        # 4 processors or fewer: 2; else half of them, 4 to 8, as it was
        r = self.run_it(main='int main(void) { for (int n = 1; n <= 64; n++) printf("%d ", copy_threads_for(n)); return 0; }')
        self.assertEqual([int(x) for x in r.stdout.split()], [2 if n <= 4 else min(max(n // 2, 4), 8) for n in range(1, 65)])
        # the ones started: by the processors, or by the switch
        main = 'int main(void) { jobs_workers(); int n = 0; for (int i = 0; i < 16; i++) n += jobs_th[i] != NULL; printf("%d %d", nworkers, n); return 0; }'
        for cpus, env, want in ((4, None, 2), (6, None, 4), (16, None, 8), (4, '4', 4), (16, '2', 2)):
            r = self.run_it(main=main, cpus=cpus, env={'SSBU_RB_COPY_THREADS': env} if env else None)
            self.assertEqual(r.stdout, '%d %d' % (want, want), (cpus, env))

    def sees(self, *breaks):
        for old, new in breaks:
            def change(code, old=old, new=new):
                self.assertEqual(code.count(old), 1, old)
                return code.replace(old, new)
            r = self.run_it(change, limit=30)
            self.assertNotEqual(r.returncode, 0, old)
            yield r.stdout

    @unittest.skipIf(sys.platform == 'darwin', 'no gate on macOS: every thread is waited for')
    def test_the_test_sees_a_thread_past_the_gate(self):
        for said in self.sees(('if (InterlockedIncrement(&jobs_gate) & JOBS_OPEN) thread_at_list();', 'InterlockedIncrement(&jobs_gate); thread_at_list();'),   # in though the gate is closed
                              ('jobs_gate_on ? jobs_gate != 0 : jobs_done < helpers', 'jobs_gate_on ? 0 : jobs_done < helpers')):                            # still in when jobs_run is back
            self.assertRegex(said, r'^line \d+: ')   # (one of its checks: !astray, or first the wrong bytes such a thread left)

    def test_the_test_sees_a_break(self):
        for _ in self.sees(('if (js_open && !(njobs & 31)) __atomic_store_n(&jobs_pub, (LONG)njobs, __ATOMIC_RELEASE);', 'if (js_open && !(njobs & 31)) __atomic_store_n(&jobs_pub, (LONG)njobs + 1, __ATOMIC_RELEASE);'),   # a job shown before it is filled in
                         ('if (InterlockedCompareExchange(&jobs_next, e, j) == j) break;', 'jobs_next = e; break;'),                                                                 # taken twice
                         ('        __atomic_store_n(&jobs_pub, (LONG)njobs, __ATOMIC_RELEASE);\n', ''),                                                                             # the last ones left out
                         ('if (open) jobs_run();', '')):                                                                                                                              # the array moved under them
            pass


if __name__ == '__main__':
    unittest.main()
