/* Skyline plugins (docs/SKYLINE.md): the code GameBanana's moveset and new-character mods ship
 * (plugin.nro, Switch code built with skyline-rs), recompiled like the game's own NROs
 * (tools/recomp.py) and run here as Skyline runs them on the console.
 *
 *   loading  once the game mounts its RomFS (nn::fs::MountRom, as Skyline does), each module
 *            named in <data dir>/../skyline/plugins.txt is loaded (rt_load_nro_named) and its
 *            `main` run
 *   Skyline  the C API plugins import from Skyline itself: A64HookFunction (through the
 *            dispatch tables, rt_hook_function), getRegionAddress, sky_memcpy, the logger,
 *            get_program_id, get_plugin_addresses
 *   nn::ro   LookupSymbol answers from the runtime's symbols, which have the native plugins'
 *            names too: that is how plugins find Smashline
 *   Smashline 2, natively: the scripts plugins install (smashline_install_*), put into each
 *            fighter's agents as the game creates them (the create_agent functions, hooked)
 *
 * SSBU_SKYLINE_LOG=0 quiets the log of each call. */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "hle_paramconfig.h"
#include "host.h"

u64 rt_wrap_symbol(const char *name, GuestFn *fn);   /* (host.c) */
void fs_mount_sd(void);                              /* (hle_fs.c) */

#define MAIN_BASE 0x7100000000ull
#define PROGRAM_ID 0x01006A800016E000ull
#define R_NOT_FOUND RESULT(22, 1100)

static int quiet;
#define LOG(...) do { if (!quiet) { fprintf(stderr, "[skyline] " __VA_ARGS__); fputc('\n', stderr); } } while (0)

static const char *guest_str(u64 a) { return a ? P(const char, a) : "(null)"; }

/* ---- what the console's Skyline provides ------------------------------------------- */
/* (region: 0 text, 1 rodata, 2 data, 3 bss, 4 heap) - main's segments, from its MOD0 */
HLE(getRegionAddress) {
    u32 region = (u32)c->x[0] & 0xFF;
    u64 mod0 = MAIN_BASE + *P(u32, MAIN_BASE + 4);
    u64 addr = 0;
    if (region == 0) addr = MAIN_BASE;
    else if (region == 1) addr = MAIN_BASE + 0x39c9000;   /* (main 13.0.5's rodata and data: dump/exefs/main's segments) */
    else if (region == 2) addr = MAIN_BASE + 0x4f17000;
    else if (region == 3) addr = mod0 + *P(i32, mod0 + 8);
    else LOG("getRegionAddress(%u): not known here, 0", region);
    c->x[0] = addr;
}

/* Every hook target, "<module> <offset>" a line in <data dir>/../skyline/hooks.txt: the next build
 * makes the ones the game also calls directly reach their hooks too (tools/recomp.py hookable). */
int live_game(void);   /* (hle_live.c: game functions that plugins change run live) */
static void note_hook_target(u64 target) {
#ifdef _WIN32
    if (live_game()) return;   /* (what plugins hook runs live: no build has anything to add) */
#endif
    char where[96], line[128], path[1200];
    rt_describe(target, where, sizeof where);
    char *plus = strchr(where, '+');
    if (!plus || strncmp(plus, "+0x", 3)) return;
    *plus = 0;
    snprintf(line, sizeof line, "%s %s\n", where, plus + 3);
    snprintf(path, sizeof path, "%s/../skyline/hooks.txt", rt_data_dir);
    FILE *f = fopen(path, "r");
    char have[128];
    while (f && fgets(have, sizeof have, f))
        if (!strcmp(have, line)) { fclose(f); return; }
    if (f) fclose(f);
    if ((f = fopen(path, "a"))) { fputs(line, f); fclose(f); }
}

static void note_inline_point(u64 at) {
    char where[96], line[128], path[1200], have[128];
    rt_describe(at, where, sizeof where);
    char *plus = strchr(where, '+');
    if (!plus || strncmp(plus, "+0x", 3)) return;
    *plus = 0;
    snprintf(line, sizeof line, "%s %s inline\n", where, plus + 3);
    snprintf(path, sizeof path, "%s/../skyline/hooks.txt", rt_data_dir);
    FILE *f = fopen(path, "r");
    while (f && fgets(have, sizeof have, f))
        if (!strcmp(have, line)) { fclose(f); return; }
    if (f) fclose(f);
    if ((f = fopen(path, "a"))) { fputs(line, f); fclose(f); }
}

/* Plugins built for game 13.0.4 (a moveset's lib_paramconfig or Smashline code, say): main's code
 * moved by these amounts in 13.0.5 (address pairs of plugins released for both: Smashline's 13.0.5
 * commit, One Slot Effects' two builds, HewDraw Remix's 13.0.5 offsets; tools/ports/ has the CSK
 * Collection's, ported whole). A function hook that misses a function start moves by its region's
 * amount when that lands on one; nothing else is moved (an inline hook or a patch can't be checked). */
static const struct { u64 from, to; i64 by; } MOVED_IN_13_0_5[] = {
    {0x16b0000, 0x1792000, -0x1a0}, {0x1792000, 0x17d0000, -0xe0}, {0x17d0000, 0x17f1000, -0x40},
    {0x2310000, 0x2335000, 0x1bc}, {0x2335000, 0x2630000, 0x450}, {0x297d000, 0x2990000, 0x490},
    {0x3097000, 0x39c9000, 0x5b0},
};
int rt_is_function(u64 addr);   /* (host.c) */
u64 rt_moved_in_13_0_5(u64 at) {
    for (u32 i = 0; i < sizeof MOVED_IN_13_0_5 / sizeof *MOVED_IN_13_0_5; i++)
        if (at >= MAIN_BASE + MOVED_IN_13_0_5[i].from && at < MAIN_BASE + MOVED_IN_13_0_5[i].to &&
            !rt_is_function(at) && rt_is_function(at + MOVED_IN_13_0_5[i].by))
            return at + MOVED_IN_13_0_5[i].by;
    return at;
}

/* ---- (0.5.5) plugins built for game 13.0.4: said, and named so in crash reports (plugin_version.h) ---- */
#include "crash_blame.h"
#include "arc_settings.h"
#include "plugin_version.h"
static PluginVersions plugin_versions;
static SRWLOCK plugin_versions_lock = SRWLOCK_INIT;
static int plugin_version_warn(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_PLUGIN_VERSION_WARN"); on = !(e && *e == '0'); }
    return on;
}
/* The plugin module guest address `at` is in: its name in buf, its length returned (0: not a plugin's). */
static size_t plugin_of(u64 at, char *buf, size_t size) {
    const char *d = rt_describe(at, buf, size), *plus = strchr(d, '+');
    if (!plus || d != buf || !plugin_module(d, (size_t)(plus - d))) return 0;
    return (size_t)(plus - d);
}
/* (host.c crash_blame) 1: plugin `name` (n characters) had a function hook at a 13.0.4 address */
int skyline_plugin_built_for_1304(const char *name, size_t n) {
    if (!plugin_version_warn()) return 0;
    AcquireSRWLockShared(&plugin_versions_lock);
    int old = pv_old(&plugin_versions, name, n);
    ReleaseSRWLockShared(&plugin_versions_lock);
    return old;
}

/* A64HookFunction(symbol, replace, result): calls to `symbol` go to `replace`; *result reaches
 * the function as it was. */
#ifdef _WIN32
/* What a plugin that runs live sees where a hook was placed: Skyline writes a jump over the instruction there, and a plugin can
 * read it back to know the hook took (Dionysus turns its item clones off when the instruction is still the game's). The first
 * word of that jump goes into the guest's memory, as And64InlineHook writes it for a target out of a `b`'s reach: LDR X17, #8,
 * or the NOP that aligns it. The word it covers is kept here, for the translator (hle_live.c code_at).
 * Inline hooks only: a plugin that checks a function's first words before it hooks it too (boot_to_training, stage_config,
 * Dionysus) turns itself off at another plugin's jump, and here both hooks run. */
int live_game(void);
const char *rt_code_offset(u64 addr, u64 *off);   /* (host.c) */
static struct { volatile u64 at; u32 was, now; } covered[1 << 14];   /* (by address, open addressing; none is taken out) */
static u32 covered_slot(u64 at) {
    u32 i = (u32)(at >> 2) * 2654435761u >> 18;
    while (covered[i].at && covered[i].at != at) i = (i + 1) & (sizeof covered / sizeof *covered - 1);
    return i;
}
void rt_hook_cover(u64 at, u32 *word) {   /* (the word read at `at`: the one under the hook, if it is the hook's) */
    u32 i = covered_slot(at);
    if (covered[i].at && *word == covered[i].now) *word = covered[i].was;
}
static void cover(u64 at) {
    static SRWLOCK lock = SRWLOCK_INIT;
    static u32 n;
    u64 off;
    if (!live_game() || at & 3 || !rt_code_offset(at, &off)) return;
    u32 now = (at + 8) & 7 ? 0xD503201Fu : 0x58000051u, is = *P(u32, at);
    AcquireSRWLockExclusive(&lock);
    u32 i = covered_slot(at);
    if (covered[i].at ? is != covered[i].now : n < sizeof covered / sizeof *covered / 2) {   /* (hooked twice: the game's word stays) */
        if (!covered[i].at) n++;
        covered[i].was = is; covered[i].now = now;
        __atomic_store_n(&covered[i].at, at, __ATOMIC_RELEASE);
        *PW(u32, at) = now;
    }
    ReleaseSRWLockExclusive(&lock);
}
#else
static void cover(u64 at) { (void)at; }
#endif

static void csk_add_under(u64 target);
HLE(A64HookFunction) {
    u64 asked = c->x[0], target = rt_moved_in_13_0_5(asked), replace = c->x[1], result = c->x[2];
    char a[96], b[96], m[96];
    note_hook_target(target);
    csk_add_under(target);
    u64 original = rt_hook_function(target, replace);
    if (target != asked) LOG("A64HookFunction at %s: a 13.0.4 address, moved", rt_describe(asked, m, sizeof m));
    if (target != asked && plugin_version_warn()) {   /* (plugin_version.h: the plugin of the replacement, else the one calling) */
        char who[96];
        size_t n = plugin_of(replace, who, sizeof who);
        if (!n) n = plugin_of(c->x[30], who, sizeof who);
        AcquireSRWLockExclusive(&plugin_versions_lock);
        int first = n && pv_moved(&plugin_versions, who, n);
        ReleaseSRWLockExclusive(&plugin_versions_lock);
        if (first)
            LOG("plugin %.*s is built for game 13.0.4: its function hooks are moved for 13.0.5, but not its inline hooks nor "
                "the game addresses its own code uses - crashes with it are likely; a 13.0.5 build of it avoids them "
                "(SSBU_PLUGIN_VERSION_WARN=0: not said)", (int)n, who);
    }
    LOG("A64HookFunction %s -> %s%s", rt_describe(target, a, sizeof a), rt_describe(replace, b, sizeof b),
        original ? "" : ": NOT a function entry, left alone");
    if (result) *PW(u64, result) = original ? original : target;
}

/* A64InlineHook(address, callback): callback(InlineCtx *) runs before the instruction at address,
 * with the registers to read and change. Recompiled code has that call only where the build put it:
 * the address goes into hooks.txt as an inline point (tools/recomp.py inline_points), and the next
 * build calls rt_inline_hook there. */
typedef void InlineNative(Cpu *c, u64 arg);
static struct { u64 at, callback; InlineNative *native; u64 arg; } inline_hooks[4096];   /* (HewDraw Remix and its plugins: about 600) */
static u32 inline_n;
static void note_inline_point(u64 at);
static u64 cave_site(u64 at);

#ifdef _WIN32
int live_game(void);   /* (hle_live.c: game functions that plugins change run live) */
int live_ranged(u64 guest);
void live_forget(u64 start, u64 size);
int rt_make_live(u64 at);   /* (host.c) */
#endif
/* (hle_live.c, as it translates an instruction) whether a hook runs before it */
int rt_inline_hooked(u64 at) {
    for (u32 i = 0, n = __atomic_load_n(&inline_n, __ATOMIC_ACQUIRE); i < n; i++) if (inline_hooks[i].at == at) return 1;
    return 0;
}

static void add_inline_hook(u64 at, u64 callback, InlineNative *native, u64 arg) {
    if (inline_n < sizeof inline_hooks / sizeof *inline_hooks) {
        inline_hooks[inline_n].at = at; inline_hooks[inline_n].callback = callback;
        inline_hooks[inline_n].native = native; inline_hooks[inline_n].arg = arg;
        __atomic_store_n(&inline_n, inline_n + 1, __ATOMIC_RELEASE);
    } else {
        char a[96];
        LOG("inline hook table full (%u): the hook at %s is DROPPED", inline_n, rt_describe(at, a, sizeof a));
    }
#ifdef _WIN32
    if (live_ranged(at)) return;   /* (nothing for a build to do) */
#endif
    note_inline_point(at);
}

/* Whether this build of the game runs an inline hook at `at`: the module's list of the points its C was written
 * with (build/<module>/inline_hooks.txt, tools/recomp.py). 1 also when there is no list to say (another way of
 * building it, a build from before the list). */
static int inline_point_built(u64 at) {
    static struct { char module[64]; u64 *at; u32 n; int known; } lists[16];
    static u32 lists_n;
    static SRWLOCK lock = SRWLOCK_INIT;
    char where[96];
    rt_describe(at, where, sizeof where);
    char *plus = strchr(where, '+');
    if (!plus || strncmp(plus, "+0x", 3) || plus - where >= (ptrdiff_t)sizeof lists[0].module) return 1;
    *plus = 0;
    u64 offset = strtoull(plus + 3, NULL, 16);
    int built = 1;
    AcquireSRWLockExclusive(&lock);
    u32 i = 0;
    while (i < lists_n && strcmp(lists[i].module, where)) i++;
    if (i == lists_n && lists_n < sizeof lists / sizeof *lists) {
        char path[1200], line[64];
        snprintf(lists[i].module, sizeof lists[i].module, "%s", where);
        snprintf(path, sizeof path, "%s/../../build/%s/inline_hooks.txt", rt_data_dir, where);
        FILE *f = fopen(path, "r");
        if (!f) {
            snprintf(path, sizeof path, "%s/../../build/nro/%s/inline_hooks.txt", rt_data_dir, where);
            f = fopen(path, "r");
        }
        lists[i].known = f != NULL;
        while (f && fgets(line, sizeof line, f)) {
            if (!(lists[i].n & 255)) {
                u64 *more = realloc(lists[i].at, (lists[i].n + 256) * sizeof *more);
                if (!more) { lists[i].known = 0; break; }
                lists[i].at = more;
            }
            lists[i].at[lists[i].n++] = strtoull(line, NULL, 16);
        }
        if (f) fclose(f);
        lists_n++;
    }
    if (i < lists_n && lists[i].known) {
        built = 0;
        for (u32 k = 0; k < lists[i].n && !built; k++) built = lists[i].at[k] == offset;
    }
    ReleaseSRWLockExclusive(&lock);
    return built;
}

HLE(A64InlineHook) {
    char a[96], b[96], s[96];
    u64 at = c->x[0], site = cave_site(at);
    LOG("A64InlineHook at %s -> %s%s%s", rt_describe(at, a, sizeof a), rt_describe(c->x[1], b, sizeof b),
        site ? ": a code cave, so at the call that branches to it, " : "", site ? rt_describe(site, s, sizeof s) : "");
#ifdef _WIN32
    if (live_game() && rt_make_live(at)) {   /* (the function runs live: the hook is where the plugin put it) */
        add_inline_hook(at, c->x[1], NULL, 0);
        cover(at);
        live_forget(at, 4);
        return;
    }
#endif
    if (!inline_point_built(site ? site : at)) {
        /* (0.6.4-rc.3: the Training Modpack added to an installed game, started without the update: its hook never
         * ran, what it makes was missing, and the log did not say why) */
        char who[96];
        size_t n = plugin_of(c->x[1], who, sizeof who);
        LOG("plugin %.*s: its hook at %s is NOT in this build of the game and never runs: update the plugins once "
            "(Mods > REBUILD PLUGINS, or UPDATE PLUGINS at Play)", n ? (int)n : 1, n ? who : "?",
            rt_describe(site ? site : at, a, sizeof a));
    }
    add_inline_hook(site ? site : at, c->x[1], NULL, 0);
}

/* (debugging) SSBU_DEBUG_AT=<module>+0x<offset>,...: the registers and 0x40 bytes of the stack at
 * those points, each also an inline point in hooks.txt ("<module> <offset> inline") so the build
 * stops there. */
static void debug_at(Cpu *c, u64 at) {
    static char points[16][96];
    static int count = -1;
    if (count < 0) {
        const char *e = getenv("SSBU_DEBUG_AT");
        count = 0;
        while (e && *e && count < 16) {
            size_t len = strcspn(e, ",");
            snprintf(points[count++], sizeof points[0], "%.*s", (int)len, e);
            e += len + (e[len] == ',');
        }
    }
    if (!count) return;
    char where[96];
    rt_describe(at, where, sizeof where);
    for (int i = 0; i < count; i++) {
        if (strcmp(where, points[i])) continue;
        fprintf(stderr, "[debug] %s:", where);
        for (int r = 0; r < 31; r++) fprintf(stderr, " x%d=%llx", r, (unsigned long long)c->x[r]);
        fprintf(stderr, " sp=%llx [sp]:", (unsigned long long)c->sp);
        for (int k = 0; k < 8; k++) fprintf(stderr, " %llx", (unsigned long long)*P(u64, c->sp + 8ull * k));
        fputc('\n', stderr);
    }
}

/* ---- when plugins hand the CSK Collection their characters, and when it reads them ---------- */
/* One line each, with the time and thread: a character added after the hook that builds the
 * select screen's list is missing from it (a friend's PC lost several; a Mac one now and then). */
static u64 csk_add_original;
static void csk_adding(void);
static int env_int(const char *name, int otherwise);
static void csk_record_added(Cpu *c);   /* (the entry's color_start_index: the match's costume) */
static void csk_keep(u64 entry);
static u64 csk_add_inner;   /* (csk_add_under) */
static void csk_add_traced(Cpu *c) {
    char who[96];
    static int delay = -1;
    if (delay < 0) delay = env_int("SSBU_CSK_ADD_DELAY", 0);
    if (delay) Sleep((DWORD)delay);
    csk_adding();
    fprintf(stderr, "[skyline] t=%.3f thread %lu: a character added to the CSK Collection by %s\n", rt_now_ns() / 1e9,
            (unsigned long)GetCurrentThreadId(), rt_describe(c->x[30] - 4, who, sizeof who));
    csk_record_added(c);   /* (the real function keeps the entry; this notes which costume the match must use) */
    if (!csk_add_inner) csk_keep(c->x[0]);
    rt_call(c, csk_add_original);
}
/* Whether a place rt_describe named ("module+0x...") is in the CSK Collection. A copy of it that a mod brings in
 * another build is loaded under the_csk_collection_ (tools/skyline.py names a plugin whose name is taken with a
 * _ more), and it is the same plugin: in 0.5.1's crash reports its picture loads, which the guard below leaves
 * out for the_csk_collection, crashed the game (main+0x323c4e0 <- the_csk_collection_+0x10f0b8). */
#define CSK_NAME "the_csk_collection"
static int csk_place(const char *described) {
    size_t n = sizeof CSK_NAME - 1;
    if (strncmp(described, CSK_NAME, n)) return 0;
    while (described[n] == '_') n++;
    return described[n] == '+';
}
/* Every character on its way into the CSK Collection's list, as it ends up there: its add goes on in a function of its own,
 * which Dionysus hooks as it loads. That gives a character without a base one, and adds the ones of its own mods (Blaziken's)
 * straight to what it hooked, so none of the hooks on the export sees those. This one goes under Dionysus': before the first
 * hook on anything in the CSK Collection (target), or as the plugins are loaded (0). */
static void csk_add_kept(Cpu *c) {
    csk_keep(c->x[0]);
    rt_call(c, csk_add_inner);
}
static void csk_add_under(u64 target) {
    static int done;
    char where[96];
    if (done || (target && !csk_place(rt_describe(target, where, sizeof where)))) return;
    u64 add = rt_symbol("add_chara_db_entry_info");
    if (!add) return;
    done = 1;
    u32 first = *P(u32, add);
    if (first >> 26 == 5) add += (u64)(i64)((i32)(first << 6) >> 4);   /* (b: the export is one jump) */
    csk_add_inner = rt_hook_function(add, rt_native(csk_add_kept, "csk add, under the other hooks"));
}
static void csk_trace_hook(u64 at, u64 callback) {   /* (rt_inline_hook: each CSK hook's first run) */
    static u64 seen[64];
    static int seen_n;
    for (int i = 0; i < seen_n; i++) if (seen[i] == at) return;
    if (seen_n < 64) seen[seen_n++] = at;
    char where[96], who[96];
    fprintf(stderr, "[skyline] t=%.3f thread %lu: first run of the CSK Collection's hook at %s (%s)\n", rt_now_ns() / 1e9,
            (unsigned long)GetCurrentThreadId(), rt_describe(at, where, sizeof where), rt_describe(callback, who, sizeof who));
}

/* ---- the game waits for ARCropolis' "mods mounted" callbacks ---------------------------- */
/* ARCropolis queues ModFilesystemMounted as it mounts mods: (its initial_loading hook), and a
 * thread of its own runs the plugins' callbacks for it a moment later (api/event.rs: a round of
 * callbacks, then a 20 ms sleep), the game not waiting. Plugins add their characters to the CSK
 * Collection there. On a Mac they are all in within half a second, some 2 s before the CSK
 * Collection's hooks read them; on a friend's slower PC several came after, and were left off the
 * select screen. So from the mount on (hle_fs.c), the CSK Collection's hooks wait for that round
 * to end: the thread that added the first character sleeping (3 s for one to come at all, 20 s
 * at most). */
static volatile int mods_gate;          /* 1: mounted, the callbacks' round not over; 2: over */
static volatile unsigned long csk_thread;   /* the thread adding characters (the callbacks') */
static u64 mount_ns;
void skyline_mods_mounted(void) {
    fprintf(stderr, "[skyline] t=%.3f thread %lu: ARCropolis mounted mods:\n", rt_now_ns() / 1e9, (unsigned long)GetCurrentThreadId());
    if (mods_gate) return;
    mount_ns = rt_now_ns();
    __atomic_store_n(&mods_gate, 1, __ATOMIC_RELEASE);
}
static void csk_adding(void) {   /* (csk_add_traced: a character, on the callbacks' thread) */
    if (__atomic_load_n(&mods_gate, __ATOMIC_ACQUIRE) == 1 && !csk_thread) csk_thread = GetCurrentThreadId();
}
/* SSBU_MODS_GATE_FAST=1 (default 0 = as before): the wait ends when the callbacks' round is over even if no plugin added a
 * character. ARCropolis' event thread goes round every 20 ms (a round of callbacks, then SleepThread(20 ms)); the thread
 * that mounts mods: queues ModFilesystemMounted and later runs the CSK Collection's hook (one thread: the game's loading
 * thread), so at the hook the event is queued. Two sleeps of each 20 ms sleeper begun after the hook's wait began = a
 * whole round run after the event was queued: its callbacks are done (a character added meanwhile makes that thread
 * csk_thread, and its own sleep ends the wait, as before). No 20 ms sleeper seen: the 3 s rule, as before.
 * Measured (round 2, 21/12/2026): the wait went from 1,045 ms (the 3 s rule) to ~20-40 ms with no character mods.
 * SSBU_MODS_GATE_TRACE=1: every SleepThread from 0.5 s before the mount to 4 s after, for checking the 20 ms rhythm. */
#define EV_MAX 8
static struct { unsigned long tid; u64 last_ns; int run, after; } ev[EV_MAX];   /* (20 ms sleepers; after: sleeps begun since the gate's wait began) */
static SRWLOCK ev_lock = SRWLOCK_INIT;
static volatile u64 gate_wait_ns;   /* (when a hook began waiting: 0 none yet) */
static int gate_fast(void) { static int v = -1; if (v < 0) { const char *e = getenv("SSBU_MODS_GATE_FAST"); v = !(e && *e == '0'); }   /* (test/os-opt: on by default; =0 off) */ return v; }
void skyline_note_sleep(unsigned long long ns) {   /* (kernel.c: SleepThread) - the callbacks' round over */
    static int trace = -1, traced;
    if (trace < 0) { const char *e = getenv("SSBU_MODS_GATE_TRACE"); trace = e && *e == '1'; }
    if (trace && traced < 400) {
        u64 now = rt_now_ns();
        if (!mount_ns || (now > mount_ns ? now - mount_ns < 4000000000ull : 1)) {
            traced++;
            fprintf(stderr, "[skyline] t=%.3f thread %lu: SleepThread %.3f ms (gate %d)\n", now / 1e9, (unsigned long)GetCurrentThreadId(), ns / 1e6, mods_gate);
        }
    }
    if (gate_fast() && ns == 20000000ull) {
        unsigned long me = GetCurrentThreadId();
        u64 now = rt_now_ns();
        AcquireSRWLockExclusive(&ev_lock);
        int i, free_i = -1;
        for (i = 0; i < EV_MAX && ev[i].tid != me; i++) if (!ev[i].tid && free_i < 0) free_i = i;
        if (i == EV_MAX && free_i >= 0) { i = free_i; ev[i].tid = me; ev[i].run = ev[i].after = 0; }
        if (i < EV_MAX) {
            ev[i].run = now - ev[i].last_ns < 100000000ull ? ev[i].run + 1 : 1;   /* (going round: each sleep within 100 ms of the last) */
            ev[i].last_ns = now;
            if (gate_wait_ns && now > gate_wait_ns) ev[i].after++;
        }
        ReleaseSRWLockExclusive(&ev_lock);
    }
    if (csk_thread && csk_thread == GetCurrentThreadId() && __atomic_load_n(&mods_gate, __ATOMIC_ACQUIRE) == 1) {
        fprintf(stderr, "[skyline] t=%.3f: the plugins' mods-mounted callbacks are done\n", rt_now_ns() / 1e9);
        __atomic_store_n(&mods_gate, 2, __ATOMIC_RELEASE);
    }
}
/* (for testing: SSBU_CSK_ADD_DELAY=<ms> makes each character that much slower to add - a slow
 * PC - and SSBU_MODS_GATE=0 leaves the wait out) */
static int env_int(const char *name, int otherwise) { const char *v = getenv(name); return v && *v ? atoi(v) : otherwise; }
void skyline_mods_gate(const char *what) {
    static int on = -1;
    if (on < 0) on = env_int("SSBU_MODS_GATE", 1);
    if (!on || __atomic_load_n(&mods_gate, __ATOMIC_ACQUIRE) != 1 || GetCurrentThreadId() == csk_thread) return;
    u64 start = rt_now_ns();
    int fast_done = 0;
    if (gate_fast()) {   /* (SSBU_MODS_GATE_FAST: the 20 ms sleepers going round now are counted from here) */
        AcquireSRWLockExclusive(&ev_lock);
        for (int i = 0; i < EV_MAX; i++) ev[i].after = 0;
        gate_wait_ns = start;
        ReleaseSRWLockExclusive(&ev_lock);
    }
    while (__atomic_load_n(&mods_gate, __ATOMIC_ACQUIRE) == 1) {
        u64 now = rt_now_ns();
        if (!csk_thread && now - mount_ns > 3000000000ull) break;   /* (no plugin adds characters) */
        if (gate_fast() && !csk_thread) {   /* (every 20 ms sleeper going round at the wait's start has begun two sleeps since) */
            int going = 0, behind = 0;
            AcquireSRWLockExclusive(&ev_lock);
            for (int i = 0; i < EV_MAX; i++) {
                if (!ev[i].tid || ev[i].run < 3 || (ev[i].last_ns < start && start - ev[i].last_ns > 100000000ull)) continue;
                going++;
                if (ev[i].after < 2) behind++;
            }
            ReleaseSRWLockExclusive(&ev_lock);
            if (going && !behind && !csk_thread) { fast_done = going; break; }
        }
        if (now - start > 20000000000ull) break;
        Sleep(2);
    }
    int done = __atomic_load_n(&mods_gate, __ATOMIC_ACQUIRE) == 2;
    if (__atomic_exchange_n(&mods_gate, 2, __ATOMIC_ACQ_REL) == 1 || done)
        LOG("%s waited %.0f ms for the plugins' mods-mounted callbacks%s", what, (rt_now_ns() - start) / 1e6,
            done ? "" : csk_thread ? " (gave up after 20 s)" : fast_done ? " (none added characters; ARCropolis' event thread went round twice: SSBU_MODS_GATE_FAST)" : " (none added characters)");
}

/* (generated code, at an inline point) skyline-rs' InlineCtx: x0-x30, sp, then q0-q31. */
#ifdef _WIN32
#define TABLE_READ 0x71037528E4ull   /* the game has read data.arc's file table (ARCropolis' initial_loading hook) */
#define PRC_READ 0x7103720D7Cull     /* ... has a prc's address (the CSK collection's hook changes it) */
#define UI_TABLES 0x710326F0A4ull    /* ... reads the select screen's tables (characters, series ...): the first one */
void open_add_table_read(Cpu *c);    /* (hle_open_add.c) */
void open_add_ui_tables(u64 tables);
u64 open_add_newest(u64 prc);
#endif
void rt_inline_hook(Cpu *c, u64 at) {
    debug_at(c, at);
    u32 n = __atomic_load_n(&inline_n, __ATOMIC_ACQUIRE);
    u64 was = c->x[8];
    for (u32 i = 0; i < n; i++) {
        if (inline_hooks[i].at != at) continue;
        if (inline_hooks[i].native) { inline_hooks[i].native(c, inline_hooks[i].arg); continue; }
        {
            char who[96];
            if (csk_place(rt_describe(inline_hooks[i].callback, who, sizeof who))) {
                csk_trace_hook(at, inline_hooks[i].callback);
                if (__atomic_load_n(&mods_gate, __ATOMIC_ACQUIRE) == 1) skyline_mods_gate("a CSK Collection hook");
            }
        }
        Cpu saved = *c;
        u64 ctx = (c->sp - 0x400) & ~15ull;
        for (int r = 0; r < 31; r++) *PW(u64, ctx + 8ull * r) = c->x[r];
        *PW(u64, ctx + 0xF8) = c->sp;
        memcpy(G2W(ctx + 0x100, 0x200), c->v, 0x200);
        c->sp = ctx - 0x100;
        c->x[0] = ctx;
        rt_call(c, inline_hooks[i].callback);
        *c = saved;
        for (int r = 0; r < 31; r++) c->x[r] = *P(u64, ctx + 8ull * r);
        memcpy(c->v, P(void, ctx + 0x100), 0x200);
    }
#ifdef _WIN32
    if (at == TABLE_READ) open_add_table_read(c);
    if (at == UI_TABLES) open_add_ui_tables(c->x[19]);
    if (at == PRC_READ && c->x[8] != was) c->x[8] = open_add_newest(c->x[8]);
#endif
}

/* sky_memcpy(dest, src, n): plugins patch code and read-only data with it. Data changes work at
 * once. A change to code means nothing to the recompiled function until the next build lifts the
 * new instructions: each changed word goes into <data dir>/../skyline/patches.txt, "<module>
 * <offset> <old word> <new word> <plugin>" - the plugin the call came from, so a build drops the
 * patches of a plugin no longer loaded (tools/recomp.py code_patches, tools/skyline.py prune_patches).
 * The lifted patch runs only while the guest's code holds its words (tools/lift.py "words" guard): a
 * listed patch no plugin wrote this run leaves the game's own instructions in place. */
const char *rt_code_offset(u64 addr, u64 *off);   /* (host.c) */
/* Smashline's inline hooks in lua2cpp_common: it writes a `bl` at the hooked call to a code cave
 * (the original branch, as a `b`, after some nops) and inline-hooks the cave. Recompiled code runs
 * none of that, so the hook goes before the hooked call itself (the cave's address -> the call's);
 * tools/recomp.py leaves those patches out (code_patches). */
static struct { u64 cave, site; } caves[256];
static u32 cave_n;
static void note_cave(u64 at, u32 word) {
    if ((word & 0xFC000000) != 0x94000000 || cave_n == 256) return;   /* bl */
    i64 imm = (i64)(word & 0x3FFFFFF) << 38 >> 36;
    caves[cave_n].cave = at + (u64)imm; caves[cave_n++].site = at;
}
static u64 cave_site(u64 at) {
    for (u32 i = 0; i < cave_n; i++) if (caves[i].cave == at) return caves[i].site;
    return 0;
}

static void note_code_patch(u64 dest, u64 src, u64 n, u64 caller) {
    char path[1200], line[240], have[240];
    u64 at;
    const char *by = rt_code_offset(caller, &at);
    snprintf(path, sizeof path, "%s/../skyline/patches.txt", rt_data_dir);
    for (u64 w = dest & ~3ull; w < dest + n; w += 4) {
        u64 off;
        const char *mod = rt_code_offset(w, &off);
        if (!mod) continue;
        u32 old = *P(u32, w), now = old;
        for (int b = 0; b < 4; b++)
            if (w + b >= dest && w + b < dest + n) now = (now & ~(0xFFu << 8 * b)) | (u32)*P(u8, src + (w + b - dest)) << 8 * b;
        if (now == old) continue;
        note_cave(w, now);
        snprintf(line, sizeof line, "%s %llx %08x %08x %s\n", mod, (unsigned long long)off, old, now, by ? by : "?");
        FILE *f = fopen(path, "r");
        int seen = 0;
        while (f && !seen && fgets(have, sizeof have, f)) seen = !strcmp(have, line);
        if (f) fclose(f);
        if (!seen && (f = fopen(path, "a"))) { fputs(line, f); fclose(f); }
    }
}
HLE(sky_memcpy) {
    char a[96];
    u64 to = c->x[0];
    LOG("sky_memcpy %#llx bytes to %s", (unsigned long long)c->x[2], rt_describe(to, a, sizeof a));
#ifdef _WIN32
    u64 off_;
    if (live_game() && c->x[2] && c->x[2] < 1 << 24 && rt_code_offset(to, &off_)) {   /* (the functions it changes run live: nothing to build) */
        u64 end = to + c->x[2];
        if (memcmp(G2H(to), G2H(c->x[1]), c->x[2]))
            for (u64 w = to & ~3ull; w < end; w += 4) if (!live_ranged(w)) rt_make_live(w);
    } else
#endif
    note_code_patch(to, c->x[1], c->x[2], c->x[30]);
    memcpy(G2W(to, c->x[2]), G2H(c->x[1]), c->x[2]);
#ifdef _WIN32
    live_forget(to & ~3ull, c->x[2] + 4);
#endif
    c->x[0] = 0;
}

HLE(skyline_tcp_send_raw) {   /* (data, size): the plugin's println! */
    const char *s = G2H(c->x[0]);
    size_t n = (size_t)c->x[1];
    /* (a pre-release sends its log, OpenSmash.Core BetaClean.cs: a plugin's line without a tag of its own is marked as the guest's,
     * whose text is hidden there - it may say a player's name. Any other start: written as it comes) */
    static int mark = -1;
    static volatile char last = '\n';
    if (mark < 0) { const char *e = getenv("SSBU_PERF_FIGHTS"); mark = e && !strcmp(e, "1"); }
    if (mark && n) {
        for (size_t i = 0, end; i < n; i = end) {
            for (end = i; end < n && s[end] != '\n'; end++) {}
            if (end < n) end++;
            if (last == '\n' && s[i] != '[' && s[i] != '\n' && s[i] != '\r') fputs("[guest] ", stderr);
            fwrite(s + i, 1, end - i, stderr);
            last = s[end - 1];
        }
    } else fwrite(s, 1, n, stderr);
    fflush(stderr);
    c->x[0] = 0;
}

HLE(get_program_id) { c->x[0] = PROGRAM_ID; }

/* nn::oe::GetDisplayVersion(DisplayVersion *): the game's version as the console shows it (char[16]).
 * The game doesn't ask; plugins check it (ARCropolis). The SDK's own asks a system service that
 * isn't here, so its dispatch entry gets this (skyline_load_plugins). */
static void display_version(Cpu *c) {
    memset(G2W(c->x[0], 16), 0, 16);
    memcpy(G2W(c->x[0], 6), "13.0.5", 6);
}

/* nn::oe::GetPseudoDeviceId(nn::util::Uuid *): an application-local identifier used by
 * Training Modpack v7.1.1 (ssbu-recomp#63, runtime/sky_compat.c). There is no console
 * device service here: use a fixed synthetic UUID, never a host device identifier. */
static void pseudo_device_id(Cpu *c) {
    static const u8 id[16] = {'O', 'p', 'e', 'n', 'S', 'm', 'a', 's', 'h', 0, 0, 0, 0, 0, 0, 1};
    if (c->x[0]) memcpy(G2W(c->x[0], sizeof id), id, sizeof id);
    c->x[0] = 0;
}

/* The SDK functions plugins call that the game never does, whose SDK code would ask system services
 * that aren't here: their dispatch entries get these when plugins load (plugin_shims). */
static void show_application_error(Cpu *c) {   /* (ApplicationErrorArg: SDK getters return text at 0x14 and 0x814) */
    u64 arg = c->x[0];   /* (on the console the player closes it and the game goes on: a panic aborts by itself after) */
    fprintf(stderr, "[skyline] a plugin showed an error: %.1000s\n  %.1500s\n", P(char, arg + 0x14), P(char, arg + 0x814));
    fflush(stderr);
}
static void exit_application(Cpu *c) { (void)c; fprintf(stderr, "[skyline] a plugin exited the game\n"); fflush(stderr); ExitProcess(0); }
static void nothing(Cpu *c) { c->x[0] = 0; }

/* nn::crypto::GenerateSha256Hash(out, out size, data, size): the SDK's uses the CPU's SHA-256
 * instructions, which the recompiler doesn't translate (ARCropolis hashes the plugins it loads). */
static void sha256(const u8 *data, u64 n, u8 out[32]) {
    static const u32 K[64] = {
        0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5, 0xd807aa98, 0x12835b01,
        0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174, 0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc,
        0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da, 0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147,
        0x06ca6351, 0x14292967, 0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
        0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070, 0x19a4c116, 0x1e376c08,
        0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3, 0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208,
        0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2};
    u32 h[8] = {0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19};
#define ROR(x, r) ((x) >> (r) | (x) << (32 - (r)))
    u64 blocks = (n + 9 + 63) / 64;
    for (u64 b = 0; b < blocks; b++) {
        u8 block[64];
        for (int i = 0; i < 64; i++) {
            u64 at = b * 64 + (u64)i;
            u64 len_at = blocks * 64 - 8;
            block[i] = at < n ? data[at] : at == n ? 0x80 : at >= len_at ? (u8)((n * 8) >> (8 * (7 - (at - len_at)))) : 0;
        }
        u32 w[64], a = h[0], bb = h[1], cc = h[2], d = h[3], e = h[4], f = h[5], g = h[6], hh = h[7];
        for (int i = 0; i < 16; i++) w[i] = (u32)block[4 * i] << 24 | (u32)block[4 * i + 1] << 16 | (u32)block[4 * i + 2] << 8 | block[4 * i + 3];
        for (int i = 16; i < 64; i++) {
            u32 s0 = ROR(w[i - 15], 7) ^ ROR(w[i - 15], 18) ^ (w[i - 15] >> 3), s1 = ROR(w[i - 2], 17) ^ ROR(w[i - 2], 19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16] + s0 + w[i - 7] + s1;
        }
        for (int i = 0; i < 64; i++) {
            u32 t1 = hh + (ROR(e, 6) ^ ROR(e, 11) ^ ROR(e, 25)) + ((e & f) ^ (~e & g)) + K[i] + w[i];
            u32 t2 = (ROR(a, 2) ^ ROR(a, 13) ^ ROR(a, 22)) + ((a & bb) ^ (a & cc) ^ (bb & cc));
            hh = g; g = f; f = e; e = d + t1; d = cc; cc = bb; bb = a; a = t1 + t2;
        }
        h[0] += a; h[1] += bb; h[2] += cc; h[3] += d; h[4] += e; h[5] += f; h[6] += g; h[7] += hh;
    }
#undef ROR
    for (int i = 0; i < 32; i++) out[i] = (u8)(h[i / 4] >> (24 - 8 * (i % 4)));
}
static void sha256_hash(Cpu *c) {   /* (out, out size, data, size) */
    u8 digest[32];
    sha256(P(u8, c->x[2]), c->x[3], digest);
    memcpy(G2W(c->x[0], c->x[1] < 32 ? c->x[1] : 32), digest, c->x[1] < 32 ? c->x[1] : 32);
}
static void unavailable(Cpu *c) { c->x[0] = RESULT(123, 1); }   /* (nn::ssl: no SSL here - update checks give up) */
/* (nn::oe: a docked console's answers, as hle_env.c gives the ones the game asks) */
static void default_display_resolution(Cpu *c) { *PW(u32, c->x[0]) = 1920; *PW(u32, c->x[1]) = 1080; }
static void display_resolution_event(Cpu *c) {   /* (SystemEvent *: one that never fires) */
    rt_callsym(c, "_ZN2nn2os17CreateSystemEventEPNS0_15SystemEventTypeENS0_14EventClearModeEb", 3, c->x[0], 1, 0);
}
static void performance_mode(Cpu *c) { c->x[0] = 1; }   /* (docked: boost) */
static void plugin_shims(void) {
    static const struct { const char *name; GuestFn *fn; } SHIMS[] = {
        {"_ZN2nn2oe17GetDisplayVersionEPNS0_14DisplayVersionE", display_version},
        {"_ZN2nn2oe17GetPseudoDeviceIdEPNS_4util4UuidE", pseudo_device_id},
        {"_ZN2nn3err20ShowApplicationErrorERKNS0_19ApplicationErrorArgE", show_application_error},
        {"_ZN2nn2oe15ExitApplicationEv", exit_application},
        {"_ZN2nn2oe27GetDefaultDisplayResolutionEPiS1_", default_display_resolution},   /* (Project Starlight) */
        {"_ZN2nn2oe38GetDefaultDisplayResolutionChangeEventEPNS_2os11SystemEventE", display_resolution_event},
        {"_ZN2nn2oe18GetPerformanceModeEv", performance_mode},
        {"_ZN2nn2oe38BeginHandlingCaptureButtonShortPressedEv", nothing},
        {"_ZN2nn2oe36EndHandlingCaptureButtonShortPressedEv", nothing},
        {"_ZN2nn2oe26GetHdcpAuthenticationStateEv", nothing},
        {"_ZN2nn2oe38SetUserInactivityDetectionTimeExtendedEb", nothing},
        {"_ZN2nn2oe44SetUserInactivityDetectionTimeExtendedUnsafeEb", nothing},
        {"_ZN2nn2oe37IsUserInactivityDetectionTimeExtendedEv", nothing},
        {"_ZN2nn2oe43GetUserInactivityDetectionTimeExtensionModeEv", nothing},
        {"_ZN2nn2oe18ReportUserIsActiveEv", nothing},
        {"_ZN2nn2oe26ReportUserIsActiveInternalEv", nothing},
        {"_ZN2nn2oe25BeginMediaPlaybackSectionEv", nothing},
        {"_ZN2nn2oe23EndMediaPlaybackSectionEv", nothing},
        {"_ZN2nn2oe19IsAutoSleepDisabledEv", nothing},
        {"_ZN2nn2oe22GetNotificationMessageEv", nothing},
        {"_ZN2nn2oe22PopNotificationMessageEv", nothing},
        {"_ZN2nn2oe28SetFocusHandlingModeForDebugEbbbb", nothing},
        {"_ZN2nn2oe28SetResumeNotificationEnabledEb", nothing},
        {"_ZN2nn2oe44SetPerformanceModeChangedNotificationEnabledEb", nothing},
        {"_ZN2nn2oe24SetAlbumImageOrientationENS_5album16ImageOrientationE", nothing},
        {"_ZN2nn2oe29SetScreenShotImageOrientationENS_5album16ImageOrientationE", nothing},
        {"_ZN2nn2oe33EnableAlbumImageTakenNotificationEv", nothing},
        {"_ZN2nn2oe34DisableAlbumImageTakenNotificationEv", nothing},
        {"_ZN2nn2oe30PerformHomeButtonShortPressingEv", nothing},
        {"_ZN2nn2oe29PerformHomeButtonLongPressingEv", nothing},
        {"_ZN2nn2oe33PerformCaptureButtonShortPressingEv", nothing},
        {"_ZN2nn2oe32PerformCaptureButtonLongPressingEv", nothing},
        {"_ZN2nn3hid6detail22SetSupportedNpadIdTypeEPKji", nothing},
        {"_ZN2nn3ssl10InitializeEv", unavailable},
        {"_ZN2nn6crypto18GenerateSha256HashEPvmPKvm", sha256_hash},
    };
    for (u32 i = 0; i < sizeof SHIMS / sizeof *SHIMS; i++) {
        u64 at = rt_symbol(SHIMS[i].name);
        if (at) rt_hook_function(at, rt_native(SHIMS[i].fn, SHIMS[i].name));
    }
    void fs_plugin_shims(void), rtld_plugin_shims(void);   /* (hle_fs.c, hle_rtld.c) */
    fs_plugin_shims();
    rtld_plugin_shims();
}

/* pthread_cond_init for the plugins. Rust's pthread_cond_t is 8 bytes on this system, the last ones of the 96-byte
 * block each thread's handle is; the SDK's own function clears 32, so the first 24 bytes of the next block became
 * zeros (a menu's list of animations, once: a crash at main+0x3f070). The SDK uses only these 8, in every call:
 * a state byte (1: made) and the key at +4. Modules loaded from here on get this one; the game and the SDK do not. */
static void plugin_cond_init(Cpu *c) {
    *PW(u64, c->x[0]) = 1;
    c->x[0] = 0;
}

/* get_plugin_addresses(addr, *start, *end): the plugin's module around an address */
HLE(get_plugin_addresses) {
    char a[96];
    LOG("get_plugin_addresses(%s): not known here", rt_describe(c->x[0], a, sizeof a));
    if (c->x[1]) *PW(u64, c->x[1]) = 0;
    if (c->x[2]) *PW(u64, c->x[2]) = 0;
}

/* nn::ro::LookupSymbol(*address, name) */
static u64 smashline_adapt(const char *name, u64 addr);   /* (below: Smashline 2.0 for 1.6 plugins) */
static void lookup_symbol(Cpu *c) {
    const char *name = guest_str(c->x[1]);
    u64 addr = smashline_adapt(name, rt_resolve_weak(name));
    LOG("LookupSymbol %s: %#llx", name, (unsigned long long)addr);
    if (!addr) { c->x[0] = R_NOT_FOUND; return; }
    *PW(u64, c->x[0]) = addr;
    c->x[0] = 0;
}

/* Plugins check that the plugins they need are installed (rom:/skyline/plugins/<lib>.nro): the
 * ones the runtime provides natively are, and so are the standard plugins in the port's own
 * skyline/plugins (One Slot Effects, which Tofu Yi's movesets check for and stop without: their
 * forms all shown at once, no specials). (hle_fs.c asks for a RomFS path with no "rom:/".) */
int skyline_provides(const char *path) {
    static const char *const natives[] = {"skyline/plugins/libsmashline_plugin.nro", "skyline/plugins/libnro_hook.nro",
                                          "skyline/plugins/libarcropolis.nro",
                                          /* (linked into each plugin that uses it) */
                                          "skyline/plugins/libparam_config.nro",
                                          /* (loaded from plugins.txt; Vegeta and Gogeta stop unless this path exists) */
                                          "skyline/plugins/libone_slot_eff.nro",
                                          /* (not yet: plugins check for it, Sonic Re-Imagined without using it) */
                                          "skyline/plugins/libthe_csk_collection.nro", 0};
    while (*path == '/') path++;
    for (int i = 0; natives[i]; i++)
        if (!strcmp(path, natives[i])) return 1;
    const char *name = path + 16;   /* (after "skyline/plugins/") */
    if (strncmp(path, "skyline/plugins/", 16) || !*name || strchr(name, '/') || strstr(name, "..")) return 0;
    size_t n = strlen(name);
    if (n < 5 || _stricmp(name + n - 4, ".nro")) return 0;
    char host[1200];   /* (<tree>/skyline/plugins: the data dir is <tree>/dump/modules) */
    snprintf(host, sizeof host, "%s/../../skyline/plugins/%s", rt_data_dir, name);
    return GetFileAttributesA(host) != INVALID_FILE_ATTRIBUTES;
}

/* ---- Smashline 2 ------------------------------------------------------------------- */
/* Hash40: the CRC-32 of the name, its length in bits 32-39 */
static u64 hash40(const char *s, size_t n) {
    u32 crc = 0xFFFFFFFFu;
    for (size_t i = 0; i < n; i++) {
        crc ^= (u8)s[i];
        for (int k = 0; k < 8; k++) crc = crc >> 1 ^ (0xEDB88320u & (0u - (crc & 1)));
    }
    return (u64)~crc | (u64)(n & 0xFF) << 32;
}

/* A Smashline costume list ({const usize *data; usize len}), copied: the slots a script is for. */
typedef struct { u32 n; u32 *slots; } Costume;
typedef struct { u64 agent, script, function; int category; Costume costume; } AcmdScript;
typedef struct { u64 agent, function; int status, line; Costume costume; } StatusScript;
typedef struct { u64 agent, function; int line; u32 ran; Costume costume; } LineCallback;
static AcmdScript *acmd;
static StatusScript *statuses;
static LineCallback *lines;
static u32 acmd_n, status_n, line_n, acmd_cap, status_cap, line_cap;
static SRWLOCK scripts_lock = SRWLOCK_INIT;
static const char *const CATEGORY[] = {"game", "effect", "sound", "expression"};
enum { LINE_MAIN = 1, SET_STATUS_SCRIPTS = 9 };   /* (smashline StatusLine; L2CFighterBase's virtual function) */
static u64 FIGHTER_HASH, WEAPON_HASH;             /* Hash40("fighter"), ("weapon"): scripts for every one */

#define PUSH(arr, n, cap, ...) do { \
    AcquireSRWLockExclusive(&scripts_lock); \
    if (n == cap) arr = realloc(arr, sizeof *arr * (cap = cap * 2 + 64)); \
    arr[n++] = (__VA_ARGS__); \
    ReleaseSRWLockExclusive(&scripts_lock); \
} while (0)

static Costume costume_of(u64 data, u64 len) {
    Costume k = {0, NULL};
    if (!data || !len || len > 4096) return k;
    k.slots = malloc(sizeof *k.slots * len);
    for (u64 i = 0; i < len; i++) k.slots[i] = (u32)*P(u64, data + 8 * i);
    k.n = (u32)len;
    return k;
}
static int has_slot(Costume k, int slot) {
    for (u32 i = 0; i < k.n; i++) if ((int)k.slots[i] == slot) return 1;
    return 0;
}
/* Smashline's rule: a slot some plugin claimed for this agent (a "new character" on extra
 * costumes) gets only the scripts for that slot; any other slot gets the scripts with no list. */
static int claimed(u64 agent, int slot) {
    for (u32 i = 0; i < acmd_n; i++) if (acmd[i].agent == agent && has_slot(acmd[i].costume, slot)) return 1;
    for (u32 i = 0; i < status_n; i++) if (statuses[i].agent == agent && has_slot(statuses[i].costume, slot)) return 1;
    for (u32 i = 0; i < line_n; i++) if (lines[i].agent == agent && has_slot(lines[i].costume, slot)) return 1;
    return 0;
}
static int for_slot(Costume k, int is_claimed, int slot) { return is_claimed ? has_slot(k, slot) : !k.n; }

static const char *slots_text(Costume k) {
    static __declspec(thread) char text[48];
    if (!k.n) return "";
    if (k.n == 1) snprintf(text, sizeof text, " (costume c%02u)", k.slots[0]);
    else snprintf(text, sizeof text, " (%u costumes, c%02u...c%02u)", k.n, k.slots[0], k.slots[k.n - 1]);
    return text;
}

static void add_acmd(u64 agent, Costume k, u64 script, int category, u64 function) {
    PUSH(acmd, acmd_n, acmd_cap, (AcmdScript){agent, script, function, category, k});
    LOG("acmd %#llx %s script %#llx%s -> %#llx", (unsigned long long)agent, CATEGORY[category & 3], (unsigned long long)script,
        slots_text(k), (unsigned long long)function);
}
static void add_status(u64 agent, Costume k, int status, int line, u64 function) {
    if (!agent) agent = hash40("common", 6);
    PUSH(statuses, status_n, status_cap, (StatusScript){agent, function, status, line, k});
    LOG("status %#llx kind %d line %d%s -> %#llx", (unsigned long long)agent, status, line, slots_text(k), (unsigned long long)function);
}
static void add_line(u64 agent, Costume k, int line, u64 function) {
    PUSH(lines, line_n, line_cap, (LineCallback){agent, function, line, 0, k});
    LOG("line callback %#llx line %d%s -> %#llx%s", (unsigned long long)agent, line, slots_text(k), (unsigned long long)function,
        line == LINE_MAIN ? "" : " (only the Main line's are run yet)");
}

/* (agent, script, category, priority, function) and (agent, costume, script, category, priority, function) */
HLE(smashline_install_acmd_script) { add_acmd(c->x[0], (Costume){0}, c->x[1], (int)c->x[2], c->x[4]); }
HLE(smashline_install_acmd_script_costume) { add_acmd(c->x[0], costume_of(c->x[1], c->x[2]), c->x[3], (int)c->x[4], c->x[6]); }
/* (agent or 0: common, status, line, function) */
HLE(smashline_install_status_script) { add_status(c->x[0], (Costume){0}, (int)c->x[1], (int)c->x[2], c->x[3]); }
HLE(smashline_install_status_script_costume) { add_status(c->x[0], costume_of(c->x[1], c->x[2]), (int)c->x[3], (int)c->x[4], c->x[5]); }
/* (agent or 0, line, function) */
HLE(smashline_install_line_callback) { add_line(c->x[0], (Costume){0}, (int)c->x[1], c->x[2]); }
HLE(smashline_install_line_callback_costume) { add_line(c->x[0], costume_of(c->x[1], c->x[2]), (int)c->x[3], c->x[4]); }
/* (agent or 0, event, function): object events need hooks inside main's object code - not yet */
HLE(smashline_install_state_callback) {
    LOG("state callback %#llx event %d -> %#llx: NOT SUPPORTED yet, left out", (unsigned long long)c->x[0], (int)c->x[1],
        (unsigned long long)c->x[2]);
}
HLE(smashline_install_state_callback_costume) {
    LOG("state callback %#llx event %d (costumes) -> %#llx: NOT SUPPORTED yet, left out", (unsigned long long)c->x[0], (int)c->x[3],
        (unsigned long long)c->x[4]);
}

/* What the game had before a plugin's script went in: (agent, script hash or status/line) ->
 * function, for smashline_get_original_acmd and _status. Agents come and go at the same
 * addresses: an entry is overwritten when its agent is made again. */
#define ORIGINALS 65536
static struct { u64 agent, key, function; } originals[ORIGINALS];
static SRWLOCK originals_lock = SRWLOCK_INIT;
static u32 original_slot(u64 agent, u64 key) { return (u32)((agent * 0x9E3779B97F4A7C15ull ^ key * 0xC2B2AE3D27D4EB4Full) >> 48); }
static void remember(u64 agent, u64 key, u64 function) {
    AcquireSRWLockExclusive(&originals_lock);
    u32 i = original_slot(agent, key);
    for (u32 k = 0; k < 64; k++, i = (i + 1) & (ORIGINALS - 1))
        if (!originals[i].agent || (originals[i].agent == agent && originals[i].key == key)) {
            originals[i].agent = agent; originals[i].key = key; originals[i].function = function;
            break;
        }
    ReleaseSRWLockExclusive(&originals_lock);
}
static u64 recall(u64 agent, u64 key) {
    u64 f = 0;
    AcquireSRWLockShared(&originals_lock);
    u32 i = original_slot(agent, key);
    for (u32 k = 0; k < 64 && originals[i].agent; k++, i = (i + 1) & (ORIGINALS - 1))
        if (originals[i].agent == agent && originals[i].key == key) { f = originals[i].function; break; }
    ReleaseSRWLockShared(&originals_lock);
    return f;
}
#define STATUS_KEY(line, status) ((u64)(u32)(line) << 32 | (u32)(status) | 1ull << 63)
HLE(smashline_get_original_acmd) { c->x[0] = recall(c->x[0], c->x[1]); }                       /* (agent, hash) */
HLE(smashline_get_original_status) { c->x[0] = recall(c->x[0], STATUS_KEY(c->x[1], c->x[2])); }   /* (agent, line, kind) */
/* (module name {ptr, len}, offset): an address in another module's code */
HLE(smashline_get_target_function) {
    char name[96] = "";
    u64 len = c->x[1] < sizeof name ? c->x[1] : sizeof name - 1;
    if (c->x[0]) memcpy(name, P(char, c->x[0]), len);
    name[len] = 0;
    u64 base = strcmp(name, "main") ? rt_load_nro_named(c, name) : MAIN_BASE;
    LOG("get_target_function %s+%#llx: %s", name, (unsigned long long)c->x[2], base ? "found" : "NOT loaded");
    c->x[0] = base ? base + c->x[2] : 0;
}

/* ---- which agent: name, costume slot ---- */
#define FIGHTER_NAMES (MAIN_BASE + 0x4f81e20)       /* const char *[118]: fighter names, by kind */
#define FIGHTER_COUNT 118
#define WEAPON_NAMES (MAIN_BASE + 0x5186bd0)        /* const char *[0x267]: weapon names, by kind */
#define WEAPON_OWNER_NAMES (MAIN_BASE + 0x5189240)  /* ... and their owners' */
#define WEAPON_COUNT 0x267
#define ENTRY_TABLE (MAIN_BASE + 0x5324680)         /* (smashline utils.rs: an entry's costume) */

static const char *guest_name(u64 table, int i, int count) {
    if (i < 0 || i >= count) return NULL;
    u64 ptr = *P(u64, table + 8ull * i);
    return ptr >= MAIN_BASE && ptr < MAIN_BASE + 0x8000000 ? P(const char, ptr) : NULL;
}

/* A fighter's kind by its name ("palutena"): -1 if none (the bench, hle_bench.c). */
int skyline_fighter_kind(const char *name) {
    for (int k = 0; k < FIGHTER_COUNT; k++) {
        const char *n = guest_name(FIGHTER_NAMES, k, FIGHTER_COUNT);
        if (n && !strcmp(n, name)) return k;
    }
    return -1;
}

typedef struct { u64 hash; int slot, weapon; char name[64]; } Agent;

/* The agent a battle object is: a fighter ("sonic") or a weapon ("sonic_gimmickjump"), and the
 * costume slot of the player it belongs to (-1: none). 0 hash: neither. */
static Agent agent_of(u64 object, int kind) {
    Agent a = {0, -1, 0, ""};
    if (!object) return a;
    u32 category = *P(u32, object + 8) >> 28;
    if (kind < 0) kind = *P(i32, object + 0xC);
    if (category == 0) {
        const char *n = guest_name(FIGHTER_NAMES, kind, FIGHTER_COUNT);
        if (n) snprintf(a.name, sizeof a.name, "%s", n);
    } else if (category == 1) {
        const char *o = guest_name(WEAPON_OWNER_NAMES, kind, WEAPON_COUNT), *n = guest_name(WEAPON_NAMES, kind, WEAPON_COUNT);
        if (o && n) snprintf(a.name, sizeof a.name, "%s_%s", o, n);
        a.weapon = 1;
    }
    if (!*a.name) return a;
    a.hash = hash40(a.name, strlen(a.name));
    int entry = *P(i32, object + 0x10);
    u64 vec = *P(u64, ENTRY_TABLE);
    if (entry >= 0 && entry <= 7 && vec) {
        u64 info = *P(u64, vec + 8ull * entry + 0xE8);
        if (info) a.slot = *P(i32, info + 100);
    }
    return a;
}

/* ---- ACMD: the agent factories ---- */
/* The game's agent factories (main, 13.0.5; smashline's create_agent.rs): (object, module
 * accessor, lua state) -> agent, one per script category; the "share" ones, for fighters that
 * share another's code, take the fighter kind first. */
static const struct { u64 offset; int category, share; } FACTORIES[] = {
    {0x64c310, 0, 0}, {0x64c930, 1, 0}, {0x64cf50, 3, 0}, {0x64d570, 2, 0},
    {0x64db90, 0, 1}, {0x64e2a0, 1, 1}, {0x64e8b0, 3, 1}, {0x64eec0, 2, 1},
    {0x33acde0 + 0x5B0, 0, 0}, {0x33add40 + 0x5B0, 1, 0}, {0x33aeca0 + 0x5B0, 2, 0},   /* weapons */
};
#define NFACTORIES (sizeof FACTORIES / sizeof *FACTORIES)
static u64 factory_original[NFACTORIES];

/* lib::L2CAgent's function_map (a libc++ unordered_map<Hash40, fn> at +0x10): each node
 * {next, hash, key, function}, the list from +0x20 */
static u64 agent_function(u64 agent, u64 script) {
    u64 node = *P(u64, agent + 0x20);
    for (int i = 0; node && i < 100000; i++, node = *P(u64, node))
        if (*P(u64, node + 16) == script) return *P(u64, node + 24);
    return 0;
}

static void created(Cpu *c, int which) {
    int category = FACTORIES[which].category, share = FACTORIES[which].share;
    u64 object = c->x[share ? 1 : 0];
    int kind = share ? (int)c->x[0] : -1;
    rt_call(c, factory_original[which]);
    u64 agent = c->x[0];
    Agent a = agent && object ? agent_of(object, kind) : (Agent){0};
    if (!a.hash) return;
    u32 put = 0;
    AcquireSRWLockShared(&scripts_lock);
    u32 n = acmd_n;
    int is_claimed = claimed(a.hash, a.slot);
    ReleaseSRWLockShared(&scripts_lock);
    for (u32 i = 0; i < n; i++)
        if (acmd[i].agent == a.hash && acmd[i].category == category && for_slot(acmd[i].costume, is_claimed, a.slot)) {
            remember(agent, acmd[i].script, agent_function(agent, acmd[i].script));
            rt_callsym(c, "_ZN3lib8L2CAgent20sv_set_function_hashEPvN3phx6Hash40E", 3, agent, acmd[i].function, acmd[i].script);
            put++;
        }
    if (put) LOG("%s (c%02d) %s agent %#llx: %u acmd scripts from plugins", a.name, a.slot, CATEGORY[category], (unsigned long long)agent, put);
    c->x[0] = agent;
}
#define FACTORY(k) static void factory_##k(Cpu *c) { created(c, k); }
FACTORY(0) FACTORY(1) FACTORY(2) FACTORY(3) FACTORY(4) FACTORY(5) FACTORY(6) FACTORY(7) FACTORY(8) FACTORY(9) FACTORY(10)
static GuestFn *const factory_hooks[NFACTORIES] = {factory_0, factory_1, factory_2, factory_3, factory_4, factory_5,
                                                   factory_6, factory_7, factory_8, factory_9, factory_10};

/* ---- weapons plugins clone (smashline_clone_weapon): a fighter gets another fighter's article ---- */
/* The game asks for a fighter's static data (main+0x64b730: kind -> StaticFighterData, its article
 * table at +8: {ArticleDescriptor *descriptors (32 bytes each, weapon id first); count}); the
 * fighters with new articles get a copy with them appended, max counts changed as plugins say
 * (smashline cloning/weapons.rs). */
#define STATIC_FIGHTER_DATA 0x64b730
static u64 static_data_original;
static struct { int owner, original_owner, weapon; } new_articles[128];
static u32 new_article_n;
static struct { int weapon, count; } weapon_counts[128];
static u32 weapon_count_n;
static u64 static_cache[FIGHTER_COUNT];
static struct { int weapon, old_owner, owner; u64 owner_name, new_name; } new_agents[128];
static u32 new_agent_n;
static volatile int current_owner = -1;   /* (the fighter being set up: main+0x6079d0) */
static SRWLOCK weapons_lock = SRWLOCK_INIT;

static int fighter_index(u64 str, u64 len) {
    char name[64];
    if (!str || len >= sizeof name) return -1;
    memcpy(name, P(char, str), len);
    name[len] = 0;
    for (int k = 0; k < FIGHTER_COUNT; k++) {
        const char *n = guest_name(FIGHTER_NAMES, k, FIGHTER_COUNT);
        if (n && !strcmp(n, name)) return k;
    }
    LOG("smashline: no fighter called %s", name);
    return -1;
}

/* (original owner {ptr, len}, original article id, new owner {ptr, len}, new name {ptr, len}, use original code) -> id */
HLE(smashline_clone_weapon) {
    int from = fighter_index(c->x[0], c->x[1]), weapon = (int)c->x[2], to = fighter_index(c->x[3], c->x[4]);
    char name[64] = "";
    if (c->x[5] && c->x[6] < sizeof name) { memcpy(name, P(char, c->x[5]), c->x[6]); name[c->x[6]] = 0; }
    AcquireSRWLockExclusive(&weapons_lock);
    int id = 0;
    for (u32 i = 0; i < new_article_n; i++)
        if (new_articles[i].owner == to) {
            if (new_articles[i].original_owner == from && new_articles[i].weapon == weapon) { ReleaseSRWLockExclusive(&weapons_lock); c->x[0] = (u64)id; return; }
            id++;
        }
    if (from >= 0 && to >= 0 && new_article_n < sizeof new_articles / sizeof *new_articles) {
        new_articles[new_article_n].owner = to; new_articles[new_article_n].original_owner = from;
        new_articles[new_article_n++].weapon = weapon;
        memset(static_cache, 0, sizeof static_cache);
        if (new_agent_n < sizeof new_agents / sizeof *new_agents) {   /* (the names its data goes by: the new owner's) */
            char owner[64] = "";
            const char *n = guest_name(FIGHTER_NAMES, to, FIGHTER_COUNT);
            if (n) snprintf(owner, sizeof owner, "%s", n);
            new_agents[new_agent_n].weapon = weapon; new_agents[new_agent_n].old_owner = from; new_agents[new_agent_n].owner = to;
            new_agents[new_agent_n].owner_name = rt_guest_copy(owner, strlen(owner) + 1);
            new_agents[new_agent_n].new_name = rt_guest_copy(name, strlen(name) + 1);
            new_agent_n++;
        }
    }
    ReleaseSRWLockExclusive(&weapons_lock);
    LOG("smashline: weapon %d of fighter %d cloned to fighter %d as %s (article %d)", weapon, from, to, name, id);
    c->x[0] = (u64)id;
}
HLE(smashline_update_weapon_count) {   /* (article id, new count) */
    AcquireSRWLockExclusive(&weapons_lock);
    if (weapon_count_n < sizeof weapon_counts / sizeof *weapon_counts) {
        weapon_counts[weapon_count_n].weapon = (int)c->x[0];
        weapon_counts[weapon_count_n++].count = (int)c->x[1];
        memset(static_cache, 0, sizeof static_cache);
    }
    ReleaseSRWLockExclusive(&weapons_lock);
}
HLE(smashline_whitelist_kirby_copy_article) {
    LOG("smashline: Kirby copy article %d of fighter %d: not supported yet (Kirby's copy keeps its own)", (int)c->x[1], (int)c->x[0]);
}
HLE(smashline_add_param_object) {   /* (fighter {ptr, len}, name {ptr, len}) */
    LOG("smashline: param object for fighter %d: not supported yet, left out", fighter_index(c->x[0], c->x[1]));
}
HLE(smashline_get_action_registry) { c->x[0] = 0; LOG("smashline: action registry (script files): not supported, none"); }
HLE(smashline_reload_script) { (void)c; }
HLE(smashline_remove_by_plugin_range) { (void)c; }

/* ---- the real Smashline 2.0, for plugins built for 1.6 ---- */
/* Smashline 2.0 changed three exports (smashline src/api.rs, v1.6.8 -> v2.0.0):
 *   clone_weapon(original owner, article id, new owner, new name, use original code) -> index
 *     is now (owner, name, article id, use original code) -> {generate id, weapon kind}: a clone is
 *     a new weapon kind (0x267 on), where 1.6's kept the original's kind; 1.6 returned the clone's
 *     place among its owner's added articles (generate id = the owner's vanilla count + it)
 *   update_weapon_count(weapon kind, count) is now (fighter, generate id, count)
 *   whitelist_kirby_copy_article(fighter, weapon kind) is now (fighter, generate id)
 * Plugins find them with LookupSymbol, when first called: when the real Smashline is 2.0, those
 * three answer with the adapters here. A plugin built for 2.0 has the names of 2.0's new functions
 * in it, or clones with a name pointer where 1.6's had the article id: its calls go through as they
 * are; any other's are changed to 2.0's (1.6's weapon kind = the fighters' vanilla articles of that
 * kind and every clone the adapter made of it, before or after the call, as 1.6 matched them). */
u32 rt_module_count(void);   /* (host.c) */
u64 rt_module_base(u32 i);
u64 rt_module_size(u32 i);
#define SL_FIGHTERS 94
static const signed char SL_MAX_GENERATE[SL_FIGHTERS] = {   /* (descriptors.rs MAX_GENERATE_ARTICLE_IDS) */
    5, 0, 8, 8, 9, 3, 38, 5, 5, 3, 7, 1, 1, 3, 3, 1, 4, 3, 4, 5, 5, -1, 0, 7, 1, 3, 0, 0, 8, 2, 5, 1,
    7, 2, 14, 0, 0, 2, 2, 9, 9, 3, 8, 4, 2, 9, 8, 4, 20, 16, 7, 3, 4, 3, 8, 5, 6, 2, 8, 11, 2, 2, 1, 4,
    5, 11, 1, 9, 9, 6, 19, 3, 1, 4, 13, 7, 7, 0, -1, -1, 1, 3, 7, 9, 9, 3, 8, 21, 23, 4, 4, 7, 4, 7};
static const char *const SL2_ONLY[] = {   /* (2.0's exports 1.6 has not) */
    "smashline_clone_article_descriptor", "smashline_enable_weapon_module", "smashline_get_original_fighter_vtable",
    "smashline_get_original_weapon_vtable", "smashline_load_weapon_lvd", "smashline_refresh_weapon_lvd",
    "smashline_replace_article_descriptor_func", "smashline_replace_fighter_vtable",
    "smashline_replace_fighter_vtable_costume", "smashline_replace_weapon_vtable",
    "smashline_set_weapon_lvd_nodes", "smashline_set_weapon_module_factory", 0};
static u64 sl_real[3];   /* clone_weapon, update_weapon_count, whitelist_kirby_copy_article: 2.0's */
static struct { u64 base; int built_for_2; } sl_modules[64];
static u32 sl_module_n;
static struct { int owner, original_owner, weapon, generate; } sl_clones[256];
static u32 sl_clone_n;
static struct { int fighter, weapon, count; } sl_pending[256];   /* (fighter -1: a weapon count; else a whitelist) */
static u32 sl_pending_n;
static int sl_vanilla[SL_FIGHTERS][40], sl_vanilla_n[SL_FIGHTERS];   /* the weapon kind of each vanilla article */
static SRWLOCK sl_lock = SRWLOCK_INIT;

/* Whether the module calling (its return address) is built for Smashline 2.0: 2.0's new names in
 * it, or it said so (clone_weapon's arguments); -1 for neither yet, 0 and 1 to set. */
static int sl_built_for_2(u64 caller, int set) {
    u64 base = 0, size = 0;
    for (u32 i = 0; i < rt_module_count() && !base; i++)
        if (caller - rt_module_base(i) < rt_module_size(i)) { base = rt_module_base(i); size = rt_module_size(i); }
    if (!base) return 0;
    AcquireSRWLockExclusive(&sl_lock);
    u32 m = 0;
    while (m < sl_module_n && sl_modules[m].base != base) m++;
    if (m == sl_module_n && m < sizeof sl_modules / sizeof *sl_modules) {
        int found = 0;
        const char *image = P(const char, base);
        for (int k = 0; SL2_ONLY[k] && !found; k++) {
            size_t n = strlen(SL2_ONLY[k]) + 1;   /* (the name and its terminator: not a longer name's start) */
            for (const char *p = image; !found && (p = memchr(p, 's', size - (u64)(p - image))) && (u64)(p - image) + n <= size; p++)
                found = !memcmp(p, SL2_ONLY[k], n);
        }
        sl_modules[m].base = base;
        sl_modules[m].built_for_2 = found;
        sl_module_n++;
        char a[96];
        LOG("smashline: %s is built for Smashline %s", rt_describe(base, a, sizeof a), found ? "2.0" : "1.6 (adapted)");
    }
    int r = m < sl_module_n ? sl_modules[m].built_for_2 : 0;
    if (m < sl_module_n && set >= 0) sl_modules[m].built_for_2 = r = set;
    ReleaseSRWLockExclusive(&sl_lock);
    return r;
}

/* A fighter's vanilla articles: the weapon kind of each, by generate id (2.0's static fighter data
 * hook puts the vanilla ones first) */
static int sl_vanilla_articles(Cpu *c, int fighter) {
    if (fighter < 0 || fighter >= SL_FIGHTERS || SL_MAX_GENERATE[fighter] < 0) return 0;
    if (!sl_vanilla_n[fighter]) {
        c->x[0] = (u64)fighter;
        rt_call(c, MAIN_BASE + STATIC_FIGHTER_DATA);
        u64 data = c->x[0], info = data ? *P(u64, data + 8) : 0;
        u64 n = info ? *P(u64, info + 8) : 0;
        if (n > (u64)SL_MAX_GENERATE[fighter] + 1) n = (u64)SL_MAX_GENERATE[fighter] + 1;
        if (n > 40) n = 40;
        for (u64 i = 0; i < n; i++) sl_vanilla[fighter][i] = *P(i32, *P(u64, info) + 32 * i);
        sl_vanilla_n[fighter] = n ? (int)n : -1;
    }
    return sl_vanilla_n[fighter] > 0 ? sl_vanilla_n[fighter] : 0;
}

static void sl_pend(int fighter, int weapon, int count) {
    AcquireSRWLockExclusive(&sl_lock);
    if (sl_pending_n < sizeof sl_pending / sizeof *sl_pending) {
        sl_pending[sl_pending_n].fighter = fighter; sl_pending[sl_pending_n].weapon = weapon;
        sl_pending[sl_pending_n++].count = count;
    }
    ReleaseSRWLockExclusive(&sl_lock);
}
static void sl_update(Cpu *c, int fighter, int generate, int count) {
    LOG("smashline: (1.6) weapon count of fighter %d's article %d: %d", fighter, generate, count);
    c->x[0] = (u64)fighter; c->x[1] = (u64)generate; c->x[2] = (u64)count;
    rt_call(c, sl_real[1]);
}
static void sl_whitelist(Cpu *c, int fighter, int generate) {
    LOG("smashline: (1.6) Kirby copies fighter %d's article %d", fighter, generate);
    c->x[0] = (u64)fighter; c->x[1] = (u64)generate;
    rt_call(c, sl_real[2]);
}

/* (1.6: original owner {ptr, len}, article id, new owner {ptr, len}, new name {ptr, len}, use original code) -> index
 * (2.0: owner {ptr, len}, name {ptr, len}, article id, use original code) -> {generate id, weapon kind} */
static void sl_clone_weapon(Cpu *c) {
    if (c->x[3] < 0x10000) { sl_built_for_2(c->x[30], 1); rt_call(c, sl_real[0]); return; }   /* (a name's length, not 1.6's owner pointer: 2.0's) */
    sl_built_for_2(c->x[30], 0);
    int from = fighter_index(c->x[0], c->x[1]), weapon = (int)c->x[2], to = fighter_index(c->x[3], c->x[4]);
    if (to < 0 || to >= SL_FIGHTERS) { c->x[0] = 0; return; }
    int vanilla = SL_MAX_GENERATE[to] + 1;
    AcquireSRWLockShared(&sl_lock);
    for (u32 i = 0; i < sl_clone_n; i++)   /* (1.6: the same article of the same fighter cloned again is the one there) */
        if (sl_clones[i].owner == to && sl_clones[i].original_owner == from && sl_clones[i].weapon == weapon) {
            int generate = sl_clones[i].generate;
            ReleaseSRWLockShared(&sl_lock);
            c->x[0] = (u64)(u32)(generate - vanilla);
            return;
        }
    ReleaseSRWLockShared(&sl_lock);
    if (weapon < 0 || weapon >= WEAPON_COUNT) { c->x[0] = 0; return; }
    const char *owner = guest_name(WEAPON_OWNER_NAMES, weapon, WEAPON_COUNT), *wanted = guest_name(FIGHTER_NAMES, from, FIGHTER_COUNT);
    if (owner && wanted && strcmp(owner, wanted))   /* (2.0 takes the article from the fighter it belongs to) */
        LOG("smashline: (1.6) clone of %s's article %d: 2.0 takes it from %s", wanted, weapon, owner);
    u64 name = c->x[5], name_len = c->x[6], use_original_code = c->x[7] & 1;
    c->x[0] = c->x[3]; c->x[1] = c->x[4];
    c->x[2] = name; c->x[3] = name_len;
    c->x[4] = (u64)(u32)weapon; c->x[5] = use_original_code;
    rt_call(c, sl_real[0]);
    int generate = (int)(u32)c->x[0], kind = (int)(c->x[0] >> 32);
    AcquireSRWLockExclusive(&sl_lock);
    if (sl_clone_n < sizeof sl_clones / sizeof *sl_clones) {
        sl_clones[sl_clone_n].owner = to; sl_clones[sl_clone_n].original_owner = from;
        sl_clones[sl_clone_n].weapon = weapon; sl_clones[sl_clone_n++].generate = generate;
    }
    u32 pending = sl_pending_n;
    ReleaseSRWLockExclusive(&sl_lock);
    LOG("smashline: (1.6) weapon %d of fighter %d cloned to fighter %d: weapon kind %#x, article %d (index %d)",
        weapon, from, to, kind, generate, generate - vanilla);
    for (u32 i = 0; i < pending; i++)   /* (what 1.6 would have applied to it too) */
        if (sl_pending[i].weapon == weapon) {
            if (sl_pending[i].fighter < 0) sl_update(c, to, generate, sl_pending[i].count);
            else if (sl_pending[i].fighter == to) sl_whitelist(c, to, generate);
        }
    c->x[0] = (u64)(u32)(generate - vanilla);
}

/* (1.6: weapon kind, count; 2.0: fighter, generate id, count) */
static void sl_update_weapon_count(Cpu *c) {
    if (sl_built_for_2(c->x[30], -1)) { rt_call(c, sl_real[1]); return; }
    int weapon = (int)c->x[0], count = (int)c->x[1];
    sl_pend(-1, weapon, count);
    for (int f = 0; f < SL_FIGHTERS; f++) {
        int n = sl_vanilla_articles(c, f);
        for (int i = 0; i < n; i++) if (sl_vanilla[f][i] == weapon) sl_update(c, f, i, count);
    }
    for (u32 i = 0; i < sl_clone_n; i++) if (sl_clones[i].weapon == weapon) sl_update(c, sl_clones[i].owner, sl_clones[i].generate, count);
}

/* (1.6: fighter, weapon kind; 2.0: fighter, generate id) */
static void sl_whitelist_kirby_copy_article(Cpu *c) {
    if (sl_built_for_2(c->x[30], -1)) { rt_call(c, sl_real[2]); return; }
    int fighter = (int)c->x[0], weapon = (int)c->x[1];
    sl_pend(fighter, weapon, 0);
    int n = sl_vanilla_articles(c, fighter);
    for (int i = 0; i < n; i++) if (sl_vanilla[fighter][i] == weapon) sl_whitelist(c, fighter, i);
    for (u32 i = 0; i < sl_clone_n; i++)
        if (sl_clones[i].owner == fighter && sl_clones[i].weapon == weapon) sl_whitelist(c, fighter, sl_clones[i].generate);
}

static u64 smashline_adapt(const char *name, u64 addr) {
    static const char *const changed[3] = {"smashline_clone_weapon", "smashline_update_weapon_count", "smashline_whitelist_kirby_copy_article"};
    static GuestFn *const adapters[3] = {sl_clone_weapon, sl_update_weapon_count, sl_whitelist_kirby_copy_article};
    static u64 native[3];
    for (int k = 0; k < 3; k++)
        if (addr && !strcmp(name, changed[k]) && rt_resolve_weak("smashline_replace_fighter_vtable")) {   /* (the real 2.0) */
            sl_real[k] = addr;
            if (!native[k]) native[k] = rt_native(adapters[k], changed[k]);
            return native[k];
        }
    return addr;
}

/* While a fighter is set up (main+0x6079d0: (object, id, kind, entry, hash)), the game looks up its
 * articles' data by owner and name: for a cloned one, the new owner's and name (inline hooks at
 * smashline's places: the value a register is about to be used as, replaced). */
#define FIGHTER_INIT 0x6079d0
static u64 fighter_init_original;
static void fighter_init(Cpu *c) {
    int was = current_owner;
    current_owner = (int)c->x[2];
    rt_call(c, fighter_init_original);
    current_owner = was;
}
enum { SWAP_OWNER, SWAP_OWNER_NAME, SWAP_NAME };
static void swap_weapon(Cpu *c, u64 arg) {   /* (arg: kind << 16 | source register << 8 | destination register) */
    int kind = (int)(arg >> 16), src = (int)(arg >> 8 & 0xFF), dst = (int)(arg & 0xFF), owner = current_owner;
    if (owner < 0) return;
    for (u32 i = 0; i < new_agent_n; i++)
        if (new_agents[i].weapon == (int)c->x[src] && new_agents[i].owner == owner) {
            c->x[dst] = kind == SWAP_OWNER ? (u64)new_agents[i].owner : kind == SWAP_OWNER_NAME ? new_agents[i].owner_name : new_agents[i].new_name;
            return;
        }
}
static const struct { u64 offset; int kind, src, dst; } WEAPON_SWAPS[] = {
    {0x33b6628 + 0x5B0, SWAP_OWNER, 21, 26}, {0x33acf78 + 0x5B0, SWAP_OWNER, 22, 8}, {0x33aee38 + 0x5B0, SWAP_OWNER, 22, 8},
    {0x33aded8 + 0x5B0, SWAP_OWNER, 22, 8}, {0x33ac040 + 0x5B0, SWAP_OWNER, 22, 8},
    {0x17e0a4c - 0x40, SWAP_OWNER_NAME, 26, 25}, {0x33ace7c + 0x5B0, SWAP_OWNER_NAME, 8, 2}, {0x33aed3c + 0x5B0, SWAP_OWNER_NAME, 8, 2},
    {0x33adddc + 0x5B0, SWAP_OWNER_NAME, 8, 2}, {0x33abf54 + 0x5B0, SWAP_OWNER_NAME, 8, 2},
    {0x17e098c - 0x40, SWAP_NAME, 23, 22}, {0x33b6830 + 0x5B0, SWAP_NAME, 21, 27}, {0x33b69f0 + 0x5B0, SWAP_NAME, 21, 2},
    {0x33b6d14 + 0x5B0, SWAP_NAME, 21, 2}, {0x33ace8c + 0x5B0, SWAP_NAME, 8, 3}, {0x33aed4c + 0x5B0, SWAP_NAME, 8, 3},
    {0x33addec + 0x5B0, SWAP_NAME, 8, 3}, {0x33abf64 + 0x5B0, SWAP_NAME, 8, 3},
};

static void static_data(Cpu *c) {
    int kind = (int)c->x[0];
    rt_call(c, static_data_original);
    u64 data = c->x[0];
    if (!data || kind < 0 || kind >= FIGHTER_COUNT || (!new_article_n && !weapon_count_n)) return;
    if (static_cache[kind]) { c->x[0] = static_cache[kind]; return; }
    u64 info = *P(u64, data + 8);
    u64 descs = info ? *P(u64, info) : 0, count = info ? *P(u64, info + 8) : 0;
    u32 extra = 0;
    for (u32 i = 0; i < new_article_n; i++) if (new_articles[i].owner == kind) extra++;
    int counts_change = 0;
    for (u64 k = 0; k < count && !counts_change; k++)
        for (u32 j = 0; j < weapon_count_n; j++) if (weapon_counts[j].weapon == *P(i32, descs + 32 * k)) counts_change = 1;
    if (!extra && !counts_change) return;
    u64 table = rt_callsym(c, "malloc", 1, (count + extra) * 32 + 16 + 88);
    if (!table) { c->x[0] = data; return; }
    memcpy(G2W(table, count * 32), P(void, descs), count * 32);
    u64 n = count;
    for (u32 i = 0; i < new_article_n; i++) {
        if (new_articles[i].owner != kind) continue;
        c->x[0] = (u64)new_articles[i].original_owner;
        rt_call(c, static_data_original);
        u64 src = c->x[0], sinfo = src ? *P(u64, src + 8) : 0;
        u64 sd = sinfo ? *P(u64, sinfo) : 0, sc = sinfo ? *P(u64, sinfo + 8) : 0;
        for (u64 k = 0; k < sc; k++)
            if (*P(i32, sd + 32 * k) == new_articles[i].weapon) { memcpy(G2W(table + 32 * n, 32), P(void, sd + 32 * k), 32); n++; break; }
    }
    for (u64 k = 0; k < n; k++)
        for (u32 j = 0; j < weapon_count_n; j++)
            if (weapon_counts[j].weapon == *P(i32, table + 32 * k)) *PW(i32, table + 32 * k + 4) = weapon_counts[j].count;
    u64 new_info = table + 32 * (count + extra), new_data = new_info + 16;
    *PW(u64, new_info) = table;
    *PW(u64, new_info + 8) = n;
    memcpy(G2W(new_data, 88), P(void, data), 88);
    *PW(u64, new_data + 8) = new_info;
    static_cache[kind] = new_data;
    LOG("fighter %d: %llu articles, %llu of them added by plugins", kind, (unsigned long long)n, (unsigned long long)(n - count));
    c->x[0] = new_data;
}

/* ---- status scripts ---- */
/* The status agent (L2CFighterBase, or L2CWeaponCommon) has its status functions put in by its
 * virtual set_status_scripts; the agents the factories make get a copy of their class's vtable
 * whose set_status_scripts runs the original and then puts in the plugins' (as smashline does),
 * with sv_set_status_func(status, line, function); new status kinds raise the agent's status
 * count (global table [0xC]). */
static const u64 STATUS_FACTORIES[] = {0x64bbd0, 0x33abee0 + 0x5B0};   /* fighters, weapons */
static u64 status_factory_original[2];
static struct { u64 original, copy; } vtables[256];
static u32 vtable_n;
static SRWLOCK vtable_lock = SRWLOCK_INIT;

/* A lib::L2CValue holding an integer, on the guest stack at `at` */
static void l2c_int(Cpu *c, u64 at, int value) { rt_callsym(c, "_ZN3lib8L2CValueC1Ei", 2, at, (u64)(u32)value); }

static void set_status_scripts(Cpu *c) {
    u64 agent = c->x[0], vtable = *P(u64, agent), original = 0;
    AcquireSRWLockShared(&vtable_lock);
    for (u32 i = 0; i < vtable_n; i++)
        if (vtables[i].copy == vtable) original = *P(u64, vtables[i].original + 8 * SET_STATUS_SCRIPTS);
    ReleaseSRWLockShared(&vtable_lock);
    if (original) rt_call(c, original);
    Agent a = agent_of(*P(u64, agent + 0x38), -1);
    if (!a.hash) return;
    u64 common = a.weapon ? WEAPON_HASH : FIGHTER_HASH;
    AcquireSRWLockShared(&scripts_lock);
    u32 n = status_n;
    int is_claimed = claimed(a.hash, a.slot);
    ReleaseSRWLockShared(&scripts_lock);
    u32 put = 0;
    int most = -1;
    u64 sp = c->sp;
    c->sp = (sp - 0x40) & ~15ull;
    u64 id = c->sp, line = c->sp + 0x10, value = c->sp + 0x20;
    for (int pass = 0; pass < 2; pass++)   /* (every agent's first, then this one's: these win) */
        for (u32 i = 0; i < n; i++) {
            StatusScript s = statuses[i];
            if (s.agent != (pass ? a.hash : common) || s.line < 0 || !for_slot(s.costume, is_claimed, a.slot)) continue;
            l2c_int(c, id, s.status);
            l2c_int(c, line, s.line);
            c->x[8] = value;   /* (the returned L2CValue) */
            rt_callsym(c, "_ZN7lua2cpp12L2CAgentBase18sv_get_status_funcERKN3lib8L2CValueES4_", 3, agent, id, line);
            remember(agent, STATUS_KEY(s.line, s.status), *P(u32, value) ? *P(u64, value + 8) : 0);
            rt_callsym(c, "_ZN3lib8L2CValueD1Ev", 1, value);
            rt_callsym(c, "_ZN7lua2cpp12L2CAgentBase18sv_set_status_funcERKN3lib8L2CValueES4_Pv", 4, agent, id, line, s.function);
            rt_callsym(c, "_ZN3lib8L2CValueD1Ev", 1, line);
            rt_callsym(c, "_ZN3lib8L2CValueD1Ev", 1, id);
            if (s.status > most) most = s.status;
            put++;
        }
    if (most >= 0) {   /* the status count: L2CFighterBase's global_table (after the 0xC8-byte L2CAgentBase), entry 0xC */
        u64 entry = rt_callsym(c, "_ZNK3lib8L2CValueixEi", 2, agent + 0xC8, 0xCull);
        if (entry && (*P(u32, entry) == 2 || *P(u32, entry) == 0) && *P(i64, entry + 8) < most + 1) {
            LOG("%s: status count %lld -> %d (new status kinds)", a.name, (long long)*P(i64, entry + 8), most + 1);
            *PW(u32, entry) = 2;
            *PW(i64, entry + 8) = most + 1;
        }
    }
    c->sp = sp;
    if (put) LOG("%s (c%02d) status agent %#llx: %u status scripts from plugins", a.name, a.slot, (unsigned long long)agent, put);
}

static void status_created(Cpu *c, int which) {
    rt_call(c, status_factory_original[which]);
    u64 agent = c->x[0];
    if (!agent || !status_n) return;
    u64 vtable = *P(u64, agent), copy = 0;
    AcquireSRWLockExclusive(&vtable_lock);
    for (u32 i = 0; i < vtable_n && !copy; i++)
        if (vtables[i].original == vtable || vtables[i].copy == vtable) copy = vtables[i].copy;
    if (!copy && vtable_n < sizeof vtables / sizeof *vtables) {
        u64 table[64];
        memcpy(table, P(void, vtable), sizeof table);   /* (more than the class has: never read past its own) */
        table[SET_STATUS_SCRIPTS] = rt_native(set_status_scripts, "smashline set_status_scripts");
        copy = rt_guest_copy(table, sizeof table);
        vtables[vtable_n].original = vtable;
        vtables[vtable_n++].copy = copy;
    }
    ReleaseSRWLockExclusive(&vtable_lock);
    if (copy) *PW(u64, agent) = copy;
    c->x[0] = agent;
}
static void status_created_fighter(Cpu *c) { status_created(c, 0); }
static void status_created_weapon(Cpu *c) { status_created(c, 1); }

/* ---- line callbacks ---- */
/* Status Main line callbacks (once per frame, after the status's main function: "opff"-style
 * code): after the agent's status line runs (lua2cpp_common+0x3250, (agent, variadic, string,
 * va_list): smashline's call_line_status_hook), each plugin callback for that agent, or for every
 * fighter or weapon. The other lines' callbacks are inline hooks in Smashline: not yet. */
#define LINE_STATUS_OFFSET 0x3250
int bench_on(void);                                      /* (hle_bench.c: the character test bench) */
void bench_fighter_setup(u64 rec);
void bench_fighter_frame(const char *name, int slot);
void bench_note(const char *event);
void bench_picture(u64 chara, u64 kind);
static u64 line_status_original;

static void line_status(Cpu *c) {
    u64 fighter = c->x[0];
    rt_call(c, line_status_original);
    u64 result = c->x[0];
    Agent a = agent_of(*P(u64, fighter + 0x38), -1);
    if (!a.hash) return;
    if (!a.weapon) bench_fighter_frame(a.name, a.slot);
    u64 common = a.weapon ? WEAPON_HASH : FIGHTER_HASH;
    u32 n = line_n;
    int is_claimed = -1;
    for (u32 i = 0; i < n; i++) {
        if (lines[i].line != LINE_MAIN || (lines[i].agent != a.hash && lines[i].agent != common)) continue;
        if (lines[i].agent == a.hash) {
            if (is_claimed < 0) is_claimed = claimed(a.hash, a.slot);
            if (!for_slot(lines[i].costume, is_claimed, a.slot)) continue;
        }
        c->x[0] = fighter;
        rt_call(c, lines[i].function);
        if (!lines[i].ran++) {
            char d[96];
            LOG("line callback %s ran for the first time (%s, c%02d)", rt_describe(lines[i].function, d, sizeof d), a.name, a.slot);
        }
    }
    c->x[0] = result;
}

/* A module the game loaded (host.c): the hooks that go into it. */
void skyline_module_loaded(const char *name, u64 base) {
    if ((!line_n && !bench_on()) || strcmp(name, "lua2cpp_common") || line_status_original) return;
    line_status_original = rt_hook_function(base + LINE_STATUS_OFFSET, rt_native(line_status, "smashline line callbacks"));
    LOG("lua2cpp_common loaded: Main line callbacks %s", line_status_original ? "hooked" : "NOT hooked (no function there)");
}

/* ---- ARCropolis' API (what plugins ask of it) ------------------------------------- */
/* The mods' files are already in the game's data (tools/mods.py), so the file system is
 * "mounted" from the start: the event callbacks run once the plugins' mains have. */
static u64 event_callbacks[64][2];   /* (event, function) */
static u32 event_n;
HLE(arcrop_register_event_callback) {   /* (event, fn(event)) */
    char a[96];
    LOG("arcrop event callback for event %u: %s", (u32)c->x[0] & 0xFF, rt_describe(c->x[1], a, sizeof a));
    if (event_n < 64) { event_callbacks[event_n][0] = (u32)c->x[0] & 0xFF; event_callbacks[event_n++][1] = c->x[1]; }
}
HLE(arcrop_require_api_version) { (void)c; }
HLE(arcrop_api_version) { static u64 version; if (!version) { u32 v[2] = {1, 8}; version = rt_guest_copy(v, sizeof v); } c->x[0] = version; }
HLE(arcrop_is_mod_enabled) { c->x[0] = 1; }    /* (hash of a mod's folder): the turned-on mods are the ones applied */
HLE(arcrop_is_file_loaded) { c->x[0] = 1; }
/* File callbacks: arcrop_register_callback(hash, size, fn(hash, buffer, size, *out size) -> bool). On
 * the console ARCropolis runs one as the game loads that file. Here they run once the plugins' mains
 * have (run_file_callbacks), on the file as the mods are applied: <data dir>/../skyline/arc/<hash>.in,
 * which tools/mods.py writes for each hash listed in skyline/callbacks.txt; what they make goes to
 * <hash>.out, which the next apply puts in the game's data (tools/skyline.py probe applies again when
 * that changed). arcrop_load_file and arcrop_get_decompressed_size read the same .in (a later
 * callback for the same file: what the one before made). */
static struct { u64 hash, size, fn; } file_callbacks[256];
static u32 file_callback_n;
static struct { u64 hash; u8 *data; size_t size; } arc_now[64];   /* (while the callbacks run: each file as it is now) */
static u32 arc_now_n;
HLE(arcrop_register_callback) {
    char a[96];
    LOG("arcrop file callback for %#llx (up to %#llx bytes): %s", (unsigned long long)c->x[0], (unsigned long long)c->x[1],
        rt_describe(c->x[2], a, sizeof a));
    if (file_callback_n < 256) {
        file_callbacks[file_callback_n].hash = c->x[0] & 0xFFFFFFFFFFull;
        file_callbacks[file_callback_n].size = c->x[1];
        file_callbacks[file_callback_n++].fn = c->x[2];
    }
}
static int arc_file(u64 hash, u8 **data, size_t *size) {
    hash &= 0xFFFFFFFFFFull;
    for (u32 i = 0; i < arc_now_n; i++)
        if (arc_now[i].hash == hash) { *data = arc_now[i].data; *size = arc_now[i].size; return 1; }
    char path[1200];
    snprintf(path, sizeof path, "%s/../skyline/arc/%010llx.in", rt_data_dir, (unsigned long long)hash);
    FILE *f = fopen(path, "rb");
    if (!f || arc_now_n == 64) { if (f) fclose(f); return 0; }
    fseek(f, 0, SEEK_END);
    long n = ftell(f);
    fseek(f, 0, SEEK_SET);
    u8 *buf = malloc(n > 0 ? (size_t)n : 1);
    if (n > 0 && fread(buf, 1, (size_t)n, f) != (size_t)n) n = 0;
    fclose(f);
    arc_now[arc_now_n].hash = hash; arc_now[arc_now_n].data = buf; arc_now[arc_now_n++].size = n > 0 ? (size_t)n : 0;
    *data = buf; *size = n > 0 ? (size_t)n : 0;
    return 1;
}
HLE(arcrop_get_decompressed_size) {   /* (hash, *size) -> bool */
    u8 *d; size_t n;
    int ok = arc_file(c->x[0], &d, &n);
    if (ok && c->x[1]) *PW(u64, c->x[1]) = n;
    c->x[0] = (u64)ok;
}
HLE(arcrop_load_file) {   /* (hash, buffer, length, *out size) -> bool */
    u8 *d; size_t n;
    int ok = arc_file(c->x[0], &d, &n) && n <= c->x[2];
    if (ok) memcpy(G2W(c->x[1], n), d, n);
    if (ok && c->x[3]) *PW(u64, c->x[3]) = n;
    c->x[0] = (u64)ok;
}
static void run_file_callbacks(Cpu *c) {
    char path[1200];
    snprintf(path, sizeof path, "%s/../skyline/callbacks.txt", rt_data_dir);
    FILE *list = fopen(path, "w");
    for (u32 i = 0; i < file_callback_n; i++) {
        u64 h = file_callbacks[i].hash;
        if (list) fprintf(list, "%010llx %llx\n", (unsigned long long)h, (unsigned long long)file_callbacks[i].size);
        u8 *d; size_t n;
        if (!arc_file(h, &d, &n)) { LOG("file callback for %#llx: no skyline/arc/%010llx.in yet (the next apply writes it)", (unsigned long long)h, (unsigned long long)h); continue; }
        size_t room = file_callbacks[i].size > n ? file_callbacks[i].size : n;
        u64 buf = rt_callsym(c, "malloc", 1, (u64)room), out = rt_callsym(c, "malloc", 1, (u64)8);
        if (!buf || !out) continue;
        memcpy(G2W(buf, n), d, n);
        *PW(u64, out) = n;
        c->x[0] = h; c->x[1] = buf; c->x[2] = room; c->x[3] = out;
        rt_call(c, file_callbacks[i].fn);
        int ok = (c->x[0] & 1) && *P(u64, out) <= room;
        size_t got = ok ? *P(u64, out) : 0;
        LOG("file callback for %#llx: %s (%zu -> %zu bytes)", (unsigned long long)h, ok ? "changed it" : "left it", n, got);
        snprintf(path, sizeof path, "%s/../skyline/arc/%010llx.out", rt_data_dir, (unsigned long long)h);
        if (!ok) remove(path);
        if (ok) {   /* (the next callback for this file, and the .out, get what this one made) */
            u8 *now = malloc(got ? got : 1);
            memcpy(now, G2H(buf), got);
            for (u32 k = 0; k < arc_now_n; k++) if (arc_now[k].hash == h) { free(arc_now[k].data); arc_now[k].data = now; arc_now[k].size = got; }
            FILE *f = fopen(path, "wb");
            if (f) { fwrite(now, 1, got, f); fclose(f); }
        }
        rt_callsym(c, "free", 1, buf);
        rt_callsym(c, "free", 1, out);
    }
    if (list) fclose(list);
}
HLE(arcrop_register_callback_with_path) {
    LOG("arcrop_register_callback_with_path for %#llx: NOT SUPPORTED yet, left out", (unsigned long long)c->x[0]);
}
HLE(arcrop_register_extension_callback) { LOG("arcrop_register_extension_callback: NOT SUPPORTED yet, left out"); }

/* ---- the CSK Collection's API: new characters on the select screen --------------------- */
/* Plugins add character entries (ui_chara_db, ui_layout_db) as Rust structs (the_csk_collection_api:
 * each field an enum, Overwrite(value) or Optional(Option<value>)). They are written to
 * <data dir>/../skyline/csk.json, and tools/mods.py puts them into the game's databases when it
 * applies the mods (a new entry is a copy of the one it is cloned from, with these fields set). */
enum { F_STR, F_H40, F_I16, F_I32, F_I8, F_U8, F_BOOL, F_F32, F_U8MAP, F_H40MAP };
static const struct { u32 size, payload; const char *prc; } FTYPE[] = {
    {24, 8, "string"}, {24, 8, "hash40"}, {8, 4, "short"}, {12, 4, "int"}, {8, 4, "sbyte"}, {8, 4, "byte"},
    {8, 4, "bool"}, {12, 4, "float"}, {56, 8, "byte"}, {56, 8, "hash40"},
};
typedef struct { const char *name; int type; } Field;
static const Field CHARA_FIELDS[] = {
    {"name_id", F_STR}, {"fighter_kind", F_H40}, {"fighter_kind_corps", F_H40}, {"ui_series_id", F_H40},
    {"fighter_type", F_H40}, {"alt_chara_id", F_H40}, {"exhibit_year", F_I16}, {"exhibit_day_order", F_I32},
    {"ext_skill_page_num", F_I8}, {"is_img_ext_skill_page0", F_BOOL}, {"is_img_ext_skill_page1", F_BOOL},
    {"is_img_ext_skill_page2", F_BOOL}, {"skill_list_order", F_I8}, {"disp_order", F_I8}, {"save_no", F_I8},
    {"chara_count", F_I8}, {"can_select", F_BOOL}, {"is_usable_soundtest", F_BOOL}, {"is_called_pokemon", F_BOOL},
    {"is_mii", F_BOOL}, {"is_boss", F_BOOL}, {"is_hidden_boss", F_BOOL}, {"is_dlc", F_BOOL}, {"is_patch", F_BOOL},
    {"is_plural_message", F_BOOL}, {"is_plural_narration", F_BOOL}, {"is_article", F_BOOL}, {"extra_flags", F_I32},
    {"has_multiple_face", F_BOOL}, {"result_pf0", F_BOOL}, {"result_pf1", F_BOOL}, {"result_pf2", F_BOOL},
    {"color_num", F_U8}, {"extra_index_maps", F_U8MAP}, {"extra_hash_maps", F_H40MAP}, {"shop_item_tag", F_H40}, {0, 0}};
/* ui_layout_db: ui_chara_id, chara_color, then eye flashes and the many offsets/scales (floats) */
static Field LAYOUT_FIELDS[160];
static void layout_fields(void) {
    static char names[160][40];
    int n = 0;
#define ADD(t, ...) do { snprintf(names[n], sizeof names[n], __VA_ARGS__); LAYOUT_FIELDS[n].name = names[n]; LAYOUT_FIELDS[n++].type = t; } while (0)
    ADD(F_H40, "ui_chara_id"); ADD(F_U8, "chara_color");
    for (int e = 0; e < 3; e++) {
        ADD(F_U8, "eye_%d_flash_count", e);
        for (int k = 0; k < 5; k++) { ADD(F_F32, "eye_%d_flash%d_pos_x", e, k); ADD(F_F32, "eye_%d_flash%d_pos_y", e, k); }
    }
    ADD(F_F32, "eye_flash_info_pos_x"); ADD(F_F32, "eye_flash_info_pos_y"); ADD(F_BOOL, "spirits_eye_visible");
    static const char *const sets[] = {"chara_1", "chara_1_1", "chara_1_2", "chara_1_3", "chara_1_4", "chara_1_5", "chara_3_0",
                                       "chara_3_1", "chara_3_2", "chara_3_3", "chara_3_4", "chara_3_5", "chara_3_6", "chara_3_7",
                                       "chara_5", "chara_select_icon_list", "chara_7_0", "chara_7_1", "chara_0", 0};
    for (int k = 0; sets[k]; k++) { ADD(F_F32, "%s_offset_x", sets[k]); ADD(F_F32, "%s_offset_y", sets[k]); ADD(F_F32, "%s_scale", sets[k]); }
    LAYOUT_FIELDS[n].name = 0;
#undef ADD
}

static FILE *csk;   /* (the json being written: <data dir>/../skyline/csk.json.tmp, open from the plugins' loading on) */
static char csk_path[1200], csk_tmp[1220];
static int csk_loaded;   /* (the plugins' mains have run: each entry from now on is published at once) */
/* csk.json: what is written so far, closed as a list - if it changed (then the mods need applying again) */
static SRWLOCK csk_lock = SRWLOCK_INIT;
static void csk_publish(void) {
    if (!csk) return;
    AcquireSRWLockExclusive(&csk_lock);
    fflush(csk);
    FILE *in = fopen(csk_tmp, "rb");
    if (!in) { ReleaseSRWLockExclusive(&csk_lock); return; }
    fseek(in, 0, SEEK_END);
    long n = ftell(in);
    fseek(in, 0, SEEK_SET);
    char *text = malloc((size_t)n + 8);
    size_t got = fread(text, 1, (size_t)n, in);
    fclose(in);
    memcpy(text + got, "\n]\n", 3);
    got += 3;
    FILE *old_f = fopen(csk_path, "rb");
    int same = 0;
    if (old_f) {
        char *old = malloc(got + 1);
        same = fread(old, 1, got + 1, old_f) == got && !memcmp(old, text, got);
        free(old);
        fclose(old_f);
    }
    if (!same) {
        FILE *out = fopen(csk_path, "wb");
        if (out) { fwrite(text, 1, got, out); fclose(out); }
        if (!live_game())   /* (live, the CSK Collection adds them itself) */
            fprintf(stderr, "[skyline] the plugins' character entries changed (%s): the mods need applying again for them to show\n", csk_path);
    }
    free(text);
    ReleaseSRWLockExclusive(&csk_lock);
}
static DWORD WINAPI probe_timer(void *unused) {   /* (SSBU_SKYLINE_PROBE with the real ARCropolis: its chainload is done by then) */
    (void)unused;
    /* SSBU_SKYLINE_PROBE_WAIT_MS: the wait, 60 s by default. SSBU_SKYLINE_PROBE_EARLY=1 (tools/skyline.py, when no
     * turned-on mod brings a plugin of its own): the wait ends 1 s after the plugins' mods-mounted callbacks are done
     * (mods_gate 2: ARCropolis mounted the mods, chainloaded what it found and wrote its caches; the CSK Collection's
     * hook read the characters), ~8 s into the boot instead of 60 s - the 60 s were two thirds of a first install's
     * plugin check. The wait never goes past SSBU_SKYLINE_PROBE_WAIT_MS either way. */
    const char *w = getenv("SSBU_SKYLINE_PROBE_WAIT_MS"), *e = getenv("SSBU_SKYLINE_PROBE_EARLY");
    long wait = 60000;
    if (w && *w) { char *end; long v = strtol(w, &end, 10); if (end != w && v >= 0 && v <= 600000) wait = v; }
    u64 t0 = rt_now_ns(), limit = (u64)wait * 1000000ull;
    if (e && *e == '1') {
        while (__atomic_load_n(&mods_gate, __ATOMIC_ACQUIRE) != 2 && rt_now_ns() - t0 < limit) Sleep(20);
        if (__atomic_load_n(&mods_gate, __ATOMIC_ACQUIRE) == 2) {
            u64 grace = rt_now_ns() - t0 + 1000000000ull;
            if (grace < limit) limit = grace;
        }
    }
    while (rt_now_ns() - t0 < limit) Sleep(20);
    csk_publish();
    fprintf(stderr, "[skyline] probe done (%.1f s after the plugins loaded%s)\n", (rt_now_ns() - t0) / 1e9,
            e && *e == '1' ? "; early: SSBU_SKYLINE_PROBE_EARLY" : "");
    fflush(stderr);
    ExitProcess(0);
}
static u64 csk_current;   /* (the ui_chara_id of the entry being written) */
static int csk_color_num; /* (the color_num of the entry being written; 0 if unset) */
typedef struct { u64 ui_chara, base; int start, count; } Redirect;   /* (base: the fighter's own ui_chara, found when needed; count: color_num, 0 unknown) */
static Redirect redirects[64];
static u32 redirect_n;
static int csk_items;
static void redirect_record(u64 id, int start, int count) {
    id &= 0xFFFFFFFFFFull;
    if (!id || start < 1 || start > 255) return;
    for (u32 r = 0; r < redirect_n; r++) {
        if ((redirects[r].ui_chara & 0xFFFFFFFFFFull) != id) continue;
        if (count > 0) redirects[r].count = count;
        return;
    }
    if (redirect_n < 64) {
        redirects[redirect_n++] = (Redirect){id, 0, start, count};
        LOG("redirect recorded: character %#llx uses costumes from c%02d (count %d)", (unsigned long long)id, start, count);
    }
}

static void json_str(FILE *f, const char *s) {
    fputc('"', f);
    for (; *s; s++) { if (*s == '"' || *s == '\\') fputc('\\', f); if ((u8)*s >= 0x20) fputc(*s, f); }
    fputc('"', f);
}

/* One value of a field type at `at` (an Overwrite's or a Some's), as JSON. */
static void json_value(FILE *f, int type, u64 at) {
    switch (type) {
    case F_STR: { u64 p = *P(u64, at); json_str(f, p ? P(const char, p) : ""); break; }
    case F_H40: fprintf(f, "\"%#llx\"", (unsigned long long)*P(u64, at)); break;
    case F_I16: fprintf(f, "%d", *P(i16, at)); break;
    case F_I32: fprintf(f, "%d", *P(i32, at)); break;
    case F_I8: fprintf(f, "%d", *P(i8, at)); break;
    case F_U8: fprintf(f, "%u", *P(u8, at)); break;
    case F_BOOL: fprintf(f, "%s", *P(u8, at) ? "true" : "false"); break;
    case F_F32: fprintf(f, "%.9g", (double)*P(f32, at)); break;
    }
}

/* Where an Optional's value is (Rust's Option layout: the tag first), or 0 for None. */
static u64 option_value(int type, u64 at) {
    switch (type) {
    case F_STR: case F_H40: return *P(u8, at) == 1 ? at + 8 : 0;
    case F_I16: return *P(u16, at) == 1 ? at + 2 : 0;
    case F_I32: case F_F32: return *P(u32, at) == 1 ? at + 4 : 0;
    case F_I8: case F_U8: return *P(u8, at) == 1 ? at + 1 : 0;
    case F_BOOL: return *P(u8, at) <= 1 ? at : 0;   /* (bool's niche: 2 is None) */
    }
    return 0;
}

/* A std HashMap<u64, V> (hashbrown): its table {ctrl, bucket_mask, growth_left, items} and the hash
 * keys {k0, k1} - in that order as built for skyline-rs (the other order, keys first and
 * bucket_mask before ctrl, is taken too); the entries (key, V) lie below ctrl, a byte of ctrl
 * each (top bit clear: in use). */
static int guest_pointer(u64 v) { return v >= 0x1000000000ull && v < 0x8000000000ull && !(v & 7); }
static void json_map(FILE *f, int type, u64 map, int *first) {
    u64 q[6];
    for (int i = 0; i < 6; i++) q[i] = *P(u64, map + 8 * i);
    u64 ctrl, mask, items;
    if (guest_pointer(q[0])) ctrl = q[0], mask = q[1], items = q[3];
    else ctrl = q[3], mask = q[2], items = q[5];
    if (!guest_pointer(ctrl) || mask & (mask + 1)) return;
    if (!ctrl || mask > 4095 || items > mask + 1) return;
    int vtype = type == F_U8MAP ? F_U8 : F_H40;
    u64 size = 8 + (vtype == F_U8 ? 8 : 24);
    for (u64 i = 0; i <= mask; i++) {
        if (*P(u8, ctrl + i) & 0x80) continue;
        u64 e = ctrl - (i + 1) * size, key = *P(u64, e), v = e + 8;
        u32 tag = *P(u32, v);
        u64 val = tag == 0 ? v + FTYPE[vtype].payload : tag == 1 ? option_value(vtype, v + FTYPE[vtype].payload) : 0;
        if (!val) continue;
        if (type == F_U8MAP && (key & 0xFFFFFFFFFFull) == 0x11895f00fcull && csk_current)   /* (color_start_index: csk redirect) */
            redirect_record(csk_current, *P(u8, val), csk_color_num);
        if (!f) continue;
        fprintf(f, "%s\"%#llx\": [\"%s\", ", *first ? "" : ", ", (unsigned long long)key, FTYPE[vtype].prc);
        json_value(f, vtype, val);
        fputc(']', f);
        *first = 0;
    }
}

/* An entry struct: id (u64), clone-from id (Option<u64>), then the fields, repr(C)-aligned. */
static u64 csk_kinds[64][2];   /* (ui_chara, its fighter_kind hash) */
static u32 csk_kind_n;
/* The plugin module that called (its return address), for csk.json: tools/mods.py keeps the entries
 * of turned-on mods' plugins only. */
static const char *caller_module(Cpu *c, char *buf, size_t n) {
    rt_describe(c->x[30], buf, n);
    char *plus = strchr(buf, '+');
    if (plus) *plus = 0;
    return buf;
}
static void json_entry(Cpu *c, const char *kind, const char *id_key, const Field *fields, u64 at) {
    /* Live additions still need costume redirects after the JSON stream closes.
     * Decode the same typed fields once in both cases. */
    csk_current = fields == CHARA_FIELDS ? *P(u64, at) : 0;
    if (!csk && !csk_current) return;
    csk_color_num = 0;
    if (csk) {
        char who[96];
        fprintf(csk, "%s  {\"kind\": \"%s\", \"plugin\": \"%s\", \"%s\": \"%#llx\", \"clone_from\": ", csk_items++ ? ",\n" : "", kind,
                caller_module(c, who, sizeof who), id_key, (unsigned long long)*P(u64, at));
        if (*P(u8, at + 8) == 1) fprintf(csk, "\"%#llx\"", (unsigned long long)*P(u64, at + 16));
        else fprintf(csk, "null");
        fprintf(csk, ", \"set\": {");
    }
    u64 o = 24;
    int first = 1;
    for (const Field *fl = fields; fl->name; fl++) {
        u32 align = FTYPE[fl->type].payload;
        o = (o + align - 1) & ~(u64)(align - 1);
        u64 v = at + o, p = v + FTYPE[fl->type].payload;
        u32 tag = *P(u32, v);
        if (fl->type == F_U8MAP || fl->type == F_H40MAP) {
            if (tag <= 1 && (csk || fl->type == F_U8MAP)) json_map(csk, fl->type, p, &first);
        } else {
            if (!csk && strcmp(fl->name, "color_num")) { o += FTYPE[fl->type].size; continue; }
            u64 val = tag == 0 ? p : tag == 1 ? option_value(fl->type, p) : 0;
            if (val && csk_current && !strcmp(fl->name, "fighter_kind") && csk_kind_n < 64)
                csk_kinds[csk_kind_n][0] = csk_current, csk_kinds[csk_kind_n++][1] = *P(u64, val) & 0xFFFFFFFFFFull;
            if (val && csk_current && !strcmp(fl->name, "color_num"))
                csk_color_num = *P(u8, val);
            if (csk && val) {
                fprintf(csk, "%s\"%s\": [\"%s\", ", first ? "" : ", ", fl->name, FTYPE[fl->type].prc);
                json_value(csk, fl->type, val);
                fputc(']', csk);
                first = 0;
            }
        }
        o += FTYPE[fl->type].size;
    }
    if (csk) fprintf(csk, "}}");
}

/* The mod plugins call the CSK Collection's own add, not the native one, so the costume a new
 * character stands in for (color_start_index, c120 for a Wolf slot) has to be read here. The
 * match otherwise keeps costume 0 and the fighter it was cloned from comes out unchanged. */
static void csk_record_added(Cpu *c) {
    AcquireSRWLockExclusive(&csk_lock);
    json_entry(c, "ui_chara_db", "ui_chara_id", CHARA_FIELDS, c->x[0]);
    ReleaseSRWLockExclusive(&csk_lock);
    if (csk_loaded) csk_publish();
}

/* The characters as the plugins gave them, for a second read of the game's character table (hle_open_add.c): the CSK
 * collection frees an entry's name as it puts it into the table, so before that read it is given them all again - an
 * entry it has is replaced - with names of their own. */
enum { CHARA_ENTRY = 0x210 };
typedef struct { u64 at; u32 size; u8 *data; } KeptMap;
typedef struct { u64 id; u8 entry[CHARA_ENTRY]; char *name; u32 name_at; KeptMap map[4]; int maps; } KeptChara;
static KeptChara *kept_charas;
static u32 kept_chara_n;
u32 csk_characters(void) { return kept_chara_n; }
static void csk_keep(u64 at) {
    AcquireSRWLockExclusive(&csk_lock);
    u32 k = 0;
    while (k < kept_chara_n && kept_charas[k].id != *P(u64, at)) k++;
    if (k == kept_chara_n) kept_charas = realloc(kept_charas, ++kept_chara_n * sizeof *kept_charas);
    KeptChara *e = &kept_charas[k];   /* (one given again is a new one: the old copy's few bytes stay) */
    memset(e, 0, sizeof *e);
    e->id = *P(u64, at);
    memcpy(e->entry, P(u8, at), CHARA_ENTRY);
    u64 o = 24;
    for (const Field *fl = CHARA_FIELDS; fl->name; o += FTYPE[fl++->type].size) {
        u32 align = FTYPE[fl->type].payload;
        o = (o + align - 1) & ~(u64)(align - 1);
        u64 p = at + o + align;
        u32 tag = *P(u32, at + o);
        if (fl->type == F_STR) {
            u64 val = tag == 0 ? p : tag == 1 ? option_value(F_STR, p) : 0;
            if (val && *P(u64, val)) { e->name = _strdup(P(const char, *P(u64, val))); e->name_at = (u32)(val - at); }
        } else if (fl->type == F_U8MAP || fl->type == F_H40MAP) {   /* {ctrl, bucket mask, ...}: the entries lie below ctrl */
            u64 ctrl = *P(u64, p), mask = *P(u64, p + 8), each = fl->type == F_U8MAP ? 16 : 32;
            if (tag > 1 || !guest_pointer(ctrl) || !mask || mask & (mask + 1) || mask > 4095 || e->maps == 4) continue;
            KeptMap *m = &e->map[e->maps++];
            m->at = p - at;
            m->size = (u32)((mask + 1) * each + mask + 1 + 16);
            memcpy(m->data = malloc(m->size), P(u8, ctrl - (mask + 1) * each), m->size);
        }
    }
    ReleaseSRWLockExclusive(&csk_lock);
}
void csk_give_again(Cpu *c) {
    Cpu was = *c;
    for (u32 k = 0; k < kept_chara_n; k++) {
        KeptChara *e = &kept_charas[k];
        u64 at = rt_callsym(c, "malloc", 1, (u64)CHARA_ENTRY), maps[4];
        *c = was;
        memcpy(G2W(at, CHARA_ENTRY), e->entry, CHARA_ENTRY);
        if (e->name) {
            u64 n = strlen(e->name) + 1, name = rt_callsym(c, "malloc", 1, n);
            *c = was;
            memcpy(G2W(name, n), e->name, n);
            *PW(u64, at + e->name_at) = name;
        }
        for (int i = 0; i < e->maps; i++) {
            KeptMap *m = &e->map[i];
            u64 mask = *P(u64, at + m->at + 8);
            maps[i] = rt_callsym(c, "malloc", 1, (u64)m->size);
            *c = was;
            memcpy(G2W(maps[i], m->size), m->data, m->size);
            *PW(u64, at + m->at) = maps[i] + m->size - (mask + 1 + 16);
        }
        c->x[0] = at;
        rt_call(c, csk_add_inner ? csk_add_inner : csk_add_original);
        *c = was;
        for (int i = 0; i < e->maps; i++) { rt_callsym(c, "free", 1, maps[i]); *c = was; }   /* (it copied them) */
        rt_callsym(c, "free", 1, at);
        *c = was;
    }
    LOG("%u characters given to the CSK Collection again", kept_chara_n);
}

HLE(add_chara_db_entry_info) {
    LOG("CSK: character entry %#llx", (unsigned long long)*P(u64, c->x[0]));
    AcquireSRWLockExclusive(&csk_lock);
    json_entry(c, "ui_chara_db", "ui_chara_id", CHARA_FIELDS, c->x[0]);
    ReleaseSRWLockExclusive(&csk_lock);
    if (csk_loaded) csk_publish();
}
HLE(add_chara_layout_db_entry_info) {
    LOG("CSK: character layout entry %#llx", (unsigned long long)*P(u64, c->x[0]));
    if (!LAYOUT_FIELDS[0].name) layout_fields();
    AcquireSRWLockExclusive(&csk_lock);
    json_entry(c, "ui_layout_db", "ui_layout_id", LAYOUT_FIELDS, c->x[0]);
    ReleaseSRWLockExclusive(&csk_lock);
    if (csk_loaded) csk_publish();
}
HLE(add_narration_characall_entry) {   /* (C string) -> bool */
    AcquireSRWLockExclusive(&csk_lock);
    char who[96];
    if (csk) {
        fprintf(csk, "%s  {\"kind\": \"narration\", \"plugin\": \"%s\", \"label\": ", csk_items++ ? ",\n" : "", caller_module(c, who, sizeof who));
        json_str(csk, guest_str(c->x[0]));
        fprintf(csk, "}");
    }
    ReleaseSRWLockExclusive(&csk_lock);
    if (csk_loaded) csk_publish();
    c->x[0] = 1;
}
HLE(set_fighter_jingle) { LOG("CSK: fighter jingle for %#llx: %s (left out)", (unsigned long long)c->x[0], guest_str(c->x[1])); }
HLE(allow_ui_chara_hash_online) { (void)c; }
HLE(disable_ui_chara_hash_online) { (void)c; }
HLE(play_bgm) { (void)c; }
HLE(is_online) { c->x[0] = 0; }
HLE(csk_collection_version) { static u64 v; if (!v) { u32 ver[3] = {5, 0, 6}; v = rt_guest_copy(ver, sizeof ver); } c->x[0] = v; }
/* (the rest of the CSK Collection's tables: not yet - each left out, said once) */
static void csk_unsupported(const char *name) { LOG("CSK: %s is NOT SUPPORTED yet, left out", name); }
HLE(add_series_db_entry_info) { (void)c; csk_unsupported("add_series_db_entry_info"); }
HLE(add_bgm_db_entry_info) { (void)c; csk_unsupported("add_bgm_db_entry_info"); }
HLE(add_stream_set_entry_info) { (void)c; csk_unsupported("add_stream_set_entry_info"); }
HLE(add_assigned_info_entry_info) { (void)c; csk_unsupported("add_assigned_info_entry_info"); }
HLE(add_stream_property_entry_info) { (void)c; csk_unsupported("add_stream_property_entry_info"); }
HLE(add_new_sli_entry) { (void)c; csk_unsupported("add_new_sli_entry"); }
HLE(add_new_bgm_property_entry) { (void)c; csk_unsupported("add_new_bgm_property_entry"); }
HLE(add_tracks_to_playlist) { (void)c; csk_unsupported("add_tracks_to_playlist"); }
HLE(add_stage_db_entry) { (void)c; csk_unsupported("add_stage_db_entry"); }
HLE(add_ui_stage_db_resources_entry) { (void)c; csk_unsupported("add_ui_stage_db_resources_entry"); }
HLE(add_gametitle_db_entry_info) { (void)c; csk_unsupported("add_gametitle_db_entry_info"); }
HLE(add_tips_db_entry_info) { (void)c; csk_unsupported("add_tips_db_entry_info"); }
HLE(add_amiibo_db_entry_info) { (void)c; csk_unsupported("add_amiibo_db_entry_info"); }
HLE(add_mii_body_db_entry_info) { (void)c; csk_unsupported("add_mii_body_db_entry_info"); }
HLE(add_mii_hat_db_entry_info) { (void)c; csk_unsupported("add_mii_hat_db_entry_info"); }
HLE(load_ui_file) { (void)c; csk_unsupported("load_ui_file"); }
HLE(change_entry_chara_ui) { (void)c; csk_unsupported("change_entry_chara_ui"); }
HLE(get_color_from_entry_id) { c->x[0] = 0; }
HLE(get_ui_chara_from_entry_id) { c->x[0] = 0; }
HLE(get_victor_color) { c->x[0] = 0; }

/* ---- the CSK Collection's select-screen redirect: a new character's colors are its fighter's
 * costumes from color_start_index on (c120...). The game makes each player's fighter from a
 * record (main+0x66dcf0: kind at +8, costume at +0x19, entry at +0xa7); before that, its
 * pre-battle set-up (main+0x141b360) has each player's choice. */
static u64 entry_chara[8];   /* the ui_chara each entry chose (0: not known) */
#define PRE_BATTLE 0x141b360
#define FIGHTER_SETUP 0x66dcf0
#define COLOR_START_KEY 0x11895f00fcull   /* hash40("color_start_index") */
static u64 pre_battle_original, fighter_setup_original;

static void scan_for(const char *what, u64 at, u64 size) {
    for (u64 o = 0; o + 8 <= size; o += 8) {
        u64 v = *P(u64, at + o) & 0xFFFFFFFFFFull;
        for (u32 r = 0; r < redirect_n; r++)
            if (v == redirects[r].ui_chara) LOG("redirect probe: %s+%#llx holds %#llx", what, (unsigned long long)o, (unsigned long long)v);
    }
}

static void pre_battle(Cpu *c) {
    u64 setup = *P(u64, c->x[0] + 0x28);
    bench_note("pre-battle set-up");
    rt_call(c, pre_battle_original);
    if (!redirect_n || !setup) return;
    u64 list = *P(u64, setup + 0x1010);
    int n = list ? *P(i32, list) : 0;
    if (getenv("SSBU_REDIRECT_PROBE")) {
        scan_for("setup", setup, 0x1100);
        if (list) scan_for("list", list, 8 * 0x1d8 + 0x100);
    }
    LOG("pre-battle: %d players", n);
}

/* The redirect a record names, if any: the new character in its own ui_chara field (+0). Not a hash
 * found further in: a record also holds other players' characters, and their costume start then gave
 * Mario a costume he lacks (c120), the match stopped loading its effects. Seen in play.log (the 0x400
 * scan's "at +" offsets): every redirect of 8 CSK characters in 4 play.log files matched at +0, and a .prcxml
 * Mario echo's record (Popple's) held Ninten's hash at +0x260. That +0 is always the player's own
 * character is inferred from those logs. */
static Redirect *redirect_in(u64 rec) {
    u64 v = *P(u64, rec) & 0xFFFFFFFFFFull;
    for (u32 r = 0; r < redirect_n; r++)
        if (v == redirects[r].ui_chara) return &redirects[r];
    return NULL;
}

/* The game's portrait paths (main+0x3238a70: (tagged ui_chara hash, color, image kind)): a
 * redirected character's costume (c120...) is its own color again (0...), with its own
 * portraits - wherever the game asks by the costume, as the battle's HUD does. */
#define UI_PATH 0x3238a70
static u64 ui_path_original;

static void ui_path(Cpu *c) {
    u64 h = c->x[0] & 0xFFFFFFFFFFull;
    int color = (int)c->x[1];
    void shaders_picture(unsigned long long chara, unsigned colour, unsigned kind);   /* hle_fight_test.c */
    shaders_picture(h, (unsigned)color, (unsigned)c->x[2]);
    if (c->x[2] == 1 && color >= 0) {   /* (hle_mod_share.c: whose mod it is; a plugin's own character by its fighter and costume slot) */
        void mod_share_picture(unsigned long long chara, unsigned long long kind, unsigned slot);
        u64 kind = 0;
        int slot = color;
        for (u32 r = 0; r < redirect_n; r++)
            if ((redirects[r].ui_chara & 0xFFFFFFFFFFull) == h && color < redirects[r].start) slot = color + redirects[r].start;
        for (u32 r = 0; r < csk_kind_n; r++) if ((csk_kinds[r][0] & 0xFFFFFFFFFFull) == h) kind = csk_kinds[r][1];
        mod_share_picture(h, kind, (unsigned)slot);
    }
    bench_note("portrait path asked");
    bench_picture(h, c->x[2]);
    u64 mod_card_path(u64 ui);   /* (hle_mod_card.c: another player's fighter that is not here) */
    u64 card = c->x[2] == 1 ? mod_card_path(h) : 0;
    for (u32 i = 0; i < redirect_n; i++) {
        Redirect *r = &redirects[i];
        int span = r->count > 0 ? r->count : 64;
        if (color < r->start || color >= r->start + span) continue;
        if (h == r->ui_chara || (r->base && h == r->base)) {
            c->x[0] = (c->x[0] & ~0xFFFFFFFFFFull) | r->ui_chara;
            c->x[1] = (u64)(color - r->start);
            break;
        }
    }
    rt_call(c, ui_path_original);
    if (card) c->x[0] = (c->x[0] & ~0xFFFFFFFFFFull) | card;
}

/* The CSK Collection's picture loads with an old loader. Its hook on main+0x323c4e0 (a UI layout's
 * picture load: (loader, &path hash, x2, w3); the_csk_collection+0xf2f0c) keeps x0, x2 and w3 of each
 * call, and some of its other hooks call main+0x323c4e0 again with those kept arguments: the portrait
 * paths' (main+0x3238a70, +0x10f0b8; the call returns to +0x10f1a4) when the picture kind is 2 and a flag
 * of its own is 0. The flag is 1 only on the character select screen: from its hook on main+0x1846880 (the
 * screen's set-up) to its inline hook at main+0x18472dc (+0x10f5c0, the screen's destructor). Leaving the
 * select screen for a match, each fighter's kind 2 picture (the match HUD's) is asked, on the game's
 * thread and on another one, and the plugin calls again each time (54 calls for a 1-v-1). The loader kept
 * is the last call's, from whatever screen made it: if that screen is gone by then (its loader freed or
 * reused), the load reads garbage (crash reports: a guest worker thread, callers main+0x1861e60 /
 * 0x1863d90, a read at 0xa0 or at a non-canonical address). The game loads the picture itself, with its
 * own loader (main+0x13d8e2c, right after the path). So a call from the CSK Collection's code that
 * repeats the last call's arguments is left out;
 * its other calls (a loader its caller handed it: +0xed028) go on. Installed in front of the plugin's
 * hook (after the plugins' mains). SSBU_CSK_GUARD=0 lets every call through; SSBU_CSK_GUARD_LOG=1 logs
 * each call, the plugin's with the last loader the game passed. */
#define IMAGE_LOAD 0x323c4e0
u64 rt_module_named(const char *name, u64 *image_size, u64 *text_size);   /* (host.c) */
static u64 image_load_original;
#define CSK_COPIES 4
static u64 csk_lo[CSK_COPIES], csk_hi[CSK_COPIES];   /* (each loaded copy's image: the_csk_collection, the_csk_collection_, ...) */
static int csk_copies;
static int from_csk(u64 from) {
    for (int i = 0; i < csk_copies; i++)
        if (from >= csk_lo[i] && from < csk_hi[i]) return 1;
    return 0;
}
static int csk_guard = 1, csk_guard_log;
static SRWLOCK image_load_lock = SRWLOCK_INIT;
static struct { u64 x0, x2; u32 w3; } image_load_last;   /* the last call passed on: what the plugin's hook kept */
static u64 image_load_game;                           /* the last loader a call from the game passed */
static int image_load_watch;                          /* (log: the game's first call after one from the plugin) */
static u32 csk_replays;

static void image_load(Cpu *c) {
    u64 from = c->x[30], x0 = c->x[0], x2 = c->x[2];
    u32 w3 = (u32)c->x[3];
    char who[96];
    if (!from_csk(from)) {   /* (the game's call) */
        AcquireSRWLockExclusive(&image_load_lock);
        int watch = image_load_watch;
        image_load_watch = 0;
        image_load_game = x0;
        image_load_last.x0 = x0, image_load_last.x2 = x2, image_load_last.w3 = w3;
        ReleaseSRWLockExclusive(&image_load_lock);
        if (csk_guard_log)
            fprintf(stderr, "[skyline] csk guard: the game's picture load%s: loader %#llx (x2 %#llx, w3 %u; from %s, thread %lu)\n",
                    watch ? " after the plugin's" : "", (unsigned long long)x0, (unsigned long long)x2, w3,
                    rt_describe(from, who, sizeof who), GetCurrentThreadId());
        rt_call(c, image_load_original);
        return;
    }
    AcquireSRWLockExclusive(&image_load_lock);
    int replay = x0 == image_load_last.x0 && x2 == image_load_last.x2 && w3 == image_load_last.w3;
    u64 game = image_load_game;
    int skip = replay && csk_guard;
    image_load_watch = csk_guard_log;
    if (!skip) image_load_last.x0 = x0, image_load_last.x2 = x2, image_load_last.w3 = w3;
    u32 n = replay ? ++csk_replays : csk_replays;
    ReleaseSRWLockExclusive(&image_load_lock);
    if (csk_guard_log || (skip && n == 1))
        fprintf(stderr, "[skyline] csk guard: a picture load from %s with loader %#llx (x2 %#llx, w3 %u; the game's last "
                "loader %#llx), thread %lu: %s%s (%u so far)\n", rt_describe(from, who, sizeof who), (unsigned long long)x0,
                (unsigned long long)x2, w3, (unsigned long long)game, GetCurrentThreadId(),
                replay ? "the last call's arguments again" : "a loader of its own",
                skip ? ", left out" : ", passed on", n);
    if (!skip) rt_call(c, image_load_original);
    /* (left out: the registers as they came, as the function returns for a picture already loaded; the
     * plugin reads nothing back) */
}

/* The characters mods add with a ui_chara_db.prcxml alone, on another fighter's costumes (Popple:
 * Mario's from c24): no plugin calls the CSK Collection for them, so tools/mods.py prcxml_redirects
 * lists them (ui_chara hash40, first costume). A character already redirected keeps its first costume. */
static void load_prcxml_redirects(const char *path) {
    FILE *f = fopen(path, "r");
    if (!f) return;
    char line[128];
    while (fgets(line, sizeof line, f) && redirect_n < 64) {
        unsigned long long id;
        int start, known = 0;
        if (sscanf(line, "%llx %d", &id, &start) != 2 || start < 1 || start > 255) continue;
        id &= 0xFFFFFFFFFFull;
        for (u32 r = 0; r < redirect_n; r++) known |= redirects[r].ui_chara == id;
        if (known) continue;
        redirects[redirect_n++] = (Redirect){id, 0, start, 0};
        LOG("redirect recorded: character %#llx uses costumes from c%02d (.prcxml)", id, start);
    }
    fclose(f);
}

static void fighter_setup(Cpu *c) {
    u64 rec = c->x[0];
    int entry = *P(u8, rec + 0xa7);
    if (bench_on()) {   /* (the bench's fighter and costume; a new character's portraits by its costume) */
        const char *was = guest_name(FIGHTER_NAMES, *P(i8, rec + 8), FIGHTER_COUNT);
        char from[64];
        snprintf(from, sizeof from, "ui_chara_%s", was ? was : "");
        bench_fighter_setup(rec);
        const char *n = guest_name(FIGHTER_NAMES, *P(i8, rec + 8), FIGHTER_COUNT);
        if (was && n) {   /* (the select screen's pick, where the record names it: the bench's fighter, for the HUD) */
            char to[64];
            snprintf(to, sizeof to, "ui_chara_%s", n);
            u64 hf = hash40(from, strlen(from)), ht = hash40(to, strlen(to));
            for (u64 o = 0; o + 8 <= 0x200; o += 8)
                if ((*P(u64, rec + o) & 0xFFFFFFFFFFull) == hf) *PW(u64, rec + o) = (*P(u64, rec + o) & ~0xFFFFFFFFFFull) | ht;
        }
        int k = *P(u8, rec + 0x19);
        char fk[64], ui[64];
        if (n) snprintf(fk, sizeof fk, "fighter_kind_%s", n), snprintf(ui, sizeof ui, "ui_chara_%s", n);
        for (u32 i = 0; n && i < redirect_n; i++)
            for (u32 j = 0; j < csk_kind_n; j++)
                if (csk_kinds[j][0] == redirects[i].ui_chara && csk_kinds[j][1] == hash40(fk, strlen(fk)) &&
                    k >= redirects[i].start && k < redirects[i].start + 64)
                    redirects[i].base = hash40(ui, strlen(ui));
        rt_call(c, fighter_setup_original);
        return;
    }
    Redirect *r = redirect_n ? redirect_in(rec) : NULL;
    if (!r && entry < 8 && entry_chara[entry])
        for (u32 i = 0; i < redirect_n && !r; i++)
            if (redirects[i].ui_chara == entry_chara[entry]) r = &redirects[i];
    if (r && !r->base) {   /* (the fighter's own ui_chara: ui_chara_<its name>) */
        const char *n = guest_name(FIGHTER_NAMES, *P(i8, rec + 8), FIGHTER_COUNT);
        char ui[64];
        if (n) { snprintf(ui, sizeof ui, "ui_chara_%s", n); r->base = hash40(ui, strlen(ui)); }
    }
    if (r && *P(u8, rec + 0x19) < r->start) {
        u8 raw = *P(u8, rec + 0x19);
        /* Waiting-room practice CPUs clone P1's ui_chara with vanilla costumes c00..c07.
         * Wrap by color_num so fighters with fewer than 8 alts never request missing slots. */
        u8 slot = r->count > 0 ? (u8)(raw % r->count) : raw;
        LOG("redirect: entry %d (%#llx): costume c%02u -> c%02u%s", entry, (unsigned long long)r->ui_chara,
            raw, slot + r->start, r->count > 0 && raw >= r->count ? " (wrapped)" : "");
        *PW(u8, rec + 0x19) = (u8)(slot + r->start);
    } else if (getenv("SSBU_REDIRECT_PROBE")) {
        LOG("fighter set-up: entry %d kind %d costume %u: no redirect", entry, *P(i8, rec + 8), *P(u8, rec + 0x19));
    }
    rt_call(c, fighter_setup_original);
}

/* ---- loading ----------------------------------------------------------------------- */
/* (rt_plugin_patches_on: what plugin patches lifted before their per-word guard (tools/lift.py "words") ask; C
 * generated since checks the guest's code words instead. Kept, with its recomp.h declaration, so a game built
 * before still links and the header - which every object's cache key includes - does not change.) */
static volatile int plugin_patches_on;
int rt_plugin_patches_on(void) { return __atomic_load_n(&plugin_patches_on, __ATOMIC_ACQUIRE); }

void skyline_load_plugins(Cpu *c) {
    static int done;
    if (done++) return;
    char path[1200], line[256];
    const char *other = getenv("SSBU_LIVE_PLUGINS");   /* (a test's own list: host.c load_live_plugins. The names started are its first words) */
    if (other && *other) snprintf(path, sizeof path, "%s", other);
    else snprintf(path, sizeof path, "%s/../skyline/plugins.txt", rt_data_dir);
    FILE *f = fopen(path, "r");
    if (!f && bench_on()) {   /* (no plugins: the bench's own hooks) */
        fighter_setup_original = rt_hook_function(MAIN_BASE + FIGHTER_SETUP, rt_native(fighter_setup, "bench fighter set-up"));
        pre_battle_original = rt_hook_function(MAIN_BASE + PRE_BATTLE, rt_native(pre_battle, "csk pre-battle"));
        ui_path_original = rt_hook_function(MAIN_BASE + UI_PATH, rt_native(ui_path, "csk portrait paths"));
        return;
    }
    if (!f) {   /* (no plugins: only for the select screens' choices, shaders_picture) */
        ui_path_original = rt_hook_function(MAIN_BASE + UI_PATH, rt_native(ui_path, "csk portrait paths"));
        return;
    }
    const char *q = getenv("SSBU_SKYLINE_LOG");
    quiet = q && *q == '0';
    u64 saved[31];
    memcpy(saved, c->x, sizeof saved);
    /* (plugins find Smashline with nn::ro::LookupSymbol: the native one, from now on) */
    rt_wrap_symbol("_ZN2nn2ro12LookupSymbolEPmPKc", lookup_symbol);
    rt_wrap_symbol("pthread_cond_init", plugin_cond_init);
    fs_mount_sd();
    {   /* (a damaged setting would stop ARCropolis, and so the game, at every start: arc_settings.h) */
        char config[1200];
        snprintf(config, sizeof config, "%s/../skyline/sd/ultimate/arcropolis/config", rt_data_dir);
        arc_settings_check(config);
        void fs_arcropolis_mods(void);   /* (hle_fs.c) */
        fs_arcropolis_mods();
    }
    void rtld_init(void);   /* (hle_rtld.c: nn::ro's module lists, LoadModuleInternal) */
    rtld_init();
    plugin_shims();
    /* Toml param overrides (config_param.toml) before plugins, so a moveset that links
     * lib_paramconfig can wrap these hooks and still fall through to the toml table. */
    paramconfig_install(c);
    /* The real Smashline among the plugins (a standard plugin, tools/skyline.py): it hooks what the
     * native one would, so the native one stays out */
    int real_smashline = 0;
    while (fgets(line, sizeof line, f)) {   /* ("smashline_": the same one, placed a second time - tools/skyline.py shipped_name) */
        line[strcspn(line, other && *other ? " \r\n#" : "\r\n#")] = 0;
        if (!strncmp(line, "smashline", 9) && !line[9 + strspn(line + 9, "_")]) real_smashline = 1;
    }
    rewind(f);
    if (real_smashline) LOG("the real Smashline is listed: the native one is left out");
    for (u32 k = 0; k < NFACTORIES && !real_smashline; k++) {
        factory_original[k] = rt_hook_function(MAIN_BASE + FACTORIES[k].offset, rt_native(factory_hooks[k], "smashline create_agent"));
        if (!factory_original[k]) LOG("create_agent at main+%#llx is not a function: Smashline's acmd scripts will not reach it",
                                      (unsigned long long)FACTORIES[k].offset);
    }
    FIGHTER_HASH = hash40("fighter", 7);
    WEAPON_HASH = hash40("weapon", 6);
    GuestFn *status_hooks[2] = {status_created_fighter, status_created_weapon};
    for (int k = 0; k < 2 && !real_smashline; k++) {
        status_factory_original[k] = rt_hook_function(MAIN_BASE + STATUS_FACTORIES[k], rt_native(status_hooks[k], "smashline create_agent_status"));
        if (!status_factory_original[k]) LOG("create_agent_status at main+%#llx is not a function: status scripts will not reach it",
                                             (unsigned long long)STATUS_FACTORIES[k]);
    }
    snprintf(csk_path, sizeof csk_path, "%s/../skyline/csk.json", rt_data_dir);
    snprintf(csk_tmp, sizeof csk_tmp, "%s.tmp", csk_path);
    csk = fopen(csk_tmp, "w");
    if (csk) fprintf(csk, "[\n");
    if (!real_smashline) {
    static_data_original = rt_hook_function(MAIN_BASE + STATIC_FIGHTER_DATA, rt_native(static_data, "smashline fighter articles"));
    fighter_init_original = rt_hook_function(MAIN_BASE + FIGHTER_INIT, rt_native(fighter_init, "smashline fighter set-up"));
    note_hook_target(MAIN_BASE + FIGHTER_INIT);
    for (u32 k = 0; k < sizeof WEAPON_SWAPS / sizeof *WEAPON_SWAPS; k++)
        add_inline_hook(MAIN_BASE + WEAPON_SWAPS[k].offset, 0, swap_weapon,
                        (u64)WEAPON_SWAPS[k].kind << 16 | (u64)WEAPON_SWAPS[k].src << 8 | (u64)WEAPON_SWAPS[k].dst);
    note_hook_target(MAIN_BASE + STATIC_FIGHTER_DATA);
    }
    pre_battle_original = rt_hook_function(MAIN_BASE + PRE_BATTLE, rt_native(pre_battle, "csk pre-battle"));
    fighter_setup_original = rt_hook_function(MAIN_BASE + FIGHTER_SETUP, rt_native(fighter_setup, "csk fighter set-up"));
    note_hook_target(MAIN_BASE + FIGHTER_SETUP);   /* (called directly too: hookable from the next build on) */
    char prcxml_list[1100];
    snprintf(prcxml_list, sizeof prcxml_list, "%s/../skyline/prcxml_redirects.txt", rt_data_dir);
    load_prcxml_redirects(prcxml_list);
    ui_path_original = rt_hook_function(MAIN_BASE + UI_PATH, rt_native(ui_path, "csk portrait paths"));
    note_hook_target(MAIN_BASE + UI_PATH);
    /* every plugin loaded (its exports there for the others), then each main run, as Skyline does:
     * a plugin whose main has another load the mods' plugins (ARCropolis' chainload) finds Smashline's
     * exports whatever the order */
    static char names[64][128];
    static u64 bases[64];
    int count = 0, missing = 0;
    while (fgets(line, sizeof line, f) && count < 64) {
        line[strcspn(line, other && *other ? " \r\n#" : "\r\n#")] = 0;
        if (!*line) continue;
        /* (HDR's console launcher and updater (hdr_launcher_react), there when HDR's package was put into mods by hand; known by the
         * name inside the plugin, not its file's or folder's: any hdr_launcher..., another version or a second copy too. It asks for a web page that only a console shows, and from the second
         * start on ended the game while it cleared that page's folder on the SD card. tools/hdr.py's own install leaves it out too) */
        if (!strncmp(line, "hdr_launcher", 12)) {
            fprintf(stderr, "[skyline] plugin %s: HDR's updater for the console, not started (HDR itself is not affected; OpenSmash can install and update HDR)\n", line);
            continue;
        }
        u64 base = rt_load_nro_named(c, line);
        if (!base) { fprintf(stderr, "[skyline] plugin %s is not recompiled into this build: left out\n", line); missing++; continue; }
        snprintf(names[count], sizeof names[count], "%s", line);
        bases[count++] = base;
    }
    fclose(f);
    if (missing && getenv("SSBU_SKYLINE_PROBE")) {
        fprintf(stderr, "[skyline] probe failed: %d plugins could not load\n", missing);
        fflush(stderr);
        ExitProcess(1);
    }
    if (count > 0) __atomic_store_n(&plugin_patches_on, 1, __ATOMIC_RELEASE);
    for (int i = 0; i < count; i++) {
        int menu_walk_on(void);   /* (hle_menu_walk.c) */
        if (!strncmp(names[i], "boot_to", 7) && menu_walk_on()) {   /* (loaded all the same: the modules after it keep their places) */
            fprintf(stderr, "[skyline] plugin %s: not in this start, which goes back to a room\n", names[i]);
            continue;
        }
        u64 entry = rt_module_export(bases[i], "main");
        fprintf(stderr, "[skyline] plugin %s at %#llx: running main\n", names[i], (unsigned long long)bases[i]);
        if (entry) rt_call(c, entry);
        fprintf(stderr, "[skyline] plugin %s: main returned\n", names[i]);
    }
    char csk_names[CSK_COPIES][sizeof CSK_NAME + 8];
    for (int k = 0; k <= 8 && csk_copies < CSK_COPIES; k++) {   /* (the_csk_collection, then a _ more for each copy: csk_place) */
        char name[sizeof CSK_NAME + 8];
        snprintf(name, sizeof name, "%s%.*s", CSK_NAME, k, "________");
        u64 size = 0, base = rt_module_named(name, &size, NULL);
        if (!base) continue;
        snprintf(csk_names[csk_copies], sizeof csk_names[0], "%s", name);
        csk_lo[csk_copies] = base;
        csk_hi[csk_copies++] = base + size;
    }
    if (csk_copies) {   /* (in front of its hook: image_load) */
        const char *g = getenv("SSBU_CSK_GUARD"), *gl = getenv("SSBU_CSK_GUARD_LOG");
        csk_guard = !(g && *g == '0');
        csk_guard_log = gl && *gl && *gl != '0';
        image_load_original = rt_hook_function(MAIN_BASE + IMAGE_LOAD, rt_native(image_load, "csk guard: picture load"));
        fprintf(stderr, "[skyline] csk guard: %s%s (%s%s%s)\n", !image_load_original ? "main+0x323c4e0 is not a function here, NOT installed"
                : csk_guard ? "on" : "off (SSBU_CSK_GUARD=0), calls only watched", csk_guard_log ? ", every call logged" : "",
                csk_names[0], csk_copies > 1 ? " and " : "", csk_copies > 1 ? csk_names[1] : "");
    }
    for (int ev = 0; ev < 2; ev++)   /* ArcFilesystemMounted, ModFilesystemMounted */
        for (u32 i = 0; i < event_n; i++)
            if (event_callbacks[i][0] == (u64)ev) {
                char a[96];
                LOG("running arcrop event %d callback %s", ev, rt_describe(event_callbacks[i][1], a, sizeof a));
                c->x[0] = (u64)ev;
                rt_call(c, event_callbacks[i][1]);
            }
    if (file_callback_n) run_file_callbacks(c);
    csk_publish();   /* (a change means the mods need applying again: tools/skyline.py probe does) */
    csk_loaded = 1;
    if (getenv("SSBU_SKYLINE_PROBE")) {
        if (rt_symbol("arcrop_register_callback") && rt_module_export(rt_symbol("arcrop_register_callback") & ~0xFFFFFFull, "main"))
            CloseHandle(CreateThread(NULL, 0, probe_timer, NULL, 0, NULL));   /* (the real ARCropolis: the mods' plugins run later, as it mounts the mods) */
        else { fprintf(stderr, "[skyline] probe done\n"); fflush(stderr); ExitProcess(0); }
    }
    fprintf(stderr, "[skyline] plugins installed %u acmd scripts, %u status scripts, %u line callbacks\n", acmd_n, status_n, line_n);
    csk_add_under(0);
    u64 csk_add = rt_symbol("add_chara_db_entry_info");
    if (csk_add && !csk_add_original) csk_add_original = rt_hook_function(csk_add, rt_native(csk_add_traced, "csk add_chara_db_entry_info"));
    memcpy(c->x, saved, sizeof saved);
}
