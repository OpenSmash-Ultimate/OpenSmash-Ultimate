/* What a preparation made while a game was open, put where the next game looks (gpu_nvcache.h nv_cache_first).
 *
 * NVIDIA's driver keeps numbered sets of files for each program path: <16 hex digits>.bin and .toc. A process takes the first number no other
 * process holds, reads it as it makes its device, and never looks at another (measured, RTX 4090, 621.40: 60 pipelines filled beside an open
 * process went into number 2; a process alone then found 0 of them, and 60 with number 2 in the place of number 1). So whatever was prepared
 * while any other ssbu.exe was open, even one still closing, was lost to every later game: "ready", and compiled again at the first use. */
#define _CRT_SECURE_NO_WARNINGS
#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "find_files.h"
#include "gpu_nvcache.h"

#define SETS 256
#define CHAIN 16
#define SET_HOLDS (1u << 20)   /* (a preparation writes hundreds of MB; a process that only looked at the cards, 32 bytes) */

typedef struct Set { char dir[MAX_PATH]; uint64_t number, size, time; } Set;

static int set_number(const char *name, uint64_t *number) {   /* ("bd1551256dd9fa02.bin") */
    if (strlen(name) != 20 || _stricmp(name + 16, ".bin")) return 0;
    for (int i = 0; i < 16; i++) if (!strchr("0123456789abcdefABCDEF", name[i])) return 0;
    char digits[17] = "";
    memcpy(digits, name, 16);
    *number = strtoull(digits, NULL, 16);
    return 1;
}

static void sets_under(const char *dir, Set *sets, int *n, int depth) {
    char pattern[MAX_PATH + 8];
    if (depth > 6 || snprintf(pattern, sizeof pattern, "%s\\*", dir) >= (int)sizeof pattern) return;
    WIN32_FIND_DATAA fd;
    HANDLE h = find_first_file(pattern, &fd);
    if (h == INVALID_HANDLE_VALUE) return;
    do {
        if (fd.cFileName[0] == '.' || (fd.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT)) continue;
        if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) {
            char sub[MAX_PATH + 8];
            if (snprintf(sub, sizeof sub, "%s\\%s", dir, fd.cFileName) < MAX_PATH) sets_under(sub, sets, n, depth + 1);
        } else if (*n < SETS && strlen(dir) + 22 < MAX_PATH && set_number(fd.cFileName, &sets[*n].number)) {
            snprintf(sets[*n].dir, sizeof sets[*n].dir, "%s", dir);
            sets[*n].size = (uint64_t)fd.nFileSizeHigh << 32 | fd.nFileSizeLow;
            sets[*n].time = (uint64_t)fd.ftLastWriteTime.dwHighDateTime << 32 | fd.ftLastWriteTime.dwLowDateTime;
            ++*n;
        }
    } while (FindNextFileA(h, &fd));
    FindClose(h);
}

static void set_path(char *out, const Set *s, const char *ext) { snprintf(out, MAX_PATH, "%s\\%016llx.%s", s->dir, (unsigned long long)s->number, ext); }

/* No process has it open, and both of its files are there. */
static int set_free(const Set *s) {
    static const char *const ext[2] = {"bin", "toc"};
    for (int i = 0; i < 2; i++) {
        char path[MAX_PATH];
        set_path(path, s, ext[i]);
        HANDLE f = CreateFileA(path, GENERIC_READ | GENERIC_WRITE, 0, NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
        if (f == INVALID_HANDLE_VALUE) return 0;
        CloseHandle(f);
    }
    return 1;
}

static const Set *set_find(const Set *sets, int n, const char *dir, uint64_t number) {
    for (int i = 0; i < n; i++) if (sets[i].number == number && !_stricmp(sets[i].dir, dir)) return &sets[i];
    return NULL;
}

int nv_cache_in_use(const char *dir) {
    Set *sets = calloc(SETS, sizeof *sets);
    int n = 0, used = 0;
    if (!sets) return 0;
    sets_under(dir, sets, &n, 0);
    for (int i = 0; i < n && !used; i++) {
        if (set_find(sets, n, sets[i].dir, sets[i].number - 1)) continue;
        char path[MAX_PATH];
        set_path(path, &sets[i], "bin");
        HANDLE f = CreateFileA(path, GENERIC_READ | GENERIC_WRITE, 0, NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
        if (f != INVALID_HANDLE_VALUE) CloseHandle(f);
        else used = GetLastError() == ERROR_SHARING_VIOLATION;
    }
    free(sets);
    return used;
}

/* (By their time only when both hold something: a game that draws with another maker's card still loads NVIDIA's driver, which leaves an
 * empty set, newer than the full one.) */
static int set_better(const Set *a, const Set *b, int newest) {
    return newest && a->size >= SET_HOLDS && b->size >= SET_HOLDS ? a->time > b->time : a->size > b->size;
}

uint32_t nv_cache_first(const char *dir, int newest) {
    Set *sets = calloc(SETS, sizeof *sets);
    int n = 0;
    uint32_t moved = 0;
    if (!sets) return 0;
    sets_under(dir, sets, &n, 0);
    for (int i = 0; i < n; i++) {
        const Set *first = &sets[i], *most = first, *next;
        int free_all = 1;
        if (set_find(sets, n, first->dir, first->number - 1)) continue;   /* (one further on) */
        for (uint64_t k = 1; k < CHAIN && (next = set_find(sets, n, first->dir, first->number + k)) != NULL; k++) {
            free_all &= set_free(next);
            if (set_better(next, most, newest)) most = next;
        }
        if (most == first || !free_all || !set_free(first)) continue;   /* (in use: a later start does it) */
        char from[MAX_PATH], to[MAX_PATH];
        /* (its list of contents last: a set without one is an empty set to the driver, never a wrong one) */
        set_path(to, first, "toc");
        if (!DeleteFileA(to)) continue;
        set_path(from, most, "bin");
        set_path(to, first, "bin");
        if (!MoveFileExA(from, to, MOVEFILE_REPLACE_EXISTING)) continue;
        set_path(from, most, "toc");
        set_path(to, first, "toc");
        if (MoveFileExA(from, to, MOVEFILE_REPLACE_EXISTING)) moved++;
    }
    free(sets);
    return moved;
}
#endif
