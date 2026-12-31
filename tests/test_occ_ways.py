"""tools/dev/occcases.py: what is, and what is not, a way of its own through our own compiler."""
import os
import struct
import sys
import tempfile
import unittest

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path[:0] = [os.path.join(ROOT, "tools"), os.path.join(ROOT, "tools", "dev")]
import cc  # noqa: E402
import lift  # noqa: E402
import occ_opt  # noqa: E402
try:
    import numpy as np
    import occcover
except ImportError:
    np = None

RET = 0xD65F03C0
CMP = 0xEB01001F   # cmp x0, x1
DIFFERENT = {   # (words before, one, the other)
    "lslv, lsrv": ((), 0x9AC22020, 0x9AC22420), "asrv, rorv": ((), 0x9AC22820, 0x9AC22C20), "lslv w, x": ((), 0x1AC22020, 0x9AC22020),
    "orr lsl #3, lsr #3": ((), 0xAA020C20, 0xAA420C20), "orr asr #3, ror #3": ((), 0xAA820C20, 0xAAC20C20), "orr lsl #0, #1": ((), 0xAA020020, 0xAA020420),
    "and, eor": ((), 0x8A020020, 0xCA020020), "fmul, fdiv": ((), 0x1E620820, 0x1E621820), "fadd, fsub": ((), 0x1E622820, 0x1E623820), "fadd s, d": ((), 0x1E222820, 0x1E622820),
    "csel eq, vs": ((CMP,), 0x9A820020, 0x9A826020), "csel gt, le": ((CMP,), 0x9A82C020, 0x9A82D020), "ccmp #0, #4": ((CMP,), 0xFA400020, 0xFA400024),
    "ldrb, ldrh": ((), 0x39400020, 0x79400020), "ldrh, ldr w": ((), 0x79400020, 0xB9400020), "ldrsb w, x": ((), 0x39C00020, 0x39800020), "strb, str w": ((), 0x39000020, 0xB9000020),
    "ubfx #0, #4": ((), 0xD3401C20, 0xD3442C20), "mov v0.s[0], v1.s[1]; s[2]": ((), 0x6E042420, 0x6E044420), "movk #0, #16": ((), 0xF2824680, 0xF2A24680),
    "scvtf d, x; fcvtzs x, d": ((), 0x9E620020, 0x9E780020), "fcvtzs, fcvtzu": ((), 0x9E780020, 0x9E790020), "frintm, frintz": ((), 0x1E654020, 0x1E65C020), "clz, rbit": ((), 0xDAC01020, 0xDAC00020)}
SAME = {"lslv": ((), 0x9AC22020, 0x9AC52083), "orr lsl #3, #5": ((), 0xAA020C20, 0xAA051483), "ldrb": ((), 0x39400020, 0x39400083), "fadd": ((), 0x1E622820, 0x1E652883), "clz": ((), 0xDAC01020, 0xDAC01083)}

STP, LDP, BLR = 0xA9BD7BFD, 0xA8C37BFD, 0xD63F0100   # stp x29, x30, [sp, #-48]!; ldp x29, x30, [sp], #48; blr x8
# (functions that keep one, two, three registers over a call: mov x19, x0 ...; blr x8; add x0, x0, x19 ...)
SAVES = {k: (STP, *(0xAA0003E0 | i << 16 | 19 + i for i in range(k)), BLR, *(0x8B000000 | 19 + i << 16 for i in range(k)), LDP, RET) for k in (1, 2, 3)}


@unittest.skipUnless(np is not None and sys.platform == "win32" and os.path.exists(cc.CLANG), "a development tool, with Windows' clang and numpy")
class Ways(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.was, sys.argv = sys.argv, ["x", "--values"]
        cls.dir = tempfile.mkdtemp()
        cls.count = occcover.Count(cls.dir)

    @classmethod
    def tearDownClass(cls):
        sys.argv = cls.was

    def cases(self, words, sysv=False):
        img = struct.pack(f"<{len(words)}I", *words) + bytes(64)
        m = occ_opt.Module(lift.Lifter(img, {0}, 0x7100000000), [(0, 4 * len(words))], [0])
        m.sysv = sysv
        others = np.zeros(len(m.img) // 4 + 1, "u1")
        c = self.count(m, [(0, 4 * len(words))], np.zeros(len(others), "u1"), os.path.join(self.dir, "x.obj"), (np.zeros(0, "u8"), others))
        self.assertTrue(len(c))
        return c

    def ways(self, before, word, sysv=False):
        c = self.cases((*before, word, RET), sysv)
        return set(c["key"][(c["kind"] == 2) & (c["word"] == word)].tolist())   # (its code, without the return's)

    def whole(self, words, sysv=False):
        c = self.cases(words, sysv)
        return set(c["key"][c["kind"] == 0].tolist())

    def test_different(self):
        for name, (before, a, b) in DIFFERENT.items():
            with self.subTest(name):
                a, b = self.ways(before, a), self.ways(before, b)
                self.assertTrue(a - b and b - a)

    def test_register_numbers(self):
        for name, (before, a, b) in SAME.items():
            with self.subTest(name):
                self.assertEqual(self.ways(before, a), self.ways(before, b))

    def test_systems(self):
        """Linux's and Windows' code: a way of each where it has to do with the system, else the same."""
        for name, word, same in (("add", 0x8B020020, True), ("ldr", 0xF9400020, True), ("fadd", 0x1E622820, True), ("blr x8", 0xD63F0100, False), ("lslv", 0x9AC22020, False),
                                 ("umulh", 0x9BC27C20, False), ("ldxr", 0xC85F7C20, False), ("frintm", 0x1E654020, False)):
            with self.subTest(name):
                a, b = self.ways((), word), self.ways((), word, sysv=True)
                self.assertEqual(a == b, same)

    def test_whole_function(self):
        """Its frame, registers and unwind data: none shared by the systems; how many registers it saves is a way, too."""
        for name, words in (("leaf", (0x8B020020, RET)), ("with a call", SAVES[1])):
            with self.subTest(name):
                a, b = self.whole(words), self.whole(words, sysv=True)
                self.assertTrue(a and b)
                self.assertFalse(a & b)
        for sysv in (False, True):
            with self.subTest(sysv=sysv):
                one, two, three = (self.whole(SAVES[k], sysv) for k in (1, 2, 3))
                self.assertTrue(one - two and two - one and two - three and three - two and three - one)


if __name__ == "__main__":
    unittest.main()
