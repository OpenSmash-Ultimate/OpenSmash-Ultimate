"""linux/gpu_apart.inc: what the frame drawn beside a rollback's load reads and writes (Linux; a C compiler, no game).
The GPU thread runs a submission of two lists; the load stops it between two commands, puts a page back, and the game then
writes a page the load left alone. The submission must go on with every byte as before the load, its writes must stay out
of memory (but for a page outside the states), and with the switch off nothing may be stopped."""
import os, shutil, subprocess, sys, tempfile, unittest
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
C = r'''
#define _GNU_SOURCE
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <stdint.h>
#include <pthread.h>
typedef uint8_t u8; typedef uint16_t u16; typedef uint32_t u32; typedef uint64_t u64;
static u8 *mem, *copy; static u64 saves; static volatile int outside = 7;
#define G2H(g) ((void *)(mem + ((g) - 0x10000)))
#define H2G(p) ((u64)((const u8 *)(p) - mem) + 0x10000)
#define P(T, g) ((T *)G2H(g))
#define G2W(g, n) G2H(g)   /* (host.h's: to write there; nothing is protected here) */
#define YieldProcessor() __builtin_ia32_pause()
#define RENDERER_VULKAN 1
static int gfx_renderer(void) { return 1; }
static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
#define AcquireSRWLockExclusive pthread_mutex_lock
#define ReleaseSRWLockExclusive pthread_mutex_unlock
static u64 queued = 1, done; static void (*after_fn)(void); static volatile int after_busy;
static _Thread_local int rbw_mine; static void rbw_publish(void) {}
static u64 gpu_va_to_guest(u64 va) { return va; }
static u64 logged; static void gpu_rb_wrote(u64 g, u64 n) { (void)g; logged += n; }
static int rt_guarded(void *d, const void *s, size_t n, int c, int *e) { (void)c; (void)e; memcpy(d, s, n); return 1; }
#include "linux/include/gpu_apart.h"
int rb_apart_in_state(u64 g) { return (g - 0x10000) >> 12 != (u64)outside; }
const u8 *rb_apart_shadow(u64 g) { return rb_apart_in_state(g) ? copy + (g - 0x10000) : NULL; }
u64 rb_apart_saves(void) { return saves; }
static u32 stamped, st_of[8]; void watch_restamp(const u64 *p, u32 n) { stamped += n; for (u32 i = 0; i < n; i++) st_of[(p[i] - 0x10000) >> 12]++; }
#include "linux/gpu_apart.inc"
#define PG(i) (0x10000ull + (i) * 0x1000ull)
static int bad; static void ok(int c, const char *w) { printf("%s  %s\n", c ? "PASS" : "FAIL", w); bad |= !c; }
static volatile int started, go; static u32 sum; static u8 seen[0x3000], other;
static u64 entries[2];
static void *gpu(void *x) {
    (void)x; rbw_mine = 1;
    for (u32 i = 0; i < 2; i++) {
        gpu_apart_entries(entries, 2, i);
        const u32 *w = gpu_apart_on ? gpu_apart_list(i) : P(u32, entries[i] & 0xFFFFFFFFFCull);
        for (u64 k = 0; k < 4; k++) {
            if (!i && k == 1) { started = 1; while (!gpu_apart_ask && !go) YieldProcessor(); }
            if (gpu_apart_ask) w = gpu_apart_stop(w, k, 4);
            sum = sum * 10 + w[k];
        }
    }
    while (!go) YieldProcessor();
    memcpy(seen, GPU_SEEN(P(void, PG(2)), 0x3000), 0x3000);
    u32 v = 0x55555555;
    if (!GPU_PUT(PG(4) + 8, &v, 4)) memcpy(G2H(PG(4) + 8), &v, 4);
    if (!GPU_PUT(PG(5) + 8, &v, 4)) memcpy(G2H(PG(5) + 8), &v, 4);
    if (!GPU_PUT(PG(7) + 8, &v, 4)) memcpy(G2H(PG(7) + 8), &v, 4);
    other = *(const u8 *)GPU_SEEN(P(void, PG(5) + 8), 1) + *(const u8 *)GPU_SEEN(P(void, PG(5) + 12), 1);
    if (gpu_apart_on) gpu_apart_end();
    __atomic_store_n(&done, 1, __ATOMIC_RELEASE);
    return NULL;
}
int main(void) {
    mem = aligned_alloc(0x1000, 0x8000); copy = aligned_alloc(0x1000, 0x8000);
    memset(mem, 1, 0x8000);
    u32 a[4] = {1, 2, 3, 4}, b[4] = {5, 6, 7, 8};
    memcpy(G2H(PG(0)), a, 16); memcpy(G2H(PG(1)), b, 16);
    entries[0] = PG(0) | 4ull << 42; entries[1] = PG(1) | 4ull << 42;
    memcpy(copy, mem, 0x8000);
    memset(copy + 0x3000, 9, 0x1000);              /* page 3: the state's bytes are others */
    pthread_t t; pthread_create(&t, NULL, gpu, NULL);
    while (!started) YieldProcessor();
    int held = gpu_apart_hold(1);
    if (getenv("OFF")) { ok(!held && !gpu_apart_ask, "switch off: nothing is stopped"); go = 1; pthread_join(t, NULL); ok(sum == 12345678, "its lists run from memory"); return bad; }
    ok(held, "stopped between two commands");
    ok(!gpu_apart_hold(2), "with more in the queue: not stopped");
    u8 *d = gpu_apart_page(PG(3)); if (d) memcpy(d, G2H(PG(3)), 0x1000);
    ok(d && !gpu_apart_page(PG(3)), "a page is kept once");
    memcpy(G2H(PG(3)), copy + 0x3000, 0x1000);     /* the load */
    gpu_apart_go(1);
    memset(G2H(PG(0)), 0, 16); memset(G2H(PG(1)), 0, 16);   /* the game, running again: the lists' memory, and pages the load left alone */
    memset(G2H(PG(2)), 3, 0x1000); memset(G2H(PG(5)), 3, 0x1000);
    ok(!gpu_apart_hold(1), "a second load straight after: waits");
    go = 1; pthread_join(t, NULL);
    ok(sum == 12345678, "its lists as they were");
    int same = 1; for (int i = 0; i < 0x3000; i++) same &= seen[i] == 1;
    ok(same, "every byte it reads as before the load (page put back, page written again, page left alone)");
    ok(other == 0x55 + 1, "it reads what it wrote, the rest of that page as before the load");
    ok(*(u32 *)G2H(PG(4) + 8) == 0x01010101 && *(u32 *)G2H(PG(5) + 8) == 0x03030303, "its writes stay out of the states' memory");
    ok(*(u32 *)G2H(PG(7) + 8) == 0x55555555 && logged == 4, "a page outside the states is written, and logged");
    ok(!gpu_apart_on && !ap_find(PG(3)) && st_of[3] == 1 && st_of[4] == 1 && st_of[5] >= 1, "at its end the copies are gone, their pages counted as written");
    ok(st_of[2] == 1, "a page the game wrote again and it read as before counts as written too");
    ok(!st_of[1] && !st_of[7] && !sn.n, "one that is as it was does not, and none is left noted");
    return bad;
}
'''
CC = shutil.which(os.environ.get("CC", "clang")) or shutil.which("gcc")
@unittest.skipUnless(sys.platform.startswith("linux") and CC, "Linux with a C compiler")
class LoadApart(unittest.TestCase):
    def test_what_the_frame_reads_and_writes(self):
        with tempfile.TemporaryDirectory() as d:
            with open(d + "/t.c", "w") as f: f.write(C)
            r = subprocess.run([CC, "-std=gnu11", "-O2", "-Wno-psabi", "-I", os.path.join(ROOT, "runtime"), d + "/t.c", "-o", d + "/t", "-lpthread"],
                               capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stderr)
            e = {k: v for k, v in os.environ.items() if not k.startswith("SSBU_") and k != "OFF"}
            for env in ({}, {"SSBU_RB_LOAD_APART": "2"}, {"SSBU_RB_LOAD_APART": "0", "OFF": "1"}):
                with self.subTest(env=env):
                    r = subprocess.run([d + "/t"], env={**e, **env}, timeout=20, capture_output=True, text=True)
                    print("==", env, r.stdout, sep="\n")
                    self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
                    self.assertIn("PASS", r.stdout)
if __name__ == "__main__": unittest.main()
