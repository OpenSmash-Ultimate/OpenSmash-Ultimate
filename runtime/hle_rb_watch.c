/* Delayed spectating: the network side (see hle_rb_watch.h). */
#define _CRT_SECURE_NO_WARNINGS
#include <windows.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "net.h"
#include "hle_rb_watch.h"

#define RBW_MSG 14                 /* type | "SPE2" | rollback's message version | kind | 0 | match key u32 */
#define RBW_BYTES 12
enum { RBW_CAN = 5, RBW_ASK = 2, RBW_NAME = 3, RBW_OFF = 4 };   /* (NAME: + the player's name, 32 bytes; "SPE2": the fighters are numbered by their sides of the ring; the test builds' "SPEC" numbered them by their places, and neither hears the other: the game's own netcode plays) */
#define RBW_NAME_BYTES (RBW_BYTES + 32)
#define WATCHERS 6
#define BLOBS 9
static SRWLOCK lock = SRWLOCK_INIT;
static struct { unsigned ip; double at, off_at; char name[33]; } can[16];   /* (off_at: it said its rollback is off) */
static struct { int len; unsigned char b[1024]; } blob[BLOBS];
static struct { int open; unsigned key; int n; unsigned ip[WATCHERS]; double sent[WATCHERS]; } set;
/* (two streams: the next fight may begin while the last one's tail is still on its way) */
typedef struct Stream { RbsHost h; int n; unsigned ip[WATCHERS]; RbsCursor c[WATCHERS]; double ended; } Stream;
static Stream st[2];
static int cur;
static RbsWatch w;
static int watching;
static unsigned host_ip;
static double heard_ms;

static double clock_ms(void) {
    static LARGE_INTEGER f;
    LARGE_INTEGER t;
    if (!f.QuadPart) QueryPerformanceFrequency(&f);
    QueryPerformanceCounter(&t);
    return (double)t.QuadPart * 1000.0 / (double)f.QuadPart;
}
int rbw_on(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_RB_SPEC"); on = !(e && *e == '0'); }
    return on;
}
/* (SSBU_RB_SPEC_LOSS=<%>, tests: that share of the stream's messages lost, both ways) */
static int lost(void) {
    static int pc = -1; static unsigned s = 0x9E3779B9u;
    if (pc < 0) { const char *e = getenv("SSBU_RB_SPEC_LOSS"); pc = e ? atoi(e) : 0; }
    if (pc <= 0) return 0;
    s ^= s << 13; s ^= s >> 17; s ^= s << 5;
    return (int)(s % 100) < pc;
}
static void control(unsigned ip, int kind, unsigned key) {
    unsigned char b[RBW_BYTES] = {RBW_MSG, 'S', 'P', 'E', '2', RBN_VERSION, (unsigned char)kind, 0, (unsigned char)key, (unsigned char)(key >> 8), (unsigned char)(key >> 16), (unsigned char)(key >> 24)};
    if (ip) net_rb_send(ip, b, RBW_BYTES);
}

/* the streams go out and the acks go back from here */
static DWORD WINAPI pump(LPVOID unused) {
    (void)unused;
    double acked = 0;
    for (int idle = 0;;) {
        Sleep(idle ? 100 : 8);   /* (nobody watches and this game watches nothing: hardly awake) */
        double now = clock_ms();
        AcquireSRWLockShared(&lock);
        idle = !watching;
        for (int s = 0; s < 2; s++) if (st[s].n && st[s].h.match && !(st[s].ended > 0 && now - st[s].ended > 60000)) idle = 0;
        ReleaseSRWLockShared(&lock);
        if (idle) continue;
        for (int s = 0; s < 2; s++) for (int i = 0; i < WATCHERS; i++) for (int k = 0; k < 16; k++) {
            unsigned char b[RBS_MSG_MAX];
            AcquireSRWLockExclusive(&lock);
            Stream *t = &st[s];
            /* (a match over: its tail for a minute at most) */
            size_t n = i < t->n && t->h.match && !(t->ended > 0 && now - t->ended > 60000) ? rbs_host_next(&t->h, &t->c[i], now, b, sizeof b) : 0;
            unsigned ip = i < t->n ? t->ip[i] : 0;
            ReleaseSRWLockExclusive(&lock);
            if (!n) break;
            if (!lost()) net_rb_send(ip, b, (u32)n);
        }
        if (now - acked >= 50) {
            unsigned char b[RBS_ACK_BYTES];
            acked = now;
            AcquireSRWLockExclusive(&lock);
            size_t n = watching ? rbs_watch_ack(&w, b, sizeof b) : 0;
            unsigned ip = host_ip;
            ReleaseSRWLockExclusive(&lock);
            if (n && !lost()) net_rb_send(ip, b, (u32)n);
        }
    }
    return 0;
}
static void pump_start(void) {
    static volatile LONG on;
    if (InterlockedExchange(&on, 1)) return;
    HANDLE h = CreateThread(NULL, 0, pump, NULL, 0, NULL);
    if (h) CloseHandle(h);
}

static void join_stream(Stream *t, unsigned ip) {   /* (locked) */
    if (!t->h.match || t->ended > 0 || t->n >= WATCHERS) return;
    for (int i = 0; i < t->n; i++) if (t->ip[i] == ip) return;
    memset(&t->c[t->n], 0, sizeof t->c[0]);
    t->ip[t->n++] = ip;
}
int rbw_sink(unsigned src, const void *data, unsigned len) {
    const unsigned char *b = data;
    if (!len || (b[0] != RBW_MSG && b[0] != RBS_MSG_PADS && b[0] != RBS_MSG_ACK)) return 0;
    double now = clock_ms();
    if (b[0] == RBW_MSG) {
        if (len == RBW_NAME_BYTES && !memcmp(b + 1, "SPE2", 4) && (b[6] == RBW_NAME || b[6] == RBW_OFF)) {
            AcquireSRWLockExclusive(&lock);
            int k = -1, old = 0;
            for (int i = 0; i < 16; i++) { if (can[i].ip == src) { k = i; break; } if (can[i].at < can[old].at) old = i; }
            if (k < 0) { k = old; can[k].ip = src; can[k].at = can[k].off_at = 0; }
            if (b[6] == RBW_OFF) can[k].off_at = now;
            for (int i = 0; i < 32; i++) { unsigned char c = b[RBW_BYTES + i]; can[k].name[i] = !c ? 0 : c >= 0x20 && c != 0x7f ? (char)c : '?'; }
            can[k].name[32] = 0;
            ReleaseSRWLockExclusive(&lock);
            return 1;
        }
        if (len != RBW_BYTES || memcmp(b + 1, "SPE2", 4) || b[5] != RBN_VERSION || !rbw_on()) return 1;
        unsigned key = b[8] | (unsigned)b[9] << 8 | (unsigned)b[10] << 16 | (unsigned)b[11] << 24;
        int answer = 0;
        AcquireSRWLockExclusive(&lock);
        int k = -1, old = 0;
        for (int i = 0; i < 16; i++) { if (can[i].ip == src) { k = i; break; } if (can[i].at < can[old].at) old = i; }
        if (k < 0) k = old;
        if (can[k].ip != src) { memset(can[k].name, 0, sizeof can[k].name); can[k].off_at = 0; }
        can[k].ip = src; can[k].at = now;
        if (b[6] == RBW_ASK && set.open && key == set.key) {
            int i = 0;
            while (i < set.n && set.ip[i] != src) i++;
            if (i == set.n && i < WATCHERS) {
                set.ip[set.n] = src; set.sent[set.n++] = 0;
                join_stream(&st[cur], src);
                fprintf(stderr, "[rbw] a game in the arena watches this match (%d now)\n", set.n);
            }
            if (i < set.n && now - set.sent[i] >= 80) { set.sent[i] = now; answer = 1; }
        }
        ReleaseSRWLockExclusive(&lock);
        for (int i = 0; answer && i < BLOBS; i++) {
            unsigned char out[1024]; int n;
            AcquireSRWLockShared(&lock);
            n = blob[i].len; memcpy(out, blob[i].b, (size_t)n);
            ReleaseSRWLockShared(&lock);
            if (n) net_rb_send(src, out, (u32)n);
        }
        return 1;
    }
    if (lost()) return 1;
    AcquireSRWLockExclusive(&lock);
    if (b[0] == RBS_MSG_ACK) {
        for (int s = 0; s < 2; s++) for (int i = 0; i < st[s].n; i++) if (st[s].ip[i] == src) rbs_host_ack(&st[s].h, &st[s].c[i], now, b, len);
    } else if (watching && src == host_ip && rbs_watch_take(&w, b, len)) heard_ms = now;
    ReleaseSRWLockExclusive(&lock);
    return 1;
}
void rbw_can_send(unsigned ip) { if (rbw_on()) control(ip, RBW_CAN, 0); }
static void name_send(unsigned ip, int kind) {
    unsigned char b[RBW_NAME_BYTES] = {RBW_MSG, 'S', 'P', 'E', '2', RBN_VERSION, (unsigned char)kind};
    const char *name = net_player_name();
    if (!ip) return;
    for (int i = 0; name && i < 32 && name[i]; i++) b[RBW_BYTES + i] = (unsigned char)name[i];
    net_rb_send(ip, b, RBW_NAME_BYTES);
}
void rbw_name_send(unsigned ip) { if (rbw_on()) name_send(ip, RBW_NAME); }   /* (for the arena's note: who can't play or watch with rollback) */
/* This game's rollback is off: it says so once a second to the games it talks to, for their arena's note. */
void rb_off_note(void);   /* (hle_rb_core.c) */
static DWORD WINAPI off_thread(LPVOID a) {
    (void)a;
    if (!net_configured()) return 0;
    for (;;) {
        u32 ips[8];
        rb_off_note();
        Sleep(500);
        rb_off_note();
        Sleep(500);
        for (int i = 0, n = net_recent_peers(ips, 8, 3000); i < n; i++) name_send(ips[i], RBW_OFF);
    }
}
/* (each frame's end, hle_online_delay.c online_search_frame: the network is started by the game's own calls, not by a constructor,
 * which runs before the settings are read) */
static volatile LONG off_here;
void rbw_off_here(void) { off_here = 1; }
void rbw_off_tick(void) { if (off_here && InterlockedExchange(&off_here, 0)) rbw_say_off(); }
void rbw_say_off(void) { HANDLE t = CreateThread(NULL, 0, off_thread, NULL, 0, NULL); if (t) CloseHandle(t); }
int rbw_off_said(unsigned ip, double within_ms) {
    int r = 0;
    double now = clock_ms();
    AcquireSRWLockShared(&lock);
    for (int i = 0; i < 16; i++) if (ip && can[i].ip == ip) r = can[i].off_at > 0 && now - can[i].off_at <= within_ms;
    ReleaseSRWLockShared(&lock);
    return r;
}
int rbw_name_of(unsigned ip, char out[33]) {
    out[0] = 0;
    AcquireSRWLockShared(&lock);
    for (int i = 0; i < 16; i++) if (ip && can[i].ip == ip) memcpy(out, can[i].name, 33);
    ReleaseSRWLockShared(&lock);
    return out[0] != 0;
}
int rbw_can_said(unsigned ip, double within_ms) {
    int r = 0;
    double now = clock_ms();
    AcquireSRWLockShared(&lock);
    for (int i = 0; i < 16; i++) r |= ip && can[i].ip == ip && can[i].at > 0 && now - can[i].at <= within_ms;
    ReleaseSRWLockShared(&lock);
    return r;
}

void rbw_host_open(unsigned key) {
    if (!rbw_on() || !key) return;
    AcquireSRWLockExclusive(&lock);
    memset(&set, 0, sizeof set);
    for (int i = 0; i < BLOBS; i++) blob[i].len = 0;
    set.open = 1; set.key = key;
    ReleaseSRWLockExclusive(&lock);
}
void rbw_host_blob(int slot, const void *buf, int len) {
    if (slot < 0 || slot >= BLOBS || len <= 0 || len > (int)sizeof blob[0].b) return;
    AcquireSRWLockExclusive(&lock);
    if (set.open) { memcpy(blob[slot].b, buf, (size_t)len); blob[slot].len = len; }
    ReleaseSRWLockExclusive(&lock);
}
void rbw_host_close(void) { AcquireSRWLockExclusive(&lock); set.open = 0; ReleaseSRWLockExclusive(&lock); }
void rbw_host_fight(unsigned match, int players) {
    AcquireSRWLockExclusive(&lock);
    int ok = 0;
    if (set.open) {
        cur ^= 1;
        Stream *t = &st[cur];
        ok = rbs_host_begin(&t->h, match, players);
        t->n = 0; t->ended = 0;
        for (int i = 0; ok && i < set.n; i++) join_stream(t, set.ip[i]);
    } else if (!st[cur].h.end) { st[cur].n = 0; st[cur].h.match = 0; }   /* (Quickplay after an arena's match left in the middle: nothing is kept) */
    int n = set.n;
    ReleaseSRWLockExclusive(&lock);
    if (ok) { pump_start(); fprintf(stderr, "[rbw] this fight is kept for watchers (match %08x, %d so far)\n", match, n); }
}
unsigned rbw_host_have(void) {
    AcquireSRWLockShared(&lock);
    unsigned n = st[cur].h.match && !st[cur].h.end ? st[cur].h.have : ~0u;
    ReleaseSRWLockShared(&lock);
    return n;
}
void rbw_host_put(unsigned frame, const RbnPad *pads) { AcquireSRWLockExclusive(&lock); rbs_host_put(&st[cur].h, frame, pads); ReleaseSRWLockExclusive(&lock); }
void rbw_host_check(unsigned frame, unsigned hash) { AcquireSRWLockExclusive(&lock); rbs_host_check(&st[cur].h, frame, hash); ReleaseSRWLockExclusive(&lock); }
void rbw_host_end(unsigned frame) {
    AcquireSRWLockExclusive(&lock);
    Stream *t = &st[cur];
    int say = t->h.match && !t->h.end;
    if (say) { rbs_host_end(&t->h, frame); t->ended = clock_ms(); }
    ReleaseSRWLockExclusive(&lock);
    if (say) {
        fprintf(stderr, "[rbw] this fight's stream ends at logic frame %u (%d watching)\n", frame, t->n);
        for (int i = 0; i < t->n; i++) fprintf(stderr, "[rbw] watcher %d: has frame %u, plays %u; %lld messages, %lld bytes, %lld times again\n", i + 1, t->c[i].acked, t->c[i].played,
                                               t->c[i].msgs, t->c[i].bytes, t->c[i].again);
    }
}

void rbw_ask(unsigned ip, unsigned key) {
    static double last;
    double now = clock_ms();
    if (now - last < 100) return;
    last = now;
    control(ip, RBW_ASK, key);
}
void rbw_watch_begin(unsigned ip, unsigned match, int players) {
    static int hold = -1;
    if (hold < 0) { const char *e = getenv("SSBU_RB_SPEC_HOLD"); hold = e && atoi(e) > 0 ? atoi(e) : 60; }   /* (frames buffered before it starts, and after it ran dry) */
    AcquireSRWLockExclusive(&lock);
    if (!watching || w.match != match) {
        watching = rbs_watch_begin(&w, match, players, (uint32_t)hold);
        host_ip = ip; heard_ms = clock_ms();
    }
    ReleaseSRWLockExclusive(&lock);
    pump_start();
}
int rbw_watch_can(unsigned frame) {
    AcquireSRWLockExclusive(&lock);
    /* (past the players' last frame: the fight ends here by itself, or the games went apart; never held for pads that do not exist) */
    int r = !watching || (w.end && w.have >= w.end && frame > w.end) || rbs_watch_can(&w, frame);
    ReleaseSRWLockExclusive(&lock);
    return r;
}
int rbw_watch_get(int p, unsigned frame, RbnPad *out) { AcquireSRWLockShared(&lock); int r = watching && rbs_watch_get(&w, p, frame, out); ReleaseSRWLockShared(&lock); return r; }
unsigned rbw_watch_have(void) { AcquireSRWLockShared(&lock); unsigned r = watching ? w.have : 0; ReleaseSRWLockShared(&lock); return r; }
unsigned rbw_watch_hold(void) { AcquireSRWLockShared(&lock); unsigned r = watching ? w.hold : 0; ReleaseSRWLockShared(&lock); return r; }
int rbw_watch_check(unsigned frame, unsigned *hash) {
    uint32_t h = 0;
    AcquireSRWLockShared(&lock);
    int r = watching && rbs_watch_check(&w, frame, &h);
    ReleaseSRWLockShared(&lock);
    if (r) *hash = h;
    return r;
}
/* (the fight starts here: the time this game took to load is not player 1's silence) */
void rbw_watch_ready(void) {
    AcquireSRWLockExclusive(&lock);
    if (watching) heard_ms = clock_ms();
    ReleaseSRWLockExclusive(&lock);
}
double rbw_watch_quiet_ms(void) {
    AcquireSRWLockShared(&lock);
    double r = !watching || (w.end && w.have >= w.end) ? 0 : clock_ms() - heard_ms;
    ReleaseSRWLockShared(&lock);
    return r;
}
int rbw_watch_past(unsigned frame, unsigned by) {
    AcquireSRWLockShared(&lock);
    int r = watching && w.end && w.have >= w.end && frame > w.end + by;
    ReleaseSRWLockShared(&lock);
    return r;
}
void rbw_watch_end(void) { AcquireSRWLockExclusive(&lock); watching = 0; ReleaseSRWLockExclusive(&lock); }
void rbw_report(void) {
    AcquireSRWLockShared(&lock);
    if (watching) fprintf(stderr, "[rbw] watched to logic frame %u of %u (end %u): ran dry %lld times, %lld frames came twice, %lld bad messages, %u frames kept in hand\n", w.played, w.have, w.end, w.stalls, w.dup, w.bad, w.hold);
    ReleaseSRWLockShared(&lock);
}
