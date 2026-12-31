/* The OpenSmash news in the game (gpu_news.h): the launcher's files read, the seen list, the start popup's timing
 * and the post's link opened in the browser.
 *
 * build/work/news/news.txt (UTF-8): one "key<TAB>value" line a field; an "id" line starts a post; keys id, title,
 * subtitle, text, button, url, page (a launcher page the button opens instead of the link: "ranked"), image (the
 * post's card's file name next to it), hit (one of the card's buttons: "act|back|fwd|close x y w h slant", in its
 * pixels; an older launcher's two more numbers are left), pic (a small picture in the strip under the card: "name x y w h",
 * gpu_news.h NEWS_PIC_*). In values "\n" is a line break and "\\" a backslash. A card (<id>.rgba) is its width and height as
 * little-endian u32, then width * height * 4 bytes RGBA, NEWS_PIC_W x NEWS_PIC_H at most. The launcher writes them
 * (OpenSmash.Core/NewsExport.cs); anything that breaks the rules is left out (a post with no id or no text, a card of
 * the wrong size, a button outside its card).
 *
 * The start popup comes when the main menu is first up. Tests: SSBU_NEWS_AT=<seconds> shows it that long after the start
 * instead (0.5 = at once), SSBU_NEWS=0 turns it off. */
#define _CRT_SECURE_NO_WARNINGS
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>

#include "host.h"
#include "gpu_news.h"
#include "input_seq.h"

int bench_on(void);   /* (hle_bench.c: the character test bench) */

#define NEWS_DIR "build/work/news/"
#define NEWS_PIC_W 3840
#define NEWS_PIC_H (2160 + 512)   /* (the card and its strip of small pictures) */
#define NEWS_FILE_MAX (256 * 1024)

static SRWLOCK load_lock = SRWLOCK_INIT;
static const News *volatile published;
static long long loaded_stamp = -1;
static unsigned pic_versions;

static void unescape(char *s) {
    char *o = s;
    for (; *s; s++) {
        if (*s == '\\' && s[1] == 'n') { *o++ = '\n'; s++; }
        else if (*s == '\\' && s[1] == '\\') { *o++ = '\\'; s++; }
        else if ((unsigned char)*s >= 32 || *s == '\n') *o++ = *s;   /* (other control characters out) */
    }
    *o = 0;
}

static void set(char *field, size_t size, const char *value) {
    snprintf(field, size, "%s", value);
    unescape(field);
}

/* A picture's file name as the launcher writes it: a plain name (letters, digits, - _ .) ending in .rgba. */
static int pic_name_ok(const char *s) {
    size_t n = strlen(s);
    if (n < 6 || n > 80 || strcmp(s + n - 5, ".rgba") || s[0] == '.') return 0;
    for (size_t i = 0; i < n; i++) {
        char c = s[i];
        if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_' || c == '.')) return 0;
    }
    return 1;
}

static void load_picture(NewsPost *p, const char *name) {
    if (!pic_name_ok(name)) return;
    char path[160];
    snprintf(path, sizeof path, NEWS_DIR "%s", name);
    FILE *f = fopen(path, "rb");
    if (!f) return;
    unsigned char hdr[8];
    unsigned char *px = NULL;
    if (fread(hdr, 1, 8, f) == 8) {
        unsigned w = hdr[0] | hdr[1] << 8 | hdr[2] << 16 | (unsigned)hdr[3] << 24, h = hdr[4] | hdr[5] << 8 | hdr[6] << 16 | (unsigned)hdr[7] << 24;
        if (w >= 8 && h >= 8 && w <= NEWS_PIC_W && h <= NEWS_PIC_H && (px = malloc((size_t)w * h * 4))) {
            if (fread(px, 1, (size_t)w * h * 4, f) == (size_t)w * h * 4) {
                p->rgba = px; p->w = w; p->h = h; p->version = ++pic_versions;
                px = NULL;
            }
        }
    }
    free(px);
    fclose(f);
}

static int post_ok(const NewsPost *p) { return p->id[0] && p->text[0]; }

/* (the card read) its buttons inside it, its small pictures inside the strip under it; else not there */
static void news_card_ok(NewsPost *p) {
    if (!p->rgba) return;
    if (p->view < 8 || p->view > p->h) p->hits = p->pics = 0;
    for (int i = 0; i < NEWS_ITEMS; i++) {
        const float *v = p->hit[i];
        if (p->hits >> i & 1 && (v[0] + v[2] > (float)p->w || v[1] + v[3] > (float)p->view))
            p->hits &= ~(1u << i);
    }
    for (int i = 0; i < NEWS_PICS; i++) {
        const float *v = p->pic[i];
        if (p->pics >> i & 1 && (v[0] + v[2] > (float)p->w || v[1] < (float)p->view || v[1] + v[3] > (float)p->h))
            p->pics &= ~(1u << i);
    }
}

/* A "hit" line: one of the card's buttons ("close 156 990 193.5 55.5 13.33"); checked against the picture once it is
 * read (news_card_ok). */
static void set_hit(NewsPost *p, const char *value) {
    static const char *const names[NEWS_ITEMS] = {"act", "back", "fwd", "close"};
    char name[8];
    float v[5];
    if (sscanf(value, "%7s %f %f %f %f %f", name, &v[0], &v[1], &v[2], &v[3], &v[4]) != 6) return;
    for (int i = 0; i < 5; i++)
        if (!isfinite(v[i])) return;
    if (v[0] < 0 || v[1] < 0 || v[2] < 1 || v[3] < 1 || v[4] < 0 || v[4] > v[2]) return;
    for (int i = 0; i < NEWS_ITEMS; i++)
        if (!strcmp(name, names[i])) { memcpy(p->hit[i], v, sizeof v); p->hits |= 1u << i; }
}

/* A "pic" line: one of the strip's small pictures ("label.close 8 1448 96 31"); checked once the picture is read. */
static void set_pic(NewsPost *p, const char *value) {
    static const char *const names[NEWS_PICS] = {"label.act", "label.back", "label.fwd", "label.close", "sub.act", "sub.back", "sub.fwd",
                                                 "sub.close", "page", "word.news", "letter.Y", "letter.X", "letter.A"};
    char name[16];
    float v[4];
    if (sscanf(value, "%15s %f %f %f %f", name, &v[0], &v[1], &v[2], &v[3]) != 5) return;
    for (int i = 0; i < 4; i++)
        if (!isfinite(v[i])) return;
    if (v[0] < 0 || v[1] < 0 || v[2] < 1 || v[3] < 1) return;
    for (int i = 0; i < NEWS_PICS; i++)
        if (!strcmp(name, names[i])) { memcpy(p->pic[i], v, sizeof v); p->pics |= 1u << i; }
}

static News *parse(char *text) {
    News *news = calloc(1, sizeof *news);
    if (!news) return NULL;
    NewsPost *p = NULL;
    char image[96] = "";
    for (char *line = text; line && *line;) {
        char *end = strchr(line, '\n');
        if (end) *end = 0;
        size_t len = strlen(line);
        if (len && line[len - 1] == '\r') line[len - 1] = 0;
        char *tab = strchr(line, '\t');
        if (tab) {
            *tab = 0;
            const char *key = line, *value = tab + 1;
            if (!strcmp(key, "id")) {
                if (p && post_ok(p)) { if (image[0]) load_picture(p, image); news_card_ok(p); news->n++; }
                p = NULL;
                image[0] = 0;
                if (news->n < NEWS_MAX) { p = &news->post[news->n]; memset(p, 0, sizeof *p); set(p->id, sizeof p->id, value); }
            } else if (p) {
                if (!strcmp(key, "title")) set(p->title, sizeof p->title, value);
                else if (!strcmp(key, "subtitle")) set(p->subtitle, sizeof p->subtitle, value);
                else if (!strcmp(key, "text")) set(p->text, sizeof p->text, value);
                else if (!strcmp(key, "button")) set(p->button, sizeof p->button, value);
                else if (!strcmp(key, "url")) { set(p->url, sizeof p->url, value); if (!news_url_ok(p->url)) p->url[0] = 0; }
                else if (!strcmp(key, "page")) { if (!strcmp(value, "ranked")) snprintf(p->page, sizeof p->page, "%s", value); }   /* (the launcher's pages the game may ask for) */
                else if (!strcmp(key, "image")) snprintf(image, sizeof image, "%s", value);
                else if (!strcmp(key, "hit")) set_hit(p, value);
                else if (!strcmp(key, "pic")) set_pic(p, value);
                else if (!strcmp(key, "view")) p->view = (unsigned)strtoul(value, NULL, 10);
            }
        }
        line = end ? end + 1 : NULL;
    }
    if (p && post_ok(p)) { if (image[0]) load_picture(p, image); news_card_ok(p); news->n++; }
    for (int i = 0; i < news->n; i++)
        if (!news->post[i].url[0] && !news->post[i].page[0]) news->post[i].button[0] = 0;   /* (no link and no page: no button) */
        else if (!news->post[i].button[0]) snprintf(news->post[i].button, sizeof news->post[i].button, "Open");
    return news;
}

const News *news_load(void) {
    static const News none;
    AcquireSRWLockExclusive(&load_lock);
    struct stat st;
    long long stamp = stat(NEWS_DIR "news.txt", &st) == 0 ? (long long)st.st_mtime * 1000003 + (long long)st.st_size : -2;
    if (stamp != loaded_stamp) {
        loaded_stamp = stamp;
        News *news = NULL;
        FILE *f = stamp != -2 ? fopen(NEWS_DIR "news.txt", "rb") : NULL;
        if (f) {
            char *text = malloc(NEWS_FILE_MAX + 1);
            if (text) {
                size_t n = fread(text, 1, NEWS_FILE_MAX, f);
                text[n] = 0;
                news = parse(text);
                free(text);
            }
            fclose(f);
        }
        /* (the posts read before stay where they are: the vsync thread may be drawing them) */
        if (news) published = news;
        else if (!published) published = &none;
        fprintf(stderr, "[news] %d post%s read from " NEWS_DIR "news.txt%s\n", published->n, published->n == 1 ? "" : "s", f ? "" : " (no file)");
    }
    const News *now = published ? published : &none;
    ReleaseSRWLockExclusive(&load_lock);
    return now;
}

const News *news_now(void) { return published; }

/* ---- seen and read ----------------------------------------------------------------------- */
/* Where the launcher keeps them (OpenSmash.Launcher/Program.cs GameFolder.ConfigFile): config/ once config/version.ini is there. */
static const char *list_path(const char *name, char *out, size_t size) {
    struct stat st;
    snprintf(out, size, "%s%s", stat("config/version.ini", &st) == 0 ? "config/" : "", name);
    return out;
}

static int list_has(const char *name, const char *id) {
    char path[64];
    FILE *f = fopen(list_path(name, path, sizeof path), "rb");
    if (!f) return 0;
    char line[160];
    int has = 0;
    while (!has && fgets(line, sizeof line, f)) {
        char *s = line, *e;
        while (*s == ' ' || *s == '\t') s++;
        if (*s == '#') continue;
        e = s + strlen(s);
        while (e > s && (e[-1] == '\n' || e[-1] == '\r' || e[-1] == ' ' || e[-1] == '\t')) *--e = 0;
        has = !strcmp(s, id);
    }
    fclose(f);
    return has;
}

static void list_add(const char *name, const char *head, const char *id) {
    if (!id[0] || list_has(name, id)) return;
    char path[64];
    list_path(name, path, sizeof path);
    struct stat st;
    int fresh = stat(path, &st) != 0;
    FILE *f = fopen(path, "ab");
    if (!f) return;
    if (fresh) fputs(head, f);
    fprintf(f, "%s\n", id);
    fclose(f);
}

int news_seen(const char *id) { return list_has("notices_seen.txt", id); }
void news_mark_seen(const char *id) { list_add("notices_seen.txt", "# launcher notices already shown (OpenSmash.Core/Notices.cs): one id a line\n", id); }
int news_read(const char *id) { return list_has("news_read.txt", id); }
static void news_mark_read(const char *id) {
    list_add("news_read.txt", "# news posts the player opened (OpenSmash.Core/Notices.cs ReadFile): one id a line\n", id);
}

/* The posts the player has opened, asked from the vsync thread (written by the news thread: files are not read there). */
#define READ_ASKS 8
static SRWLOCK read_lock = SRWLOCK_INIT;
static char read_ask[READ_ASKS][72];
static int read_asks;
static volatile LONG unread_now, main_menu_now, read_wake;
static const News *unread_of;   /* (the posts unread_mask is for: a bit a post not read yet) */
static LONG unread_mask;

void news_ask_read(const char *id) {
    AcquireSRWLockExclusive(&read_lock);
    int dup = 0;
    for (int i = 0; i < read_asks; i++) dup |= !strcmp(read_ask[i], id);
    if (!dup && read_asks < READ_ASKS) snprintf(read_ask[read_asks++], sizeof read_ask[0], "%s", id);
    ReleaseSRWLockExclusive(&read_lock);
    InterlockedExchange(&read_wake, 1);
}

/* (the news thread) the asks written, then whether a post is not read yet */
static void read_update(void) {
    char ids[READ_ASKS][72];
    AcquireSRWLockExclusive(&read_lock);
    int n = read_asks;
    memcpy(ids, read_ask, sizeof ids);
    read_asks = 0;
    ReleaseSRWLockExclusive(&read_lock);
    for (int i = 0; i < n; i++) {
        news_mark_read(ids[i]);
        fprintf(stderr, "[news] read: \"%s\"\n", ids[i]);
    }
    const News *news = news_load();
    LONG mask = 0;
    for (int i = 0; i < news->n && i < 31; i++)
        if (!news_read(news->post[i].id)) mask |= 1L << i;
    AcquireSRWLockExclusive(&read_lock);
    unread_of = news;
    unread_mask = mask;
    ReleaseSRWLockExclusive(&read_lock);
    InterlockedExchange(&unread_now, mask != 0);
}

int news_unread(void) { return unread_now; }

int news_first_unread(const News *n) {
    int first = -1;
    AcquireSRWLockExclusive(&read_lock);
    if (n && n == unread_of)
        for (int i = 0; i < n->n && i < 31 && first < 0; i++)
            if (unread_mask >> i & 1) first = i;
    ReleaseSRWLockExclusive(&read_lock);
    return first;
}
int news_on_main_menu(void) { return main_menu_now; }
static volatile LONG main_menu_entries;
static volatile LONG main_menu_since;   /* (GetTickCount64's low 32 bits: plain LONG interlocks everywhere) */
static volatile LONG main_menu_back;
int news_main_menu_entries(unsigned long long *since, int *back) {
    LONG n = InterlockedExchangeAdd(&main_menu_entries, 0);
    *back = InterlockedExchangeAdd(&main_menu_back, 0);
    ULONGLONG now = GetTickCount64();
    *since = now - (u32)((u32)now - (u32)InterlockedExchangeAdd(&main_menu_since, 0));
    return n;
}

/* ---- the start popup -------------------------------------------------------------------- */
/* Once a session, as the title screen is left (the press that leaves it), else when the main menu is first up. The game's current scene (game 13.0.5, found M127.6):
 * q = [main+0x523cd78], X = [q+0x20], p = [X+0x60] (0 between scenes), a u32 hash at p+8 and the name at p+0x10 -
 * the record the scenes' own handler reads as [[scene+0x78]+0x60] (main+0x22df530). Read from this thread with
 * ReadProcessMemory: a pointer that is stale for a moment (it is, at scene changes) gives a failed read, not a fault,
 * and the game's threads are not touched. */
static volatile LONG start_pick = -1;
static void start_show(void) {
    const News *news = news_load();
    read_update();
    int any = 0;   /* (a post not seen yet brings the popup, always on the first post: the others are a page away) */
    for (int i = 0; i < news->n; i++)
        if (!news_seen(news->post[i].id)) {
            news_mark_seen(news->post[i].id);   /* (as it is shown: a game closed now does not show it again) */
            fprintf(stderr, "[news] not seen yet: \"%s\": shown\n", news->post[i].id);
            any = 1;
        }
    if (any) InterlockedExchange(&start_pick, 0);
}

#ifdef _WIN32
#define SCENE_ROOT 0x710523cd78ull
#define MAIN_MENU_HASH 0x2f9a03cbu
static int scene_read(u64 a, void *out, size_t n) {
    SIZE_T got = 0;
    return a && ReadProcessMemory(GetCurrentProcess(), P(void, a), out, n, &got) && got == n;
}
/* The current scene's name ("" between scenes or when it cannot be read); its hash in *hash. */
static void scene_now(char name[32], u32 *hash) {
    u64 q = 0, x = 0, p = 0;
    name[0] = 0;
    *hash = 0;
    if (!scene_read(SCENE_ROOT, &q, 8) || !scene_read(q + 0x20, &x, 8) || !scene_read(x + 0x60, &p, 8) || !scene_read(p + 8, hash, 4) ||
        !scene_read(p + 0x10, name, 31)) { name[0] = 0; return; }
    name[31] = 0;
    for (int i = 0; i < 31 && name[i]; i++)
        if (name[i] < 32 || name[i] > 126) { name[i] = 0; break; }
}

int game_scene_now(char name[32]) { u32 hash; scene_now(name, &hash); return name[0] != 0; }   /* (also hle_arena.c, net_friends.c) */

/* Whether the main menu's top screen is up, not one of its sub-screens (Smash, Spirits, Games & More, Vault...): the
 * scene stays MainMenuScene in those. b = [[S+0x88]+0x58] (S = [X+0x148] the scene object, its +0x78 is X) holds
 * the menu's layout parts in 0x100-byte slots from b+0x100 (found M128.9/M128.10 by snapshots, game 13.0.5). The
 * background camera's part is the one whose own scale (+0x48) is 9, 9; its 3x4 matrix is at +0x70. Its slot is not
 * fixed: b+0x400 mostly, b+0x200 after some quick title -> menu -> Smash runs, so it is looked for; and after some quick
 * title returns b is another layout without it (M128.11): then the part is searched for in memory at its top pose as
 * the menu comes up, and kept for the visit while its scale stays 9, 9 (fresh: a new visit). On the top screen
 * that matrix is always scale 9, no rotation, at (-323, 326, -11303.68), also after title-screen returns; turned or
 * moved in every sub-screen and while it moves between them. (A float at +0xc0 of a camera object b lists only moves
 * during the camera's move and is 0 again in the sub-screen: not a sign.) A chain that does not read, no such part, or
 * a matrix without that look (scale 1..20, the length of its first row) counts as the top screen: the tab rather than none. *v: how far from the
 * top pose (under 1 on top), NAN not read. */
#define CAMERA_SCALE 0x4110000041100000ull   /* (9.0f, 9.0f) */

/* The camera part elsewhere in the game's memory: 9, 9 parts whose matrix looks like the menu camera's (scale 5..15,
 * depth -15000..-5000), at any pose: MainMenuScene can be entered on a sub-screen (Games & More after Training), where
 * no part is at the top pose. Every match, not the first: the top screen and each sub-screen have one, all turned and
 * moved together with the camera (game 13.0.5: six, only the top screen's is ever at the top pose), and a freed earlier
 * copy keeps its look (freed memory is not cleared). How many (at most CAMERA_MAX) put in out.
 * (~0.25 s: the news thread only.) */
#define CAMERA_MAX 32
static int camera_search(u64 out[CAMERA_MAX]) {
    int n_out = 0;
    static u8 buf[1 << 20];
    u8 *base = G2V(0);
    MEMORY_BASIC_INFORMATION mi;
    for (u8 *a = base + 0x6000000000ull; a < base + 0x7000000000ull; a = (u8 *)mi.BaseAddress + mi.RegionSize) {
        if (!VirtualQuery(a, &mi, sizeof mi)) break;
        if (mi.State != MEM_COMMIT || (mi.Protect & (PAGE_NOACCESS | PAGE_GUARD)) || !(mi.Protect & (PAGE_READWRITE | PAGE_READONLY | PAGE_EXECUTE_READWRITE)))
            continue;
        for (size_t off = 0; off < mi.RegionSize; off += sizeof buf - 0x100) {   /* (overlapping: a part across two reads) */
            size_t n = mi.RegionSize - off < sizeof buf ? mi.RegionSize - off : sizeof buf;
            SIZE_T got = 0;
            if (!ReadProcessMemory(GetCurrentProcess(), (u8 *)mi.BaseAddress + off, buf, n, &got)) continue;
            for (size_t i = 0; i + 0x100 <= got; i += 0x10) {
                u64 sc;
                float m[12];
                memcpy(&sc, buf + i + 0x48, 8);
                if (sc != CAMERA_SCALE) continue;
                memcpy(m, buf + i + 0x70, sizeof m);
                int fin = 1;
                for (int j = 0; j < 12; j++) if (!isfinite(m[j])) { fin = 0; break; }
                if (!fin) continue;
                u64 at = (u64)((u8 *)mi.BaseAddress + off + i - base);
                float rsc = hypotf(m[0], m[1]);
                if (rsc < 5 || rsc > 15 || m[11] > -5000 || m[11] < -15000) continue;
                if (n_out && out[n_out - 1] == at) continue;   /* (the overlap seen twice) */
                out[n_out++] = at;
                if (n_out == CAMERA_MAX) return n_out;
            }
            if (n < sizeof buf) break;
        }
    }
    return n_out;
}

/* How far a camera part's matrix (put in m) is from the top pose: under 1 on top, NAN when it does not read or has
 * no camera look (scale 1..20, the length of its first row: the Vault turns it a quarter). */
static float camera_off(u64 part, float m[12]) {
    static const float top[12] = {9, 0, 0, -323, 0, 9, 0, 326, 0, 0, 1, -11303.68f};
    static const float tol[12] = {0.05f, 0.05f, 0.05f, 1, 0.05f, 0.05f, 0.05f, 1, 0.05f, 0.05f, 0.05f, 1};
    if (!scene_read(part + 0x70, m, 12 * sizeof(float))) return NAN;
    float d = 0;
    for (int i = 0; i < 12; i++) {
        if (!isfinite(m[i])) return NAN;
        d = fmaxf(d, fabsf(m[i] - top[i]) / tol[i]);
    }
    float sc = hypotf(m[0], m[1]);
    return sc < 1 || sc > 20 ? NAN : d;
}

static int menu_top_now(float *v, int fresh) {
    /* The parts camera_search found this visit. first: the matrix when found; moved: seen elsewhere since (a freed copy
     * never is); was_top: seen at the top pose. Both: the top screen's own part, the one to go by. */
    static struct { u64 at; float first[12]; u8 moved, was_top; } cand[CAMERA_MAX];
    /* searched: when camera_search last ran. A search is a third of a second of one processor: half a second apart three
     * times after the scene, its layout or the found parts change or first move; then every 2 s for a while when all that was
     * found is off top, else 1 s for 4 misses and doubled up to 16 s; none while the top screen's own part is known. */
    static int ncand, misses, tries, seen_b, off_top, moving;
    static ULONGLONG searched;
    u64 q = 0, X = 0, S = 0, back = 0, s88 = 0, b = 0, part = 0, scale;
    float m[12];
    *v = NAN;
    if (fresh) ncand = 0, moving = 0, searched = 0, misses = 0, tries = 0, seen_b = 0, off_top = 0;
    if (scene_read(SCENE_ROOT, &q, 8) && scene_read(q + 0x20, &X, 8) && scene_read(X + 0x148, &S, 8) && scene_read(S + 0x78, &back, 8) &&
        back == X && scene_read(S + 0x88, &s88, 8) && scene_read(s88 + 0x58, &b, 8))
        for (int k = 0; k < 7 && !part; k++)
            if (scene_read(b + 0x100 + k * 0x100 + 0x48, &scale, 8) && scale == CAMERA_SCALE)
                part = b + 0x100 + k * 0x100;
    if (part) {
        float d = camera_off(part, m);
        if (isnan(d)) return 1;
        *v = d;
        return d < 1;
    }
    if (b && !seen_b) {   /* (the layout just appeared: looked at again at once) */
        seen_b = 1;
        if (!ncand) searched = 0, tries = 0;
    }
    int k2 = 0, own = 0;   /* (the found parts still 9, 9 stay) */
    for (int k = 0; k < ncand; k++)
        if (scene_read(cand[k].at + 0x48, &scale, 8) && scale == CAMERA_SCALE) {
            own |= cand[k].moved && cand[k].was_top;
            cand[k2++] = cand[k];
        }
    if (k2 < ncand) tries = 0;
    ncand = k2;
    ULONGLONG now = GetTickCount64(), wait = tries < 3 ? 500 : ncand && off_top ? (tries < 10 ? 2000 : 16000) : misses < 4 ? 1000 : misses < 8 ? 1000ull << (misses - 3) : 16000;
    if (!own && (!searched || now - searched >= wait)) {   /* (the top screen's part may not exist at the first search) */
        searched = now;
        u64 got[CAMERA_MAX];
        int n = camera_search(got), added = 0;
        if (tries < 10) tries++;
        for (int k = 0; k < n && ncand < CAMERA_MAX; k++) {
            int known = 0;
            for (int j = 0; j < ncand; j++) known |= cand[j].at == got[k];
            if (known || isnan(camera_off(got[k], cand[ncand].first))) continue;
            cand[ncand].at = got[k];
            cand[ncand].moved = cand[ncand].was_top = 0;
            ncand++, added++;
        }
        fprintf(stderr, "[news] camera search: %d found, %d new, %d kept, %llu ms\n", n, added, ncand, (unsigned long long)(GetTickCount64() - now));
        misses = added ? 0 : misses + 1;
    }
    if (!ncand) return 1;
    /* With the top screen's own part: it alone. Before it is known: the top screen when any found part is at the top pose. */
    float best = NAN, best_own = NAN;
    int any = 0;
    for (int k = 0; k < ncand; k++) {
        float d = camera_off(cand[k].at, m);
        if (isnan(d)) continue;
        for (int i = 0; i < 12 && !cand[k].moved; i++) cand[k].moved = fabsf(m[i] - cand[k].first[i]) > 0.01f;
        if (d < 1) cand[k].was_top = 1;
        any |= cand[k].moved;
        if (isnan(best) || d < best) best = d;
        if (cand[k].moved && cand[k].was_top && (isnan(best_own) || d < best_own)) best_own = d;
    }
    if (any && !moving) tries = 0;
    if (!own && !isnan(best_own)) fprintf(stderr, "[news] camera search: the top screen's own part is known, %d kept\n", ncand);
    moving = any;
    if (!isnan(best_own)) best = best_own;
    if (isnan(best)) return 1;
    *v = best;
    off_top = best >= 1;
    return best < 1;
}

/* For the rest of the game, after the start popup: whether the main menu is up (the NEWS tab and Y, gpu_menu.c), and
 * whether a post is not read yet (its light). The scene ten times a second; the files every two seconds, or at an ask. */
static int watch_only;   /* (news_watch_menu: no news in this run) */
static void main_menu_watch(void) {
    char last[32] = "";
    ULONGLONG files = 0;
    float last_v = NAN;
    int top_polls = 0, scene_was_on = 0, scene_on_prev = 0;
    for (;;) {
        char name[32];
        u32 hash;
        scene_now(name, &hash);
        if (strcmp(name, last)) {
            fprintf(stderr, "[news] scene \"%s\" at %llu ms\n", name, (unsigned long long)GetTickCount64());
            fflush(stderr);
            snprintf(last, sizeof last, "%s", name);
        }
        int scene_on = hash == MAIN_MENU_HASH && !strcmp(name, "MainMenuScene");
        float v = NAN;
        int top = scene_on && menu_top_now(&v, scene_on && !scene_on_prev);
        scene_on_prev = scene_on;
        if (scene_on && (isnan(v) != isnan(last_v) || (!isnan(v) && (v < 1) != (last_v < 1)))) {
            fprintf(stderr, "[news] menu camera %s at %llu ms\n", isnan(v) ? "not read" : v < 1 ? "top" : "off top", (unsigned long long)GetTickCount64());
            fflush(stderr);
        }
        last_v = v;
        top_polls = top ? top_polls + 1 : 0;
        LONG on = top_polls >= 2;   /* (held two polls: a screen change starts with the camera still at the top pose) */
        if (on && !main_menu_now) {
            InterlockedExchange(&main_menu_back, scene_was_on);   /* (back from a sub-screen, the scene never left) */
            InterlockedExchange(&main_menu_since, (LONG)(u32)GetTickCount64());
            InterlockedIncrement(&main_menu_entries);
        }
        InterlockedExchange(&main_menu_now, on);
        if (!scene_on) scene_was_on = 0;
        else if (on) scene_was_on = 1;
        ULONGLONG now = GetTickCount64();
        if (!watch_only && (InterlockedExchange(&read_wake, 0) || now - files >= 2000)) {
            files = now;
            read_update();
        }
        Sleep(100);
    }
}
#endif

static DWORD WINAPI start_thread(LPVOID arg) {
    DWORD ms = (DWORD)(uintptr_t)arg;
#ifdef _WIN32
    if (ms == (DWORD)-1) {   /* (no SSBU_NEWS_AT: as the title screen is left, else at the main menu once it has been up a second) */
        ULONGLONG t0 = GetTickCount64();
        int logged = 0, title = 0;
        char last[32] = "";
        for (int up = 0; up < 10;) {
            char name[32];
            u32 hash;
            scene_now(name, &hash);
            if (strcmp(name, last)) {
                fprintf(stderr, "[news] scene \"%s\" at %.1f s\n", name, (GetTickCount64() - t0) / 1000.0);
                fflush(stderr);
                snprintf(last, sizeof last, "%s", name);
            }
            if (!strcmp(name, "TitleScene")) title = 1;
            else if (title && name[0]) { fprintf(stderr, "[news] the title screen is left\n"); break; }
            up = hash == MAIN_MENU_HASH && !strcmp(name, "MainMenuScene") ? up + 1 : 0;
            if (up == 10) fprintf(stderr, "[news] the main menu is up\n");
            if (!logged && GetTickCount64() - t0 > 120000) {
                logged = 1;
                fprintf(stderr, "[news] no main menu after 2 minutes; still waiting\n");
            }
            Sleep(logged ? 1000 : title ? 20 : 100);   /* (often while the title is up: the popup comes with the press) */
        }
        start_show();
        main_menu_watch();
        return 0;
    }
#else
    if (ms == (DWORD)-1) ms = 8000;   /* (elsewhere: a while after the start) */
#endif
    Sleep(ms);
    start_show();
#ifdef _WIN32
    main_menu_watch();
#endif
    return 0;
}

static int started, watched;
void news_start(void) {
    if (started) return;
    started = 1;
    const char *off = getenv("SSBU_NEWS"), *at = getenv("SSBU_NEWS_AT");
    if (off && !strcmp(off, "0")) return;
    const char *scripted = getenv("SSBU_INPUT");
    if ((scripted && *scripted) || bench_on() || input_seq_on()) return;   /* (the popup takes the scripted input: tests stall at the main menu) */
    DWORD ms = (DWORD)-1;
    if (at && *at) {
        double s = atof(at);
        if (s < 0) s = 0;
        if (s > 600) s = 600;
        ms = (DWORD)(s * 1000);
    }
    HANDLE t = CreateThread(NULL, 0, start_thread, (LPVOID)(uintptr_t)ms, 0, NULL);
    if (t) { CloseHandle(t); watched = 1; }
}

/* (the friends' tab, gpu_friends.c) The main menu looked for with the news off too. */
#ifdef _WIN32
static DWORD WINAPI watch_thread(LPVOID unused) { (void)unused; main_menu_watch(); return 0; }
void news_watch_menu(void) {
    if (!started || watched) return;
    watched = watch_only = 1;
    HANDLE t = CreateThread(NULL, 0, watch_thread, NULL, 0, NULL);
    if (t) CloseHandle(t);
}
#else
void news_watch_menu(void) {}
#endif

int news_take_start(void) { return start_pick < 0 ? -1 : (int)InterlockedExchange(&start_pick, -1); }

/* ---- the link ---------------------------------------------------------------------------- */
int news_url_ok(const char *url) {
    size_t n = strlen(url);
    if (n <= 8 || n >= 300 || strncmp(url, "https://", 8)) return 0;
    for (size_t i = 0; i < n; i++) {
        char c = url[i];
        if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')) continue;
        if (!strchr("-._~:/?#[]@!$&()*+,;=%", c)) return 0;   /* (no blank, quote, < > \ ^ ` { | } or control character) */
    }
    return 1;
}

int news_open_url(const char *url) {
    if (!news_url_ok(url)) return 0;
    fprintf(stderr, "[news] opening %s\n", url);
#ifdef _WIN32
    wchar_t cmd[340];
    int k = _snwprintf(cmd, 340, L"explorer.exe \"");
    for (const char *s = url; *s && k < 336; s++) cmd[k++] = (wchar_t)(unsigned char)*s;   /* (ASCII only: news_url_ok) */
    cmd[k++] = L'"';
    cmd[k] = 0;
    STARTUPINFOW si = {sizeof si};
    PROCESS_INFORMATION pi;
    if (!CreateProcessW(NULL, cmd, NULL, NULL, FALSE, 0, NULL, NULL, &si, &pi)) return 0;
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return 1;
#else
    char cmd[400];
#ifdef __APPLE__
    snprintf(cmd, sizeof cmd, "open '%s' >/dev/null 2>&1 &", url);
#else
    snprintf(cmd, sizeof cmd, "xdg-open '%s' >/dev/null 2>&1 &", url);
#endif
    return system(cmd) == 0;
#endif
}

/* ---- a page of the launcher -------------------------------------------------------------------- */
#ifdef _WIN32
/* This folder's OpenSmash.exe started (it reads open_page.txt at its start): 2, or 0 when it could not be. */
static int start_launcher(const char *page) {
    wchar_t exe[MAX_PATH];
    DWORD k = GetFullPathNameW(L"OpenSmash.exe", MAX_PATH, exe, NULL);   /* (the game runs in the launcher's folder) */
    if (!k || k >= MAX_PATH || GetFileAttributesW(exe) == INVALID_FILE_ATTRIBUTES) {
        fprintf(stderr, "[news] launcher page \"%s\": no launcher running and no OpenSmash.exe here\n", page);
        return 0;
    }
    wchar_t cmd[MAX_PATH + 4];
    _snwprintf(cmd, MAX_PATH + 3, L"\"%s\"", exe);
    cmd[MAX_PATH + 3] = 0;
    STARTUPINFOW si = {sizeof si};
    PROCESS_INFORMATION pi;
    if (!CreateProcessW(exe, cmd, NULL, NULL, FALSE, DETACHED_PROCESS | CREATE_BREAKAWAY_FROM_JOB, NULL, NULL, &si, &pi) &&
        !CreateProcessW(exe, cmd, NULL, NULL, FALSE, DETACHED_PROCESS, NULL, NULL, &si, &pi)) {
        fprintf(stderr, "[news] launcher page \"%s\": could not start OpenSmash.exe (%lu)\n", page, GetLastError());
        return 0;
    }
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    fprintf(stderr, "[news] launcher page \"%s\": started OpenSmash.exe\n", page);
    return 2;
}
#endif

int news_open_page(const char *page) {
    if (strcmp(page, "ranked")) return 0;
    FILE *f = fopen(NEWS_DIR "open_page.txt.tmp", "wb");
    if (!f) return 0;
    fprintf(f, "%s\n", page);
    fclose(f);
#ifdef _WIN32
    if (!MoveFileExW(L"" NEWS_DIR "open_page.txt.tmp", L"" NEWS_DIR "open_page.txt", MOVEFILE_REPLACE_EXISTING)) return 0;
    /* (the launcher may come in front of the game: this process is in front, so it can let it) */
    AllowSetForegroundWindow(ASFW_ANY);
    HANDLE m = OpenMutexW(SYNCHRONIZE, FALSE, L"Global\\OpenSmashLauncher");   /* (OpenSmash.Launcher/Program.cs: one launcher) */
    if (m) {
        CloseHandle(m);
        /* (a launcher of another install would hold it too and not read this folder's file; one started from here would
         * stop on the same mutex, so nothing better can be done than asking) */
        fprintf(stderr, "[news] launcher page \"%s\": asked the running launcher\n", page);
        return 1;
    }
    return start_launcher(page);
#else
    if (rename(NEWS_DIR "open_page.txt.tmp", NEWS_DIR "open_page.txt")) return 0;
    fprintf(stderr, "[news] launcher page \"%s\": asked (a running launcher only)\n", page);
    return 1;
#endif
}
