/* The marked pages found by the copy threads (part of hle_rb_state.c, before the sync; store marks only).
 *
 * Before, the thread that saves or loads went alone through every page the fight has written (some 17,000) to find those with marks (3,300),
 * and a save went through them all again for those that had changed (1,650): half of a save and a third of a load, the copy threads
 * waiting for jobs meanwhile. Now those pages are shared out by 64, a unit: the thread that takes one takes its marks, compares its
 * marked blocks and copies those that changed (a save: their old bytes into the record first).
 *
 * What a unit owns: a unit is one word of Chunk.present, pushed and put, and 64 places of noted and got, so no two threads write
 * the same one. The record's lists are shared (wk_lock; the bytes are copied outside it).
 *
 * A mark on a page's last block speaks for the first RT_MARK_REACH bytes of the next page too. Within a unit the pages are taken in rising
 * order and that is passed on (mk_take_at). When the next page is another unit's, whose thread may have looked already or be looking now, it is
 * noted (wk_spill), and those bytes are compared when every unit is done. A mark is taken, by an exchange, before the bytes are read,
 * as before: a write by a thread that is not held and that the read did not see has its mark still to come, for the next save.
 *
 * SSBU_RB_LOAD_PUTS: a load of an older state puts the records' blocks back in the same way: this thread only shares the entries out
 * to the units, the oldest record's first; the unit's thread puts them back and then looks at its pages, which must know them (Chunk.got).
 * Records of pages outside the alias area stay with this thread.
 *
 * SSBU_RB_WALK_EARLY: the units are shown to the copy threads while the list is still being made (a load's records' first, whole: a unit
 * must have all of its entries when it is taken). SSBU_RB_WALK_EARLY=0: all at once at the end.
 *
 * SSBU_RB_WATCH_SHARED: the chunks outside the alias area whose written pages the system is asked for (some 70, 0.3 ms) are units of a load
 * too, when the GPU's queue is done (0: this thread asks alone, as before, and always in a save).
 *
 * SSBU_RB_LOAD_HOST (hle_rb_state.c host_load): one more unit, the first, is what a load puts back besides guest memory and the threads'
 * stacks: the kernel's state, the host's fibers and so on, none of which reads or writes guest memory.
 *
 * SSBU_RB_MARK_WALK=0: as before (the records too). SSBU_RB_LOAD_PUTS=0: only the records as before. */
#pragma once
#define WK_NONE 0xFFFFFFFFu
typedef struct WkUnit { Chunk *c; u32 w, first, last; } WkUnit;   /* word w of chunk c; its records' entries, first to last */
typedef struct WkPut { const Undo *u; u32 i, next; } WkPut;
typedef struct WkLook { u32 a, look; } WkLook;
static WkUnit *wk; static u32 wk_n, wk_cap;
static WkPut *wk_puts; static u32 wk_nputs, wk_puts_cap;
static u32 *wk_at;                             /* by word of alias pages: its unit's number + 1 */
static u32 *wk_spill; static volatile LONG wk_nspill;   /* (a unit has one at most) */
static WkLook *wk_gpu; static volatile LONG wk_ngpu;    /* (a load) the GPU's pages to look at after its queue */
static SRWLOCK wk_lock = SRWLOCK_INIT;
static volatile LONG64 wk_sum[7];              /* this sync's: see WkSum */
static int wk_save;                            /* this walk is a save's */
static long long ld_gpu_done;                  /* (loads that found the GPU's queue empty: memory_load) */
static long long wk_walks[2], wk_units, wk_spills, wk_spill_diff, wk_put_n;   /* (for the log) */

static int wk_on(void) {
    static int v = -1;
    if (v < 0) {
        const char *e = getenv("SSBU_RB_MARK_WALK");
        v = !(e && *e == '0') && (wk_at = VirtualAlloc(NULL, SM_PAGES / 64 * sizeof *wk_at, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE)) != NULL;
    }
    return v;
}
static int wk_puts_on(void) {
    static int v = -1;
    if (v < 0) {
        const char *e = getenv("SSBU_RB_LOAD_PUTS"); v = !(e && *e == '0');
        fprintf(stderr, "[rb] the marked pages are found by the copy threads (SSBU_RB_MARK_WALK); a load's records %s\n", v ? "put back by them too (SSBU_RB_LOAD_PUTS)" : "listed by one thread");
    }
    return v;
}
static int wk_early(void) {
    static int v = -1;
    if (v < 0) { const char *e = getenv("SSBU_RB_WALK_EARLY"); v = !(e && *e == '0'); }
    return v;
}
/* Room for `more` units (the lists may move: only while no unit is shown). */
static void wk_room(u32 more) {
    if (wk_n + more > wk_cap) {
        while (wk_cap < wk_n + more) wk_cap = wk_cap ? wk_cap * 2 : 2048;
        wk = realloc(wk, sizeof *wk * wk_cap); wk_spill = realloc(wk_spill, sizeof *wk_spill * wk_cap); wk_gpu = realloc(wk_gpu, sizeof *wk_gpu * wk_cap * 65);
        if (!wk || !wk_spill || !wk_gpu) rt_fatal("rollback: out of memory (the marked pages' list)");
    }
}
static int wk_shared;   /* (this load's) the watched chunks are units: word WK_NONE */
static int wk_watch_shared(void) {
    static int v = -1;
    if (v < 0) { const char *e = getenv("SSBU_RB_WATCH_SHARED"); v = !(e && *e == '0'); }
    return v;
}
static u32 wk_add(Chunk *c, u32 w) {
    wk_room(1);
    wk[wk_n] = (WkUnit){c, w, WK_NONE, WK_NONE};
    wk_at[(sm_ap(c->base) >> 6) + w] = ++wk_n;
    return wk_n - 1;
}
/* The records of states 1..age shared out, the oldest first: a unit's thread, going through its own in this order, leaves each block to the oldest. */
static void wk_puts_list(int age) {
    u64 all = undo_entries(age);
    if (all > wk_puts_cap) { wk_puts_cap = (u32)all + 4096; free(wk_puts); wk_puts = malloc(sizeof *wk_puts * wk_puts_cap); if (!wk_puts) rt_fatal("rollback: out of memory (a load's records)"); }
    for (int a = age; a >= 1; a--) {
        const Undo *u = undo_at(a);
        for (u32 i = 0; i < u->n; i++) {
            u8 *p = u->cur[i];
            if (!sm_alias(p)) { once_seen += undo_put_one(u, i, 2); continue; }
            u64 x = sm_ap(p);
            u32 q = wk_at[x >> 6];
            if (!q) { Chunk *c = chunk_of(p, 1); if (!c) continue; q = wk_add(c, (u32)(x >> 6) & (CH_PAGES / 64 - 1)) + 1; }
            WkUnit *t = &wk[q - 1];
            if (t->first == WK_NONE) { put_on_add(t->c); t->first = wk_nputs; } else wk_puts[t->last].next = wk_nputs;
            t->last = wk_nputs;
            wk_puts[wk_nputs++] = (WkPut){u, i, WK_NONE};
        }
    }
    if (nujobs + wk_nputs > ujobs_cap) { ujobs = realloc(ujobs, sizeof *ujobs * (ujobs_cap = nujobs + wk_nputs + 4096)); if (!ujobs) rt_fatal("rollback: out of memory (a load's pages)"); }
}
/* The units of this save or load listed and shown to the copy threads (at work already with SSBU_RB_COPY_EARLY). */
static void wk_begin(int to_shadow) {
    wk_n = wk_nputs = 0; wk_nspill = wk_ngpu = 0; wk_save = to_shadow;
    memset((void *)wk_sum, 0, sizeof wk_sum);
    if (wk_puts_on() && !to_shadow && ld_marks) { once_seen = 0; wk_puts_list(ld_marks); }
    wk_room(nchunks * (CH_PAGES / 64 + 1) + 1);   /* (from here on the lists stay where they are: units may be taken) */
    u32 shown = 0;
    if (!to_shadow && ld_host == 1) { ld_host = 2; wk[wk_n++] = (WkUnit){NULL, 0, WK_NONE, WK_NONE}; }
    wk_shared = !to_shadow && !ld_defer && sm_on && wk_watch_shared();
    for (u32 i = 0; wk_shared && i < nchunks; i++) { Chunk *c = chunk_map[chunk_ids[i]]; if (c->kind == K_WATCHED) wk[wk_n++] = (WkUnit){c, WK_NONE, WK_NONE, WK_NONE}; }
    if (wk_early()) { shown = wk_n; __atomic_store_n(&wk_pub, (LONG)wk_n, __ATOMIC_RELEASE); }
    for (u32 i = 0; i < nchunks; i++) {
        Chunk *c = chunk_map[chunk_ids[i]];
        if (c->kind != K_ALIAS) continue;
        u64 b = sm_ap(c->base) >> 6;
        for (u32 w = 0; w < CH_PAGES / 64; w++) {
            if (wk_at[b + w]) continue;   /* (listed for its records; looked at first, as its thread may be changing the rest) */
            if (cmp_word(b + w) & c->present[w]) wk_add(c, w);
        }
        if (wk_n - shown >= 32 && wk_early()) { shown = wk_n; __atomic_store_n(&wk_pub, (LONG)wk_n, __ATOMIC_RELEASE); }
    }
    __atomic_store_n(&wk_pub, (LONG)wk_n, __ATOMIC_RELEASE);
}
/* An entry of an older state's record, to memory and to the shadow (as undo_put_one lists it). */
static void wk_put(Chunk *c, const WkPut *e, WkSum *s) {
    const Undo *u = e->u;
    u8 *p = u->cur[e->i];
    u32 k = (u32)((p - c->base) >> 12), part = u->part[e->i], got = put_got(c, k), m = part & ~got;
    if (!m) return;
    c->put[k >> 6] |= 1ull << (k & 63); c->got[k] = (u16)(got | m);
    u64 ap = sm_ap(p);
    if (sm_near && sm_is_cold(p)) {
        AcquireSRWLockExclusive(&sm_lock);
        undo_opened += sm_open_locked(ap, ap + 1);
        ReleaseSRWLockExclusive(&sm_lock);
    }
    u8 *data = undo_page(u, e->i), *sh = shadow_page(c, p);
    ph_forget(p);
    set_present(c, k, 1);
    s->puts++;
    int put = m != UNDO_ALL || !((sm_lazy && sm_bit(sm_lazy, ap)) || (sm_unc && sm_bit(sm_unc, ap)));
    if (ld_defer && sm_gpu && sm_bit(sm_gpu, ap)) {   /* (after the GPU's queue) */
        CopyJob q = {p, data, sh, data, NO_SLOT};
        q.put = (u8)put;
        if (m != UNDO_ALL) { q.part = (u16)part; q.mk = m; }
        ujobs[InterlockedIncrement((volatile LONG *)&nujobs) - 1] = q;
    } else if (m != UNDO_ALL) blocks_put(p, sh, data, part, m);
    else if (put) { page_put(p, data); page_put(sh, data); }
    else { page_copy(p, data); page_copy(sh, data); }
}
/* (a load) A watched chunk's written pages back from the shadow, but for what the records write. */
static void wk_watched(Chunk *c, WkSum *s) {
    void *pages[CH_PAGES];
    u32 n = watched_pages(c, 0, pages);
    for (u32 i = 0; i < n; i++) {
        u8 *cur = pages[i];
        u32 k = (u32)((cur - c->base) >> 12), got = ld_marks ? put_got(c, k) : 0;
        if (is_skip_page(cur) || !is_present(c, k) || got == UNDO_ALL) continue;
        if (got) mk_copy(cur, c->copy + ((u64)k << 12), ~got & UNDO_ALL); else page_copy(cur, c->copy + ((u64)k << 12));
        s->pages++;
    }
}
static void wk_unit(const WkUnit *q, WkSum *s) {
    Chunk *c = q->c;
    if (!c) { host_load(ld_host_of); return; }
    if (q->w == WK_NONE) { wk_watched(c, s); return; }
    u32 w = q->w, last = 0, nch = 0;
    u64 b = sm_ap(c->base), was = ~0ull;
    struct { u32 k, d, part; u8 *to; } ch[64];
    for (u32 j = q->first; j != WK_NONE; j = wk_puts[j].next) wk_put(c, &wk_puts[j], s);
    for (u64 bits = cmp_word((b >> 6) + w) & c->present[w]; bits; bits &= bits - 1) {
        u32 k = w * 64 + (u32)__builtin_ctzll(bits);
        u64 a = b + k;
        u32 look = mk_take_at(a, was == a - 1 ? last : mk_before(a), &last), got = !wk_save && ld_marks ? put_got(c, k) : 0;
        was = a;
        look &= ~(got | got << 16);
        if (!wk_save && ((uskip_now && sm_bit(sm_uskip, a)) || got == UNDO_ALL)) { s->skip++; continue; }
        s->open++;
        if (!look) { sm_same[a] = 1; continue; }
        s->pages++; s->blocks += __popcnt(look);
        if (!wk_save && ld_defer && sm_gpu && sm_bit(sm_gpu, a)) { wk_gpu[InterlockedIncrement(&wk_ngpu) - 1] = (WkLook){(u32)a, look}; continue; }
        u8 *cur = c->base + ((u64)k << 12), *sh = shadow_page(c, cur);
        u32 d = mk_compare(sh, cur, look);
        sm_same[a] = !d;
        if (!d) continue;
        s->diff += __popcnt(d);
        if (wk_save) { ch[nch].k = k; ch[nch++].d = d; } else mk_copy(cur, sh, d);
    }
    if (last && was == b + w * 64 + 63) wk_spill[InterlockedIncrement(&wk_nspill) - 1] = (u32)was + 1;
    if (!nch) return;
    s->copied += nch;
    AcquireSRWLockExclusive(&wk_lock);
    for (u32 i = 0; i < nch; i++) {
        u32 slot = undo_reserve_part(c, ch[i].k, c->base + ((u64)ch[i].k << 12), ch[i].d);
        ch[i].to = slot == NO_SLOT ? NULL : undo_page(undo_to, slot);   /* (its bytes never move, the record's lists may) */
        ch[i].part = slot == NO_SLOT ? 0 : undo_to->part[slot];
    }
    ReleaseSRWLockExclusive(&wk_lock);
    for (u32 i = 0; i < nch; i++) {
        u8 *cur = c->base + ((u64)ch[i].k << 12), *sh = c->copy + ((u64)ch[i].k << 12);
        if (ch[i].to) blocks_pack(ch[i].to, sh, ch[i].part, undo_nt > 0);
        mk_copy(sh, cur, ch[i].d);
    }
    if (undo_nt > 0) _mm_sfence();
}
/* (jobs_work) A unit, if one is left. */
static int wk_one(WkSum *s) {
    LONG lim = __atomic_load_n(&wk_pub, __ATOMIC_ACQUIRE), i = __atomic_load_n(&wk_next, __ATOMIC_RELAXED);
    for (LONG was;; i = was) {   /* (never past what is shown: more may come) */
        if (i >= lim) return 0;
        if ((was = InterlockedCompareExchange(&wk_next, i + 1, i)) == i) break;
    }
    wk_unit(&wk[i], s);
    return 1;
}
static void wk_leave(const WkSum *s) {
    const long long *v = (const long long *)s;
    for (int i = 0; i < 7; i++) if (v[i]) InterlockedAdd64(&wk_sum[i], v[i]);
}
/* Every unit is done (jobs_run): the first bytes of the pages after a unit, the GPU's pages listed, the counts. The pages copied. */
static u64 wk_end(void) {
    int to_shadow = wk_save;
    for (LONG i = 0; i < wk_nspill; i++) {
        u64 a = wk_spill[i];
        if (a >= SM_PAGES || !(cmp_word(a >> 6) >> (a & 63) & 1)) continue;   /* (nothing has written it in this fight) */
        Chunk *c = chunk_of(G2V(ALIAS_BASE + (a << 12)), 0);
        u32 k = (u32)a & (CH_PAGES - 1), look = 1u << 16;
        if (!is_present(c, k)) continue;
        wk_spills++;
        if (mk_check) mk_had[a] = mk_gen;
        u8 *cur = c->base + ((u64)k << 12);
        if (!to_shadow) {
            if ((ld_marks && put_got(c, k) & 1) || (uskip_now && sm_bit(sm_uskip, a))) continue;
            if (ld_defer && sm_gpu && sm_bit(sm_gpu, a)) {   /* (listed by its unit already: once, with these bytes too) */
                LONG j = 0;
                while (j < wk_ngpu && wk_gpu[j].a != a) j++;
                if (j == wk_ngpu) wk_gpu[wk_ngpu++] = (WkLook){(u32)a, look};
                else if (!(wk_gpu[j].look & 1)) wk_gpu[j].look |= look;
                continue;
            }
        }
        u8 *sh = shadow_page(c, cur);
        if (!mk_compare(sh, cur, look)) continue;
        wk_spill_diff++; wk_sum[WK_COPIED]++; wk_sum[WK_DIFF]++; sm_same[a] = 0;
        if (to_shadow) {
            u32 slot = undo_reserve_part(c, k, cur, 1);
            if (slot != NO_SLOT) blocks_pack(undo_page(undo_to, slot), sh, undo_to->part[slot], 0);
            mk_copy(sh, cur, 1);
        } else mk_copy(cur, sh, 1);
    }
    for (LONG i = 0; i < wk_ngpu; i++) {
        u64 a = wk_gpu[i].a;
        u8 *cur = G2V(ALIAS_BASE + (a << 12));
        djob_add(cur, shadow_page(chunk_of(cur, 0), cur), &sm_same[a]); djobs[ndjobs - 1].mk = wk_gpu[i].look;
    }
    for (u32 i = 0; i < wk_n; i++) if (wk[i].c && wk[i].w != WK_NONE) wk_at[(sm_ap(wk[i].c->base) >> 6) + wk[i].w] = 0;
    wk_pub = 0; wk_next = 0;
    wk_walks[!to_shadow]++; wk_units += wk_n;
    mstat.steady += (u64)wk_sum[WK_OPEN]; uskip_pages += wk_sum[WK_SKIP];
    if (!to_shadow) { if (ld_marks && wk_puts_on()) { once_seen += (u64)wk_sum[WK_PUTS]; wk_put_n += wk_sum[WK_PUTS]; } return (u64)wk_sum[WK_PAGES]; }
    mk_pages += wk_sum[WK_PAGES]; mk_blocks += wk_sum[WK_BLOCKS]; mk_changed += wk_sum[WK_DIFF];
    return (u64)wk_sum[WK_COPIED];
}
static void wk_say(void) {
    if (!(wk_walks[0] + wk_walks[1])) return;
    fprintf(stderr, "[rb] walks by the copy threads: %lld saves, %lld loads, %.0f units each; pages after a unit's last mark %lld, changed there %lld; records' entries put back by them %lld; loads that found the GPU's queue empty %lld\n",
            wk_walks[0], wk_walks[1], (double)wk_units / (double)(wk_walks[0] + wk_walks[1]), wk_spills, wk_spill_diff, wk_put_n, ld_gpu_done);
}
