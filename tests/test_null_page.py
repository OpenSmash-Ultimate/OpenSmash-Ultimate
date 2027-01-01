"""runtime/null_page.h, hle_null_page.c: a plugin's empty pointer followed gives 0 and a write is dropped, as on an
emulator (host.c on_fault, SSBU_NULL_PAGE).
Real machine code is run over addresses near 0 with the handler in place: every form clang writes for the game's loads
and stores must go on with a 0, leave the address's register as it was, and leave the page of zeros clean. The forms
that are not done (a call through the pointer, a register that is both address and number) must be refused."""
from pathlib import Path
import os
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))

if os.name == 'nt':
    import cc  # noqa: E402
    HAVE = os.path.exists(cc.CLANG)
else:
    HAVE = False

SOURCE = r'''#include <windows.h>
#include <stdint.h>
#include <stdio.h>
typedef uint8_t u8; typedef uint32_t u32; typedef uint64_t u64;
#define HOST_H
static int plugins = 1;
int rt_plugin_patches_on(void) { return plugins; }
const char *rt_describe(u64 a, char *b, size_t n) { snprintf(b, n, "%#llx", a); return b; }
#include "hle_null_page_under_test.c"
static u64 guest_at(u64 pc) { return 0x7100000000ull; }
static u64 not_guest(u64 pc) { return 0; }
static u64 (*at_pc)(u64) = guest_at;
static LONG CALLBACK handler(EXCEPTION_POINTERS *e) { return null_page_fault(e, at_pc) ? EXCEPTION_CONTINUE_EXECUTION : EXCEPTION_CONTINUE_SEARCH; }
#define CHECK(x) do { if (!(x)) { printf("failed: %s (line %d)\n", #x, __LINE__); return 1; } } while (0)
static int clean(void) { for (u32 i = 0; i < 2 * NULL_PAGE_SIZE; i++) if (step.zeros && step.zeros[i]) return 0; return !step.stepping; }
/* (the load in a function of its own: clang's __try guards calls, not an instruction of the same function) */
__declspec(noinline) static u64 load(u64 at) { u64 v; __asm__ volatile("movq (%1), %0" : "=r"(v) : "r"(at)); return v; }
__declspec(noinline) static int faults(u64 at) { __try { load(at); return 0; } __except (EXCEPTION_EXECUTE_HANDLER) { return 1; } }
static volatile LONG wrong;
static DWORD WINAPI many(void *arg) {   /* threads at once: each its own zeros */
    for (int i = 0; i < 3000; i++) {
        u64 v = 1, p = 0x188 + (u64)(uintptr_t)arg * 8, q = p;
        __asm__ volatile("movq $77, (%1)\n movq (%1), %0" : "=r"(v), "+r"(p));
        if (v || p != q) InterlockedIncrement(&wrong);
    }
    return 0;
}
int main(void) {
    AddVectoredExceptionHandler(1, handler);
    u64 p = 0, v = 5, w = 7;
    /* the crash it was made for: rax = *(rax + 0x188) */
    __asm__ volatile("movq 0x188(%0), %0" : "+r"(p)); CHECK(p == 0);
    /* a load over its own base with a real address in it */
    p = 0x23d; __asm__ volatile("movq (%0), %0" : "+r"(p)); CHECK(p == 0);
    p = 0x40; __asm__ volatile("movl 8(%1), %k0" : "=r"(v), "+r"(p)); CHECK(v == 0 && p == 0x40);
    v = 5; __asm__ volatile("movzbl 1(%1), %k0" : "=r"(v), "+r"(p)); CHECK(v == 0 && p == 0x40);
    v = 5; __asm__ volatile("movswq (%1), %0" : "=r"(v), "+r"(p)); CHECK(v == 0 && p == 0x40);
    /* base and index, r8 to r15 */
    { register u64 b __asm__("r13") = 0x100, x __asm__("r14") = 3; v = 5;
      __asm__ volatile("movq 8(%1,%2,8), %0" : "=r"(v), "+r"(b), "+r"(x)); CHECK(v == 0 && b == 0x100 && x == 3); }
    /* an index that counts once and no base */
    v = 5; __asm__ volatile("movq 0x10(,%1,1), %0" : "=r"(v), "+r"(p)); CHECK(v == 0 && p == 0x40);
    /* an address made of two registers, one of them far off */
    { u64 b = 0x7100000000ull, x = 0x20 - 0x7100000000ull; v = 5;
      __asm__ volatile("movq (%1,%2), %0" : "=r"(v), "+r"(b), "+r"(x)); CHECK(v == 0 && b == 0x7100000000ull); }
    /* SSE and AVX, aligned ones too */
    { __m128 f = _mm_set1_ps(3); float o[4]; p = 0x30;
      __asm__ volatile("movss 4(%1), %0" : "=x"(f), "+r"(p)); _mm_storeu_ps(o, f); CHECK(o[0] == 0 && p == 0x30);
      f = _mm_set1_ps(3); __asm__ volatile("movaps (%1), %0" : "=x"(f), "+r"(p)); _mm_storeu_ps(o, f); CHECK(o[0] == 0 && o[3] == 0 && p == 0x30);
      f = _mm_set1_ps(3); __asm__ volatile("vmovups 1(%1), %0" : "=x"(f), "+r"(p)); _mm_storeu_ps(o, f); CHECK(o[2] == 0 && p == 0x30);
      f = _mm_set1_ps(3); __asm__ volatile("vaddss (%1), %0, %0" : "+x"(f), "+r"(p)); _mm_storeu_ps(o, f); CHECK(o[0] == 3 && p == 0x30);
      __asm__ volatile("vmovups %0, (%1)" : "+x"(f), "+r"(p)); CHECK(p == 0x30 && clean()); 
      { register u64 far_ __asm__("r11") = 0x50; __asm__ volatile("vmovups (%1), %0" : "=x"(f), "+r"(far_)); _mm_storeu_ps(o, f); CHECK(o[1] == 0 && far_ == 0x50); } }
    /* writes: dropped, and not there for the next read */
    p = 0; __asm__ volatile("movq %1, 0x40(%0)" : "+r"(p) : "r"(w)); CHECK(p == 0 && w == 7 && clean());
    __asm__ volatile("movb $9, 0x38(%0)" : "+r"(p)); CHECK(p == 0 && clean());
    v = 5; __asm__ volatile("movq 0x40(%1), %0" : "=r"(v), "+r"(p)); CHECK(v == 0);
    __asm__ volatile("movq %0, 8(%0)" : "+r"(p)); CHECK(p == 0 && clean());
    /* read and write in one, and the game's compare-and-swap: it finds 0 */
    __asm__ volatile("addl $3, (%0)" : "+r"(p)); CHECK(p == 0 && clean());
    { u64 expect = 0, base = 0x60; register u64 b __asm__("rcx") = base; u8 same;
      __asm__ volatile("lock cmpxchgq %3, (%1)\n sete %b2" : "+a"(expect), "+r"(b), "=&d"(same) : "r"(w) : "cc"); CHECK(same && expect == 0 && b == base && clean()); }
    /* flags are the instruction's own */
    { u8 z; __asm__ volatile("cmpq $0, 0x10(%1)\n sete %0" : "=q"(z), "+r"(p) : : "cc"); CHECK(z == 1); }
    /* the last bytes below 64 KB */
    p = 0xFFF8; v = 5; __asm__ volatile("movq (%1), %0" : "=r"(v), "+r"(p)); CHECK(v == 0 && p == 0xFFF8);
    HANDLE t[6]; for (int i = 0; i < 6; i++) t[i] = CreateThread(NULL, 0, many, (void *)(uintptr_t)i, 0, NULL);
    WaitForMultipleObjects(6, t, TRUE, INFINITE); CHECK(!wrong && clean());
    /* still a crash: code that is not the game's, no plugin running, an address that is not near 0 */
    CHECK(!faults(0x188));
    at_pc = not_guest; CHECK(faults(0x188)); at_pc = guest_at;
    plugins = 0; CHECK(faults(0x188)); plugins = 1;
    CHECK(faults(0x123456780000ull) && !faults(0));
    /* the forms refused */
    NullPageOp op;
    static const u8 call_[] = {0xFF, 0x50, 0x08}, jmp_[] = {0xFF, 0x20}, both[] = {0x48, 0x03, 0x00}, rip[] = {0x48, 0x8B, 0x05, 1, 0, 0, 0},
                    movs_[] = {0xF3, 0xA4}, gs_[] = {0x65, 0x48, 0x8B, 0x00}, twice[] = {0x48, 0x8B, 0x0C, 0x00}, stack_[] = {0x48, 0x8B, 0x04, 0x24},
                    mul_[] = {0x48, 0xF7, 0x20}, scaled[] = {0x48, 0x8B, 0x0C, 0xC5, 0, 0, 0, 0}, inc_[] = {0xFF, 0x03};
    CHECK(!null_page_decode(call_, &op) && !null_page_decode(jmp_, &op) && !null_page_decode(both, &op) && !null_page_decode(rip, &op));
    CHECK(!null_page_decode(movs_, &op) && !null_page_decode(gs_, &op) && !null_page_decode(twice, &op) && !null_page_decode(stack_, &op));
    CHECK(!null_page_decode(mul_, &op) && !null_page_decode(scaled, &op));
    CHECK(null_page_decode(inc_, &op) && op.reg == 3 && !op.loads_it);
    puts("ok");
    return 0;
}
'''


@unittest.skipUnless(HAVE, 'Windows and clang-cl')
class NullPage(unittest.TestCase):
    def test_runs(self):
        with tempfile.TemporaryDirectory() as tmp:
            tmp = Path(tmp)
            text = (ROOT / 'runtime' / 'hle_null_page.c').read_text(encoding='utf-8')
            self.assertIn('#include "host.h"\n', text)
            (tmp / 'hle_null_page_under_test.c').write_text(text.replace('#include "host.h"\n', ''), encoding='utf-8')
            src, exe = tmp / 'nullpage.c', tmp / 'nullpage.exe'
            src.write_text('#include <immintrin.h>\n' + SOURCE, encoding='utf-8')
            made = subprocess.run([cc.CLANG, *cc.CFLAGS, '/O2', '/I' + str(tmp), str(src), '/Fe' + str(exe), '/Fo' + str(tmp) + '\\',
                                   *cc.LINK_FLAGS], capture_output=True, text=True)
            self.assertEqual(made.returncode, 0, made.stdout + made.stderr)
            ran = subprocess.run([str(exe)], capture_output=True, text=True, timeout=60)
            self.assertEqual((ran.returncode, ran.stdout.strip()), (0, 'ok'), ran.stdout + ran.stderr[-2000:])

    def test_asked_first(self):
        host = (ROOT / 'runtime' / 'host.c').read_text(encoding='utf-8')
        body = host[host.index('static LONG WINAPI on_fault('):]
        self.assertLess(body.index('null_page_fault(e, guest_at_pc)'), body.index('InterlockedExchange(&faulting'))


if __name__ == '__main__':
    unittest.main()
