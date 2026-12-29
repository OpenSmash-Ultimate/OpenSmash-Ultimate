/* ARCropolis' settings before it reads them. They are files in sd:/ultimate/arcropolis/config/<id>/<id>/, one a setting
 * (tools/arc_workspace.py lists them), and ARCropolis stops the game at every start when one it needs is empty, cut short or
 * not there, as a crash or a power cut leaves them:
 *   workspace_list   {"name":"preset file", ...}
 *   workspace        the active workspace's name (plain text; one that is not in the list: ARCropolis takes Default)
 *   <preset file>    [hash, ...], the active workspace's mods
 *   mod_cache        [hash, ...], the mods folders seen at the last start (this one may be missing, not damaged)
 * So before the plugins start such a file is renamed to <name>.damaged (never deleted) and what ARCropolis itself starts with
 * is written in its place: it makes its settings again only when "version" is not there, and then deletes all of them, the
 * good ones too. The active preset gets the mods ARCropolis saw at its last start (mod_cache), HDR's aside: all of those are
 * on in the launcher, and an empty one would leave every mod out without a word. Another workspace's preset that is not there
 * (one just made in ARCropolis' own menu) starts with none, as in its later versions. A mod_cache made new has the presets'
 * mods, so HDR's are not taken for new ones; the others are, and ARCropolis turns them on.
 * A file is damaged only if it cannot be what ARCropolis writes there. Any other, and all that is in doubt (one that cannot
 * be opened, a name that is not plain), stays as it is; so do the empty files (auto_update, arcadia_help_entry: switches,
 * on when they are there), logging_level, which ARCropolis reads without stopping, and a folder with no good "version", which
 * it makes again by itself.
 * Kept apart, without the runtime: tests/test_arc_settings.py builds it alone. */
#pragma once
#include <errno.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#ifdef _WIN32
#include <windows.h>
#else
#include <dirent.h>
#include <sys/stat.h>
#endif

enum { ARC_FILE_MOST = 4 << 20, ARC_NAME = 128, ARC_PATH = 1400 };
enum { ARC_GOOD, ARC_MISSING, ARC_DAMAGED, ARC_DOUBT };

/* ---- JSON, only whether it is whole and what ARCropolis reads there ---- */
static const char *arc_space(const char *p) { while (*p == ' ' || *p == '\t' || *p == '\n' || *p == '\r') p++; return p; }

/* Past a string, or NULL. out (ARC_NAME) gets it when it is plain ASCII with no escapes, else "". */
static const char *arc_string(const char *p, char *out) {
    size_t n = 0;
    int plain = 1;
    if (*p++ != '"') return NULL;
    for (; *p != '"'; p++) {
        unsigned char ch = (unsigned char)*p;
        if (ch < 0x20) return NULL;   /* (the end of the text too) */
        if (ch == '\\') {
            plain = 0;
            if (!*++p || !strchr("\"\\/bfnrtu", *p)) return NULL;
        } else if (ch >= 0x80) plain = 0;
        if (n < ARC_NAME) out[n++] = (char)ch; else plain = 0;
    }
    out[plain && n < ARC_NAME ? n : 0] = 0;
    return p + 1;
}

/* {"name":"file", ...}: 1 if whole. want: file gets the preset file of that workspace, "" when it is not in the list. */
static int arc_list_whole(const char *p, const char *want, char *file) {
    char key[ARC_NAME + 1], value[ARC_NAME + 1];
    if (file) *file = 0;
    p = arc_space(p);
    if (*p++ != '{') return 0;
    p = arc_space(p);
    if (*p == '}') return !*arc_space(p + 1);
    for (;;) {
        if (!(p = arc_string(arc_space(p), key))) return 0;
        p = arc_space(p);
        if (*p++ != ':') return 0;
        if (!(p = arc_string(arc_space(p), value))) return 0;
        if (want && file && key[0] && !strcmp(key, want)) memcpy(file, value, sizeof value);
        p = arc_space(p);
        if (*p == ',') { p++; continue; }
        return *p == '}' && !*arc_space(p + 1);
    }
}

/* [n, n, ...], whole numbers (or strings, should ARCropolis ever write them so): 1 if whole. each: called with every number. */
static int arc_hashes_whole(const char *p, void (*each)(unsigned long long, void *), void *ctx) {
    p = arc_space(p);
    if (*p++ != '[') return 0;
    p = arc_space(p);
    if (*p == ']') return !*arc_space(p + 1);
    for (;;) {
        p = arc_space(p);
        if (*p == '"') {
            char any[ARC_NAME + 1];
            if (!(p = arc_string(p, any))) return 0;
        } else {
            if (*p < '0' || *p > '9') return 0;
            unsigned long long v = 0;
            for (; *p >= '0' && *p <= '9'; p++) v = v * 10 + (unsigned long long)(*p - '0');
            if (each) each(v, ctx);
        }
        p = arc_space(p);
        if (*p == ',') { p++; continue; }
        return *p == ']' && !*arc_space(p + 1);
    }
}

static int arc_utf8(const char *text, size_t n) {   /* (ARCropolis cannot read a file that is not: as if it were not there) */
    for (size_t i = 0; i < n;) {
        unsigned char a = (unsigned char)text[i];
        int more = a < 0x80 ? 0 : a >= 0xC2 && a < 0xE0 ? 1 : a >= 0xE0 && a < 0xF0 ? 2 : a >= 0xF0 && a < 0xF5 ? 3 : -1;
        if (more < 0 || i + (size_t)more >= n) return 0;
        for (int k = 1; k <= more; k++) if (((unsigned char)text[i + (size_t)k] & 0xC0) != 0x80) return 0;
        i += (size_t)more + 1;
    }
    return 1;
}

/* ---- the files ---- */
/* The whole file (*text, freed by the caller, 0 at its end). ARC_DAMAGED: not text (a 0 in it too, as after a power cut). */
static int arc_read(const char *dir, const char *name, char **text) {
    char path[ARC_PATH];
    *text = NULL;
    snprintf(path, sizeof path, "%s/%s", dir, name);
    FILE *f = fopen(path, "rb");
    if (!f) return errno == ENOENT ? ARC_MISSING : ARC_DOUBT;
    int what = ARC_DOUBT;
    long size = fseek(f, 0, SEEK_END) ? -1 : ftell(f);
    char *b = size >= 0 && size <= ARC_FILE_MOST && !fseek(f, 0, SEEK_SET) ? malloc((size_t)size + 1) : NULL;
    if (b && fread(b, 1, (size_t)size, f) == (size_t)size) {
        b[size] = 0;
        what = memchr(b, 0, (size_t)size) || !arc_utf8(b, (size_t)size) ? ARC_DAMAGED : ARC_GOOD;
        *text = b;
        b = NULL;
    }
    free(b);
    fclose(f);
    return what;
}

/* The damaged file renamed, to a name that is free. */
static int arc_aside(const char *dir, const char *name, char *now, size_t size) {
    char from[ARC_PATH], to[ARC_PATH];
    snprintf(from, sizeof from, "%s/%s", dir, name);
    for (int k = 1; k < 100; k++) {
        if (k == 1) snprintf(now, size, "%s.damaged", name); else snprintf(now, size, "%s.damaged%d", name, k);
        snprintf(to, sizeof to, "%s/%s", dir, now);
        FILE *there = fopen(to, "rb");
        if (there) { fclose(there); continue; }
        return !rename(from, to);
    }
    return 0;
}

/* The file written beside first: a crash here leaves none, not half of one. */
static int arc_write(const char *dir, const char *name, const char *text) {
    char path[ARC_PATH], tmp[ARC_PATH];
    snprintf(path, sizeof path, "%s/%s", dir, name);
    snprintf(tmp, sizeof tmp, "%s/%s.tmp", dir, name);
    FILE *f = fopen(tmp, "wb");
    if (!f) return 0;
    int ok = fwrite(text, 1, strlen(text), f) == strlen(text);
    ok = !fclose(f) && ok;
    return ok && !rename(tmp, path);
}

/* name is missing or damaged: set aside if it is there, and text written. 1 if it is good now. */
static int arc_mend(const char *dir, const char *name, int what, const char *text) {
    char now[ARC_NAME + 32] = "";
    if (what == ARC_DAMAGED && !arc_aside(dir, name, now, sizeof now)) {
        fprintf(stderr, "[arcropolis] its setting \"%s\" is damaged and could not be renamed: left as it is (%s)\n", name, dir);
        return 0;
    }
    int ok = arc_write(dir, name, text);
    fprintf(stderr, "[arcropolis] its setting \"%s\" %s%s: %s (%s)\n", name, what == ARC_DAMAGED ? "was damaged, kept as " : "was not there",
            now, ok ? "a new one is written" : "a new one could NOT be written", dir);
    fflush(stderr);
    return ok;
}

typedef struct { unsigned long long *v; size_t n, room; int full; } ArcHashes;
static void arc_keep(unsigned long long v, void *ctx) {
    ArcHashes *h = ctx;
    if (h->n == h->room) {
        size_t room = h->room ? h->room * 2 : 256;
        unsigned long long *more = realloc(h->v, room * sizeof *more);
        if (!more) { h->full = 1; return; }
        h->v = more; h->room = room;
    }
    h->v[h->n++] = v;
}

/* The hashes of one file added to h. What the file is; ARC_DOUBT too when the memory is not enough. */
static int arc_add(const char *dir, const char *name, ArcHashes *h) {
    char *text = NULL;
    size_t before = h->n;
    int what = arc_read(dir, name, &text);
    if (what == ARC_GOOD && !arc_hashes_whole(text, arc_keep, h)) what = ARC_DAMAGED;
    if (what != ARC_GOOD) h->n = before;
    free(text);
    return h->full ? ARC_DOUBT : what;
}

/* The hashes as a file's text, each once, those of `not` left out (freed by the caller; NULL: no memory). */
static char *arc_text(const ArcHashes *h, const ArcHashes *not) {
    char *text = malloc(h->n * 21 + 3);
    size_t at = 0;
    if (!text) return NULL;
    text[at++] = '[';
    for (size_t i = 0; i < h->n; i++) {
        size_t k = 0, j = 0;
        while (not && k < not->n && not->v[k] != h->v[i]) k++;
        while (j < i && h->v[j] != h->v[i]) j++;
        if ((!not || k == not->n) && j == i) at += (size_t)sprintf(text + at, "%s%llu", at > 1 ? "," : "", h->v[i]);
    }
    text[at++] = ']';
    text[at] = 0;
    return text;
}

/* The mods seen at the last start, HDR's aside, as a preset file's text (freed by the caller; NULL: none known). */
static char *arc_seen(const char *dir) {
    ArcHashes seen = {0}, hdr = {0};
    char *text = NULL;
    if (arc_add(dir, "mod_cache", &seen) == ARC_GOOD) {
        int h = arc_add(dir, "hdr_preset", &hdr);
        if (h == ARC_GOOD || h == ARC_MISSING) text = arc_text(&seen, &hdr);
    }
    free(seen.v); free(hdr.v);
    return text;
}

/* A damaged mod_cache: the mods of the presets known here (active: the active workspace's file, "" when not known). */
static int arc_cache_mend(const char *dir, const char *active) {
    ArcHashes any = {0}, known = {0};
    int what = arc_add(dir, "mod_cache", &any), mended = 0;
    if (what == ARC_DAMAGED) {
        arc_add(dir, "hdr_preset", &known);
        arc_add(dir, "presets", &known);
        if (active[0]) arc_add(dir, active, &known);
        char *text = arc_text(&known, NULL);
        mended = arc_mend(dir, "mod_cache", what, text ? text : "[]");
        free(text);
    }
    free(any.v); free(known.v);
    return mended;
}

static int arc_version_good(const char *t) {   /* 1.2.3, and what may follow */
    for (int k = 0; k < 3; k++) {
        if (*t < '0' || *t > '9') return 0;
        while (*t >= '0' && *t <= '9') t++;
        if (k < 2 && *t++ != '.') return 0;
    }
    return !*t || *t == '-' || *t == '+';
}

static int arc_plain_name(const char *name) {
    return name[0] && name[0] != '.' && !strpbrk(name, "/\\:*?\"<>|");
}

/* One settings folder. The number of files mended. */
static int arc_settings_mend(const char *dir) {
    char *text = NULL, *list = NULL, file[ARC_NAME + 1] = "";
    int mended = 0;
    int what = arc_read(dir, "version", &text);
    if (what == ARC_GOOD && !arc_version_good(text)) what = ARC_DAMAGED;
    free(text);
    if (what != ARC_GOOD) return 0;   /* (ARCropolis makes all of them again) */

    what = arc_read(dir, "workspace_list", &list);
    if (what == ARC_GOOD && !arc_list_whole(list, NULL, NULL)) what = ARC_DAMAGED;
    if (what == ARC_DOUBT) { free(list); return 0; }
    if (what != ARC_GOOD) {
        static const char fresh[] = "{\"Default\":\"presets\"}";
        free(list);
        list = malloc(sizeof fresh);
        if (!list || !arc_mend(dir, "workspace_list", what, fresh)) { free(list); return mended; }
        memcpy(list, fresh, sizeof fresh);
        mended++;
    }

    char *active = NULL;
    what = arc_read(dir, "workspace", &active);
    if (what == ARC_MISSING || what == ARC_DAMAGED) mended += arc_mend(dir, "workspace", what, "Default");
    if (what == ARC_GOOD) arc_list_whole(list, active, file);
    /* (one that is not in the list: ARCropolis takes Default. Sure only of plain letters, which the list writes as they are) */
    int sure = what != ARC_DOUBT;
    for (const char *p = what == ARC_GOOD ? active : ""; *p; p++) if (*p < 0x20 || *p > 0x7E || *p == '"' || *p == '\\') sure = 0;
    if (!file[0] && sure) arc_list_whole(list, "Default", file);
    free(active);
    free(list);

    if (!arc_plain_name(file)) file[0] = 0;
    if (file[0]) {
        text = NULL;
        what = arc_read(dir, file, &text);
        if (what == ARC_GOOD && !arc_hashes_whole(text, NULL, NULL)) what = ARC_DAMAGED;
        free(text);
        if (what == ARC_DAMAGED || what == ARC_MISSING) {
            char *seen = !strcmp(file, "presets") || (what == ARC_DAMAGED && strcmp(file, "hdr_preset")) ? arc_seen(dir) : NULL;
            mended += arc_mend(dir, file, what, seen ? seen : "[]");
            free(seen);
        }
    }
    return mended + arc_cache_mend(dir, file);
}

/* The folders in one, each handed to f. */
static int arc_folders(const char *path, int (*f)(const char *)) {
    char at[ARC_PATH];
    int sum = 0;
#ifdef _WIN32
    WIN32_FIND_DATAA fd;
    snprintf(at, sizeof at, "%s/*", path);
    HANDLE h = FindFirstFileA(at, &fd);
    if (h == INVALID_HANDLE_VALUE) return 0;
    do {
        if (!(fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) || fd.cFileName[0] == '.') continue;
        if (snprintf(at, sizeof at, "%s/%s", path, fd.cFileName) < ARC_PATH - 2 * ARC_NAME) sum += f(at);
    } while (FindNextFileA(h, &fd));
    FindClose(h);
#else
    DIR *d = opendir(path);
    struct dirent *e;
    struct stat st;
    while (d && (e = readdir(d))) {
        if (e->d_name[0] == '.' || snprintf(at, sizeof at, "%s/%s", path, e->d_name) >= ARC_PATH - 2 * ARC_NAME) continue;
        if (!stat(at, &st) && S_ISDIR(st.st_mode)) sum += f(at);
    }
    if (d) closedir(d);
#endif
    return sum;
}

/* Every settings folder, <config>/<id>/<id> (one each user that started the game). The number of files mended. */
static int arc_settings_user(const char *dir) { return arc_folders(dir, arc_settings_mend); }
static int arc_settings_check(const char *config) { return arc_folders(config, arc_settings_user); }

/* ---- a mod that is new shows at this start, not at a later one ----
 * ARCropolis loads only the mods in its active workspace's preset. It looks for folders it has not seen itself, but late: its
 * first start ever loads no mod at all (it makes its settings, empty), and one added later was not looked for while its saved
 * scan (cache/<version>/discovery.cache) seemed good - a mod took several starts to show, or never did. So its settings are
 * brought up to date before it reads them: every mod turned on since the last start (not in `seen`, a list of ours beside the
 * settings) goes into the active preset and the mod_cache. One the player turns off in ARCropolis' own menu stays off: it is in
 * `seen`. HDR's folders are not given here (tools/arc_workspace.py keeps their workspace); in HDR's workspace nothing is added. */
static unsigned long long arc_hash40(const char *text) {
    unsigned crc = ~0u;
    size_t n = strlen(text);
    for (size_t i = 0; i < n; i++) {
        crc ^= (unsigned char)text[i];
        for (int k = 0; k < 8; k++) crc = crc >> 1 ^ (0xEDB88320u & (0u - (crc & 1)));
    }
    return (unsigned long long)n << 32 | (unsigned)~crc;
}
static int arc_has(const ArcHashes *h, unsigned long long v) {
    for (size_t i = 0; i < h->n; i++) if (h->v[i] == v) return 1;
    return 0;
}
static int arc_put(const char *dir, const char *name, const ArcHashes *h) {
    char *text = arc_text(h, NULL), tmp[ARC_PATH], path[ARC_PATH], next[ARC_NAME + 16];
    snprintf(next, sizeof next, "%s.new", name);
    snprintf(tmp, sizeof tmp, "%s/%s", dir, next);
    snprintf(path, sizeof path, "%s/%s", dir, name);
    remove(tmp);
    int ok = text && arc_write(dir, next, text);
    free(text);
#ifdef _WIN32
    return ok && MoveFileExA(tmp, path, MOVEFILE_REPLACE_EXISTING);   /* (rename leaves a file that is there) */
#else
    return ok && !rename(tmp, path);
#endif
}
/* dir: the user's settings folder, which is there (it may be empty). roots: the mods' folders as ARCropolis sees them, each
 * "sd:/ultimate/mods/<name>". The number of mods turned on; -1: left as it is. changed: not the mods of the last start. */
static int arc_mods_new(const char *dir, const char *const *roots, size_t n, int *changed) {
    static const char SEEN[] = "opensmash_seen";
    char *text = NULL, *list = NULL, *active = NULL, file[ARC_NAME + 1] = "";
    int what = arc_read(dir, "version", &text);
    free(text);
    if (what == ARC_MISSING) {   /* (its first start: the settings as it makes them itself, so that the mods can be in them) */
        static const char *const FRESH[][2] = {{"auto_update", ""}, {"arcadia_help_entry", ""}, {"logging_level", "Warn"}, {"presets", "[]"},
            {"mod_cache", "[]"}, {"workspace_list", "{\"Default\":\"presets\"}"}, {"workspace", "Default"}, {"version", "0.1.0"}};
        for (size_t i = 0; i < sizeof FRESH / sizeof *FRESH; i++) {
            int there = arc_read(dir, FRESH[i][0], &text);
            free(text);
            if (there == ARC_MISSING && !arc_write(dir, FRESH[i][0], FRESH[i][1])) return -1;
        }
    } else if (what != ARC_GOOD) return -1;
    if (arc_read(dir, "workspace_list", &list) == ARC_GOOD && arc_read(dir, "workspace", &active) == ARC_GOOD) {
        if (strcmp(active, "HDR") || !arc_list_whole(list, "HDR", file) || !file[0]) {
            if (!arc_list_whole(list, active, file) || !file[0]) arc_list_whole(list, "Default", file);
        } else file[0] = 0;
    }
    free(list); free(active);
    if (!arc_plain_name(file)) return -1;
    ArcHashes preset = {0}, cache = {0}, seen = {0}, now = {0};
    int added = 0, cached = 0;
    if (arc_add(dir, file, &preset) != ARC_GOOD) { free(preset.v); return -1; }
    if (arc_add(dir, "mod_cache", &cache) == ARC_DOUBT) { free(preset.v); free(cache.v); return -1; }
    arc_add(dir, SEEN, &seen);
    for (size_t i = 0; i < n; i++) {
        unsigned long long h = arc_hash40(roots[i]);
        arc_keep(h, &now);
        if (!arc_has(&seen, h) && !arc_has(&preset, h)) { arc_keep(h, &preset); added++; }
        if (!arc_has(&cache, h)) { arc_keep(h, &cache); cached++; }
    }
    for (size_t i = 0; i < seen.n; i++) if (!arc_has(&now, seen.v[i])) *changed = 1;
    for (size_t i = 0; i < now.n; i++) if (!arc_has(&seen, now.v[i])) *changed = 1;
    int ok = !preset.full && !cache.full && !now.full;
    if (ok && added) ok = arc_put(dir, file, &preset);
    if (ok && cached) ok = arc_put(dir, "mod_cache", &cache);
    if (ok) arc_put(dir, SEEN, &now);   /* (last: what was not written is new again at the next start) */
    free(preset.v); free(cache.v); free(seen.v); free(now.v);
    return ok ? added : -1;
}
