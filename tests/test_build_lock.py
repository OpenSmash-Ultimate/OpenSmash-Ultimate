"""tools/build_lock.py: one build of a folder at a time. A second one waits for the first, however that one ends."""
from pathlib import Path
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import build_lock  # noqa: E402

BUILD = ("import sys, time; sys.path.insert(0, sys.argv[1]); import build_lock\n"
         "with build_lock.hold(sys.argv[2]):\n    print('has it', flush=True); time.sleep(float(sys.argv[3]))\n")


class BuildLockTests(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.mkdtemp()
        self.addCleanup(shutil.rmtree, self.dir, True)
        clean = mock.patch.dict(os.environ)
        clean.start()
        self.addCleanup(clean.stop)
        for name in (build_lock.HELD, 'SSBU_BUILD_LOCK'):
            os.environ.pop(name, None)

    def other(self, seconds):
        p = subprocess.Popen([sys.executable, '-c', BUILD, str(ROOT / 'tools'), self.dir, str(seconds)], stdout=subprocess.PIPE, text=True)
        self.addCleanup(lambda: (p.kill(), p.wait(), p.stdout.close()))
        self.assertEqual(p.stdout.readline().strip(), 'has it')
        return p

    def test_a_second_build_waits_and_says_so(self):
        p, log, t = self.other(2), [], time.monotonic()
        with build_lock.hold(self.dir, log.append):
            self.assertIsNotNone(p.wait(5))
            self.assertGreater(time.monotonic() - t, 1)
        self.assertEqual(len(log), 1)
        self.assertRegex(log[0], rf'another build of this folder is still running \(begun at \d\d:\d\d:\d\d, process \d+\)')
        t, log = time.monotonic(), []
        with build_lock.hold(self.dir, log.append):   # (free: at once, nothing said)
            pass
        self.assertLess(time.monotonic() - t, .4)
        self.assertEqual(log, [])

    def test_one_that_was_ended_leaves_nothing(self):
        p = self.other(60)
        threading.Timer(.8, p.kill).start()
        t = time.monotonic()
        build_lock.wait(self.dir, lambda m: None)
        self.assertLess(time.monotonic() - t, 10)
        self.assertIsNotNone(p.wait(5))

    def test_what_a_build_starts_does_not_wait_for_it(self):
        with build_lock.hold(self.dir):
            r = subprocess.run([sys.executable, '-c', BUILD, str(ROOT / 'tools'), self.dir, '0'], capture_output=True, text=True, timeout=20)
            self.assertEqual(r.stdout.strip(), 'has it')
            other = tempfile.mkdtemp()   # (another folder's build is another build)
            self.addCleanup(shutil.rmtree, other, True)
            self.assertFalse(build_lock.off(other))
        self.assertNotIn(build_lock.HELD, os.environ)

    def test_a_file_that_cannot_be_made_stops_nothing(self):
        Path(self.dir, 'build').write_text('a file in the way')
        with build_lock.hold(self.dir, self.fail):
            ran = True
        self.assertTrue(ran)
        build_lock.wait(self.dir, self.fail)

    def test_a_wait_makes_nothing(self):
        build_lock.wait(self.dir, self.fail)
        self.assertEqual(os.listdir(self.dir), [])

    def test_off(self):
        self.other(60)
        os.environ['SSBU_BUILD_LOCK'] = '0'
        with build_lock.hold(self.dir, self.fail):
            pass

    @unittest.skipUnless(os.name == 'nt', 'the Windows installer')
    def test_the_installer_waits_for_the_same_file(self):
        text = (ROOT / 'tools' / 'install_opensmash.ps1').read_text(encoding='utf-8-sig')
        at = text.index('function Wait-OtherBuild')
        script = Path(self.dir, 'w.ps1')
        script.write_text(f"$Root = '{self.dir}'\nfunction Write-Info($m) {{ Write-Output $m }}\n" + text[at:text.index('\n}\n', at) + 3]
                          + "\nWait-OtherBuild\nWrite-Output 'on'\n", encoding='utf-8-sig')

        def run():
            t = time.monotonic()
            r = subprocess.run(['powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', str(script)], capture_output=True, text=True, timeout=40)
            return r.stdout.strip().splitlines(), time.monotonic() - t, r.stderr
        self.assertEqual(run()[0], ['on'])   # (never built here)
        self.other(4)
        said, _took, error = run()
        self.assertEqual(error, '')
        self.assertEqual(len(said), 2, said)
        self.assertIn('another build of this folder is still running', said[0])
        self.assertEqual(run()[0], ['on'])   # (the file is there, nobody has it)

    def test_who_uses_it(self):
        for name, call in (('build_game.py', 'build_lock.hold(ROOT, log)'), ('skyline.py', 'build_lock.hold(tree, log)'),
                           ('linux/install_linux.py', 'build_lock.wait(ROOT, info)')):
            self.assertIn(call, (ROOT / 'tools' / name).read_text(encoding='utf-8'), name)
        ps = (ROOT / 'tools' / 'install_opensmash.ps1').read_text(encoding='utf-8-sig')
        self.assertLess(ps.index('    Wait-OtherBuild   #'), ps.index('foreach ($rel in $newFiles)'))


if __name__ == '__main__':
    unittest.main()
