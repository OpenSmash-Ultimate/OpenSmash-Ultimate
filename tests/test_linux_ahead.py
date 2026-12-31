"""Linux: what no game file changes is compiled while the game's files are read (tools/linux/build_linux.py --ahead, tools/build_game.py
RuntimeAhead), and the build after it compiles only the list of the game's modules."""
from pathlib import Path
import os
import re
import runpy
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path[:0] = [str(ROOT / 'tools' / 'linux'), str(ROOT / 'tools')]


@unittest.skipUnless(sys.platform.startswith('linux'), 'Linux only')
class LinuxAheadTests(unittest.TestCase):
    def test_all_but_the_modules_list(self):
        with tempfile.TemporaryDirectory() as out, mock.patch.object(sys, 'argv', ['build_linux.py', '--out', out]):
            try:
                g = runpy.run_path(str(ROOT / 'tools' / 'linux' / 'build_linux.py'), run_name='build_linux_check')
            except SystemExit as e:   # (no compiler on this PC)
                self.skipTest(str(e))
            objects = lambda jobs: {os.path.basename(job[1]) for job in jobs}   # noqa: E731
            with mock.patch.dict(g['runtime_jobs'].__globals__, modules=lambda: []):
                ahead = objects(g['runtime_jobs'](ahead=True))
                self.assertFalse(os.path.exists(os.path.join(out, 'gen', 'nro_table.c')))
                self.assertEqual(objects(g['runtime_jobs']()) - ahead, {'nro_table.o'})
            self.assertIn('kernel.o', ahead)

    def test_started_and_waited_for(self):
        text = (ROOT / 'tools' / 'build_game.py').read_text(encoding='utf-8')
        self.assertIn('build_linux_program(jobs, dll, gen_jobs, ahead)', text)
        body = re.search(r'\ndef build_linux_program\(.*?\n(?=\ndef |\nclass )', text, re.S).group(0)
        self.assertLess(body.index('ahead.finish()'), body.index('"build_linux.py")'))


if __name__ == '__main__':
    unittest.main()
