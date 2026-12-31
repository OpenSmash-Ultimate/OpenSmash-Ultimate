"""The disk given back while a build runs (tools/tidy.py), and the free space it is checked for (tools/disk_room.py).
Made-up modules: C, objects and a record as tools/recomp.py leaves them."""
import contextlib
import io
import os
import sys
import tempfile
import time
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import build_game  # noqa: E402
import compact  # noqa: E402
import disk_room  # noqa: E402
import objcache  # noqa: E402
import tidy  # noqa: E402

BIG = b'the same words again and again, ' * 8192   # (256 KB)


@unittest.skipUnless(sys.platform == 'win32', 'Windows stores files compressed')
class TidyTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(tmp.cleanup)
        self.tree = tmp.name
        if not disk_room.stores_compressed(self.tree):
            self.skipTest('not an NTFS disk')
        self.said = []

    def module(self, name, files=3, recorded=True, stamp=True):
        """build/<name>: files g0000.c ... with their objects, and the record of both."""
        d = os.path.join(self.tree, 'build', name)
        os.makedirs(d)
        record = objcache.Record(d, scan=(objcache.HOOK_SLOTS,), log=self.said.append)
        for k in range(files):
            src, obj = os.path.join(d, f'g{k:04}.c'), os.path.join(d, f'g{k:04}.obj')
            for path in (src, obj):
                with open(path, 'wb') as f:
                    f.write(BIG + os.path.basename(path).encode())
                old = time.time() - 3600
                os.utime(path, (old, old))
            if recorded:
                record.compiled(obj, self.key(record, src))
        record.save()
        Path(d, 'manifest.tsv').write_text(''.join(f'g{k:04}.c\t1\t1\n' for k in range(files)))
        if stamp:
            Path(d, 'module.txt').write_text('stamp')
        return d

    @staticmethod
    def key(record, src):
        return record.entry([src], ['cc', '/O2', os.path.basename(src)], 'compiler', 'headers')

    def current(self, d, files=3):
        """Whether every object is still the recorded one: what the next build asks."""
        record = objcache.Record(d, scan=(objcache.HOOK_SLOTS,), log=self.said.append)
        return all(record.check(os.path.join(d, f'g{k:04}.obj'), self.key(record, os.path.join(d, f'g{k:04}.c'))) is None
                   for k in range(files))

    def make(self, **kw):
        return tidy.Tidy(self.tree, **{'c': True, 'images': True, 'objects': True, 'log': self.said.append, **kw})

    @staticmethod
    def names(d, ending):
        return sorted(n for n in os.listdir(d) if n.endswith(ending))

    def test_a_module_as_soon_as_it_is_done(self):
        d = self.module('main')
        obj = os.path.join(d, 'g0001.obj')
        before = os.stat(obj)
        t = self.make()
        t.finished(d)
        t.wait()   # (before the build's end)
        self.assertEqual(self.names(d, '.c'), [])
        self.assertTrue(all(compact.stored(os.path.join(d, n)) for n in self.names(d, '.obj')))
        self.assertEqual(Path(obj).read_bytes(), BIG + b'g0001.obj')
        self.assertEqual((os.stat(obj).st_size, os.stat(obj).st_mtime_ns), (before.st_size, before.st_mtime_ns))
        self.assertTrue(self.current(d))   # (nothing to compile)
        t.finish()
        self.assertEqual(len(self.said), 1)
        self.assertIn('3 files stored', self.said[0])
        t.finish()   # (again, as the end of a build does: nothing)
        self.assertEqual(len(self.said), 1)

    def test_one_that_is_not_done_keeps_its_c(self):
        # a build stopped in the middle: the module's stamp or an object's record is missing
        for name, kw in (('nostamp', {'stamp': False}), ('norecord', {'recorded': False})):
            d = self.module(name, **kw)
            t = self.make()
            t.finished(d)
            t.finish()
            self.assertEqual(len(self.names(d, '.c')), 3, name)
            self.assertFalse(os.path.exists(os.path.join(d, objcache.TRIMMED)))

    def test_objects_one_at_a_time(self):
        d = self.module('main')
        t = self.make()
        objs = [os.path.join(d, n) for n in self.names(d, '.obj')]
        with mock.patch.object(tidy, 'STORE_AT', 2 * len(BIG)):
            t.compiled(objs[0])
            self.assertIsNone(t.thread)   # (too little for a compact.exe of its own yet)
            t.compiled(objs[1])
            t.wait()
            self.assertEqual([compact.stored(p) for p in objs], [True, True, False])
            t.compiled(objs[2])
        t.finish()   # (what is left)
        self.assertTrue(compact.stored(objs[2]))
        self.assertEqual(len(self.names(d, '.c')), 3)   # (the module was not said to be finished)

    def test_the_c_for_clang_and_the_images(self):
        d = self.module('main')
        image = Path(self.tree, 'build', 'image-0123456789abcdef.img')
        image.write_bytes(BIG)
        t = self.make()
        t.written(d)
        t.all_written()
        t.wait()
        self.assertFalse(image.exists())
        self.assertTrue(all(compact.stored(os.path.join(d, n)) for n in self.names(d, '.c')))
        self.assertEqual(Path(d, 'g0002.c').read_bytes(), BIG + b'g0002.c')
        self.assertTrue(self.current(d))
        t.finish()

    def test_a_problem_is_said_once_and_ends_it(self):
        a, b = self.module('a'), self.module('b')
        t = self.make()
        with mock.patch.object(compact, 'compress', side_effect=OSError(28, 'No space left on device')):
            for d in (a, b, a):
                t.finished(d)
            t.wait()
            t.finish()
        self.assertEqual(len([s for s in self.said if 'after the build instead' in s]), 1)
        self.assertTrue(self.current(a) and self.current(b))

    def test_only_what_the_settings_name(self):
        Path(self.tree, 'config').mkdir()
        setting = Path(self.tree, 'config', 'save_disk.txt')

        def made(**env):
            with mock.patch.dict(os.environ, env):
                for k in ('SSBU_TRIM', 'SSBU_COMPACT', 'SSBU_TIDY'):
                    if k not in env:
                        os.environ.pop(k, None)
                t = tidy.from_env(self.tree, log=self.said.append)
            return t.c, t.images, t.objects
        setting.write_text('off')
        self.assertEqual(made(), (False, False, False))
        setting.write_text('on')
        self.assertEqual(made(SSBU_TRIM='c,nsp,map,img'), (True, True, True))   # (build_game.py sets SSBU_TRIM from it)
        self.assertEqual(made(SSBU_TRIM='all', SSBU_COMPACT='0'), (True, True, False))
        self.assertEqual(made(SSBU_TRIM='c,img', SSBU_TIDY='0'), (False, False, False))
        off = tidy.Tidy(self.tree, log=self.said.append)
        d = self.module('main')
        off.written(d), off.compiled(os.path.join(d, 'g0000.obj')), off.finished(d), off.all_written(), off.wait(), off.finish()
        self.assertIsNone(off.thread)
        self.assertEqual((len(self.names(d, '.c')), self.said), (3, []))
        t = tidy.from_env(None)
        self.assertEqual((t.c, t.images, t.objects), (False, False, False))


@unittest.skipUnless(sys.platform == 'win32', 'Windows stores files compressed')
class SlowDiskTests(unittest.TestCase):
    """A disk that takes long to store files: the link does not wait for all of it, and the rest is done later, all of it."""
    setUp, module, key, current, make, names = (TidyTests.setUp, TidyTests.module, staticmethod(TidyTests.key), TidyTests.current,
                                                TidyTests.make, staticmethod(TidyTests.names))

    def build(self, free, seconds=0.2, files=8, patience=0.5):
        """A build that ends with `files` objects to store, one at a time, on a disk that takes `seconds` for each."""
        d = self.module('main', files=files)
        real, self.at_work, self.began = compact.compress, 0, []

        def slow(paths, *a, **kw):
            self.at_work, _ = self.at_work + 1, self.began.append(list(paths))
            time.sleep(seconds)
            real(paths, *a, **kw)
            self.at_work -= 1
        t = self.make()
        with mock.patch.object(tidy, 'SLICE', 1), mock.patch.object(tidy, 'PATIENCE', patience), \
                mock.patch.object(disk_room, 'free_gb', return_value=free), mock.patch.object(compact, 'compress', slow):
            t.finished(d)
            t0 = time.time()
            t.finish()
            self.took = time.time() - t0
        self.assertEqual(self.at_work, 0)       # (nothing at work beside the link)
        self.assertIsNone(t.thread)
        return d, t

    def stored(self, d):
        return [compact.stored(os.path.join(d, n)) for n in self.names(d, '.obj')]

    def note(self):
        return os.path.exists(os.path.join(self.tree, compact.LATER))

    def run_main(self, *args, free=50.0, game=lambda *_a: False):
        import shader_aot
        out = io.StringIO()
        with mock.patch.dict(os.environ, {'SSBU_COMPACT': 'obj,deps,dll'}), mock.patch.object(disk_room, 'free_gb', return_value=free), \
                mock.patch.object(shader_aot, 'game_running', game), mock.patch.object(compact, 'PRIORITY', compact.PRIORITY), \
                mock.patch.object(sys, 'argv', ['compact.py', '--tree', self.tree, *args]), contextlib.redirect_stdout(out):
            self.assertEqual(compact.main(), 0)
        return out.getvalue()

    def test_with_room_the_link_waits_a_little_and_the_rest_comes_later(self):
        d, t = self.build(free=50.0)
        kept = {n: Path(d, n).read_bytes() for n in self.names(d, '.obj')}
        self.assertLess(self.took, 1.5)
        self.assertIn(True, self.stored(d))
        self.assertIn(False, self.stored(d))
        self.assertTrue(self.note())
        self.assertIn('this disk is slow', self.said[-1])
        self.assertTrue(self.current(d, files=8))   # (nothing to compile again)
        # before the game can be played, and beside the shaders: left alone
        for args in (['--setting'], ['--setting', '--beside']):
            self.assertIn('after the shaders', self.run_main(*args))
        self.assertIn(False, self.stored(d))
        # after the shaders: all of it, the same files, and the note is gone
        self.run_main('--setting', '--later')
        self.assertEqual(self.stored(d), [True] * 8)
        self.assertEqual({n: Path(d, n).read_bytes() for n in self.names(d, '.obj')}, kept)
        self.assertFalse(self.note())
        self.assertEqual(self.run_main('--setting', '--later'), '')   # (nothing left: nothing done)

    def test_the_same_size_in_the_end(self):
        slow, _ = self.build(free=50.0)
        self.run_main('--setting', '--later')
        size = compact.sizes([os.path.join(slow, n) for n in self.names(slow, '.obj')])
        other = SlowDiskTests()
        other.setUp()
        self.addCleanup(other.doCleanups)
        full, _ = other.build(free=5.0)
        self.assertEqual(size, compact.sizes([os.path.join(full, n) for n in self.names(full, '.obj')]))

    def test_with_little_room_it_waits_as_before(self):
        for free in (9.9, None):
            d, t = self.build(free=free)
            self.assertGreater(self.took, 1.5)
            self.assertEqual(self.stored(d), [True] * 8)
            self.assertFalse(self.note())
            compact_dir = Path(d)
            for f in compact_dir.iterdir():
                f.unlink()
            compact_dir.rmdir()

    def test_a_fast_disk_leaves_nothing(self):
        d, t = self.build(free=50.0, seconds=0, patience=60)   # (half a second was too little for the eight on a PC at work)
        self.assertEqual(self.stored(d), [True] * 8)
        self.assertFalse(self.note())
        self.assertNotIn('slow', self.said[-1])

    def test_a_disk_that_filled_up_meanwhile_does_not_wait_for_later(self):
        d, _ = self.build(free=50.0)
        self.run_main('--setting', free=3.0)   # (as before: at the end of the build)
        self.assertEqual(self.stored(d), [True] * 8)
        self.assertFalse(self.note())

    def test_stopped_on_the_way_it_goes_on_the_next_time(self):
        d, _ = self.build(free=50.0)
        with mock.patch.object(compact, 'compress', side_effect=KeyboardInterrupt), self.assertRaises(KeyboardInterrupt):
            self.run_main('--setting', '--later')   # (the launcher closed: the process ends in the middle)
        self.assertTrue(self.note())
        self.assertIn(False, self.stored(d))
        self.run_main('--setting', '--later')
        self.assertEqual((self.stored(d), self.note()), ([True] * 8, False))

    def test_it_pauses_while_the_game_runs(self):
        d, _ = self.build(free=50.0)
        until, before = time.time() + 1.5, self.stored(d)
        seen = []

        def game(*_a):
            if time.time() < until:
                seen.append(self.stored(d))
                return True
            return False
        self.run_main('--setting', '--later', game=game)
        self.assertTrue(seen and all(s == before for s in seen))
        self.assertEqual((self.stored(d), self.note()), ([True] * 8, False))


@unittest.skipUnless(sys.platform == 'win32', 'Windows stores files compressed')
class SmallerStepsTests(unittest.TestCase):
    """The compiler as it is unpacked, the shaders' list as it is written, glslang's archive once unpacked."""
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(tmp.cleanup)
        self.tree = tmp.name
        if not disk_room.stores_compressed(self.tree):
            self.skipTest('not an NTFS disk')

    def test_the_compiler(self):
        import msvc_deps
        big = Path(self.tree, 'llvm.partial', 'bin', 'clang-cl.exe')
        big.parent.mkdir(parents=True)
        big.write_bytes(BIG)
        for setting, stored in (('0', False), ('deps', True)):
            with mock.patch.dict(os.environ, {'SSBU_COMPACT': setting}):
                msvc_deps.store(str(big.parent.parent))
            self.assertEqual((compact.stored(str(big)), big.read_bytes()), (stored, BIG))

    def test_the_list_of_shaders(self):
        import shader_aot
        pack = os.path.join(self.tree, 'programs.pack')
        for setting, stored in (('0', False), ('shaders', True)):
            with mock.patch.dict(os.environ, {'SSBU_COMPACT': setting}):
                shader_aot.write_pack([[0, BIG, {1}]], pack)
                shader_aot.store_pack(pack)
                until = time.time() + 20
                while stored and not compact.stored(pack) and time.time() < until:
                    time.sleep(0.05)
            self.assertEqual(compact.stored(pack), stored)
            self.assertIn(BIG, Path(pack).read_bytes())
        self.assertEqual(os.listdir(self.tree), ['programs.pack'])

    def test_glslang_s_archive(self):
        import glslang_lib
        own = Path(self.tree, 'downloads', glslang_lib.ASSET)
        own.parent.mkdir()
        own.write_bytes(b'zip')
        with mock.patch.object(glslang_lib, 'DIR', self.tree), mock.patch.object(glslang_lib, 'have', return_value=True):
            self.assertTrue(glslang_lib.fetch())
            self.assertFalse(own.parent.exists())
            self.assertTrue(glslang_lib.fetch())


@unittest.skipUnless(sys.platform in ('win32', 'darwin'), 'the Windows and the macOS build')
class DiskRoomTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.tree = tmp.name
        (Path(self.tree) / 'build' / 'occ').mkdir(parents=True)

        self.on('win32')

    def on(self, system):
        system = mock.patch.object(sys, 'platform', system)
        system.start()
        self.addCleanup(system.stop)

    def before(self, free, share, clang, compressing=True):
        """What the player is told, None when the build goes on."""
        out = io.StringIO()
        with mock.patch.object(disk_room, 'free_gb', return_value=free), mock.patch.object(disk_room, 'stores_compressed', return_value=True), \
                contextlib.redirect_stdout(out):
            try:
                disk_room.before_build(share, clang, compressing, self.tree)
            except SystemExit as e:
                self.assertEqual(e.code, disk_room.EXIT)
                return disk_room.said(self.tree)
        self.assertEqual(out.getvalue(), '')

    def test_the_figures(self):
        self.assertIsNone(self.before(2.1, 1, False))
        self.assertIsNone(self.before(0.1, 0, True))            # (nothing to write again)
        self.assertIn('needs 6.5 GB', self.before(3.1, 1, True))
        self.assertIn('needs 12.0 GB', self.before(3.1, 1, True, compressing=False))
        self.assertIsNone(self.before(3.1, 0.2, True))          # (one mod's plugin)
        self.assertIsNone(self.before(None, 1, True))           # (a drive that does not say)
        with mock.patch.dict(os.environ, {'SSBU_DISK_ROOM': '0'}):
            self.assertIsNone(self.before(0.1, 1, True))

    def test_on_a_mac(self):
        """Only a build that clang makes: the installer has asked for what the other one takes."""
        self.on('darwin')
        self.assertIsNone(self.before(0.1, 1, False))
        self.assertIsNone(self.before(9.1, 1, True))
        said = self.before(5, 1, True)
        self.assertIn('needs 9.0 GB', said)
        self.assertIn('could not run on this Mac,', said)
        self.assertIn('needs 12.0 GB', self.before(5, 1, True, compressing=False))
        self.assertIsNone(self.before(3.1, 0.2, True))

    def test_what_the_player_reads(self):
        (Path(self.tree) / 'build' / 'occ' / 'blocked.txt').write_text('during the build: [WinError 4551] blocked\n', encoding='utf-8')
        said = self.before(3.1, 1, True)
        self.assertIn('could not run on this PC ([WinError 4551] blocked)', said)
        self.assertIn('3.1 GB are free on ', said)
        self.assertIn('at least 3.4 GB more', said)
        self.assertIsNone(disk_room.said(self.tree))   # (once)
        self.assertNotIn('compiler', self.before(1.0, 1, False))

    def test_build_game_says_it_too(self):
        def run(code, free, words=None):
            if words:
                Path(self.tree, disk_room.SAID).write_text(words)
            with mock.patch.object(build_game, 'ROOT', self.tree), mock.patch.object(build_game, 'log'), \
                    mock.patch.object(disk_room, 'free_gb', return_value=free), \
                    mock.patch.object(build_game.subprocess, 'run', return_value=mock.Mock(returncode=code)):
                with self.assertRaises(build_game.Failed) as e:
                    build_game.run(['x'], 'the usual words')
            return str(e.exception)
        self.assertEqual(run(disk_room.EXIT, 3.0, 'free 4 GB'), 'free 4 GB')
        self.assertEqual(run(disk_room.EXIT, 3.0), disk_room.FULL if build_game.MACOS else 'the usual words')   # (a Mac's steps end so when the disk was full)
        self.assertEqual(run(1, 3.0, 'old words'), 'the usual words')

    def test_a_full_disk(self):
        for free, full in ((0.2, True), (1.5, False), (None, False)):
            with mock.patch.object(disk_room, 'free_gb', return_value=free):
                self.assertEqual(bool(disk_room.when_full(self.tree)), full)


if __name__ == '__main__':
    unittest.main()
