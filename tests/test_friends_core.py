"""The friends list's data and timing without the game, a server or an account (runtime/net_friends_core.c):
tests/test_friends_core.c gives it whole, odd, cut and broken answers and checks the wait between two requests. The answers
come from the network, so nothing in them may break it. Skipped where there is no C compiler."""
from pathlib import Path
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc  # noqa: E402

SOURCES = [str(ROOT / 'tests/test_friends_core.c'), str(ROOT / 'runtime/net_friends_core.c')]
if os.name == 'nt':
    COMPILER = cc.CLANG if os.path.exists(cc.CLANG) or shutil.which(cc.CLANG) else None
else:
    COMPILER = shutil.which('clang') or shutil.which('cc')


@unittest.skipUnless(COMPILER, 'needs a C compiler')
class FriendsCore(unittest.TestCase):
    def build(self, folder, *flags):
        exe = os.path.join(folder, 'friendscore.exe')
        command = [COMPILER, '/nologo', '/O1', '/W3', *flags, *SOURCES, '/Fe' + exe, '/Fo' + folder + os.sep] if os.name == 'nt' else \
            [COMPILER, '-O1', '-Wall', *flags, *SOURCES, '-o', exe]
        return exe, subprocess.run(command, capture_output=True, text=True, cwd=folder)

    def test_answers_and_waits(self):
        folder = tempfile.mkdtemp()
        self.addCleanup(shutil.rmtree, folder, ignore_errors=True)
        exe, built = self.build(folder)
        self.assertEqual(built.returncode, 0, 'test_friends_core.c did not build:\n' + built.stdout + built.stderr)
        run = subprocess.run([exe], capture_output=True, text=True, timeout=60)
        self.assertEqual((run.returncode, run.stdout.strip()), (0, 'ok'), run.stdout + run.stderr)


if __name__ == '__main__':
    unittest.main()
