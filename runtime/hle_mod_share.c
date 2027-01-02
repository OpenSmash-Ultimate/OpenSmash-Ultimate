/* Private rooms on Windows. Only fingerprints and display previews are automatic. A picked moveset
 * (including bundled plugins), then asks for that copy or offers its own. Both players approve.
 * tools/mod_share.py reads info.toml and makes the file list, then verifies and installs a clean
 * folder. The network thread only queues requests and fills blocks requested by the share thread.
 * Test switches: SSBU_SHARE_PICK=<folder>, SSBU_SHARE_ASK=<seconds> (from then on every fighter of theirs is asked for, once), SSBU_SHARE_YES=1 or 0, SSBU_SHARE_STAY=1,
 * SSBU_SHARE_LOG=1. SSBU_MOD_SHARE=0 disables sharing. */
#define _CRT_SECURE_NO_WARNINGS
#define _CRT_RAND_S
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <math.h>

#include "host.h"
#include "swap.h"
#include "net.h"
#include "gpu_menu.h"
#include "mod_share_ui.h"
#include "session_crypt.h"

void mod_share_start(const char *root);
void mod_share_picture(unsigned long long chara, unsigned long long kind, unsigned slot);
#ifndef _WIN32
void mod_share_start(const char *root) { (void)root; }
void mod_share_picture(unsigned long long chara, unsigned long long kind, unsigned slot) { (void)chara; (void)kind; (void)slot; }
int mod_share_session_on(void) { return 0; }
#else
#include <bcrypt.h>
#pragma comment(lib, "bcrypt.lib")

void settings_restart(void);
int game_fight_on(void);
int ldn_role(void);
int ldn_fight_on(void);   /* (hle_net.c) a fight that counts: not the stage a player of a room waits on */
void game_scene(char name[32]);   /* (gpu_news.c) */

#define SAY(...) do { fprintf(stderr, "[share] " __VA_ARGS__); fputc('\n', stderr); fflush(stderr); } while (0)
#define BLOCK 1024u
#define MODS 256
#define NAME 100
#define PEERS 8
#define NOTICES (2 * PEERS)  /* A peer's own pick and their offer for our pick are independent. */
#define SIZE_MOST (4ull << 30)
#define MANIFEST_MOST (8u << 20)

/* MS v5 (v4: a mod was known by its whole file list's digest, now by manifest_hash): every pick has its own sequence. OK is a positive, per-member
 * acknowledgement of the selected manifest, never just permission to send. Sequence 0: a fighter nobody picked, one of the
 * other player's that is not here (M_ITEM_GET asks for its name, M_FACE_GET its picture, M_WANT the fighter). */
enum { M_PICK = 1, M_OFFER, M_WANT, M_ANSWER, M_INFO, M_GET, M_BLOCK, M_INDEX, M_OK, M_CLEAR, M_HOVER, M_FACE_GET, M_FACE, M_ITEM_GET, M_ITEM, M_CARD_GET, M_CARD, M_PLUGINS, M_STAGE, M_ART_GET, M_ART };
enum { HEAD = 40, VERSION = 5, VER = 32, LABEL = 64, NOTICE = HEAD + 72 + VER + NAME + LABEL + 10 };
typedef struct Digest { u8 b[32]; } Digest;
typedef struct Request { u32 ip, seq; Digest hash; } Request;
typedef struct Item { char name[NAME], version[VER], label[LABEL]; Digest key; u64 size, ui; int stage; } Item;
typedef struct Pick { Request req; Item item; char who[33]; int offered, hover, seat, face; u64 heard; } Pick;
typedef struct Slot { u64 chara, kind; unsigned slot; } Slot;
typedef struct File { char path[401]; u64 size, at; Digest hash; } File;
typedef struct Package {
    Digest hash, list;           /* what it is compared by; of the file list as it is, with what is not compared */
    u8 *manifest;
    u32 manifest_len, count;
    File *files;
    u64 total;
} Package;
typedef struct Mod {
    Item item;
    Slot *slots;
    int nslots;
    Package pack;
    char portrait[401], icon[401];
    Digest index_hash;
    int shown;                   /* the costume its fighter's card showed last */
    u8 *face;                    /* its picture, once somebody asked for it */
    int faceless, borrowed, no_card, no_art;
    u8 *card, *art;              /* (art: its whole chara_1, mod_share_art.h) */
    u64 framing_asked;           /* when its tile's framing was asked of the game */
} Mod;
const char *fs_run_folder(void);
static int has_borrowed;
static char root[1024], my_name[33], session[64], scratch[1200];
static Mod mods[MODS];
static volatile LONG nmods = -1, list_again;
static Pick peers[NOTICES];
static SRWLOCK lock = SRWLOCK_INIT;
static HANDLE share_wake;
static int auto_answer = -1;
static volatile LONG heard_n;
static Mod *picked, *hovered;
static u32 sequence, revision;
static Request settled[NOTICES];
static volatile LONG enabled;
static Digest empty_hash, no_hash;   /* not known yet; a folder that cannot be compared or sent (all ones) */
static u32 catalog_epoch;       /* which reading of the mods the index is of */

static u64 now(void) { return GetTickCount64(); }
static void w16(u8 *p, u32 v) { p[0] = (u8)v; p[1] = (u8)(v >> 8); }
static void w32(u8 *p, u32 v) { w16(p, v); w16(p + 2, v >> 16); }
static void w64(u8 *p, u64 v) { w32(p, (u32)v); w32(p + 4, (u32)(v >> 32)); }
static u32 r16(const u8 *p) { return p[0] | (u32)p[1] << 8; }
static u32 r32(const u8 *p) { return r16(p) | r16(p + 2) << 16; }
static u64 r64(const u8 *p) { return r32(p) | (u64)r32(p + 4) << 32; }
static u64 aligned(u64 n) { return (n + BLOCK - 1) / BLOCK * BLOCK; }
static int same(Digest a, Digest b) { return !memcmp(a.b, b.b, sizeof a.b); }
static int matches(Request a, Request b) { return a.ip == b.ip && a.seq == b.seq && same(a.hash, b.hash); }
static void hex_digest(char text[65], Digest hash) {
    for (int i = 0; i < 32; i++) snprintf(text + i * 2, 3, "%02x", hash.b[i]);
}
static Digest from_hex(const char *text) {
    Digest d;
    for (int j = 0; j < 32; j++) {
        char byte[3] = {text[2*j], text[2*j+1], 0};
        d.b[j] = (u8)strtoul(byte, NULL, 16);
    }
    return d;
}
static void head(u8 *p, int type, Request req) {
    p[0] = 'M'; p[1] = 'S'; p[2] = VERSION; p[3] = (u8)type;
    w32(p + 4, req.seq); memcpy(p + 8, req.hash.b, 32);
}
static int digest(const u8 *data, u32 n, Digest *out) {
    return BCryptHash(BCRYPT_SHA256_ALG_HANDLE, NULL, 0, (PUCHAR)data, n, out->b, sizeof out->b) >= 0;
}

/* Only numeric releases are ordered. Missing, equal or ambiguous versions need a choice. */
static int version_parts(const char *v, u32 parts[16]) {
    if (*v == 'v' || *v == 'V') v++;
    for (int i = 0; i < 16; i++) {
        size_t n = strspn(v, "0123456789");
        if (!n || n > 9) return 0;
        parts[i] = (u32)strtoul(v, NULL, 10);
        v += n;
        if (!*v) return 1;
        if (*v++ != '.') return 0;
    }
    return 0;
}
static int compare_versions(const char *a, const char *b) {
    u32 x[16] = {0}, y[16] = {0};
    if (!version_parts(a, x) || !version_parts(b, y)) return 0;
    for (int i = 0; i < 16; i++) if (x[i] != y[i]) return x[i] > y[i] ? 1 : -1;
    return 0;
}

/* ---- names and folders --------------------------------------------------------------------------------------------- */
/* Whether a path from another player's game stays inside the mod's folder and is a mod's file. */
int mod_share_path_ok(const char *s) {
    static const char *const never[] = {".exe", ".bat", ".cmd", ".com", ".scr", ".pif", ".msi", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf",
                                        ".wsh", ".hta", ".lnk", ".url", ".reg", ".dll", ".sys", ".cpl", ".jar", ".py", ".pyw", ".sh", ".inf", ".chm", ".so", ".dylib"};
    static const char *const devices[] = {"con", "prn", "aux", "nul", "com", "lpt"};
    size_t n = strlen(s);
    if (!n || n > 400 || s[0] == '/') return 0;
    for (size_t i = 0; i < n; i++) if ((u8)s[i] < 0x20 || strchr("\\:*?\"<>|", s[i])) return 0;
    for (const char *p = s; ; ) {
        size_t l = strcspn(p, "/");
        if (!l || p[0] == '.' || p[l - 1] == '.' || p[l - 1] == ' ' || p[0] == ' ') return 0;   /* (no "..", nothing hidden, nothing Windows renames) */
        for (int k = 0; k < 6; k++) {
            size_t d = strlen(devices[k]), base = strcspn(p, "./");
            if (!_strnicmp(p, devices[k], d) && (base == d ? k < 4 : base == d + 1 && k >= 4 && p[d] >= '0' && p[d] <= '9')) return 0;
        }
        if (!p[l]) break;
        p += l + 1;
    }
    const char *dot = strrchr(s, '.');
    for (size_t k = 0; dot && k < sizeof never / sizeof *never; k++) if (!_stricmp(dot, never[k])) return 0;
    return 1;
}
static int name_ok(const char *s) { return !strchr(s, '/') && strlen(s) < NAME && mod_share_path_ok(s); }

static int workspace(void) {
    if (scratch[0]) return 1;
    char path[1200];
    snprintf(path, sizeof path, "%s/mods", root);
    CreateDirectoryA(path, NULL);
    snprintf(path, sizeof path, "%s/mods/.incoming", root);
    CreateDirectoryA(path, NULL);
    if (GetFileAttributesA(path) & FILE_ATTRIBUTE_REPARSE_POINT) return 0;
    static u32 counter;
    snprintf(session, sizeof session, "%lx-%llx-%x", GetCurrentProcessId(), (unsigned long long)now(), ++counter);
    snprintf(scratch, sizeof scratch, "%s/%s", path, session);
    if (CreateDirectoryA(scratch, NULL)) return 1;
    scratch[0] = 0;
    return 0;
}
static void tidy(void) {
    if (*scratch && RemoveDirectoryA(scratch)) scratch[0] = 0;
}
static FILE *generated(const char *action, const char *folder, const char *file, char path[1400]) {
    char args[300];
    if (!workspace()) return NULL;
    snprintf(path, 1400, "%s/%s", scratch, file);
    snprintf(args, sizeof args, "%s %s%s%s%s", action, session, folder ? " \"" : "", folder ? folder : "", folder ? "\"" : "");
    if (mods_run_script("mod_share.py", args, 600000, NULL)) return NULL;
    return fopen(path, "rb");
}
static void package_close(Package *p) {
    free(p->manifest); free(p->files);
    memset(p, 0, sizeof *p);
}
/* tools/mod_share.py cosmetic(): what the game never reads, so that a note or a preview is no difference. low: in lower case. */
static int cosmetic(const char *low) {
    static const char *const notes[] = {"readme", "read me", "changelog", "credits", "license", "licence"};
    static const char *const pictures[] = {".md", ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".pdf", ".rtf", ".html", ".htm"};
    const char *base = strrchr(low, '/'), *dot;
    base = base ? base + 1 : low;
    if (!strcmp(base, "thumbs.db") || !strcmp(base, "desktop.ini")) return 1;
    if (base != low) return 0;
    if (!strcmp(low, "info.toml")) return 1;
    dot = strrchr(low, '.');
    for (size_t i = 0; dot && i < sizeof pictures / sizeof *pictures; i++) if (!strcmp(dot, pictures[i])) return 1;
    for (size_t i = 0; (!dot || !strcmp(dot, ".txt")) && i < sizeof notes / sizeof *notes; i++) if (!strncmp(low, notes[i], strlen(notes[i]))) return 1;
    return 0;
}
typedef struct Line { char low[401]; const File *f; } Line;
static int by_path(const void *a, const void *b) { return strcmp(((const Line *)a)->low, ((const Line *)b)->low); }
/* tools/mod_share.py compare_hash(): every byte of every file the game can read, and where it is. */
static int manifest_hash(Package *p) {
    Line *l = malloc(p->count * sizeof *l);
    u8 *b = malloc((size_t)p->manifest_len + 8);
    size_t n = 8;
    int ok = l && b;
    for (u32 i = 0; ok && i < p->count; i++) {
        const char *s = p->files[i].path;
        size_t k = 0;
        for (; s[k]; k++) l[i].low[k] = s[k] >= 'A' && s[k] <= 'Z' ? (char)(s[k] + 32) : s[k];
        l[i].low[k] = 0;
        l[i].f = &p->files[i];
    }
    if (ok) {
        qsort(l, p->count, sizeof *l, by_path);
        memcpy(b, "SSBUMOD1", 8);
        for (u32 i = 0; i < p->count; i++) {
            size_t k = strlen(l[i].low);
            if (i && !strcmp(l[i].low, l[i-1].low)) ok = 0;
            if (cosmetic(l[i].low)) continue;
            w16(b + n, (u32)k); memcpy(b + n + 2, l[i].low, k);
            w64(b + n + 2 + k, l[i].f->size); memcpy(b + n + 10 + k, l[i].f->hash.b, 32);
            n += 42 + k;
        }
        ok = ok && digest(b, (u32)n, &p->hash);
    }
    free(l); free(b);
    return ok;
}
static int parse_manifest(Package *p, const u8 *data, u32 len) {
    if (len < 4 || len > MANIFEST_MOST || !digest(data, len, &p->list)) return 0;
    p->count = r32(data);
    if (!p->count || p->count > (len - 4) / 43) return 0;
    p->files = calloc(p->count, sizeof *p->files);
    if (!p->files) return 0;
    p->manifest_len = len;
    p->total = aligned(len);
    u32 at = 4;
    for (u32 i = 0; i < p->count; i++) {
        File *f = &p->files[i];
        if (len - at < 42) return 0;
        u32 n = r16(data + at);
        if (!n || n > 400 || len - at < n + 42) return 0;
        memcpy(f->path, data + at + 2, n);
        if (strlen(f->path) != n || !mod_share_path_ok(f->path) || (i && strcmp(p->files[i-1].path, f->path) >= 0)) return 0;
        f->size = r64(data + at + 2 + n);
        memcpy(f->hash.b, data + at + 10 + n, 32);
        f->at = p->total;
        if (f->size > SIZE_MOST - p->total) return 0;
        p->total += aligned(f->size);
        at += 42 + n;
    }
    return at == len && manifest_hash(p);
}
static int prepare(Mod *m) {
    if (m->borrowed) {
        m->pack.hash = m->index_hash;
        return !same(m->index_hash, empty_hash);
    }
    /* Recheck on each new selection, not on every retransmitted notice. A moveset
     * can change on disk while we're still in the same room. */
    Package was = m->pack, *p = &m->pack;
    char version[VER];
    memset(p, 0, sizeof *p);
    char path[1400] = "";
    FILE *f = generated("pack", m->item.name, "manifest", path);
    long n = f && !fseek(f, 0, SEEK_END) ? ftell(f) - VER : 0;
    if (n > 0 && (u32)n <= MANIFEST_MOST) p->manifest = malloc((size_t)n);
    int ok = p->manifest && !fseek(f, 0, SEEK_SET) && fread(version, 1, VER, f) == VER && !version[VER - 1] &&
             fread(p->manifest, 1, (size_t)n, f) == (size_t)n &&
             parse_manifest(p, p->manifest, (u32)n);
    if (f) fclose(f);
    if (*path) DeleteFileA(path);
    tidy();
    package_close(&was);
    if (!ok) { package_close(p); SAY("could not hash %s", m->item.name); return 0; }
    AcquireSRWLockExclusive(&lock);
    memcpy(m->item.version, version, VER);
    m->item.size = p->total;
    if (!same(m->index_hash, p->hash)) revision++;
    m->index_hash = p->hash;
    ReleaseSRWLockExclusive(&lock);
    SAY("%s: %u files, SHA-256 %02x%02x%02x%02x...", m->item.name, p->count, p->hash.b[0], p->hash.b[1], p->hash.b[2], p->hash.b[3]);
    return 1;
}
static Mod *mine(Digest hash) {
    for (LONG i = 0; i < nmods; i++) if (mods[i].pack.manifest && same(mods[i].pack.hash, hash)) return &mods[i];
    return NULL;
}
static Mod *counterpart(const Item *item) {
    Mod *by_key = NULL;
    int count = 0;
    for (LONG i = 0; i < nmods; i++) {
        if (mods[i].item.stage != item->stage) continue;
        if (!item->stage && !_stricmp(mods[i].item.name, item->name)) return &mods[i];
        if (same(mods[i].item.key, item->key)) { by_key = &mods[i]; count++; }
    }
    return count == 1 ? by_key : NULL;
}
/* The copy here of what another player picked: the same files under whatever name, else the one with its name or its fighter. */
static Mod *copy_of(const Pick *p) {
    for (LONG i = 0; i < nmods; i++)
        if (mods[i].item.stage == p->item.stage && same(mods[i].index_hash, p->req.hash) && !same(p->req.hash, empty_hash) && !same(p->req.hash, no_hash))
            return &mods[i];
    return counterpart(&p->item);
}
static Pick installed;   /* verified on disk, waiting for mods_are_in() before announcing it */
static void publish_mods(Mod *next, int count);
static int read_mods(void) {
    char path[1400] = "", line[1400];
    FILE *f = generated("catalog", has_borrowed ? "borrowed" : NULL, "catalog", path);
    if (!f) { SAY("could not read movesets"); tidy(); return 0; }
    static Mod next[MODS];
    memset(next, 0, sizeof next);
    int n = 0;
    Mod *m = NULL;
    while (fgets(line, sizeof line, f)) {
        line[strcspn(line, "\r\n")] = 0;
        if (line[0] == 'M') {
            if (n == MODS) break;
            m = NULL;
            char *name = line + 2, *key = strchr(name, '\t');
            if (!key) continue;
            *key++ = 0;
            char *id = strchr(key, '\t');
            if (!id || id - key != 64 || !name_ok(name)) continue;
            char *label = strchr(++id, '\t');
            if (!label) continue;
            char *portrait = strchr(++label, '\t');
            if (!portrait) continue;
            *portrait++ = 0;
            char *icon = strchr(portrait, '\t');
            if (icon) *icon++ = 0;
            m = &next[n++];
            if (has_borrowed) {
                char dir[1400], meta[1500];
                session_borrow_dir(dir, sizeof dir, fs_run_folder(), name);
                snprintf(meta, sizeof meta, "%s/m.dat", dir);
                m->borrowed = GetFileAttributesA(meta) != INVALID_FILE_ATTRIBUTES;
            }
            snprintf(m->item.name, NAME, "%s", name);
            m->item.key = from_hex(key);
            label[-1] = 0;
            m->item.stage = !strcmp(id, "t");
            m->item.ui = strtoull(id, NULL, 16);
            snprintf(m->item.label, LABEL, "%s", *label ? label : name);
            if (icon && *icon && mod_share_path_ok(icon)) snprintf(m->icon, sizeof m->icon, "%s", icon);
            if (*portrait && mod_share_path_ok(portrait)) snprintf(m->portrait, sizeof m->portrait, "%s", portrait);
        } else if (m && line[0] == 'H' && strlen(line) >= 66) {
            m->index_hash = from_hex(line + 2);
            char *version = line[66] == '\t' ? strchr(line + 67, '\t') : NULL;   /* (a session copy's, which no index has) */
            if (version) {
                m->item.size = strtoull(line + 67, NULL, 10);
                snprintf(m->item.version, VER, "%s", version + 1);
            }
        } else if (m && line[0] == 'S') {
            Slot s;
            if (sscanf(line + 2, "%llx\t%llx\t%u", &s.chara, &s.kind, &s.slot) != 3) continue;
            Slot *more = realloc(m->slots, (size_t)(m->nslots + 1) * sizeof *more);
            if (more) { m->slots = more; m->slots[m->nslots++] = s; }
        }
    }
    fclose(f);
    DeleteFileA(path);
    tidy();
    publish_mods(next, n);
    SAY("%d mods available for sharing", n);
    return 1;
}
void mod_share_again(void) { InterlockedExchange(&list_again, 1); }

static void advertise(Mod *m, u32 ip, u32 seq);
static int apart(const char *action, const char *more, char dir[1200], void (*tick)(unsigned ms));
static int plugin_set(const char *s);
static int downloading(void);
#include "mod_share_room.h"

/* A portrait request alone isn't a pick (the grid and the other players
 * request pictures too). Keep slot aliases for mods without a chara_7 id. */
void mod_share_picture(unsigned long long chara, unsigned long long kind, unsigned slot) {
    if (!enabled || !chara) return;
    AcquireSRWLockExclusive(&lock);
    if (room.live && ui_mod(chara, -1) < 0) for (int i = 0; i < nmods; i++) {
        if (mods[i].item.ui) continue;
        for (int k = 0; k < mods[i].nslots; k++) {
            Slot s = mods[i].slots[k];
            if (s.slot == slot && (s.chara == chara || (kind && s.kind == kind))) {
                mods[i].item.ui = chara;
                break;
            }
        }
    }
    for (int i = 0; i < nmods; i++) if (mods[i].item.ui == chara) mods[i].shown = (int)slot;
    ReleaseSRWLockExclusive(&lock);
}

/* ---- questions ------------------------------------------------------------------------------------------------------ */
/* -1 not yet, 0 no, 1 yes, 2 for this session. One at a time, never over a fight (the stage a room's player waits on is none). */
enum { BY_TAKER = 1, BY_OWNER, BY_OLD_ROOM, BY_SESSION };
static int asking;   /* (whose question is up) */
static char sending[200];   /* (the progress of a mod going out) */
static int ask(int by, const char *q, const char *detail) {
    if (auto_answer >= 0) {
        int ans = auto_answer == 2 && by != BY_SESSION ? 1 : auto_answer;
        SAY("%s (%s): %s", q, detail, ans == 2 ? "session" : ans ? "yes" : "no");
        return ans;
    }
    if (asking && asking != by) return -1;
    if (!asking) {
        if (ldn_fight_on() || !(by == BY_SESSION ? menu_ask_share(q, detail) : menu_ask(q, detail))) return -1;
        asking = by;
        SAY("asked: %s (%s)", q, detail);
    }
    int a = menu_ask_answer();
    if (a >= 0) { asking = 0; SAY("answered: %s", a == 2 ? "for this session" : a ? "yes" : "no"); }
    return a;
}
static const char *size_text(u64 n, char *out, size_t cap) {
    if (n >= 1ull << 30) snprintf(out, cap, "%.1f GB", (double)n / (1ull << 30));
    else snprintf(out, cap, "%.0f MB", n < 1 << 20 ? 1.0 : (double)n / (1 << 20));
    return out;
}

/* ---- owner's side ---- */
/* What a mod is sent as (tools/mod_share.py, package): made once somebody may have it, by a thread of its own, and gone with
 * the room or the game. */
enum { Z_NONE, Z_MAKING, Z_READY, Z_FAILED };
enum { ZIPS = 8 };
typedef struct Zip { Digest hash, list; char name[NAME], dir[1200]; HANDLE file; u64 total, used; volatile LONG state; int dead; } Zip;
static Zip zips[ZIPS];
static Zip *zip_of(Digest hash) {
    for (int i = 0; i < ZIPS; i++) if (zips[i].state && same(zips[i].hash, hash)) return &zips[i];
    return NULL;
}
static int apart(const char *action, const char *more, char dir[1200], void (*tick)(unsigned ms)) {
    static volatile LONG counter;
    char id[64], args[400];
    snprintf(id, sizeof id, "%lx-%llx-a%lx", GetCurrentProcessId(), (unsigned long long)now(), InterlockedIncrement(&counter));
    snprintf(dir, 1200, "%s/mods", root);
    CreateDirectoryA(dir, NULL);
    snprintf(dir, 1200, "%s/mods/.incoming", root);
    CreateDirectoryA(dir, NULL);
    if (GetFileAttributesA(dir) & FILE_ATTRIBUTE_REPARSE_POINT) return -1;
    snprintf(dir, 1200, "%s/mods/.incoming/%s", root, id);
    if (!CreateDirectoryA(dir, NULL)) return -1;
    snprintf(args, sizeof args, "%s %s%s", action, id, more);
    return mods_run_script("mod_share.py", args, 1800000, tick);
}
static void zip_drop(Zip *z) {   /* (made, or failed) */
    if (z->file) CloseHandle(z->file);   /* (it goes as it is closed) */
    RemoveDirectoryA(z->dir);
    memset(z, 0, sizeof *z);
}
static DWORD WINAPI zip_worker(void *arg) {
    Zip *z = arg;
    char more[200], path[1300], hash[65];
    hex_digest(hash, z->list);
    snprintf(more, sizeof more, " \"%s\" %s", z->name, hash);
    int ok = !apart("zip", more, z->dir, NULL);
    snprintf(path, sizeof path, "%s/package", z->dir);
    HANDLE f = CreateFileA(path, GENERIC_READ | DELETE, FILE_SHARE_READ | FILE_SHARE_DELETE, NULL, OPEN_EXISTING, FILE_FLAG_DELETE_ON_CLOSE, NULL);
    LARGE_INTEGER n = {0};
    ok = f != INVALID_HANDLE_VALUE && GetFileSizeEx(f, &n) && ok;
    AcquireSRWLockExclusive(&lock);
    z->file = f == INVALID_HANDLE_VALUE ? NULL : f;
    z->total = (u64)n.QuadPart;
    SAY("%s %s: %llu MB", z->name, ok ? "is ready to send" : "could not be packed", (unsigned long long)(z->total >> 20));
    if (z->dead) zip_drop(z);
    else InterlockedExchange(&z->state, ok ? Z_READY : Z_FAILED);
    ReleaseSRWLockExclusive(&lock);
    return 0;
}
static void zips_drop(void) {
    AcquireSRWLockExclusive(&lock);
    for (int i = 0; i < ZIPS; i++) {
        if (zips[i].state == Z_MAKING) zips[i].dead = 1;
        else if (zips[i].state) zip_drop(&zips[i]);
    }
    ReleaseSRWLockExclusive(&lock);
}
/* 1: ready, 0: being made, -1: it can't be sent */
static int sender_ready(Mod *m) {
    AcquireSRWLockExclusive(&lock);
    Zip *z = zip_of(m->pack.hash);
    if (z && z->state != Z_MAKING && !same(z->list, m->pack.list)) { zip_drop(z); z = NULL; }   /* (a note in it is another: its package's list is the old one) */
    if (z) z->dead = 0;
    else {
        for (int i = 0; i < ZIPS && !z; i++) if (!zips[i].state) z = &zips[i];
        if (!z) {   /* (the one nobody took from for the longest) */
            for (int i = 0; i < ZIPS; i++) if (zips[i].state != Z_MAKING && (!z || zips[i].used < z->used)) z = &zips[i];
            if (z) zip_drop(z);
        }
        if (z) {
            z->hash = m->pack.hash;
            z->list = m->pack.list;
            snprintf(z->name, sizeof z->name, "%s", m->item.name);
            z->state = Z_MAKING;
            HANDLE t = CreateThread(NULL, 0, zip_worker, z, 0, NULL);
            if (t) CloseHandle(t);
            else z->state = Z_FAILED;
        }
    }
    if (z) z->used = now();
    int state = z ? z->state : Z_MAKING;
    ReleaseSRWLockExclusive(&lock);
    return state == Z_READY ? 1 : state == Z_FAILED ? -1 : 0;
}
static int package_block(Digest hash, u32 block, u8 out[BLOCK], float *part) {
    Zip *z = zip_of(hash);   /* (this thread alone drops one that is ready) */
    u64 at = (u64)block * BLOCK;
    if (!z || z->state != Z_READY || at >= z->total) return 0;
    OVERLAPPED from = {.Offset = (DWORD)at, .OffsetHigh = (DWORD)(at >> 32)};
    DWORD n = 0;
    memset(out, 0, BLOCK);
    z->used = now();
    *part = (float)((double)(at + BLOCK) / (double)z->total);
    return ReadFile(z->file, out, BLOCK, &n, &from) && n;
}
typedef struct Answer { Request req; int yes; u32 attempt; u64 offer_at, offer_until; } Answer;
/* (one a request: a player may have asked for several, and gets them one after another) */
enum { ANSWERS = 4 * PEERS };
static Answer answers[ANSWERS];
typedef struct Want { Request req; char who[33]; u32 attempt; int session_ok; } Want;
static Want wants[16], pending;
static int nwants;
typedef struct Get { Request req; u32 block; } Get;
#define GETS 8192
static Get gets[GETS];
static u32 get_in, get_out;
static int permission(Request r) {
    for (int i = 0; i < ANSWERS; i++) if (answers[i].req.ip && matches(answers[i].req, r)) return answers[i].yes;
    return -1;
}
static Answer *remember(Request r, int yes) {
    static unsigned over;
    int at = -1;
    for (int i = ANSWERS - 1; i >= 0; i--) {
        if (answers[i].req.ip == r.ip && answers[i].offer_until) answers[i] = (Answer){0};   /* (a copy offered for an earlier pick) */
        if (!answers[i].req.ip) at = i;
    }
    for (int i = 0; i < ANSWERS; i++) if (answers[i].req.ip && matches(answers[i].req, r)) at = i;
    if (at < 0) at = (int)(over++ % ANSWERS);
    answers[at] = (Answer){r, yes};
    return &answers[at];
}
typedef struct PluginGroup { u32 ip, epoch; u64 sent; Mod mod; } PluginGroup;
static PluginGroup groups[PEERS];
static int plugin_set(const char *s) {
    return !strncmp(s,"@plugins_",9) && strlen(s+9)==64 && strspn(s+9,"0123456789abcdef")==64;
}
static int is_plugin_name(const char *s) { return !strncmp(s,"@plugin_",8) || plugin_set(s); }
static int pick_seat;
static void advertise(Mod *m, u32 ip, u32 seq) {
    u8 b[NOTICE] = {0};
    int hover = !ip && !picked, list = ip && !seq;
    int type = list ? (m->item.stage ? M_STAGE : plugin_set(m->item.name) ? M_PLUGINS : M_ITEM) : ip ? M_OFFER : hover ? M_HOVER : M_PICK;
    head(b, type, (Request){ip, seq, hover ? empty_hash : list ? m->index_hash : m->pack.hash});
    memcpy(b + HEAD, my_name, strlen(my_name));
    w64(b + HEAD + 32, m->item.size ? m->item.size : 1);   /* (a pick with none is no pick to them) */
    memcpy(b + HEAD + 40, m->item.key.b, 32);
    memcpy(b + HEAD + 72, m->item.version, VER);
    memcpy(b + HEAD + 72 + VER, m->item.name, NAME);
    memcpy(b + HEAD + 72 + VER + NAME, m->item.label, LABEL);
    w64(b + NOTICE - 10, m->item.ui);
    b[NOTICE - 2] = (u8)pick_seat;
    b[NOTICE - 1] = (u8)(list ? m->icon[0] && !m->faceless : !ip && face_ready);
    if (ip) net_share_send(ip, b, sizeof b);
    else room_send(b, sizeof b);
}
static void picks_look(void) {
    static u64 told, changed;
    u64 t = now();
    char scene[32];
    game_scene(scene);
    AcquireSRWLockExclusive(&lock);
    room.css = !strcmp(scene, "CharaSelectScene");
    room.stage = !strcmp(scene, "StageSelectScene");
    if (!room.stage) room.stage_pad = room.stage_cycle = room.stage_index = 0;
    if (room.fighter >= 0 && !room.css && t > room.frame && t - room.frame > 600) room_change(-1);
    int id = room.fighter, pressed = room.pending, seat = room.seat;
    u32 serial = room.serial;
    ReleaseSRWLockExclusive(&lock);
    Mod *m = id < 0 ? NULL : mods + id;
    if (sequence != serial) {
        sequence = serial; pick_seat = seat;
        picked = NULL; told = 0; changed = t;
        if (hovered != m) { face_ready = 0; hovered = m; }
        if (m && pressed) {
            if (!prepare(m)) { menu_say("Could not check this moveset. Pick another fighter or try again.", 6000); return; }
            picked = m;
            SAY("picked: %s (selection %u)", m->item.name, serial);
        }
    }
    if (!pressed && t - changed < 180) return;
    if (m && !face_ready && m->portrait[0] && !told) face_ready = local_face(m, face_out, NULL);
    if (t - told < 900) return;
    AcquireSRWLockShared(&lock);
    int current = serial == room.serial;
    ReleaseSRWLockShared(&lock);
    if (!current) return;
    if (m) advertise(m, 0, serial);
    else {
        u8 b[HEAD];
        head(b, M_CLEAR, (Request){0, serial});
        room_send(b, HEAD);
    }
    told = t;
}
static void owner_tick(void) {
    u64 t = now();
    for (int i = 0; i < ANSWERS; i++) {
        Answer *a = &answers[i];
        if (!a->req.ip) continue;
        if (!ldn_in_network(a->req.ip) || (a->offer_until && t >= a->offer_until)) { *a = (Answer){0}; continue; }
        if (a->offer_until && t - a->offer_at >= 1000) {
            Mod *m = mine(a->req.hash);
            if (m) advertise(m, a->req.ip, a->req.seq);
            a->offer_at = t;
        }
    }
    AcquireSRWLockExclusive(&lock);
    if (!pending.req.ip && nwants) { pending = wants[0]; memmove(wants, wants + 1, (size_t)--nwants * sizeof *wants); }
    ReleaseSRWLockExclusive(&lock);
    Request r = pending.req;
    if (!r.ip) return;
    int here = ldn_in_network(r.ip);
    Mod *m = mine(r.hash);
    if (!r.seq) for (int i=0;i<PEERS;i++) {
        PluginGroup *group = groups+i;
        if (group->ip==r.ip && group->mod.pack.manifest && same(group->mod.pack.hash,r.hash))
            m = &group->mod;
    }
    if (here && !m && !r.seq) {   /* (asked for from the list: nobody picked it here) */
        for (LONG i = 0; i < nmods && !m; i++) if (!same(r.hash, empty_hash) && same(mods[i].index_hash, r.hash)) m = &mods[i];
        if (m && (!prepare(m) || !same(m->pack.hash, r.hash))) m = NULL;
    }
    if (m && m->borrowed) m = NULL;
    int a = permission(r);
    for (int i = 0; i < ANSWERS; i++) if (matches(answers[i].req, r) && answers[i].attempt &&
        answers[i].attempt != pending.attempt) a = -1;
    if ((asking == BY_OWNER || asking == BY_SESSION) && (!here || !m)) {
        if (menu_ask_answer() < 0) return;
        asking = 0;
    }
    if (here && a < 0 && m && ((m == picked && r.seq == sequence) || !r.seq || asking == BY_OWNER || asking == BY_SESSION)) {
        const char *who = pending.who[0] ? pending.who : "A player";
        char q[200], d[300], s[32];
        int is_plug = is_plugin_name(m->item.name);
        const char *shown = is_plug ? m->item.name + 8 : m->item.name;
        snprintf(q, sizeof q, is_plug ? "%s wants your plugin!" : "%s wants your moveset!", who);
        int part = 0;   /* (they have a copy of it, and get what is not the same in it) */
        AcquireSRWLockShared(&lock);
        Member *to = member(r.ip);
        if (to && m >= mods && m < mods + nmods) part = to->has[(m - mods) / 8] >> (m - mods) % 8 & 1;
        ReleaseSRWLockShared(&lock);
        if (is_plug) snprintf(d, sizeof d, "Send plugin %s (%s)?", shown, size_text(m->item.size, s, sizeof s));
        else if (part) snprintf(d, sizeof d, "Send what is not the same in %s, including its plugins?\nThey have another copy of it.", shown);
        else snprintf(d, sizeof d, "Send %s%s%s (%s), including its plugins?", shown, m->item.version[0] ? " " : "", m->item.version, size_text(m->item.size, s, sizeof s));
        if (m->item.stage) {
            snprintf(q, sizeof q, "%s wants your stage", who);
            snprintf(d, sizeof d, "Send %s (%s) for %s?", shown, size_text(m->item.size, s, sizeof s), m->item.label);
        } else if (plugin_set(m->item.name)) {
            snprintf(q,sizeof q,"%s wants your Skyline plugins",who);
            snprintf(d, sizeof d, "Send %u plugin%s (%s)?\n%s", m->pack.count, m->pack.count == 1 ? "" : "s",
                     size_text(m->item.size, s, sizeof s), m->item.label);
            shown = "Skyline plugins";
        }
        if ((a = ask((!is_plug && pending.session_ok) ? BY_SESSION : BY_OWNER, q, d)) < 0) return;
        remember(r, a)->attempt = pending.attempt;
        if (!a) menu_say(is_plug || m->item.stage ? "Sharing declined." : "Sharing declined. Pick another fighter or try again.", 5000);
        if (a) { snprintf(sending, sizeof sending, "Sending %s to %s", shown, who); menu_progress(sending, "", 0, 4000); }
    }
    u8 p[HEAD + 16];
    int yes = (a == 1 || a == 2) && m && here, ready = yes ? sender_ready(m) : 0;
    head(p, M_ANSWER, r); p[HEAD] = (u8)(ready < 0 ? 2 : yes && a == 2 ? 3 : yes);
    w32(p + HEAD + 1, pending.attempt);
    net_share_send(r.ip, p, HEAD + 5);
    if (yes && ready > 0) {
        /* The offer reached them. Keep serving their download without advertising it again. */
        for (int i = 0; i < ANSWERS; i++) if (matches(answers[i].req, r)) answers[i].offer_until = 0;
        head(p, M_INFO, r);
        w32(p + HEAD, m->pack.manifest_len); w32(p + HEAD + 4, m->pack.count); w64(p + HEAD + 8, zip_of(r.hash)->total);
        net_share_send(r.ip, p, sizeof p);
    }
    pending.req.ip = 0;
}
static u64 sent_at;   /* (a mod's last block went out then; 0: none that matters) */
/* The player who made the room took a mod from here: their game starts again and makes the room anew, and this one, back in
 * its menus by then, goes in again by itself (hle_menu_walk.c). */
static void follow_host(void) {
    static int was;
    static u64 fight_at;
    void menu_walk_start(void);
    int role = ldn_role();
    u64 t = now();
    if (game_fight_on()) fight_at = t;
    if (was == 2 && !role && sent_at) {
        u64 since = sent_at > fight_at ? sent_at : fight_at;
        sent_at = 0;
        if (t - since < 180000) {   /* (their next game takes a minute or more on a slow PC) */
            SAY("the room closed: its player starts the game again with the mod");
            menu_say("The other player's game is putting your mod on.\nBack in their room in a moment...", 15000);
            menu_walk_start();
        }
    }
    was = role;
}
/* The blocks asked for: as fast as they are asked for on a straight way to the player, or on one's own network. Else a lobby's
 * server carries them, and it lets a player send about 400 messages a second: three quarters of that in the menus, half in a
 * match, so the game's own messages keep their room. */
static int serve_tick(void) {
    static double budget;
    static u64 last;
    int sent = 0, previews = 0, arts = 0;
    u64 t = now();
    budget += (double)(t - last) * (game_fight_on() ? 0.2 : 0.3);
    last = t;
    if (budget > 20) budget = 20;
    while (sent < 1024) {
        u8 b[HEAD + 4 + BLOCK];
        u32 ip;
        if (previews < 8 && budget >= 1 && preview_send(b, &ip)) {
            if (ldn_in_network(ip)) net_share_send(ip, b, HEAD + 1 + BLOCK);
            previews++; sent++; budget--;
            continue;
        }
        AcquireSRWLockExclusive(&lock);
        Get g = {0};
        int fast = 0, there = get_out != get_in;
        if (there) {
            g = gets[get_out % GETS];
            fast = net_share_fast(g.req.ip);
            if (fast || budget >= 1) get_out++;
            else there = 0;
        }
        ReleaseSRWLockExclusive(&lock);
        if (!there) {   /* (nothing of a mod to send: the whole pictures) */
            u32 n = arts < 8 ? art_send(b, &ip, budget >= 1) : 0;
            if (!n) break;
            if (ldn_in_network(ip)) net_share_send(ip, b, n);
            arts++; sent++;
            if (!net_share_fast(ip)) budget--;
            continue;
        }
        float part = 0;
        if (permission(g.req) <= 0 || !ldn_in_network(g.req.ip) || !package_block(g.req.hash, g.block, b + HEAD + 4, &part)) continue;
        head(b, M_BLOCK, g.req); w32(b + HEAD, g.block);
        net_share_send(g.req.ip, b, sizeof b);
        sent++;
        if (!fast) budget--;
        sent_at = t;
        static u64 said_at;
        if (t - said_at >= 250) {
            said_at = t;
            menu_progress(sending[0] ? sending : "Sending your mod", "You can keep playing.", part, 2500);
        }
    }
    return sent;
}

/* ---- receiver ---- */
enum { G_NONE, G_NEXT, G_ASK, G_OFFER, G_WAIT, G_TAKE };   /* (G_NEXT: its turn came, its copy here is looked for) */
static struct {
    int state;
    Pick pick;
    Mod *local;
    Digest previous;
    int order, planned, alternate;
    char name[NAME], part[1400];
    char own[NAME];                          /* the copy here that is turned off */
    enum { OFF_NONE, OFF_SAME, OFF_DIFFERS } off;
    Package own_files;                       /* what is the same in it need not be sent */
    u32 manifest_len, count, blocks, limit, next, got, reused;
    u64 total, asked_at, heard, sent_at;
    int answer, info, temporary;
    u32 attempt;                             /* the number this request goes by: its answer names it */
    HANDLE file, map;
    u8 *data, *have;                         /* 1 asked for, 2 present */
    struct { u32 block; u64 at; } *fly;
    int nfly;
    double window, rtt, least, least_new;    /* least: the way's own time, with nothing waiting on it */
    u64 least_at;
    u64 cut_at, said_at, said_got, began;
} get;
#define FLY 2048
static int downloading(void) { return get.state == G_WAIT || get.state == G_TAKE; }
static u32 attempts;
static u32 attempt_next(void) { if (!++attempts) attempts++; return attempts; }   /* (lock held) */

/* What was asked for while another one is on its way: one after another. Their players are asked at once, so that what they
 * allow is packed by the time its turn comes. */
typedef struct Queued { Pick pick; u32 attempt; u64 asked_at; int answer; } Queued;   /* (answer: get.answer's) */
enum { QUEUE = 16 };
static Queued queue[QUEUE];   /* (lock) */
static int nqueue;
static int queued(Digest hash) {
    for (int i = 0; i < nqueue; i++) if (same(queue[i].pick.req.hash, hash)) return i;
    return -1;
}
static void queue_drop(int i) { memmove(queue + i, queue + i + 1, (size_t)(--nqueue - i) * sizeof *queue); }
int mod_share_more(void) { return nqueue > 0; }   /* (hle_swap.c) */
static const char *shown_name(const Item *m) { return m->label[0] && !m->stage ? m->label : m->name; }
static int extras_idle(void) { return get.state == G_NONE && !nqueue && !swap_on() && same(room.want, empty_hash); }   /* (lock held) */
/* (lock held) What A does on one of the others' fighters while another is on its way, in place of that one's progress. */
static int extra_busy(const Extra *e, char *out, size_t n) {
    if (extras_idle() || same(room.want, e->pick.req.hash)) return 0;
    const char *what = shown_name(&e->pick.item);
    if (get.state != G_NONE && same(get.pick.req.hash, e->pick.req.hash)) return 0;   /* (its progress says it) */
    snprintf(out, n, queued(e->pick.req.hash) >= 0 ? "%s is on the list  A: take it off" : "You don't have %s  A: add it to the list", what);
    return 1;
}
/* (the pad's thread, lock held) A on one of the others' fighters, Minus on a stage of theirs. */
static void extra_pressed(const Extra *e, u64 t) {
    Digest hash = e->pick.req.hash;
    const char *what = shown_name(&e->pick.item);
    int i = queued(hash);
    if (!e->named) return;
    if (landed(e)) { room.reopen = 1; return; }
    if (same(room.want, hash)) return;   /* (pressed again before the question came up) */
    if (extras_idle()) { room.want = hash; return; }
    if (get.state != G_NONE && same(get.pick.req.hash, hash)) snprintf(room.note, sizeof room.note, "%s is the one on its way", what);
    else if (i >= 0) {
        queue_drop(i);
        snprintf(room.note, sizeof room.note, "%s is off the list again", what);
    } else if (nqueue == QUEUE) snprintf(room.note, sizeof room.note, "The list is full: wait until one is done");
    else {
        queue[nqueue++] = (Queued){.pick = e->pick, .attempt = attempt_next(), .answer = -1};
        if (nqueue == 1) snprintf(room.note, sizeof room.note, "%s comes next, after the one on its way", what);
        else snprintf(room.note, sizeof room.note, "%s is on the list: %d before it", what, nqueue);
    }
    room.note_until = t + 4000;
}

static void unmap(void) {
    AcquireSRWLockExclusive(&lock);
    if (get.data) UnmapViewOfFile(get.data);
    if (get.map) CloseHandle(get.map);
    if (get.file && get.file != INVALID_HANDLE_VALUE) CloseHandle(get.file);
    get.data = NULL; get.map = get.file = NULL;
    ReleaseSRWLockExclusive(&lock);
}
static void get_close(void) {
    unmap();
    package_close(&get.own_files);
    if (get.part[0]) DeleteFileA(get.part);
    tidy();
    AcquireSRWLockExclusive(&lock);
    /* A pressed during the prompt or download must not request it again
     * as soon as the installer returns, even on a failed install. */
    if (same(room.want, get.pick.req.hash)) room.want = empty_hash;
    free(get.have); free(get.fly);
    memset(&get, 0, sizeof get);
    get.answer = -1;
    ReleaseSRWLockExclusive(&lock);
}
static void get_fail(const char *why) {
    char t[300];
    snprintf(t, sizeof t, "%s: %s", plugin_set(get.name) ? "Skyline plugins" : get.name, why);
    SAY("%s", t);
    menu_progress(NULL, NULL, 0, 0);
    menu_say(t, 8000);
    get_close();
}
static int get_open(void) {
    if (get.pick.item.size > SIZE_MOST || get.total % BLOCK || get.manifest_len > MANIFEST_MOST || get.manifest_len < 4 ||
        !get.count || get.count > get.manifest_len / 43 || get.total < get.manifest_len + 8ull * get.count ||
        get.total > get.pick.item.size + aligned(8ull * get.count) || !workspace()) return 0;
    ULARGE_INTEGER room;
    if (GetDiskFreeSpaceExA(scratch, &room, NULL, NULL) && room.QuadPart < get.total + get.pick.item.size + (1ull << 30)) return 0;
    if (get.temporary) {
        const char *run = fs_run_folder();
        char args[100];
        snprintf(args,sizeof args,"session %s",session);
        if (!run || mods_run_script("mod_share.py",args,30000,NULL)) return 0;
        snprintf(get.part,sizeof get.part,"%s/borrowed/t_%s.dat",run,session);
        DWORD attrs = GetFileAttributesA(get.part);
        if (attrs == INVALID_FILE_ATTRIBUTES || (attrs & FILE_ATTRIBUTE_REPARSE_POINT)) return 0;
    } else snprintf(get.part, sizeof get.part, "%s/data.part", scratch);
    get.file = CreateFileA(get.part, GENERIC_READ | GENERIC_WRITE, 0, NULL,
                           get.temporary ? OPEN_EXISTING : CREATE_NEW, FILE_ATTRIBUTE_NORMAL, NULL);
    LARGE_INTEGER end = {.QuadPart = (long long)get.total};
    if (get.file == INVALID_HANDLE_VALUE || !SetFilePointerEx(get.file, end, NULL, FILE_BEGIN) || !SetEndOfFile(get.file)) return 0;
    get.map = CreateFileMappingA(get.file, NULL, PAGE_READWRITE, 0, 0, NULL);
    u8 *data = get.map ? MapViewOfFile(get.map, FILE_MAP_ALL_ACCESS, 0, 0, 0) : NULL;
    get.blocks = (u32)(get.total / BLOCK);
    get.limit = (u32)(aligned(get.manifest_len + 8ull * get.count) / BLOCK);
    get.fly = malloc(FLY * sizeof *get.fly);
    get.window = 32;
    get.rtt = 100;
    get.least = get.least_new = 1e9;
    get.least_at = now();
    get.began = get.heard = get.said_at = now();
    AcquireSRWLockExclusive(&lock);
    get.have = calloc(get.blocks, 1);
    get.data = data;
    ReleaseSRWLockExclusive(&lock);
    return data && get.have && get.fly;
}
/* The first requests get just the manifest and how many bytes each file takes in the package. The files that are the same in
 * the copy here are not asked for (the installer takes them from it, and checks every digest again); then the request window
 * opens over the rest. */
static int plan_files(void) {
    Package p = {0};
    u64 hdr_len = (u64)get.manifest_len + 8ull * get.count;
    u8 *dec = NULL;
    const u8 *hdr = get.data;
    if (get.temporary) {
        dec = malloc((size_t)hdr_len);
        if (!dec) return 0;
        memcpy(dec, get.data, (size_t)hdr_len);
        if (!session_crypt_xor(dec, hdr_len, 0)) { free(dec); return 0; }
        hdr = dec;
    }
    const u8 *packed = hdr + get.manifest_len;
    int ok = parse_manifest(&p, hdr, get.manifest_len) && same(p.hash, get.pick.req.hash) && p.total == get.pick.item.size && p.count == get.count;
    u64 at = aligned(hdr_len);
    for (u32 i = 0; ok && i < p.count; i++) {
        u64 n = r64(packed + 8ull * i);
        if (n > p.files[i].size || n > get.total - at) { ok = 0; break; }
        p.files[i].at = at;
        at += aligned(n);
        ok = at <= get.total;
    }
    if (!ok || at != get.total) { free(dec); package_close(&p); return 0; }
    Package *old = get.local && !get.local->borrowed ? &get.local->pack : get.own_files.count ? &get.own_files : NULL;
    u32 reused = 0;
    for (u32 i = 0, j = 0; old && i < p.count; i++) {
        File *f = &p.files[i];
        while (j < old->count && strcmp(old->files[j].path, f->path) < 0) j++;
        if (j == old->count || strcmp(old->files[j].path, f->path) || f->size != old->files[j].size || !same(f->hash, old->files[j].hash)) continue;
        u32 blocks = (u32)(aligned(r64(packed + 8ull * i)) / BLOCK);
        memset(get.have + f->at / BLOCK, 2, blocks);
        get.reused += blocks;
        reused++;
    }
    free(dec);
    get.got += get.reused;
    get.said_got = get.got;
    get.heard = get.said_at = now();
    AcquireSRWLockExclusive(&lock);
    get.limit = get.blocks;
    ReleaseSRWLockExclusive(&lock);
    SAY("%s: %u of %u files reused, %u blocks to receive", get.name, reused, p.count, get.blocks - get.got);
    package_close(&p);
    return 1;
}
static const char *display_name(const char *s) {
    return plugin_set(s) ? "Skyline plugins" : is_plugin_name(s) ? s+8 : s;
}

/* Build a single manifest of exactly the plugins missing or different at this
 * peer. The order of standalone plugins matches catalog()'s sorted filenames.
 * A conflicting version goes from host to guest, never in both directions. */
static void plugin_line(const char *name, const char *what, Digest here, Digest there) {
    char a[65], b[65];
    hex_digest(a, here); hex_digest(b, there);
    SAY("plugin %s: %s (here %.16s, there %.16s)", name, what, a, same(there, empty_hash) ? "none" : b);
}
static void plugin_diff_tick(void) {
    if (get.state != G_NONE || asking || game_fight_on() || swap_on() || list_again) return;
    for (int i=0;i<PEERS;i++) {
        Member *m = members+i;
        Digest mask = {0}, theirs[256] = {0};
        int ready = 1, k = 0, which[256], missing = 0, other = 0;
        u32 ip;
        AcquireSRWLockShared(&lock);
        ip = m->ip;
        if (!ip || !m->complete) ready = 0;
        for (int j=0; ready && j<nmods; j++) {
            if (strncmp(mods[j].item.name,"@plugin_",8)) continue;
            int has = (m->has[j/8] >> (j%8)) & 1;
            if (same(mods[j].index_hash,empty_hash) || (has && same(m->files[j],empty_hash))) ready = 0;
            else if (!same(mods[j].index_hash,no_hash) && (!has ||
                     (ldn_role()==1 && !same(m->files[j],mods[j].index_hash) && !same(m->files[j],no_hash)))) {
                mask.b[31-k/8] |= 1u << (k%8);
                which[missing + other] = j;
                theirs[missing + other] = has ? m->files[j] : empty_hash;
                if (has) other++;
                else missing++;
            }
            k++;
        }
        ReleaseSRWLockShared(&lock);
        if (!ready || same(mask,empty_hash)) continue;
        PluginGroup *group = groups+i;
        Mod *out = &group->mod;
        if (group->ip != ip || !same(mask,out->item.key) || group->epoch != catalog_epoch ||
            (!out->pack.manifest && now() - group->sent >= 10000)) {
            package_close(&out->pack);
            *group = (PluginGroup){.ip=ip,.epoch=catalog_epoch};
            out->item.key = mask;
            memcpy(out->item.name,"@plugins_",9);
            hex_digest(out->item.name+9,mask);
            if (!prepare(out)) { group->sent = now(); continue; }
            snprintf(out->item.version,VER,"%d+%d",missing,other);   /* (they lack these; theirs are other files) */
            for (int j=0;j<missing+other;j++)
                plugin_line(mods[which[j]].item.name+8, same(theirs[j],empty_hash) ? "the other player has none" : "the other player's is another file", mods[which[j]].index_hash, theirs[j]);
            size_t used = 0;
            for (u32 j=0;j<out->pack.count;j++) {
                const char *file = out->pack.files[j].path;
                size_t n = strlen(file);
                if (n>4) n-=4;
                if (used+n+6 >= LABEL) { snprintf(out->item.label+used,LABEL-used,"..."); break; }
                used += snprintf(out->item.label+used,LABEL-used,"%s%.*s",j?", ":"",(int)n,file);
            }
        }
        if (out->pack.manifest && now()-group->sent >= 1500) {
            advertise(out,ip,0);
            group->sent = now();
        }
    }
    AcquireSRWLockExclusive(&lock);
    for (int i=0;i<PEERS;i++) {
        Member *m = members+i;
        Pick *offer = &m->plugin_offer;
        if (!m->ip || offer->req.ip != m->ip || same(offer->req.hash,m->plugin_seen) ||
            now()-offer->heard>5000) continue;
        get.pick = *offer;
        snprintf(get.name,NAME,"%s",offer->item.name);
        get.state = G_ASK;
        m->plugin_seen = offer->req.hash;
        break;
    }
    ReleaseSRWLockExclusive(&lock);
}
/* ---- what the next game takes over (tools/mod_share.py handoff, adopt) ---- */
static char carry_name[NAME];   /* (the session copy another game gets ready with) */
static int carries;   /* (the list for it is written: 1 with all there are now, 2 with one in the place of another) */
static void carry_file(const char *name, char path[1400]) { snprintf(path, 1400, "%s/borrowed/%s", fs_run_folder(), name); }
static void carry_drop(void) {
    char path[1400];
    if (!carries) return;
    carry_file("handoff.json", path);
    DeleteFileA(path);
    carries = 0;
}
/* (hle_swap.c, before a game is started in this one's place; 0 after it was) The session copies go along. */
void mod_share_carry(int on) {
    char path[1400], args[100], id[20];
    if (on && carries != 2 && has_borrowed) {
        snprintf(args, sizeof args, "handoff %lx-0", GetCurrentProcessId());
        carries = !mods_run_script("mod_share.py", args, 60000, NULL);
    }
    if (on && carries) {
        carry_file("taken", path);   /* (a game before that did not get there) */
        DeleteFileA(path);
    }
    snprintf(id, sizeof id, "%lu", GetCurrentProcessId());
    SetEnvironmentVariableA("SSBU_SESSION_FROM", on && carries ? id : NULL);
}
/* A session copy could not be put on by another game: this one goes on, with what it has. */
void mod_share_carry_failed(void) {
    char args[300];
    carry_drop();
    if (!carry_name[0]) return;
    snprintf(args, sizeof args, "discard %lx-0 \"%s\" n_", GetCurrentProcessId(), carry_name);
    mods_run_script("mod_share.py", args, 30000, NULL);
    snprintf(args, sizeof args, "%s: this moveset cannot be loaded for this session. Your own copy stays on.", carry_name);
    carry_name[0] = 0;
    SAY("%s", args);
    menu_say(args, 10000);
}
/* The session copies the game before handed over: added as soon as this one can take them, before it goes back to the room
 * (hle_menu_walk.c waits), and before it says it is ready when it waits behind the other (hle_swap.c). */
static char session_names[16384];
static volatile LONG session_on, session_made;
int mod_share_session_on(void) { return session_on != 0; }
void mod_share_session_made(void) { InterlockedExchange(&session_made, 1); }   /* (hle_open_add.c: the long part is done) */
int mod_share_session_making(void) { return session_on && !session_made; }
static DWORD WINAPI session_thread(void *unused) {
    (void)unused;
    SetThreadDescription(GetCurrentThread(), L"mod share: session copies");
    u64 t0 = now();
    while (now() - t0 < 300000 && !open_add_ready()) Sleep(50);
    int failed = 0;
    for (const char *s = session_names; *s;) {
        char name[NAME], t[300], args[300];
        size_t l = strcspn(s, "\n");
        snprintf(name, sizeof name, "%.*s", (int)l, s);
        s += l + (s[l] == '\n');
        if (!*name) continue;
        if (swap_borrow(name)) {
            has_borrowed = 1;
            SAY("%s is in this game, for this session", name);
            continue;
        }
        failed = 1;
        snprintf(args, sizeof args, "discard %lx-0 \"%s\"", GetCurrentProcessId(), name);
        mods_run_script("mod_share.py", args, 30000, NULL);
        snprintf(t, sizeof t, "%s: this moveset cannot be loaded for this session.", name);
        SAY("%s", t);
        if (swap_waiting()) { swap_failed(t); break; }   /* (the game before goes on) */
        menu_say(t, 10000);
    }
    menu_progress(NULL, NULL, 0, 0);
    mod_share_again();
    InterlockedExchange(&session_made, 1);
    if (!failed || !swap_waiting()) InterlockedExchange(&session_on, 0);
    return 0;
}
void mod_share_session(const char *names) {   /* (hle_mod_switch.c, as the game starts) */
    if (!root[0] || !*names) return;
    snprintf(session_names, sizeof session_names, "%s", names);
    InterlockedExchange(&session_on, 1);
    HANDLE t = CreateThread(NULL, 0, session_thread, NULL, 0, NULL);
    if (t) CloseHandle(t);
    else InterlockedExchange(&session_on, 0);
}

static int get_script(const char *args) {   /* (1: done; 0: said why not, and closed) */
    if (!mods_run_script("mod_share.py", args, 600000, NULL)) return 1;
    char path[1400], reason[220] = "";
    snprintf(path, sizeof path, "%s/failure", scratch);
    FILE *failure = fopen(path, "rb");
    if (failure) {
        fgets(reason, sizeof reason, failure);
        fclose(failure);
        DeleteFileA(path);
    }
    get_fail(*reason ? reason : "installer stopped. Check build/play.log and update the sharing tools");
    return 0;
}
/* Another copy of it ran here for the session, and is not to go along: the one installed now is the one to play. */
static void leave_session_copy(const char *name) {
    char args[520];
    if (!get.local || !get.local->borrowed) return;
    snprintf(args, sizeof args, "handoff %s \"%s\" \"%s\" 0", session, name, get.local->item.name);
    if (!mods_run_script("mod_share.py", args, 60000, NULL)) carries = 2;
}
/* On the disk as it is to be: into this game, or the next one. session: nothing is installed, so only the next one can have it. */
static void game_gets_it(const char *shown, int for_session) {
    char t[300];
    const char *stay = getenv("SSBU_SHARE_STAY");
    int role = ldn_role();
    const char *back = role == 1 ? "host" : "join";
    swap_name(shown, 0.18f);
    if (!(stay && *stay == '1') && (for_session ? swap_session(back) : swap_begin(back))) {   /* (hle_swap.c: the game with it gets ready behind this one) */
        snprintf(t, sizeof t, "%s is here. Getting it ready", shown);
        SAY("%s", t);
        return;
    }
    snprintf(t, sizeof t, "%s is ready. Back in the room in a moment...", shown);
    SAY("%s", t);
    menu_say(t, 6000);
    if (stay && *stay == '1') { mod_share_again(); return; }
    for (int i = 0; i < 40; i++) { serve_tick(); Sleep(50); }
    while (ldn_fight_on()) Sleep(200);
    SetEnvironmentVariableA("SSBU_SHARE_RETURN", back);   /* (hle_menu_walk.c; from the menus too: only a player in a room says what they picked) */
    mod_share_carry(1);
    settings_restart();
}
/* The copy here that is turned off is the very same: on, with nothing downloaded. */
static void get_enable(void) {
    char args[300], t[200], name[NAME];
    snprintf(name, sizeof name, "%s", get.own);
    if (!workspace()) { get_fail("no folder to work in"); return; }
    snprintf(args, sizeof args, "enable %s \"%s\"", session, name);
    snprintf(t, sizeof t, "Turning on %s", name);
    menu_progress(t, "Nothing to download.", 0.12f, 60000);
    if (!get_script(args)) return;
    SAY("%s is the same as theirs: turned on", name);
    installed = get.pick;
    snprintf(installed.item.name, NAME, "%s", name);
    leave_session_copy(name);
    get_close();
    game_gets_it(name, 0);
}
static void get_done(void) {
    char args[700], t[300], expected[65], previous[65] = "new", folder[NAME];
    int over = get.local && !get.local->borrowed;   /* (in the place of a copy of the player's that runs) */
    snprintf(folder, sizeof folder, "%s", over && !get.temporary ? get.local->item.name : get.name);
    const char *shown = display_name(folder);
    hex_digest(expected, get.pick.req.hash);
    if (over) hex_digest(previous, get.previous);
    else if (get.temporary && get.local) snprintf(previous, sizeof previous, "borrowed");
    else if (get.temporary && get.own_files.count) hex_digest(previous, get.own_files.hash);
    else if (!get.temporary && get.off == OFF_DIFFERS) snprintf(previous, sizeof previous, "off");
    unmap();
    snprintf(args, sizeof args, "%s %s \"%s\" %u %s %s \"%s\"", get.temporary ? "borrow" : "install", session, folder, get.manifest_len, expected, previous, get.pick.item.version);
    if (get.temporary && (over || get.own_files.count)) snprintf(args + strlen(args), sizeof args - strlen(args), " \"%s\"", over ? get.local->item.name : get.own);
    if (get.pick.item.stage && !get.temporary) {
        char key[65];
        hex_digest(key, get.pick.item.key);
        snprintf(args, sizeof args, "install-stage %s \"%s\" %u %s %s \"%s\" %s", session, folder,
                 get.manifest_len, expected, previous, get.pick.item.version, key);
    }
    snprintf(t, sizeof t, "Installing %s", shown);
    menu_progress(t, get.pick.item.stage ? "Checking stage files..." : is_plugin_name(folder) ? "Checking plugin..." : "Checking files and plugins...", 0.12f, 60000);
    if (!get_script(args)) return;
    if (get.temporary) {
        if (!get.local && swap_borrow(folder)) {
            has_borrowed = 1;
            installed = get.pick;
            get_close();
            mod_share_again();
            menu_progress(NULL,NULL,0,0);
            menu_say("Ready for this session only.",6000);
            if (!nqueue) select_again();   /* (once for all that are on the list) */
            return;
        }
        /* The copy that runs here, or a mod on the same costume, can't be taken out of this game: the next one has theirs,
         * and the player's own comes back once it is closed. */
        snprintf(args, sizeof args, "handoff %s \"%s\" \"%s\"", session, folder, get.local ? get.local->item.name : "");
        if (mods_run_script("mod_share.py", args, 120000, NULL)) {
            snprintf(args, sizeof args, "discard %s \"%s\" %s", session, folder, get.local && get.local->borrowed ? "n_" : "b_");
            mods_run_script("mod_share.py",args,30000,NULL);
            get_fail("this moveset cannot be loaded for this session");
            return;
        }
        carries = 2;
        snprintf(carry_name, sizeof carry_name, "%s", folder);
        SAY("%s takes the place of the copy here, for this session", folder);
        get_close();
        game_gets_it(folder, 1);
        return;
    }
    SAY("%s verified and installed", shown);
    installed = get.pick;
    snprintf(installed.item.name, NAME, "%s", folder);
    leave_session_copy(folder);
    if (get.local) {
        if (get.local == picked) picked = NULL;
        package_close(&get.local->pack);
    }
    get_close();
    game_gets_it(shown, 0);
}
static void get_ask_blocks(void) {
    for (int round = 0; round < 4; round++) {
        u8 p[HEAD + 2 + 4 * 256];
        u32 want[256];
        int n = 0, lost = 0, more = 0;
        AcquireSRWLockExclusive(&lock);
        u64 t = now(), wait = (u64)(get.rtt * 4 < 250 ? 250 : get.rtt * 4);
        int k = 0;
        for (int i = 0; i < get.nfly; i++) {
            if (get.have[get.fly[i].block] == 2) continue;
            if (t - get.fly[i].at > wait) {
                lost++;
                if (n < 256) { want[n++] = get.fly[i].block; get.fly[i].at = t; }
            }
            get.fly[k++] = get.fly[i];
        }
        get.nfly = k;
        /* (a few at a time: a request a block would be as many messages as the blocks themselves) */
        double step = get.window > 64 ? get.window / 8 : 8;
        if (!lost && k && get.window - k < step && t - get.sent_at < 15) { ReleaseSRWLockExclusive(&lock); return; }
        if (lost && t - get.cut_at > wait) { get.window = get.window * 0.7 < 16 ? 16 : get.window * 0.7; get.cut_at = t; }
        while (n < 256 && get.nfly < (int)get.window && get.nfly < FLY && get.next < get.limit) {
            if (get.have[get.next] == 2) { get.next++; continue; }
            get.have[get.next] = 1;
            get.fly[get.nfly].block = get.next; get.fly[get.nfly++].at = t;
            want[n++] = get.next++;
        }
        more = n == 256 && get.nfly < (int)get.window && get.nfly < FLY && get.next < get.limit;
        ReleaseSRWLockExclusive(&lock);
        if (!n) return;
        get.sent_at = t;
        head(p, M_GET, get.pick.req); w16(p + HEAD, (u32)n);
        for (int i = 0; i < n; i++) w32(p + HEAD + 2 + 4 * i, want[i]);
        net_share_send(get.pick.req.ip, p, (u32)(HEAD + 2 + 4 * n));
        if (!more) return;
    }
}
/* Whether a copy is here that is turned off, and the same. (A mod that is off is not in the list: it was asked for, sent
 * whole, and only then refused.) */
static void look_for_own(void) {
    char args[500], path[1400], key[65], hash[65], line[200] = "";
    get.off = OFF_NONE;
    if ((get.local && !get.local->borrowed) || is_plugin_name(get.name) || !workspace()) return;
    hex_digest(key, get.pick.item.key); hex_digest(hash, get.pick.req.hash);
    snprintf(args, sizeof args, "have %s %s %s \"%s\"", session, hash, key, get.name);
    snprintf(path, sizeof path, "%s/have", scratch);
    FILE *f = mods_run_script("mod_share.py", args, 600000, NULL) ? NULL : fopen(path, "rb");
    if (f) {
        if (!fgets(line, sizeof line, f)) line[0] = 0;
        fclose(f);
        DeleteFileA(path);
    }
    char *own = strchr(line, '\t');
    if (own && name_ok(own + 1)) {
        *own++ = 0;
        snprintf(get.own, sizeof get.own, "%s", own);
        get.off = !strcmp(line, "same") ? OFF_SAME : OFF_DIFFERS;
        if (get.off == OFF_DIFFERS && !get.local) {
            u8 *data = NULL;
            snprintf(path, sizeof path, "%s/own", scratch);
            f = fopen(path, "rb");
            long n = f && !fseek(f, 0, SEEK_END) ? ftell(f) : 0;
            if (n > 0 && (u32)n <= MANIFEST_MOST && (data = malloc((size_t)n)) && !fseek(f, 0, SEEK_SET) && fread(data, 1, (size_t)n, f) == (size_t)n &&
                parse_manifest(&get.own_files, data, (u32)n)) get.own_files.manifest = data;
            else { free(data); package_close(&get.own_files); }
            if (f) fclose(f);
        }
        SAY("%s is here, turned off: %s", get.own, get.off == OFF_SAME ? "the same files" : "other files");
    }
    snprintf(path, sizeof path, "%s/own", scratch);
    DeleteFileA(path);
    tidy();
}
/* What was asked for from the list (an extra fighter, a stage) is the next one to get. 0: it is here by now. */
static int get_wanted(const Pick *p) {
    get.pick = *p;
    get.local = copy_of(p);
    snprintf(get.name, NAME, "%s", p->item.name);
    if (get.local && same(get.local->index_hash, p->req.hash)) { get_close(); return 0; }
    if (get.local) {
        if (!prepare(get.local)) { menu_say("Could not verify your copy. No changes made.", 7000); get_close(); return 0; }
        get.previous = get.local->pack.hash;
        get.order = compare_versions(get.local->item.version, get.pick.item.version);
        get.alternate = 1;   /* (theirs was asked for: ours is not on offer) */
    }
    look_for_own();
    return 1;
}
static void want_send(Request r, u32 number, int fighter) {
    u8 p[HEAD + 37];
    head(p, M_WANT, r);
    memcpy(p + HEAD, my_name, 32);
    w32(p + HEAD + 32, number);
    p[HEAD + 36] = 1;   /* (it may be for this session only) */
    net_share_send(r.ip, p, HEAD + 36 + fighter);
}
/* (not asked) what this request is for, from here on */
static void get_wait(u64 t, int answer) {
    AcquireSRWLockExclusive(&lock);
    if (!get.attempt) get.attempt = attempt_next();
    get.state = G_WAIT; get.asked_at = 0; get.began = t;
    get.answer = answer;
    ReleaseSRWLockExclusive(&lock);
}
/* Those on the list: asked of their players now, and the first one's turn once nothing else is on its way. 1: it began. */
static int queue_tick(int may_begin) {
    u64 t = now();
    for (int i = 0; i < nqueue; i++) {
        char text[300] = "";
        Request ask_for = {0};
        u32 number = 0;
        AcquireSRWLockExclusive(&lock);
        if (i < nqueue) {
            Queued *q = queue + i;
            int gone = !ldn_in_network(q->pick.req.ip);
            if (gone || !q->answer || q->answer == 2) {
                snprintf(text, sizeof text, gone ? "%s: %s left the room" : !q->answer ? "%s: %s declined" : "%s: %s's game could not send it",
                         shown_name(&q->pick.item), q->pick.who);
                queue_drop(i--);
            } else if (q->answer < 0 && t - q->asked_at >= 1000 && !copy_of(&q->pick)) {   /* (in the place of a copy here: asked about first) */
                q->asked_at = t;
                ask_for = q->pick.req;
                number = q->attempt;
            }
        }
        ReleaseSRWLockExclusive(&lock);
        if (*text) { SAY("%s", text); menu_say(text, 6000); }
        if (number) want_send(ask_for, number, 1);
    }
    if (!may_begin) return 0;
    Queued next = {0};
    AcquireSRWLockExclusive(&lock);
    if (nqueue) {
        int i = 0;
        while (i < nqueue && copy_of(&queue[i].pick)) i++;   /* (one in the place of a copy here can take another game, which doesn't know the list: last) */
        if (i == nqueue) i = 0;
        next = queue[i]; get.pick = next.pick; get.state = G_NEXT;   /* (its tile says it is on its way) */
        queue_drop(i);
    }
    ReleaseSRWLockExclusive(&lock);
    if (!next.attempt || !get_wanted(&next.pick)) return 0;
    SAY("next on the list: %s, %d after it", get.name, nqueue);
    get.attempt = next.attempt;
    if (get.local || get.off == OFF_SAME || !mods_tools_ready()) get.state = G_ASK;   /* (A there said yes to what is not here) */
    else get_wait(t, next.answer);
    return 1;
}
/* The non-picker chooses on a tie. If both picked the same moveset at once, only
 * one side asks, to avoid exchanging copies in opposite directions. */
static int consider_want(void) {
    AcquireSRWLockExclusive(&lock);
    Extra *e = extra_of(0, room.want);
    Pick p = {0};
    if (e && e->named && !e->gone) p = e->pick;
    room.want = empty_hash;
    ReleaseSRWLockExclusive(&lock);
    if (!p.req.ip) return 0;
    if (get_wanted(&p)) get.state = G_ASK;
    return 1;
}
static void consider_pick(void) {
    if (consider_want()) return;
    Pick choice = {0};
    u64 t = now();
    u32 ip = net_local_ip();
    int index = -1;
    AcquireSRWLockExclusive(&lock);
    if (room.retry) {
        int i = room.retry - 1;
        room.retry = 0;
        if (!peers[i].hover) settled[i] = (Request){0};
    }
    for (int i = 0; i < NOTICES; i++) {
        Pick *p = &peers[i];
        if (!p->req.ip || p->hover || (t > p->heard && t - p->heard > 5000) || matches(settled[i], p->req)) continue;
        if (p->offered && (!picked || p->req.seq != sequence || copy_of(p) != picked)) continue;
        if (indexing && !copy_of(p)) continue;   /* (it may be here under another name: known once all are compared) */
        choice = *p;
        index = i;
        break;
    }
    ReleaseSRWLockExclusive(&lock);
    if (index < 0) return;
    settled[index] = choice.req;
    if (!ldn_in_network(choice.req.ip)) return;
    Mod *local = copy_of(&choice);
    if (local && local != picked && !prepare(local)) { menu_say("Could not verify your copy. No changes made.", 7000); return; }
    if (local && same(local->pack.hash, choice.req.hash)) {
        AcquireSRWLockExclusive(&lock);
        Member *m = member(choice.req.ip);
        if (m && !choice.offered) {
            m->matched = choice.req;
            member_has(m, (int)(local - mods), choice.req.hash);
            m->face_asked = 0;
        }
        ReleaseSRWLockExclusive(&lock);
        SAY("%s already matches", choice.item.name);
        return;
    }
    int order = local ? compare_versions(local->item.version, choice.item.version) : 0;
    int lent = local && local->borrowed;   /* (a session copy here is not this player's to offer) */
    if (!choice.offered && local && !lent && picked == local && (order > 0 || (!order && ip > choice.req.ip))) return;
    AcquireSRWLockExclusive(&lock);
    /* Hashing can take seconds. Don't ask about a fighter they already switched away from. */
    if (!matches(peers[index].req, choice.req)) { ReleaseSRWLockExclusive(&lock); return; }
    get.pick = choice; get.local = local; get.order = lent ? 0 : order;
    get.alternate = lent;
    if (local) get.previous = local->pack.hash;
    snprintf(get.name, NAME, "%s", choice.item.name);
    get.state = !choice.offered && !lent && order > 0 ? G_OFFER : G_ASK;
    ReleaseSRWLockExclusive(&lock);
    look_for_own();
}
static int taker_tick(void) {
    char q[200], d[400], s[32];
    u64 t = now();
    int idle = get.state == G_NONE && !swap_on() && !list_again && !asking;
    if (queue_tick(idle && same(room.want, empty_hash))) return 1;
    if (get.state == G_NONE) {
        if (idle && !ldn_fight_on()) consider_pick();
        return 0;
    }
    const char *who = get.pick.who, *ver = get.pick.item.version;
    Request req = get.pick.req;
    if (!ldn_in_network(req.ip) && asking != BY_TAKER) { get_fail("the other player left"); return 0; }
    if (get.state == G_ASK || get.state == G_OFFER) {
        const char *local = get.local ? get.local->item.version : "";
        int is_plug = is_plugin_name(get.name);
        const char *shown = display_name(get.name);
        if (get.state == G_ASK && !mods_tools_ready()) {
            get_fail("Missing Python packages. Run OpenSmash Python setup and restart the game.");
            return 0;
        }
        if (get.pick.item.stage && get.off != OFF_SAME) {
            snprintf(q, sizeof q, "Request this stage from %s?", who);
            snprintf(d, sizeof d, "%s (%s) for %s\n%s", shown, size_text(get.pick.item.size, s, sizeof s),
                     get.pick.item.label, get.local || get.off ? "Back up and replace your stage mod?" : "Install this stage mod?");
        } else if (plugin_set(get.name)) {
            unsigned missing = 0, other = 0;
            char what[90] = "";
            sscanf(ver, "%u+%u", &missing, &other);
            if (missing) snprintf(what, sizeof what, "You don't have: %u.", missing);
            if (other) snprintf(what + strlen(what), sizeof what - strlen(what), "%sNot the same file as yours: %u.", missing ? " " : "", other);
            snprintf(q, sizeof q, "Request %u Skyline plugin%s from %s?", missing + other, missing + other == 1 ? "" : "s", who);
            snprintf(d,sizeof d,"%s\n%s\nOne download (%s). Differing plugins will be backed up and replaced. Only accept code from someone you trust.",
                     get.pick.item.label,what,size_text(get.pick.item.size,s,sizeof s));
        } else if (get.off == OFF_SAME) {
            snprintf(q, sizeof q, "You already have this mod!");
            snprintf(d, sizeof d, "%s is the same as %s's, but it is turned off.\nTurn it on? Nothing is downloaded.", get.own, who);
        } else if (get.state == G_OFFER) {
            snprintf(q, sizeof q, "Offer your %scopy to %s?", get.order > 0 ? "newer " : "", who);
            snprintf(d, sizeof d, "%s: files differ.\nYours: %s   Theirs: %s\nSend your moveset and plugins if they agree?\nNot Now: %s",
                     get.local->item.name, *local ? local : "unknown", *ver ? ver : "unknown",
                     get.alternate ? "cancel." : "choose whether to use theirs.");
        } else if (get.local && is_plug) {
            snprintf(q, sizeof q, "Use %s's plugin?", who);
            snprintf(d, sizeof d, "Plugin %s differs from yours.\nOK: back up and replace your plugin.\nNot Now: keep yours.", shown);
        } else if (get.local) {
            snprintf(q, sizeof q, "Use %s's %scopy?", who, get.order < 0 ? "newer " : "");
            snprintf(d, sizeof d, "Files differ. Only those are sent.\nYours: %s (%s)\nTheirs: %s (%s)\nOK: use theirs, and yours is kept safe. You leave the room for a moment and come back by yourself.\nNot Now: %s",
                     get.local->item.name, *local ? local : "unknown", get.name, *ver ? ver : "unknown",
                     !get.alternate && !get.pick.offered ? "choose whether to offer yours." : "keep yours.");
        } else if (is_plug) {
            snprintf(q, sizeof q, "%s has a plugin\nyou don't have!", who);
            snprintf(d, sizeof d, "Plugin %s (%s)\nAsk %s to send it?", shown, size_text(get.pick.item.size, s, sizeof s), who);
        } else {
            if (req.seq) snprintf(q, sizeof q, "%s picked a moveset\nyou don't have!", who);
            else snprintf(q, sizeof q, "Ask %s for this moveset?", who);
            snprintf(d, sizeof d, req.seq ? "%s %s (%s)\nAsk for it, including its plugins?" : "%s %s (%s)\nIts plugins come with it.", get.name, ver, size_text(get.pick.item.size, s, sizeof s));
            if (get.off) snprintf(d + strlen(d), sizeof d - strlen(d), "\nYours is turned off and not the same. It is kept safe.");
        }
        int a = ask(BY_TAKER, q, d);
        if (a < 0) return 0;
        if (!ldn_in_network(req.ip)) { get_close(); return 0; }
        if (!a && get.local && !get.alternate && !get.pick.offered) {
            get.alternate = 1;
            get.state = get.state == G_OFFER ? G_ASK : G_OFFER;
            return 0;
        }
        if (get.state == G_OFFER) {
            if (a) {
                Request reverse = {req.ip, req.seq, get.previous};
                remember(reverse, 1)->offer_until = t + 180000;
                snprintf(sending, sizeof sending, "Sending %s to %s", get.local->item.name, who);
                menu_say("Your copy was offered. Waiting for the other player.", 6000);
            }
            get_close();
            return 0;
        }
        if (!a) { get_close(); return 0; }
        if (get.off == OFF_SAME) { get_enable(); return 0; }
        snprintf(d, sizeof d, "Asked %s for %s...", who, shown);
        menu_say(d, 5000);
        get_wait(t, -1);
        return 0;
    }
    if (get.state == G_WAIT) {
        AcquireSRWLockExclusive(&lock);
        int declined = get.answer == 0, failed = get.answer == 2, waits = get.answer == 1 || get.answer == 3, ready = waits && get.info;
        if (ready) { get.state = G_TAKE; get.temporary = get.answer == 3; }
        ReleaseSRWLockExclusive(&lock);
        if (declined) { snprintf(d, sizeof d, "%s declined", who); get_fail(d); return 0; }
        if (failed) { get_fail("the other player's game could not send it"); return 0; }
        if (ready) {
            if (!get_open()) get_fail(get.temporary ? "encrypted session storage unavailable" : "there is no room for it, or it is too big");
            else if (!net_share_fast(req.ip)) menu_say("This goes through the lobby server, which is slow.\nTo be faster next time, both players can turn off \"Always use the relay\" in the Online settings. The other player can then see your IP address.", 12000);
            return 1;
        }
        if (waits) {   /* (they said yes: it is being packed) */
            snprintf(d, sizeof d, "Downloading %s", display_name(get.name));
            menu_progress(d, "Getting it ready...", 0, 3000);
        }
        if (t - get.began > 900000)   /* (they may be in the middle of a match) */ { get_fail("no answer"); return 0; }
        if (t - get.asked_at > 1000) {
            want_send(req, get.attempt, !is_plugin_name(get.name));
            get.asked_at = t;
        }
        return 0;
    }
    /* The network thread may be filling the next block as we update the UI.
     * Once the limit is reached no more writes are possible until we ask again. */
    AcquireSRWLockShared(&lock);
    u32 got = get.got;
    u64 heard = get.heard;
    double window = get.window, rtt = get.rtt;
    ReleaseSRWLockShared(&lock);
    if (got == get.limit && !get.planned) {
        if (!plan_files()) { get_fail("wrong file list"); return 0; }
        get.planned = 1;
        got = get.got;
        heard = t = get.heard;
    }
    if (got == get.blocks) {
        if (!ldn_fight_on() && !swap_on()) get_done();
        return 0;
    }
    if (t > heard && t - heard > 30000) { get_fail("the connection stopped"); return 0; }
    get_ask_blocks();
    static u64 drawn_at;
    static char speed[140];
    if (!get.said_got) speed[0] = 0;
    if (t - drawn_at >= 100) {
        drawn_at = t;
        if (get.planned && get.reused) snprintf(q, sizeof q, "Downloading %s (only what differs: %s)", display_name(get.name), size_text((u64)(get.blocks - get.reused) * BLOCK, s, sizeof s));
        else snprintf(q, sizeof q, "Downloading %s", display_name(get.name));
        menu_progress(q, speed[0] ? speed : "You can keep playing.", (float)(got - get.reused) / (float)(get.blocks - get.reused), 5000);
    }
    if (t - get.said_at >= 1000) {
        double sec = (double)(t - get.said_at) / 1000, rate = (double)(got - get.said_got) * BLOCK / sec;
        u64 left = (u64)(get.blocks - got) * BLOCK;
        int eta = rate > 1 ? (int)((double)left / rate) : 0;
        int relayed = !net_share_fast(get.pick.req.ip);
        snprintf(d, sizeof d, "Getting %s: %d%%, %.1f MB/s", display_name(get.name), (int)((u64)(got - get.reused) * 100 / (get.blocks - get.reused)), rate / (1 << 20));
        if (eta >= 60) snprintf(d + strlen(d), sizeof d - strlen(d), ", %d min left", (eta + 59) / 60);
        else if (eta) snprintf(d + strlen(d), sizeof d - strlen(d), ", %d s left", eta);
        if (eta) snprintf(speed, sizeof speed, relayed ? "%.1f MB/s, ~%d %s (relayed - turn off Always use the relay)" : "%.1f MB/s, about %d %s",
                          rate / (1 << 20), eta >= 60 ? (eta + 59) / 60 : eta, eta >= 60 ? "min left" : "s left");
        else snprintf(speed, sizeof speed, relayed ? "%.1f MB/s (relayed - turn off Always use the relay)" : "%.1f MB/s", rate / (1 << 20));
        SAY("%s (window %.0f, %.0f ms)", d, window, rtt);
        get.said_at = t; get.said_got = got;
    }
    return 1;
}

/* ---- the messages (the network's thread) ----------------------------------------------------------------------------- */
static void text_in(char *out, size_t cap, const u8 *p, size_t n) {
    size_t k = 0;
    for (; k < n && k + 1 < cap && p[k]; k++) out[k] = p[k] < 0x20 ? '?' : (char)p[k];
    out[k] = 0;
}
static int notice_in(Pick *c, Request r, const u8 *p, u32 len) {
    if (len != NOTICE) return 0;
    *c = (Pick){.req = r, .offered = p[3] == M_OFFER, .hover = p[3] == M_HOVER, .heard = now()};
    text_in(c->who, sizeof c->who, p + HEAD, 32);
    if (!*c->who) snprintf(c->who, sizeof c->who, "The other player");
    c->item.size = r64(p + HEAD + 32);
    memcpy(c->item.key.b, p + HEAD + 40, 32);
    text_in(c->item.version, VER, p + HEAD + 72, VER);
    text_in(c->item.name, NAME, p + HEAD + 72 + VER, NAME);
    text_in(c->item.label, LABEL, p + HEAD + 72 + VER + NAME, LABEL);
    c->item.ui = r64(p + NOTICE - 10);
    c->seat = p[NOTICE - 2];
    c->face = p[NOTICE - 1];
    return !c->item.version[strspn(c->item.version, "0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ.+_-")] &&
           name_ok(c->item.name) && (c->hover || c->item.size) && c->item.size <= SIZE_MOST && c->seat < 8 && !(c->item.ui >> 40);
}
static void message(u32 src, const void *data, u32 len) {
    const u8 *p = data;
    if (!src || len < HEAD || p[0] != 'M' || p[1] != 'S' || p[2] != VERSION) return;
    if (!enabled || !net_share_on() || !ldn_in_network(src)) return;
    Request r = {.ip = src, .seq = r32(p + 4)};
    memcpy(r.hash.b, p + 8, 32);
    InterlockedIncrement(&heard_n);
    AcquireSRWLockExclusive(&lock);
    Member *sender = member(src);
    if (!room.live || !sender) { ReleaseSRWLockExclusive(&lock); return; }
    sender->heard = 1;
    Pick *notice = peers + (sender - members);
    int wake = 0;
    switch (p[3]) {
    case M_INDEX:
        index_in(sender, r.seq, p + HEAD, len - HEAD);
        break;
    case M_OK:
        if (len == HEAD) room_accepted(r);
        break;
    case M_CARD:
        if (!r.seq && len == HEAD + 1 + BLOCK && p[HEAD] < FACE_BLOCKS)
            extra_face_in(r, p[HEAD], p + HEAD + 1, 1);
        break;
    case M_ART:
        if (!r.seq && (len == HEAD + 2 + BLOCK || len == HEAD + 2 + 16)) extra_art_in(r, p[HEAD], p + HEAD + 2, len - HEAD - 2, p[HEAD + 1]);
        break;
    case M_ART_GET:
        if (len == HEAD + 8 * ART_MASKS && !r.seq) {
            sender->art_req = r;
            for (int i = 0; i < ART_MASKS; i++) sender->art_want[i] = r64(p + HEAD + 8 * i);
            wake = 1;
        }
        break;
    case M_CARD_GET:
    case M_FACE_GET:
        if (len == HEAD + 8 && !r.seq) {
            sender->card_request = p[3] == M_CARD_GET;
            sender->icon_req = r;
            sender->icon_want = r64(p + HEAD) & FACE_ALL;
            wake = 1;
        } else if (p[3] == M_FACE_GET && len == HEAD + 8 && r.seq == room.serial && room.fighter >= 0) {
            sender->face_req = r;
            sender->face_want = r64(p + HEAD) & FACE_ALL;
            wake = 1;
        }
        break;
    case M_FACE:
        if (len == HEAD + 1 + BLOCK && p[HEAD] < FACE_BLOCKS && !r.seq) extra_face_in(r, p[HEAD], p + HEAD + 1, 0);
        else if (len == HEAD + 1 + BLOCK && p[HEAD] < FACE_BLOCKS && notice->face && matches(r, notice->req)) {
            unsigned block = p[HEAD];
            if (!(sender->received & (1ull << block))) {
                memcpy(sender->face + BLOCK * block, p + HEAD + 1, BLOCK);
                sender->received |= 1ull << block;
                if (sender->received == FACE_ALL) face_version++;
            }
        }
        break;
    case M_CLEAR:
        if (len == HEAD && (!notice->heard || (i32)(r.seq - notice->req.seq) > 0)) {
            *notice = (Pick){.req = r, .hover = 1, .heard = now()};
            memset(sender->face, 0, FACE_BYTES);
            sender->received = 0;
            face_version++;
        }
        break;
    case M_ITEM_GET:
        if (len == HEAD && !r.seq) for (int i = 0; i < nmods; i++)
            if (!same(r.hash, empty_hash) && same(mods[i].index_hash, r.hash)) sender->told[i / 8] |= (u8)(1 << i % 8);
        break;
    case M_PLUGINS: {
        Pick candidate;
        if (!r.seq && notice_in(&candidate,r,p,len) && plugin_set(candidate.item.name) &&
            !candidate.item.ui && !same(r.hash,empty_hash) && !same(r.hash,no_hash)) {
            unsigned count=0;
            Digest mask = from_hex(candidate.item.name+9);
            for (int i=0;i<32;i++) for (unsigned v=mask.b[i];v;v>>=1) count+=v&1;
            unsigned missing = 0, other = 0;
            int end = 0;
            if (sscanf(candidate.item.version,"%3u+%3u%n",&missing,&other,&end) == 2 && !candidate.item.version[end] &&
                count && missing + other == count) sender->plugin_offer = candidate;
        }
        break;
    }
    case M_STAGE: {
        Pick candidate;
        if (!r.seq && notice_in(&candidate, r, p, len) && !candidate.item.ui && !candidate.face &&
            !is_plugin_name(candidate.item.name) && *candidate.item.label &&
            !candidate.item.label[strspn(candidate.item.label, "abcdefghijklmnopqrstuvwxyz0123456789_")]) {
            candidate.item.stage = 1;
            extra_named(&candidate);
        }
        break;
    }
    case M_ITEM: {
        Pick candidate;
        if (!r.seq && notice_in(&candidate, r, p, len) && !plugin_set(candidate.item.name)) extra_named(&candidate);
        break;
    }
    case M_HOVER:
    case M_PICK:
    case M_OFFER: {
        Pick candidate;
        if (!r.seq || !notice_in(&candidate, r, p, len) || plugin_set(candidate.item.name)) break;
        Pick *peer = candidate.offered ? notice + PEERS : notice;
        if (peer->heard && (i32)(r.seq - peer->req.seq) < 0) break;
        if (!candidate.offered && !matches(peer->req, r)) {
            if (candidate.item.ui != peer->item.ui || sender->received != FACE_ALL) {
                sender->received = 0;
                memset(sender->face, 0, FACE_BYTES);
                face_version++;
            }
            sender->face_asked = 0;
        }
        *peer = candidate;
        break;
    }
    case M_WANT:
        if ((len == HEAD + 36 || (len == HEAD + 37 && p[HEAD+36] == 1)) && r32(p + HEAD + 32)) {
            int have = 0;
            for (int i = 0; i < nwants; i++) have |= matches(wants[i].req, r);
            if (!have && nwants < 16) {
                wants[nwants].req = r;
                wants[nwants].session_ok = len == HEAD + 37;
                wants[nwants].attempt = r32(p + HEAD + 32);
                text_in(wants[nwants++].who, 33, p + HEAD, 32);
            }
        }
        break;
    case M_ANSWER:
        if (len == HEAD + 5 && get.state == G_WAIT && matches(r, get.pick.req) && r32(p + HEAD + 1) == get.attempt) {
            get.answer = p[HEAD];
            wake = 1;
        } else if (len == HEAD + 5) for (int i = 0; i < nqueue; i++)
            if (matches(r, queue[i].pick.req) && r32(p + HEAD + 1) == queue[i].attempt) queue[i].answer = p[HEAD];
        break;
    case M_INFO:
        if (len == HEAD + 16 && get.state == G_WAIT && matches(r, get.pick.req)) {
            get.manifest_len = r32(p + HEAD); get.total = r64(p + HEAD + 8); get.count = r32(p + HEAD + 4); get.info = 1;
            wake = 1;
        }
        break;
    case M_GET:
        if (len >= HEAD + 2 && len == HEAD + 2 + 4 * r16(p + HEAD)) {
            for (u32 i = 0, n = r16(p + HEAD); i < n && get_in - get_out < GETS; i++)
                gets[get_in++ % GETS] = (Get){r, r32(p + HEAD + 2 + 4 * i)};
            wake = 1;
        }
        break;
    case M_BLOCK:
        if (len == HEAD + 4 + BLOCK && get.data && get.have && matches(r, get.pick.req)) {
            u32 b = r32(p + HEAD);
            if (b < get.limit && get.have[b] == 1) {
                if (get.temporary) {
                    u8 tmp[BLOCK];
                    memcpy(tmp, p + HEAD + 4, BLOCK);
                    if (!session_crypt_xor(tmp, BLOCK, (u64)b * BLOCK)) break;
                    memcpy(get.data + (u64)b * BLOCK, tmp, BLOCK);
                } else {
                    memcpy(get.data + (u64)b * BLOCK, p + HEAD + 4, BLOCK);
                }
                get.have[b] = 2;
                get.got++;
                get.heard = now();
                for (int i = 0; i < get.nfly && i < 64; i++)
                    if (get.fly[i].block == b) {
                        double ms = (double)(get.heard - get.fly[i].at);
                        get.rtt += (ms - get.rtt) * 0.1;
                        if (ms < get.least) get.least = ms;
                        if (ms < get.least_new) get.least_new = ms;
                        if (get.heard - get.least_at > 15000) { get.least = get.least_new; get.least_new = 1e9; get.least_at = get.heard; }
                        break;
                    }
                /* More on its way only makes it wait longer once the way is full, and the match's own messages with it. */
                if (get.rtt > get.least + 150) { if (get.window > 16) get.window -= 0.25; }
                else if (get.window < FLY) get.window += get.cut_at ? 4 / get.window : 1;
                if (get.got == get.limit || get.got == get.blocks || !(get.got & 15)) wake = 1;
            }
        }
        break;
    }
    ReleaseSRWLockExclusive(&lock);
    if (wake && share_wake) SetEvent(share_wake);
}

static void leave_room(void) {
    picked = hovered = NULL;
    face_ready = 0;
    memset(face_out, 0, sizeof face_out);
    if (asking) asking = BY_OLD_ROOM;   /* drain the old dialog without approving a new request */
    pending.req.ip = 0;
    memset(answers, 0, sizeof answers);
    AcquireSRWLockExclusive(&lock);
    room.live = 0;
    room.pressed = room.retry = 0;
    room_change(-1);
    memset(members, 0, sizeof members);
    face_version++;
    memset(settled, 0, sizeof settled);
    for (int i=0;i<PEERS;i++) package_close(&groups[i].mod.pack);
    memset(groups,0,sizeof groups);
    extras_leave(0);
    extras_changed = 0;
    last_index = 0;
    room.want = empty_hash;
    room.over = empty_hash;
    nqueue = 0;
    if (!ghosts()) room.count = room.listed = 0;
    room.random = room.css = room.popup = 0;
    room.stage = room.stage_pad = room.stage_cycle = room.stage_index = 0;
    room.popup_until = 0;
    installed = (Pick){0};
    memset(peers, 0, sizeof peers);
    nwants = 0;
    get_out = get_in;
    ReleaseSRWLockExclusive(&lock);
    for (LONG i = 0; i < nmods; i++) package_close(&mods[i].pack);
    zips_drop();
    get_close();
}
/* In no room: the tiles of the one before keep their pictures until the select screen closes. */
static void ghosts_tick(void) {
    char scene[32];
    AcquireSRWLockShared(&lock);
    int there = nextras > 0;
    ReleaseSRWLockShared(&lock);
    if (!there) return;
    game_scene(scene);
    AcquireSRWLockExclusive(&lock);
    if (strcmp(scene, "CharaSelectScene") && now() - room.frame > 600) {
        ghosts_drop();
        if (!room.live) room.count = room.listed = 0;
    }
    ReleaseSRWLockExclusive(&lock);
}
/* Even while in the Local Wireless practice/waiting room (game_fight_on() == 1),
 * immediately acknowledge a room member's pick when our catalog already has the
 * exact matching hash so the other player can lock in a shared fighter. For
 * borrowed mods (which cannot be edited on disk), also match directly without
 * disk re-hashing. */
static void ack_matching_picks(int fight_now) {
    u64 t = now();
    AcquireSRWLockExclusive(&lock);
    for (int i = 0; i < PEERS; i++) {
        Pick *p = peers + i;
        Member *m = member(p->req.ip);
        if (!m || !p->req.ip || p->hover || p->offered || !p->req.seq || !p->item.ui) continue;
        if (t > p->heard && t - p->heard > 5000) continue;
        if (matches(m->matched, p->req)) continue;
        Mod *local = copy_of(p);
        if (local && (fight_now || local->borrowed) &&
            !same(local->index_hash, empty_hash) && !same(local->index_hash, no_hash) &&
            same(local->index_hash, p->req.hash)) {
            settled[i] = m->matched = p->req;
            member_has(m, (int)(local - mods), p->req.hash);
            m->face_asked = 0;
        }
    }
    ReleaseSRWLockExclusive(&lock);
}
static void test_ask_all(u64 t) {   /* (SSBU_SHARE_ASK) */
    static Digest asked[EXTRAS];
    static int n;
    AcquireSRWLockExclusive(&lock);
    for (int i = 0; i < nextras && n < EXTRAS; i++) {
        int before = !extras[i].named || extras[i].gone || extras[i].pick.item.stage;
        for (int j = 0; j < n; j++) before |= same(asked[j], extras[i].pick.req.hash);
        if (before || !same(room.want, empty_hash)) continue;
        asked[n++] = extras[i].pick.req.hash;
        extra_pressed(extras + i, t);
    }
    ReleaseSRWLockExclusive(&lock);
}
static DWORD WINAPI share_thread(void *unused) {
    (void)unused;
    SetThreadDescription(GetCurrentThread(), L"mod share");
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL);
    share_wake = CreateEventA(NULL, FALSE, FALSE, NULL);
    get.answer = -1;
    memset(&no_hash, 0xFF, sizeof no_hash);
    room.serial = sequence = revision = (u32)now() | 1;
    while (!net_configured()) Sleep(2000);
    if (!net_share_on()) { SAY("off here: in the public lobby players meet when they run the same mods"); net_share_sink(NULL); return 0; }
    snprintf(my_name, sizeof my_name, "%s", net_player_name() ? net_player_name() : "");
    read_mods();
    index_start();   /* (now, not once in a room: it can take a while the first time) */
    InterlockedExchange(&enabled, 1);
    const char *pick = getenv("SSBU_SHARE_PICK"), *log = getenv("SSBU_SHARE_LOG"), *ask_all = getenv("SSBU_SHARE_ASK");
    u64 began = now();
    u64 in_at = 0, logged = 0;
    int extras_retries = 0;
    for (;;) {
        int busy = 0, fight = game_fight_on();
        int in_room = room_members();
        if (log && *log == '1' && now() - logged > 5000) {
            logged = now();
            char scene[32];
            game_scene(scene);
            SAY("in room %d, fight %d (%d), picked %d, %ld messages heard, download %d, at \"%s\"", in_room, fight, ldn_fight_on(), picked != NULL, heard_n, get.state, scene);
        }
        index_start();
        if (!asking && !get.state && InterlockedExchange(&list_again, 0)) {
            if (!read_mods()) { mod_share_again(); Sleep(500); }
            else if (in_room) { index_tick(); preview_tick(); }
            continue;
        }
        if (in_room) {
            u64 t = now();
            if (!in_at) in_at = t;
            index_tick();
            if (ask_all && !ldn_fight_on() && t - began >= strtoull(ask_all, NULL, 10) * 1000) test_ask_all(t);
            if (fight) {
                AcquireSRWLockExclusive(&lock);
                if (room.fighter >= 0) room_change(-1);
                ReleaseSRWLockExclusive(&lock);
                picked = NULL;
                ack_matching_picks(1);
                preview_tick();
                if (!ldn_fight_on()) busy |= extras_tick();   /* (ready, and waiting: the others still choose, and see what is here) */
            }
            else if (!swap_on()) {
                if (pick && *pick && t - in_at > 25000) {
                    AcquireSRWLockExclusive(&lock);
                    for (int i = 0; i < nmods; i++) if (!strcmp(mods[i].item.name, pick)) {
                        if (room.fighter != i || !room.pending) { room_change(i); room.pending = 1; }
                        room.frame = t;
                    }
                    ReleaseSRWLockExclusive(&lock);
                }
                picks_look();
                ack_matching_picks(0);
                preview_tick();
                busy |= extras_tick();
                plugin_diff_tick();
                /* The host can already be at fighter select when the guest joins.
                 * Group late listings into one layout pass after their names arrive. */
                AcquireSRWLockExclusive(&lock);
                if (!extras_changed && extras_retries < 6 && room.css && t - room.frame < 500 &&
                    unlisted_extras_locked()) extras_changed = t;
                int reopen = room.reopen && room.css && !asking;
                room.reopen = 0;
                int refresh = room.css && t - room.frame < 500 && !room.pending && !asking && !get.state && extras_due(t);
                if (refresh) extras_changed = 0;
                ReleaseSRWLockExclusive(&lock);
                if (reopen) select_again();
                else if (refresh) {
                    if (select_again()) extras_retries = 0;
                    else if (++extras_retries < 6) {
                        AcquireSRWLockExclusive(&lock);
                        extras_changed = now();
                        ReleaseSRWLockExclusive(&lock);
                    }
                }
            }
            busy |= taker_tick();
            owner_tick();
            busy |= serve_tick() > 0;
        } else if (in_at) {
            if (ldn_role() == 1 && sent_at && now() - sent_at < 180000)
                menu_say("The other player left the room.\nIf their game is putting your mod on, they come back by themselves.", 12000);
            if (ldn_role() == 1) sent_at = 0;
            leave_room();
            in_at = 0;
            extras_retries = 0;
        } else ghosts_tick();
        if (asking == BY_OLD_ROOM && menu_ask_answer() >= 0) asking = 0;
        follow_host();
        if (share_wake) WaitForSingleObject(share_wake, busy ? 2 : 25);
        else Sleep(busy ? 1 : 25);
    }
}

void mod_share_start(const char *at) {
    const char *e = getenv("SSBU_MOD_SHARE"), *yes = getenv("SSBU_SHARE_YES");
    int live_game(void);
    if ((e && *e == '0') || !live_game() || root[0]) return;
    session_crypt_init();
    snprintf(root, sizeof root, "%s", at);
    for (char *s = root; *s; s++) if (*s == '\\') *s = '/';
    if (yes && (*yes == '0' || *yes == '1' || *yes == '2')) auto_answer = *yes - '0';
    net_share_sink(message);
    HANDLE t = CreateThread(NULL, 0, share_thread, NULL, 0, NULL);
    if (t) CloseHandle(t);
}
#endif
