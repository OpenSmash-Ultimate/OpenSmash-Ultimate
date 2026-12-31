"""tools/mac/app_files.py: Discord's file inside the game's app, and the app's signature right after every way it gets there. macOS only."""
import os
import plistlib
import subprocess
import sys
import tempfile
import unittest

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path[:0] = [os.path.join(ROOT, 'tools'), os.path.join(ROOT, 'tools', 'mac')]
if sys.platform == 'darwin':
    import app_files
    import online_files

NAME = 'discord.txt'


@unittest.skipUnless(sys.platform == 'darwin', 'macOS only')
class AppFiles(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.addCleanup(os.environ.update, {k: os.environ.pop(k) for k in ('SSBU_DISCORD',) if k in os.environ})
        self.app = os.path.join(temp.name, 'Made Up.app')
        self.contents = os.path.join(self.app, 'Contents')
        self.program = os.path.join(self.contents, 'MacOS')
        self.fetched, self.said, self.text = 0, [], 'ApplicationId=123456789012345678\n'

    def program_there(self):
        os.makedirs(self.program, exist_ok=True)
        with open(os.path.join(self.contents, 'Info.plist'), 'wb') as f:
            f.write(plistlib.dumps({'CFBundleExecutable': 'ssbu', 'CFBundleIdentifier': 'org.example.madeup', 'CFBundlePackageType': 'APPL'}))
        subprocess.run(['/usr/bin/clang', '-x', 'c', '-', '-o', os.path.join(self.program, 'ssbu')], input='int main(void) { return 0; }\n',
                       text=True, check=True, capture_output=True)

    def ensure(self, ok=True):
        def fetch(folder):
            self.fetched += 1
            if ok:
                with open(os.path.join(folder, NAME), 'w') as f:
                    f.write(self.text)
            return ok
        return online_files.ensure(self.program, log=self.said.append, discord=fetch)

    def valid(self):
        return subprocess.run(['/usr/bin/codesign', '--verify', '--strict', '--deep', self.app], capture_output=True).returncode == 0

    def read(self):
        with open(os.path.join(self.program, NAME)) as f:   # (where the launchers read it)
            return f.read()

    def test_there_before_the_signature(self):
        self.assertTrue(self.ensure())   # (a first build: no program yet, nothing to sign)
        self.program_there()
        self.assertIsNone(app_files.codesign(self.app))
        self.assertTrue(self.ensure())
        self.assertEqual((self.fetched, self.read(), self.valid()), (1, self.text, True))
        self.assertEqual(sorted(os.listdir(self.program)), [NAME, 'ssbu'])

    def test_changed_or_had_later_the_app_is_signed_again(self):
        self.program_there()
        self.assertIsNone(app_files.codesign(self.app))
        self.assertFalse(self.ensure(ok=False))   # (no network at the build)
        self.assertTrue(self.valid())
        self.assertTrue(self.ensure())
        self.assertTrue(self.valid())
        self.text = 'ApplicationId=876543210987654321\n'
        os.remove(os.path.join(self.contents, 'Resources', online_files.STAMP))   # (another release)
        self.assertTrue(self.ensure())
        self.assertEqual((self.read(), self.valid()), (self.text, True))

    def test_an_app_of_before(self):
        """The files themselves beside the program, written after the signature: put right, and nothing downloaded."""
        self.program_there()
        self.assertIsNone(app_files.codesign(self.app))
        with open(os.path.join(self.program, NAME), 'w') as f:
            f.write(self.text)
        with open(os.path.join(self.program, online_files.STAMP), 'w') as f:
            f.write(online_files._stamp_text(self.program, online_files.wanted(False)))
        self.assertFalse(self.valid())
        self.assertTrue(self.ensure())
        self.assertEqual((self.fetched, self.read(), self.valid()), (0, self.text, True))
        self.assertEqual(sorted(os.listdir(self.program)), [NAME, 'ssbu'])

    def test_a_signature_that_failed_is_tried_again(self):
        self.program_there()
        self.assertIsNone(app_files.codesign(self.app))
        tried = []

        def put(folder):
            for n in (NAME, 'stamp'):
                with open(os.path.join(folder, n), 'w') as f:
                    f.write('x')
            return True
        for answer in ('disk full', None):
            self.assertTrue(app_files.ensure(self.contents, put, [NAME], 'stamp', self.said.append, lambda app: tried.append(app) or answer))
        self.assertEqual(len(tried), 2)
        self.assertIn('disk full', self.said[0])

    def test_other_folders_as_they_were(self):
        for folder in ('/x/build', '/x/build-mac', '/x/MacOS', '/x/Contents/MacOS', '/x/A.app/Contents/Resources'):
            self.assertIsNone(app_files.contents_of(folder))


if __name__ == '__main__':
    unittest.main()
