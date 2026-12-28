"""The settings menu's letters and icons out of the player's game files (tools/menu_skin.py), on made-up files."""
from pathlib import Path
import struct
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import menu_skin as k  # noqa: E402

FONT = b'OTTO' + struct.pack('>4H', 4, 0, 0, 0) + b''.join(t + bytes(12) for t in (b'CFF ', b'cmap', b'head', b'hhea')) + bytes(range(256)) * 4


def scrambled(font, key=b'\x49\x62\x18\x06'):
    return b'\1\2\3\4\5\6\7\0' + bytes(b ^ key[i & 3] for i, b in enumerate(font))


class Skin(unittest.TestCase):
    def test_a_font_is_read_whatever_its_word(self):
        for key in (b'\x49\x62\x18\x06', b'\xff\0\x12\x34'):
            self.assertEqual(k.unscramble(scrambled(FONT, key)), FONT)
        self.assertEqual(k.unscramble(FONT), FONT)
        with self.assertRaises(ValueError):
            k.unscramble(bytes(4096))

    def test_the_options_icons_are_told_apart(self):
        looks = {r: v[0] for r, v in k.ICONS.items() if v[0]}
        for r, a in looks.items():
            self.assertEqual(min(looks, key=lambda o: k.unlike(a, looks[o])), r)
            self.assertGreater(min(k.unlike(a, b) for o, b in looks.items() if o != r), k.FITS)

    def test_the_globe_is_made_whole_and_its_line_is_not(self):
        w, h = 120, 60   # (half a disc of radius 40 cut at its middle, and an arc round it on the left)
        def at(x, y):
            r = ((x - 70) ** 2 + (y - h) ** 2) ** 0.5
            return 255 if r < 40 or (50 < r < 58 and x < 70) else 0
        m = (w, h, bytes(at(x, y) for y in range(h) for x in range(w)))
        fw, fh, px = k.whole_globe(m)
        self.assertEqual((fw, px[:w * h]), (w, m[2]))
        self.assertTrue(98 <= fh <= 101, fh)
        self.assertEqual(px[(h + 5) * w + 70], 255)   # (the globe goes on)
        self.assertEqual(max(px[(h + 5) * w:(h + 5) * w + 25]), 0)   # (the line does not)
        whole = (40, 40, b'\xff' * 1600)
        self.assertEqual(k.whole_globe(whole), whole)   # (another picture: as it is)

    def test_bc7_opacity(self):
        self.assertEqual(k.bc7_alpha(bytes(16)), bytes(16))
        self.assertEqual(k.bc7_alpha(b'\x01' + bytes(15)), b'\xff' * 16)   # (a mode without opacity)
        # mode 6: opacity ends 0 and 255, the pixels' numbers 0, 15, 0, 15...
        v = 1 << 6 | 127 << 56 | 1 << 64 | sum((15 if i & 1 else 0) << (65 + 4 * i - (i > 0)) for i in range(16))
        self.assertEqual(k.bc7_alpha(v.to_bytes(16, 'little')), b'\0\xff' * 8)

    def test_a_fighters_shape(self):
        clear, full = bytes(16), (1 << 6 | 127 << 49 | 127 << 56 | 3 << 63).to_bytes(16, 'little')
        blocks = b''.join(full if 2 <= y < 6 and 3 <= x < 5 else clear for y in range(8) for x in range(8))
        old, k.menu_hand.deswizzle = k.menu_hand.deswizzle, lambda raw, *_: raw
        try:
            self.assertEqual(k.outline((0x2001, 32, 32, 0, blocks)), (4, 8, b'\xff' * 32))
            self.assertIsNone(k.outline((0x2001, 32, 32, 0, full * 64)))   # (no opacity in it)
        finally:
            k.menu_hand.deswizzle = old
        self.assertEqual(len(set(k.FIGHTERS)), len(k.FIGHTERS))

    def test_a_sound_of_the_stage_editors(self):
        """a .nus3audio put together: its sounds by their names; the three kept as they are"""
        have = [(k.TONES['scroll_shrink'], b'IDSP' + bytes(60)), (k.TONES['scroll_grow'], b'IDSP' + b'\7' * 90), (k.TONES['scroll_start'], b'OPUS' + b'\5' * 33)]
        names = b''.join(n.encode() + b'\0' for n, _ in have)
        part = lambda tag, b: tag + struct.pack('<I', len(b)) + b
        n = len(have)
        tnnm = 8 + (12 + 4) + 3 * 8 + 4 * n + 4 * n + 8 * n + 8
        pack = tnnm + len(names) + 8 + 5 + 8
        offs, at, files, body = [], tnnm, [], b''
        for name, d in have:
            offs.append(at); at += len(name) + 1
            files += [pack + len(body), len(d)]; body += d + bytes(-len(d) % 16)
        d = (b'NUS3' + struct.pack('<I', 0) + part(b'AUDIINDX', struct.pack('<I', n)) + part(b'TNID', struct.pack('<3I', 0, 1, 2)) + part(b'NMOF', struct.pack('<3I', *offs))
             + part(b'ADOF', struct.pack('<6I', *files)) + part(b'TNNM', names) + part(b'JUNK', bytes(5)) + part(b'PACK', body))
        self.assertEqual(k.tones(d), dict(have))
        parts = k.collect(lambda p: d if p == k.SOUNDS else None, lambda *_: None)
        self.assertEqual({p[0]: p[1:] for p in parts}, {r: (3, 0, 0, dict(have)[t]) for r, t in k.TONES.items()})
        self.assertEqual(k.sounds(lambda p: b'NUS3' + bytes(9), lambda *_: None), [])

    def test_missing_layouts_leave_the_letters(self):
        parts = k.collect(lambda p: scrambled(FONT) if p.endswith('-ub.bfotf') else None, lambda *_: None)
        self.assertEqual([p[0] for p in parts], ['ub'])

    def test_the_file(self):
        with tempfile.TemporaryDirectory() as t:
            out = str(Path(t) / 'skin.bin')
            k.write([('ub', 0, 0, 0, FONT), ('game', 1, 2, 2, b'\0\1\2\3')], out)
            d = Path(out).read_bytes()
            self.assertEqual(d[:12], k.MAGIC + struct.pack('<I', 2))
            name, kind, w, h, at, size = struct.unpack_from('<24s5I', d, 12 + 44)
            self.assertEqual((name.rstrip(b'\0'), kind, w, h, d[at:at + size]), (b'game', 1, 2, 2, b'\0\1\2\3'))
            self.assertTrue(k.made(out))

    def test_no_game_data_does_not_stop_a_build(self):
        with tempfile.TemporaryDirectory() as t:
            self.assertFalse(k.ensure(log=lambda *_: None, cfg=str(Path(t) / 'none.cfg'), out=str(Path(t) / 'o.bin')))


if __name__ == '__main__':
    unittest.main()
