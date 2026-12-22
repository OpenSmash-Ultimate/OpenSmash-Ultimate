/* tools/occ_opt.c, counting the ways through itself (tools/dev/occcases.py). Compiled without optimization and with
 * -fsanitize-coverage=trace-pc-guard,pc-table, so that each branch of the compiler, each side of a ?: and of an && has a number.
 * What it goes through for one guest instruction (its decoding, its code, the way on from it, a jump's code out of line)
 * is a set of those numbers. Each number, and each different set (a case), is tested if somewhere a run that agreed with the
 * reference went over the code made that way. */
#ifdef ENDS   /* the ends of the numbers' and the addresses' sections (a sanitizer runtime's sanitizer_coverage_win_sections): a file of their own */
#pragma section(".SCOV$GA", read, write)
#pragma section(".SCOV$GZ", read, write)
#pragma section(".SCOVP$A", read)
#pragma section(".SCOVP$Z", read)
__declspec(allocate(".SCOV$GA")) unsigned long long __start___sancov_guards = 0;
__declspec(allocate(".SCOV$GZ")) unsigned long long __stop___sancov_guards = 0;
__declspec(allocate(".SCOVP$A")) const unsigned long long __start___sancov_pcs = 0;
__declspec(allocate(".SCOVP$Z")) const unsigned long long __stop___sancov_pcs = 0;
#else
static void now_for(void *j, int what, unsigned i);
#define FOR(j, what, i) now_for(j, what, i)
#include "../occ_opt.c"
#define QUIET __attribute__((no_sanitize("coverage")))

typedef struct { u64 key, pc; u32 used, tested; u32 kind, size; } Case;
static u32 nguard; static const u64 *table; static u32 *stamp, now_stamp, *list, nlist;
static u32 *e_used, *e_tested; static u64 *e_at;           /* by kind (FOR_NEXT + 2 of them), then by number */
static const u8 *got; static Case *cases; static u64 ncases, ccases;
static int kind_ = -1; static u32 at_; static u32 *from_; static u32 nfrom, cfrom, seen_stubs;
enum { RAN = 1, TOOK = 2, PASSED = 4, ODD = 8, KINDS = 6, FOR_NAN = 5 };

QUIET void __sanitizer_cov_trace_pc_guard_init(u32 *a, u32 *z) {
    if (a == z || *a) return;
    for (u32 *p = a; p < z; p++) *p = ++nguard;
    stamp = calloc(nguard + 1, 4); list = calloc(nguard + 1, 4); e_used = calloc((nguard + 1) * KINDS, 4); e_tested = calloc((nguard + 1) * KINDS, 4); e_at = calloc((nguard + 1) * KINDS, 8);
}
QUIET void __sanitizer_cov_pcs_init(const u64 *a, const u64 *z) { (void)z; table = a; }
QUIET void __sanitizer_cov_trace_pc_guard(u32 *g) { if (kind_ >= 0 && stamp[*g] != now_stamp) { stamp[*g] = now_stamp; list[nlist++] = *g; } }

QUIET static u64 stir(u64 x) { x ^= x >> 30; x *= 0xBF58476D1CE4E5B9ull; x ^= x >> 27; x *= 0x94D049BB133111EBull; return x ^ x >> 31; }
QUIET static Case *case_of(u64 key) {
    if (ncases * 2 >= ccases) {
        Case *o = cases; u64 n = ccases; ccases = n ? n * 4 : 1 << 16; cases = calloc(ccases, sizeof *cases);
        for (u64 k = 0; k < n; k++) if (o[k].key) { u64 h = o[k].key; while (cases[h & (ccases - 1)].key) h++; cases[h & (ccases - 1)] = o[k]; }
        free(o);
    }
    u64 h = key; while (cases[h & (ccases - 1)].key && cases[h & (ccases - 1)].key != key) h++;
    Case *c = &cases[h & (ccases - 1)]; if (!c->key) c->key = key, ncases++;
    return c;
}
QUIET static void finish(J *j) {                               /* what was gone through since the last FOR */
    if (kind_ < 0 || !nlist) return;
    const u8 *g = got + j->start / 4; int kind = kind_; u32 i = at_, ok; u8 m;
    const Ins *n = i < j->nins ? &j->ins[i] : 0;
#define WAYS(op) ((op) == I_BCOND || (op) == I_CBZ || (op) == I_TBZ)
    if (kind == FOR_FUNCTION) ok = g[0] & RAN;
    else {
        if (kind == FOR_STUB && i < j->nstub) { u32 t = j->stub[i].target; i = i < nfrom ? from_[i] : 0; n = &j->ins[i]; if (t == ~2u || t == ~0u) kind = FOR_NAN; else if (t < ~2u && n->op == I_BR && !(g[j->b[t].first] & RAN)) { ok = 0; goto told; } }
        m = g[i]; ok = m & RAN;
        if (ok && WAYS(n->op) && kind != FOR_DECODE) ok = kind == FOR_NEXT ? m & PASSED : m & TOOK;
        if (kind == FOR_NAN) ok = m & ODD;                      /* (an NaN result, a jump table missed) */
    }
told:;
    u64 h = 0;
    for (u32 k = 0; k < nlist; k++) {
        u32 e = list[k], x = (u32)kind * (nguard + 1) + e; h += stir(e * 0x9E3779B97F4A7C15ull + (u64)kind + 1);
        e_used[x]++; if (ok) e_tested[x]++;
        if (!e_at[x] || (ok && e_tested[x] == 1)) e_at[x] = j->in->base + j->start + 4 * i;
    }
    if (kind != FOR_FUNCTION) { Case *c = case_of(h | 1); c->used++; c->kind = (u32)kind; c->size = nlist; if (ok) c->tested++; if (!c->pc || (ok && c->tested == 1)) c->pc = j->in->base + j->start + 4 * i; }
}
QUIET static void now_for(void *p, int what, unsigned i) {
    J *j = p; int k = kind_; (void)k;
    kind_ = kind_ < 0 ? -1 : kind_;
    while (kind_ >= 0 && seen_stubs < j->nstub && kind_ != FOR_STUB) { if (seen_stubs >= cfrom) { cfrom = cfrom * 2 + 1024; from_ = realloc(from_, cfrom * 4); } from_[seen_stubs++] = at_; nfrom = seen_stubs; }
    finish(j);
    if (what == FOR_DECODE && !i) seen_stubs = nfrom = 0;
    kind_ = what; at_ = i; nlist = 0; now_stamp++;
}
/* Compile as occ_compile does, against the marks of a sweep (a byte for each word of the image). */
__declspec(dllexport) QUIET u64 occ_cases(In *in, const u8 *marks) { got = marks; kind_ = -1; u64 n = occ_compile(in); kind_ = -1; return n; }
__declspec(dllexport) QUIET u32 occ_numbers(const u32 **used, const u32 **tested, const u64 **at, const u64 **pcs) { *used = e_used; *tested = e_tested; *at = e_at; *pcs = table; return nguard; }
__declspec(dllexport) QUIET u64 occ_case_list(const Case **out) { *out = cases; return ccases; }
#endif
