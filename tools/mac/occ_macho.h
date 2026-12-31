/* The object occ_arm.c writes: Mach-O for arm64 macOS, as clang's assembler would make it from the same code.
 *   __TEXT,__text              the functions one after the other, each a private symbol
 *   __TEXT,__cstring           what a trap says
 *   __LD,__compact_unwind      how each function's frame is undone (profilers, crash reports, C++ exceptions)
 *   __TEXT,__gcc_except_tab    where a call's guest exception lands (only when one does), each function's table with a symbol of
 *                              its own, as clang gives it: without them Xcode 16.4's linker (ld-1167.5) takes the section for one
 *                              piece, and every function of the object gets the first one's table */

typedef struct { u8 *p; u32 n, c; } Buf;
typedef struct { u32 at, sym; u8 type, pcrel, len, local; } Rel;             /* local: sym is a section's number */
typedef struct { Rel *p; u32 n, c; } Rels;
typedef struct { u32 start, at; } Def;
typedef struct Obj {
    In *in; int same;                    /* the functions are defined under the name they are called by */
    Buf text, exc, unwind; Rels rtext, rexc, runwind;
    Def *def; u32 ndef, cdef;
    u32 *tab; u32 ntab, ctab;            /* where each function's exception table begins */
    u32 *ref; u32 nref, cref;            /* the symbols referred to, in the order met */
    u32 *of; u64 nof;                    /* for each symbol (S_*): its place in ref + 1 */
    u32 whyused;
} Obj;
enum { SEC_TEXT = 1, SEC_STR, SEC_UNWIND, SEC_EXC };
enum { L_WHY = 0x80000000u };            /* (in Rel.sym: a trap's string) */

static void put_n(Buf *b, const void *p, u32 n) { GROW(b->p, b->n, b->c, n); memcpy(b->p + b->n, p, n); b->n += n; }
static void put1(Buf *b, u32 v) { u8 x = (u8)v; put_n(b, &x, 1); }
static void put4(Buf *b, u32 v) { put_n(b, &v, 4); }
static void put8(Buf *b, u64 v) { put_n(b, &v, 8); }
static void put_uleb(Buf *b, u32 v, int size) {                              /* (size: at least so many bytes) */
    do { u32 low = v & 127; v >>= 7; size--; put1(b, low | (v || size > 0 ? 128 : 0)); } while (v || size > 0);
}
static void rel(Rels *r, u32 at, u32 sym, int type, int pcrel, int len, int local) {
    GROW(r->p, r->n, r->c, 1); Rel x = {at, sym, (u8)type, (u8)pcrel, (u8)len, (u8)local}; r->p[r->n++] = x;
}
static u32 refer(Obj *o, u32 sym) {
    if (!o->of[sym]) {
        GROW(o->ref, o->nref, o->cref, 1); o->ref[o->nref++] = sym; o->of[sym] = o->nref;
        if (sym >= S_FIXED && !(o->in->entry[sym - S_FIXED] & E_DEFINED)) {
            if (o->in->nmissing < o->in->cmissing) o->in->missing[o->in->nmissing] = 4 * (sym - S_FIXED);
            o->in->nmissing++;
        }
    }
    return sym;
}

static Obj *obj_new(In *in) {
    Obj *o = calloc(1, sizeof *o); if (!o) abort();
    o->in = in; o->same = !strcmp(in->def, "f_"); o->nof = in->img_len / 4 + 1 + S_FIXED; o->of = calloc(o->nof, 4); if (!o->of) abort();
    return o;
}
static void obj_free(Obj *o) {
    free(o->text.p); free(o->exc.p); free(o->unwind.p); free(o->rtext.p); free(o->rexc.p); free(o->runwind.p);
    free(o->def); free(o->tab); free(o->ref); free(o->of); free(o);
}

/* the C++ runtime's table of the function's calls: each guest landing site catches RtEhSignal, as the lifted C's try does */
static void except_table(J *j, Obj *o) {
    Buf t = {0}; u32 at = 0;
    for (u32 q = 0; q <= j->nsite; q++) {
        u32 from = q < j->nsite ? j->site[q].from : j->nc;
        if (from > at) { put_uleb(&t, at * 4, 0); put_uleb(&t, (from - at) * 4, 0); put1(&t, 0); put1(&t, 0); }
        if (q < j->nsite) {
            put_uleb(&t, from * 4, 0); put_uleb(&t, 4, 0); put_uleb(&t, j->site[q].stub * 4, 0); put1(&t, 1); at = j->site[q].to;
        }
    }
    while (o->exc.n & 3) put1(&o->exc, 0);
    Buf *b = &o->exc; put1(b, 0xFF); put1(b, 0x9B);                          /* no base of its own; the types: indirect, from here, 4 bytes */
    for (int size = 1;; size++) {                                            /* (the distance to the types' end counts what follows its own bytes) */
        u32 len = 1, x = t.n; do len++; while (x >>= 7);
        u32 end = b->n + (u32)size + len + t.n + 2, pad = -end & 3, to = end + pad + 4 - (b->n + (u32)size);
        if (size < 5 && to >> 7 * size) continue;
        put_uleb(b, to, size); put1(b, 1); put_uleb(b, t.n, 0); put_n(b, t.p, t.n); put1(b, 1); put1(b, 0);
        while (pad--) put1(b, 0);
        break;
    }
    rel(&o->rexc, b->n, refer(o, S_TYPE), ARM64_RELOC_POINTER_TO_GOT, 1, 2, 0); put4(b, 0);
    free(t.p);
}

static void put(J *j, const Fn *f) {
    Obj *o = j->o; u32 at = o->text.n;
    GROW(o->def, o->ndef, o->cdef, 1); Def d = {f->start, at}; o->def[o->ndef++] = d;
    for (u32 q = 0; q < j->next; q++) {
        Ext *x = &j->ext[q]; u32 pc = at + 4 * x->at;
        switch (x->kind) {
        case X_BL: case X_B: j->c[x->at] = x->kind == X_BL ? 0x94000000 : 0x14000000; rel(&o->rtext, pc, refer(o, x->sym), ARM64_RELOC_BRANCH26, 1, 2, 0); break;
        case X_ADRP: j->c[x->at] = 0x90000002; rel(&o->rtext, pc, L_WHY | x->sym, ARM64_RELOC_PAGE21, 1, 2, 0); break;
        case X_ADD: j->c[x->at] = 0x91000042; rel(&o->rtext, pc, L_WHY | x->sym, ARM64_RELOC_PAGEOFF12, 0, 2, 0); break;
        }
    }
    put_n(&o->text, j->c, 4 * j->nc);
    /* its unwinding: x29, x30 and the pairs prologue() stores below them, in the order the format has them */
    u32 how = 0x02000000;                                                    /* no frame: x30 is where it was, the stack too */
    if (j->framed) {
        how = 0x04000000;
        for (int r = 19, bit = 0; r < 29; r += 2, bit++) if (j->saved >> r & 3) how |= 1u << bit;
        for (int r = 8, bit = 8; r < 16; r += 2, bit++) if (j->dsaved >> r & 3) how |= 1u << bit;
    }
    Buf *u = &o->unwind;
    rel(&o->runwind, u->n, SEC_TEXT, ARM64_RELOC_UNSIGNED, 0, 3, 1); put8(u, at);
    put4(u, 4 * j->nc); put4(u, how | (j->nsite ? 0x40000000 : 0));
    if (j->nsite) {
        rel(&o->runwind, u->n, refer(o, S_PERSONALITY), ARM64_RELOC_UNSIGNED, 0, 3, 0); put8(u, 0);
        while (o->exc.n & 3) put1(&o->exc, 0);
        rel(&o->runwind, u->n, SEC_EXC, ARM64_RELOC_UNSIGNED, 0, 3, 1); put8(u, o->exc.n);   /* (+ the section's address: obj_write) */
        GROW(o->tab, o->ntab, o->ctab, 1); o->tab[o->ntab++] = o->exc.n;
        except_table(j, o);
    } else { put8(u, 0); put8(u, 0); }
}

static void put_rels(Buf *out, const Rels *r, const u32 *place, const u32 *of) {
    for (u32 q = r->n; q--;) {                                               /* (last address first, as the assembler writes them) */
        const Rel *x = &r->p[q]; u32 s = x->local ? x->sym : x->sym & L_WHY ? x->sym & ~L_WHY : place[of[x->sym] - 1];
        put4(out, x->at); put4(out, (s & 0xFFFFFF) | (u32)x->pcrel << 24 | (u32)x->len << 25 | (u32)!x->local << 27 | (u32)x->type << 28);
    }
}
static u32 string(Buf *b, const char *s) { u32 at = b->n; put_n(b, s, (u32)strlen(s) + 1); return at; }
static void sym(Buf *b, u32 name, int type, int sect, u64 value) {
    struct nlist_64 s = {.n_un.n_strx = name, .n_type = (u8)type, .n_sect = (u8)sect, .n_value = value}; put_n(b, &s, sizeof s);
}

static int obj_write(Obj *o, const char *path) {
    enum { WHYN = sizeof WHYS / sizeof *WHYS };
    static const char *RT[S_FIXED] = {"_rt_trap", "_rt_lookup", "_rt_svc", "_rt_ticks", "_occ_landed", "___gxx_personality_v0", "__ZTI10RtEhSignal", "_occ_stopped"};
    Buf str = {0}, names = {0}, syms = {0}, rels = {0}, out = {0}; char s[96]; int nsec = o->exc.n ? 4 : 3;
    u32 whyat[WHYN], *place = malloc(4 * (o->nref + 1)), *defat = o->same ? calloc(o->nof, 4) : 0; if (!place || (o->same && !defat)) abort();
    for (u32 q = 0; q < WHYN; q++) whyat[q] = string(&str, WHYS[q]);
    /* where the sections are, in the object's own addresses */
    u32 a_str = o->text.n, a_unw = (a_str + str.n + 7) & ~7u, a_exc = a_unw + o->unwind.n, vm = a_exc + o->exc.n;
    for (u32 q = 0; q < o->runwind.n; q++) if (o->runwind.p[q].local && o->runwind.p[q].sym == SEC_EXC) {
        u64 v; memcpy(&v, o->unwind.p + o->runwind.p[q].at, 8); v += a_exc; memcpy(o->unwind.p + o->runwind.p[q].at, &v, 8);
    }
    /* the symbols: the strings', the exception tables', the functions, what is defined elsewhere */
    u32 nloc = WHYN + o->ntab; put1(&names, 0);
    for (u32 q = 0; q < WHYN; q++) { snprintf(s, sizeof s, "l_why%u", q); sym(&syms, string(&names, s), N_SECT, SEC_STR, a_str + whyat[q]); }
    for (u32 q = 0; q < o->ntab; q++) { snprintf(s, sizeof s, "GCC_except_table%u", q); sym(&syms, string(&names, s), N_SECT, SEC_EXC, a_exc + o->tab[q]); }
    for (u32 q = 0; q < o->ndef; q++) {
        snprintf(s, sizeof s, "_%s%llx", o->in->def, (unsigned long long)(o->in->base + o->def[q].start));
        sym(&syms, string(&names, s), N_SECT | N_EXT | N_PEXT, SEC_TEXT, o->def[q].at);
        if (o->same) defat[S_FIXED + o->def[q].start / 4] = nloc + q + 1;
    }
    u32 nund = 0;
    for (u32 q = 0; q < o->nref; q++) {
        u32 r = o->ref[q]; if (o->same && defat[r]) { place[q] = defat[r] - 1; continue; }
        if (r >= S_FIXED) snprintf(s, sizeof s, "_f_%llx", (unsigned long long)(o->in->base + 4ull * (r - S_FIXED)));
        place[q] = nloc + o->ndef + nund++; sym(&syms, string(&names, r < S_FIXED ? RT[r] : s), N_UNDF | N_EXT, 0, 0);
    }
    while (names.n & 7) put1(&names, 0);
    /* where everything is in the file */
    u32 cmds = (u32)(sizeof(struct segment_command_64) + nsec * sizeof(struct section_64) + sizeof(struct build_version_command) + sizeof(struct symtab_command) + sizeof(struct dysymtab_command));
    u32 data = ((u32)sizeof(struct mach_header_64) + cmds + 15) & ~15u, r_text = (data + vm + 7) & ~7u, r_unw = r_text + 8 * o->rtext.n, r_exc = r_unw + 8 * o->runwind.n;
    u32 symoff = r_exc + 8 * o->rexc.n, stroff = symoff + syms.n;
    struct mach_header_64 h = {MH_MAGIC_64, CPU_TYPE_ARM64, CPU_SUBTYPE_ARM64_ALL, MH_OBJECT, 4, cmds, MH_SUBSECTIONS_VIA_SYMBOLS, 0};
    struct segment_command_64 g = {LC_SEGMENT_64, (u32)(sizeof g + nsec * sizeof(struct section_64)), "", 0, vm, data, vm, 7, 7, (u32)nsec, 0};
    struct section_64 c[4] = {
        {"__text", "__TEXT", 0, o->text.n, data, 2, r_text, o->rtext.n, S_REGULAR | S_ATTR_PURE_INSTRUCTIONS | S_ATTR_SOME_INSTRUCTIONS},
        {"__cstring", "__TEXT", a_str, str.n, data + a_str, 0, 0, 0, S_CSTRING_LITERALS},
        {"__compact_unwind", "__LD", a_unw, o->unwind.n, data + a_unw, 3, r_unw, o->runwind.n, S_REGULAR | S_ATTR_DEBUG},
        {"__gcc_except_tab", "__TEXT", a_exc, o->exc.n, data + a_exc, 2, r_exc, o->rexc.n, S_REGULAR}};
    struct build_version_command v = {LC_BUILD_VERSION, sizeof v, PLATFORM_MACOS, 14 << 16, 0, 0};
    struct symtab_command st = {LC_SYMTAB, sizeof st, symoff, syms.n / (u32)sizeof(struct nlist_64), stroff, names.n};
    struct dysymtab_command d = {.cmd = LC_DYSYMTAB, .cmdsize = sizeof d, .nlocalsym = nloc, .iextdefsym = nloc, .nextdefsym = o->ndef, .iundefsym = nloc + o->ndef, .nundefsym = nund};
    put_n(&out, &h, sizeof h); put_n(&out, &g, sizeof g); put_n(&out, c, (u32)(nsec * sizeof *c)); put_n(&out, &v, sizeof v); put_n(&out, &st, sizeof st); put_n(&out, &d, sizeof d);
    while (out.n < data) put1(&out, 0);
    put_rels(&rels, &o->rtext, place, o->of); put_rels(&rels, &o->runwind, place, o->of); put_rels(&rels, &o->rexc, place, o->of);
    /* (sizes and places are 32 bits in the format: an object is far below them, occ_mac.PER_FILE) */
    FILE *w = fopen(path, "wb"); int bad = !w; static const u8 zero[8];
    if (w) {
        fwrite(out.p, 1, out.n, w); fwrite(o->text.p, 1, o->text.n, w); fwrite(str.p, 1, str.n, w); fwrite(zero, 1, a_unw - a_str - str.n, w);
        fwrite(o->unwind.p, 1, o->unwind.n, w); fwrite(o->exc.p, 1, o->exc.n, w); fwrite(zero, 1, r_text - data - vm, w);
        fwrite(rels.p, 1, rels.n, w); fwrite(syms.p, 1, syms.n, w); fwrite(names.p, 1, names.n, w);
        bad = ferror(w); bad |= fclose(w);
    }
    free(str.p); free(names.p); free(syms.p); free(rels.p); free(out.p); free(place); free(defat);
    return bad;
}
