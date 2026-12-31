/* How many logical processors the runtime sizes its own thread pools for (rt_cpu_count).
 *
 * The system's count, unless SSBU_CPU_LIMIT=<n>[@<first>] (tests: a smaller PC on this one) asks for fewer: then n, and
 * host.c's main keeps the whole process on the n logical processors from <first> (default 0). What it cannot shrink: the
 * graphics driver's and the C runtime's own pools, sized by the system's count before or without asking this.
 *
 * Needs <windows.h> (or the Linux port's) first. */
#ifndef SSBU_CPU_COUNT_H
#define SSBU_CPU_COUNT_H
#include <stdlib.h>

static inline unsigned rt_cpu_count(void) {
    SYSTEM_INFO si;
    GetSystemInfo(&si);
    const char *e = getenv("SSBU_CPU_LIMIT");
    unsigned n = e && *e ? (unsigned)strtoul(e, NULL, 10) : 0;
    return n && n < si.dwNumberOfProcessors ? n : si.dwNumberOfProcessors;
}
#endif
