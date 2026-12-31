/* Library applets - the system's own full-screen programs a game can call up: web pages
 * (the electronic manual, news), the software keyboard, the shop. The keyboard is the settings
 * menu's on-screen keyboard over the game, typed with a pad or the keyboard (Windows and Linux),
 * else a text box (Windows' own dialog; an alert on macOS, zenity's on Linux); the others
 * don't exist, so each behaves as if the player opened it and immediately backed out. */
#define _CRT_SECURE_NO_WARNINGS
#include "host.h"
#include "gpu_backend.h"
#include "frame_hooks.h"
#include "net.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "gpu_menu.h"
#include "hle_web_picks.h"
#include "mod_share_ui.h"

void watchdog_pause(int on);   /* debug_watchdog.c */
int menu_osk_run(const char *title, const char *guide, const char *initial, int min_len, int max_len, char *out, size_t cap);   /* gpu_menu.c */

#define R_CANCELED RESULT(162, 1)         /* "the user closed the applet" */
#define R_SWKBD_CANCELED RESULT(159, 1)   /* nn::swkbd's own: what ShowKeyboard returns for "back" */

/* ---- offline web pages ----------------------------------------------------------------- */
/* There is no browser. A page that is a list of switches - HDR's custom game modes (HewDraw Remix, utils/src/
 * game_modes.rs: held R at the ruleset, or the d-pad at a Local Wireless room) - is shown as a page of the settings
 * menu (gpu_menu.c menu_picks_run) instead, and answered with the URL the page itself would have gone to; every other
 * page returns at once, as if closed with the B button.
 *
 * How it was found: skyline-web (github.com/skyline-rs/skyline-web, src/lib.rs into_page_args) writes a plugin's page
 * to sd:/atmosphere/contents/<program id>/manual_html/html-document/<dir>.htdocs/ and passes "<dir>.htdocs/<page>" to
 * ShowOfflineHtmlPageArg's constructor; the plugin reads the answer from GetLastUrl. HDR's page (ui/docs/gamemodes.html
 * and toggles.js) lists each mode as toggle('<id>', ...) beside its <h2> name and textFocus('<help>'), the overhauls
 * as { id: '', name: '', desc: '' } in toggles.js with maxModes beside them, and Play goes to
 * http://localhost/<ids joined by '-'> (the overhaul first); B, its back button and "no modes" go to http://localhost/.
 * HDR unwraps every id it reads, so an id the page lists but HDR does not know would crash it: the placeholder
 * switches it ships ("TODO 4" ...) are left out.
 * Inferred, not measured on a console: the page's path is found by looking for ".htdocs/" in the argument's storage
 * (0x2000 bytes, as libnx's WebCommonConfig), and the return value is laid out as libnx's WebCommonReturnValue: the exit
 * reason (u32, 3 = "last URL", WebExitReason_LastUrl) at 0, the last URL (0x1000 bytes) at 8 and its size at 0x1008.
 * SSBU_WEB=<url> (tests): every offline page answered with that URL at once. */
#define SSBU_PROGRAM_ID "01006A800016E000"

static WebPicks modes_page;                    /* the page read last, its switches as left last (shown again next time) */
static int modes_on[MENU_PICKS], modes_cycle;
static char modes_url[0x1000], modes_names[240]; /* the last answer, and what it switched on as the page names it */

static int web_page_path(u64 arg, char *out, size_t cap) {
    enum { ARG_SIZE = 0x2000 };
    static const char key[] = ".htdocs/";
    for (u64 i = 0; i + sizeof key - 1 < ARG_SIZE; i++) {
        size_t k = 0;
        while (k < sizeof key - 1 && ld8(arg + i + k) == (u8)key[k]) k++;
        if (k < sizeof key - 1) continue;
        u64 start = i;
        while (start > 0 && i - start < 200 && ld8(arg + start - 1) >= 0x21 && ld8(arg + start - 1) < 0x7f) start--;
        size_t n = 0;
        for (u64 a = start; n + 1 < cap && a < ARG_SIZE; a++, n++) {
            u8 ch = ld8(arg + a);
            if (ch < 0x21 || ch >= 0x7f) break;
            out[n] = (char)ch;
        }
        out[n] = 0;
        return n > sizeof key - 1 && !strstr(out, "..");
    }
    return 0;
}

static char *read_text_file(const char *path) {
    FILE *f = fopen(path, "rb");
    if (!f) return NULL;
    fseek(f, 0, SEEK_END);
    long n = ftell(f);
    fseek(f, 0, SEEK_SET);
    char *t = n > 0 && n < (8 << 20) ? (char *)malloc((size_t)n + 1) : NULL;
    if (t && fread(t, 1, (size_t)n, f) == (size_t)n) t[n] = 0;
    else { free(t); t = NULL; }
    fclose(f);
    return t;
}

static void web_answer(u64 ret, const char *url) {
    if (!ret) return;
    size_t n = strlen(url);
    if (n > 0xFFF) n = 0xFFF;
    st32(ret, 3);   /* (WebExitReason_LastUrl) */
    for (size_t i = 0; i < n; i++) st8(ret + 8 + i, (u8)url[i]);
    st8(ret + 8 + n, 0);
    st64(ret + 0x1008, n + 1);
}

/* ---- the modes at the character select: a button beside its title (gpu_menu.c menu_corner) that says which are on and
 * opens the list. HDR opens its page there itself when Minus goes down (src/chara_select/player_port.rs, in its hook of the
 * screen's own loop), so the button, pressed with the hand and A, presses Minus for it. The page is answered at once with
 * the modes as they are and the list opens over the running game; Done presses Minus once more,
 * and that page is answered with what was picked. Every change is HDR's own code's.
 * The screen's loop (main+0x1a2b570, once a frame while it is up) is hooked for its object: +0x16c the kind of match and
 * +0x170 1 in Local Wireless, +0x250 the players (8 of {?, card}; a card's +0x390 is its controller, 8 the handheld's),
 * as HDR names them, and +0xdf0 the players' hands, 0x130 bytes each, the fingertip at +0xe0 (x, y from the middle of a
 * 1920x1080 picture, y up; found 2026-12-19 by memory snapshots while the stick moved, game 13.0.5). */
#define CSS_LOOP 0x7101a2b570ull
enum { ASK_NONE, ASK_LIST, ASK_SET };
static u64 css_next;
static volatile LONG css_running;              /* (inside the screen's loop: a page asked now is the character select's) */
static volatile LONG css_online;               /* (that screen is an arena's or Local Wireless's: no modes there) */
static volatile LONG css_seen, css_up;         /* GetTickCount of its last frame; 1 while it is up, for a match with modes */
static volatile LONG css_hot;                  /* a bit for each controller whose hand is on the button */
static int css_hdr;
static volatile LONG modes_ask, modes_ask_at;  /* Minus is held for HDR until its page comes */
static volatile LONG modes_listed;             /* the list is open over the character select */

static int modes_are_on(Cpu *c) {              /* (HDR forgets them by itself: a ruleset picked without R, another kind of match) */
    u64 fn = rt_symbol("hdr__game_modes__is_custom_mode");
    Cpu at = *c;                               /* (the caller's registers stay as they are) */
    if (!fn) return 0;
    rt_call(&at, fn);
    return at.x[0] & 1;
}
/* Off in every networked match. HDR keeps the modes to itself: a player sets the same ones as the others by hand, no game
 * tells another which are on, and two games with different ones play different matches (a desync). The mods' comparison
 * cannot hold them: it is made when a room is joined, before the modes are picked. HDR's own reset, on the game's thread:
 * at each frame of an online character select, and as any networked match is set up, rollback or not (modes_set_up), which
 * also catches the modes set before, or after the character select. HDR opens its list in an arena's room and at the Local
 * Wireless room list too (d-pad down: src/online.rs, game_modes.rs): there the page is answered at once (modes_barred). */
#define MODES_OFF_TEXT "Custom modes are off in online play"
static void modes_off(Cpu *c, const char *where) {
    if (!modes_are_on(c)) return;
    u64 fn = rt_symbol("hdr__game_modes__reset_custom_mode");
    if (!fn) { fprintf(stderr, "[web] %s: this HDR has no way to switch its modes off\n", where); return; }
    Cpu at = *c;
    rt_call(&at, fn);
    fprintf(stderr, "[web] %s: the modes are switched off (%s)\n", where, modes_names[0] ? modes_names : "not picked here");
    menu_toast(MODES_OFF_TEXT);
}
void web_modes_online(Cpu *c) { modes_off(c, "a networked match is set up"); }

/* The player record builder's hook, outside rollback's (which waits for the other game there, and is not there at all with
 * rollback off). The match block's melee mode is this match's at its set-up: 14 Online, 20 an arena's; a Local Wireless
 * room's is a local melee's. (hle_rb_core.c has the same addresses and numbers.) */
#ifndef MODES_MELEE_INFO
#define MODES_MELEE_INFO 0x71052c51b0ull
#endif
#define MODES_SET_UP_CALLER 0x710178f3b8ull
int net_match_on(void);   /* (hle_rb_core.c) */
static void modes_set_up(Cpu *c, const u64 args[8], void *ctx) {
    (void)args; (void)ctx;
    if (c->x[1] != 0 || c->x[30] != MODES_SET_UP_CALLER) return;   /* (player 1's record, for a match) */
    u8 melee = ld8(MODES_MELEE_INFO);
    if (melee == 14 || melee == 20 || ldn_active() || net_match_on()) web_modes_online(c);
}
/* Whether a page asked for now is an online one: the character select's own kind, else Local Wireless, or other players this
 * game sent to in the last 15 s (an arena; alone in one, the list opens, and the set-up switches the modes off). */
static int modes_barred(void) {
    u32 other;
    return css_running ? css_online : ldn_active() || net_recent_peers(&other, 1, 15000) > 0;
}
static const char *modes_now(Cpu *c) { return modes_url[0] && modes_are_on(c) ? modes_url : "http://localhost/"; }

static void modes_answer(const WebPicks *w, int ok) {
    web_picks_url(w, ok, modes_on, modes_cycle, modes_url, sizeof modes_url);
    modes_names[0] = 0;
    if (ok) web_picks_names(w, modes_on, modes_cycle, modes_names, sizeof modes_names);
    fprintf(stderr, "[web] %s: %s -> %s\n", w->title, ok ? "Play" : "backed out", modes_url);
}

static void modes_press(int ask) {
    InterlockedExchange(&modes_ask_at, (LONG)GetTickCount());
    InterlockedExchange(&modes_ask, ask);
}

static int css_pad_bit(u32 id) { return id < 8 ? 1 << id : id == 0x20 || id == 8 ? 1 << 8 : 0; }

#ifdef _WIN32
/* AppPopupManager::is_busy (main 13.0.5 +0x33678d0, singleton +0x532f820):
 * non-zero whenever a native Smash modal dialog ("A challenger approaches!",
 * "Leave this room?", etc.) is open over the character select screen. */
static int native_popup_busy(Cpu *c) {
    u64 mgr = ld64(0x710532f820ull);
    u64 impl = mgr >= 0x6000000000ull && mgr < 0x8000000000ull ? ld64(mgr + 8) : 0;
    if (impl < 0x6000000000ull || impl >= 0x8000000000ull) return 0;
    if (ld32(impl + 0xf8) || ld8(impl + 0x142)) return 1;
    u64 holder = ld64(impl + 0x110);
    u64 sub = holder >= 0x6000000000ull && holder < 0x8000000000ull ? ld64(holder + 0x80) : 0;
    if (sub < 0x6000000000ull || sub >= 0x8000000000ull) return 0;
    Cpu saved = *c;
    c->sp = (c->sp - 0x100) & ~0xFull;
    c->x[0] = sub;
    rt_call(c, 0x7101eefe30ull);
    int idle = (int)(c->x[0] & 1);
    *c = saved;
    return !idle;
}
#endif

static void css_loop(Cpu *c) {
    u64 css = c->x[0];
    u32 kind = ld32(css + 0x16c);
    int wireless = ld32(css + 0x170) == 1;
    int online = kind == 0x13 || wireless, has_modes = css_hdr && !online && (kind == 0 || kind == 0xb);
    if (online && css_hdr) modes_off(c, "an online character select");
    InterlockedExchange(&css_online, online);
    int hot = 0;
    u64 hands = ld64(css + 0xdf0), players = ld64(css + 0x250), end = ld64(css + 0x258);
    for (int i = 0; has_modes && hands && players && i < 8 && players + 0x10ull * i < end; i++) {
        u64 hand = hands + 0x130ull * i, card = ld64(players + 0x10ull * i + 8);
        if (!card || ld64(hand) != ld64(hands)) continue;
        union { u32 u; float f; } x = {ld32(hand + 0xe0)}, y = {ld32(hand + 0xe4)};
        if (menu_corner_hit(x.f, y.f)) hot |= css_pad_bit(ld32(card + 0x390));
    }
    InterlockedExchange(&css_hot, hot);
    InterlockedExchange(&css_seen, (LONG)GetTickCount());
    static int was_up, was_on = -1, was_hot, frame;
    int up = css_up;
    if (has_modes && (!up || !was_up || hot != was_hot || ++frame >= 15)) {
        int on = modes_are_on(c);
        if (on != was_on) fprintf(stderr, "[web] modes at the character select: %s\n", on ? modes_names : "none");
        menu_corner(on ? modes_names : "", hot != 0);
        was_on = on; was_hot = hot; frame = 0;
    }
    was_up = has_modes;
    InterlockedExchange(&css_up, has_modes);
    InterlockedExchange(&css_running, 1);
    rt_call(c, css_next);
    InterlockedExchange(&css_running, 0);
#ifdef _WIN32
    if (wireless && mod_room_enabled()) {
        /* +0x200 is the displayed ui_chara even on a peer missing that fighter
         * (where the native portrait resolves to Mario). Remote pad = -1. */
        u64 ui[8] = {0};
        int pads[8];
        players = ld64(css + 0x250); end = ld64(css + 0x258);
        for (int i = 0; i < 8; i++) {
            u64 card = players && players + 16ull * i < end ? ld64(players + 16ull * i + 8) : 0;
            pads[i] = card ? (int)ld32(card + 0x390) : -1;
            if (card) ui[i] = ld64(card + 0x200) & 0xffffffffffull;
        }
        ShareHand at[8] = {0};
        hands = ld64(css + 0xdf0);
        for (int i = 0; hands && i < 8; i++) {
            u64 hand = hands + 0x130ull * i;
            if (!players || players + 16ull * i >= end || ld64(hand) != ld64(hands)) continue;
            /* The remote card also has a hand record, but no visible glove. */
            float y = *P(float, hand + 0xe4);
            at[i] = (ShareHand){*P(float, hand + 0xe0), y, pads[i] >= 0 && pads[i] < 8, pads[i]};
        }
        mod_room_hands(at);
        mod_room_cards(ui, pads);
        mod_room_popup(native_popup_busy(c));
    }
#endif
}

/* From the game's pad reads (hle_hid.c): the hook, put in once HDR is loaded, and what the list was left with. */
void web_modes_poll(void) {
    static volatile LONG last, hooked;
    LONG now = (LONG)GetTickCount(), was = last;
    if ((u32)(now - was) < 50 || InterlockedCompareExchange(&last, now, was) != was) return;
    if (!hooked) {
        static int skip;
        if (skip++ % 20) return;
        int hdr = !!rt_symbol("hdr__game_modes__is_custom_mode");
        int needed = hdr;
#ifdef _WIN32
        needed |= mod_room_enabled();
#endif
        if (!needed || InterlockedExchange(&hooked, 1)) return;
        css_hdr = hdr;
        if (hdr && !frame_hook_add(FRAME_HOOK_RECORD, FRAME_ORDER_ROLLBACK - 50, modes_set_up, NULL, NULL))
            fprintf(stderr, "[web] no room for the match set-up's hook: modes may stay on online\n");
        css_next = rt_hook_function(CSS_LOOP, rt_native(css_loop, "the character select's loop"));
        return;
    }
    if (css_up && now - css_seen > 500) {
        InterlockedExchange(&css_up, 0);
        InterlockedExchange(&css_hot, 0);
        menu_corner(NULL, 0);
    }
    if (modes_listed) {
        int ok = menu_picks_done(modes_on, &modes_cycle);
        if (ok >= 0) {
            InterlockedExchange(&modes_listed, 0);
            if (ok) modes_press(ASK_SET);
        }
    }
    LONG ask = modes_ask;
    if (ask && now - modes_ask_at > 2000 && InterlockedCompareExchange(&modes_ask, ASK_NONE, ask) == ask) {
        fprintf(stderr, "[web] modes at the character select: HDR did not ask for its page\n");
        menu_toast(ask == ASK_SET ? "The modes did not change" : "Hold R while picking a ruleset to choose modes");
    }
}

/* A controller's buttons on their way to the game: A with the hand on the button opens the list instead (held from the
 * game until it is let go), and Minus goes down while HDR is to open its page. */
void web_modes_pad(u32 id, u64 *buttons) {
#ifdef _WIN32
    if (mod_room_enabled()) {
        u64 mgr = ld64(0x710532f820ull);
        u64 impl = mgr >= 0x6000000000ull && mgr < 0x8000000000ull ? ld64(mgr + 8) : 0;
        if (impl >= 0x6000000000ull && impl < 0x8000000000ull && (ld32(impl + 0xf8) || ld8(impl + 0x142)))
            mod_room_popup(1);
    }
    mod_room_pad(id, buttons);
#endif
    enum { A = 1 << 0, MINUS = 1 << 11 };
    static volatile LONG held, taken;
    int bit = css_pad_bit(id);
    if (!css_up && !taken) { if (!(*buttons & A)) InterlockedAnd(&held, ~bit); else InterlockedOr(&held, bit); return; }
    if (!(*buttons & A)) { InterlockedAnd(&held, ~bit); InterlockedAnd(&taken, ~bit); }
    else if (!(InterlockedOr(&held, bit) & bit) && css_up && (css_hot & bit)) {
        InterlockedOr(&taken, bit);
        if (!modes_ask && !modes_listed) modes_press(ASK_LIST);
    }
    if (taken & bit) *buttons &= ~(u64)A;
    if (modes_ask) *buttons |= MINUS;
}

HLE(_ZN2nn3web19ShowOfflineHtmlPageEPNS0_26OfflineHtmlPageReturnValueERKNS0_22ShowOfflineHtmlPageArgE) {
    u64 ret = c->x[0], arg = c->x[1];
    c->x[0] = 0;
    const char *fixed = getenv("SSBU_WEB");
    if (fixed && *fixed) {
        fprintf(stderr, "[web] offline page answered with SSBU_WEB: %s\n", fixed);
        web_answer(ret, fixed);
        InterlockedExchange(&modes_ask, ASK_NONE);
        return;
    }
    char page[512];
    if (!arg || !web_page_path(arg, page, sizeof page)) return;
    char dir[900], path[1200];
    snprintf(dir, sizeof dir, "%s/../skyline/sd/atmosphere/contents/" SSBU_PROGRAM_ID "/manual_html/html-document/%s",
             rt_data_dir ? rt_data_dir : ".", page);
    snprintf(path, sizeof path, "%s", dir);
    char *slash = strrchr(dir, '/');
    if (slash) slash[1] = 0;
    char *html = read_text_file(path);
    if (!html) { fprintf(stderr, "[web] offline page %s: not found, closed\n", page); return; }
    snprintf(path, sizeof path, "%stoggles.js", dir);
    char *js = read_text_file(path);
    if (css_running && menu_picks_busy()) {   /* (the list is open already) */
        free(html);
        free(js);
        web_answer(ret, modes_now(c));
        return;
    }
    WebPicks *w = &modes_page;
    int is_picks = web_picks_read(html, js, w);
    free(html);
    free(js);
    if (!is_picks) { fprintf(stderr, "[web] offline page %s: no browser here, closed\n", page); return; }
    if (modes_barred()) {   /* (the game's thread is not held in an online room, for modes that would be switched off) */
        InterlockedExchange(&modes_ask, ASK_NONE);
        web_answer(ret, "http://localhost/");
        menu_toast(MODES_OFF_TEXT);
        return;
    }
    if (css_running) {
        int set = modes_ask == ASK_SET;
        if (set) modes_answer(w, 1);
        else if (menu_picks_open(w->title, w->toggles, w->n, w->max_on, w->cycle, w->ncycle, modes_on, modes_cycle, 1))
            InterlockedExchange(&modes_listed, 1);
        InterlockedExchange(&modes_ask, ASK_NONE);
        web_answer(ret, set ? modes_url : modes_now(c));
        return;
    }
    watchdog_pause(1);
    int ok = menu_picks_run(w->title, w->toggles, w->n, w->max_on, w->cycle, w->ncycle, modes_on, &modes_cycle);
    watchdog_pause(0);
    if (ok < 0) { fprintf(stderr, "[web] %s: no frame to draw it over, closed\n", w->title); return; }
    modes_answer(w, ok);
    web_answer(ret, modes_url);
}
HLE(_ZN2nn3web11ShowWebPageEPNS0_18WebPageReturnValueERKNS0_14ShowWebPageArgE) { c->x[0] = 0; }
HLE(_ZN2nn3web13ShowLobbyPageEPNS0_20LobbyPageReturnValueERKNS0_16ShowLobbyPageArgE) { c->x[0] = 0; }
HLE(_ZN2nn3web16ShowYouTubeVideoEPNS0_18WebPageReturnValueERKNS0_19ShowYouTubeVideoArgE) { c->x[0] = 0; }

/* ---- the software keyboard: a text box --------------------------------------------- */
/* ShowKeyboard(String *out, const ShowKeyboardArg *arg). The argument starts with the
 * KeyboardConfig: header text (u16[65]) at 0x24, sub text (u16[129]) at 0xA6, guide text
 * (u16[257]) at 0x1A8, maximum and minimum length at 0x3AC/0x3B0, "new lines allowed" and
 * "answer in UTF-8" at 0x3BC/0x3BD; the initial text lies in the work buffer (pointer at
 * 0x4D0) at the offset and length (in characters) at 0x3C0/0x3C4. The answer goes to
 * out = {pointer, size in bytes}, NUL-terminated; 0 means OK, R_SWKBD_CANCELED backed out. */
#ifdef _WIN32
enum { ID_TEXT = 100, ID_EDIT = 101 };

typedef struct Keyboard {
    WCHAR header[66], sub[130], guide[258], text[1024];
    int max_len, min_len, multiline;
} Keyboard;

static void guest_text(WCHAR *dst, size_t cap, u64 src, size_t max) {
    size_t n = 0;
    while (n + 1 < cap && n < max && ld16(src + 2 * n)) { dst[n] = (WCHAR)ld16(src + 2 * n); n++; }
    dst[n] = 0;
}

static INT_PTR CALLBACK keyboard_proc(HWND dlg, UINT msg, WPARAM w, LPARAM l) {
    Keyboard *k = (Keyboard *)GetWindowLongPtrW(dlg, DWLP_USER);
    switch (msg) {
    case WM_INITDIALOG: {
        k = (Keyboard *)l;
        SetWindowLongPtrW(dlg, DWLP_USER, (LONG_PTR)k);
        WCHAR prompt[600] = L"";   /* header, sub text, then the guide (the box's placeholder on the console) */
        if (k->header[0]) wcscat(prompt, k->header);
        if (k->sub[0]) { if (prompt[0]) wcscat(prompt, L"\n"); wcscat(prompt, k->sub); }
        if (k->guide[0]) {
            int bracket = prompt[0] != 0;
            if (bracket) wcscat(prompt, L"\n(");
            wcscat(prompt, k->guide);
            if (bracket) wcscat(prompt, L")");
        }
        SetDlgItemTextW(dlg, ID_TEXT, prompt[0] ? prompt : L"Enter text");
        SendDlgItemMessageW(dlg, ID_EDIT, EM_LIMITTEXT, (WPARAM)k->max_len, 0);
        SetDlgItemTextW(dlg, ID_EDIT, k->text);
        SendDlgItemMessageW(dlg, ID_EDIT, EM_SETSEL, 0, -1);
        SetFocus(GetDlgItem(dlg, ID_EDIT));
        return FALSE;   /* (focus set) */
    }
    case WM_COMMAND:
        if (LOWORD(w) == IDOK) {
            GetDlgItemTextW(dlg, ID_EDIT, k->text, sizeof k->text / sizeof *k->text);
            if ((int)wcslen(k->text) < k->min_len) { MessageBeep(MB_ICONWARNING); return TRUE; }
            EndDialog(dlg, 1);
            return TRUE;
        }
        if (LOWORD(w) == IDCANCEL) { EndDialog(dlg, 0); return TRUE; }
        break;
    }
    (void)l;
    return FALSE;
}

/* An in-memory dialog template: a prompt, a text box, OK and Cancel. */
static WORD *put_words(WORD *p, const WCHAR *s) { do *p++ = *s; while (*s++); return p; }
static WORD *put_item(WORD *p, DWORD style, short x, short y, short cx, short cy, WORD id, WORD cls, const WCHAR *text) {
    p = (WORD *)(((ULONG_PTR)p + 3) & ~(ULONG_PTR)3);   /* items are DWORD-aligned */
    DLGITEMTEMPLATE *it = (DLGITEMTEMPLATE *)p;
    it->style = style | WS_CHILD | WS_VISIBLE;
    it->dwExtendedStyle = 0;
    it->x = x; it->y = y; it->cx = cx; it->cy = cy; it->id = id;
    p = (WORD *)(it + 1);
    *p++ = 0xFFFF; *p++ = cls;   /* a predefined class: 0x80 button, 0x81 edit, 0x82 static */
    p = put_words(p, text);
    *p++ = 0;                    /* no creation data */
    return p;
}

static int ask_text(Keyboard *k) {
    static WORD buf[1024];
    memset(buf, 0, sizeof buf);
    DLGTEMPLATE *t = (DLGTEMPLATE *)buf;
    t->style = DS_MODALFRAME | DS_SETFONT | DS_CENTER | WS_POPUP | WS_CAPTION | WS_SYSMENU;
    t->cdit = 4;
    t->cx = 300; t->cy = k->multiline ? 140 : 92;
    WORD *p = (WORD *)(t + 1);
    *p++ = 0; *p++ = 0;                           /* no menu, the default class */
    p = put_words(p, L"Super Smash Bros. Ultimate - keyboard");
    *p++ = 10;                                    /* font size */
    p = put_words(p, L"Segoe UI");
    short edit_h = k->multiline ? 60 : 14, y = 44;
    p = put_item(p, SS_LEFT, 8, 6, 284, 34, ID_TEXT, 0x82, L"");
    p = put_item(p, WS_BORDER | WS_TABSTOP | ES_AUTOHSCROLL | (k->multiline ? ES_MULTILINE | ES_AUTOVSCROLL | ES_WANTRETURN : 0),
                 8, y, 284, edit_h, ID_EDIT, 0x81, L"");
    y = (short)(y + edit_h + 10);
    p = put_item(p, BS_DEFPUSHBUTTON | WS_TABSTOP, 186, y, 50, 14, IDOK, 0x80, L"OK");
    put_item(p, BS_PUSHBUTTON | WS_TABSTOP, 242, y, 50, 14, IDCANCEL, 0x80, L"Cancel");
    watchdog_pause(1);   /* (the game waits for the dialog: no frames meanwhile) */
    int ok = DialogBoxIndirectParamW(GetModuleHandleW(NULL), t, (HWND)gfx_window_handle(), keyboard_proc, (LPARAM)k) == 1;
    watchdog_pause(0);
    return ok;
}

HLE(_ZN2nn5swkbd12ShowKeyboardEPNS0_6StringERKNS0_15ShowKeyboardArgE) {
    u64 out = c->x[0], arg = c->x[1];
    static Keyboard k;
    memset(&k, 0, sizeof k);
    guest_text(k.header, 66, arg + 0x24, 64);
    guest_text(k.sub, 130, arg + 0xA6, 128);
    guest_text(k.guide, 258, arg + 0x1A8, 256);
    k.max_len = (int)ld32(arg + 0x3AC);
    k.min_len = (int)ld32(arg + 0x3B0);
    if (k.max_len <= 0 || k.max_len > 1000) k.max_len = 1000;
    if (k.min_len < 0 || k.min_len > k.max_len) k.min_len = 0;
    k.multiline = ld8(arg + 0x3BC) != 0;
    int utf8 = ld8(arg + 0x3BD) != 0;
    u64 work = ld64(arg + 0x4D0);
    u32 offset = ld32(arg + 0x3C0), length = ld32(arg + 0x3C4);
    if (work && length) guest_text(k.text, 1024, work + offset, length < 1000 ? length : 1000);
    /* the menu's on-screen keyboard over the game (pad or keyboard, as the console's own keyboard; the
     * header as its title, the guide greyed in the empty box), unless SSBU_SWKBD=dialog or the renderer
     * can't show a frame again (none shown yet). Several lines allowed: typed on one. */
    int ok = -1;
    const char *how = getenv("SSBU_SWKBD");
    if (how && !_strnicmp(how, "text:", 5)) {
        /* (tests: headless runs walked by SSBU_SEQ) answered at once: that text, or the game's own when empty */
        if (how[5]) MultiByteToWideChar(CP_UTF8, 0, how + 5, -1, k.text, 1024);
        char asked[200];
        WideCharToMultiByte(CP_UTF8, 0, k.header[0] ? k.header : k.guide, -1, asked, sizeof asked, NULL, NULL);
        fprintf(stderr, "[swkbd] \"%s\" (%d to %d characters%s) answered with SSBU_SWKBD's text (%d characters)\n", asked,
                k.min_len, k.max_len, k.multiline ? ", several lines" : "", (int)wcslen(k.text));
        ok = 1;
    } else if (!(how && !_stricmp(how, "dialog"))) {
        static char title[400], guide[800], initial[4096], typed[4096];
        WCHAR head[200] = L"";   /* the header, then the sub text */
        _snwprintf(head, 199, L"%ls%ls%ls", k.header, k.header[0] && k.sub[0] ? L": " : L"", k.sub);
        WideCharToMultiByte(CP_UTF8, 0, head, -1, title, sizeof title, NULL, NULL);
        WideCharToMultiByte(CP_UTF8, 0, k.guide, -1, guide, sizeof guide, NULL, NULL);
        WideCharToMultiByte(CP_UTF8, 0, k.text, -1, initial, sizeof initial, NULL, NULL);
        watchdog_pause(1);
        ok = menu_osk_run(title, guide, initial, k.min_len, k.max_len, typed, sizeof typed);
        watchdog_pause(0);
        if (ok == 1) MultiByteToWideChar(CP_UTF8, 0, typed, -1, k.text, 1024);
        fprintf(stderr, "[swkbd] \"%s\" (%d to %d characters): %s\n", title[0] ? title : guide, k.min_len, k.max_len,
                ok == 1 ? "typed on the on-screen keyboard" : ok == 0 ? "cancelled" : "no frame to draw it over: the dialog");
    }
    if (ok < 0) ok = ask_text(&k);
    /* the text (also on Cancel: what the box held, as the console's keyboard reports it) */
    u64 ptr = out ? ld64(out) : 0, size = out ? ld64(out + 8) : 0;
    if (ptr && size >= (utf8 ? 1u : 2u)) {
        if (utf8) {
            char buf[4096];
            int n = WideCharToMultiByte(CP_UTF8, 0, k.text, -1, buf, sizeof buf, NULL, NULL);
            if (n <= 0) { buf[0] = 0; n = 1; }
            if ((u64)n > size) { n = (int)size; buf[n - 1] = 0; }
            memcpy(G2W(ptr, (size_t)n), buf, (size_t)n);
        } else {
            size_t n = wcslen(k.text), room = (size_t)(size / 2) - 1;
            if (n > room) n = room;
            for (size_t i = 0; i < n; i++) st16(ptr + 2 * i, k.text[i]);
            st16(ptr + 2 * n, 0);
        }
    }
    c->x[0] = ok ? 0 : R_SWKBD_CANCELED;
}

#else
/* Linux: the settings menu's on-screen keyboard, as on Windows; the text box (SSBU_SWKBD=dialog, or
 * before the first frame) is zenity's (GNOME's dialog tool), else kdialog's, else the terminal's.
 * macOS: an alert over the game's window (macos/window.m: AppKit's, on the main thread; it shows
 * in the game's full-screen space too, and takes the keyboard), else the terminal's. */
#include <spawn.h>
#include <strings.h>
#include <sys/wait.h>
#include <unistd.h>

extern char **environ;

static size_t utf8_of(const u16 *w, size_t n, char *out, size_t cap) {   /* UTF-16 -> UTF-8 */
    size_t o = 0;
    for (size_t i = 0; i < n && w[i]; i++) {
        u32 c = w[i];
        if (c >= 0xD800 && c < 0xDC00 && i + 1 < n && w[i + 1] >= 0xDC00 && w[i + 1] < 0xE000) c = 0x10000 + ((c - 0xD800) << 10) + (w[++i] - 0xDC00);
        u8 b[4];
        int k = c < 0x80 ? (b[0] = (u8)c, 1) : c < 0x800 ? (b[0] = (u8)(0xC0 | c >> 6), b[1] = (u8)(0x80 | (c & 63)), 2)
              : c < 0x10000 ? (b[0] = (u8)(0xE0 | c >> 12), b[1] = (u8)(0x80 | (c >> 6 & 63)), b[2] = (u8)(0x80 | (c & 63)), 3)
              : (b[0] = (u8)(0xF0 | c >> 18), b[1] = (u8)(0x80 | (c >> 12 & 63)), b[2] = (u8)(0x80 | (c >> 6 & 63)), b[3] = (u8)(0x80 | (c & 63)), 4);
        if (o + (size_t)k + 1 > cap) break;
        memcpy(out + o, b, (size_t)k);
        o += (size_t)k;
    }
    out[o] = 0;
    return o;
}

static size_t utf16_of(const char *s, u16 *out, size_t cap) {   /* UTF-8 -> UTF-16 */
    size_t o = 0;
    const u8 *p = (const u8 *)s;
    while (*p && o + 1 < cap) {
        u32 c = *p++;
        int more = c >= 0xF0 ? 3 : c >= 0xE0 ? 2 : c >= 0xC0 ? 1 : 0;
        if (more) c &= 0x3F >> more;
        while (more-- && (*p & 0xC0) == 0x80) c = c << 6 | (*p++ & 63);
        if (c >= 0x10000) {
            if (o + 2 >= cap) break;
            c -= 0x10000;
            out[o++] = (u16)(0xD800 + (c >> 10));
            out[o++] = (u16)(0xDC00 + (c & 0x3FF));
        } else out[o++] = (u16)c;
    }
    out[o] = 0;
    return o;
}

static size_t count16(const u16 *w) { size_t n = 0; while (w[n]) n++; return n; }

#ifdef __APPLE__
/* (macos/window.m) 1 OK (the answer in text), 0 cancelled, -1 no window */
int rt_window_ask_text(const char *prompt, const char *initial, char *text, size_t cap);
#else
/* Run a dialog program; its standard output (trailing newline dropped) into out. Returns its
 * exit status, or -1 if it could not run. */
static int run_dialog(char *const argv[], char *out, size_t cap) {
    int fds[2];
    if (pipe(fds)) return -1;
    posix_spawn_file_actions_t fa;
    posix_spawn_file_actions_init(&fa);
    posix_spawn_file_actions_adddup2(&fa, fds[1], 1);
    posix_spawn_file_actions_addclose(&fa, fds[0]);
    pid_t pid;
    int err = posix_spawnp(&pid, argv[0], &fa, NULL, argv, environ);
    posix_spawn_file_actions_destroy(&fa);
    close(fds[1]);
    if (err) { close(fds[0]); return -1; }
    size_t n = 0;
    for (ssize_t r; n + 1 < cap && (r = read(fds[0], out + n, cap - 1 - n)) != 0;) {
        if (r < 0) { if (errno == EINTR) continue; break; }
        n += (size_t)r;
    }
    out[n] = 0;
    close(fds[0]);
    int status;
    while (waitpid(pid, &status, 0) < 0 && errno == EINTR) {}
    if (n && out[n - 1] == '\n') out[--n] = 0;
    return WIFEXITED(status) ? WEXITSTATUS(status) : -1;
}
#endif

/* Ask for the text: 1 OK (answer in text), 0 cancelled. */
static int ask_text_now(const char *prompt, const char *initial, int multiline, char *text, size_t cap) {
#ifdef __APPLE__
    (void)multiline;   /* (one line, as on Linux) */
    int r = rt_window_ask_text(prompt, initial, text, cap);
    if (r >= 0) return r;
#else
    char marked[4096];   /* (zenity reads its text as Pango markup) */
    size_t m = 0;
    for (const char *q = prompt; *q && m + 6 < sizeof marked; q++) {
        const char *e = *q == '&' ? "&amp;" : *q == '<' ? "&lt;" : *q == '>' ? "&gt;" : NULL;
        if (e) { memcpy(marked + m, e, strlen(e)); m += strlen(e); } else marked[m++] = *q;
    }
    marked[m] = 0;
    char *zenity_line[] = {"zenity", "--entry", "--title=Super Smash Bros. Ultimate - keyboard", "--width=480", "--text", marked,
                           "--entry-text", (char *)initial, NULL};
    char *kdialog[] = {"kdialog", "--title", "Super Smash Bros. Ultimate - keyboard", "--inputbox", (char *)prompt, (char *)initial, NULL};
    (void)multiline;   /* (the answer is one line: new lines are rare in what the game asks for) */
    int r = run_dialog(zenity_line, text, cap);
    if (r == 0) return 1;
    if (r == 1) return 0;   /* Cancel */
    r = run_dialog(kdialog, text, cap);
    if (r == 0) return 1;
    if (r == 1) return 0;
#endif
    if (isatty(0)) {   /* no dialog program: the terminal the game runs in */
        fprintf(stderr, "\n[keyboard] %s\n[keyboard] text (empty line keeps \"%s\"): ", prompt, initial);
        if (!fgets(text, (int)cap, stdin)) return 0;
        text[strcspn(text, "\r\n")] = 0;
        if (!text[0]) snprintf(text, cap, "%s", initial);
        return 1;
    }
#ifdef __APPLE__
    fprintf(stderr, "[keyboard] no window or terminal: answering with the initial text\n");
#else
    fprintf(stderr, "[keyboard] no zenity, kdialog or terminal: answering with the initial text\n");
#endif
    snprintf(text, cap, "%s", initial);
    return 1;
}

static int ask_text(const char *prompt, const char *initial, int multiline, char *text, size_t cap) {
    watchdog_pause(1);   /* (the game waits for the dialog: no frames meanwhile) */
    int ok = ask_text_now(prompt, initial, multiline, text, cap);
    watchdog_pause(0);
    return ok;
}

HLE(_ZN2nn5swkbd12ShowKeyboardEPNS0_6StringERKNS0_15ShowKeyboardArgE) {
    u64 out = c->x[0], arg = c->x[1];
    static u16 header[66], sub[130], guide[258], initial[1024], answer[1024];
    u16 *texts[3] = {header, sub, guide};
    const u64 at[3] = {0x24, 0xA6, 0x1A8};
    const size_t max[3] = {64, 128, 256};
    for (int t = 0; t < 3; t++) {
        size_t n = 0;
        while (n < max[t] && ld16(arg + at[t] + 2 * n)) { texts[t][n] = ld16(arg + at[t] + 2 * n); n++; }
        texts[t][n] = 0;
    }
    int max_len = (int)ld32(arg + 0x3AC), min_len = (int)ld32(arg + 0x3B0);
    if (max_len <= 0 || max_len > 1000) max_len = 1000;
    if (min_len < 0 || min_len > max_len) min_len = 0;
    int multiline = ld8(arg + 0x3BC) != 0, utf8 = ld8(arg + 0x3BD) != 0;
    u64 work = ld64(arg + 0x4D0);
    u32 offset = ld32(arg + 0x3C0), length = ld32(arg + 0x3C4);
    size_t ni = 0;
    if (work && length) for (; ni < length && ni < 1000 && ld16(work + offset + 2 * ni); ni++) initial[ni] = ld16(work + offset + 2 * ni);
    initial[ni] = 0;
    /* header, sub text, then the guide (the box's placeholder on the console) */
    char prompt[2048] = "", part[1024], init8[4096], text8[4096];
    for (int t = 0; t < 3; t++) {
        if (!texts[t][0]) continue;
        utf8_of(texts[t], count16(texts[t]), part, sizeof part);
        size_t l = strlen(prompt);
        snprintf(prompt + l, sizeof prompt - l, t == 2 && l ? "\n(%s)" : l ? "\n%s" : "%s", part);
    }
    if (!prompt[0]) snprintf(prompt, sizeof prompt, "Enter text");
    utf8_of(initial, ni, init8, sizeof init8);
    int ok;
    size_t n;
    const char *how = getenv("SSBU_SWKBD");
    for (;;) {
        if (how && !strncasecmp(how, "text:", 5)) {   /* (tests: answered at once, as on Windows) */
            snprintf(text8, sizeof text8, "%s", how[5] ? how + 5 : init8);
            fprintf(stderr, "[swkbd] answered with SSBU_SWKBD's text (%d bytes)\n", (int)strlen(text8));
            ok = 1;
        } else {
            ok = -1;
            if (!(how && !strcasecmp(how, "dialog"))) {
                /* the settings menu's on-screen keyboard over the game, as on Windows (the header and
                 * sub text as its title, the guide greyed in the empty box); -1 before any frame is
                 * shown, and always on macOS, whose renderer shows none again: the text box then */
                char title[600], head8[200], sub8[400], guide8[800];
                utf8_of(header, count16(header), head8, sizeof head8);
                utf8_of(sub, count16(sub), sub8, sizeof sub8);
                utf8_of(guide, count16(guide), guide8, sizeof guide8);
                snprintf(title, sizeof title, "%s%s%s", head8, head8[0] && sub8[0] ? ": " : "", sub8);
                watchdog_pause(1);
                ok = menu_osk_run(title, guide8, init8, min_len, max_len, text8, sizeof text8);
                watchdog_pause(0);
                fprintf(stderr, "[swkbd] \"%s\" (%d to %d characters): %s\n", title[0] ? title : guide8, min_len, max_len,
                        ok == 1 ? "typed on the on-screen keyboard" : ok == 0 ? "cancelled" : "no frame to draw it over: the text box");
            }
            if (ok < 0) ok = ask_text(prompt, init8, multiline, text8, sizeof text8);
        }
        n = utf16_of(ok ? text8 : init8, answer, sizeof answer / sizeof *answer);
        if ((int)n > max_len) answer[n = (size_t)max_len] = 0;
        if (!ok || (int)n >= min_len) break;
        snprintf(init8, sizeof init8, "%s", text8);   /* too short: ask again */
    }
    u64 ptr = out ? ld64(out) : 0, size = out ? ld64(out + 8) : 0;
    if (ptr && size >= (utf8 ? 1u : 2u)) {
        if (utf8) {
            char buf[4096];
            size_t m = utf8_of(answer, n, buf, sizeof buf) + 1;
            if (m > size) { m = (size_t)size; buf[m - 1] = 0; }
            memcpy(G2W(ptr, m), buf, m);
        } else {
            size_t room = (size_t)(size / 2) - 1, k = n < room ? n : room;
            for (size_t i = 0; i < k; i++) st16(ptr + 2 * i, answer[i]);
            st16(ptr + 2 * k, 0);
        }
    }
    c->x[0] = ok ? 0 : R_SWKBD_CANCELED;
}
#endif

/* The shop: unavailable offline. */
HLE(_ZN2nn2ec19ShowShopProductListEPKNS0_5NsUidEiPKcRKNS_7account10UserHandleE) { c->x[0] = R_CANCELED; }
HLE(_ZN2nn2ec22ShowShopProductDetailsENS0_5NsUidERKNS_7account10UserHandleE) { c->x[0] = R_CANCELED; }
HLE(_ZN2nn2ec24ShowShopAddOnContentListENS_13ApplicationIdE) { c->x[0] = R_CANCELED; }
HLE(_ZN2nn2ec24ShowShopAddOnContentListENS_13ApplicationIdERKNS_7account10UserHandleE) { c->x[0] = R_CANCELED; }

/* A friend's profile page. */
HLE(_ZN2nn7friends18ShowUserDetailInfoERKNS_7account3UidERKNS1_23NetworkServiceAccountIdERKNS0_15InAppScreenNameESA_) { c->x[0] = 0; }
