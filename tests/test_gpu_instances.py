"""The next instance of a draw is known by gpu_regs_gen (runtime/gpu.c): the driver draws n instances as n draws with nothing
between them, and gpu_vk.c's draw_instance records those again without looking anything up. What must hold: the number stays
the same from one instance to the next, and is another one after anything that changes what a draw draws.

A synthetic command list, no game files."""
from pathlib import Path
import unittest

from test_gpu_hotpaths import HAVE_CLANG, compile_and_run

ROOT = Path(__file__).resolve().parent.parent
SOURCE = r"""
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "gpu_backend.h"
static u8 page[0x4000];
extern u64 gpu_regs_gen;
static u64 seen[64]; static u32 count[64], begins[64]; static int n;
u64 gpu_va_to_guest(u64 va) { (void)va; return 0; }
void gpu_rb_wrote(u64 g, u64 b) { (void)g; (void)b; }
void gpu_rb_semaphore(u64 g) { (void)g; }
int kernel_rb_gpu_clock(u64 *fixed_ns, i64 *off) { return 0; }
u64 rt_now_ns(void) { return 0; }
u32 gpu_syncpt_min[SYNCPT_MAX], gpu_syncpt_max[SYNCPT_MAX];
static void d(const u32 *r, const CbBinding cb[STAGES][18], int i) { (void)cb; (void)i; begins[n] = r[M_BEGIN]; count[n] = r[M_VERTEX_ARRAY_COUNT]; seen[n++] = gpu_regs_gen; }
static void c(const u32 *r, u32 a) { (void)r; (void)a; }
static void w(u64 a, u64 b) { (void)a; (void)b; }
static int l(void) { return 0; }
GfxBackend gfx_backend = {.draw = d, .clear = c, .stream_wrote = w, .guest_wrote = w, .draw_logging = l};
#include "gpu.c"
#define CHECK(x) do { if (!(x)) { printf("line %d: %s\n", __LINE__, #x); return 1; } } while (0)
static Channel ch;
static void one(u32 m, u32 v) { method(&ch, 0, m, v, 1); }
static u32 imm(u32 op, u32 dst, u32 src, i32 v) { return 1u | op << 4 | dst << 8 | src << 11 | (u32)(v & 0x3FFFF) << 14; }
int main(void) {
    (void)page;
    one(0, CLASS_3D);
    /* the driver's loop: r1 the mode, r5 the count, r4 the instances; "next instance" put into the mode after the first */
    u32 code[] = {imm(0, 5, 0, 0), imm(0, 4, 0, 0),
                  imm(2, 0, 0, M_BEGIN), imm(4, 0, 1, 0), imm(2, 0, 0, M_VERTEX_ARRAY_COUNT), imm(4, 0, 5, 0), imm(7, 0, 0, 0x585),
                  imm(1, 4, 4, -1), imm(1, 2, 0, 1), 7u | 1u << 4 | 4u << 11 | (u32)(-7 & 0x3FFFF) << 14,
                  2u | 1u << 4 | 1u << 8 | 1u << 11 | 2u << 14 | 2u << 22 | 26u << 27, imm(1, 0, 0, 0) | 1u << 7, imm(1, 0, 0, 0)};
    one(0x45, 0);
    for (u32 i = 0; i < sizeof code / 4; i++) one(0x46, code[i]);
    one(0x47, 0); one(0x48, 0);
    u32 args[] = {5, 4, 6};
    CHECK(try_macro_batch(&ch, ch.sub[0], 5, 0xE00, args, 3));
    CHECK(n == 6);
    for (int i = 0; i < 6; i++) CHECK(begins[i] == (i ? 5u | 1u << 26 : 5u) && count[i] == 4);
    for (int i = 1; i < 6; i++) CHECK(seen[i] == seen[0]);
    /* the same register given the same value changes nothing; another value does */
#define NEXT() (one(M_BEGIN, 5 | 1u << 26), one(M_VERTEX_ARRAY_COUNT, 4), one(M_END, 0), seen[n - 1])
    u64 was = seen[5];
    CHECK(NEXT() == was);
    one(M_BLEND_CONST(0), 0); CHECK(NEXT() == was);
    one(M_BLEND_CONST(0), 7); CHECK(NEXT() != was); was = seen[n - 1];
    one(M_BLEND_CONST(0), 7); CHECK(NEXT() == was);
    one(M_BEGIN, 5 | 1u << 26); one(M_VERTEX_ARRAY_COUNT, 3); one(M_END, 0); CHECK(seen[n - 1] != was);
    CHECK(NEXT() != was); was = seen[n - 1];
    /* constants bound, a buffer's words loaded (the same bytes too: memory is written), a clear, a copy into memory */
    one(M_CB_BIND(0), 1 | 1 << 4); CHECK(NEXT() != was); was = seen[n - 1];
    one(M_CB_BIND(0), 1 | 1 << 4); CHECK(NEXT() != was); was = seen[n - 1];
    one(M_CLEAR_SURFACE, 0); CHECK(NEXT() != was); was = seen[n - 1];
    one(0x06C, 0); CHECK(NEXT() != was); was = seen[n - 1];
    /* another engine's method: a launch, a copy, a blit */
    method(&ch, 1, 0, CLASS_DMA, 1); method(&ch, 1, 0x100, 0, 1); CHECK(NEXT() != was);
    return 0;
}
"""


@unittest.skipUnless(HAVE_CLANG, "Windows with clang-cl only")
class Instances(unittest.TestCase):
    def test_known_by_the_number_of_changes(self):
        compile_and_run(SOURCE)


class Renderer(unittest.TestCase):
    def test_everything_else_recorded_ends_it(self):
        text = (ROOT / "runtime" / "gpu_vk.c").read_text(encoding="utf-8")
        body = text[text.index("static void rec_drain(void) {"):]
        self.assertIn("again.ok = 0", body[:body.index("\n}\n")])
        draw = text[text.index("static int draw_instance("):]
        draw = draw[:draw.index("\n}\n")]
        for known_by in ("gpu_regs_gen", "gpu_stat_batches", "write_seq", "tex_gen", "serial", "last_pbuf", "1u << 26"):
            self.assertIn(known_by, draw)


if __name__ == "__main__":
    unittest.main()
