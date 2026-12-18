/* runtime/hle_web_picks.c on its own, for tests/test_web_picks.py: a page (and the script beside it) read as hle_applet.c
 * reads a plugin's offline web page, and the URL made from picks.
 *
 *   Windows: clang-cl /O1 <cc.BASE_CFLAGS> tools/dev/webpickstest.c runtime/hle_web_picks.c
 *   Linux, macOS: clang -O1 -I runtime tools/dev/webpickstest.c runtime/hle_web_picks.c
 *
 *   webpickstest PAGE SCRIPT|- [PLAY CYCLE ON...]
 * prints "picks OK N NCYCLE MAX|TITLE", then "toggle ID|LABEL|HELP" a switch and "cycle ID|LABEL|HELP" an overhaul;
 * with PLAY (1 Play, 0 backed out), CYCLE (the overhaul's place) and the places of the switches on, "url URL" and "names NAMES".
 * Made-up pages only. */
#define _CRT_SECURE_NO_WARNINGS
#include "../../runtime/hle_web_picks.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static char *slurp(const char *path) {
    if (!strcmp(path, "-")) return NULL;
    FILE *f = fopen(path, "rb");
    if (!f) return NULL;
    fseek(f, 0, SEEK_END);
    long n = ftell(f);
    fseek(f, 0, SEEK_SET);
    char *t = (char *)malloc((size_t)n + 1);
    if (t && fread(t, 1, (size_t)n, f) == (size_t)n) t[n] = 0;
    fclose(f);
    return t;
}

int main(int argc, char **argv) {
    if (argc < 3) { fprintf(stderr, "webpickstest PAGE SCRIPT|- [PLAY CYCLE ON...]\n"); return 2; }
    char *html = slurp(argv[1]), *js = slurp(argv[2]);
    if (!html) { fprintf(stderr, "no page %s\n", argv[1]); return 2; }
    static WebPicks w;
    int ok = web_picks_read(html, js, &w);
    printf("picks %d %d %d %d|%s\n", ok, w.n, w.ncycle, w.max_on, w.title);
    for (int k = 0; k < w.n; k++) printf("toggle %s|%s|%s\n", w.toggles[k].id, w.toggles[k].label, w.toggles[k].help);
    for (int k = 0; k < w.ncycle; k++) printf("cycle %s|%s|%s\n", w.cycle[k].id, w.cycle[k].label, w.cycle[k].help);
    if (argc >= 5) {
        int on[MENU_PICKS] = {0};
        for (int i = 5; i < argc; i++) {
            int k = atoi(argv[i]);
            if (k >= 0 && k < MENU_PICKS) on[k] = 1;
        }
        char url[0x1000];
        web_picks_url(&w, atoi(argv[3]), on, atoi(argv[4]), url, sizeof url);
        printf("url %s\n", url);
        web_picks_names(&w, on, atoi(argv[4]), url, sizeof url);
        printf("names %s\n", url);
    }
    free(html);
    free(js);
    return 0;
}
