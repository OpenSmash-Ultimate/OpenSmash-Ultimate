"""A name's own controls on the character select (runtime/hle_tag_controls.c): the gears beside a panel's names, the window
one opens, what it writes in the game's own record, and whose buttons go where (tools/dev/tagcontrols_host.c)."""
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from test_select_screens import WINDOWS  # noqa: E402  (the few of windows.h's names host.h wants)

ROOT = Path(__file__).resolve().parent.parent
CLANG = shutil.which('clang')
DEFAULT = [3, 3, 4, 10, 11, 12, 0, 1, 5, 2, 2, 1, 1, 1, 1, 4, 4, 3, 3, 10, 11, 12, 0, 1, 5, 2, 2, 1, 1, 1, 1, 13, 13, 4, 3, 2, 0, 2, 1, 1, 1, 1, 1]
UP, DOWN, LEFT, RIGHT, OK, BACK, PREV, NEXT = range(8)
START = 'names 4', 'frames 2'
OPEN = START + ('row 3', 'frames 1', 'pad 0 RIGHT', 'pad 0 -', 'pad 0 A', 'pad 0 -')


@unittest.skipUnless(CLANG and sys.platform.startswith('linux'), 'clang on Linux')
class TagControls(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.dir = tempfile.TemporaryDirectory()
        cls.exe = Path(cls.dir.name) / 'host'
        (Path(cls.dir.name) / 'windows.h').write_text(WINDOWS)
        r = subprocess.run([CLANG, '-O1', '-w', '-D_GNU_SOURCE', '-I', cls.dir.name, '-I', str(ROOT / 'runtime'), str(ROOT / 'tools/dev/tagcontrols_host.c'), '-lm', '-lpthread', '-o', str(cls.exe)],
                           capture_output=True, text=True)
        if r.returncode:
            raise AssertionError('does not build: ' + r.stderr[-900:])

    @classmethod
    def tearDownClass(cls):
        cls.dir.cleanup()

    def run_it(self, *lines):
        r = subprocess.run([str(self.exe)], input='\n'.join(lines) + '\n', capture_output=True, text=True, timeout=30)
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertNotIn('?', re.sub(r'\[.*?\]', '', r.stdout))
        return r.stdout

    def boxes(self, text):
        return [(int(a), int(b), *map(float, (x, y, w, h)), int(on), l, v) for a, b, x, y, w, h, on, l, v in re.findall(
            r'box (\d+) (\d+) (\S+) (\S+) (\S+) (\S+) (\d) \[(.*?)\] \[(.*?)\]', text)]

    def place(self, text, k=None):
        got = [(int(a), list(map(int, b.split()))) for a, b in re.findall(r'place (\d+):([ \d]+)', text)]
        return got if k is None else [b for a, b in got if a == k][-1]

    def test_gears(self):
        """One beside each name, none beside the new one's row and the one without a name; the lit one is the row's, once asked for."""
        out = self.run_it(*START, 'gears', 'row 2', 'frames 1', 'pad 0 RIGHT', 'pad 0 -', 'gears', 'row 1', 'frames 1', 'pad 0 -', 'gears', 'letters 1', 'frames 1', 'gears',
                          'letters 0', 'frames 1', 'gears', 'gone 400', 'gears')
        g = re.findall(r'gears (\d+)(.*)', out)
        self.assertEqual([n for n, _ in g], ['4', '4', '4', '0', '4', '0'])
        self.assertEqual([l.count('*') for _, l in g], [0, 1, 0, 0, 0, 0])
        rows = [tuple(map(float, x.split(','))) for x in g[0][1].split()]
        self.assertEqual([y for _, y, _ in rows], [-300, -360, -420, -480])   # (level with their names)
        self.assertTrue(all(x - s / 2 > -300 + 155 for x, _, s in rows))        # (past the rows' end)

    def test_every_panel_has_a_closed_list_of_its_own(self):
        """(2026-12-25: no gear was seen in the game) the screen's other panels' closed lists, updated at every frame too, took the
        place kept for the one just opened. Up to eight panels, opened again and again, on a screen made again as well."""
        for others in (1, 3, 7, 12):
            out = self.run_it('names 4', f'panels {others}', 'open', 'frames 3', 'gears', 'open', 'frames 3', 'gears', 'gone 5000', 'names 4', f'panels {others}', 'open', 'frames 3', 'gears',
                              'row 3', 'frames 1', 'pad 0 RIGHT', 'pad 0 -', 'pad 0 A', 'pad 0 -', 'view')
            self.assertEqual(re.findall(r'gears (\d+)', out), ['4', '4', '4'], others)
            self.assertIn('view 1 type 0 name [Zig]', out)

    def test_another_menu_in_the_list(self):
        """HewDraw Remix's text menu written over the same rows: no gears, and none of its buttons taken."""
        out = self.run_it(*START, 'row 3', 'frames 1', 'hdrmenu', 'frames 2', 'gears', 'pad 0 RIGHT', 'pad 0 -', 'pad 0 A', 'view')
        self.assertIn('gears 0', out)
        self.assertIn('pad 1\n', out)
        self.assertIn('view 0', out)

    def test_opened_changed_closed(self):
        out = self.run_it(*OPEN, 'view', 'place 2', 'pad 0 A', 'pad 0 -', 'view', 'pad 0 LEFT', 'pad 0 -', 'pad 0 A', 'pad 0 -', 'view', 'place 2', 'place 1', 'place 0',
                          'pad 0 B', 'pad 0 B', 'pad 0 -', 'view', 'pad 0 B', 'place 2')
        views = re.findall(r'view (\d) type (\d) name \[(.*?)\] changed (\d) list (\d+) \[(.*?)\] missing \[(.*?)\] at (\S+) sel \[(.*?)\|(.*?)\]', out)
        self.assertEqual(views[0], ('1', '0', 'Zig', '0', '0', '', '', '-300', 'ZL', 'Shield'))
        self.assertEqual(views[1][4:6] + views[1][8:9], ('5', 'ZL', 'Shield'))
        self.assertEqual(views[2][3], '1')
        self.assertEqual(self.place(out)[0][1][:43], DEFAULT)
        was, now = self.place(out)[0][1], self.place(out)[1][1]
        self.assertEqual([(i, b) for i, (a, b) in enumerate(zip(was, now)) if a != b], [(17, 2)])
        self.assertEqual(views[3][0], '0')
        pads = re.findall(r'pad ([0-9a-f]+)\n', out)
        self.assertEqual(set(pads[2:-1]), {'0'})   # (from the press that opened it to the one that closed it, held on: none is the game's)
        self.assertEqual(pads[-1], '2')            # (the next one is)

    def pick(self, box, action):
        return f'press {box[2] + 5} {box[3] + 5}', 'view', action

    def test_every_button_writes_its_own_byte(self):
        """Each button of each controller, given Special (or Jump): that one byte of that one name changes, nothing else."""
        fields = {0: {'ZL': 17, 'L': 15, 'ZR': 18, 'R': 16, 'X': 25, 'Y': 26, 'A': 22, 'B': 23, 'D-pad up': 19, 'D-pad side': 20, 'D-pad down': 21, 'Right stick': 24},
                  1: {'L': 0, 'R': 1, 'Z': 2, 'D-pad up': 3, 'D-pad side': 4, 'D-pad down': 5, 'A': 6, 'B': 7, 'C-stick': 8, 'Y': 9, 'X': 10},
                  2: {'L / R': 31, 'ZL / ZR': 32, 'SL': 33, 'SR': 34, 'Up': 35, 'Right': 36, 'Left': 37, 'Down': 38}}
        for t, names in fields.items():
            to = [f'key {NEXT}'] * t
            first = self.boxes(self.run_it(*OPEN, *to, 'view'))
            self.assertEqual({b[7] for b in first if b[0] == 1}, set(names))
            for b in first:
                if b[0] != 1:
                    continue
                listed = self.boxes(self.run_it(*OPEN, *to, f'press {b[2] + 5} {b[3] + 5}', 'view'))
                acts = {x[7]: x for x in listed if x[0] == 4}
                want = 'Special' if b[8] != 'Special' else 'Jump'
                a = acts[want]
                self.assertEqual([x[7] for x in acts.values() if x[6]], [b[8]])
                stick, dpad, side = 'stick' in b[7], b[7].startswith('D-pad'), '/' in b[7]
                self.assertEqual(len(acts), 6 if stick or dpad or side else 5, b[7])
                out = self.run_it(*OPEN, *to, f'press {b[2] + 5} {b[3] + 5}', f'press {a[2] + 5} {a[3] + 5}', 'frames 1', 'place 2', 'place 1', 'place 0')
                now = self.place(out, 2)
                self.assertEqual({i: v for i, v in enumerate(now[:43]) if v != DEFAULT[i]}, {names[b[7]]: 1 if want == 'Special' else 2}, b[7])
                self.assertEqual(self.place(out, 1)[:43], DEFAULT)
                self.assertEqual(self.place(out, 0)[:43], DEFAULT)

    def test_switches_default_undo(self):
        for t, at in ((0, 27), (1, 11), (2, 39)):
            to = [f'key {NEXT}'] * t
            b = {x[7]: x for x in self.boxes(self.run_it('hdr 1', *OPEN, *to, 'view'))}
            tap = lambda n: f'press {b[n][2] + 5} {b[n][3] + 5}'
            out = self.run_it('hdr 1', *OPEN, *to, tap('Tap Jump'), tap('Rumble'), tap('A+B Smash'), tap('Stick Sensitivity'), tap('Wall Jump'), 'frames 1', 'place 2', tap('A+B Smash'),
                              tap('Stick Sensitivity'), tap('Parry'), 'frames 1', 'place 2', tap('Default'), 'frames 1', 'place 2', tap('Tap Jump'), tap('Undo'), 'frames 1', 'place 2')
            got = [p[1] for p in self.place(out)]
            self.assertEqual(got[0][at:at + 4], [0, 4, 0, 2])        # (HewDraw Remix's wall jump kept in A + B smash's byte)
            self.assertEqual(got[1][at:at + 4], [0, 1 | 2 | 4, 0, 0])
            self.assertEqual(got[2][:43], DEFAULT)
            self.assertEqual(got[3][:43], DEFAULT)

    def test_hewdraw_remix_actions(self):
        b = [x for x in self.boxes(self.run_it('hdr 1', *OPEN, 'view')) if x[0] == 1]
        for name, n in (('ZR', 10), ('D-pad up', 6), ('Right stick', 6)):
            x = next(y for y in b if y[7] == name)
            acts = [y for y in self.boxes(self.run_it('hdr 1', *OPEN, f'press {x[2] + 5} {x[3] + 5}', 'view')) if y[0] == 4]
            self.assertEqual(len(acts), n)
            self.assertTrue(all(y[3] + y[5] < 330 for y in acts))   # (all on the window)
            if name == 'ZR':
                self.assertEqual({y[7]: y[1] for y in acts if y[1] > 13}, {'Short Hop': 0x12, 'Tilt Attack': 0x13, 'Parry': 0x14})

    def test_missing_said(self):
        b = {x[7]: x for x in self.boxes(self.run_it(*OPEN, 'view'))}
        special = next(x for x in self.boxes(self.run_it(*OPEN, f'press {b["L"][2] + 5} {b["L"][3] + 5}', 'view')) if x[7] == 'Special')
        out = self.run_it(*OPEN, *[f'press {x[2] + 5} {x[3] + 5}' for n in ('L', 'R') for x in (b[n], special)], 'view')
        self.assertIn('missing [Grab]', out)

    def test_whole_window_by_keys(self):
        """Every box can be come to with the d-pad, from any controller's page."""
        for t in range(3):
            out = self.run_it(*OPEN, *[f'key {NEXT}'] * t, 'view')
            boxes = [b for b in self.boxes(out) if b[0] != 4]
            cmds, seen, todo = {}, set(), [()]
            while todo and len(seen) < len(boxes):
                path = todo.pop(0)
                r = self.run_it(*OPEN, *[f'key {NEXT}'] * t, *[f'key {k}' for k in path], 'view')
                m = re.search(r'sel \[(.*?)\|(.*?)\]', r).group(0)
                if m in seen:
                    continue
                seen.add(m)
                todo += [path + (k,) for k in range(4)]
            self.assertEqual(len(seen), len(boxes))

    def test_pointer(self):
        g = re.search(r'gears 4 (\S+) (\S+)', self.run_it(*START, 'gears'))
        x, y, _ = map(float, g.group(2).split(','))
        out = self.run_it(*START, f'mouse {x} {y}', 'gears', f'mouse {x + 200} {y}', 'gears', f'mouse {x} {y} click', 'frames 1', 'view', 'mouse -300 -250', 'mouse 300 300 click',
                          'mouse 300 300 back', 'view')
        self.assertEqual(re.findall(r'mouse (\d)', out), ['2', '0', '2', '1', '1', '1'])
        self.assertEqual([l.count('*') for l in re.findall(r'gears.*', out)], [1, 0])
        self.assertIn('view 1 type 0 name [Zig]', out)
        self.assertIn('view 0', out)
        # (left lying on a box, it does not hold the controller there)
        out = self.run_it(*OPEN, 'mouse -700 -196', 'view', 'pad 0 DOWN', 'pad 0 -', 'mouse -700 -196 still', 'view')
        sel = re.findall(r'sel \[(.*?)\|', out)
        self.assertEqual(sel, ['ZL', 'L'])

    def test_other_players(self):
        """Player 3's list: its own controller opens it; the others' buttons go on to the game, the mouse (player 1's) leaves it alone."""
        out = self.run_it('names 4', 'frames 2', 'player 2', 'frames 1', 'row 3', 'frames 1', 'pad 0 RIGHT', 'pad 0 -', 'pad 0 A', 'pad 2 RIGHT', 'pad 2 -', 'pad 2 A', 'view',
                          'pad 0 A', 'pad 2 DOWN', 'mouse -300 -250 click', 'view')
        self.assertEqual(re.findall(r'pad ([0-9a-f]+)\n', out), ['4000', '0', '1', '4000', '0', '0', '1', '0'])
        self.assertEqual(re.findall(r'view (\d)', out), ['1', '1'])
        self.assertIn('mouse 0', out)

    def test_online_match_locks_it(self):
        out = self.run_it('names 4', 'frames 1', 'online 1', 'noname', 'view', 'online 0', 'noname', 'frames 1', 'view', f'key {OK}', f'key {UP}', f'key {OK}', 'online 1', 'frames 1', 'place 0')
        self.assertEqual(re.findall(r'noname (\d)', out), ['0', '1'])
        self.assertIn('view 2 type 0 name [No Name]', out)
        self.assertEqual(self.place(out, 0)[:43], DEFAULT)

    def test_noname_written(self):
        out = self.run_it('names 4', 'frames 1', 'gc 1', 'noname', 'frames 1', 'view', f'key {OK}', f'key {UP}', f'key {OK}', 'frames 1', 'place 0', 'place 1', f'key {BACK}', 'view')
        now = self.place(out, 0)
        self.assertEqual({i: v for i, v in enumerate(now[:43]) if v != DEFAULT[i]}, {0: 1})   # (GameCube's L: Special)
        self.assertEqual(self.place(out, 1)[:43], DEFAULT)
        self.assertIn('view 0', out)

    def test_screen_left(self):
        """The screen gone with the window open: it closes, and the controller is the game's again."""
        out = self.run_it(*OPEN, 'letters 1', 'frames 1', 'view', 'pad 0 B', 'pad 0 -', 'pad 0 B')   # (its list closed)
        self.assertIn('view 0', out)
        self.assertEqual(re.findall(r'pad ([0-9a-f]+)\n', out)[-1], '2')

    def test_wired(self):
        read = lambda p: (ROOT / p).read_text(encoding='utf-8')
        mouse = read('runtime/hle_cursor_mouse.c')
        self.assertIn('"OptionButtonScene"', mouse)
        self.assertIn('0xd8', mouse)
        self.assertIn('tagc_install();', read('runtime/host.c'))
        self.assertIn('tagc_buttons(id, buttons', read('runtime/hle_hid.c'))


if __name__ == '__main__':
    unittest.main()
