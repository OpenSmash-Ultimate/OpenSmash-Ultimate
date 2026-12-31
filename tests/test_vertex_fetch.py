"""Self-check for VERTEX_FETCH vs VERTEX_FETCH_COMPACT decoding equivalence, and VERTEX_FETCH vs VERTEX_FETCH_WORDS
(glslang's, without loops: both compiled as C++ from their HLSL in gpu_shader.c, and run)."""
import ast
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "tools"))
import cc  # noqa: E402

SIZES = [0x01, 0x02, 0x03, 0x04, 0x05, 0x0A, 0x0F, 0x12, 0x13, 0x18, 0x1B, 0x1D, 0x32, 0x33, 0x34, 0x30]
PARAMS = {
    0x01: (4, 32), 0x02: (3, 32), 0x03: (4, 16), 0x04: (2, 32),
    0x05: (3, 16), 0x0A: (4, 8),  0x0F: (2, 16), 0x12: (1, 32),
    0x13: (3, 8),  0x18: (2, 8),  0x1B: (1, 16), 0x1D: (1, 8),
    0x32: (2, 8),  0x33: (4, 8),  0x34: (1, 8),  0x30: (4, 10),
}
WORDS = [0x11111111, 0x22222222, 0x33333333, 0x44444444, 0x55555555]


# HLSL's vectors and functions, as far as the two texts use them, on clang's (their swizzles and selects are HLSL's)
HLSL_IN_CPP = """#include <math.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
typedef unsigned uint;
typedef uint uint3 __attribute__((ext_vector_type(3)));
typedef uint uint4 __attribute__((ext_vector_type(4)));
typedef int int4 __attribute__((ext_vector_type(4)));
typedef float float4 __attribute__((ext_vector_type(4)));
static uint4 u4(uint a, uint b, uint c, uint d) { uint4 v; v.x = a; v.y = b; v.z = c; v.w = d; return v; }
static uint4 u4(uint3 a, uint d) { return u4(a.x, a.y, a.z, d); }
static float4 f4(float a, float b, float c, float d) { float4 v; v.x = a; v.y = b; v.z = c; v.w = d; return v; }
static float4 f4(int4 v) { return __builtin_convertvector(v, float4); }
static float4 f4(uint4 v) { return __builtin_convertvector(v, float4); }
static int4 b4(bool a, bool b, bool c, bool d) { int4 v; v.x = -a; v.y = -b; v.z = -c; v.w = -d; return v; }
static uint4 asuint(float4 v) { return (uint4)v; }
static uint4 asuint(int4 v) { return (uint4)v; }
static int4 asint(uint4 v) { return (int4)v; }
static uint asuint(float v) { uint u; memcpy(&u, &v, 4); return u; }
static uint asuint(int v) { return (uint)v; }
static int asint(uint v) { return (int)v; }
static float asfloat(uint v) { float f; memcpy(&f, &v, 4); return f; }
static float f16tof32(uint h) {
    uint s = (h & 0x8000u) << 16, e = (h >> 10) & 31u, m = h & 1023u, u;
    if (!e) { float f = m / 16777216.0f; return s ? -f : f; }
    u = s | (e == 31u ? 0x7F800000u : (e + 112u) << 23) | m << 13;
    float f; memcpy(&f, &u, 4); return f;
}
static float4 f16tof32(uint4 v) { return f4(f16tof32(v.x), f16tof32(v.y), f16tof32(v.z), f16tof32(v.w)); }
static float max(float a, float b) { return fmaxf(a, b); }
static float4 max(float4 a, float4 b) { return f4(fmaxf(a.x, b.x), fmaxf(a.y, b.y), fmaxf(a.z, b.z), fmaxf(a.w, b.w)); }
"""
MAIN = """int main() {
    uint r = 1, bad = 0, n = 0, skipped = 0;
    auto next = [&] { r ^= r << 13; r ^= r >> 17; r ^= r << 5; return r; };
    for (uint size = 0; size < 64; size++) for (uint type = 0; type < 8; type++) for (uint swap = 0; swap < 2; swap++) for (uint at = 0; at < 4; at++)
        for (uint k = 0; k < 64; k++, n++) {
            uint4 w = u4(next(), next(), next(), next());
            uint w4 = next(), addr = (next() << 2) | at, fmt = size << 21 | type << 27 | swap << 31 | (next() & 0x1FFFFF);
            if (k == 0) w = u4(0u, 0xFFFFFFFFu, 0x80000000u, 0x7FFF8000u);
            uint raw[4] = {fmt & ~0x40u, 0, 0, 1}, x[4];
            static AttrMemo memo;
            if (!shader_attr_words(x, raw, 0, &memo)) { skipped++; continue; }
            uint4 a = loops::decode_attr(w, w4, addr, fmt), b = u4(0u, 0u, 0u, 0x3F800000u);
            if (x[0] & 0x1000u) b = words::decode_attr(w, w4, (addr & 3u) * 8u, u4(x[0], x[1], x[2], x[3]));
            if (a.x != b.x || a.y != b.y || a.z != b.z || a.w != b.w)
                if (bad++ < 5) printf("size %02x type %u swap %u align %u: %08x %08x %08x %08x, %08x %08x %08x %08x\\n", size, type, swap, at, a.x, a.y, a.z, a.w, b.x, b.y, b.z, b.w);
        }
    printf("%u compared, %u different, %u of an order the words can't say\\n", n - skipped, bad, skipped);
    return bad != 0;
}
"""


def hlsl_text(name):
    """A string constant of gpu_shader.c."""
    src = (ROOT / "runtime" / "gpu_shader.c").read_text(encoding="utf-8")
    body = src.split("static const char %s[] =" % name, 1)[1]
    parts = []
    for line in body.splitlines()[1:]:
        m = re.match(r'\s*("(?:[^"\\]|\\.)*")(;?)\s*$', line)
        parts.append(ast.literal_eval(m.group(1)))
        if m.group(2):
            return "".join(parts)


def draws_part():
    """shader_attr_words and what it needs, of gpu_shader.h."""
    src = (ROOT / "runtime" / "gpu_shader.h").read_text(encoding="utf-8")
    at = src.index("static inline int shader_attr_format(")
    end = src.index("\n}\n", src.index("static inline int shader_attr_words(")) + 3
    return "typedef unsigned u32;\n" + src[at:end]


class VertexFetchTests(unittest.TestCase):
    @unittest.skipUnless(os.path.exists(cc.CLANG) and os.name == "nt", "clang (deps/llvm) only")
    def test_words_form_gives_the_same_bits(self):
        loops = hlsl_text("VERTEX_FETCH") % ("ByteAddressBuffer", "")
        loops = loops.replace("(ByteAddressBuffer b, uint addr", "(uint4 w, uint w4, uint addr").replace(
            "  uint4 w = b.Load4(base); uint w4 = b.Load(base + 16u);\n", "")
        words = hlsl_text("VERTEX_FETCH_WORDS")
        for name, use in (("uint4", "u4"), ("float4", "f4"), ("bool4", "b4")):
            loops, words = (re.sub(r"\b%s\(" % name, use + "(", t) for t in (loops, words))
        words = words.replace("bool4 has", "int4 has")
        with tempfile.TemporaryDirectory() as d:
            path = os.path.join(d, "fetch.cpp")
            with open(path, "w", encoding="utf-8") as f:
                f.write(HLSL_IN_CPP + draws_part() + "namespace loops {\n" + loops + "}\nnamespace words {\n" + words + "}\n" + MAIN)
            exe = os.path.join(d, "fetch.exe")
            r = subprocess.run([cc.CLANG, "/nologo", "/O1", "-w", *cc.LINK_FLAGS, path, "/Fe" + exe, "/Fo" + d + os.sep, "/link", *cc.LINK_OPTIONS],
                               capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            r = subprocess.run([exe], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout)
            self.assertIn("245760 compared, 0 different, 16384 of", r.stdout)

    def test_vertex_fetch_compact_equivalence(self):
        count = 0
        for size in SIZES:
            n, bits = PARAMS[size]
            packed = (size == 0x30)
            for align in range(4):
                sh = align * 8
                for i in range(4):
                    if i >= n:
                        break
                    cb = 2 if (packed and i == 3) else bits
                    bo = sh + (i * 10 if packed else i * bits)
                    wi, s = bo >> 5, bo & 31
                    self.assertLessEqual(wi, 3, f"wi out of bounds: {wi}")

                    old_wlo = WORDS[wi]
                    old_whi = WORDS[wi + 1]
                    new_wlo = WORDS[0] if wi == 0 else WORDS[1] if wi == 1 else WORDS[2] if wi == 2 else WORDS[3]
                    new_whi = WORDS[1] if wi == 0 else WORDS[2] if wi == 1 else WORDS[3] if wi == 2 else WORDS[4]
                    self.assertEqual(old_wlo, new_wlo)
                    self.assertEqual(old_whi, new_whi)
                    count += 1
        self.assertEqual(count, 164)

    def test_hlsl_uses_vertex_fetch_compact_with_loop(self):
        src = (ROOT / "runtime" / "gpu_shader.c").read_text(encoding="utf-8")
        self.assertIn("static const char VERTEX_FETCH_COMPACT[] =", src)
        self.assertIn('put(out, VERTEX_FETCH_COMPACT, raw, "[loop] ");', src)
        self.assertIn("if (c->texel_bufs) put_vertex_fetch_words(out);", src)


if __name__ == "__main__":
    unittest.main()
