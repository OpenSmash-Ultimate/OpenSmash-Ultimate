/* Native side of tools/dev/occtest.py --mode calls: runs lifted functions (as the C path or occ compiled them) from
 * given states, with every function they reach replaced by a deterministic stub, and records the state at return.
 * Usage: occtest_calls <image> <image base, hex> <in.bin> <out.bin> [rounds]
 * With rounds, each run that returned is repeated that often from the same state (the memory it wrote put back, the
 * callees replaced by copies of what they returned the first time) and its fewest cycles go to `cycles`. In a program with
 * counters `cycles` is the run's guest instructions instead.
 *
 * Memory: a page touched for the first time (whatever the pointer, if user space can hold it) is mapped on the spot,
 * filled from its address alone - mostly pointers to more such pages, small numbers, floats - so a run goes on where it
 * would fault; the module's image is copy-on-write. After each run every slot that differs from what was there is
 * hashed (order does not matter) and put back. A run that loops for 0.3 s is stopped (the thread's context put back). */
#define _CRT_SECURE_NO_WARNINGS
#include <intrin.h>
#include <malloc.h>
#include <stdio.h>
#include <stdlib.h>
#include <windows.h>

#include "recomp.h"
#include "occspoil.h"

#ifndef HEAP
#define HEAP 0x7E00000000ull      /* where the pattern's pointers point: 4 MB */
#endif
#ifndef HEAP_MASK
#define HEAP_MASK 0x3FFFF0ull
#endif
#define EH_CODE 0xE0000003u
#define HANG 0xE0000005u

extern const struct RtFunc { u64 addr; GuestFn *fn; } rt_funcs[];
extern const u32 rt_func_count, occt_plugin;

struct In { u32 idx, throws; u64 x[31], sp, v[64]; };
struct Out { u64 x[31], sp, v[64], fault, calls, trace, writes, written, cycles; };

static u64 calls, trace, budget, base, image_size;
static u32 throws;
static int rich, all_pointers;   /* (occsweep.c: memory with little but pointers in it; with nothing else) */
static u8 *pristine_image;

static u64 mix(u64 h) { h ^= h >> 31; h *= 0x7FB5D329728EA185ull; h ^= h >> 27; h *= 0x81DADEF4BC2DD44Dull; return h ^ h >> 33; }
/* A NaN round (OCCSWEEP_NANS, occsweep.c): single and double, quiet and signalling, both signs. */
static int all_nans;
static u64 a_nan(u64 h) {
    static const u64 n[8] = {0x7FF8000000000123ull, 0xFFF8000000000124ull, 0x7FF4000000000125ull, 0xFFF4000000000126ull,
                             0x7FC000027FA00001ull, 0xFFA00003FFC00004ull, 0x7FA00005FFA00006ull, 0xFFC000077FC00008ull};
    return n[h & 7];
}
/* Numbers that round (OCCSWEEP_HARD): all bits of the fraction, exponents near each other, so sums and products are inexact;
 * some denormal or next to it, some with few bits, which give ties. The pattern's own are 16ths below 8: what is added and
 * multiplied of them is exact, and a rounding done in another way would not show. */
static int hard_floats;
static u64 a_hard(u64 h) {
    h = mix(h ^ 0x9E3779B97F4A7C15ull); u64 g = mix(h + 1), v = 0;
    if ((g & 3) == 0) {
        u64 e = (g >> 8 & 31) == 0 ? 0 : (g >> 8 & 31) == 1 ? 1 + (g >> 16 & 3) : 1019 + (g >> 16 & 7), m = h & 0xFFFFFFFFFFFFFull;
        if ((g >> 24 & 7) == 0) m &= 0xFFFFFFE000000ull;
        return (g >> 63) << 63 | e << 52 | m;
    }
    for (int i = 0; i < 2; i++, g = mix(g), h >>= 32) {
        u32 k = (u32)(g >> 8 & 31), e = k == 0 ? 0 : k == 1 ? 1 + (u32)(g >> 16 & 15) : k == 2 ? 40 + (u32)(g >> 16 & 31) : 123 + (u32)(g >> 16 & 7), m = (u32)h & 0x7FFFFF;
        if ((g >> 24 & 7) == 0) m &= 0x7FF800;
        v |= (u64)((u32)(g >> 63) << 31 | e << 23 | m) << (32 * i);
    }
    return v;
}
static u64 pattern(u64 a) {   /* the 8-byte slot at a, before anything wrote it */
    u64 h = mix(a);
    if (rich && (h & 31) < (all_pointers ? 32 : hard_floats ? 14 : 29)) return HEAP + (h >> 8 & HEAP_MASK);
    if (all_nans && (h & 15) >= 10 && (h & 15) <= 13) return a_nan(h >> 8);
    if (hard_floats && (h & 15) >= 10 && (h & 15) <= 14) return a_hard(h);
    switch (h & 15) {
    case 0: case 1: case 2: case 3: case 4: case 5: case 6: case 7: return HEAP + (h >> 8 & HEAP_MASK);
    case 8: case 9: return (h >> 8 & 15) | (h >> 16 & 15) << 32;
    case 10: case 11: { f32 f[2] = {(f32)(i32)(h >> 8 & 255) / 16 - 8, (f32)(i32)(h >> 16 & 255) / 16 - 8}; u64 v; memcpy(&v, f, 8); return v; }
    case 12: { f64 d = (f64)(i32)(h >> 8 & 1023) / 8 - 64; u64 v; memcpy(&v, &d, 8); return v; }
    case 13: return h >> 8 & 1 ? h : h >> 9 & 1 ? 0x7FF8000000000321ull ^ (h >> 10 & 1) << 63 : 0x7FC000057FA00006ull ^ (h >> 10 & 1) << 31;   /* (anything, a NaN) */
    default: return 0;
    }
}

#define BLOCK 0x10000ull
static u64 blocks[256]; static int nblocks;
static u64 pages[256]; static int npages;   /* (the image's, written) */
static LONG CALLBACK on_fault(EXCEPTION_POINTERS *e) {
    EXCEPTION_RECORD *r = e->ExceptionRecord;
    if (r->ExceptionCode != EXCEPTION_ACCESS_VIOLATION) return EXCEPTION_CONTINUE_SEARCH;
    u64 a = r->ExceptionInformation[1];
    if (r->ExceptionInformation[0] == 8 || a < BLOCK || a >= 0x7FFFFFFE0000ull) return EXCEPTION_CONTINUE_SEARCH;
    if (a >= base && a < base + image_size) {
        DWORD old;
        if (r->ExceptionInformation[0] != 1 || npages == 256) return EXCEPTION_CONTINUE_SEARCH;
        if (!VirtualProtect((void *)(a & ~0xFFFull), 4096, PAGE_WRITECOPY, &old)) return EXCEPTION_CONTINUE_SEARCH;
        pages[npages++] = a & ~0xFFFull;
        return EXCEPTION_CONTINUE_EXECUTION;
    }
    u64 b = a & ~(BLOCK - 1);
    if (nblocks == 256 || !VirtualAlloc((void *)b, BLOCK, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE)) return EXCEPTION_CONTINUE_SEARCH;
    for (u64 i = 0; i < BLOCK; i += 8) *(u64 *)(b + i) = pattern(b + i);
    blocks[nblocks++] = b;
    return EXCEPTION_CONTINUE_EXECUTION;
}

_Noreturn void rt_trap(Cpu *c, u64 pc, const char *why) {
    (void)c; if (getenv("OCCTEST_DUMP")) printf("trap at %llx: %s\n", pc, why);
    trace = mix(trace ^ pc);
    while (*why) trace = mix(trace ^ (u8)*why++);
    RaiseException(0xE0000001, 0, 0, NULL);
    abort();
}

/* Every callee: mixes the argument registers into x0-x17 and v0-v7 (x18 and up kept, as a callee keeps x19-x28), and
 * now and then throws the guest exception a landing site takes. */
struct Ret { u64 x[18], v[16], more[12]; };
/* A Skyline plugin's callee (LLVM's outlined helpers) finds every register in the context and may change any, and the
 * flags come and go in FPSR (tools/lift.py). */
static void plugin_change(Cpu *c, const u64 *m) { for (int i = 0; i < 10; i++) c->x[19 + i] = m[i]; c->fpsr = (u32)m[10]; }
#ifndef WHOLE
#define WHOLE(addr) occt_plugin                               /* whether that callee sees, and may change, the kept registers too */
#endif
static struct Ret rets[401];
static int replay, dump;
void occt_stub(Cpu *c, u64 addr) {
    if (replay) { if (calls > 400) RaiseException(0xE0000004, 0, 0, NULL); struct Ret *r = &rets[calls++ % 401]; memcpy(c->x, r->x, sizeof r->x); memcpy(c->v, r->v, sizeof r->v); if (occt_plugin) plugin_change(c, r->more); return; }
    if (dump) {   /* (OCCTEST_DUMP: what each callee sees) */
        printf("call %llu to %llx fpsr %08x sp %llx\n", calls, addr, c->fpsr, c->sp);
        for (int i = 0; i < 31; i++) printf(" x%d %llx", i, c->x[i]);
        for (int i = 0; i < 32; i++) printf(" v%d %llx:%llx", i, c->v[i].d[1], c->v[i].d[0]);
        printf("\n");
    }
    u64 h = mix(addr ^ calls << 48);
    for (int i = 0; i < 18; i++) h = mix(h ^ c->x[i]);
    for (int i = 0; i < 8; i++) h = mix(h ^ c->v[i].d[0] ^ c->v[i].d[1] * 3);
    h = mix(h ^ c->sp ^ c->x[29] * 5 ^ c->x[30] * 7);
    int whole_ = WHOLE(addr);
    if (whole_) {
        for (int i = 18; i < 29; i++) h = mix(h ^ c->x[i]);
        for (int i = 8; i < 32; i++) h = mix(h ^ c->v[i].d[0] ^ c->v[i].d[1] * 3);
        if (occt_plugin) h = mix(h ^ c->fpsr);
    }
    calls++;
    trace = mix(trace ^ h);
    if (calls > budget) RaiseException(0xE0000004, 0, 0, NULL);   /* (a loop that keeps calling: stopped) */
    if (throws && h % throws == 0) RaiseException(EH_CODE, 0, 0, NULL);
    for (int i = 0; i < 18; i++) c->x[i] = pattern(h + 8 * i);
    for (int i = 0; i < 8; i++) { c->v[i].d[0] = pattern(h + 800 + 8 * i); c->v[i].d[1] = pattern(h + 1600 + 8 * i); }
    if (whole_) {
        u64 *m = rets[calls - 1].more;
        for (int i = 0; i < 10; i++) m[i] = mix(h + i) & 3 ? c->x[19 + i] : pattern(h + 2400 + 8 * i);
        m[10] = occt_plugin ? (c->fpsr & 0x0FFFFFFF) | (u32)(h >> 7) << 28 : c->fpsr;
        plugin_change(c, m);
    }
    memcpy(rets[calls - 1].x, c->x, sizeof rets->x); memcpy(rets[calls - 1].v, c->v, sizeof rets->v);
}

static u64 looked;
static GuestFn lookup_stub;
static void lookup_stub(Cpu *c) { occt_stub(c, looked ^ 0x5555); OCC_SPOIL; }
GuestFn *rt_lookup(u64 addr) { looked = addr; trace = mix(trace ^ addr); OCC_SPOIL_KEEP; return lookup_stub; }
GuestFn *rt_lookup_cached(u64 addr, RtCache *cache) { (void)cache; return rt_lookup(addr); }
void rt_svc(Cpu *c, u32 n) { c->x[0] = c->x[0] * 7 + n; trace = mix(trace ^ n); OCC_SPOIL; }
u64 rt_ticks(void) { return 12345; }
int rt_eh_filter(struct _EXCEPTION_POINTERS *e, u64 sp, u64 lp) {
    if (e->ExceptionRecord->ExceptionCode != EH_CODE) return 0;
    trace = mix(trace ^ sp ^ lp * 3);
    return 1;
}
jmp_buf *rt_setjmp(Cpu *c) { (void)c; static jmp_buf b; return &b; }

/* the watchdog */
static CONTEXT home;
static volatile LONG64 started, serial;
static volatile int hung;
static HANDLE runner;
static ULONGLONG patience = 300;   /* (ms; OCCTEST_WAIT) */
static ULONGLONG spent(void) {   /* the runner's own CPU time in ms: on a busy PC a run may stand still for long */
    FILETIME a, b, k, u;
    GetThreadTimes(runner, &a, &b, &k, &u);
    return (((ULONGLONG)k.dwHighDateTime << 32 | k.dwLowDateTime) + ((ULONGLONG)u.dwHighDateTime << 32 | u.dwLowDateTime)) / 10000 + 1;
}
static DWORD WINAPI watch(void *arg) {
    (void)arg;
    for (;;) {
        Sleep(30);
        LONG64 s = serial, t = started;
        if (!t || spent() - t < patience) continue;
        SuspendThread(runner);
        CONTEXT now = {.ContextFlags = CONTEXT_CONTROL};
        GetThreadContext(runner, &now);
        if (serial == s && started == t) { hung = 1; started = 0; SetThreadContext(runner, &home); }
        ResumeThread(runner);
    }
}

static u32 flags_of(const struct In *in) { return occt_plugin ? (u32)mix(in->x[0] ^ in->x[7] ^ in->v[3]) & 0xF800009F : 0; }   /* a plugin's FPSR */
static u64 took;
static u64 call(GuestFn *fn, Cpu *cpu) {
    __try {
        unsigned aux; _mm_lfence(); u64 t0 = __rdtsc();
        fn(cpu);
        took = __rdtscp(&aux) - t0; _mm_lfence();
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        u64 code = GetExceptionCode();
        if (code == EXCEPTION_STACK_OVERFLOW) _resetstkoflw();
        return code;
    }
    return 0;
}
static __declspec(noinline) u64 run(GuestFn *fn, Cpu *cpu) {
    volatile u64 r = HANG;
    hung = 0;
    RtlCaptureContext(&home);
    if (!hung) {
        serial++; started = spent();
        r = call(fn, cpu);
        started = 0;
    }
    return hung ? HANG : r;
}

/* The memory a run wrote (addresses), to put it back before each repetition. */
static u64 *wrote[1 << 16]; static u64 was[1 << 16]; static int nwrote;
static void note(u64 a, u64 old) { if (nwrote < 1 << 16) { wrote[nwrote] = (u64 *)a; was[nwrote++] = old; } }
static u64 bench(GuestFn *fn, const struct In *in, int rounds) {
    static Cpu cpu;
    u64 best = ~0ull;
    if (nwrote == 1 << 16) return 0;
    replay = 1;
    for (int k = 0; k < rounds; k++) {
        for (int i = 0; i < nwrote; i++) *wrote[i] = was[i];
        memset(&cpu, 0, sizeof cpu);
        memcpy(cpu.x, in->x, sizeof cpu.x); cpu.sp = in->sp; memcpy(cpu.v, in->v, sizeof cpu.v); cpu.fpsr = flags_of(in);
        calls = 0;
        if (run(fn, &cpu)) { best = 0; break; }
        if (took < best) best = took;
    }
    replay = 0;
    return best;
}

/* A program with counters (SSBU_OCC_COUNT=1; tools/occ_opt.c, .occcnt: address, entries, instructions, 0): the instructions run so far. */
static u64 *counted; static size_t ncounted;
static void find_counters(void) {
    u8 *me = (u8 *)GetModuleHandleA(NULL);
    IMAGE_NT_HEADERS *nt = (IMAGE_NT_HEADERS *)(me + ((IMAGE_DOS_HEADER *)me)->e_lfanew);
    IMAGE_SECTION_HEADER *s = IMAGE_FIRST_SECTION(nt);
    for (int i = 0; i < nt->FileHeader.NumberOfSections; i++)
        if (!memcmp(s[i].Name, ".occcnt", 8)) { counted = (u64 *)(me + s[i].VirtualAddress); ncounted = s[i].Misc.VirtualSize / 32; }
}
static u64 instructions(void) { u64 n = 0; for (size_t i = 0; i < ncounted; i++) n += counted[4 * i + 2]; return n; }

int main(int argc, char **argv) {
    if (argc < 5) { fprintf(stderr, "usage: occtest_calls <image> <base> <in.bin> <out.bin>\n"); return 2; }
    dump = getenv("OCCTEST_DUMP") != NULL;
    if (getenv("OCCTEST_WAIT")) patience = (ULONGLONG)atoi(getenv("OCCTEST_WAIT"));
    base = _strtoui64(argv[2], NULL, 16);
    HANDLE file = CreateFileA(argv[1], GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL);
    LARGE_INTEGER size = {0};
    HANDLE map = file == INVALID_HANDLE_VALUE ? NULL : CreateFileMappingA(file, NULL, PAGE_WRITECOPY, 0, 0, NULL);
    if (!map || !GetFileSizeEx(file, &size) || MapViewOfFileEx(map, FILE_MAP_COPY, 0, 0, 0, (void *)base) != (void *)base) {
        fprintf(stderr, "cannot map %s at %#llx\n", argv[1], base);
        return 2;
    }
    image_size = size.QuadPart;
    pristine_image = MapViewOfFile(map, FILE_MAP_READ, 0, 0, 0);
    DWORD old;
    VirtualProtect((void *)base, image_size, PAGE_READONLY, &old);
    FILE *f = fopen(argv[3], "rb");
    if (!f) { perror(argv[3]); return 2; }
    _fseeki64(f, 0, SEEK_END);
    size_t count = (size_t)_ftelli64(f) / sizeof(struct In);
    _fseeki64(f, 0, SEEK_SET);
    struct In *in = malloc(count * sizeof *in);
    struct Out *out = calloc(count, sizeof *out);
    if (fread(in, sizeof *in, count, f) != count) return 2;
    fclose(f);
    find_counters();
    AddVectoredExceptionHandler(1, on_fault);
    DuplicateHandle(GetCurrentProcess(), GetCurrentThread(), GetCurrentProcess(), &runner, 0, FALSE, DUPLICATE_SAME_ACCESS);
    CloseHandle(CreateThread(NULL, 0, watch, NULL, 0, NULL));
    for (size_t t = 0; t < count; t++) {
        static Cpu cpu;
        memset(&cpu, 0, sizeof cpu);
        memcpy(cpu.x, in[t].x, sizeof cpu.x);
        cpu.sp = in[t].sp;
        memcpy(cpu.v, in[t].v, sizeof cpu.v);
        cpu.fpsr = flags_of(&in[t]);
        struct Out *o = &out[t];
        calls = trace = 0; budget = 400; throws = in[t].throws;
        u64 before = instructions();
        o->fault = run(rt_funcs[in[t].idx].fn, &cpu);
        u64 insns = instructions() - before;
        o->calls = calls; o->trace = occt_plugin ? mix(trace ^ cpu.fpsr) : trace;
        memcpy(o->x, cpu.x, sizeof cpu.x);
        o->sp = cpu.sp;
        memcpy(o->v, cpu.v, sizeof cpu.v);
        nwrote = 0;
        for (int i = 0; i < nblocks; i++) {
            for (u64 a = blocks[i]; a < blocks[i] + BLOCK; a += 8)
                if (*(u64 *)a != pattern(a)) { note(a, pattern(a)); o->written++; o->writes += mix(mix(a) ^ *(u64 *)a); }
        }
        for (int i = 0; i < npages; i++)
            for (u64 a = pages[i]; a < pages[i] + 4096 && a < base + image_size; a += 8)
                if (*(u64 *)a != *(u64 *)(pristine_image + (a - base))) note(a, *(u64 *)(pristine_image + (a - base)));
        if (counted) o->cycles = o->fault ? 0 : insns;   /* (not a time then) */
        else if (argc > 5 && !o->fault) o->cycles = bench(rt_funcs[in[t].idx].fn, &in[t], atoi(argv[5]));
        for (int i = 0; i < nblocks; i++) VirtualFree((void *)blocks[i], 0, MEM_RELEASE);
        for (int i = 0; i < npages; i++) {
            for (u64 a = pages[i]; a < pages[i] + 4096 && a < base + image_size; a += 8) {
                u64 was = *(u64 *)(pristine_image + (a - base));
                if (*(u64 *)a != was) { o->written++; o->writes += mix(mix(a) ^ *(u64 *)a); *(u64 *)a = was; }
            }
            VirtualProtect((void *)pages[i], 4096, PAGE_READONLY, &old);
        }
        nblocks = npages = 0;
    }
    f = fopen(argv[4], "wb");
    if (!f || fwrite(out, sizeof *out, count, f) != count) { perror(argv[4]); return 2; }
    fclose(f);
    return 0;
}
