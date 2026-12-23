"""The updated game data's blocks checked beside the build (tools/build_game.py DataCheck)."""
import os
import runpy
import sys
import tempfile
import time
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / 'tools'))


@unittest.skipUnless(os.name == 'nt' or sys.platform == 'darwin', 'Windows and macOS only')
class DataCheckTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix='data-check-test-')
        self.addCleanup(temp.cleanup)
        top = Path(temp.name)
        self.modules = top / 'dump' / 'modules'
        self.modules.mkdir(parents=True)
        self.pending, self.layers = self.modules / 'romfs.verify_pending', self.modules / 'romfs.layers'
        self.pending.write_text('x')
        self.layers.write_bytes(b'layers')
        self.check = runpy.run_path(str(ROOT / 'tools/build_game.py'), run_name='build_game_check')['DataCheck']
        self.g, self.logged = self.check.start.__globals__, []
        self.g.update(ROOT=str(top), DUMP=str(top / 'dump'), MODULES=str(self.modules), log=self.logged.append,
                      trim_plain_copy=lambda: '  given back' if self.g['romfs_checked']() else None)

    def started(self, code):
        check = self.check([sys.executable, '-c', code])
        check.start()
        return check

    def test_good_data_counts_as_soon_as_it_is_checked(self):
        self.assertFalse(self.g['romfs_checked']())
        check = self.started('print("all match")')
        check.thread.join()
        self.assertTrue(self.g['romfs_checked']())   # (before finish: a build that fails later does not check it again)
        self.assertFalse(check.finish())
        self.assertIn('  all match', self.logged)
        self.assertIn('  given back', self.logged)

    def test_a_failed_check_stops_the_build_and_stays_pending(self):
        check = self.started('raise SystemExit("cut short")')
        with self.assertRaises(self.g['Failed']):
            check.finish()
        self.assertFalse(self.g['romfs_checked']())

    def test_mended_data_counts_once_its_fighters_are_out(self):
        for changed in (True, False):
            self.pending.write_text('x')
            seen = []

            def replace():
                seen.append(self.g['romfs_checked']())
                return changed
            self.g['replace_changed_nros'] = replace
            check = self.started(f'open({str(self.layers)!r}, "ab").write(b"mended")')
            check.thread.join()
            self.assertFalse(self.g['romfs_checked']())
            self.assertEqual(check.finish(), changed)
            self.assertEqual(seen, [False])
            self.assertTrue(self.g['romfs_checked']())

    def test_a_build_that_fails_stops_it(self):
        check = self.started('import time; time.sleep(60)')
        t0 = time.time()
        check.stop()
        check.thread.join(20)
        self.assertLess(time.time() - t0, 20)
        self.assertNotEqual(check.code, 0)
        self.assertFalse(self.g['romfs_checked']())

    def test_only_fighters_that_differ_are_replaced(self):
        nro = self.modules.parent / 'nro'
        nro.mkdir()
        (nro / 'a.nro').write_bytes(b'same')
        (nro / 'b.nro').write_bytes(b'bad')
        (nro / 'a_plugin.nro').write_bytes(b'not in the data')

        class arc:
            @staticmethod
            def Arc(cfg):
                return None

            @staticmethod
            def extract_nros(_arc, out):
                Path(out, 'a.nro').write_bytes(b'same')
                Path(out, 'b.nro').write_bytes(b'good')
        saved = sys.modules.get('arc')
        sys.modules['arc'] = arc
        self.addCleanup(lambda: sys.modules.pop('arc') if saved is None else sys.modules.update(arc=saved))
        self.assertTrue(self.g['replace_changed_nros']())
        self.assertEqual((nro / 'b.nro').read_bytes(), b'good')
        self.assertFalse(self.g['replace_changed_nros']())
        self.assertEqual(len(list(nro.iterdir())), 3)


if __name__ == '__main__':
    unittest.main()
