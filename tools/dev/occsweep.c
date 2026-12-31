/* The native side of tools/dev/occsweep.py: every function occ compiled (g_<address>, tools/occ_opt.c), run beside an
 * interpreter of the same guest code from the same states, in one process. The interpreter runs an instruction at a
 * time: the lifter's own C statement for it (sweep_fn, compiled by clang), branches, calls and pc-relative words here.
 * What is not run is known: for each instruction, whether a run that agreed to its end executed it, and which ways its
 * branch went.
 * Usage: occsweep <image> <base, hex> <folder> <first> <last> <states> <seed> <code file> <plugin> <coverage out>
 * Memory and callees: occtest_calls.c's (a page appears where a pointer goes; a callee is a stub that mixes the
 * registers), with 512 KB of its pattern always there. */
#define HEAP_MASK 0x7FFF0ull
#define HEAP (0x7E00000000ull + ((u64)rich << 24))
#define main occtest_main
static int whole(unsigned long long addr);                     /* an exact callee (tools/hooks.txt): its hook reads all of its caller's registers */
#define WHOLE(addr) whole(addr)
#include "occtest_calls.c"
#undef main

typedef struct OccF { u32 nf, zf, cf, vf; u64 ex_a, ex_v, ex_w; } OccF;
typedef void Stmt(Cpu *c, OccF *f, const u64 *p);
extern Stmt *const sweep_fn[];
extern GuestFn *const sweep_code[];            /* occ's functions, in the order of fns.bin (0: left to clang) */
extern const u32 rt_func_count;

typedef struct { u32 start, size; } Fn;
typedef struct { u32 pc, lp, any, pad_; } Pad;
typedef struct { u32 pc, first, n, pad_; } Tab;
typedef struct { u32 stmt, args; } Word;
static const Fn *fns; static const Pad *pads; static const Tab *tabs; static const u32 *targets, *word_of, *code; static const Word *words;
static const u64 *args; static const u8 *entry, *todo; static const u32 *enter; static u64 npads, ntabs, nenter;
static int plugin;
static int whole(u64 a) { return plugin || (a >= base && a < base + image_size && entry[(a - base) >> 2] & 4); }
static const void *load(const char *dir, const char *name, u64 *bytes) {
    char p[600]; snprintf(p, sizeof p, dir ? "%s/%s" : "%s%s", dir ? dir : "", name);
    HANDLE f = CreateFileA(p, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL); LARGE_INTEGER z = {0};
    if (f == INVALID_HANDLE_VALUE || !GetFileSizeEx(f, &z)) { fprintf(stderr, "cannot read %s\n", p); exit(2); }
    if (bytes) *bytes = (u64)z.QuadPart;
    if (!z.QuadPart) return "";
    HANDLE m = CreateFileMappingA(f, NULL, PAGE_READONLY, 0, 0, NULL); const void *v = m ? MapViewOfFile(m, FILE_MAP_READ, 0, 0, 0) : NULL;
    if (!v) { fprintf(stderr, "cannot map %s\n", p); exit(2); }
    return v;
}

/* ------------------------------------------------------------------ the reference */
static u32 here;                                               /* the instruction the reference is at */
static u32 from; static int with_flags;                        /* where this run starts, and whether with flags */
enum { RAN = 1, TOOK = 2, PASSED = 4, ODD = 8 };              /* (ODD: a floating-point result with a NaN, a jump table missed) */
static int nan_in(const V128 *v, int wide) {
    for (int i = 0; i < (wide ? 2 : 4); i++) if (wide ? (v->d[i] & 0x7FFFFFFFFFFFFFFFull) > 0x7FF0000000000000ull : ((v->d[i / 2] >> (i % 2 * 32)) & 0x7FFFFFFF) > 0x7F800000) return 1;
    return 0;
}
#define TOO_LONG 0xE0000006u
static Fn cur; static u8 now[1 << 20]; static u64 steps;
static int guarded(Cpu *c, u64 to, int look, u64 sp, u64 lp) {
    __try { if (look) rt_lookup(to)(c); else occt_stub(c, to); }
    __except (rt_eh_filter(GetExceptionInformation(), sp, lp)) { return 1; }
    return 0;
}
static const Pad *pad_at(u32 pc) {
    u64 lo = 0, hi = npads;
    while (lo < hi) { u64 m = (lo + hi) / 2; if (pads[m].pc < pc) lo = m + 1; else hi = m; }
    return lo < npads && pads[lo].pc == pc ? &pads[lo] : 0;
}
static const Tab *tab_at(u32 pc) {
    u64 lo = 0, hi = ntabs;
    while (lo < hi) { u64 m = (lo + hi) / 2; if (tabs[m].pc < pc) lo = m + 1; else hi = m; }
    return lo < ntabs && tabs[lo].pc == pc ? &tabs[lo] : 0;
}
static i64 sxt(u64 v, int bits) { return (i64)(v << (64 - bits)) >> (64 - bits); }
static int holds(const OccF *f, int cond) {
    int r;
    switch (cond >> 1) {
    case 0: r = f->zf; break; case 1: r = f->cf; break; case 2: r = f->nf; break; case 3: r = f->vf; break;
    case 4: r = f->cf && !f->zf; break; case 5: r = f->nf == f->vf; break; case 6: r = !f->zf && f->nf == f->vf; break; default: return 1;
    }
    return r ^ (cond & 1);
}
static void out(Cpu *c, const OccF *f) { if (plugin) c->fpsr = (c->fpsr & 0x0FFFFFFFu) | f->nf << 31 | f->zf << 30 | f->cf << 29 | f->vf << 28; }
static void in(const Cpu *c, OccF *f) { if (plugin) { u32 v = c->fpsr; f->nf = v >> 31; f->zf = v >> 30 & 1; f->cf = v >> 29 & 1; f->vf = v >> 28 & 1; } }
#define R(n) ((n) == 31 ? 0 : c->x[n])
static GuestFn interpret;                                     /* (its convention is recomp.h's, which --sysv 1 changes) */
static void interpret(Cpu *c) {
    OccF f = {0}; u32 pc = from, end = cur.start + cur.size; steps = 0;
    if (with_flags) { u32 v = (u32)((u64)c->thread >> 32); f.nf = v >> 31; f.zf = v >> 30 & 1; f.cf = v >> 29 & 1; f.vf = v >> 28 & 1; } else in(c, &f);
    for (;;) {
        if (pc >= end) {
            if (end < image_size && entry[end >> 2] & 1) { out(c, &f); occt_stub(c, base + end); return; }
            rt_trap(c, base + end, "fell off the end of a function");
        }
        if (++steps > 60000) RaiseException(TOO_LONG, 0, 0, NULL);
        here = pc;
        u32 w = code[pc >> 2]; u8 *mark = &now[(pc - cur.start) >> 2]; *mark |= RAN;
        int rn = w >> 5 & 31, rt = w & 31, take = -1; i64 to = 0;
        if ((w >> 26 & 31) == 5) {
            to = (i64)pc + (sxt(w & 0x3FFFFFF, 26) << 2);
            if (w >> 31) {
                const Pad *p = pad_at(pc); u64 sp = p && p->any ? ~0ull : c->sp; int inside = to >= 0 && (u64)to < image_size;
                if (inside) out(c, &f);
                c->x[30] = base + pc + 4;
                if (p) { if (guarded(c, base + to, !inside, sp, base + p->lp)) { pc = p->lp; continue; } }
                else if (inside) occt_stub(c, base + to); else rt_lookup(base + to)(c);
                if (inside) in(c, &f);
                pc += 4; continue;
            }
            take = 2;
        } else if ((w >> 25 & 63) == 0x1A) { to = (i64)pc + (sxt(w >> 5 & 0x7FFFF, 19) << 2); take = ((w >> 31 ? R(rt) : (u32)R(rt)) == 0) ^ (w >> 24 & 1); }
        else if ((w >> 25 & 63) == 0x1B) { to = (i64)pc + (sxt(w >> 5 & 0x3FFF, 14) << 2); take = !(R(rt) >> (w >> 31 << 5 | (w >> 19 & 31)) & 1) ^ (w >> 24 & 1); }
        else if (w >> 24 == 0x54 && !(w >> 4 & 1)) { to = (i64)pc + (sxt(w >> 5 & 0x7FFFF, 19) << 2); take = (w & 15) >= 14 ? 2 : holds(&f, w & 15); }
        if (take >= 0) {
            int own = to >= cur.start && to < end, foreign = !own && to >= 0 && (u64)to < image_size && !(entry[to >> 2] & 1);
            if (foreign) rt_trap(c, base + pc, "unsupported");   /* (the lifter: whether it is taken or not) */
            *mark |= take ? TOOK : PASSED;
            if (!take) { pc += 4; continue; }
            if (own) { pc = (u32)to; continue; }
            if (to < 0 || (u64)to >= image_size) { rt_lookup(base + to)(c); return; }
            out(c, &f); occt_stub(c, base + to); return;
        }
        if ((w & 0xFFE0001F) == 0xD4000001) { rt_svc(c, w >> 5 & 0xFFFF); pc += 4; continue; }
        if ((w & 0xFFFFF01F) == 0xD503201F) { pc += 4; continue; }   /* nop and the other hints */
        if (w >> 24 == 0xD4) rt_trap(c, base + pc, "exception-generating instruction");
        if ((w & 0xFFFFFC1F) == 0xD63F0000) {
            const Pad *p = pad_at(pc); u64 t = R(rn), sp = p && p->any ? ~0ull : c->sp;
            out(c, &f); c->x[30] = base + pc + 4;
            if (p) { if (guarded(c, t, 1, sp, base + p->lp)) { pc = p->lp; continue; } } else rt_lookup(t)(c);
            in(c, &f); pc += 4; continue;
        }
        if ((w & 0xFFFFFC1F) == 0xD65F0000) { out(c, &f); return; }
        if ((w & 0xFFFFFC1F) == 0xD61F0000) {
            const Tab *t = tab_at(pc); u64 v = R(rn); u32 k = 0;
            if (t && !t->n) rt_trap(c, base + pc, "jump table could not be resolved statically");
            if (t) {
                while (k < t->n && base + targets[t->first + k] != v) k++;
                if (k == t->n) { *mark |= ODD; rt_trap(c, v, "jump table miss"); }
                pc = targets[t->first + k]; continue;
            }
            const u32 *a = &code[cur.start >> 2];
            if (!(rn == 17 && pc == cur.start + 12 && cur.size == 16 && (a[0] & 0x9F00001F) == 0x90000010 && (a[1] & 0xFFC003FF) == 0xF9400211)) out(c, &f);
            rt_lookup(v)(c); return;
        }
        if ((w & 0x1F000000) == 0x10000000) {                  /* adr, adrp */
            i64 imm = sxt((u64)(w >> 5 & 0x7FFFF) << 2 | (w >> 29 & 3), 21);
            if (rt != 31) c->x[rt] = base + (w >> 31 ? (u64)((i64)(pc & ~0xFFFu) + imm * 4096) : (u64)((i64)pc + imm));
            pc += 4; continue;
        }
        if ((w & 0x3B000000) == 0x18000000) {                  /* a literal */
            i64 a = (i64)pc + (sxt(w >> 5 & 0x7FFFF, 19) << 2); int size = w >> 30;
            if (w >> 26 & 1) {
                if (size > 2) rt_trap(c, base + pc, "unsupported");
                if (size == 0) ldv32(c, rt, base + a); else if (size == 1) ldv64(c, rt, base + a); else ldv128(c, rt, base + a);
            } else if (size != 3) {
                if (a < 0 || (u64)a > image_size - (size == 1 ? 8 : 4)) rt_trap(c, base + pc, "unsupported");
                u64 v = 0; memcpy(&v, pristine_image + a, size == 1 ? 8 : 4); if (size == 2) v = (u64)(i64)(i32)v;
                if (rt != 31) c->x[rt] = v;
            }
            pc += 4; continue;
        }
        const Word *q = &words[word_of[pc >> 2]];
        if (q->stmt == ~0u) rt_trap(c, base + pc, "unsupported");
        if (q->stmt == ~1u) rt_trap(c, base + pc, "udf");
        sweep_fn[q->stmt](c, &f, args + q->args);
        if (((w & 0x5F200000) == 0x1E200000 || (w & 0x9E000000) == 0x0E000000) && nan_in(&c->v[rt], w >> 22 & 1)) *mark |= ODD;
        pc += 4;
    }
}

/* ------------------------------------------------------------------ memory */
#define HEAP_SIZE (HEAP_MASK + 0x10)
#define PAGE 4096ull
static u8 *shadows[2]; static u64 fault_at;
#define shadow shadows[rich]
static u64 regions[512], extra[2048]; static int nregions, nextra;
/* An address that cannot be (bits 47-63 not all the same) is reported as ~0, but as 0 where rbp or rsp is the base (the
 * processor calls it a stack fault). So for a 0: the address the instruction really made, from its bytes and the registers. */
static u64 address_made(const CONTEXT *x) {
    const u8 *p = (const u8 *)x->Rip; const u64 *g = &x->Rax; int rex = 0;
    while (*p == 0x66 || *p == 0xF2 || *p == 0xF3 || *p == 0xF0) p++;
    if ((*p & 0xF0) == 0x40) rex = *p++;
    if (*p == 0x0F) { p++; if (*p == 0x38 || *p == 0x3A) p++; }
    p++;
    int mod = *p >> 6, rm = *p++ & 7; u64 a = 0; i32 d = 0;
    if (mod == 3 || (mod == 0 && rm == 5)) return 0;
    if (rm == 4) {
        int sib = *p++, i = (sib >> 3 & 7) | (rex & 2) << 2, b = (sib & 7) | (rex & 1) << 3;
        if (i != 4) a = g[i] << (sib >> 6);
        if (mod == 0 && (sib & 7) == 5) return 0;
        a += g[b];
    } else a = g[rm | (rex & 1) << 3];
    if (mod == 1) d = (i8)*p; else if (mod == 2) memcpy(&d, p, 4);
    return a + (u64)(i64)d;
}
#ifdef SSBU_STORE_MARKS
/* The write marks (recomp.h rt_mark), judged: every byte that a run of the code under test wrote must have its mark, but
 * those next to where the stack pointer started (the stack's pages are compared whole). The table's pages come on their
 * first touch. A mark of an address outside the guest's memory (a stray value) is passed over, like the runtime's. */
#define TABLE_LOW 0x10000000ull
#define TABLE_END 0x30000000ull
static u64 mark_pages[4096], unmarked; static int nmark_pages, judge;
static int mark_fault(EXCEPTION_POINTERS *e, u64 a) {
    CONTEXT *x = e->ContextRecord; const u8 *p = (const u8 *)x->Rip; i32 d;
    if (e->ExceptionRecord->ExceptionInformation[0] == 8) return 0;
    if (a >= TABLE_LOW && a < TABLE_END) {
        u64 q = a & ~(PAGE - 1);
        if (nmark_pages == 4096 || !VirtualAlloc((void *)q, PAGE, MEM_COMMIT, PAGE_READWRITE)) return 0;
        mark_pages[nmark_pages++] = q; return 1;
    }
    if ((*p & 0xF0) == 0x40) p++;
    if (*p++ != 0xC6 || (*p & 0xF8) != 0x80) return 0;
    p += (*p & 7) == 4 ? 2 : 1; memcpy(&d, p, 4);
    if (d != -0x50000000 || p[4] != 1) return 0;
    x->Rip = (u64)(p + 5); return 1;
}
static int is_marked(u64 q) { MEMORY_BASIC_INFORMATION m; for (int k = 0; k < nmark_pages; k++) if (mark_pages[k] == (q & ~(PAGE - 1))) return *(u8 *)q; (void)m; return 0; }
static u64 own_stack(void) {                                   /* how far from there the function's frame can reach, either way */
    u64 z = 0x200; int more = 0;
    for (u32 i = 0; i < cur.size / 4; i++) {
        u32 w = code[(cur.start >> 2) + i];
        if ((w & 0xFF8003FF) == 0xD10003FF) z += (u64)(w >> 10 & 0xFFF) << (w >> 22 & 1 ? 12 : 0);                    /* sub sp, sp, n */
        else if ((w & 0x3B8003E0) == 0x298003E0) z += 0x200;                                                          /* a pair, sp moved */
        else if (((w & 0xFFE0001F) == 0xCB20001F) || (w & 0xFF80001F) == 0x9200001F || (w & 0xFF80001F) == 0x9100001F) more = 1;   /* sub sp, x, x; and sp, x, n; add sp, x, n */
    }
    return more ? z + 0x4000 : z;
}
static u64 near_sp;
static void judged(u64 a, u64 now_, u64 was_) {                /* the 8 bytes at a */
    if (!judge || unmarked || a - (HEAP + HEAP_SIZE / 2 - near_sp) < 2 * near_sp || a < RT_MARK_LOW || a >= RT_MARK_LOW + RT_MARK_BYTES) return;
    for (u64 i = a; i < a + 8; i++, now_ >>= 8, was_ >>= 8) if ((now_ ^ was_) & 255) {
        u64 q = (u64)RT_MARK_OF(i);
        if (!is_marked(q) && !((i & 255) < RT_MARK_REACH && is_marked(q - 1))) { unmarked = i; return; }
    }
}
static void marks_away(void) {
    int keep = nmark_pages <= 32;
    for (int k = 0; k < nmark_pages; k++) if (keep) memset((void *)mark_pages[k], 0, PAGE); else VirtualFree((void *)mark_pages[k], PAGE, MEM_DECOMMIT);
    if (!keep) nmark_pages = 0;
}
#else
#define judged(a, now_, was_) ((void)0)
#define marks_away() ((void)0)
#endif
static LONG CALLBACK on_page(EXCEPTION_POINTERS *e) {
    EXCEPTION_RECORD *r = e->ExceptionRecord;
    if (r->ExceptionCode != EXCEPTION_ACCESS_VIOLATION) return EXCEPTION_CONTINUE_SEARCH;
    u64 a = r->ExceptionInformation[1], p = a & ~(PAGE - 1), g = a & ~0xFFFFull;
    if (!a && r->ExceptionInformation[0] != 8) { u64 m = address_made(e->ContextRecord); if ((u64)((i64)(m << 16) >> 16) != m) a = ~0ull; }
#ifdef SSBU_STORE_MARKS
    if (mark_fault(e, a)) return EXCEPTION_CONTINUE_EXECUTION;
#endif
    fault_at = a;
    if (r->ExceptionInformation[0] == 8 || a < 0x10000 || a >= 0x7FFFFFFE0000ull) return EXCEPTION_CONTINUE_SEARCH;
    if (a >= base && a < base + image_size) {
        DWORD old;
        if (r->ExceptionInformation[0] != 1 || npages == 256 || !VirtualProtect((void *)p, PAGE, PAGE_WRITECOPY, &old)) return EXCEPTION_CONTINUE_SEARCH;
        pages[npages++] = p; return EXCEPTION_CONTINUE_EXECUTION;
    }
    int k = 0; while (k < nregions && regions[k] != g) k++;
    if (k == nregions) {
        if (nregions == 512 || !VirtualAlloc((void *)g, 0x10000, MEM_RESERVE, PAGE_READWRITE)) return EXCEPTION_CONTINUE_SEARCH;
        regions[nregions++] = g;
    }
    if (nextra == 2048 || !VirtualAlloc((void *)p, PAGE, MEM_COMMIT, PAGE_READWRITE)) return EXCEPTION_CONTINUE_SEARCH;
    for (u64 i = 0; i < PAGE; i += 8) *(u64 *)(p + i) = pattern(p + i);
    extra[nextra++] = p;
    return EXCEPTION_CONTINUE_EXECUTION;
}
static void settle(u64 *written, u64 *writes) {                /* what the run wrote, and all put back */
    u64 n = 0, h = 0;
    for (u64 p = 0; p < HEAP_SIZE; p += PAGE) if (memcmp((void *)(HEAP + p), shadow + p, PAGE)) for (u64 i = p; i < p + PAGE; i += 8) {
        u64 *a = (u64 *)(HEAP + i), was_ = *(u64 *)(shadow + i);
        if (*a != was_) { n++; h += mix(mix(HEAP + i) ^ *a); judged(HEAP + i, *a, was_); *a = was_; }
    }
    for (int k = 0; k < nextra; k++) for (u64 a = extra[k]; a < extra[k] + PAGE; a += 8) { u64 v = *(u64 *)a; if (v != pattern(a)) { n++; h += mix(mix(a) ^ v); judged(a, v, pattern(a)); } }
    for (int k = 0; k < nregions; k++) VirtualFree((void *)regions[k], 0, MEM_RELEASE);
    for (int k = 0; k < npages; k++) {
        DWORD old; u64 stop = pages[k] + PAGE < base + image_size ? pages[k] + PAGE : base + image_size;
        for (u64 a = pages[k]; a + 8 <= stop; a += 8) { u64 was_ = *(u64 *)(pristine_image + (a - base)); if (*(u64 *)a != was_) { n++; h += mix(mix(a) ^ *(u64 *)a); judged(a, *(u64 *)a, was_); *(u64 *)a = was_; } }
        VirtualProtect((void *)pages[k], PAGE, PAGE_READONLY, &old);
    }
    marks_away();
    nregions = nextra = npages = 0; *written = n; *writes = h;
}

/* ------------------------------------------------------------------ runs */
struct End { Cpu c; u64 fault, at, calls, trace, written, writes; };
static int heaps;
static void start_state(Cpu *c, u64 seed) {
    memset(c, 0, sizeof *c);
    int few = (int)(mix(seed ^ 77) % 3); if (all_pointers && rich) few = -1;                      /* (a third of the states nearly all pointers, a third mostly small numbers) */
    for (int i = 0; i < 31; i++) {
        u64 h = mix(seed * 64 + (u64)i), k = h % 100, p = HEAP + (h >> 8 & HEAP_MASK);
        u64 odd[8] = {h, ~0ull, 0, 1ull << 31, 0xFFFFFFFFull, 1ull << 63, h >> 40, (u64)(i64)(i32)(h >> 9)};
        c->x[i] = k < (few < 0 ? 98 : few == 0 ? 90 : few == 1 ? 60 : 35) ? p : k < (few == 2 ? 85 : 95) ? h >> 20 & 15 : odd[h >> 30 & 7];
    }
    c->sp = HEAP + HEAP_SIZE / 2;
    int odd_ = mix(seed ^ 21) % 5 == 0;                        /* (a fifth of the states: NaNs, quiet and signalling, in half of the vector registers) */
    for (int i = 0; i < 64; i++) {
        u64 h = mix(seed * 64 + 0x5000 + (u64)i), v = pattern(h);
        if ((h >> 40 & 15) == 0) v = 0x7FC000007F800000ull; else if ((h >> 40 & 15) == 1) v = h;
        if (odd_ && h >> 50 & 1) v = h >> 52 & 1 ? 0x7FF8000000000123ull ^ (h >> 53 & 1) << 63 : 0x7FA000017FC00002ull ^ (h >> 53 & 1) << 31;
        if (all_nans && h >> 44 & 3) v = a_nan(h >> 54);          /* (three of four: often both operands) */
        if (hard_floats && !odd_ && h >> 47 & 7) v = a_hard(h);
        c->v[i / 2].d[i & 1] = v;
    }
    if (plugin) c->fpsr = (u32)mix(seed ^ 5) & 0xF800009F;
}
/* The rounding and flush state every run has (OCCSWEEP_CSR, hex; unset: what Windows gives a thread, which the game never
 * changes), and what the processor noted in the reference's runs (its flags: 1 invalid, 2 a denormal operand, 4 division by zero, 8 overflow, 10 underflow, 20 rounded). */
static u32 csr = 0x1F80, noted;
static void one(GuestFn *fn, u64 seed, u32 way, struct End *e) {   /* (way: 0 from the start, or from the way-th of the function's `enter`) */
    int r = (int)(mix(seed ^ 9) & 1);
    if (r != rich || !heaps) {                                 /* (only the run's own heap can be got at) */
        DWORD old; rich = !r; VirtualProtect((void *)HEAP, HEAP_SIZE, PAGE_NOACCESS, &old);
        rich = r; VirtualProtect((void *)HEAP, HEAP_SIZE, PAGE_READWRITE, &old); heaps = 1;
    }
    start_state(&e->c, seed);
    if (way) { u32 f = plugin ? e->c.fpsr : (u32)mix(seed ^ 11); e->c.thread = (void *)(((u64)(f & 0xF0000000u) << 32) | way); }
    calls = trace = 0; budget = 120; fault_at = 0;
    static const u32 th[4] = {0, 0, 7, 30}; throws = th[mix(seed ^ 3) & 3];
    _mm_setcsr(csr);
    e->fault = run(fn, &e->c);
    noted = _mm_getcsr(); _mm_setcsr(0x1F80);
    if ((noted & ~63u) != csr) { printf("the code changed MXCSR: %x\n", noted); fflush(stdout); exit(2); }
    e->at = e->fault == EXCEPTION_ACCESS_VIOLATION ? fault_at : 0;
    e->calls = calls; e->trace = trace;
#ifdef SSBU_STORE_MARKS
    judge = fn != interpret && (!e->fault || e->fault == EH_CODE); unmarked = 0; if (judge) near_sp = own_stack();
#endif
    settle(&e->written, &e->writes);
}
static int same_end(const struct End *a, const struct End *b) {
    return !memcmp(a->c.x, b->c.x, sizeof a->c.x) && a->c.sp == b->c.sp && !memcmp(a->c.v, b->c.v, sizeof a->c.v) && a->c.fpsr == b->c.fpsr;
}
static int same_way(const struct End *a, const struct End *b) { return a->calls == b->calls && a->trace == b->trace && a->written == b->written && a->writes == b->writes; }
/* A load into the zero register, which occ does not make (nor does clang): the one bad access of the reference that may be missing. */
static int no_load(u32 pc) {
    u32 w = code[pc >> 2]; int rt = (w & 31) == 31, rt2 = (w >> 10 & 31) == 31;
    if ((w & 0x3A000000) == 0x28000000 && !(w >> 26 & 1)) return w >> 22 & 1 && (rt || rt2);   /* ldp */
    if ((w & 0x3A000000) == 0x38000000 && !(w >> 26 & 1)) return w >> 22 & 3 && rt;            /* ldr */
    if ((w & 0x3F000000) == 0x08000000) return w >> 22 & 1 && rt;                                /* ldar, ldxr */
    return 0;
}
/* 0 agrees to the end, 1 agrees to a bad access both make, 2 no verdict, 3 differs */
static int by_clang;                                           /* (OCCSWEEP_CLANG: a bad access of the reference is no verdict unless all agrees there) */
static int verdict(const struct End *r, const struct End *o, u32 pc) {
    if (by_clang && r->fault == EXCEPTION_ACCESS_VIOLATION)
        return o->fault == r->fault && o->at == r->at && o->calls == r->calls && same_way(r, o) ? 1 : 2;
    if (r->fault == TOO_LONG || r->fault == HANG || r->fault == EXCEPTION_STACK_OVERFLOW) return 2;
    if (r->fault == EXCEPTION_ACCESS_VIOLATION) {
        if (o->fault == EXCEPTION_ACCESS_VIOLATION && o->at == r->at && o->calls == r->calls) return same_way(r, o) ? 1 : 3;
        return no_load(pc) ? 2 : 3;
    }
    if (r->fault != o->fault || !same_way(r, o)) return 3;
    return r->fault || same_end(r, o) ? 0 : 3;
}
int main(int argc, char **argv) {
    if (argc < 11) return 2;
    by_clang = getenv("OCCSWEEP_CLANG") != NULL;
    dump = getenv("OCCTEST_DUMP") != NULL; all_pointers = getenv("OCCSWEEP_POINTERS") != NULL; all_nans = getenv("OCCSWEEP_NANS") != NULL; hard_floats = getenv("OCCSWEEP_HARD") != NULL; if (getenv("OCCSWEEP_CSR")) csr = (u32)strtoul(getenv("OCCSWEEP_CSR"), NULL, 16);   /* (set: half of the runs have pointers only) */
    base = _strtoui64(argv[2], NULL, 16); plugin = atoi(argv[9]); const char *dir = argv[3];
    u32 first = (u32)atoi(argv[4]), last = (u32)atoi(argv[5]), states = (u32)atoi(argv[6]); u64 seed0 = _strtoui64(argv[7], NULL, 10);
    HANDLE file = CreateFileA(argv[1], GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL); LARGE_INTEGER size = {0};
    HANDLE map = file == INVALID_HANDLE_VALUE ? NULL : CreateFileMappingA(file, NULL, PAGE_WRITECOPY, 0, 0, NULL);
    if (!map || !GetFileSizeEx(file, &size) || MapViewOfFileEx(map, FILE_MAP_COPY, 0, 0, 0, (void *)base) != (void *)base) { fprintf(stderr, "cannot map the image\n"); return 2; }
    image_size = (u64)size.QuadPart; pristine_image = MapViewOfFile(map, FILE_MAP_READ, 0, 0, 0);
    DWORD old; VirtualProtect((void *)base, image_size, PAGE_READONLY, &old);
    fns = load(dir, "fns.bin", NULL); pads = load(dir, "pads.bin", &npads); npads /= sizeof(Pad); tabs = load(dir, "tabs.bin", &ntabs); ntabs /= sizeof(Tab);
    targets = load(dir, "targets.bin", NULL); word_of = load(dir, "word_of.bin", NULL); words = load(dir, "words.bin", NULL); args = load(dir, "args.bin", NULL);
    entry = load(dir, "entry.bin", NULL); code = load(NULL, argv[8], NULL);
    { static char t[600]; snprintf(t, sizeof t, "%s.todo", argv[8]); todo = load(NULL, t, NULL); }
    { static char t[600]; snprintf(t, sizeof t, "%s.enter", argv[8]); enter = load(NULL, t, &nenter); nenter /= 4; }
    for (rich = 0; rich < 2; rich++) {
        if (VirtualAlloc((void *)HEAP, HEAP_SIZE, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE) != (void *)HEAP) {
            u32 why = GetLastError(); MEMORY_BASIC_INFORMATION m = {0}; VirtualQuery((void *)HEAP, &m, sizeof m);
            fprintf(stderr, "no heap at %llx: error %u, there: %p, %llu bytes, state %x type %x\n", HEAP, why, m.AllocationBase, (u64)m.RegionSize, (u32)m.State, (u32)m.Type); return 2;
        }
        shadow = malloc(HEAP_SIZE);
        for (u64 i = 0; i < HEAP_SIZE; i += 8) *(u64 *)(HEAP + i) = *(u64 *)(shadow + i) = pattern(HEAP + i);
    }
#ifdef SSBU_STORE_MARKS
    if (VirtualAlloc((void *)TABLE_LOW, TABLE_END - TABLE_LOW, MEM_RESERVE, PAGE_READWRITE) != (void *)TABLE_LOW) { fprintf(stderr, "no room for the marks\n"); return 2; }
#endif
    AddVectoredExceptionHandler(1, on_page);
    patience = getenv("OCCSWEEP_FIRST") ? 300 : 2000;         /* (set: for code known to be wrong; one difference a function is enough) */
    DuplicateHandle(GetCurrentProcess(), GetCurrentThread(), GetCurrentProcess(), &runner, 0, FALSE, DUPLICATE_SAME_ACCESS);
    CloseHandle(CreateThread(NULL, 0, watch, NULL, 0, NULL));
    FILE *cov = fopen(argv[10], "wb"); if (!cov) return 2;
    static u8 got[1 << 20]; u64 kinds[4] = {0}, runs = 0, own = 0, flagged[7] = {0};
    for (u32 k = first; k < last; k++) {
        cur = fns[k]; u32 n = cur.size / 4; memset(got, 0, n);
        if (!todo[k] || !sweep_code[k] || n > sizeof got) { fwrite(got, 1, n, cov); continue; }
        fprintf(stderr, "%u\n", k);                            /* (where it was, if the process ends here) */
        u64 e0 = 0, e1 = nenter;
        while (e0 < e1) { u64 m = (e0 + e1) / 2; if (enter[m] < cur.start) e0 = m + 1; else e1 = m; }
        while (e1 < nenter && enter[e1] < cur.start + cur.size) e1++;
        u32 ways = (u32)(e1 - e0), all = ways ? 2 + (states <= 16 ? 3 : states / 5) * ways : states;
        if (all < states) all = states;                        /* (one state again, by its number) */
        for (u32 s = 0; s < all; s++) {
            u32 way = ways && s > 1 ? (s - 2) % ways + 1 : 0; from = way ? enter[e0 + way - 1] : cur.start; with_flags = way != 0;
            static struct End r, o, x; u64 seed = mix(seed0 * 1000003 + ((u64)cur.start << 20) + s);
            memset(now, 0, n);
            one(interpret, seed, way, &r); runs++; u32 did = noted;
            if (r.fault == TOO_LONG) { kinds[2]++; goto next; }
            u32 pc = here;
            one(sweep_code[k], seed, way, &o);
            int v = verdict(&r, &o, pc);
#ifdef SSBU_STORE_MARKS
            if (v < 2 && unmarked) {
                printf("DIFF %u %u %llx from %llx at 0 no mark for the write at %llx (from the stack pointer %llx) |\n", k, s, base + cur.start, base + from, unmarked, unmarked - (HEAP + HEAP_SIZE / 2)); fflush(stdout);
                v = 3; if (getenv("OCCSWEEP_FIRST")) { kinds[3]++; break; }
                kinds[3]++; goto next;
            }
#endif
            if (v == 3) {                                      /* (a stray pointer into this process: only what differs again counts) */
                one(interpret, seed, way, &x); int again = same_way(&r, &x) && r.fault == x.fault && same_end(&r, &x);
                one(sweep_code[k], seed, way, &x);
                if (!again) { own++; printf("SELF %u %u %llx from %llx | %llx/%llx at %llx/%llx calls %llu/%llu trace %llx/%llx written %llu/%llu %llx/%llx\n", k, s, base + cur.start, base + from, r.fault, x.fault, r.at, x.at, r.calls, x.calls, r.trace, x.trace, r.written, x.written, r.writes, x.writes); goto next; }
                printf("%s %u %u %llx from %llx at %llx ref fault %llx@%llx calls %llu trace %llx written %llu/%llx | occ fault %llx@%llx calls %llu trace %llx written %llu/%llx |", verdict(&r, &x, pc) == 3 ? "DIFF" : "ONCE", k, s, base + cur.start, base + from, base + pc,
                       r.fault, r.at, r.calls, r.trace, r.written, r.writes, o.fault, o.at, o.calls, o.trace, o.written, o.writes);
                if (!r.fault && !o.fault) {
                    int m = 0;
                    for (int i = 0; i < 31 && m < 4; i++) if (r.c.x[i] != o.c.x[i]) printf(" x%d %llx/%llx", i, r.c.x[i], o.c.x[i]), m++;
                    for (int i = 0; i < 64 && m < 4; i++) if (r.c.v[i / 2].d[i & 1] != o.c.v[i / 2].d[i & 1]) printf(" v%d.%d %llx/%llx", i / 2, i & 1, r.c.v[i / 2].d[i & 1], o.c.v[i / 2].d[i & 1]), m++;
                }
                printf("\n"); fflush(stdout);
                if (getenv("OCCSWEEP_FIRST")) { kinds[3]++; break; }
            }
            kinds[v]++;
            if (v < 2) { flagged[0]++; for (int b = 0; b < 6; b++) flagged[1 + b] += did >> b & 1; }
            if (v < 2) for (u32 i = 0; i < n; i++) got[i] |= v ? now[i] << 4 : now[i];
        next:
            if (s >= 3 && s % 4 == 3 && states <= 16) {                        /* (every instruction, both ways: no more to see here) */
                u32 i = 0;
                for (; i < n; i++) { u32 w = code[(cur.start >> 2) + i]; int two = (w >> 25 & 63) == 0x1A || (w >> 25 & 63) == 0x1B || (w >> 24 == 0x54 && (w & 15) < 14); if (!(got[i] & RAN) || (two && (got[i] & 6) != 6)) break; }
                if (i == n) break;
            }
        }
        fwrite(got, 1, n, cov);
    }
    fclose(cov);
    if (getenv("OCCSWEEP_NOTED")) { FILE *n = fopen(getenv("OCCSWEEP_NOTED"), "a"); if (n) { for (int b = 0; b < 7; b++) fprintf(n, "%llu ", flagged[b]); fprintf(n, "\n"); fclose(n); } }
    printf("RUNS %llu end %llu access %llu none %llu differ %llu own %llu\n", runs, kinds[0], kinds[1], kinds[2], kinds[3], own);
    return 0;
}
