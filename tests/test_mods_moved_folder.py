"""Mods and HDR in an install whose folder was moved, renamed or copied from another PC: romfs.cfg names the game's data by the
old place. The game finds it by itself; Apply and HDR stopped ("No such file or directory: ... romfs.layers")."""
from pathlib import Path
import os
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import mods  # noqa: E402

OLD = 'D:\\Games\\OpenSmash\\dump\\modules\\' if os.name == 'nt' else '/old/OpenSmash/dump/modules/'


class MovedFolderTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix='mods-moved-test-')
        self.addCleanup(temp.cleanup)
        self.tree = mods.Tree(temp.name)
        self.modules = Path(self.tree.modules)
        self.modules.mkdir(parents=True)
        for name in ('romfs.layers', 'romfs_update.bin'):
            (self.modules / name).write_bytes(b'x')

    def write(self, name, folder):
        (self.modules / name).write_text(f'layered\n{folder}romfs.layers\n{folder}romfs_update.bin\n', encoding='utf-8')

    def test_named_by_their_place_here(self):
        for name in ('romfs.cfg', 'romfs_vanilla.cfg'):
            self.write(name, OLD)
        here = ['layered', str(self.modules / 'romfs.layers'), str(self.modules / 'romfs_update.bin')]
        self.assertEqual(mods.vanilla_cfg(self.tree), here)
        for name in ('romfs.cfg', 'romfs_vanilla.cfg'):
            self.assertEqual((self.modules / name).read_text(encoding='utf-8').splitlines(), here)

    def test_an_install_in_its_place_is_left_alone(self):
        self.write('romfs.cfg', str(self.modules) + os.sep)
        before = (self.modules / 'romfs.cfg').read_bytes()
        mods.vanilla_cfg(self.tree)
        self.assertEqual((self.modules / 'romfs.cfg').read_bytes(), before)
        self.assertFalse((self.modules / 'romfs.cfg.before-move').exists())


if __name__ == '__main__':
    unittest.main()
