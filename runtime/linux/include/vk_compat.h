/* The Vulkan back end's (gpu_vk.c) few Windows calls that this folder's windows.h lacks, and what linux/window.c gives it. */
#pragma once
#include <windows.h>
#include <stdio.h>
#include <string.h>
#include <unistd.h>

int rt_vulkan_surface_ext(const char **name);
int rt_vulkan_surface(void *instance, void *out);
void rt_window_pixels(int *w, int *h);

static inline BOOL GetClientRect(HWND h, RECT *r) {
    int width = 0, height = 0;
    (void)h;
    rt_window_pixels(&width, &height);
    r->left = r->top = 0;
    r->right = width;
    r->bottom = height;
    return 1;
}
#define display_show_window() ((void)0)   /* (SDL showed it) */

static inline DWORD GetModuleFileNameA(HMODULE m, char *out, DWORD size) {
    (void)m;
    ssize_t n = readlink("/proc/self/exe", out, size - 1);
    if (n < 0) n = 0;
    out[n] = 0;
    return (DWORD)n;
}

typedef struct { DWORD dwLength; unsigned long long ullTotalPhys, ullAvailPhys; } MEMORYSTATUSEX;
static inline BOOL GlobalMemoryStatusEx(MEMORYSTATUSEX *m) {
    unsigned long long total = 0, available = 0;
    char line[128];
    FILE *f = fopen("/proc/meminfo", "r");
    if (!f) return 0;
    while (fgets(line, sizeof line, f)) {
        sscanf(line, "MemTotal: %llu", &total);
        sscanf(line, "MemAvailable: %llu", &available);
    }
    fclose(f);
    m->ullTotalPhys = total << 10;
    m->ullAvailPhys = available << 10;
    return total != 0;
}

/* (a log's appended line; a thread's processor time, which its reports leave out here) */
#define FILE_APPEND_DATA GENERIC_WRITE
#define THREAD_QUERY_LIMITED_INFORMATION 0
#define OpenThread(access, inherit, id) ((HANDLE)NULL)
#define QueryThreadCycleTime(thread, cycles) 0
