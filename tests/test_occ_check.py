"""tools/occ_opt.c's check of its own output (WRONG): a compiler with a fault planted in it must leave the function alone."""
import os
import struct
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "tools"))
import cc  # noqa: E402
import occ_opt  # noqa: E402
from lift import Lifter  # noqa: E402

RET = 0xD65F03C0


def ldr(q, slot):
    return 0x3DC00000 | slot << 10 | q                      # ldr q<q>, [x0, #16 * slot]


def store(q, slot):
    return 0x3D800000 | slot << 10 | 1 << 5 | q             # str q<q>, [x1, #16 * slot]


def fsub(d, n, m):
    return 0x4EA0D400 | m << 16 | n << 5 | d                # fsub v<d>.4s, v<n>.4s, v<m>.4s


# Five vector registers and the result take the six xmm; the comparison that looks for NaN takes the one of v2, an operand. The helper for a
# NaN result reads v2 in the context, and nothing else does (v2 and v3 are loaded again).
EVICTED = [ldr(2, 0), ldr(3, 1), ldr(6, 2), ldr(7, 3), ldr(1, 4), fsub(1, 2, 3), ldr(2, 9), ldr(3, 10),
           store(2, 0), store(3, 1), store(6, 2), store(7, 3), store(1, 4), RET]


@unittest.skipUnless(sys.platform == "win32" and os.path.isfile(cc.CLANG), "needs the build's clang")
class Planted(unittest.TestCase):
    def setUp(self):
        self.was, self.dir = occ_opt.SOURCE, tempfile.mkdtemp()

    def tearDown(self):
        occ_opt.SOURCE = self.was

    def left(self, words, fault=None):
        """Whether the compiler (with `fault`: (its text, the text instead)) leaves the function to clang."""
        occ_opt.SOURCE = self.was
        if fault:
            with open(self.was, encoding="utf-8") as f:
                text = f.read()
            self.assertEqual(text.count(fault[0]), 1, "the text of the planted fault is not in occ_opt.c any more")
            occ_opt.SOURCE = os.path.join(self.dir, "occ_opt.c")
            with open(occ_opt.SOURCE, "w", encoding="utf-8", newline="\n") as f:
                f.write(text.replace(*fault))
        image = struct.pack(f"<{len(words)}I", *words)
        module = occ_opt.Module(Lifter(image, {0}, 0x7100000000), [(0, len(image))], [0])
        module.open = True
        return bool(module.compile([(0, len(image))], os.path.join(self.dir, "f.obj"))[1])

    def test_vector_register_not_stored_before_the_nan_helper(self):
        self.assertFalse(self.left(EVICTED))
        self.assertTrue(self.left(EVICTED, ("{ vput(j, x); j->s.xv[x] = -1; return x; }",
                                            "{ j->s.xd &= ~(1 << x); j->s.xv[x] = -1; return x; }")))

    def test_no_room_left(self):
        """Too little room asked for the code: nothing is written past the table's end, the function goes to clang; one that fits is made."""
        ask = "static void reserve(J *j, u32 more) { GROW(j->t, j->n, j->cap, more); }"
        self.assertTrue(self.left(EVICTED, (ask, "static void reserve(J *j, u32 more) { (void)more; if (!j->t) GROW(j->t, j->n, j->cap, 8); }")))
        self.assertFalse(self.left([RET], (ask, "static void reserve(J *j, u32 more) { (void)more; if (!j->t) GROW(j->t, j->n, j->cap, 8); }")))


if __name__ == "__main__":
    unittest.main()
