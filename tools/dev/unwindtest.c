/* A plugin's script that is cut short, in Smashline's way: the library that runs plugins (jit/bin/ssbu_jit.dll) and
 * runtime/hle_unwind.c on made-up code (tests/test_live_unwind.py). The interpreter's shape: it keeps its stack pointer, runs the script,
 * and has a landing pad `bl <the kept one>; mov sp, x0`. libunwind gives that pad the stack pointer of any frame, here one below the script's.
 * unwindtest <library> <case>: loop    the script never returns, so its return address is saved nowhere
 *                              saves   as most scripts: it is saved
 *                              nested  the exception comes out of another plugin's code called back in between, whose stack has an old
 *                                      return address of the interpreter's left on it: not that one's to take */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "../../runtime/hle_unwind.c"
#include "../../runtime/ssbu_jit.h"

enum { RANGE = 0x1000, KEEP = 0x2000, GIVE = 0x2010, DROP = 0x2020, WAIT = 0x2030, OTHER = 0x2040 };   /* (natives: past the code) */
enum { INTERPRETER = 0, PAD = 0x40, SCRIPT = 0x80, LOOP = 0xC0, SAVES = 0x100, BACK = 0x140 };
static u8 *code;
static u64 base, kept, resumed;
static int drops;
static JitEnterFn *enter;

const char *rt_describe(u64 a, char *out, size_t n) { snprintf(out, n, "%#llx", (unsigned long long)a); return out; }
void rt_fatal(const char *f, ...) { printf("fatal: %s\n", f); fflush(stdout); ExitProcess(3); }

static void keep(void *p) { Cpu *c = p; if (c->x[0] != base + PAD - 4) printf("wrong pad\n"); kept = c->x[1]; c->x[0] = 0; }
static void give(void *p) { Cpu *c = p; c->x[0] = kept; for (int i = 1; i < 18; i++) c->x[i] = 0xBAD0 + i; }
static void drop(void *p) { Cpu *c = p; drops++; resumed = c->sp; }
static void cut_short(void *p) {   /* (the wait a script is in when its move ends: the unwinder has found the pad) */
    Cpu *c = p;
    u64 low = c->sp - 0x60, regs = c->sp - 0x800;   /* (low: a frame below the script's) */
    memset((void *)(uintptr_t)regs, 0, 0x210);
    for (int i = 0; i < 31; i++) st64(regs + 8ull * i, c->x[i]);
    st64(regs + 0xF8, low);
    st64(regs + 0x100, base + PAD);
    c->sp = regs - 0x100;
    c->x[0] = regs;
    rt_unwind_jumpto(c);
}
static void other(void *p) { enter((JitCpu *)p, base + BACK); }
static void (*lookup(uint64_t a))(void *) {
    switch (a - base) {
    case KEEP: return keep;
    case GIVE: return give;
    case DROP: return drop;
    case WAIT: return cut_short;
    case OTHER: return other;
    }
    printf("a call to %#llx\n", (unsigned long long)(a - base)); fflush(stdout); ExitProcess(4);
}
void rt_call(Cpu *c, u64 a) { c->x[30] = 0; lookup(a)(c); }
static void svc(void *c, uint32_t n) { (void)c; printf("svc %u\n", n); fflush(stdout); ExitProcess(5); }
static void trap(void *c, uint64_t pc, const char *why) { (void)c; printf("stopped at %#llx: %s\n", (unsigned long long)(pc - base), why); fflush(stdout); ExitProcess(6); }
static uint64_t ticks(void) { return 0; }
static int bad(uint64_t at, int w, uint64_t pc) { (void)at; (void)w; (void)pc; return 0; }
static int code_at(uint64_t pc, uint32_t *w) { (void)pc; (void)w; return 0; }
static void hook(void *c, uint64_t pc) { (void)c; (void)pc; }

static u32 at;
static void w(u32 word) { memcpy(code + at, &word, 4); at += 4; }
static void bl(u32 to) { w(0x94000000u | (((to - at) >> 2) & 0x3FFFFFF)); }
static void b(u32 to) { w(0x14000000u | (((to - at) >> 2) & 0x3FFFFFF)); }

static LONG WINAPI nobody(EXCEPTION_POINTERS *e) {
    printf("nobody took it: %#lx\n", e->ExceptionRecord->ExceptionCode); fflush(stdout);
    ExitProcess(2);
}

int main(int argc, char **argv) {
    if (argc < 3) return 1;
    SetUnhandledExceptionFilter(nobody);
    HMODULE lib = LoadLibraryA(argv[1]);
    JitOpenFn *open = lib ? (JitOpenFn *)(void *)GetProcAddress(lib, "JitOpen") : NULL;
    JitRangeFn *range = lib ? (JitRangeFn *)(void *)GetProcAddress(lib, "JitRange") : NULL;
    enter = lib ? (JitEnterFn *)(void *)GetProcAddress(lib, "JitEnter") : NULL;
    if (!open || !range || !enter) { printf("no library\n"); return 1; }
    code = VirtualAlloc(NULL, 0x10000, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    u8 *stack = VirtualAlloc(NULL, 0x10000, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    base = (u64)(uintptr_t)code;
    const int loops = !strcmp(argv[2], "loop"), nested = !strcmp(argv[2], "nested");

    at = INTERPRETER;
    w(0xA9BF7BFD);                                  /* stp x29, x30, [sp, #-0x10]! */
    w(0xA9BF53F3);                                  /* stp x19, x20, [sp, #-0x10]! */
    w(0x10000000 | ((PAD - 4 - at) >> 2) << 5);     /* adr x0, the pad's nop */
    w(0x910003E1);                                  /* mov x1, sp */
    bl(KEEP);
    bl(loops ? SCRIPT : SAVES);
    const u32 after = at;
    bl(DROP);
    w(0xA8C153F3);                                  /* ldp x19, x20, [sp], #0x10 */
    w(0xA8C17BFD);                                  /* ldp x29, x30, [sp], #0x10 */
    w(0xD65F03C0);                                  /* ret */
    at = PAD - 4;
    w(0xD503201F);                                  /* nop */
    bl(GIVE);
    w(0x9100001F);                                  /* mov sp, x0 */
    b(after);
    at = SCRIPT; bl(LOOP);                          /* (nothing after it, nothing saved) */
    at = LOOP; w(0xD10143FF); bl(WAIT); b(LOOP + 4);   /* sub sp, sp, #0x50 */
    at = SAVES; w(0xA9BB7BFD); bl(nested ? OTHER : WAIT); w(0xA8C57BFD); w(0xD65F03C0);   /* stp x29, x30, [sp, #-0x50]! ... */
    at = BACK; w(0xD10143FF); bl(WAIT); w(0x910143FF); w(0xD65F03C0);

    JitHost host = {SSBU_JIT_API, sizeof(JitHost), lookup, svc, trap, ticks, bad, code_at, hook, 0, 0, 0};
    if (!open(&host) || !range(base, RANGE)) { printf("the library did not open\n"); return 1; }
    static Cpu cpu;
    for (int turn = 0; turn < 3; turn++) {   /* (again and again: a run ends many times in a match) */
        const u64 top = (u64)(uintptr_t)stack + 0xF000;
        memset(stack, 0, 0x10000);
        cpu.sp = top; cpu.x[19] = 19; cpu.x[20] = 20; cpu.x[29] = 29; cpu.x[30] = base + 0x3000;
        if (nested) for (u64 a = top - 0xC0; a < top - 0x70; a += 8) st64(a, base + after);
        drops = 0; resumed = 0;
        enter((JitCpu *)&cpu, base + INTERPRETER);
        if (drops != 1 || resumed != top - 0x20 || cpu.sp != top || cpu.x[19] != 19 || cpu.x[20] != 20 || cpu.x[29] != 29 || cpu.x[30] != base + 0x3000) {
            printf("wrong: %d drops, resumed %lld below the top, sp %lld below it, x19 %llu x20 %llu x29 %llu\n", drops, (long long)(top - resumed),
                   (long long)(top - cpu.sp), (unsigned long long)cpu.x[19], (unsigned long long)cpu.x[20], (unsigned long long)cpu.x[29]);
            return 7;
        }
    }
    printf("ok\n");
    return 0;
}
