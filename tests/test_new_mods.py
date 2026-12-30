"""A mod shows at the first start after it was added, however it was: ARCropolis' settings brought up to date before it reads
them (runtime/arc_settings.h arc_mods_new), folders and downloads put in mods/ by hand (tools/mods.py load, take_in,
folders_seen), and mods that are links to folders kept elsewhere (tools/mods.py link, tools/bigdir.py walk_through,
runtime/links.h). No game files."""
from pathlib import Path
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
import zipfile
import zlib
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import bigdir  # noqa: E402
import cc  # noqa: E402
import mods  # noqa: E402

if os.name == 'nt':
    COMPILER = cc.CLANG if (os.path.exists(cc.CLANG) or shutil.which(cc.CLANG)) else None
else:
    COMPILER = shutil.which('clang') or shutil.which('cc')
SD = 'sd:/ultimate/mods/'


def h40(text):
    return len(text) << 32 | zlib.crc32(text.encode())


def put(path, data=b'x'):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)


def quiet(*_a, **_k):
    pass


@unittest.skipUnless(COMPILER, 'needs a C compiler (clang-cl on Windows, clang or cc elsewhere)')
class Runtime(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.build = tempfile.TemporaryDirectory(prefix='newmods ')
        d, src = cls.build.name, str(ROOT / 'tools' / 'dev' / 'arcmodsnewtest.c')
        cls.exe = os.path.join(d, 'arcmodsnewtest.exe')
        if os.name == 'nt':
            cmd = [COMPILER, '/nologo', *cc.LINK_FLAGS, *cc.BASE_CFLAGS, src, '/Fe' + cls.exe, '/Fo' + os.path.join(d, 'a.obj'),
                   '/link', *cc.LINK_OPTIONS]
        else:
            cmd = [COMPILER, '-O1', '-Wall', src, '-o', cls.exe]
        r = subprocess.run(cmd, capture_output=True, text=True)
        assert r.returncode == 0, r.stdout + r.stderr

    @classmethod
    def tearDownClass(cls):
        cls.build.cleanup()

    def setUp(self):
        t = tempfile.TemporaryDirectory(prefix='settings ')
        self.addCleanup(t.cleanup)
        self.at = Path(t.name)

    def start(self, *names):
        r = subprocess.run([self.exe, 'new', str(self.at), *(SD + n for n in names)], capture_output=True, text=True, timeout=60)
        self.assertEqual(r.returncode, 0, r.stderr)
        return tuple(int(v) for v in r.stdout.split())

    def names(self, file):
        return json.loads((self.at / file).read_text())

    def test_the_first_start_ever_has_every_mod(self):
        self.assertEqual(self.start('A', 'B b'), (2, 1))
        want = {h40(SD + 'A'), h40(SD + 'B b')}
        self.assertEqual(set(self.names('presets')), want)
        self.assertEqual(set(self.names('mod_cache')), want)
        self.assertEqual((self.at / 'version').read_text(), '0.1.0')
        self.assertEqual(self.names('workspace_list'), {'Default': 'presets'})
        self.assertEqual(self.start('A', 'B b'), (0, 0))

    def test_a_mod_added_later_and_one_turned_off_in_the_menu(self):
        self.start('A', 'B')
        (self.at / 'presets').write_text(json.dumps([h40(SD + 'A')]))   # (B off in ARCropolis' own menu)
        self.assertEqual(self.start('A', 'B', 'C'), (1, 1))
        self.assertEqual(set(self.names('presets')), {h40(SD + 'A'), h40(SD + 'C')})
        self.assertEqual(self.start('A', 'C'), (0, 1))   # (one taken away: the saved scan is old)
        self.assertEqual(self.start('A', 'B', 'C'), (1, 1))   # (and put back: on again)

    def test_the_active_workspace_gets_it_and_hdr_is_left(self):
        self.start('A')
        (self.at / 'workspace_list').write_text('{"Default":"presets","Mine":"mine","HDR":"hdr_preset"}')
        (self.at / 'mine').write_text('[]')
        (self.at / 'hdr_preset').write_text('[5]')
        (self.at / 'workspace').write_text('Mine')
        self.assertEqual(self.start('A', 'B')[0], 1)
        self.assertEqual(self.names('mine'), [h40(SD + 'B')])
        self.assertEqual(self.names('presets'), [h40(SD + 'A')])
        (self.at / 'workspace').write_text('HDR')
        self.assertEqual(self.start('A', 'B', 'C')[0], -1)
        self.assertEqual(self.names('hdr_preset'), [5])

    @unittest.skipUnless(os.name == 'nt', 'Windows lists links itself')
    def test_the_game_lists_through_links(self):
        put(self.at / 'real' / 'ui' / 'a.bin', b'12345')
        put(self.at / 'gone' / 'x')
        mod = self.at / 'mod'
        put(mod / 'own.bin', b'123')
        for name, to in (('ui', self.at / 'real' / 'ui'), ('dead', self.at / 'gone'), ('loop', mod), ('up', self.at)):
            mods.make_link(str(mod / name), str(to))
        shutil.rmtree(self.at / 'gone')

        def listed(folder):
            return sorted(subprocess.run([self.exe, 'list', str(folder)], capture_output=True, text=True, timeout=60).stdout.splitlines())
        self.assertEqual(listed(mod), ['0 ui', '3 own.bin'])
        self.assertEqual(listed(mod / 'ui'), ['5 a.bin'])
        for name in ('ui', 'dead', 'loop', 'up'):   # (before the folder is cleaned up: the links alone)
            os.rmdir(mod / name)


class Folders(unittest.TestCase):
    def setUp(self):
        t = tempfile.TemporaryDirectory(prefix='new mods ')
        self.addCleanup(t.cleanup)
        self.top = Path(t.name)
        self.addCleanup(self.unlink, self.top)
        self.tree = mods.Tree(str(self.top / 'game'))
        self.mods = Path(self.tree.mods)
        self.mods.mkdir(parents=True)

    def unlink(self, folder):
        for e in list(folder.iterdir()):
            if bigdir.is_link(str(e)):
                os.rmdir(e) if os.name == 'nt' else os.unlink(e)
            elif e.is_dir():
                self.unlink(e)

    def live(self, on=True):
        return mock.patch.object(mods, 'plugins_live', lambda _t: on)

    def test_a_folder_put_there_is_on_where_plugins_run_live(self):
        put(self.mods / 'New' / 'ui' / 'a.bin')
        with self.live(False):
            self.assertIs(self.tree.load()['mods']['New']['enabled'], False)
        with self.live():
            state = self.tree.load()
            self.assertIs(state['mods']['New']['enabled'], True)
            state['mods']['New']['enabled'] = False
            self.tree.save(state)
            self.assertIs(self.tree.load()['mods']['New']['enabled'], False)   # (turned off: stays off)

    def test_downloads_put_there_are_unpacked_once(self):
        with zipfile.ZipFile(self.mods / 'Zipped Mod.zip', 'w') as z:
            z.writestr('Zipped Mod/ui/a.bin', 'x')
        (self.mods / 'Broken.zip').write_bytes(b'no zip')
        with self.live():
            names = mods.take_in(self.tree, quiet)
            self.assertEqual(len(names), 1)
            self.assertTrue((self.mods / names[0] / 'ui' / 'a.bin').is_file())
            self.assertIs(self.tree.load()['mods'][names[0]]['enabled'], True)
            self.assertEqual(sorted(p.name for p in (self.mods / '.added').iterdir()), ['Broken.zip', 'Zipped Mod.zip'])
            self.assertEqual(mods.take_in(self.tree, quiet), [])
            self.assertEqual(list(self.tree.load()['mods']), names)

    def test_the_list_the_game_compares(self):
        put(self.mods / 'B' / 'ui' / 'x')
        put(self.mods / 'a' / 'ui' / 'x')
        put(self.mods / '.hidden' / 'x')
        put(Path(self.tree.root) / 'skyline' / 'plugins' / 'libx.nro', b'1234')
        put(Path(self.tree.root) / 'skyline' / 'plugins' / 'notes.txt')
        mods.folders_seen(self.tree)
        self.assertEqual((Path(self.tree.root) / 'dump' / 'skyline' / 'folders.txt').read_text(encoding='utf-8'), '\nm B\nm a\np 4 libx.nro\n')

    def test_folders_not_in_use_are_no_mods(self):
        for at in ('fighter/mario/x', 'disabled/fighter/mario/x', '_Disabled slots/ui/x', '.old/ui/x', 'Part/ui/x', 'Undisabled/ui/x'):
            put(self.mods / 'Pack' / at)
        put(self.mods / 'Pack' / 'disabled' / 'plugin.nro')
        top = self.mods / 'Pack'
        self.assertEqual([os.path.relpath(r, top) for r in mods.find_roots(str(top))], ['.', 'Part', 'Undisabled'])
        self.assertEqual(mods.plugins(str(top)), [])

    def test_a_linked_mod(self):
        real = self.top / 'elsewhere' / 'My Mod'
        put(real / 'ui' / 'a.bin')
        with self.live():
            self.assertEqual(mods.link(self.tree, str(real)), ['My Mod'])
            self.assertTrue(bigdir.is_link(str(self.mods / 'My Mod')))
            self.assertIs(self.tree.load()['mods']['My Mod']['enabled'], True)
            put(real / 'ui' / 'b.bin')   # (changed where it is kept: changed here)
            self.assertEqual([p for p, _f in mods.mod_files(str(self.mods / 'My Mod'))], ['ui/a.bin', 'ui/b.bin'])
            with self.assertRaisesRegex(mods.Error, 'already installed'):
                mods.link(self.tree, str(real))
            with self.assertRaises(mods.Error):
                mods.link(self.tree, str(self.mods))
            with self.assertRaises(mods.Error):   # (a folder the project is in: it would be in itself)
                mods.link(self.tree, str(self.top))
            mods.remove_folder(str(self.mods / 'My Mod'))
        self.assertFalse(os.path.lexists(self.mods / 'My Mod'))
        self.assertTrue((real / 'ui' / 'a.bin').is_file())

    def test_a_whole_emulator_mods_folder(self):
        there = self.top / 'emu' / 'ultimate' / 'mods'
        for n in ('One', 'Two', 'Have'):
            put(there / n / 'ui' / 'a.bin')
        put(there / 'No mod' / 'readme.txt')
        put(self.mods / 'Have' / 'ui' / 'mine.bin')
        with self.live():
            self.assertEqual(mods.link(self.tree, str(there)), ['One', 'Two'])
            self.assertEqual(set(self.tree.load()['mods']), {'Have', 'One', 'Two'})
        self.assertTrue((self.mods / 'Have' / 'ui' / 'mine.bin').is_file())

    def test_links_inside_a_mod_and_ones_that_never_end(self):
        put(self.top / 'shared' / 'a.bin')
        put(self.top / 'gone' / 'x')
        mod = self.mods / 'M'
        put(mod / 'fighter' / 'b.bin')
        for name, to in (('ui', self.top / 'shared'), ('sound', self.top / 'gone'), ('stage', mod), ('effect', self.top)):
            mods.make_link(str(mod / name), str(to))
        shutil.rmtree(self.top / 'gone')
        found = sorted(os.path.relpath(os.path.join(d, f), mod).replace(os.sep, '/') for d, _s, fs in bigdir.walk_through(str(mod)) for f in fs)
        self.assertEqual(found, ['fighter/b.bin', 'ui/a.bin'])


if __name__ == '__main__':
    unittest.main()
