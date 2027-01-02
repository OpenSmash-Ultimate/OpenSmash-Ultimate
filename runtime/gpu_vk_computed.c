/* The second list of pipelines (gpu_vk_computed.h). */
#include "gpu_vk_computed.h"
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#ifdef _WIN32
#include <windows.h>
#endif

#define COMPUTED_MS 90000
#define HEAD_WORDS 8   /* (gpu_vk.c WarmHeader: the magic, record size, key size, SPIR-V version, library, list version, 0) */

static FILE *list_file(const char *cache) {
    char path[1200];
    const char *e = getenv("SSBU_VK_COMPUTED");
    if (e && *e == '0') return NULL;
    snprintf(path, sizeof path, "%s/pipelines_computed.warm", cache);
    return fopen(path, "rb");
}

int vk_computed_there(const char *cache) {
    FILE *f = list_file(cache);
    if (f) fclose(f);
    return f != NULL;
}

VkComputed vk_computed_open(const char *cache, const void *head, size_t head_size, size_t record) {
    VkComputed c = {0};
    u32 have[HEAD_WORDS], want[HEAD_WORDS];
    if (head_size != sizeof want) return c;
    memcpy(want, head, sizeof want);
    FILE *f = list_file(cache);
    if (!f) return c;
    fseek(f, 0, SEEK_END);
    long size = ftell(f);
    fseek(f, 0, SEEK_SET);
    /* (the translator's numbers may differ, as the shipped list's do: a record names the game's programs, not our translation of them) */
    int fits = size > (long)sizeof have && fread(have, sizeof have, 1, f) == 1 && !memcmp(have, want, 16) && have[6] == want[6];
    size_t bytes = fits ? ((size_t)size - sizeof have) / record * record : 0;
    if (bytes && (c.records = malloc(bytes)) != NULL && fread(c.records, 1, bytes, f) == bytes) c.n = (u32)(bytes / record);
    fclose(f);
    if (!c.n) { free(c.records); c.records = NULL; }
    else fprintf(stderr, "[vulkan] computed list: %u pipelines nobody was seen to draw\n", c.n);
    return c;
}

int vk_computed_enough(u64 before_ms) {
    static volatile LONG64 until;
    if (!until) {
        const char *e = getenv("SSBU_VK_COMPUTED_S");
        LONG64 most = e && *e ? atoi(e) * 1000ll : before_ms > COMPUTED_MS ? (LONG64)before_ms : COMPUTED_MS;
        InterlockedCompareExchange64(&until, (LONG64)GetTickCount64() + most, 0);
    }
    return (LONG64)GetTickCount64() >= until;
}
