"""What the rollback saves of a thread's stack (runtime/linux/win32.c NtCurrentTeb: from the stack pointer up to
StackBase) holds nothing of the system's own: the thread's structure, its thread-local variables, errno
(tools/dev/stacktest.c). On glibc they lie at the end of the same block, where StackBase was until now: a load puts
an old copy of them back, probably why the game died in the next wait (Linux, 0.6.0). The second test takes that old top on
purpose, and there the check must see it. Linux on x86-64 and macOS on Apple silicon."""
from pathlib import Path
import os
import platform
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
HAVE = os.name != 'nt' and shutil.which('clang') is not None and platform.machine() in (('arm64',) if sys.platform == 'darwin' else ('x86_64', 'AMD64'))


@unittest.skipUnless(HAVE, 'needs clang on x86-64 Linux or an Apple silicon Mac')
class ThreadStackTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.dir = tempfile.TemporaryDirectory()
        cls.exe = os.path.join(cls.dir.name, 'stacktest')
        layer = ['runtime/linux/win32.c'] + (['runtime/macos/memory.c', 'runtime/macos/platform.c'] if sys.platform == 'darwin' else ['-lpthread'])
        r = subprocess.run(['clang', '-O2', '-w', '-I', 'runtime/macos/include', '-I', 'runtime/linux/include', '-I', 'runtime',
                            'tools/dev/stacktest.c', *layer, '-o', cls.exe], cwd=ROOT, capture_output=True, text=True)
        if r.returncode:
            raise AssertionError('stacktest.c did not build:\n' + r.stdout + r.stderr)

    @classmethod
    def tearDownClass(cls):
        cls.dir.cleanup()

    def test_nothing_of_the_system_in_it(self):
        r = subprocess.run([self.exe], capture_output=True, text=True, timeout=60)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn('0 wrong', r.stdout)

    @unittest.skipIf(sys.platform == 'darwin', "macOS keeps the thread's structure above the stack's end")
    def test_the_blocks_end_is_seen_as_wrong(self):
        r = subprocess.run([self.exe, 'block'], capture_output=True, text=True, timeout=60)
        self.assertNotEqual(r.returncode, 0, 'the old top passed: the check sees nothing\n' + r.stdout)
        self.assertIn('INSIDE', r.stdout)


if __name__ == '__main__':
    unittest.main()
