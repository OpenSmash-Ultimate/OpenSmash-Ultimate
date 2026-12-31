/* A read of guest memory that may be gone (Linux; Windows has __try there): a plain copy, and only where it faults does
 * the fault handler (host.c's on_fault) jump out of it. process_vm_readv, a system call for each read, took the Vulkan
 * back end's thread from about half a core to a whole one. */
#pragma once
#include <stdint.h>
#include <string.h>
typedef struct RtReadGuard { void *jb[5]; uintptr_t lo, hi, fault; volatile int on; } RtReadGuard;
extern _Thread_local RtReadGuard rt_read_guard;
/* the fault handler's part: returns when the fault is not a guarded read's */
static inline void rt_read_guard_fault(uintptr_t addr) {
    RtReadGuard *g = &rt_read_guard;
    if (!g->on || addr < g->lo || addr >= g->hi) return;
    g->on = 0;
    g->fault = addr;
    __builtin_longjmp(g->jb, 1);
}
/* n bytes at src into dst (cmp: compared with it, *same said). 0 if some of them are gone. */
__attribute__((noinline)) static int rt_guarded(void *dst, const void *src, size_t n, int cmp, int *same) {
    RtReadGuard *volatile g = &rt_read_guard;
    g->lo = (uintptr_t)src; g->hi = g->lo + n;
    if (__builtin_setjmp(g->jb)) return 0;
    g->on = 1;
    __atomic_signal_fence(__ATOMIC_SEQ_CST);
    if (cmp) *same = !memcmp(dst, src, n);
    else memcpy(dst, src, n);
    __atomic_signal_fence(__ATOMIC_SEQ_CST);
    g->on = 0;
    return 1;
}
