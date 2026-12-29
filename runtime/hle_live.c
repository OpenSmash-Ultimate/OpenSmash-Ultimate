/* Plugins run live: a module's own arm64 code, translated as it runs (jit/, ssbu_jit.dll), instead of code made
 * from it by a build. To the rest of the runtime such a module is as any other: a table of functions `void f(Cpu *)` by
 * address, here each a few bytes that name the address and jump into the translator.
 *
 * SSBU_LIVE=<module>[,<module>...] or all (the plugins): which of the loaded NROs run so (tests, while this is being made). Windows
 * x64. (Not an HLE of anything: named hle_ so every build's runtime file pattern takes it.) */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"
#include "null_page.h"
#include "ssbu_jit.h"

#ifdef _WIN32
_Static_assert(sizeof(JitCpu) == sizeof(Cpu) && offsetof(JitCpu, sp) == offsetof(Cpu, sp) && offsetof(JitCpu, v) == offsetof(Cpu, v) &&
               offsetof(JitCpu, fpcr) == offsetof(Cpu, fpcr) && offsetof(JitCpu, tpidr) == offsetof(Cpu, tpidr) &&
               offsetof(JitCpu, tpidrro) == offsetof(Cpu, tpidrro), "the translator's context is the runtime's");

static HMODULE lib;
static JitRangeFn *jit_range;
static JitEnterFn *jit_enter, *jit_enter_original;
static JitForgetFn *jit_forget;
static JitRunningFn *jit_running;
static JitStatsFn *jit_stats;

static void jit_lookup_svc(void *c, uint32_t n) { rt_svc(c, n); }
static void jit_trap(void *c, uint64_t pc, const char *why) { rt_trap(c, pc, why); }
static void (*jit_lookup(uint64_t a))(void *) { return (void (*)(void *))rt_lookup(a); }
static uint64_t jit_ticks(void) { return rt_ticks(); }

static int said;
static int jit_bad_access(uint64_t at, int write, uint64_t pc) {   /* (as null_page_fault: hle_null_page.c) */
    if (at >= NULL_PAGE_SIZE) return 0;
    if (InterlockedIncrement((volatile LONG *)&said) <= 64) {
        char where[96];
        fprintf(stderr, "[null page] %s of address %#llx in %s (live): %s, the game goes on as on an emulator\n", write ? "a write" : "a read",
                (unsigned long long)at, rt_describe(pc, where, sizeof where), write ? "dropped" : "0");
    }
    return 1;
}

/* The build's own changes to the game's code (tools/recomp.py GAME_FIXES, and those of CODE_PATCHES that are not one word for
 * another as ARCropolis writes them itself), for a function that runs live: main 13.0.5's words. */
int rt_inline_hooked(u64 at);   /* (hle_skyline.c) */
void rt_inline_hook(Cpu *c, u64 at);
int rt_live_hooked(u64 at);     /* (host.c) */
void rt_hook_cover(u64 at, u32 *word);   /* (hle_skyline.c) */
static int code_at(uint64_t pc, uint32_t *word) {
    rt_hook_cover(pc, word);
    static const struct { u64 at; u32 is, now; } FIX[] = {
        {0x71003AF090ull, 0, 0xB4000109}, {0x71003AF0ACull, 0, 0xF90016BF},   /* (the battle objects' list, a freeze as a match loads) */
        {0x7101799ACCull, 0x71001D1F, 0x7103FD1F}};                            /* (a color over 7 is no cheat) */
    for (u32 i = 0; i < sizeof FIX / sizeof *FIX; i++) if (FIX[i].at == pc && (!FIX[i].is || FIX[i].is == *word)) *word = FIX[i].now;
    return (rt_inline_hooked(pc) ? JIT_INLINE : 0) | (rt_live_hooked(pc) ? JIT_LEAVE : 0);
}
static void inline_hook(void *c, uint64_t pc) { rt_inline_hook(c, pc); }

static int open_library(void) {
    static int state;   /* 1 ready, -1 not */
    if (state) return state > 0;
    state = -1;
    char path[MAX_PATH];
    DWORD n = GetModuleFileNameA(NULL, path, sizeof path);
    char *slash = n ? strrchr(path, '\\') : NULL;
    if (!slash || slash - path > MAX_PATH - 20) return 0;
    strcpy(slash + 1, "ssbu_jit.dll");
    if (!(lib = LoadLibraryA(path))) { fprintf(stderr, "[live] %s did not load (error %lu)\n", path, (unsigned long)GetLastError()); return 0; }
    JitOpenFn *open = (JitOpenFn *)(void *)GetProcAddress(lib, "JitOpen");
    jit_range = (JitRangeFn *)(void *)GetProcAddress(lib, "JitRange");
    jit_enter = (JitEnterFn *)(void *)GetProcAddress(lib, "JitEnter");
    jit_enter_original = (JitEnterFn *)(void *)GetProcAddress(lib, "JitEnterOriginal");
    jit_forget = (JitForgetFn *)(void *)GetProcAddress(lib, "JitForget");
    jit_running = (JitRunningFn *)(void *)GetProcAddress(lib, "JitRunning");
    jit_stats = (JitStatsFn *)(void *)GetProcAddress(lib, "JitStatsGet");
    JitHost host = {SSBU_JIT_API, sizeof(JitHost), jit_lookup, jit_lookup_svc, jit_trap, jit_ticks, jit_bad_access, code_at, inline_hook, 0, 0, 0};
#ifdef SSBU_STORE_MARKS
    if (rt_marks_on) { host.marks_low = RT_MARK_LOW; host.marks_bytes = RT_MARK_BYTES; host.marks_at = (int64_t)(uintptr_t)RT_MARK_OF(0); }
    else rt_marks_refuse("the game's library sets none", "plugins that run live");
#endif
    if (!open || !jit_range || !jit_enter || !jit_enter_original || !jit_forget || !jit_running || !jit_stats || !open(&host)) { fprintf(stderr, "[live] %s is another version's\n", path); return 0; }
    state = 1;
    return 1;
}

/* The native function of a guest address in live code: mov rdx, <address>; mov rax, JitEnter; jmp rax. */
static u8 *thunks;
static u32 thunk_at;
static SRWLOCK thunk_lock = SRWLOCK_INIT;
static GuestFn *entry(u64 guest, JitEnterFn *how) {
    enum { SIZE = 32, BLOCK = 1 << 20 };
    AcquireSRWLockExclusive(&thunk_lock);
    if (!thunks || thunk_at + SIZE > BLOCK) {
        thunks = VirtualAlloc(NULL, BLOCK, MEM_RESERVE | MEM_COMMIT, PAGE_EXECUTE_READWRITE);
        if (!thunks) rt_fatal("no memory for the plugins' entries");
        thunk_at = 0;
    }
    u8 *t = thunks + thunk_at, *p = t;
    thunk_at += SIZE;
    u64 enter = (u64)(uintptr_t)how;
    *p++ = 0x48; *p++ = 0xBA; memcpy(p, &guest, 8); p += 8;
    *p++ = 0x48; *p++ = 0xB8; memcpy(p, &enter, 8); p += 8;
    *p++ = 0xFF; *p++ = 0xE0;
    memset(p, 0xCC, (size_t)(t + SIZE - p));
    ReleaseSRWLockExclusive(&thunk_lock);
    FlushInstructionCache(GetCurrentProcess(), t, SIZE);
    return (GuestFn *)(void *)t;
}

GuestFn *live_function(u64 guest) { return entry(guest, jit_enter); }
GuestFn *live_original(u64 guest) { return entry(guest, jit_enter_original); }   /* (past a hook on it) */

/* wrapper(c, original), for a function the runtime wraps by its name (host.h HLE_WRAP_EXPORT). */
GuestFn *live_wrapper(GuestFn *wrapper, GuestFn *original) { return entry((u64)(uintptr_t)original, (JitEnterFn *)(void *)wrapper); }

/* The guest address a live_function enters at, 0 for any other function. */
u64 live_entry_of(GuestFn *fn) {
    const u8 *p = (const u8 *)(void *)fn;
    u64 enter, guest;
    if (!jit_enter || !p || p[0] != 0x48 || p[1] != 0xBA || p[10] != 0x48 || p[11] != 0xB8 || p[20] != 0xFF || p[21] != 0xE0) return 0;
    memcpy(&guest, p + 2, 8);
    memcpy(&enter, p + 12, 8);
    return enter == (u64)(uintptr_t)jit_enter ? guest : 0;
}

/* Whether game functions that a plugin changes run live (else: they wait for a build, tools/skyline.py). On with plugins
 * opened from their own files (dump/skyline/live_plugins.txt); SSBU_LIVE_GAME=0 or 1 says so. */
int live_game(void) {
    static int on = -1;
    if (on < 0) {
        const char *e = getenv("SSBU_LIVE_GAME");
        char list[1200];
        snprintf(list, sizeof list, "%s/../skyline/live_plugins.txt", rt_data_dir);
        on = e && *e ? *e != '0' : GetFileAttributesA(list) != INVALID_FILE_ATTRIBUTES;
        if (on && !open_library()) on = 0;
    }
    return on;
}

/* Game code that runs live (host.c rt_make_live). */
static struct { u64 start, end; } parts[4096];
static u32 part_n;
int live_ranged(u64 a) {
    for (u32 i = 0, n = __atomic_load_n(&part_n, __ATOMIC_ACQUIRE); i < n; i++) if (a - parts[i].start < parts[i].end - parts[i].start) return 1;
    return 0;
}
int live_range(u64 start, u64 size) {   /* (one at a time: rt_make_live's lock) */
    if (!open_library() || part_n == sizeof parts / sizeof *parts || !jit_range(start, size)) return 0;
    parts[part_n].start = start; parts[part_n].end = start + size;
    __atomic_store_n(&part_n, part_n + 1, __ATOMIC_RELEASE);
    return 1;
}
void live_forget(u64 start, u64 size) { if (jit_forget) jit_forget(start, size); }

/* Whether this module runs live; said once it is mapped (host.c map_module), its code in place. */
int live_module(const char *name, u64 base, u64 text_size, int always) {   /* (always: opened from its own file) */
    const char *want = getenv("SSBU_LIVE");
    if (always) {
    } else if (!want || !*want || !strcmp(want, "0")) return 0;
    else if (!strcmp(want, "all")) {
        if (!strncmp(name, "lua2cpp_", 8)) return 0;   /* (the game's own fighter libraries: their C has the runtime's hooks and fixes) */
    } else {
        size_t n = strlen(name);
        const char *p = want;
        while ((p = strstr(p, name)) && !((p == want || p[-1] == ',') && (!p[n] || p[n] == ','))) p += n;
        if (!p) return 0;
    }
    if (!open_library() || !jit_range(base, text_size)) return 0;
    fprintf(stderr, "[live] %s runs from its own code, translated as it runs\n", name);
    return 1;
}

int live_running(void) { return jit_running && jit_running(); }   /* (host.c on_fault: a fault in translated code is the library's) */

void live_report(void) {
    if (!jit_stats) return;
    JitStats s;
    jit_stats(&s);
    fprintf(stderr, "[live] %llu calls into plugins' code, %llu out of it, %llu system calls, %llu accesses near 0; %u threads\n",
            (unsigned long long)s.enters, (unsigned long long)s.calls_out, (unsigned long long)s.svcs, (unsigned long long)s.bad, s.threads);
}
#else
int live_game(void) { return 0; }   /* (Linux, macOS: plugins are built, as before) */
#endif
