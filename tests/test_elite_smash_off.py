"""Elite Smash is off (runtime/hle_online_elite.c): the game's three "may this player / fighter play Elite Smash" checks
answer no whatever the game server sends; SSBU_ELITE_SMASH=game gives the game's own checks back. Read from the sources,
as tests/test_online_ban_off.py does: the checks are wraps of the game's functions, which only a build with the game
runs."""
from pathlib import Path
import sys
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))

WRAPS = {0x71017049d0: (16, '23e8084eaf8798c0'), 0x71017048f0: (16, '63ecd0e87ed5440c'), 0x7101704ab0: (16, '1d31fe702097d82c')}


def src(name):
    return (ROOT / 'runtime' / name).read_text(encoding='utf-8')


def body(text, head):
    start = text.index(head)
    return text[start:text.index('\n}\n', start) + 3]


class EliteSmashOff(unittest.TestCase):
    def test_wraps(self):
        # (each with the signature of 13.0.5's function: recomp.py checks it at the build)
        import recomp
        wraps = recomp.hle_wraps()
        for address, signature in WRAPS.items():
            self.assertEqual(wraps.get(address), signature, hex(address))

    def test_each_says_no_unless_game(self):
        text = src('hle_online_elite.c')
        for address in WRAPS:
            w = body(text, 'HLE_WRAP(%x) {' % address)
            self.assertIn('if (elite_game()) { f_%x_orig(c); return; }' % address, w)
            self.assertIn('c->x[0] = 0;', w)

    def test_what_names_it(self):
        # the Records' two rows, the milestone of a console's save and a replay's label: off too, "game" gives them back
        import recomp
        wraps, text = recomp.hle_wraps(), src('hle_online_elite.c')
        self.assertEqual(wraps.get(0x7102309fc0), (16, 'f5346fbd00dc9edf'))
        self.assertEqual(wraps.get(0x71032793f0), (16, 'f94ade3d00249a65'))
        rows = body(text, 'HLE_WRAP(7102309fc0) {')
        self.assertIn('row[0] == 5 && (row[1] == 9 || row[1] == 10)', rows)
        self.assertIn('if (elite && !elite_game()) c->x[0] = 0;', rows)
        self.assertIn('f_7102309fc0_orig(c);', rows)
        self.assertIn('if (elite_game()) return;', body(text, 'HLE_WRAP(71032793f0) {'))
        self.assertIn('if (elite_game() ||', body(text, 'void elite_names_off(void) {'))
        host = src('host.c')
        self.assertLess(host.index('    load(dir);'), host.index('    elite_names_off();'))

    def test_off_unless_game(self):
        game = body(src('hle_online_elite.c'), 'static int elite_game(void) {')
        self.assertIn('getenv("SSBU_ELITE_SMASH")', game)
        self.assertIn('game = e && !strcmp(e, "game");', game, 'off by default: only "game" gives the game\'s own checks')


if __name__ == '__main__':
    unittest.main()
