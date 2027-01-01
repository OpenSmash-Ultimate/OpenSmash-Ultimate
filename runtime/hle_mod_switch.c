/* The mods' switches (mod_switch.h): the game's start (a pending apply, the code patches' switch,
 * rt_code_patches_on) and the settings menu's Mods page (each mod on or off through
 * tools/os_mods.py, which writes mods/mods.json). (Not an HLE of anything: named hle_ so every
 * build's runtime file pattern takes it.)
 *
 * The paths are the port's: <root>/mods/mods.json, <root>/dump/skyline/mods.txt (the mods the
 * last apply turned on, which ARCropolis' mods: mount reads, hle_fs.c), <root>/dump/mods/apply_pending
 * (os_mods.py switch's: apply at the next start), with <root> two folders above the data folder
 * (dump/modules). The Python is the one the launchers find (tools/find_python.bat): the prepared venv or bundled Python,
 * else python on the PATH (python3 on Linux and macOS, or deps/venv's). */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#ifndef _WIN32
#include <spawn.h>
#include <sys/stat.h>
#include <sys/wait.h>
#include <unistd.h>
extern char **environ;
#endif

#include "host.h"
#include "links.h"
#include "swap.h"
#include "mod_switch.h"

static char root[1024];          /* the port's folder (no slash at its end) */
static int code_patches = -1;    /* rt_code_patches_on's, from mods_start */
static int running = -1;         /* mods the game runs (dump/skyline/mods.txt) */

static void root_from(const char *data_dir) {
    char rel[1100];
    snprintf(rel, sizeof rel, "%s/../..", data_dir && *data_dir ? data_dir : "dump/modules");
#ifdef _WIN32
    if (!GetFullPathNameA(rel, sizeof root, root, NULL)) snprintf(root, sizeof root, "%s", rel);
#else
    /* (realpath with its own buffer: a caller's must hold PATH_MAX, and glibc's _FORTIFY_SOURCE - Gentoo's and others'
     * default - aborts the game with "buffer overflow detected" when it is smaller, as root's 1024 is: #516) */
    char *full = realpath(rel, NULL);
    snprintf(root, sizeof root, "%s", full ? full : rel);
    free(full);
#endif
    size_t n = strlen(root);
    while (n > 1 && (root[n - 1] == '/' || root[n - 1] == '\\')) root[--n] = 0;
}

static char *read_all(const char *path, size_t limit) {
    FILE *f = fopen(path, "rb");
    if (!f) return NULL;
    char *t = malloc(limit + 1);
    size_t n = t ? fread(t, 1, limit, f) : 0;
    fclose(f);
    if (t) t[n] = 0;
    return t;
}

static int exists(const char *path) {
#ifdef _WIN32
    return GetFileAttributesA(path) != INVALID_FILE_ATTRIBUTES;
#else
    struct stat st;
    return stat(path, &st) == 0;
#endif
}

/* ---- running tools/os_mods.py ---- */
/* The command line (Windows) or argv (else) of a script of tools/ with these arguments. */
#ifdef _WIN32
static int run_command(char *cmd, DWORD wait_ms, void (*tick)(unsigned ms)) {
    STARTUPINFOA si = {sizeof si};
    si.dwFlags = STARTF_USESTDHANDLES;
    si.hStdInput = GetStdHandle(STD_INPUT_HANDLE);
    si.hStdOutput = GetStdHandle(STD_ERROR_HANDLE);   /* (its lines in the log, among the game's) */
    si.hStdError = GetStdHandle(STD_ERROR_HANDLE);
    PROCESS_INFORMATION pi;
    if (!CreateProcessA(NULL, cmd, NULL, NULL, TRUE, CREATE_NO_WINDOW, NULL, root, &si, &pi)) {
        fprintf(stderr, "[mods] could not run %s (error %lu)\n", cmd, GetLastError());
        return -1;
    }
    DWORD code = (DWORD)-1;
    ULONGLONG t0 = GetTickCount64();
    DWORD w;
    while ((w = WaitForSingleObject(pi.hProcess, tick ? 200 : wait_ms)) == WAIT_TIMEOUT && tick && GetTickCount64() - t0 < wait_ms)
        tick((unsigned)(GetTickCount64() - t0));
    if (w == WAIT_OBJECT_0) GetExitCodeProcess(pi.hProcess, &code);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return (int)code;
}
/* Catalog generation can succeed with a bare Python while installation and
 * live loading both import the full tools stack. Choose once, before either
 * operation, and never retry a partially executed install. */
static INIT_ONCE python_once = INIT_ONCE_STATIC_INIT;
static char tools_python[1100];
static int packages_ready;
static BOOL CALLBACK choose_python(PINIT_ONCE once, PVOID param, PVOID *context) {
    (void)once; (void)param; (void)context;
    char venv[1100], bundled[1100], file[1100], saved[1100] = "", cmd[1500];
    snprintf(venv, sizeof venv, "%s\\deps\\venv\\Scripts\\python.exe", root);
    snprintf(bundled, sizeof bundled, "%s\\deps\\python\\python.exe", root);
    snprintf(file, sizeof file, "%s\\build\\python_path.txt", root);
    char *text = read_all(file, 1024);
    if (text) {
        char *start = text + strspn(text, " \"");
        size_t n = strcspn(start, "\r\n\"");
        while (n && start[n-1] == ' ') n--;
        snprintf(saved, sizeof saved, "%.*s", (int)n, start);
        free(text);
    }
    snprintf(file, sizeof file, "%s\\deps\\venv\\.opensmash-ready", root);
    const char *choices[] = {exists(file) ? venv : "", saved, bundled, venv, "python"};
    for (unsigned i = 0; i < sizeof choices / sizeof choices[0]; i++) {
        const char *py = choices[i];
        if (!*py || (strcmp(py, "python") && !exists(py))) continue;
        int seen = 0;
        for (unsigned j = 0; j < i; j++) if (!_stricmp(py, choices[j])) seen = 1;
        if (seen) continue;
        if (!*tools_python) snprintf(tools_python, sizeof tools_python, "%s", py);
        snprintf(cmd, sizeof cmd, "\"%s\" -c \"import sys; from Cryptodome.Cipher import AES; "
                 "__import__('compression.zstd' if sys.version_info >= (3,14) else 'zstandard'); "
                 "__import__('tomllib' if sys.version_info >= (3,11) else 'tomli')\"", py);
        if (!run_command(cmd, 60000, NULL)) {   /* (a PC busy with something else: what is there was said to be missing after 10 s) */
            snprintf(tools_python, sizeof tools_python, "%s", py);
            packages_ready = 1;
            fprintf(stderr, "[mods] Python for mod tools: %s\n", py);
            return TRUE;
        }
    }
    fprintf(stderr, "[mods] No Python has all the required packages. Run the launcher's Python setup.\n");
    return TRUE;
}
int mods_tools_ready(void) {
    InitOnceExecuteOnce(&python_once, choose_python, NULL, NULL);
    return packages_ready;
}
static int run_script(const char *script, const char *args, DWORD wait_ms, void (*tick)(unsigned ms)) {
    char cmd[3600];
    mods_tools_ready();
    snprintf(cmd, sizeof cmd, "\"%s\" \"%s\\tools\\%s\" %s", tools_python, root, script, args);
    return run_command(cmd, wait_ms, tick);
}
static int run_python(const char *args, DWORD wait_ms) { return run_script("os_mods.py", args, wait_ms, NULL); }
int mods_run_script(const char *script, const char *args, unsigned wait_ms, void (*tick)(unsigned ms)) { return run_script(script, args, wait_ms, tick); }
#else
static int run_python(const char *args, DWORD wait_ms) {
    (void)wait_ms;   /* (waited for: an apply ends) */
    char py[1100], script[1100], a[4][200];
    const char *argv[8];
    int argc = 0, k = 0;
    snprintf(py, sizeof py, "%s/deps/venv/bin/python3", root);
    if (!exists(py)) snprintf(py, sizeof py, "%s/deps/python/bin/python3", root);
    if (!exists(py)) snprintf(py, sizeof py, "python3");
    snprintf(script, sizeof script, "%s/tools/os_mods.py", root);
    argv[argc++] = py;
    argv[argc++] = script;
    /* args: words, a quoted one as one (mod_switch_name_ok's names have no quote inside) */
    for (const char *s = args; *s && k < 4;) {
        while (*s == ' ') s++;
        if (!*s) break;
        size_t l = 0;
        if (*s == '"') { for (s++; *s && *s != '"' && l + 1 < sizeof a[k]; s++) a[k][l++] = *s; if (*s == '"') s++; }
        else for (; *s && *s != ' ' && l + 1 < sizeof a[k]; s++) a[k][l++] = *s;
        a[k][l] = 0;
        argv[argc++] = a[k++];
    }
    argv[argc] = NULL;
    pid_t pid;
    if (posix_spawnp(&pid, py, NULL, NULL, (char *const *)argv, environ)) {
        fprintf(stderr, "[mods] could not run %s %s\n", py, script);
        return -1;
    }
    int status = 0;
    if (waitpid(pid, &status, 0) < 0 || !WIFEXITED(status)) return -1;
    return WEXITSTATUS(status);
}
#endif

int mods_run_tool(const char *args, unsigned wait_ms) { return run_python(args, wait_ms); }   /* (hle_mod_share.c) */

/* ---- the game's start ---- */
/* Whether mods/ or skyline/plugins hold another folder or plugin than at the last apply, which lists them in
 * dump/skyline/folders.txt (tools/mods.py folders_seen: "m <mod>", "p <size> <plugin>"). Only where plugins run live:
 * elsewhere a new one has to be built, and the launcher asks. */
static char *new_name;   /* (mods_folders_changed: the first one found new goes there) */
static size_t new_size;
static int folder_lines(const char *dir, const char *seen, int plugins) {   /* (their number; -1: one that is not in `seen`) */
    char pat[1300], line[700];
    WIN32_FIND_DATAA fd;
    int n = 0;
    snprintf(pat, sizeof pat, "%s/%s/*", root, dir);
    HANDLE h = FindFirstFileA(pat, &fd);
    if (h == INVALID_HANDLE_VALUE) return 0;
    snprintf(pat, sizeof pat, "%s/%s", root, dir);
    do {
        const char *nm = fd.cFileName;
        size_t l = strlen(nm);
        int isdir = (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
        uint64_t size = (uint64_t)fd.nFileSizeHigh << 32 | fd.nFileSizeLow;
        if (!plugins && !isdir && l > 4 && (!_stricmp(nm + l - 4, ".zip") || !_stricmp(nm + l - 4, ".rar") || !_stricmp(nm + l - 3, ".7z"))) {
            if (new_name) snprintf(new_name, new_size, "%s", nm);
            n = -1;   /* (a download put there as it is: os_mods.py take_in unpacks it) */
            break;
        }
        if (nm[0] == '.' || isdir == plugins || !link_followed(pat, &fd, &size)) continue;
        if (plugins) {
            if (l < 5 || _stricmp(nm + l - 4, ".nro")) continue;
            snprintf(line, sizeof line, "\np %llu %s\n", (unsigned long long)size, nm);
        } else {
            if (l > 8 && !strcmp(nm + l - 8, ".hdr-old")) continue;
            snprintf(line, sizeof line, "\nm %s\n", nm);
        }
        if (!strstr(seen, line)) {
            if (new_name) snprintf(new_name, new_size, "%s", nm);
            n = -1;
        } else n++;
    } while (n >= 0 && FindNextFileA(h, &fd));
    FindClose(h);
    return n;
}
static int folders_changed(void) {
    char path[1200];
    const char *off = getenv("SSBU_MODS_SCAN");   /* (0: not looked at) */
    if (off && *off == '0') return 0;
    snprintf(path, sizeof path, "%s/dump/skyline/live_plugins.txt", root);
    if (!exists(path)) return 0;
    snprintf(path, sizeof path, "%s/dump/skyline/folders.txt", root);
    char *seen = read_all(path, 4 << 20);
    if (!seen) return 1;
    int lines = -1, mods = folder_lines("mods", seen, 0), plugins = folder_lines("skyline/plugins", seen, 1);
    for (char *s = seen; *s; s++) lines += *s == '\n';   /* (it begins with an empty one) */
    free(seen);
    return mods < 0 || plugins < 0 || mods + plugins != lines;
}
int mods_folders_changed(char *name, size_t n) {   /* (hle_swap.c's thread, once the start's look is over) */
    name[0] = 0;
    new_name = name; new_size = n;
    int changed = folders_changed();
    new_name = NULL;
    return changed;
}

/* ---- mods for the game that is open (hle_swap.c, hle_open_add.c) ---- */
static char *plugins_first;      /* dump/skyline/live_plugins.txt as the game started */
const char *mods_root(void) { return root; }
static char *skyline_file(const char *name) {
    char path[1200];
    snprintf(path, sizeof path, "%s/dump/skyline/%s", root, name);
    return read_all(path, 4 << 20);
}
int mods_apply_now(void) {   /* (what the next start would do; 1: done) */
    char path[1200];
    int code = run_python("apply", 15 * 60 * 1000);
    if (code) { fprintf(stderr, "[mods] the apply did not finish (code %d)\n", code); return 0; }
    snprintf(path, sizeof path, "%s/dump/mods/apply_pending", root);
    remove(path);
    return 1;
}
const char *fs_mod_listed(int i, int *since);   /* (hle_fs.c) */
int fs_mod_session(const char *root);           /* (hle_fs.c) another player's, here for this session: not in mods/ */
static const char *next_line(const char *s, char *line, size_t n) {
    size_t l = strcspn(s, "\r\n");
    snprintf(line, n, "%.*s", (int)l, s);
    s += l;
    return s + strspn(s, "\r\n");
}
/* The mods the last apply turned on that this game does not have, a line each in `names`: how many. -1: that is not all that
 * changed (a mod or a plugin taken away, another plugin of the player's own, the code patches' switch), so the game has to start anew. */
int mods_new(char *names, size_t size) {
    char line[1024], other[1024];
    char *now = skyline_file("mods.txt"), *plugs = skyline_file("live_plugins.txt");
    int n = 0, kept = 0, have = 0;
    size_t at = 0;
    names[0] = 0;
    if (!now || !plugs || !plugins_first) { free(now); free(plugs); return -1; }
    while (fs_mod_listed(have, NULL)) have++;
    for (const char *s = now; *s && n >= 0;) {
        s = next_line(s, line, sizeof line);
        if (!line[0]) continue;
        int i = 0;
        while (i < have && strcmp(fs_mod_listed(i, NULL), line)) i++;
        if (i < have && fs_mod_session(line)) { n = -1; break; }   /* (installed now, and its session copy runs) */
        if (i < have) { kept++; continue; }
        if (line[0] == '.') continue;   /* (.characters: a game without one adds nothing of it) */
        if (at + strlen(line) + 2 > size) { n = -1; break; }
        at += (size_t)snprintf(names + at, size - at, "%s\n", line);
        n++;
    }
    for (int i = 0; i < have; i++) if (!strcmp(fs_mod_listed(i, NULL), ".characters") && !strstr(now, ".characters")) kept++;
    for (int i = 0; i < have; i++) kept += fs_mod_session(fs_mod_listed(i, NULL));
    if (kept < have) n = -1;
    for (const char *s = plugs; *s && n >= 0;) {   /* ("<name> <file>": a mod's own are that mod's) */
        s = next_line(s, line, sizeof line);
        const char *file = strstr(line, " skyline/plugins/");
        if (!file) continue;
        int found = 0;
        for (const char *q = plugins_first; *q && !found;) { q = next_line(q, other, sizeof other); found = !strcmp(line, other); }
        if (!found) n = -1;
    }
    for (const char *s = plugins_first; *s && n >= 0;) {
        s = next_line(s, line, sizeof line);
        if (strstr(line, " skyline/plugins/") && !strstr(plugs, line)) n = -1;
    }
    free(now); free(plugs);
    return n;
}
void mods_are_in(int n) { running += n; }

void mod_share_start(const char *root);   /* (hle_mod_share.c) */
void friend_bridge_start(const char *root);   /* (hle_friend_bridge.c) */
#ifdef _WIN32
void mod_share_session(const char *names);    /* (hle_mod_share.c) */
const char *fs_run_folder(void);              /* (hle_fs.c) */
/* Before the mods are read: the session copies of the game before this one come over, and the player's own copies they stand in
 * for go off (the names, a line each); or those of a game that ended are on again. tools/mod_share.py adopt, restore. */
static char *session_mods_first(void) {
    char from[16] = "", args[100], path[1400], *names = NULL;
    GetEnvironmentVariableA("SSBU_SESSION_FROM", from, sizeof from);
    SetEnvironmentVariableA("SSBU_SESSION_FROM", NULL);
    const char *run = *from ? fs_run_folder() : NULL;
    if (run && strspn(from, "0123456789") == strlen(from)) {
        snprintf(args, sizeof args, "adopt %lx-0 %s", GetCurrentProcessId(), from);
        int code = mods_run_script("mod_share.py", args, 15 * 60 * 1000, NULL);
        if (code) fprintf(stderr, "[mods] the session's mods did not come over (code %d)\n", code);
        snprintf(path, sizeof path, "%s/borrowed/adopted", run);
        if (!code) names = read_all(path, 16000);
        DeleteFileA(path);
        if (!names) swap_failed("the session's mods did not come over");
        return names;
    }
    snprintf(path, sizeof path, "%s/mods/.share-session.json", root);
    if (exists(path)) mods_run_script("mod_share.py", "restore 0", 15 * 60 * 1000, NULL);
    return NULL;
}
#endif
void mods_start(const char *data_dir) {
    root_from(data_dir);
    char path[1200];
#ifdef _WIN32
    char *session = session_mods_first();
#endif
    snprintf(path, sizeof path, "%s/dump/mods/apply_pending", root);
    if (!exists(path) && folders_changed()) {   /* (put there by hand and started without the launcher, which looks itself) */
        fprintf(stderr, "[mods] mods or plugins were added or taken away since the last start: getting them ready\n");
        int code = run_python("apply", 15 * 60 * 1000);
        if (code) fprintf(stderr, "[mods] that did not finish (code %d): the mods are as they were\n", code);
    } else if (exists(path)) {   /* (the settings menu turned a mod on or off: applied before the game reads them) */
        fprintf(stderr, "[mods] the mods changed in the settings menu: applying them\n");
        int code = run_python("apply", 15 * 60 * 1000);
        if (code == 0) remove(path);
        else fprintf(stderr, "[mods] the apply did not finish (code %d): the mods are as they were\n", code);
    }
    snprintf(path, sizeof path, "%s/dump/skyline/mods.txt", root);
    char *t = read_all(path, 1 << 20);
    running = 0;
    for (char *s = t; s && *s;) {
        char *e = s + strcspn(s, "\r\n");
        if (e > s) running++;
        s = *e ? e + 1 : e;
    }
    free(t);
    ModSwitch one;
    int setting = -1;
    snprintf(path, sizeof path, "%s/mods/mods.json", root);
    if ((t = read_all(path, 8 << 20))) {
        mod_switch_read(t, &one, 1, &setting);
        free(t);
    }
    code_patches = mod_switch_code_patches(setting, running);
    const char *env = getenv("SSBU_CODE_PATCHES");   /* (test runs) */
    if (env && (*env == '0' || *env == '1')) code_patches = *env == '1';
    fprintf(stderr, "[mods] %d mod%s run; %s: %s%s\n", running, running == 1 ? "" : "s", MOD_SWITCH_CODE_TITLE, code_patches ? "on" : "off",
            setting < 0 && !(env && (*env == '0' || *env == '1')) ? " (on while a mod runs)" : "");
    plugins_first = skyline_file("live_plugins.txt");
    mod_share_start(root);
#ifdef _WIN32
    if (session) mod_share_session(session);
    free(session);
#endif
    swap_watch_start(root);
    friend_bridge_start(root);
}

int rt_code_patches_on(void) {
    if (code_patches < 0) {   /* (no mods_start: a test program) */
        const char *env = getenv("SSBU_CODE_PATCHES");
        code_patches = env && *env == '1';
    }
    return code_patches;
}

int mods_running_count(void) { return running < 0 ? 0 : running; }

/* ---- the settings menu ---- */
int mods_switch_list(ModSwitch *out, int max, int *setting) {
    char path[1200];
    snprintf(path, sizeof path, "%s/mods/mods.json", root[0] ? root : "../..");
    char *t = read_all(path, 8 << 20);
    *setting = -1;
    if (!t) return 0;   /* (no mods.json: no mod installed) */
    int n = mod_switch_read(t, out, max, setting);
    free(t);
    return n;
}

/* (hle_native_mods.c) the folders of the mods switched on in mods.json */
int mods_enabled_names(char names[][128], int max) {
    static ModSwitch list[256];
    int setting, n = mods_switch_list(list, 256, &setting), k = 0;
    for (int i = 0; i < n && k < max; i++)
        if (list[i].on && strlen(list[i].name) < 128) snprintf(names[k++], 128, "%s", list[i].name);
    return k;
}

static SRWLOCK change_lock = SRWLOCK_INIT;
static volatile LONG change_state = MODS_SWITCH_IDLE;
static char change_msg[200], change_args[400];

static DWORD WINAPI change_thread(void *unused) {
    (void)unused;
    char args[400], msg[200];
    AcquireSRWLockExclusive(&change_lock);
    snprintf(args, sizeof args, "%s", change_args);
    ReleaseSRWLockExclusive(&change_lock);
    int code = run_python(args, 120000);
    snprintf(msg, sizeof msg, code == 0 ? "Changed: it counts when the game starts again (Restart now)"
                                        : "The change didn't go through (os_mods.py, code %d): see the log, or use the launcher", code);
    AcquireSRWLockExclusive(&change_lock);
    snprintf(change_msg, sizeof change_msg, "%s", msg);
    ReleaseSRWLockExclusive(&change_lock);
    InterlockedExchange(&change_state, code == 0 ? MODS_SWITCH_DONE : MODS_SWITCH_FAILED);
    return 0;
}

int mods_switch_set(const char *name, int on) {
    if (strcmp(name, MOD_SWITCH_CODE) && !mod_switch_name_ok(name)) return 0;
    if (change_state == MODS_SWITCH_WORKING) return 0;
    AcquireSRWLockExclusive(&change_lock);
    snprintf(change_args, sizeof change_args, "switch \"%s\" %s", name, on ? "on" : "off");
    snprintf(change_msg, sizeof change_msg, "Changing...");
    ReleaseSRWLockExclusive(&change_lock);
    InterlockedExchange(&change_state, MODS_SWITCH_WORKING);
    fprintf(stderr, "[mods] settings menu: %s %s\n", name, on ? "on" : "off");
    HANDLE t = CreateThread(NULL, 0, change_thread, NULL, 0, NULL);
    if (!t) { InterlockedExchange(&change_state, MODS_SWITCH_FAILED); return 0; }
    CloseHandle(t);
    return 1;
}

int mods_switch_state(char *msg, size_t n) {
    AcquireSRWLockShared(&change_lock);
    if (msg && n) snprintf(msg, n, "%s", change_msg);
    ReleaseSRWLockShared(&change_lock);
    return (int)change_state;
}
