/* What tools/glslang_shim.c takes from <windows.h>, for the Linux build of the same file
 * (tools/linux/build_glslang.py: libssbu_glslang.so). The shim itself stays as it is: its text is part of
 * the prebuilt Windows DLL's key (tools/glslang_lib.py prebuilt_key). */
#pragma once
#include <pthread.h>

typedef int BOOL;
typedef void *PVOID;
#define CALLBACK
#define __declspec(x) __attribute__((visibility("default")))   /* (dllexport is the only one; the rest is -fvisibility=hidden) */

typedef struct INIT_ONCE { pthread_mutex_t lock; int done; } INIT_ONCE, *PINIT_ONCE;
#define INIT_ONCE_STATIC_INIT {PTHREAD_MUTEX_INITIALIZER, 0}
/* As Windows': one thread runs start, the others wait for it; one that failed is tried again at the next call. */
static inline BOOL InitOnceExecuteOnce(PINIT_ONCE once, BOOL (CALLBACK *start)(PINIT_ONCE, PVOID, PVOID *), PVOID arg, PVOID *ctx) {
    pthread_mutex_lock(&once->lock);
    if (!once->done) once->done = start(once, arg, ctx);
    BOOL done = once->done;
    pthread_mutex_unlock(&once->lock);
    return done;
}
