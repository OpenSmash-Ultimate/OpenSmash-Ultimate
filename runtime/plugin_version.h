/* (0.5.5, SSBU_PLUGIN_VERSION_WARN, default on; 0 = not said, as 0.5.4) Plugins built for game 13.0.4 on 13.0.5
 * (hle_skyline.c, host.c crash_blame). A function hook at a 13.0.4 address that misses a function start is moved by
 * hle_skyline.c's MOVED_IN_13_0_5 table - which proves the plugin was built for 13.0.4 - but its inline hooks and the
 * game addresses its own code computes cannot be moved. cupheadplugin (a Smashline 1.6 plugin with a hook at the
 * 13.0.4 address main+0x33bd9c0) crashed in its own code on 9 PCs from 28/11 to 30/11. Such a plugin is said once at
 * its first moved hook, and a crash report that names it as the plugin a crash is in says it was built for 13.0.4.
 * Plain table work over names, so that tests/test_plugin_version.py can run it alone. */
#pragma once
#include <string.h>

#define PV_MAX 64
typedef struct PluginVersions {
    struct { char name[48]; int moved; } p[PV_MAX];
    int n;
} PluginVersions;

/* The entry of plugin `name` (n characters, not ended), made if new; -1: none (the table full, the name too long). */
static inline int pv_find(PluginVersions *t, const char *name, size_t n, int make) {
    if (!n || n >= sizeof t->p[0].name) return -1;
    for (int i = 0; i < t->n; i++)
        if (strlen(t->p[i].name) == n && !memcmp(t->p[i].name, name, n)) return i;
    if (!make || t->n >= PV_MAX) return -1;
    memcpy(t->p[t->n].name, name, n);
    t->p[t->n].name[n] = 0;
    t->p[t->n].moved = 0;
    return t->n++;
}
/* A function hook of the plugin was moved (a 13.0.4 address). 1: its first (say it now). */
static inline int pv_moved(PluginVersions *t, const char *name, size_t n) {
    int i = pv_find(t, name, n, 1);
    return i >= 0 && ++t->p[i].moved == 1;
}
/* 1: the plugin is known to be built for 13.0.4 (one of its function hooks was moved). */
static inline int pv_old(PluginVersions *t, const char *name, size_t n) {
    int i = pv_find(t, name, n, 0);
    return i >= 0 && t->p[i].moved > 0;
}
