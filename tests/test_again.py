"""tools/again.py, by which build_game.py runs its tools on Windows: a step that needed a file another program had begins again once it is free, one that met
a value that cannot be is done once more, whole; every other end of a tool is as if it had been started alone. No game files."""
import os
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import again  # noqa: E402
import build_game  # noqa: E402

WINDOWS = unittest.skipUnless(os.name == 'nt', "Windows' refusal")


@WINDOWS
class Steps(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.dir = Path(tmp.name)

    def step(self, code, *args):
        """The exit code of a tool with this source, run as build_game.py runs one; how often it ran; what it all printed."""
        tool = self.dir / 'tool.py'
        tool.write_text('import os, struct, sys, time\nif __name__ == "__main__":\n    open("runs", "a").write("x")\nn = len(open("runs").read())\n' + code)
        r = subprocess.run([sys.executable, str(ROOT / 'tools' / 'again.py'), str(tool), *args], cwd=self.dir, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        return r.returncode, len((self.dir / 'runs').read_text()), r.stdout

    def test_every_other_end_is_as_before(self):
        self.assertEqual(self.step('sys.exit(0 if sys.argv[1:] == ["a", "b c"] and __name__ == "__main__" else 1)', 'a', 'b c')[:2], (0, 1))
        for code, end, says in (('sys.exit(29)', 29, ''), ('sys.exit("no room")', 1, 'no room'), ('raise RuntimeError("stopped")', 1, 'RuntimeError: stopped'),
                                ('raise MemoryError()', 1, 'MemoryError'), ('raise OSError(28, "full")', 1, 'full'), ('open("none")', 1, 'FileNotFoundError')):
            (self.dir / 'runs').unlink()
            got, runs, out = self.step(code)
            self.assertEqual((got, runs), (end, 1), code)
            self.assertIn(says, out)

    def test_its_processes_find_its_functions(self):
        got, runs, out = self.step('from concurrent.futures import ProcessPoolExecutor\ndef f(x):\n    return 2 * x\n'
                                   'if __name__ == "__main__":\n    with ProcessPoolExecutor(2) as p:\n        print(sum(p.map(f, [1, 2])))')
        self.assertEqual(got, 0, out)
        self.assertIn('6', out)

    def test_a_held_file_is_waited_for_and_the_step_goes_on(self):
        old = self.dir / 'g0236.c'
        old.write_text('x')
        held = open(old, 'rb')
        threading.Timer(2, held.close).start()
        began = time.monotonic()
        got, runs, out = self.step('os.remove("g0236.c")')
        self.assertEqual((got, runs), (0, 2), out)
        self.assertGreater(time.monotonic() - began, 1.9)
        self.assertFalse(old.exists())
        self.assertIn('begins again', out)

    def test_held_for_good_is_named_and_nothing_else_is_tried(self):
        old = self.dir / 'g0236.c'
        old.write_text('x')
        with open(old, 'rb'), mock.patch.dict(os.environ, PYTHONPATH=str(self.dir)):
            (self.dir / 'sitecustomize.py').write_text(f'import sys; sys.path.insert(0, {str(ROOT / "tools")!r}); import patient; patient.WAIT = 1')
            got, runs, out = self.step('os.remove("g0236.c")')
        self.assertEqual((got, runs), (again.KEPT, 1), out)
        self.assertRegex(out, r'ERROR: Windows refused the use of .*g0236\.c for \d s .*It is open in: \S')
        self.assertTrue(old.exists())

    def test_a_compiler_that_disappeared(self):
        """(0.6.4: "FileNotFoundError: [WinError 2]" at the game's first file, a moment after the compiler was looked at and used)"""
        gone = str(self.dir / 'bin' / 'clang-cl.exe')
        start = 'import subprocess\nfrom concurrent.futures import ThreadPoolExecutor\nwith ThreadPoolExecutor(2) as p:\n    p.submit(subprocess.run, [sys.argv[1], "/c"]).result()'
        got, runs, out = self.step(start, gone)
        self.assertEqual((got, runs), (again.GONE, 1), out)
        self.assertIn('is gone: most likely an antivirus', out)
        (self.dir / 'runs').unlink()
        got, runs, out = self.step(start, str(self.dir / 'git.exe'))   # (another program: as before)
        self.assertEqual((got, runs), (1, 1), out)

    def test_refused_every_time_is_not_the_memory(self):
        got, runs, out = self.step('e = PermissionError(13, "no")\ne.winerror = 5\nraise e')
        self.assertEqual((got, runs), (again.KEPT, again.TRIES + 1), out)
        self.assertIn(f'refused it {again.TRIES + 1} times', out)

    def test_a_fault_once(self):
        got, runs, out = self.step('if n == 1:\n    struct.pack("I", None)')
        self.assertEqual((got, runs), (0, 2))
        self.assertIn('struct.error', out)
        self.assertIn('memory or processor may have given a wrong value', out)

    def test_a_fault_twice(self):
        got, runs, out = self.step('struct.pack("I", None)')
        self.assertEqual((got, runs), (again.FAULT, 2))
        self.assertIn("a mistake of OpenSmash's", out)
        (self.dir / 'runs').unlink()
        got, runs, out = self.step('raise ValueError(n)')
        self.assertEqual((got, runs), (again.FAULT, 2))
        self.assertIn('Another fault than the first time (ValueError: 1)', out)

    def test_who_goes_through_it(self):
        tool, pip = [sys.executable, 'tools/recomp.py', 'all'], [sys.executable, '-m', 'pip', 'install']
        for system, args, ran in (('nt', tool, [sys.executable, os.path.join('tools', 'again.py'), *tool[1:]]), ('posix', tool, tool), ('nt', pip, pip)):
            with mock.patch.object(build_game.subprocess, 'run') as run, mock.patch.object(build_game, 'os', mock.Mock(wraps=os, path=os.path)) as system_of:
                system_of.name = system
                build_game.run_tool(args)
            run.assert_called_once_with(ran, cwd=build_game.ROOT)


class CheckFolderTests(unittest.TestCase):
    def test_a_test_program_still_read_does_not_end_the_build(self):
        with tempfile.TemporaryDirectory() as tmp, mock.patch.object(build_game, 'check_dir', lambda: tmp):
            with build_game.check_folder() as d:
                exe = os.path.join(d, 'check.exe')
                open(exe, 'wb').close()
                held = open(exe, 'rb')
            with held:
                self.assertEqual(os.path.exists(exe), os.name == 'nt')   # (Windows deletes no open file)
            old = time.time() - 7200
            if os.path.isdir(d):
                os.utime(d, (old, old))
            with build_game.check_folder() as other:   # (the next check takes the old one away, and none that is running)
                self.assertFalse(os.path.exists(d))
                with build_game.check_folder():
                    self.assertTrue(os.path.isdir(other))
            self.assertEqual(os.listdir(tmp), [])


if __name__ == '__main__':
    unittest.main()
