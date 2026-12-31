/* The desktop's "performance" power profile while the game is open (Linux).
 *
 * In the "balanced" profile the processor sees a game that works a few milliseconds a frame, and lowers its clock: an
 * i5-7400 ran the fights at 1.8 GHz of its 3.3, and frames came late. The service behind the desktop's own power
 * switch (power-profiles-daemon, or tuned-ppd on Fedora) lets a program hold a profile: HoldProfile. The hold belongs
 * to the program's connection to the system bus, so it goes away with the game however that ends, a crash or a kill
 * too, and the profile the player had chosen is back. No setting is written and no password is asked.
 *
 * Asked for on a thread of its own, once the window is there. Not asked for:
 *   - with "power-saver" chosen: that is the player's own wish;
 *   - on battery (a handheld, a laptop off its charger);
 *   - with SSBU_POWER_PROFILE=0. SSBU_POWER_PROFILE=1 asks in the two cases above too.
 * libdbus is opened if the system has it (no header, no link: the few functions used are declared here). Without it,
 * without the service or when it says no, one log line and the game goes on. */
#include <dirent.h>
#include <dlfcn.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>

typedef struct DBusConnection DBusConnection;
typedef struct DBusMessage DBusMessage;
typedef struct { const char *name, *message; unsigned bits; void *padding; } DBusError;   /* (dbus-errors.h) */
typedef struct { void *p[2]; uint32_t u; int i[8]; void *q[3]; } DBusMessageIter;         /* (dbus-message.h: no smaller) */

static struct {
    void (*error_init)(DBusError *);
    void (*error_free)(DBusError *);
    DBusConnection *(*open_private)(const char *, DBusError *);
    unsigned (*bus_register)(DBusConnection *, DBusError *);
    void (*exit_on_disconnect)(DBusConnection *, unsigned);
    void (*conn_close)(DBusConnection *);
    void (*conn_unref)(DBusConnection *);
    DBusMessage *(*new_call)(const char *, const char *, const char *, const char *);
    unsigned (*append_args)(DBusMessage *, int, ...);
    DBusMessage *(*call)(DBusConnection *, DBusMessage *, int, DBusError *);
    void (*msg_unref)(DBusMessage *);
    unsigned (*iter_init)(DBusMessage *, DBusMessageIter *);
    int (*iter_type)(DBusMessageIter *);
    void (*iter_recurse)(DBusMessageIter *, DBusMessageIter *);
    void (*iter_basic)(DBusMessageIter *, void *);
} d;

static int load(void) {
    static const char *const names[] = {
        "dbus_error_init", "dbus_error_free", "dbus_connection_open_private", "dbus_bus_register", "dbus_connection_set_exit_on_disconnect",
        "dbus_connection_close", "dbus_connection_unref", "dbus_message_new_method_call", "dbus_message_append_args",
        "dbus_connection_send_with_reply_and_block", "dbus_message_unref", "dbus_message_iter_init", "dbus_message_iter_get_arg_type",
        "dbus_message_iter_recurse", "dbus_message_iter_get_basic"};
    _Static_assert(sizeof d == sizeof names, "one name for each function");
    void *lib = dlopen("libdbus-1.so.3", RTLD_NOW | RTLD_LOCAL);
    if (!lib) return 0;
    for (size_t i = 0; i < sizeof names / sizeof *names; i++) {
        void *f = dlsym(lib, names[i]);
        if (!f) return 0;
        memcpy((char *)&d + i * sizeof f, &f, sizeof f);
    }
    void (*threads)(void);
    *(void **)&threads = dlsym(lib, "dbus_threads_init_default");   /* (SDL uses libdbus on its own thread) */
    if (threads) threads();
    return 1;
}

/* The system bus: its usual place, or the PC's own as a distrobox container sees it (an install on an image-based system). */
static DBusConnection *connect_bus(void) {
    const char *env = getenv("DBUS_SYSTEM_BUS_ADDRESS");
    const char *const at[] = {env && *env ? env : "unix:path=/run/dbus/system_bus_socket", "unix:path=/run/host/run/dbus/system_bus_socket"};
    for (int i = 0; i < 2; i++) {
        DBusError e;
        d.error_init(&e);
        DBusConnection *c = d.open_private(at[i], &e);
        if (c) {
            d.exit_on_disconnect(c, 0);   /* (libdbus ends the program when the bus goes, if not told) */
            if (d.bus_register(c, &e)) return c;
            d.conn_close(c);
            d.conn_unref(c);
        }
        d.error_free(&e);
    }
    return NULL;
}

/* One battery that is giving power: the PC runs on it. (A controller's or a mouse's has the scope "Device".) */
static int on_battery(void) {
    DIR *dir = opendir("/sys/class/power_supply");
    int found = 0;
    for (struct dirent *f; dir && !found && (f = readdir(dir));) {
        static const char *const what[] = {"scope", "status"};
        char v[2][32] = {"", ""};
        if (f->d_name[0] == '.') continue;
        for (int i = 0; i < 2; i++) {
            char path[400];
            snprintf(path, sizeof path, "/sys/class/power_supply/%s/%s", f->d_name, what[i]);
            FILE *p = fopen(path, "r");
            if (!p) continue;
            if (!fgets(v[i], sizeof v[i], p)) v[i][0] = 0;
            fclose(p);
        }
        found = strncmp(v[0], "Device", 6) && !strncmp(v[1], "Discharging", 11);
    }
    if (dir) closedir(dir);
    return found;
}

/* The profile now, into out: 1, or 0 when the service is not there under this name. */
static int active_profile(DBusConnection *c, const char *name, const char *path, char *out, size_t size) {
    DBusError e;
    d.error_init(&e);
    const char *prop = "ActiveProfile", *got = NULL;
    DBusMessage *m = d.new_call(name, path, "org.freedesktop.DBus.Properties", "Get"), *r = NULL;
    if (m && d.append_args(m, 's', &name, 's', &prop, 0)) r = d.call(c, m, 5000, &e);
    if (m) d.msg_unref(m);
    if (r) {
        DBusMessageIter it, v;
        if (d.iter_init(r, &it) && d.iter_type(&it) == 'v') {
            d.iter_recurse(&it, &v);
            if (d.iter_type(&v) == 's') { d.iter_basic(&v, &got); snprintf(out, size, "%s", got); }
        }
        d.msg_unref(r);
    }
    d.error_free(&e);
    return got != NULL;
}

static void *hold(void *forced) {
    static const char *const at[2][2] = {{"org.freedesktop.UPower.PowerProfiles", "/org/freedesktop/UPower/PowerProfiles"},
                                         {"net.hadess.PowerProfiles", "/net/hadess/PowerProfiles"}};
    char now[64] = "";
    if (!forced && on_battery()) { fprintf(stderr, "[power] on battery: the power profile stays as it is\n"); return NULL; }
    DBusConnection *c = load() ? connect_bus() : NULL;
    int k = 0;
    while (c && k < 2 && !active_profile(c, at[k][0], at[k][1], now, sizeof now)) k++;
    if (!c || k == 2) {
        fprintf(stderr, "[power] no power profile service here (%s): the profile stays as it is\n", !d.call ? "no libdbus" : !c ? "no system bus" : "not on the bus");
    } else if (!forced && !strcmp(now, "power-saver")) {
        fprintf(stderr, "[power] the power saver profile is on: it stays (SSBU_POWER_PROFILE=1: performance while the game is open)\n");
    } else {
        const char *profile = "performance", *why = "Super Smash Bros. Ultimate is open", *app = "opensmash";
        DBusError e;
        d.error_init(&e);
        DBusMessage *m = d.new_call(at[k][0], at[k][1], at[k][0], "HoldProfile"), *r = NULL;
        if (m && d.append_args(m, 's', &profile, 's', &why, 's', &app, 0)) r = d.call(c, m, 5000, &e);
        if (m) d.msg_unref(m);
        if (r) {
            fprintf(stderr, "[power] performance profile held while the game is open (it was %s; SSBU_POWER_PROFILE=0: not asked for)\n", now);
            d.msg_unref(r);
            return NULL;   /* (the connection stays open: the hold ends with it) */
        }
        fprintf(stderr, "[power] the performance profile was refused (%s): %s stays\n", e.message ? e.message : "no answer", now);
        d.error_free(&e);
    }
    if (c) { d.conn_close(c); d.conn_unref(c); }
    return NULL;
}

/* (window.c, once the game's window is open) */
void rt_power_profile_hold(void) {
    const char *v = getenv("SSBU_POWER_PROFILE");
    if (v && *v == '0') return;
    pthread_t t;
    if (!pthread_create(&t, NULL, hold, v && *v ? (void *)1 : NULL)) pthread_detach(t);
}
