"""The disk a finished build no longer needs, given back on Linux and macOS too (tools/build_game.py trim_after_build,
tools/trim.py, tools/linux/build_linux.py link_map). Made-up files, no game files."""
from pathlib import Path
import ast
import os
import runpy
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import nsz  # noqa: E402
import trim  # noqa: E402

FILES = ['build/image-0123456789abcdef.img', 'build/main/g0.c', 'build/main/g0_occ.o', 'build-linux/ssbu', 'build-linux/ssbu.map',
         'build-linux/ssbu.syms', 'dump/nsz/update.nsp', 'dump/nsz/update.nsp.src', 'dump/modules/romfs_patch.bin', 'dump/nro/a.nro', 'dump/build_folders.txt']


class TrimAfterBuild(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix='trim-after-')
        self.addCleanup(temp.cleanup)
        self.tree = Path(temp.name)
        for n in FILES:
            (self.tree / n).parent.mkdir(parents=True, exist_ok=True)
            (self.tree / n).write_bytes(b'x' * 10)
        game = tempfile.TemporaryDirectory(prefix='trim-after-game-')   # (the .nsz is still there: its plain copy may go)
        self.addCleanup(game.cleanup)
        package = Path(game.name, 'update.nsz')
        package.write_bytes(b'PFS0')
        (self.tree / 'dump/nsz/update.nsp.src').write_text(nsz.stamp_of(str(package)), encoding='utf-8')
        (self.tree / 'dump/build_folders.txt').write_text(f'game={game.name}\n', encoding='utf-8')
        self.g = runpy.run_path(str(ROOT / 'tools/build_game.py'), run_name='build_game_trim')['trim_after_build'].__globals__
        self.said = []
        self.g.update(ROOT=str(self.tree), LINUX=True, MACOS=False, EXE=str(self.tree / 'build-linux' / 'ssbu'), log=self.said.append)

    def run_it(self, ready=0, **env):
        with mock.patch.dict(os.environ, env), mock.patch.object(trim.subprocess, 'run', return_value=mock.Mock(returncode=ready)):
            for n in ('SSBU_TRIM', 'SSBU_TRIM_AFTER'):
                if n not in env:
                    os.environ.pop(n, None)
            self.g['trim_after_build']()
        return sorted(p.relative_to(self.tree).as_posix() for p in self.tree.rglob('*') if p.is_file())

    def left(self, *gone):
        return sorted(set(FILES) - set(gone))

    def test_linux(self):
        self.assertEqual(self.run_it(SSBU_TRIM='c,nsp,map,img'), self.left(FILES[0], FILES[4], FILES[6], FILES[7]))

    def test_macos(self):
        self.g.update(LINUX=False, MACOS=True)
        self.assertEqual(self.run_it(SSBU_TRIM='all'), self.left(FILES[0], FILES[4], FILES[6], FILES[7]))

    def test_off(self):
        self.assertEqual(self.run_it(), self.left())                                            # (Save disk space off)
        self.assertEqual(self.run_it(SSBU_TRIM='c,nsp,map,img', SSBU_TRIM_AFTER='0'), self.left())
        self.assertEqual(self.said, [])

    def test_a_build_that_made_no_program_trims_nothing(self):
        (self.tree / 'build-linux' / 'ssbu').unlink()
        self.assertEqual(self.run_it(SSBU_TRIM='c,nsp,map,img'), self.left('build-linux/ssbu'))

    def test_the_copy_stays_while_the_data_is_not_set_up_and_says_so(self):
        self.assertEqual(self.run_it(ready=1, SSBU_TRIM='nsp'), self.left())
        self.assertTrue(any('not all set up' in line for line in self.said), self.said)
        with mock.patch.dict(os.environ, SSBU_TRIM='nsp'), mock.patch.object(trim.subprocess, 'run', return_value=mock.Mock(returncode=1)):
            self.assertIn('not all set up', self.g['trim_plain_copy']())

    def test_the_link_writes_no_map_when_told(self):
        # (build_linux.py needs its compiler to load: the function alone)
        text = (ROOT / 'tools' / 'linux' / 'build_linux.py').read_text(encoding='utf-8')
        node = next(n for n in ast.parse(text).body if isinstance(n, ast.FunctionDef) and n.name == 'link_map')
        g = {'os': os}
        exec(ast.get_source_segment(text, node), g)
        self.assertIn('*link_map(exe)]', text)
        exe = str(self.tree / 'build-linux' / 'ssbu')
        with mock.patch.dict(os.environ, SSBU_LINK_MAP='1'):
            self.assertEqual(g['link_map'](exe), ['-Wl,-Map=' + exe + '.map'])
        self.assertTrue(os.path.exists(exe + '.map'))
        with mock.patch.dict(os.environ, SSBU_LINK_MAP='0'):
            self.assertEqual(g['link_map'](exe), [])
            self.assertEqual(g['link_map'](exe), [])
        self.assertFalse(os.path.exists(exe + '.map'))


if __name__ == '__main__':
    unittest.main()
