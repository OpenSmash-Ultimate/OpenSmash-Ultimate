"""tools/find_python.ps1: the Python the Windows build scripts use. A PC with no Python from python.org has the Microsoft Store's
shortcuts named python3 and python, which print that Python was not found and end with 9009: passed over."""
from pathlib import Path
import base64
import os
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
PS = Path(os.environ.get('SystemRoot', r'C:\Windows')) / 'System32/WindowsPowerShell/v1.0/powershell.exe'
STUB = '@echo Python was not found 1>&2\n@exit /b 9009\n'


@unittest.skipUnless(PS.exists(), 'Windows PowerShell only')
class FindPythonTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix='find python ')
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        for name in ('store', 'real', 'old'):
            (self.root / name).mkdir()

    def write(self, where, text):
        (self.root / where).write_text(text, encoding='ascii')

    def find(self, *folders):
        env = {k: v for k, v in os.environ.items() if k.upper() != 'PATH'}
        env['PATH'] = ';'.join(str(self.root / f) for f in folders)
        script = (f"$ErrorActionPreference = 'Stop'; . '{ROOT / 'tools/find_python.ps1'}'; "
                  f"'FOUND ' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes([string](Find-BuildPython '{self.root}')))")
        r = subprocess.run([str(PS), '-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', script], env=env, capture_output=True, text=True)
        self.assertEqual((r.returncode, r.stderr), (0, ''), r.stdout)
        return base64.b64decode(r.stdout.strip().removeprefix('FOUND')).decode('utf-8')

    def test_the_store_shortcuts_are_passed_over(self):
        for name in ('python3', 'python'):
            self.write(f'store/{name}.cmd', STUB)
        self.assertEqual(self.find('store'), '')
        self.write('real/python.cmd', f'@"{sys.executable}" %*\n')
        self.assertEqual(Path(self.find('store', 'real')), self.root / 'real/python.cmd')   # (behind both, in the PATH too)

    def test_a_python_too_old_is_passed_over(self):
        self.write('old/python3.cmd', '@echo.\n')   # (what the question prints below 3.10)
        self.write('real/python.cmd', f'@"{sys.executable}" %*\n')
        self.assertEqual(self.find('old'), '')
        self.assertEqual(Path(self.find('old', 'real')), self.root / 'real/python.cmd')

    def test_a_folder_with_an_accent(self):
        # (a real python.exe there, as sys.executable names it: "C:\\Users\\Nicol\u00f2\\...", and a letter no Western code page has)
        for folder in ('Nicol\u00f2', '\u0141ukasz'):
            with self.subTest(folder.encode('ascii', 'backslashreplace')):
                made = self.root / folder
                subprocess.run([sys.executable, '-m', 'venv', '--without-pip', str(made)], check=True)
                python = made / 'Scripts/python.exe'
                self.assertEqual(Path(self.find(f'{folder}/Scripts')), python)
                (made / 'launcher').mkdir()   # (py answers for a Python elsewhere: its path comes from its answer)
                (made / 'launcher/py.cmd').write_text('@"%~dp0..\\Scripts\\python.exe" %2 %3\n', encoding='ascii')
                self.assertEqual(Path(self.find(f'{folder}/launcher')), python)

    def test_opensmash_own_comes_first(self):
        self.write('real/python.cmd', f'@"{sys.executable}" %*\n')
        for own in ('deps/python/python.exe', 'deps/venv/Scripts/python.exe'):
            (self.root / own).parent.mkdir(parents=True)
            self.write(own, '')
            self.assertEqual(Path(self.find('real')), self.root / own)


if __name__ == '__main__':
    unittest.main()
