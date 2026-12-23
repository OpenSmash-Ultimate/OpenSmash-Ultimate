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


@unittest.skipUnless(sys.platform == 'win32', 'the Windows build')
class DiskRoomTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.tree = tmp.name
        (Path(self.tree) / 'build' / 'occ').mkdir(parents=True)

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
        self.assertEqual(run(disk_room.EXIT, 3.0), 'the usual words')
        self.assertEqual(run(1, 3.0, 'old words'), 'the usual words')

    def test_a_full_disk(self):
        for free, full in ((0.2, True), (1.5, False), (None, False)):
            with mock.patch.object(disk_room, 'free_gb', return_value=free):
                self.assertEqual(bool(disk_room.when_full(self.tree)), full)


if __name__ == '__main__':
    unittest.main()
