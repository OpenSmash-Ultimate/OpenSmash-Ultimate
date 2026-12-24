"""tools/mac/signing.py: an app signed with no second copy of its program. codesign itself says whether it is right."""
import os
import plistlib
import re
import subprocess
import sys
import tempfile
import unittest

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'mac'))
import signing  # noqa: E402

CODESIGN, CLANG, TARGET = '/usr/bin/codesign', 'clang', ['-arch', 'arm64', '-mmacosx-version-min=14.0']
SOURCE = '#include <stdio.h>\nstatic const unsigned char room[%d] = {1, 2, 3};\nint main(int c, char **v) { printf("%%d\\n", room[c]); return 0; }\n'


@unittest.skipUnless(sys.platform == 'darwin', "needs macOS's codesign")
class Signing(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.temp = temp.name

    def app(self, name, room=3000000):
        contents = os.path.join(self.temp, name + '.app', 'Contents')
        os.makedirs(os.path.join(contents, 'MacOS'))
        os.makedirs(os.path.join(contents, 'Resources'))
        with open(os.path.join(contents, 'Info.plist'), 'wb') as f:
            f.write(plistlib.dumps({'CFBundleExecutable': 'game', 'CFBundleIdentifier': 'org.example.madeup', 'CFBundlePackageType': 'APPL'}))
        with open(os.path.join(contents, 'Resources', 'a.txt'), 'w') as f:
            f.write('a')
        exe = os.path.join(contents, 'MacOS', 'game')
        r = subprocess.run([CLANG, *TARGET, '-x', 'c', '-', '-o', exe], input=SOURCE % room, capture_output=True, text=True)
        self.assertEqual(r.returncode, 0, r.stderr)
        return os.path.dirname(contents), exe

    def sign(self, app, exe):
        return signing.sign_app(app, exe, CODESIGN, CLANG, TARGET, os.path.join(self.temp, 'aside'))

    def valid(self, app):
        return subprocess.run([CODESIGN, '--verify', '--strict', '--deep', app], capture_output=True, text=True).returncode == 0

    def told(self, app):
        """What codesign says of it, but for what goes by the room it leaves for a signature (the first page's hash)."""
        said = subprocess.run([CODESIGN, '-dvvvv', app], capture_output=True, text=True).stderr
        return [x for x in said.splitlines() if not re.match(r'Executable=|CDHash|CandidateCDHash|\s|CMSDigest|Signature size', x)]

    def test_as_codesign_does(self):
        for room in (1, 16384, 3000000, 40000000):
            with self.subTest(room):
                app, exe = self.app(f'ours{room}', room)
                self.assertIsNone(self.sign(app, exe))
                self.assertTrue(self.valid(app))
                self.assertEqual(subprocess.run([exe], capture_output=True, text=True).stdout, '2\n' if room > 1 else '0\n')
                theirs, _exe = self.app(f'theirs{room}', room)
                subprocess.run([CODESIGN, '--force', '--deep', '--sign', '-', theirs], check=True, capture_output=True)
                self.assertEqual(self.told(app), self.told(theirs))
                self.assertFalse([n for n in os.listdir(self.temp) if n.startswith('aside')])

    def test_a_change_is_seen(self):
        app, exe = self.app('changed')
        self.assertIsNone(self.sign(app, exe))
        with open(exe, 'r+b') as f:
            f.seek(1000000)
            f.write(b'x')
        self.assertFalse(self.valid(app))

    def test_a_program_of_another_form(self):
        """Not signed so: codesign's to do, with the program as it was."""
        app, exe = self.app('other')
        subprocess.run([CODESIGN, '--remove-signature', exe], check=True, capture_output=True)
        with open(exe, 'rb') as f:
            was = f.read()
        self.assertIn('NotThis', self.sign(app, exe))
        with open(exe, 'rb') as f:
            self.assertEqual(f.read(), was)
        subprocess.run([CODESIGN, '--force', '--deep', '--sign', '-', app], check=True, capture_output=True)
        self.assertTrue(self.valid(app))


if __name__ == '__main__':
    unittest.main()
