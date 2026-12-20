/* The GPU: Tegra X1 (Maxwell, GM20B) command processing.
 *
 * Channels receive GPFIFO entries, each pointing at a command list in GPU virtual memory.
 * A command list is a stream of method calls: a header word naming a register (method), a
 * subchannel and a count, followed by argument words. Method 0 binds an engine class to a
 * subchannel; methods below 0x40 belong to the channel's host FIFO itself.
 *
 * Every write lands in the engine's register file. Methods with side effects are executed:
 *   - semaphore releases (host FIFO, 3D reports, compute, DMA): the driver's fences are
 *     values the GPU writes to memory, and it waits for them
 *   - sync point increments
 *   - memory writes: inline uploads (I2M), constant buffer data, linear DMA copies
 *   - macros (the 3D engine's MME), which expand into further method calls
 * Rendering itself (draws, clears, 2D blits, compute dispatch) is counted, not executed -
 * that is the job of a rendering back end built on this state. */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>

#include "gpu_backend.h"

enum { CLASS_FIFO = 0xB06F, CLASS_3D = 0xB197, CLASS_COMPUTE = 0xB1C0, CLASS_DMA = 0xB0B5, CLASS_I2M = 0xA140,
       CLASS_2D = 0x902D };

/* The 3D engine's macro unit (MME): small programs uploaded by the driver and called through
 * methods 0xE00+ - NVN issues its draws and much of its state through them. */
typedef struct Mme { u32 code[0x2000]; u32 start[0x80]; u32 *params; u32 nparams, cap; u32 calling; } Mme;
typedef struct Engine {
    u32 cls; u32 regs[0x1000]; u32 i2m_pos; Mme *mme; CbBinding cb[STAGES][18]; int indexed;
    int pend_draw, pend_indexed, pend_saw_inc_begin;
    u32 pend_instances, pend_first_begin, pend_count, pend_first;
} Engine;
typedef struct Channel { Engine *sub[8]; u32 fifo[0x40]; } Channel;

static Channel channels[256];
volatile int gpu_job_hidden;   /* (gpu_queue.c, run-ahead: a submission of a frame never shown: its draws and clears left out) */
u64 gpu_stat_lists, gpu_stat_batches, gpu_stat_draws, gpu_stat_methods, gpu_stat_dispatches;

/* SSBU_LAT_TRACE (ipc_vi.c, tools/latency_trace.py): which of the game's logic frames drew each colour target last - the
 * picture's own frame. A submission carries the logic frame the game was on when it submitted it (gpu_lat_job_tick:
 * gpu_queue.c, hle_nv.c); each draw, clear and 2D blit that ran (not a hidden one) notes it on its targets once it is
 * recorded (also one the back end then left out: that frame meant to draw there), and the back end's present asks for the target it shows (gpu_lat_shown_note, under its own lock: what the
 * picture holds when it is composed). Off (gpu_lat_on 0): one branch a draw. */
volatile int gpu_lat_on;
volatile u32 gpu_lat_job_tick;
volatile u32 gpu_lat_shown_tick;
volatile int gpu_lat_shown_known;
#define LATT 64
static u64 latt_g[LATT];
static u32 latt_tick[LATT], latt_next;
static SRWLOCK latt_lock = SRWLOCK_INIT;
static void lat_note(u64 g) {
    if (!g) return;
    u32 t = gpu_lat_job_tick;
    AcquireSRWLockExclusive(&latt_lock);
    u32 i = 0;
    while (i < LATT && latt_g[i] != g) i++;
    if (i == LATT) { i = latt_next; latt_next = (latt_next + 1) % LATT; latt_g[i] = g; }
    latt_tick[i] = t;
    ReleaseSRWLockExclusive(&latt_lock);
}
static void lat_note_draw(const u32 *regs) {
    u32 sel = regs[M_CT_SELECT], count = sel & 15;
    for (u32 i = 0; i < count && i < 8; i++) {
        u32 ct = (sel >> (4 + 3 * i)) & 7;
        u64 va = (u64)regs[M_CT(ct)] << 32 | regs[M_CT(ct) + 1];
        if (va && regs[M_CT(ct) + 4]) lat_note(gpu_va_to_guest(va));
    }
}
static void lat_note_clear(const u32 *regs, u32 arg) {
    u32 rt = (arg >> 6) & 0xF;
    if ((arg & 0x3C) && rt < 8) lat_note(gpu_va_to_guest((u64)regs[M_CT(rt)] << 32 | regs[M_CT(rt) + 1]));
}
void gpu_lat_shown_note(u64 guest_addr) {
    if (!gpu_lat_on) return;
    int known = 0;
    u32 t = 0;
    AcquireSRWLockShared(&latt_lock);
    for (u32 i = 0; i < LATT; i++) if (latt_g[i] == guest_addr) { t = latt_tick[i]; known = 1; break; }
    ReleaseSRWLockShared(&latt_lock);
    gpu_lat_shown_tick = t;
    gpu_lat_shown_known = known;
}

static u64 guest(u64 va) {
    u64 g = gpu_va_to_guest(va);
    if (!g) {
        static int warned;
        if (warned++ < 8) fprintf(stderr, "[gpu] access to unmapped GPU address %#llx\n", va);
    }
    return g;
}

static void write32(u64 va, u32 value) { u64 g = guest(va); if (g) { st32(g, value); gpu_rb_wrote(g, 4); } }
static void write64(u64 va, u64 value) { u64 g = guest(va); if (g) { st64(g, value); gpu_rb_wrote(g, 8); } }

/* The GPU's clock: rt_now_ns, but in a rollback fight (SSBU_RB) the kernel's fixed clock, so that
 * a frame run again reads the same times (kernel.c, "rollback: the fixed clock"). hle_nv.c's
 * GetGpuTime asks it too. */
int kernel_rb_gpu_clock(u64 *fixed_ns, i64 *off);
u64 rb_gpu_ns(void) {
    u64 fixed;
    i64 off;
    return kernel_rb_gpu_clock(&fixed, &off) ? fixed : rt_now_ns() + (u64)off;
}
static u64 timestamp(void) { return rb_gpu_ns() * 384 / 625; }   /* GPU timer ticks at 19.2 MHz * 32 / 1.6 */

/* A semaphore release: one word, or four words (payload, padding, 64-bit timestamp). The
 * payload goes last, after a release fence: a guest thread that sees it reads what the work
 * before it wrote (copies, the timestamp), which a weakly ordered host (arm64) would otherwise
 * let it see later. */
static void release(u64 va, u32 payload, int four_words) {
    if (four_words) {
        write64(va + 8, timestamp());
        write32(va + 4, 0);
    }
    __atomic_thread_fence(__ATOMIC_RELEASE);
    write32(va, payload);
    gfx_guest_wrote(va, four_words ? 16 : 4);
    gpu_rb_semaphore(gpu_va_to_guest(va));
}

static void syncpoint_increment(u32 id) {
    if (id < SYNCPT_MAX) {
        u32 value = gpu_syncpt_add(&gpu_syncpt_min[id], 1);
        gpu_syncpt_advance(&gpu_syncpt_max[id], value);
    }
}

/* ---- per-engine side effects ----------------------------------------------------- */
static void fifo_method(Channel *ch, u32 method, u32 arg) {
    ch->fifo[method] = arg;
    switch (method) {
    case 0x07: {   /* SEMAPHORED: execute; A/B hold the address, C the payload */
        u64 va = (u64)(ch->fifo[0x04] & 0xFF) << 32 | ch->fifo[0x05];
        u32 op = arg & 0x1F;
        if (op == 2) release(va, ch->fifo[0x06], !(arg & (1u << 24)));
        break;   /* acquires: the GPU waits for a value; everything before has already run */
    }
    case 0x1D:     /* SYNCPOINTB: bit 0 increment, bits 8-15 the sync point */
        if (arg & 1) syncpoint_increment((arg >> 8) & 0xFF);
        break;
    }
}

/* debug: SSBU_GPU_WATCH=<GPU address> logs the uploads (inline or constant buffer) that cover it */
static u64 gpu_watch(void) {
    static int checked;
    static u64 v;
    if (!checked++ && getenv("SSBU_GPU_WATCH")) v = strtoull(getenv("SSBU_GPU_WATCH"), NULL, 0);
    return v;
}

static void i2m_load(Engine *e, u32 base, u32 arg) {   /* the I2M register block, at `base` */
    u64 dst = (u64)e->regs[base + 2] << 32 | e->regs[base + 3];
    u32 line = e->regs[base + 0];
    u64 w = gpu_watch();
    if (w && e->i2m_pos == 0 && w >= dst && w < dst + (u64)line * (e->regs[base + 1] ? e->regs[base + 1] : 1))
        fprintf(stderr, "[gpu] I2M to %#llx: %u bytes x %u lines, launch %#x (class %#x)\n", dst, line, e->regs[base + 1],
                e->regs[base + 0xC], e->cls);
    if (e->i2m_pos < line * (e->regs[base + 1] ? e->regs[base + 1] : 1)) {
        u32 pitch = e->regs[base + 4] ? e->regs[base + 4] : line;
        u32 y = e->i2m_pos / (line ? line : 1), x = e->i2m_pos % (line ? line : 1);
        u64 g = guest(dst + (u64)y * pitch + x);
        if (g) {
            u32 n = line - x < 4 ? line - x : 4;
            memcpy(P(void, g), &arg, n);
            gpu_rb_wrote(g, n);
            gfx_stream_wrote(dst + (u64)y * pitch + x, n);
        }
    }
    e->i2m_pos += 4;
}

/* The copy engine (class B0B5). A copy moves LINE_COUNT lines of LINE_LENGTH_IN elements
 * between two surfaces, each either pitch linear (OFFSET + y * PITCH) or block linear (GOBs
 * of 64 bytes x 8 rows stacked in blocks; the surface described at 0x1C3/0x1CA: block size,
 * width, height, depth, layer, origin). With remapping, an element is several components
 * which may be rearranged or replaced by constants (that is how the driver fills memory);
 * without, an element is a byte. */
typedef struct DmaSurface { u64 base; int pitch_linear; u32 pitch, width, height, depth, layer, bh, bd, ox, oy; } DmaSurface;

static u64 dma_address(const DmaSurface *s, u32 x, u32 y) {   /* x in bytes */
    if (s->pitch_linear) return s->base + (u64)y * s->pitch + x;
    u32 gobs_x = (s->width + 63) / 64, block_rows = 8u << s->bh;
    u64 block = 512ull << (s->bh + s->bd);
    u64 slice = (u64)gobs_x * ((s->height + block_rows - 1) / block_rows) * block;
    x += s->ox;
    y += s->oy;
    u32 yin = y % block_rows;
    return s->base + slice * s->layer + ((u64)(y / block_rows) * gobs_x + x / 64) * block + (yin / 8) * 512ull +
           ((x % 64) / 32) * 256 + ((yin % 8) / 2) * 64 + ((x % 32) / 16) * 32 + (yin % 2) * 16 + (x % 16);
}

static void dma_surface(Engine *e, DmaSurface *s, u64 base, int pitch_linear, u32 pitch, u32 r) {
    u32 block = e->regs[r];
    *s = (DmaSurface){base, pitch_linear, pitch, e->regs[r + 1], e->regs[r + 2], e->regs[r + 3], e->regs[r + 4],
                      (block >> 4) & 15, (block >> 8) & 15, e->regs[r + 5] & 0xFFFF, e->regs[r + 5] >> 16};
    if (s->bh > 5) s->bh = 5;
    if (s->bd > 5) s->bd = 5;
}

#ifndef __APPLE__
/* Windows/Linux read a picture back only where the 2D engine has written one (a Mii fighter's icon), so
 * other copies are untouched. SSBU_NO_PICTURE_READBACK=1: never (to rule this out). */
static u64 blit_dst[8];
static u32 blit_dst_next;
static void blit_note(u64 g) {
    if (!g) return;
    for (u32 i = 0; i < 8; i++) if (blit_dst[i] == g) return;
    blit_dst[blit_dst_next++ & 7] = g;
}
/* (one copy per picture: once it is in guest memory the address is forgotten, whatever it holds later) */
static void blit_forget(u64 g) {
    for (u32 i = 0; i < 8; i++) if (blit_dst[i] == g) blit_dst[i] = 0;
}
static int readback_wanted(u64 g) {
    static int off = -1;
    if (off < 0) { const char *v = getenv("SSBU_NO_PICTURE_READBACK"); off = v && atoi(v) != 0; }
    if (off) return 0;
    for (u32 i = 0; i < 8; i++) if (blit_dst[i] == g) return 1;
    return 0;
}
#endif

/* A picture the GPU drew where a copy reads (a Mii fighter's icon, shrunk by the 2D engine, then
 * copied out to be saved): only the host has it, so it is written into guest memory first, in the
 * copy's layout of its source (the surface's own, from its start). */
static void surface_to_guest(const DmaSurface *src) {
    static u64 count, total_ns;
    u32 w, h;
    u8 *px;
    u64 g = guest(src->base);
    if (!g) return;
#ifndef __APPLE__
    if (!readback_wanted(g)) return;
#endif
    u64 t0 = rt_clock_ns();
    if (!gfx_surface_pixels(g, &w, &h, &px)) return;
    /* (block linear only; width in bytes, or in elements for a remapped copy. A picture the host kept for this address long ago, the memory since used for something else: only a copy of the
     * surface's own size is a copy of that picture) */
    if (!src->pitch_linear && ((src->width != w * 4 && src->width != w) || (src->height && src->height != h))) {
        static int skipped;
        if (skipped++ < 8) fprintf(stderr, "[gpu] copy engine: %ux%u picture at %#llx not read back: the copy's source is %ux%u (%s)\n", w, h, g,
                                   src->width, src->height, src->pitch_linear ? "pitch linear" : "block linear");
        free(px);
        return;
    }
    DmaSurface s = *src;
    s.ox = s.oy = 0;
    if (!s.pitch_linear && s.width < w * 4) s.width = w * 4;
    for (u32 y = 0; y < h; y++)
        for (u32 x = 0; x < w; x++) {
            u64 d = guest(dma_address(&s, x * 4, y));
            if (d) { memcpy(P(void, d), px + ((u64)y * w + x) * 4, 4); gpu_rb_wrote(d, 4); }
        }
    free(px);
#ifndef __APPLE__
    blit_forget(g);
#endif
    total_ns += rt_clock_ns() - t0;
    if (++count <= 64 || !(count & 63))
        fprintf(stderr, "[gpu] copy engine: read the GPU's %ux%u picture at %#llx back first (copy source %ux%u): %llu read-backs, %.1f ms in all\n",
                w, h, g, src->width, src->height, (unsigned long long)count, total_ns / 1e6);
}

static void dma_launch(Engine *e, u32 arg) {
    u64 src_va = (u64)e->regs[0x100] << 32 | e->regs[0x101], dst_va = (u64)e->regs[0x102] << 32 | e->regs[0x103];
    u32 line = e->regs[0x106], lines = (arg >> 9) & 1 ? e->regs[0x107] : 1;
    int remap = (arg >> 10) & 1;
    u64 w = gpu_watch();
    if (w && w >= dst_va && w < dst_va + (u64)lines * (e->regs[0x105] ? e->regs[0x105] : line) + line)
        fprintf(stderr, "[gpu] copy to %#llx from %#llx: %u x %u, launch %#x\n", dst_va, src_va, line, lines, arg);
    if (gfx_draw_logging())
        fprintf(stderr, "[draw] copy engine: %#llx -> %#llx, %u x %u, launch %#x, pitch %u -> %u\n", src_va, dst_va, line, lines, arg,
                e->regs[0x104], e->regs[0x105]);
    if (arg & 3) {
        DmaSurface src, dst;
        dma_surface(e, &src, src_va, (arg >> 7) & 1, e->regs[0x104], 0x1CA);
        dma_surface(e, &dst, dst_va, (arg >> 8) & 1, e->regs[0x105], 0x1C3);
        surface_to_guest(&src);
        u32 comps = e->regs[0x1C2], csize = ((comps >> 16) & 3) + 1, nsrc = ((comps >> 20) & 3) + 1, ndst = ((comps >> 24) & 3) + 1;
        u32 src_bpe = remap ? csize * nsrc : 1, dst_bpe = remap ? csize * ndst : 1;
        int identity = !remap || (nsrc == ndst && (comps & 0x7777) == (0x3210 & ((1u << (4 * ndst)) - 1)));
        if (remap) {   /* surface widths and origins count elements */
            if (!src.pitch_linear) { src.width *= src_bpe; src.ox *= src_bpe; }
            if (!dst.pitch_linear) { dst.width *= dst_bpe; dst.ox *= dst_bpe; }
        }
        /* data the GPU wrote and keeps (compute results): copied there, or brought back first */
        u64 src_span = src.pitch_linear ? (u64)(lines ? lines - 1 : 0) * src.pitch + (u64)line * src_bpe : 0;
        u64 dst_span = dst.pitch_linear ? (u64)(lines ? lines - 1 : 0) * dst.pitch + (u64)line * dst_bpe : 0;
        if (src.pitch_linear && dst.pitch_linear && identity) {
            for (u32 y = 0; y < lines; y++) {
                u64 sv = src.base + (u64)y * src.pitch, dv = dst.base + (u64)y * dst.pitch;
                if (gfx_copy_resident(dv, sv, (u64)line * src_bpe)) continue;
                u64 s = guest(sv), d = guest(dv);
                if (s && d) { memmove(P(void, d), P(void, s), (size_t)line * src_bpe); gpu_rb_wrote(d, (u64)line * src_bpe); }
                gfx_resident_written(dv, (u64)line * src_bpe);
            }
        } else if (identity) {
            if (src_span) gfx_resident_flush(src.base, src_span);   /* to or from block linear: in runs that stay within 16 bytes */
            u32 bytes = line * src_bpe;
            for (u32 y = 0; y < lines; y++)
                for (u32 x = 0; x < bytes;) {
                    u32 n = 16 - (x % 16);
                    if (!src.pitch_linear) n = 16 - ((x + src.ox) % 16);
                    if (!dst.pitch_linear && 16 - ((x + dst.ox) % 16) < n) n = 16 - ((x + dst.ox) % 16);
                    if (n > bytes - x) n = bytes - x;
                    u64 s = guest(dma_address(&src, x, y)), d = guest(dma_address(&dst, x, y));
                    if (s && d) { memcpy(P(void, d), P(void, s), n); gpu_rb_wrote(d, n); }
                    x += n;
                }
        } else {   /* remapped components, constants included: element by element */
            if (src_span) gfx_resident_flush(src.base, src_span);
            for (u32 y = 0; y < lines; y++)
                for (u32 x = 0; x < line; x++) {
                    u8 in[16] = {0}, out[16];
                    u64 s = guest(dma_address(&src, x * src_bpe, y)), d = guest(dma_address(&dst, x * dst_bpe, y));
                    if (!d) continue;
                    int needs_src = 0;
                    for (u32 k = 0; k < ndst; k++) needs_src |= ((comps >> (4 * k)) & 7) < 4;
                    if (needs_src && s) memcpy(in, P(void, s), src_bpe);
                    memcpy(out, P(void, d), dst_bpe);
                    for (u32 k = 0; k < ndst; k++) {
                        u32 sel = (comps >> (4 * k)) & 7;
                        if (sel < 4) memcpy(out + k * csize, in + sel * csize, csize);
                        else if (sel == 4) memcpy(out + k * csize, &e->regs[0x1C0], csize);
                        else if (sel == 5) memcpy(out + k * csize, &e->regs[0x1C1], csize);
                    }
                    memcpy(P(void, d), out, dst_bpe);
                    gpu_rb_wrote(d, dst_bpe);
                }
        }
        if (dst_span && !(src.pitch_linear && identity)) gfx_resident_written(dst.base, dst_span);   /* (the plain case did it per line) */
        if (!dst.pitch_linear) gfx_guest_wrote(0, 0);   /* (into a block-linear surface: where, exactly, is not worked out) */
    }
    u32 semaphore = (arg >> 3) & 3;
    if (semaphore) release((u64)e->regs[0x90] << 32 | e->regs[0x91], e->regs[0x92], semaphore == 2);
}

static void engine_method(Channel *ch, Engine *e, u32 method, u32 arg);

/* ---- the macro unit -------------------------------------------------------------- */
typedef struct MmeRun { Channel *ch; Engine *e; u32 r[8], method, next, carry; const u32 *params; u32 nparams; } MmeRun;

static void mme_send(MmeRun *m, u32 value) {
    u32 method = m->method & 0xFFF;
    if (method < 0xE00) engine_method(m->ch, m->e, method, value);
    m->method = (m->method & ~0xFFFu) | ((method + ((m->method >> 12) & 0x3F)) & 0xFFF);
}

static u32 mme_fetch(MmeRun *m) { return m->next < m->nparams ? m->params[m->next++] : 0; }

static void mme_result(MmeRun *m, u32 op, u32 dst, u32 result) {
    u32 value = result;
    switch (op) {
    case 0: value = mme_fetch(m); break;                                          /* fetch, ignore result */
    case 1: break;                                                                /* move */
    case 2: m->method = result; break;                                            /* move, set method */
    case 3: value = mme_fetch(m); mme_send(m, result); break;                     /* fetch, send result */
    case 4: mme_send(m, result); break;                                           /* move, send */
    case 5: value = mme_fetch(m); m->method = result; break;                      /* fetch, set method from result */
    case 6: m->method = result; mme_send(m, mme_fetch(m)); break;                 /* move, set method, send fetched */
    case 7: m->method = result; mme_send(m, (result >> 12) & 0x3F); break;        /* move, set method, send bits 12-17 */
    }
    if (dst) m->r[dst] = value;
}

static u32 mme_alu(MmeRun *m, u32 op, u32 a, u32 b) {
    u64 r;
    switch (op) {
    case 0: r = (u64)a + b; m->carry = (u32)(r >> 32); return (u32)r;
    case 1: r = (u64)a + b + m->carry; m->carry = (u32)(r >> 32); return (u32)r;
    case 2: r = (u64)a - b; m->carry = r < 0x100000000ull; return (u32)r;
    case 3: r = (u64)a - b - (m->carry ? 0 : 1); m->carry = r < 0x100000000ull; return (u32)r;
    case 8: return a ^ b;
    case 9: return a | b;
    case 10: return a & b;
    case 11: return a & ~b;
    case 12: return ~(a & b);
    }
    return 0;
}

/* One instruction at pc (in words); returns the next pc, or ~0u when the program ends.
 * Branches and exits have a delay slot (which a branch can annul). */
static u32 mme_step(MmeRun *m, const u32 *code, u32 pc, int delay_slot) {
    u32 op = code[pc & 0x1FFF];
    u32 kind = op & 7, result = (op >> 4) & 7, dst = (op >> 8) & 7;
    u32 a = m->r[(op >> 11) & 7], b = m->r[(op >> 14) & 7];
    i32 imm = (i32)op >> 14;
    switch (kind) {
    case 0: mme_result(m, result, dst, mme_alu(m, (op >> 17) & 31, a, b)); break;
    case 1: mme_result(m, result, dst, a + (u32)imm); break;
    case 2: case 3: case 4: {
        u32 src_bit = (op >> 17) & 31, size = (op >> 22) & 31, dst_bit = (op >> 27) & 31, mask = (1u << size) - 1;
        u32 v = kind == 2 ? (a & ~(mask << dst_bit)) | (((b >> src_bit) & mask) << dst_bit)
              : kind == 3 ? ((b >> (a & 31)) & mask) << dst_bit
                          : ((b >> src_bit) & mask) << (a & 31);
        mme_result(m, result, dst, v);
        break;
    }
    case 5: mme_result(m, result, dst, m->e->regs[(a + (u32)imm) & 0xFFF]); break;
    case 7: {
        int taken = ((op >> 4) & 1) ? a != 0 : a == 0;
        if (taken && !delay_slot) {
            u32 target = pc + (u32)imm;
            if ((op >> 5) & 1) return target;                       /* annulled: no delay slot */
            return mme_step(m, code, pc + 1, 1) == ~0u ? ~0u : target;
        }
        break;
    }
    }
    if ((op >> 7) & 1 && !delay_slot) {                             /* exit, after its delay slot */
        mme_step(m, code, pc + 1, 1);
        return ~0u;
    }
    return pc + 1;
}

static void mme_call(Channel *ch, Engine *e, u32 index, const u32 *params, u32 n) {
    MmeRun m = {ch, e, {0}, 0, 1, 0, params, n};
    m.r[1] = n ? params[0] : 0;
    u32 pc = e->mme->start[index & 0x7F];
    for (u32 steps = 0; pc != ~0u && steps < 1000000; steps++) pc = mme_step(&m, e->mme->code, pc, 0);
}

/* Arguments to a macro accumulate until the command that carries them ends. */
static void macro_method(Channel *ch, Engine *e, u32 method, u32 arg, int last) {
    Mme *x = e->mme;
    if (!x->calling) x->calling = method | 0x10000;
    if (x->nparams == x->cap) x->params = realloc(x->params, sizeof *x->params * (x->cap = x->cap * 2 + 64));
    x->params[x->nparams++] = arg;
    if (last) {
        mme_call(ch, e, ((x->calling & 0xFFFF) - 0xE00) >> 1, x->params, x->nparams);
        x->nparams = 0;
        x->calling = 0;
    }
}

static int no_inst_coalesce = -1;

static void flush_pending_draw(Engine *e) {
    if (!e || !e->pend_draw) return;
    u32 saved_begin = e->regs[M_BEGIN];
    e->regs[M_BEGIN] = e->pend_first_begin;
    u32 inst = e->pend_instances;
    int idx = e->pend_indexed;
    e->pend_draw = 0;
    e->pend_instances = 0;
    e->pend_saw_inc_begin = 0;
    gfx_draw_instanced(e->regs, e->cb, idx, inst);
    e->regs[M_BEGIN] = saved_begin;
}

static void flush_channel_draws(Channel *ch) {
    if (!ch) return;
    for (u32 s = 0; s < 8; s++) flush_pending_draw(ch->sub[s]);
}

static void engine_method(Channel *ch, Engine *e, u32 method, u32 arg) {
    (void)ch;
    if (e->cls != CLASS_3D) {
        if (e->pend_draw || method == 0x0AF || method == 0x0C0 || method == 0x237 || method == 0x06C || method == 0x06D)
            flush_channel_draws(ch);
    } else if (e->pend_draw) {
        if (method == M_BEGIN && !e->pend_saw_inc_begin && (arg & (1u << 26)) && (arg & 0xFFFF) == (e->pend_first_begin & 0xFFFF)) {
            e->pend_saw_inc_begin = 1;
            e->regs[method] = arg;
            return;
        }
        if (method == M_DRAW_INDEX_COUNT && e->pend_saw_inc_begin && e->pend_indexed && arg == e->pend_count) {
            e->regs[method] = arg;
            return;
        }
        if (method == M_VERTEX_ARRAY_COUNT && e->pend_saw_inc_begin && !e->pend_indexed && arg == e->pend_count) {
            e->regs[method] = arg;
            return;
        }
        if (method == M_INDEX_BUFFER + 5 && e->pend_saw_inc_begin && e->pend_indexed && arg == e->pend_first) {
            e->regs[method] = arg;
            return;
        }
        if (method == M_VERTEX_ARRAY_START && e->pend_saw_inc_begin && !e->pend_indexed && arg == e->pend_first) {
            e->regs[method] = arg;
            return;
        }
        if (method == 0x585 && e->pend_saw_inc_begin && !gpu_job_hidden) {
            gpu_stat_draws++;
            e->pend_instances++;
            e->pend_saw_inc_begin = 0;
            if (gpu_lat_on) lat_note_draw(e->regs);
            return;
        }
        int is_action = (method == 0x046 || method == 0x048 || method == 0x6C3 || method == 0x0B2 ||
                         method == 0x06C || method == 0x06D || method == 0x674 || method == 0x585 ||
                         method == M_BEGIN || method == M_DRAW_INDEX_COUNT || method == M_VERTEX_ARRAY_COUNT ||
                         method == M_CB_BIND(0) || method == M_CB_BIND(1) || method == M_CB_BIND(2) ||
                         method == M_CB_BIND(3) || method == M_CB_BIND(4) || (method >= 0x8E4 && method <= 0x8F3));
        if (!is_action && e->regs[method] == arg) return;
        flush_pending_draw(e);
    }
    e->regs[method] = arg;
    switch (e->cls) {
    case CLASS_3D:
        {
            static int stencil_left = -1;   /* debug: SSBU_LOG_STENCIL=n logs the first n writes to the stencil registers */
            if (__builtin_expect(stencil_left != 0, 0)) {
                if (stencil_left < 0) stencil_left = getenv("SSBU_LOG_STENCIL") ? atoi(getenv("SSBU_LOG_STENCIL")) : 0;
                if (stencil_left > 0 &&
                    ((method >= 0x4E0 && method <= 0x4E7) || (method >= 0x3D5 && method <= 0x3D7) || (method >= 0x565 && method <= 0x569))) {
                    stencil_left--;
                    fprintf(stderr, "[gpu] stencil register %#x = %#x\n", method, arg);
                }
            }
        }
        switch (method) {
        case 0x046: e->mme->code[e->regs[0x45]++ & 0x1FFF] = arg; break;              /* macro upload */
        case 0x048: e->mme->start[e->regs[0x47]++ & 0x7F] = arg; break;              /* macro start address */
        case 0x6C3: {   /* SET_REPORT_SEMAPHORE_D: 0 release, 2 report (counter or timestamp) */
            u64 va = (u64)e->regs[0x6C0] << 32 | e->regs[0x6C1];
            u32 op = arg & 3;
            int one_word = (arg >> 28) & 1;
            if (op == 0) release(va, e->regs[0x6C2], !one_word);
            else if (op == 2) release(va, 0, !one_word);   /* counters read as zero until rendering exists */
            break;
        }
        case 0x0B2: if (arg & (1u << 16)) syncpoint_increment(arg & 0xFFFF); break;   /* SYNCPOINT_ACTION */
        case 0x06C: e->i2m_pos = 0; break;                                            /* I2M launch */
        case 0x06D: i2m_load(e, 0x60, arg); break;                                    /* I2M data */
        case M_CB_BIND(0): case M_CB_BIND(1): case M_CB_BIND(2): case M_CB_BIND(3): case M_CB_BIND(4): {
            CbBinding *b = &e->cb[(method - M_CB_BIND(0)) / 8][((arg >> 4) & 31) % 18];   /* bind a constant buffer */
            b->address = arg & 1 ? (u64)e->regs[M_CB_ADDRESS] << 32 | e->regs[M_CB_ADDRESS + 1] : 0;
            b->size = arg & 1 ? e->regs[M_CB_SIZE] : 0;
            break;
        }
        case 0x8E4: case 0x8E5: case 0x8E6: case 0x8E7: case 0x8E8: case 0x8E9: case 0x8EA: case 0x8EB:
        case 0x8EC: case 0x8ED: case 0x8EE: case 0x8EF: case 0x8F0: case 0x8F1: case 0x8F2: case 0x8F3: {
            u64 cb = (u64)e->regs[0x8E1] << 32 | e->regs[0x8E2];   /* constant buffer data */
            if (gpu_watch() && (gpu_watch() & ~3ull) == cb + e->regs[0x8E3])
                fprintf(stderr, "[gpu] CB_LOAD to %#llx + %#x: %#x\n", cb, e->regs[0x8E3], arg);
            write32(cb + e->regs[0x8E3], arg);
            gfx_stream_wrote(cb + e->regs[0x8E3], 4);
            e->regs[0x8E3] += 4;
            break;
        }
        case 0x585:
            gpu_stat_draws++;
            if (!gpu_job_hidden) {
                if (no_inst_coalesce < 0) no_inst_coalesce = getenv("SSBU_NO_INST_COALESCE") != NULL;
                if (!no_inst_coalesce && !gfx_draw_logging()) {
                    e->pend_draw = 1;
                    e->pend_indexed = e->indexed;
                    e->pend_instances = 1;
                    e->pend_first_begin = e->regs[M_BEGIN];
                    e->pend_count = e->indexed ? e->regs[M_DRAW_INDEX_COUNT] : e->regs[M_VERTEX_ARRAY_COUNT];
                    e->pend_first = e->indexed ? e->regs[M_INDEX_BUFFER + 5] : e->regs[M_VERTEX_ARRAY_START];
                    e->pend_saw_inc_begin = 0;
                } else {
                    gfx_draw(e->regs, e->cb, e->indexed);
                }
            }
            if (gpu_lat_on && !gpu_job_hidden) lat_note_draw(e->regs);
            break;
        case M_DRAW_INDEX_COUNT: e->indexed = 1; break;                                /* indexed draw follows */
        case M_VERTEX_ARRAY_COUNT: e->indexed = 0; break;
        case 0x674: if (!gpu_job_hidden) gfx_clear(e->regs, arg); if (gpu_lat_on && !gpu_job_hidden) lat_note_clear(e->regs, arg); break;             /* clear surface */
        }
        break;
    case CLASS_COMPUTE:
        if (method == 0x06C) e->i2m_pos = 0;
        else if (method == 0x06D) i2m_load(e, 0x60, arg);
        else if (method == 0x0AF) {   /* LAUNCH: the descriptor (QMD) can release two semaphores */
            u64 qmd = guest((u64)e->regs[0x0AD] << 8);
            if (qmd) {
                u32 *q = P(u32, qmd);
                gpu_stat_dispatches++;
                gfx_dispatch(e->regs, q);
                if (q[11] & (1u << 4)) release((u64)(q[0x31] & 0xFF) << 32 | q[0x30], q[0x32], 1);
                if (q[11] & (1u << 5)) release((u64)(q[0x34] & 0xFF) << 32 | q[0x33], q[0x35], 1);
            }
        }
        break;
    case CLASS_DMA:
        if (method == 0x0C0) dma_launch(e, arg);
        break;
    case CLASS_2D:
#ifndef __APPLE__
        if (method == 0x237) blit_note(gpu_va_to_guest((u64)e->regs[0x88] << 32 | e->regs[0x89]));
#endif
        if (method == 0x237) { gfx_blit2d(e->regs); if (gpu_lat_on && !gpu_job_hidden) lat_note(gpu_va_to_guest((u64)e->regs[0x88] << 32 | e->regs[0x89])); }   /* PIXELS_FROM_MEMORY_SRC_Y0_INT: blit */
        break;
    case CLASS_I2M:
        if (method == 0x06C) e->i2m_pos = 0;
        else if (method == 0x06D) i2m_load(e, 0x60, arg);
        break;
    }
}

static void method(Channel *ch, u32 sub, u32 m, u32 arg, int last) {
    gpu_stat_methods++;
    if (m < 0x40) {
        flush_channel_draws(ch);
        if (m == 0) {   /* bind an engine class to the subchannel */
            if (!ch->sub[sub]) ch->sub[sub] = calloc(1, sizeof(Engine));
            ch->sub[sub]->cls = arg & 0xFFFF;
            if (ch->sub[sub]->cls == CLASS_3D && !ch->sub[sub]->mme) ch->sub[sub]->mme = calloc(1, sizeof(Mme));
        }
        fifo_method(ch, m, arg);
        return;
    }
    Engine *e = ch->sub[sub];
    if (!e || m >= 0x1000) return;
    if (m >= 0xE00 && e->mme) macro_method(ch, e, m, arg, last);
    else engine_method(ch, e, m, arg);
}

/* ---- command lists --------------------------------------------------------------- */
/* Run a single-packet MME macro call straight from the command stream without staging into x->params. */
static int try_macro_batch(Channel *ch, Engine *e, u32 mode, u32 m, const u32 *args, u32 avail) {
    if (!avail || !e || !e->mme || e->mme->calling || m < 0xE00 || m >= 0x1000) return 0;
    if (mode <= 1 && m + avail > 0x1000) return 0;
    if (mode == 5 && avail > 1 && m + 1 >= 0x1000) return 0;
    gpu_stat_methods += avail;
    mme_call(ch, e, (m - 0xE00) >> 1, args, avail);
    return 1;
}

/* Write a contiguous multi-word CB_LOAD burst in one memcpy + write notification when all 4 KB pages map contiguously. */
static int try_cb_batch(Engine *e, u32 mode, u32 m, const u32 *args, u32 avail) {
    if (avail <= 1 || !e || e->cls != CLASS_3D || gpu_watch() || m < 0x8E4 || m > 0x8F3) return 0;
    if ((mode <= 1 && m + avail - 1 > 0x8F3) || (mode == 5 && m + 1 > 0x8F3)) return 0;
    u64 bytes = (u64)avail * 4;
    if ((u64)e->regs[0x8E3] + bytes > 0x100000000ull) return 0;
    u64 cb = ((u64)e->regs[0x8E1] << 32 | e->regs[0x8E2]) + e->regs[0x8E3];
    u64 g = gpu_va_to_guest(cb);
    if (!g) return 0;
    for (u64 off = 0x1000 - (cb & 0xFFF); off < bytes; off += 0x1000)
        if (gpu_va_to_guest(cb + off) != g + off) return 0;
    flush_pending_draw(e);
    memcpy(P(void, g), args, (size_t)bytes);
    gpu_rb_wrote(g, bytes);
    gfx_stream_wrote(cb, bytes);
    e->regs[0x8E3] += (u32)bytes;
    if (mode <= 1) memcpy(&e->regs[m], args, (size_t)bytes);
    else if (mode == 5) { e->regs[m] = args[0]; e->regs[m + 1] = args[avail - 1]; }
    else e->regs[m] = args[avail - 1];
    gpu_stat_methods += avail;
    return 1;
}

static void run_list(Channel *ch, const u32 *w, u64 n) {
    for (u64 i = 0; i < n;) {
        u32 h = w[i++];
        u32 m = h & 0x1FFF, sub = (h >> 13) & 7, count = (h >> 16) & 0x1FFF, mode = h >> 29;
        if (mode <= 3 || mode == 5) {
            u32 rem = n - i < 0x2000 ? (u32)(n - i) : 0x2000;
            u32 avail = count < rem ? count : rem;
            Engine *e = ch->sub[sub];
            if (try_macro_batch(ch, e, mode, m, w + i, avail) || try_cb_batch(e, mode, m, w + i, avail)) {
                i += avail;
                continue;
            }
        }
        switch (mode) {
        case 1: case 0:   /* increasing */
            for (u32 k = 0; k < count && i < n; k++) method(ch, sub, m + k, w[i++], k + 1 == count || i == n);
            break;
        case 3: case 2:   /* non-increasing */
            for (u32 k = 0; k < count && i < n; k++) method(ch, sub, m, w[i++], k + 1 == count || i == n);
            break;
        case 4:           /* inline: the argument is in the header */
            if (m >= 0xE00 && m < 0x1000 && ch->sub[sub] && ch->sub[sub]->mme && !ch->sub[sub]->mme->calling) {
                gpu_stat_methods++;
                mme_call(ch, ch->sub[sub], (m - 0xE00) >> 1, &count, 1);
            } else {
                method(ch, sub, m, count, 1);
            }
            break;
        case 5:           /* increase once */
            for (u32 k = 0; k < count && i < n; k++) method(ch, sub, k ? m + 1 : m, w[i++], k + 1 == count || i == n);
            break;
        default:
            return;       /* not a command: stop this list */
        }
    }
}

void gpu_submit(u32 channel, const u64 *entries, u32 count) {
    Channel *ch = &channels[channel & 0xFF];
    gpu_stat_batches++;
    for (u32 i = 0; i < count; i++) {
        u64 e = entries[i];
        u64 va = e & 0xFFFFFFFFFCull, words = (e >> 42) & 0x1FFFFF;
        gpu_stat_lists++;
        if (!words) continue;
        u64 g = guest(va);
        if (g) run_list(ch, P(u32, g), words);
    }
    flush_channel_draws(ch);
    gfx_stream_end();
}
