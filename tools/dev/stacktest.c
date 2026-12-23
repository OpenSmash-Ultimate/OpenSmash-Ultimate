/* A thread's part of its stack as the rollback saves it (NtCurrentTeb's StackBase, runtime/linux/win32.c):
 * nothing of the system's own may be in it - the thread's structure, the thread pointer's block, errno, a
 * thread-local variable - or a load puts an old copy of it back and the thread dies in its next wait.
 * Run by tests/test_thread_stack.py. Exit code 0: all is well; each line says what was looked at.
 *   stacktest            the check
 *   stacktest block      the same with the end of the thread's block as the top (as it was): on glibc it must fail */
#define _GNU_SOURCE 1
#include <windows.h>
#include <errno.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static __thread int own_local = 1;
static int by_block, bad;
static HANDLE go;

static void *block_end(void) {
#ifdef __APPLE__
    return pthread_get_stackaddr_np(pthread_self());
#else
    pthread_attr_t a; void *base = NULL; size_t size = 0;
    if (pthread_getattr_np(pthread_self(), &a)) return NULL;
    pthread_attr_getstack(&a, &base, &size); pthread_attr_destroy(&a);
    return (char *)base + size;
#endif
}
static uintptr_t thread_pointer(void) {
#ifdef __APPLE__
    uintptr_t p; __asm__("mrs %0, tpidrro_el0" : "=r"(p)); return p & ~(uintptr_t)7;
#else
    uintptr_t p; __asm__("mov %%fs:0, %0" : "=r"(p)); return p;
#endif
}
static void outside(const char *what, const void *p, uintptr_t low, uintptr_t top) {
    int in = (uintptr_t)p >= low && (uintptr_t)p < top;
    printf("%-28s %p %s\n", what, p, in ? "INSIDE the saved stack" : "outside");
    bad += in;
}
static __attribute__((noinline)) void put_back(uintptr_t from, uintptr_t top) {   /* a save and a load of what lies above this function */
    size_t n = top - from; void *copy = malloc(n);
    memcpy(copy, (void *)from, n);
    own_local = 2; errno = 34;
    memcpy((void *)from, copy, n);
    int e = errno; free(copy);
    printf("after a save and a load: errno %d, thread-local %d\n", e, own_local);
    if (e != 34 || own_local != 2) bad++;
}
static DWORD look(void *arg) {
    volatile int here = 7;
    NT_TIB *t = NtCurrentTeb();
    uintptr_t top = (uintptr_t)(by_block ? block_end() : t->StackBase), low = (uintptr_t)t->StackLimit;
    printf("%s: stack %p..%p\n", (const char *)arg, (void *)low, (void *)top);
    if (!((uintptr_t)&here >= low && (uintptr_t)&here < top)) { printf("this function's own frame is not in it\n"); bad++; }
    outside("the thread's structure", (void *)pthread_self(), low, top);
    outside("the thread pointer's block", (void *)thread_pointer(), low, top);
    outside("errno", &errno, low, top);
    outside("a thread-local variable", &own_local, low, top);
    put_back((uintptr_t)__builtin_frame_address(0), top);
    if (here != 7) bad++;
    if (!by_block) {   /* the next wait: a condition variable of the platform's, and the thread's end after it */
        WaitForSingleObject(go, 1000);
        Sleep(1);
    }
    return 0;
}
int main(int argc, char **argv) {
    by_block = argc > 1 && !strcmp(argv[1], "block");
    setvbuf(stdout, NULL, _IONBF, 0);
    go = CreateEventA(NULL, TRUE, FALSE, NULL);
    static const SIZE_T sizes[] = {0, 256 << 10, 16 << 20};
    for (int i = 0; i < 3; i++) {
        DWORD id;
        HANDLE h = CreateThread(NULL, sizes[i], look, i == 0 ? "a thread, default stack" : i == 1 ? "a thread, 256 KB" : "a thread, 16 MB", 0, &id);
        if (!h) { printf("no thread\n"); return 2; }
        if (!by_block) SetEvent(go);
        WaitForSingleObject(h, 10000); CloseHandle(h);
    }
    printf("%d wrong\n", bad);
    return bad != 0;
}
