"""tools/mac/nan_ops.py: the guest's floating-point arithmetic as itself in the macOS build's C, against recomp.h's own NaN
rules (RT_EXACT_NAN=1, clang -O0), each instruction with a negation before and after it, as clang moves those."""
import os
import platform
import subprocess
import sys
import tempfile
import unittest

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path[:0] = [os.path.join(ROOT, "tools"), os.path.join(ROOT, "tools", "mac"), os.path.join(ROOT, "tests")]
import lift  # noqa: E402
import nan_ops  # noqa: E402
from own_toolchain import toolchain_of  # noqa: E402

N, M, A, D = 1, 2, 3, 4
REG = N << 5 | M << 16 | D


def words():
    out = []
    for d in (0, 1):
        t = d << 22
        out += [0x1E200800 | op << 12 | t | REG for op in (0, 1, 2, 3, 8)]
        out += [0x1F000000 | t | neg << 21 | sub << 15 | A << 10 | REG for neg in (0, 1) for sub in (0, 1)]
        out += [0x7E30D800 | t | N << 5 | D, 0x7EA0D400 | t | REG]                                   # faddp, fabd (scalar)
        for q in ((1,) if d else (0, 1)):
            out += [w | q << 30 | t | REG for w in (0x0E20CC00, 0x0EA0CC00, 0x0E20D400, 0x0EA0D400, 0x2E20D400, 0x2EA0D400, 0x2E20DC00, 0x2E20FC00)]
            out += [w | q << 30 | t | REG | el << 11 for w in (0x0F801000, 0x0F805000, 0x0F809000) for el in (0, 1)]
        out += [w | t | REG | 1 << 11 for w in (0x5F801000, 0x5F805000, 0x5F809000)]
    return out


NEGS = [0] + [0x6EE0F800 | r << 5 | r for r in (N, M, D)] + [0x6EA0F800 | r << 5 | r for r in (N, M, D)] + [0x1E214000 | r << 5 | r for r in (N, M, D)]   # fneg .2d, .4s, s

HARNESS = r"""
static const u64 V[] = {0x7fc000017fc00002, 0xffc000037f800001, 0xff8000013f800000, 0x7f800000ff800000, 0x0000000080000000, 0x3f800000bf800000,
    0x7ff8000000000001, 0xfff8000000000002, 0x7ff0000000000001, 0xfff0000000000003, 0x7ff0000000000000, 0xfff0000000000000, 0, 0x8000000000000000, 0x3ff0000000000000, 0xbff0000000000000};
int main(void) {
    long bad = 0, n = 0;
    for (int f = 0; f < COUNT; f++) for (int i = 0; i < 16 * 16 * 16; i++) {
        static Cpu a, b; memset(&a, 0, sizeof a);
        int k[] = {0, i & 15, i >> 4 & 15, (i >> 8) & 15, (i >> 8) & 15};
        for (int r = 1; r < 5; r++) { a.v[r].d[0] = V[k[r]]; a.v[r].d[1] = V[(k[r] * 5 + 3) & 15]; }
        b = a; G[f](&a); H[f](&b); n++;
        if (memcmp(a.v, b.v, sizeof a.v)) { if (bad++ < 5) printf("function %d state %d\n", f, i); }
    }
    printf("%ld runs, %ld differ\n", n, bad); return bad != 0;
}
"""


class Decoding(unittest.TestCase):
    def test_each_form(self):
        self.assertEqual({nan_ops.decode(w)[0] for w in words()}, nan_ops.ALL - {"fneg"})
        self.assertEqual({nan_ops.decode(w)[0] for w in NEGS[1:]}, {"fneg"})

    def test_others_are_left(self):
        for w in (0x1E204000, 0x1E20C000, 0x1E212000, 0x1E204800, 0x4E20F400, 0x4E20C400, 0x0EC01400, 0x4F00F400, 0x5E20D800, 0xD65F03C0, 0x7E70C800, 0x7F70D835):
            self.assertIsNone(nan_ops.statement(w), hex(w))   # fmov, fabs, fcmp, fmax, vector fmax, fmaxnm, half, fmov imm, scvtf, ret, fmaxnmp, sqrdmlah

    def test_joined_once_and_switched_off(self):
        code = ("import sys; sys.path[:0] = %r; import nan_ops, lift, recomp; f = recomp.tools_fingerprint(); nan_ops.join(); nan_ops.join(); "
                "print(recomp.tools_fingerprint() == f + '-nan%%d' %% nan_ops.VERSION, hasattr(lift.Lifter, 'nan_ops'))" % [os.path.join(ROOT, "tools"), os.path.join(ROOT, "tools", "mac")])
        here = sys.platform == "darwin" and platform.machine() == "arm64"
        for value, want in (("", here), ("0", False)):
            r = subprocess.run([sys.executable, "-c", code], capture_output=True, text=True, env={**os.environ, "SSBU_NAN_OPS": value})
            self.assertEqual(r.stdout.split(), [str(want)] * 2, r.stderr)


@unittest.skipUnless(sys.platform == "darwin" and platform.machine() == "arm64", "Apple silicon's own instructions")
class Same(unittest.TestCase):
    def test_every_instruction_with_negations(self):
        with toolchain_of("mac"):
            import toolchain as tc
        L = lift.Lifter(b"", set(), 0)
        seqs = [[x for x in (neg, w, after) if x] for w in words() for neg in NEGS for after in (0, 0x1E214000 | D << 5 | D, 0x6EE0F800 | D << 5 | D)]
        g, h = [], []
        for i, seq in enumerate(seqs):
            g.append(f"void g_{i}(Cpu *c) {{ {' '.join(L.insn(w, 0)[0] for w in seq)} }}")
            h.append(f"void h_{i}(Cpu *c) {{ {' '.join(nan_ops.statement(w) for w in seq)} }}")
        with tempfile.TemporaryDirectory() as tmp:
            def compiled(name, text, *flags):
                src = os.path.join(tmp, name + ".c")
                with open(src, "w") as f:
                    f.write('#include "recomp.h"\n#include <stdio.h>\n#include <string.h>\n' + text)
                r = subprocess.run([tc.CLANG, *tc.CFLAGS, "-I", tc.RUNTIME, *flags, "-c", src, "-o", src + ".o"], capture_output=True, text=True)
                self.assertEqual(r.returncode, 0, r.stderr[:2000])
                return src + ".o"
            table = "".join(f"void {x}_{i}(Cpu *);" for x in "gh" for i in range(len(seqs))) + "".join(
                f"static void (*const {x.upper()}[])(Cpu *) = {{{', '.join(f'{x}_{i}' for i in range(len(seqs)))}}};\n" for x in "gh")
            objs = [compiled("g", "\n".join(g), "-O0", "-DRT_EXACT_NAN=1"), compiled("h", "\n".join(h), "-O2"),
                    compiled("m", f"{table}\nenum {{ COUNT = {len(seqs)} }};\n{HARNESS}", "-O2")]
            exe = os.path.join(tmp, "m")
            r = subprocess.run([tc.CLANG, *tc.TARGET, *objs, "-Wl,-undefined,dynamic_lookup", "-o", exe], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stderr[:2000])
            r = subprocess.run([exe], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)


if __name__ == "__main__":
    unittest.main()
