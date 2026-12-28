"""runtime/hle_rb_state.c, a load of a state some saves back (SSBU_RB_UNDO_ONCE): each page written once with the oldest record's
bytes, only where they differ, against the records put back one after another. The code itself, taken from the source and run on
made-up memory (no game files), many random sets of records of 1 to 6 states.

- memory, the shadow and the pages' presence end byte for byte as the old way leaves them;
- the hash kept for a page is its shadow's, for the next sync; the pages the old way opens are open;
- nothing outside the records' pages is touched, and the marks of one load are gone at the next;
- records that hold more than content (a page given back or committed) still go the old way;
- entries of whole pages and of some of a page's 256-byte blocks, in one record and across them: each block once."""
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))
import test_rb_shadow_drop as base  # noqa: E402
import rb_code  # noqa: E402
from test_rb_shadow_drop import blocks, body, line  # noqa: E402

STATE = base.STATE


HASH = '#if defined(__x86_64__) || defined(_M_X64)\n__attribute__((target("aes,sse4.1")))\n#endif\nstatic u64 page_hash(const u8 *p) {'


BEFORE = base.BEFORE.replace(
    'static struct { Undo undo; } ring[RING_MAX];', 'typedef struct Slot { Undo undo; } Slot;\nstatic Slot ring[RING_MAX];').replace('#define N 100 ', '#define N 6 ')

STUBS = r'''
#include <emmintrin.h>
#include <smmintrin.h>
#include <wmmintrin.h>
#ifdef __APPLE__   /* (its pages are 16 KiB: one of 4 cannot be closed alone; there the marks alone say which ones are) */
#define VirtualProtect(a, n, p, old) (*(old) = 0, 1)
#endif
enum { U_CONTENT, U_COMMIT, U_ABSENT };
enum { wk_pub = 0 };
static volatile LONG jobs_next, jobs_pub, jobs_shut;
static int js_open;
static void jobs_start(void) {}
static u32 njobs, jobs_cap, nscan;
static Undo *undo_to;
static u64 *scan_dirty, scan_stamp, (*scan_ranges)[2];
static void watch_rb_scan(u64 lo, u64 hi, u64 s, void **p) { (void)lo; (void)hi; (void)s; (void)p; }
static void watch_rb_dirty_scan(u64 lo, u64 hi, u64 *b, void **p) { (void)lo; (void)hi; (void)b; (void)p; }
static int jobs_nt, undo_nt = 1, ph_on = 2;
static u64 hash_[N * CH_PAGES], *ph_hash = hash_, gpu_[N * 8], *sm_gpu = gpu_;
static u32 tag_[N * CH_PAGES], *ph_tag = tag_, ph_seq = 100;
static u8 ok_[N], *ph_ok = ok_;
static LONG64 ph_n[4];
static u64 sm_hash[N * CH_PAGES]; static u32 sm_hv[N * CH_PAGES], sm_hepoch;
static u64 sm_page_hash(const u8 *p) { (void)p; return 0; }
static int sm_is_cold(const void *p) { return sm_bit(sm_cold, sm_ap(p)); }
static int ph_gpu_ok(u64 a) { (void)a; return 1; }
static void ph_forget(const u8 *p) { ph_tag[sm_ap(p)] = 0; }
static int is_gpu_page(const void *p) { return sm_bit(sm_gpu, sm_ap(p)); }
static long long undo_opened;
static int gave, committed;
static void ld_ev_note(int k, const void *p) { (void)p; if (k == 1) committed++; else gave++; }
static void gpu_memory_unmapping(u64 a, u64 n) { (void)a; (void)n; }
static int kernel_rb_keep_page(void *p) { (void)p; return 1; }
static void sm_gone(const u8 *p) { (void)p; }
static void sm_present(const u8 *p) { (void)p; }
static u64 sm_open_locked(u64 i, u64 e) { (void)e; DWORD old; CHECK(VirtualProtect((u8 *)area + (i << 12), 0x1000, PAGE_READWRITE, &old)); sm_cold[i >> 6] &= ~(1ull << (i & 63)); return 1; }
/* a page whose copy was given up: filled again from memory when it is asked for (shadow_ensure) */
static u8 *shadow_page(Chunk *c, const u8 *p) {
    u64 a = sm_ap(p);
    if (sm_bit(sm_unc, a)) { memcpy(c->copy + (p - c->base), p, 0x1000); sm_unc[a >> 6] &= ~(1ull << (a & 63)); sm_lazy[a >> 6] &= ~(1ull << (a & 63)); }
    return c->copy + (p - c->base);
}
static Slot *slot_at(int age) { return &ring[age]; }
static void jobs_run(void);
'''

MAIN = r'''
static void jobs_run(void) { jobs_next = 0; jobs_pub = (LONG)njobs; jobs_shut = 1; jobs_work(); njobs = 0; }
static u64 rs = 88172645463325252ull;
static u32 rnd(u32 n) { rs ^= rs << 13; rs ^= rs >> 7; rs ^= rs << 17; return (u32)(rs % n); }
#define BYTES ((size_t)N << CH_SHIFT)
static u8 *m0, *m1;                               /* memory and shadow at the start; memory and shadow as the old way leaves them */
static u64 pres0[N][8], cold0[N * 8], unc0[N * 8], pres1[N][8], cold1[N * 8];
static u8 *shadow;
static void set_marks(void) {
    DWORD old;
    CHECK(VirtualProtect((u8 *)area, BYTES, PAGE_READWRITE, &old));
    memcpy((u8 *)area, m0, BYTES); memcpy(shadow, m0 + BYTES, BYTES);
    for (u32 i = 0; i < N; i++) memcpy(chunks[i].present, pres0[i], 64);
    memcpy(sm_cold, cold0, sizeof cold0); memcpy(sm_unc, unc0, sizeof unc0); memcpy(sm_lazy, unc0, sizeof unc0);
    for (u32 a = 0; a < N * CH_PAGES; a++) { ph_tag[a] = 7; ph_hash[a] = 1; if (sm_bit(sm_cold, a)) CHECK(VirtualProtect((u8 *)area + ((u64)a << 12), 0x1000, PAGE_READONLY, &old)); }
}
static int gpu_any(int age) { for (int s = 1; s <= age; s++) for (u32 i = 0; i < ring[s].undo.n; i++) if (is_gpu_page(ring[s].undo.cur[i])) return 1; return 0; }
int main(void) {
    area = (u64)(uintptr_t)VirtualAlloc(NULL, BYTES, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    shadow = VirtualAlloc(NULL, BYTES, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    m0 = malloc(2 * BYTES); m1 = malloc(2 * BYTES);
    CHECK(area && shadow && m0 && m1);
    for (u32 i = 0; i < N; i++) { chunk_map[i] = &chunks[i]; chunk_ids[i] = i; chunks[i].base = (u8 *)area + ((u64)i << CH_SHIFT); chunks[i].copy = shadow + ((u64)i << CH_SHIFT); ph_ok[i] = 1; }
    sm_on = 1;
    long long entries = 0, put = 0, whole = 0, some = 0;   /* (entries, put: the blocks in the records, and those written) */
    for (int round = 0; round < 60; round++) {
        int age = 1 + rnd(6), other = round % 10 == 9;      /* (other: a record with more than content) */
        for (size_t i = 0; i < 2 * BYTES / 8; i++) ((u64 *)m0)[i] = i * 0x9e3779b97f4a7c15ull + round;
        memset(gpu_, 0, sizeof gpu_); memset(cold0, 0, sizeof cold0); memset(unc0, 0, sizeof unc0);
        for (u32 i = 0; i < N; i++) for (int w = 0; w < 8; w++) { pres0[i][w] = ~0ull; gpu_[i * 8 + w] = rnd(3) ? 0 : ((u64)rnd(~0u) << 32) | rnd(~0u); }
        for (u32 a = 0; a < N * CH_PAGES; a++) {
            u32 r = rnd(10);
            if (r < 3) cold0[a >> 6] |= 1ull << (a & 63);
            if (r == 0) unc0[a >> 6] |= 1ull << (a & 63);
            if (r == 5) memcpy(m0 + BYTES + ((size_t)a << 12), m0 + ((size_t)a << 12), 0x1000);
        }
        for (int s = 1; s <= age; s++) {
            Undo *u = &ring[s].undo; static u16 used[N * CH_PAGES];   /* (the blocks of a page this record has) */
            memset(used, 0, sizeof used); u->n = u->fill = 0;
            u32 want = rnd(3) ? 200 + rnd(900) : rnd(5);
            for (u32 i = 0; i < want; i++) {
                u32 a = rnd(4) ? rnd(600) : rnd(N * CH_PAGES);   /* (most of them the same pages again) */
                u32 part = (rnd(3) ? UNDO_ALL : rnd(0x10000)) & ~used[a];   /* (whole, or some of its blocks; each once a record) */
                if (!part) continue;
                u8 d[0x1000];
                memcpy(d, m0 + (rnd(2) ? BYTES : 0) + ((size_t)a << 12), 0x1000);          /* as it was, but for some bytes, or none */
                for (u32 k = rnd(4) ? rnd(6) : 0; k; k--) d[rnd(0x1000)] = (u8)rnd(256);
                if (!rnd(8)) memset(d, rnd(256), 0x1000);
                u32 e = undo_new(u, (u8 *)area + ((u64)a << 12), other && part == UNDO_ALL && !rnd(50) ? U_COMMIT : U_CONTENT, part);
                CHECK(e == u->n - 1);
                used[a] |= (u16)part;
                u8 *to = undo_page(u, e);
                for (u32 b = 0; b < 16; b++) if (part >> b & 1) { memcpy(to, d + b * 0x100, 0x100); to += 0x100; }
            }
        }
        u64 n_old, n_new;
        set_marks(); once_now = 0; undo_beside(age, 1); n_old = undo_beside(age, 2);
        memcpy(m1, (u8 *)area, BYTES); memcpy(m1 + BYTES, shadow, BYTES);
        for (u32 i = 0; i < N; i++) memcpy(pres1[i], chunks[i].present, 64);
        memcpy(cold1, sm_cold, sizeof cold1);
        int was = committed;
        set_marks(); once_now = 1; undo_beside(age, 1); n_new = undo_beside(age, 2);
        CHECK(n_old == n_new);
        for (u32 a = 0; a < N * CH_PAGES; a++) {
            CHECK(!memcmp((u8 *)area + ((u64)a << 12), m1 + ((size_t)a << 12), 0x1000));
            CHECK(!memcmp(shadow + ((size_t)a << 12), m1 + BYTES + ((size_t)a << 12), 0x1000));
            if (ph_tag[a] == ph_seq) CHECK(ph_hash[a] == page_hash(shadow + ((size_t)a << 12)));
            else CHECK(ph_tag[a] == 0 || ph_tag[a] == 7);
        }
        for (u32 i = 0; i < N; i++) { CHECK(!memcmp(pres1[i], chunks[i].present, 64) && !chunks[i].put_on); for (int w = 0; w < 8; w++) CHECK(!chunks[i].put[w]); }
        CHECK(!memcmp(cold1, sm_cold, sizeof cold1));
        int content = committed == was;
        if (content) CHECK(once_seen <= n_new);
        else CHECK(other && once_seen == 0);
        /* (a page first met whole has its hash, one put together from entries of some blocks none) */
        static u16 met[N * CH_PAGES];   /* (its blocks met) */
        long long listed = 0;
        memset(met, 0, sizeof met);
        if (content) for (int s = age; s >= 1; s--) for (u32 i = 0; i < ring[s].undo.n; i++) {
            u64 a = sm_ap(ring[s].undo.cur[i]);
            u32 part = ring[s].undo.part[i], fresh = part & ~met[a];
            int all = part == UNDO_ALL;
            if (!met[a]) { CHECK(ph_tag[a] == (all ? ph_seq : 0)); whole += all; some += !all; }
            met[a] |= (u16)part; listed += fresh != 0;
            entries += __popcnt(part); put += __popcnt(fresh);
        }
        if (content) CHECK((long long)once_seen == listed);          /* (an entry with nothing new in it is not listed) */
        ph_seq++;
        if (content) {   /* SSBU_RB_LOAD_MERGE: the records gone through once, the GPU's pages after the others */
            set_marks(); u64 seen = undo_put_list(age, 2);
            CHECK(seen == once_seen && !nujobs == !gpu_any(age));
            for (u32 i = 0; i < N; i++) for (u32 k = 0; k < CH_PAGES; k++) CHECK(!is_put(&chunks[i], k) || chunks[i].put_on);
            jobs_run();
            for (int s = 1; s <= age; s++) for (u32 i = 0; i < ring[s].undo.n; i++) { u8 *p = ring[s].undo.cur[i]; CHECK(is_put(chunk_of(p, 0), sm_ap(p) % CH_PAGES)); if (is_gpu_page(p)) CHECK(!memcmp(p, m0 + ((size_t)sm_ap(p) << 12), 0x1000)); }
            for (u32 i = 0; i < nujobs; i++) jobs[njobs++] = ujobs[i];
            nujobs = 0; jobs_run(); undo_marks_off();
            CHECK(!memcmp((u8 *)area, m1, BYTES) && !memcmp(shadow, m1 + BYTES, BYTES) && !memcmp(cold1, sm_cold, sizeof cold1));
            for (u32 a = 0; a < N * CH_PAGES; a++) if (ph_tag[a] == ph_seq) CHECK(ph_hash[a] == page_hash(shadow + ((size_t)a << 12)));
            for (u32 i = 0; i < N; i++) { CHECK(!memcmp(pres1[i], chunks[i].present, 64) && !chunks[i].put_on); for (int w = 0; w < 8; w++) CHECK(!chunks[i].put[w]); }
            ph_seq++;
        }
    }
    CHECK(put * 10 < entries * 7 && committed && whole > 1000 && some > 1000);          /* (many blocks were in more than one record, and both ways were walked) */
    puts("ok");
    return 0;
}
'''


@unittest.skipUnless(rb_code.HAVE, rb_code.NEEDS)
class Once(unittest.TestCase):
    def run_it(self, change=lambda c: c):
        code = BEFORE + blocks() + STUBS + line('typedef struct CopyJob {') + 'static CopyJob *jobs;\n' + ''.join(body(STATE, h) for h in (
            'static void job_add(u8 *d1, const u8 *s1, u8 *d2, const u8 *s2, u32 slot) {', HASH,
            'static void ph_job(u64 a, int dir) {', 'static void page_copy_as(u8 *d, const u8 *s, int nt) {')) + \
            'static u64 once_seen;\nstatic int once_now;\n' + ''.join(body(STATE, h) for h in (
                'static void page_put(u8 *d, const u8 *s) {', 'static void blocks_put(u8 *d, u8 *e, const u8 *s, u32 part, u32 mk) {')) + line('static void page_copy(u8 *d, const u8 *s) {') + ''.join(body(STATE, h) for h in (
                    'static void jobs_work(void) {', 'static int settle_runs(void) {', 'static void give_back(u8 *lo, u8 *hi) {', 'static void undo_apply(const Undo *u, int part) {')) + line('static const Undo *undo_at(int age) {') + ''.join(line(h) for h in (
                        'static CopyJob *ujobs;', 'static Chunk **put_on;', 'static int is_put(const Chunk *c, u32 k) {', 'static u32 put_got(const Chunk *c, u32 k) {')) + ''.join(body(STATE, h) for h in ('static void undo_marks_off(void) {',
                        'static void put_on_add(Chunk *c) {', 'static int undo_put_one(const Undo *u, u32 i, int gpu) {',
                        'static u64 undo_put_list(int age, int gpu) {', 'static int undo_content_only(int age) {', 'static u64 undo_beside(int age, int phase) {')) + MAIN
        with tempfile.TemporaryDirectory(prefix='undo once ') as tmp:
            r, exe = rb_code.build(change(code), tmp, 'once')
            self.assertEqual(r.returncode, 0, (r.stdout + r.stderr)[-3000:])
            return subprocess.run([exe], capture_output=True, text=True, timeout=120)

    def test_the_same_as_one_record_after_another(self):
        r = self.run_it()
        self.assertEqual((r.returncode, r.stdout.strip()), (0, 'ok'), r.stdout + r.stderr[-2000:])

    def test_the_test_sees_a_break(self):
        for old, new in (('for (int a = age; a >= 1; a--) {', 'for (int a = 1; a <= age; a++) {'),                     # the newest record's bytes
                         ('m = part & ~got;', 'm = part;'),                                                               # not once
                         ('if (x) memcpy(d + i, a, 64);', 'if (x >> 8) memcpy(d + i, a, 64);'),                          # a changed byte left out
                         ('page_put(q->d2, q->s1);', ''),                                                                # the shadow forgotten
                         ('memset(put_on[i]->put, 0, sizeof put_on[i]->put);', ''),                                           # marks left over
                         ('if (!(mk >> (o >> 8) & 1)) continue;', ''),                                                    # a block an older record had
                         ('(__m128i *)((t ? e : d) + o + i)', '(__m128i *)(d + o + i)'),                                  # some blocks: the shadow forgotten
                         ('ph_hash[q->hx - 1] = page_hash(q->s1);', 'ph_hash[q->hx - 1] = page_hash(q->s1) + 1;'),       # a wrong hash
                         ('ujobs[nujobs++] = jobs[--njobs];', 'nujobs++; njobs--;'),                                     # merged: a GPU page lost
                         ('if (gpu == 2 && gp) {', 'if (0) {')):                                                         # merged: a GPU page too early
            def change(code, old=old, new=new):
                self.assertEqual(code.count(old), 1, old)
                return code.replace(old, new)
            self.assertNotEqual(self.run_it(change).returncode, 0, old)


if __name__ == '__main__':
    unittest.main()
