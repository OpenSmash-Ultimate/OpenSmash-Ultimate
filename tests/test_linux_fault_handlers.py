"""Linux: a write that faults reaches the handlers registered with AddVectoredExceptionHandler
(runtime/linux/win32.c rt_veh_fault, called by host.c's signal handler), as the rollback's state map
needs: the one that knows the page opens it and the write goes on, with errno and the last error as
they were; an address no handler knows is left to the crash report. Nothing on that way allocates.
And VirtualQuery's two ways, the kernel's PROCMAP_QUERY and /proc/self/maps read by hand, give the
same answers over the whole address space; GetWriteWatch tells of committed pages only. Skipped where there is no clang or the system is another."""
from pathlib import Path
import platform
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
HAVE = sys.platform == 'linux' and platform.machine() == 'x86_64' and shutil.which('clang') is not None

SRC = r'''
#include "%s"
#include <stdio.h>
#include <ucontext.h>
static volatile int inside, allocs;
void *__libc_malloc(size_t n);
void *malloc(size_t n) { if (inside) allocs++; return __libc_malloc(n); }
static unsigned char *area;
static int calls, crashed;
static sigjmp_buf out;
static LONG WINAPI mine(EXCEPTION_POINTERS *e) {
    unsigned char *a = (unsigned char *)(uintptr_t)e->ExceptionRecord->ExceptionInformation[1];
    MEMORY_BASIC_INFORMATION m;
    DWORD old;
    calls++;
    errno = 77; SetLastError(78);
    if (a < area || a >= area + 0x4000) return EXCEPTION_CONTINUE_SEARCH;
    if (e->ExceptionRecord->ExceptionCode != EXCEPTION_ACCESS_VIOLATION || e->ExceptionRecord->ExceptionInformation[0] != 1 || !e->ContextRecord->Rip) return EXCEPTION_CONTINUE_SEARCH;
    if (!VirtualQuery(a, &m, sizeof m) || m.Protect != PAGE_READONLY) return EXCEPTION_CONTINUE_SEARCH;
    VirtualProtect((void *)((uintptr_t)a & ~4095ull), 4096, PAGE_READWRITE, &old);
    return EXCEPTION_CONTINUE_EXECUTION;
}
static LONG WINAPI other(EXCEPTION_POINTERS *e) { (void)e; calls += 100; return EXCEPTION_CONTINUE_SEARCH; }
static void on(int s, siginfo_t *si, void *u) {
    ucontext_t *uc = u;
    inside = 1;
    int t = rt_veh_fault(si->si_addr, (u64)uc->uc_mcontext.gregs[REG_RIP], (u64)uc->uc_mcontext.gregs[REG_RSP]);
    inside = 0;
    if (t) return;
    crashed++;
    siglongjmp(out, 1);
}
#define CHECK(x) do { if (!(x)) { printf("line %%d: %%s\n", __LINE__, #x); return 1; } } while (0)
int main(void) {
    struct sigaction sa = {0};
    sa.sa_sigaction = on; sa.sa_flags = SA_SIGINFO | SA_NODEFER; sigaction(SIGSEGV, &sa, NULL);
    area = mmap(NULL, 0x5000, PROT_READ, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    munmap(area + 0x4000, 0x1000);
    if (!sigsetjmp(out, 1)) { area[0] = 1; CHECK(!"no handler yet"); }
    CHECK(crashed == 1 && calls == 0);
    AddVectoredExceptionHandler(1, mine);
    AddVectoredExceptionHandler(1, other);   /* (asked before the first) */
    errno = 5; SetLastError(6);
    area[0x1234] = 9;
    CHECK(errno == 5 && GetLastError() == 6 && area[0x1234] == 9 && calls == 101);
    area[0x1235] = 9;                        /* (writable now: no fault) */
    CHECK(calls == 101 && crashed == 1);
    if (!sigsetjmp(out, 1)) { *(volatile int *)0 = 1; CHECK(!"address 0"); }
    CHECK(crashed == 2);
    if (!sigsetjmp(out, 1)) { ((volatile unsigned char *)area)[0x4000] = 1; CHECK(!"past the area"); }
    CHECK(crashed == 3 && allocs == 0);
    /* every mapping and gap, asked both ways */
    int n = 0;
    for (u64 a = 0;;) {
        u64 l1 = 0, h1 = 0, l2 = 0, h2 = 0; int r1 = 0, w1 = 0, r2 = 0, w2 = 0;
        int k = map_at_or_after(a, &l1, &h1, &r1, &w1), m = maps_read(a, &l2, &h2, &r2, &w2);
        if (l2 >> 63) break;                 /* (the maps file has the kernel's own page too) */
        CHECK(k == m);
        if (k <= 0) break;
        CHECK(l1 == l2 && h1 == h2 && r1 == r2 && w1 == w2);
        a = h1; n++;
    }
    CHECK(n > 5);
    /* the write watch: committed pages only, whatever the range */
    if (!strncmp(rt_ww_mode(), "kernel", 6)) {
        static void *pg[64];
        ULONG_PTR c = 64; ULONG g;
        unsigned char *w = VirtualAlloc(NULL, 1ull << 34, MEM_RESERVE | MEM_WRITE_WATCH, PAGE_READWRITE);
        CHECK(w);
        u64 at[5] = {0, 0x5000, 0x300000, 0x40000000, (1ull << 34) - 0x2000};
        for (int i = 0; i < 5; i++) CHECK(VirtualAlloc(w + at[i], 0x2000, MEM_COMMIT, PAGE_READWRITE));
        CHECK(!GetWriteWatch(0, w, 1ull << 34, pg, &c, &g) && c == 0);
        for (int i = 0; i < 5; i++) w[at[i] + 0x1000 * (i & 1)] = 1;
        for (int pass = 0; pass < 3; pass++) {
            c = 64;
            CHECK(!GetWriteWatch(pass ? WRITE_WATCH_FLAG_RESET : 0, w, 1ull << 34, pg, &c, &g));
            CHECK(c == (pass < 2 ? 5 : 0));
            for (int i = 0; i < (int)c; i++) CHECK(pg[i] == w + at[i] + 0x1000 * (i & 1));
        }
        w[0] = w[at[4]] = w[at[2]] = 2;
        c = 2; CHECK(!GetWriteWatch(WRITE_WATCH_FLAG_RESET, w, 1ull << 34, pg, &c, &g) && c == 2 && pg[0] == w && pg[1] == w + at[2]);
        c = 2; CHECK(!GetWriteWatch(WRITE_WATCH_FLAG_RESET, w, 1ull << 34, pg, &c, &g) && c == 1 && pg[0] == w + at[4]);
        VirtualFree(w + at[2], 0x2000, MEM_DECOMMIT);
        c = 64; CHECK(!GetWriteWatch(0, w, 1ull << 34, pg, &c, &g) && c == 0);
    }
    printf("ok %%d\n", n);
    return 0;
}
'''


@unittest.skipUnless(HAVE, 'needs clang on Linux, x86-64')
class FaultHandlerTests(unittest.TestCase):
    def test_a_fault_reaches_the_handlers_and_a_crash_stays_one(self):
        with tempfile.TemporaryDirectory() as d:
            src, exe = Path(d, 't.c'), Path(d, 't')
            src.write_text('#include <setjmp.h>\n' + SRC % (ROOT / 'runtime' / 'linux' / 'win32.c'))
            r = subprocess.run(['clang', '-O1', '-w', '-D_GNU_SOURCE', '-I', str(ROOT / 'runtime' / 'macos' / 'include'), '-I', str(ROOT / 'runtime' / 'linux' / 'include'), '-I', str(ROOT / 'runtime'),
                                str(src), '-lpthread', '-o', str(exe)], capture_output=True, text=True, timeout=120)
            self.assertEqual(r.returncode, 0, r.stderr)
            r = subprocess.run([str(exe)], capture_output=True, text=True, timeout=60)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            self.assertIn('ok ', r.stdout)


if __name__ == '__main__':
    unittest.main()
