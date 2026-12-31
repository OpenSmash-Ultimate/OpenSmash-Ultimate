"""tools/patient.py and its use by the compiler's setup (tools/msvc_deps.py): a rename or a removal that Windows refuses
while another program reads the new files is tried again, and named for what it is when it stays refused. No downloads."""
import hashlib
import os
import subprocess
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

    @WINDOWS
    def test_a_file_marked_read_only_is_deleted(self):
        """(0.6.5, two PCs: "access denied" at one header of deps/msvc for as long as it was tried)"""
        old = self.folder('msvc')
        os.chmod(old / 'bin' / 'clang-cl.exe', 0o444)
        with self.assertRaises(PermissionError):
            os.remove(old / 'bin' / 'clang-cl.exe')
        patient.rmtree(old, self.log)
        self.assertFalse(old.exists())
        self.assertEqual(self.said, [])   # (no waiting)

    @WINDOWS
    def test_a_file_of_the_build_held_for_a_moment(self):
        old = self.dir / 'main' / 'g0236.c'   # (0.6.4: a build ended there, WinError 32)
        old.parent.mkdir()
        old.write_text('x')
        left = self.held(old, let_go=True)
        patient.remove(old, self.log)
        self.assertEqual(left, [])
        self.assertFalse(old.exists())

    @WINDOWS
    def test_the_program_that_has_it_is_named(self):
        old = self.dir / 'g0236.c'
        old.write_text('x')
        other = subprocess.Popen([sys.executable, '-c', 'import sys; f = open(sys.argv[1]); print(1, flush=True); sys.stdin.read()', str(old)],
                                 stdin=subprocess.PIPE, stdout=subprocess.PIPE)
        other.stdout.readline()
        try:
            self.assertEqual(len(patient.holders(old)), 1)
            with mock.patch.object(patient, 'WAIT', 1), self.assertRaisesRegex(
                    patient.Refused, r'Windows refused deleting .*g0236\.c for \d s \(.*WinError 32.*It is open in: \S.*Close that'):
                patient.remove(old, self.log)
        finally:
            other.communicate()
        self.assertEqual(patient.holders(old), [])
        patient.remove(old, self.log)

    @WINDOWS
    def test_only_a_held_file_is_waited_for(self):
        for number, waited in ((112, False), (39, False), (3, False), (5, True), (32, True), (33, True), (1224, True)):
            error, slept = OSError(22, 'no', 'g', number), []
            clock = types.SimpleNamespace(monotonic=lambda: sum(slept), sleep=slept.append)
            with mock.patch.object(patient, 'time', clock), self.assertRaises(OSError) as e:
                patient.again(mock.Mock(side_effect=error), 'x', self.log)
            self.assertEqual((bool(slept), isinstance(e.exception, patient.Refused)), (waited, waited), number)
            if waited:   # (longer and longer, and never past the limit)
                self.assertEqual(slept[:6], [0.25, 0.5, 1, 2, 4, 4])
                self.assertLess(sum(slept), patient.WAIT + 0.2)

    def test_an_antivirus_is_named_with_its_file(self):
        """Windows' errors 225 and 226 (0.6.4, a Dutch PC): the file, and where to give it back; nothing is waited for or tried again."""
        root = str(Path(patient.__file__).resolve().parent.parent)
        calls = (lambda: subprocess.run([os.path.join(root, 'build', 'ssbu.exe'), 'x'], capture_output=True),
                 lambda: subprocess.run([os.path.join(root, 'build', 'ssbu.exe')], stdin=subprocess.DEVNULL))
        for call in calls if os.name == 'nt' else ():   # (Windows' own way to start a program, and its error)
            virus = OSError(22, 'De bewerking is niet voltooid')
            virus.winerror = 225
            with mock.patch('subprocess._winapi.CreateProcess', side_effect=virus):
                try:   # (assertRaises clears the frames that name the program)
                    said = call()
                except OSError as e:
                    said = patient.blocked(e)
            self.assertIn('An antivirus blocked ' + os.path.join('build', 'ssbu.exe') + ' (Windows error 225', said)
        gone = OSError(22, 'x', os.path.join(root, 'build', 'ssbu.exe.new'))
        gone.winerror = 226
        self.assertIn(os.path.join('build', 'ssbu.exe') + ' (Windows error 226', patient.blocked(gone))
        self.assertIsNone(patient.blocked(PermissionError(13, 'x')))
        calls = []

        def refused():
            calls.append(1)
            raise gone
        with self.assertRaises(OSError):
            patient.again(refused, 'x', self.log)
        self.assertEqual((len(calls), self.said), (1, []))

    def test_windows_own_block_is_named_with_its_file(self):
        """Error 4551 (0.6.5, a Spanish PC): the compiler's test program was not let run, and only Python's own trace said so."""
        root = str(Path(patient.__file__).resolve().parent.parent)
        policy = OSError(22, 'Una directiva de Control de aplicaciones bloqueó este archivo', os.path.join(root, 'build', 'checks', 'check.exe'))
        policy.winerror = 4551
        said = patient.blocked(policy)
        self.assertIn("Windows' application control blocked " + os.path.join('build', 'checks', 'check.exe') + ' (WinError 4551)', said)
        self.assertIn('Smart App Control', said)
        self.assertNotIn('antivirus', said)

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

    @WINDOWS
    def test_a_folder_that_cannot_be_deleted_gets_the_new_files(self):
        """One header held for good: the same in both, it stays and the rest is new; another one, it is said and no record is left."""
        for same in (True, False):
            with self.subTest(same=same):
                new, old = self.folder(f'msvc{same}.partial'), self.folder(f'msvc{same}')
                for d, text in ((new, b'one'), (old, b'one' if same else b'two')):
                    (d / 'ndis').mkdir()
                    (d / 'ndis' / 'hashtypes.h').write_bytes(text)
                    (d / msvc_deps.RECORD).write_bytes(d.name.encode())
                files = self.held(old / 'ndis' / 'hashtypes.h')
                with mock.patch.object(msvc_deps, 'log', self.log), mock.patch.object(patient, 'WAIT', 1):
                    if same:
                        msvc_deps.put_in_place(str(new), str(old))
                        self.assertFalse(new.exists())
                    else:
                        self.assertRaises(patient.Refused, msvc_deps.put_in_place, str(new), str(old))
                files[0].close()
                self.assertEqual((old / msvc_deps.RECORD).is_file(), same)
                if same:
                    self.assertEqual((old / msvc_deps.RECORD).read_bytes(), new.name.encode())
                    self.assertEqual((old / 'bin' / 'clang-cl.exe').read_bytes(), new.name.encode())


if __name__ == '__main__':
    unittest.main()
