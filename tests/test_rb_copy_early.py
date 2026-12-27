"""runtime/hle_rb_state.c, the copy threads at work while the pages are still being listed (SSBU_RB_COPY_EARLY): the code itself, taken from
the source, with its threads, on made-up pages (no game files). Some thousand lists of random length, with compares, plain copies and copies
with an undo entry, the listing thread stopping now and then: every page ends as the list says, every comparison's answer is right, each job is
done exactly once, and no thread is at the list after jobs_run. Lists longer than the array (it moves) and the closed lists of before too."""
from pathlib import Path
import os
import subprocess
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))
import test_rb_shadow_drop as base  # noqa: E402
from test_rb_shadow_drop import HAVE, body  # noqa: E402

if HAVE:
    import cc  # noqa: E402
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
#define NO_SLOT 0xFFFFFFFFu
typedef struct Undo { u8 *data; } Undo;   /* (one run of pages here; its blocks: tests/test_rb_undo_pool.py) */
static u8 *undo_page(const Undo *u, u32 i) { return u->data + ((size_t)i << 12); }
static Undo undo_rec, *undo_to = &undo_rec;
static u32 nscan; static u64 *scan_dirty, scan_stamp, (*scan_ranges)[2];
static void watch_rb_scan(u64 lo, u64 hi, u64 s, void **p) { (void)lo; (void)hi; (void)s; (void)p; }
static void watch_rb_dirty_scan(u64 lo, u64 hi, u64 *b, void **p) { (void)lo; (void)hi; (void)b; (void)p; }
static int jobs_nt, undo_nt = -1;
static u64 *ph_hash; static u32 *ph_tag, ph_seq = 1; static LONG64 ph_n[4];
static u64 sm_hash[1]; static u8 sm_hv[1], sm_hepoch;
static u64 sm_page_hash(const u8 *p) { (void)p; return 0; }
static u32 rt_cpu_count(void) { return 8; }
static u32 ld32(u64 a) { (void)a; return 0; }
static void rt_fatal(const char *s) { puts(s); exit(3); }
static double now_ms(void) { LARGE_INTEGER c, f; QueryPerformanceCounter(&c); QueryPerformanceFrequency(&f); return c.QuadPart * 1e3 / f.QuadPart; }
'''

MAIN = r'''
static u64 rs = 88172645463325252ull;
static u32 rnd(u32 n) { rs ^= rs << 13; rs ^= rs >> 7; rs ^= rs << 17; return (u32)(rs % n); }
#define PAGES 20000
int main(void) {
    u8 *a = VirtualAlloc(NULL, (size_t)PAGES << 12, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE), *b = VirtualAlloc(NULL, (size_t)PAGES << 12, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    undo_rec.data = VirtualAlloc(NULL, (size_t)PAGES << 12, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    static u8 same[PAGES], kind[PAGES]; static u64 was[PAGES];
    CHECK(a && b && undo_rec.data);
    long long opened = 0;
    for (int round = 0; round < ROUNDS; round++) {
        u32 n = round % 100 == 99 ? 9000 + rnd(10000) : rnd(8) ? rnd(700) : rnd(4);
        int open = rnd(4) != 0;
        for (u32 i = 0; i < n; i++) {
            u8 *x = a + ((size_t)i << 12), *y = b + ((size_t)i << 12);
            u64 v = ((u64)round << 32) + i;
            *(u64 *)(x + 4088) = v; was[i] = *(u64 *)(y + 4088);
            kind[i] = (u8)rnd(4); same[i] = 9;
            if (kind[i] == 1 || rnd(3) == 0) *(u64 *)(y + 4088) = was[i] = v;      /* (alike already) */
        }
        u32 before = rnd(3) ? 0 : rnd(n + 1) % 100;                                 /* (some listed before the list is opened) */
        for (u32 i = 0; i < n; i++) {
            if (open && i == before) { jobs_start(); if (js_open) opened++; }
            u8 *x = a + ((size_t)i << 12), *y = b + ((size_t)i << 12);
            job_add(NULL, NULL, NULL, NULL, NO_SLOT);                                /* (as the source does: added, then filled in) */
            if (open && !rnd(300)) for (u32 k = rnd(3000); k; k--) YieldProcessor();
            jobs[njobs - 1].d2 = y; jobs[njobs - 1].s2 = x;
            if (kind[i] <= 1) { jobs[njobs - 1].same = &same[i]; jobs[njobs - 1].cmp_only = 1; }
            if (kind[i] == 2) { jobs[njobs - 1].same = &same[i]; }
            if (kind[i] == 3) { jobs[njobs - 1].slot = i; jobs[njobs - 1].s1 = y; }
        }
        jobs_run();
        CHECK(!njobs && !js_open && !(jobs_gate & JOBS_OPEN));
        for (u32 i = 0; i < n; i++) {
            u64 v = ((u64)round << 32) + i, now = *(u64 *)(b + ((size_t)i << 12) + 4088);
            if (kind[i] <= 2) CHECK(same[i] == (was[i] == v));
            CHECK(now == (kind[i] <= 1 ? was[i] : v));
            if (kind[i] == 3) CHECK(*(u64 *)(undo_rec.data + ((size_t)i << 12) + 4088) == was[i]);   /* (once: a second time would find v there) */
        }
        for (u32 i = 0; i < n; i++) memset(a + ((size_t)i << 12) + 4088, 0xEE, 8);   /* (a thread still at the list would read this) */
        /* (a thread that wakes late counts itself in and out at the closed gate, touching nothing: on a busy PC it may be there right now, but goes; only now: the pages above are
         * looked at first, as jobs_run left them) */
        for (double t0 = now_ms(); jobs_gate;) { CHECK(now_ms() - t0 < 5000); SwitchToThread(); }
    }
    CHECK(opened > ROUNDS / 2 && nworkers == 4);
    puts("ok");
    return 0;
}
'''


@unittest.skipUnless(HAVE, 'made-up memory: Windows with the compiler')
class Early(unittest.TestCase):
    def run_it(self, change=lambda c: c, rounds=3000, limit=120):
        code = STUBS + cut('typedef struct CopyJob {', '/* (a load beside the GPU') + cut('#if defined(__x86_64__) || defined(_M_X64)\n__attribute__((target("aes,sse4.1")))', 'static int ph_init(void) {') + \
            body(STATE, 'static void page_copy_as(u8 *d, const u8 *s, int nt) {') + body(STATE, 'static void page_put(u8 *d, const u8 *s) {') + \
            'static void page_copy(u8 *d, const u8 *s) { page_copy_as(d, s, jobs_nt); }\n' + cut('static void jobs_work(void) {', '/* (hle_rb_core.c rb_pin)') + MAIN.replace('ROUNDS', str(rounds))
        with tempfile.TemporaryDirectory(prefix='copy early ') as tmp:
            src, exe = os.path.join(tmp, 'early.c'), os.path.join(tmp, 'early.exe')
            Path(src).write_text(change(code), encoding='utf-8')
            r = subprocess.run([cc.CLANG, '/nologo', '/O2', *cc.LINK_FLAGS, src, '/Fe' + exe, '/Fo' + tmp + os.sep, '/link', *cc.LINK_OPTIONS], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, (r.stdout + r.stderr)[-3000:])
            try:
                return subprocess.run([exe], capture_output=True, text=True, timeout=limit)
            except subprocess.TimeoutExpired:
                return subprocess.CompletedProcess(exe, 99, 'stood still', '')

    def test_every_list_done_once(self):
        r = self.run_it()
        self.assertEqual((r.returncode, r.stdout.strip()), (0, 'ok'), r.stdout + r.stderr[-2000:])

    def test_the_test_sees_a_break(self):
        for old, new in (('__atomic_store_n(&jobs_pub, (LONG)njobs, __ATOMIC_RELEASE);\n    jobs[njobs++]', '__atomic_store_n(&jobs_pub, (LONG)njobs + 1, __ATOMIC_RELEASE);\n    jobs[njobs++]'),   # a job shown before it is filled in
                         ('if (InterlockedCompareExchange(&jobs_next, e, j) == j) break;', 'jobs_next = e; break;'),                                                                 # taken twice
                         ('        __atomic_store_n(&jobs_pub, (LONG)njobs, __ATOMIC_RELEASE);\n', ''),                                                                             # the last ones left out
                         ('if (open) jobs_run();', ''),                                                                                                                               # the array moved under them
                         ('jobs_gate_on ? jobs_gate != 0 : jobs_done < helpers', '0')):                                                                                               # one still at work not waited for
            def change(code, old=old, new=new):
                self.assertEqual(code.count(old), 1, old)
                return code.replace(old, new)
            self.assertNotEqual(self.run_it(change, limit=30).returncode, 0, old)


if __name__ == '__main__':
    unittest.main()
