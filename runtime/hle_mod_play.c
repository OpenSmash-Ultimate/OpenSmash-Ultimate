/* Mods that differ online (0.6.6): this game's own number, from the content of its turned-on mods' files that change the game.
 * mod_play.h says which files, and what the number is for. Read once, on a thread of its own as the game starts: a mod turned
 * on or off counts from the next start (mod_switch.h), here as in the game.
 *
 * Which mods: dump/skyline/mods.txt, the folders ARCropolis reads, in their order (a later one's file wins); each one's
 * plugins; and the plugins beside them that are not OpenSmash's own (skyline/plugins, by plugins.txt).
 * A mod often brings a file just as the game has it (a stage's new look with the stage's own collisions):
 * dump/skyline/same_as_game.txt (tools/play_files.py) lists those, by path and content, and they are not counted. A line
 * that ends in "slot": a costume slot of the mod's own with the fighter's own file in it (counted for 0.6.6 and 0.6.7 only).
 * SSBU_MOD_PLAY=0: nothing read, said or compared (as 0.6.5). */
#define _CRT_SECURE_NO_WARNINGS
#include <ctype.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#ifndef _WIN32
#include <dirent.h>
#include <sys/stat.h>
#endif

#include "host.h"
#include "mod_play.h"
#include "hle_mod_play.h"

typedef struct PlayFile { char *path; u64 content; int kind; unsigned nth; int mod; } PlayFile;   /* (mod: in tops) */
static PlayFile *files;
static int nfiles, cap_files;
static struct { u64 key; int slot; } *same;            /* (same_as_game.txt) */
static int nsame;
static ModPlay own;
static volatile LONG own_ready;
static char tops[1024][160];   /* (the mods' own folders seen: a pack has several data folders in one; and the plugins beside them) */
static int ntops, top_now;
static char names[2][240];
static int nnames[2];

/* a file's content; kind_out: a plugin's kind, by what is in it. 0: could not be read */
static int content_of(const char *file, u64 *h, int *plugin_kind) {
    FILE *f = fopen(file, "rb");
    if (!f) return 0;
    size_t cap = 1 << 20, n = 0;
    unsigned char *b = malloc(cap);
    *h = MOD_PLAY_FNV0;
    if (plugin_kind) *plugin_kind = MOD_PLAY_MAYBE;
    while (b && (n = fread(b, 1, cap, f)) > 0) {
        *h = mod_play_fnv(*h, b, n);
        if (plugin_kind && mod_play_plugin_kind(b, n) == MOD_PLAY_GAME) *plugin_kind = MOD_PLAY_GAME;
    }
    int ok = b && !ferror(f);
    free(b); fclose(f);
    return ok;
}
static void put_file(const char *path, int kind, unsigned nth, u64 content) {
    if (nfiles == cap_files) {
        PlayFile *more = realloc(files, (size_t)(cap_files = cap_files ? cap_files * 2 : 256) * sizeof *files);
        if (!more) { cap_files = nfiles; return; }
        files = more;
    }
    char *p = _strdup(path);
    if (p) files[nfiles++] = (PlayFile){p, content, kind, nth, top_now};
}
static void one_file(const char *file, const char *path, u64 size) {
    int kind = mod_play_kind(path);
    u64 h = size;
    if (kind == MOD_PLAY_LOOKS) return;
    if (kind != MOD_PLAY_MAYBE && !content_of(file, &h, NULL)) return;   /* (the MAYBE ones by path and size: thousands of animations) */
    unsigned nth = 0;
    int patch = mod_play_patch(path);
    for (int i = 0; i < nfiles; i++) {
        if (strcmp(files[i].path, path)) continue;
        if (!patch) { files[i].content = h; files[i].mod = top_now; return; }   /* (a later mod's whole file wins) */
        nth++;
    }
    put_file(path, kind, nth, h);
}
static void one_plugin(const char *file, const char *name) {
    u64 h; int kind;
    if (!content_of(file, &h, &kind)) return;
    if (mod_play_plugin_offline(name)) kind = kind == MOD_PLAY_GAME ? MOD_PLAY_WAS_GAME : MOD_PLAY_LOOKS;
    if (kind == MOD_PLAY_LOOKS) return;
    put_file("plugin", kind, 0, h);
}

typedef void EachFile(const char *file, const char *rel, u64 size);
static void each_file(const char *dir, const char *rel, int depth, int data, EachFile *f) {   /* (data: at the top, only data.arc's own folders) */
    static const char *const top[] = {TOP_FOLDERS, 0};
    char sub[1400], r[1024];
#ifdef _WIN32
    WIN32_FIND_DATAA fd;
    snprintf(sub, sizeof sub, "%s\\*", dir);
    HANDLE h = FindFirstFileA(sub, &fd);
    if (h == INVALID_HANDLE_VALUE) return;
    do {
        const char *nm = fd.cFileName;
        int isdir = (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
        u64 size = (u64)fd.nFileSizeHigh << 32 | fd.nFileSizeLow;
        snprintf(sub, sizeof sub, "%s/%s", dir, nm);
#else
    DIR *dp = opendir(dir);
    if (!dp) return;
    for (struct dirent *de; (de = readdir(dp));) {
        const char *nm = de->d_name;
        struct stat st;
        snprintf(sub, sizeof sub, "%s/%s", dir, nm);
        if (stat(sub, &st)) continue;
        int isdir = S_ISDIR(st.st_mode);
        u64 size = (u64)st.st_size;
#endif
        if (nm[0] != '.' && snprintf(r, sizeof r, "%s%s%s", rel, *rel ? "/" : "", nm) < (int)sizeof r) {
            for (char *s = r; *s; s++) *s = (char)tolower((unsigned char)*s);
            if (!isdir) f(sub, r, size);
            else if (depth < 24 && !(data && !depth && !mod_play_in(r, top))) each_file(sub, r, depth + 1, data, f);
        }
#ifdef _WIN32
    } while (FindNextFileA(h, &fd));
    FindClose(h);
#else
    }
    closedir(dp);
#endif
}
static void plugin_file(const char *file, const char *rel, u64 size) {
    const char *n = strrchr(rel, '/'), *e = strrchr(rel, '.');
    n = n ? n + 1 : rel;
    (void)size;
    if (e && !strcmp(e, ".nro") && strncmp(rel, "prebuilt", 8) && !strstr(rel, "/prebuilt;/") && !mod_play_plugin_ours(n)) one_plugin(file, n);
}
static void data_file(const char *file, const char *rel, u64 size) {
    const char *e = strrchr(rel, '.');
    if (e && !strcmp(e, ".nro") && strncmp(rel, "prebuilt", 8)) return;   /* (a plugin: plugin_file) */
    one_file(file, rel, size);
}
static int by_line(const char *name, void (*f)(const char *line)) {
    char path[1200], line[4096];
    snprintf(path, sizeof path, "%s/../skyline/%s", rt_data_dir, name);
    FILE *t = fopen(path, "r");
    if (!t) return 0;
    int n = 0;
    while (fgets(line, sizeof line, t)) {
        line[strcspn(line, "\r\n")] = 0;
        if (*line) { f(line); n++; }
    }
    fclose(t);
    return n;
}
static void same_line(const char *line) {
    static int cap;
    if (nsame == cap) {
        void *more = realloc(same, (size_t)(cap = cap ? cap * 2 : 256) * sizeof *same);
        if (!more) { cap = nsame; return; }
        same = more;
    }
    char *end;
    same[nsame].key = strtoull(line, &end, 16);
    same[nsame++].slot = !strcmp(end, " slot");
}
static int top_of(const char *name) {   /* (1: not seen before; top_now: its place) */
    for (top_now = 0; top_now < ntops; top_now++) if (!strcmp(tops[top_now], name)) return 0;
    if (ntops == (int)(sizeof tops / sizeof *tops)) { top_now = ntops - 1; return 1; }
    snprintf(tops[ntops++], sizeof tops[0], "%s", name);
    return 1;
}
static void mod_line(const char *line) {
    char dir[1400], top[160];
    snprintf(top, sizeof top, "%s", line);
    top[strcspn(top, "/")] = 0;
    int first = top_of(top);
    snprintf(dir, sizeof dir, "%s/../../mods/%s", rt_data_dir, line);
    each_file(dir, "", 0, 1, data_file);
    if (!first) return;
    snprintf(dir, sizeof dir, "%s/../../mods/%s", rt_data_dir, top);
    each_file(dir, "", 0, 0, plugin_file);
}
static char on_now[512][128];   /* (plugins.txt) */
static int non_now;
static void on_line(const char *line) { if (non_now < 512) snprintf(on_now[non_now++], sizeof on_now[0], "%.*s", (int)strcspn(line, "# \t"), line); }
static void owner_line(const char *line) {   /* (plugins_all.txt: "<name>\t(standard) <file>" for one beside the mods) */
    const char *t = strchr(line, '\t');
    if (!t || strncmp(t + 1, "(standard) ", 11) || mod_play_plugin_ours(t + 12)) return;
    for (int i = 0; i < non_now; i++) {
        if (strlen(on_now[i]) != (size_t)(t - line) || strncmp(on_now[i], line, (size_t)(t - line))) continue;
        char file[1400];
        snprintf(file, sizeof file, "%s/../../skyline/plugins/%s", rt_data_dir, t + 12);
        top_of(t + 12);
        one_plugin(file, t + 12);
        return;
    }
}
static void name_add(int was, int mod) {   /* (each mod once; three by name) */
    char *t = names[was], cut[64];
    static unsigned char told[2][sizeof tops / sizeof *tops];
    if (told[was][mod]) return;
    told[was][mod] = 1;
    if (++nnames[was] > 3) return;
    snprintf(cut, sizeof cut, "%s", tops[mod]);
    if (strlen(tops[mod]) >= sizeof cut) {   /* (cut between two characters) */
        size_t n = sizeof cut - 1;
        while (n && ((unsigned char)tops[mod][n] & 0xc0) == 0x80) n--;
        cut[n] = 0;
    }
    snprintf(t + strlen(t), sizeof names[0] - strlen(t), "%s%s", *t ? ", " : "", cut);
}

static DWORD WINAPI read_own(LPVOID arg) {
    (void)arg;
    ULONGLONG t0 = GetTickCount64();
    by_line("same_as_game.txt", same_line);
    int mods = by_line("mods.txt", mod_line), left = 0, said = 0;
    by_line("plugins.txt", on_line);
    by_line("plugins_all.txt", owner_line);
    ModPlay m = {0};
    for (int i = 0; i < nfiles; i++) {
        ModPlay one = {0};
        mod_play_add(&one, files[i].kind, files[i].path, files[i].nth, files[i].content);
        int as_game = 0;   /* (1: the game's own file; 2: the fighter's own, in a slot of the mod's) */
        for (int k = 0; k < nsame && one.nwas && !as_game; k++) if (same[k].key == one.was) as_game = 1 + same[k].slot;
        if (as_game) left++;
        if (as_game == 1) continue;
        if (as_game) one.game = one.ngame = 0;
        m.game += one.game; m.maybe += one.maybe; m.was += one.was; m.ngame += one.ngame; m.nmaybe += one.nmaybe; m.nwas += one.nwas;
        if (one.nwas) name_add(1, files[i].mod);
        if (one.ngame) name_add(0, files[i].mod);
        if (one.ngame && said < 12) { fprintf(stderr, "[mods] changes the game: %s (%016llx)\n", files[i].path, (unsigned long long)files[i].content); said++; }
    }
    for (int w = 0; w < 2; w++) if (nnames[w] > 3) { size_t n = strlen(names[w]); snprintf(names[w] + n, sizeof names[0] - n, ", +%d", nnames[w] - 3); }
    fprintf(stderr, "[mods] compared online: %u files that change the game (%016llx), %u that may (%016llx), %d as the game has them, of %d mod folders (%llu ms); with a 0.6.6 or 0.6.7: %u (%016llx)\n",
            m.ngame, (unsigned long long)m.game, m.nmaybe, (unsigned long long)m.maybe, left, mods, (unsigned long long)(GetTickCount64() - t0), m.nwas, (unsigned long long)m.was);
    for (int i = 0; i < nfiles; i++) free(files[i].path);
    free(files); files = NULL; nfiles = cap_files = 0;
    free(same); same = NULL; nsame = 0;
    {   /* (tests, two games of one install: this one's mods as if they were others) */
        const char *t = getenv("SSBU_TEST_MOD_PLAY");
        if (t && !strcmp(t, "game")) { m.game ^= 0x6d6f64; m.ngame++; m.was ^= 0x6d6f64; m.nwas++; }
        if (t && !strcmp(t, "maybe")) { m.maybe ^= 0x6d6f64; m.nmaybe++; }
        if (t && *t) fprintf(stderr, "[mods] SSBU_TEST_MOD_PLAY=%s: said as if they were others\n", t);
    }
    {
        const char *rt_build_commit(void);   /* (hle_build_commit.c) */
        char head[9] = "";
        const char *b = rt_build_commit();
        if (b) { memcpy(head, b, 8); head[8] = 0; }
        m.build = (uint32_t)strtoul(head, NULL, 16);
    }
    own = m;
    InterlockedExchange(&own_ready, 1);
    return 0;
}
void mod_play_start(void) {
    static LONG done;
    const char *e = getenv("SSBU_MOD_PLAY");
    if ((e && *e == '0') || !rt_data_dir || InterlockedExchange(&done, 1)) return;
    HANDLE h = CreateThread(NULL, 0, read_own, NULL, 0, NULL);
    if (h) { SetThreadPriority(h, THREAD_PRIORITY_BELOW_NORMAL); CloseHandle(h); }
}
const ModPlay *mod_play_own(void) { return InterlockedCompareExchange(&own_ready, 0, 0) ? &own : NULL; }
const char *mod_play_names(int was) { return names[was != 0]; }
