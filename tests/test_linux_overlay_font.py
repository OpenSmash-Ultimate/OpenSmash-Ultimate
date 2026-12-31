"""The in-game menu's letters on a game built on Linux (tools/linux/make_overlay_font.py): whole, whatever the system's monospace font."""
import importlib.util
from pathlib import Path
import sys
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
spec = importlib.util.spec_from_file_location('make_overlay_font', ROOT / 'tools/linux/make_overlay_font.py')
M = importlib.util.module_from_spec(spec)
spec.loader.exec_module(M)


class Font:
    """ascent: the line's, up and down: how far the letters go from the baseline; all as parts of the size."""
    def __init__(self, ascent, up, down, size=M.SIZE):
        self.ascent, self.up, self.down, self.size = ascent, up, down, size

    def getmetrics(self):
        return round(self.ascent * self.size), 0

    def getbbox(self, c, anchor):
        assert anchor == 'ls'
        return (0, -round(self.up * self.size), 20, round((self.down if c == 'g' else 0) * self.size))

    def font_variant(self, size):
        return Font(self.ascent, self.up, self.down, size)


class Placed(unittest.TestCase):
    def test_a_font_that_fits_stays_where_it_was(self):
        font, base = M.placed(Font(.93, .93, .2), 'Ag')
        self.assertEqual((font.size, base), (M.SIZE, 2 + 37))

    def test_a_tall_line_goes_up(self):
        font, base = M.placed(Font(1.07, .92, .24), 'Ag')   # (Noto Sans Mono: g ended 7 pixels under its cell)
        self.assertEqual(font.size, M.SIZE)
        self.assertEqual(base + 10, M.CELL_H)
        self.assertGreaterEqual(base - 37, 0)

    def test_tall_letters_get_smaller(self):
        font, base = M.placed(Font(1.2, 1.1, .3), 'Ag')
        self.assertLess(font.size, M.SIZE)
        self.assertTrue(base - round(1.1 * font.size) >= 0 and base + round(.3 * font.size) <= M.CELL_H)


if __name__ == '__main__':
    unittest.main()
