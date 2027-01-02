"""A plugin's script cut short (a run that ends, a landing): the exception the game throws for it lands in Smashline's
interpreter, also when the script is a loop that never returns and so has its return address saved nowhere
(runtime/hle_unwind.c, jit/ssbu_jit.cpp lands_here; tools/dev/unwindtest.c)."""
from pathlib import Path
import os
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
HAVE = False
if os.name == 'nt' and sys.maxsize > 2**32:
    import cc  # noqa: E402
    HAVE = os.path.exists(cc.CLANG)


@unittest.skipUnless(HAVE, 'Windows and clang')
class CutShort(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.folder = tempfile.TemporaryDirectory()
        cls.exe = os.path.join(cls.folder.name, 'unwindtest.exe')
        built = subprocess.run([cc.CLANG, *cc.CFLAGS, '/O2', str(ROOT / 'tools/dev/unwindtest.c'), '/Fe' + cls.exe,
                                '/Fo' + cls.folder.name + '\\', *cc.LINK_FLAGS], capture_output=True, text=True, cwd=ROOT)
        assert built.returncode == 0, built.stdout + built.stderr

    @classmethod
    def tearDownClass(cls):
        cls.folder.cleanup()

    def case(self, name):
        ran = subprocess.run([self.exe, str(ROOT / 'jit/bin/ssbu_jit.dll'), name], capture_output=True, text=True, timeout=60)
        self.assertEqual((ran.returncode, ran.stdout.strip()), (0, 'ok'), ran.stderr)

    def test_a_loop_that_never_returns(self):
        self.case('loop')

    def test_a_script_that_saves_its_return_address(self):
        self.case('saves')

    def test_not_the_code_called_in_between(self):
        self.case('nested')


if __name__ == '__main__':
    unittest.main()
