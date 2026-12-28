"""The game's fight flag, the Controls screen and the stage editor (runtime/hle_fight_test.c, fight_of_a_scene): their test fight leaves the
flag set, and the menus after it are no fight; the next fight, and every other, is one. The real code, taken from the source."""
import re
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CC = shutil.which('clang') or shutil.which('gcc')


@unittest.skipUnless(CC, 'a C compiler')
class FightFlag(unittest.TestCase):
    def run_it(self, *steps):
        """steps: (the game's flag, the scene, for how many frames); what game_fight_on would say at the last of each"""
        text = (ROOT / 'runtime' / 'hle_fight_test.c').read_text(encoding='utf-8')
        code = re.search(r'static int fight_of_a_scene\(.*?\n}\n', text, re.S).group(0)
        self.assertIn('fight_of_a_scene(ready_go(), GetTickCount64(), news_scene_name)', text)
        body = ''.join(f'strcpy(at, "{s}"); for (int i = 0; i < {n}; i++) {{ now += 16; r = fight_of_a_scene({f}, now, scene); }} printf("%d ", r);\n' for f, s, n in steps)
        with tempfile.TemporaryDirectory() as d:
            c, exe = Path(d) / 'f.c', Path(d) / 'f'
            c.write_text('#include <stdio.h>\n#include <string.h>\ntypedef unsigned long long u64;\n' + code +
                         'static char at[32];\nstatic void scene(char n[32]) { strcpy(n, at); }\nint main(void) { u64 now = 90000000; int r = 0;\n' + body + 'return 0; }\n')
            subprocess.run([CC, '-w', str(c), '-o', str(exe)], check=True)
            return [int(x) for x in subprocess.run([str(exe)], capture_output=True, text=True, check=True).stdout.split()]

    def test_the_controls_screen_left(self):
        self.assertEqual(self.run_it((0, 'OptionTopScene', 30), (0, 'OptionButtonScene', 60), (1, 'OptionButtonScene', 900), (1, '', 6), (1, 'OptionTopScene', 7),
                                     (1, 'OptionTopScene', 9000), (1, 'MainMenuScene', 900), (0, 'MeleeScene', 1), (1, 'MeleeScene', 1), (1, 'MeleeScene', 9000), (0, 'MeleeScene', 1)),
                         [0, 0, 1, 1, 0, 0, 0, 0, 1, 1, 0])

    def test_left_as_its_fight_comes_on(self):
        self.assertEqual(self.run_it((1, 'OptionButtonScene', 1), (1, 'OptionTopScene', 7)), [1, 0])

    def test_back_in_it(self):
        self.assertEqual(self.run_it((1, 'OptionButtonScene', 60), (1, 'OptionTopScene', 60), (0, 'OptionButtonScene', 2), (1, 'OptionButtonScene', 60), (1, 'OptionTopScene', 60)), [1, 0, 0, 1, 0])

    def test_the_stage_editor_left(self):
        self.assertEqual(self.run_it((0, 'StageMakeTopMenuScene', 60), (0, 'StageMakeEditScene', 1200), (1, 'StageMakeEditScene', 6000), (1, '', 6), (1, 'StageMakeTopMenuScene', 7),
                                     (1, 'MainMenuScene', 900), (0, 'MeleeScene', 1), (1, 'MeleeScene', 900)), [0, 0, 1, 1, 0, 0, 0, 1])

    def test_its_fight_is_there_before_its_name(self):
        self.assertEqual(self.run_it((1, 'StageMakeTopMenuScene', 30), (1, '', 30), (1, 'StageMakeEditScene', 60), (1, 'StageMakeTopMenuScene', 7)), [1, 1, 1, 0])

    def test_other_fights(self):
        self.assertEqual(self.run_it((1, 'MeleeScene', 9000), (1, '', 9000), (1, 'ResultScene', 60)), [1, 1, 1])


if __name__ == '__main__':
    unittest.main()
