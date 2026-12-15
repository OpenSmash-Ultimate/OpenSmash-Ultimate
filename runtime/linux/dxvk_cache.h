/* DXVK's shader cache on Linux (<cache>/dxvk/<hash>.dxvk.lut and .bin), kept usable between runs.
 *
 * DXVK 3.1.1 (src/dxvk/dxvk_shader_cache.cpp) appends each converted shader to the .bin, then its entry to the
 * .lut. A process that ends while its writer still has work (a kill, a crash, the game's own _exit) leaves the last
 * entry cut short, or entries whose data never reached the .bin. The next start then says "Failed to parse cache
 * look-up table", empties both files, and reads nothing from them for the whole session: one torn entry costs every
 * shader kept so far. Two processes writing the files at once do the same, and that is easy to get: the files are
 * named after the program and the folder it is in ("/ssbu" for every install), so Prepare Shaders' warm pass, the
 * game and a second install share them, and DXVK's "exclusive" open is not one on Linux.
 *
 * So, before the first Direct3D device: one process at a time uses the files (dxvk_cache_open's lock), and the
 * table is cut back to its last whole entry. Only files of the DXVK version whose format this knows are touched.
 *
 * dxvk_lut_whole and dxvk_cache_name are plain C without Linux calls: tests/test_dxvk_cache.py builds them anywhere. */
#pragma once
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>

#define DXVK_CACHE_VERSION "v3.1.1"   /* (the pinned DXVK's, tools/linux/toolchain.py: the format read below) */

/* The bytes of `lut` that are whole: its header and every entry up to the first that is cut short or points past
 * the .bin's `bin_size` bytes. *entries: how many. -1: not a table this can judge (another version, or stream
 * output entries, which the game has none of): leave the files to DXVK. */
static long long dxvk_lut_whole(const uint8_t *lut, size_t size, uint64_t bin_size, uint32_t *entries) {
    *entries = 0;
    uint16_t len;
    if (size < 6 || memcmp(lut, "DXVK", 4)) return -1;
    memcpy(&len, lut + 4, 2);
    if (len != sizeof DXVK_CACHE_VERSION - 1 || size < 6 + (size_t)len || memcmp(lut + 6, DXVK_CACHE_VERSION, len)) return -1;
    size_t at = 6 + (size_t)len;
    for (;;) {
        /* name (its length first), options (24), flat inputs, rasterized stream, stream output count,
         * then offset (8), binary size, metadata size, checksum (8) */
        if (size - at < 2) return (long long)at;
        memcpy(&len, lut + at, 2);
        size_t need = 2 + (size_t)len + 24 + 4 + 4 + 4 + 24;
        if (size - at < need) return (long long)at;
        const uint8_t *e = lut + at + 2 + len + 24 + 4 + 4;
        uint32_t xfb, binary, metadata;
        uint64_t offset;
        memcpy(&xfb, e, 4);
        if (xfb) return -1;
        memcpy(&offset, e + 4, 8);
        memcpy(&binary, e + 12, 4);
        memcpy(&metadata, e + 16, 4);
        if (offset > bin_size || (uint64_t)binary + metadata > bin_size - offset) return (long long)at;
        at += need;
        ++*entries;
    }
}

/* The files' base name for a program's path, as DXVK makes it: FNV-1a of "/<program>" (DXVK means to take the
 * folder in too, but looks for its slash from the last one, which it finds again). */
static void dxvk_cache_name(const char *exe, char out[17]) {
    const char *slash = strrchr(exe, '/');
    uint64_t h = 0xcbf29ce484222325ull;
    for (const char *p = slash ? slash : exe; *p; p++) h = (h ^ (uint8_t)*p) * 0x100000001b3ull;
    snprintf(out, 17, "%016llx", (unsigned long long)h);
}

#if defined(__linux__)
#include <errno.h>
#include <fcntl.h>
#include <stdlib.h>
#include <sys/file.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>

/* <cache>/dxvk/<name>, without its extension; 0: DXVK keeps no cache */
static int dxvk_cache_base(char *out, size_t size) {
    const char *own = getenv("DXVK_SHADER_CACHE_PATH"), *xdg = getenv("XDG_CACHE_HOME"), *home = getenv("HOME");
    char exe[4096], name[17], dir[4096];
    ssize_t n = readlink("/proc/self/exe", exe, sizeof exe - 1);
    if (n <= 0) return 0;
    exe[n] = 0;
    dxvk_cache_name(exe, name);
    int len = own && *own ? snprintf(dir, sizeof dir, "%s", own)
            : xdg && *xdg ? snprintf(dir, sizeof dir, "%s/dxvk", xdg)
            : home && *home ? snprintf(dir, sizeof dir, "%s/.cache/dxvk", home) : 0;
    if (len <= 0 || (size_t)len >= sizeof dir) return 0;
    for (char *p = dir + 1;; p++)   /* (the lock's file needs the folder: DXVK would make it later) */
        if (!*p || *p == '/') {
            char c = *p;
            *p = 0;
            if (mkdir(dir, 0755) && errno != EEXIST) return 0;
            if (!(*p = c)) break;
        }
    len = snprintf(out, size, "%s/%s", dir, name);
    return len > 0 && (size_t)len < size;
}

static void dxvk_cache_repair(const char *base) {
    char path[4200];
    struct stat st, bin;
    snprintf(path, sizeof path, "%s.dxvk.bin", base);
    if (stat(path, &bin)) return;
    snprintf(path, sizeof path, "%s.dxvk.lut", base);
    int fd = open(path, O_RDWR | O_CLOEXEC);
    if (fd < 0) return;
    void *lut = fstat(fd, &st) || st.st_size <= 0 ? MAP_FAILED : mmap(NULL, (size_t)st.st_size, PROT_READ, MAP_PRIVATE, fd, 0);
    if (lut != MAP_FAILED) {
        uint32_t entries;
        long long whole = dxvk_lut_whole(lut, (size_t)st.st_size, (uint64_t)bin.st_size, &entries);
        munmap(lut, (size_t)st.st_size);
        if (whole >= 0 && whole < (long long)st.st_size) {
            int ok = !ftruncate(fd, (off_t)whole);
            fprintf(stderr, "[gfx] DXVK's shader cache ended in the middle of an entry (a run that did not close normally): %s\n",
                    ok ? "its whole entries are kept" : "it could not be mended, DXVK starts a new one");
            if (ok) fprintf(stderr, "[gfx] DXVK's shader cache: %u shaders kept, %lld bytes of its table dropped\n", entries, (long long)st.st_size - whole);
        }
    }
    close(fd);
}

/* Before the process's first Direct3D device (once; later calls give the first one's answer). Waits up to wait_ms
 * for another process to be done with the files (a warm pass still writing what it converted). 1: they are this
 * process's until it ends, and whole. 0: another process kept them; this one then runs without DXVK's cache
 * (DXVK_SHADER_CACHE=0), as two writers would cost both of them all of it.
 * SSBU_DXVK_CACHE_GUARD=0: none of this. */
static int dxvk_cache_open(int wait_ms) {
    static int done, mine;
    if (done) return mine;
    done = 1;
    const char *on = getenv("SSBU_DXVK_CACHE_GUARD"), *cache = getenv("DXVK_SHADER_CACHE");
    char base[4160], path[4200];
    if ((on && !strcmp(on, "0")) || (cache && !strcmp(cache, "0")) || !dxvk_cache_base(base, sizeof base)) return mine = 1;
    snprintf(path, sizeof path, "%s.ssbu.lock", base);
    int fd = open(path, O_RDWR | O_CREAT | O_CLOEXEC, 0600);   /* (open until the process ends: the lock goes with it) */
    if (fd < 0) return mine = 1;   /* (a folder that can't be written: DXVK can't write there either) */
    int waited = 0;
    while (flock(fd, LOCK_EX | LOCK_NB)) {
        if (errno != EWOULDBLOCK && errno != EINTR) break;   /* (a file system without locks: as before) */
        if (waited >= wait_ms) {
            close(fd);
            setenv("DXVK_SHADER_CACHE", "0", 1);
            fprintf(stderr, "[gfx] DXVK's shader cache is in use by another running copy of the game or its warm pass: not used this time\n");
            return 0;
        }
        if (!waited) fprintf(stderr, "[gfx] waiting for another copy of the game or its warm pass to finish writing DXVK's shader cache\n");
        struct timespec t = {0, 100000000};
        nanosleep(&t, NULL);
        waited += 100;
    }
    dxvk_cache_repair(base);
    return mine = 1;
}

/* Mesa's own disk cache (RADV's GPU code), before anything loads the Vulkan driver. In Mesa's shared
 * ~/.cache/mesa_shader_cache the game's code does not last: the whole folder is kept under 1 GB by every program
 * that writes there, and a full warm pass alone is 942 MB (#753). Started from Steam, the game did not even look
 * there: Steam points Mesa at steamapps/shadercache/<id>, where Prepare Shaders' warm pass, run by the launcher,
 * had put nothing. So the warm pass and the game both use <cache>/opensmash/mesa, in the player's home (not beside
 * the game, which may be on a slow SD card), up to SSBU_MESA_CACHE_GB (default 4).
 * make: the warm pass, which fills the folder, makes it; the game uses it only once it is there, so that a player
 * who has not run Prepare Shaders again keeps what Mesa's folder has. A MESA_SHADER_CACHE_DIR of the player's own
 * stays, and SSBU_MESA_CACHE=0 turns this off. Other drivers ignore the variables. */
static void mesa_cache_setup(int make) {
    const char *on = getenv("SSBU_MESA_CACHE"), *off = getenv("MESA_SHADER_CACHE_DISABLE");
    const char *set = getenv("MESA_SHADER_CACHE_DIR"), *old = getenv("MESA_GLSL_CACHE_DIR");
    const char *xdg = getenv("XDG_CACHE_HOME"), *home = getenv("HOME");
    if ((on && !strcmp(on, "0")) || (off && (!strcmp(off, "1") || !strcmp(off, "true")))) return;
    if (!set || !*set) set = old;
    if (set && *set && !strstr(set, "steamapps/shadercache")) return;
    char dir[4096];
    int n = xdg && *xdg ? snprintf(dir, sizeof dir - 16, "%s", xdg) : home && *home ? snprintf(dir, sizeof dir - 16, "%s/.cache", home) : 0;
    if (n <= 0 || (size_t)n >= sizeof dir - 16) return;
    if (make) mkdir(dir, 0755);
    strcat(dir, "/opensmash");
    if (make) mkdir(dir, 0755);
    strcat(dir, "/mesa");
    if (make) mkdir(dir, 0755);
    struct stat st;
    if (stat(dir, &st) || !S_ISDIR(st.st_mode) || access(dir, W_OK)) return;
    setenv("MESA_SHADER_CACHE_DIR", dir, 1);
    unsetenv("MESA_GLSL_CACHE_DIR");
    unsetenv("MESA_DISK_CACHE_SINGLE_FILE");   /* (Steam's: another format than the warm pass's) */
    const char *gb = getenv("SSBU_MESA_CACHE_GB"), *size = getenv("MESA_SHADER_CACHE_MAX_SIZE");
    unsigned long long most = gb && *gb ? strtoull(gb, NULL, 10) : 4;
    if (most && (!size || !*size)) {
        char text[32];
        snprintf(text, sizeof text, "%lluG", most);
        setenv("MESA_SHADER_CACHE_MAX_SIZE", text, 1);
    }
    size = getenv("MESA_SHADER_CACHE_MAX_SIZE");
    fprintf(stderr, "[gfx] Mesa's shader cache: the game's own folder %s (at most %s)\n", dir, size ? size : "Mesa's default");
}
#endif
