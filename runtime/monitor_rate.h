/* The refresh rate of the window's monitor, asked on a thread of its own (gpu_display.c, Windows).
 * It was asked once a second on the thread that shows the pictures. Windows can keep that call waiting: once some 390 ms in
 * a match (2026-12-24), while the main thread waited for a free picture. The thread asks when the window has moved or
 * the desktop has changed (monitor_rate_ask), and every 30 s for a change nobody told us of; the others read the answer.
 * tests/test_monitor_rate.py runs this alone, with a slow made-up monitor. */
#ifndef MONITOR_RATE_H
#define MONITOR_RATE_H
#include <stdio.h>
#include <windows.h>

typedef struct MonitorRate {
    int (*get)(void);              /* asks Windows: Hz, 0 unknown */
    HANDLE ask;                    /* set: ask (again) */
    volatile LONG hz;              /* the last answer; -1: none yet */
    volatile LONG answers;         /* counts the answers that were asked for or differ from the one before */
    volatile LONG slow;            /* calls that took over 20 ms */
    DWORD again_ms, gap_ms;        /* asked again by itself after; at least this long between two calls (a window being dragged) */
} MonitorRate;

static int monitor_rate_get(MonitorRate *m) {   /* (and a line when the call was slow: the first 20) */
    LARGE_INTEGER f, a, b;
    QueryPerformanceFrequency(&f);
    QueryPerformanceCounter(&a);
    int hz = m->get();
    QueryPerformanceCounter(&b);
    double ms = (double)(b.QuadPart - a.QuadPart) * 1000 / (double)f.QuadPart;
    if (ms > 20 && InterlockedIncrement(&m->slow) <= 20)
        fprintf(stderr, "[display] Windows took %.0f ms to say the monitor's rate (%d Hz)\n", ms, hz);
    return hz;
}

static DWORD WINAPI monitor_rate_run(void *p) {
    MonitorRate *m = p;
    for (int asked = 1;;) {
        int hz = monitor_rate_get(m);
        LONG was = InterlockedExchange(&m->hz, hz);
        if (asked || was != hz) InterlockedIncrement(&m->answers);
        Sleep(m->gap_ms);
        asked = WaitForSingleObject(m->ask, hz > 0 || m->again_ms < 1000 ? m->again_ms : 1000) == WAIT_OBJECT_0;   /* (unknown: again in a second) */
    }
}

/* 0: no thread could be started (the caller asks itself, as before). */
static int monitor_rate_start(MonitorRate *m, int (*get)(void)) {
    m->get = get;
    m->hz = -1;
    if (!m->again_ms) m->again_ms = 30000;
    if (!m->gap_ms) m->gap_ms = 100;
    m->ask = CreateEventW(NULL, FALSE, FALSE, NULL);
    HANDLE t = m->ask ? CreateThread(NULL, 256 * 1024, monitor_rate_run, m, STACK_SIZE_PARAM_IS_A_RESERVATION, NULL) : NULL;
    if (!t) return 0;
    CloseHandle(t);
    return 1;
}
static void monitor_rate_ask(MonitorRate *m) { if (m->ask) SetEvent(m->ask); }
#endif
