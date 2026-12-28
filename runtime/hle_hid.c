/* nn::hid, natively: controllers.
 *
 * Players 1-8 are Pro Controllers ("full key" style) driven by the pads of hle_pad.c (any pad
 * SDL3 knows, or XInput pads without it); the console layout is positional by default, so the
 * Xbox A (bottom) is the console's B, and so on. A GameCube controller plays as one (the Gc style,
 * with its analog triggers and its motor), so the game uses its GameCube controls. The keyboard
 * adds to one player (player 1 unless controllers.ini says otherwise). Motion sensors report a
 * controller at rest; the touch screen reports no touches; rumble goes to the player's pad. */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>

#include "pad.h"
#include "input_seq.h"

enum { STYLE_FULLKEY = 1u << 0, STYLE_GC = 1u << 5 };
enum { NPAD_NO1 = 0, NPAD_HANDHELD = 0x20 };
enum { ATTR_CONNECTED = 1u << 0, ATTR_WIRED = 1u << 1 };
enum {   /* nn::hid::NpadButton */
    B_A = 0, B_B, B_X, B_Y, B_STICK_L, B_STICK_R, B_L, B_R, B_ZL, B_ZR, B_PLUS, B_MINUS,
    B_LEFT, B_UP, B_RIGHT, B_DOWN, B_SL_LEFT, B_SL_UP, B_SL_RIGHT, B_SL_DOWN, B_SR_LEFT, B_SR_UP, B_SR_RIGHT, B_SR_DOWN
};

static volatile LONG64 sampling;

/* While the renderer prepares the shaders (and lets the title screen's demo match make DXVK's
 * pipeline states), the game gets no input: the user cannot start a match into the remaining
 * hitches. Scripted runs and the benchmark keep their own input. */
static volatile int input_gate;
void pad_input_gate_set(int on) { input_gate = on; }

/* SSBU_SEQ (input_seq.h): player 1 is the sequence's - its pad is not read - and the keyboard is
 * nobody's unless SSBU_SEQ_KEYBOARD=1, so that a run goes the same way whatever is plugged in or
 * typed. Players 2-8 keep their pads. */
static Seq seq;
static int seq_on, seq_keyboard, seq_log_every;
/* SSBU_SEQ2: player 2's own sequence, in the same language, in player 1's ticks (marks and draw counts
 * shared with player 1's), so a test can have both fighters act on cue (e.g. one throws
 * projectiles at the other's reflector). Player 2 is then connected as a Pro Controller and its pad
 * is not read. Only with SSBU_SEQ. */
static Seq seq2;
static int seq2_on;
static long seq2_ticks;   /* player 1's ticks not yet taken by player 2 (the steps hook gives each tick once) */
static int seq2_steps(void) { return (int)__atomic_exchange_n(&seq2_ticks, 0, __ATOMIC_RELAXED); }
static SeqStepsFn *volatile seq_steps;
static volatile long seq_draws = -1;   /* draw calls of the last frame shown (-1: none yet) */
enum { SEQ_MARKS = 512 };   /* (a mark per module the game loads, and a few more) */
static SRWLOCK seq_marks_lock = SRWLOCK_INIT;
static char seq_marks[SEQ_MARKS][SEQ_TEXT];
static int seq_mark_count;

static BOOL CALLBACK seq_start(PINIT_ONCE once, PVOID param, PVOID *ctx) {
    (void)once; (void)param; (void)ctx;
    const char *text = getenv("SSBU_SEQ"), *v;
    if (!text) return TRUE;
    char why[200];
    int n = seq_parse(&seq, text, why, sizeof why);
    if (n < 0) {   /* (at start-up: main asks first, through movie_test_start) */
        fprintf(stderr, "[seq] SSBU_SEQ: %s\n", why);
        fflush(stderr);
        exit(2);
    }
    if (n == 0) {   /* (as an empty SSBU_SPEED: e.g. SSBU_SEQ="$(cat run.seq)" of a missing file) */
        fprintf(stderr, "[seq] SSBU_SEQ has no steps: no sequence, player 1 plays as usual\n");
        return TRUE;
    }
    seq_keyboard = (v = getenv("SSBU_SEQ_KEYBOARD")) && atoi(v) != 0;
    seq_log_every = (v = getenv("SSBU_SEQ_LOG")) ? atoi(v) : 0;
    fprintf(stderr, "[seq] %d steps, counted in player 1's polls; player 1's pad is not read, the keyboard is %s\n", n,
            seq_keyboard ? "read (SSBU_SEQ_KEYBOARD)" : "nobody's");
    seq_on = 1;
    if ((v = getenv("SSBU_SEQ2")) && *v) {
        n = seq_parse(&seq2, v, why, sizeof why);
        if (n < 0) { fprintf(stderr, "[seq] SSBU_SEQ2: %s\n", why); fflush(stderr); exit(2); }
        seq2_on = n > 0;
        fprintf(stderr, "[seq] player 2: %d steps (SSBU_SEQ2), its pad is not read\n", n);
    }
    return TRUE;
}

int input_seq_on(void) {
    static INIT_ONCE once = INIT_ONCE_STATIC_INIT;
    InitOnceExecuteOnce(&once, seq_start, NULL, NULL);
    return seq_on;
}

static int seq_seen(const char *mark, void *unused) {
    (void)unused;
    int found = 0;
    AcquireSRWLockShared(&seq_marks_lock);
    for (int i = 0; i < seq_mark_count && !found; i++) found = !strcmp(seq_marks[i], mark);
    ReleaseSRWLockShared(&seq_marks_lock);
    return found;
}

void input_seq_mark(const char *what) {
    if (!input_seq_on()) return;
    int known = 0, kept = 0;
    AcquireSRWLockExclusive(&seq_marks_lock);
    for (int i = 0; i < seq_mark_count && !known; i++) known = !strcmp(seq_marks[i], what);
    if (!known && (kept = seq_mark_count < SEQ_MARKS)) snprintf(seq_marks[seq_mark_count++], sizeof seq_marks[0], "%s", what);
    ReleaseSRWLockExclusive(&seq_marks_lock);
    if (kept) fprintf(stderr, "[seq] mark %s\n", what);
    else if (!known) fprintf(stderr, "[seq] mark %s not kept: %d marks already, so a step waiting for it waits for ever\n", what, SEQ_MARKS);
}

void input_seq_set_steps(SeqStepsFn *steps_per_poll) { seq_steps = steps_per_poll; }

void input_seq_presented(u64 draws_total) {   /* (the vsync thread only) */
    static u64 last;
    seq_draws = (long)(draws_total - last);
    last = draws_total;
}

static long long seq_polls;
static void seq_log(const char *line, void *unused) { (void)unused; fprintf(stderr, "[seq] poll %lld: %s\n", seq_polls, line); }

/* One poll of player 1: the sequence moves on, and gives this poll's keys. */
int rb_ra_predicting(void);   /* (hle_rb_core.c: run-ahead's predicted frames) */
static void seq_player_poll(u64 *buttons, i32 *lx, i32 *ly) {
    static SRWLOCK lock = SRWLOCK_INIT;
    static int ended;
    AcquireSRWLockExclusive(&lock);
    if (rb_ra_predicting()) {   /* (a predicted frame of run-ahead: the controls held now, the sequence not moved on) */
        *buttons |= seq.buttons;
        if (seq.lx) *lx = seq.lx;
        if (seq.ly) *ly = seq.ly;
        ReleaseSRWLockExclusive(&lock);
        return;
    }
    seq_polls++;
    long draws = seq_draws;
    long ticks = seq_poll(&seq, seq_steps, draws, seq_seen, seq_log, NULL);
    __atomic_add_fetch(&seq2_ticks, ticks, __ATOMIC_RELAXED);
    long long polls = seq_polls;
    if (!ended && seq_finished(&seq)) { ended = 1; fprintf(stderr, "[seq] poll %lld: the sequence has ended\n", polls); }
    if (seq_log_every > 0 && polls % seq_log_every == 0) fprintf(stderr, "[seq] poll %lld: %ld draw calls in the last frame shown\n", polls, draws);
    *buttons |= seq.buttons;
    if (seq.lx) *lx = seq.lx;
    if (seq.ly) *ly = seq.ly;
    ReleaseSRWLockExclusive(&lock);
}

static void seq2_log(const char *line, void *unused) { (void)unused; fprintf(stderr, "[seq2] %s\n", line); }
static void seq2_player_poll(u64 *buttons, i32 *lx, i32 *ly) {
    static SRWLOCK lock = SRWLOCK_INIT;
    AcquireSRWLockExclusive(&lock);
    seq_poll(&seq2, seq2_steps, seq_draws, seq_seen, seq2_log, NULL);
    *buttons |= seq2.buttons;
    if (seq2.lx) *lx = seq2.lx;
    if (seq2.ly) *ly = seq2.ly;
    ReleaseSRWLockExclusive(&lock);
}
static int seq_player(u32 id) { return (id == NPAD_NO1 && input_seq_on()) || (id == 1 && input_seq_on() && seq2_on); }
int input_seq2_on(void) { return input_seq_on() && seq2_on; }
static int keyboard_slot(void) { return input_seq_on() && !seq_keyboard ? -1 : pad_keyboard_slot(); }
int bench_on(void);                         /* (hle_bench.c: a test run drives player 1 alone) */
int bench_pads(void);                       /* (... unless its play mode hands the match to the pads) */
u64 bench_buttons(i32 *lx, i32 *ly);

/* (rollback build, M6: 1 for the other PC's player in net mode, hle_rb_core.c. That slot is a Pro
 * Controller here whatever is plugged in: its moves come from the other PC (rb_pad), and a slot with
 * nothing connected is never read, so its moves never reached the game. The keyboard sat there for
 * that alone, and could not play this PC's own player.) */
int rb_slot_remote(u32 id);
int rb_slot_remote_gc(u32 id);   /* (version 12: a remote player's GameCube controller, from its choice) */
/* (Host/Join: which of this PC's own controller slots the game's slot `id` reads. A joining PC's controller and keyboard
 * are its player 1, as on any PC; once the host gives the game player N, the game's slot N reads them. An Online
 * match's: the game's slot of this game's number reads the slot its player picked its fighter with: hle_rb_core.c) */
u32 rb_slot_phys(u32 id);

/* A player is connected while a pad drives it, while it is the keyboard's, and (player 1) during
 * a scripted run. */
static int pad_connected(u32 id) {
    static int scripted = -1;
    if (scripted < 0) scripted = getenv("SSBU_INPUT") != NULL || input_seq_on();
    if (id >= PAD_SLOTS) return 0;
    if (bench_on() && !bench_pads()) return id == NPAD_NO1;
    PadState p;
    u32 ph = rb_slot_phys(id);   /* (rollback: the game's slot reads this PC's slot ph; id itself with SSBU_RB unset) */
    return (!seq_player(ph) && pad_get(ph, &p)) || (int)ph == keyboard_slot() || (ph == NPAD_NO1 && scripted) || (ph == 1 && seq_player(ph)) || rb_slot_remote(id);
}

/* The player's style: a GameCube controller while its pad plays as one, else a Pro Controller. */
static u32 pad_style(u32 id) {
    if (rb_slot_remote(id)) return rb_slot_remote_gc(id) ? STYLE_GC : STYLE_FULLKEY;   /* (as on the other PC) */
    if (!pad_connected(id)) return 0;
    if (bench_on() && !bench_pads()) return STYLE_FULLKEY;
    PadState p;
    u32 ph = rb_slot_phys(id);
    return !seq_player(ph) && pad_get(ph, &p) && p.gc ? STYLE_GC : STYLE_FULLKEY;
}
int hid_slot_is_gc(u32 id) { return pad_style(id) == STYLE_GC; }   /* (hle_rb_core.c: this player's choice says so) */

static const char *const BUTTON_NAMES[] = {"A", "B", "X", "Y", "LSTICK", "RSTICK", "L", "R", "ZL", "ZR", "PLUS", "MINUS",
                                           "LEFT", "UP", "RIGHT", "DOWN"};

/* SSBU_INPUT="<seconds>:<button>[/<hold seconds>],...": press each button at that time, for a
 * quarter second unless a hold is given (for automated runs). SLEFT, SUP, SRIGHT and SDOWN
 * push the left stick. */
static u64 scripted_buttons(i32 *lx, i32 *ly) {
    static struct { double at, hold; int button; } presses[128];
    static int ready = -1;   /* the count, published once the list is complete (for every thread) */
    static const char *const STICK[] = {"SLEFT", "SUP", "SRIGHT", "SDOWN"};
    int count = __atomic_load_n(&ready, __ATOMIC_ACQUIRE);
    if (count < 0) {
        count = 0;
        const char *s = getenv("SSBU_INPUT");
        while (s && *s && count < 128) {
            char name[16] = {0};
            double at, hold = 0.25;
            int n = 0;
            if (sscanf(s, "%lf:%15[A-Z]%n", &at, name, &n) < 2) break;
            s += n;
            if (*s == '/') { n = 0; sscanf(s + 1, "%lf%n", &hold, &n); s += 1 + n; }
            for (int b = 0; b < (int)(sizeof BUTTON_NAMES / sizeof *BUTTON_NAMES); b++)
                if (!strcmp(name, BUTTON_NAMES[b])) { presses[count].at = at; presses[count].hold = hold; presses[count++].button = b; }
            for (int k = 0; k < 4; k++)
                if (!strcmp(name, STICK[k])) { presses[count].at = at; presses[count].hold = hold; presses[count++].button = 100 + k; }
            if (*s == ',') s++;
        }
        __atomic_store_n(&ready, count, __ATOMIC_RELEASE);
    }
    double now = rt_now_ns() / 1e9;
    u64 buttons = 0;
    for (int i = 0; i < count; i++) {
        if (now < presses[i].at || now >= presses[i].at + presses[i].hold) continue;
        switch (presses[i].button) {
        case 100: *lx = -32767; break;
        case 101: *ly = 32767; break;
        case 102: *lx = 32767; break;
        case 103: *ly = -32767; break;
        default: buttons |= 1ull << presses[i].button;
        }
    }
    return buttons;
}

/* The keyboard, while the game's window has focus: controllers.ini's [keyboard] keys (hle_pad.c; by
 * default arrows move, Z/X/C/V are A/B/X/Y, A/S are L/R, Q/W are ZL/ZR, Enter is + (not with Alt:
 * Alt+Enter is the full-screen switch), Backspace is -, I/J/K/L are the right stick). */
int gfx_window_focused(void);
static int key_down(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }
static u64 keyboard_buttons(i32 *lx, i32 *ly, i32 *rx, i32 *ry) {
    if (!gfx_window_focused()) return 0;
    return pad_keyboard_state(key_down, lx, ly, rx, ry);
}

/* State shared by every style: { s64 sampling; u64 buttons; s32 lx, ly; s32 rx, ry; u32 attributes; u32 reserved }.
 * The attributes say connected only in the player's own style. A GameCube state goes on with
 * { u32 trigger l, trigger r (0..32767); u32 pad }, as nn::hid's NpadGcState (libnx): the game
 * presses L and R itself when a trigger is past 0x27FF, whatever the buttons say (seen in its
 * code: +0x24 sets NpadButton::L, +0x28 R), so the keyboard's L and R pull them fully. */
/* (rollback build: hle_rb_core.c) In a fight a player's input comes from the input tape, by
 * logic frame, and the sampling number follows the logic frame. */
void rb_pad(u32 id, u64 *buttons, i32 *lx, i32 *ly, i32 *rx, i32 *ry, i32 *lt, i32 *rt);
int rb_pad_sampling(u64 *sampling);
void web_modes_poll(void);                        /* (hle_applet.c) */
void web_modes_pad(u32 id, u64 *buttons);
static void npad_state(u64 out, u32 id, u32 style) {
    u64 buttons = 0;
    i32 lx = 0, ly = 0, rx = 0, ry = 0, lt = 0, rt = 0;
    u32 attributes = 0;
    if (style && pad_style(id) == style) {
        attributes = ATTR_CONNECTED | ATTR_WIRED;
        PadState p;
        u32 ph = rb_slot_phys(id);
        if (bench_on() && !bench_pads()) {
            if (id == NPAD_NO1) buttons = bench_buttons(&lx, &ly);
        } else if (seq_player(ph)) { if (ph == NPAD_NO1) seq_player_poll(&buttons, &lx, &ly); else seq2_player_poll(&buttons, &lx, &ly); }
        else if (pad_get(ph, &p) && (pad_background() || gfx_window_focused())) {
            buttons = p.buttons;
            lx = p.lx; ly = p.ly; rx = p.rx; ry = p.ry;
            lt = p.lt; rt = p.rt;
        }
        if (ph == NPAD_NO1 && !bench_on()) buttons |= scripted_buttons(&lx, &ly);
        if ((int)ph == keyboard_slot() && (!bench_on() || bench_pads())) buttons |= keyboard_buttons(&lx, &ly, &rx, &ry);
        if (ph == NPAD_NO1 && !bench_on()) { u64 cursor_mouse_buttons(void); buttons |= cursor_mouse_buttons(); }
        if (ph == NPAD_NO1 && !bench_on()) { u64 menu_mouse_buttons(void); buttons |= menu_mouse_buttons(); }   /* (hle_cursor_mouse.c: the mouse in the other menus: the d-pad to the button under it, A, B) */   /* (hle_cursor_mouse.c: the mouse's A and B, on the character select) */
        { u64 sel_buttons(u32 player, u64 buttons); buttons = sel_buttons(ph, buttons); }   /* (hle_select_screens.c: A on the character select's own button) */
        { u64 tagc_buttons(u32 id, u64 buttons, int *, int *, int *, int *, int *, int *);
          if (!menu_blocks_input()) buttons = tagc_buttons(id, buttons, &lx, &ly, &rx, &ry, &lt, &rt); }   /* (hle_tag_controls.c: the player whose name's controls are open) */
        if (menu_blocks_input() || (input_gate && !bench_on() && !input_seq_on() && !getenv("SSBU_INPUT"))) {
            buttons = 0; lx = ly = rx = ry = 0;   /* (the menu, or the shader preparation, has them; still connected) */
        }
        web_modes_pad(id, &buttons);
#ifdef _WIN32
        u64 leave_popup_buttons(u32 id);   /* (host.c: Leave online play's answer to the game's connection error popup) */
        void leave_popup_after(u32 id, u64 buttons);
        u64 leave_a = leave_popup_buttons(id);   /* (every connected controller: the one answering may be any) */
        buttons |= leave_a;
#endif
        rb_pad(id, &buttons, &lx, &ly, &rx, &ry, &lt, &rt);
#ifdef _WIN32
        if (leave_a) leave_popup_after(id, buttons);
#endif
        if (id == NPAD_NO1) { void vi_lat_poll(u64 b); vi_lat_poll(buttons); }   /* (SSBU_LAT_TRACE: ipc_vi.c) */
        {
            /* the stick directions also exist as buttons */
            if (lx < -16384) buttons |= 1ull << B_SL_LEFT;
            if (lx > 16384) buttons |= 1ull << B_SL_RIGHT;
            if (ly > 16384) buttons |= 1ull << B_SL_UP;
            if (ly < -16384) buttons |= 1ull << B_SL_DOWN;
            if (rx < -16384) buttons |= 1ull << B_SR_LEFT;
            if (rx > 16384) buttons |= 1ull << B_SR_RIGHT;
            if (ry > 16384) buttons |= 1ull << B_SR_UP;
            if (ry < -16384) buttons |= 1ull << B_SR_DOWN;
        }
    }
    u64 smp;
    if (!rb_pad_sampling(&smp)) smp = (u64)InterlockedIncrement64(&sampling);
    st64(out, smp);
    st64(out + 8, buttons);
    st32(out + 16, (u32)lx); st32(out + 20, (u32)ly);
    st32(out + 24, (u32)rx); st32(out + 28, (u32)ry);
    st32(out + 32, attributes);
    if (style == STYLE_GC) {
        if (buttons & 1ull << B_L) lt = 32767;
        if (buttons & 1ull << B_R) rt = 32767;
        st32(out + 36, (u32)lt); st32(out + 40, (u32)rt);
        st32(out + 44, 0);
    } else {
        st32(out + 36, 0);
    }
}

HLE(_ZN2nn3hid12GetNpadStateEPNS0_16NpadFullKeyStateERKj) { npad_state(c->x[0], ld32(c->x[1]), STYLE_FULLKEY); web_modes_poll(); }
HLE(_ZN2nn3hid12GetNpadStateEPNS0_17NpadHandheldStateERKj) { npad_state(c->x[0], ld32(c->x[1]), 0); }
HLE(_ZN2nn3hid12GetNpadStateEPNS0_16NpadJoyDualStateERKj) { npad_state(c->x[0], ld32(c->x[1]), 0); }
HLE(_ZN2nn3hid12GetNpadStateEPNS0_16NpadJoyLeftStateERKj) { npad_state(c->x[0], ld32(c->x[1]), 0); }
HLE(_ZN2nn3hid12GetNpadStateEPNS0_17NpadJoyRightStateERKj) { npad_state(c->x[0], ld32(c->x[1]), 0); }
HLE(_ZN2nn3hid12GetNpadStateEPNS0_11NpadGcStateERKj) { npad_state(c->x[0], ld32(c->x[1]), STYLE_GC); web_modes_poll(); }

HLE(_ZN2nn3hid15GetNpadStyleSetERKj) { c->x[0] = pad_style(ld32(c->x[0])); }
HLE(_ZN2nn3hid19GetPlayerLedPatternERKj) {   /* the console's lights per player: 1, 12, 123, 1234, 14, 13, 134, 23 */
    static const u8 LEDS[8] = {0x1, 0x3, 0x7, 0xF, 0x9, 0x5, 0xD, 0x6};
    u32 id = ld32(c->x[0]);
    c->x[0] = id < 8 ? LEDS[id] : 0;
}
HLE(_ZN2nn3hid20GetNpadJoyAssignmentERKj) { c->x[0] = 0; }   /* dual */
HLE(_ZN2nn3hid22GetNpadControllerColorEPNS0_19NpadControllerColorERKj) {   /* { u32 main, sub } RGBA */
    st32(c->x[0], 0xFF2D2D2D); st32(c->x[0] + 4, 0xFFE6E6E6);
    c->x[0] = pad_connected(ld32(c->x[1])) ? 0 : RESULT(202, 604);
}
HLE(_ZN2nn3hid22GetNpadControllerColorEPNS0_19NpadControllerColorES2_RKj) {
    st32(c->x[0], 0xFF2D2D2D); st32(c->x[0] + 4, 0xFFE6E6E6);
    st32(c->x[1], 0xFF2D2D2D); st32(c->x[1] + 4, 0xFFE6E6E6);
    c->x[0] = pad_connected(ld32(c->x[2])) ? 0 : RESULT(202, 604);
}

/* Configuration the game declares, and assignment changes: nothing to do. */
HLE(_ZN2nn3hid14InitializeNpadEv) { (void)c; }
HLE(_ZN2nn3hid24SetSupportedNpadStyleSetENS_4util10BitFlagSetILi32ENS0_12NpadStyleTagEEE) { (void)c; }
HLE(_ZN2nn3hid22SetSupportedNpadIdTypeEPKjm) { (void)c; }
HLE(_ZN2nn3hid18SetNpadJoyHoldTypeENS0_15NpadJoyHoldTypeE) { (void)c; }
HLE(_ZN2nn3hid14DisconnectNpadERKj) { (void)c; }
HLE(_ZN2nn3hid18SwapNpadAssignmentERKjS2_) { (void)c; }
HLE(_ZN2nn3hid23MergeSingleJoyAsDualJoyERKjS2_) { c->x[0] = 0; }
HLE(_ZN2nn3hid28SetNpadJoyAssignmentModeDualERKj) { (void)c; }
HLE(_ZN2nn3hid30SetNpadJoyAssignmentModeSingleERKj) { (void)c; }
HLE(_ZN2nn3hid30SetNpadJoyAssignmentModeSingleERKjNS0_17NpadJoyDeviceTypeE) { (void)c; }
HLE(_ZN2nn3hid21StartLrAssignmentModeEv) { (void)c; }
HLE(_ZN2nn3hid20StopLrAssignmentModeEv) { (void)c; }

/* ---- motion: a controller lying still -------------------------------------------- */
HLE(_ZN2nn3hid23GetSixAxisSensorHandlesEPNS0_19SixAxisSensorHandleEiRKjNS_4util10BitFlagSetILi32ENS0_12NpadStyleTagEEE) {
    i32 n = (i32)c->x[1] < 1 ? (i32)c->x[1] : 1;
    for (i32 i = 0; i < n; i++) st32(c->x[0] + 4ull * i, ld32(c->x[2]) << 8 | 1);
    c->x[0] = (u32)n;
}
HLE(_ZN2nn3hid18StartSixAxisSensorERKNS0_19SixAxisSensorHandleE) { (void)c; }
HLE(_ZN2nn3hid21IsSixAxisSensorAtRestERKNS0_19SixAxisSensorHandleE) { c->x[0] = 1; }
/* SixAxisSensorState, 0x60 bytes: deltas, sampling, acceleration, angular velocity, angle,
 * then a 3x3 orientation (identity at rest), attributes. */
HLE(_ZN2nn3hid21GetSixAxisSensorStateEPNS0_18SixAxisSensorStateERKNS0_19SixAxisSensorHandleE) {
    u64 s = c->x[0];
    memset(P(void, s), 0, 0x60);
    st64(s, 1);
    st64(s + 8, (u64)InterlockedIncrement64(&sampling));
    f32 one = 1.0f, down = -1.0f;
    memcpy(P(void, s + 0x18), &down, 4);   /* gravity along -z */
    memcpy(P(void, s + 0x34), &one, 4);    /* orientation: identity */
    memcpy(P(void, s + 0x44), &one, 4);
    memcpy(P(void, s + 0x54), &one, 4);
    st32(s + 0x58, 1);
}
HLE(_ZN2nn3hid28InitializeSevenSixAxisSensorEPvm) { c->x[0] = RESULT(202, 100); }
HLE(_ZN2nn3hid23StartSevenSixAxisSensorEv) { c->x[0] = 0; }
HLE(_ZN2nn3hid22StopSevenSixAxisSensorEv) { c->x[0] = 0; }
HLE(_ZN2nn3hid26IsSevenSixAxisSensorAtRestEv) { c->x[0] = 1; }
HLE(_ZN2nn3hid27GetSevenSixAxisSensorStatesEPNS0_23SevenSixAxisSensorStateEi) { c->x[0] = 0; }

/* ---- touch screen: docked, so never touched -------------------------------------- */
HLE(_ZN2nn3hid21InitializeTouchScreenEv) { (void)c; }
HLE(_ZN2nn3hid19GetTouchScreenStateILm16EEEvPNS0_16TouchScreenStateIXT_EEE) {   /* { s64 sampling; s32 count; ... } */
    st64(c->x[0], (u64)InterlockedIncrement64(&sampling));
    st32(c->x[0] + 8, 0);
}

/* ---- rumble ----------------------------------------------------------------------
 * A handle is npad id << 8 | device index; a Pro Controller's devices 0 and 1 are its left and
 * right actuators (VibrationDevicePosition 1 and 2). A GameCube controller has one device, its
 * motor (index VIB_GC_MOTOR), which the game drives with on/off commands. */
enum { VIB_GC_MOTOR = 2 };
static u8 vibration_sent[PAD_SLOTS][2][16];   /* the last VibrationValue per actuator */

HLE(_ZN2nn3hid25GetVibrationDeviceHandlesEPNS0_21VibrationDeviceHandleEiRKjNS_4util10BitFlagSetILi32ENS0_12NpadStyleTagEEE) {
    u32 id = ld32(c->x[2]), style = (u32)c->x[3];
    if (style & STYLE_GC && !(style & STYLE_FULLKEY)) {
        if ((i32)c->x[1] >= 1) st32(c->x[0], id << 8 | VIB_GC_MOTOR);
        c->x[0] = (i32)c->x[1] >= 1;
        return;
    }
    i32 n = (i32)c->x[1] < 2 ? (i32)c->x[1] : 2;
    for (i32 i = 0; i < n; i++) st32(c->x[0] + 4ull * i, id << 8 | (u32)i);
    c->x[0] = (u32)n;
}
HLE(_ZN2nn3hid25InitializeVibrationDeviceERKNS0_21VibrationDeviceHandleE) { (void)c; }
HLE(_ZN2nn3hid22GetVibrationDeviceInfoEPNS0_19VibrationDeviceInfoERKNS0_21VibrationDeviceHandleE) {
    u32 handle = ld32(c->x[1]);
    if ((handle & 0xFF) == VIB_GC_MOTOR) {
        st32(c->x[0], 2);                         /* a GameCube controller's motor */
        st32(c->x[0] + 4, 0);                     /* (no side) */
        return;
    }
    st32(c->x[0], 1);                             /* linear resonant actuator */
    st32(c->x[0] + 4, (handle & 1) + 1);          /* left / right */
}
/* VibrationValue { f32 amplitude low, frequency low, amplitude high, frequency high } */
HLE(_ZN2nn3hid18SendVibrationValueERKNS0_21VibrationDeviceHandleERKNS0_14VibrationValueE) {
    u32 handle = ld32(c->x[0]), id = handle >> 8 & 0xFF, side = handle & 1;
    if (id >= PAD_SLOTS) return;
    memcpy(vibration_sent[id][side], P(void, c->x[1]), 16);
    f32 low, high;
    memcpy(&low, P(void, c->x[1]), 4);
    memcpy(&high, P(void, c->x[1] + 8), 4);
    pad_rumble(rb_slot_phys(id), (int)side + 1, low > high ? low : high);
    f32 v[4];   /* (and the whole value, both bands' amplitudes and frequencies: HD rumble, hle_padble.c's Switch 2 controllers) */
    memcpy(v, P(void, c->x[1]), 16);
    pad_vibration(rb_slot_phys(id), (int)side, v);
}
HLE(_ZN2nn3hid23GetActualVibrationValueEPNS0_14VibrationValueERKNS0_21VibrationDeviceHandleE) {
    u32 handle = ld32(c->x[1]), id = handle >> 8 & 0xFF;
    if (id < PAD_SLOTS) memcpy(P(void, c->x[0]), vibration_sent[id][handle & 1], 16);
    else memset(P(void, c->x[0]), 0, 16);
}
/* A GameCube pad's motor: VibrationGcErmCommand 0 stop, 1 start, 2 stop hard. */
static u32 gc_erm_sent[PAD_SLOTS];
HLE(_ZN2nn3hid25SendVibrationGcErmCommandERKNS0_21VibrationDeviceHandleERKNS0_21VibrationGcErmCommandE) {
    u32 id = ld32(c->x[0]) >> 8 & 0xFF, command = ld32(c->x[1]);
    if (id >= PAD_SLOTS) return;
    gc_erm_sent[id] = command;
    pad_rumble(rb_slot_phys(id), 1, command == 1 ? 1.0f : 0.0f);
    pad_rumble(rb_slot_phys(id), 2, command == 1 ? 1.0f : 0.0f);
}
HLE(_ZN2nn3hid30GetActualVibrationGcErmCommandEPNS0_21VibrationGcErmCommandERKNS0_21VibrationDeviceHandleE) {
    u32 id = ld32(c->x[1]) >> 8 & 0xFF;
    st32(c->x[0], id < PAD_SLOTS ? gc_erm_sent[id] : 0);
}

/* ---- what only Skyline plugins ask for: keyboard, mouse, the plural npad reads ----------
 * The game never calls these; a plugin does (imgui: nn::hid::InitializeKeyboard at start, then its input each frame).
 * The SDK's own code for them asks sm for the "hid" service, which nothing provides here (runtime/ipc.c), and the
 * game stops at nnMain with result 0xe15 (sm, not registered): issue #618. Answered here instead: no keyboard and no
 * mouse connected (the keyboard plays as a controller, above), and the npad states as a plugin's look at this PC's
 * own controllers - never the game's reads: no rollback tape (rb_pad), no SSBU_SEQ step, no sampling number of the
 * game's, so a plugin's polling changes nothing the game reads. SSBU_HID_PLUGIN=0 runs the SDK's own code again. */
static int hid_plugin_on(void) {
    static int on = -1;
    if (on < 0) {
        const char *v = getenv("SSBU_HID_PLUGIN");
        on = !(v && *v == '0');
        if (!on) fprintf(stderr, "[hid] SSBU_HID_PLUGIN=0: a plugin's keyboard, mouse and plural npad reads run the SDK's own code\n");
    }
    return on;
}
static volatile LONG64 plugin_sampling;
static void hid_plugin_note(const char *what) {
    static volatile LONG seen;
    if (InterlockedIncrement(&seen) <= 4) fprintf(stderr, "[hid] a plugin calls nn::hid::%s: answered natively (no hid service here)\n", what);
}

/* KeyboardState { s64 sampling; u32 modifiers; u32 attributes; u8 keys[32] } (0x30), attributes 0: not connected. */
enum { KEYBOARD_STATE = 0x30, MOUSE_STATE = 0x28 };
static void keyboard_none(u64 out) { memset(P(void, out), 0, KEYBOARD_STATE); st64(out, (u64)InterlockedIncrement64(&plugin_sampling)); }
/* MouseState { s64 sampling; s32 x, y, dx, dy, wheel dx, wheel dy; u32 buttons; u32 attributes } (0x28): not connected. */
static void mouse_none(u64 out) { memset(P(void, out), 0, MOUSE_STATE); st64(out, (u64)InterlockedIncrement64(&plugin_sampling)); }
/* (out, int count) -> int written: one state, the newest. */
static void states_one(Cpu *c, void (*fill)(u64)) {
    if ((i32)c->x[1] < 1 || !c->x[0]) { c->x[0] = 0; return; }
    fill(c->x[0]);
    c->x[0] = 1;
}

/* signature: 16 words, sha256 3d41408d9b2f3b39 */
HLE_WRAP_EXPORT(_ZN2nn3hid18InitializeKeyboardEv) { if (!hid_plugin_on()) { orig(c); return; } hid_plugin_note("InitializeKeyboard"); }
/* signature: 16 words, sha256 3d41408d9b2f3b39 */
HLE_WRAP_EXPORT(_ZN2nn3hid16GetKeyboardStateEPNS0_13KeyboardStateE) { if (!hid_plugin_on()) { orig(c); return; } keyboard_none(c->x[0]); }
/* signature: 16 words, sha256 d2a2a17e9b4f7f50 */
HLE_WRAP_EXPORT(_ZN2nn3hid17GetKeyboardStatesEPNS0_13KeyboardStateEi) { if (!hid_plugin_on()) { orig(c); return; } states_one(c, keyboard_none); }
/* signature: 16 words, sha256 3d41408d9b2f3b39 */
HLE_WRAP_EXPORT(_ZN2nn3hid15InitializeMouseEv) { if (!hid_plugin_on()) { orig(c); return; } hid_plugin_note("InitializeMouse"); }
/* signature: 16 words, sha256 3d41408d9b2f3b39 */
HLE_WRAP_EXPORT(_ZN2nn3hid13GetMouseStateEPNS0_10MouseStateE) { if (!hid_plugin_on()) { orig(c); return; } mouse_none(c->x[0]); }
/* signature: 16 words, sha256 d2a2a17e9b4f7f50 */
HLE_WRAP_EXPORT(_ZN2nn3hid14GetMouseStatesEPNS0_10MouseStateEi) { if (!hid_plugin_on()) { orig(c); return; } states_one(c, mouse_none); }

/* A plugin's look at controller `id` in `style` (the layout of npad_state): this PC's pad and keyboard while the
 * window has focus, nothing while the menu or the shader preparation holds the input. */
static void npad_peek(u64 out, u32 id, u32 style, u32 size) {
    u64 buttons = 0;
    i32 lx = 0, ly = 0, rx = 0, ry = 0, lt = 0, rt = 0;
    u32 attributes = 0;
    memset(P(void, out), 0, size);
    if (style && id < PAD_SLOTS && !rb_slot_remote(id) && pad_style(id) == style) {
        attributes = ATTR_CONNECTED | ATTR_WIRED;
        PadState p;
        u32 ph = rb_slot_phys(id);
        if (!seq_player(ph) && !(bench_on() && !bench_pads()) && pad_get(ph, &p) && (pad_background() || gfx_window_focused())) {
            buttons = p.buttons;
            lx = p.lx; ly = p.ly; rx = p.rx; ry = p.ry;
            lt = p.lt; rt = p.rt;
        }
        if ((int)ph == keyboard_slot() && !bench_on()) buttons |= keyboard_buttons(&lx, &ly, &rx, &ry);
        if (menu_blocks_input() || input_gate) { buttons = 0; lx = ly = rx = ry = lt = rt = 0; }
    }
    st64(out, (u64)InterlockedIncrement64(&plugin_sampling));
    st64(out + 8, buttons);
    st32(out + 16, (u32)lx); st32(out + 20, (u32)ly);
    st32(out + 24, (u32)rx); st32(out + 28, (u32)ry);
    st32(out + 32, attributes);
    if (style == STYLE_GC) { st32(out + 36, (u32)lt); st32(out + 40, (u32)rt); }
}
/* GetNpadStates(State *out, int count, const NpadIdType &id) -> int written: one state, the newest. */
static void npad_states(Cpu *c, u32 style, u32 size) {
    if ((i32)c->x[1] < 1 || !c->x[0] || !c->x[2]) { c->x[0] = 0; return; }
    npad_peek(c->x[0], ld32(c->x[2]), style, size);
    c->x[0] = 1;
}
/* signature: 16 words, sha256 71327273c0b3b43f */
HLE_WRAP_EXPORT(_ZN2nn3hid13GetNpadStatesEPNS0_16NpadFullKeyStateEiRKj) { if (!hid_plugin_on()) { orig(c); return; } npad_states(c, STYLE_FULLKEY, 0x28); }
/* signature: 16 words, sha256 71327273c0b3b43f */
HLE_WRAP_EXPORT(_ZN2nn3hid13GetNpadStatesEPNS0_17NpadHandheldStateEiRKj) { if (!hid_plugin_on()) { orig(c); return; } npad_states(c, 0, 0x28); }
/* signature: 16 words, sha256 71327273c0b3b43f */
HLE_WRAP_EXPORT(_ZN2nn3hid13GetNpadStatesEPNS0_16NpadJoyDualStateEiRKj) { if (!hid_plugin_on()) { orig(c); return; } npad_states(c, 0, 0x28); }
/* signature: 16 words, sha256 71327273c0b3b43f */
HLE_WRAP_EXPORT(_ZN2nn3hid13GetNpadStatesEPNS0_11NpadGcStateEiRKj) { if (!hid_plugin_on()) { orig(c); return; } npad_states(c, STYLE_GC, 0x30); }
