/* The store marks in a fight's savestates (part of hle_rb_state.c, after its state map): see rt_marks.h for what a mark says.
 *
 * The state map stays: a page of the alias area nothing has written in this fight is read-only and shares its bytes with the
 * shadow, so there is no second copy of all memory. Its first write opens it, once: with marks a page is not made cold again,
 * for an open page without a mark costs a save and a load one look at 16 bytes. Of the pages with marks only the marked blocks
 * are compared, and only the changed ones copied.
 *
 * Marks are taken back (mk_take) before the memory they speak of is read, with an atomic exchange. Every write is made before its
 * mark is set, so a write by a thread that is not held (the GPU's, the sound's) either is seen by that read or has its mark
 * still, for the next save.
 *
 * Without marks: stores at SP plus a constant. Thread stacks are outside the alias area (the system's write watch, as before); a
 * guest fiber's stack is in it, and its pages always count as marked (rb_fiber_stack). */
#pragma once
#define MK_PAGE (0x1000u >> RT_MARK_SHIFT)     /* blocks of a page: 16 */
static int mk_on;                              /* this save or load goes by the marks */
static u64 *mk_stack;                          /* a bit per alias page: a guest fiber's stack */
static u16 *mk_diff;                           /* by alias page: the blocks the last comparison found changed */
static u8 *mk_had, mk_gen;                     /* (the check) by alias page: the last save or load, counted, that found it marked */
extern long rt_fiber_no_stack;                 /* (hle_fiber.c) */
static int mk_check;                           /* SSBU_RB_MARKS_CHECK=1 */
static u64 mk_seen;                            /* (the check) the write watch's clock at the last save or load */
static long long mk_saves, mk_pages, mk_blocks, mk_changed;   /* (pages looked at, their blocks, the changed ones) */
static long long mk_chk_saves, mk_chk_written, mk_chk_unmarked, mk_chk_stack, mk_chk_bad, mk_chk_told;

static int mk_stack_there(void) {   /* (any thread) */
    if (__atomic_load_n(&mk_stack, __ATOMIC_ACQUIRE)) return 1;
    u64 *m = VirtualAlloc(NULL, SM_PAGES / 8, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    if (m && InterlockedCompareExchangePointer((void *volatile *)&mk_stack, m, NULL)) VirtualFree(m, 0, MEM_RELEASE);
    return mk_stack != NULL;
}
/* (hle_fiber.c: a new guest fiber) Its stack [lo, hi), before it runs. */
void rb_fiber_stack(u64 lo, u64 hi) {
    if (!rt_marks_on) return;
    if (!mk_stack_there()) { rt_marks_refuse("no memory for the list of the fibers' stacks", "hle_rb_marks.h"); return; }
    if (lo < ALIAS_BASE || hi > ALIAS_BASE + ALIAS_SIZE || lo >= hi || hi - lo > 16u << 20) return;
    for (u64 a = (lo - ALIAS_BASE) >> 12, e = (hi - 1 - ALIAS_BASE) >> 12; a <= e; a++)
        if (!sm_bit(mk_stack, a)) __atomic_fetch_or(&mk_stack[a >> 6], 1ull << (a & 63), __ATOMIC_RELAXED);
}
static void ph_forget_all(void);
static int mk_use(void) {   /* (sync's start) */
    static int want = -1;
    if (want < 0) {
        const char *e = getenv("SSBU_RB_MARKS"), *k = getenv("SSBU_RB_MARKS_CHECK");
        want = rt_marks_on && mk_stack_there() && !(e && *e == '0');
        if (want) {
            mk_diff = VirtualAlloc(NULL, SM_PAGES * sizeof *mk_diff, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
            mk_check = k && *k == '1';
            if (mk_check) mk_had = VirtualAlloc(NULL, SM_PAGES, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
#ifdef __linux__
            if (mk_check) watch_restamps_keep();
#endif
            if (!mk_diff || (mk_check && !mk_had)) want = 0;
        }
        fprintf(stderr, "[rb] store marks: %s%s%s\n", want && rt_marks_refused ? "not used: " : want ? "on" : rt_marks_on ? "off (SSBU_RB_MARKS=0)" : "none in this game library", want && rt_marks_refused ? rt_marks_refused : "", mk_check ? ", checked at every save" : "");
    }
    if (want && rt_marks_refused) {   /* (rt_marks.h: memory may be written without a mark, now or since the last sync. An open page is compared
                                       * whole again, a cold one still opens by its fault: nothing is missed. The hashes were not kept meanwhile) */
        want = 0;
        ph_forget_all(); sm_hash_forget_all();
    }
    return want && sm_on;
}
/* The blocks of alias page a to look at, its marks taken back: bit k for block k whole, bit 16 + k for its first RT_MARK_REACH
 * bytes alone (the block before was marked, this one not). Pages in rising order: the block before the page's first is the page
 * before's last, whose mark is gone by now. */
static u64 mk_last_page = ~0ull; static u32 mk_last_block;
static u32 mk_before(u64 a) { return a ? RT_MARK_OF(ALIAS_BASE + (a << 12))[-1] : 0; }
/* (any thread; hle_rb_walk.h) `before`: whether the last block of the page before was marked; *last: whether this one's is. */
static inline u32 mk_take_at(u64 a, u32 before, u32 *last) {
    u64 *m = (u64 *)RT_MARK_OF(ALIAS_BASE + (a << 12));
    u32 b = 0;
    for (int h = 0; h < 2; h++)
        if (__atomic_load_n(&m[h], __ATOMIC_RELAXED)) {
            u64 v = __atomic_exchange_n(&m[h], 0, __ATOMIC_SEQ_CST);
            b |= (u32)((v * 0x0102040810204080ull) >> 56) << (8 * h);   /* (each byte 0 or 1, the first one lowest) */
        }
    *last = b >> 15 & 1;
    if (sm_bit(mk_stack, a)) b = 0xFFFF;
    if (mk_check) { if (b || before) mk_had[a] = mk_gen; }
    return b | (((b << 1 | (before & 1)) & ~b & 0xFFFF) << 16);
}
static inline u32 mk_take(u64 a) {
    u32 look = mk_take_at(a, mk_last_page == a - 1 ? mk_last_block : mk_before(a), &mk_last_block);
    mk_last_page = a;
    return look;
}
static int mk_marked(u64 a) { const u64 *m = (const u64 *)RT_MARK_OF(ALIAS_BASE + (a << 12)); return (m[0] | m[1]) != 0 || (a && ((const u8 *)m)[-1]); }
/* The blocks of `look` (mk_take's) that differ between page d and page s. */
static u32 mk_compare(const u8 *d, const u8 *s, u32 look) {
    u32 diff = 0;
    for (u32 l = (look | look >> 16) & 0xFFFF; l; l &= l - 1) {
        u32 k = (u32)__builtin_ctz(l), n = look >> k & 1 ? RT_MARK_BLOCK : RT_MARK_REACH;
        __m128i x = _mm_setzero_si128();
        const u8 *p = d + (k << RT_MARK_SHIFT), *q = s + (k << RT_MARK_SHIFT);
        for (u32 i = 0; i < n; i += 64) {
            x = _mm_or_si128(x, _mm_xor_si128(_mm_loadu_si128((const __m128i *)(p + i)), _mm_loadu_si128((const __m128i *)(q + i))));
            x = _mm_or_si128(x, _mm_xor_si128(_mm_loadu_si128((const __m128i *)(p + i + 16)), _mm_loadu_si128((const __m128i *)(q + i + 16))));
            x = _mm_or_si128(x, _mm_xor_si128(_mm_loadu_si128((const __m128i *)(p + i + 32)), _mm_loadu_si128((const __m128i *)(q + i + 32))));
            x = _mm_or_si128(x, _mm_xor_si128(_mm_loadu_si128((const __m128i *)(p + i + 48)), _mm_loadu_si128((const __m128i *)(q + i + 48))));
        }
        if (_mm_movemask_epi8(_mm_cmpeq_epi8(x, _mm_setzero_si128())) != 0xFFFF) diff |= 1u << k;
    }
    return diff;
}
static void mk_copy(u8 *d, const u8 *s, u32 blocks) {
    if (blocks == 0xFFFF) { memcpy(d, s, 0x1000); return; }
    for (; blocks; blocks &= blocks - 1) { u32 k = (u32)__builtin_ctz(blocks); memcpy(d + (k << RT_MARK_SHIFT), s + (k << RT_MARK_SHIFT), RT_MARK_BLOCK); }
}
