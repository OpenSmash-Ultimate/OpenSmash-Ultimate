/* occx86.py's program, built for x86-64 (Windows' side, run by Rosetta) and for arm64: each function on made-up registers, what it
 * leaves in them as a hash a run, or shown. occx86 <file> <states>; occx86 show <states> <function> <state> [<function> <state> ...] */
#include "recomp.h"
#include <setjmp.h>
#include <stdio.h>
#include <stdlib.h>
typedef struct { u32 w; GuestFn *g; } Row;
extern const Row rows[]; extern const u32 nrows;
static jmp_buf out;
void rt_trap(Cpu *c, u64 pc, const char *w) { (void)c; (void)pc; (void)w; longjmp(out, 1); }
static u64 mix(u64 x) { x += 0x9E3779B97F4A7C15; x = (x ^ x >> 30) * 0xBF58476D1CE4E5B9; x = (x ^ x >> 27) * 0x94D049BB133111EB; return x ^ x >> 31; }
static const u32 SS[] = {0, 0x80000000, 0x7F800000, 0xFF800000, 0x7FC00000, 0xFFC00000, 0x7FC12345, 0xFFC54321, 0x7F800001, 0xFF800001, 0x7FA00000, 0xFFBFFFFF,
    1, 0x80000001, 0x007FFFFF, 0x807FFFFF, 0x00800000, 0x80800000, 0x7F7FFFFF, 0xFF7FFFFF, 0x3F800000, 0xBF800000, 0x3F000000, 0xBF000000, 0x3EFFFFFF, 0x3FC00000, 0x40200000,
    0xC0200000, 0x4F000000, 0xCF000000, 0x4EFFFFFF, 0x4F800000, 0x5F000000, 0xDF000000, 0x5F800000, 0x5EFFFFFF, 0x47000000, 0x33800000, 0x34000000, 0x38000000, 0x477FF000, 0x42FE0000,
    0x3F7FFFFF, 0xCF000001, 0x4F7FFFFF, 0x477FEFFF, 0x387FC000, 0x33000000, 0x33000001, 0x00400000, 0x7E800000, 0x7F000000, 0x4B000001, 0xCB000001, 0x4B800000};
static const u64 DS[] = {0, 1ull << 63, 0x7FF0ull << 48, 0xFFF0ull << 48, 0x7FF8ull << 48, 0xFFF8ull << 48, 0x7FF8000012345678, 0xFFF8765400000001, 0x7FF0000000000001, 0xFFF0000000000001, 0x7FF4ull << 48,
    0xFFF7FFFFFFFFFFFF, 0x7FF0000020000000, 1, 0x8000000000000001, 0x000FFFFFFFFFFFFF, 0x0010ull << 48, 0x8010ull << 48, 0x7FEFFFFFFFFFFFFF, 0xFFEFFFFFFFFFFFFF, 0x3FF0ull << 48, 0xBFF0ull << 48,
    0x3FE0ull << 48, 0xBFE0ull << 48, 0x3FDFFFFFFFFFFFFF, 0x3FF8ull << 48, 0x4004ull << 48, 0xC004ull << 48, 0x41DFFFFFFFC00000, 0x41E0ull << 48, 0xC1E0ull << 48, 0xC1E0000000100000, 0xC1E0000000200000,
    0x41EFFFFFFFE00000, 0x41F0ull << 48, 0x43E0ull << 48, 0xC3E0ull << 48, 0x43DFFFFFFFFFFFFF, 0x43F0ull << 48, 0x43EFFFFFFFFFFFFF, 0x47EFFFFFE0000000, 0x47EFFFFFF0000000, 0x3810ull << 48, 0x3690ull << 48,
    0x36A0ull << 48, 0x380FFFFFE0000000, 0x3E70ull << 48, 0x40EFFC0000000000, 0x3F00ull << 48, 0x3CA0ull << 48, 0x3FF0000000000001, 0x3FEFFFFFFFFFFFFF, 0x4330000000000001, 0x0008ull << 48, 0x7FD0ull << 48};
static const u16 HS[] = {0, 0x8000, 0x7C00, 0xFC00, 0x7E00, 0xFE00, 0x7C01, 0xFC01, 0x7D55, 1, 0x8001, 0x3FF, 0x400, 0x7BFF, 0xFBFF, 0x3C00, 0xBC00, 0x3800, 0x7FFF, 0xFFFF, 0x0100, 0x00FF};
#define N(a) (sizeof(a) / sizeof *(a))
static u64 half(u64 r, int form) {                             /* 8 bytes of a vector (whole numbers only: alike on both processors) */
    u64 v = mix(r);
    switch (form) {
    case 0: return v;
    case 1: return SS[(v >> 8) % N(SS)] | (u64)SS[(v >> 24) % N(SS)] << 32;
    case 2: return DS[(v >> 8) % N(DS)];
    case 3: { u64 h = 0; for (int i = 0; i < 4; i++) h |= (u64)HS[(v >> (8 + 12 * i)) % N(HS)] << 16 * i; return h; }
    case 4: return (v & 0x800FFFFFFFFFFFFF) | (0x3FF + mix(v) % 40 - 8) << 52;                                    /* (doubles, and floats, near 1) */
    default: return (v & 0x807FFFFF807FFFFF) | (0x7F + mix(v) % 40 - 8) << 23 | (0x7F + mix(v + 1) % 40 - 8) << 55;
    }
}
static void begin(Cpu *c, u32 i, u32 s) {
    memset(c, 0, sizeof *c); u64 r = i * 100003ull + s * 1000003ull * 64;
    for (int k = 0; k < 31; k++) { u64 v = mix(r + k); c->x[k] = v & 1 ? mix(v) : v & 2 ? half(v, 1 + (v >> 2) % 4) : v & 4 ? (u64)-(i64)(v >> 40 & 3) : 1ull << (v >> 8 & 63); }
    int whole = s % 4 ? 1 + s / 4 % 5 : -1;                     /* (mostly all registers of one kind; the rest mixed) */
    for (int k = 0; k < 32; k++) { u64 v = mix(r + 100 + 4 * k); int form = whole < 0 ? (int)(v % 6) : whole;
        c->v[k].d[0] = half(r + 101 + 4 * k, form); c->v[k].d[1] = half(r + 102 + 4 * k, form); }
}
int main(int n, char **v) {
    static union { Cpu c; unsigned char b[sizeof(Cpu) + 64]; } room; Cpu *c = &room.c, was;
    if (!strcmp(v[1], "show")) {
        for (int a = 3; a + 1 < n; a += 2) {
            u32 i = (u32)atoi(v[a]), s = (u32)atoi(v[a + 1]); begin(c, i, s); was = *c; if (!setjmp(out)) rows[i].g(c); else printf("trap ");
            for (int k = 0; k < 32; k++) if (memcmp(&was.v[k], &c->v[k], 16)) printf("v%d %016llx:%016llx ", k, c->v[k].d[1], c->v[k].d[0]);
            for (int k = 0; k < 31; k++) if (was.x[k] != c->x[k]) printf("x%d %llx ", k, c->x[k]);
            printf("|"); u32 w = rows[i].w; int rs[] = {(int)(w >> 5 & 31), (int)(w >> 16 & 31), (int)(w >> 10 & 31), (int)(w & 31)};
            for (int k = 0; k < 4; k++) printf(" v%d %016llx:%016llx", rs[k], was.v[rs[k]].d[1], was.v[rs[k]].d[0]);
            printf(" x%d %llx\n", rs[0], was.x[rs[0] % 31]);
        }
        return 0;
    }
    FILE *f = fopen(v[1], "wb"); u32 states = (u32)atoi(v[2]); static u64 h[4096];
    for (u32 i = 0; i < nrows; i++) {
        for (volatile u32 s = 0; s < states; s++) { begin(c, i, s); volatile int bad = 0; if (!setjmp(out)) rows[i].g(c); else bad = 1;
            u64 d = bad ? 1 : 0, *q = (u64 *)c; for (u32 k = 0; k < sizeof *c / 8; k++) d = mix(d ^ q[k]); h[s] = d; }
        fwrite(h, 8, states, f);
    }
    return fclose(f);
}
