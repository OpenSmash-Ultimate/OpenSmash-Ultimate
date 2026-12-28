"""The frame rate display's page in the settings menu (runtime/gpu_menu_hud.h, gpu_overlay_hud.h): the mouse moves it, sizes
it and sizes its graph alone; its parts; what is saved. And the main menu's NEWS tab: always, once for each news, off."""
import sys
import tempfile
import time
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from test_lobby_menu import HAVE_CLANG, Menu, build  # noqa: E402


@unittest.skipUnless(HAVE_CLANG and sys.platform != 'darwin', 'needs clang; not on a Mac (its own overlay)')
class Hud(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        cls.exe = build(cls.tmp.name)

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()

    def menu(self, ini=''):
        m = Menu(self.exe, self.tmp.name, files={'display.ini': ini})
        self.addCleanup(m.p.kill)
        return m

    def editor(self, ini=''):
        m = self.menu(ini)
        m.key('ESC')
        for _ in range(30):
            if m.at()['label'] == 'Looks, place and size':
                break
            m.key('DOWN')
        m.key('ENTER')
        self.assertEqual(m.labels()[0], 'Show it while playing')
        return m

    def box(self, m):
        n = [int(v) for v in m.ask('hud').split()[1:]]
        return n[:4], n[4:]

    def drag(self, m, a, b):
        m.ok('mouse %d %d' % a)
        m.ok('click L')
        m.ok('mouse %d %d' % b)
        m.ok('click U')

    def ini(self, m):
        return (m.dir / 'display.ini').read_text()

    def to(self, m, label):
        for _ in range(20):
            if m.at()['label'] == label:
                return
            m.key('DOWN')
        self.fail(label)

    def test_as_before_untouched(self):
        m = self.editor()
        self.assertEqual(self.box(m)[0][:3], [8, 8, 496])
        self.assertEqual(self.box(m)[1], [16, 68, 480, 100])
        self.assertNotIn('overlay_', self.ini(m))

    def test_mouse(self):
        m = self.editor()
        (x, y, w, h), g = self.box(m)
        self.drag(m, (200, 30), (900, 530))   # moved: as far as the mouse
        (x1, y1, w1, h1), _ = self.box(m)
        self.assertEqual((w1, h1), (w, h))
        self.assertLessEqual(max(abs(x1 - x - 700), abs(y1 - y - 500)), 15)   # (held at the middle within 14)
        self.drag(m, (x1, y1), (x1 - 248, y1 - h // 2))   # its top left corner: half as big again, the other corner stays
        (x2, y2, w2, h2), g2 = self.box(m)
        self.assertLessEqual(max(abs(w2 - w * 1.5), abs(h2 - h * 1.5), abs(x2 + w2 - x1 - w), abs(y2 + h2 - y1 - h)), 3)
        self.drag(m, (g2[0] + g2[2], g2[1] + g2[3]), (g2[0] + g2[2] + 150, g2[1] + g2[3] + 60))   # the graph's: it alone
        (x3, y3, w3, h3), g3 = self.box(m)
        self.assertLessEqual(max(abs(g3[2] - g2[2] - 150), abs(g3[3] - g2[3] - 60), abs(w3 - w2 - 150), abs(h3 - h2 - 60), abs(x3 - x2), abs(y3 - y2)), 3)
        self.drag(m, (x3 + 200, y3 + 20), (1919, 1079))   # held in the picture
        (x4, y4, w4, h4), _ = self.box(m)
        self.assertEqual((x4 + w4, y4 + h4), (1912, 1072))
        again = self.editor(self.ini(m))   # and saved
        self.assertLessEqual(max(abs(a - b) for a, b in zip(self.box(again)[0], self.box(m)[0])), 1)

    def test_minimal_and_parts(self):
        m = self.editor()
        full = self.box(m)[0]
        self.to(m, 'Graph')
        m.key('RIGHT')
        (_, _, _, h), g = self.box(m)
        self.assertEqual((h, g[2]), (full[3] - 112, 0))
        self.assertNotIn('Graph width', m.labels())
        m.key('UP', 4)
        self.assertEqual(m.at()['label'], 'Style')
        m.key('RIGHT')
        self.assertEqual(self.box(m)[0], [8, 8, 100, 34])
        self.to(m, 'Place')
        m.key('LEFT')   # bottom right, and there it stays as it grows
        self.to(m, 'Size')
        m.key('RIGHT', 20)
        self.assertEqual(self.box(m)[0], [1912 - 200, 1072 - 68, 200, 68])
        for line in ('overlay_minimal = 1', 'overlay_graph = 0', 'overlay_scale = 2', 'overlay_x = 1', 'overlay_y = 1'):
            self.assertIn(line, self.ini(m))
        self.to(m, 'Back to the start')
        m.key('ENTER')
        self.assertEqual(self.box(m)[0], full)
        m.key('BKSP')
        self.assertIn('Looks, place and size', m.labels())

    def test_name_and_connection(self):
        m = self.editor()
        self.assertIn('you are A, ping B, ping 40 ms', m.ask('under'))
        self.to(m, 'Your name')
        m.key('RIGHT')
        self.assertEqual(m.ask('under'), 'F2 details  Esc settings / Online: 9 players, 2 rooms - ping 40 ms / Room: Someone direct')
        self.assertEqual(m.ask('under room'), 'F2 details  Esc settings / Netplay: room den, 2 players, 10.13.4.5, ping 40 ms')
        self.assertIn('overlay_name = 0', self.ini(m))
        self.to(m, "Keys' help")
        m.key('RIGHT')
        self.assertEqual(m.ask('under'), 'Online: 9 players, 2 rooms - ping 40 ms / Room: Someone direct')
        m.key('UP', 2)
        self.assertEqual(m.at()['label'], 'Connection')
        m.key('RIGHT')
        self.assertEqual(m.ask('under'), '')

    def tab(self, m, secs=0.0):
        end = time.time() + secs
        while True:
            got = m.ask('tab')
            if time.time() >= end:
                return got
            time.sleep(0.03)

    def test_news_tab(self):
        m = self.menu()
        m.ok('news 1 first')
        self.assertEqual(self.tab(m, 1.5), 'tab 1')   # (always)
        m = self.menu('news_tab = off\n')
        m.ok('news 1 first')
        self.assertEqual(self.tab(m), 'tab 0')
        m = self.menu('news_tab = once\n')
        m.ok('news 1 first')
        self.assertEqual(self.tab(m, 0.3), 'tab 1')
        self.assertEqual(self.tab(m, 1.2), 'tab 0')   # seen: gone
        m.ok('news 0 first')
        self.tab(m)
        m.ok('news 1 first')
        self.assertEqual(self.tab(m), 'tab 0')
        m.ok('news 1 second')   # something new
        self.assertEqual(self.tab(m, 0.3), 'tab 1')
        m.ok('news 0 second')   # left while it was down: seen too
        self.tab(m)
        n = self.menu(self.ini(m))   # the next start remembers
        n.ok('news 1 second')
        self.assertEqual(self.tab(n), 'tab 0')
        n.ok('news 1 third')
        self.assertEqual(self.tab(n), 'tab 1')


if __name__ == '__main__':
    unittest.main()
