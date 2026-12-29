"""live_table.py: a mod's files for a game that is already open."""
from pathlib import Path
import sys
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import live_table  # noqa: E402


class FileFlagTests(unittest.TestCase):
    def test_what_the_graphics_chip_reads_starts_at_a_page(self):
        """An effect file at any address had its textures' memory refused, and the game stopped as the match loaded."""
        for path in ('effect/fighter/mario/ef_mario_c40.eff', 'effect/fighter/mario/trail_c40/tex_sword1.nutexb',
                     'ui/replace/chara/chara_1/chara_1_sceptile_00.bntx', 'ui/layout/menu/main_menu/main_menu/layout.arc'):
            self.assertEqual(live_table.own_flags(path), live_table.ALONE | 0x1000, path)

    def test_other_files_are_only_read_by_themselves(self):
        for path in ('fighter/mario/model/body/c40/model.numdlb', 'fighter/mario/param/vl.prc', 'sound/bank/fighter/se_mario_c40.nus3audio'):
            self.assertEqual(live_table.own_flags(path), live_table.ALONE, path)


if __name__ == '__main__':
    unittest.main()
