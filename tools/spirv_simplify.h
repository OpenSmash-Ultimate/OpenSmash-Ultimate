/* A small optimizer for the SPIR-V that glslang makes of gpu_shader.c's HLSL (its SHADER_HLSL_GLSLANG dialect).
 *
 * glslang runs SPIRV-Tools' ~33 HLSL "legalization" passes on it, which is six sevenths of the time a shader takes to
 * translate. The Vulkan driver doesn't need them for these programs (no opaque arguments, no copies of resources), but
 * it compiles the raw SPIR-V slower: a call of a one-line function for every asuint(), three variables a call, every
 * register of the program in memory. This does the part that matters to it, in time linear in the program's size:
 *   1. the functions of one block, and main's body, put where they are called;
 *   2. the local variables that are only read and written whole made values (SSA; Braun et al. 2013, "Simple and
 *      Efficient Construction of Static Single Assignment Form"); struct and array ones split into their members first;
 *   3. bitcasts of bitcasts and the same calculation twice in a block folded; the same constant or attribute word read
 *      again below a block that read it (every pc of a dispatch loop has the blocks above it); what nothing uses left out.
 * The helpers with branches (decode_attr, fetch#, comp_) stay functions: the driver puts them in line itself, and the
 * files are smaller than the legalized ones.
 *
 * It knows the instructions glslang makes of this HLSL and no others: with anything else in the program it says 0, and
 * the caller keeps the SPIR-V as it was (valid, only slower to compile). C, no dependencies, no global state. */
#ifndef SPIRV_SIMPLIFY_H
#define SPIRV_SIMPLIFY_H
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

typedef struct SvBuf { uint32_t *w; size_t n, cap; } SvBuf;
typedef struct SvFunc { uint32_t id, start, end, label, body, nblocks, nreturns, last_return, ncalls, caller, nparams, inlined, wanted; } SvFunc;   /* where it is in the module; body: after its first label */
typedef struct SvPhi { uint32_t id, var, block, ops; } SvPhi;   /* ops: into Sv.pool, one for each of its block's predecessors */
typedef struct SvBlock { uint32_t label, first, end, preds, npreds, filled, above; } SvBlock;   /* first, end: instructions; preds: into Sv.predpool; above: its immediate dominator */
typedef struct Sv {
    const uint32_t *a;      /* the module */
    size_t n;
    uint32_t bound, idcap;
    /* for each id */
    uint32_t *type;         /* its type */
    uint32_t *map;          /* the id it has in the function being written (1.); then what stands for it (2.), 0: itself */
    uint32_t *def;          /* its instruction in the function being simplified, + 1; or SV_PHI | its phi */
    uint32_t *func;         /* a function: its number + 1 */
    uint32_t *glob;         /* where in the module its type, constant or global variable is */
    uint32_t *var;          /* a local variable that is made values: its number + 1 */
    uint8_t *live, written;  /* written: the program has something it may write to: a storage buffer or image */
    SvFunc *f; uint32_t nf, fcap;
    SvBuf out, vars, body, split;  /* the new module; the function's variables; its instructions; those rewritten by sv_split */
    SvBuf globals;          /* pointer types and undefined values this adds */
    uint32_t *ins; uint32_t nins, inscap;     /* where each instruction is in body */
    uint8_t *drop; uint32_t dropcap;
    SvBlock *b; uint32_t nb, bcap;
    uint32_t *place;        /* a label: its block + 1; in sv_split, a chain: where it is in body */
    SvPhi *phi; uint32_t nphi, phicap;
    uint32_t *pool; uint32_t npool, poolcap;
    uint32_t *predpool; uint32_t npredpool, predcap;
    uint32_t *cur; size_t curcap; uint32_t nv;   /* [block][variable]: its value at the block's end so far */
    uint32_t *vtype; uint32_t vcap;           /* a made-values variable: its value's type */
    uint32_t *work; uint32_t nwork, workcap;
    uint32_t *undef;        /* a type: its OpUndef */
    uint32_t *seen; uint32_t seencap;         /* the calculations of a block: a hash table of instructions + 1 */
    uint32_t globals_end;
    int bad;
} Sv;
#define SV_PHI 0x80000000u
#define SV_GROW(p, need, cap) sv_grow((void **)&(p), sizeof *(p), (need), &(cap))

static int sv_grow(void **p, size_t size, size_t need, uint32_t *cap) {   /* (the new part zero) */
    if (need <= *cap) return 1;
    size_t to = *cap ? *cap : 64;
    while (to < need) to *= 2;
    void *q = realloc(*p, to * size);
    if (!q) return 0;
    memset((char *)q + *cap * size, 0, (to - *cap) * size);
    *p = q;
    *cap = (uint32_t)to;
    return 1;
}
static uint32_t *sv_put(Sv *s, SvBuf *b, uint32_t words) {
    if (b->n + words > b->cap) {
        size_t to = b->cap ? b->cap * 2 : 4096;
        while (to < b->n + words) to *= 2;
        uint32_t *q = (uint32_t *)realloc(b->w, to * 4);
        if (!q) { s->bad = 1; return NULL; }
        b->w = q;
        b->cap = to;
    }
    b->n += words;
    return b->w + b->n - words;
}
static void sv_copy(Sv *s, SvBuf *b, const uint32_t *w, uint32_t words) {
    uint32_t *to = sv_put(s, b, words);
    if (to) memcpy(to, w, (size_t)words * 4);
}
static int sv_ids(Sv *s, uint32_t need) {
    if (need <= s->idcap) return 1;
    uint32_t to = s->idcap ? s->idcap : 1024;
    while (to < need) to *= 2;
    uint32_t **p[] = {&s->type, &s->map, &s->def, &s->func, &s->glob, &s->var, &s->place, &s->undef};
    for (unsigned i = 0; i < sizeof p / sizeof *p; i++) {
        uint32_t *q = (uint32_t *)realloc(*p[i], (size_t)to * 4);
        if (!q) { s->bad = 1; return 0; }
        memset(q + s->idcap, 0, (size_t)(to - s->idcap) * 4);
        *p[i] = q;
    }
    uint8_t *q = (uint8_t *)realloc(s->live, to);
    if (!q) { s->bad = 1; return 0; }
    memset(q + s->idcap, 0, to - s->idcap);
    s->live = q;
    s->idcap = to;
    return 1;
}
static uint32_t sv_id(Sv *s) { return sv_ids(s, s->bound + 1) ? s->bound++ : 0; }

enum { SV_LOAD = 61, SV_STORE = 62, SV_CHAIN = 65, SV_VARIABLE = 59, SV_CALL = 57, SV_LABEL = 248, SV_BITCAST = 124, SV_CONSTRUCT = 80,
       SV_EXTRACT = 81, SV_INSERT = 82, SV_FUNCTION = 54, SV_PARAMETER = 55, SV_FUNCTION_END = 56, SV_SEL_MERGE = 247, SV_LOOP_MERGE = 246,
       SV_BRANCH = 249, SV_BRANCH_IF = 250, SV_SWITCH = 251, SV_KILL = 252, SV_RETURN = 253, SV_RETURN_VALUE = 254, SV_UNREACHABLE = 255,
       SV_FUNCTION_STORAGE = 7 };

/* What an instruction is: bits below. 0: one this doesn't know. */
#define SV_RESULT 1    /* word 1 its type, word 2 its id */
#define SV_PURE 2      /* left out when nothing uses it */
#define SV_SAME 4      /* the same operands, the same value: calculated once in a block */
static uint32_t sv_kind(uint32_t op) {
    if ((op >= 109 && op <= 124) || (op >= 126 && op <= 200)) return SV_RESULT | SV_PURE | SV_SAME;   /* conversions, arithmetic, logic, comparisons, bits */
    if (op >= 207 && op <= 215) return SV_RESULT | SV_PURE | SV_SAME;                                 /* derivatives */
    if (op >= 227 && op <= 242 && op != 228) return SV_RESULT;                                        /* atomics */
    switch (op) {
    case 12: case SV_CHAIN: case 77: case 79: case SV_CONSTRUCT: case SV_EXTRACT: case SV_INSERT: return SV_RESULT | SV_PURE | SV_SAME;   /* 12: extended (GLSL.std.450) */
    case 86: case 87: case 88: case 89: case 90: case 95: case 96: case 97: case 98: case 100: case 103: case 104: case 105: case 106: case 107:
    case SV_LOAD: return SV_RESULT | SV_PURE;
    case SV_CALL: case SV_VARIABLE: case 60: return SV_RESULT;
    case SV_STORE: case 99: case 224: case 225: case 228: case SV_LABEL: case SV_SEL_MERGE: case SV_LOOP_MERGE: case SV_BRANCH: case SV_BRANCH_IF:
    case SV_SWITCH: case SV_KILL: case SV_RETURN: case SV_RETURN_VALUE: case SV_UNREACHABLE: return 8;
    }
    return 0;
}
/* The words of an instruction that are operands' ids: from *at (after the result) to *to, but word *skip (and for a
 * switch every other word from 3). Labels are not among them. */
static void sv_operands(const uint32_t *w, uint32_t *at, uint32_t *to, uint32_t *skip) {
    uint32_t op = w[0] & 0xFFFF, len = w[0] >> 16;
    *at = sv_kind(op) & SV_RESULT ? 3 : 1;
    *to = len;
    *skip = 0;
    switch (op) {
    case 12: *skip = 4; break;                                          /* the instruction's number */
    case SV_LOAD: *to = 4; break;                                       /* (memory operands: sv_known refuses them) */
    case SV_CALL: *at = 4; break;
    case SV_VARIABLE: *to = 3; break;
    case 79: *to = 5; break;                                            /* OpVectorShuffle's components */
    case SV_EXTRACT: *to = 4; break;
    case SV_INSERT: *to = 5; break;
    case 87: case 88: case 95: case 98: *skip = 5; break;               /* the image operands' mask */
    case 89: case 90: case 96: case 97: *skip = 6; break;
    case 99: *skip = 4; break;
    case SV_BRANCH_IF: case SV_SWITCH: *to = 2; break;
    case SV_LABEL: case SV_SEL_MERGE: case SV_LOOP_MERGE: case SV_BRANCH: *to = 1; break;
    }
    if (*to > len) *to = len;
}
/* One this can move about: its opcode known, without memory operands or an initializer. */
static int sv_known(const uint32_t *w) {
    uint32_t op = w[0] & 0xFFFF, len = w[0] >> 16;
    if (!sv_kind(op)) return 0;
    if (op == SV_LOAD) return len == 4;
    if (op == SV_STORE) return len == 3;
    if (op == SV_VARIABLE) return len == 4 && w[3] == SV_FUNCTION_STORAGE;
    if (op == 12) return len >= 5 && w[4] != 35 && w[4] != 51 && w[4] < 76;   /* Modf, Frexp write through a pointer; 76-78 take one */
    if (op == SV_BRANCH_IF) return len == 4 || len == 6;
    return 1;
}
static uint32_t sv_as(const Sv *s, uint32_t id) {
    while (s->map[id] && s->map[id] != id) id = s->map[id];
    return id;
}

/* 1. ---- the functions, each written with those it calls in line ------------------------------------------- */

/* Function f's instructions after its first label, into body: as they are when `keep` (a function that is written, or
 * main's body, called once), with new ids otherwise (a one-block one). What it returns (0: nothing). */
static uint32_t sv_write(Sv *s, const SvFunc *f, int keep, int outer, int depth) {
    uint32_t returned = 0;
    if (depth > 16) { s->bad = 1; return 0; }
    for (uint32_t i = f->body; i < f->end && !s->bad;) {
        const uint32_t *w = s->a + i;
        uint32_t op = w[0] & 0xFFFF, len = w[0] >> 16, kind = sv_kind(op);
        i += len;
        if (op == SV_FUNCTION_END) break;
        if (!outer && op == SV_RETURN) break;
        if (!outer && op == SV_RETURN_VALUE) { returned = sv_as(s, w[1]); break; }
        if (!sv_known(w)) { s->bad = 1; break; }
        if (op == SV_CALL) {
            if (!s->func[w[3]]) { s->bad = 1; break; }
            const SvFunc *g = &s->f[s->func[w[3]] - 1];
            if (g->inlined) {
                if (len != 4 + g->nparams) { s->bad = 1; break; }
                for (uint32_t k = 0, p = g->start + (s->a[g->start] >> 16); k < g->nparams; k++, p += s->a[p] >> 16)
                    s->map[s->a[p + 2]] = sv_as(s, w[4 + k]);
                uint32_t r = sv_write(s, g, g->nblocks > 1, 0, depth + 1);
                s->map[w[2]] = r;   /* (0 for a void one, whose result nothing uses) */
                continue;
            }
        }
        if (op == SV_CALL) s->f[s->func[w[3]] - 1].wanted |= 1;
        uint32_t *to = sv_put(s, op == SV_VARIABLE ? &s->vars : &s->body, len);
        if (!to) break;
        memcpy(to, w, (size_t)len * 4);
        uint32_t at, end, skip;
        sv_operands(w, &at, &end, &skip);
        for (uint32_t k = at; k < end; k++)
            if (k != skip) to[k] = sv_as(s, w[k]);
        if (kind & SV_RESULT) {
            uint32_t id = keep ? w[2] : sv_id(s);
            if (s->bad) break;
            s->map[w[2]] = keep ? 0 : id;
            s->type[id] = w[1];
            to[2] = id;
        }
    }
    return returned;
}

/* 2. ---- the variables made values --------------------------------------------------------------------- */

static uint32_t sv_read(Sv *s, uint32_t block, uint32_t v);

static uint32_t sv_undef(Sv *s, uint32_t type) {
    if (!s->undef[type]) {
        uint32_t id = sv_id(s), *w = sv_put(s, &s->globals, 3);
        if (s->bad) return 0;
        w[0] = 3u << 16 | 1; w[1] = type; w[2] = id;
        s->type[id] = type;
        s->undef[type] = id;
    }
    return s->undef[type];
}
static uint32_t sv_phi(Sv *s, uint32_t block, uint32_t v) {
    uint32_t np = s->b[block].npreds, id = sv_id(s);
    if (s->bad || !SV_GROW(s->phi, s->nphi + 1, s->phicap) || !SV_GROW(s->pool, s->npool + np, s->poolcap)) { s->bad = 1; return 0; }
    s->phi[s->nphi] = (SvPhi){id, v, block, s->npool};
    memset(s->pool + s->npool, 0, (size_t)np * 4);   /* (0: not read yet) */
    s->npool += np;
    s->type[id] = s->vtype[v];
    s->def[id] = SV_PHI | s->nphi++;
    s->cur[(size_t)block * s->nv + v] = id;
    return id;
}
static uint32_t sv_phi_ops(Sv *s, uint32_t k) {   /* its operands read; what it stands for when they are all one value (or itself) */
    SvPhi p = s->phi[k];
    uint32_t same = 0, several = 0;
    for (uint32_t i = 0; i < s->b[p.block].npreds && !s->bad; i++) {
        uint32_t x = sv_as(s, sv_read(s, s->predpool[s->b[p.block].preds + i], p.var));
        s->pool[p.ops + i] = x;
        if (x == p.id || x == same) continue;
        if (same) several = 1;
        same = x;
    }
    if (several || !same) return p.id;
    s->map[p.id] = same;
    return same;
}
static uint32_t sv_read(Sv *s, uint32_t block, uint32_t v) {
    /* (up through blocks with one way in, without recursion) */
    uint32_t at = block, x = 0;
    while (!s->bad) {
        SvBlock *b = &s->b[at];
        if ((x = s->cur[(size_t)at * s->nv + v]) != 0) { x = sv_as(s, x); break; }
        int open = 0;
        for (uint32_t i = 0; i < b->npreds; i++) open |= !s->b[s->predpool[b->preds + i]].filled;
        if (open) { x = sv_phi(s, at, v); break; }   /* (a loop's header: its operands when every block is done) */
        if (!b->npreds) { x = sv_undef(s, s->vtype[v]); break; }
        if (b->npreds > 1) {
            sv_phi(s, at, v);
            if (s->bad) break;
            x = sv_phi_ops(s, s->nphi - 1);
            break;
        }
        at = s->predpool[b->preds];
    }
    if (s->bad) return 0;
    s->cur[(size_t)at * s->nv + v] = x;
    s->cur[(size_t)block * s->nv + v] = x;
    return x;
}

/* ---- struct, array and vector variables: one for each member ---- */

static uint32_t sv_pointee(const Sv *s, uint32_t pointer_type) {
    const uint32_t *t = s->glob[pointer_type] ? s->a + s->glob[pointer_type] : NULL;
    return t && (t[0] & 0xFFFF) == 32 && t[2] == SV_FUNCTION_STORAGE ? t[3] : 0;
}
static int sv_constant(const Sv *s, uint32_t id, uint32_t *value) {   /* a 32-bit constant */
    const uint32_t *c = s->glob[id] ? s->a + s->glob[id] : NULL;
    if (!c || c[0] != (4u << 16 | 43)) return 0;
    *value = c[3];
    return 1;
}
#define SV_MEMBERS 32
static uint32_t sv_members(const Sv *s, uint32_t type) {   /* how many a struct, array, or vector has; 0: not one to split */
    const uint32_t *t = s->glob[type] ? s->a + s->glob[type] : NULL;
    uint32_t n = 0;
    if (!t) return 0;
    switch (t[0] & 0xFFFF) {
    case 23: n = t[3]; break;                                   /* vector */
    case 28: if (!sv_constant(s, t[3], &n)) n = 0; break;       /* array */
    case 30: n = (t[0] >> 16) - 2; break;                       /* struct */
    }
    return n <= SV_MEMBERS ? n : 0;
}
static uint32_t sv_member_type(const Sv *s, uint32_t type, uint32_t k) {
    const uint32_t *t = s->a + s->glob[type];
    return (t[0] & 0xFFFF) == 30 ? t[2 + k] : t[2];
}
static int sv_is_vector(const Sv *s, uint32_t type) { return (s->a[s->glob[type]] & 0xFFFF) == 23; }
static uint32_t sv_pointer_to(Sv *s, uint32_t type) {   /* the pointer to a local variable of `type` */
    for (uint32_t i = 5; i < s->globals_end; i += s->a[i] >> 16)
        if (s->a[i] == (4u << 16 | 32) && s->a[i + 2] == SV_FUNCTION_STORAGE && s->a[i + 3] == type) return s->a[i + 1];
    for (size_t i = 0; i < s->globals.n; i += s->globals.w[i] >> 16)
        if (s->globals.w[i] == (4u << 16 | 32) && s->globals.w[i + 3] == type) return s->globals.w[i + 1];
    uint32_t id = sv_id(s), *w = sv_put(s, &s->globals, 4);
    if (s->bad) return 0;
    w[0] = 4u << 16 | 32; w[1] = id; w[2] = SV_FUNCTION_STORAGE; w[3] = type;
    return id;
}
static uint32_t sv_value_type(const Sv *s, uint32_t pointer_type) {   /* (a pointer type of the module's or of sv_pointer_to's) */
    uint32_t t = sv_pointee(s, pointer_type);
    for (size_t i = 0; !t && i < s->globals.n; i += s->globals.w[i] >> 16)
        if (s->globals.w[i] == (4u << 16 | 32) && s->globals.w[i + 1] == pointer_type) t = s->globals.w[i + 3];
    return t;
}
static uint32_t *sv_op(Sv *s, SvBuf *b, uint32_t op, uint32_t words, uint32_t type, uint32_t id) {   /* an instruction with a result */
    uint32_t *w = sv_put(s, b, words);
    if (!w) return NULL;
    w[0] = words << 16 | op; w[1] = type; w[2] = id;
    s->type[id] = type;
    return w;
}

/* One round over the function: 1 when it split something (a member can be a struct itself). */
typedef struct SvPart { uint32_t type, n, first, pointer; } SvPart;   /* a variable being split: members' ids are first + k (0, a vector: kept, its components inserted) */
static int sv_split(Sv *s) {
    uint32_t nvars = (uint32_t)(s->vars.n / 4), any = 0;
    if (!nvars) return 0;
    SvPart *part = (SvPart *)calloc(nvars, sizeof *part);
    if (!part) { s->bad = 1; return 0; }
    /* var: a variable's number + 1; def: a chain's variable + 1, while this runs */
    for (uint32_t v = 0; v < nvars; v++) {
        const uint32_t *w = s->vars.w + v * 4;
        uint32_t t = sv_value_type(s, w[1]);
        s->var[w[2]] = v + 1;
        part[v].type = t;
        part[v].n = t ? sv_members(s, t) : 0;
    }
    uint8_t *chained = (uint8_t *)calloc(nvars, 1);
    if (!chained) { free(part); s->bad = 1; return 0; }
    for (size_t i = 0; i < s->body.n;) {
        const uint32_t *w = s->body.w + i;
        uint32_t op = w[0] & 0xFFFF, len = w[0] >> 16, at, end, skip, index;
        i += len;
        sv_operands(w, &at, &end, &skip);
        if (op == SV_CHAIN && s->var[w[3]]) {
            uint32_t v = s->var[w[3]] - 1;
            if (len < 5 || !sv_constant(s, w[4], &index) || index >= part[v].n || (part[v].n && sv_is_vector(s, part[v].type) && len != 5)) part[v].n = 0;
            chained[v] = 1;
            s->def[w[2]] = v + 1;
            at = 4;
        } else if (op == SV_LOAD) at = 4;   /* (the whole of it, or through a chain) */
        else if (op == SV_STORE) at = 2;
        for (uint32_t k = at; k < end; k++) {
            if (k == skip) continue;
            if (s->var[w[k]]) part[s->var[w[k]] - 1].n = 0;                                   /* its address used: a call's */
            if (s->def[w[k]]) part[s->def[w[k]] - 1].n = 0;
        }
    }
    for (uint32_t v = 0; v < nvars; v++) {
        if (!chained[v]) part[v].n = 0;   /* (read and written whole only: made a value as it is) */
        if (!part[v].n) continue;
        any = 1;
        if (sv_is_vector(s, part[v].type)) continue;
        for (uint32_t k = 0; k < part[v].n && !s->bad; k++) sv_pointer_to(s, sv_member_type(s, part[v].type, k));   /* (their ids first) */
        uint32_t first = s->bound;
        for (uint32_t k = 0; k < part[v].n && !s->bad; k++) sv_id(s);
        for (uint32_t k = 0; k < part[v].n && !s->bad; k++) {
            uint32_t *w = sv_op(s, &s->vars, SV_VARIABLE, 4, sv_pointer_to(s, sv_member_type(s, part[v].type, k)), first + k);
            if (w) w[3] = SV_FUNCTION_STORAGE;
        }
        part[v].first = first;
    }
    if (any) {
        s->split.n = 0;
        for (size_t i = 0; i < s->body.n && !s->bad;) {
            const uint32_t *w = s->body.w + i;
            uint32_t op = w[0] & 0xFFFF, len = w[0] >> 16, index = 0;
            i += len;
            uint32_t p = op == SV_CHAIN || op == SV_LOAD ? w[3] : op == SV_STORE ? w[1] : 0;
            uint32_t v = p ? s->var[p] : 0, c = p ? s->def[p] : 0;
            if (v && v <= nvars && part[v - 1].n) {
                const SvPart *q = &part[v - 1];
                uint32_t vector = !q->first;
                if (op == SV_CHAIN) {
                    sv_constant(s, w[4], &index);
                    if (vector) { s->place[w[2]] = (uint32_t)(i - len); continue; }   /* (its loads and stores are written below, from the chain's words) */
                    if (len == 5) { s->map[w[2]] = q->first + index; s->def[w[2]] = 0; continue; }
                    uint32_t *to = sv_op(s, &s->split, SV_CHAIN, len - 1, w[1], w[2]);
                    if (to) { to[3] = q->first + index; memcpy(to + 4, w + 5, (size_t)(len - 5) * 4); }
                    s->def[w[2]] = 0;
                    continue;
                }
                if (!vector && op == SV_LOAD) {
                    uint32_t ids[SV_MEMBERS];
                    for (uint32_t k = 0; k < q->n && !s->bad; k++) {
                        uint32_t *to = sv_op(s, &s->split, SV_LOAD, 4, sv_member_type(s, q->type, k), ids[k] = sv_id(s));
                        if (to) to[3] = q->first + k;
                    }
                    uint32_t *to = s->bad ? NULL : sv_op(s, &s->split, SV_CONSTRUCT, 3 + q->n, w[1], w[2]);
                    if (to) memcpy(to + 3, ids, (size_t)q->n * 4);
                    continue;
                }
                if (!vector) {
                    for (uint32_t k = 0; k < q->n && !s->bad; k++) {
                        uint32_t id = sv_id(s), *to = s->bad ? NULL : sv_op(s, &s->split, SV_EXTRACT, 5, sv_member_type(s, q->type, k), id);
                        if (to) { to[3] = sv_as(s, w[2]); to[4] = k; }
                        to = sv_put(s, &s->split, 3);
                        if (to) { to[0] = 3u << 16 | SV_STORE; to[1] = q->first + k; to[2] = id; }
                    }
                    continue;
                }
            } else if (c && part[c - 1].n && !part[c - 1].first) {   /* a component of a vector */
                const uint32_t *chain;
                const SvPart *q = &part[c - 1];
                chain = s->body.w + s->place[p];
                sv_constant(s, chain[4], &index);
                uint32_t whole = sv_id(s), *to = s->bad ? NULL : sv_op(s, &s->split, SV_LOAD, 4, q->type, whole);
                if (to) to[3] = chain[3];
                if (op == SV_LOAD) {
                    to = s->bad ? NULL : sv_op(s, &s->split, SV_EXTRACT, 5, w[1], w[2]);
                    if (to) { to[3] = whole; to[4] = index; }
                } else {
                    uint32_t with = sv_id(s);
                    to = s->bad ? NULL : sv_op(s, &s->split, SV_INSERT, 6, q->type, with);
                    if (to) { to[3] = sv_as(s, w[2]); to[4] = whole; to[5] = index; }
                    to = sv_put(s, &s->split, 3);
                    if (to) { to[0] = 3u << 16 | SV_STORE; to[1] = chain[3]; to[2] = with; }
                }
                continue;
            }
            uint32_t *to = sv_put(s, &s->split, len);
            if (!to) break;
            memcpy(to, w, (size_t)len * 4);
            uint32_t at, end, skip;
            sv_operands(w, &at, &end, &skip);
            for (uint32_t k = at; k < end; k++)
                if (k != skip) to[k] = sv_as(s, w[k]);
        }
        SvBuf t = s->body; s->body = s->split; s->split = t;
    }
    /* the variables that were split are gone */
    uint32_t left = 0;
    for (uint32_t v = 0; v < (uint32_t)(s->vars.n / 4); v++) {
        s->var[s->vars.w[v * 4 + 2]] = 0;
        if (v < nvars && part[v].n && part[v].first) continue;
        memmove(s->vars.w + left++ * 4, s->vars.w + v * 4, 16);
    }
    s->vars.n = left * 4;
    free(part);
    free(chained);
    return (int)any;
}

/* ---- the function's blocks, and the walk ---- */

static int sv_blocks(Sv *s, uint32_t label) {
    s->nins = s->nb = s->npredpool = 0;
    uint32_t inside = 0;
    for (size_t i = 0; i < s->body.n; i += s->body.w[i] >> 16) {
        uint32_t op = s->body.w[i] & 0xFFFF;
        if (!SV_GROW(s->ins, s->nins + 1, s->inscap)) return 0;
        if (!inside || op == SV_LABEL) {
            if (inside) return 0;   /* (a block without its last instruction) */
            if (!s->nb == (op == SV_LABEL)) return 0;   /* (the first one's label isn't in body; the others begin with theirs) */
            if (!SV_GROW(s->b, s->nb + 1, s->bcap)) return 0;
            s->b[s->nb] = (SvBlock){s->nb ? s->body.w[i + 1] : label, s->nins, 0, 0, 0, 0, 0};
            s->place[s->b[s->nb].label] = s->nb + 1;
            s->nb++;
            inside = 1;
        }
        s->ins[s->nins++] = (uint32_t)i;
        if (op >= SV_BRANCH && op <= SV_UNREACHABLE) { s->b[s->nb - 1].end = s->nins; inside = 0; }
    }
    if (inside || !s->nb) return 0;
    /* the ways into each: counted, then listed (a branch with one target twice is one way) */
    for (int list = 0; list < 2; list++) {
        for (uint32_t b = 0; b < s->nb; b++) {
            const uint32_t *w = s->body.w + s->ins[s->b[b].end - 1];
            uint32_t op = w[0] & 0xFFFF, len = w[0] >> 16;
            uint32_t from = op == SV_BRANCH ? 1 : 2, to = op == SV_BRANCH ? 2 : op == SV_BRANCH_IF ? 4 : op == SV_SWITCH ? len : 0, step = op == SV_SWITCH ? 2 : 1;
            for (uint32_t k = from; k < to; k += step) {
                uint32_t twice = 0, t = s->place[w[k]];
                for (uint32_t j = from; j < k; j += step) twice |= w[j] == w[k];
                if (twice) continue;
                if (!t || t == 1 || s->b[t - 1].label != w[k]) return 0;
                if (list) s->predpool[s->b[t - 1].preds + s->b[t - 1].npreds] = b;
                s->b[t - 1].npreds++;
            }
        }
        if (!list) {
            for (uint32_t b = 0; b < s->nb; b++) { s->b[b].preds = s->npredpool; s->npredpool += s->b[b].npreds; s->b[b].npreds = 0; }
            if (!SV_GROW(s->predpool, s->npredpool + 1, s->predcap)) return 0;
        }
    }
    /* The nearest block that every way to a block goes through (it is written before the block, and what goes back
     * to a loop's head is below that head). Where the ways in don't tell, the function's first block: right for any. */
    for (uint32_t b = 1; b < s->nb; b++) {
        uint32_t up = ~0u, back = 0, last = s->b[b].end - 1;
        int loop = last > s->b[b].first && (s->body.w[s->ins[last - 1]] & 0xFFFF) == 246;
        for (uint32_t k = 0; k < s->b[b].npreds; k++) {
            uint32_t p = s->predpool[s->b[b].preds + k];
            if (p >= b) { back++; continue; }
            if (up == ~0u) up = p;
            while (up != p) { if (up > p) up = s->b[up].above; else p = s->b[p].above; }
        }
        s->b[b].above = up == ~0u || back > (uint32_t)loop ? 0 : up;
    }
    return 1;
}
/* A load or a buffer's fetch from what nothing writes meanwhile: the same operands, the same value. */
static int sv_read_only(const Sv *s, const uint32_t *w) {
    uint32_t op = w[0] & 0xFFFF;
    if (op == 95) return !s->written;
    if (op != SV_LOAD) return 0;
    uint32_t v = w[3], g = s->glob[v];
    if (g) return (s->a[g] & 0xFFFF) == SV_VARIABLE && s->a[g + 3] == 0;   /* a texture, a sampler */
    const uint32_t *d = s->def[v] && !(s->def[v] & SV_PHI) ? s->body.w + s->ins[s->def[v] - 1] : NULL;
    if (!d || (d[0] & 0xFFFF) != SV_CHAIN || !(g = s->glob[d[3]]) || (s->a[g] & 0xFFFF) != SV_VARIABLE) return 0;
    return s->a[g + 3] == 0 || (s->a[g + 3] == 2 && !s->written);
}

static uint32_t *sv_def(Sv *s, uint32_t id) {   /* an id's instruction in this function, or NULL */
    uint32_t d = s->def[id];
    return d && !(d & SV_PHI) ? s->body.w + s->ins[d - 1] : NULL;
}

/* An instruction whose operands are in place: what stands for it (0: itself). */
static uint32_t sv_fold(Sv *s, uint32_t *w) {
    uint32_t op = w[0] & 0xFFFF, len = w[0] >> 16;
    if (op == SV_BITCAST) {
        const uint32_t *d = sv_def(s, w[3]);
        if (d && (d[0] & 0xFFFF) == SV_BITCAST) w[3] = sv_as(s, d[3]);
        if (s->type[w[3]] == w[1]) return w[3];
    } else if (op == SV_EXTRACT && len == 5) {
        for (;;) {
            const uint32_t *d = sv_def(s, w[3]);
            uint32_t dop = d ? d[0] & 0xFFFF : 0;
            if (dop == SV_CONSTRUCT && (d[0] >> 16) - 3 == sv_members(s, d[1]) && w[4] < (d[0] >> 16) - 3) return sv_as(s, d[3 + w[4]]);
            if (dop != SV_INSERT || (d[0] >> 16) != 6) return 0;
            if (d[5] == w[4]) return sv_as(s, d[3]);
            w[3] = sv_as(s, d[4]);
        }
    }
    return 0;
}

static void sv_mark(Sv *s, uint32_t id) {
    if (s->live[id]) return;
    s->live[id] = 1;
    if (!s->def[id]) return;
    if (!SV_GROW(s->work, s->nwork + 1, s->workcap)) { s->bad = 1; return; }
    s->work[s->nwork++] = id;
}
static void sv_mark_operands(Sv *s, const uint32_t *w) {
    uint32_t at, end, skip;
    sv_operands(w, &at, &end, &skip);
    for (uint32_t k = at; k < end; k++)
        if (k != skip) sv_mark(s, sv_as(s, w[k]));
}

static void sv_function(Sv *s, const SvFunc *f) {
    s->vars.n = s->body.n = 0;
    sv_write(s, f, 1, 1, 0);
    for (int round = 0; round < 4 && !s->bad && sv_split(s); round++) {}
    if (s->bad || !sv_blocks(s, f->label)) { s->bad = 1; return; }
    if (!SV_GROW(s->drop, s->nins, s->dropcap)) { s->bad = 1; return; }
    memset(s->drop, 0, s->nins);

    /* the variables only read and written whole */
    uint32_t nvars = (uint32_t)(s->vars.n / 4);
    for (uint32_t v = 0; v < nvars; v++) s->var[s->vars.w[v * 4 + 2]] = 1;
    for (uint32_t i = 0; i < s->nins; i++) {
        const uint32_t *w = s->body.w + s->ins[i];
        uint32_t op = w[0] & 0xFFFF, at, end, skip;
        sv_operands(w, &at, &end, &skip);
        if (op == SV_LOAD) continue;
        if (op == SV_STORE) at = 2;
        for (uint32_t k = at; k < end; k++)
            if (k != skip) s->var[w[k]] = 0;
    }
    s->nv = 0;
    if (!SV_GROW(s->vtype, nvars + 1, s->vcap)) { s->bad = 1; return; }
    for (uint32_t v = 0; v < nvars; v++) {
        const uint32_t *w = s->vars.w + v * 4;
        uint32_t t = s->var[w[2]] ? sv_value_type(s, w[1]) : 0;
        s->var[w[2]] = 0;
        if (t) { s->vtype[s->nv++] = t; s->var[w[2]] = s->nv; }
    }
    size_t cells = (size_t)s->nb * s->nv;
    if (cells > (16u << 20)) { s->bad = 1; return; }
    if (cells > s->curcap) {
        free(s->cur);
        s->curcap = 0;
        if (!(s->cur = (uint32_t *)malloc(cells * 4))) { s->bad = 1; return; }
        s->curcap = cells;
    }
    if (cells) memset(s->cur, 0, cells * 4);
    uint32_t slots = 64;
    while (slots < s->nins * 2) slots *= 2;
    if (!SV_GROW(s->seen, slots, s->seencap)) { s->bad = 1; return; }
    memset(s->seen, 0, (size_t)slots * 4);

    s->nphi = s->npool = 0;
    for (uint32_t b = 0; b < s->nb; b++) {
        for (uint32_t i = s->b[b].first; i < s->b[b].end && !s->bad; i++) {
            uint32_t *w = s->body.w + s->ins[i];
            uint32_t op = w[0] & 0xFFFF, len = w[0] >> 16, kind = sv_kind(op), at, end, skip, v;
            if (op == SV_LOAD && (v = s->var[w[3]]) != 0) {
                uint32_t x = sv_read(s, b, v - 1);
                s->map[w[2]] = x;
                s->drop[i] = 1;
                continue;
            }
            sv_operands(w, &at, &end, &skip);
            for (uint32_t k = at; k < end; k++)
                if (k != skip) w[k] = sv_as(s, w[k]);
            if (op == SV_STORE && (v = s->var[w[1]]) != 0) {
                s->cur[(size_t)b * s->nv + v - 1] = w[2];
                s->drop[i] = 1;
                continue;
            }
            if (!(kind & SV_RESULT)) continue;
            s->def[w[2]] = i + 1;
            uint32_t same = sv_fold(s, w);
            int wide = sv_read_only(s, w);   /* (these for every block below, the rest for its own block) */
            if (!same && (kind & SV_SAME || wide)) {
                uint32_t h = w[0] * 0x9E3779B1u ^ w[1];
                for (uint32_t k = 3; k < len; k++) h = (h ^ w[k]) * 0x9E3779B1u, h ^= h >> 15;
                for (h &= slots - 1; s->seen[h]; h = (h + 1) & (slots - 1)) {
                    uint32_t j = s->seen[h] - 1;
                    if (j < s->b[b].first && !wide) continue;
                    const uint32_t *o = s->body.w + s->ins[j];
                    if (o[0] == w[0] && o[1] == w[1] && !memcmp(o + 3, w + 3, (size_t)(len - 3) * 4)) {
                        uint32_t c = b;
                        while (j < s->b[c].first && c) c = s->b[c].above;
                        if (j >= s->b[c].first && j < s->b[c].end) { same = o[2]; break; }
                    }
                }
                if (!same) s->seen[h] = i + 1;
            }
            if (same) { s->map[w[2]] = same; s->drop[i] = 1; }
        }
        s->b[b].filled = 1;
    }
    for (uint32_t k = 0; k < s->nphi && !s->bad; k++) {   /* the loops' (and those that reading their operands makes) */
        int open = 0;
        for (uint32_t i = 0; i < s->b[s->phi[k].block].npreds; i++) open |= !s->pool[s->phi[k].ops + i];
        if (open && !s->map[s->phi[k].id]) sv_phi_ops(s, k);
    }
    for (int again = 1; again && !s->bad;) {   /* those of one value */
        again = 0;
        for (uint32_t k = 0; k < s->nphi; k++) {
            const SvPhi *p = &s->phi[k];
            uint32_t same = 0, several = 0;
            if (s->map[p->id]) continue;
            for (uint32_t i = 0; i < s->b[p->block].npreds; i++) {
                uint32_t x = sv_as(s, s->pool[p->ops + i]);
                if (x == p->id || x == same) continue;
                if (same) several = 1;
                same = x;
            }
            if (!several && same) { s->map[p->id] = same; again = 1; }
        }
    }

    /* 3. what is used: from what has an effect back. */
    s->nwork = 0;
    for (uint32_t v = 0; v < nvars; v++) s->def[s->vars.w[v * 4 + 2]] = 0;
    for (uint32_t i = 0; i < s->nins && !s->bad; i++) {
        const uint32_t *w = s->body.w + s->ins[i];
        if (!s->drop[i] && !(sv_kind(w[0] & 0xFFFF) & SV_PURE)) sv_mark_operands(s, w);
        while (s->nwork && !s->bad) {
            uint32_t id = s->work[--s->nwork], d = s->def[id];
            if (d & SV_PHI) {
                const SvPhi *p = &s->phi[d & ~SV_PHI];
                for (uint32_t k = 0; k < s->b[p->block].npreds; k++) sv_mark(s, sv_as(s, s->pool[p->ops + k]));
            } else sv_mark_operands(s, s->body.w + s->ins[d - 1]);
        }
    }
    if (s->bad) return;

    /* written */
    sv_copy(s, &s->out, s->a + f->start, f->body - f->start - 2);   /* (the function, its parameters) */
    uint32_t *to = sv_put(s, &s->out, 2);
    if (!to) return;
    to[0] = 2u << 16 | SV_LABEL; to[1] = f->label;
    for (uint32_t v = 0; v < nvars; v++)
        if (s->live[s->vars.w[v * 4 + 2]]) sv_copy(s, &s->out, s->vars.w + v * 4, 4);
    /* each block's phis, by block */
    if (!SV_GROW(s->work, s->nb + s->nphi + 1, s->workcap)) { s->bad = 1; return; }
    uint32_t *head = s->work, *next = s->work + s->nb;
    memset(head, 0, (size_t)s->nb * 4);
    for (uint32_t k = s->nphi; k-- > 0;) { next[k] = head[s->phi[k].block]; head[s->phi[k].block] = k + 1; }
    for (uint32_t b = 0; b < s->nb && !s->bad; b++) {
        uint32_t i = s->b[b].first;
        if (b) sv_copy(s, &s->out, s->body.w + s->ins[i++], 2);
        for (uint32_t k = head[b]; k; k = next[k - 1]) {
            const SvPhi *p = &s->phi[k - 1];
            uint32_t np = s->b[b].npreds;
            if (s->map[p->id] || !s->live[p->id]) continue;
            if (!(to = sv_op(s, &s->out, 245, 3 + 2 * np, s->vtype[p->var], p->id))) return;
            for (uint32_t j = 0; j < np; j++) {
                to[3 + 2 * j] = sv_as(s, s->pool[p->ops + j]);
                to[4 + 2 * j] = s->b[s->predpool[s->b[b].preds + j]].label;
            }
        }
        for (; i < s->b[b].end; i++) {
            const uint32_t *w = s->body.w + s->ins[i];
            uint32_t len = w[0] >> 16, kind = sv_kind(w[0] & 0xFFFF), at, end, skip;
            if (s->drop[i] || (kind & SV_PURE && !s->live[w[2]])) continue;
            if (!(to = sv_put(s, &s->out, len))) return;
            memcpy(to, w, (size_t)len * 4);
            sv_operands(w, &at, &end, &skip);
            for (uint32_t k = at; k < end; k++)
                if (k != skip) to[k] = sv_as(s, w[k]);
        }
    }
    if ((to = sv_put(s, &s->out, 1)) != NULL) to[0] = 1u << 16 | SV_FUNCTION_END;
}

/* The module's words, simplified: 1 and a malloc'd copy, or 0 (left as it is). */
static int spirv_simplify(const uint32_t *words, size_t count, uint32_t **result, size_t *result_count) {
    Sv s;
    memset(&s, 0, sizeof s);
    s.a = words;
    s.n = count;
    int ok = 0;
    uint32_t entry = 0, in = 0, last_op = 0;
    if (count < 6 || words[0] != 0x07230203 || words[3] > (1u << 22)) return 0;
    s.bound = words[3];
    if (!sv_ids(&s, s.bound * 2 + 64)) goto done;
    for (size_t i = 5; i < count;) {
        const uint32_t *w = words + i;
        uint32_t op = w[0] & 0xFFFF, len = w[0] >> 16;
        if (!len || i + len > count) goto done;
        SvFunc *f = in ? &s.f[s.nf - 1] : NULL;
        if (op == 15) { if (entry) goto done; entry = w[2]; }
        else if (op == SV_FUNCTION) {
            if (in || !SV_GROW(s.f, s.nf + 1, s.fcap)) goto done;
            if (!s.nf) s.globals_end = (uint32_t)i;
            f = &s.f[s.nf++];
            memset(f, 0, sizeof *f);
            f->id = w[2];
            f->start = (uint32_t)i;
            s.func[w[2]] = s.nf;
            in = 1;
        } else if (!in) {
            if (s.nf) goto done;
            if (op >= 19 && op <= 39) s.glob[w[1]] = (uint32_t)i;                          /* types */
            else if ((op >= 41 && op <= 52) || op == SV_VARIABLE || op == 1) { s.glob[w[2]] = (uint32_t)i; s.type[w[2]] = w[1]; }
        } else if (op == SV_PARAMETER) { f->nparams++; s.type[w[2]] = w[1]; }
        else if (op == SV_LABEL) {
            if (!f->nblocks++) { f->label = w[1]; f->body = (uint32_t)i + 2; }
        } else if (op == SV_FUNCTION_END) {
            f->end = (uint32_t)i + 1;
            f->last_return = last_op == SV_RETURN || last_op == SV_RETURN_VALUE;
            if (!f->nblocks) goto done;
            in = 0;
        } else if (op == SV_RETURN || op == SV_RETURN_VALUE) f->nreturns++;
        else if (op == 99 || (op >= 227 && op <= 242)) s.written = 1;
        last_op = op;
        i += len;
    }
    if (in || !entry || !s.func[entry]) goto done;
    for (size_t i = 5; i < s.globals_end; i += words[i] >> 16)   /* (a decoration of a value - precise - would have to follow it) */
        if ((words[i] & 0xFFFF) == 71 && !s.glob[words[i + 1]]) goto done;
        else if (((words[i] & 0xFFFF) == 71 && words[i + 2] == 3) || ((words[i] & 0xFFFF) == SV_VARIABLE && words[i + 3] == 12)) s.written = 1;   /* BufferBlock, StorageBuffer */
    for (uint32_t k = 0; k < s.nf; k++)
        for (uint32_t i = s.f[k].body; i < s.f[k].end; i += words[i] >> 16)
            if ((words[i] & 0xFFFF) == SV_CALL) {
                if (!s.func[words[i + 3]]) goto done;
                SvFunc *g = &s.f[s.func[words[i + 3]] - 1];
                g->ncalls++;
                g->caller = k;
            }
    for (uint32_t k = 0; k < s.nf; k++) {
        SvFunc *f = &s.f[k];
        if (f->id == entry) { f->wanted = 1; continue; }
        f->inlined = f->nreturns == 1 && f->last_return && (f->nblocks == 1 || (f->ncalls == 1 && s.f[f->caller].id == entry && s.f[f->caller].nblocks == 1));
    }
    for (int again = 1; again && !s.bad;) {
        again = 0;
        for (uint32_t k = 0; k < s.nf && !s.bad; k++)
            if (s.f[k].wanted == 1 && !s.f[k].inlined) { s.f[k].wanted = 3; sv_function(&s, &s.f[k]); again = 1; }
    }
    if (s.bad) goto done;
    size_t total = s.globals_end + s.globals.n + s.out.n;
    uint32_t *r = (uint32_t *)malloc(total * 4);
    if (!r) goto done;
    memcpy(r, words, (size_t)s.globals_end * 4);
    if (s.globals.n) memcpy(r + s.globals_end, s.globals.w, s.globals.n * 4);
    memcpy(r + s.globals_end + s.globals.n, s.out.w, s.out.n * 4);
    r[3] = s.bound;
    *result = r;
    *result_count = total;
    ok = 1;
done:;
    void *all[] = {s.type, s.map, s.def, s.func, s.glob, s.var, s.place, s.undef, s.live, s.f, s.out.w, s.vars.w, s.body.w, s.split.w, s.globals.w,
                   s.ins, s.drop, s.b, s.phi, s.pool, s.predpool, s.cur, s.vtype, s.work, s.seen};
    for (unsigned i = 0; i < sizeof all / sizeof *all; i++) free(all[i]);
    return ok;
}
#endif
