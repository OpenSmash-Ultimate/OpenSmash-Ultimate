"""tools/build_commit.py's build_inputs.json: what each source file held as the game was linked, so that an update that
only gives files new dates, or changes only what is not in the game, is no reason to build it again - and one that
changes the game is, by the file's name. With tools/skyline.py's list of what is not in the game."""
import os
import runpy
import shutil
import sys
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
sys.path.insert(0, str(ROOT / 'tests'))
import build_commit  # noqa: E402
import skyline  # noqa: E402
from test_build_commit import B, Tree as Made, program  # noqa: E402

RECOMP = 'def lift(x):\n    """Lifts."""\n    return x + 1   # (one more)\n'


class Tree(Made):
    def setUp(self):
        super().setUp()
        self.put('tools/recomp.py', RECOMP)
        self.record()

    def newer(self, rel, text=None):
        """rel as an update leaves it: with a date after the build's, its text the same unless given."""
        p = self.tree / rel
        p.parent.mkdir(parents=True, exist_ok=True)
        if text is not None:
            p.write_text(text, encoding='utf-8')
        t = self.exe.stat().st_mtime + 60
        os.utime(p, (t, t))

    def why(self):
        found = skyline.changed_source(str(self.tree), str(self.exe))
        with mock.patch('std_plugins.PLUGINS', {}):   # (the check of the program itself says the same)
            self.assertEqual(skyline.game_link_reason(str(self.tree), mods=False), found)
        return found


class ByContent(Tree):
    def test_new_dates_alone(self):
        for rel in ('runtime/host.c', 'tools/recomp.py'):
            self.newer(rel)
        self.assertIsNone(self.why())

    def test_line_ends_alone(self):
        self.newer('runtime/host.c')
        (self.tree / 'runtime/host.c').write_bytes(b'int host;\r\n')
        self.newer('runtime/host.c')
        self.assertIsNone(self.why())

    def test_a_changed_file_is_named(self):
        self.newer('runtime/host.c', 'int host2;\n')
        self.assertEqual(self.why(), 'runtime/host.c changed since the game was built')

    def test_a_new_file(self):
        self.newer('runtime/more.c', 'int more;\n')
        self.assertEqual(self.why(), 'runtime/more.c changed since the game was built')

    def test_a_python_file_that_does_the_same(self):
        self.newer('tools/recomp.py', RECOMP.replace('Lifts.', 'Lifts x.').replace('one more', 'plus one'))
        self.assertIsNone(self.why())
        self.newer('tools/recomp.py', RECOMP.replace('x + 1', 'x + 2'))
        self.assertEqual(self.why(), 'tools/recomp.py changed since the game was built')

    def test_the_link_step_counts(self):
        """recomp.py's link is left out of the C's fingerprint (modcache DRIVER_ONLY), but it makes the program."""
        source = (ROOT / 'tools/recomp.py').read_text(encoding='utf-8')
        self.assertIn('\ndef link(', source)
        self.newer('tools/recomp.py', source)
        self.record()
        self.newer('tools/recomp.py', source.replace('\ndef link(', '\ndef link_other(', 1))
        self.assertIsNotNone(self.why())

    def test_what_is_not_in_the_game(self):
        for rel in ('tools/modmanager/app.py', 'tools/hdr_queue.py', 'tools/fighter_skin.py', 'tools/trim.py'):
            self.newer(rel, 'changed = 1\n')
        self.assertIsNone(self.why())


class WithoutARecord(Tree):
    def by_date(self):
        self.newer('runtime/host.c')
        self.assertEqual(self.why(), 'runtime/host.c is newer than the game')

    def test_a_build_of_before(self):
        (self.exe.parent / build_commit.INPUTS).unlink()
        self.by_date()

    def test_a_record_of_another_program(self):
        program(self.exe, pad=2000)
        self.by_date()

    def test_one_that_cannot_be_read(self):
        (self.exe.parent / build_commit.INPUTS).write_text('{"program": 1', encoding='utf-8')
        self.by_date()

    def test_off(self):
        with mock.patch.dict(os.environ, {'SSBU_BUILD_BY_CONTENT': '0'}):
            self.by_date()


class ByCommit(Tree):
    """build_commit.reason: another commit's sources, whose files' dates say nothing."""
    def test_what_the_program_is_built_from_is_the_same(self):
        self.sources(B)
        self.put('tools/recomp.py', RECOMP + '# (a note)\n', age=999)
        self.assertIsNone(self.reason())

    def test_the_file_that_differs(self):
        self.sources(B)
        self.put('runtime/host.c', 'int host2;\n', age=999)
        self.assertIn('(runtime/host.c changed)', self.reason())

    def test_a_file_that_is_gone(self):
        self.sources(B)
        (self.tree / 'runtime/host.c').unlink()
        self.assertIn('(runtime/host.c changed)', self.reason())


class GameLibrary(Tree):
    def test_a_new_program_does_not_vouch_for_an_old_library(self):
        """--game-dll: tools/runtime_fetch.py replaces the program alone, and its record is of the sources of that day.
        The library beside it, from before the recompiler changed, is still to be made again (build_is_current)."""
        ns = runpy.run_path(str(ROOT / 'tools' / 'build_game.py'), run_name='build_game_inputs')['build'].__globals__
        now = self.exe.stat().st_mtime
        library = self.put('build/ssbu_game.dll', 'library', age=500)
        self.put('dump/exefs/main', 'main', age=3600)
        for rel in ('runtime/host.c', 'tools/recomp.py'):
            os.utime(self.tree / rel, (now - 3600,) * 2)
        isa = mock.MagicMock()
        isa.built_for.return_value = 'avx2'
        isa.target.return_value = ('avx2', '')
        ns.update(ROOT=str(self.tree), TOOLS=str(self.tree / 'tools'), EXE=str(self.exe), DUMP=str(self.tree / 'dump'),
                  EXEFS=str(self.tree / 'dump' / 'exefs'), LINUX=False, MACOS=False, log=self.said.append)
        with mock.patch.dict(sys.modules, {'isa': isa, 'cc': mock.MagicMock(SDL3_DLL=None)}):
            self.assertTrue(ns['build_is_current'](True))
            self.put('tools/recomp.py', RECOMP.replace('x + 1', 'x + 2'), age=200)   # (after the library, before the program)
            self.record()
            self.assertFalse(ns['build_is_current'](True))
            os.utime(library, None)
            self.assertTrue(ns['build_is_current'](True))


class MacApp(Tree):
    def test_the_record_is_beside_the_app(self):
        """A file inside the signed app would break its signature."""
        exe = program(self.tree / 'build-mac/OpenSmash.app/Contents/MacOS/ssbu')
        build_commit.record_inputs(str(exe), str(self.tree))
        self.assertTrue((self.tree / 'build-mac' / build_commit.INPUTS).is_file())
        self.assertEqual([p.name for p in exe.parent.iterdir()], ['ssbu'])
        self.assertIn('runtime/host.c', build_commit.load_inputs(str(exe)))


class Systems(unittest.TestCase):
    def test_each_systems_own_files(self):
        def built(system, rel):
            return not rel.startswith(skyline.not_built(system))
        for rel, systems in (('runtime/linux/x.c', ('linux', 'macos')), ('runtime/macos/x.m', ('macos',)),
                             ('tools/linux/x.py', ('linux',)), ('tools/mac/x.m', ('macos',)),
                             ('tools/localization.py', ('linux', 'macos')),   # (their font is made with it)
                             ('runtime/ui_catalog.generated.h', ('windows', 'linux', 'macos')),
                             ('tools/recomp.py', ('windows', 'linux', 'macos')), ('tools/trim.py', ())):
            self.assertEqual(tuple(s for s in ('windows', 'linux', 'macos') if built(s, rel)), systems, rel)
        self.assertIn(set(skyline.NOT_BUILT), [set(skyline.not_built(s)) for s in skyline.OTHER_SYSTEMS])

    def test_the_files_named_are_there(self):
        """A renamed tool would be an input again without a word."""
        named = [r for r in skyline.NOT_BUILT if r.startswith('tools/') and r.endswith(('.py', '.c', '.json'))]
        self.assertEqual([r for r in named if not (ROOT / r).is_file()], [])


if __name__ == '__main__':
    unittest.main()
