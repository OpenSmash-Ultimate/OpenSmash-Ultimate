"""tools/lift.py Lifter.pad_at: the index by pc gives what the search one site at a time gives."""
import os
import random
import sys
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "tools"))
import lift  # noqa: E402


def lifter(sites, fstart, fend, index):
    lf = lift.Lifter.__new__(lift.Lifter)
    lf.sites, lf.fstart, lf.fend, lf._pad_at = sites, fstart, fend, None
    old, lift.PAD_INDEX = lift.PAD_INDEX, index
    try:
        lf.pad_at(fstart)   # (the index is made here, under this PAD_INDEX)
    finally:
        lift.PAD_INDEX = old
    return lf


class PadIndex(unittest.TestCase):
    def check(self, sites, fstart, fend):
        a, b = lifter(sites, fstart, fend, True), lifter(sites, fstart, fend, False)
        for pc in range(fstart - 64, fend + 64, 4):
            self.assertEqual(a.pad_at(pc), b.pad_at(pc), hex(pc))

    def test_random_sites(self):
        rnd = random.Random(5)
        for _ in range(200):
            fstart = rnd.randrange(0, 1 << 16) * 4
            fend = fstart + rnd.randrange(1, 400) * 4
            sites = []
            for _ in range(rnd.randrange(0, 30)):
                s = fstart + rnd.randrange(-40, fend - fstart + 40)   # (not always a multiple of 4)
                e = s + rnd.randrange(0, 200)
                lp = fstart + rnd.randrange(-20, fend - fstart + 20) * 4 // 4 * 4 if rnd.random() < 0.9 else fend + 8
                if rnd.random() < 0.3:
                    lp |= lift.ANY_SP
                sites.append((s, e, lp))
            self.check(sites, fstart, fend)

    def test_overlapping_falls_back(self):
        sites = [(0x1000, 0x9000, 0x1010)] * 50   # (ranges far larger than the function: the search one by one)
        lf = lifter(sites, 0x1000, 0x1100, True)
        self.assertIs(lf._pad_at, False)
        self.check(sites, 0x1000, 0x1100)


if __name__ == "__main__":
    unittest.main()
