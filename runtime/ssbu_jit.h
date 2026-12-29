/* Guest code run live (ssbu_jit.dll): a Skyline plugin's own arm64 code, translated as it runs, no build step.
 * The runtime loads the library (runtime/hle_live.c) and hands it what it needs; C on both sides. */
#pragma once
#include <stdint.h>

#define SSBU_JIT_API 3

typedef struct JitHost {
    uint32_t api, size;
    void (*(*lookup)(uint64_t guest))(void *cpu);              /* the native function at a guest address (rt_lookup): never NULL */
    void (*svc)(void *cpu, uint32_t number);
    void (*trap)(void *cpu, uint64_t pc, const char *why);     /* does not return */
    uint64_t (*ticks)(void);
    /* A memory access that faulted: 1 and the value (or the write dropped) when the runtime goes on from it, 0: the access is
     * made for real, and is the crash it is. */
    int (*bad_access)(uint64_t at, int write, uint64_t pc);
    /* As an instruction is translated: what is there (JIT_INLINE, JIT_LEAVE), its word changed where the runtime has another. */
    int (*code_at)(uint64_t pc, uint32_t *word);
    void (*inline_hook)(void *cpu, uint64_t pc);               /* the hooks before that instruction (rt_inline_hook) */
    /* The store marks (runtime/rt_marks.h): a store at `a` also sets the byte at (a >> 8) + marks_at, for a in [marks_low, marks_low
     * + marks_bytes). marks_bytes 0: none. */
    uint64_t marks_low, marks_bytes;
    int64_t marks_at;
} JitHost;

#define JIT_INLINE 1   /* hooks run before it */
#define JIT_LEAVE 2    /* a function with a hook in its place: the call goes out, to lookup's answer */

/* The guest's registers, as runtime/recomp.h's Cpu lays them out (checked there and here). */
typedef struct JitCpu {
    uint64_t x[31], sp;
    uint64_t v[32][2];
    uint32_t fpcr, fpsr;
    uint64_t tpidr, tpidrro;
    void *thread;
} JitCpu;

/* A guest C++ exception, as a host one (hle_unwind.c raises it): the landing pad and its frame's stack pointer. */
#define JIT_EH_CODE 0xE0E4C5A0u

typedef struct JitStats { uint64_t enters, calls_out, svcs, bad; uint32_t threads; } JitStats;

typedef int JitOpenFn(const JitHost *host);                                 /* 1: ready */
typedef int JitRangeFn(uint64_t start, uint64_t size);                      /* a module's code: runs live from now on */
typedef void JitEnterFn(JitCpu *cpu, uint64_t pc);                          /* a guest function, from its entry to its return (JitEnterOriginal: past a hook in its place) */
typedef void JitForgetFn(uint64_t start, uint64_t size);                    /* the code there, or what code_at says of it, has changed */
typedef int JitRunningFn(void);                                             /* this thread is in translated code (its faults are the library's) */
typedef void JitStatsFn(JitStats *out);
