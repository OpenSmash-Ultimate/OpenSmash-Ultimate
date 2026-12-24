"""The updated game data's blocks checked beside the build (tools/build_game.py DataCheck)."""
import os
import runpy
import sys
import tempfile
import time
import unittest
from unittest import mock
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / 'tools'))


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

    @unittest.skipUnless(sys.platform == 'linux', 'Linux')
    def test_data_counts_once_it_is_on_the_disk(self):
        """A power cut after the check cannot leave data that counts as set up with zeros in it."""
        (self.modules / 'romfs_patch.bin').write_bytes(b'data')
        real, seen = os.fsync, []

        def fsync(f):
            seen.append((os.path.basename(os.readlink('/proc/self/fd/%d' % f)), self.g['romfs_checked']()))
            real(f)
        with mock.patch('os.fsync', side_effect=fsync):
            self.started('pass').finish()
        self.assertEqual(seen[:2], [('romfs_patch.bin', False), ('romfs.layers', False)])
        self.assertTrue(self.g['romfs_checked']())
        self.pending.write_text('x')
        with mock.patch('os.fsync', side_effect=OSError(5, 'made up')):
            self.started('pass').finish()
        self.assertFalse(self.g['romfs_checked']())   # (set up again by the next build)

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

    def test_blocks_found_beside_the_build_wait_for_its_end(self):
        """A base with one block elsewhere: the map stays as it is while the build may read it; finish() puts the block in, and the
        fighters are read again before the data counts."""
        import hashlib
        import json
        import update
        good, top = b'G' * 64, self.modules.parent.parent
        (top / 'base.bin').write_bytes(b'A' * 64 + b'?' * 64 + b'C' * 64 + b'xx' + good)
        (self.modules / 'romfs_patch.bin').write_bytes(b'p')
        update.write_layers(str(self.layers), 192, [(0, 0, 0)])
        cfg = self.modules / 'romfs.cfg'
        cfg.write_text(f"layered\n{self.layers}\n{top / 'base.bin'}\n{self.modules / 'romfs_patch.bin'}\n")
        before, found = self.layers.read_bytes(), self.modules / update.APART
        text = json.dumps({'size': 64, 'blocks': [[64, 64, 0, 194, hashlib.sha256(good).hexdigest()]]})
        seen = []

        def read():
            img = update.RomfsImage(str(cfg))
            try:
                return img.read(0, 192)
            finally:
                img.close()

        def replace():   # (step 8 again, of the mended data)
            seen.append((self.g['romfs_checked'](), read()))
            return True
        self.g['replace_changed_nros'] = replace
        found.write_text('left by a build cut short')
        check = self.started(f'open({str(found)!r}, "w").write({text!r})')
        check.thread.join()
        self.assertEqual(self.layers.read_bytes(), before)
        self.assertFalse(self.g['romfs_checked']())
        self.assertTrue(check.finish())   # (True: the build runs again for the fighters)
        self.assertEqual(seen, [(False, b'A' * 64 + good + b'C' * 64)])
        self.assertTrue(self.g['romfs_checked']())
        self.assertFalse(found.exists())

    def test_a_planted_bad_block_with_the_real_search(self):
        """The real check, search and mend on a small image whose base has one fighter's block somewhere else, while the "build"
        reads the data all along: it sees one map from start to end, then takes the fighter out again."""
        import update
        from tests.test_update_hashes import BLOCKS, BS, FakePatch, noise
        image, lost, top = noise(BLOCKS * BS, 7), 3, self.modules.parent.parent
        base = bytearray(image)
        base[lost * BS:lost * BS + BS // 2] = noise(BS // 2, 100)
        (top / 'base.bin').write_bytes(bytes(base) + noise(1000, 3) + image[lost * BS:(lost + 1) * BS])
        (self.modules / 'romfs_patch.bin').write_bytes(noise(500, 5))
        update.write_layers(str(self.layers), len(image), [(0, 0, 0)])
        cfg, nro = self.modules / 'romfs.cfg', top / 'dump' / 'nro' / 'a.nro'
        cfg.write_text(f"layered\n{self.layers}\n{top / 'base.bin'}\n{self.modules / 'romfs_patch.bin'}\n")
        self.pending.write_text(update.MERGED)

        def fighter():   # (blocks 2 to 4 of the data)
            img = update.RomfsImage(str(cfg))
            try:
                return img.read(2 * BS, 3 * BS)
            finally:
                img.close()

        def replace():
            old, new = nro.read_bytes(), fighter()
            nro.write_bytes(new)
            return old != new
        self.g['replace_changed_nros'] = replace
        nro.parent.mkdir()
        nro.write_bytes(fighter())
        wrong, before = nro.read_bytes(), self.layers.read_bytes()
        check = self.started(f"""if True:
            import sys, time
            sys.path[:0] = [{str(ROOT)!r}, {str(ROOT / 'tools')!r}]
            import update
            from tests.test_update_hashes import BLOCKS, BS, FakePatch, noise
            image = noise(BLOCKS * BS, 7)
            update.SCAN, update.report_unverified = 100, lambda *a: []
            time.sleep(0.5)
            left = update.check_result(FakePatch(image, range(BLOCKS)), {str(cfg)!r}, None, {str(self.modules / update.APART)!r})
            sys.exit(1 if left else 0)
            """)
        reads = 0
        while check.thread.is_alive() or not reads:
            self.assertEqual((fighter(), self.layers.read_bytes()), (wrong, before))
            reads += 1
        self.assertEqual(check.code, 0, check.lines)
        self.assertFalse(self.g['romfs_checked']())
        self.assertTrue(check.finish())   # (the step that used the bad block is done again)
        self.assertEqual(nro.read_bytes(), image[2 * BS:5 * BS])
        self.assertNotEqual(nro.read_bytes(), wrong)
        self.assertTrue(self.g['romfs_checked']())

    def test_a_found_block_that_reads_back_wrong_stops_the_build(self):
        import json
        import update
        top = self.modules.parent.parent
        (top / 'base.bin').write_bytes(bytes(256))
        update.write_layers(str(self.layers), 192, [(0, 0, 0)])
        (self.modules / 'romfs.cfg').write_text(f"layered\n{self.layers}\n{top / 'base.bin'}\n{top / 'base.bin'}\n")
        before = self.layers.read_bytes()
        text = json.dumps({'size': 64, 'blocks': [[64, 64, 0, 128, '0' * 64]]})
        check = self.started(f'open({str(self.modules / update.APART)!r}, "w").write({text!r})')
        with self.assertRaises(self.g['Failed']):
            check.finish()
        self.assertEqual(self.layers.read_bytes(), before)
        self.assertFalse(self.g['romfs_checked']())

    def test_a_merged_base_says_so(self):
        import update
        check = self.check([])
        self.assertFalse(check.merged())
        self.pending.write_text('not checked yet\n' + update.MERGED + '\n')
        self.assertTrue(check.merged())
        self.pending.unlink()
        self.assertFalse(check.merged())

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
