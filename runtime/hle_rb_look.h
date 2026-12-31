/* The look ahead with store marks (part of hle_rb_state.c, after the save): most of what a save does, done before it.
 *
 * Of the blocks marked in a frame about a quarter have changed; the rest was written with what was there. A save (or a load) compares
 * them all while the game's threads stand still, and copies each changed page's old bytes into the undo record. Both can be done
 * while the game waits for the display: LK threads of our own go through the marked pages, take back the marks of the blocks that are
 * the shadow's, and put the shadow's copy of the blocks that are not into the record that the next save will fill. Nothing is
 * written to the shadow, so for a load the newest state stays what it is (it uses no record of the newest state, and empties it).
 *
 * The idea of a look during that wait is AlephZeroChill's, from osu-dragoon (runtime/hle_rb_marked.h, GPL-3.0: rb_early_pass, mk_lead). There the marks
 * are set before the writes, and the look waits until every guest thread has called something native; here:
 *
 * When a mark may go. It is taken (an exchange) before the memory it speaks of is read, and set again if a block differs. Compiled
 * code, the GPU's thread and the sound's set it after their writes: a write that the read did not see has its mark still to come. The
 * runtime's own functions say it before they write (rt_writing): those blocks are noted in rt_held as well, and keep their mark until
 * the next save, when no such function is under way.
 *
 * What stops it: a save, a load, a state given up, and memory about to go away (rb_mem_note), each of which waits until the threads
 * are out (a page at most). With a memory change since the last save there is no look, and what one had put into the record goes.
 * SSBU_RB_LOOK=0: off. SSBU_RB_LOOK_THREADS=<n>: 1 to 4 (default 2, with 4 processors or fewer 1). */
#pragma once
#define LK_OPEN 0x10000
#define LK_MAX 4
static int lk_threads = -1;
static HANDLE lk_go[LK_MAX];
static volatile LONG lk_gate;                  /* LK_OPEN while a look may be joined, and how many threads are in it */
static volatile LONG lk_next;                  /* the next chunk */
static SRWLOCK lk_lock = SRWLOCK_INIT;         /* (an entry in the record) */
static Undo *lk_undo;                          /* the newest state's record, that the looks since its save fill */
static u32 lk_epoch;                           /* (Chunk.pre: its undo marks are this record's) */
static u8 lk_had;                              /* (the check) mk_gen of the save to come */
static volatile LONG64 lk_n[4];                /* blocks looked at, marks gone, pages in the records, ns of the threads */
static long long lk_looks, lk_not, lk_kept, lk_gone;   /* (looks; left out for a memory change; records kept by a save; thrown away for a change) */

/* No thread is in a look after this, and none goes in before the next lk_start. (Any thread.) */
void rb_look_end(void) {
    if (!__atomic_load_n(&lk_gate, __ATOMIC_ACQUIRE)) return;
    InterlockedAnd(&lk_gate, ~LK_OPEN);
    for (u32 n = 1; __atomic_load_n(&lk_gate, __ATOMIC_ACQUIRE); n++) { YieldProcessor(); if (n % 2048 == 0) SwitchToThread(); }
}
static int lk_differ(const u8 *p, const u8 *q, u32 n) {
    __m128i x = _mm_setzero_si128();
    for (u32 i = 0; i < n; i += 32) {
        x = _mm_or_si128(x, _mm_xor_si128(_mm_loadu_si128((const __m128i *)(p + i)), _mm_loadu_si128((const __m128i *)(q + i))));
        x = _mm_or_si128(x, _mm_xor_si128(_mm_loadu_si128((const __m128i *)(p + i + 16)), _mm_loadu_si128((const __m128i *)(q + i + 16))));
    }
    return _mm_movemask_epi8(_mm_cmpeq_epi8(x, _mm_setzero_si128())) != 0xFFFF;
}
static int lk_shared(u64 a) { return (sm_lazy && sm_bit(sm_lazy, a)) || (sm_unc && sm_bit(sm_unc, a)); }
/* The first bytes of page k, for which the page before's last mark speaks too: 1 if they may differ. */
static int lk_head(Chunk *c, u32 k, u64 a) {
    if (k == CH_PAGES || !is_present(c, k) || (skip_word(a >> 6) >> (a & 63) & 1)) return 1;   /* (not looked at: the mark stays) */
    if (!(cmp_word(a >> 6) >> (a & 63) & 1)) return 0;   /* (nothing has written it in this fight) */
    if (lk_shared(a)) return 1;
    return lk_differ(c->base + ((u64)k << 12), c->copy + ((u64)k << 12), RT_MARK_REACH);
}
static void lk_page(Chunk *c, u32 k, u64 a, LONG64 n[3]) {
    u8 *mark = RT_MARK_OF(ALIAS_BASE + (a << 12));
    const u8 *cur = c->base + ((u64)k << 12), *sh = c->copy + ((u64)k << 12);
    int differs = 0;
    u32 other = 0;   /* (the blocks that differ, known here) */
    if (sm_bit(mk_stack, a)) { if (lk_shared(a)) return; differs = (other = mk_compare(cur, sh, 0xFFFF)) != 0; }   /* (its marks say nothing) */
    else {
        volatile u64 *m = (volatile u64 *)mark;
        if (!(m[0] | m[1]) || lk_shared(a)) return;
        u32 b = 0, keep = 0;
        for (int h = 0; h < 2; h++)
            if (m[h]) b |= (u32)((__atomic_exchange_n(&m[h], 0, __ATOMIC_SEQ_CST) * 0x0102040810204080ull) >> 56) << (8 * h);
        if (mk_check) { mk_had[a] = lk_had; if (b >> 15 && k + 1 < CH_PAGES) mk_had[a + 1] = lk_had; }
        for (u32 l = b; l; l &= l - 1) {
            u32 i = (u32)__builtin_ctz(l);
            if (rt_held[(u16)((a << 4) + i)]) { keep |= 1u << i; differs = 1; continue; }
            if (lk_differ(cur + (i << RT_MARK_SHIFT), sh + (i << RT_MARK_SHIFT), RT_MARK_BLOCK)) { keep |= 1u << i; other |= 1u << i; differs = 1; }
            else if (b >> i >> 1 & 1 ? 0 : i == 15 ? lk_head(c, k + 1, a + 1) : lk_differ(cur + ((i + 1) << RT_MARK_SHIFT), sh + ((i + 1) << RT_MARK_SHIFT), RT_MARK_REACH)) {
                keep |= 1u << i; differs |= i < 15; other |= 2u << i & 0xFFFF;
            }
        }
        for (u32 l = keep; l; l &= l - 1) __atomic_store_n(&mark[__builtin_ctz(l)], 1, __ATOMIC_RELEASE);
        n[0] += __popcnt(b); n[1] += __popcnt(b & ~keep);
    }
    u32 part = undo_left(c, k) & (undo_parts() ? other : differs ? 0xFFFF : 0);
    if (!part) return;
    AcquireSRWLockExclusive(&lk_lock);
    Undo *u = lk_undo;
    u8 *to = NULL;
    u32 slot = undo_new(u, c->base + ((u64)k << 12), U_CONTENT, part);
    if (slot != NO_SLOT) { to = undo_page(u, slot); undo_note(c, k, part); }   /* (else the save makes the entry, or finds that it can't) */
    ReleaseSRWLockExclusive(&lk_lock);
    if (to) { blocks_pack(to, sh, part, 0); n[2]++; }
}
static void lk_run(void) {
    u64 t = rt_now_ns();
    LONG64 n[3] = {0};
    for (u32 q = 1; !gpu_queue_after_done(); q++) {   /* (the GPU's part of the last save: it writes the shadow) */
        if (!(lk_gate & LK_OPEN)) return;
        YieldProcessor();
        if (q % 256 == 0) SwitchToThread();
    }
    for (LONG i; (lk_gate & LK_OPEN) && (i = InterlockedIncrement(&lk_next) - 1) < (LONG)nchunks;) {
        Chunk *c = chunk_map[chunk_ids[i]];
        if (c->kind != K_ALIAS) continue;
        if (c->pre != lk_epoch) { memset(c->pushed, 0, sizeof c->pushed); c->pre = lk_epoch; }
        u64 b = sm_ap(c->base);
        for (u32 w = 0; w < CH_PAGES / 64; w++)
            for (u64 bits = cmp_word((b >> 6) + w); bits; bits &= bits - 1) {
                u32 k = w * 64 + (u32)__builtin_ctzll(bits);
                if (!is_present(c, k)) continue;
                if (!(lk_gate & LK_OPEN)) goto out;
                lk_page(c, k, b + k, n);
            }
    }
out:
    for (int i = 0; i < 3; i++) InterlockedAdd64(&lk_n[i], n[i]);
    InterlockedAdd64(&lk_n[3], (LONG64)(rt_now_ns() - t));
}
static DWORD WINAPI lk_thread(void *go) {
    SetThreadDescription(GetCurrentThread(), L"rollback look");
    for (;;) {
        WaitForSingleObject(go, INFINITE);
        LONG g = lk_gate;
        while ((g & LK_OPEN) && InterlockedCompareExchange(&lk_gate, g + 1, g) != g) g = lk_gate;
        if (!(g & LK_OPEN)) continue;
        lk_run();
        InterlockedDecrement(&lk_gate);
    }
}
/* (hle_rb_core.c, the main thread) The game begins to wait for the display. */
void rb_look_start(void) {
    if (!lk_threads || !mk_on || rt_marks_refused || !sm_on || !shadow_ok || !ring_count || held) return;
    if (lk_threads < 0) {
        const char *e = getenv("SSBU_RB_LOOK"), *n = getenv("SSBU_RB_LOOK_THREADS");
        lk_threads = e && *e == '0' ? 0 : n && atoi(n) > 0 ? atoi(n) : rt_cpu_count() <= 4 ? 1 : 2;
        if (lk_threads > LK_MAX) lk_threads = LK_MAX;
        for (int i = 0; i < lk_threads; i++) {
            HANDLE t = (lk_go[i] = CreateEventA(NULL, FALSE, FALSE, NULL)) ? CreateThread(NULL, 0, lk_thread, lk_go[i], 0, NULL) : NULL;
            if (!t) { lk_threads = i; break; }
            CloseHandle(t);
        }
        fprintf(stderr, "[rb] look ahead while the game waits for the display: %d threads\n", lk_threads);
        if (!lk_threads) return;
    }
    rb_look_end();
    if (mk_check && mk_gen == 255) return;   /* (the check's count begins again) */
    lk_had = (u8)(mk_gen + 1);
    Undo *u = &slot_at(0)->undo;
    if (lk_undo != u) {
        undo_empty(u);
        lk_undo = u;
        if (!++lk_epoch) lk_epoch = 1;
    }
    lk_next = 0;
    InterlockedExchange(&lk_gate, LK_OPEN);
    if (rb_mem_nchanged) { lk_not++; rb_look_end(); return; }   /* (rb_mem_note counts first, then ends a look) */
    lk_looks++;
    for (int i = 0; i < lk_threads; i++) SetEvent(lk_go[i]);
}
/* (a save, every thread held) Whether what the looks put into the record `u` of the state before stays. */
static int lk_take(Undo *u) {
    rb_look_end();
    int mine = u && lk_undo == u, stays = mine && !rb_mem_nchanged && !rt_marks_refused;
    lk_undo = NULL;
    lk_kept += stays; lk_gone += mine && !stays;
    return stays;
}
static void lk_say(void) {
    if (!lk_looks) return;
    double n = (double)lk_looks;
    fprintf(stderr, "[rb] looks: %lld; a look: %.0f marked blocks, %.0f marks gone, %.0f pages into the record, %.2f ms of its threads; left out for a memory change %lld, records kept %lld, thrown away %lld\n",
            lk_looks, (double)lk_n[0] / n, (double)lk_n[1] / n, (double)lk_n[2] / n, (double)lk_n[3] / 1e6 / n, lk_not, lk_kept, lk_gone);
}
