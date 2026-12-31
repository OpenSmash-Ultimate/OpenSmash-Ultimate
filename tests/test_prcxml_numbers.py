"""Whole numbers in a mod's .prcxml with a zero in front: "08" is eight. Python's int(text, 0) refuses it, the whole file was
left out, and a modded echo fighter wore costume 0 instead of its own ("color_start_index" 08)."""
from pathlib import Path
import sys
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import prc  # noqa: E402


class NumbersTests(unittest.TestCase):
    def test_leading_zeros(self):
        self.assertEqual([prc.whole(t) for t in ('08', '8', '0', '00', '-08', '010', '0x10', '24')], [8, 8, 0, 0, -8, 10, 16, 24])
        with self.assertRaises(ValueError):
            prc.whole('eight')

    def test_a_patch_with_them(self):
        kind, fields = prc.read_xml('<struct><byte hash="color_start_index">08</byte><int hash="save_no">-007</int></struct>')
        self.assertEqual(kind, prc.STRUCT)
        self.assertEqual(sorted(value for _key, (_kind, value) in fields), [-7, 8])


if __name__ == '__main__':
    unittest.main()
