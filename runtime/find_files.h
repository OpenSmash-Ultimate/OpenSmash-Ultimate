/* FindFirstFileA for a folder of many files (the shader cache: 65,000 and more), without the files' short 8.3 names, which
 * nothing here reads. Asking for them is usually free, but it took 200 s in one player folder (tools/bigdir.py). The same files
 * in the same order; cAlternateFileName is empty. FindNextFileA and FindClose go on from it as ever. */
#pragma once
#include <windows.h>

static inline HANDLE find_first_file(const char *pattern, WIN32_FIND_DATAA *fd) {
#ifdef _WIN32
    return FindFirstFileExA(pattern, FindExInfoBasic, fd, FindExSearchNameMatch, NULL, FIND_FIRST_EX_LARGE_FETCH);
#else
    return FindFirstFileA(pattern, fd);   /* (Linux: runtime/linux/win32.c reads the folder once) */
#endif
}
