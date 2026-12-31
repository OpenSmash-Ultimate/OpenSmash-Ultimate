"""macOS: the locks under which a program the archives have is made from its text (runtime/macos/gpu_metal_warm.h warm_text_lock)
hold. Darwin's pthread_rwlock is not valid when it is only zeros: every take of one returned EINVAL, nobody was kept out, and two
pipelines sharing a program freed the same object (the game ended at the results)."""
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
MAIN = r"""
#include <windows.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
struct Prewarm { char any[72]; };
%s
static struct Prewarm p[64];
static volatile int in, together;
static void *taker(void *lock) {
    for (int i = 0; i < 2000; i++) {
        AcquireSRWLockExclusive(lock);
        if (__atomic_add_fetch(&in, 1, __ATOMIC_SEQ_CST) != 1) together = 1;
        for (volatile int k = 0; k < 50; k++) { }
        __atomic_sub_fetch(&in, 1, __ATOMIC_SEQ_CST);
        ReleaseSRWLockExclusive(lock);
    }
    return NULL;
}
int main(void) {
    int shared = 0;
    for (int i = 0; i < 64; i++) {
        pthread_t t[4];
        in = together = 0;
        for (int k = 0; k < 4; k++) pthread_create(&t[k], NULL, taker, warm_text_lock(&p[i]));
        for (int k = 0; k < 4; k++) pthread_join(t[k], NULL);
        shared += together;
    }
    printf("%%d of 64 let two threads in at once\n", shared);
    return 0;
}
"""


@unittest.skipUnless(sys.platform == "darwin" and shutil.which("clang"), "macOS with clang")
class WarmTextLocks(unittest.TestCase):
    def test_one_thread_at_a_time(self):
        with open(os.path.join(ROOT, "runtime", "macos", "gpu_metal_warm.h"), encoding="utf-8") as f:
            own = re.search(r"^static SRWLOCK \*warm_text_lock\(.*?^}", f.read(), re.M | re.S)[0]
        with tempfile.TemporaryDirectory() as d:
            c, exe = os.path.join(d, "locks.c"), os.path.join(d, "locks")
            with open(c, "w") as f:
                f.write(MAIN % own)
            subprocess.run(["clang", "-O2", "-w", "-I", os.path.join(ROOT, "runtime", "macos", "include"),
                            "-I", os.path.join(ROOT, "runtime", "linux", "include"), c, "-o", exe], check=True)
            self.assertEqual(subprocess.run([exe], capture_output=True, text=True, timeout=60).stdout, "0 of 64 let two threads in at once\n")


if __name__ == "__main__":
    unittest.main()
