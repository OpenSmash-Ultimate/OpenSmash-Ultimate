/* Pipeline cache files a run cut short left half written. pipeline_cache_save (gpu_vk.c) writes the driver's cache to
 * "<cache file>.<process id>.tmp" and then puts it in place; a game killed, crashed or cut off by Windows' shutdown
 * between the two leaves that file, and nothing removed it but the launcher's REBUILD SHADERS: 70 to 400 MB and more
 * each (one test install held two, 645 MB). Every start takes them away, the game's and the launcher's windowless pass's:
 * only names of exactly that form, digits for the process, of any card. One that is being written stays, for two reasons, each
 * enough by itself: the process it names is running (a second game, the pass, this one; a number since given to another program
 * keeps the file until a later start), and it was written to less than LEFTOVER_MIN_AGE_S ago (a process of another
 * container or PC, which cannot be seen from here; the longest save seen took 27 s). On Windows an open file cannot be
 * deleted either. SSBU_VK_TMP_CLEAN=0: they stay. */
#pragma once
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <windows.h>
#ifndef _WIN32
#include <errno.h>
#include <signal.h>
#endif
#include "find_files.h"

#define LEFTOVER_MIN_AGE_S 600

/* Is there a process of this number? Not known: yes. */
static int leftover_writer_runs(unsigned long long pid) {
    if (!pid || pid > 0x7fffffff) return pid <= 0xffffffff;
#ifdef _WIN32
    HANDLE p = OpenProcess(SYNCHRONIZE, FALSE, (DWORD)pid);
    if (!p) return GetLastError() != ERROR_INVALID_PARAMETER;   /* (that error: no such process; no access: there is one) */
    int runs = WaitForSingleObject(p, 0) != WAIT_OBJECT_0;      /* (ended, but someone still holds it) */
    CloseHandle(p);
    return runs;
#else
    return !kill((pid_t)pid, 0) || errno != ESRCH;
#endif
}
/* "vulkan_<4 hex>_<4 hex>.pipelines.<digits>.tmp", whole: the digits, NULL for another name */
static const char *leftover_name(const char *n) {
    static const char form[] = "vulkan_hhhh_hhhh.pipelines.";   /* (h: a hex digit) */
    const char *f = form;
    for (; *f; f++, n++) {
        if (*f == 'h') {
            if (!(*n >= '0' && *n <= '9') && !(*n >= 'a' && *n <= 'f')) return NULL;
        } else if (*n != *f) return NULL;
    }
    const char *pid = n;
    while (*n >= '0' && *n <= '9') n++;
    return n > pid && n - pid <= 10 && !strcmp(n, ".tmp") ? pid : NULL;
}
/* Those in `dir` removed: how many, and their bytes in *bytes. */
static int leftovers_remove(const char *dir, unsigned long long *bytes) {
    char path[1300];
    int gone = 0;
    *bytes = 0;
    if (snprintf(path, sizeof path, "%s/vulkan_*.pipelines.*.tmp", dir) >= (int)sizeof path) return 0;
    WIN32_FIND_DATAA fd;
    HANDLE h = find_first_file(path, &fd);
    if (h == INVALID_HANDLE_VALUE) return 0;
    FILETIME t;
    GetSystemTimeAsFileTime(&t);
    unsigned long long now = (unsigned long long)t.dwHighDateTime << 32 | t.dwLowDateTime;
    do {
        unsigned long long at = (unsigned long long)fd.ftLastWriteTime.dwHighDateTime << 32 | fd.ftLastWriteTime.dwLowDateTime;
        const char *pid = fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY ? NULL : leftover_name(fd.cFileName);
        if (!pid) continue;
        if (at > now || now - at < LEFTOVER_MIN_AGE_S * 10000000ull) continue;   /* (100 ns steps) */
        if (leftover_writer_runs(strtoull(pid, NULL, 10))) continue;
        if (snprintf(path, sizeof path, "%s/%s", dir, fd.cFileName) >= (int)sizeof path || !DeleteFileA(path)) continue;
        gone++;
        *bytes += (unsigned long long)fd.nFileSizeHigh << 32 | fd.nFileSizeLow;
    } while (FindNextFileA(h, &fd));
    FindClose(h);
    return gone;
}
