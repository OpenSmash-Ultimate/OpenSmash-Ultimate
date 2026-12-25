/* (tests/test_dxvk_cache.py) runtime/linux/dxvk_cache.h from a command line */
#ifdef __linux__
#define _GNU_SOURCE
#endif
#include "../runtime/linux/dxvk_cache.h"
#include <stdlib.h>

int main(int argc, char **argv) {
    if (argc == 5 && !strcmp(argv[1], "whole")) {   /* <lut> <bin size> <where to write what is whole> */
        FILE *f = fopen(argv[2], "rb");
        static uint8_t lut[64 << 20];
        size_t n = f ? fread(lut, 1, sizeof lut, f) : 0;
        uint32_t entries;
        long long whole = dxvk_lut_whole(lut, n, strtoull(argv[3], NULL, 10), &entries);
        printf("%lld %u\n", whole, entries);
        if (f) fclose(f);
        if (whole >= 0 && (f = fopen(argv[4], "wb"))) { fwrite(lut, 1, (size_t)whole, f); fclose(f); }
        return 0;
    }
    if (argc == 3 && !strcmp(argv[1], "name")) {
        char name[17];
        dxvk_cache_name(argv[2], name);
        puts(name);
        return 0;
    }
#ifdef __linux__
    if (argc == 4 && !strcmp(argv[1], "open")) {   /* <wait ms> <then hold it until a line comes: 1> */
        int mine = dxvk_cache_open(atoi(argv[2]));
        const char *cache = getenv("DXVK_SHADER_CACHE");
        printf("%d %s\n", mine, cache ? cache : "-");
        fflush(stdout);
        if (atoi(argv[3])) getchar();
        return 0;
    }
    if (argc == 3 && !strcmp(argv[1], "mesa")) {   /* <make> */
        mesa_cache_setup(atoi(argv[2]));
        const char *names[] = {"MESA_SHADER_CACHE_DIR", "MESA_SHADER_CACHE_MAX_SIZE", "MESA_DISK_CACHE_SINGLE_FILE", "MESA_GLSL_CACHE_DIR"};
        for (int i = 0; i < 4; i++) printf("%s\n", getenv(names[i]) ? getenv(names[i]) : "-");
        return 0;
    }
#endif
    return 2;
}
