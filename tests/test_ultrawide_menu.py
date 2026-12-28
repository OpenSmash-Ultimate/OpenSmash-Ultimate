"""The main menu made for ultrawide (tools/ultrawide_menu.py): a tile's pixels, and the switches and presets around it, on
made-up files. A whole menu's bytes are the player's game's, so not here."""
from pathlib import Path
import json
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import menu_hand  # noqa: E402
import mods  # noqa: E402
import ultrawide_menu as uw  # noqa: E402

FULL, NONE = b'\xff\xff' + bytes(6), bytes(8)


def quiet(*_):
    pass


class Tile(unittest.TestCase):
    def rows(self, slant=False):
        """200 x 20 blocks: empty edge of 3, a flat top and bottom row, the fill; a slant at the right if asked"""
        out = []
        for y in range(20):
            end = 197 - (y * 2 if slant else 0)
            out.append(b''.join(FULL if 3 <= x < end and 2 <= y < 18 else NONE for x in range(200)))
        return out

    def test_the_flat_part_is_what_repeats(self):
        rows = self.rows()
        self.assertEqual(uw.find_cut(rows, 200, 'L'), 10)
        self.assertEqual(uw.find_cut(rows, 200, 'R'), 189)
        cut = uw.find_cut(self.rows(True), 200, 'R')
        self.assertTrue(20 < cut < 160, cut)   # (inside of the slant)

    def test_a_tile_grows_outward_and_keeps_its_shape(self):
        rows = self.rows()
        left = uw.widened(rows, 8, 10, 'L', 240, NONE)
        right = uw.widened(rows, 8, 189, 'R', 240, NONE)
        for y, r in enumerate(rows):
            self.assertEqual(len(left[y]), (200 + 480) * 8)
            self.assertEqual(left[y][:80] + left[y][(10 + 240) * 8:(200 + 240) * 8], r)   # (cut out what was added: as it was)
            self.assertEqual(left[y][-240 * 8:], NONE * 240)
            self.assertEqual(right[y][:240 * 8], NONE * 240)
            self.assertEqual(right[y][-10 * 8:], r[-10 * 8:])

    def test_swizzle_and_back(self):
        rows = [bytes((x * 7 + y * 13) & 255 for x in range(37 * 16)) for y in range(50)]
        for bhl in (1, 3, 4):
            raw = uw.swizzle(rows, 37, 16, bhl)
            self.assertEqual(menu_hand.deswizzle(raw, 37, 50, 16, bhl), b''.join(rows))

    def test_another_file_is_refused(self):
        with self.assertRaises(uw.Error):
            uw.make(b'SARC' + bytes(400), quiet)


class Switches(unittest.TestCase):
    def setUp(self):
        t = tempfile.TemporaryDirectory()
        self.addCleanup(t.cleanup)
        self.root = Path(t.name)
        self.make, uw.make = uw.make, lambda data, log=None: b'WIDE' + data
        self.addCleanup(lambda: setattr(uw, 'make', self.make))
        (self.root / 'mods' / 'Other').mkdir(parents=True)
        (self.root / 'config').mkdir()
        self.tree = mods.Tree(str(self.root))

    def dark(self):
        f = self.root / 'mods' / 'Blue Wifi Glow'
        (f / uw.LAYOUT).parent.mkdir(parents=True)
        (f / uw.LAYOUT).write_bytes(b'DARK')
        (f / 'ui' / 'message').mkdir()
        (f / 'ui' / 'message' / 'msg_menu.xmsbt').write_bytes(b'text')
        (f / 'info.toml').write_text('display_name = "Dark Transparent Menu (Omega Mode)"')

    def on(self):
        return {n for n, m in self.tree.load()['mods'].items() if m['enabled']}

    def pick(self, which):
        return uw.choose(self.tree, which, quiet, lambda root: b'GAME')

    def test_the_games_own(self):
        self.assertTrue(self.pick('game'))
        self.assertEqual(self.on(), {uw.FOLDERS['game']})
        self.assertEqual((self.root / 'mods' / uw.FOLDERS['game'] / uw.LAYOUT).read_bytes(), b'WIDEGAME')
        self.assertFalse(self.pick('game'))
        self.assertTrue(self.pick('off'))
        self.assertEqual(self.on(), set())

    def test_the_dark_one_needs_its_mod(self):
        with self.assertRaisesRegex(uw.Error, 'NO_DARK_MENU'):
            self.pick('dark')
        self.assertEqual(self.on(), set())

    def test_the_dark_one_takes_its_mods_place_and_gives_it_back(self):
        self.dark()
        state = self.tree.load()
        state['mods']['Blue Wifi Glow']['enabled'] = True
        self.tree.save(state)
        self.pick('dark')
        self.assertEqual(self.on(), {uw.FOLDERS['dark']})
        self.assertEqual((self.root / 'mods' / uw.FOLDERS['dark'] / 'ui' / 'message' / 'msg_menu.xmsbt').read_bytes(), b'text')
        self.pick('game')
        self.assertEqual(self.on(), {uw.FOLDERS['game']})
        self.pick('off')
        self.assertEqual(self.on(), {'Blue Wifi Glow'})

    def test_presets_follow(self):
        self.dark()
        path = self.root / 'config' / 'launch_presets.json'
        path.write_text(json.dumps({'schema': 1, 'last': 'p2', 'presets': [
            {'id': 'p1', 'mods': ['Other']}, {'id': 'p2', 'mods': ['Other']}, {'id': 'p3', 'mods': ['Blue Wifi Glow', 'Other']}]}))

        def sets():
            return {r['id']: set(r['mods']) for r in json.loads(path.read_text())['presets']}
        self.pick('dark')
        self.assertEqual(sets(), {'p1': {'Other'}, 'p2': {'Other', uw.FOLDERS['dark']}, 'p3': {'Other', uw.FOLDERS['dark']}})
        self.pick('game')
        self.assertEqual(sets()['p3'], {'Other', uw.FOLDERS['game']})

    def test_a_folder_of_the_players_own_is_left(self):
        f = self.root / 'mods' / uw.FOLDERS['game']
        f.mkdir()
        (f / 'info.toml').write_text('display_name = "Mine"')
        with self.assertRaises(uw.Error):
            self.pick('game')


if __name__ == '__main__':
    unittest.main()
