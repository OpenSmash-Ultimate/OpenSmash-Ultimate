"""tools/mac/icon.py: the .icns of the game's app, Play SSBU and the launcher, from media/opensmash.ico and the 512-pixel picture."""
import os
import struct
import subprocess
import sys
import tempfile
import unittest

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'mac'))
import icon  # noqa: E402


class Icon(unittest.TestCase):
    def test_pictures(self):
        """OpenSmash's own icon, not docs/assets/opensmash.ico's old one: every size an .icns names, each an exact picture."""
        self.assertEqual(os.path.relpath(icon.ICO, ROOT), os.path.join('media', 'opensmash.ico'))
        of = icon.pictures()
        for _name, px in icon.ICONSET:
            self.assertEqual(struct.unpack('>II', of[px][16:24]), (px, px))   # (its IHDR)
        self.assertIn(512, of)
        self.assertNotIn(512, icon.pictures(large=os.path.join(ROOT, 'not there.png')))

    def test_not_an_ico(self):
        for data in (b'', b'\0\0\1\0\0\0', b'\0\0\1\0\2\0' + bytes(20), b'\x89PNG' * 9):
            self.assertEqual(icon.ico_pictures(data), {})

    @unittest.skipUnless(sys.platform == 'darwin', 'needs iconutil')
    def test_made(self):
        with tempfile.TemporaryDirectory() as tmp:
            icns, back = os.path.join(tmp, 'new', 'a.icns'), os.path.join(tmp, 'a.iconset')
            self.assertIsNone(icon.make(icns))
            subprocess.run(['iconutil', '-c', 'iconset', icns, '-o', back], check=True, capture_output=True)
            names = os.listdir(back)
            self.assertIn('icon_256x256@2x.png', names)
            self.assertIn('icon_512x512.png', names)
            self.assertIn('icon_16x16.png', names)
            self.assertTrue(icon.make(os.path.join(tmp, 'none.icns'), {}))


if __name__ == '__main__':
    unittest.main()
