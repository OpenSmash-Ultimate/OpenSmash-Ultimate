"""The character select's and the stage select's icons on a wider picture and as the player arranges them
(runtime/select_flow.h, runtime/hle_select_screens.c), on those screens' panes made in memory
(tools/dev/selectscreens_host.c). Linux: the guest's addresses are mapped at their own."""
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CLANG = shutil.which('clang')
N = r'(-?[\d.e+-]+)'

WINDOWS = '''/* (the few names of windows.h the runtime's headers use) */
#pragma once
#include <stdint.h>
#include <unistd.h>
#include <strings.h>
typedef int LONG, BOOL; typedef unsigned DWORD, UINT, ULONG; typedef long long LONGLONG, LONG64; typedef unsigned long long ULONGLONG, ULONG64;
typedef unsigned short WORD, USHORT; typedef unsigned char BYTE; typedef uintptr_t WPARAM; typedef intptr_t LPARAM, LRESULT;
typedef void *HWND, *HANDLE, *HINSTANCE, *LPVOID, *HMODULE, *PVOID; typedef size_t SIZE_T; typedef struct { LONG x, y; } POINT;
typedef union { LONGLONG QuadPart; } LARGE_INTEGER; typedef void *CRITICAL_SECTION, *CONDITION_VARIABLE, *SRWLOCK;
typedef struct CONTEXT CONTEXT;
#define WINAPI
#define CALLBACK
'''


@unittest.skipUnless(CLANG and sys.platform.startswith('linux'), 'clang on Linux')
class SelectScreens(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.dir = tempfile.TemporaryDirectory()
        cls.exe = Path(cls.dir.name) / 'host'
        (Path(cls.dir.name) / 'windows.h').write_text(WINDOWS)
        r = subprocess.run([CLANG, '-O1', '-w', '-D_GNU_SOURCE', '-I', cls.dir.name, '-I', str(ROOT / 'runtime'),
                            str(ROOT / 'tools/dev/selectscreens_host.c'), str(ROOT / 'runtime/hle_select_screens.c'), '-lm', '-o', str(cls.exe)],
                           capture_output=True, text=True)
        if r.returncode:
            raise AssertionError('does not build: ' + r.stderr[-900:])

    @classmethod
    def tearDownClass(cls):
        cls.dir.cleanup()

    def run_it(self, *lines, folder=None):
        with tempfile.TemporaryDirectory() as d:
            d = folder or d
            os.makedirs(Path(d) / 'config', exist_ok=True)
            r = subprocess.run([str(self.exe)], input='\n'.join(lines) + '\n', capture_output=True, text=True, cwd=d, timeout=30)
        self.assertEqual(r.returncode, 0, r.stderr)
        return r.stdout

    def icons(self, text):
        out = []
        for m in re.finditer(rf'icon (\d+) {N} {N} {N} {N} box {N} {N} {N} {N} back {N} {N} {N} {N} pic {N} {N} {N} line {N} {N} name {N}', text):
            v = [float(x) for x in m.groups()[1:]]
            keys = 'x y sx sy x0 x1 y0 y1 bx by bw bh pw ph py lw lh ny'.split()
            out.append(dict(zip(keys, v)))
        return out

    def looks(self, text):
        return [dict(zip(('pic', 'y', 'w', 'h', 'laid', 'outline', 'line', 'ground', 'splashes', 'sparks', 'over', 'shares'), m)) for m in re.findall(
            rf'look (\S+) at \S+ {N} size {N} {N} uv \S+ \S+ \S+ laid {N} loads \d+ lines \S+_outline_0(\d)\S+ \S+_line_0(\d)\S+ \S+_bg_(\d+)\S+ \S+_bg_(\d+)\S+ \S+_bg_(\d+)\S+ drawn over (\d+) shares (-?\d+)', text)]

    def drags(self, *lines):
        out = self.run_it('css 85', 'set 3 0 11 130 74 0 0 -1', 'frames 5 1', *lines)
        return [[float(v) for v in m] for m in re.findall(rf'drag {N} {N} is {N} {N} of {N} {N} off {N} {N} us', out)]

    def test_corner_dragged(self):
        """An icon's corner pulled: it grows by what was pulled at least, the corner under the pointer where the rows allow it, and pulled back it is as it was."""
        for d in self.drags('drag 60 -1 1 -80 60'):   # (inside the grid: the corner stays on the pointer)
            self.assertLess(abs(d[6]) + abs(d[7]), 1)
        out = self.drags('drag 0 1 -1 100 -150', 'drag 0 1 -1 -100 150')   # (the first of the first row, the screen full)
        for d in out:
            self.assertAlmostEqual(d[2], d[4], delta=1.5)
            self.assertAlmostEqual(d[3], d[5], delta=1.5)
        self.assertAlmostEqual(out[-1][0], 130, delta=2)
        self.assertAlmostEqual(out[-1][1], 74, delta=2)

    def test_corner_stops_at_the_others_sizes(self):
        """Pulled near another icon's width or height it is that one's exactly, for a bit, then goes on; without (Ctrl held) it never stops."""
        pull = 'one 40 200 150', 'frames 4 1', 'one 50 130 110', 'frames 4 1'
        free, snap = self.drags(*pull, 'drag 50 1 1 20 40'), self.drags(*pull, 'snap 50 1 1 20 40')
        self.assertEqual(len(snap), 10)
        self.assertGreaterEqual(len({d[1] for d in free}), 8)
        self.assertIn(150, [d[1] for d in snap])
        self.assertGreaterEqual([d[1] for d in snap].count(150), 2)
        for f, s in zip(free, snap):   # (only where it is near one of them, and no further than that)
            self.assertLess(abs(f[1] - s[1]), 25)
        out = self.drags('one 50 130 90', 'frames 4 1', 'snap 50 1 1 0 -20')   # (back to everyone's: 74, as tall as its row)
        self.assertIn(74, [d[1] for d in out])
        self.assertEqual({d[0] for d in out}, {130})   # (the side not pulled is left)

    def test_carried_along(self):
        """An icon held over another is in its place at once, and stays there under a still pointer, whatever their sizes."""
        out = self.run_it('css 85', 'set 3 0 11 130 74 0 0 -1', 'frames 5 1', 'carry 60 0 140', 'one 5 300 200', 'frames 4 1', 'carry 5 0 0', 'carry 5 400 160', 'carry 5 -400 300', 'carry 20 0 140')
        got = re.findall(r'carry place (\d+) moves (\d+) under (-?\d+)', out)
        self.assertEqual([m for _, m, _ in got], ['1'] * 5)
        self.assertEqual([u for _, _, u in got], ['60', '5', '5', '5', '20'])

    def test_big_icon_full_render_and_its_lines(self):
        """An icon with the room for it has the fighter's whole picture, standing in it, and lines of its own; smaller again all is as it was."""
        big, wide, none = self.looks(self.run_it('css 85', 'set 3 0 11 138 82 0 1 -1', 'frames 4 1', 'one 0 138 560', 'frames 8 1', 'look 0',
                                                 'one 0 528 74', 'frames 6 1', 'look 0', 'one 0 0 0', 'frames 6 1', 'look 0'))
        self.assertEqual((big['pic'], big['outline'], big['line'], big['shares']), ('full', '0', '0', '0'))
        w, h, y = float(big['w']), float(big['h']), float(big['y'])
        self.assertAlmostEqual(w / h, 256 / 896, delta=0.002)   # (its shape kept, only the part the fighter is in)
        self.assertLessEqual(w, 138)
        self.assertAlmostEqual(y - h / 2, -560 / 2 + 3, delta=0.1)   # (on the icon's ground)
        self.assertEqual((wide['pic'], wide['outline']), ('full', '0'))   # (drawn out wide: whole there too, not the small one cut off at its sides)
        w, h = float(wide['w']), float(wide['h'])
        self.assertAlmostEqual(w / h, 256 / 896, delta=0.002)
        self.assertAlmostEqual(h, 82 - 9, delta=0.6)
        self.assertEqual((none['pic'], none['outline'], none['line'], none['y'], none['w'], none['laid']), ('small', '8', '8', '0', '138', '1'))

    def test_every_icon_has_its_render(self):
        """All of a roster drawn out wide: not only some of them. The settings: every fighter at any size, the game's own arrangement too; off; closer."""
        every = [f'look {i}' for i in range(0, 90, 7)] + ['look 89']
        out = self.looks(self.run_it('css 90', 'set 3 0 15 226 72 0 1 -1', 'frames 90 2', *every))
        self.assertEqual({g['pic'] for g in out}, {'full'})
        self.assertEqual({g['shares'] for g in out}, {'0'})
        plain, all_, game, off = self.looks(self.run_it('css 90', 'set 3 0 0 138 82 0 1 -1', 'frames 90 2', 'look 60', 'render 1 0', 'frames 90 2', 'look 60',
                                                       'set 1 0 0 138 82 0 1 -1', 'render 1 0', 'frames 90 2', 'look 60', 'render 2 0', 'frames 60 2', 'look 60'))
        self.assertEqual([plain['pic'], all_['pic'], game['pic'], off['pic']], ['small', 'full', 'full', 'small'])
        self.assertEqual((off['w'], off['h'], off['y'], off['laid']), (plain['w'], plain['h'], plain['y'], plain['laid']))   # (all as the game had it)
        far, near = self.looks(self.run_it('css 90', 'set 3 0 15 226 72 0 1 -1', 'frames 90 2', 'look 3', 'render 0 100', 'frames 9 2', 'look 3'))
        self.assertAlmostEqual(float(near['laid']), 2 * float(far['laid']), delta=0.001)
        self.assertAlmostEqual(float(near['h']), float(far['h']), delta=0.1)   # (as high as the icon, twice as wide)
        self.assertAlmostEqual(float(near['w']), 2 * float(far['w']), delta=0.1)

    def test_profiles(self):
        with tempfile.TemporaryDirectory() as d:
            out = self.run_it('css 85', 'set 3 0 11 130 74 0 0 -1', 'frames 4 1', 'begin', 'prof', 'prof new', 'prof name Wide one', 'prof',
                              'set 3 0 11 150 60 0 0 -1', 'move 0 5', 'one 3 200 90', 'prof', 'prof new', 'prof', 'prof load 0', 'prof', 'prof load 1', 'prof', folder=d)
            got = re.findall(r'profiles (\d+) in use (-?\d+) kept (\d) changed (\d) width (\d+) icon0 (\d+):(.*)', out)
            self.assertEqual([g[:6] for g in got], [('0', '-1', '0', '0', '130', '0'), ('1', '0', '1', '0', '130', '0'), ('1', '0', '0', '1', '150', '5'),
                                                    ('2', '1', '1', '0', '150', '5'), ('2', '0', '1', '0', '130', '0'), ('2', '1', '1', '0', '150', '5')])
            self.assertEqual(got[-1][6], ' [Wide one] [Profile 2]')
            # (the next start: as it was left; Save keeps a change in the one in use, not in the other; deleted, the icons stay)
            out = self.run_it('css 85', 'frames 4 1', 'begin', 'prof', 'set 3 0 11 170 60 0 0 -1', 'prof name Other, 50% = x', 'prof', 'save', 'prof', 'prof load 0', 'prof load 1', 'prof',
                              'prof delete', 'prof', folder=d)
            got = re.findall(r'profiles (\d+) in use (-?\d+) kept (\d) changed (\d) width (\d+) icon0 (\d+):(.*)', out)
            self.assertEqual([g[:6] for g in got], [('2', '1', '1', '0', '150', '5'), ('2', '1', '0', '1', '170', '5'), ('2', '1', '1', '0', '170', '5'), ('2', '1', '1', '0', '170', '5'),
                                                    ('1', '-1', '0', '0', '170', '5')])
            self.assertEqual(got[3][6], ' [Wide one] [Other, 50% = x]')
            out = self.run_it('css 85', 'frames 4 1', 'begin', 'prof', *['prof new'] * 25, 'prof', folder=d)
            got = re.findall(r'profiles (\d+) in use (-?\d+) kept (\d) changed (\d) width (\d+)', out)
            self.assertEqual([g for g in got], [('1', '-1', '0', '0', '170'), ('24', '23', '1', '0', '170')])
            self.assertIn('new 0', out)
            self.assertFalse(list(Path(d).rglob('*.new')))

    def test_the_stages_of_quickplay(self):
        """Arrange stages > Online stages: the tournaments' ones as it starts; one taken out or put back makes the player's own list, kept
        with Save and in the profiles, undone by Cancel; a Random square is no stage."""
        with tempfile.TemporaryDirectory() as d:
            start = ('sss 20', 'scr 1', 'frames 4 1', 'begin')
            out = self.run_it(*start, 'online', 'online flip 2', 'online flip 0', 'online flip 4', 'online', 'cancel', 'online', 'online flip 0', 'prof new', 'online next', 'online',
                              'online next', 'online next', 'online', 'save', folder=d)
            got = re.findall(r'online (\d+) of 20, list (\d) changed (\d):(.*?) legal end (\d), 3dland (\d)', out)
            legal = ' Battlefield; Final Destination; Pokemon Stadium 2;'
            self.assertEqual(got, [('3', '0', '0', legal, '1', '0'), ('3', '2', '1', ' 3D Land; Battlefield; Pokemon Stadium 2;', '0', '1'), ('3', '0', '0', legal, '1', '0'),
                                   ('3', '0', '1', legal, '1', '0'), ('4', '2', '0', ' 3D Land;' + legal, '1', '1')])
            self.assertIn('online_stages = own', (Path(d) / 'config/stage_select.ini').read_text())
            # (the next start, before the stage select was ever up; the settings menu's row, kept at once, the own list still there after)
            out = self.run_it('online', 'online keep 0', 'online', folder=d) + self.run_it('online', 'online keep 2', 'online', folder=d)
            self.assertEqual(re.findall(r'list (\d) changed \d: legal end (\d), 3dland (\d)', out), [('2', '1', '1'), ('0', '1', '0'), ('0', '1', '0'), ('2', '1', '1')])

    def test_left_and_come_back(self):
        """The screen left, the game gives its memory back: not a byte of it is looked at again (the crash of 2026-12-23), whatever was
        on it, and on coming back all of it is there anew. A slow frame in between is no new visit."""
        shown = ('frames 4 1', 'one 0 138 560', 'fx 0 200', 'fx 2 300', 'fx 4 100', 'frames 8 1')
        out = self.run_it('css 85', 'set 3 0 11 138 82 0 1 -1', *shown, 'look 0', 'hitch', 'frames 5 1', 'look 0', 'leave',
                          'css 85', 'frames 9 1', 'look 0', 'leave', 'css 85', 'one 0 138 400', 'frames 1 1', 'leave', 'css 85', 'frames 9 1', 'look 0')
        got = self.looks(out)
        self.assertEqual((out.count('left'), len(got)), (3, 4))
        for g in got:
            self.assertEqual((g['pic'], g['outline'], len({g['ground'], g['splashes'], g['sparks']})), ('full', '0', 3), g)

    def test_no_full_render_there(self):
        mario = int(re.search(r'size = c1[0-9a-f]+?([0-9a-f]{4}):', self.saved_size()).group(1), 16)
        look, = self.looks(self.run_it('css 85', f'absent {mario}', 'set 3 0 11 138 82 0 1 -1', 'frames 4 1', 'one 0 138 560', 'frames 8 1', 'look 0'))
        self.assertEqual((look['pic'], look['outline']), ('small', '0'))

    def saved_size(self):
        with tempfile.TemporaryDirectory() as d:
            self.run_it('css 85', 'frames 3 1', 'begin', 'one 0 200 90', 'save', folder=d)
            return (Path(d) / 'config/character_select.ini').read_text()

    def test_effect_colors(self):
        """Each layer's colours on a strip of its own, the layers left alone as the game has them, and all of it kept in the file."""
        a, b, c = self.looks(self.run_it('css 85', 'frames 4 1', 'fx 4 100', 'frames 3 1', 'look 0', 'fx 0 200', 'fx 2 1080', 'frames 3 1', 'look 0',
                                         'fx 0 -1', 'fx 2 -1', 'fx 4 -1', 'frames 3 1', 'look 0'))
        self.assertEqual((a['ground'], a['splashes'], a['over']), ('13', '14', '1'))
        self.assertNotIn(a['sparks'], ('13', '14'))
        self.assertEqual((len({b['ground'], b['splashes'], b['sparks']}), b['over']), (3, '3'))
        self.assertEqual((c['ground'], c['splashes'], c['sparks']), ('13', '14', '13'))
        with tempfile.TemporaryDirectory() as d:
            self.run_it('css 85', 'frames 3 1', 'begin', 'fx 5 1081', 'save', folder=d)
            self.assertIn('effect_6 = 1081', (Path(d) / 'config/character_select.ini').read_text())
            look, = self.looks(self.run_it('css 85', 'frames 4 1', 'look 0', folder=d))
            self.assertNotIn(look['sparks'], ('13', '14'))

    def fits(self, icons, half, gap=0.0):
        """each icon, its box to be picked in and its window onto the backdrop at one place; none over another; all in the room"""
        for i in icons:
            w, h = i['x1'] - i['x0'], i['y1'] - i['y0']
            for a, b in ((i['x'], (i['x0'] + i['x1']) / 2), (i['y'], (i['y0'] + i['y1']) / 2), (i['x'], i['bx']), (i['y'], i['by']), (w, i['bw']), (h, i['bh']),
                         (i['lw'] * i['sx'], w), (i['lh'] * i['sy'], h)):
                self.assertAlmostEqual(a, b, delta=0.02)
            self.assertAlmostEqual(i['sx'], i['sy'], delta=1e-5)   # (never pulled out of shape)
            if (i['pw'], i['ph']) != (138, 82):   # (a taller icon's full render: its shape kept, inside the icon)
                self.assertTrue(h / i['sy'] > 98 or h > 230 or w / h > 1.19 * 138 / 82, (w, h))
                self.assertAlmostEqual(i['pw'] / i['ph'], 256 / 896, delta=0.002)
                self.assertLessEqual(i['ph'], h / i['sy'])
            self.assertLessEqual(max(abs(i['x0']), abs(i['x1'])), half + 0.1)
            self.assertGreaterEqual(i['y0'], -118.1)
            self.assertLessEqual(i['y1'], 456.1)
        for k, a in enumerate(icons):
            for b in icons[k + 1:]:
                self.assertFalse(a['x0'] < b['x1'] - 0.05 and b['x0'] < a['x1'] - 0.05 and a['y0'] < b['y1'] - 0.05 and b['y0'] < a['y1'] - 0.05)

    def test_16_9_is_the_games_own(self):
        for n in (8, 76, 90):
            out = self.run_it(f'css {n}', 'show', 'frames 5 1', 'show')
            a, b = out[:len(out) // 2], out[len(out) // 2:]
            self.assertEqual(a, b)

    def test_wide_fills(self):
        for n in (1, 8, 40, 76, 90):
            for wide in (1.33, 1.5, 2):
                out = self.run_it(f'css {n}', f'frames 4 {wide}', 'show')
                icons = self.icons(out)
                self.assertEqual(len(icons), n)
                self.fits(icons, 960 * wide - 26)
                self.assertGreaterEqual(icons[0]['sx'], 1.0)
        # (the black, the streaks' clip and the backdrop as wide; the icons' windows in it kept: the two scales undo each other)
        self.assertIn('black_base_def=0,3840,1,1', out)
        self.assertIn('mask_root=0,1920,2,1 masking=0,30,0.5,1', out)
        self.assertIn('may -1892 1892', out)

    def test_back_to_16_9(self):
        out = self.run_it('css 90', 'show', 'frames 4 2', 'frames 4 1', 'show')
        self.assertEqual(out[:len(out) // 2], out[len(out) // 2:])

    def test_custom_size(self):
        """longer, as tall as at 16:9: the picture and its name as they were, the colour beside them"""
        icons = self.icons(self.run_it('css 90', 'set 3 0 0 200 82 5 1 -1', 'render 2 0', 'frames 4 2', 'show'))
        self.fits(icons, 1894)
        s = icons[0]['sx']
        self.assertAlmostEqual((icons[0]['x1'] - icons[0]['x0']) / (icons[0]['y1'] - icons[0]['y0']), 200 / 82, delta=0.01)
        self.assertAlmostEqual(icons[0]['py'], 0, delta=0.01)
        self.assertGreater(s, 0.9)
        tall = self.icons(self.run_it('css 40', 'set 3 0 0 138 140 5 1 -1', 'frames 4 2', 'show'))
        self.fits(tall, 1894)
        self.assertAlmostEqual(tall[0]['ny'], -(140 - 82) / 2, delta=0.1)   # (the name at the bottom still)
        self.assertAlmostEqual(tall[0]['py'] - tall[0]['ph'] / 2, -140 / 2 + 3, delta=0.1)
        huge = self.icons(self.run_it('css 90', 'set 3 0 0 600 400 5 1 -1', 'frames 4 2', 'show'))
        self.fits(huge, 1894)   # (made smaller until they fit)

    def test_one_of_its_own_and_moved(self):
        out = self.run_it('css 90', 'set 2 0 0 138 82 5 1 -1', 'frames 3 2', 'one 4 300 160', 'move 4 0', 'frames 3 2', 'show')
        icons = self.icons(out)
        self.fits(icons, 1894)
        w = [i['x1'] - i['x0'] for i in icons]
        self.assertAlmostEqual(w[4] / w[5], 300 / 186.47, delta=0.05)
        self.assertEqual(min((i['x0'] for i in icons if i['y'] == icons[4]['y'])), icons[4]['x0'])
        self.assertGreater(icons[4]['y'], icons[-1]['y'])

    def test_the_animation_writes_again(self):
        """the game's size animation run again: still ours, and never added up"""
        out = self.run_it('css 90', 'set 3 0 0 200 82 5 1 -1', 'frames 120 2', 'show', *['anim', 'frames 1 2'] * 20, 'show', 'set 1 0 0 138 82 5 1 -1', 'frames 3 1', 'show')
        k = len(re.findall('icon', out)) // 3
        icons = self.icons(out)
        self.assertEqual(icons[:k], icons[k:2 * k])
        self.assertEqual(icons[2 * k]['lw'], 138)

    def test_cancel_and_save(self):
        with tempfile.TemporaryDirectory() as d:
            out = self.run_it('css 90', 'frames 3 2', 'show', 'begin', 'set 3 1 12 200 90 9 0 200', 'one 3 300 200', 'move 7 0', 'frames 3 2', 'cancel', 'frames 3 2', 'show', folder=d)
            self.assertEqual(out[:len(out) // 2], out[len(out) // 2:])
            self.assertFalse((Path(d) / 'config/character_select.ini').exists())
            saved = self.run_it('css 90', 'frames 1 2', 'begin', 'set 3 1 12 200 90 9 0 200', 'one 3 300 200', 'move 7 0', 'frames 3 2', 'save', 'show', folder=d)
            again = self.run_it('css 90', 'frames 4 2', 'show', folder=d)
            self.assertEqual(self.icons(saved), self.icons(again))
            self.assertIn('black_base_def=0,3840,1,0', again)

    def test_black_and_streaks(self):
        out = self.run_it('css 76', 'set 0 0 0 138 82 5 0 0', 'frames 3 1', 'show', 'set 0 0 0 138 82 5 1 -1', 'frames 3 1', 'show')
        a, b = out[:len(out) // 2 + 5], out
        self.assertIn('black_base_def=0,1920,1,0', a)
        self.assertRegex(a, r'streak ff1717df')   # (red, lowest byte first)
        self.assertRegex(b, r'(?s)streak ffcfa277\n.*black_base_def=0,1920,1,1.*$')

    def test_tokens_picked_up_wherever_an_icon_is(self):
        """the hand's box for picking up a token: as wide as the picture, and as high as the player's icons; back with a 16:9 one"""
        picks = lambda t: [tuple(float(v) for v in m) for m in re.findall(rf'picks {N} {N} {N} {N}', t)]
        self.assertEqual(picks(self.run_it('css 90', 'frames 4 1', 'show')), [(-960, 960, -125, 485)])
        out = self.run_it('css 90', 'frames 4 2', 'show', 'frames 4 2', 'show', 'frames 4 1', 'show')
        got = picks(out)
        self.assertEqual([g[:2] for g in got], [(-1920, 1920)] * 2 + [(-960, 960)])
        low = min(i['y0'] for i in self.icons(out)[:90]); high = max(i['y1'] for i in self.icons(out)[:90])
        self.assertEqual(got[0], got[1])
        self.assertLessEqual(got[0][2], low + 0.01); self.assertGreaterEqual(got[0][3], high - 0.01)
        self.assertEqual(got[2][2:], (-125, 485))

    def test_button(self):
        out = self.run_it('css 90', 'frames 3 2', 'press 0 0 1', 'press 0 0 0', 'press 1800 -500 0', 'press 1800 -500 1', 'press 1800 -500 1', 'press 1800 -500 0', 'press 1800 -500 2')
        self.assertEqual(re.findall(r'press (\d+) open (\d)', out),
                         [('1', '0'), ('0', '0'), ('0', '0'), ('0', '1'), ('0', '0'), ('0', '0'), ('2', '0')])

    def test_stage_select(self):
        for n in (30, 116):
            same = self.run_it(f'sss {n}', 'stages', 'frames 4 1', 'stages')
            self.assertEqual(same[:len(same) // 2], same[len(same) // 2:])
            out = self.run_it(f'css 8', f'sss {n}', 'frames 4 2', 'stages')
            at = [[float(x) for x in m] for m in re.findall(rf'stage \d+ {N} {N} {N} box {N} {N} {N} {N} pic', out)]
            self.assertEqual(len(at), n)
            for x, y, s, x0, x1, y0, y1 in at:
                self.assertAlmostEqual(x, (x0 + x1) / 2, delta=0.02)
                self.assertAlmostEqual(y, (y0 + y1) / 2, delta=0.02)
                self.assertGreater(s, 1.05)
                self.assertGreaterEqual(x0, -294.1)
                self.assertLessEqual(x1, 1920)
                self.assertGreaterEqual(y0, -516.1)
            token = [float(x) for x in re.search(rf'token {N} {N}', out).groups()]
            self.assertAlmostEqual(token[0], at[5][0], delta=0.1)   # (still on its stage)
            self.assertAlmostEqual(token[1], at[5][1], delta=1.0)
            self.assertIn('black_base_com=802,2218,1,1', out)
            self.assertIn('preview_stage=-480', out)

    def stages(self, text):
        keys = 'x y s x0 x1 y0 y1 pw ph tex tx ty bw bh'.split()
        return [dict(zip(keys, (float(v) for v in m))) for m in re.findall(
            rf'stage \d+ {N} {N} {N} box {N} {N} {N} {N} pic {N} {N} of {N} x {N} {N} base {N} {N}', text)]

    def covers(self, i):
        """the big picture over the whole icon and no more on one side than it must, its shape kept"""
        self.assertEqual(i['tex'], 512)
        self.assertAlmostEqual(i['tx'], i['ty'], delta=1e-4)
        w, h = 512 * i['tx'], 288 * i['ty']
        self.assertGreaterEqual(w, i['pw'] - 0.01)
        self.assertGreaterEqual(h, i['ph'] - 0.01)
        self.assertTrue(abs(w - i['pw']) < 0.05 or abs(h - i['ph']) < 0.05)

    def test_stages_fill_and_their_pictures(self):
        out = self.stages(self.run_it('css 8', 'sss 119', 'absent 7', 'frames 40 2', 'stages'))
        self.assertEqual(len(out), 119)
        self.assertGreater(len({round(i['x']) for i in out}), 15)   # (more to a row than the game's 11)
        for k, i in enumerate(out):
            if k == 7: self.assertEqual(i['tex'], 108)   # (no big one: the small one, as it was)
            else: self.covers(i)

    def test_stages_16_9_keep_the_small_picture(self):
        out = self.stages(self.run_it('sss 119', 'frames 10 1', 'stages'))
        for i in out:
            self.assertEqual((i['tex'], i['tx'], i['ty'], i['pw'], i['s']), (108, 1, 1, 108, 1))

    def test_sharp_pictures_always(self):
        """Every stage its big picture at the game's own size too, and no icon left shrunk by its button's animation; off again, all is the game's."""
        with tempfile.TemporaryDirectory() as d:
            text = self.run_it('sss 119', 'scr 1', 'begin', 'absent 7', 'frames 10 1', 'shrink 9 0.85', 'frames 2 1', 'scale 9', 'sharp 1', 'frames 60 1', 'scale 9', 'stages',
                               'shrink 12 0.93', 'frames 1 1', 'scale 12', 'save', 'sharp 0', 'frames 60 1', 'stages', folder=d)
            self.assertIn('sharp_pictures = 1', (Path(d) / 'config/stage_select.ini').read_text())
        self.assertEqual(re.findall(r'^scale (\S+) (\S+)$', text, re.M), [('0.85', '0.85'), ('1', '1'), ('1', '1')])
        at = self.stages(text)
        for k, i in enumerate(at[:119]):
            self.assertEqual((i['s'], i['pw']), (1, 108))
            if k == 7: self.assertEqual(i['tex'], 108)
            else: self.covers(i)
        for i in at[119:]:
            self.assertEqual((i['tex'], i['tx'], i['ty'], i['pw'], i['s']), (108, 1, 1, 108, 1))

    def test_big_pictures_only_read(self):
        """The game reads them all but makes each a texture only when something asks after it: the icons do, a few at a time, all within a second."""
        out = self.run_it('css 8', 'sss 119', 'absent 7', 'slow 1', 'frames 40 2', 'stages', 'making')
        for k, i in enumerate(self.stages(out)):
            if k == 7: self.assertEqual(i['tex'], 108)
            else: self.covers(i)
        self.assertLessEqual(int(re.search(r'making at most (\d+)', out)[1]), 20)

    def test_stage_sizes_order_and_back(self):
        lines = ['sss 119', 'frames 3 1', 'scr 1', 'begin', 'set 3 0 0 150 86 4 0 200', 'one 10 260 120', 'move 10 0', 'frames 60 2', 'stages']
        out = self.run_it(*lines, 'cancel', 'frames 60 1', 'stages')
        at = self.stages(out)
        first, back = at[:119], at[119:]
        self.assertAlmostEqual(first[10]['x0'], min(i['x0'] for i in first if abs(i['y'] - first[10]['y']) < 40), delta=0.1)
        self.assertAlmostEqual((first[10]['x1'] - first[10]['x0']) / (first[0]['x1'] - first[0]['x0']), 260 / 150, delta=0.02)
        for i in first:
            self.assertAlmostEqual(i['bw'] / i['bh'], (i['x1'] - i['x0']) / (i['y1'] - i['y0']), delta=0.01)   # (what is behind it as big as it)
            self.assertAlmostEqual(i['bw'] * i['s'], i['x1'] - i['x0'], delta=0.05)
        self.covers(first[10])
        self.assertIn('black_base_com=802,2218,1,0', out)
        self.assertRegex(out, r'(?s)black_base_com=322,1258,1,1.*$')
        for i in back:
            self.assertEqual((i['tex'], i['tx'], i['ty'], i['pw'], i['s']), (108, 1, 1, 108, 1))

    def test_stage_arrangement_saved_by_itself(self):
        with tempfile.TemporaryDirectory() as d:
            saved = self.run_it('sss 119', 'frames 1 1', 'scr 1', 'begin', 'set 3 0 9 130 80 4 1 -1', 'move 5 2', 'frames 40 1', 'save', 'stages', folder=d)
            self.assertFalse((Path(d) / 'config/character_select.ini').exists())
            again = self.run_it('sss 119', 'frames 41 1', 'stages', folder=d)
            self.assertEqual(self.stages(saved), self.stages(again))

    def test_stage_button(self):
        out = self.run_it('sss 119', 'frames 3 2', 'press -1123 -440 0', 'press -1123 -440 1', 'press -1123 -440 0', 'press 0 0 1')
        self.assertEqual(re.findall(r'press (\d+) open (\d)( stage)?', out), [('0', '0', ''), ('0', '1', ' stage'), ('0', '0', ''), ('1', '0', '')])


if __name__ == '__main__':
    unittest.main()
