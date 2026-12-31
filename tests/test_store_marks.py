"""Whether the game's stores mark what they write (tools/marks.py): one answer for the recompiler, both compilers, the library
and the runtime, on by default on Windows, Linux and macOS."""
import os
import platform
import subprocess
import sys
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import marks  # noqa: E402

# (macOS: asked through tools/mac/gen_mac.py, which puts its own compiler and its own fingerprint in occ_build, as each build there)
ASK = ("import sys; sys.path.insert(0, 'tools'); import cc, game_dll, lift, occ_build; "
       "sys.platform == 'darwin' and sys.path.insert(0, 'tools/mac') is None and __import__('gen_mac'); "
       "tag = occ_build.fingerprint_tag('main', dict(__import__('os').environ, SSBU_OCC='all')); "
       "on = '/DSSBU_STORE_MARKS'; print(int(lift.store_marks()), int(cc.STORE_MARKS == [on]), int(on in cc.GAME_CFLAGS), int(on in cc.CFLAGS), int(on in cc.BASE_CFLAGS), "
       "int(on in cc.CHECK_CFLAGS), int(' marks ' in tag), "
       "int('int ssbu_store_marks = 1;' in game_dll.tables_text('runtime'))); print(tag.strip())")


class StoreMarks(unittest.TestCase):
    def on(self, system, **env):
        with mock.patch.object(sys, 'platform', system):
            return marks.on(env)

    def test_the_default(self):
        for system in ('win32', 'linux', 'darwin'):
            self.assertTrue(self.on(system))
            self.assertTrue(self.on(system, SSBU_STORE_MARKS=''))
            self.assertTrue(self.on(system, SSBU_STORE_MARKS='1'))
            self.assertFalse(self.on(system, SSBU_STORE_MARKS='0'))
        # (a system whose runtime has no place for the table)
        self.assertFalse(self.on('freebsd'))
        self.assertFalse(self.on('freebsd', SSBU_STORE_MARKS='0'))
        with self.assertRaises(SystemExit):
            self.on('freebsd', SSBU_STORE_MARKS='1')

    def test_nothing_else_reads_the_setting(self):
        for path in (ROOT / 'tools').rglob('*.py'):
            if path.name != 'marks.py':
                self.assertNotIn('get("SSBU_STORE_MARKS"', path.read_text(encoding='utf-8', errors='replace'), str(path))

    @unittest.skipUnless(sys.platform in marks.SYSTEMS, 'the marks are for Windows, Linux and macOS')
    def test_all_of_the_build_has_the_same_answer(self):
        # (our compiler for the Mac is for Apple silicon: on another one clang makes everything, and there is no such fingerprint)
        ours = sys.platform != 'darwin' or platform.machine() == 'arm64'
        tags = []
        for value, want in ((None, f'1 1 1 0 0 0 {int(ours)} 1'), ('0', '0 0 0 0 0 0 0 0')):
            env = {k: v for k, v in os.environ.items() if k not in ('SSBU_STORE_MARKS', 'SSBU_OCC', 'SSBU_OCC_MAC', 'SSBU_MARK_STORE')}
            if value is not None:
                env['SSBU_STORE_MARKS'] = value
            r = subprocess.run([sys.executable, '-B', '-c', ASK], cwd=ROOT, env=env, capture_output=True, text=True)
            self.assertEqual(r.stdout.splitlines()[:1], [want], r.stderr)
            tags += r.stdout.splitlines()[1:]
        if ours:   # (else a build with the other setting would keep our compiler's objects)
            self.assertTrue(all(tags) and len(set(tags)) == 2, tags)

    def test_our_compiler_takes_its_functions(self):
        """tools/coverage's lists name the tools/occ_opt.c they were made with: with another one clang compiles the whole game (many times slower)."""
        import occ_opt
        for name in ('13.0.5_untested.txt', '13.0.5_untested_linux.txt'):
            self.assertTrue('# compiler ' + occ_opt.digest() in (ROOT / 'tools' / 'coverage' / name).read_text(encoding='ascii').splitlines(), name)

    def test_a_library_and_a_program_from_before_refuse_each_other(self):
        self.assertIn('#define RT_GAME_ABI 2', (ROOT / 'runtime' / 'game_dll.h').read_text(encoding='utf-8'))


if __name__ == '__main__':
    unittest.main()
