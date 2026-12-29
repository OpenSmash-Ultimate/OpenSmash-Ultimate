/* Mod sharing: a player picks a fighter from a mod that another player of the room does not have; that one is told, asks for
 * it, the owner says yes, and the mod comes over and is on. (Not an HLE of anything: named hle_ so every build's runtime
 * file pattern takes it.)
 *
 * Rooms of players who know each other take other mods (net.h "Mod sharing": a private room, LAN, a lobby code). There
 * each game tells the others its mods (LIST) and the ones its select screen shows as picked (PICK). A game without a picked
 * one asks its player ("ask for it?"), then the owner's game (WANT); its player says yes or no (ANSWER). After a yes the
 * files come straight from the owner's game (INFO, then the blocks this game asks for: GET, BLOCK), into
 * mods/.incoming first; whole and as announced, they become a folder of mods/, tools/os_mods.py turns it on (and what
 * takes the same costume slots off), and the game starts again by itself, into the same room.
 *
 * A mod's plugin is code: nothing comes without both players' yes. A name that leaves the mod's folder, and programs of
 * the PC (.exe, .bat ...), are never written, whatever the other game says.
 *
 * Windows (the plugins run live there: hle_live.c); elsewhere rooms go by the mods, as before.
 * Tests: SSBU_SHARE_YES=1 every question answered yes, =0 no; SSBU_SHARE_PICK=<folder> that mod picked, 25 s after the way into a room;
 * SSBU_SHARE_STAY=1 no new start at the end; SSBU_SHARE_LOG=1 the messages counted, every five seconds; SSBU_MOD_SHARE=0
 * all of it off. */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"
#include "links.h"
#include "swap.h"
#include "net.h"
#include "gpu_menu.h"

void mod_share_start(const char *root);
void mod_share_picture(unsigned long long chara, unsigned long long kind, unsigned slot);
#ifndef _WIN32
void mod_share_start(const char *root) { (void)root; }
void mod_share_picture(unsigned long long chara, unsigned long long kind, unsigned slot) { (void)chara; (void)kind; (void)slot; }
#else

int mods_run_tool(const char *args, unsigned wait_ms);   /* (hle_mod_switch.c: tools/os_mods.py, its exit code) */
void settings_restart(void);
int game_fight_on(void);
int ldn_role(void);                                      /* (hle_net.c: 0 in no Local Wireless room, 1 its host, 2 in another's) */

#define SAY(...) do { fprintf(stderr, "[share] " __VA_ARGS__); fputc('\n', stderr); fflush(stderr); } while (0)
#define BLOCK 1024u
#define MODS 256
#define NAME 100              /* (a mod's folder, UTF-8, with its 0) */
#define PEERS 8
#define PICKS 4
#define SIZE_MOST (4ull << 30)
#define MANIFEST_MOST (8u << 20)

enum { M_LIST = 1, M_PICK, M_WANT, M_ANSWER, M_INFO, M_GET, M_BLOCK };
#define HEAD 4                /* 'M' 'S' version type */
#define VERSION 1

typedef struct Slot { u64 chara, kind; u8 slot; } Slot;   /* (hash40 of ui_chara_<fighter> and fighter_kind_<fighter>) */
typedef struct Mod { char name[NAME]; u32 hash; u64 size; Slot *slots; int nslots; } Mod;
typedef struct Peer {
    u32 ip;
    char who[33];
    u64 heard;
    int nmods;
    struct { char name[NAME]; u32 hash; u64 size; } mods[MODS];
    u32 picks[PICKS];
    int npicks;
} Peer;

static char root[1024], my_name[33];
static Mod mods[MODS];
static volatile LONG nmods = -1;             /* -1: not read yet */
static Peer peers[PEERS];
static SRWLOCK lock = SRWLOCK_INIT;          /* peers, picks, the queue, the download's blocks (the network's thread and this one's) */
static u32 picks[PICKS];
static int npicks;
static int auto_answer = -1;
static volatile LONG heard_n;

static u64 now(void) { return GetTickCount64(); }
static void w16(u8 *p, u32 v) { p[0] = (u8)v; p[1] = (u8)(v >> 8); }
static void w32(u8 *p, u32 v) { w16(p, v); w16(p + 2, v >> 16); }
static void w64(u8 *p, u64 v) { w32(p, (u32)v); w32(p + 4, (u32)(v >> 32)); }
static u32 r16(const u8 *p) { return p[0] | (u32)p[1] << 8; }
static u32 r32(const u8 *p) { return r16(p) | r16(p + 2) << 16; }
static u64 r64(const u8 *p) { return r32(p) | (u64)r32(p + 4) << 32; }
static void head(u8 *p, int type) { p[0] = 'M'; p[1] = 'S'; p[2] = VERSION; p[3] = (u8)type; }
static u64 fnv(u64 h, const void *p, size_t n) {
    const u8 *b = p;
    for (size_t i = 0; i < n; i++) h = (h ^ b[i]) * 0x100000001b3ull;
    return h;
}
#define FNV0 0xcbf29ce484222325ull
static u64 hash40(const char *s) {
    u32 crc = ~0u;
    size_t n = strlen(s);
    for (size_t i = 0; i < n; i++) {
        crc ^= (u8)s[i];
        for (int k = 0; k < 8; k++) crc = crc >> 1 ^ (0xEDB88320u & (0u - (crc & 1)));
    }
    return (u64)(n & 0xFF) << 32 | (u32)~crc;
}

/* ---- names and folders --------------------------------------------------------------------------------------------- */
/* Whether a path from another player's game stays inside the mod's folder and is a mod's file. */
int mod_share_path_ok(const char *s) {
    static const char *const never[] = {".exe", ".bat", ".cmd", ".com", ".scr", ".pif", ".msi", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf",
                                        ".wsh", ".hta", ".lnk", ".url", ".reg", ".dll", ".sys", ".cpl", ".jar", ".py", ".pyw", ".sh", ".inf", ".chm"};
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
static int name_ok(const char *s) { return !strchr(s, '/') && strlen(s) < NAME && mod_share_path_ok(s) && !strchr(s, '\''); }

typedef struct File { char *path; u64 size; } File;   /* (path: from the mod's folder, '/' between) */
typedef struct Files { File *f; int n, room; u64 bytes; } Files;
static void files_free(Files *l) { for (int i = 0; i < l->n; i++) free(l->f[i].path); free(l->f); memset(l, 0, sizeof *l); }
static void walk(const char *dir, const char *rel, int depth, Files *out, Mod *m) {
    char pat[1600];
    WIN32_FIND_DATAA fd;
    snprintf(pat, sizeof pat, "%s/*", dir);
    HANDLE h = FindFirstFileA(pat, &fd);
    if (h == INVALID_HANDLE_VALUE) return;
    do {
        if (fd.cFileName[0] == '.') continue;
        u64 size = (u64)fd.nFileSizeHigh << 32 | fd.nFileSizeLow;
        if (!link_followed(dir, &fd, &size)) continue;
        char sub[1600], r[1200];
        snprintf(sub, sizeof sub, "%s/%s", dir, fd.cFileName);
        snprintf(r, sizeof r, "%s%s%s", rel, *rel ? "/" : "", fd.cFileName);
        if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) {
            const char *f = m ? strstr(r, "fighter/") : NULL;   /* (.../fighter/<name>/.../cNN: a costume of that fighter's) */
            const char *c = fd.cFileName;
            size_t l = strlen(c);
            if (f && (f == r || f[-1] == '/') && c[0] == 'c' && l >= 3 && l <= 4 && strspn(c + 1, "0123456789") == l - 1) {
                char who[64], text[96];
                int slot = atoi(c + 1), w = (int)strcspn(f + 8, "/");
                snprintf(who, sizeof who, "%.*s", w < 60 ? w : 60, f + 8);
                Slot s = {0, 0, (u8)slot};
                snprintf(text, sizeof text, "ui_chara_%s", who); s.chara = hash40(text);
                snprintf(text, sizeof text, "fighter_kind_%s", who); s.kind = hash40(text);
                int have = slot > 255;
                for (int i = 0; i < m->nslots && !have; i++) have = m->slots[i].chara == s.chara && m->slots[i].slot == s.slot;
                Slot *more = have ? NULL : realloc(m->slots, (size_t)(m->nslots + 1) * sizeof *more);
                if (more) { m->slots = more; m->slots[m->nslots++] = s; }
            }
            if (depth < 16) walk(sub, r, depth + 1, out, m);
        } else {
            if (out->n == out->room) {
                int room = out->room ? out->room * 2 : 256;
                File *f = realloc(out->f, (size_t)room * sizeof *f);
                if (!f) break;
                out->f = f; out->room = room;
            }
            out->f[out->n].path = _strdup(r);
            out->f[out->n].size = size;
            out->bytes += out->f[out->n++].size;
        }
    } while (FindNextFileA(h, &fd));
    FindClose(h);
}

/* This game's mods: the folders ARCropolis was shown at the start (dump/skyline/mods.txt), a pack's parts as the pack. */
static void read_mods(void) {
    char path[1200], line[1024];
    int n = 0;
    snprintf(path, sizeof path, "%s/dump/skyline/mods.txt", root);
    FILE *f = fopen(path, "r");
    while (f && n < MODS && fgets(line, sizeof line, f)) {
        line[strcspn(line, "\r\n/")] = 0;
        if (!*line || *line == '.' || strlen(line) >= NAME) continue;
        int have = 0;
        for (int i = 0; i < n; i++) have |= !strcmp(mods[i].name, line);
        if (have) continue;
        Files l = {0};
        Mod *m = &mods[n];
        memset(m, 0, sizeof *m);
        snprintf(m->name, sizeof m->name, "%s", line);
        snprintf(path, sizeof path, "%s/mods/%s", root, line);
        walk(path, "", 0, &l, m);
        m->size = l.bytes;
        m->hash = net_mod_folder_hash(path);
        files_free(&l);
        n++;
    }
    if (f) fclose(f);
    InterlockedExchange(&nmods, n);
    SAY("%d mod%s to compare with the room's players", n, n == 1 ? "" : "s");
}
static volatile LONG list_again;
void mod_share_again(void) { InterlockedExchange(&list_again, 1); }   /* (hle_swap.c: a mod went into this game) */
static Mod *mine(u32 hash) {
    for (LONG i = 0; i < nmods; i++) if (mods[i].hash == hash) return &mods[i];
    return NULL;
}

/* ---- the picks: the select screen's pictures (hle_skyline.c ui_path) ------------------------------------------------- */
static volatile LONG pic_n;
static struct { u64 chara, kind; unsigned slot; u64 at; } pic, pic_seen;
/* (any of the game's threads) A fighter's picture is asked for: the screen's grid asks for every fighter's within a frame,
 * a player's choice for one. */
void mod_share_picture(unsigned long long chara, unsigned long long kind, unsigned slot) {
    if (nmods <= 0) return;
    AcquireSRWLockExclusive(&lock);
    u64 t = now();
    if (t - pic.at > 100) pic_n = 0;
    if (pic.chara != chara || pic.slot != slot) pic_n++;
    pic.chara = chara & 0xFFFFFFFFFFull; pic.kind = kind & 0xFFFFFFFFFFull; pic.slot = slot; pic.at = t;
    ReleaseSRWLockExclusive(&lock);
}
static void pick_add(u32 hash) {   /* (lock held) the newest first */
    int k = 0;
    while (k < npicks && picks[k] != hash) k++;
    if (k == npicks && npicks < PICKS) npicks++;
    for (k = k < npicks ? k : npicks - 1; k > 0; k--) picks[k] = picks[k - 1];
    picks[0] = hash;
}
static void picks_look(void) {
    AcquireSRWLockExclusive(&lock);
    if (pic.at && pic.at != pic_seen.at && now() - pic.at > 1200) {   /* (stayed on it) */
        pic_seen = pic;
        if (pic_n <= 6)
            for (LONG i = 0; i < nmods; i++)
                for (int k = 0; k < mods[i].nslots; k++)
                    if (mods[i].slots[k].slot == pic.slot && (mods[i].slots[k].chara == pic.chara || (pic.kind && mods[i].slots[k].kind == pic.kind))) {
                        if (!npicks || picks[0] != mods[i].hash) SAY("picked: %s", mods[i].name);
                        pick_add(mods[i].hash);
                        break;
                    }
    }
    ReleaseSRWLockExclusive(&lock);
}

/* ---- questions ------------------------------------------------------------------------------------------------------ */
/* -1 not yet, 0 no, 1 yes. One at a time, never over a fight. */
enum { BY_TAKER = 1, BY_OWNER };
static int asking;   /* (whose question is up) */
static char sending[200];   /* (the progress of a mod going out) */
static int ask(int by, const char *q, const char *detail) {
    if (auto_answer >= 0) { SAY("%s (%s): %s", q, detail, auto_answer ? "yes" : "no"); return auto_answer; }
    if (asking && asking != by) return -1;
    if (!asking) {
        if (game_fight_on() || !menu_ask(q, detail)) return -1;
        asking = by;
        SAY("asked: %s (%s)", q, detail);
    }
    int a = menu_ask_answer();
    if (a >= 0) { asking = 0; SAY("answered: %s", a ? "yes" : "no"); }
    return a;
}
static const char *size_text(u64 n, char *out, size_t cap) {
    if (n >= 1ull << 30) snprintf(out, cap, "%.1f GB", (double)n / (1ull << 30));
    else snprintf(out, cap, "%.0f MB", n < 1 << 20 ? 1.0 : (double)n / (1 << 20));
    return out;
}

/* ---- the owner's side: a mod as one run of bytes, its list of files first ---------------------------------------------- */
typedef struct Package { u32 hash; u8 *manifest; u32 manifest_len; Files files; u64 *at, total, sum; char dir[1200]; FILE *open; int open_i; u64 used; } Package;
static Package packages[4];
static struct { u32 ip, hash; int yes; } answers[64];   /* (what this player said to whom) */
static int nanswers;
typedef struct Get { u32 ip, hash, block; } Get;
#define GETS 8192
static Get gets[GETS];
static u32 get_in, get_out;                              /* (lock held) */
static struct { u32 ip, hash; } wants[16];               /* (asked for, not looked at yet; lock held) */
static int nwants;

static void package_close(Package *p) {
    if (p->open) fclose(p->open);
    free(p->manifest); free(p->at); files_free(&p->files);
    memset(p, 0, sizeof *p);
}
static size_t package_read(Package *p, u64 at, u8 *out, size_t n) {
    size_t got = 0;
    while (got < n && at < p->total) {
        size_t k;
        if (at < p->manifest_len) {
            k = p->manifest_len - at < n - got ? (size_t)(p->manifest_len - at) : n - got;
            memcpy(out + got, p->manifest + at, k);
        } else {
            int lo = 0, hi = p->files.n - 1;
            while (lo < hi) { int mid = (lo + hi + 1) / 2; if (p->at[mid] <= at) lo = mid; else hi = mid - 1; }
            while (lo < p->files.n && at >= p->at[lo] + p->files.f[lo].size) lo++;   /* (empty files) */
            if (lo >= p->files.n) break;
            if (!p->open || p->open_i != lo) {
                char path[2600];
                if (p->open) fclose(p->open);
                snprintf(path, sizeof path, "%s/%s", p->dir, p->files.f[lo].path);
                p->open = fopen(path, "rb");
                p->open_i = lo;
                if (!p->open) break;
            }
            u64 in = at - p->at[lo], left = p->files.f[lo].size - in;
            k = left < n - got ? (size_t)left : n - got;
            _fseeki64(p->open, (long long)in, SEEK_SET);
            if (fread(out + got, 1, k, p->open) != k) break;
        }
        got += k; at += k;
    }
    return got;
}
static Package *package_of(u32 hash) {
    Package *old = &packages[0];
    for (int i = 0; i < 4; i++) {
        if (packages[i].manifest && packages[i].hash == hash) { packages[i].used = now(); return &packages[i]; }
        if (packages[i].used < old->used) old = &packages[i];
    }
    Mod *m = mine(hash);
    if (!m) return NULL;
    package_close(old);
    Package *p = old;
    snprintf(p->dir, sizeof p->dir, "%s/mods/%s", root, m->name);
    Files all = {0};
    walk(p->dir, "", 0, &all, NULL);
    for (int i = 0; i < all.n; i++) {   /* (what the other game would turn down is not sent) */
        if (!mod_share_path_ok(all.f[i].path)) { free(all.f[i].path); continue; }
        all.f[p->files.n++] = all.f[i];
        p->files.bytes += all.f[i].size;
    }
    p->files.f = all.f;
    size_t len = 4;
    for (int i = 0; i < p->files.n; i++) len += 10 + strlen(p->files.f[i].path);
    p->manifest = malloc(len);
    p->at = malloc(((size_t)p->files.n + 1) * sizeof *p->at);
    if (!p->manifest || !p->at || len > MANIFEST_MOST || !p->files.n) { package_close(p); return NULL; }
    p->hash = hash;
    p->manifest_len = (u32)len;
    p->total = len;
    u8 *w = p->manifest;
    w32(w, (u32)p->files.n); w += 4;
    for (int i = 0; i < p->files.n; i++) {
        size_t l = strlen(p->files.f[i].path);
        w16(w, (u32)l); memcpy(w + 2, p->files.f[i].path, l); w64(w + 2 + l, p->files.f[i].size);
        w += 10 + l;
        p->at[i] = p->total;
        p->total += p->files.f[i].size;
    }
    u8 *buf = malloc(1 << 20);
    p->sum = FNV0;
    for (u64 at = 0; buf && at < p->total;) {
        size_t k = package_read(p, at, buf, p->total - at < 1 << 20 ? (size_t)(p->total - at) : 1 << 20);
        if (!k) { free(buf); package_close(p); return NULL; }
        p->sum = fnv(p->sum, buf, k);
        at += k;
    }
    free(buf);
    p->used = now();
    SAY("%s is ready to send: %d files, %llu bytes", m->name, p->files.n, (unsigned long long)p->total);
    return p;
}
static Peer *peer_by_ip(u32 ip) { for (int i = 0; i < PEERS; i++) if (peers[i].ip == ip) return &peers[i]; return NULL; }
static void send_answer(u32 ip, u32 hash, int yes) {
    u8 p[64];
    head(p, M_ANSWER); w32(p + 4, hash); p[8] = (u8)yes;
    net_share_send(ip, p, 9);
    if (!yes) return;
    Package *k = package_of(hash);
    if (!k) { p[8] = 0; net_share_send(ip, p, 9); return; }
    head(p, M_INFO); w32(p + 4, hash); w32(p + 8, k->manifest_len); w64(p + 12, k->total); w64(p + 20, k->sum);
    net_share_send(ip, p, 28);
}
static void owner_tick(void) {
    static u32 q_ip, q_hash;
    AcquireSRWLockExclusive(&lock);
    if (!q_ip && nwants) { q_ip = wants[0].ip; q_hash = wants[0].hash; memmove(wants, wants + 1, (size_t)--nwants * sizeof *wants); }
    Peer *p = q_ip ? peer_by_ip(q_ip) : NULL;
    char who[33] = "A player";
    if (p && p->who[0]) snprintf(who, sizeof who, "%s", p->who);
    ReleaseSRWLockExclusive(&lock);
    if (!q_ip) return;
    Mod *m = mine(q_hash);
    int a = -1;
    for (int i = 0; i < nanswers; i++) if (answers[i].ip == q_ip && answers[i].hash == q_hash) a = answers[i].yes;
    if (!m) a = 0;
    if (a < 0) {
        char q[200], d[300], s[32];
        snprintf(q, sizeof q, "%s wants your mod!", who);
        snprintf(d, sizeof d, "%s (%s)\nSend it? You can keep playing meanwhile.", m->name, size_text(m->size, s, sizeof s));
        if ((a = ask(BY_OWNER, q, d)) < 0) return;
        if (nanswers < 64) { answers[nanswers].ip = q_ip; answers[nanswers].hash = q_hash; answers[nanswers++].yes = a; }
        if (a) { snprintf(sending, sizeof sending, "Sending %s to %s", m->name, who); menu_progress(sending, "", 0, 4000); }
    }
    send_answer(q_ip, q_hash, a);
    q_ip = 0;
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
/* The blocks asked for. A lobby's server carries them on a code's room: at most 200 a second there, half of what it lets a
 * player send, so the game's own messages keep their room. */
static int serve_tick(void) {
    static double budget;
    static u64 last;
    int sent = 0, fast = net_share_fast();
    u64 t = now();
    budget += (double)(t - last) * 0.2;
    last = t;
    if (budget > 20) budget = 20;
    while (sent < (fast ? 1024 : (int)budget)) {
        AcquireSRWLockExclusive(&lock);
        Get g = {0};
        if (get_out != get_in) g = gets[get_out++ % GETS];
        ReleaseSRWLockExclusive(&lock);
        if (!g.ip) break;
        int ok = 0;
        for (int i = 0; i < nanswers; i++) ok |= answers[i].ip == g.ip && answers[i].hash == g.hash && answers[i].yes;   /* (only after a yes) */
        Package *p = ok ? package_of(g.hash) : NULL;
        u8 b[HEAD + 8 + BLOCK];
        size_t n = p ? package_read(p, (u64)g.block * BLOCK, b + HEAD + 8, BLOCK) : 0;
        if (!n) continue;
        head(b, M_BLOCK); w32(b + 4, g.hash); w32(b + 8, g.block);
        net_share_send(g.ip, b, (u32)(HEAD + 8 + n));
        sent++;
        if ((u64)(g.block + 1) * BLOCK >= p->total) sent_at = t;
        static u64 said_at;
        static u32 of, most;   /* (a block asked for again is behind the ones already gone) */
        if (of != g.hash || t - said_at > 5000) most = 0;
        of = g.hash;
        if (g.block > most) most = g.block;
        if (t - said_at >= 250) {
            said_at = t;
            menu_progress(sending[0] ? sending : "Sending your mod", "You can keep playing.", (float)((double)(most + 1) * BLOCK / (double)p->total), 2500);
        }
    }
    if (!fast) budget -= sent;
    return sent;
}

/* ---- the other side: asking, and taking it in ------------------------------------------------------------------------ */
enum { G_NONE, G_ASK, G_WAIT, G_TAKE };
static struct {
    int state;
    u32 ip, hash, manifest_len, blocks, next, got;
    char name[NAME], who[33], part[1200];
    u64 size, total, sum, asked_at, heard;
    volatile LONG answer;                    /* -1 none yet */
    int info;
    HANDLE file, map;
    u8 *data, *have;                         /* (have: 1 asked for, 2 here) */
    struct { u32 block; u64 at; } *fly;
    int nfly;
    double window, rtt;
    u64 cut_at, said_at, said_got, began;
} get;
#define FLY 2048
static u32 settled[64];                      /* (said no to, or failed: not asked about again this start) */
static int nsettled;
static void settle(u32 hash) { if (nsettled < 64) settled[nsettled++] = hash; }

static void get_close(void) {
    AcquireSRWLockExclusive(&lock);
    if (get.data) UnmapViewOfFile(get.data);
    if (get.map) CloseHandle(get.map);
    if (get.file && get.file != INVALID_HANDLE_VALUE) CloseHandle(get.file);
    free(get.have); free(get.fly);
    if (get.part[0]) DeleteFileA(get.part);
    memset(&get, 0, sizeof get);
    get.answer = -1;
    ReleaseSRWLockExclusive(&lock);
}
static void get_fail(const char *why) {
    char t[300];
    snprintf(t, sizeof t, "%s did not arrive: %s", get.name, why);
    SAY("%s", t);
    menu_say(t, 8000);
    settle(get.hash);
    get_close();
}
static void make_dirs(char *path) {   /* (every folder of it: up to its last '/') */
    for (char *s = path + strlen(root) + 1; (s = strchr(s, '/')); s++) { *s = 0; CreateDirectoryA(path, NULL); *s = '/'; }
}
static int get_open(void) {
    char dir[1200];
    if (get.total > SIZE_MOST || get.manifest_len > MANIFEST_MOST || get.manifest_len < 4 || get.total < get.manifest_len) return 0;
    snprintf(dir, sizeof dir, "%s/mods/.incoming", root);
    CreateDirectoryA(dir, NULL);
    ULARGE_INTEGER room;
    if (GetDiskFreeSpaceExA(dir, &room, NULL, NULL) && room.QuadPart < get.total * 2 + (1ull << 30)) return 0;
    snprintf(get.part, sizeof get.part, "%s/%08x.part", dir, get.hash);
    get.file = CreateFileA(get.part, GENERIC_READ | GENERIC_WRITE, 0, NULL, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    LARGE_INTEGER end = {.QuadPart = (long long)get.total};
    if (get.file == INVALID_HANDLE_VALUE || !SetFilePointerEx(get.file, end, NULL, FILE_BEGIN) || !SetEndOfFile(get.file)) return 0;
    get.map = CreateFileMappingA(get.file, NULL, PAGE_READWRITE, 0, 0, NULL);
    u8 *data = get.map ? MapViewOfFile(get.map, FILE_MAP_ALL_ACCESS, 0, 0, 0) : NULL;
    get.blocks = (u32)((get.total + BLOCK - 1) / BLOCK);
    u8 *have = calloc(get.blocks, 1);
    get.fly = malloc(FLY * sizeof *get.fly);
    get.window = 32;
    get.rtt = 100;
    get.began = get.heard = get.said_at = now();
    AcquireSRWLockExclusive(&lock);
    get.have = have; get.data = data;
    ReleaseSRWLockExclusive(&lock);
    return data && have && get.fly;
}
enum { UNPACK_PCT = 12, ADD_PCT = 18 };   /* (of the installing: the rest is the next game's, hle_swap.c) */
#define UNPACK_PART (UNPACK_PCT / 100.0f)
/* What came, as the mod's folder in mods/: 1 */
static int unpack(char *folder, size_t cap) {
    const u8 *m = get.data, *end = m + get.manifest_len;
    if (fnv(FNV0, get.data, (size_t)get.total) != get.sum) { SAY("%s: what came is not what was sent", get.name); return 0; }
    u32 n = r32(m);
    const u8 *q = m + 4;
    u64 at = get.manifest_len;
    char tmp[1200], path[1800];
    snprintf(tmp, sizeof tmp, "%s/mods/.incoming/%08x", root, get.hash);
    CreateDirectoryA(tmp, NULL);
    char title[200];
    snprintf(title, sizeof title, "Installing %s", get.name);
    for (u32 i = 0; i < n; i++) {
        if (end - q < 10) return 0;
        if (!(i % 16)) menu_progress(title, "Unpacking its files...", UNPACK_PART * (float)((double)at / (double)get.total), 10000);
        u32 l = r16(q);
        char rel[420];
        if (l > 400 || (size_t)(end - q) < 10u + l) return 0;
        memcpy(rel, q + 2, l); rel[l] = 0;
        u64 size = r64(q + 2 + l);
        q += 10 + l;
        if (strlen(rel) != l || size > get.total - at || !mod_share_path_ok(rel)) { SAY("%s: a file it may not have (%s)", get.name, rel); return 0; }
        snprintf(path, sizeof path, "%s/%s", tmp, rel);
        make_dirs(path);
        FILE *f = fopen(path, "wb");
        int ok = f && fwrite(get.data + at, 1, (size_t)size, f) == size;
        if (f && fclose(f)) ok = 0;
        if (!ok) { SAY("%s could not be written", path); return 0; }
        at += size;
    }
    if (at != get.total) return 0;
    if (net_mod_folder_hash(tmp) != get.hash) { SAY("%s: not the mod that was picked", get.name); return 0; }
    for (int k = 1; k < 100; k++) {   /* (a folder of that name is another copy: it stays) */
        if (k == 1) snprintf(folder, cap, "%s", get.name);
        else snprintf(folder, cap, "%.80s (%d)", get.name, k);
        snprintf(path, sizeof path, "%s/mods/%s", root, folder);
        if (GetFileAttributesA(path) == INVALID_FILE_ATTRIBUTES) return MoveFileA(tmp, path) != 0;
    }
    return 0;
}
static void get_done(void) {
    char folder[NAME + 8], args[300], t[300];
    SAY("%s is here: %llu bytes in %.1f s", get.name, (unsigned long long)get.total, (double)(now() - get.began) / 1000);
    if (!unpack(folder, sizeof folder)) { get_fail("its files are not right"); return; }
    snprintf(args, sizeof args, "share-add \"%s\"", folder);
    snprintf(t, sizeof t, "Installing %s", folder);
    menu_progress(t, "Turning it on...", UNPACK_PART, 60000);
    int code = mods_run_tool(args, 10 * 60 * 1000);
    if (code) { get_fail("it is in your mods folder, but could not be turned on"); return; }
    u32 hash = get.hash;
    get_close();
    settle(hash);   /* (this start does not have it yet: not asked about again) */
    const char *stay = getenv("SSBU_SHARE_STAY");
    int role = ldn_role();
    swap_name(folder, ADD_PCT / 100.0f);
    if (!(stay && *stay == '1') && swap_begin(role == 1 ? "host" : "join")) {   /* (hle_swap.c: the game with it gets ready behind this one) */
        snprintf(t, sizeof t, "%s is here. Getting it ready", folder);
        SAY("%s", t);
        return;
    }
    snprintf(t, sizeof t, "%s is ready. Back in the room in a moment...", folder);
    SAY("%s", t);
    menu_say(t, 6000);
    if (stay && *stay == '1') return;
    for (int i = 0; i < 40; i++) { serve_tick(); Sleep(50); }
    while (game_fight_on()) Sleep(200);
    SetEnvironmentVariableA("SSBU_SHARE_RETURN", role == 1 ? "host" : "join");   /* (hle_menu_walk.c; from the menus too: only a player in a room says what they picked) */
    settings_restart();
}
static void get_ask_blocks(void) {
    u8 p[HEAD + 6 + 4 * 256];
    u32 want[256];
    int n = 0, lost = 0;
    u64 t = now(), wait = (u64)(get.rtt * 4 < 250 ? 250 : get.rtt * 4);
    AcquireSRWLockExclusive(&lock);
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
    if (lost && t - get.cut_at > wait) { get.window = get.window * 0.7 < 16 ? 16 : get.window * 0.7; get.cut_at = t; }
    while (n < 256 && get.nfly < (int)get.window && get.nfly < FLY && get.next < get.blocks) {
        get.have[get.next] = 1;
        get.fly[get.nfly].block = get.next; get.fly[get.nfly++].at = t;
        want[n++] = get.next++;
    }
    ReleaseSRWLockExclusive(&lock);
    if (!n) return;
    head(p, M_GET); w32(p + 4, get.hash); w16(p + 8, (u32)n);
    for (int i = 0; i < n; i++) w32(p + 10 + 4 * i, want[i]);
    net_share_send(get.ip, p, (u32)(10 + 4 * n));
}
static int taker_tick(void) {   /* (1: blocks are coming) */
    char q[200], d[400], s[32];
    u64 t = now();
    if (get.state == G_NONE) {
        AcquireSRWLockShared(&lock);
        for (int i = 0; i < PEERS && !get.state; i++) {
            Peer *p = &peers[i];
            if (!p->ip || t - p->heard > 5000) continue;
            for (int k = 0; k < p->npicks && !get.state; k++) {
                int skip = mine(p->picks[k]) != NULL;
                for (int j = 0; j < nsettled; j++) skip |= settled[j] == p->picks[k];
                for (int j = 0; j < p->nmods && !skip; j++)
                    if (p->mods[j].hash == p->picks[k]) {
                        get.state = G_ASK; get.ip = p->ip; get.hash = p->picks[k]; get.size = p->mods[j].size; get.answer = -1;
                        snprintf(get.name, sizeof get.name, "%s", p->mods[j].name);
                        snprintf(get.who, sizeof get.who, "%s", p->who[0] ? p->who : "The other player");
                        break;
                    }
            }
        }
        ReleaseSRWLockShared(&lock);
        return 0;
    }
    if (get.state == G_ASK) {
        snprintf(q, sizeof q, "%s picked a mod\nyou don't have!", get.who);
        snprintf(d, sizeof d, "%s (%s)\nAsk %s for it?", get.name, size_text(get.size, s, sizeof s), get.who);
        int a = ask(BY_TAKER, q, d);
        if (a < 0) return 0;
        if (!a) { settle(get.hash); get_close(); return 0; }
        snprintf(d, sizeof d, "Asked %s for %s...", get.who, get.name);
        menu_say(d, 5000);
        get.state = G_WAIT;
        get.asked_at = 0;
        get.began = t;
        return 0;
    }
    if (get.state == G_WAIT) {
        if (get.answer == 0) { snprintf(d, sizeof d, "%s said no", get.who); get_fail(d); return 0; }
        if (get.answer == 1 && get.info) {
            get.state = G_TAKE;
            if (!get_open()) get_fail("there is no room for it, or it is too big");
            return 1;
        }
        if (t - get.began > 180000) { get_fail("no answer"); return 0; }
        if (t - get.asked_at > 1000) {
            u8 p[8];
            head(p, M_WANT); w32(p + 4, get.hash);
            net_share_send(get.ip, p, 8);
            get.asked_at = t;
        }
        return 0;
    }
    if (get.got == get.blocks) { get_done(); return 0; }
    if (t - get.heard > 30000) { get_fail("the connection stopped"); return 0; }
    get_ask_blocks();
    static u64 drawn_at;
    static char speed[60];
    if (!get.said_got) speed[0] = 0;
    if (t - drawn_at >= 100) {
        drawn_at = t;
        snprintf(q, sizeof q, "Downloading %s", get.name);
        menu_progress(q, speed[0] ? speed : "You can keep playing.", (float)get.got / (float)get.blocks, 5000);
    }
    if (t - get.said_at >= 1000) {
        double sec = (double)(t - get.said_at) / 1000, rate = (double)(get.got - get.said_got) * BLOCK / sec;
        u64 left = (u64)(get.blocks - get.got) * BLOCK;
        int eta = rate > 1 ? (int)((double)left / rate) : 0;
        snprintf(d, sizeof d, "Getting %s: %d%%, %.1f MB/s%s", get.name, (int)((u64)get.got * 100 / get.blocks), rate / (1 << 20), "");
        if (eta >= 60) snprintf(d + strlen(d), sizeof d - strlen(d), ", %d min left", (eta + 59) / 60);
        else if (eta) snprintf(d + strlen(d), sizeof d - strlen(d), ", %d s left", eta);
        snprintf(speed, sizeof speed, "%.1f MB/s", rate / (1 << 20));
        if (eta) snprintf(speed + strlen(speed), sizeof speed - strlen(speed), eta >= 60 ? ", about %d min left" : ", %d s left", eta >= 60 ? (eta + 59) / 60 : eta);
        SAY("%s (window %.0f, %.0f ms)", d, get.window, get.rtt);
        get.said_at = t; get.said_got = get.got;
    }
    return 1;
}

/* ---- the messages (the network's thread) ----------------------------------------------------------------------------- */
static void text_in(char *out, size_t cap, const u8 *p, size_t n) {
    size_t k = 0;
    for (; k < n && k + 1 < cap && p[k]; k++) out[k] = p[k] < 0x20 ? '?' : (char)p[k];
    out[k] = 0;
}
static void message(u32 src, const void *data, u32 len) {
    const u8 *p = data;
    if (len < HEAD || p[0] != 'M' || p[1] != 'S' || p[2] != VERSION) return;
    InterlockedIncrement(&heard_n);
    AcquireSRWLockExclusive(&lock);
    Peer *who = peer_by_ip(src);
    if (!who && (p[3] == M_LIST || p[3] == M_PICK)) {
        who = &peers[0];
        for (int i = 0; i < PEERS; i++) if (peers[i].heard < who->heard) who = &peers[i];
        memset(who, 0, sizeof *who);
        who->ip = src;
    }
    if (who) who->heard = now();
    switch (p[3]) {
    case M_LIST: {   /* name[32], how many u16, the first here u16, here u8, then each: hash u32, size u64, length u8, name */
        if (len < HEAD + 37) break;
        u32 total = r16(p + 36), at = r16(p + 38), n = p[40], o = 41;
        text_in(who->who, sizeof who->who, p + 4, 32);
        who->nmods = total < MODS ? (int)total : MODS;
        for (u32 i = 0; i < n && o + 13 <= len && o + 13 + p[o + 12] <= len; i++, o += 13 + p[o + 12]) {
            if (at + i >= MODS) break;
            who->mods[at + i].hash = r32(p + o);
            who->mods[at + i].size = r64(p + o + 4);
            text_in(who->mods[at + i].name, NAME, p + o + 13, p[o + 12]);
            if (!name_ok(who->mods[at + i].name)) snprintf(who->mods[at + i].name, NAME, "Shared mod %08x", who->mods[at + i].hash);
        }
        break;
    }
    case M_PICK: {
        int n = len > 4 ? p[4] : 0;
        if (n > PICKS || len < 5u + 4u * (u32)n) break;
        who->npicks = n;
        for (int i = 0; i < n; i++) who->picks[i] = r32(p + 5 + 4 * i);
        break;
    }
    case M_WANT:
        if (len >= 8) {
            int have = 0;
            for (int i = 0; i < nwants; i++) have |= wants[i].ip == src && wants[i].hash == r32(p + 4);
            if (!have && nwants < 16) { wants[nwants].ip = src; wants[nwants++].hash = r32(p + 4); }
        }
        break;
    case M_ANSWER:
        if (len >= 9 && get.state == G_WAIT && src == get.ip && r32(p + 4) == get.hash) get.answer = p[8] ? 1 : 0;
        break;
    case M_INFO:
        if (len >= 28 && get.state == G_WAIT && src == get.ip && r32(p + 4) == get.hash) {
            get.manifest_len = r32(p + 8); get.total = r64(p + 12); get.sum = r64(p + 20); get.info = 1;
        }
        break;
    case M_GET:
        if (len >= 10)
            for (u32 i = 0, n = r16(p + 8); i < n && 14 + 4 * i <= len && get_in - get_out < GETS; i++)
                gets[get_in++ % GETS] = (Get){src, r32(p + 4), r32(p + 10 + 4 * i)};
        break;
    case M_BLOCK:
        if (len > 12 && get.data && get.have && src == get.ip && r32(p + 4) == get.hash) {
            u32 b = r32(p + 8), n = len - 12;
            u64 at = (u64)b * BLOCK;
            if (b < get.blocks && get.have[b] == 1 && n == (get.total - at < BLOCK ? (u32)(get.total - at) : BLOCK)) {
                memcpy(get.data + at, p + 12, n);
                get.have[b] = 2;
                get.got++;
                get.heard = now();
                for (int i = 0; i < get.nfly && i < 64; i++)
                    if (get.fly[i].block == b) { double ms = (double)(get.heard - get.fly[i].at); get.rtt += (ms - get.rtt) * 0.1; break; }
                if (get.window < FLY) get.window += get.cut_at ? 4 / get.window : 1;
            }
        }
        break;
    }
    ReleaseSRWLockExclusive(&lock);
}

/* ---- the thread ------------------------------------------------------------------------------------------------------- */
static void tell_room(void) {
    u8 p[1200];
    int i = 0;
    do {   /* (its mods, as many messages as they take; none: one that says so) */
        head(p, M_LIST);
        memset(p + 4, 0, 32);
        memcpy(p + 4, my_name, strlen(my_name));
        w16(p + 36, (u32)nmods); w16(p + 38, (u32)i);
        u32 o = 41, n = 0;
        for (; i < nmods && n < 255; i++, n++) {
            size_t l = strlen(mods[i].name);
            if (o + 13 + l > sizeof p) break;
            w32(p + o, mods[i].hash); w64(p + o + 4, mods[i].size); p[o + 12] = (u8)l;
            memcpy(p + o + 13, mods[i].name, l);
            o += (u32)(13 + l);
        }
        p[40] = (u8)n;
        net_share_send(0, p, o);
    } while (i < nmods);
}
static void tell_picks(void) {
    u8 p[HEAD + 1 + 4 * PICKS];
    head(p, M_PICK);
    AcquireSRWLockShared(&lock);
    p[4] = (u8)npicks;
    for (int i = 0; i < npicks; i++) w32(p + 5 + 4 * i, picks[i]);
    u32 n = (u32)(5 + 4 * npicks);
    ReleaseSRWLockShared(&lock);
    net_share_send(0, p, n);
}
static DWORD WINAPI share_thread(void *unused) {
    (void)unused;
    SetThreadDescription(GetCurrentThread(), L"mod share");
    SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_BELOW_NORMAL);
    get.answer = -1;
    while (!net_configured()) Sleep(2000);
    if (!net_share_on()) { SAY("off here: in the public lobby players meet when they run the same mods"); net_share_sink(NULL); return 0; }
    snprintf(my_name, sizeof my_name, "%s", net_player_name() ? net_player_name() : "");
    read_mods();
    const char *pick = getenv("SSBU_SHARE_PICK");
    u64 told = 0, picked = 0, in_at = 0;
    int fought = 0;
    const char *log = getenv("SSBU_SHARE_LOG");
    u64 logged = 0;
    for (;;) {
        int busy = 0, fight = game_fight_on();
        if (InterlockedExchange(&list_again, 0)) { read_mods(); told = 0; }
        u32 room[16];
        if (log && *log == '1' && now() - logged > 5000) {
            logged = now();
            SAY("room of %d, fight %d, %d picked here, %ld messages heard, download %d", net_room_members(room, 16), fight, npicks, heard_n, get.state);
        }
        if (net_local_ip() && net_room_members(room, 16) > 1) {
            u64 t = now();
            if (fight && !fought) { AcquireSRWLockExclusive(&lock); npicks = 0; ReleaseSRWLockExclusive(&lock); }   /* (the next select screen's) */
            fought = fight;
            if (!fight && t - told > 3000) { tell_room(); told = t; }
            if (!ldn_role() && npicks) { AcquireSRWLockExclusive(&lock); npicks = 0; ReleaseSRWLockExclusive(&lock); }   /* (Training's, say: nobody's but its player's) */
            if (!ldn_role()) in_at = 0;
            else if (!in_at) in_at = t;
            if (!fight && t - picked > 1000) {
                for (LONG i = 0; pick && *pick && in_at && t - in_at > 25000 && i < nmods; i++) if (!strcmp(mods[i].name, pick)) { AcquireSRWLockExclusive(&lock); pick_add(mods[i].hash); ReleaseSRWLockExclusive(&lock); }
                tell_picks();
                picked = t;
            }
            if (ldn_role()) picks_look();
            busy |= taker_tick();
            owner_tick();
            busy |= serve_tick() > 0;
        }
        follow_host();
        Sleep(busy ? 1 : 25);
    }
}

void mod_share_start(const char *at) {
    const char *e = getenv("SSBU_MOD_SHARE"), *yes = getenv("SSBU_SHARE_YES");
    int live_game(void);
    if ((e && *e == '0') || !live_game() || root[0]) return;
    snprintf(root, sizeof root, "%s", at);
    for (char *s = root; *s; s++) if (*s == '\\') *s = '/';
    if (yes && (*yes == '0' || *yes == '1')) auto_answer = *yes == '1';
    net_share_sink(message);
    HANDLE t = CreateThread(NULL, 0, share_thread, NULL, 0, NULL);
    if (t) CloseHandle(t);
}
#endif
