/* A folder's entry that is a link (a symbolic link or a junction), read as what it leads to: players keep one mods folder for
 * their emulator and this game. Windows lists a linked file with size 0, and a link to nothing like any other entry.
 * (Linux and macOS: runtime/linux/win32.c lists through links already.) */
#pragma once
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#ifdef _WIN32
#include <windows.h>
/* 1: list it (*size: the file's own). 0: leave it out: it leads nowhere, or to a folder it is in itself (which never ends). */
static inline int link_followed(const char *dir, const WIN32_FIND_DATAA *fd, uint64_t *size) {
    if (!(fd->dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) || !(fd->dwReserved0 & 0x20000000)) return 1;   /* (a name surrogate: not OneDrive's marks) */
    char path[2048], to[2048], here[2048];
    if ((size_t)snprintf(path, sizeof path, "%s\\%s", dir, fd->cFileName) >= sizeof path) return 0;
    const DWORD all = FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE;
    HANDLE h = CreateFileA(path, FILE_READ_ATTRIBUTES, all, NULL, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, NULL);
    if (h == INVALID_HANDLE_VALUE) return 0;
    LARGE_INTEGER n = {0};
    int ok = 1;
    if (!(fd->dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)) {
        if ((ok = GetFileSizeEx(h, &n))) *size = (uint64_t)n.QuadPart;
    } else {
        DWORD a = GetFinalPathNameByHandleA(h, to, sizeof to, 0), b = 0;
        HANDLE d = CreateFileA(dir, FILE_READ_ATTRIBUTES, all, NULL, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, NULL);
        if (d != INVALID_HANDLE_VALUE) { b = GetFinalPathNameByHandleA(d, here, sizeof here, 0); CloseHandle(d); }
        if (a && a < sizeof to && b && b < sizeof here && a <= b && !_strnicmp(here, to, a) && (!here[a] || here[a] == '\\' || to[a - 1] == '\\')) ok = 0;
    }
    CloseHandle(h);
    return ok;
}
#else
static inline int link_followed(const char *dir, const WIN32_FIND_DATAA *fd, uint64_t *size) { (void)dir; (void)fd; (void)size; return 1; }
#endif
