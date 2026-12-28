"""tools/vcache.py (SSBU_VCACHE): guest vector registers kept in C locals, the context brought up to date where something
else reads it; and lift.py's SSBU_ICACHE (a cache per indirect call site). Small hand-written bodies, as the lifter marks
them; then the C, compiled with the build's clang-cl when it is there, run against the same C without the switches."""
from pathlib import Path
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import regcache  # noqa: E402
import vcache  # noqa: E402
from lift import mark_syncs  # noqa: E402


def run(stmts, careful=False, exact=False, abi=False):
    marked = [(pc, mark_syncs(s), f) for pc, s, f in stmts]
    v = vcache.apply(marked, careful, exact, abi)
    if v is None:
        return None
    decl, body = v
    gdecl, out = regcache.apply(body, set(), careful, exact)
    return decl + gdecl, [s for _pc, s in out]


def vstores(s):
    return set(re.findall(r"c->v\[(\d+)\] = v_\d+", s))


def vloads(s):
    return set(re.findall(r"v_(\d+) = c->v\[\d+\]", s))


CALL = "X(30) = 0x7100001008ull; f_7100002000(c);"


class VcacheTests(unittest.TestCase):
    def setUp(self):
        self.ratio, vcache.RATIO = vcache.RATIO, 0   # (the worth-it rule off: these bodies are tiny)

    def tearDown(self):
        vcache.RATIO = self.ratio

    def test_locals_replace_the_context(self):
        decl, out = run([(0, "wS(c, 0, RS(1) + RS(2));", True), (4, "stv32(c, 0, X(0));", True), (8, "return;", False)])
        self.assertIn("V128 v_0 = c->v[0], v_1 = c->v[1], v_2 = c->v[2];", decl)
        self.assertEqual(out[0], "wSl(&v_0, v_1.f[0] + v_2.f[0]);")
        self.assertIn("stv32l(&v_0, x_0);", out[1])
        self.assertNotIn("c->v[", out[0] + out[1])
        self.assertEqual(vstores(out[2]), {'0'})   # written, so stored before the return

    def test_call_stores_dirty_and_reads_all_back(self):
        _decl, out = run([(0, "wD(c, 8, RD(1));", True), (4, CALL, True), (8, "wD(c, 0, RD(8));", True), (12, "return;", False)])
        self.assertEqual(vstores(out[1]), {'8'})
        self.assertEqual(vloads(out[1]), {'0', '1', '8'})
        self.assertEqual(vstores(out[3]), {'0'})   # v8 as the context has it since the call

    def test_abi_keeps_v8_to_v15_across_a_plain_call(self):
        _decl, out = run([(0, "wD(c, 8, RD(1));", True), (4, "wD(c, 1, RD(8));", True), (8, CALL, True),
                          (12, "return;", False)], abi=True)
        self.assertEqual(vstores(out[2]), {'1'})
        self.assertEqual(vloads(out[2]), {'1'})
        self.assertEqual(vstores(out[3]), {'8'})   # still dirty: stored at the exit
        # careful (landing pads, setjmp) or exact: every one, as without abi
        _decl, out = run([(0, "wD(c, 8, RD(1));", True), (4, CALL, True), (8, "return;", False)], careful=True, abi=True)
        self.assertEqual(vstores(out[1]), {'8'})

    def test_compound_writes_are_dirty(self):
        _decl, out = run([(0, "{ c->v[3].d[0] |= 0x5ull; c->v[3].d[1] = 0; }", True), (4, "return;", False)])
        self.assertEqual(vstores(out[1]), {'3'})

    def test_structure_helpers_become_locals(self):
        _decl, out = run([(0, "{ u64 a_ = X(0); rt_ldst_multi(c, 1, 30, 3, 1, 4, 1, a_); }", True),
                          (4, "rt_tbl(c, 5, 31, 2, 6, 1, 0);", True), (8, "return;", False)])
        self.assertIn("memcpy(&v_30, RT_HOST(a_ + 0), 16); memcpy(&v_31, RT_HOST(a_ + 16), 16); memcpy(&v_0, RT_HOST(a_ + 32), 16);", out[0])
        self.assertIn("v_5 = rt_tbll(v_31, v_0, v_31, v_31, 2, v_6, v_5, 1, 0);", out[1])
        self.assertEqual(vstores(out[2]), {'0', '5', '30', '31'})

    def test_unknown_context_use_leaves_the_function(self):
        self.assertIsNone(run([(0, "wS(c, 0, RS(1));", True), (4, "rt_inline_hook(c, 0x7100000004ull);", True),
                               (8, "return;", False)]))
        self.assertIsNone(run([(0, "X(0) = X(1);", True), (4, "return;", False)]))   # (no vector register)

    def test_worth_it_rule(self):
        vcache.RATIO = 1
        body = [(0, "wD(c, 8, RD(9));", True)] + [(4 + 4 * i, CALL, True) for i in range(3)] + [(16, "return;", False)]
        self.assertIsNone(run(body))   # 1 statement, 3 calls x 2 registers


class IcacheTests(unittest.TestCase):
    """SSBU_ICACHE's call sites start tagged {1, 0} (host.c RT_SITE_TAG, so the runtime records them and empties them when a
    hook is installed), are marked as calls, and plugins (FLAGS_XFER) keep the plain lookup."""
    def lifter(self, xfer=False):
        from types import SimpleNamespace
        import lift
        return lift, SimpleNamespace(xfer=xfer, base=0x7100000000, landing=lambda ret, s: s)

    def test_sites_are_tagged_and_marked(self):
        lift, me = self.lifter()
        old, lift.ICACHE = lift.ICACHE, True
        try:
            call = lift.Lifter.call_indirect(me, 8, 0x1004)
            self.assertIn("static RtCache k_ = {1, 0};", call)
            self.assertIn("@S@ rt_target(t_, &k_)(c); @R@", mark_syncs(call))
            _l, plug = self.lifter(xfer=True)
            self.assertIn("rt_lookup(t_)(c);", lift.Lifter.call_indirect(plug, 8, 0x1004))
        finally:
            lift.ICACHE = old
        self.assertNotIn("RtCache", lift.Lifter.call_indirect(me, 8, 0x1004))   # (off: as before)


class CompiledTests(unittest.TestCase):
    """The same statements compiled both ways and run on the same context and memory: the same results."""

    @classmethod
    def setUpClass(cls):
        import cc
        cls.cc = cc
        if not os.path.isfile(cc.CLANG) and not shutil.which(cc.CLANG):
            raise unittest.SkipTest("no clang-cl")

    def test_same_results(self):
        body = [(0, "ldv128(c, 1, X(0));", True), (4, "{ u64 a_ = X(0) + 0x10ull; rt_ldst_multi(c, 1, 2, 2, 1, 4, 1, a_); }", True),
                (8, "wS(c, 4, RS(1) * RS(2) + RS(3));", True), (12, "rt_tbl(c, 5, 1, 2, 3, 1, 0);", True),
                (16, "{ V128 a_ = c->v[1], b_ = c->v[2], d_ = c->v[6], r_ = {0}; for (int i_ = 0; i_ < 4; i_++) r_.s[i_] = a_.s[i_] ^ b_.s[i_]; c->v[6] = r_; }", True),
                (20, "{ c->v[7].d[0] |= 0x3ull; c->v[7].d[1] = 0; }", True),
                (24, "stv128(c, 6, X(1));", True), (28, "{ u64 a_ = X(1) + 0x10ull; rt_ldst_multi(c, 0, 4, 2, 2, 4, 1, a_); }", True),
                (32, "return;", False)]
        old = vcache.RATIO
        vcache.RATIO = 0
        try:
            decl, out = vcache.apply([(pc, mark_syncs(s), f) for pc, s, f in body], False, False, False)
        finally:
            vcache.RATIO = old
        gdecl, cached = regcache.apply(out, set(), False, False)
        plain_decl, plain = regcache.apply([(pc, mark_syncs(s), f) for pc, s, f in body], set(), False, False)

        def fn(name, decls, stmts, prelude=""):
            return prelude + f"void {name}(Cpu *c) {{ u32 nf = 0, zf = 0, cf = 0, vf = 0;\n" + "\n".join(decls) + "\n" + \
                "\n".join(s.replace("@", "") for _pc, s in stmts) + "\n}\n"
        src = ('#include "recomp.h"\n#include <stdio.h>\n' + vcache.PRELUDE + fn("f_new", decl + gdecl, cached) + fn("f_old", plain_decl, plain) +
               r'''
GuestFn *rt_lookup(u64 a) { return 0; }
GuestFn *rt_lookup_cached(u64 a, RtCache *k) { return 0; }
void rt_trap(Cpu *c, u64 pc, const char *why) { for (;;); }
void rt_svc(Cpu *c, u32 n) {}
int main(void) {
    static u8 mem[2][256]; static Cpu a, b;
    for (int i = 0; i < 256; i++) mem[0][i] = mem[1][i] = (u8)(i * 37 + 11);
    for (int r = 0; r < 32; r++) for (int i = 0; i < 16; i++) a.v[r].b[i] = b.v[r].b[i] = (u8)(r * 16 + i * 3);
    a.x[0] = (u64)(uintptr_t)mem[0]; a.x[1] = (u64)(uintptr_t)(mem[0] + 128);
    b.x[0] = (u64)(uintptr_t)mem[1]; b.x[1] = (u64)(uintptr_t)(mem[1] + 128);
    f_new(&a); f_old(&b);
    int same = !memcmp(a.v, b.v, sizeof a.v) && !memcmp(mem[0], mem[1], 256);
    printf("%s\n", same ? "same" : "DIFFERENT");
    return !same;
}
''')
        d = tempfile.mkdtemp()
        try:
            c, exe = os.path.join(d, "t.c"), os.path.join(d, "t.exe")
            Path(c).write_text(src)
            r = subprocess.run([self.cc.CLANG, "/O2", *(f for f in self.cc.GAME_CFLAGS if f not in self.cc.STORE_MARKS), c, "/Fe" + exe, "/Fo" + os.path.join(d, "t.obj")],
                               capture_output=True, text=True, cwd=d)
            if r.returncode:
                self.skipTest("could not link a test program: " + (r.stdout + r.stderr)[-300:])
            r = subprocess.run([exe], capture_output=True, text=True)
            self.assertEqual(r.stdout.strip(), "same")
        finally:
            shutil.rmtree(d, ignore_errors=True)


if __name__ == "__main__":
    unittest.main()
