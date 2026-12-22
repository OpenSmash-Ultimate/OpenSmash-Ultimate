"""tools/regcache.py: guest registers kept in C locals, the context brought up to date where
something else reads it. Small hand-written bodies, as the lifter marks them."""
from pathlib import Path
import re
import sys
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import regcache  # noqa: E402
from lift import mark_syncs  # noqa: E402


def run(stmts, careful=False, exact=False, exact_at=()):
    """stmts: [(pc, C statement, falls through)] as the lifter makes them (unmarked). exact: an
    exact-caller; exact_at: pcs of direct calls to an exact-callee (tools/hooks.txt)."""
    decl, out = regcache.apply([(pc, mark_syncs(s, pc in exact_at), f) for pc, s, f in stmts], set(), careful, exact)
    return decl, [s for _pc, s in out]


def stores(s):
    return set(re.findall(r"c->x\[(\d+)\] = x_\d+", s)) | ({'sp'} if 'c->sp = x_sp' in s else set())


def loads(s):
    return set(re.findall(r"x_(\d+) = c->x\[\d+\]", s))


CALL = "X(30) = 0x7100001008ull; f_7100002000(c);"
PAD_CALL = "X(30) = 0x7100001008ull; if (rt_call_pad(c, f_7100002000, SP, 0x7100001010ull)) goto L_10;"   # (Lifter.landing)


class RegcacheTests(unittest.TestCase):
    def test_locals_replace_the_context(self):
        decl, out = run([(0, "X(1) = X(0) + 0x1ull;", True), (4, "SP = SP - 0x10ull;", True), (8, "return;", False)])
        self.assertIn("u64 x_0 = c->x[0], x_1 = c->x[1];", decl)
        self.assertIn("u64 x_sp = c->sp;", decl)
        self.assertEqual(out[0], "x_1 = x_0 + 0x1ull;")
        self.assertNotIn("X(", "".join(out))
        self.assertEqual(stores(out[2]), {'1', 'sp'})   # what changed, written back before returning

    def test_flags_xfer_return_stores_dirty(self):
        from lift import FLAGS_OUT
        _decl, out = run([(0, "X(0) = 0x1ull;", True), (4, f"{{ {FLAGS_OUT} return; }}", False)])
        self.assertEqual(stores(out[1]), {'0'})

    def test_call_spills_dirty_caller_saved_and_reloads_them(self):
        _decl, out = run([(0, "X(0) = X(19);", True), (4, "X(20) = 0x5ull;", True), (8, CALL, True),
                          (12, "X(2) = X(0) + X(20);", True), (16, "return;", False)])
        # x0 and the link register changed and the callee reads them; x20 (callee-saved) stays put
        self.assertEqual(stores(out[2]), {'0', '30'})
        self.assertEqual(loads(out[2]), {'0'})          # (x2 is written before anything reads it, x30 never read)
        self.assertEqual(stores(out[4]), {'2', '20'})   # (x0 and x30 are as the context has them)

    def test_frame_pointer_and_sp_reach_the_callee(self):
        _decl, out = run([(0, "SP = SP - 0x20ull;", True), (4, "X(29) = SP + 0x10ull;", True), (8, CALL, True), (12, "return;", False)])
        self.assertEqual(stores(out[2]), {'29', '30', 'sp'})

    def test_branches_merge_what_may_be_dirty(self):
        _decl, out = run([(0, "if (X(0) == 0) goto L_c;", True), (4, "X(1) = 0x1ull;", True),
                          (8, "X(2) = 0x2ull;", True), (12, CALL, True), (16, "return;", False)])
        self.assertEqual(stores(out[3]), {'1', '2', '30'})   # x1 written on the path that falls through

    def test_careful_functions_spill_callee_saved_too(self):
        _decl, out = run([(0, "X(19) = 0x1ull;", True), (4, CALL, True), (8, "return;", False)], careful=True)
        self.assertEqual(stores(out[1]), {'19', '30'})

    def test_landing_pad_reads_back_what_it_uses(self):
        _decl, out = run([(0, "X(19) = X(0);", True), (4, PAD_CALL, True), (8, "return;", False), (0x10, "X(0) = X(19);", True),
                          (0x14, "return;", False)], careful=True)
        self.assertEqual(stores(out[1]), {'19', '30'})
        self.assertRegex(out[1], r"if \(rt_call_pad\(c, f_7100002000, x_sp, 0x7100001010ull\)\) \{ x_19 = c->x\[19\]; +goto L_10; \}")
        self.assertEqual(loads(out[1]), {'19'})   # what the pad reads; nothing after a normal return
        self.assertNotIn('@', out[1])

    def test_exits_inside_conditions_are_braced(self):
        _decl, out = run([(0, "X(3) = 0x3ull;", True), (4, "if (zf) TAIL(f_7100003000)", True), (8, "return;", False)])
        self.assertRegex(out[1], r"^if \(zf\) \{ c->x\[3\] = x_3; +TAIL\(f_7100003000\) \}$")

    def test_setjmp_spills_all_and_reloads_after_longjmp(self):
        _decl, out = run([(0, "X(19) = 0x9ull;", True), (4, "if (!RT_SETJMP(*rt_setjmp(c))) X(0) = 0;", True),
                          (8, "X(1) = X(19);", True), (12, "return;", False)])
        self.assertIn("c->x[19] = x_19;", out[1])
        self.assertIn("else { x_0 = c->x[0]; x_19 = c->x[19];", out[1])


    # ---- the exact list (tools/hooks.txt)
    BODY = [(0, "X(19) = 0x5ull;", True), (4, "X(20) = X(0);", True), (8, "SP = SP - 0x20ull;", True), (12, CALL, True),
            (16, "X(0) = X(19) + X(20) + SP;", True), (20, "return;", False)]

    def test_exact_call_stores_and_reads_back_every_register(self):
        _decl, out = run(self.BODY, exact_at={12})
        self.assertEqual(stores(out[3]), {'19', '20', '30', 'sp'})
        self.assertEqual(loads(out[3]), {'19', '20'})   # (every one still read)
        self.assertIn('x_sp = c->sp;', out[3])
        self.assertNotIn('@', out[3])
        self.assertEqual(stores(out[5]), {'0'})   # nothing else is dirty after it

    def test_unmarked_call_is_as_before(self):
        _decl, out = run(self.BODY)
        self.assertEqual(stores(out[3]), {'30', 'sp'})
        self.assertEqual(loads(out[3]), set())
        self.assertEqual(stores(out[5]), {'0', '19', '20'})   # (SP went with the call)
        self.assertEqual(run(self.BODY, exact_at={4}), (_decl, out))   # (a mark on a statement with no call: nothing)

    def test_exact_caller_makes_every_call_exact(self):
        body = [(0, "X(19) = 0x5ull;", True), (4, "{ u64 t_ = X(8); X(30) = 0x7100001008ull; rt_lookup(t_)(c); }", True),
                (8, "X(21) = X(8) + X(19);", True), (12, "rt_svc(c, 0x1);", True), (16, "X(8) = X(19) + X(21);", True),
                (20, CALL, True), (24, "X(0) = X(8) + X(19) + X(21) + X(30);", True), (28, "return;", False)]
        _decl, out = run(body, exact=True)
        self.assertEqual((stores(out[1]), loads(out[1])), ({'19', '30'}, {'8', '19'}))
        self.assertEqual((stores(out[3]), loads(out[3])), ({'21'}, {'19', '21'}))   # (x8 is written before it is read)
        self.assertEqual((stores(out[5]), loads(out[5])), ({'8', '30'}, {'8', '19', '21', '30'}))
        _decl, plain = run(body)
        self.assertEqual(stores(plain[1]), {'30'})
        self.assertEqual(loads(plain[1]), {'8'})

    def test_exact_call_at_a_landing_pad(self):
        body = [(0, "X(19) = X(0);", True), (4, PAD_CALL, True), (8, "X(1) = X(19);", True), (12, "return;", False),
                (0x10, "X(0) = X(19);", True), (0x14, "return;", False)]
        _decl, out = run(body, careful=True, exact_at={4})
        at_pad, returned = out[1].split("rt_call_pad(")[1].split("goto L_10; }")
        self.assertEqual(loads(returned), {'19'})   # x19 too, after a normal return
        self.assertEqual(loads(at_pad), {'19'})
        _decl, careful = run(body, careful=True)
        at_pad, returned = careful[1].split("rt_call_pad(")[1].split("goto L_10; }")
        self.assertEqual((loads(at_pad), loads(returned)), ({'19'}, set()))

    def test_only_registers_still_read_are_read_back(self):
        """A register may be read on one path only, or by a later call that stores it (it may have changed on
        another path): both need it read back. One that is certain to be written first does not."""
        body = [(0, CALL, True), (4, "if (X(9) == 0) goto L_c;", True), (8, "X(1) = 0x1ull;", True), (0xc, CALL, True),
                (0x10, "X(3) = 0x2ull;", True), (0x14, "X(2) = X(3) + X(4);", True), (0x18, "return;", False)]
        _decl, out = run(body)
        self.assertEqual(stores(out[3]), {'1', '30'})
        self.assertEqual(loads(out[0]), {'1', '9'})    # x1: the second call stores it on the path that jumps too
        self.assertEqual(loads(out[3]), {'4'})
        # a write under a condition may not happen: what was there before is still read
        _decl, out = run([(0, CALL, True), (4, "if (zf) { X(5) = 0x1ull; }", True), (8, "X(6) = X(5);", True), (12, "return;", False)])
        self.assertEqual(loads(out[0]), {'5'})
        # around a loop: read by the next time round
        _decl, out = run([(0, "X(7) = X(7) + X(8);", True), (4, CALL, True), (8, "if (X(19) != 0) goto L_0;", True), (12, "return;", False)])
        self.assertEqual(loads(out[1]), {'7', '8'})


if __name__ == '__main__':
    unittest.main()
