"""runtime/hle_rb_state.c, the undo records' blocks (SSBU_RB_UNDO_POOL): the code itself, taken from the source and run on real
memory with a ring of 21 states whose records' sizes are those of a long match (no game files).

- no two records ever hold the same block, and what a record was given stays in it until its state goes;
- what is committed is what the states kept needed together at most, and does not grow with the match's length (before, it did);
- a frame that needed far more gives its memory back after two windows; a system without memory left refuses the entry, and the
  blocks already there go on serving;
- the graphics thread takes blocks beside the game's;
- an entry of some 256-byte blocks of a page keeps its bytes too, beside whole ones, and lies in one block of the pool."""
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


def part(head, end):
    a = STATE.index(head)
    return STATE[a:STATE.index(end, a)]


def line(head):
    a = STATE.index(head)
    return STATE[a:STATE.index('\n', a) + 1]


BEFORE = (r'''#include <windows.h>
#include <intrin.h>
#include <emmintrin.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
typedef unsigned char u8; typedef unsigned short u16; typedef unsigned int u32; typedef unsigned long long u64;
#define CHECK(x) do { if (!(x)) { printf("failed: %s (line %d)\n", #x, __LINE__); fflush(stdout); exit(1); } } while (0)
static int no_memory, commits;
static void *commit(void *p, size_t n, DWORD how, DWORD prot) { if (how == MEM_COMMIT) { commits++; if (no_memory) return NULL; } return VirtualAlloc(p, n, how, prot); }
#define VirtualAlloc commit
#define CH_PAGES 512
@OWN@#define RING 21
static struct { Undo undo; } ring[RING];
static int ring_size = RING;
''').replace('@OWN@', ''.join(line(h) for h in ('typedef struct Chunk {', 'typedef struct Undo {', '#define UNDO_ALL ', '#define NO_SLOT ')))   # (the source's own)

AFTER = r'''
static u64 rs = 88172645463325252ull;
static u32 rnd(u32 n) { rs ^= rs << 13; rs ^= rs >> 7; rs ^= rs << 17; return (u32)(rs % n); }
static u64 mark(int slot, u32 i, u64 save) { return save << 32 ^ (u64)slot << 24 ^ i; }
static u64 made[RING];
static int parts;   /* (some records: entries of some of a page's 16 blocks, as a save writes them; else whole pages) */
static u32 part_of(u64 save, u32 i) { u32 r = (u32)(save * 2654435761u ^ i * 40503u); r ^= r >> 13; return !parts || r % 3 == 0 ? UNDO_ALL : (r >> 8 & 0xFFFF) | 1u << (r & 15); }
static u8 *word(const Undo *u, u32 i, int k) {   /* entry i's word at a place of its own (0), its first (1), its last (2) */
    u32 n = __popcnt(u->part[i]) * 32;
    u8 *p = undo_page(u, i);
    CHECK((u64)(p - undo_mem) / (UNDO_STEP << 12) == (u64)(p + 8 * n - 1 - undo_mem) / (UNDO_STEP << 12));
    return p + 8 * (k == 0 ? i % n : k == 1 ? 0 : n - 1);
}
static void whole(void) {   /* every record's pages as they were written, every block in one place */
    static u8 seen[UNDO_BLOCKS];
    memset(seen, 0, sizeof seen);
    u32 out = 0;
    for (int s = 0; s < RING; s++) {
        Undo *u = &ring[s].undo;
        for (u32 b = 0; b < u->cap / UNDO_STEP; b++) { CHECK(!seen[u->blk[b]]); seen[u->blk[b]] = 1; out++; }
        for (u32 i = 0; i < u->n; i++) for (int k = 0; k < 3; k++) CHECK(*(u64 *)word(u, i, k) == mark(s, i, made[s]));
    }
    for (u32 i = 0; i < undo_nfree; i++) { CHECK(!seen[undo_free[i]]); seen[undo_free[i]] = 1; }
    for (u32 i = 0; i < undo_nbare; i++) { CHECK(!seen[undo_bare[i]]); seen[undo_bare[i]] = 1; }
    for (u32 i = 0; i < undo_top; i++) CHECK(seen[i]);
    CHECK(out == undo_out && undo_committed == (long long)(undo_out + undo_nfree) * UNDO_STEP);
}
static u64 saves;
static int save_one(u32 pages) {   /* the ring's oldest record goes, and the newest is written */
    int s = (int)(++saves % RING);
    Undo *u = &ring[s].undo;
    undo_empty(u);
    made[s] = saves;
    for (u32 i = 0; i < pages; i++) {
        if (undo_new(u, NULL, 0, part_of(saves, i)) == NO_SLOT) return 0;
        for (int k = 0; k < 3; k++) *(u64 *)word(u, i, k) = mark(s, i, saves);
    }
    undo_window(undo_used(u));
    return 1;
}
/* (Linux, 27/12, 20 minutes: some 1,900 pages, at times 4,000 to 6,500) */
static u32 a_match(void) { u32 r = rnd(1000); return r < 960 ? 1500 + rnd(800) : r < 998 ? 3000 + rnd(1300) : 5000 + rnd(1600); }
static DWORD WINAPI other(void *arg) {
    static Undo mine;
    (void)arg;
    for (int k = 0; k < 20000; k++) {
        for (u32 i = 0; i < 3 * UNDO_STEP; i++) CHECK(undo_new(&mine, NULL, 0, UNDO_ALL) == i);
        CHECK(mine.cap == 3 * UNDO_STEP);
        *(volatile u64 *)undo_page(&mine, 300) = (u64)k;
        CHECK(*(volatile u64 *)undo_page(&mine, 300) == (u64)k);
        mine.n = mine.fill = 0;
        undo_back(&mine, 0);
    }
    return 0;
}
int main(int argc, char **argv) {
    (void)argv;
    int pool = argc < 2;
    if (!pool) _putenv("SSBU_RB_UNDO_POOL=0");
    CHECK(undo_pool() == pool);
    long long at_first = 0, most_used = 0;
    int late = 0;
    for (int k = 0; k < 40000; k++) {
        int c = commits;
        CHECK(save_one(a_match()));
        if (undo_out > most_used) most_used = undo_out;
        if (k == 2000) at_first = undo_committed;
        if (k > 20000) late += commits - c;
        if (k % 500 == 0) whole();
    }
    whole();
    printf("committed after 2,000 saves %lld MB, after 40,000 %lld MB; new blocks in the last 20,000: %d\n", at_first >> 8, undo_committed >> 8, late);
    if (!pool) return 0;
    CHECK(undo_committed == most_used * UNDO_STEP && undo_trims == 0);
    /* a burst, then as before: given back */
    for (int k = 0; k < 5; k++) CHECK(save_one(60000));
    long long high = undo_committed;
    CHECK(high > 1000 * 256);
    for (int k = 0; k < 3 * UNDO_WINDOW; k++) CHECK(save_one(1900));
    CHECK(undo_trims >= 1 && undo_committed <= 2 * (long long)RING * 2048 && undo_committed >= undo_out * (long long)UNDO_STEP);
    whole();
    /* no memory left: refused, nothing lost, and the blocks there serve on */
    no_memory = 1;
    CHECK(!save_one(200000));
    whole();
    CHECK(save_one(1900));
    no_memory = 0;
    CHECK(save_one(60000));
    whole();
    /* two threads */
    parts = 1;
    HANDLE t = CreateThread(NULL, 0, other, NULL, 0, NULL);
    CHECK(t);
    for (int k = 0; k < 4000; k++) CHECK(save_one(a_match()));
    WaitForSingleObject(t, INFINITE);
    whole();
    puts("ok");
    return 0;
}
'''


@unittest.skipUnless(HAVE, 'Windows with clang-cl only')
class Blocks(unittest.TestCase):
    def test_a_long_match(self):
        code = BEFORE + part('#define UNDO_SPAN', '/* An entry for the page in undo_to') + part('#define UNDO_WINDOW', '/* (hle_rb_core.c: a line now and then)') + AFTER
        with tempfile.TemporaryDirectory(prefix='undo pool ') as tmp:
            src, exe = os.path.join(tmp, 'pool.c'), os.path.join(tmp, 'pool.exe')
            Path(src).write_text(code, encoding='utf-8')
            r = subprocess.run([cc.CLANG, '/nologo', '/O2', *cc.LINK_FLAGS, src, '/Fe' + exe, '/Fo' + tmp + os.sep, '/link', *cc.LINK_OPTIONS], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, (r.stdout + r.stderr)[-3000:])
            r = subprocess.run([exe], capture_output=True, text=True, timeout=120)
            self.assertEqual((r.returncode, r.stdout.split('\n')[-2]), (0, 'ok'), r.stdout + r.stderr[-2000:])
            old = subprocess.run([exe, 'as before'], capture_output=True, text=True, timeout=120)
            self.assertEqual(old.returncode, 0, old.stdout)
        print('\n  pool: ' + r.stdout.split('\n')[0] + '\n  as before: ' + old.stdout.split('\n')[0], file=sys.stderr)


if __name__ == '__main__':
    unittest.main()
