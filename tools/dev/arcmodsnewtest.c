/* runtime/arc_settings.h's arc_mods_new and runtime/links.h on real folders (tests/test_new_mods.py):
 *   arcmodsnewtest new <settings folder> <mod>...   prints "<mods turned on> <changed>"
 *   arcmodsnewtest list <folder>                    prints each entry that is listed, "<size> <name>" */
#define _CRT_SECURE_NO_WARNINGS
#include "../../runtime/arc_settings.h"
#ifdef _WIN32
#include "../../runtime/links.h"
#endif

int main(int argc, char **argv) {
    if (argc < 3) return 2;
    if (!strcmp(argv[1], "new")) {
        int changed = 0, n = arc_mods_new(argv[2], (const char *const *)argv + 3, (size_t)argc - 3, &changed);
        printf("%d %d\n", n, changed);
        return 0;
    }
#ifdef _WIN32
    char all[2048];
    snprintf(all, sizeof all, "%s\\*", argv[2]);
    WIN32_FIND_DATAA fd;
    HANDLE h = FindFirstFileA(all, &fd);
    if (h == INVALID_HANDLE_VALUE) return 3;
    do {
        if (!strcmp(fd.cFileName, ".") || !strcmp(fd.cFileName, "..")) continue;
        uint64_t size = (uint64_t)fd.nFileSizeHigh << 32 | fd.nFileSizeLow;
        if (link_followed(argv[2], &fd, &size)) printf("%llu %s\n", (unsigned long long)size, fd.cFileName);
    } while (FindNextFileA(h, &fd));
    FindClose(h);
#endif
    return 0;
}
