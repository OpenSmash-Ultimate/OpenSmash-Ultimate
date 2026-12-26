"""tools/patient.py and its use by the compiler's setup (tools/msvc_deps.py): a rename or a removal that Windows refuses
while another program reads the new files is tried again, and named for what it is when it stays refused. No downloads."""
import hashlib
import os
import sys
import tempfile
import time
import types
import unittest
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent.parent / 'tools'))
import msvc_deps  # noqa: E402
import patient  # noqa: E402

WINDOWS = unittest.skipUnless(os.name == 'nt', "Windows' refusal")


class Base(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.dir, self.said = Path(tmp.name), []
        self.log = lambda text='': self.said.append(text)

    def held(self, *paths, let_go=False):
        """The files open as an antivirus has them (nobody may delete them), to the test's end, or let go one at each pause
        between two tries."""
        files = [open(p, 'rb') for p in paths]
        for f in files:
            self.addCleanup(f.close)
        if let_go:
            clock = types.SimpleNamespace(monotonic=time.monotonic, sleep=lambda s: files.pop(0).close())
            patcher = mock.patch.object(patient, 'time', clock)
            patcher.start()
            self.addCleanup(patcher.stop)
        return files

    def folder(self, name):
        d = self.dir / name
        (d / 'bin').mkdir(parents=True)
        (d / 'bin' / 'clang-cl.exe').write_bytes(name.encode())
        return d


class Patient(Base):
    @WINDOWS
    def test_a_folder_with_a_file_held_for_a_moment(self):
        new = self.folder('llvm.partial')
        left = self.held(new / 'bin' / 'clang-cl.exe', let_go=True)
        with mock.patch.object(patient, 'SAY', 0):
            patient.replace(new, self.dir / 'llvm', log=self.log)
        self.assertEqual(left, [])   # (refused once: the file was let go only then)
        self.assertEqual((self.dir / 'llvm' / 'bin' / 'clang-cl.exe').read_bytes(), b'llvm.partial')
        self.assertFalse(new.exists())
        self.assertRegex('\n'.join(self.said), r'Windows refuses putting llvm in place \(another program.*\n.*putting llvm in place: done after')

    @WINDOWS
    def test_held_for_good_is_named(self):
        new = self.folder('llvm.partial')
        self.held(new / 'bin' / 'clang-cl.exe')
        with mock.patch.object(patient, 'WAIT', 1), self.assertRaisesRegex(
                patient.Refused, r'Windows refused putting llvm in place for \d s \(\[WinError 5\].*an antivirus'):
            patient.replace(new, self.dir / 'llvm', log=self.log)
        self.assertTrue((new / 'bin' / 'clang-cl.exe').is_file())   # (nothing lost)
        with mock.patch.object(patient, 'WAIT', 1), self.assertRaisesRegex(patient.Refused, 'refused deleting llvm.partial'):
            patient.rmtree(new, self.log)

    @WINDOWS
    def test_a_removal_goes_on_where_it_stopped(self):
        old = self.folder('msvc')
        left = self.held(old / 'bin' / 'clang-cl.exe', let_go=True)
        patient.rmtree(old, self.log)
        self.assertEqual(left, [])
        self.assertFalse(old.exists())
        patient.rmtree(old, self.log)   # (not there: nothing to do)

    def test_other_failures_are_told_at_once(self):
        began = time.monotonic()
        with self.assertRaises(FileNotFoundError):
            patient.replace(self.dir / 'none', self.dir / 'x', log=self.log)
        with mock.patch.object(patient.os, 'name', 'posix'), self.assertRaises(PermissionError) as e:   # (no rights: no waiting there)
            patient.again(mock.Mock(side_effect=PermissionError(13, 'no')), 'x', self.log)
        self.assertNotIsInstance(e.exception, patient.Refused)
        self.assertLess(time.monotonic() - began, 1)


class Compiler(Base):
    BODY = b'LLVM' * 1000

    def fetch(self, answers):
        """download()'s answer, and how often the server was asked"""
        asked = []

        def get(req, timeout):
            asked.append(req)
            import io
            return io.BytesIO(self.BODY)
        with mock.patch('urllib.request.urlopen', side_effect=get if answers else AssertionError('downloaded')), \
                mock.patch.object(msvc_deps, 'log', self.log):
            return msvc_deps.download('https://x/llvm.zst', str(self.dir / 'llvm.zst'), hashlib.sha256(self.BODY).hexdigest(),
                                      progress=lambda n: None), len(asked)

    @WINDOWS
    def test_a_download_whose_rename_is_refused_is_not_downloaded_again(self):
        real = os.replace

        def refused(a, b):
            raise PermissionError(13, 'Access is denied', str(a), 5, str(b))
        with mock.patch.object(patient, 'WAIT', 0), mock.patch.object(patient.os, 'replace', refused), \
                self.assertRaisesRegex(patient.Refused, 'putting llvm.zst in place'):
            self.fetch(True)
        self.assertIs(os.replace, real)
        self.assertEqual((self.dir / 'llvm.zst.partial').read_bytes(), self.BODY)
        self.assertEqual(self.fetch(False), (0, 0))   # (the next run takes it as it is)
        self.assertEqual((self.dir / 'llvm.zst').read_bytes(), self.BODY)

    def test_half_a_download_is_made_anew(self):
        (self.dir / 'llvm.zst.partial').write_bytes(self.BODY[:100])
        self.assertEqual(self.fetch(True), (len(self.BODY), 1))
        self.assertEqual((self.dir / 'llvm.zst').read_bytes(), self.BODY)

    @WINDOWS
    def test_the_unpacked_compiler_is_put_in_place_once_it_is_let_go(self):
        new, old = self.folder('llvm.partial'), self.folder('llvm')
        left = self.held(old / 'bin' / 'clang-cl.exe', new / 'bin' / 'clang-cl.exe', let_go=True)
        with mock.patch.object(msvc_deps, 'log', self.log):
            msvc_deps.put_in_place(str(new), str(old))
        self.assertEqual(left, [])
        self.assertEqual((old / 'bin' / 'clang-cl.exe').read_bytes(), b'llvm.partial')


if __name__ == '__main__':
    unittest.main()
