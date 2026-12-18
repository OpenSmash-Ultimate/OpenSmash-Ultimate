/* A plugin's offline web page that is a list of switches - HDR's custom game modes - read so the settings menu can
 * show it (gpu_menu.c menu_picks_run), and the answer the page would have given (hle_applet.c ShowOfflineHtmlPage). */
#pragma once
#include <stddef.h>
#include "gpu_menu.h"

typedef struct WebPicks {
    char title[160];
    MenuPick toggles[MENU_PICKS], cycle[8];   /* (cycle[0]: "none", its id empty; its label names the row) */
    int n, ncycle, max_on;
} WebPicks;

/* html: the page; js: the script beside it (toggles.js; NULL: none). 1 if the page is a list of switches (w filled),
 * else 0. Switches whose id or name starts with "todo" are left out: HDR crashes on an id it does not know. */
int web_picks_read(const char *html, const char *js, WebPicks *w);
/* The URL the page goes to: "http://localhost/" with, after Play (play 1), the overhaul's id (cycle_at above 0) and
 * the ids of the switches on, joined by '-'. Its length. */
size_t web_picks_url(const WebPicks *w, int play, const int *on, int cycle_at, char *url, size_t cap);
/* What is on, as the page names it: "Smash 64, Hitfalling" (the overhaul first), "" for none. Its length. */
size_t web_picks_names(const WebPicks *w, const int *on, int cycle_at, char *out, size_t cap);
