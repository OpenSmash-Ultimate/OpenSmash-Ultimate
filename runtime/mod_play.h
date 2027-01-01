/* Mods that differ online (0.6.6). Two games can only play a match when the files that decide what happens in it are the same;
 * a skin, a sound or a menu picture may differ. Each game makes one number from the CONTENT of its turned-on mods' files that
 * change the game (hle_mod_play.c reads them) and says it to the other as they meet (hle_rb_relay.c, RBL_MODS_MSG; OpenSmash
 * 0.6.5 and before drop the message and say nothing: such a match is played as before).
 *
 * Three kinds of file, by its path in the mod (mod_play_kind); docs/MULTIPLAYER.md has the list in words:
 *   MOD_PLAY_GAME   changes the match: parameters, stage collisions, scripts, the fighters' code, a moveset's plugin.
 *                   Different: the match is stopped before its start, and both players are told.
 *   MOD_PLAY_MAYBE  may change it: animations, skeletons, a plugin with no sign of a moveset in it, a kind not known here.
 *                   Different: a warning, and the match is played.
 *   MOD_PLAY_LOOKS  looks and sounds: not compared.
 *
 * 0.6.6 and 0.6.7 took two kinds of looks for the game's (MOD_PLAY_WAS_GAME) and stopped matches for a skin: cloth and hair
 * (swingblend.prc) with the photo's and the replay's cameras; and a skin in a costume slot of its own (c08 and up) that brings
 * the fighter's own small parameters along, unchanged. Two games must stop alike, so each says its number by that rule too, and
 * a match with such an older game goes by it (ModPlay.was, .old).
 *
 * Plain C with no file or socket, for tests/test_mod_play.py. */
#pragma once
#include <stdint.h>
#include <string.h>

enum { MOD_PLAY_LOOKS, MOD_PLAY_MAYBE, MOD_PLAY_GAME, MOD_PLAY_WAS_GAME };
typedef struct ModPlay {
    uint64_t game, maybe, was;   /* sums over the files; was: those 0.6.6 and 0.6.7 count as changing the game */
    unsigned ngame, nmaybe, nwas;   /* (how many) */
    uint32_t build;   /* (the start of that game's commit, 0 not known: for the log, never compared) */
    int old;   /* (heard from a 0.6.6 or 0.6.7: it has only `was`) */
} ModPlay;

#define MOD_PLAY_FNV0 0xcbf29ce484222325ull
static inline uint64_t mod_play_fnv(uint64_t h, const void *p, size_t n) {
    const unsigned char *b = (const unsigned char *)p;
    for (size_t i = 0; i < n; i++) h = (h ^ b[i]) * 0x100000001b3ull;
    return h;
}
static inline int mod_play_in(const char *s, const char *const *list) {
    for (; *list; list++) if (!strcmp(s, *list)) return 1;
    return 0;
}

/* path: the file's in its mod's folder, in lower case, '/' between, no region ("+us_en") left out */
static inline int mod_play_kind(const char *path) {
    static const char *const looks_top[] = {"ui/", "sound/", "stream;/", "stream:/", "effect/", "camera/", "movie/", "render/", "menu/", "shader/", "snapshot/", "prebuilt;/movie/", 0};
    static const char *const looks_ext[] = {"nutexb", "numatb", "numshb", "numshexb", "numdlb", "nuhlpb", "nushdb", "nufxlb", "nurpdb", "nuccmdlb",
        "xmb", "adjb", "eff", "ptcl", "nus3audio", "nus3bank", "nus3conf", "sqb", "tonelabel", "sli", "fnv", "msbt", "xmsbt", "h264", "webm", "mp4",
        "bntx", "bfotf", "bfttf", "otf", "ttf", "shpc", "shpcanim", "png", "jpg", "jpeg", "webp", "gif", "txt", "md", "url", "ini", "json", "zip", 0};
    static const char *const param_ext[] = {"prc", "prcx", "prcxml", "stprm", "stprmx", "stprmxml", "stdat", "stdatx", "stdatxml", 0};
    static const char *const game_ext[] = {"lvd", "lc", "lua", 0};
    const char *name = strrchr(path, '/'), *ext;
    name = name ? name + 1 : path;
    ext = strrchr(name, '.');
    ext = ext ? ext + 1 : "";
    if (path[0] == '.' || strstr(path, "/.") || !*name) return MOD_PLAY_LOOKS;
    if (name == path) return !strcmp(name, "config_param.toml") ? MOD_PLAY_GAME : MOD_PLAY_LOOKS;   /* (its own notes; the parameters lib_paramconfig sets) */
    if (!strncmp(path, "prebuilt;/nro/", 14) || !strncmp(path, "prebuilt:/nro/", 14)) return MOD_PLAY_GAME;   /* (a fighter's or an item's code) */
    for (const char *const *t = looks_top; *t; t++) if (!strncmp(path, *t, strlen(*t))) return MOD_PLAY_LOOKS;
    if (mod_play_in(ext, looks_ext)) return MOD_PLAY_LOOKS;
    if (mod_play_in(ext, param_ext)) {
        /* (parameters of the picture only: cloth and hair, helper bones, lights, a model's own) */
        if (!strncmp(name, "swing.", 6) || !strncmp(name, "update.", 7) || strstr(path, "/model/") || strstr(path, "/render/") ||
            !strncmp(name, "render_param", 12) || !strncmp(name, "area_light", 10) || !strncmp(name, "chara_light", 11)) return MOD_PLAY_LOOKS;
        if (!strncmp(name, "swingblend.", 11) || !strncmp(path, "param/in_game/camera_melee_photo_", 33) ||
            !strncmp(path, "param/in_game/camera_melee_replay_", 34)) return MOD_PLAY_WAS_GAME;
        return MOD_PLAY_GAME;
    }
    if (mod_play_in(ext, game_ext)) return MOD_PLAY_GAME;
    if (!strcmp(ext, "nuanmb") && (strstr(path, "/render/") || strstr(path, "/light/"))) return MOD_PLAY_LOOKS;
    return MOD_PLAY_MAYBE;
}

/* A mod's plugin (Switch code): a moveset's names the tools it is written with. The other plugins (a costume slot's name, a voice
 * of its own, music) are common in skin packs. */
static inline int mod_play_plugin_kind(const unsigned char *b, size_t n) {
    static const char *const signs[] = {"smashline", "acmd", "lua2cpp", "param_config", "paramconfig", 0};
    for (size_t i = 0; i + 4 < n; i++) {
        if (b[i] != 's' && b[i] != 'a' && b[i] != 'l' && b[i] != 'p') continue;
        for (const char *const *s = signs; *s; s++) {
            size_t l = strlen(*s);
            if (i + l <= n && !memcmp(b + i, *s, l)) return MOD_PLAY_GAME;
        }
    }
    return MOD_PLAY_MAYBE;
}
/* Case-insensitive ASCII check (plugins_all.txt keeps the file's own case on Windows). */
static inline int mod_play_ieq(const char *a, const char *b) {
    for (; *a && *b; a++, b++) {
        unsigned char ca = (unsigned char)*a, cb = (unsigned char)*b;
        if (ca >= 'A' && ca <= 'Z') ca += 'a' - 'A';
        if (cb >= 'A' && cb <= 'Z') cb += 'a' - 'A';
        if (ca != cb) return 0;
    }
    return *a == *b;
}
/* The plugins every install has, or that OpenSmash runs a version of its own of: a mod's copy of one is never loaded. */
static inline int mod_play_plugin_ours(const char *name) {
    static const char *const ours[] = {"libarcropolis.nro", "libnro_hook.nro", "libone_slot_eff.nro", "libsmashline_plugin.nro", "libsmashline_hook.nro",
        "libthe_csk_collection.nro", "libparam_config.nro", 0};
    for (const char *const *p = ours; *p; p++) if (mod_play_ieq(name, *p)) return 1;
    return 0;
}
/* Plugins that stay inactive outside offline Training Mode (such as Ultimate Training Modpack, which hooks lua2cpp_common
 * behind is_training_mode() checks): they do not affect online matches, so they are not counted in `game` or `maybe`.
 * 0.6.6 and 0.6.7 counted them as changing the game when they matched mod_play_plugin_kind (MOD_PLAY_WAS_GAME). */
static inline int mod_play_plugin_offline(const char *name) {
    static const char *const offline[] = {"libtraining_modpack.nro", 0};
    for (const char *const *p = offline; *p; p++) if (mod_play_ieq(name, *p)) return 1;
    return 0;
}
static inline int mod_play_patch(const char *path) {   /* (a patch of a file: each mod's counts, in their order; a whole file: the last mod's) */
    static const char *const ext[] = {"prcx", "prcxml", "stprmx", "stprmxml", "stdatx", "stdatxml", "motdiff", 0};
    const char *e = strrchr(path, '.');
    return e && mod_play_in(e + 1, ext);
}
/* One file: its path, which of the patches of that path it is (0: the first, and every whole file), and its content's number. */
static inline void mod_play_add(ModPlay *m, int kind, const char *path, unsigned nth, uint64_t content) {
    unsigned char b[9];
    if (kind == MOD_PLAY_LOOKS) return;
    b[0] = (unsigned char)nth;
    for (int i = 0; i < 8; i++) b[1 + i] = (unsigned char)(content >> (8 * i));
    uint64_t h = mod_play_fnv(mod_play_fnv(MOD_PLAY_FNV0, path, strlen(path) + 1), b, sizeof b);
    if (kind == MOD_PLAY_MAYBE) { m->maybe += h; m->nmaybe++; return; }
    m->was += h; m->nwas++;
    if (kind == MOD_PLAY_GAME) { m->game += h; m->ngame++; }
}

/* What to do with a match against a game that said `theirs` (0: it said nothing, an older OpenSmash: nothing is known). */
enum { MOD_PLAY_GO, MOD_PLAY_WARN, MOD_PLAY_STOP };
static inline int mod_play_verdict(const ModPlay *mine, const ModPlay *theirs) {
    if (!mine || !theirs) return MOD_PLAY_GO;
    if (mine->old || theirs->old ? mine->was != theirs->was || mine->nwas != theirs->nwas : mine->game != theirs->game || mine->ngame != theirs->ngame) return MOD_PLAY_STOP;
    return mine->maybe != theirs->maybe || mine->nmaybe != theirs->nmaybe ? MOD_PLAY_WARN : MOD_PLAY_GO;
}

/* The two games' mods in a word, for a desync's record and the session's summary (0: not known: the other said nothing, or this one's are not read) */
enum { MOD_PLAY_UNKNOWN, MOD_PLAY_SAME, MOD_PLAY_NEAR, MOD_PLAY_OTHER, MOD_PLAY_WORDS };
static inline int mod_play_word(const ModPlay *mine, const ModPlay *theirs) {
    if (!mine || !theirs) return MOD_PLAY_UNKNOWN;
    int v = mod_play_verdict(mine, theirs);
    return v == MOD_PLAY_STOP ? MOD_PLAY_OTHER : v == MOD_PLAY_WARN ? MOD_PLAY_NEAR : MOD_PLAY_SAME;
}

/* The message: type | "MODS" | its version, 2 | was u64 | maybe u64 | how many of each, u16 | build u32 | game u64 | how many, u16
 * (little endian; a longer one of a later version is read too, one that ends before the build, and version 1's, which ends after it) */
#define MOD_PLAY_BYTES 40
#define MOD_PLAY_LEAST 26
static inline void mod_play_put(unsigned char b[MOD_PLAY_BYTES], int type, const ModPlay *m) {
    unsigned g = m->ngame > 0xffff ? 0xffff : m->ngame, w = m->nwas > 0xffff ? 0xffff : m->nwas, d = m->nmaybe > 0xffff ? 0xffff : m->nmaybe;
    b[0] = (unsigned char)type; memcpy(b + 1, "MODS", 4); b[5] = 2;
    for (int i = 0; i < 8; i++) { b[6 + i] = (unsigned char)(m->was >> (8 * i)); b[14 + i] = (unsigned char)(m->maybe >> (8 * i)); b[30 + i] = (unsigned char)(m->game >> (8 * i)); }
    b[38] = (unsigned char)g; b[39] = (unsigned char)(g >> 8);
    b[22] = (unsigned char)w; b[23] = (unsigned char)(w >> 8); b[24] = (unsigned char)d; b[25] = (unsigned char)(d >> 8);
    for (int i = 0; i < 4; i++) b[26 + i] = (unsigned char)(m->build >> (8 * i));
}
static inline int mod_play_get(const unsigned char *b, size_t n, int type, ModPlay *m) {
    if (n < MOD_PLAY_LEAST || b[0] != type || memcmp(b + 1, "MODS", 4) || b[5] < 1) return 0;
    m->was = m->maybe = 0;
    for (int i = 7; i >= 0; i--) { m->was = m->was << 8 | b[6 + i]; m->maybe = m->maybe << 8 | b[14 + i]; }
    m->nwas = b[22] | (unsigned)b[23] << 8; m->nmaybe = b[24] | (unsigned)b[25] << 8;
    m->build = n < 30 ? 0 : b[26] | (uint32_t)b[27] << 8 | (uint32_t)b[28] << 16 | (uint32_t)b[29] << 24;
    m->old = b[5] < 2 || n < MOD_PLAY_BYTES;
    m->game = m->was; m->ngame = m->nwas;
    if (!m->old) {
        m->game = 0;
        for (int i = 7; i >= 0; i--) m->game = m->game << 8 | b[30 + i];
        m->ngame = b[38] | (unsigned)b[39] << 8;
    }
    return 1;
}
/* (the first: this game's mods that change the game follow, by name; the second: this game has none) */
#define MOD_PLAY_STOP_TEXT "This match can't be played: your mods and the other player's change the game in different ways. Yours that do (a skin can, too):"
#define MOD_PLAY_STOP_THEIRS_TEXT "This match can't be played: the other player has mods that change the game, and you don't. Nothing is wrong with your game."
#define MOD_PLAY_WARN_TEXT "Your mods and the other player's are different: the match may go out of sync."
