"""A crash on a thread whose stack cannot be walked still gives a whole report (runtime/host.c crash_report): the guest frames, the other
threads and the minidump. host.c's own report, walk, fault handler and minidump helper; what the game would add is a line each."""
from pathlib import Path
import os
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import cc  # noqa: E402

HEAD = r"""
#include <windows.h>
#include <dbghelp.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
typedef unsigned char u8; typedef unsigned u32; typedef unsigned long long u64;
__declspec(thread) int rt_probing;
static void nap(DWORD ms) { if (ms != 90000) SleepEx(ms, FALSE); }   /* (on_fault's wait for a report under way: not waited out here) */
#define Sleep nap
#define RT_MEMBASE 0x700000000000ull
#define ASPACE_SIZE 0x8000000000ull
#define H2G(p) ((u64)(uintptr_t)(p))
typedef struct Cpu { void *thread; } Cpu;
static __declspec(thread) Cpu *rt_thread_cpu; static Cpu *rt_fiber_cpu(void) { return NULL; }
static const char *phase = "the test"; static int rt_trace; static char rt_romfs_warning[8];
static void (*rt_crash_module_hook)(const char *);

/* functions with a frame of 0x1098 bytes that read address 0x123450: on the stack given, and on the thread's own */
void broken(void *top); void sound(void); extern char game_code[], game_end[];
__asm__(".text\n.globl broken\n.globl sound\n.globl game_code\n.globl game_end\ngame_code:\n"
        ".seh_proc broken\nbroken:\nsub rsp, 0x1098\n.seh_stackalloc 0x1098\n.seh_endprologue\n"
        "lea rsp, [rcx - 16]\nmov eax, 0x123450\nmov rax, qword ptr [rax]\nud2\n.seh_endproc\n"
        ".seh_proc sound\nsound:\nsub rsp, 0x98\n.seh_stackalloc 0x98\n.seh_endprologue\n"
        "mov eax, 0x123450\nmov rax, qword ptr [rax]\nadd rsp, 0x98\nret\n.seh_endproc\ngame_end:\n");

static u64 guest_of_frame(u64 pc, int exact) { (void)exact; return pc >= (u64)game_code && pc < (u64)game_end ? 0x1000 : 0; }
static const char *rt_describe(u64 a, char *b, size_t n) { snprintf(b, n, "main+%#llx", a); return b; }
static void crash_blame(void **f, int n, int from_pc, int near_null) {}
int kernel_fault_report(void (*line)(const char *), u64 g) { return 0; }
void kernel_thread_states(void (*line)(const char *)) { line("  guest thread 7: here\n"); }
int profile_dump_threads(void (*line)(const char *)) { line("thread 99 the others\n"); return 1; }
void gfx_report_compiles(void (*line)(const char *)) { line("the compiles\n"); }
const char *rt_build_commit(void) { return NULL; }
/* (no plugins here: hle_live.c, hle_null_page.c) */
static void *by_host; static u64 guest_of(u64 pc) { return 0; }
int live_running(void) { return 0; }
int null_page_fault(EXCEPTION_POINTERS *e, u64 (*guest_at)(u64 pc)) { return 0; }
"""

TAIL = r"""
int main(int argc, char **argv) {
    if (argc == 6 && !strcmp(argv[1], "--write-dump")) return write_dump_main(argv);
    dump_helper_start();
    crash_reporter_start();
    AddVectoredExceptionHandler(1, on_fault);
    if (argc > 1) sound();
    char *m = VirtualAlloc(NULL, 0x40000, MEM_RESERVE, PAGE_NOACCESS);   /* (a stack whose top is the end of its memory) */
    if (!m || !VirtualAlloc(m, 0x20000, MEM_COMMIT, PAGE_READWRITE)) return 10;
    broken(m + 0x20000);
    return 11;
}
"""


@unittest.skipUnless(os.name == "nt" and os.path.exists(cc.CLANG), "Windows' crash report")
class BrokenStackTests(unittest.TestCase):
    def test_report(self):
        source = (ROOT / "runtime" / "host.c").read_text(encoding="utf-8")

        def part(first, last):
            at = source.index(first)
            return source[at:source.index(last, at)]
        code = (part("static HANDLE report_file", "#else") + part("/* (no heap: a crash may have happened inside the allocator) */", "const char *rt_build_commit(void);")
                + part("static struct { HANDLE request, done;", "#else\n/* Linux: no minidumps.") + part("static void print_frames(", "\n}\n") + "\n}\n"
                + part("static int unwind(CONTEXT ctx", "\n}\n") + "\n}\n"
                + part("static struct { HANDLE go; EXCEPTION_POINTERS *e;", "\n")
                + "\nvoid (*rt_crash_state_hook)(char *b, size_t n, const void *kthread);\n"
                + part("#define CRASH_OUT out", "/* (v0.5.5) The last chance"))
        with tempfile.TemporaryDirectory() as d:
            src, exe = Path(d) / "report.c", Path(d) / "report.exe"
            src.write_text(HEAD + code + TAIL, encoding="utf-8")
            built = subprocess.run([cc.CLANG, "/nologo", "/O2", "-Wno-everything", *cc.LINK_FLAGS, "/I", str(ROOT / "runtime"), str(src),
                                    "/Fo" + d + os.sep, "/Fe" + str(exe), "/link", *cc.LINK_OPTIONS], capture_output=True, text=True)
            self.assertEqual(built.returncode, 0, built.stdout + built.stderr)
            env = {k: v for k, v in os.environ.items() if not k.startswith("SSBU_")}
            for how in ([], ["sound"]):
                with self.subTest(how=how or ["broken"]):
                    here = Path(d) / (how or ["broken"])[0]
                    here.mkdir()
                    r = subprocess.run([str(exe), *how], cwd=here, env=env, capture_output=True, text=True, timeout=60)
                    self.assertEqual(r.returncode, 5, r.stderr)   # (6: a second fault, in the report itself)
                    texts, dumps = list((here / "reports").glob("*.txt")), list((here / "reports").glob("*.dmp"))
                    self.assertEqual((len(texts), len(dumps)), (1, 1), r.stderr)
                    said, last = texts[0].read_text(encoding="utf-8"), -1
                    for line in ("reading address", "host pc ", "the compiles", "guest backtrace (innermost first):\n  main+0x1000\n",
                                 "guest thread 7: here", "thread 99 the others", "; minidump: "):
                        self.assertGreater(said.find(line), last, line + " in\n" + said)
                        last = said.find(line)
                    self.assertGreater(dumps[0].stat().st_size, 1000)
                    self.assertEqual("  host frame " in said, bool(how), said)


if __name__ == "__main__":
    unittest.main()
