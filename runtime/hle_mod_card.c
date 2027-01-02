/* A fighter of another player's that is not here, on a select card: its picture in the card's own slot, where the game puts its own
 * fighters' - so it is masked, moved and changed for the next one as any other.
 *
 * The game asks for a card's picture by the path main+0x3238a70 makes (hle_skyline.c ui_path): chara_1 of the fighter and its
 * costume, Mario's for a fighter it does not know. For one whose picture another player's game sent (mod_share_art.h) that path is
 * one of CARRIERS instead: files of the game's with the very same form, of bosses, which no select screen of a room shows. What
 * is in them is given by ARCropolis as the game loads them, as a plugin gives it files (arcrop_register_callback), and they are the
 * bosses' own at any other time. Without the real ARCropolis the picture is drawn over the card, as it was (mod_share_draw.h). */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#ifdef _WIN32
#include <windows.h>
#endif

#include "host.h"
#include "mod_share_ui.h"

#ifndef _WIN32
u64 mod_card_path(u64 ui) { (void)ui; return 0; }
void mod_card_frame(Cpu *c) { (void)c; }
#else
#include "fight_test.h"
int live_game(void);

#define SAY(...) do { fprintf(stderr, "[card] " __VA_ARGS__); fputc('\n', stderr); fflush(stderr); } while (0)
enum { PICTURE = 512 * 512, ALL = PICTURE + 1, HEAD = 0x1000, TAIL = 0x68, WHOLE = HEAD + PICTURE + TAIL, LOADS_MS = 30000, FORMAT = 0x214 };

/* The file around a 512x512 BC7 texture, as each chara_1 of the game's has it: one texture, no smaller sizes. (offset, word) */
static const struct { u32 at, word; } FORM[] = {
    {0x0, 0x58544e42}, {0x8, 0x40000}, {0xc, 0x400cfeff}, {0x10, 0x1ba}, {0x14, 0x1a00000}, {0x18, 0x41000}, {0x1c, 0x41068}, {0x20, 0x2020584e},
    {0x24, 0x1}, {0x28, 0x198}, {0x30, 0xff0}, {0x38, 0x1d0}, {0x40, 0x58}, {0x198, 0x1f8}, {0x1a0, 0x5254535f}, {0x1a4, 0x58}, {0x1a8, 0x58},
    {0x1b0, 0x1}, {0x1b8, 0x68630010}, {0x1bc, 0x5f617261}, {0x1c0, 0x616d5f31}, {0x1c4, 0x5f6f6972}, {0x1c8, 0x3030}, {0x1d0, 0x4349445f},
    {0x1d4, 0x1}, {0x1d8, 0xffffffff}, {0x1dc, 0x1}, {0x1e0, 0x1b4}, {0x1e8, 0x4}, {0x1ec, 0x10000}, {0x1f0, 0x1b8}, {0x1f8, 0x49545242},
    {0x1fc, 0xdf8}, {0x200, 0xdf8}, {0x208, 0x201}, {0x20c, 0x10000}, {0x210, 0x1}, {0x214, 0x2001}, {0x218, 0x20}, {0x21c, 0x200}, {0x220, 0x200},
    {0x224, 0x1}, {0x228, 0x1}, {0x22c, 0x4}, {0x230, 0x10007}, {0x248, 0x40000}, {0x24c, 0x200}, {0x250, 0x5040302}, {0x254, 0x1}, {0x258, 0x1b8},
    {0x260, 0x20}, {0x268, 0x498}, {0x278, 0x298}, {0x280, 0x398}, {0x498, 0x1000}, {0xff0, 0x44545242}, {0xff8, 0x40010}, {0x41000, 0x544c525f},
    {0x41004, 0x41000}, {0x41008, 0x2}, {0x4101c, 0x4a0}, {0x41024, 0x4}, {0x41030, 0xff0}, {0x41034, 0x40010}, {0x41038, 0x4}, {0x4103c, 0x1},
    {0x41040, 0x28}, {0x41044, 0x2d010002}, {0x41048, 0x38}, {0x4104c, 0x46020002}, {0x41050, 0x1e0}, {0x41054, 0x1010002}, {0x41058, 0x258},
    {0x4105c, 0x30001}, {0x41060, 0x30}, {0x41064, 0x8c010002},
};

static const char *const BOSS[] = {"galleom", "koopag", "marx", "dracula", "ganonboss", "lioleus", "darz", "kiila", "masterhand", "crazyhand"};
enum { CARRIERS = sizeof BOSS / sizeof *BOSS };
static struct { u64 hash, ui, asked; unsigned id; u8 *picture; } carrier[CARRIERS];
static SRWLOCK lock = SRWLOCK_INIT;
static volatile LONG ready;   /* 1: ARCropolis asks here for them; -1: it can't be */

static void on_card(Cpu *c) {   /* (hash, out, most, *size) -> bool */
    u64 hash = c->x[0] & 0xFFFFFFFFFFull, out = c->x[1], most = c->x[2], size = c->x[3], ui = 0;
    AcquireSRWLockShared(&lock);
    for (int i = 0; i < CARRIERS; i++) if (carrier[i].hash == hash && carrier[i].ui && most >= WHOLE && GetTickCount64() - carrier[i].asked < LOADS_MS) {
        u8 *to = G2W(out, WHOLE);
        memset(to, 0, HEAD);
        memcpy(to + HEAD, carrier[i].picture, PICTURE);
        memset(to + HEAD + PICTURE, 0, TAIL);
        for (size_t k = 0; k < sizeof FORM / sizeof *FORM; k++) memcpy(to + FORM[k].at, &FORM[k].word, 4);
        if (carrier[i].picture[PICTURE]) to[FORMAT] = 6;   /* (BC7 sRGB, as a few mods have it, not UNORM) */
        *PW(u64, size) = WHOLE;
        ui = carrier[i].ui;
    }
    ReleaseSRWLockShared(&lock);
    static volatile LONG said;
    if (ui && InterlockedIncrement(&said) <= 20) SAY("the picture of %llx is in its card's slot", (unsigned long long)ui);
    c->x[0] = ui != 0;
}

/* (once a frame, the game's thread) */
void mod_card_frame(Cpu *c) {
    if (ready || !mod_room_art_wanted()) return;
    const char *off = getenv("SSBU_SHARE_CARDS");
    u64 api = rt_symbol("arcrop_register_callback");
    if ((off && *off == '0') || !live_game() || !api || !rt_module_export(api & ~0xFFFFFFull, "main") || rt_code_patches_on() <= 0) {
        InterlockedExchange(&ready, -1);
        return;
    }
    Cpu was = *c;
    for (int i = 0; i < CARRIERS; i++) {
        char path[100];
        snprintf(path, sizeof path, "ui/replace/chara/chara_1/chara_1_%s_00.bntx", BOSS[i]);
        carrier[i].hash = fight_hash40(path);
        rt_callsym(c, "arcrop_register_callback", 3, carrier[i].hash, (u64)WHOLE, rt_native(on_card, "another player's fighter on a card"));
        *c = was;
    }
    InterlockedExchange(&ready, 1);
    SAY("the other players' fighters get their pictures in the cards' own slots");
}

/* The file the game is to load for this fighter's card, 0: what it would. (any of the game's threads) */
u64 mod_card_path(u64 ui) {
    static u8 picture[ALL];
    if (ready != 1 || !mod_room_art(ui, NULL)) return 0;
    AcquireSRWLockExclusive(&lock);
    unsigned id = mod_room_art(ui, picture);
    int at = -1;
    for (int i = 0; id && i < CARRIERS; i++) if (carrier[i].ui == ui && carrier[i].id == id) at = i;
    if (id && at < 0) {   /* (the one not taken for longest, that no card shows) */
        for (int i = 0; i < CARRIERS; i++) if (!mod_room_on_card(carrier[i].ui) && (at < 0 || carrier[i].asked < carrier[at].asked)) at = i;
        if (at >= 0 && !carrier[at].picture) carrier[at].picture = malloc(ALL);
        if (at >= 0 && carrier[at].picture) {
            memcpy(carrier[at].picture, picture, ALL);
            carrier[at].ui = ui;
            carrier[at].id = id;
        } else at = -1;
    }
    if (at >= 0) carrier[at].asked = GetTickCount64();
    u64 hash = at < 0 ? 0 : carrier[at].hash;
    ReleaseSRWLockExclusive(&lock);
    return hash;
}
#endif
