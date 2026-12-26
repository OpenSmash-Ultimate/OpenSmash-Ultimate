"""The walk of a stopped thread's stack (runtime/host.c unwind: the [status] lines every 30 s): a thread stopped between a function's last pops
and its ret, with a vzeroupper there, makes Windows read past the stack's top. The walk ends there with the frames it has. unwind()'s own code."""
from pathlib import Path
import os
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import cc  # noqa: E402

HARNESS = r"""
#include <windows.h>
#include <stdio.h>
__declspec(thread) int rt_probing;
/*UNWIND*/

/* The end of main+0x5ec00 as compiled in 0.6.4-rc.4: a frame of 0x1098 bytes, xmm6 kept at 0xff0. Never run, only walked. */
void big(void); extern char big_pop[];
__asm__(".text\n.globl big\n.globl big_pop\n.seh_proc big\nbig:\n"
        "push r15\n.seh_pushreg r15\n"
        "sub rsp, 0x1098\n.seh_stackalloc 0x1098\n"
        "vmovaps xmmword ptr [rsp + 0xff0], xmm6\n.seh_savexmm xmm6, 0xff0\n.seh_endprologue\n"
        "nop\n"
        "vmovaps xmm6, xmmword ptr [rsp + 0xff0]\n"
        "add rsp, 0x1098\n"
        "big_pop:\npop r15\nvzeroupper\nret\n.seh_endproc\n");

/* (host.c on_fault: a fault outside a guard is the game's end) */
static LONG WINAPI on_fault(EXCEPTION_POINTERS *e) {
    if (rt_probing || e->ExceptionRecord->ExceptionCode != EXCEPTION_ACCESS_VIOLATION) return EXCEPTION_CONTINUE_SEARCH;
    printf("crash: reading %#llx\n", (unsigned long long)e->ExceptionRecord->ExceptionInformation[1]);
    fflush(stdout);
    ExitProcess(3);
}

static __declspec(noinline) int here(void **a, int *na, void **b) {
    CONTEXT c;
    RtlCaptureContext(&c);
    *na = CaptureStackBackTrace(0, 62, a, NULL);
    return unwind(c, b, 62);
}

int main(void) {
    AddVectoredExceptionHandler(1, on_fault);
    /* a stack whose top is the end of its memory: 16 bytes left at the pop, r15's and the return address */
    char *m = VirtualAlloc(NULL, 0x20000, MEM_RESERVE, PAGE_NOACCESS), *top = m + 0x10000;
    if (!m || !VirtualAlloc(m, 0x10000, MEM_COMMIT, PAGE_READWRITE)) return 10;
    CONTEXT c = {0};
    c.ContextFlags = CONTEXT_FULL;
    c.Rip = (DWORD64)big_pop;
    c.Rsp = (DWORD64)(top - 16);
    void *f[62];

    /* does this Windows still misread the spot? */
    int misread = 0;
    rt_probing = 1;
    __try {
        CONTEXT t = c; DWORD64 image, est; void *hd;
        PRUNTIME_FUNCTION fn = RtlLookupFunctionEntry(t.Rip, &image, NULL);
        if (!fn) return 11;
        RtlVirtualUnwind(UNW_FLAG_NHANDLER, image, t.Rip, fn, &t, &hd, &est, NULL);
    } __except (EXCEPTION_EXECUTE_HANDLER) { misread = 1; }
    rt_probing = 0;
    if (!misread) return 77;

    int n = unwind(c, f, 62);   /* (without the guard: exit code 3) */
    if (n != 1 || f[0] != (void *)big_pop) { printf("%d frames\n", n); return 12; }
    if (rt_probing != 0) return 13;
    rt_probing = 1;             /* (the crash report has its own guard around the walk: it stays) */
    n = unwind(c, f, 62);
    if (n != 1 || rt_probing != 1) return 14;
    rt_probing = 0;

    /* the frames before the fault are kept: called from there, a function without unwind data */
    char *leaf = VirtualAlloc(NULL, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    c.Rip = (DWORD64)leaf;
    c.Rsp = (DWORD64)(top - 24);
    *(DWORD64 *)(top - 24) = (DWORD64)big_pop;
    n = unwind(c, f, 62);
    if (n != 2 || f[0] != (void *)leaf || f[1] != (void *)big_pop || rt_probing) { printf("%d frames\n", n); return 15; }

    /* a leaf at the very top of the stack, and the room for frames: the other ways out */
    c.Rsp = (DWORD64)top;
    if (unwind(c, f, 62) != 1 || rt_probing) return 16;
    c.Rsp = (DWORD64)(top - 24);
    if (unwind(c, f, 1) != 1 || rt_probing) return 17;

    /* a sound stack is walked to its end, as Windows' own walk of it */
    void *a[62]; int na = 0;
    n = here(a, &na, f);
    if (rt_probing || na < 3 || n < na) { printf("%d of %d frames\n", n, na); return 18; }
    for (int i = 1; i < na; i++) if (a[i] != f[i]) { printf("frame %d differs\n", i); return 19; }
    return 0;
}
"""


@unittest.skipUnless(os.name == "nt" and os.path.exists(cc.CLANG), "Windows' own stack walk")
class StatusWalkTests(unittest.TestCase):
    def test_walk(self):
        source = (ROOT / "runtime" / "host.c").read_text(encoding="utf-8")
        at = source.index("static int unwind(CONTEXT ctx")
        walk = source[at:source.index("\n}\n", at) + 3]
        with tempfile.TemporaryDirectory() as d:
            src, exe = Path(d) / "walk.c", Path(d) / "walk.exe"
            src.write_text(HARNESS.replace("/*UNWIND*/", walk), encoding="utf-8")
            built = subprocess.run([cc.CLANG, "/nologo", "/O2", "-Wno-everything", *cc.LINK_FLAGS, str(src), "/Fo" + d + os.sep, "/Fe" + str(exe),
                                    "/link", *cc.LINK_OPTIONS], capture_output=True, text=True)
            self.assertEqual(built.returncode, 0, built.stdout + built.stderr)
            r = subprocess.run([str(exe)], capture_output=True, text=True, timeout=60)
            if r.returncode == 77:
                self.skipTest("this Windows walks out of a function's end with a vzeroupper by itself")
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)


if __name__ == "__main__":
    unittest.main()
