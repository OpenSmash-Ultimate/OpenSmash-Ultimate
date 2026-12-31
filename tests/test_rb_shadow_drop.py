"""runtime/hle_rb_state.c "the copy given back once an online match is over" (SSBU_RB_SHADOW_DROP): the code itself, taken
from the source and run on made-up chunks of real memory (no game files), and where hle_rb_core.c calls it.

- every copy and undo record is given back, a little at each step; what is left when the next first save comes is done at once;
- the pages the copy shared with memory stay read-only and shared until written, and a write opens them with no copy made; the
  next first save takes those nothing has written as they are, the others are shared anew;
- =2, the first version: all of them writable again, no mark left;
- a thread writing those pages all the while loses no write;
- not with a state kept, the threads held, the state map on, without the shared first save, or switched off;
- at a match's end only: not while a tie waits for its sudden death, not by the copies taken before a fight."""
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

STATE = (ROOT / 'runtime' / 'hle_rb_state.c').read_text(encoding='utf-8')
CORE = (ROOT / 'runtime' / 'hle_rb_core.c').read_text(encoding='utf-8')


def body(source, head):
    a = source.index(head)
    return source[a:source.index('\n}\n', a) + 3]


def line(head):
    a = STATE.index(head)
    return STATE[a:STATE.index('\n', a) + 1]


def section():
    a = STATE.index('/* ---- THE COPY GIVEN BACK ONCE AN ONLINE MATCH IS OVER ----')
    return STATE[a:STATE.index('\n}\n', STATE.index('\nint rb_shadow_drop(void) {', a)) + 3]


def blocks():
    a = STATE.index('#define UNDO_SPAN')
    return STATE[a:STATE.index('/* An entry for the page in undo_to', a)]


BEFORE = (r'''#include <windows.h>
#include <intrin.h>
#include <emmintrin.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
typedef unsigned char u8; typedef unsigned short u16; typedef unsigned int u32; typedef unsigned long long u64;
#define CHECK(x) do { if (!(x)) { printf("failed: %s (line %d)\n", #x, __LINE__); fflush(stdout); exit(1); } } while (0)
#define CH_SHIFT 21
#define CH_PAGES 512
#define N 100                       /* chunks */
#define SM_HP 1
#define RING_MAX 64
#define ALIAS_BASE area
#define ALIAS_SIZE ((u64)N << CH_SHIFT)
#define G2H(a) ((u8 *)(uintptr_t)(a))
#define H2G(p) ((u64)(uintptr_t)(p))
#define G2V(a) ((void *)(uintptr_t)(a))
#define rt_fatal(...) do { printf(__VA_ARGS__); exit(2); } while (0)
enum { K_ALIAS, K_WATCHED, K_COMPARE };
@CHUNK@static u64 area;
static Chunk chunks[N], *chunk_map[N];
static u32 chunk_ids[N], nchunks = N;
static u64 sm_cold[N * 8], sm_hot[N * 8], sm_lazy[N * 8], sm_unc[N * 8], sm_near[N * 8];
static volatile LONG64 lazy_pages, sm_faults, sm_opened, sm_fault_ticks;
static long long lazy_filled, lazy_between;
static volatile int sm_on;
static int shadow_ok, held, ring_count, lazy1 = 1, settled, undo_seen, sm_group = 16;
static u32 undo_hw[2], opens[N];
static SRWLOCK sm_lock = SRWLOCK_INIT;
static double clock_ms, tick;      /* (a clock of its own: each look at it `tick` ms later) */
static double now_ms(void) { return clock_ms += tick; }
static int lazy1_on(void) { return lazy1; }
static void gdef_settle(void) { settled++; }
static void al_cpu_wrote(u64 g, u64 n) { (void)g; (void)n; }
static u64 sm_ap(const void *p) { return (H2G(p) - ALIAS_BASE) >> 12; }
static int sm_alias(const void *p) { u64 a = H2G(p); return a >= ALIAS_BASE && a < ALIAS_BASE + ALIAS_SIZE; }
static int sm_bit(const u64 *m, u64 i) { return (int)(m[i >> 6] >> (i & 63) & 1); }
static void sm_opening(u64 a) { opens[a >> 9]++; }
static void kmap(u64 (*g)[2], u32 *n) { g[0][0] = area; g[0][1] = (u64)N << CH_SHIFT; *n = 1; }
static int base_cmp(const void *a, const void *b) { (void)a; (void)b; return 0; }
static u64 watch_rb_take(u64 lo, u64 hi) { (void)lo; (void)hi; return 77; }
static void upper_note(EXCEPTION_POINTERS *e) { (void)e; }   /* (the split log's count: not looked at here) */
static int lazy_on(void) { return 1; }
static int sm_alloc(void) { return 1; }
static int sm_want = 1, lazy1_want = 1, lazy1_vp_calls;
static long long lazy1_pages, lazy1_copied;
static double lazy1_ms, lazy1_vp_ms, lazy1_ch_ms, lazy1_take_ms;
static int rw_committed(const MEMORY_BASIC_INFORMATION *m) { return m->State == MEM_COMMIT && m->Protect == PAGE_READWRITE; }
static void set_present(Chunk *c, u32 k, int on) { if (on) c->present[k >> 6] |= 1ull << (k & 63); else c->present[k >> 6] &= ~(1ull << (k & 63)); }
static int copy_back(void *p) { return VirtualAlloc(p, 0x1000, MEM_COMMIT, PAGE_READWRITE) != NULL; }
static int copy_give(void *p, u64 n) { return VirtualFree(p, n, MEM_DECOMMIT) != 0; }
static Chunk *chunk_of(const u8 *p, int make) { (void)make; return chunk_map[(H2G(p) - area) >> CH_SHIFT]; }
static volatile int sdrop_nocopy;
@UNDO@static struct { Undo undo; } ring[RING_MAX];
''').replace('@CHUNK@', line('typedef struct Chunk {')).replace(   # (the source's own: they change with it)
    '@UNDO@', line('typedef struct Undo {') + line('#define UNDO_ALL ') + line('#define NO_SLOT '))

AFTER = r'''
#define SHARED 500                  /* a chunk's pages 0..499 shared, 500..505 with a copy of their own, 506..511 not there */
#define OWN 506
static u8 page_byte(u64 a) { return (u8)(a * 7 + 3); }
/* everything as a fight with rollback leaves it */
static void arm(void) {
    DWORD old;
    memset(opens, 0, sizeof opens);
    for (u32 i = 0; i < N; i++) {
        Chunk *c = chunk_map[i] = &chunks[i];
        chunk_ids[i] = i;
        c->base = (u8 *)area + ((u64)i << CH_SHIFT);
        c->kind = i == 10 ? K_WATCHED : K_ALIAS;
        if (!c->copy) c->copy = VirtualAlloc(NULL, 1ull << CH_SHIFT, MEM_RESERVE, PAGE_READWRITE);
        CHECK(c->copy);
        for (u32 k = 0; k < CH_PAGES; k++) {
            u64 a = (u64)i * CH_PAGES + k, m = 1ull << (a & 63);
            if (k < OWN) { c->present[k >> 6] |= 1ull << (k & 63); c->base[(u64)k << 12] = page_byte(a); }
            if (c->kind != K_ALIAS) continue;
            if (k < SHARED) { sm_cold[a >> 6] |= m; sm_lazy[a >> 6] |= m; lazy_pages++; }
            if (k >= SHARED && k < OWN) { CHECK(copy_back(c->copy + ((u64)k << 12))); sm_unc[a >> 6] &= ~m; sm_hot[a >> 6] |= m; }
            else sm_unc[a >> 6] |= m;
        }
        if (c->kind == K_ALIAS) CHECK(VirtualProtect(c->base, (u64)SHARED << 12, PAGE_READONLY, &old));
    }
    shadow_ok = 1;
}
static void all_given_back(void) {
    MEMORY_BASIC_INFORMATION m;
    CHECK(!sdrop_run && lazy_pages == 0 && !sdrop_nocopy);
    for (u32 i = 0; i < N; i++) {
        Chunk *c = chunk_map[i];
        if (c->kind != K_ALIAS) { CHECK(c->present[0] == ~0ull && !opens[i]); continue; }   /* (not the drop's business) */
        CHECK(opens[i] >= 1);
        for (u32 w = 0; w < 8; w++) CHECK(!sm_cold[i * 8 + w] && !sm_lazy[i * 8 + w] && !sm_hot[i * 8 + w] && sm_unc[i * 8 + w] == ~0ull && !c->present[w] && !c->pushed[w]);
        CHECK(VirtualQuery(c->base, &m, sizeof m) && m.State == MEM_COMMIT && m.Protect == PAGE_READWRITE && (u8 *)m.BaseAddress + m.RegionSize >= c->base + (1ull << CH_SHIFT));
        CHECK(VirtualQuery(c->copy, &m, sizeof m) && m.State == MEM_RESERVE && m.RegionSize == 1ull << CH_SHIFT);
    }
}
/* the pages given up, still shared where nothing wrote: `open(a)` says which were written since */
static u8 wrote_to[N * CH_PAGES];
static void copies_given_back(void) {
    MEMORY_BASIC_INFORMATION m;
    LONG64 shared = 0;
    CHECK(!sdrop_run && sdrop_nocopy);
    for (u32 i = 0; i < N; i++) {
        Chunk *c = chunk_map[i];
        if (c->kind != K_ALIAS) { CHECK(c->present[0] == ~0ull && !opens[i]); continue; }
        for (u32 w = 0; w < 8; w++) CHECK(sm_unc[i * 8 + w] == ~0ull && !c->present[w] && !c->pushed[w] && sm_cold[i * 8 + w] == sm_lazy[i * 8 + w]);
        CHECK(VirtualQuery(c->copy, &m, sizeof m) && m.State == MEM_RESERVE && m.RegionSize == 1ull << CH_SHIFT);
        for (u32 k = 0; k < CH_PAGES; k++) {
            u64 a = (u64)i * CH_PAGES + k;
            CHECK(VirtualQuery(c->base + ((u64)k << 12), &m, sizeof m) && m.State == MEM_COMMIT);
            CHECK(sm_bit(sm_lazy, a) == (m.Protect == PAGE_READONLY));
            if (wrote_to[a] || k >= SHARED) CHECK(!sm_bit(sm_lazy, a));
            shared += sm_bit(sm_lazy, a);
        }
    }
    CHECK(shared == lazy_pages);
}
/* a first save's sharing: every page of the area there and shared, those closed all along among them */
static void first_save(void) {
    u64 clock = 0;
    sdrop_rest();
    LONG64 before = lazy_pages;
    CHECK(lazy_first(&clock) == 1 && !sdrop_nocopy && clock == 77);
    MEMORY_BASIC_INFORMATION m;
    for (u32 i = 0; i < N; i++) {
        Chunk *c = chunk_map[i];
        if (c->kind != K_ALIAS) continue;
        CHECK(VirtualQuery(c->base, &m, sizeof m) && m.Protect == PAGE_READONLY && m.RegionSize >= 1ull << CH_SHIFT);
        for (u32 w = 0; w < 8; w++) CHECK(c->present[w] == ~0ull && sm_cold[i * 8 + w] == ~0ull && sm_lazy[i * 8 + w] == ~0ull);
    }
    CHECK(lazy_pages == (LONG64)(N - 1) * CH_PAGES && before <= lazy_pages);
    /* a write now makes the copy first again */
    u64 a = 3 * CH_PAGES + 17; u8 *p = (u8 *)area + (a << 12), was = p[5];
    p[5] = (u8)(was + 1);
    CHECK(!sm_bit(sm_unc, a) && chunks[3].copy[(17ull << 12) + 5] == was && p[5] == (u8)(was + 1));
    p[5] = was;
}
static volatile LONG stop_writing;
static u8 last[N * CH_PAGES];        /* what the thread wrote last to each page's second byte */
static DWORD WINAPI writer(void *arg) {
    u32 r = 12345; long long n = 0;
    while (!stop_writing) {
        r = r * 1664525u + 1013904223u;
        u64 a = (r >> 4) % (N * CH_PAGES);
        if (a / CH_PAGES == 10) continue;
        last[a]++;
        ((volatile u8 *)area)[(a << 12) + 1] = last[a];
        n++;
    }
    *(long long *)arg = n;
    return 0;
}
/* (by itself in a process of its own: the limit is read once) */
static int by_time(void) {
    arm();
    for (int i = 0; i < 24; i++) for (int k = 0; k < 9; k++) CHECK(undo_more(&ring[i].undo));   /* (9 MB each) */
    tick = 0.4;
    CHECK(rb_shadow_drop());
    int steps = 0;
    long long undo0 = undo_committed;
    u32 chunk0 = 0, done = 0;
    while (sdrop_run) {
        rb_shadow_drop_step(); steps++;
        long long gave = undo0 - undo_committed; u32 ch = sdrop_chunk - chunk0;
        CHECK(gave <= 4 * 2 * UNDO_STEP && ch <= 5 && (gave || ch));      /* (4 looks at the clock: 0.4 .. 1.6 ms) */
        done += ch; undo0 = undo_committed; chunk0 = sdrop_chunk;
    }
    CHECK(done == N && undo_committed == 0 && sdrop.undo == 24 * 9 * UNDO_STEP && steps >= (24 * 9 / 2 + N - 2) / 4 && steps < 70);
    CHECK(sdrop.worst < 2.1);
    copies_given_back();
    puts("ok");
    return 0;
}
int main(int argc, char **argv) {
    (void)argv;
    u8 *raw = VirtualAlloc(NULL, ((u64)N + 1) << CH_SHIFT, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    CHECK(raw);
    area = (H2G(raw) + (1ull << CH_SHIFT) - 1) & ~((1ull << CH_SHIFT) - 1);

    if (argc > 1) return by_time();
    _putenv("SSBU_RB_SHADOW_DROP_MS=0");

    /* when it must not begin, nothing changes */
    arm();
    LONG64 shared = lazy_pages;
    CHECK(shared == (N - 1) * SHARED);
    sm_on = 1; CHECK(!rb_shadow_drop()); sm_on = 0;
    held = 1; CHECK(!rb_shadow_drop()); held = 0;
    ring_count = 1; CHECK(!rb_shadow_drop()); ring_count = 0;
    lazy1 = 0; CHECK(!rb_shadow_drop()); lazy1 = 1;
    _putenv("SSBU_RB_SHADOW_DROP=0"); sdrop_want = -1; CHECK(!rb_shadow_drop());
    rb_shadow_drop_step(); sdrop_rest();
    CHECK(shadow_ok && lazy_pages == shared && sm_bit(sm_cold, 0) && !opens[0] && !sdrop_run);
    _putenv("SSBU_RB_SHADOW_DROP="); sdrop_want = -1;

    /* a whole one, =2: 16 MB of undo blocks and a few chunks a step */
    _putenv("SSBU_RB_SHADOW_DROP=2"); sdrop_want = -1;
    CHECK(undo_more(&ring[0].undo) && undo_more(&ring[0].undo) && undo_more(&ring[7].undo));
    undo_hw[0] = 9;
    CHECK(rb_shadow_drop() && !shadow_ok && !undo_hw[0] && settled);
    CHECK(!rb_shadow_drop());        /* (under way: not twice) */
    CHECK(lazy_pages == shared && !sdrop_nocopy);     /* (nothing yet at the match's end itself) */
    int steps = 0;
    while (sdrop_run) { rb_shadow_drop_step(); CHECK(++steps < 50); }
    CHECK(steps == (N - 1 + SDROP_STEP - 1) / SDROP_STEP);   /* (two records: fewer steps than the chunks take) */
    CHECK(!ring[0].undo.cap && !ring[0].undo.cur && !ring[7].undo.cap && undo_committed == 0 && !undo_out);
    CHECK(sdrop.undo == 3 * UNDO_STEP && sdrop.opened == (u64)shared && sdrop.copies == (N - 1) * (OWN - SHARED));
    all_given_back();
    for (u64 a = 0; a < N * CH_PAGES; a++) if (a % CH_PAGES < OWN) CHECK(((u8 *)area)[a << 12] == page_byte(a));

    /* the next first save comes before it is over: the rest at once, a block it did not reach kept */
    arm();
    CHECK(undo_more(&ring[5].undo));
    CHECK(rb_shadow_drop());
    sdrop_rest();
    CHECK(undo_nfree == 1 && undo_committed == UNDO_STEP && !ring[5].undo.cap);
    all_given_back();
    arm();
    CHECK(rb_shadow_drop());
    rb_shadow_drop_step();   /* (the block and 48 chunks) */
    CHECK(sdrop_run && !undo_nfree && undo_committed == 0 && lazy_pages == (N - 1 - SDROP_STEP) * SHARED);
    sdrop_rest();
    all_given_back();

    /* as shipped: the shared pages stay so */
    AddVectoredExceptionHandler(1, sm_fault);
    _putenv("SSBU_RB_SHADOW_DROP="); sdrop_want = -1;
    arm();
    CHECK(rb_shadow_drop() && sdrop_nocopy);
    ((volatile u8 *)area)[(5ull << 12) + 9] = 1; wrote_to[5] = 1;                  /* (before its chunk's step, and after) */
    while (sdrop_run) rb_shadow_drop_step();
    ((volatile u8 *)area)[((u64)(90 * CH_PAGES + 7) << 12) + 9] = 1; wrote_to[90 * CH_PAGES + 7] = 1;
    CHECK(sdrop.opened == 0 && sdrop.copies == (N - 1) * (OWN - SHARED) && lazy_pages < shared && lazy_pages > shared - 200 && lazy_filled == 0);
    copies_given_back();
    for (u64 a = 0; a < N * CH_PAGES; a++) if (a % CH_PAGES < OWN) CHECK(((u8 *)area)[a << 12] == page_byte(a));
    first_save();
    CHECK(VirtualProtect((void *)(uintptr_t)area, ALIAS_SIZE, PAGE_READWRITE, &(DWORD){0}));
    lazy_pages = 0; memset(wrote_to, 0, sizeof wrote_to);
    for (u32 i = 0; i < N; i++) copy_give(chunks[i].copy, 1ull << CH_SHIFT);
    memset(sm_cold, 0, sizeof sm_cold); memset(sm_lazy, 0, sizeof sm_lazy); memset(sm_hot, 0, sizeof sm_hot);
    _putenv("SSBU_RB_SHADOW_DROP=2"); sdrop_want = -1;

    /* a match's real size: 400 MB of blocks, 1241 chunks (here fewer, so the blocks are what takes longest) */
    arm();
    for (int i = 0; i < 25; i++) for (int k = 0; k < 16; k++) CHECK(undo_more(&ring[i].undo));
    CHECK(rb_shadow_drop());
    for (steps = 0; sdrop_run; steps++) rb_shadow_drop_step();
    CHECK(steps == 25 && undo_committed == 0 && (1241 + SDROP_STEP - 1) / SDROP_STEP <= 30);
    all_given_back();

    /* a thread writes the pages meanwhile (the state map's own fault handler) */
    long long wrote = 0, faults = 0;
    for (int round = 0; round < 20; round++) {
        arm();
        stop_writing = 0;
        HANDLE t = CreateThread(NULL, 0, writer, &wrote, 0, NULL);
        CHECK(t);
        Sleep(1);
        CHECK(rb_shadow_drop());
        while (sdrop_run) rb_shadow_drop_step();
        faults = sm_faults;
        stop_writing = 1;
        WaitForSingleObject(t, INFINITE); CloseHandle(t);
        CHECK(wrote > 0);
        all_given_back();
        for (u64 a = 0; a < N * CH_PAGES; a++) CHECK(((u8 *)area)[(a << 12) + 1] == last[a]);
    }
    CHECK(faults > 0);               /* (some of its writes did meet a cold page) */

    /* the same as shipped, and the next first save while it writes on */
    _putenv("SSBU_RB_SHADOW_DROP="); sdrop_want = -1;
    for (int round = 0; round < 20; round++) {
        arm();
        stop_writing = 0;
        HANDLE t = CreateThread(NULL, 0, writer, &wrote, 0, NULL);
        CHECK(t);
        Sleep(1);
        CHECK(rb_shadow_drop());
        for (int k = 0; sdrop_run && k < round; k++) rb_shadow_drop_step();
        u64 clock;
        sdrop_rest();
        CHECK(lazy_first(&clock) == 1);
        Sleep(2);
        stop_writing = 1;
        WaitForSingleObject(t, INFINITE); CloseHandle(t);
        CHECK(!sdrop_nocopy && wrote > 0);
        for (u64 a = 0; a < N * CH_PAGES; a++) {
            CHECK(((u8 *)area)[(a << 12) + 1] == last[a]);
            if (a / CH_PAGES == 10) continue;
            MEMORY_BASIC_INFORMATION m;
            CHECK(VirtualQuery((u8 *)area + (a << 12), &m, sizeof m) && (m.Protect == PAGE_READONLY) == sm_bit(sm_lazy, a) && sm_bit(sm_lazy, a) == sm_bit(sm_unc, a));   /* (closed: shared; open: its copy made) */
        }
        CHECK(VirtualProtect((void *)(uintptr_t)area, ALIAS_SIZE, PAGE_READWRITE, &(DWORD){0}));
        lazy_pages = 0;
        for (u32 i = 0; i < N; i++) copy_give(chunks[i].copy, 1ull << CH_SHIFT);
        memset(sm_cold, 0, sizeof sm_cold); memset(sm_lazy, 0, sizeof sm_lazy); memset(sm_hot, 0, sizeof sm_hot);
    }
    puts("ok");
    return 0;
}
'''


@unittest.skipUnless(HAVE, 'Windows with clang-cl only')
class TheCode(unittest.TestCase):
    def test_on_made_up_chunks(self):
        code = BEFORE + ''.join(body(STATE, h) for h in (
            'static void sm_protect(void *at, u64 len, DWORD prot) {', 'static void lazy_fill_locked(u64 a) {',
            'static u64 sm_open_locked(u64 i, u64 e) {', 'static LONG WINAPI sm_fault(EXCEPTION_POINTERS *e) {',
            'static int lazy_first(u64 *clock) {')) + blocks() + section() + AFTER
        with tempfile.TemporaryDirectory(prefix='shadow drop ') as tmp:
            src, exe = os.path.join(tmp, 'drop.c'), os.path.join(tmp, 'drop.exe')
            Path(src).write_text(code, encoding='utf-8')
            r = subprocess.run([cc.CLANG, '/nologo', *cc.LINK_FLAGS, src, '/Fe' + exe, '/Fo' + tmp + os.sep, '/link', *cc.LINK_OPTIONS],
                               capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            for how in ([], ['by time']):
                r = subprocess.run([exe, *how], capture_output=True, text=True, timeout=120)
                self.assertEqual((r.returncode, r.stdout.strip()), (0, 'ok'), r.stdout + r.stderr[-2000:])


class Where(unittest.TestCase):
    def test_at_the_match_end_only(self):
        point = body(CORE, 'static void safe_point(Cpu *c, uintptr_t sp) {')
        drop = point.index('if (net_mode == 2 && !hold) { int rb_shadow_drop(void); rb_shadow_drop(); }')
        self.assertLess(point.index('rb_state_map_fight(0);'), drop, 'the state map off first')
        self.assertLess(point.index('rb_release_held();'), drop, 'and the threads let go')
        self.assertLess(point.index('rb_ring_drop();'), drop, 'and the states')
        self.assertLess(drop, point.index('kernel_rb_defer_fight(0);'), 'before what the fight gave back is decommitted (it would be copied)')
        self.assertIn('} else { if (sd_holding) sd_hold_frame(c); rb_shadow_drop_step(); }', point, 'on at the safe points outside a fight')
        self.assertEqual(CORE.count(' rb_shadow_drop();'), 2, 'the match\'s end and a sudden death\'s hold that ends without a fight')
        for head in ('static void net_pre_fight(Cpu *c, u64 frame) {', 'static void net_pre_step(Cpu *c, u64 frame) {', 'static void net_pre_reset(void) {'):
            self.assertNotIn('rb_shadow_drop', body(CORE, head), 'never by the copies taken before a fight')

    def test_after_a_tie_with_no_sudden_death(self):
        end = body(CORE, 'static void sd_hold_end(const char *why) {')
        self.assertIn('if (rb_shadow_drop_on()) { sm_pre_reset(); rb_shadow_drop(); }', end, 'the state map a hold may have turned on goes first')

    def test_the_next_save_is_a_first_one(self):
        save = body(STATE, 'static int memory_save(int *lost) {')
        first = save.index('if (!shadow_ok) {')
        rest = save.index('sdrop_rest();')
        self.assertLess(first, rest)
        self.assertLess(rest, save.index('lazy_first(&lazy_clock)'))
        self.assertIn('getenv("SSBU_RB_SHADOW_DROP")', STATE, '=0: as before')


if __name__ == '__main__':
    unittest.main()
