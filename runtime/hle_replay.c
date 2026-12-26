/* A recorded match played back in the game itself (SSBU_REPLAY=<file>): the game's own fighters, stage, light, effects and
 * sounds, for the launcher's replay viewer. Off unless the variable is set.
 *
 * The file says where every fighter was in every frame, not what the players pressed (SSBU Arena's recordings have no
 * inputs), so the match is not run again from its start: the game runs a match with the same fighters on the same stage
 * (SSBU_DEBUG_MATCH) and nobody at the controllers, and at the start of every fighter's frame (the frame line, frame_hooks.h)
 * they are put where the recording has them: place, side, damage, motion and how far it is. What they do is asked of
 * the game as its scripts ask for it (StatusModule::change_status_request_from_script), so that everything that belongs to a move
 * happens by itself: its effects, sounds, projectiles, and also its hits, as both fighters stand where they stood.
 *
 * What can't be asked of one fighter alone (being hit, grabbed or thrown, a ledge) is left to the game; where it does something
 * else than the recording, the fighter gets the recorded motion without its status, and with that motion's scripts asleep. A
 * throw that has nobody to throw is left out: the game would ask the one who throws, and crashed there.
 *
 * The recording begins with the fight, when the game says go. Until then the fighters are brought to where it begins, so that
 * they don't have to jump there.
 *
 * The file (OpenSmash.Core/Arena/ReplayScript.cs writes it; little endian): "OSRP", version 2, players, frames; then for every
 * frame, from the first call of a fighter's frame line on, one ReplayStep per player, in the order of their entries; then
 * how many projectiles and items and how many places of theirs, each one's ReplayThing, and the ReplaySpots. (Version 1 ends
 * before these.) */
#define _CRT_SECURE_NO_WARNINGS
#include <math.h>
#include <stdio.h>
#include <stdlib.h>

#include "display.h"
#include "frame_hooks.h"
#include "game_addr.h"
#include "host.h"
#include "input_seq.h"
#include "replay_script.h"

#define BOMA "EPNS_26BattleObjectModuleAccessorE"
#define FN(s) "_ZN3app8lua_bind" s BOMA
#define CHANGE_STATUS FN("52StatusModule__change_status_request_from_script_impl") "ib"

int game_fight_on(void);     /* (hle_fight_test.c, as the next) */
int fight_test_entry(Cpu *c, u64 boma);
void fight_test_over(long long frames);
void watchdog_pause(int on);   /* (debug_watchdog.c) */
void fight_test_match_later(void);
void fight_test_match(const char *text, const char *ends);

static ReplayScript script;
/* (each fighter's own, written only by the thread that runs that fighter's frame line) */
static struct { u64 boma; long long frame; int status, asked, off, wrong, odd, led, was, plain, asleep, stopped, went_on; float damage, recorded; long long asked_at, lines, hit_at, hit_then; } who[REPLAY_PLAYERS];
static volatile int seen;
static int quiet;   /* SSBU_REPLAY_PLAIN=1: only places and motions, no statuses (to find out what a status does) */

/* A call of one of the game's functions on this thread's context, which is put back after. n whole numbers in x1.., f numbers in s0.. */
static u64 call(Cpu *c, const char *name, u64 boma, const u64 *x, int n, const float *f, int nf, float *out) {
    u64 fn = rt_symbol(name);
    if (!fn) {
        static const char *told[32];
        static int count;
        for (int i = 0; i < count; i++) if (told[i] == name) return 0;
        if (count < 32) { told[count++] = name; fprintf(stderr, "[replay] the game has no %s\n", name); }
        return 0;
    }
    Cpu saved = *c;
    c->sp = (c->sp - 0x100) & ~15ull;   /* (below the caller's frame) */
    c->x[0] = boma;
    for (int i = 0; i < n; i++) c->x[1 + i] = x[i];
    for (int i = 0; i < 4; i++) memset(&c->v[i], 0, sizeof c->v[i]);
    for (int i = 0; i < nf; i++) memcpy(&c->v[i], &f[i], 4);
    rt_call(c, fn);
    u64 r = c->x[0];
    if (out) memcpy(out, &c->v[0], 4);
    *c = saved;
    return r;
}
static u64 ask(Cpu *c, const char *name, u64 boma) { return call(c, name, boma, NULL, 0, NULL, 0, NULL); }
static float number(Cpu *c, const char *name, u64 boma) { float f = 0; u64 none = 0; call(c, name, boma, &none, 1, NULL, 0, &f); return f; }

/* anew: they are set down there anew, else the game keeps them on the platform they stand on */
static void place(Cpu *c, u64 boma, float x, float y, int anew) {
    Cpu saved = *c;
    u64 at = (c->sp - 0x40) & ~15ull;   /* (a phx::Vector2f of our own, below the caller's frame) */
    float v[4] = {x, y, 0, 0};
    u32 w[4];
    memcpy(w, v, sizeof w);
    for (int i = 0; i < 4; i++) st32(at + 4 * i, w[i]);
    c->sp = at - 0x40;
    if (anew) {
        const u64 to[3] = {at, 1, 1};
        call(c, FN("28PostureModule__init_pos_impl") "RKN3phx8Vector3fEbb", boma, to, 3, NULL, 0, NULL);
    } else call(c, FN("30PostureModule__set_pos_2d_impl") "RKN3phx8Vector2fE", boma, &at, 1, NULL, 0, NULL);
    *c = saved;
}

static void stand(Cpu *c, u64 boma, const ReplayStep *now) {
    float x = number(c, FN("25PostureModule__pos_x_impl"), boma), y = number(c, FN("25PostureModule__pos_y_impl"), boma);
    place(c, boma, now->x, now->y, replay_far(x, y, now));
    float lr = number(c, FN("22PostureModule__lr_impl"), boma), side = now->facing < 0 ? -1.0f : 1.0f;
    if (lr != side) {
        call(c, FN("26PostureModule__set_lr_impl") "f", boma, NULL, 0, &side, 1, NULL);
        ask(c, FN("35PostureModule__update_rot_y_lr_impl"), boma);
    }
}
static void scripts(Cpu *c, u64 boma, int entry, int asleep) {
    if (who[entry].asleep == asleep) return;
    const u64 x = (u64)(who[entry].asleep = asleep);
    call(c, FN("35MotionAnimcmdModule__set_sleep_impl") "b", boma, &x, 1, NULL, 0, NULL);
}

static void frame(Cpu *c, u64 boma, int entry) {
    if (++who[entry].lines == REPLAY_SHOWN) display_unhide();
    if (!who[entry].frame) {
        if (!game_fight_on()) {
            const ReplayStep *first = replay_step(&script, entry, 1);
            if (first && (int)ask(c, FN("30StatusModule__status_kind_impl"), boma) == REPLAY_READY) stand(c, boma, first);
            return;
        }
        fprintf(stderr, "[replay] player %d begins in line %lld\n", entry + 1, who[entry].lines);
    }
    long long f = ++who[entry].frame;
    const ReplayStep *now = replay_step(&script, entry, f), *next = replay_step(&script, entry, f + 1), *before = replay_step(&script, entry, f - 1);
    if (!now || !game_fight_on()) { scripts(c, boma, entry, 0); return; }   /* (what comes after the recording is the game's own) */
    if (!next) next = now;
    int status = (int)ask(c, FN("30StatusModule__status_kind_impl"), boma);

    /* what they do: asked for in the frame before the one the recording has it in, as the game then does it in this frame */
    ReplayWant want = replay_want(now, next, status, f - who[entry].asked_at, quiet);
    if (want == REPLAY_KEEP && next->status == REPLAY_ITEM_THROW && now->status != next->status && status != next->status && !quiet) {
        const u64 hand = 0;
        int has = (int)(call(c, FN("29ItemModule__is_have_item_impl") "i", boma, &hand, 1, NULL, 0, NULL) & 1);
        if (has) want = REPLAY_ASK;
        fprintf(stderr, "[replay] player %d, frame %lld: throws an item, %s, from status %d\n", entry + 1, f, has ? "asked for" : "but has none", status);
    }
    if (want == REPLAY_ASK) {
        const u64 to[2] = {(u64)(i64)next->status, 1};
        scripts(c, boma, entry, 0);
        call(c, CHANGE_STATUS, boma, to, 2, NULL, 0, NULL);
        who[entry].asked = next->status;
        who[entry].asked_at = f;
    }
    if (status != now->status) { who[entry].off++; who[entry].wrong++; }
    else { who[entry].wrong = 0; scripts(c, boma, entry, 0); }

    if (!now->there || replay_away(now->status)) return;   /* (past the blast zone: the game brings them back itself) */
    /* the place: as long as the game moves them as it did there, they get where they were at the start of this frame. Else (another
     * status or motion, or its own speed is another one) they are led to the end of the move: to where they are after this
     * frame, without a speed of their own. So they are in the one frame in which a jump begins, which the game may have a frame
     * earlier or later, or as another jump */
    const u64 mask = 0xffffffffffull;
    u64 motion = ask(c, FN("30MotionModule__motion_kind_impl"), boma) & mask;
    float at = number(c, FN("24MotionModule__frame_impl"), boma);
    float x = number(c, FN("25PostureModule__pos_x_impl"), boma), y = number(c, FN("25PostureModule__pos_y_impl"), boma);
    int in_step = status == now->status && motion == (now->motion & mask) && fabsf(at - now->motion_frame) < 0.5f;
    if (now->status != who[entry].was) who[entry].led = 0;
    who[entry].was = now->status;
    if (!in_step || fabsf(x - now->x) + fabsf(y - now->y) > 0.6f) who[entry].led = 1;
    if (replay_held(now->status, status)) who[entry].led = 0;
    else if ((who[entry].led || replay_sudden(before, now, next)) && next->there && !replay_away(next->status)) {
        ask(c, FN("35KineticModule__clear_speed_all_impl"), boma);
        stand(c, boma, next);
    } else stand(c, boma, now);

    /* the damage */
    float damage = number(c, FN("25DamageModule__damage_impl") "i", boma), more = now->damage - damage;
    if (fabsf(damage - who[entry].damage) > 0.04f) who[entry].hit_at = f;
    if (fabsf(now->damage - who[entry].recorded) > 0.04f) who[entry].hit_then = f;
    who[entry].damage = damage;
    who[entry].recorded = now->damage;
    who[entry].odd = fabsf(more) > 0.04f ? who[entry].odd + 1 : 0;
    if (replay_damage(who[entry].odd, f - who[entry].hit_at, f - who[entry].hit_then)) {
        const u64 zero = 0;
        /* (heal_impl adds what it is given) */
        call(c, more > 0 ? FN("29DamageModule__add_damage_impl") "fi" : FN("23DamageModule__heal_impl") "fi", boma, &zero, 1, &more, 1, NULL);
        who[entry].damage = now->damage;   /* (a change of our own is no hit) */
    }

    /* the motion: another one is started where the recording is in it; the same one runs as fast as it did there, so that it
     * stands still in a hit and its sounds and effects come once */
    if (want == REPLAY_LEAVE) return;
    if (motion != (now->motion & mask)) {
        if (now->motion && replay_other_motion(now, status, f - who[entry].asked_at, who[entry].wrong)) {
            const u64 x[4] = {now->motion & mask, 0, 0, 0};
            const float s[3] = {now->motion_frame, 1.0f, 0.0f}, same[3] = {-1.0f, 1.0f, 0.0f};
            scripts(c, boma, entry, status != now->status);
            if (replay_goes_on(&script, entry, f, status, (int)ask(c, FN("33StatusModule__situation_kind_impl"), boma), motion, at)) {
                call(c, FN("46MotionModule__change_motion_inherit_frame_impl") "N3phx6Hash40Efffbb", boma, x, 3, same, 3, NULL);
                who[entry].went_on++;
            } else call(c, FN("32MotionModule__change_motion_impl") "N3phx6Hash40Effbfbb", boma, x, 4, s, 3, NULL);
            who[entry].plain++;
        }
        return;
    }
    if ((next->motion & mask) == motion) {
        float rate = replay_rate(at, now->motion_frame, next->motion_frame);
        call(c, FN("27MotionModule__set_rate_impl") "f", boma, NULL, 0, &rate, 1, NULL);
        if (fabsf(at - now->motion_frame) > 4) {
            const u64 x = 1;
            call(c, FN("28MotionModule__set_frame_impl") "fb", boma, &x, 1, &now->motion_frame, 1, NULL);
        }
    }
}

/* A fighter's scripts ask for another status (replay_stops). Hooked while the game runs, and only for a replay (hold_on, from the first
 * frame end, long before there is a fighter): a wrap by name (HLE_WRAP_EXPORT) would be part of every player's game code. */
static GuestFn *change_status;
static void held(Cpu *c) {
    if (seen && !quiet && game_fight_on()) {
        u64 boma = c->x[0];
        for (int i = 0; i < REPLAY_PLAYERS; i++) {
            if (who[i].boma != boma || !who[i].frame) continue;
            const ReplayStep *now = replay_step(&script, i, who[i].frame), *next = replay_step(&script, i, who[i].frame + 1);
            if (!now || !next || !replay_stops(now, next, (int)ask(c, FN("30StatusModule__status_kind_impl"), boma), (int)(i32)c->x[1])) break;
            who[i].stopped++;
            return;
        }
    }
    change_status(c);
}
static void hold_on(void) {
    static int tried;
    if (tried) return;
    tried = 1;
    u64 at = rt_symbol(CHANGE_STATUS), was = at ? rt_hook_function(at, rt_native(held, "replay: a held move is not let go of")) : 0;
    if (was) change_status = rt_lookup(was);
    fprintf(stderr, "[replay] the fighters' own changes of status: %s\n", was ? "hooked" : "NOT hooked, held moves will be let go of early");
}

/* ---- projectiles and items. The game makes them as the moves do; which way they go depends on the stick (a grenade is thrown where it points,
 * and dropped only with a button of its own), on when it was let go of and on chance. So each is found in the recording, and as soon as it is
 * elsewhere than there it is led to where it was. What it does (it bursts, it hits) stays the game's. */
enum { THINGS = 64, THING_TABLES = 5 };
static struct { u32 id; int which, led; long long born, seen; float most; } things[THINGS];
static u8 *taken;
static FILE *things_log;   /* SSBU_REPLAY_THINGS=<file>: a line for each in each frame */

static void thing(Cpu *c, u64 object, u32 id, int category, long long f) {
    int at = -1, spare = -1;
    for (int i = 0; i < THINGS; i++) {
        if (things[i].id == id && things[i].seen >= f - 2) { at = i; break; }
        if (spare < 0 && (!things[i].id || things[i].seen < f - 2)) spare = i;
    }
    if (at < 0) {
        if (spare < 0) return;
        memset(&things[at = spare], 0, sizeof things[0]);
        things[at].id = id;
        things[at].which = -1;
        things[at].born = f;
    }
    things[at].seen = f;
    u64 boma = ld64(object + 0x20);
    /* (its places and its speeds: not everything has them) */
    if (!boma || !ld64(boma + 0x38) || !ld64(boma + 0x68)) return;
    int kind = (int)ld32(object + 0xc);
    if (things[at].which < 0 && f - things[at].born <= REPLAY_BORN) {
        u64 does = ld64(object), whose = does ? ld64(does + 0x3e8) : 0;
        if (!whose) return;
        Cpu saved = *c;
        c->sp = (c->sp - 0x100) & ~15ull;
        c->x[0] = object;
        rt_call(c, whose);
        u32 owner = (u32)c->x[0];
        *c = saved;
        int player = REPLAY_NOBODY;
        for (int i = 0; i < REPLAY_PLAYERS; i++)
            if (who[i].boma && ld32(who[i].boma + 8) == owner) player = i;
        things[at].which = replay_which(&script, taken, category, kind, player, things[at].born, f, number(c, FN("25PostureModule__pos_x_impl"), boma), number(c, FN("25PostureModule__pos_y_impl"), boma));
        if (things[at].which >= 0) taken[things[at].which] = 1;
    }
    float x = number(c, FN("25PostureModule__pos_x_impl"), boma), y = number(c, FN("25PostureModule__pos_y_impl"), boma);
    const ReplaySpot *now = replay_spot(&script, things[at].which, f), *next = replay_spot(&script, things[at].which, f + 1);
    if (things_log)
        fprintf(things_log, "%lld,%x,%d,%d,%d,%d,%.2f,%.2f,%.2f,%.2f\n", f, id, category, kind, things[at].which, things[at].led, x, y, now ? now->x : 0, now ? now->y : 0);
    if (!now) return;
    float off = fabsf(x - now->x) + fabsf(y - now->y);
    if (off > things[at].most) things[at].most = off;
    if (off > REPLAY_ASTRAY) things[at].led = 1;
    if (!things[at].led) return;
    if (!next) next = now;
    ask(c, FN("35KineticModule__clear_speed_all_impl"), boma);
    place(c, boma, next->x, next->y, off > REPLAY_ASTRAY * 4);
    float lr = number(c, FN("22PostureModule__lr_impl"), boma), side = next->facing < 0 ? -1.0f : 1.0f;
    if (lr != side) call(c, FN("26PostureModule__set_lr_impl") "f", boma, NULL, 0, &side, 1, NULL);
}

static void all_things(Cpu *c, long long f) {
    static const u32 size[THING_TABLES] = {0xf940, 0x3c30, 0x60c0, 0x300, 0x2b0};
    u64 tables = script.things ? ld64(GAME_ADDR(BATTLE_OBJECTS)) : 0;
    if (!tables) return;
    for (int category = 1; category < THING_TABLES; category += 3) {      /* (projectiles, items) */
        u64 table = ld64(tables + 8ull * (u64)category), entries = table ? ld64(table + 8) : 0;
        u32 n = table ? ld32(table + 0x18) : 0;
        if (!entries || n > 4096) continue;
        for (u32 i = 0; i < n; i++) {
            u64 object = entries + (u64)i * size[category];
            if (ld8(object + 0x3a) <= 3) continue;
            u32 id = ld32(object + 8);
            if ((int)(id >> 28) == category && (id >> 16 & 0xfff) == i) thing(c, object, id, category, f);
        }
    }
}

static void frame_line(Cpu *c, const u64 args[8], void *unused) {
    (void)unused;
    u64 agent = args[0], boma = agent ? ld64(agent + 0x40) : 0;
    if (!boma || ld32(boma + 8) >> 28 != 0) return;
    int entry = -1;
    for (int i = 0; i < REPLAY_PLAYERS; i++) if (who[i].boma == boma) entry = i;
    if (entry < 0) {
        int e = fight_test_entry(c, boma);
        /* (a player's second body, or a fighter past the recorded ones: left to the game) */
        if (e < 0 || e >= (int)script.players || who[e].boma) return;
        memset(&who[e], 0, sizeof who[e]);
        who[e].asked_at = who[e].hit_at = who[e].hit_then = -1000;
        who[e].boma = boma;
        entry = e;
        seen++;
        fprintf(stderr, "[replay] player %d is there\n", e + 1);
    }
    frame(c, boma, entry);
    if (entry == 0 && who[0].frame && who[0].frame <= script.frames && game_fight_on() && !quiet) all_things(c, who[0].frame);
    if (who[entry].frame && who[entry].frame % 600 == 0)
        fprintf(stderr, "[replay] player %d, frame %lld of %u: %d frames in another status, %d motions set (%d went on), %d changes stopped\n", entry + 1, who[entry].frame,
                script.frames, who[entry].off, who[entry].plain, who[entry].went_on, who[entry].stopped);
}

/* (the game's main thread, once a frame) */
static void frame_end(Cpu *c, const u64 args[8], void *unused) {
    (void)c; (void)args; (void)unused;
    static long long off;
    hold_on();
    if (display_hidden() && input_seq_waits(REPLAY_CALL)) {   /* (it stands still until it is told: nothing drawn, next to nothing used) */
        watchdog_pause(1);
        while (input_seq_waits(REPLAY_CALL)) Sleep(20);
        watchdog_pause(0);
    }
    long long line = 0;
    for (int i = 0; i < REPLAY_PLAYERS; i++) if (who[i].frame > line) line = who[i].frame;
    if (!line) return;
    off = game_fight_on() ? 0 : off + 1;
    if (replay_over(line, script.frames, off)) fight_test_over(line);
}

static const char *begin(const char *file) {
    static ReplayScript s;
    const char *why = replay_read(&s, file);
    if (why) return why;
    if (s.things && !(taken = calloc(s.things, 1))) s.things = 0;
    script = s;
    fprintf(stderr, "[replay] %u players, %u frames, %u projectiles and items\n", script.players, script.frames, script.things);
    return NULL;
}

/* SSBU_REPLAY_WAIT=<file>: the game was started before anybody chose a match. SSBU_SEQ walks it to the fighters' screen and holds there
 * at the mark REPLAY_CALL, unseen; once the file is there (written whole, then given its name) the match in it is played. So
 * only the match has to load. It ends with the program that started it (SSBU_REPLAY_PARENT=<process id>): nobody else knows of it. */
static DWORD WINAPI wait_main(LPVOID file) {
    const char *parent = getenv("SSBU_REPLAY_PARENT");
    HANDLE from = NULL;
#ifdef _WIN32
    if (parent && *parent && !(from = OpenProcess(SYNCHRONIZE, FALSE, (DWORD)strtoul(parent, NULL, 10)))) ExitProcess(0);
#else
    (void)parent;
#endif
    static char text[8192];
    ULONGLONG started = GetTickCount64();
    int ready = 0;
    for (;;) {
        if (!ready && input_seq_waits(REPLAY_CALL)) {
            ready = 1;
            char there[4096];
            snprintf(there, sizeof there, "%s.ready", (const char *)file);   /* (for the program that started it) */
            FILE *say = fopen(there, "wb");
            if (say) fclose(say);
            fprintf(stderr, "[replay] ready for a match, %.1f s after its start\n", (double)(GetTickCount64() - started) / 1000);
        }
        FILE *f = fopen(file, "rb");
        if (f) {
            size_t n = fread(text, 1, sizeof text - 1, f);
            fclose(f);
            text[n] = 0;
            char *line[3];
            const char *why = replay_told(text, line) ? begin(line[0]) : "it is not said what to play";
            if (why) {
                fprintf(stderr, "[replay] %s\n", why);
                fflush(NULL);
                ExitProcess(2);   /* (nobody would see the game) */
            }
            fprintf(stderr, "[replay] told what to play, %.1f s after its start\n", (double)(GetTickCount64() - started) / 1000);
            fight_test_match(line[1], line[2]);
            input_seq_mark(REPLAY_CALL);
            /* (until it is seen it is still nobody else's) */
            while (from && display_hidden()) if (WaitForSingleObject(from, 100) != WAIT_TIMEOUT && display_hidden()) ExitProcess(0);
            if (from) CloseHandle(from);
            return 0;
        }
        if (!from) Sleep(50);
        else if (WaitForSingleObject(from, 50) != WAIT_TIMEOUT) ExitProcess(0);
    }
}

/* (main, before the game runs) */
void replay_start(void) {
    const char *file = getenv("SSBU_REPLAY"), *wait = getenv("SSBU_REPLAY_WAIT"), *plain = getenv("SSBU_REPLAY_PLAIN"), *hide = getenv("SSBU_REPLAY_HIDE");
    int waits = wait && *wait, hidden = hide && *hide == '1';
    if (!waits && (!file || !*file)) return;
    quiet = plain && *plain && *plain != '0';
    const char *why = waits ? NULL : begin(file);
    if (why) {
        fprintf(stderr, "[replay] %s: %s\n", file, why);
        if (hidden) exit(2);   /* (nobody would see the game) */
        return;
    }
    const char *log = getenv("SSBU_REPLAY_THINGS");
    if (log && *log && (things_log = fopen(log, "w"))) fprintf(things_log, "frame,id,category,kind,recorded,led,x,y,recorded_x,recorded_y\n");
    if (hidden) display_hide();
    frame_hook_add(FRAME_HOOK_LINE, FRAME_ORDER_FIGHT_TEST + 10, frame_line, NULL, NULL);
    frame_hook_add(FRAME_HOOK_END, FRAME_ORDER_FIGHT_TEST + 10, NULL, frame_end, NULL);
    if (!waits) return;
    fight_test_match_later();
    CloseHandle(CreateThread(NULL, 0, wait_main, (void *)wait, 0, NULL));
}
