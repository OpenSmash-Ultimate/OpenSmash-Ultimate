"""tools/recomp.py's GAME_FIXES: replacements in the game's own code by its build id, always on (no switch, unlike
CODE_PATCHES)."""
import os
import struct
import sys
import types
import unittest
from unittest import mock

sys.path.insert(0, os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'tools'))
import lift  # noqa: E402
import recomp  # noqa: E402

MOV_1, MOV_2, RET = 0x52800020, 0x52800040, 0xD65F03C0   # mov w0, #1; mov w0, #2; ret


class GameFixes(unittest.TestCase):
    IMG = struct.pack('<2I', MOV_1, RET) + bytes(8)

    def patches(self, build_id):
        mod = types.SimpleNamespace(build_id=build_id, image=self.IMG, u32=lambda off: struct.unpack_from('<I', self.IMG, off)[0])
        with mock.patch.object(recomp, 'GAME_FIXES', {'AA': {0: ([MOV_2], 'made up')}}), \
                mock.patch.object(recomp, 'plugin_patches', lambda name: []), \
                mock.patch.object(recomp, 'skyline_patches', lambda name: []), \
                mock.patch.object(recomp, 'local_patches', lambda name: []), \
                mock.patch.object(recomp, 'inline_points', lambda name: []):
            return recomp.code_patches(mod, 'made_up')

    def test_only_its_build(self):
        self.assertEqual(self.patches('AA'), {0: [MOV_2]})
        self.assertEqual(self.patches('BB'), {})

    def test_always_on(self):
        fixed, _reasons, _callees = lift.Lifter(self.IMG, {0}, patches=self.patches('AA')).lift_function(0, 8)
        meant, _reasons, _callees = lift.Lifter(struct.pack('<2I', MOV_2, RET) + bytes(8), {0}).lift_function(0, 8)
        self.assertEqual(fixed, meant)   # (as if the game had the replacement: no rt_code_patches_on)

    def test_words(self):
        for build_id, fixes in recomp.GAME_FIXES.items():
            self.assertRegex(build_id, '^[0-9A-F]{40}$')
            for off, (words, what) in fixes.items():
                self.assertEqual(off % 4, 0)
                self.assertTrue(words and what)
                self.assertNotIn(off, {p[0] for p in recomp.CODE_PATCHES.get(build_id, [])})


if __name__ == '__main__':
    unittest.main()
