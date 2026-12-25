"""runtime/hle_rb_state.c settle_all, the memory map changed in more places than are listed: pages the game gave back while they
were shared with the copy. The code itself, taken from the source and run on made-up chunks of real memory (no game files).

- still in memory (the kernel keeps them committed, SSBU_RB_DCDEFER): writable afterwards, no mark left, nothing lost, their
  bytes in the older state's undo record; in a fight and before one, at a save and at a load;
- really gone: counted as lost, as before;
- the pages beside them, in the game's map, stay shared and read-only."""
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

HARNESS = r'''
static long long lazy_lost;
static int undo_lost;
static struct { u64 whole_pages; } mstat;
static u64 kmap_sig;
enum { U_CONTENT, U_COMMIT, U_ABSENT };
/* the game's map: all but [gone0, gone1) */
static u64 gone0, gone1;
static u64 map_now(u64 (*g)[2], u32 *n) { g[0][0] = area; g[0][1] = gone0 - area; g[1][0] = gone1; g[1][1] = area + ALIAS_SIZE - gone1; *n = 2; return 1; }
#define kmap map_now
static int in_guest(u64 a, u64 (*g)[2], u32 n) { for (u32 i = 0; i < n; i++) if (a >= g[i][0] && a < g[i][0] + g[i][1]) return 1; return 0; }
static int is_present(const Chunk *c, u32 i) { return c && (c->present[i >> 6] >> (i & 63) & 1); }
static void ph_forget(const u8 *p) { (void)p; }
static void sm_hash_forget(u64 a) { (void)a; }
static void ld_ev_note(int w, const u8 *p) { (void)w; (void)p; }
static void sm_present(const u8 *p) { (void)p; }
static void sm_gone(const u8 *p) { (void)p; }
static void gpu_memory_unmapping(u64 a, u64 n) { (void)a; (void)n; }
static int kernel_rb_keep_page(void *p) { (void)p; return 1; }
static void settle_range(u8 *lo, u8 *hi, int to_shadow) { (void)lo; (void)hi; (void)to_shadow; }
static void shadow_ensure(Chunk *c, const u8 *p);
static int sm_ap_lazy(const u8 *p) { return sm_alias(p) && sm_bit(sm_unc, sm_ap(p)); }
static u8 *shadow_page(Chunk *c, const u8 *p);
static u32 pushed; static u8 pushed_byte[64]; static int pushed_how;
static void undo_push(Chunk *c, u32 k, u8 *p, int how) { (void)k; CHECK(pushed < 64); pushed_byte[pushed++] = shadow_page(c, p)[7]; pushed_how = how; }
'''

MAIN = r'''
static DWORD prot(u64 a) { MEMORY_BASIC_INFORMATION m; CHECK(VirtualQuery((u8 *)area + (a << 12), &m, sizeof m)); return m.State == MEM_COMMIT ? m.Protect : 0; }
static void arm(u64 from, u64 to) {      /* chunks 0..3 shared with the copy whole; [from, to) given back */
    DWORD old;
    memset(sm_hot, 0, sizeof sm_hot); lazy_pages = 0; lazy_lost = 0; undo_lost = 0; pushed = 0; nchunks = 4;
    CHECK(VirtualAlloc((void *)(uintptr_t)area, 4ull << CH_SHIFT, MEM_COMMIT, PAGE_READWRITE));
    CHECK(VirtualProtect((void *)(uintptr_t)area, 4ull << CH_SHIFT, PAGE_READWRITE, &old));
    for (u32 i = 0; i < 4; i++) {
        Chunk *c = chunk_map[i] = &chunks[i];
        chunk_ids[i] = i; c->base = (u8 *)area + ((u64)i << CH_SHIFT); c->kind = K_ALIAS;
        if (!c->copy) c->copy = VirtualAlloc(NULL, 1ull << CH_SHIFT, MEM_RESERVE, PAGE_READWRITE);
        VirtualFree(c->copy, 1ull << CH_SHIFT, MEM_DECOMMIT);
        for (u32 k = 0; k < CH_PAGES; k++) c->base[((u64)k << 12) + 7] = (u8)(i * 31 + k);
        memset(c->present, 0xff, sizeof c->present);
        for (u32 w = 0; w < 8; w++) sm_cold[i * 8 + w] = sm_lazy[i * 8 + w] = sm_unc[i * 8 + w] = ~0ull;
        lazy_pages += CH_PAGES;
    }
    CHECK(VirtualProtect((void *)(uintptr_t)area, 4ull << CH_SHIFT, PAGE_READONLY, &old));
    gone0 = area + (from << 12); gone1 = area + (to << 12);
}
static void beside(u64 from, u64 to) {
    CHECK(prot(from - 1) == PAGE_READONLY && sm_bit(sm_lazy, from - 1) && sm_bit(sm_cold, from - 1) && is_present(&chunks[(from - 1) >> 9], (from - 1) & 511));
    CHECK(prot(to) == PAGE_READONLY && sm_bit(sm_lazy, to) && sm_bit(sm_cold, to));
    CHECK(lazy_pages == 4 * CH_PAGES - (LONG64)(to - from));
}
int main(void) {
    area = (u64)(uintptr_t)VirtualAlloc(NULL, ALIAS_SIZE, MEM_RESERVE, PAGE_READWRITE);
    CHECK(area);
    for (int fight = 0; fight < 2; fight++) for (int load = 0; load < 2; load++) {
        u64 from = 500, to = 524;        /* (over the edge of two chunks) */
        sm_on = fight;
        arm(from, to);
        settle_all(!load);
        for (u64 a = from; a < to; a++) {
            u8 *p = (u8 *)area + (a << 12);
            CHECK(prot(a) == PAGE_READWRITE);
            CHECK(!sm_bit(sm_lazy, a) && !sm_bit(sm_cold, a));
            CHECK(p[7] == (u8)((a >> 9) * 31 + (a & 511)));
            CHECK(is_present(&chunks[a >> 9], (u32)(a & 511)) == load);
            if (!load) CHECK(pushed_byte[a - from] == p[7]);
            p[9] = 1;                    /* the stray write (nothing here would handle its fault) */
        }
        CHECK(lazy_lost == 0 && !undo_lost && (load || (pushed == to - from && pushed_how == U_COMMIT)));
        beside(from, to);
        /* really gone */
        arm(from, to);
        CHECK(VirtualFree((u8 *)area + (from << 12), (to - from) << 12, MEM_DECOMMIT));
        settle_all(1);
        CHECK(lazy_lost == (long long)(to - from) && undo_lost == 1);
        for (u64 a = from; a < to; a++) CHECK(!prot(a) && !sm_bit(sm_lazy, a) && !sm_bit(sm_cold, a));
        beside(from, to);
        /* the first half gone, the second kept */
        arm(from, to);
        CHECK(VirtualFree((u8 *)area + (from << 12), 10 << 12, MEM_DECOMMIT));
        settle_all(1);
        CHECK(lazy_lost == 10 && prot(from) == 0 && prot(from + 10) == PAGE_READWRITE && prot(to - 1) == PAGE_READWRITE);
        beside(from, to);
    }
    puts("ok");
    return 0;
}
'''


@unittest.skipUnless(HAVE, 'made-up chunks of real memory: Windows with the compiler')
class Kept(unittest.TestCase):
    def test_pages_given_back_but_kept(self):
        code = base.BEFORE + HARNESS + ''.join(body(STATE, h) for h in (
            'static void sm_protect(void *at, u64 len, DWORD prot) {', 'static void lazy_fill_locked(u64 a) {',
            'static void shadow_ensure(Chunk *c, const u8 *p) {', 'static u8 *shadow_page(Chunk *c, const u8 *p) {',
            'static u64 sm_open_locked(u64 i, u64 e) {', 'static void settle_page(u8 *p, int now, int to_shadow) {',
            'static void settle_kept(Chunk *c, u64 (*guest)[2], u32 ng) {', 'static void settle_all(int to_shadow) {')) + MAIN
        with tempfile.TemporaryDirectory(prefix='settle kept ') as tmp:
            src, exe = os.path.join(tmp, 'kept.c'), os.path.join(tmp, 'kept.exe')
            Path(src).write_text(code, encoding='utf-8')
            r = subprocess.run([cc.CLANG, '/nologo', *cc.LINK_FLAGS, src, '/Fe' + exe, '/Fo' + tmp + os.sep, '/link', *cc.LINK_OPTIONS],
                               capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            r = subprocess.run([exe], capture_output=True, text=True, timeout=60)
            self.assertEqual((r.returncode, r.stdout.strip()), (0, 'ok'), r.stdout + r.stderr[-2000:])


if __name__ == '__main__':
    unittest.main()
