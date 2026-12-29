/* A Skyline plugin's own file (.nro), opened as it is: the module table the loader wants (module.h) and the image to map,
 * made here at start instead of by a build (tools/recomp.py module_table, write_image; tools/plugin_eh.py for the unwind
 * tables). Its code then runs live (hle_live.c). Windows. */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "host.h"

#ifdef _WIN32
typedef struct Buf { u8 *p; size_t n, cap; int bad; } Buf;
static void put(Buf *b, const void *p, size_t n) {
    if (b->bad) return;
    if (b->n + n > b->cap) {
        size_t cap = (b->n + n) * 2 + 256;
        u8 *more = realloc(b->p, cap);
        if (!more) { b->bad = 1; return; }
        b->p = more; b->cap = cap;
    }
    if (p) memcpy(b->p + b->n, p, n); else memset(b->p + b->n, 0, n);
    b->n += n;
}
static void put32(Buf *b, u32 v) { put(b, &v, 4); }
static void put8(Buf *b, u8 v) { put(b, &v, 1); }
static void uleb(Buf *b, u64 v) { do { u8 x = v & 0x7F; v >>= 7; put8(b, (u8)(x | (v ? 0x80 : 0))); } while (v); }

/* ---- unwind tables: tools/plugin_eh.py, the same rules ------------------------------- */
typedef struct Frame { u32 prologue; int reg; i64 cfa; i64 saved[80]; u8 has[80]; } Frame;   /* (DWARF registers: x19-x30, 72-79 = d8-d15) */
static i64 sx(u32 v, int bits) { return (i64)((u64)v << (64 - bits)) >> (64 - bits); }

static int stores(u32 w, int reg[2], i64 at[2], i64 *wb) {   /* a store to [sp]: how many registers, 0 if it is none */
    *wb = 0;
    if (((w >> 27) & 7) == 5 && !((w >> 25) & 1) && !((w >> 22) & 1) && ((w >> 5) & 31) == 31) {   /* stp */
        u32 opc = w >> 30, v = (w >> 26) & 1, mode = (w >> 23) & 3;
        if (!((opc == 2 && !v) || (opc == 1 && v)) || (mode != 2 && mode != 3)) return 0;
        i64 imm = sx((w >> 15) & 0x7F, 7) * 8;
        int base = v ? 64 : 0;
        reg[0] = base + (int)(w & 31); reg[1] = base + (int)((w >> 10) & 31);
        at[0] = mode == 3 ? 0 : imm; at[1] = at[0] + 8;
        if (mode == 3) *wb = imm;
        return 2;
    }
    if (((w >> 5) & 31) != 31) return 0;
    if ((w & 0xFFE00C00) == 0xF8000C00 || (w & 0xFFE00C00) == 0xFC000C00) {   /* str x|d, [sp, #imm]! */
        reg[0] = (int)(w & 31) + ((w >> 26) & 1 ? 64 : 0); at[0] = 0; *wb = sx((w >> 12) & 0x1FF, 9);
        return 1;
    }
    if ((w & 0xFFC00000) == 0xF9000000 || (w & 0xFFC00000) == 0xFD000000) {   /* str x|d, [sp, #imm] */
        reg[0] = (int)(w & 31) + ((w >> 26) & 1 ? 64 : 0); at[0] = (i64)((w >> 10) & 0xFFF) * 8;
        return 1;
    }
    return 0;
}

static void describe(const u8 *img, u64 text, u64 start, u64 size, int depth, Frame *f) {
    i64 sp = 0, fp_at = 0;
    int fp = 0;
    u64 end = start;
    memset(f, 0, sizeof *f);
    for (u64 pc = start; pc < start + size && pc < start + 0x200 && pc + 4 <= text;) {
        u32 w = *(const u32 *)(img + pc);
        int reg[2]; i64 at[2], wb;
        pc += 4;
        int n = stores(w, reg, at, &wb);
        if (n) {
            sp += wb;
            for (int i = 0; i < n; i++)
                if (((reg[i] >= 19 && reg[i] <= 30) || (reg[i] >= 72 && reg[i] <= 79)) && !f->has[reg[i]]) { f->has[reg[i]] = 1; f->saved[reg[i]] = sp + at[i]; }
            end = pc;
        } else if ((w & 0xFF8003FF) == 0xD10003FF) {   /* sub sp, sp, #imm */
            sp -= (i64)((w >> 10) & 0xFFF) << ((w >> 22) & 1 ? 12 : 0);
            end = pc;
        } else if ((w & 0xFF8003FF) == 0x910003FD) {   /* add x29, sp, #imm */
            fp = 1; fp_at = sp + ((i64)((w >> 10) & 0xFFF) << ((w >> 22) & 1 ? 12 : 0));
            end = pc;
        } else if ((w & 0xFC000000) == 0x94000000) {   /* bl: an outlined part of the prologue? */
            u64 t = pc - 4 + (u64)(sx(w & 0x3FFFFFF, 26) * 4);
            if (!depth && t < text) {
                Frame more;
                describe(img, text, t, 0x40, 1, &more);
                for (int r = 0; r < 80; r++) if (more.has[r] && !f->has[r]) { f->has[r] = 1; f->saved[r] = sp + more.saved[r]; }
            }
            break;
        } else if ((w & 0x7C000000) == 0x14000000 || (w & 0xFFFFFC1F) == 0xD65F0000 || (w & 0xFFFFFC1F) == 0xD61F0000 || (w & 0xFFFFFC1F) == 0xD63F0000)
            break;
    }
    f->prologue = (u32)(end - start);
    f->reg = fp ? 29 : 31;
    f->cfa = fp ? -fp_at : -sp;
}

static void frame_entry(Buf *b, u64 section, u32 start, u32 size, const Frame *f) {
    Buf ins = {0};
    u32 delta = f->prologue / 4;
    if (delta) {
        if (delta < 0x40) put8(&ins, (u8)(0x40 | delta));
        else { u16 d = (u16)delta; put8(&ins, 0x03); put(&ins, &d, 2); }
        put8(&ins, 0x0C); uleb(&ins, (u64)f->reg); uleb(&ins, (u64)f->cfa);
        for (int r = 0; r < 80; r++)
            if (f->has[r] && f->saved[r] < 0 && !(-f->saved[r] % 8)) {
                if (r < 64) put8(&ins, (u8)(0x80 | r)); else { put8(&ins, 0x05); uleb(&ins, (u64)r); }
                uleb(&ins, (u64)(-f->saved[r] / 8));
            }
    }
    while ((13 + ins.n) % 4) put8(&ins, 0);
    u32 at = (u32)b->n;
    put32(b, (u32)(13 + ins.n)); put32(b, at + 4);
    put32(b, start - (u32)(section + at + 8)); put32(b, size);
    put8(b, 0);
    put(b, ins.p, ins.n);
    if (ins.bad) b->bad = 1;
    free(ins.p);
}

/* ---- the module ----------------------------------------------------------------------- */
typedef struct LiveNro { RtModule mod; u8 *image; u32 ro; struct LiveNro *next; } LiveNro;
static LiveNro *opened;

const u8 *live_nro_image(const RtModule *m) {   /* (host.c map_module: in place of <name>.reloc.bin) */
    for (LiveNro *l = opened; l; l = l->next) if (&l->mod == m) return l->image;
    return NULL;
}

static int by_address(const void *a, const void *b) { u32 x = *(const u32 *)a, y = *(const u32 *)b; return x < y ? -1 : x > y; }

static const char *no(const char *path, const char *why) {
    fprintf(stderr, "[live] %s is left out: %s\n", path, why);
    return NULL;
}

/* A plugin from its bytes (`path`: what the log calls it), its image made for `base`. name: the module's name, or NULL: the
 * one inside. NULL when it is not a plugin, said in the log. Every offset it gives is checked against its size: mods come
 * from anywhere. */
const RtModule *live_nro_image_open(const u8 *raw, u64 len, const char *path, const char *name, u64 base) {
    if (len < 0x80) return (void *)no(path, "it is no plugin");
#define U32(a) (*(const u32 *)(img + (a)))
#define U64(a) (*(const u64 *)(img + (a)))
#define FAIL(why) do { free(img); free(starts); free(funcs.p); free(exports.p); free(imports.p); free(weak.p); free(relocs.p); free(eh.p); free(frames.p); return (void *)no(path, why); } while (0)
    const u8 *h = raw;
    u32 magic = *(const u32 *)(h + 0x10), text = *(const u32 *)(h + 0x24), text_at = *(const u32 *)(h + 0x20);
    u32 ro = *(const u32 *)(h + 0x28), ro_size = *(const u32 *)(h + 0x2C), data = *(const u32 *)(h + 0x30), data_size = *(const u32 *)(h + 0x34), bss = *(const u32 *)(h + 0x38);
    u64 end = (u64)data + data_size, mem_end = end + bss;
    if (magic != 0x304F524E || text_at || (text & 3) || (u64)ro + ro_size > data || text > ro || end > (u64)len || mem_end > 0x20000000) {
        return (void *)no(path, "it is not a plugin (NRO), or is cut short");
    }
    u8 *img = calloc(1, (size_t)mem_end + 16);
    if (!img) return (void *)no(path, "no memory for it");
    memcpy(img, raw, (size_t)end);
    u32 *starts = NULL;
    Buf funcs = {0}, exports = {0}, imports = {0}, weak = {0}, relocs = {0}, eh = {0}, frames = {0};

    u32 mod0 = U32(4);
    if ((u64)mod0 + 0x1C > end || U32(mod0) != 0x30444F4D) FAIL("it has no module header (MOD0)");
    u64 dyn[32] = {0}, at = (u64)mod0 + U32(mod0 + 4);
    for (;; at += 16) {
        if (at + 16 > end) FAIL("its dynamic section runs out of the file");
        if (!U64(at)) break;
        if (U64(at) < 32 && !dyn[U64(at)]) dyn[U64(at)] = U64(at + 8);
    }
    for (int t = 0; t < 32; t++) if ((t == 2 || (t >= 4 && t <= 8) || t == 10 || t == 12 || t == 23) && dyn[t] > 0x20000000) FAIL("its dynamic section makes no sense");   /* (no sum below wraps) */
    u64 bss_end = (u64)mod0 + U32(mod0 + 12);   /* (within what the header gives, or the image grows to it) */
    if (bss_end > mem_end) {
        if (bss_end > 0x20000000) FAIL("its data is too large");
        u8 *more = realloc(img, (size_t)bss_end + 16);
        if (!more) FAIL("no memory for it");
        img = more;
        memset(img + mem_end, 0, (size_t)(bss_end + 16 - mem_end));
        mem_end = bss_end;
    }
    u64 symtab = dyn[6], strtab = dyn[5], strsz = dyn[10];
    u64 nsyms = dyn[4] && dyn[4] + 8 <= end ? U32(dyn[4] + 4) : strtab > symtab ? (strtab - symtab) / 24 : 0;
    if ((symtab & 7) || symtab + nsyms * 24 > end || strtab >= end || !strsz || strtab + strsz > end || img[strtab + strsz - 1]) FAIL("its symbols run out of the file");
#define NAME(i) (U32(symtab + (i) * 24) < strsz ? (const char *)img + strtab + U32(symtab + (i) * 24) : "")

    /* functions: exports, code pointers in its data, and what it calls (tools/funcs.py). Only for the unwind tables and for
     * the hooks others put on it: any other address is made an entry when something calls it. */
    size_t cap = 4096, n = 0;
    starts = malloc(cap * sizeof *starts);
#define START(a) do { u64 a_ = (a); if (a_ < text && !(a_ & 3)) { if (n == cap) { u32 *m_ = realloc(starts, (cap *= 2) * sizeof *starts); if (!m_) FAIL("no memory for it"); starts = m_; } starts[n++] = (u32)a_; } } while (0)
    if (!starts) FAIL("no memory for it");
    START(dyn[12]);
    for (u64 i = 1; i < nsyms; i++) {
        u64 s = symtab + i * 24;
        const char *nm = NAME(i);
        if (!*nm || !*(const u16 *)(img + s + 6)) continue;   /* (imported: no section) */
        char *kept = _strdup(nm);
        RtSym e = {kept, base + U64(s + 8)};
        put(&exports, &e, sizeof e);
        if ((img[s + 4] & 15) == 2) START(U64(s + 8));
    }
    u32 *slot_of = calloc((size_t)nsyms + 1, sizeof *slot_of), import_n = 0;   /* (symbol -> its import + 1) */
    if (!slot_of) FAIL("no memory for it");
    static const int TABLES[2][2] = {{7, 8}, {23, 2}};
    for (int t = 0; t < 2; t++) {
        u64 a = dyn[TABLES[t][0]], size = dyn[TABLES[t][1]];
        if (!a) continue;
        if ((a & 7) || a + size > end) { free(slot_of); FAIL("its relocations run out of the file"); }
        for (u64 r = a; r + 24 <= a + size; r += 24) {
            u64 off = U64(r), info = U64(r + 8), addend = U64(r + 16), sym = info >> 32;
            if (off > mem_end - 8) { free(slot_of); FAIL("a relocation is outside of it"); }
            if ((u32)info == 1027) { START(addend); addend += base; memcpy(img + off, &addend, 8); continue; }
            if (sym >= nsyms || ((u32)info != 257 && (u32)info != 1025 && (u32)info != 1026)) { free(slot_of); FAIL("a relocation of a kind the loader does not have"); }
            if (!slot_of[sym]) {
                char *kept = _strdup(NAME(sym));
                u8 w = img[symtab + sym * 24 + 4] >> 4 == 2;
                put(&imports, &kept, sizeof kept);
                put8(&weak, w);
                slot_of[sym] = ++import_n;
            }
            RtReloc e = {off, (i64)addend, slot_of[sym] - 1};
            put(&relocs, &e, sizeof e);
        }
    }
    free(slot_of);
    for (u64 a = 0; a < text; a += 4) {
        u32 w = U32(a);
        if ((w & 0xFC000000) == 0x94000000) START(a + (u64)(sx(w & 0x3FFFFFF, 26) * 4));
        else if ((w & 0x9F000000) == 0x10000000) {   /* adr: a function's address taken (a Rust plugin's hooks, in its own code) */
            u64 to = a + (u64)sx(((w >> 5) & 0x7FFFF) << 2 | ((w >> 29) & 3), 21);
            if (to < text && !(to & 3) && to >= 4) {   /* (its own code: only where a function plainly begins) */
                u32 before = U32(to - 4), first = U32(to);
                int ended = (before & 0xFC000000) == 0x14000000 || (before & 0xFFFFFC1F) == 0xD65F0000 || (before & 0xFFFFFC1F) == 0xD61F0000 || (before & 0xFFE0001F) == 0xD4200000;
                int begins = (first & 0xFF8003FF) == 0xD10003FF || (first & 0xFFC07C00) == 0xA9807C00 || ((first & 0xFFC003E0) == 0xA98003E0) || (first & 0xFFE00FE0) == 0xF8000FE0;
                if (ended && begins) START(to);
            }
        }
    }
    qsort(starts, n, sizeof *starts, by_address);
    size_t kept = 0;
    for (size_t i = 0; i < n; i++) if (!kept || starts[i] != starts[kept - 1]) starts[kept++] = starts[i];
    n = kept;
    for (size_t i = 0; i < n; i++) { RtFunc e = {base + starts[i], NULL}; put(&funcs, &e, sizeof e); }   /* (live: the entry is made by address) */

    /* unwind tables, when it has none of its own (Rust plugins) */
    u64 hdr0 = (u64)mod0 + U32(mod0 + 16), hdr1 = (u64)mod0 + U32(mod0 + 20);
    u64 image_size = mem_end;
    if (!(hdr1 > hdr0 && hdr1 <= end && img[hdr0] == 1)) {
        u64 at_ = (mem_end + 15) & ~15ull, hdr_size = 12 + 8ull * n, frame_at = at_ + ((hdr_size + 15) & ~15ull);
        static const u8 CIE[] = {0, 0, 0, 0, 1, 'z', 'R', 0, 4, 0x78, 30, 1, 0x1B, 0x0C, 31, 0};   /* (code 4, data -8, lr; def_cfa sp, 0) */
        put32(&frames, sizeof CIE); put(&frames, CIE, sizeof CIE);
        u8 head[4] = {1, 0x1B, 0x03, 0x3B};
        put(&eh, head, 4); put32(&eh, (u32)(frame_at - (at_ + 4))); put32(&eh, (u32)n);
        for (size_t i = 0; i < n; i++) {
            Frame fr;
            u32 size = (i + 1 < n ? starts[i + 1] : text) - starts[i];
            describe(img, text, starts[i], size, 0, &fr);
            put32(&eh, starts[i] - (u32)at_); put32(&eh, (u32)(frame_at + frames.n - at_));
            frame_entry(&frames, frame_at, starts[i], size, &fr);
        }
        put32(&frames, 0);
        put(&eh, NULL, (size_t)(frame_at - at_) - eh.n);
        put(&eh, frames.p, frames.n);
        if (eh.bad || frames.bad) FAIL("no memory for it");
        u8 *more = realloc(img, (size_t)(at_ + eh.n));
        if (!more) FAIL("no memory for it");
        img = more;
        memset(img + mem_end, 0, (size_t)(at_ - mem_end));
        memcpy(img + at_, eh.p, eh.n);
        image_size = at_ + eh.n;
        u32 lo = (u32)at_ - mod0, hi = (u32)(at_ + hdr_size) - mod0;
        memcpy(img + mod0 + 16, &lo, 4); memcpy(img + mod0 + 20, &hi, 4);
    }
    if (funcs.bad || exports.bad || imports.bad || weak.bad || relocs.bad) FAIL("no memory for it");

    char id[65];
    for (int i = 0; i < 32; i++) snprintf(id + 2 * i, 3, "%02X", img[0x40 + i]);
    for (int k = 64; k > 1 && id[k - 1] == '0'; k--) id[k - 1] = 0;
    /* Movesets made from one template all have its name inside ("smashline_test"), and Smashline goes by that name: the second
     * one was taken for the first, and its fighter never came. A name already here ends in a number of its own. */
    if (ro + 8 <= end && U32(ro + 4) > 1 && U32(ro + 4) < 0x200 && (u64)ro + 8 + U32(ro + 4) <= end) {
        u32 n_ = U32(ro + 4);
        char *own = (char *)img + ro + 8;
        for (u32 k = 2; k < 100; k++) {
            int taken = 0;
            for (LiveNro *l = opened; l && !taken; l = l->next)
                taken = l->ro + 8 + n_ <= l->mod.image_size && *(const u32 *)(l->image + l->ro + 4) == n_ && !memcmp(l->image + l->ro + 8, own, n_);
            if (!taken) break;
            if (k < 10) own[n_ - 1] = (char)('0' + k);
            else if (n_ > 2) { own[n_ - 2] = (char)('0' + k / 10); own[n_ - 1] = (char)('0' + k % 10); }
        }
    }
    char inside[64];   /* (the name in it: its file's, on the machine that made it) */
    if (!name) {
        u32 n_ = ro + 8 <= end ? U32(ro + 4) : 0, k = 0;
        const char *s = n_ && n_ < 0x200 && (u64)ro + 8 + n_ <= end ? (const char *)img + ro + 8 : "plugin";
        u32 len_ = s[0] == 'p' && n_ >= 0x200 ? 6 : n_ ? n_ : 6, from = 0;
        for (u32 i = 0; i < len_ && s[i]; i++) if (s[i] == '/' || s[i] == '\\') from = i + 1;
        for (u32 i = from; i < len_ && s[i] && s[i] != '.' && k < sizeof inside - 1; i++) {
            char ch = s[i] >= 'A' && s[i] <= 'Z' ? (char)(s[i] + 32) : s[i];
            inside[k++] = (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') ? ch : '_';
        }
        inside[k] = 0;
        name = k ? inside : "plugin";
    }
    LiveNro *l = calloc(1, sizeof *l);
    if (!l) FAIL("no memory for it");
    l->image = img;
    l->ro = ro;
    l->mod = (RtModule){.name = _strdup(name), .base = base, .image_size = image_size, .text_size = text, .init = base + dyn[12],
                        .funcs = (const RtFunc *)(void *)funcs.p, .func_count = (u32)n,
                        .exports = (const RtSym *)(void *)exports.p, .export_count = (u32)(exports.n / sizeof(RtSym)),
                        .imports = (const char *const *)(void *)imports.p, .import_weak = weak.p, .import_count = import_n,
                        .relocs = (const RtReloc *)(void *)relocs.p, .reloc_count = (u32)(relocs.n / sizeof(RtReloc)), .build_id = _strdup(id)};
    l->next = opened;
    opened = l;
    free(starts); free(eh.p); free(frames.p);
    return &l->mod;
}

const RtModule *live_nro_open(const char *path, const char *name, u64 base) {
    FILE *f = fopen(path, "rb");
    if (!f) return (void *)no(path, "it cannot be opened");
    fseek(f, 0, SEEK_END);
    long len = ftell(f);
    rewind(f);
    u8 *raw = len > 0 && len < 512 << 20 ? malloc((size_t)len) : NULL;
    size_t got = raw ? fread(raw, 1, (size_t)len, f) : 0;
    fclose(f);
    const RtModule *m = raw && got == (size_t)len ? live_nro_image_open(raw, got, path, name, base) : (void *)no(path, "it cannot be read");
    free(raw);
    return m;
}
#endif
