"""macOS: a program of the set-up's archives has its library and function changed under warm_text_lock alone (gpu_metal_warm.h
warm_from_text, warm_text_drop). prewarm_take and prewarm_ready hold warm_lock, so they must leave those two alone: read just as another
thread freed them, they ended the game. The header's own functions, with a compiler that makes empty objects, under clang's thread sanitizer."""
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BEFORE = r"""
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <unistd.h>
#import <Foundation/Foundation.h>
/* (the few names of runtime/linux/include/windows.h used here: that header and Foundation's do not go together) */
typedef int32_t LONG; typedef long long LONG64;
typedef struct SRWLOCK { pthread_rwlock_t l; } SRWLOCK;
#define SRWLOCK_INIT {PTHREAD_RWLOCK_INITIALIZER}
static void AcquireSRWLockExclusive(SRWLOCK *l) { pthread_rwlock_wrlock(&l->l); }
static void ReleaseSRWLockExclusive(SRWLOCK *l) { pthread_rwlock_unlock(&l->l); }
static void Sleep(int ms) { usleep(ms * 1000); }
#define InterlockedIncrement(p) __atomic_add_fetch(p, 1, __ATOMIC_SEQ_CST)
#define InterlockedDecrement(p) __atomic_sub_fetch(p, 1, __ATOMIC_SEQ_CST)
@protocol MTLLibrary @end
@protocol MTLFunction @end
@protocol MTLComputePipelineState @end
typedef uint64_t u64; typedef uint32_t u32; typedef uint8_t u8;
enum { SHADER_VERTEX, SHADER_PIXEL, SHADER_COMPUTE };
enum { STEP_CACHE };
typedef struct Shader { u64 hash, table_hash; u32 vs_outputs; int stage; struct Prewarm *pw; id lib, fn, cs; NSString *entry; char *msl; LONG state; } Shader;
struct Compiler { int step; };
static LONG compiles_pending, warm_match; static LONG64 gfx_stat_shaders;
static struct { u32 notext; } warm_stat;
static SRWLOCK warm_lock = SRWLOCK_INIT;
static struct { u32 programs, pipelines; } warm_absent;
#define InterlockedIncrement64(p) __atomic_add_fetch(p, 1, __ATOMIC_SEQ_CST)
static void publish(LONG *s, LONG v) { *s = v; }
static void enqueue_shader(Shader *s) { }
static void program_targets(const char *t, u32 *a, u32 *b) { }
static int compile_msl(struct Compiler *me, const char *t, int stage, const char *name, void *none, id *lib, id *fn, id *cs) { *lib = [NSObject new]; *fn = [NSObject new]; return 1; }
"""
AFTER = r"""
static Prewarm one[1], *prewarm_table = one;
static Prewarm *prewarm_find(Prewarm *t, const WarmKey *k, int insert) { return t; }
static char *prewarm_text(const Prewarm *p) { return strdup("text"); }
"""
MAIN = r"""
enum { TIMES = 3000 };
static void *maker(void *any) {
    struct Compiler me = {0};
    for (int i = 0; i < TIMES; i++) @autoreleasepool { id lib = nil, fn = nil; warm_from_text(&me, one, &lib, &fn); warm_text_drop(one); }
    return NULL;
}
static void *taker(void *any) {
    struct Compiler me = {0};
    for (int i = 0; i < TIMES; i++) @autoreleasepool { Shader s = {0}; id lib = nil, fn = nil; prewarm_take(&s); prewarm_ready(&me, one, &lib, &fn); }
    return NULL;
}
int main(void) { @autoreleasepool {
    struct Compiler me = {0};
    id lib = nil, fn = nil;
    Shader s = {0};
    one->state = PW_READY; one->lib = [NSObject new]; one->fn = [NSObject new];
    printf("made here: %d %d", prewarm_take(&s), s.lib == one->lib && s.fn == one->fn && !s.entry);
    printf(" %d %d\n", prewarm_ready(&me, one, &lib, &fn), lib == one->lib && fn == one->fn);
    one->lib = one->fn = nil; one->entry = @"entry"; s = (Shader){0}; lib = fn = nil;
    printf("an archive's: %d %d", prewarm_take(&s), s.entry == one->entry);
    printf(" %d", prewarm_ready(&me, one, &lib, &fn));
    printf(" %d %d\n", warm_from_text(&me, one, &lib, &fn), lib && fn);
    pthread_t t[4];
    for (int i = 0; i < 4; i++) pthread_create(&t[i], NULL, i % 2 ? maker : taker, NULL);
    for (int i = 0; i < 4; i++) pthread_join(t[i], NULL);
    puts("done");
} return 0; }
"""


@unittest.skipUnless(sys.platform == "darwin" and shutil.which("clang"), "macOS with clang")
class WarmEntry(unittest.TestCase):
    def test_an_archives_program_is_read_under_its_own_lock(self):
        with open(os.path.join(ROOT, "runtime", "macos", "gpu_metal_warm.h"), encoding="utf-8") as f:
            text = f.read()
        types = text[text.index("typedef struct WarmKey {"):text.index("#define PREWARM_SLOTS")]
        own = [re.search(r"^static (?:int|void|SRWLOCK) \*?%s\(.*?^}" % n, text, re.M | re.S)[0]
               for n in ("prewarm_take", "prewarm_ready", "warm_text_lock", "warm_from_text", "warm_text_drop")]
        with tempfile.TemporaryDirectory() as d:
            m, exe = os.path.join(d, "entry.m"), os.path.join(d, "entry")
            with open(m, "w") as f:
                f.write(BEFORE + types + AFTER + "\n".join(own) + MAIN)
            built = subprocess.run(["clang", "-O1", "-g", "-w", "-fobjc-arc", "-fsanitize=thread", m, "-framework", "Foundation", "-o", exe],
                                   capture_output=True, text=True)
            if "tsan" in built.stderr:
                self.skipTest("clang without its thread sanitizer")
            self.assertEqual(built.returncode, 0, built.stderr)
            ran = subprocess.run([exe], capture_output=True, text=True, timeout=60, env={**os.environ, "TSAN_OPTIONS": "halt_on_error=1 exitcode=66"})
        self.assertNotIn("data race", ran.stderr)
        self.assertEqual((ran.returncode, ran.stdout), (0, "made here: 1 1 1 1\nan archive's: 1 1 1 1 1\ndone\n"), ran.stderr[-600:])


if __name__ == "__main__":
    unittest.main()
