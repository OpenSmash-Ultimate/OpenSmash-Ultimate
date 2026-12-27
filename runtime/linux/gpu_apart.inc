/* (Linux; included by gpu_queue.c) A LOAD THAT DOES NOT WAIT FOR THE FRAME JUST DRAWN.
 * A rollback's load runs beside the GPU's queue, but before it put the GPU's own pages back it waited until the queue was
 * empty: the GPU thread still translates the frame before's submission (some 800 draws, 5.5 ms on an i5-7400), and the
 * load waited 1.7 to 2 ms for its end - only because that submission still reads some of the pages (its command lists,
 * nearly always) and writes others. Here the load stops the GPU thread between two commands, for as long as it copies:
 *  - the command lists that submission has yet to run are copied, all of them, and run from the copy;
 *  - every page the load is about to put back is copied as it is (the submission's own earlier writes included).
 * Then the load puts its pages back and both go on. Until that submission ends, the GPU thread's reads of guest memory see
 * those copies, and its writes go into copies too, never into memory: the state loaded does not have them, and a load that
 * waited wrote them over. A page outside the states is written as always. When it ends (gpu_apart_end, before the next
 * submission starts) the copies are dropped and their pages count as written, so that nothing the renderer kept from them
 * (textures, constant buffers, vertices) is taken for the memory of now.
 * One submission at a time: with more in the queue, or one still apart (a second load straight after), the load waits.
 * A page the load did not put back was the states' copy already, byte for byte: read from that copy, not from memory, which the
 * game, already running again, may have written meanwhile (with the GPU thread held up 3 ms: 4 reads in 48,000). Until the next
 * save, which changes that copy: from memory then. Such a read took the news of the game's write (watch_written) and kept the bytes
 * from before it: those pages are noted (ap_note), and the ones that differ from memory at the end count as written too.
 * SSBU_RB_LOAD_APART=1: on. Off unless asked for. =2, tests: on, and the reads whose memory had been written again counted. */
#include <sys/mman.h>
#define AP_PAGES 4096
#define AP_HASH 16384
volatile int gpu_apart_ask;
int gpu_apart_on;
static int ap_stopped, ap_check;
static u64 ap_saves;
static struct { u64 page[AP_PAGES]; u16 slot[AP_HASH]; u8 *data; u32 n; } ap;   /* (slot: index + 1) */
static const u64 *ap_entries; static u32 ap_count, ap_at;
static struct { u64 page[AP_PAGES]; u16 slot[AP_HASH]; u32 n; } sn;   /* the pages read from the states' copy */
static u32 *ap_words; static u64 ap_words_cap, ap_off[4096]; static u32 ap_first;
static struct { u64 loads, late, more, pages, own, reads, writes, missed, lost, looked, moved, after, noted, old; } ap_st;   /* (own: pages the submission wrote first itself; old: noted and written again by the game) */

static u32 ap_hash(u64 pg) { return (u32)((pg >> 12) * 0x9E3779B97F4A7C15ull >> 50); }
static u8 *ap_find(u64 pg) {
    for (u32 h = ap_hash(pg); ap.slot[h]; h = (h + 1) & (AP_HASH - 1))
        if (ap.page[ap.slot[h] - 1] == pg) return ap.data + ((u64)(ap.slot[h] - 1) << 12);
    return NULL;
}
static u8 *ap_room(u64 pg) {
    if (ap.n == AP_PAGES) return NULL;
    u32 h = ap_hash(pg);
    while (ap.slot[h]) h = (h + 1) & (AP_HASH - 1);
    u8 *d = ap.data + ((u64)ap.n << 12);
    ap.page[ap.n++] = pg;
    ap.slot[h] = (u16)ap.n;
    return d;
}
void gpu_apart_entries(const u64 *entries, u32 count, u32 at) { ap_entries = entries; ap_count = count; ap_at = at; }

/* The GPU thread, asked to stop: what is left of its lists copied, then until the load is done with the pages. */
const u32 *gpu_apart_stop(const u32 *w, u64 at, u64 n) {
    if (!rbw_mine) return w;
    u64 need = n - at;
    for (u32 i = ap_at + 1; i < ap_count; i++) need += (ap_entries[i] >> 42) & 0x1FFFFF;
    int fits = ap_count - ap_at <= sizeof ap_off / sizeof *ap_off;
    if (fits && need > ap_words_cap) {
        free(ap_words);
        ap_words = malloc((ap_words_cap = need + need / 2) * 4);
        if (!ap_words) { ap_words_cap = 0; fits = 0; }
    }
    if (fits) {
        memcpy(ap_words, w + at, (size_t)(n - at) * 4);
        u64 o = n - at;
        ap_first = ap_at + 1;
        for (u32 i = ap_first; i < ap_count; i++) {
            u64 words = (ap_entries[i] >> 42) & 0x1FFFFF, g = words ? gpu_va_to_guest(ap_entries[i] & 0xFFFFFFFFFCull) : 0;
            ap_off[i - ap_first] = g ? o : ~0ull;
            if (g) { memcpy(ap_words + o, P(void, g), (size_t)words * 4); o += words; }
        }
    }
    rbw_publish();   /* (its writes so far: the load reads that log now) */
    __atomic_store_n(&ap_stopped, fits ? 1 : -1, __ATOMIC_RELEASE);
    while (gpu_apart_ask) YieldProcessor();
    __atomic_thread_fence(__ATOMIC_ACQUIRE);
    return gpu_apart_on ? ap_words - at : w;
}
const u32 *gpu_apart_list(u32 entry) { u64 o = ap_off[entry - ap_first]; return o == ~0ull ? NULL : ap_words + o; }

int gpu_apart_hold(u64 mark) {
    static int want = -1;
    if (want < 0) {
        const char *e = getenv("SSBU_RB_LOAD_APART");
        ap_check = e && *e == '2';
        want = e && (*e == '1' || *e == '2') && gfx_renderer() == RENDERER_VULKAN;   /* (the other renderer's reads do not look for the copies) */
        if (want && (ap.data = mmap(NULL, (size_t)AP_PAGES << 12, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0)) == MAP_FAILED) want = 0;
        if (want) fprintf(stderr, "[rb] loads do not wait for the frame just drawn (SSBU_RB_LOAD_APART)\n");
    }
    if (!want) return 0;
    AcquireSRWLockExclusive(&lock);
    int ok = queued == mark && queued - done == 1 && !gpu_apart_on && !after_fn && !after_busy;
    if (ok) { ap_stopped = 0; __atomic_store_n(&gpu_apart_ask, 1, __ATOMIC_RELEASE); }
    ReleaseSRWLockExclusive(&lock);
    if (!ok) { ap_st.more++; return 0; }
    int s;
    while (!(s = __atomic_load_n(&ap_stopped, __ATOMIC_ACQUIRE)) && __atomic_load_n(&done, __ATOMIC_ACQUIRE) != mark) YieldProcessor();
    if (s == 1) return 1;
    gpu_apart_go(0);   /* (it ended first, or there is no room for its lists) */
    ap_st.late++;
    return 0;
}
u8 *gpu_apart_page(u64 g) {
    u8 *d = ap_find(g &= ~0xFFFull) ? NULL : ap_room(g);
    if (!d && !ap_find(g)) ap_st.lost++;
    return d;
}
void gpu_apart_go(int apart) {
    if (apart) { ap_saves = rb_apart_saves(); gpu_apart_on = 1; ap_st.loads++; ap_st.pages += ap.n; }
    ap_stopped = 0;
    __atomic_store_n(&gpu_apart_ask, 0, __ATOMIC_RELEASE);
}
/* A page read from the states' copy: once. More than there is room for: counted as written at once. */
static void ap_note(u64 pg) {
    u32 h = ap_hash(pg);
    for (; sn.slot[h]; h = (h + 1) & (AP_HASH - 1)) if (sn.page[sn.slot[h] - 1] == pg) return;
    if (sn.n == AP_PAGES) { ap_st.old++; watch_restamp(&pg, 1); return; }
    sn.page[sn.n++] = pg;
    sn.slot[h] = (u16)sn.n;
}
/* The noted pages that memory differs from; all of them once a save has changed the states' copy (nothing to compare with then). */
static void ap_note_end(void) {
    static u64 now[0x1000 / 8];
    u32 n = 0;
    ap_st.noted += sn.n;
    for (u32 i = 0; i < sn.n; i++) {
        u64 pg = sn.page[i];
        const u8 *was = rb_apart_saves() == ap_saves ? rb_apart_shadow(pg) : NULL;
        int same = was && rt_guarded(now, G2H(pg), sizeof now, 0, NULL) && !memcmp(was, now, sizeof now);
        __atomic_thread_fence(__ATOMIC_SEQ_CST);
        if (!same || rb_apart_saves() != ap_saves) sn.page[n++] = pg;   /* (n <= i) */
    }
    ap_st.old += n;
    if (n) watch_restamp(sn.page, n);
    if (sn.n) memset(sn.slot, 0, sizeof sn.slot);
    sn.n = 0;
}
/* (the GPU thread, the submission run, before it counts as done) */
static void gpu_apart_end(void) {
    watch_restamp(ap.page, ap.n);
    ap_note_end();
    memset(ap.slot, 0, sizeof ap.slot);
    ap.n = 0;
    __atomic_store_n(&gpu_apart_on, 0, __ATOMIC_RELEASE);
}

/* Where the submission's own bytes of a page are: its copy, the states', or memory. */
static const u8 *ap_from(u64 pg, int copies) {
    const u8 *p = ap_find(pg);
    if (!p && copies && (p = rb_apart_shadow(pg))) ap_note(pg);
    return p ? p : (const u8 *)G2H(pg);
}
static u8 *ap_add(u64 pg) {   /* (a page the submission writes first) */
    const u8 *from = ap_from(pg, rb_apart_saves() == ap_saves);
    u8 *d = ap_room(pg);
    if (d) memcpy(d, from, 0x1000);
    return d;
}
/* (=2) Has the game written, since the load, what the submission reads now from memory? */
static void ap_look(u64 g, u64 n) {
    for (u64 a = g, end = g + n; a < end;) {
        u64 pg = a & ~0xFFFull, e = end < pg + 0x1000 ? end : pg + 0x1000;
        const u8 *was = ap_find(pg) ? NULL : rb_apart_shadow(pg);
        if (was) {
            int differs = memcmp(was + (a - pg), G2H(a), (size_t)(e - a)) != 0;
            ap_st.looked++;
            if (rb_apart_saves() != ap_saves) ap_st.after++;   /* (these are read from memory) */
            else if (differs && ++ap_st.moved <= 20) fprintf(stderr, "[rb] the frame drawn apart read %#llx (%llu bytes), which the game had written again\n", (unsigned long long)a, (unsigned long long)(e - a));
        }
        a = e;
    }
}
const void *gpu_apart_read(const void *host, u64 n) {
    if (!rbw_mine || !n) return host;
    u64 g = H2G(host), lo = g & ~0xFFFull, end = g + n;
    if (ap_check) ap_look(g, n);
    int copies = rb_apart_saves() == ap_saves;
    const u8 *first = ap_from(lo, copies);
    u64 pg = lo + 0x1000;
    while (pg < end && ap_from(pg, copies) == first + (pg - lo)) pg += 0x1000;
    if (pg >= end) { ap_st.reads += first != (const u8 *)G2H(lo); return first + (g - lo); }   /* (in one piece: no copy) */
    ap_st.reads++;
    static u8 *room[4]; static u64 cap[4]; static u32 turn;   /* (two at most are in use at once) */
    u32 k = turn++ & 3;
    if (cap[k] < n) { free(room[k]); room[k] = malloc(cap[k] = n + n / 2); if (!room[k]) { cap[k] = 0; ap_st.lost++; return host; } }
    for (u64 a = g; a < end;) {
        u64 p0 = a & ~0xFFFull, e = end < p0 + 0x1000 ? end : p0 + 0x1000;
        if (!rt_guarded(room[k] + (a - g), ap_from(p0, copies) + (a - p0), (size_t)(e - a), 0, NULL)) return host;   /* (gone: as the caller finds it) */
        a = e;
    }
    return room[k];
}
int gpu_apart_write(u64 g, const void *src, u64 n) {
    if (!rbw_mine) return 0;
    for (u64 a = g, end = g + n; a < end;) {
        u64 pg = a & ~0xFFFull, e = end < pg + 0x1000 ? end : pg + 0x1000;
        const u8 *s = (const u8 *)src + (a - g);
        u8 *own = ap_find(pg);
        if (!own && rb_apart_in_state(pg)) {
            own = ap_add(pg);
            if (own) ap_st.own++; else { ap_st.lost++; a = e; continue; }   /* (no room: left out - the state stays right) */
        }
        if (own) { memmove(own + (a - pg), s, (size_t)(e - a)); ap_st.writes++; }
        else { memmove(G2H(a), s, (size_t)(e - a)); gpu_rb_wrote(a, e - a); }
        a = e;
    }
    return 1;
}
void gpu_apart_missed(u64 g, u64 n) {
    if (!rbw_mine) return;
    for (u64 a = g, end = g + n; a < end;) {
        u64 pg = a & ~0xFFFull, e = end < pg + 0x1000 ? end : pg + 0x1000;
        const u8 *own = ap_find(pg);
        if (own && memcmp(own + (a - pg), G2H(a), (size_t)(e - a))) {
            if (++ap_st.missed <= 5) fprintf(stderr, "[rb] the frame drawn apart read %#llx (%llu bytes) from memory, not from its copy\n", (unsigned long long)g, (unsigned long long)n);
            return;
        }
        a = e;
    }
}
void gpu_apart_counts(char *b, size_t n) {
    snprintf(b, n, "%llu loads did not wait for the frame drawn; it had ended for %llu, more was queued for %llu; for each %.1f pages kept and %.1f it wrote; %llu reads and %llu writes in them, %llu missed, %llu lost; %llu pages without a copy of their own looked at, %llu written again by the game, %llu after a save; %llu read from the states' copy, %llu of them counted as written",
             (unsigned long long)ap_st.loads, (unsigned long long)ap_st.late, (unsigned long long)ap_st.more, (double)ap_st.pages / (ap_st.loads ? ap_st.loads : 1), (double)ap_st.own / (ap_st.loads ? ap_st.loads : 1),
             (unsigned long long)ap_st.reads, (unsigned long long)ap_st.writes, (unsigned long long)ap_st.missed, (unsigned long long)ap_st.lost,
             (unsigned long long)ap_st.looked, (unsigned long long)ap_st.moved, (unsigned long long)ap_st.after,
             (unsigned long long)ap_st.noted, (unsigned long long)ap_st.old);
}
