/* The display service (vi), natively: displays, layers, the vsync event, and the buffer
 * queue behind each layer.
 *
 * The SDK's display library talks to vi:u / vi:s / vi:m; a layer comes back as a "native
 * window" parcel naming a binder object. From then on the graphics driver drives that
 * window through Android's IGraphicBufferProducer protocol, sent as binder transactions to
 * the relay service (IHOSBinderDriver). The queue's consumer is a native vsync thread: 60
 * times a second it presents the oldest queued buffer and returns the previous one, which
 * paces the game exactly as the console's compositor does. With display.ini's frame_rate 120 or
 * 240 it does so 120 / 240 times a second, as an emulator's compositor does for the game's 120/240
 * FPS mods (their swap interval 0 / -1); hle_frame_rate.c keeps the game's logic at 60. */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <string.h>
#include <stdarg.h>

#include "ipc.h"
#include "present.h"
#include "display.h"
#include "gpu.h"   /* (gpu_queue_mark / gpu_queue_wait) */
#include "gpu_backend.h"   /* (motion replay: gfx_replay_*) */
#include "input_seq.h"
#include "frame_hooks.h"   /* (SSBU_LAT_TRACE: the game's frame ends) */

void test_fight_presented(void);   /* (hle_fight_test.c) SSBU_DEBUG_END's count of fight frames */

#define DISPLAY_ID 1
#define LAYER_ID 1
#define BINDER_ID 1
#define WIDTH 1920
#define HEIGHT 1080
#define SLOTS 64
_Static_assert(SLOTS <= 64, "the slot masks (freemask, ll_held) are u64");

enum { FREE, DEQUEUED, QUEUED, ACQUIRED };
enum {   /* IGraphicBufferProducer transactions */
    REQUEST_BUFFER = 1, SET_BUFFER_COUNT = 2, DEQUEUE_BUFFER = 3, DETACH_BUFFER = 4, DETACH_NEXT_BUFFER = 5,
    ATTACH_BUFFER = 6, QUEUE_BUFFER = 7, CANCEL_BUFFER = 8, QUERY = 9, CONNECT = 10, DISCONNECT = 11,
    ALLOCATE_BUFFERS = 13, SET_PREALLOCATED_BUFFER = 14, GET_BUFFER_HISTORY = 17
};

typedef struct Slot { int state, has_buffer; u8 buffer[0x400]; u32 buffer_size; u64 queued_at, gpu_mark; int keep; } Slot;
static struct {
    Slot slots[SLOTS];
    u32 buffer_event, vsync_event;
    CONDITION_VARIABLE freed, queued;   /* (queued: SSBU_SPEED's consumer waits on it, and rollback's catch-up frames) */
    SRWLOCK lock;
    int started;
    u64 frames;
} queue = {.lock = SRWLOCK_INIT};

u64 present_frames(void) { return queue.frames; }

/* Who holds the queue's lock, and since when (freeze reports: an SRW lock has no owner field). */
static volatile DWORD queue_holder;
static volatile u64 queue_held_since;
static void queue_lock(void) {
    AcquireSRWLockExclusive(&queue.lock);
    queue_held_since = GetTickCount64();
    queue_holder = GetCurrentThreadId();
}
static void queue_unlock(void) {
    queue_holder = 0;
    ReleaseSRWLockExclusive(&queue.lock);
}
DWORD present_queue_holder(u64 *since_ms) { DWORD t = queue_holder; *since_ms = queue_held_since; return t; }

/* ---- the consumer: vsync -------------------------------------------------------- */
extern volatile LONG rb_fast;   /* (kernel.c; hle_rb_core.c sets it) frames still to run again after a load */
volatile u64 rb_vsync_gpu_wait_qpc, rb_vsync_gpu_waits;   /* (the profile: this thread's GPU waits in fast mode) */
/* (M6: refreshes to leave out, the net mode's holds for the frame advantage: the refresh comes and goes with
 * nothing signalled or shown, so the game's frame end waits one more and the game really is a frame later. A
 * Sleep(16) at the safe point did nothing of the kind: the vsync event stays signalled until the game takes it,
 * so a frame of ~6 ms work plus 16 ms asleep still made the next refresh, and the game ahead stayed ahead:
 * twopc15, 276 holds and PC 1 still 4-6 frames ahead the whole match.) */
volatile LONG rb_vsync_skip;
volatile LONG64 rb_vsync_skipped;
/* (rollback: a catch-up's last frame, the game's frame now, is kept to be shown at the next refresh as on
 * its first pass; until then the vsync thread is out of fast mode. hle_rb_core.c says when a catch-up is a
 * rollback's - run-ahead's hidden frames are fast too - and which slot each of its frames had.) */
int rb_vi_catchup(void);
int rb_dequeue_pick(u64 freemask, int dflt);
static volatile int keep_pending;
static u8 shown[sizeof queue.slots[0].buffer];
static u32 shown_size;
static u64 shown_mark;
static int shown_slot = -1, shown_left;   /* (SSBU_LAT_TRACE: the slot shown, the pictures still queued behind it) */
static int speed_mode, report_draws;   /* SSBU_SPEED (not 1), SSBU_SEQ: decided at start */

/* SSBU_LAT_TRACE=<file> (tests: tools/latency_trace.py): the times, in ms, of each refresh signalled to
 * the game ("R <the signal> <the refresh it is for>": low_latency holds the signal between), each frame it queues ("Q <ms> <logic frame> <fight on> <buffer> <the ring entry it draws into, hle_latency.c>"), each frame shown ("S <ms before
 * the present> <ms after> <frames shown> <fight frame> <logic frame now> <the picture's logic frame> <1: known> <buffers still queued> <buffer>"),
 * player 1's first pad read of each logic frame ("I <ms> <logic frame>") and each change of player 1's buttons
 * as the game reads them ("P <ms> <frames shown> <fight frame> <buttons> <logic frame>").
 * The logic frame is a count of the game's frame ends (FRAME_HOOK_END, the graphics module's, once a pass of its main
 * loop: a logic frame at 60 a second with frame_rate 60; frame_rate 120/240 count passes; run-ahead's and rollback's
 * frames run again are not counted), counted on the game's thread; a picture's logic frame is the one the game was
 * on when it submitted the last draw into the target shown (gpu.c, gpu_lat_shown_note): how old the picture is,
 * whatever pacing, queue or back end showed it. The file is written out at every frame shown (a run ends with
 * ExitProcess, which writes nothing out). */
extern volatile long long test_fight_frame;
static FILE *lat_tf;
static SRWLOCK lat_lock = SRWLOCK_INIT;
static volatile u32 lat_pass;
u32 vi_lat_tick(void) { return lat_pass; }
/* (only the frames run at the clock's pace: a rollback's or run-ahead's frames run again (rb_fast) keep the count of the
 * frame they stand in for, so a picture's frame is the real-time frame it was shown for, and its content may be logic
 * frames ahead (run-ahead) or behind (online delay) of it - which is what press -> picture measures) */
static void lat_frame_end(Cpu *c, const u64 args[8], void *ctx) { (void)c; (void)args; (void)ctx; if (rb_fast <= 0) lat_pass++; }
static double lat_ms(void) { LARGE_INTEGER t, f; QueryPerformanceCounter(&t); QueryPerformanceFrequency(&f); return (double)t.QuadPart * 1000.0 / (double)f.QuadPart; }
static void lat_open(void) {
    const char *t = getenv("SSBU_LAT_TRACE");
    if (t && *t && !(lat_tf = fopen(t, "w"))) fprintf(stderr, "[latency] SSBU_LAT_TRACE: cannot write %s\n", t);
    if (lat_tf) {
        extern volatile int gpu_lat_on;
        if (frame_hook_add(FRAME_HOOK_END, 300, lat_frame_end, NULL, NULL)) {
            extern void (*fight_lat_status)(int st, unsigned long long mot);   /* (hle_fight_test.c) */
            void vi_lat_status(int st, unsigned long long mot);
            fight_lat_status = vi_lat_status;
            gpu_lat_on = 1;
        }
        else {   /* (every frame would read 0: no trace rather than a wrong one) */
            fprintf(stderr, "[latency] SSBU_LAT_TRACE: no room for a frame-end hook (%d in use): no trace\n", frame_hook_count(FRAME_HOOK_END));
            fclose(lat_tf);
            lat_tf = NULL;
        }
    }
}
static void lat_line(const char *fmt, ...) {
    if (!lat_tf) return;
    va_list a;
    va_start(a, fmt);
    AcquireSRWLockExclusive(&lat_lock);
    vfprintf(lat_tf, fmt, a);
    ReleaseSRWLockExclusive(&lat_lock);
    va_end(a);
}
/* (hle_fight_test.c, the fighters' frame line with SSBU_FIGHT_HASH: the first fighter's status and motion) "C <ms> <frame>
 * <status> <motion>" at each change, frames run again included (run-ahead's predicted frames are where a press shows
 * first; a frame's count is the real-time frame it stands in for) */
void vi_lat_status(int st, unsigned long long mot) {
    static int last_st = -1;
    static unsigned long long last_mot = ~0ull;
    if (!lat_tf || (st == last_st && mot == last_mot)) return;
    last_st = st; last_mot = mot;
    lat_line("C %.3f %u %d %llx\n", lat_ms(), vi_lat_tick(), st, mot);
}
/* (hle_hid.c: player 1's buttons as the game reads them) */
void vi_lat_poll(u64 buttons) {
    static u64 last = ~0ull;
    static u32 last_tick = ~0u;
    if (!lat_tf || rb_fast > 0) return;   /* (a frame run again reads the pads it had) */
    u32 tick = vi_lat_tick();
    if (tick != last_tick) { last_tick = tick; lat_line("I %.3f %u\n", lat_ms(), tick); }
    if (buttons == last) return;
    last = buttons;
    lat_line("P %.3f %llu %lld %llx %u\n", lat_ms(), (unsigned long long)queue.frames, test_fight_frame, (unsigned long long)buttons, tick);
}

/* ---- A queued buffer is shown only once the game has drawn it (on; SSBU_VI_READY=0 turns it off) ----------------------
 * The game queues a buffer BEFORE the submission that draws its picture: the window texture of the frame queued is
 * drawn by the first submission after the QueueBuffer. A refresh shows the oldest queued buffer after waiting only
 * for the work submitted before the QueueBuffer (gpu_mark), so a picture whose drawing job is still running - or not
 * yet submitted - is shown with the slot's OLD content, the picture of 3 frames before. In steady play the job ends
 * long before the refresh (queued pictures wait 1-2 refreshes); after a rollback's catch-up the queue is short (the
 * keep picture is shown at once, the frame after it at the next refresh) and the job is still running: with a
 * natural fight 30-40% of the pictures after a load were stale. With this on (the default) a refresh shows the oldest
 * queued buffer only once its drawing job (the first submission after its QueueBuffer, else everything before the
 * next QueueBuffer) has run, or it was queued over 50 ms ago. Not drawn: wait up to SSBU_VI_READY_POLL_MS (12; a
 * refresh is 16.7 ms), else this refresh shows nothing new (the old picture stays, as a display does with a buffer
 * whose fence is not signalled). */
static int ready_on = -1; static double ready_poll_ms = 12;
static volatile u64 ready_mark[SLOTS];   /* (the done mark of the slot's drawing job; 0 not known yet) */
static volatile int ready_last_q = -1;
static void ready_init(void) {
    if (ready_on >= 0) return;
    const char *e = getenv("SSBU_VI_READY"), *p = getenv("SSBU_VI_READY_POLL_MS");
    ready_on = e && *e == '2' ? 2 : !(e && *e == '0');   /* on unless SSBU_VI_READY=0; 2 (tests): in every frame, not only an Online match's */
    if (p && *p) ready_poll_ms = atof(p);
    if (ready_on) fprintf(stderr, "[display] a queued picture waits until it is drawn (SSBU_VI_READY on (set SSBU_VI_READY=0 to turn off), poll %.1f ms)\n", ready_poll_ms);
}
/* (hle_nv.c, the game's thread, before a submission is queued: its done mark is mark + 1) */
void vi_ready_submit(void) {
    ready_init();
    if (!ready_on) return;
    int s = ready_last_q;
    if (s >= 0 && !ready_mark[s]) ready_mark[s] = gpu_queue_mark() + 1;
}
static void vi_ready_queued(int slot) {   /* (QUEUE_BUFFER, under the queue's lock) */
    ready_init();
    if (!ready_on) return;
    int s = ready_last_q;
    if (s >= 0 && s != slot && !ready_mark[s]) ready_mark[s] = gpu_queue_mark();
    ready_mark[slot] = 0;
    ready_last_q = slot;
}
static int vi_slot_drawn(int slot) {
    u64 done = gpu_queue_done_count();
    if (done == ~0ull) return 1;   /* (SSBU_GPU_THREAD=0: no thread, the work has run) */
    u64 m = ready_mark[slot];
    return m && done >= m;
}
/* (vsync thread, at a refresh, before take_oldest) 1: the oldest queued buffer is not drawn yet - show nothing new now */
/* On offline (no savestates, or outside a net fight: low_latency can release late enough that the card is still
 * drawing it), in an Online match (rb_online_match_now), for a few refreshes after a rollback's load (vi_rb_load),
 * and everywhere with SSBU_VI_READY=2. */
extern int rb_on;   /* (hle_rb_core.c) */
static volatile int ready_grace;   /* (refreshes left after a vi_rb_load) */
extern volatile LONG rt_refresh_hz;
static LONG64 vi_ready_waited;   /* (the last refresh's wait for the card to finish drawing the oldest slot) */
static int vi_ready_active(void) {
    int rb_online_match_now(void), rb_net_fight_now(void), game_fight_on(void);   /* (hle_rb_core.c, hle_latency.c) */
    /* (offline: in a fight only - the flashbacks were there; menus, movies and loads queue a picture and may submit
     * nothing after it for a while, and the wait would then show nothing new for up to 50 ms a refresh)
     * (2026-12-24, the select screens' flicker at 240: the menus too, 2, with a wait of their own below. A picture there
     * was taken while the GPU thread was drawing it: just after its clear it was all black, for a refresh - 10 in 10 s in a
     * recording of the character select, whose 3,300 draws take most of a refresh) */
    if ((!rb_net_fight_now() && game_fight_on()) || rb_online_match_now() > 0 || ready_on == 2) return 1;
    if (ready_grace > 0) { ready_grace--; return 1; }
    return 2;
}
static int vi_ready_skip(void) {
    vi_ready_waited = 0;
    ready_init();
    if (!ready_on) return 0;
    int menus = vi_ready_active() == 2;
    u64 period = 1000000000ull / (u64)(rt_refresh_hz > 0 ? rt_refresh_hz : 60);
    /* (the menus: its work submitted, it is waited for - for part of a refresh, and the picture before stays for as many as
     * it takes, 1 s at most: that work ends. Not submitted, only for two refreshes: a load may submit nothing) */
    u64 longest = menus ? 1000000000ull : 50000000ull;
    double poll_ms = menus && period * 0.6e-6 < ready_poll_ms ? period * 0.6e-6 : ready_poll_ms;
    queue_lock();
    int oldest = -1;
    for (int i = 0; i < SLOTS; i++)
        if (queue.slots[i].state == QUEUED && (oldest < 0 || queue.slots[i].queued_at < queue.slots[oldest].queued_at)) oldest = i;
    u64 at = oldest >= 0 ? queue.slots[oldest].queued_at : 0;
    queue_unlock();
    if (oldest < 0) return 0;
    if (vi_slot_drawn(oldest)) return 0;
    LARGE_INTEGER f, q0, q; QueryPerformanceFrequency(&f); QueryPerformanceCounter(&q0);
    for (;;) {
        if (vi_slot_drawn(oldest)) {
            QueryPerformanceCounter(&q);
            vi_ready_waited = q.QuadPart - q0.QuadPart;
            return 0;
        }
        if (rt_now_ns() - at > (menus && !ready_mark[oldest] ? 2 * period : longest)) {
            QueryPerformanceCounter(&q);
            vi_ready_waited = q.QuadPart - q0.QuadPart;
            return 0;   /* (never hold a picture back for long) */
        }
        QueryPerformanceCounter(&q);
        if ((double)(q.QuadPart - q0.QuadPart) * 1000.0 / (double)f.QuadPart >= poll_ms) {
            vi_ready_waited = q.QuadPart - q0.QuadPart;
            return 1;
        }
        SwitchToThread();
    }
}

/* Under the queue's lock: the oldest queued buffer becomes the one shown (copied to `shown`) and
 * the one shown before is free again - or, hold (low_latency), kept until ll_release_held: the game's
 * next frame starts when a buffer comes free. Returns its slot, or -1 if none is queued. */
static int vi_reacq = -1;   /* (rollback: the slot on screen when a catch-up's load freed it - vi_rb_load) */
/* ---- Buffers handed out in turn (SSBU_VI_ORDER; =0: the lowest free one, as before 2026-11-24) ----------------------
 * The game draws each frame into one of its three window textures chosen by its own frame count (hle_latency.c: entry
 * (count + 2 - shift) % 3 of its ring) and presents the buffer DequeueBuffer handed it: the two agree only while the
 * buffers are handed out in turn, 0 1 2 0 1 2, as the console's window does. The lowest free one is that same turn while
 * the game waits for each buffer, but when two were free at once (menus, loads, the frames before a fight) it could
 * start the other way round, 1 0 2 1 0 2, and keep to it: from then on every picture went into the buffer presented a
 * frame later - SSBU_LAT_TRACE 2 logic frames behind instead of 1, the buffer shown holding the picture of the frame
 * before the one that queued it - +16.7 ms from press to picture for the whole fight (2026-11-24: 4 of the 22 games of
 * relay pairs at SSBU_NET_SIM 20 and 60 ms, each from a turn reversed in the menus to the end of the fight). Now the
 * next buffer is the one after the last handed out: if it is not free yet (still shown or queued) the answer is "would
 * block" until it is - in a rollback's catch-up the lowest free one, which rb_dequeue_pick then sets to the first
 * pass's. The turn is part of the queue's savestate (vi_rb_save). */
extern volatile int rt_frame_preview;   /* (hle_rb_core.c, SSBU_FRAME_PREVIEW) */
static int vi_last_dq = -1;   /* (the slot handed out last; -1: none yet, or the buffers registered again) */
static long long vi_order_waits, vi_order_moved, vi_order_loads, vi_order_fallbacks;
static int vi_order_on(void) {
    static int v = -1;
    if (v < 0) {
        const char *e = getenv("SSBU_VI_ORDER");
        v = !(e && *e == '0');
        fprintf(stderr, "[display] window buffers handed out %s\n", v ? "in turn, as the console does (SSBU_VI_ORDER=0: the lowest free one)" : "lowest free first (SSBU_VI_ORDER=0)");
    }
    return v;
}
static int vi_next_slot(int last) {   /* (under the queue's lock) the registered slot after `last`, in turn */
    for (int k = 1; k <= SLOTS; k++) { int j = (last + k) % SLOTS; if (queue.slots[j].has_buffer) return j; }
    return -1;
}
static u64 ll_held;   /* (slots shown before, still held: freed at low_latency's release, below) */
static int vi_prev_dq = -1;   /* (vi_last_dq before the last hand-out: a CANCEL_BUFFER puts it back) */
/* (DEQUEUE_BUFFER, under the queue's lock) The buffer to hand out, given the free ones and the lowest of them: the one in
 * turn if it is free; -1 ("would block") while the one in turn will come free without the game - queued, or shown with
 * a picture queued behind it that will replace it; else, and in a rollback's catch-up, the lowest free one (a catch-up
 * cut short by the fight's end, or a turn whose buffer nothing will free, must not leave the game waiting for good). */
static int vi_turn_pick(u64 freemask, int lowest) {
    if (lowest < 0 || !vi_order_on() || vi_last_dq < 0) return lowest;
    int nx = vi_next_slot(vi_last_dq);
    if (nx < 0) return lowest;
    if (freemask >> nx & 1) {
        if (nx != lowest && (++vi_order_moved <= 4 || vi_order_moved % 1000 == 0))   /* (the lowest free one was out of turn) */
            fprintf(stderr, "[display] buffer %d handed out in its turn, not %d, the lowest free (%lld times so far)\n", nx, lowest, vi_order_moved);
        return nx;
    }
    /* (frame preview: a picture kept queued through run-ahead's load has the turn's buffer, and the game's memory has it
     * free - the turn would wait for it every frame (800000 waits, a picture every 22 ms). The lowest free one then: with
     * none free the game still waits for the display) */
    if (rb_fast > 0 || rt_frame_preview) return lowest;
    int st = queue.slots[nx].state, behind = 0;
    for (int i = 0; i < SLOTS; i++) behind |= queue.slots[i].state == QUEUED;
    if (st == QUEUED || (st == ACQUIRED && (behind || (ll_held >> nx & 1)))) {   /* (its turn's buffer still queued, shown, or held by low_latency: the game waits for it, as on the console) */
        if (++vi_order_waits <= 4 || vi_order_waits % 100000 == 0)
            fprintf(stderr, "[display] buffer %d free but buffer %d's turn: the game waits for it (%lld times so far)\n", lowest, nx, vi_order_waits);
        return -1;
    }
    if (++vi_order_fallbacks <= 4 || vi_order_fallbacks % 1000 == 0)
        fprintf(stderr, "[display] buffer %d's turn, but nothing will free it (state %d): buffer %d, the lowest free, instead (%lld times so far)\n",
                nx, st, lowest, vi_order_fallbacks);
    return lowest;
}
static int take_oldest_held(int hold);
static int take_oldest(void) { return take_oldest_held(0); }
static int take_oldest_held(int hold) {
    int oldest = -1;
    for (int i = 0; i < SLOTS; i++)
        if (queue.slots[i].state == QUEUED && (oldest < 0 || queue.slots[i].queued_at < queue.slots[oldest].queued_at)) oldest = i;
    if (oldest >= 0) {
        vi_reacq = -1;   /* (another picture is on screen now) */
        for (int i = 0; i < SLOTS; i++)
            if (queue.slots[i].state == ACQUIRED) { if (hold) ll_held |= 1ull << i; else queue.slots[i].state = FREE; }
        ll_held &= ~(1ull << oldest);
        queue.slots[oldest].state = ACQUIRED;
        if (!hold) WakeAllConditionVariable(&queue.freed);   /* (a buffer came free: DEQUEUE_BUFFER's wait, SSBU_VI_DEQUEUE_WAIT_MS) */
        if (queue.slots[oldest].keep) { queue.slots[oldest].keep = 0; keep_pending = 0; }
        queue.frames++;
        shown_size = queue.slots[oldest].buffer_size;
        memcpy(shown, queue.slots[oldest].buffer, shown_size);
        shown_mark = queue.slots[oldest].gpu_mark;
        shown_slot = oldest; shown_left = 0;
        for (int i = 0; i < SLOTS; i++) shown_left += queue.slots[i].state == QUEUED;   /* (SSBU_LAT_TRACE: still queued behind it) */
    }
    return oldest;
}

/* Shown outside the queue's lock: a present can wait for the graphics card (frames behind), and
 * meanwhile the game queues its next frame and goes on with the one after. */
static LONG64 show_waited;   /* (low_latency: the last show's wait for the card, in performance-counter ticks) */
static void show_held(int hold);
static void show(void) { show_held(0); }
static void show_held(int hold) {   /* (hold: the buffer event is left to ll_release_held) */
    LARGE_INTEGER w0, w1;
    QueryPerformanceCounter(&w0);
    gpu_queue_wait(shown_mark);   /* the frame drawn: what was submitted before it was queued has run */
    QueryPerformanceCounter(&w1);
    show_waited = w1.QuadPart - w0.QuadPart;
    if (report_draws) input_seq_presented(gpu_queue_draws(shown_mark));
    double p0 = lat_tf ? lat_ms() : 0;
    extern volatile int gpu_lat_shown_known; extern volatile u32 gpu_lat_shown_tick;
    gpu_lat_shown_known = 0;
    present_frame(shown, shown_size);
    test_fight_presented();
    { void perf_frame_shown(void); perf_frame_shown(); }   /* (debug_perf_session.c: the session's summary) */
    if (lat_tf) lat_line("S %.3f %.3f %llu %lld %u %u %d %d %d\n", p0, lat_ms(), (unsigned long long)queue.frames, test_fight_frame,
                         vi_lat_tick(), gpu_lat_shown_tick, gpu_lat_shown_known, shown_left, shown_slot);
    if (!hold) {
        kernel_signal_event(queue.buffer_event);
        WakeAllConditionVariable(&queue.freed);
    }
    if (lat_tf) { AcquireSRWLockExclusive(&lat_lock); fflush(lat_tf); ReleaseSRWLockExclusive(&lat_lock); }   /* (after the game has its buffer) */
}

/* SSBU_SPEED (docs/TESTING-RUNS.md): no clock of refreshes. Each frame the game queues is shown
 * at its time - n x 60 a second, or at once when uncapped - and makes exactly one refresh, so
 * the game counts one refresh per frame shown however fast this PC is. With nothing queued there
 * is no refresh, however long that lasts (a load, a shader compile): the game would count one as
 * a dropped frame and run an extra logic frame. ssbu-recomp ran no vsync thread at all in this
 * mode and the game still booted to a fight (ssbu-recomp/tests/DEBUG_MODE.md). Meanwhile the
 * loop only wakes to write the second's line. */
static void speed_loop(void) {
    u64 frames = 0, second = GetTickCount64();
    for (;;) {
        queue_lock();
        int queued = 0;
        for (;;) {
            for (int i = 0; i < SLOTS && !queued; i++) queued = queue.slots[i].state == QUEUED;
            u64 waited = GetTickCount64() - second;
            if (queued || waited >= 1000) break;
            queue_holder = 0;   /* (asleep, not holding it) */
            SleepConditionVariableSRW(&queue.queued, &queue.lock, (DWORD)(1000 - waited), 0);
            queue_held_since = GetTickCount64();
            queue_holder = GetCurrentThreadId();
        }
        queue_unlock();
        if (queued) {
            display_speed_tick();   /* (only this thread takes a queued buffer: it is still there) */
            queue_lock();
            int oldest = take_oldest();
            queue_unlock();
            if (oldest >= 0) {
                show();
                frames++;
                kernel_signal_event(queue.vsync_event);   /* the frame's one refresh */
            }
        }
        u64 now = GetTickCount64();
        if (now - second >= 1000) {
            fprintf(stderr, "[display] speed: %llu frames shown in the last %.2f s (%.0f a second)\n", (unsigned long long)frames,
                    (now - second) / 1000.0, frames * 1000.0 / (double)(now - second));
            frames = 0;
            second = now;
        }
    }
}

/* (rollback: hle_rb_core.c) A frame of a catch-up after a load is drawn and not shown: the GPU
 * waited for (timed, for the rollback profile), the buffer given back. */
static void show_fast(void) {
    LARGE_INTEGER g0, g1;
    QueryPerformanceCounter(&g0);
    gpu_queue_wait(shown_mark);
    QueryPerformanceCounter(&g1);
    rb_vsync_gpu_wait_qpc += (u64)(g1.QuadPart - g0.QuadPart);
    rb_vsync_gpu_waits++;
    kernel_signal_event(queue.buffer_event);
    WakeAllConditionVariable(&queue.freed);
}

/* ---- low_latency (display.ini; ssbu-recomp's latency = low) -----------------------------
 * The game starts a frame when a buffer comes free - the one shown before, freed as the refresh shows
 * the next (SSBU_LAT_TRACE: the pad read 0.5-1 ms after the present, whatever the refresh signal did) -
 * reads the controller, draws and queues the frame, and waits for the next. Holding only the refresh
 * signal (as until 2026-11-24) changed nothing: the game read its pad at the present and queued its
 * frame before the held signal. So offline (no savestates: rb_on 0), and in a net fight (ll_hold_on), the buffer
 * shown before is held too, and both are released together (ll_release_held); SSBU_LOW_LATENCY_HOLD=0: the signal only.
 * With low_latency the signal comes later than the refresh, by what the frame doesn't need: a frame
 * period less the longest release-to-queue time of the last 64 frames and a margin for the graphics
 * card (SSBU_LOW_LATENCY_MARGIN ms, default 4). The controller is read that much closer to the
 * refresh that shows the frame. The refresh count the game reads is the same, so its logic does not
 * change. A frame that was released late and then missed its refresh (nothing queued, or the card
 * still drawing it) turns the delay off for a second. Not with SSBU_SPEED or in a rollback's catch-up. */
static LONG64 ll_freq, ll_spans[64], ll_draw_spans[64], ll_draw_at[64], ll_prev_release, ll_release, ll_margin;
static int ll_next, ll_count, ll_draw_next, ll_draw_count, ll_backoff, ll_delayed;
static volatile LONG64 ll_late_frames, ll_delayed_frames, ll_delay_sum, ll_undrawn_frames;   /* (undrawn: of the late ones, a picture not drawn yet) */
/* (kernel.c) the refreshes the game sees in a 60 Hz frame: display_tick_mult as the vsync thread last paced it, for
 * hle_frame_rate.c, rollback's fixed clock and its pads' sampling numbers */
extern volatile LONG rt_refresh_mult, rt_refresh_hz;

static LONG64 qpc_now(void) { LARGE_INTEGER t; QueryPerformanceCounter(&t); return t.QuadPart; }

/* ---- the GPU's time per frame shown (display.h: gpu_frame_time_push) --------------------------------------------
 * Measuring only (input-lag plan, section 5: low_latency's margin made adaptive later needs the card's real time, and
 * the only "drawn" mark here, gpu_queue's, is the CPU-side translation). The renderers time each presented frame's GPU
 * work with timestamp queries - Direct3D 11 from the first command after the previous present to the present, Vulkan
 * each submission's command buffer - read back a few frames later without waiting, and hand it here; the last 120
 * frames' p50 / p95 go in low_latency's once-a-minute line. Vulkan with VK_EXT_calibrated_timestamps also gives the
 * work's end on this clock: how long after its submit, and after the refresh before that submit, the card finished.
 * SSBU_GPU_TIMESTAMPS=0: none. */
#define GFT_N 120
static SRWLOCK gft_lock = SRWLOCK_INIT;
static double gft_work[GFT_N], gft_tail[GFT_N], gft_after[GFT_N], gft_last = -1;
static int gft_count, gft_next, gft_ntail, gft_nafter;   /* (gft_tail / gft_after: their own rings, only calibrated frames) */
static int gft_tail_next, gft_after_next;
static LONG64 gft_refresh[16];   /* (the vsync thread's last refreshes, for gft_after) */
static int gft_refresh_next;
static u64 gft_total;
int gpu_timestamps_on(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_GPU_TIMESTAMPS"); on = !(e && *e && atoi(e) == 0); }
    return on;
}
static void gft_refreshed(LONG64 at) {
    AcquireSRWLockExclusive(&gft_lock);
    gft_refresh[gft_refresh_next] = at; gft_refresh_next = (gft_refresh_next + 1) % 16;
    ReleaseSRWLockExclusive(&gft_lock);
}
void gpu_frame_time_push(double work_ms, long long submit_qpc, long long end_qpc) {
    static LONG64 freq;
    if (!freq) { LARGE_INTEGER f; QueryPerformanceFrequency(&f); freq = f.QuadPart; }
    if (!(work_ms >= 0) || work_ms > 10000) return;
    AcquireSRWLockExclusive(&gft_lock);
    gft_last = work_ms;
    gft_work[gft_next] = work_ms; gft_next = (gft_next + 1) % GFT_N;
    if (gft_count < GFT_N) gft_count++;
    gft_total++;
    if (end_qpc && submit_qpc) {
        gft_tail[gft_tail_next] = (double)(end_qpc - submit_qpc) * 1000.0 / (double)freq; gft_tail_next = (gft_tail_next + 1) % GFT_N;
        if (gft_ntail < GFT_N) gft_ntail++;
        LONG64 at = 0;   /* (the last refresh at or before the submit: the vsync thread's present comes just after it) */
        for (int i = 0; i < 16; i++) if (gft_refresh[i] && gft_refresh[i] <= submit_qpc && gft_refresh[i] > at) at = gft_refresh[i];
        if (at && submit_qpc - at < freq / 10) {
            gft_after[gft_after_next] = (double)(end_qpc - at) * 1000.0 / (double)freq; gft_after_next = (gft_after_next + 1) % GFT_N;
            if (gft_nafter < GFT_N) gft_nafter++;
        }
    }
    ReleaseSRWLockExclusive(&gft_lock);
}
double gpu_frame_ms_last(void) {
    AcquireSRWLockShared(&gft_lock);
    double v = gft_last;
    ReleaseSRWLockShared(&gft_lock);
    return v;
}
static int gft_cmp(const void *a, const void *b) { double x = *(const double *)a, y = *(const double *)b; return x < y ? -1 : x > y; }
static int gft_pct(const double *ring, int n, double *p50, double *p95) {   /* (under the lock) */
    double v[GFT_N];
    if (n <= 0) { *p50 = *p95 = 0; return 0; }
    memcpy(v, ring, sizeof *v * (size_t)n);
    qsort(v, (size_t)n, sizeof *v, gft_cmp);
    *p50 = v[(n - 1) / 2];
    *p95 = v[(int)((n - 1) * 0.95 + 0.5)];
    return n;
}
int gpu_frame_ms_stats(double *p50, double *p95) {
    AcquireSRWLockShared(&gft_lock);
    int n = gft_pct(gft_work, gft_count, p50, p95);
    ReleaseSRWLockShared(&gft_lock);
    return n;
}
static void gft_say(void) {   /* (low_latency's once-a-minute line) */
    if (!gpu_timestamps_on()) return;
    double w50, w95, t50, t95, a50, a95;
    AcquireSRWLockShared(&gft_lock);
    int n = gft_pct(gft_work, gft_count, &w50, &w95), nt = gft_pct(gft_tail, gft_ntail, &t50, &t95), na = gft_pct(gft_after, gft_nafter, &a50, &a95);
    u64 total = gft_total;
    ReleaseSRWLockShared(&gft_lock);
    if (!n) { fprintf(stderr, "[display] low_latency: GPU time per frame: none measured yet\n"); return; }
    char end[200] = "its end: not on this clock (no calibrated timestamps)";
    if (nt) snprintf(end, sizeof end, "its end %.2f / %.2f ms after the submit, %.2f / %.2f ms after the refresh before its submit (%d frames)",
                     t50, t95, a50, a95, na);
    fprintf(stderr, "[display] low_latency: GPU time per frame p50 %.2f ms, p95 %.2f ms (last %d frames, %llu timed); %s\n",
            w50, w95, n, (unsigned long long)total, end);
}

/* Rollback (net fights, where the hold is on with savestates): a catch-up starts after the release (at the wait for the
 * buffer, or the safe point) and its last picture must still be queued before the refresh. The time from the release
 * before its load (vi_rb_load: ll_rb_from) to the queue of that last picture (ll_rb_kept) is kept for
 * SSBU_LOW_LATENCY_RB_MS (10 s) beside the last 64 frames' spans: a rollback is rarer than one in 64 frames, and the
 * next one must fit too. One that overran the refresh is kept as more than a period: no hold for those 10 s. The
 * catch-up's own queues are not frames' spans. */
static LONG64 ll_rb_spans[16], ll_rb_at[16], ll_rb_from;
static int ll_rb_next;
static void ll_queued(void) {   /* (QUEUE_BUFFER, under the queue's lock) */
    if (rb_fast > 0 || !ll_release) return;   /* (a catch-up's frame: ll_rb_kept) */
    ll_spans[ll_next] = qpc_now() - ll_release;
    ll_next = (ll_next + 1) % 64;
    if (ll_count < 64) ll_count++;
    ll_release = 0;
}
static void ll_rb_kept(void) {   /* (QUEUE_BUFFER, under the queue's lock: a catch-up's last picture, the one shown) */
    if (!ll_rb_from) return;
    LONG64 now = qpc_now();
    ll_rb_spans[ll_rb_next] = now - ll_rb_from; ll_rb_at[ll_rb_next] = now; ll_rb_next = (ll_rb_next + 1) % 16;
    ll_rb_from = 0;
}

static LONG64 ll_delay(void) {   /* ticks to hold the signal past the refresh */
    if (!ll_freq) {
        LARGE_INTEGER f;
        QueryPerformanceFrequency(&f);
        ll_freq = f.QuadPart;
        const char *m = getenv("SSBU_LOW_LATENCY_MARGIN");
        ll_margin = (LONG64)((m && atof(m) >= 0 ? atof(m) : 4.0) * ll_freq / 1000);
        if (display_low_latency()) fprintf(stderr, "[display] low_latency: the game starts each frame as late as it can (margin %.1f ms)\n", (double)ll_margin * 1000 / ll_freq);
    }
    if (!display_low_latency() || speed_mode || ll_count < 16) return 0;
    /* (vrr: the present IS the refresh, so a start moved by a varying amount - which is what this delay is - shows as a
     * varying refresh interval. Frames start at the refresh instead, evenly spaced, which is what the display needs.) */
    if (display_pacing_vrr()) return 0;
    if (ll_backoff > 0) { ll_backoff--; return 0; }
    LONG64 most = 0;
    for (int i = 0; i < ll_count; i++) if (ll_spans[i] > most) most = ll_spans[i];
    {   /* (the draw spans of the last second only: a stall's span - a shader compile - would otherwise stay the maximum
         * while no new sample comes, the game a picture or two ahead, and keep the hold off) */
        LONG64 now = qpc_now();
        for (int i = 0; i < ll_draw_count; i++) if (now - ll_draw_at[i] < ll_freq && ll_draw_spans[i] > most) most = ll_draw_spans[i];
    }
    {   static LONG64 keep = -1;   /* (the rollbacks' spans: see ll_queued) */
        if (keep < 0) {
            const char *e = getenv("SSBU_LOW_LATENCY_RB_MS");
            double ms = e && *e ? atof(e) : 10000.0;
            if (!(ms >= 0)) ms = 10000.0;
            if (ms > 600000.0) ms = 600000.0;   /* (10 minutes at most: no overflow of the ticks) */
            keep = (LONG64)(ms * ll_freq / 1000);
        }
        LONG64 now = qpc_now();
        queue_lock();
        for (int i = 0; i < 16; i++) if (ll_rb_at[i] && now - ll_rb_at[i] < keep && ll_rb_spans[i] > most) most = ll_rb_spans[i];
        queue_unlock();
    }
    LONG64 d = ll_freq / (LONG64)rt_refresh_hz - most - ll_margin;   /* (a refresh's period: frame_rate's) */
    return d > ll_freq / 2000 ? d : 0;   /* (under half a millisecond: not worth it) */
}

extern int rb_on;   /* (hle_rb_core.c: rollback netplay or run-ahead, fixed at boot) */
/* With savestates on (rb_on) the hold is taken only in a fight of net mode (rb_net_fight_now: Online, a relay's, a direct
 * link's; not run-ahead, not the menus): a rollback's save and load see a held buffer as free (vi_rb_save, vi_rb_load), and
 * the frames a catch-up runs again are never held (the refresh showing its kept last picture may be: ll_rb_kept times it).
 * SSBU_LOW_LATENCY_HOLD_NET=0: online, the signal only (the rollbacks' timing still shortens it). */
static int ll_hold_on(void) {
    static int v = -1, net = -1, said = -1;
    if (v < 0) {
        const char *e = getenv("SSBU_LOW_LATENCY_HOLD"), *n = getenv("SSBU_LOW_LATENCY_HOLD_NET");
        v = !(e && *e == '0');
        net = !(n && *n == '0');
    }
    int rb_net_fight_now(void);   /* (hle_rb_core.c) */
    int now = v && (!rb_on || (net && rb_net_fight_now()));
    if (now != said) {   /* (said at the first refresh, and at each change: a net fight's start and end) */
        said = now;
        fprintf(stderr, "[display] low_latency: %s\n", now ? (rb_on ? "the game's next frame starts at the held signal (its buffer held too; a net fight)"
                                                                : "the game's next frame starts at the held signal (its buffer held too)")
                                                      : !v ? "the signal only (SSBU_LOW_LATENCY_HOLD=0)"
                                                      : !net ? "the signal only (savestates on; SSBU_LOW_LATENCY_HOLD_NET=0)"
                                                      : "the signal only (savestates on: run-ahead, or not in a net fight)");
    }
    return now;
}
static void ll_release_held(int shown_now) {   /* (the vsync thread, at the release: what show() and take_oldest left) */
    queue_lock();
    int any = ll_held != 0 || shown_now;
    for (int i = 0; i < SLOTS; i++)
        if ((ll_held >> i & 1) && queue.slots[i].state == ACQUIRED) queue.slots[i].state = FREE;
    ll_held = 0;
    if (any) WakeAllConditionVariable(&queue.freed);
    queue_unlock();
    if (any) kernel_signal_event(queue.buffer_event);
}

/* low_latency's hold vs. the game's refresh count.
 *
 * The game's frame end (FRAME_END) waits for a free buffer, then reads the refresh count and keeps it.
 * The game's vsync thread adds one to that count on every refresh signal. At the next frame end,
 * anything above kept + 1 is reported as dropped refreshes, and the game runs one extra logic frame
 * for each.
 *
 * Without the hold, the frame end gets its buffer early and reads the count well before the signal.
 * With the hold, the buffer and the signal used to be released together, so the two threads raced:
 * if the vsync thread got there first, the frame end kept a count one too high and the next frame
 * reported a drop that never happened. Offline that was about 1 frame end in 6, or ~70 logic frames
 * a second.
 *
 * So after releasing the buffer, the signal now waits until that frame end has returned, the same
 * order as without the hold. The wait is capped at 2 ms, so a frame end that isn't waiting on this
 * buffer (a load, a late frame) can't hold the refresh back for long. */
static SRWLOCK fe_lock = SRWLOCK_INIT;
static CONDITION_VARIABLE fe_done = CONDITION_VARIABLE_INIT;
static int fe_inside;   /* the game is inside its frame end */
static u64 fe_gen;      /* frame ends finished so far */
static void fe_before(Cpu *c, const u64 args[8], void *ctx) {
    (void)c; (void)args; (void)ctx;
    AcquireSRWLockExclusive(&fe_lock); fe_inside = 1; ReleaseSRWLockExclusive(&fe_lock);
}
static void fe_after(Cpu *c, const u64 args[8], void *ctx) {
    (void)c; (void)args; (void)ctx;
    AcquireSRWLockExclusive(&fe_lock); fe_inside = 0; fe_gen++; ReleaseSRWLockExclusive(&fe_lock);
    WakeAllConditionVariable(&fe_done);
}
static u64 fe_gen_now(void) {
    AcquireSRWLockShared(&fe_lock); u64 g = fe_gen; ReleaseSRWLockShared(&fe_lock);
    return g;
}
static u64 fe_waits, fe_timeouts;
static void fe_wait_past(u64 gen) {   /* vsync thread, right after the release */
    ULONGLONG until = GetTickCount64() + 2;
    AcquireSRWLockExclusive(&fe_lock);
    if (fe_inside && fe_gen == gen) {   /* not inside: its next frame end reads the count after this signal anyway, as without the hold */
        fe_waits++;
        while (fe_gen == gen) {
            ULONGLONG now = GetTickCount64();
            if (now >= until || !SleepConditionVariableSRW(&fe_done, &fe_lock, (DWORD)(until - now), 0)) {
                if (fe_gen == gen) fe_timeouts++;
                break;
            }
        }
    }
    ReleaseSRWLockExclusive(&fe_lock);
}

static void ll_wait_until(LONG64 at) {
    for (;;) {
        LONG64 left = at - qpc_now();
        if (left <= 0) return;
        LONG64 ms = left * 1000 / ll_freq;
        if (ms >= 2) Sleep((DWORD)(ms - 1)); else SwitchToThread();
    }
}

/* ---- motion replay (2026-12-22; display.ini's motion_replay, gpu_vk.c) -------------------------------------------------
 * The game is given one refresh in frame_rate's m a 60 Hz frame - 60 passes a second, a logic frame each at its own step
 * (hle_frame_rate.c) - and the refreshes between show its last picture run again on the card, its moving parts blended k / m
 * of a game pass on (gpu_vk.c's copies of it, 1 to m - 1). The 60 Hz frames are every m-th refresh (rp_phase 0): the
 * game's refresh signal, and its next picture shown - or, late, at the first refresh of that 60 Hz frame it is there; one
 * a 60 Hz frame at most. The refreshes after it show its pictures between, each run a refresh before its showing
 * (gfx_replay_show); a refresh with nothing new keeps the picture before.
 * The game's pace is its buffers: it starts a pass when one comes free (2026-12-22, the first build: the next picture shown
 * whenever two were queued - a buffer free nearly every refresh, 140 passes a second, the fight at 2.3 times its speed).
 * Here the buffer a picture replaces is held, and the one held since the picture before freed: the game draws one
 * picture ahead, no more (with all three of its buffers it would queue two, each waiting a 60 Hz frame). And the order
 * of low_latency's hold (fe_wait_past, above): the buffer freed, the game's frame end past, then the refresh signal - a
 * frame end that read the count after the signal would report a refresh missed and run a logic frame more. */
volatile int gpu_replay_on;   /* (gpu_queue.c, gpu_vk.c, hle_frame_rate.c) motion replay now */
static int vi_replay_now(void) {
    int display_motion_replay(void), display_motion(void), display_frame_preview(void), game_fight_on(void), net_match_now(void),
        frame_rate_fighters_on(void), gpu_threaded(void);
    LONG m = rt_refresh_mult;
    if (!display_motion_replay() || m <= 1 || m > 8 || rt_refresh_hz != 60 * m || !display_motion() || display_motion() == 3 || display_frame_preview() || rt_frame_preview || speed_mode || rb_fast > 0)
        return 0;
    if (!gfx_replay_supported() || gpu_threaded() != 1) return 0;
    return (game_fight_on() || frame_rate_fighters_on()) && !net_match_now();   /* (offline fights, a stage's intro too) */
}
static int rp_phase, rp_cur_n, rp_next_k, rp_cur_has, rp_game_shown;
static u64 rp_cur_mark;
static long long rps_game, rps_raw, rps_between, rps_repeat, rps_dropped, rps_late, rps_freed, rps_none;
static u64 rps_said;
/* (the game's buffers in `mask` held - shown before, kept from the game - free again: its next pass may start) */
static void rp_free_held(u64 mask) {
    queue_lock();
    int any = 0;
    for (int i = 0; i < SLOTS; i++)
        if ((mask >> i & 1) && (ll_held >> i & 1)) {
            ll_held &= ~(1ull << i);
            if (queue.slots[i].state == ACQUIRED) { queue.slots[i].state = FREE; any = 1; }
        }
    if (any) WakeAllConditionVariable(&queue.freed);
    queue_unlock();
    if (any) { kernel_signal_event(queue.buffer_event); rps_freed++; }
}
static void vi_replay_refresh(void) {
    LONG m = rt_refresh_mult;
    int tick = rp_phase == 0;   /* (a 60 Hz frame begins: the game's refresh) */
    rp_phase = m > 0 ? (rp_phase + 1) % (int)m : 0;
    if (tick) rp_game_shown = 0;
    u64 gen = tick ? fe_gen_now() : 0;   /* (read before anything is freed: the frame end it lets finish counts after) */
    queue_lock();
    int oldest = -1, nq = 0;
    for (int i = 0; i < SLOTS; i++)
        if (queue.slots[i].state == QUEUED) { nq++; if (oldest < 0 || queue.slots[i].queued_at < queue.slots[oldest].queued_at) oldest = i; }
    u64 omark = oldest >= 0 ? queue.slots[oldest].gpu_mark : 0;
    queue_unlock();
    int gpu_replay_ended(u64 mark);   /* (gpu_queue.c: its work handed to the renderer, pictures between and all) */
    int left = rp_cur_has && rp_next_k <= rp_cur_n;
    int ready = !rp_game_shown && oldest >= 0 && gpu_replay_ended(omark);
    int shown_game = 0;
    if (ready) {   /* the game's next picture (one a 60 Hz frame) */
        queue_lock();
        u64 older = ll_held;            /* (held since the picture before) */
        int got = take_oldest_held(1);  /* (the one it replaces held now) */
        if (got >= 0) older &= ~(1ull << got);
        queue_unlock();
        if (got >= 0) {
            if (left) rps_dropped += rp_cur_n - rp_next_k + 1;
            if (!tick) rps_late++;
            u64 tok = 0;
            int has = gfx_replay_show(shown_mark, 0, &tok);
            gpu_queue_wait(shown_mark);
            if (has) present_copy(tok);
            else { present_frame(shown, shown_size); rps_raw++; }   /* (no pictures between for it: the buffer itself) */
            test_fight_presented();
            { void perf_frame_shown(void); perf_frame_shown(); }
            rp_free_held(older);   /* (the game's next pass: the buffer held since the picture before) */
            rp_cur_mark = shown_mark; rp_cur_has = has; rp_cur_n = has ? (int)m - 1 : 0; rp_next_k = 1;
            if (rp_cur_n >= 1) gfx_replay_show(rp_cur_mark, 1, NULL);   /* (its first picture between run now: there at the next refresh) */
            rp_game_shown = 1; shown_game = 1;
            rps_game++;
        }
    }
    if (!shown_game) {
        if (left) {   /* the next picture between */
            u64 tok = 0;
            if (gfx_replay_show(rp_cur_mark, rp_next_k, &tok)) {
                present_copy(tok);
                { void perf_frame_shown(void); perf_frame_shown(); }
                rps_between++;
            }
            rp_next_k++;
            if (rp_next_k <= rp_cur_n) gfx_replay_show(rp_cur_mark, rp_next_k, NULL);
        } else rps_repeat++;   /* (nothing new: the picture shown stays a refresh longer) */
        /* (a 60 Hz frame with nothing queued - a load, a picture late - and buffers held: free, the game may be waiting for one) */
        if (tick && !nq && ll_held) { rp_free_held(ll_held); rps_none++; }
    }
    if (tick) {   /* the game's refresh: after the frame end a freed buffer let finish (low_latency's order) */
        fe_wait_past(gen);
        kernel_signal_event(queue.vsync_event);
    }
    u64 now = GetTickCount64();
    if (!rps_said) rps_said = now;
    if (now - rps_said >= 10000) {
        fprintf(stderr, "[replay] shown, the last 10 s: %lld of the game's pictures (%lld of them with no pictures between, %lld after their 60 Hz "
                        "refresh), %lld pictures between, %lld refreshes with nothing new (the picture before stayed), %lld pictures between "
                        "left out (the next picture there); the game given a buffer %lld times (%lld with nothing queued)\n",
                rps_game, rps_raw, rps_late, rps_between, rps_repeat, rps_dropped, rps_freed, rps_none);
        rps_game = rps_raw = rps_late = rps_between = rps_repeat = rps_dropped = rps_freed = rps_none = 0;
        rps_said = now;
    }
}

static DWORD WINAPI vsync_thread(LPVOID unused) {
    (void)unused;
    SetThreadDescription(GetCurrentThread(), L"vsync");
    timeBeginPeriod(1);
    if (speed_mode) speed_loop();
    for (;;) {
        /* (rollback build, M4: while rb_fast, the frames a load runs again are neither paced nor
         * shown: each is taken off the queue as soon as it is drawn, and the next refresh is now) */
        int fast = rb_fast > 0 && !keep_pending;
        double lat_tick_ms = 0;
        LONG64 refresh_at = 0;   /* (low_latency: the release is timed from the refresh, not from after SSBU_VI_READY's wait and the take) */
        if (!fast) {
            display_wait_tick();   /* the next refresh (display.ini's pacing and frame_rate) */
            refresh_at = qpc_now();
            gft_refreshed(refresh_at);
            if (lat_tf) lat_tick_ms = lat_ms();
            LONG hz = display_tick_hz();
            if (hz != rt_refresh_hz) { InterlockedExchange(&rt_refresh_hz, hz); InterlockedExchange(&rt_refresh_mult, (hz + 59) / 60); queue_lock(); ll_count = ll_next = ll_draw_count = ll_draw_next = 0; queue_unlock(); }   /* (low_latency measures again) */
        }
        if (!fast && rb_vsync_skip > 0) { InterlockedDecrement(&rb_vsync_skip); InterlockedIncrement64(&rb_vsync_skipped); ll_prev_release = 0; continue; }
        {   /* (motion replay: above) */
            int rpn = !fast && vi_replay_now();
            if (rpn != gpu_replay_on) {
                gpu_replay_on = rpn;
                rp_phase = 0; rp_cur_mark = 0; rp_cur_n = 0; rp_next_k = 1; rp_cur_has = 0; rp_game_shown = 0;
                if (!rpn) { gfx_replay_stop(); ll_release_held(0); }   /* (off: the buffers it held the game's again) */
                fprintf(stderr, "[replay] %s\n", rpn ? "the game given one refresh a 60 Hz frame; the pictures between are its last one run again"
                                                    : "the game given every refresh again");
            }
            if (rpn) { vi_replay_refresh(); continue; }
        }
        int not_drawn = !fast && vi_ready_skip();   /* (SSBU_VI_READY=1: the oldest picture is not drawn yet: show nothing new) */
        LONG64 d = fast ? 0 : ll_delay();
        int hold = d > 0 && ll_hold_on();
        queue_lock();
        int oldest = not_drawn ? -1 : take_oldest_held(hold);
        u64 draw_mark = !fast && oldest >= 0 ? ready_mark[oldest] : 0;
        /* (rollback, fast and nothing queued: wait for the game's next frame - up to 2 ms, then a refresh
         * all the same - rather than signal refreshes in a spin: thousands of them, each through the
         * kernel's lock, and the game counted them as dropped refreshes) */
        if (fast && oldest < 0) {
            queue_holder = 0;   /* (asleep, not holding it) */
            BOOL woken = SleepConditionVariableSRW(&queue.queued, &queue.lock, 2, 0);
            queue_held_since = GetTickCount64();
            queue_holder = GetCurrentThreadId();
            if (woken) { queue_unlock(); continue; }
        }
        queue_unlock();
        if (ll_prev_release && draw_mark && ll_freq && ready_on > 0) {
            i64 dq = gpu_queue_done_qpc(draw_mark);
            if (dq > ll_prev_release && dq - ll_prev_release < ll_freq) {
                ll_draw_spans[ll_draw_next] = dq - ll_prev_release;
                ll_draw_at[ll_draw_next] = dq;
                ll_draw_next = (ll_draw_next + 1) % 64;
                if (ll_draw_count < 64) ll_draw_count++;
            }
        }
        LONG64 tick = refresh_at ? refresh_at : qpc_now();
        if (oldest >= 0) {
            if (fast) show_fast();
            else {
                /* (the hold's frame queued its window texture, but the job that draws it - the first submission after the
                 * QueueBuffer, SSBU_VI_READY's mark - was still running at the refresh, so polling waited or polling was
                 * off and the buffer showed its old 3-frames-before picture. Off for a second, as for a late frame) */
                int undrawn = ll_delayed && ready_on > 0 && (!vi_slot_drawn(oldest) || vi_ready_waited > ll_freq / 1000);
                show_held(hold);
                if (ll_delayed && show_waited > ll_freq / 1000) { ll_backoff = 60; ll_late_frames++; d = 0; }   /* (the card was still drawing it) */
                else if (undrawn) { ll_backoff = 60; ll_late_frames++; ll_undrawn_frames++; d = 0; }
            }
        } else if (!fast && ll_delayed) { ll_backoff = 60; if (not_drawn) ll_undrawn_frames++; ll_late_frames++; d = 0; }   /* (released late, and not queued in time) */
        /* (d was worked out before the show: a miss seen now releases this refresh at once, as before) */
        ll_delayed = d > 0;
        if (d) { ll_wait_until(tick + d); ll_delayed_frames++; ll_delay_sum += d; }
        if (hold) {
            u64 gen = fe_gen_now();   /* read before the release, so the frame end it lets finish counts after this */
            ll_release_held(oldest >= 0);
            fe_wait_past(gen);
        }
        static u64 ll_said;
        if (display_low_latency() && !fast && GetTickCount64() - ll_said >= 60000) {
            if (ll_said) fprintf(stderr, "[display] low_latency: %lld frames started later than the refresh (%.1f ms on average), %lld missed it and turned it off for a second (%lld of them a picture not drawn yet)\n",
                                 (long long)ll_delayed_frames, ll_delayed_frames ? (double)ll_delay_sum * 1000 / ll_freq / (double)ll_delayed_frames : 0.0,
                                 (long long)ll_late_frames, (long long)ll_undrawn_frames);
            if (ll_said) gft_say();
            if (ll_said) fprintf(stderr, "[display] low_latency: the refresh signal waited for the frame end %llu times (%llu hit the 2 ms limit)\n", (unsigned long long)fe_waits, (unsigned long long)fe_timeouts);
            ll_said = GetTickCount64();
        }
        queue_lock();
        ll_release = ll_prev_release = fast ? 0 : qpc_now();
        queue_unlock();
        if (lat_tf && !fast) lat_line("R %.3f %.3f\n", lat_ms(), lat_tick_ms);   /* (the signal; the refresh it is for: low_latency's hold between) */
        kernel_signal_event(queue.vsync_event);
    }
}

static void start(void) {
    if (queue.started) return;
    queue.started = 1;
    InitializeConditionVariable(&queue.freed);
    InitializeConditionVariable(&queue.queued);
    queue.buffer_event = kernel_create_event();
    queue.vsync_event = kernel_create_event();
    if (!frame_hook_add(FRAME_HOOK_END, 1000, fe_before, fe_after, NULL))   /* innermost, so its after runs right as the frame end returns */
        fprintf(stderr, "[display] low_latency: no room for a frame-end hook, so the held refresh signal isn't ordered after the frame end\n");
    double speed = display_speed();
    speed_mode = speed != 1;
    report_draws = input_seq_on();
    lat_open();
    if (speed_mode) fprintf(stderr, "[display] SSBU_SPEED=%g: one refresh per frame shown and none without one, %s\n", speed, speed > 0 ? "paced at n x 60 a second" : "uncapped");
    CreateThread(NULL, 0, vsync_thread, NULL, 0, NULL);
}

/* (rollback build, M2) The buffer queue's slot states for a savestate. The game's memory says which
 * buffers it has dequeued and queued; after a load the queue must say the same, or the buffers it
 * forgot stay dequeued (two loads left none free: DEQUEUE_BUFFER said "would block" for good) and
 * stale queued ones are shown between new frames. The registered buffers themselves don't change. */
typedef struct ViSlot { int state; u64 queued_at, gpu_mark; } ViSlot;
static u64 vi_save_deq;   /* (the slots DEQUEUED at the last save) */
static long long vi_preview_kept, vi_preview_lost;
void *vi_rb_save(void) {
    ViSlot *s = malloc(sizeof *s * (SLOTS + 1));   /* (+1: the turn, vi_last_dq) */
    if (!s) { fprintf(stderr, "[display] a savestate of the buffer queue: out of memory, a load will leave the queue as it is\n"); return NULL; }
    queue_lock();
    for (int i = 0; i < SLOTS; i++) { s[i].state = queue.slots[i].state; s[i].queued_at = queue.slots[i].queued_at; s[i].gpu_mark = queue.slots[i].gpu_mark; }
    s[SLOTS].state = vi_last_dq; s[SLOTS].queued_at = s[SLOTS].gpu_mark = 0;
    vi_save_deq = 0;   /* (frame preview: the buffers the game holds at this save - the next load gives them back to it) */
    for (int i = 0; i < SLOTS; i++) if (s[i].state == DEQUEUED) vi_save_deq |= 1ull << i;
    /* (low_latency's hold: a slot shown before and held until the release is free for the game - its memory has it
     * neither dequeued nor queued - so a load must not bring it back as on screen) */
    for (int i = 0; i < SLOTS; i++) if ((ll_held >> i & 1) && s[i].state == ACQUIRED) s[i].state = FREE;
    queue_unlock();
    return s;
}

/* (run-ahead, hle_rb_core.c, just before its load) The load puts the buffers back as at the save, where the slot of
 * the frame shown is still the game's (DEQUEUED): a picture still queued at the load - not yet taken by the vsync
 * thread - is never shown. Waits up to wait_ms (0: not at all) for the vsync thread to take it, asleep on the queue's
 * "freed" (take_oldest_held wakes it). 1: still queued at the end (the picture is lost), 0: taken or none queued. */
int vi_ra_before_load(int wait_ms, double *waited_ms) {
    if (!queue.started) return 0;
    LARGE_INTEGER f; QueryPerformanceFrequency(&f);
    LONG64 t0 = qpc_now();
    int queued;
    queue_lock();
    for (;;) {
        queued = 0;
        /* (frame preview: only a picture in a buffer the save holds for the game must be taken before the load; the
         * pictures after it stay queued through it, vi_rb_load, and are shown at their refreshes meanwhile) */
        for (int i = 0; i < SLOTS; i++) if (queue.slots[i].state == QUEUED && (!rt_frame_preview || (vi_save_deq >> i & 1))) queued = 1;
        DWORD left = (DWORD)wait_ms - (DWORD)((qpc_now() - t0) * 1000 / f.QuadPart);
        if (!queued || wait_ms <= 0 || (LONG)left <= 0) break;
        queue_holder = 0;   /* (asleep, not holding it) */
        SleepConditionVariableSRW(&queue.freed, &queue.lock, left, 0);
        queue_held_since = GetTickCount64();
        queue_holder = GetCurrentThreadId();
    }
    queue_unlock();
    if (waited_ms) *waited_ms = (double)(qpc_now() - t0) * 1000.0 / (double)f.QuadPart;
    return queued;
}

void vi_rb_load(const void *p) {
    const ViSlot *s = p;
    if (!s) return;
    queue_lock();
    if (vi_last_dq != s[SLOTS].state && (++vi_order_loads <= 4 || vi_order_loads % 100 == 0))
        fprintf(stderr, "[display] a load put the buffers' turn back: after %d, was after %d (%lld times so far)\n", s[SLOTS].state, vi_last_dq, vi_order_loads);
    vi_last_dq = s[SLOTS].state;   /* (the turn as at the save: the frames run again take the buffers they had) */
    vi_prev_dq = -1;
    /* (round 6) The slot on screen now. The catch-up needs every slot free, to give its frames the slots of their first
     * pass (rb_dequeue_pick), so the one on screen is let go below with the queued ones. But it stayed free after the
     * catch-up: the first real frame after a rollback found a buffer at once, did not wait for the display, and the
     * frame after it ran straight on in the same refresh (its save too): a rollback's frame and the next one back to
     * back, 28-31 ms of work with no wait in between, where the first pass had a wait. Now the first DequeueBuffer after
     * the catch-up takes that slot as on screen again, if no picture was shown meanwhile and it is still free: the queue
     * is then as on the first pass (one in the game's hands, the catch-up's last picture queued, one on screen), and the
     * game waits for the refresh as in any frame. SSBU_RB_VI_REACQ=0: as before. */
    static int reacq_on = -1;
    if (reacq_on < 0) { const char *e = getenv("SSBU_RB_VI_REACQ"); reacq_on = e && *e ? atoi(e) : 1; }   /* (on by default since v0.5.0, round 7) */
    int on_screen = -1;
    for (int i = 0; i < SLOTS; i++) if (queue.slots[i].state == ACQUIRED && !(ll_held >> i & 1)) on_screen = i;
    ll_held = 0;   /* (low_latency's hold: what it held is let go with the load's states; the release finds nothing to free) */
    if (rb_vi_catchup()) ll_rb_from = ll_release ? ll_release : qpc_now();   /* (low_latency: the catch-up timed from the release before it, ll_rb_kept) */
    vi_reacq = reacq_on && rb_vi_catchup() ? on_screen : -1;
    if (rt_frame_preview && !rb_vi_catchup()) {
        /* (SSBU_FRAME_PREVIEW, 2026-12-04: run-ahead's load after the in-between pictures. As the save had it, the
         * pictures queued since would be dropped, so the load had to wait for every one to be shown: the cycle - the
         * real frame, its save, the pictures, the load - then missed refreshes (a picture every 13 ms at 120). Now the
         * buffers the save held for the game go back to it; every other buffer keeps its state now - a picture still
         * queued is shown at its refresh, one on screen stays - and only what the game took since the save (its
         * dequeued buffers) is free again. The game's memory has those buffers free: the queue does not hand one out
         * while it is queued or shown (DEQUEUE_BUFFER).) */
        for (int i = 0; i < SLOTS; i++) {
            int now = queue.slots[i].state;
            if (s[i].state == DEQUEUED) {
                if (now == QUEUED) vi_preview_lost++;
                queue.slots[i].state = DEQUEUED; queue.slots[i].queued_at = s[i].queued_at; queue.slots[i].gpu_mark = s[i].gpu_mark;
            } else if (now == QUEUED || now == ACQUIRED) {
                if (now == QUEUED) vi_preview_kept++;
            } else queue.slots[i].state = FREE;
            queue.slots[i].keep = 0;
        }
        if (vi_preview_kept && (vi_preview_kept == 1 || vi_preview_kept % 3600 == 0))
            fprintf(stderr, "[display] frame preview: %lld pictures kept queued through a load, %lld lost\n", vi_preview_kept, vi_preview_lost);
    } else
    for (int i = 0; i < SLOTS; i++) { queue.slots[i].state = s[i].state; queue.slots[i].queued_at = s[i].queued_at; queue.slots[i].gpu_mark = s[i].gpu_mark; queue.slots[i].keep = 0; }
    keep_pending = 0;
    if (ready_on > 0) { for (int i = 0; i < SLOTS; i++) ready_mark[i] = 1; ready_last_q = -1; }
    if (ready_on > 0) ready_grace = 8;   /* (SSBU_VI_READY: what the save had queued was drawn long ago) */
    /* (a rollback's load: the frames the save had queued, and the one shown, were shown on the first pass. Let
     * go now - a catch-up presents nothing - rather than left queued: their slots were free again for the
     * catch-up's frames on the first pass, and the oldest of them was shown after the catch-up, a picture
     * from before the rollback. No refreshes for them: the game counted those as late frames and ran extra.) */
    if (rb_vi_catchup())
        for (int i = 0; i < SLOTS; i++) if (queue.slots[i].state == QUEUED || queue.slots[i].state == ACQUIRED) queue.slots[i].state = FREE;
    queue_unlock();
    if (queue.started) { kernel_signal_event(queue.buffer_event); WakeAllConditionVariable(&queue.freed); }
}

/* ---- parcels --------------------------------------------------------------------- */
/* A flattened parcel: { u32 data size, data offset, objects size, objects offset } + data. */
typedef struct In { const u8 *d; u32 size, pos; } In;
typedef struct Out { u8 d[0x800]; u32 size; } Out;

static u32 rd32(In *p) { u32 v = 0; if (p->pos + 4 <= p->size) memcpy(&v, p->d + p->pos, 4); p->pos += 4; return v; }
static void skip_token(In *p) {   /* strict-mode policy, then the interface name as String16 */
    rd32(p);
    i32 len = (i32)rd32(p);
    if (len > 0) p->pos += ((u32)(len + 1) * 2 + 3) & ~3u;
}
static void wr(Out *o, const void *v, u32 n) { memcpy(o->d + o->size, v, n); o->size += (n + 3) & ~3u; }
static void w32(Out *o, u32 v) { wr(o, &v, 4); }

static u32 parcel_out(Out *o, u64 dst, u64 cap) {
    u32 total = 16 + o->size;
    if (!dst || total > cap) return 0;
    u32 h[4] = {o->size, 16, 0, 16 + o->size};
    memcpy(P(void, dst), h, 16);
    memcpy(P(void, dst + 16), o->d, o->size);
    return total;
}

static void queue_output(Out *o) {   /* QueueBufferOutput: width, height, transform hint, pending */
    u32 pending = 0;
    for (int i = 0; i < SLOTS; i++) pending += queue.slots[i].state == QUEUED;
    w32(o, WIDTH); w32(o, HEIGHT); w32(o, 0); w32(o, pending);
}

static void transact(u32 code, In *in, Out *out, Cpu *c) {
    int fast_freed = 0;   /* (rollback build: a frame of a catch-up queued, freed at once) */
    (void)c;
    skip_token(in);
    queue_lock();
    switch (code) {
    case CONNECT:
        queue_output(out);
        w32(out, 0);
        kernel_signal_event(queue.buffer_event);
        break;
    case DISCONNECT: case SET_BUFFER_COUNT: case ALLOCATE_BUFFERS:
        w32(out, 0);
        break;
    case SET_PREALLOCATED_BUFFER: {
        u32 slot = rd32(in);
        if (slot < SLOTS) {
            Slot *s = &queue.slots[slot];
            s->buffer_size = in->size - in->pos < sizeof s->buffer ? in->size - in->pos : (u32)sizeof s->buffer;
            memcpy(s->buffer, in->d + in->pos, s->buffer_size);
            s->has_buffer = s->buffer_size >= 4 && *(u32 *)s->buffer != 0;
            s->state = FREE;
            vi_last_dq = vi_prev_dq = -1;   /* (the turn starts again from the lowest free one) */
            kernel_signal_event(queue.buffer_event);   /* a buffer is available */
        }
        w32(out, 0);
        break;
    }
    case REQUEST_BUFFER: {   /* the buffer exactly as it was registered */
        u32 slot = rd32(in);
        if (slot < SLOTS && queue.slots[slot].has_buffer) wr(out, queue.slots[slot].buffer, queue.slots[slot].buffer_size);
        else w32(out, 0);
        w32(out, 0);
        break;
    }
    case DEQUEUE_BUFFER: {   /* never blocks: "would block" sends the client back to the event */
        int slot = -1;
        u64 freemask = 0;
        if (vi_reacq >= 0 && rb_fast <= 0) {   /* (the first real frame after a catch-up: see vi_rb_load) */
            if (queue.slots[vi_reacq].has_buffer && queue.slots[vi_reacq].state == FREE) queue.slots[vi_reacq].state = ACQUIRED;
            vi_reacq = -1;
        }
        for (int i = 0; i < SLOTS; i++)
            if (queue.slots[i].has_buffer && queue.slots[i].state == FREE) { freemask |= 1ull << i; if (slot < 0) slot = i; }
        slot = vi_turn_pick(freemask, slot);   /* (in turn: see vi_last_dq) */
        /* (round 4, SSBU_VI_DEQUEUE_WAIT_MS=<ms>, 2 by default since OpenSmash runtime round 3, 0: off: with no free buffer the answer was "would block" at
         * once, and the buffer event stays signalled, so the game's main thread asked again some 3200 times a frame -
         * 8-9 ms of every frame at full speed on one core, measured by the rollback bench. With a wait, the call sleeps
         * here until a buffer comes free, at most that long, and only then says "would block": the same buffer at the
         * same moment, the core left to the workers and the GPU's threads meanwhile. OpenSmash runtime round 2, BF offline
         * ABBA: the main thread's CPU 16.4 -> 3.6 ms a frame, frame times and late frames unchanged; two IDENTICAL stress
         * pairs, -7..-10 ms of process CPU a frame in a rollback match.) */
        static int wait_ms = -1;
        if (wait_ms < 0) { const char *e = getenv("SSBU_VI_DEQUEUE_WAIT_MS"); wait_ms = e && *e ? (atoi(e) > 0 ? atoi(e) : 0) : 2; if (wait_ms > 20) wait_ms = 20; }
        if (slot < 0 && wait_ms > 0) {
            extern void (*kernel_pace_hook)(int phase);
            if (kernel_pace_hook) kernel_pace_hook(2);   /* (the bench: the wait for the display begins here) */
            SleepConditionVariableSRW(&queue.freed, &queue.lock, (DWORD)wait_ms, 0);
            freemask = 0; slot = -1;
            for (int i = 0; i < SLOTS; i++)
                if (queue.slots[i].has_buffer && queue.slots[i].state == FREE) { freemask |= 1ull << i; if (slot < 0) slot = i; }
            slot = vi_turn_pick(freemask, slot);
        }
        if (slot >= 0) slot = rb_dequeue_pick(freemask, slot);   /* (a catch-up's frame: its first pass's slot) */
        if (slot >= 0) { vi_prev_dq = vi_last_dq; vi_last_dq = slot; }
        {   /* (the rollback bench: the game waits for a buffer from the first "would block" to the next buffer handed out) */
            extern void (*kernel_pace_hook)(int phase);
            if (kernel_pace_hook) kernel_pace_hook(slot < 0 ? 2 : 3);
        }
#if defined(_WIN32) || defined(__APPLE__)
        {   extern volatile LONG rb_vi_point; extern volatile LONG rb_fast;   /* (hle_rb_core.c rb_wait_point, called once this request is answered) */
            if (rb_fast <= 0) rb_vi_point = slot < 0 ? 2 : 1; }
#endif
        if (slot < 0) {
            w32(out, 0xFFFFFFFF);
            w32(out, 0);
            w32(out, (u32)-11);
            break;
        }
        queue.slots[slot].state = DEQUEUED;
        w32(out, (u32)slot);
        w32(out, 1);                       /* a fence follows: flattened, 0x24 bytes, no file descriptors */
        w32(out, 0x24); w32(out, 0);
        u8 fence[0x24] = {0};              /* no fences: the buffer is free now */
        wr(out, fence, sizeof fence);
        w32(out, 0);
        break;
    }
    case QUEUE_BUFFER: {
        u32 slot = rd32(in);
        if (slot < SLOTS) {
            queue.slots[slot].state = QUEUED;
            queue.slots[slot].queued_at = rt_now_ns();
            ll_queued();
            if (lat_tf && rb_fast <= 0) { int game_fight_on(void); extern volatile int lat_draw_entry;   /* (hle_latency.c) */
                          lat_line("Q %.3f %u %d %u %d\n", lat_ms(), vi_lat_tick(), game_fight_on(), slot, lat_draw_entry); }
            queue.slots[slot].gpu_mark = gpu_queue_mark();
            {   int interp_probe_on(void); void interp_probe_frame(u64 mark, u32 ticks);
                /* (SSBU_INTERP_PROBE, gpu_interp_probe.c: the picture's submissions, and the logic frames its pass ran) */
                if (interp_probe_on() == 1) interp_probe_frame(queue.slots[slot].gpu_mark, *P(u32, 0x710523d000ull));
                void motion_frame(u64 mark);   /* (gpu_motion.c: the same, for display.ini's motion) */
                motion_frame(queue.slots[slot].gpu_mark);
                if (gpu_replay_on && rb_fast <= 0) {   /* (motion replay: the picture ended by the renderer once its work has run) */
                    void gpu_replay_frame(u64 mark, u64 guest, int n);
                    u64 rg = 0;
                    if (!present_buffer_guest(queue.slots[slot].buffer, queue.slots[slot].buffer_size, &rg)) rg = 0;
                    gpu_replay_frame(queue.slots[slot].gpu_mark, rg, (int)rt_refresh_mult - 1);
                } }
            vi_ready_queued((int)slot);
            /* (rollback build, M4: a frame of a catch-up is not shown. Freed here and the game told at
             * once - buffer free, a refresh - rather than through the vsync thread: the game's frame end
             * waited 0.9 ms a re-run frame for that round trip. SSBU_RB_QFREE=0: through the thread.) */
            static int qfree = -1;
            if (qfree < 0) { const char *e = getenv("SSBU_RB_QFREE"); qfree = !(e && *e == '0'); }
            queue.slots[slot].keep = 0;
            if (rb_fast == 1 && rb_vi_catchup()) {   /* (a catch-up's last frame: shown at the next refresh) */
                ll_rb_kept();
                queue.slots[slot].keep = 1;
                keep_pending = 1;
                WakeConditionVariable(&queue.queued);
            } else if (qfree && rb_fast > 0) {
                for (int i = 0; i < SLOTS; i++) if (queue.slots[i].state == ACQUIRED) queue.slots[i].state = FREE;
                queue.slots[slot].state = FREE;
                queue.frames++;
                fast_freed = 1;
            } else if (speed_mode || rb_fast > 0) WakeConditionVariable(&queue.queued);
        }
        queue_output(out);
        w32(out, 0);
        break;
    }
    case CANCEL_BUFFER: {
        u32 slot = rd32(in);
        if (slot < SLOTS) queue.slots[slot].state = FREE;
        if (slot < SLOTS && (int)slot == vi_last_dq) { vi_last_dq = vi_prev_dq; vi_prev_dq = -1; }   /* (given back unused: the turn as before it) */
        kernel_signal_event(queue.buffer_event);
        w32(out, 0);
        break;
    }
    case QUERY: {
        u32 what = rd32(in), value = 0;
        switch (what) {
        case 0: case 6: value = WIDTH; break;
        case 1: case 7: value = HEIGHT; break;
        case 2: value = 1; break;      /* RGBA 8888 */
        case 3: value = 1; break;      /* minimum undequeued buffers */
        case 5: value = 1; break;      /* a surface */
        }
        w32(out, value);
        w32(out, 0);
        break;
    }
    case GET_BUFFER_HISTORY:
        w32(out, 0);
        w32(out, 0);
        break;
    default:
        fprintf(stderr, "[vi] buffer queue: transaction %u not implemented\n", code);
        w32(out, 0);
    }
    queue_unlock();
    if (fast_freed) {
        kernel_signal_event(queue.buffer_event);
        WakeAllConditionVariable(&queue.freed);
        kernel_signal_event(queue.vsync_event);
    }
}

/* ---- IHOSBinderDriver ------------------------------------------------------------ */
static void binder(IpcObject *self, Ipc *ipc) {
    switch (ipc->command) {
    case 0: case 3: {   /* TransactParcel(id, code, flags) in -> out, and its "auto" variant */
        u32 code = ipc_u32(ipc, 4);
        u64 in_size, out_size;
        u64 in_addr = ipc_in_buffer(ipc, 0, &in_size), out_addr = ipc_out_buffer(ipc, 0, &out_size);
        In in = {0};
        if (in_addr && in_size >= 16) {
            const u32 *h = P(u32, in_addr);
            in.d = P(u8, in_addr + h[1]);
            in.size = h[0];
        }
        Out out = {0};
        transact(code, &in, &out, ipc->cpu);
        ipc_wrote(ipc, 0, parcel_out(&out, out_addr, out_size));
        return;
    }
    case 1: return;   /* AdjustRefcount */
    case 2:           /* GetNativeHandle(id, type): the "buffer released" event */
        ipc_copy_handle(ipc, queue.buffer_event);
        return;
    }
    ipc_unknown(ipc, self);
}

/* ---- the display services -------------------------------------------------------- */
/* The parcel naming the layer's binder object: a 0x28-byte flat binder (type, process,
 * 64-bit binder id, the relay service's name) at offset 0, listed in the object table so
 * Parcel::readStrongBinder accepts it. */
static u32 native_window(u64 dst, u64 cap) {
    u32 w[10] = {2, 1, BINDER_ID, 0, 0, 0, 0, 0, 0, 0};
    memcpy(&w[6], "dispdrv", 8);
    u32 total = 16 + sizeof w + 4;
    if (!dst || cap < total) return 0;
    u32 h[4] = {sizeof w, 16, 4, 16 + sizeof w};
    memcpy(P(void, dst), h, 16);
    memcpy(P(void, dst + 16), w, sizeof w);
    st32(dst + 16 + sizeof w, 0);   /* object table: the binder is at data offset 0 */
    return total;
}

static void display_service(IpcObject *self, Ipc *ipc);

static void root(IpcObject *self, Ipc *ipc) {
    if (ipc->command <= 2) {   /* GetDisplayService, whichever root this is */
        ipc_object(ipc, ipc_new_object("vi:IApplicationDisplayService", display_service, NULL));
        return;
    }
    ipc_unknown(ipc, self);
}

static u32 native_window(u64 dst, u64 cap);

static void sub_service(IpcObject *self, Ipc *ipc) {
    switch (ipc->command) {
    case 2010: IPC_PUSH(ipc, (u64)LAYER_ID); return;   /* CreateManagedLayer */
    case 2012: {   /* CreateStrayLayer(flags, display) -> layer, native window parcel */
        u64 size, b = ipc_out_buffer(ipc, 0, &size);
        u32 n = native_window(b, size);
        ipc_wrote(ipc, 0, n);
        IPC_PUSH(ipc, (u64)LAYER_ID);
        IPC_PUSH(ipc, (u64)n);
        return;
    }
    case 3200: {   /* GetDisplayMode: width, height, refresh rate, mode */
        u32 mode[4] = {WIDTH, HEIGHT, 0, 0};
        f32 hz = 60.0f;
        memcpy(&mode[2], &hz, 4);
        ipc_push(ipc, mode, 16);
        return;
    }
    }
    if (ipc->command < 2000 || ipc->command >= 9000) ipc_unknown(ipc, self);
    /* the rest are layer and display property setters: accepted */
}

static void display_service(IpcObject *self, Ipc *ipc) {
    start();
    switch (ipc->command) {
    case 100: case 103:   /* GetRelayService / GetIndirectDisplayTransactionService */
        ipc_object(ipc, ipc_new_object("vi:IHOSBinderDriver", binder, NULL));
        return;
    case 101: ipc_object(ipc, ipc_new_object("vi:ISystemDisplayService", sub_service, NULL)); return;
    case 102: ipc_object(ipc, ipc_new_object("vi:IManagerDisplayService", sub_service, NULL)); return;
    case 1000: {   /* ListDisplays -> count; DisplayInfo { name[0x40]; bool; pad; u64 layers, width, height } */
        u64 size, b = ipc_out_buffer(ipc, 0, &size);
        if (b && size >= 0x60) {
            memset(P(void, b), 0, 0x60);
            memcpy(P(void, b), "Default", 8);
            st8(b + 0x40, 1);
            st64(b + 0x48, 1); st64(b + 0x50, WIDTH); st64(b + 0x58, HEIGHT);
            ipc_wrote(ipc, 0, 0x60);
        }
        IPC_PUSH(ipc, (u64)1);
        return;
    }
    case 1010: case 1011: IPC_PUSH(ipc, (u64)DISPLAY_ID); return;   /* OpenDisplay / OpenDefaultDisplay */
    case 1020: case 1101: case 2021: case 2031: case 2101: return;   /* close / enable / close layer ... */
    case 1102: IPC_PUSH(ipc, (u64)WIDTH); IPC_PUSH(ipc, (u64)HEIGHT); return;   /* GetDisplayResolution */
    case 2020: {   /* OpenLayer(name, layer, applet) -> native window parcel */
        u64 size, b = ipc_out_buffer(ipc, 0, &size);
        u32 n = native_window(b, size);
        ipc_wrote(ipc, 0, n);
        IPC_PUSH(ipc, (u64)n);
        return;
    }
    case 2030: {   /* CreateStrayLayer(flags, display) -> layer, native window parcel */
        u64 size, b = ipc_out_buffer(ipc, 0, &size);
        u32 n = native_window(b, size);
        ipc_wrote(ipc, 0, n);
        IPC_PUSH(ipc, (u64)LAYER_ID);
        IPC_PUSH(ipc, (u64)n);
        return;
    }
    case 2102: IPC_PUSH(ipc, (u64)ipc_u32(ipc, 0)); return;   /* ConvertScalingMode */
    case 5202: case 5203: ipc_copy_handle(ipc, queue.vsync_event); return;   /* GetDisplayVsyncEvent */
    }
    ipc_unknown(ipc, self);
}

IpcObject *service_vi(const char *name) {
    if (!strcmp(name, "vi:u") || !strcmp(name, "vi:s") || !strcmp(name, "vi:m"))
        return ipc_new_object(_strdup(name), root, NULL);
    return NULL;
}
