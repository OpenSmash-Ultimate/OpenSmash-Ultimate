/* A small compiler from gpu_shader.c's HLSL (its SHADER_HLSL_GLSLANG dialect) to SPIR-V.
 *
 * glslang's HLSL front end reads the whole language: a program takes it ~14 ms, most of it its own tables. The text it
 * gets here is always gpu_shader.c's: uint registers, asfloat()/asu_() around each operation, one dispatch loop, a few
 * helpers. This reads that in one pass, a function when something calls it, and writes the instructions glslang writes,
 * in its order, so that spirv_simplify.h makes the same program of either (tests/test_hlsl_spirv.py compares them).
 *
 * It knows what gpu_shader.c writes and no more: at anything else it says 0 (and why), and the caller asks glslang.
 * Nothing is guessed: a name, a type, an operand it has no rule for is a "no". C, no dependencies, no global state. */
#ifndef HLSL_SPIRV_H
#define HLSL_SPIRV_H
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

/* ---- types: one byte ---- */
enum { HS_VOID = 0, HS_BOOL = 1, HS_INT = 2, HS_UINT = 3, HS_FLOAT = 4,   /* a scalar, | (components - 1) << 3: a vector */
       HS_STRUCT = 32, HS_ARRAY = 40, HS_TEXTURE = 48, HS_SAMPLER = 62, HS_BUFFER = 63, HS_TYPES = 64 };
#define HS_VEC(base, n) ((base) | ((n) - 1) << 3)
#define HS_BASE(t) ((t) & 7)
#define HS_N(t) (((t) >> 3) + 1)
#define HS_IS_VALUE(t) ((t) < 32 && HS_BASE(t))

typedef struct HsBuf { uint32_t *w; size_t n, cap; } HsBuf;
typedef struct HsTok { uint8_t k; uint8_t flag; uint32_t v; double d; } HsTok;   /* k: HS_T_*; v: a symbol, a number's bits or a sign */
enum { HS_T_END = 0, HS_T_NAME, HS_T_INT, HS_T_FLOAT, HS_T_SIGN, HS_T_STRING };   /* (HS_T_INT's flag: it has a u) */
typedef struct HsSym { const char *s; uint32_t len, hash, word, bind; } HsSym;   /* word: HS_W_*, bind: its binding + 1 */
enum { HS_B_VAR = 1, HS_B_TEXTURE, HS_B_FUNC, HS_B_STRUCT };
typedef struct HsBind { uint8_t kind, type, storage; uint32_t id, a; } HsBind;   /* a: a register, or the function's number */
typedef struct HsMember { uint32_t sym; uint8_t type; uint8_t builtin; uint32_t at; } HsMember;   /* builtin: at is a BuiltIn, else a Location */
#define HS_MEMBERS 40
typedef struct HsStruct { HsMember m[HS_MEMBERS]; uint32_t n; } HsStruct;
typedef struct HsFunc { uint32_t tok, id, type_id, nparams, same; uint8_t ret, asked, param[8]; } HsFunc;   /* tok: after its (; same: 1 + the next function of its name */
typedef struct HsVal {   /* an expression */
    uint8_t k, t, storage, whole;   /* k: HS_V_*; t: its type; whole: what is loaded before the swizzle */
    uint8_t nidx, nswz, swz[4];
    uint32_t id, idx[4];
    union { uint32_t u; double d; } c[4];
} HsVal;
enum { HS_V_NONE = 0, HS_V_ID, HS_V_CONST, HS_V_PLACE, HS_V_OBJECT };
typedef struct HsJump { uint32_t label, used, next, next_used; } HsJump;   /* where break (and a loop's end) goes */

typedef struct Hs {
    const char *text;
    HsTok *tok; uint32_t ntok, captok, p;
    HsSym *sym; uint32_t nsym, capsym;
    uint32_t *table; uint32_t tablecap;             /* symbols by hash: number + 1 */
    HsBind *bind; uint32_t nbind, capbind;
    uint32_t *undo; uint32_t nundo, capundo;        /* (symbol, its binding before) */
    HsStruct st[8]; uint32_t nst;
    struct { uint8_t elem; uint32_t n; } arr[8]; uint32_t narr;
    struct { uint8_t dim, arrayed; } tex[8]; uint32_t ntex;
    HsFunc fn[96]; uint32_t nfn, queue[96], nqueue;
    uint32_t bound, set, glsl, main_fn;
    int stage, dead, depth;
    uint32_t macro[2], macro_is[2];                 /* SMEM_WORDS, LMEM_WORDS: a symbol + 1, its number */
    uint32_t threads[3];                            /* a compute program's [numthreads] */
    uint32_t tid[HS_TYPES], ptr[HS_TYPES][6], sampled[HS_TYPES];
    HsBuf deco, glob, vars, body, code;
    uint32_t *con; uint32_t ncon, capcon;           /* constants by hash: (key, key, key, id) */
    uint32_t io[64], nio;
    uint8_t ret;
    uint32_t cap_buffer, cap_query, cap_gather;
    uint32_t block, block_pointer;                  /* the storage buffers' one type */
    const char *why;
} Hs;

static void hs_no(Hs *h, const char *why) {
    if (!h->why) h->why = why;
    h->p = h->ntok ? h->ntok - 1 : 0;   /* (the end: every loop below stops there) */
}
static int hs_room(Hs *h, void **p, size_t size, uint32_t need, uint32_t *cap) {
    if (need <= *cap) return 1;
    uint32_t to = *cap ? *cap * 2 : 256;
    while (to < need) to *= 2;
    void *q = realloc(*p, to * size);
    if (!q) { hs_no(h, "out of memory"); return 0; }
    memset((char *)q + *cap * size, 0, (to - *cap) * size);
    *p = q;
    *cap = to;
    return 1;
}
static uint32_t *hs_put(Hs *h, HsBuf *b, uint32_t op, uint32_t words) {
    if (b->n + words > b->cap) {
        size_t to = b->cap ? b->cap * 2 : 8192;
        uint32_t *q = (uint32_t *)realloc(b->w, to * 4);
        if (!q) { hs_no(h, "out of memory"); return b->w; }   /* (words is < 8192: there is room at the start) */
        b->w = q;
        b->cap = to;
    }
    uint32_t *w = b->w + b->n;
    b->n += words;
    w[0] = words << 16 | op;
    return w;
}
static void hs_put2(Hs *h, HsBuf *b, uint32_t op, uint32_t x) { hs_put(h, b, op, 2)[1] = x; }
static void hs_put3(Hs *h, HsBuf *b, uint32_t op, uint32_t x, uint32_t y) { uint32_t *w = hs_put(h, b, op, 3); w[1] = x; w[2] = y; }
static void hs_put4(Hs *h, HsBuf *b, uint32_t op, uint32_t x, uint32_t y, uint32_t z) { uint32_t *w = hs_put(h, b, op, 4); w[1] = x; w[2] = y; w[3] = z; }

/* ---- the text's words --------------------------------------------------------------------------------- */

#define HS_WORDS(X) X(void) X(struct) X(cbuffer) X(register) X(if) X(else) X(for) X(switch) X(case) X(default) X(break) X(discard) X(return) \
    X(loop) X(true) X(false) X(vk) X(location) X(builtin) X(Buffer) X(SamplerState) X(Texture2D) X(Texture3D) X(TextureCube) X(Texture2DArray) \
    X(Sample) X(SampleLevel) X(SampleBias) X(GatherRed) X(GatherGreen) X(GatherBlue) X(GatherAlpha) X(Load) X(GetDimensions) \
    X(SV_Position) X(SV_VertexID) X(SV_InstanceID) X(SV_IsFrontFace) X(SV_Depth) \
    X(asi_) X(asu_) X(asfloat) X(asuint) X(asint) X(mad) X(saturate) X(min) X(max) X(clamp) X(abs) X(floor) X(ceil) X(trunc) X(round) X(frac) \
    X(sqrt) X(rsqrt) X(exp2) X(log2) X(sin) X(cos) X(dot) X(ddx) X(ddy) X(isnan) X(f16tof32) X(f32tof16) \
    X(RWStructuredBuffer) X(numthreads) X(SV_GroupThreadID) X(SV_GroupID) X(do) X(while)
enum { HS_W_NONE = 0,
#define X(w) HS_W_##w,
    HS_WORDS(X)
#undef X
    HS_W_TYPE = 128 /* | the type */ };

static uint32_t hs_sym(Hs *h, const char *s, uint32_t len) {
    uint32_t x = 2166136261u;
    for (uint32_t i = 0; i < len; i++) x = (x ^ (uint8_t)s[i]) * 16777619u;
    x ^= x >> 15;
    if (h->nsym * 2 >= h->tablecap) {
        uint32_t cap = h->tablecap ? h->tablecap * 2 : 2048, *t = (uint32_t *)calloc(cap, 4);
        if (!t) { hs_no(h, "out of memory"); return 0; }
        for (uint32_t i = 0; i < h->nsym; i++) {
            uint32_t at = h->sym[i].hash & (cap - 1);
            while (t[at]) at = (at + 1) & (cap - 1);
            t[at] = i + 1;
        }
        free(h->table);
        h->table = t;
        h->tablecap = cap;
    }
    uint32_t at = x & (h->tablecap - 1);
    while (h->table[at]) {
        HsSym *y = &h->sym[h->table[at] - 1];
        if (y->hash == x && y->len == len && !memcmp(y->s, s, len)) return h->table[at] - 1;
        at = (at + 1) & (h->tablecap - 1);
    }
    if (!hs_room(h, (void **)&h->sym, sizeof *h->sym, h->nsym + 1, &h->capsym)) return 0;
    h->sym[h->nsym] = (HsSym){s, len, x, 0, 0};
    h->table[at] = ++h->nsym;
    return h->nsym - 1;
}
#define HS_ALPHA(c) (((c) | 32) >= 'a' && ((c) | 32) <= 'z' || (c) == '_')
#define HS_DIGIT(c) ((c) >= '0' && (c) <= '9')
#define HS_2(a, b) ((uint32_t)(a) | (uint32_t)(b) << 8)

static void hs_lex(Hs *h) {
    static const char *const words[] = {
#define X(w) #w,
        HS_WORDS(X)
#undef X
    };
    static const char *const bases[] = {"", "bool", "int", "uint", "float"};
    static const char *const vectors[4][3] = {{"bool2", "bool3", "bool4"}, {"int2", "int3", "int4"}, {"uint2", "uint3", "uint4"}, {"float2", "float3", "float4"}};
    for (uint32_t i = 0; i < sizeof words / sizeof *words; i++) { uint32_t y = hs_sym(h, words[i], (uint32_t)strlen(words[i])); if (!h->why) h->sym[y].word = i + 1; }
    for (uint32_t b = 1; b <= 4; b++) {
        uint32_t y = hs_sym(h, bases[b], (uint32_t)strlen(bases[b]));
        if (!h->why) h->sym[y].word = HS_W_TYPE | b;
        for (uint32_t n = 2; n <= 4; n++) { y = hs_sym(h, vectors[b - 1][n - 2], (uint32_t)strlen(vectors[b - 1][n - 2])); if (!h->why) h->sym[y].word = HS_W_TYPE | HS_VEC(b, n); }
    }
    const char *s = h->text;
    uint32_t alias_from = ~0u, alias_to = 0;   /* (#define a b: gpu_shader.c writes one at most) */
    while (!h->why) {
        while (*s == ' ' || *s == '\n' || *s == '\t' || *s == '\r') s++;
        if (h->stage == 2 && s[0] == '/' && s[1] == '*' && strstr(s, "*/")) { s = strstr(s, "*/") + 2; continue; }   /* (an unknown instruction's) */
        if (s[0] == '/' && s[1] == '/') { while (*s && *s != '\n') s++; continue; }
        if (!hs_room(h, (void **)&h->tok, sizeof *h->tok, h->ntok + 2, &h->captok)) return;
        HsTok *t = &h->tok[h->ntok];
        *t = (HsTok){0};
        if (!*s) { h->ntok++; return; }
        if (HS_ALPHA(*s)) {
            const char *e = s;
            while (HS_ALPHA(*e) || HS_DIGIT(*e)) e++;
            t->k = HS_T_NAME;
            t->v = hs_sym(h, s, (uint32_t)(e - s));
            if (t->v == alias_from) t->v = alias_to;
            for (uint32_t k = 0; k < 2; k++) if (h->macro[k] == t->v + 1) { t->k = HS_T_INT; t->flag = 1; t->v = h->macro_is[k]; break; }
            s = e;
        } else if (HS_DIGIT(*s)) {
            uint32_t v = 0;
            t->k = HS_T_INT;
            if (s[0] == '0' && (s[1] | 32) == 'x') {
                int digits = 0;
                for (s += 2;; s++, digits++) {
                    char c = *s;
                    if (HS_DIGIT(c)) v = v << 4 | (uint32_t)(c - '0');
                    else if ((c | 32) >= 'a' && (c | 32) <= 'f') v = v << 4 | (uint32_t)((c | 32) - 'a' + 10);
                    else break;
                }
                if (digits > 8 || !digits) hs_no(h, "a long number");
            } else {
                const char *e = s;
                uint64_t big = 0;
                while (HS_DIGIT(*e)) { big = big * 10 + (uint64_t)(*e++ - '0'); if (big > 0xFFFFFFFFFFull) big = 0xFFFFFFFFFFull; }
                if (*e == '.' || (*e | 32) == 'e') {
                    char *end;
                    t->k = HS_T_FLOAT;
                    t->d = strtod(s, &end);
                    s = end;
                    if (*s == 'f') s++;
                } else {
                    if (big > 0xFFFFFFFFull) hs_no(h, "a long number");
                    v = (uint32_t)big;
                    s = e;
                }
            }
            if (t->k == HS_T_INT) { t->v = v; if (*s == 'u') { t->flag = 1; s++; } }
            if (HS_ALPHA(*s) || HS_DIGIT(*s)) hs_no(h, "a number's end");
        } else if (*s == '"') {
            const char *e = ++s;
            while (*e && *e != '"') e++;
            t->k = HS_T_STRING;
            t->v = hs_sym(h, s, (uint32_t)(e - s));
            s = *e ? e + 1 : e;
        } else if (*s == '#') {
            const char *a = s + 8, *b, *e;
            if (h->stage == 2 && (!strncmp(s, "#define SMEM_WORDS ", 19) || !strncmp(s, "#define LMEM_WORDS ", 19)) && HS_DIGIT(s[19])) {   /* (a number) */
                uint32_t k = s[8] == 'L', v = 0;
                h->macro[k] = 1 + hs_sym(h, s + 8, 10);
                for (s += 19; HS_DIGIT(*s); s++) v = v * 10 + (uint32_t)(*s - '0');
                h->macro_is[k] = v;
                if (*s++ != 'u') { hs_no(h, "a macro"); return; }
                continue;
            }
            if (strncmp(s, "#define ", 8) || alias_from != ~0u) { hs_no(h, "a preprocessor line"); return; }
            for (b = a; HS_ALPHA(*b) || HS_DIGIT(*b);) b++;
            if (*b != ' ' || b == a) { hs_no(h, "a macro"); return; }
            for (e = b + 1; HS_ALPHA(*e) || HS_DIGIT(*e);) e++;
            if (*e != '\n' || !HS_ALPHA(b[1])) { hs_no(h, "a macro"); return; }
            alias_from = hs_sym(h, a, (uint32_t)(b - a));
            alias_to = hs_sym(h, b + 1, (uint32_t)(e - b - 1));
            s = e;
            continue;
        } else {
            char a = s[0], b = s[1];
            t->k = HS_T_SIGN;
            t->v = (uint8_t)a;
            s++;
            if ((b == '=' && strchr("=!<>+-*/&|^", a)) || (a == b && strchr("&|<>+-:", a))) {
                t->v = HS_2(a, b);
                s++;
                if ((a == '<' || a == '>') && b == a && *s == '=') hs_no(h, "a shift assignment");
            } else if (!strchr("(){}[];,.?:<>=!~+-*/%&|^", a)) hs_no(h, "a character");
        }
        h->ntok++;
    }
}
static HsTok *hs_at(Hs *h, uint32_t ahead) { uint32_t p = h->p + ahead; return &h->tok[p < h->ntok ? p : h->ntok - 1]; }
static int hs_is(Hs *h, uint32_t sign) { HsTok *t = &h->tok[h->p]; return t->k == HS_T_SIGN && t->v == sign; }
static int hs_eat(Hs *h, uint32_t sign) { if (!hs_is(h, sign)) return 0; h->p++; return 1; }
static void hs_need(Hs *h, uint32_t sign) { if (!hs_eat(h, sign)) hs_no(h, "a sign missing"); }
static uint32_t hs_word(Hs *h, uint32_t ahead) { HsTok *t = hs_at(h, ahead); return t->k == HS_T_NAME ? h->sym[t->v].word : 0; }
static int hs_eat_word(Hs *h, uint32_t word) { if (hs_word(h, 0) != word) return 0; h->p++; return 1; }
static uint32_t hs_name(Hs *h) {
    HsTok *t = hs_at(h, 0);
    if (t->k != HS_T_NAME) { hs_no(h, "a name missing"); return 0; }
    h->p++;
    return t->v;
}
static uint32_t hs_number(Hs *h) {
    HsTok *t = hs_at(h, 0);
    if (t->k != HS_T_INT) { hs_no(h, "a number missing"); return 0; }
    h->p++;
    return t->v;
}
static void hs_skip_block(Hs *h) {   /* from its { to after its } */
    int depth = 0;
    do {
        if (hs_at(h, 0)->k == HS_T_END) { hs_no(h, "a block without its end"); return; }
        if (hs_is(h, '{')) depth++;
        if (hs_is(h, '}')) depth--;
        h->p++;
    } while (depth);
}

/* ---- names ---- */
static HsBind *hs_bound(Hs *h, uint32_t sym) { uint32_t b = h->sym[sym].bind; return b ? &h->bind[b - 1] : NULL; }
static HsBind *hs_bind(Hs *h, uint32_t sym, uint8_t kind, uint8_t type) {
    if (!hs_room(h, (void **)&h->bind, sizeof *h->bind, h->nbind + 1, &h->capbind) || !hs_room(h, (void **)&h->undo, 4, h->nundo + 2, &h->capundo)) return NULL;
    h->undo[h->nundo++] = sym;
    h->undo[h->nundo++] = h->sym[sym].bind;
    h->bind[h->nbind] = (HsBind){kind, type, 0, 0, 0};
    h->sym[sym].bind = ++h->nbind;
    return &h->bind[h->nbind - 1];
}
static void hs_leave(Hs *h, uint32_t undo) {   /* (the bindings' array only grows: a program has a few hundred) */
    while (h->nundo > undo) {
        h->nundo -= 2;
        h->sym[h->undo[h->nundo]].bind = h->undo[h->nundo + 1];
    }
}

/* ---- the module's types and constants ------------------------------------------------------------------ */

enum { HS_PTR_FUNCTION = 0, HS_PTR_INPUT, HS_PTR_OUTPUT, HS_PTR_UNIFORM, HS_PTR_CONSTANT, HS_PTR_STORAGE };
static const uint32_t hs_storage[] = {7, 1, 3, 2, 0, 12};

static uint32_t hs_constant(Hs *h, uint32_t base, uint32_t bits);
static uint32_t hs_type(Hs *h, uint32_t t) {
    if (h->tid[t]) return h->tid[t];
    uint32_t id = 0, *w;
    if (t < 32 && HS_N(t) > 1) {
        uint32_t of = hs_type(h, HS_BASE(t));
        hs_put4(h, &h->glob, 23, id = h->bound++, of, HS_N(t));
    } else if (t == HS_VOID) hs_put2(h, &h->glob, 19, id = h->bound++);
    else if (t == HS_BOOL) hs_put2(h, &h->glob, 20, id = h->bound++);
    else if (t == HS_INT || t == HS_UINT) hs_put4(h, &h->glob, 21, id = h->bound++, 32, t == HS_INT);
    else if (t == HS_FLOAT) hs_put3(h, &h->glob, 22, id = h->bound++, 32);
    else if (t == HS_SAMPLER) hs_put2(h, &h->glob, 26, id = h->bound++);
    else if (t == HS_BUFFER || (t >= HS_TEXTURE && t < HS_TEXTURE + h->ntex)) {
        uint32_t of = hs_type(h, t == HS_BUFFER ? HS_UINT : HS_FLOAT);
        w = hs_put(h, &h->glob, 25, 9);
        w[1] = id = h->bound++;
        w[2] = of;
        w[3] = t == HS_BUFFER ? 5 : h->tex[t - HS_TEXTURE].dim;
        w[4] = 0;
        w[5] = t == HS_BUFFER ? 0 : h->tex[t - HS_TEXTURE].arrayed;
        w[6] = 0;
        w[7] = 1;
        w[8] = 0;
    } else if (t >= HS_ARRAY && t < HS_ARRAY + h->narr && !h->arr[t - HS_ARRAY].n) {   /* (a storage buffer's words) */
        hs_put3(h, &h->glob, 29, id = h->bound++, hs_type(h, HS_UINT));
        hs_put4(h, &h->deco, 71, id, 6, 4);   /* ArrayStride */
    } else if (t >= HS_ARRAY && t < HS_ARRAY + h->narr) {
        uint32_t of = hs_type(h, h->arr[t - HS_ARRAY].elem), n = hs_constant(h, HS_UINT, h->arr[t - HS_ARRAY].n);
        hs_put4(h, &h->glob, 28, id = h->bound++, of, n);
        if (h->arr[t - HS_ARRAY].elem != HS_UINT) hs_put4(h, &h->deco, 71, id, 6, 16);   /* ArrayStride (not a function's own words) */
    } else if (t >= HS_STRUCT && t < HS_STRUCT + h->nst) {
        HsStruct *s = &h->st[t - HS_STRUCT];
        uint32_t m[HS_MEMBERS];
        for (uint32_t i = 0; i < s->n; i++) m[i] = hs_type(h, s->m[i].type);
        w = hs_put(h, &h->glob, 30, 2 + s->n);
        w[1] = id = h->bound++;
        memcpy(w + 2, m, s->n * 4);
    } else hs_no(h, "a type");
    return h->tid[t] = id;
}
static uint32_t hs_pointer(Hs *h, uint32_t t, uint32_t storage) {
    if (!h->ptr[t][storage]) {
        uint32_t of = hs_type(h, t);
        hs_put4(h, &h->glob, 32, h->ptr[t][storage] = h->bound++, hs_storage[storage], of);
    }
    return h->ptr[t][storage];
}
static uint32_t *hs_con_find(Hs *h, uint32_t a, uint32_t b, uint32_t c) {   /* its entry: [3] is 0 when new */
    if (h->ncon * 2 >= h->capcon) {
        uint32_t cap = h->capcon ? h->capcon * 2 : 512, *t = (uint32_t *)calloc(cap, 16);
        if (!t) { hs_no(h, "out of memory"); return NULL; }
        for (uint32_t i = 0; i < h->capcon; i++) {
            uint32_t *e = h->con + 4 * i;
            if (!e[3]) continue;
            uint32_t at = ((e[0] * 31 + e[1]) * 0x9E3779B1u ^ e[2] * 0x85EBCA77u) >> 7 & (cap - 1);
            while (t[4 * at + 3]) at = (at + 1) & (cap - 1);
            memcpy(t + 4 * at, e, 16);
        }
        free(h->con);
        h->con = t;
        h->capcon = cap;
    }
    uint32_t at = ((a * 31 + b) * 0x9E3779B1u ^ c * 0x85EBCA77u) >> 7 & (h->capcon - 1);
    for (;; at = (at + 1) & (h->capcon - 1)) {
        uint32_t *e = h->con + 4 * at;
        if (!e[3]) { e[0] = a; e[1] = b; e[2] = c; h->ncon++; return e; }
        if (e[0] == a && e[1] == b && e[2] == c) return e;
    }
}
static uint32_t hs_constant(Hs *h, uint32_t base, uint32_t bits) {
    uint32_t type = hs_type(h, base), *e = hs_con_find(h, base, bits, 0);
    if (!e) return 0;
    if (!e[3]) {
        e[3] = h->bound++;
        if (base == HS_BOOL) hs_put3(h, &h->glob, bits ? 41 : 42, type, e[3]);
        else hs_put4(h, &h->glob, 43, type, e[3], bits);
    }
    return e[3];
}
static uint32_t hs_composite(Hs *h, uint32_t t, const uint32_t *ids, uint32_t n) {   /* (found by its type and a hash of its members, then compared) */
    uint32_t type = hs_type(h, t), x = 0, *e;
    for (uint32_t i = 0; i < n; i++) x = x * 0x01000193u + ids[i] + 1;
    for (uint32_t k = 0;; k++) {
        if (!(e = hs_con_find(h, 0x100 + t, x, k))) return 0;
        if (!e[3]) break;
        size_t i = 0;   /* e[3]: where it is in glob, + 1 */
        while (i < n && h->glob.w[e[3] - 1 + 3 + i] == ids[i]) i++;
        if (i == n) return h->glob.w[e[3] - 1 + 2];
    }
    e[3] = (uint32_t)h->glob.n + 1;
    uint32_t id = h->bound++, *w = hs_put(h, &h->glob, 44, 3 + n);
    w[1] = type;
    w[2] = id;
    memcpy(w + 3, ids, n * 4);
    return id;
}

/* ---- instructions ---- */
static uint32_t hs_op(Hs *h, uint32_t op, uint32_t type_id, const uint32_t *x, uint32_t n) {
    uint32_t id = h->bound++;
    if (h->dead) return id;
    uint32_t *w = hs_put(h, &h->body, op, 3 + n);
    w[1] = type_id;
    w[2] = id;
    for (uint32_t i = 0; i < n; i++) w[3 + i] = x[i];
    return id;
}
static uint32_t hs_op1(Hs *h, uint32_t op, uint32_t t, uint32_t a) { return hs_op(h, op, hs_type(h, t), &a, 1); }
static uint32_t hs_op2(Hs *h, uint32_t op, uint32_t t, uint32_t a, uint32_t b) { uint32_t x[] = {a, b}; return hs_op(h, op, hs_type(h, t), x, 2); }
static uint32_t hs_op3(Hs *h, uint32_t op, uint32_t t, uint32_t a, uint32_t b, uint32_t c) { uint32_t x[] = {a, b, c}; return hs_op(h, op, hs_type(h, t), x, 3); }
static uint32_t hs_ext(Hs *h, uint32_t inst, uint32_t t, const uint32_t *a, uint32_t n) {
    uint32_t x[5] = {h->glsl, inst};
    memcpy(x + 2, a, n * 4);
    return hs_op(h, 12, hs_type(h, t), x, n + 2);
}
static void hs_label(Hs *h, uint32_t id) { hs_put2(h, &h->body, 248, id); }
static void hs_branch(Hs *h, uint32_t to) { if (!h->dead) hs_put2(h, &h->body, 249, to); }
static uint32_t hs_local(Hs *h, uint32_t t) {   /* a new variable of the function */
    uint32_t p = hs_pointer(h, t, HS_PTR_FUNCTION), id = h->bound++;
    hs_put4(h, &h->vars, 59, p, id, 7);
    return id;
}

/* ---- values ---- */
static uint32_t hs_float_bits(double d) { float f = (float)d; uint32_t u; memcpy(&u, &f, 4); return u; }
static double hs_bits_float(uint32_t u) { float f; memcpy(&f, &u, 4); return f; }

static uint32_t hs_const_id(Hs *h, const HsVal *v) {
    uint32_t ids[4], n = HS_N(v->t), base = HS_BASE(v->t);
    for (uint32_t i = 0; i < n; i++) ids[i] = hs_constant(h, base, base == HS_FLOAT ? hs_float_bits(v->c[i].d) : v->c[i].u);
    return n == 1 ? ids[0] : hs_composite(h, v->t, ids, n);
}
static uint32_t hs_chain(Hs *h, const HsVal *v) {   /* where a place is */
    if (!v->nidx) return v->id;
    uint32_t x[5] = {v->id};
    memcpy(x + 1, v->idx, v->nidx * 4u);
    return hs_op(h, 65, hs_pointer(h, v->whole, v->storage), x, v->nidx + 1u);
}
static uint32_t hs_shuffle(Hs *h, uint32_t t, uint32_t from, const uint8_t *swz) {
    uint32_t x[6] = {from, from}, n = HS_N(t);
    for (uint32_t i = 0; i < n; i++) x[2 + i] = swz[i];
    return hs_op(h, 79, hs_type(h, t), x, 2 + n);
}
static uint32_t hs_id(Hs *h, HsVal *v) {   /* the value, loaded */
    switch (v->k) {
    case HS_V_ID: return v->id;
    case HS_V_CONST: return hs_const_id(h, v);
    case HS_V_PLACE: {
        uint32_t at = hs_chain(h, v), id = hs_op1(h, 61, v->whole, at);
        if (v->nswz) id = hs_shuffle(h, v->t, id, v->swz);
        v->k = HS_V_ID;
        v->id = id;
        v->nidx = v->nswz = 0;
        return id;
    }
    }
    hs_no(h, "not a value");
    return 0;
}
static HsVal hs_made(uint32_t t, uint32_t id) { HsVal v; memset(&v, 0, sizeof v); v.k = HS_V_ID; v.t = (uint8_t)t; v.id = id; return v; }
static uint32_t hs_smear(Hs *h, uint32_t t, uint32_t id) { uint32_t x[] = {id, id, id, id}; return hs_op(h, 80, hs_type(h, t), x, HS_N(t)); }

static void hs_const_base(HsVal *v, uint32_t to) {   /* a constant's components as another type */
    uint32_t from = HS_BASE(v->t), n = HS_N(v->t);
    for (uint32_t i = 0; i < n && from != to; i++) {
        double d = from == HS_FLOAT ? v->c[i].d : from == HS_INT ? (double)(int32_t)v->c[i].u : (double)v->c[i].u;
        if (to == HS_FLOAT) v->c[i].d = d;
        else if (to == HS_BOOL) v->c[i].u = d != 0;
        else if (from == HS_FLOAT) v->c[i].u = to == HS_INT ? (uint32_t)(int32_t)d : (uint32_t)d;
    }
    v->t = (uint8_t)HS_VEC(to, n);
}
/* v as type t: the conversion's instruction where there is one. */
static void hs_convert(Hs *h, HsVal *v, uint32_t t) {
    if (v->t == t) return;
    if (!HS_IS_VALUE(v->t) || !HS_IS_VALUE(t)) { hs_no(h, "a conversion of a struct"); return; }
    uint32_t from = HS_BASE(v->t), to = HS_BASE(t), n = HS_N(v->t);
    if (v->k == HS_V_CONST) {
        if (from == HS_FLOAT && to != HS_BOOL)
            for (uint32_t i = 0; i < n; i++) if (!(v->c[i].d > -2147483649.0 && v->c[i].d < (to == HS_INT ? 2147483648.0 : 4294967296.0)) && to != HS_FLOAT) { hs_no(h, "a constant out of range"); return; }
        hs_const_base(v, to);
        if (n == 1) for (uint32_t i = 1; i < 4; i++) v->c[i] = v->c[0];
        else if (HS_N(t) != n) { hs_no(h, "a vector's size"); return; }
        v->t = (uint8_t)t;
        return;
    }
    uint32_t id = hs_id(h, v);
    if (from != to) {
        uint32_t m = HS_VEC(to, n);
        if (to == HS_BOOL) {
            HsVal z = {HS_V_CONST, v->t};
            id = hs_op2(h, from == HS_FLOAT ? 183 : 171, m, id, hs_const_id(h, &z));
        } else if (from == HS_BOOL) {
            HsVal z = {HS_V_CONST, (uint8_t)m}, one = z;
            for (uint32_t i = 0; i < n; i++) { if (to == HS_FLOAT) one.c[i].d = 1; else one.c[i].u = 1; }
            uint32_t yes = hs_const_id(h, &one);
            id = hs_op3(h, 169, m, id, yes, hs_const_id(h, &z));
        } else id = hs_op1(h, to == HS_FLOAT ? (from == HS_INT ? 111 : 112) : from == HS_FLOAT ? (to == HS_INT ? 110 : 109) : 124, m, id);
    }
    if (HS_N(t) != n) {
        if (n != 1) { hs_no(h, "a vector's size"); return; }
        id = hs_smear(h, t, id);
    }
    *v = hs_made(t, id);
}
static void hs_bitcast(Hs *h, HsVal *v, uint32_t to) {   /* asfloat, asuint, asint: asu_ and asi_ of any type */
    uint32_t from = HS_BASE(v->t), n = HS_N(v->t), t = HS_VEC(to, n);
    if (!HS_IS_VALUE(v->t) || from == HS_BOOL) { hs_no(h, "a bitcast"); return; }
    if (from == to) { hs_id(h, v); return; }
    if (v->k == HS_V_CONST) {   /* (asfloat) */
        for (uint32_t i = 0; i < n; i++) v->c[i].d = hs_bits_float(v->c[i].u);
        v->t = (uint8_t)t;
        return;
    }
    uint32_t id = hs_id(h, v);
    *v = hs_made(t, hs_op1(h, 124, t, id));
}
static void hs_store(Hs *h, HsVal *to, HsVal *v) {
    if (to->k != HS_V_PLACE || to->nswz || (to->storage != HS_PTR_FUNCTION && (to->storage != HS_PTR_STORAGE || to->t != HS_UINT))) { hs_no(h, "a store"); return; }
    hs_convert(h, v, to->t);
    uint32_t id = hs_id(h, v), at = hs_chain(h, to);
    if (!h->dead) hs_put3(h, &h->body, 62, at, id);
}

/* ---- expressions ---------------------------------------------------------------------------------------- */

static HsVal hs_expr(Hs *h);
static HsVal hs_unary(Hs *h);

static HsVal hs_number_const(uint32_t t, uint32_t u) { HsVal v; memset(&v, 0, sizeof v); v.k = HS_V_CONST; v.t = (uint8_t)t; v.c[0].u = u; return v; }

static HsVal hs_binary_op(Hs *h, uint32_t op, HsVal *a, HsVal *b) {
    int shift = op == HS_2('<', '<') || op == HS_2('>', '>'), logic = op == HS_2('&', '&') || op == HS_2('|', '|');
    int compare = op == '<' || op == '>' || op == HS_2('<', '=') || op == HS_2('>', '=') || op == HS_2('=', '=') || op == HS_2('!', '=');
    HsVal none;
    memset(&none, 0, sizeof none);
    if (!HS_IS_VALUE(a->t) || !HS_IS_VALUE(b->t)) { hs_no(h, "an operand"); return none; }
    uint32_t na = HS_N(a->t), nb = HS_N(b->t), n = na > nb ? na : nb, ba = HS_BASE(a->t), bb = HS_BASE(b->t), base = ba > bb ? ba : bb;
    if (na != nb && na != 1 && nb != 1) { hs_no(h, "a vector's size"); return none; }
    if (logic) base = HS_BOOL;
    if (shift) { if (ba == HS_BOOL || ba == HS_FLOAT || bb == HS_BOOL || bb == HS_FLOAT) { hs_no(h, "a shift"); return none; } }
    else {
        if (base == HS_BOOL && !logic) { hs_no(h, "arithmetic of bools"); return none; }
        if (ba != base && a->k != HS_V_CONST && !logic) { hs_no(h, "a mixed operation"); return none; }   /* (glslang converts it before it reads b) */
        hs_convert(h, a, HS_VEC(base, na));
        hs_convert(h, b, HS_VEC(base, nb));
    }
    uint32_t t = HS_VEC(shift ? ba : compare ? HS_BOOL : base, n);
    if (a->k == HS_V_CONST && b->k == HS_V_CONST) {
        HsVal v = {HS_V_CONST, (uint8_t)t};
        for (uint32_t i = 0; i < n; i++) {
            uint32_t x = a->c[na == 1 ? 0 : i].u, y = b->c[nb == 1 ? 0 : i].u, r = 0;
            double p = a->c[na == 1 ? 0 : i].d, q = b->c[nb == 1 ? 0 : i].d;
            int32_t sx = (int32_t)x, sy = (int32_t)y;
            int f = base == HS_FLOAT, s = base == HS_INT;
            switch (op) {
            case '+': if (f) v.c[i].d = p + q; else r = x + y; break;
            case '-': if (f) v.c[i].d = p - q; else r = x - y; break;
            case '*': if (f) v.c[i].d = p * q; else r = x * y; break;
            case '/': if (f) v.c[i].d = p / q; else if (!y || (s && sy == -1)) hs_no(h, "a division by a constant"); else r = s ? (uint32_t)(sx / sy) : x / y; break;
            case '&': r = x & y; break;
            case '|': r = x | y; break;
            case '^': r = x ^ y; break;
            case HS_2('<', '<'): r = y < 32 ? x << y : 0; break;
            case HS_2('>', '>'): r = ba == HS_INT ? (uint32_t)(sx >> (y < 32 ? y : 31)) : y < 32 ? x >> y : 0; break;
            case HS_2('&', '&'): r = x && y; break;
            case HS_2('|', '|'): r = x || y; break;
            case '<': r = f ? p < q : s ? sx < sy : x < y; break;
            case '>': r = f ? p > q : s ? sx > sy : x > y; break;
            case HS_2('<', '='): r = f ? p <= q : s ? sx <= sy : x <= y; break;
            case HS_2('>', '='): r = f ? p >= q : s ? sx >= sy : x >= y; break;
            case HS_2('=', '='): r = f ? p == q : x == y; break;
            case HS_2('!', '='): r = f ? p != q : x != y; break;
            default: hs_no(h, "an operation on constants");
            }
            if (shift && y >= 32) hs_no(h, "a long shift");
            if (f && (op == '&' || op == '|' || op == '^')) hs_no(h, "bits of a float");
            if (!(f && !compare)) v.c[i].u = r;
        }
        return v;
    }
    if ((op == '&' || op == '|' || op == '^') && na != nb) {   /* (as glslang: a constant for each component there, not a vector made of one) */
        if (a->k == HS_V_CONST) hs_convert(h, a, HS_VEC(HS_BASE(a->t), na = n));
        if (b->k == HS_V_CONST) hs_convert(h, b, HS_VEC(HS_BASE(b->t), nb = n));
    }
    uint32_t x = hs_id(h, a), y = hs_id(h, b);
    if (op == '*' && base == HS_FLOAT && na != nb) return hs_made(t, na == 1 ? hs_op2(h, 142, t, y, x) : hs_op2(h, 142, t, x, y));
    if (na < n) x = hs_smear(h, HS_VEC(HS_BASE(a->t), n), x);
    if (nb < n) y = hs_smear(h, HS_VEC(HS_BASE(b->t), n), y);
    uint32_t f = base == HS_FLOAT, s = base == HS_INT, code = 0;
    switch (op) {
    case '+': code = f ? 129 : 128; break;
    case '-': code = f ? 131 : 130; break;
    case '*': code = f ? 133 : 132; break;
    case '/': code = f ? 136 : s ? 135 : 134; break;
    case '%': code = f || s ? 0 : 137; break;
    case '&': code = f ? 0 : 199; break;
    case '|': code = f ? 0 : 197; break;
    case '^': code = f ? 0 : 198; break;
    case HS_2('<', '<'): code = 196; break;
    case HS_2('>', '>'): code = ba == HS_INT ? 195 : 194; break;
    case HS_2('&', '&'): code = 167; break;
    case HS_2('|', '|'): code = 166; break;
    case '<': code = f ? 184 : s ? 177 : 176; break;
    case '>': code = f ? 186 : s ? 173 : 172; break;
    case HS_2('<', '='): code = f ? 188 : s ? 179 : 178; break;
    case HS_2('>', '='): code = f ? 190 : s ? 175 : 174; break;
    case HS_2('=', '='): code = f ? 180 : 170; break;
    case HS_2('!', '='): code = f ? 183 : 171; break;
    }
    if (!code || (n > 1 && (op == HS_2('=', '=') || op == HS_2('!', '=')))) { hs_no(h, "an operation"); return none; }
    return hs_made(t, hs_op2(h, code, t, x, y));
}

static void hs_call_args(Hs *h, HsVal *a, uint32_t *n, uint32_t max, int load) {   /* (the parenthesis open; load: at once, a variable too) */
    *n = 0;
    if (hs_eat(h, ')')) return;
    do {
        if (*n == max) { hs_no(h, "many arguments"); return; }
        a[*n] = hs_expr(h);
        if (load && a[*n].k == HS_V_PLACE) hs_id(h, &a[*n]);
        ++*n;
    } while (hs_eat(h, ','));
    hs_need(h, ')');
}
static HsVal hs_make(Hs *h, uint32_t t) {   /* type(...), the parenthesis open */
    HsVal a[4], v;
    uint32_t n, total = 0, constant = 1, base = HS_BASE(t);
    memset(&v, 0, sizeof v);
    hs_call_args(h, a, &n, 4, 1);
    for (uint32_t i = 0; i < n; i++) {
        if (!HS_IS_VALUE(a[i].t)) { hs_no(h, "a constructor's argument"); return v; }
        total += HS_N(a[i].t);
        constant &= a[i].k == HS_V_CONST;
        if (HS_BASE(a[i].t) != base && a[i].k != HS_V_CONST && n > 1) { hs_no(h, "a constructor's conversion"); return v; }
        if (HS_BASE(a[i].t) != base) hs_convert(h, &a[i], HS_VEC(base, HS_N(a[i].t)));
    }
    if (n == 1 && total == HS_N(t)) return a[0];
    if (total != HS_N(t)) { hs_no(h, "a constructor's size"); return v; }
    v.t = (uint8_t)t;
    if (constant) {
        v.k = HS_V_CONST;
        for (uint32_t i = 0, k = 0; i < n; i++) for (uint32_t c = 0; c < HS_N(a[i].t); c++) v.c[k++] = a[i].c[c];
        return v;
    }
    uint32_t x[4], k = 0;
    for (uint32_t i = 0; i < n; i++) {
        uint32_t id = hs_id(h, &a[i]), m = HS_N(a[i].t);
        for (uint32_t c = 0; c < m; c++) x[k++] = m == 1 ? id : hs_op2(h, 81, base, id, c);
    }
    return hs_made(t, hs_op(h, 80, hs_type(h, t), x, k));
}

static uint32_t hs_parse_type(Hs *h);

/* The type of a function: one for each signature (a module may not declare the same one twice). */
static uint32_t hs_fn_type(Hs *h, uint32_t ret, const uint32_t *params, uint32_t n) {
    for (size_t i = 0; i < h->glob.n; i += h->glob.w[i] >> 16) {
        const uint32_t *w = h->glob.w + i;
        if (w[0] == ((3 + n) << 16 | 33) && w[2] == ret && !memcmp(w + 3, params, n * 4)) return w[1];
    }
    uint32_t id = h->bound++, *w = hs_put(h, &h->glob, 33, 3 + n);
    w[1] = id;
    w[2] = ret;
    memcpy(w + 3, params, n * 4);
    return id;
}
static void hs_params(Hs *h, HsFunc *f) {   /* the parameters' types, for its callers */
    uint32_t back = h->p;
    h->p = f->tok;
    f->nparams = 0;
    if (!hs_is(h, ')'))
        do {
            if (f->nparams == 8) { hs_no(h, "many parameters"); return; }
            f->param[f->nparams++] = (uint8_t)hs_parse_type(h);
            hs_name(h);
            if (hs_eat(h, ':')) hs_name(h);
        } while (hs_eat(h, ','));
    if (h->why) return;
    h->p = back;
    uint32_t x[10], ret = hs_type(h, f->ret);
    for (uint32_t i = 0; i < f->nparams; i++) x[i] = hs_pointer(h, f->param[i], HS_PTR_FUNCTION);
    f->type_id = hs_fn_type(h, ret, x, f->nparams);
    f->id = h->bound++;
    if (h->nqueue < sizeof h->queue / sizeof *h->queue) h->queue[h->nqueue++] = (uint32_t)(f - h->fn);
}
static uint32_t hs_first_param(Hs *h, const HsFunc *f) {   /* (0: none) */
    uint32_t back = h->p, t;
    h->p = f->tok;
    t = hs_is(h, ')') ? 0 : hs_parse_type(h);
    h->p = back;
    return t;
}
static HsVal hs_call(Hs *h, HsFunc *f) {   /* the parenthesis open */
    HsVal a[8], none;
    uint32_t n, x[9];
    memset(&none, 0, sizeof none);
    if (!f->same && !f->asked) { f->asked = 1; hs_params(h, f); }
    hs_call_args(h, a, &n, 8, 0);   /* (each loaded as it is handed over, after all of them: as glslang) */
    if (h->why) return none;
    if (f->same) {   /* (gpu_shader.c's tld_: told apart by the first parameter's type alone) */
        if (!n) { hs_no(h, "a call's arguments"); return none; }
        while (hs_first_param(h, f) != a[0].t) {
            if (!f->same) { hs_no(h, "an argument's type"); return none; }
            f = &h->fn[f->same - 1];
        }
        if (!f->asked) { f->asked = 1; hs_params(h, f); }
        if (h->why) return none;
    }
    if (n != f->nparams) { hs_no(h, "a call's arguments"); return none; }
    x[0] = f->id;
    for (uint32_t i = 0; i < n; i++) {
        if (a[i].t != f->param[i] && a[i].k != HS_V_CONST) { hs_no(h, "an argument's type"); return none; }
        hs_convert(h, &a[i], f->param[i]);
    }
    for (uint32_t i = 0; i < n; i++) {
        uint32_t id = hs_id(h, &a[i]);
        x[1 + i] = hs_local(h, f->param[i]);
        if (!h->dead) hs_put3(h, &h->body, 62, x[1 + i], id);
    }
    uint32_t id = hs_op(h, 57, hs_type(h, f->ret), x, n + 1);
    return f->ret == HS_VOID ? none : hs_made(f->ret, id);   /* (none: only as a statement) */
}

static HsVal hs_intrinsic(Hs *h, uint32_t word) {   /* the parenthesis open */
    HsVal a[4], none;
    uint32_t n, x[4], want = 1;
    memset(&none, 0, sizeof none);
    hs_call_args(h, a, &n, 4, 1);
    if (h->why) return none;
    if (n && !HS_IS_VALUE(a[0].t)) { hs_no(h, "an argument"); return none; }
    uint32_t t = a[0].t, base = HS_BASE(t), inst = 0, op = 0;
    switch (word) {
    case HS_W_asfloat: case HS_W_asuint: case HS_W_asint: case HS_W_asu_: case HS_W_asi_:
        if (n != 1) { hs_no(h, "a bitcast's arguments"); return none; }
        if ((word == HS_W_asuint || word == HS_W_asint) && a[0].k == HS_V_CONST) { hs_no(h, "asuint of a constant"); return none; }   /* (glslang folds it wrong: gpu_shader.c never writes it) */
        if (word == HS_W_asu_ || word == HS_W_asi_) a[0] = hs_made(t, hs_id(h, &a[0]));   /* (functions to glslang: a constant is one no more) */
        hs_bitcast(h, &a[0], word == HS_W_asfloat ? HS_FLOAT : word == HS_W_asuint || word == HS_W_asu_ ? HS_UINT : HS_INT);
        return a[0];
    case HS_W_mad: want = 3; inst = 50; break;
    case HS_W_saturate: {
        HsVal z = {HS_V_CONST, HS_FLOAT}, one = z;
        if (t != HS_FLOAT || n != 1) { hs_no(h, "saturate"); return none; }
        one.c[0].d = 1;
        x[0] = hs_id(h, &a[0]);
        x[1] = hs_const_id(h, &z);
        x[2] = hs_const_id(h, &one);
        return hs_made(t, hs_ext(h, 43, t, x, 3));
    }
    case HS_W_min: want = 2; inst = base == HS_FLOAT ? 37 : base == HS_UINT ? 38 : 39; break;
    case HS_W_max: want = 2; inst = base == HS_FLOAT ? 40 : base == HS_UINT ? 41 : 42; break;
    case HS_W_clamp: want = 3; inst = base == HS_FLOAT ? 43 : base == HS_UINT ? 44 : 45; break;
    case HS_W_abs: inst = base == HS_FLOAT ? 4 : base == HS_INT ? 5 : 0; break;
    case HS_W_floor: inst = 8; break;
    case HS_W_ceil: inst = 9; break;
    case HS_W_trunc: inst = 3; break;
    case HS_W_round: inst = 2; break;
    case HS_W_frac: inst = 10; break;
    case HS_W_sqrt: inst = 31; break;
    case HS_W_rsqrt: inst = 32; break;
    case HS_W_exp2: inst = 29; break;
    case HS_W_log2: inst = 30; break;
    case HS_W_sin: inst = 13; break;
    case HS_W_cos: inst = 14; break;
    case HS_W_ddx: op = 207; break;
    case HS_W_ddy: op = 208; break;
    case HS_W_dot: want = 2; op = 148; break;
    case HS_W_isnan: op = 156; break;
    case HS_W_f16tof32: {
        if (n != 1 || base != HS_UINT) { hs_no(h, "f16tof32"); return none; }
        uint32_t m = HS_N(t), id = hs_id(h, &a[0]), out[4];
        for (uint32_t i = 0; i < m; i++) {
            uint32_t one = m == 1 ? id : hs_op2(h, 81, HS_UINT, id, i), both = hs_ext(h, 62, HS_VEC(HS_FLOAT, 2), &one, 1);
            out[i] = hs_op2(h, 81, HS_FLOAT, both, 0);
        }
        return hs_made(HS_VEC(HS_FLOAT, m), m == 1 ? out[0] : hs_op(h, 80, hs_type(h, HS_VEC(HS_FLOAT, m)), out, m));
    }
    }
    if (word == HS_W_f32tof16) {   /* (every card's but AMD's, whose text has a function of its own: SSBU_EXACT_F16) */
        if (n != 1 || base != HS_FLOAT) { hs_no(h, "f32tof16"); return none; }
        uint32_t m = HS_N(t), id = hs_id(h, &a[0]), out[4];
        for (uint32_t i = 0; i < m; i++) {
            uint32_t two[] = {m == 1 ? id : hs_op2(h, 81, HS_FLOAT, id, i), hs_constant(h, HS_FLOAT, 0)}, both = hs_op(h, 80, hs_type(h, HS_VEC(HS_FLOAT, 2)), two, 2);
            out[i] = hs_ext(h, 58, HS_UINT, &both, 1);
        }
        return hs_made(HS_VEC(HS_UINT, m), m == 1 ? out[0] : hs_op(h, 80, hs_type(h, HS_VEC(HS_UINT, m)), out, m));
    }
    if (n != want || (!inst && !op)) { hs_no(h, "an intrinsic"); return none; }
    if (base != HS_FLOAT && word != HS_W_min && word != HS_W_max && word != HS_W_clamp && word != HS_W_abs) { hs_no(h, "an intrinsic's type"); return none; }
    for (uint32_t i = 0; i < n; i++) {
        if (a[i].t != t && (a[i].k != HS_V_CONST || HS_N(a[i].t) != HS_N(t))) { hs_no(h, "an intrinsic's operands"); return none; }
        hs_convert(h, &a[i], t);
    }
    for (uint32_t i = 0; i < n; i++) x[i] = hs_id(h, &a[i]);
    if (word == HS_W_dot) return HS_N(t) > 1 ? hs_made(HS_FLOAT, hs_op(h, op, hs_type(h, HS_FLOAT), x, 2)) : (hs_no(h, "dot of scalars"), none);
    if (op) return hs_made(word == HS_W_isnan ? HS_VEC(HS_BOOL, HS_N(t)) : t, hs_op(h, op, hs_type(h, word == HS_W_isnan ? HS_VEC(HS_BOOL, HS_N(t)) : t), x, 1));
    return hs_made(t, hs_ext(h, inst, t, x, n));
}

/* A texture, sampler or buffer: loaded. Declared in the module when first used, as in glslang's. */
static uint32_t hs_object(Hs *h, HsBind *b) {
    uint32_t p = hs_pointer(h, b->type, HS_PTR_CONSTANT);
    if (!b->id) {
        b->id = h->bound++;
        hs_put4(h, &h->glob, 59, p, b->id, 0);
        hs_put4(h, &h->deco, 71, b->id, 33, b->a + (b->type == HS_SAMPLER ? 160 : 32));   /* gpu_spirv.h's SPIRV_BINDING_* */
        hs_put4(h, &h->deco, 71, b->id, 34, h->set);
        if (b->type == HS_BUFFER) h->cap_buffer = 1;
    }
    return hs_op1(h, 61, b->type, b->id);
}
static uint32_t hs_sampled(Hs *h, uint32_t t) {
    if (!h->sampled[t]) { uint32_t of = hs_type(h, t); hs_put3(h, &h->glob, 27, h->sampled[t] = h->bound++, of); }
    return h->sampled[t];
}
static HsVal hs_place(uint32_t t, uint32_t id, uint32_t storage) {
    HsVal v;
    memset(&v, 0, sizeof v);
    v.k = HS_V_PLACE;
    v.t = v.whole = (uint8_t)t;
    v.id = id;
    v.storage = (uint8_t)storage;
    return v;
}
static HsVal hs_variable(Hs *h, HsBind *b) {
    if (!b->id) b->id = hs_local(h, b->type);   /* (made where first named, as glslang's) */
    HsVal v = hs_place(b->type, b->id, b->storage);
    if (b->storage == HS_PTR_UNIFORM || b->storage == HS_PTR_STORAGE) { v.nidx = 1; v.idx[0] = hs_constant(h, HS_INT, 0); }   /* `params`, the block's one member */
    return v;
}
static HsVal hs_texture_call(Hs *h, HsBind *b) {   /* tex.Method(...), at its name */
    uint32_t word = hs_word(h, 0), t = b->type;
    HsVal none, c;
    memset(&none, 0, sizeof none);
    h->p++;
    hs_need(h, '(');
    if (t < HS_TEXTURE || t >= HS_TEXTURE + h->ntex) { hs_no(h, "a method"); return none; }
    uint32_t coords = (h->tex[t - HS_TEXTURE].dim == 1 ? 2u : 3u) + h->tex[t - HS_TEXTURE].arrayed;
    if (word == HS_W_GetDimensions) {
        HsVal lod = hs_expr(h);
        if (coords != 2 && h->tex[t - HS_TEXTURE].dim != 3) { hs_no(h, "GetDimensions"); return none; }
        uint32_t two = HS_VEC(HS_UINT, 2), image = hs_object(h, b);
        hs_convert(h, &lod, HS_UINT);
        HsVal size = hs_made(two, hs_op2(h, 103, two, image, hs_id(h, &lod))), tmp = hs_place(two, hs_local(h, two), HS_PTR_FUNCTION);
        hs_store(h, &tmp, &size);
        h->cap_query = 1;
        for (uint32_t i = 0; i < 3; i++) {
            hs_need(h, ',');
            uint32_t sym = hs_name(h);
            HsBind *to = h->why ? NULL : hs_bound(h, sym);
            if (!to || to->kind != HS_B_VAR || to->type != HS_FLOAT) { hs_no(h, "GetDimensions' results"); return none; }
            HsVal from;
            if (i < 2) { from = hs_place(HS_UINT, tmp.id, HS_PTR_FUNCTION); from.nidx = 1; from.idx[0] = hs_constant(h, HS_UINT, i); }
            else from = hs_made(HS_UINT, hs_op1(h, 106, HS_UINT, hs_object(h, b)));
            HsVal place = hs_variable(h, to);
            hs_convert(h, &from, HS_FLOAT);
            hs_store(h, &place, &from);
        }
        hs_need(h, ')');
        return none;
    }
    uint32_t image = hs_object(h, b), sym = hs_name(h);
    HsBind *s = h->why ? NULL : hs_bound(h, sym);
    if (!s || s->kind != HS_B_TEXTURE || s->type != HS_SAMPLER) { hs_no(h, "a sampler missing"); return none; }
    uint32_t x[5], sampler = hs_object(h, s), both[] = {image, sampler}, f4 = HS_VEC(HS_FLOAT, 4);
    x[0] = hs_op(h, 86, hs_sampled(h, t), both, 2);
    hs_need(h, ',');
    c = hs_expr(h);
    if (c.t != HS_VEC(HS_FLOAT, coords)) { hs_no(h, "a texture's coordinates"); return none; }
    x[1] = hs_id(h, &c);
    HsVal v = none;
    if (word == HS_W_Sample) v = hs_made(f4, hs_op(h, 87, hs_type(h, f4), x, 2));
    else if (word == HS_W_SampleLevel || word == HS_W_SampleBias) {
        hs_need(h, ',');
        c = hs_expr(h);
        if (c.k == HS_V_CONST) hs_convert(h, &c, HS_FLOAT);
        if (c.t != HS_FLOAT) { hs_no(h, "a level of detail"); return none; }
        x[3] = hs_id(h, &c);
        x[2] = word == HS_W_SampleBias ? 1 : 2;
        v = hs_made(f4, hs_op(h, word == HS_W_SampleBias ? 87 : 88, hs_type(h, f4), x, 4));
    } else if (word >= HS_W_GatherRed && word <= HS_W_GatherAlpha) {
        uint32_t n = 3;
        x[2] = hs_constant(h, HS_INT, word - HS_W_GatherRed);
        if (hs_eat(h, ',')) {   /* the offset: always toff_'s */
            c = hs_expr(h);
            if (c.t != HS_VEC(HS_INT, 2) || c.k == HS_V_CONST) { hs_no(h, "an offset"); return none; }
            x[3] = 16;   /* Offset */
            h->cap_gather = 1;
            x[4] = hs_id(h, &c);
            n = 5;
        }
        v = hs_made(f4, hs_op(h, 96, hs_type(h, f4), x, n));
    } else hs_no(h, "a texture's method");
    hs_need(h, ')');
    return v;
}

static HsVal hs_postfix(Hs *h, HsVal v) {
    for (;;) {
        if (hs_eat(h, '[')) {
            HsVal i = hs_expr(h);
            hs_need(h, ']');
            if (h->why) return v;
            if (v.k != HS_V_PLACE || v.nswz || v.nidx == 4 || (i.t != HS_UINT && i.t != HS_INT)) { hs_no(h, "an index"); return v; }
            if (i.k == HS_V_CONST && HS_IS_VALUE(v.t)) i.t = HS_UINT;   /* (a component, as .x) */
            uint32_t id = hs_id(h, &i);
            if (v.t >= HS_ARRAY && v.t < HS_ARRAY + h->narr) v.t = h->arr[v.t - HS_ARRAY].elem;
            else if (HS_IS_VALUE(v.t) && HS_N(v.t) > 1) v.t = (uint8_t)HS_BASE(v.t);
            else { hs_no(h, "an index"); return v; }
            v.whole = v.t;
            v.idx[v.nidx++] = id;
        } else if (hs_eat(h, '.')) {
            uint32_t sym = hs_name(h);
            if (h->why) return v;
            if (v.t >= HS_STRUCT && v.t < HS_STRUCT + h->nst) {
                HsStruct *s = &h->st[v.t - HS_STRUCT];
                uint32_t i = 0;
                while (i < s->n && s->m[i].sym != sym) i++;
                if (i == s->n || v.k != HS_V_PLACE || v.nidx == 4) { hs_no(h, "a member"); return v; }
                v.idx[v.nidx++] = hs_constant(h, HS_INT, i);
                v.t = v.whole = s->m[i].type;
                continue;
            }
            const char *c = h->sym[sym].s;
            uint32_t n = h->sym[sym].len, have = HS_N(v.t), base = HS_BASE(v.t);
            uint8_t swz[4];
            if (!HS_IS_VALUE(v.t) || have < 2 || n > 4 || v.nswz) { hs_no(h, "a swizzle"); return v; }
            for (uint32_t i = 0; i < n; i++) {
                const char *at = strchr("xyzw", c[i]);
                if (!at || (swz[i] = (uint8_t)(at - "xyzw")) >= have) {
                    swz[i] = (uint8_t)(c[i] == 'w' ? 3 : c[i] - 'x');
                    if (c[i] < 'w' || c[i] > 'z' || swz[i] >= have) { hs_no(h, "a swizzle"); return v; }
                }
            }
            uint32_t t = HS_VEC(base, n);
            if (v.k == HS_V_CONST) {
                HsVal r = v;
                for (uint32_t i = 0; i < n; i++) r.c[i] = v.c[swz[i]];
                r.t = (uint8_t)t;
                v = r;
            } else if (v.k == HS_V_PLACE) {
                if (n == 1) {
                    if (v.nidx == 4) { hs_no(h, "a deep member"); return v; }
                    v.idx[v.nidx++] = hs_constant(h, HS_UINT, swz[0]);
                    v.whole = (uint8_t)t;
                } else { memcpy(v.swz, swz, 4); v.nswz = (uint8_t)n; }
                v.t = (uint8_t)t;
            } else v = hs_made(t, n == 1 ? hs_op2(h, 81, t, hs_id(h, &v), swz[0]) : hs_shuffle(h, t, hs_id(h, &v), swz));
        } else return v;
    }
}

static HsVal hs_primary(Hs *h) {
    HsTok *t = hs_at(h, 0);
    HsVal v;
    memset(&v, 0, sizeof v);
    if (t->k == HS_T_INT) { h->p++; return hs_number_const(t->flag ? HS_UINT : HS_INT, t->v); }
    if (t->k == HS_T_FLOAT) { h->p++; v.k = HS_V_CONST; v.t = HS_FLOAT; v.c[0].d = t->d; return v; }
    if (hs_eat(h, '(')) {
        v = hs_expr(h);
        hs_need(h, ')');
        return hs_postfix(h, v);
    }
    if (t->k != HS_T_NAME) { hs_no(h, "an expression missing"); return v; }
    uint32_t sym = t->v, word = h->sym[sym].word;
    h->p++;
    if (word == HS_W_true || word == HS_W_false) return hs_number_const(HS_BOOL, word == HS_W_true);
    if (word & HS_W_TYPE) { hs_need(h, '('); return hs_postfix(h, hs_make(h, word & 63)); }
    HsBind *b = hs_bound(h, sym);
    if (!b) {
        if (word >= HS_W_asi_ && hs_eat(h, '(')) return hs_postfix(h, hs_intrinsic(h, word));
        hs_no(h, "an unknown name");
        return v;
    }
    if (b->kind == HS_B_VAR) return hs_postfix(h, hs_variable(h, b));
    if (b->kind == HS_B_FUNC) {
        hs_need(h, '(');
        v = hs_call(h, &h->fn[b->a]);
        return v.k == HS_V_NONE ? v : hs_postfix(h, v);
    }
    if (b->kind == HS_B_TEXTURE && b->type == HS_BUFFER && hs_eat(h, '[')) {
        uint32_t image = hs_object(h, b), u4 = HS_VEC(HS_UINT, 4);
        HsVal i = hs_expr(h);
        hs_need(h, ']');
        if (i.t != HS_UINT && i.t != HS_INT) { hs_no(h, "a buffer's index"); return v; }
        uint32_t whole = hs_op2(h, 95, u4, image, hs_id(h, &i));
        return hs_made(HS_UINT, hs_op2(h, 81, HS_UINT, whole, 0));
    }
    if (b->kind == HS_B_TEXTURE && hs_eat(h, '.')) return hs_postfix(h, hs_texture_call(h, b));
    hs_no(h, "a name's use");
    return v;
}

static HsVal hs_unary(Hs *h) {
    HsVal v, none;
    memset(&none, 0, sizeof none);
    if (h->depth > 200) { hs_no(h, "deep"); return none; }
    HsTok *t = hs_at(h, 0);
    if (t->k == HS_T_SIGN && (t->v == '-' || t->v == '!' || t->v == '~')) {
        uint32_t op = t->v;
        h->p++;
        h->depth++;
        v = hs_unary(h);
        h->depth--;
        if (h->why) return none;
        if (!HS_IS_VALUE(v.t)) { hs_no(h, "an operand"); return none; }
        uint32_t base = HS_BASE(v.t), n = HS_N(v.t);
        if (op == '!') hs_convert(h, &v, HS_VEC(HS_BOOL, n));
        else if (base == HS_BOOL || (op == '~' && base == HS_FLOAT)) { hs_no(h, "an operand's type"); return none; }
        if (v.k == HS_V_CONST) {
            for (uint32_t i = 0; i < n; i++) { if (op == '!') v.c[i].u = !v.c[i].u; else if (op == '~') v.c[i].u = ~v.c[i].u; else if (base == HS_FLOAT) v.c[i].d = -v.c[i].d; else v.c[i].u = 0u - v.c[i].u; }
            return v;
        }
        uint32_t id = hs_id(h, &v);
        return hs_made(v.t, hs_op1(h, op == '!' ? 168 : op == '~' ? 200 : base == HS_FLOAT ? 127 : 126, v.t, id));
    }
    if (hs_is(h, '(') && hs_at(h, 1)->k == HS_T_NAME && hs_at(h, 2)->k == HS_T_SIGN && hs_at(h, 2)->v == ')') {   /* a cast */
        uint32_t sym = hs_at(h, 1)->v, word = h->sym[sym].word;
        HsBind *b = hs_bound(h, sym);
        if (word & HS_W_TYPE) {
            h->p += 3;
            h->depth++;
            v = hs_unary(h);
            h->depth--;
            if (h->why) return none;
            hs_convert(h, &v, word & 63);
            return v;
        }
        if (b && b->kind == HS_B_STRUCT) {   /* (VSOut)0 */
            HsStruct *s = &h->st[b->type - HS_STRUCT];
            uint32_t m[HS_MEMBERS];
            h->p += 3;
            if (hs_number(h)) hs_no(h, "a struct of a number");
            for (uint32_t i = 0; i < s->n && !h->why; i++) { HsVal z = {HS_V_CONST, s->m[i].type}; if (!HS_IS_VALUE(z.t)) hs_no(h, "a struct's member"); else m[i] = hs_const_id(h, &z); }
            return h->why ? none : hs_made(b->type, hs_composite(h, b->type, m, s->n));
        }
    }
    return hs_primary(h);
}
static int hs_rank(uint32_t op) {
    switch (op) {
    case '*': case '/': case '%': return 10;
    case '+': case '-': return 9;
    case HS_2('<', '<'): case HS_2('>', '>'): return 8;
    case '<': case '>': case HS_2('<', '='): case HS_2('>', '='): return 7;
    case HS_2('=', '='): case HS_2('!', '='): return 6;
    case '&': return 5;
    case '^': return 4;
    case '|': return 3;
    case HS_2('&', '&'): return 2;
    case HS_2('|', '|'): return 1;
    }
    return 0;
}
static HsVal hs_binary(Hs *h, int least) {
    HsVal a = hs_unary(h);
    for (;;) {
        HsTok *t = hs_at(h, 0);
        int rank = t->k == HS_T_SIGN ? hs_rank(t->v) : 0;
        if (!rank || rank < least) return a;
        uint32_t op = t->v;
        h->p++;
        if (a.k == HS_V_PLACE) hs_id(h, &a);   /* (a is read before b) */
        if (++h->depth > 200) { hs_no(h, "deep"); return a; }
        HsVal b = hs_binary(h, rank + 1);
        h->depth--;
        if (b.k == HS_V_PLACE) hs_id(h, &b);
        if (h->why) return a;
        a = hs_binary_op(h, op, &a, &b);
    }
}
static HsVal hs_expr(Hs *h) {   /* with ?:, whose two values are both calculated */
    HsVal c = hs_binary(h, 1);
    if (!hs_eat(h, '?')) return c;
    if (!HS_IS_VALUE(c.t)) { hs_no(h, "a condition"); return c; }
    hs_convert(h, &c, HS_VEC(HS_BOOL, HS_N(c.t)));
    if (c.k == HS_V_PLACE) hs_id(h, &c);
    if (++h->depth > 200) { hs_no(h, "deep"); return c; }
    HsVal a = hs_expr(h);
    if (a.k == HS_V_PLACE) hs_id(h, &a);
    hs_need(h, ':');
    HsVal b = hs_expr(h);
    if (b.k == HS_V_PLACE) hs_id(h, &b);
    h->depth--;
    if (h->why) return c;
    if (a.t != b.t) {
        if (!HS_IS_VALUE(a.t) || !HS_IS_VALUE(b.t) || HS_N(a.t) != HS_N(b.t) || (a.k != HS_V_CONST && HS_BASE(a.t) < HS_BASE(b.t))) { hs_no(h, "a choice's types"); return c; }
        if (HS_BASE(a.t) < HS_BASE(b.t)) hs_convert(h, &a, b.t); else hs_convert(h, &b, a.t);
    }
    uint32_t n = HS_N(a.t);
    if (!HS_IS_VALUE(a.t) || (HS_N(c.t) != 1 && HS_N(c.t) != n)) { hs_no(h, "a choice"); return c; }
    if (c.k == HS_V_CONST && a.k == HS_V_CONST && b.k == HS_V_CONST) {
        HsVal v = a;
        for (uint32_t i = 0; i < n; i++) if (!c.c[HS_N(c.t) == 1 ? 0 : i].u) v.c[i] = b.c[i];
        return v;
    }
    uint32_t ci = hs_id(h, &c), x = hs_id(h, &a), y = hs_id(h, &b);
    if (n > 1 && HS_N(c.t) == 1) ci = hs_smear(h, HS_VEC(HS_BOOL, n), ci);
    return hs_made(a.t, hs_op3(h, 169, a.t, ci, x, y));
}

/* ---- statements ----------------------------------------------------------------------------------------- */

static void hs_statement(Hs *h, HsJump *to);

static uint32_t hs_type_here(Hs *h) {   /* the type named here (its name eaten), or 0 */
    HsTok *t = hs_at(h, 0);
    if (t->k != HS_T_NAME) return 0;
    if (h->sym[t->v].word & HS_W_TYPE) { h->p++; return h->sym[t->v].word & 63; }
    HsBind *b = hs_bound(h, t->v);
    if (b && b->kind == HS_B_STRUCT) { h->p++; return b->type; }
    return 0;
}
static uint32_t hs_parse_type(Hs *h) { uint32_t t = hs_type_here(h); if (!t) hs_no(h, "a type missing"); return t; }

/* The vertex and pixel programs with jumps by an address (BRX) keep their return stacks in such arrays: glslang's where it
 * is there, and here without it, as nothing else can translate them. */
#ifdef SSBU_NO_GLSLANG
#define HS_LOCAL_ARRAYS(h) 1
#else
#define HS_LOCAL_ARRAYS(h) ((h)->stage == 2)
#endif
static void hs_declare(Hs *h, uint32_t t) {   /* the type eaten; to the ; */
    do {
        uint32_t sym = hs_name(h);
        if (h->why) return;
        if (hs_eat(h, '=')) {
            /* (the name stands for the new variable after its value, which none of gpu_shader.c's reads by that name) */
            HsBind *b = hs_bind(h, sym, HS_B_VAR, (uint8_t)t);
            if (!b) return;
            HsVal to = hs_variable(h, b), v = hs_expr(h);   /* (b can move: not used below) */
            if (h->why) return;
            if (v.t != t && v.k != HS_V_CONST) { hs_no(h, "a declaration's type"); return; }
            hs_store(h, &to, &v);
        } else if (HS_LOCAL_ARRAYS(h) && t == HS_UINT && hs_eat(h, '[')) {   /* (uint lmem_[256], uint ssy_[16]) */
            uint32_t n = hs_number(h), i = 0;
            hs_need(h, ']');
            while (i < h->narr && !(h->arr[i].elem == HS_UINT && h->arr[i].n == n)) i++;
            if (i == 8 || !n) { hs_no(h, "an array"); return; }
            if (i == h->narr) { h->arr[i].elem = HS_UINT; h->arr[i].n = n; h->narr++; }
            hs_bind(h, sym, HS_B_VAR, (uint8_t)(HS_ARRAY + i));
        } else hs_bind(h, sym, HS_B_VAR, (uint8_t)t);
    } while (hs_eat(h, ','));
    hs_need(h, ';');
}
/* a = b, a += b, a++ and the calls: without its ; */
static void hs_simple(Hs *h) {
    HsVal a = hs_primary(h);
    if (h->why) return;
    HsTok *t = hs_at(h, 0);
    if (a.k == HS_V_NONE) return;   /* (GetDimensions) */
    if (t->k != HS_T_SIGN || a.k != HS_V_PLACE) { hs_no(h, "a statement"); return; }
    uint32_t op = t->v;
    h->p++;
    if (op == '=') {
        HsVal v = hs_expr(h);
        if (h->why) return;
        if (v.t != a.t && v.k != HS_V_CONST) { hs_no(h, "an assignment's type"); return; }
        hs_store(h, &a, &v);
    } else if (op == HS_2('+', '+') || ((op >> 8) == '=' && strchr("+-*&|^", (int)(op & 255)))) {
        HsVal one = hs_number_const(HS_INT, 1), v = op == HS_2('+', '+') ? one : hs_expr(h), old = a;
        if (v.k == HS_V_PLACE) hs_id(h, &v);
        hs_id(h, &old);
        if (h->why) return;
        if (op == HS_2('+', '+')) {   /* (glslang adds an int 1 to a uint) */
            if (a.t != HS_UINT && a.t != HS_INT) { hs_no(h, "an increment"); return; }
            v = hs_made(a.t, hs_op2(h, 128, a.t, old.id, hs_const_id(h, &one)));
        } else v = hs_binary_op(h, op & 255, &old, &v);
        if (v.t != a.t) { hs_no(h, "an assignment's type"); return; }
        hs_store(h, &a, &v);
    } else hs_no(h, "a statement");
}
static void hs_block(Hs *h, HsJump *to) {   /* after its { */
    uint32_t undo = h->nundo;
    while (!hs_is(h, '}')) {
        if (h->why || hs_at(h, 0)->k == HS_T_END) { hs_no(h, "a block without its end"); return; }
        hs_statement(h, to);
    }
    h->p++;
    hs_leave(h, undo);
}
static uint32_t hs_condition(Hs *h) {
    HsVal c = hs_expr(h);
    if (h->why) return 0;
    if (HS_N(c.t) != 1 || !HS_IS_VALUE(c.t)) { hs_no(h, "a condition"); return 0; }
    hs_convert(h, &c, HS_BOOL);
    return hs_id(h, &c);
}
static void hs_if(Hs *h, HsJump *to) {
    hs_need(h, '(');
    uint32_t c = hs_condition(h), dead = (uint32_t)h->dead, yes = h->bound++, no = h->bound++, end = h->bound++, reached = 0, undo = h->nundo;
    hs_need(h, ')');
    size_t at = 0;
    if (!dead) {
        hs_put3(h, &h->body, 247, end, 0);
        at = h->body.n;
        hs_put4(h, &h->body, 250, c, yes, end);
        hs_label(h, yes);
    }
    hs_statement(h, to);
    hs_leave(h, undo);
    if (!h->dead) { hs_branch(h, end); reached = 1; }
    if (hs_eat_word(h, HS_W_else)) {
        if (!dead) { h->body.w[at + 3] = no; hs_label(h, no); }
        h->dead = (int)dead;
        hs_statement(h, to);
        hs_leave(h, undo);
        if (!h->dead) { hs_branch(h, end); reached = 1; }
    } else reached = 1;
    if (dead) return;
    hs_label(h, end);
    h->dead = 0;
    if (!reached) { hs_put(h, &h->body, 255, 1); h->dead = 1; }
}
static void hs_for(Hs *h) {   /* for (uint i = a; i < b; i++) */
    uint32_t undo = h->nundo, head = h->bound++, test = h->bound++, body = h->bound++, next = h->bound++, end = h->bound++;
    if (h->dead) { hs_no(h, "a loop after a jump"); return; }
    hs_need(h, '(');
    uint32_t t = hs_parse_type(h);
    hs_declare(h, t);
    hs_branch(h, head);
    hs_label(h, head);
    hs_put4(h, &h->body, 246, end, next, 2);   /* [loop]: DontUnroll */
    hs_branch(h, test);
    hs_label(h, test);
    uint32_t c = hs_condition(h);
    hs_put4(h, &h->body, 250, c, body, end);
    hs_need(h, ';');
    uint32_t step = h->p, depth = 0;
    while (!h->why && !(hs_is(h, ')') && !depth)) {
        if (hs_at(h, 0)->k == HS_T_END) { hs_no(h, "a for without its end"); return; }
        if (hs_is(h, '(')) depth++;
        if (hs_is(h, ')')) depth--;
        h->p++;
    }
    h->p++;
    hs_label(h, body);
    HsJump jump = {end, 1};
    hs_statement(h, &jump);
    if (h->dead) { hs_no(h, "a loop without its next turn"); return; }
    hs_branch(h, next);
    hs_label(h, next);
    uint32_t after = h->p;
    if (h->why) return;
    h->p = step;
    hs_simple(h);
    if (h->why) return;
    h->p = after;
    hs_branch(h, head);
    hs_label(h, end);
    hs_leave(h, undo);
}
static void hs_do(Hs *h) {   /* do { ... } while (c); */
    uint32_t head = h->bound++, body = h->bound++, next = h->bound++, end = h->bound++;
    if (h->dead) { hs_no(h, "a loop after a jump"); return; }
    hs_branch(h, head);
    hs_label(h, head);
    hs_put4(h, &h->body, 246, end, next, 2);   /* [loop]: DontUnroll */
    hs_branch(h, body);
    hs_label(h, body);
    HsJump jump = {end, 1};
    hs_statement(h, &jump);
    if (h->dead) { hs_no(h, "a loop without its next turn"); return; }
    hs_branch(h, next);
    hs_label(h, next);
    if (!hs_eat_word(h, HS_W_while)) hs_no(h, "a do without its while");
    hs_need(h, '(');
    uint32_t c = hs_condition(h);
    hs_need(h, ')');
    hs_need(h, ';');
    hs_put4(h, &h->body, 250, c, head, end);
    hs_label(h, end);
}
static void hs_switch(Hs *h) {
    if (h->dead) { hs_no(h, "a switch after a jump"); return; }
    hs_need(h, '(');
    HsVal v = hs_expr(h);
    hs_need(h, ')');
    if (v.t != HS_UINT) { hs_no(h, "a switch's value"); return; }
    uint32_t id = hs_id(h, &v), end = h->bound++, ncase = 0, back = h->p, undo = h->nundo;
    hs_need(h, '{');
    /* its cases first: the instruction names them all */
    for (uint32_t depth = 1; depth && !h->why; h->p++) {
        if (hs_at(h, 0)->k == HS_T_END) { hs_no(h, "a switch without its end"); return; }
        if (hs_is(h, '{')) depth++;
        else if (hs_is(h, '}')) depth--;
        else if (depth == 1 && hs_word(h, 0) == HS_W_case) ncase++;
    }
    if (h->why) return;
    if (ncase > 4000) { hs_no(h, "a long switch"); return; }
    h->p = back + 1;
    hs_put3(h, &h->body, 247, end, 0);
    size_t at = h->body.n;
    uint32_t *w = hs_put(h, &h->body, 251, 3 + 2 * ncase);
    w[1] = id;
    w[2] = end;
    HsJump jump = {end, 0};
    size_t def = 0, def_end = 0, first = h->body.n;
    uint32_t k = 0;
    while (!hs_eat(h, '}')) {
        uint32_t label = h->bound++;
        if (h->why) return;
        size_t start = h->body.n;
        int is_default = 0;
        if (hs_eat_word(h, HS_W_case)) {
            HsTok *t = hs_at(h, 0);
            if (t->k != HS_T_INT || k == ncase) { hs_no(h, "a case"); return; }
            h->p++;
            h->body.w[at + 3 + 2 * k] = t->v;
            h->body.w[at + 4 + 2 * k++] = label;
        } else if (hs_eat_word(h, HS_W_default) && !def_end) { h->body.w[at + 2] = label; is_default = 1; }
        else { hs_no(h, "a switch's statement"); return; }
        hs_need(h, ':');
        hs_label(h, label);
        h->dead = 0;
        while (!h->why && hs_word(h, 0) != HS_W_case && hs_word(h, 0) != HS_W_default && !hs_is(h, '}')) hs_statement(h, &jump);
        if (h->why) return;
        if (!h->dead) { hs_no(h, "a case without its break"); return; }
        if (is_default) { def = start; def_end = h->body.n; }
    }
    if (k != ncase || !def_end) { hs_no(h, "a switch without a default"); return; }
    if (def != first) {   /* glslang writes the default first */
        size_t n = def_end - def;
        uint32_t *tmp = (uint32_t *)malloc(n * 4);
        if (!tmp) { hs_no(h, "out of memory"); return; }
        memcpy(tmp, h->body.w + def, n * 4);
        memmove(h->body.w + first + n, h->body.w + first, (def - first) * 4);
        memcpy(h->body.w + first, tmp, n * 4);
        free(tmp);
    }
    hs_leave(h, undo);
    hs_label(h, end);
    h->dead = 0;
    if (!jump.used) { hs_put(h, &h->body, 255, 1); h->dead = 1; }
}
static void hs_statement(Hs *h, HsJump *to) {
    if (hs_eat(h, ';')) return;
    if (++h->depth > 200) { hs_no(h, "deep"); return; }
    if (hs_eat(h, '{')) { hs_block(h, to); h->depth--; return; }
    if (hs_is(h, '[') && hs_word(h, 1) == HS_W_loop) {
        h->p += 2;
        hs_need(h, ']');
        if (hs_eat_word(h, HS_W_for)) hs_for(h);
        else if (hs_eat_word(h, HS_W_do)) hs_do(h);
        else hs_no(h, "a loop");
        h->depth--;
        return;
    }
    switch (hs_word(h, 0)) {
    case HS_W_if: h->p++; hs_if(h, to); break;
    case HS_W_switch: h->p++; hs_switch(h); break;
    case HS_W_break:
        h->p++;
        hs_need(h, ';');
        if (!to) { hs_no(h, "a break"); break; }
        if (!h->dead) { hs_branch(h, to->label); to->used = 1; h->dead = 1; }
        break;
    case HS_W_discard:
        h->p++;
        hs_need(h, ';');
        if (!h->dead) { hs_put(h, &h->body, 252, 1); h->dead = 1; }
        break;
    case HS_W_return: {
        h->p++;
        if (h->ret == HS_VOID) {
            hs_need(h, ';');
            if (!h->dead) { hs_put(h, &h->body, 253, 1); h->dead = 1; }
            break;
        }
        HsVal v = hs_expr(h);
        hs_need(h, ';');
        if (h->why) break;
        if (v.t != h->ret && v.k != HS_V_CONST) { hs_no(h, "a return's type"); break; }
        hs_convert(h, &v, h->ret);
        uint32_t id = hs_id(h, &v);
        if (!h->dead) { hs_put2(h, &h->body, 254, id); h->dead = 1; }
        break;
    }
    default: {
        uint32_t t = 0;
        if (hs_at(h, 1)->k == HS_T_NAME) t = hs_type_here(h);
        if (t) hs_declare(h, t);
        else { hs_simple(h); hs_need(h, ';'); }
    }
    }
    h->depth--;
}

/* ---- functions and the module --------------------------------------------------------------------------- */

static void hs_function_out(Hs *h, uint32_t type, uint32_t id, uint32_t fn_type, const uint32_t *params, const uint32_t *ptypes, uint32_t n) {
    uint32_t *w = hs_put(h, &h->code, 54, 5);
    w[1] = type; w[2] = id; w[3] = 0; w[4] = fn_type;
    for (uint32_t i = 0; i < n; i++) hs_put3(h, &h->code, 55, ptypes[i], params[i]);
    hs_put2(h, &h->code, 248, h->bound++);
    size_t need = h->vars.n + h->body.n + 1;
    if (h->code.n + need > h->code.cap) {
        size_t to = (h->code.n + need) * 2;
        uint32_t *q = (uint32_t *)realloc(h->code.w, to * 4);
        if (!q) { hs_no(h, "out of memory"); return; }
        h->code.w = q;
        h->code.cap = to;
    }
    memcpy(h->code.w + h->code.n, h->vars.w, h->vars.n * 4);
    h->code.n += h->vars.n;
    memcpy(h->code.w + h->code.n, h->body.w, h->body.n * 4);
    h->code.n += h->body.n;
    hs_put(h, &h->code, 56, 1);
    h->vars.n = h->body.n = 0;
}
static void hs_function(Hs *h, HsFunc *f) {
    uint32_t ids[8], types[8], undo = h->nundo;
    h->p = f->tok;
    for (uint32_t i = 0; i < f->nparams && !h->why; i++) {
        hs_parse_type(h);
        uint32_t sym = hs_name(h);
        if (hs_eat(h, ':')) hs_name(h);
        hs_eat(h, ',');
        HsBind *b = hs_bind(h, sym, HS_B_VAR, f->param[i]);
        if (!b) return;
        b->id = ids[i] = h->bound++;
        types[i] = hs_pointer(h, f->param[i], HS_PTR_FUNCTION);
    }
    hs_need(h, ')');
    hs_need(h, '{');
    h->ret = f->ret;
    h->dead = 0;
    h->depth = 0;
    hs_block(h, NULL);
    if (h->why) return;
    if (!h->dead && f->ret == HS_VOID) hs_put(h, &h->body, 253, 1);
    else if (!h->dead) { hs_no(h, "a function without its return"); return; }
    hs_leave(h, undo);
    hs_function_out(h, hs_type(h, f->ret), f->id, f->type_id, ids, types, f->nparams);
}

static uint32_t hs_io(Hs *h, uint32_t t, int out, uint32_t builtin, uint32_t at) {   /* an input or output of the stage */
    uint32_t p = hs_pointer(h, t, out ? HS_PTR_OUTPUT : HS_PTR_INPUT), id = h->bound++;
    hs_put4(h, &h->glob, 59, p, id, out ? 3 : 1);
    hs_put4(h, &h->deco, 71, id, builtin ? 11 : 30, at);
    if (h->nio < sizeof h->io / sizeof *h->io) h->io[h->nio++] = id; else hs_no(h, "many inputs");
    return id;
}
/* The entry point: the stage's inputs into variables, main called with copies of them, its result to the outputs. */
static void hs_entry(Hs *h, uint32_t entry) {
    HsFunc *f = &h->fn[h->main_fn];
    uint32_t in[8], x[9], nothing = hs_type(h, HS_VOID), fn_type = hs_fn_type(h, nothing, x, 0);
    f->asked = 1;
    hs_params(h, f);
    if (h->why) return;
    h->p = f->tok;
    for (uint32_t i = 0; i < f->nparams && !h->why; i++) {
        uint32_t t = f->param[i], word = 0;
        h->p += 2;
        if (hs_eat(h, ':')) { word = hs_word(h, 0); h->p++; }
        hs_eat(h, ',');
        in[i] = hs_local(h, t);
        if (t >= HS_STRUCT && t < HS_STRUCT + h->nst && h->stage == 1) {
            HsStruct *s = &h->st[t - HS_STRUCT];
            for (uint32_t k = 0; k < s->n; k++) {
                uint32_t bi = s->m[k].builtin, at = s->m[k].at;
                if (bi && at != 0) { hs_no(h, "a pixel shader's input"); return; }
                HsVal v = hs_made(s->m[k].type, 0), to = hs_place(s->m[k].type, in[i], HS_PTR_FUNCTION);
                v.id = hs_op1(h, 61, s->m[k].type, hs_io(h, s->m[k].type, 0, bi, bi ? 15 : at));   /* (Position: FragCoord) */
                to.nidx = 1;
                to.idx[0] = hs_constant(h, HS_INT, k);
                hs_store(h, &to, &v);
            }
        } else {
            uint32_t at = 0;
            if (h->stage == 0 && t == HS_UINT && word == HS_W_SV_VertexID) at = 42;
            else if (h->stage == 0 && t == HS_UINT && word == HS_W_SV_InstanceID) at = 43;
            else if (h->stage == 1 && t == HS_BOOL && word == HS_W_SV_IsFrontFace) at = 17;
            else if (h->stage == 2 && t == HS_VEC(HS_UINT, 3) && word == HS_W_SV_GroupThreadID) at = 27;   /* LocalInvocationId */
            else if (h->stage == 2 && t == HS_VEC(HS_UINT, 3) && word == HS_W_SV_GroupID) at = 26;         /* WorkgroupId */
            else { hs_no(h, "an input"); return; }
            uint32_t id = hs_io(h, t, 0, 1, at);
            if (at == 17) hs_put3(h, &h->deco, 71, id, 14);   /* Flat */
            HsVal v = hs_made(t, hs_op1(h, 61, t, id)), to = hs_place(t, in[i], HS_PTR_FUNCTION);
            hs_store(h, &to, &v);
        }
    }
    x[0] = f->id;
    for (uint32_t i = 0; i < f->nparams; i++) {
        HsVal v = hs_place(f->param[i], in[i], HS_PTR_FUNCTION), to = hs_place(f->param[i], x[1 + i] = hs_local(h, f->param[i]), HS_PTR_FUNCTION);
        hs_store(h, &to, &v);
    }
    if (h->stage == 2) {
        if (f->ret != HS_VOID || !h->threads[0]) { hs_no(h, "a compute program's main"); return; }
        hs_op(h, 57, nothing, x, f->nparams + 1);
        hs_put(h, &h->body, 253, 1);
        hs_function_out(h, nothing, entry, fn_type, NULL, NULL, 0);
        return;
    }
    if (f->ret < HS_STRUCT || f->ret >= HS_STRUCT + h->nst) { hs_no(h, "main's result"); return; }
    HsStruct *s = &h->st[f->ret - HS_STRUCT];
    HsVal r = hs_made(f->ret, hs_op(h, 57, hs_type(h, f->ret), x, f->nparams + 1)), local;
    if (s->n > 1) { local = hs_place(f->ret, hs_local(h, f->ret), HS_PTR_FUNCTION); hs_store(h, &local, &r); }
    for (uint32_t k = 0; k < s->n; k++) {
        uint32_t t = s->m[k].type, id = hs_io(h, t, 1, s->m[k].builtin, s->m[k].at), v;
        if (s->n > 1) {
            HsVal from = hs_place(t, local.id, HS_PTR_FUNCTION);
            from.nidx = 1;
            from.idx[0] = hs_constant(h, HS_INT, k);
            v = hs_id(h, &from);
        } else v = hs_op2(h, 81, t, r.id, 0);
        hs_put3(h, &h->body, 62, id, v);
    }
    hs_put(h, &h->body, 253, 1);
    hs_function_out(h, nothing, entry, fn_type, NULL, NULL, 0);
}

static uint32_t hs_register(Hs *h, char kind) {   /* : register(t5); */
    hs_need(h, ':');
    if (!hs_eat_word(h, HS_W_register)) { hs_no(h, "a register"); return 0; }
    hs_need(h, '(');
    uint32_t sym = hs_name(h), n = 0;
    if (h->why) return 0;
    const HsSym *y = &h->sym[sym];
    if (y->s[0] != kind || y->len < 2 || y->len > 4) hs_no(h, "a register's name");
    for (uint32_t i = 1; i < y->len; i++) { if (!HS_DIGIT(y->s[i])) hs_no(h, "a register's name"); n = n * 10 + (uint32_t)(y->s[i] - '0'); }
    hs_need(h, ')');
    return n;
}
static uint32_t hs_members(Hs *h) {   /* a struct's, from its { to its }: its type */
    if (h->nst == 8) { hs_no(h, "many structs"); return 0; }
    HsStruct *s = &h->st[h->nst];
    memset(s, 0, sizeof *s);
    hs_need(h, '{');
    while (!hs_eat(h, '}')) {
        if (h->why || s->n == HS_MEMBERS) { hs_no(h, "a struct's members"); return 0; }
        HsMember *m = &s->m[s->n++];
        uint32_t given = 0;
        if (hs_is(h, '[')) {   /* [[vk::location(1)]] or [[vk::builtin("PointSize")]] */
            h->p++;
            hs_need(h, '[');
            if (!hs_eat_word(h, HS_W_vk)) hs_no(h, "an attribute");
            hs_need(h, HS_2(':', ':'));
            uint32_t word = hs_word(h, 0);
            h->p++;
            hs_need(h, '(');
            if (word == HS_W_location) m->at = hs_number(h);
            else if (word == HS_W_builtin && hs_at(h, 0)->k == HS_T_STRING && h->sym[hs_at(h, 0)->v].len == 9 && !memcmp(h->sym[hs_at(h, 0)->v].s, "PointSize", 9)) { h->p++; m->builtin = 1; m->at = 1; }
            else hs_no(h, "an attribute");
            hs_need(h, ')');
            hs_need(h, ']');
            hs_need(h, ']');
            given = 1;
        }
        m->type = (uint8_t)hs_parse_type(h);
        m->sym = hs_name(h);
        if (h->why) return 0;
        if (hs_eat(h, '[')) {
            uint32_t n = hs_number(h), i = 0;
            hs_need(h, ']');
            while (i < h->narr && !(h->arr[i].elem == m->type && h->arr[i].n == n)) i++;
            if (i == 8) { hs_no(h, "many arrays"); return 0; }
            if (i == h->narr) { h->arr[i].elem = m->type; h->arr[i].n = n; h->narr++; }
            m->type = (uint8_t)(HS_ARRAY + i);
        }
        if (hs_eat(h, ':')) {
            const HsSym *y = &h->sym[hs_at(h, 0)->v];
            if (hs_at(h, 0)->k != HS_T_NAME) { hs_no(h, "a semantic"); return 0; }
            h->p++;
            if (given) ;
            else if (y->word == HS_W_SV_Position) { m->builtin = 1; m->at = 0; }
            else if (y->word == HS_W_SV_Depth && h->stage == 1) { m->builtin = 1; m->at = 22; }
            else if (y->len == 10 && !memcmp(y->s, "SV_Target", 9) && HS_DIGIT(y->s[9])) m->at = (uint32_t)(y->s[9] - '0');
            else { hs_no(h, "a semantic"); return 0; }
        } else if (given) hs_no(h, "a semantic missing");
        hs_need(h, ';');
    }
    return HS_STRUCT + h->nst++;
}
static void hs_cbuffer(Hs *h) {   /* cbuffer Params : register(b0) { struct { ... } params; }; of whole registers */
    hs_name(h);
    uint32_t reg = hs_register(h, 'b');
    hs_need(h, '{');
    if (!hs_eat_word(h, HS_W_struct)) hs_no(h, "a constant buffer");
    uint32_t t = hs_members(h), sym = hs_name(h), offset = 0;
    hs_need(h, ';');
    hs_need(h, '}');
    hs_eat(h, ';');
    if (h->why) return;
    HsStruct *s = &h->st[t - HS_STRUCT];
    uint32_t id = hs_type(h, t), block = h->bound++, pointer = h->bound++, var = h->bound++;
    for (uint32_t i = 0; i < s->n; i++) {
        uint32_t m = s->m[i].type, n = 1, *w;
        if (m >= HS_ARRAY && m < HS_ARRAY + h->narr) { n = h->arr[m - HS_ARRAY].n; m = h->arr[m - HS_ARRAY].elem; }
        if (m >= 32 || HS_N(m) != 4) { hs_no(h, "a constant buffer's member"); return; }
        w = hs_put(h, &h->deco, 72, 5);
        w[1] = id; w[2] = i; w[3] = 35; w[4] = offset;
        offset += 16 * n;
    }
    uint32_t *w = hs_put(h, &h->deco, 72, 5);
    w[1] = block; w[2] = 0; w[3] = 35; w[4] = 0;
    hs_put3(h, &h->deco, 71, block, 2);
    hs_put3(h, &h->glob, 30, block, id);
    hs_put4(h, &h->glob, 32, pointer, 2, block);
    hs_put4(h, &h->glob, 59, pointer, var, 2);
    hs_put4(h, &h->deco, 71, var, 33, reg);
    hs_put4(h, &h->deco, 71, var, 34, h->set);
    HsBind *b = hs_bind(h, sym, HS_B_VAR, (uint8_t)t);
    if (b) { b->id = var; b->storage = HS_PTR_UNIFORM; }
}
static void hs_words(Hs *h) {   /* RWStructuredBuffer<uint> gm0 : register(u0); its name eaten */
    hs_need(h, '<');
    if (hs_parse_type(h) != HS_UINT) hs_no(h, "a resource's type");
    hs_need(h, '>');
    uint32_t sym = hs_name(h), reg = hs_register(h, 'u'), i = 0, *w;
    hs_need(h, ';');
    if (h->why) return;
    while (i < h->narr && h->arr[i].n) i++;
    if (i == 8) { hs_no(h, "many arrays"); return; }
    if (i == h->narr) { h->arr[i].elem = HS_UINT; h->arr[i].n = 0; h->narr++; }
    if (!h->block) {
        uint32_t of = hs_type(h, HS_ARRAY + i);
        h->block = h->bound++;
        hs_put3(h, &h->glob, 30, h->block, of);
        w = hs_put(h, &h->deco, 72, 5);
        w[1] = h->block; w[2] = 0; w[3] = 35; w[4] = 0;   /* Offset */
        hs_put3(h, &h->deco, 71, h->block, 2);            /* Block */
        h->block_pointer = h->bound++;
        hs_put4(h, &h->glob, 32, h->block_pointer, 12, h->block);
    }
    uint32_t var = h->bound++;
    hs_put4(h, &h->glob, 59, h->block_pointer, var, 12);
    hs_put4(h, &h->deco, 71, var, 33, reg + 192);   /* gpu_spirv.h's SPIRV_BINDING_UAV */
    hs_put4(h, &h->deco, 71, var, 34, h->set);
    HsBind *b = hs_bind(h, sym, HS_B_VAR, (uint8_t)(HS_ARRAY + i));
    if (b) { b->id = var; b->storage = HS_PTR_STORAGE; }
}
static void hs_top(Hs *h) {   /* the text's declarations; the functions only found */
    h->main_fn = ~0u;
    while (!h->why && hs_at(h, 0)->k != HS_T_END) {
        uint32_t word = hs_word(h, 0);
        if (word == HS_W_cbuffer) { h->p++; hs_cbuffer(h); continue; }
        if (word == HS_W_struct) {
            h->p++;
            uint32_t sym = hs_name(h), t = hs_members(h);
            hs_need(h, ';');
            if (!h->why) hs_bind(h, sym, HS_B_STRUCT, (uint8_t)t);
            continue;
        }
        if (word == HS_W_Buffer || word == HS_W_SamplerState || (word >= HS_W_Texture2D && word <= HS_W_Texture2DArray)) {
            uint32_t t = word == HS_W_Buffer ? HS_BUFFER : HS_SAMPLER;
            h->p++;
            if (word != HS_W_SamplerState) {
                hs_need(h, '<');
                if (hs_parse_type(h) != (word == HS_W_Buffer ? HS_UINT : HS_VEC(HS_FLOAT, 4))) hs_no(h, "a resource's type");
                hs_need(h, '>');
            }
            uint32_t sym = hs_name(h), reg = hs_register(h, word == HS_W_SamplerState ? 's' : 't');
            hs_need(h, ';');
            if (word >= HS_W_Texture2D) {
                uint8_t dim = word == HS_W_Texture3D ? 2 : word == HS_W_TextureCube ? 3 : 1, arrayed = word == HS_W_Texture2DArray;
                uint32_t i = 0;
                while (i < h->ntex && !(h->tex[i].dim == dim && h->tex[i].arrayed == arrayed)) i++;
                if (i == h->ntex) { h->tex[i].dim = dim; h->tex[i].arrayed = arrayed; h->ntex++; }
                t = HS_TEXTURE + i;
            }
            HsBind *b = h->why ? NULL : hs_bind(h, sym, HS_B_TEXTURE, (uint8_t)t);
            if (b) { b->a = reg; b->storage = HS_PTR_CONSTANT; }
            continue;
        }
        if (h->stage == 2 && word == HS_W_RWStructuredBuffer) { h->p++; hs_words(h); continue; }
        if (h->stage == 2 && hs_is(h, '[') && hs_word(h, 1) == HS_W_numthreads) {
            h->p += 2;
            hs_need(h, '(');
            for (uint32_t i = 0; i < 3; i++) { if (i) hs_need(h, ','); h->threads[i] = hs_number(h); }
            hs_need(h, ')');
            hs_need(h, ']');
            continue;
        }
        uint32_t t = h->stage == 2 && hs_eat_word(h, HS_W_void) ? HS_VOID : hs_parse_type(h), sym = hs_name(h);
        hs_need(h, '(');
        if (h->why) return;
        uint32_t start = h->p;
        while (!hs_is(h, '{')) { if (h->why || hs_at(h, 0)->k == HS_T_END) { hs_no(h, "a function"); return; } h->p++; }
        hs_skip_block(h);
        if (h->sym[sym].word == HS_W_asi_ || h->sym[sym].word == HS_W_asu_) continue;   /* (gpu_shader.c's casts: hs_intrinsic) */
        HsBind *b = hs_bound(h, sym);
        if ((b && b->kind != HS_B_FUNC) || h->sym[sym].word) { hs_no(h, "a name used twice"); return; }
        if (h->nfn == sizeof h->fn / sizeof *h->fn) { hs_no(h, "many functions"); return; }
        h->fn[h->nfn].tok = start;
        if (b) {   /* (another one of its name: before the others) */
            for (uint32_t i = b->a + 1; i; i = h->fn[i - 1].same)
                if (hs_first_param(h, &h->fn[i - 1]) == hs_first_param(h, &h->fn[h->nfn])) { hs_no(h, "functions of one name and first parameter"); return; }
            h->fn[h->nfn].same = b->a + 1;
        } else if (!(b = hs_bind(h, sym, HS_B_FUNC, (uint8_t)t))) return;
        b->a = h->nfn;
        h->fn[h->nfn].ret = (uint8_t)t;
        if (h->sym[sym].len == 4 && !memcmp(h->sym[sym].s, "main", 4)) h->main_fn = h->nfn;
        h->nfn++;
    }
    if (h->main_fn == ~0u) hs_no(h, "no main");
}

/* The program's SPIR-V, malloc'd: 1; or 0, and why in *why (a constant string). stage: gpu_shader.h's (0 vertex,
 * 1 pixel, 2 compute); set: its descriptor set. As glslang writes it: spirv_simplify is the caller's. */
static int hlsl_to_spirv(int stage, const char *text, unsigned set, uint32_t **words, size_t *count, const char **why) {
    Hs *h = (Hs *)calloc(1, sizeof *h);
    int ok = 0;
    *why = "out of memory";
    if (!h) return 0;
    h->text = text;
    h->stage = stage;
    h->set = set;
    h->bound = 1;
    h->glsl = h->bound++;
    uint32_t entry = h->bound++;
    if (stage < 0 || stage > 2) hs_no(h, "a stage");
    HsBuf *bufs[] = {&h->deco, &h->glob, &h->vars, &h->body, &h->code};
    for (int i = 0; i < 5; i++) if (!(bufs[i]->w = (uint32_t *)malloc((bufs[i]->cap = 8192) * 4))) hs_no(h, "out of memory");   /* (hs_put counts on it) */
    if (!h->why) hs_lex(h);
    if (!h->why) hs_top(h);
    if (!h->why) hs_entry(h, entry);
    for (uint32_t i = 0; i < h->nqueue && !h->why; i++) hs_function(h, &h->fn[h->queue[i]]);
    if (!h->why && h->nfn && h->nqueue <= sizeof h->queue / sizeof *h->queue) {
        size_t n = 5 + 2 + 2 + 2 + 2 + 6 + 3 + 5 + h->nio + 3 + 3 + 6 + h->deco.n + h->glob.n + h->code.n;
        uint32_t *w = (uint32_t *)malloc(n * 4), *p = w;
        if (w) {
            *p++ = 0x07230203; *p++ = 0x00010300; *p++ = 0; *p++ = h->bound; *p++ = 0;
            *p++ = 2u << 16 | 17; *p++ = 1;                                /* Shader */
            if (h->cap_buffer) { *p++ = 2u << 16 | 17; *p++ = 46; }        /* SampledBuffer */
            if (h->cap_query) { *p++ = 2u << 16 | 17; *p++ = 50; }         /* ImageQuery */
            if (h->cap_gather) { *p++ = 2u << 16 | 17; *p++ = 25; }        /* ImageGatherExtended */
            *p++ = 6u << 16 | 11; *p++ = h->glsl; memcpy(p, "GLSL.std.450\0\0\0", 16); p += 4;
            *p++ = 3u << 16 | 14; *p++ = 0; *p++ = 1;                      /* Logical GLSL450 */
            *p++ = (5u + h->nio) << 16 | 15; *p++ = stage == 0 ? 0 : stage == 1 ? 4 : 5; *p++ = entry; memcpy(p, "main\0\0\0", 8); p += 2;
            memcpy(p, h->io, h->nio * 4); p += h->nio;
            if (stage == 1) { *p++ = 3u << 16 | 16; *p++ = entry; *p++ = 7; }   /* OriginUpperLeft */
            for (uint32_t i = 0; stage == 1 && i < h->st[h->fn[h->main_fn].ret - HS_STRUCT].n; i++) {
                const HsMember *m = &h->st[h->fn[h->main_fn].ret - HS_STRUCT].m[i];
                if (m->builtin && m->at == 22) { *p++ = 3u << 16 | 16; *p++ = entry; *p++ = 12; }   /* DepthReplacing */
            }
            if (stage == 2) { *p++ = 6u << 16 | 16; *p++ = entry; *p++ = 17; memcpy(p, h->threads, 12); p += 3; }   /* LocalSize */
            memcpy(p, h->deco.w, h->deco.n * 4); p += h->deco.n;
            memcpy(p, h->glob.w, h->glob.n * 4); p += h->glob.n;
            memcpy(p, h->code.w, h->code.n * 4); p += h->code.n;
            *words = w;
            *count = (size_t)(p - w);
            ok = 1;
        }
    }
    *why = ok ? "" : h->why ? h->why : "out of memory";
    free(h->tok); free(h->sym); free(h->table); free(h->bind); free(h->undo); free(h->con);
    free(h->deco.w); free(h->glob.w); free(h->vars.w); free(h->body.w); free(h->code.w);
    free(h);
    return ok;
}
#endif
