/* The game's jump tables, kept from a plugin made for another version of the game (2026-12-23).
 *
 * A plugin patches the game with sky_memcpy at fixed addresses. One made for another version writes to what is something
 * else in this one: the stage mod Another Dimension's writes 8 bytes at main+0x44fda54, in 13.0.5 the first two entries
 * of the table by which the options go to their pages (main+0x23648e0), and opening Sound jumped into the middle of an
 * unrelated function ("guest trap at main+0x239ba4c: jump table miss"). Recompiled code can only go to the places the
 * table had when it was translated, so an entry changed to any other place can only stop the game: such a write is left
 * out. One that points an entry at another of the table's own places works and is let through.
 *
 * The tables are found as the compiler writes them: `adrp xT; add xT, xT, #lo; ldrsw xV, [xT, xI, lsl #2]; add xV, xV, xT;
 * br xV` (in any near order), a `cmp wI, #last` before it for their length. */
#pragma once
#include <stdlib.h>
#include <string.h>

typedef struct { u64 at; u32 n; } JumpTable;

/* the table a `br` at word i of code (its address `base`) goes by; 0: none */
static int jump_table_at(const u32 *w, u32 i, u64 base, JumpTable *t) {
    if ((w[i] & 0xFFFFFC1Fu) != 0xD61F0000u || i < 4) return 0;
    u32 lo = i > 16 ? i - 16 : 0, v = w[i] >> 5 & 31, load = 0, tab;
    for (u32 k = i; k-- > lo;)   /* ldrsw xV, [xT, xI, lsl #2] */
        if ((w[k] & 0xFFE0FC00u) == 0xB8A07800u && (w[k] & 31) == v) { load = k; break; }
    if (!load) return 0;
    tab = w[load] >> 5 & 31;
    int sum = 0;
    for (u32 k = load + 1; k < i; k++)   /* add xV, xV, xT (either way round) */
        if ((w[k] & 0xFFE0FC1Fu) == (0x8B000000u | v)) { u32 n = w[k] >> 5 & 31, m = w[k] >> 16 & 31; sum = (n == v && m == tab) || (n == tab && m == v); }
    if (!sum) return 0;
    u64 page = 0, off = 0; int have = 0;
    for (u32 k = load; k-- > lo;) {
        if (!(have & 1) && (w[k] & 0xFFC003FFu) == (0x91000000u | tab << 5 | tab)) { off = w[k] >> 10 & 0xFFF; have |= 1; }
        else if ((w[k] & 0x9F00001Fu) == (0x90000000u | tab)) {
            i64 imm = (i64)((u64)((w[k] >> 5 & 0x7FFFF) << 2 | (w[k] >> 29 & 3)) << 43) >> 43;
            page = ((base + 4ull * k) & ~0xFFFull) + (u64)(imm * 4096); have |= 2;
            break;
        }
    }
    if (!(have & 2)) return 0;
    for (u32 k = load; k-- > lo;)
        if ((w[k] & 0xFFC0001Fu) == 0x7100001Fu) {   /* cmp wI, #last */
            t->at = page + off; t->n = (w[k] >> 10 & 0xFFF) + 1;
            return t->n <= 1024;
        }
    return 0;
}

static int jump_table_by_place(const void *a, const void *b) {
    const JumpTable *x = a, *y = b;
    return x->at < y->at ? -1 : x->at > y->at;
}
/* every table of `words` words of code, in the order of their places (free() them) */
static JumpTable *jump_tables_find(const u32 *w, u32 words, u64 base, u32 *count) {
    u32 n = 0, room = 4096;
    JumpTable *all = malloc(room * sizeof *all), t;
    for (u32 i = 0; all && i < words; i++) {
        if ((w[i] & 0xFFFFFC1Fu) != 0xD61F0000u || !jump_table_at(w, i, base, &t)) continue;
        if (n == room) { JumpTable *more = realloc(all, (room *= 2) * sizeof *all); if (!more) break; all = more; }
        all[n++] = t;
    }
    if (all) qsort(all, n, sizeof *all, jump_table_by_place);
    *count = all ? n : 0;
    return all;
}
/* the table an address is in, or NULL */
static const JumpTable *jump_table_of(const JumpTable *t, u32 n, u64 at) {
    u32 lo = 0, hi = n;
    while (lo < hi) { u32 m = (lo + hi) / 2; if (t[m].at <= at) lo = m + 1; else hi = m; }
    for (u32 k = lo; k-- > 0 && lo - k < 4;) if (at >= t[k].at && at < t[k].at + 4ull * t[k].n) return &t[k];
    return NULL;
}
/* the entry `now` may stand in the table whose entries are `have` */
static int jump_table_takes(const i32 *have, u32 n, i32 now) {
    for (u32 i = 0; i < n; i++) if (have[i] == now) return 1;
    return 0;
}
