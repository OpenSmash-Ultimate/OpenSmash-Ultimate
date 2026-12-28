"""The game's link (tools/cc.py link_command) with a system root (deps\\msvc): the library folders
clang-cl hands lld-link, read from clang-cl -### (which prints the linker's command and runs
nothing). Players without Visual Studio had their builds stop at the link, every one of SYSTEM_LIBS
"not found": clang-cl had not been given the root, and lld-link, which puts its own /winsysroot:'s
folders on its search path only once an object file has told it the machine type, met the libraries
before the objects. A PC with Visual Studio hides that: there clang-cl hands lld-link VS's folders.
So this checks that every folder comes from the root (or is clang's own) and none from a Visual
Studio. Skipped where there is no clang-cl."""
from pathlib import Path
import os
import shlex
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc  # noqa: E402

HAVE_CLANG = os.name == 'nt' and (os.path.exists(cc.CLANG) or shutil.which(cc.CLANG) is not None)
MSVC, SDK = '14.51.36231', '10.0.26100.0'
FOLDERS = (f'VC/Tools/MSVC/{MSVC}/include', f'VC/Tools/MSVC/{MSVC}/lib/x64',
           f'Windows Kits/10/Include/{SDK}/um', f'Windows Kits/10/Include/{SDK}/ucrt',
           f'Windows Kits/10/Lib/{SDK}/um/x64', f'Windows Kits/10/Lib/{SDK}/ucrt/x64')


def folder(path):
    return os.path.normcase(os.path.realpath(path))   # (clang names its own folder by its real path)


@unittest.skipUnless(HAVE_CLANG, 'needs Windows and clang-cl (deps\\llvm, or Visual Studio\'s C++ Clang tools)')
class LinkCommandTests(unittest.TestCase):
    def linker_folders(self, root):
        """The -libpath: folders of the lld-link command clang-cl would run for the game's link."""
        objs = os.path.join(root, 'objs.rsp')
        Path(root, 'a.obj').write_bytes(b'')   # (clang-cl wants its inputs to exist, even for -###)
        Path(objs).write_text('"' + os.path.join(root, 'a.obj') + '"')
        flags, options = cc.link_flags(root)
        with mock.patch.object(cc, 'LINK_FLAGS', flags), mock.patch.object(cc, 'LINK_OPTIONS', options):
            command = cc.link_command(objs, os.path.join(root, 'game.exe'), ['/HIGHENTROPYVA:NO'], ['opus.lib'])
        r = subprocess.run([command[0], '-###', *command[1:]], capture_output=True, text=True)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        linker = [line for line in r.stderr.splitlines() if 'link' in line.lower() and '-out:' in line][-1]
        args = shlex.split(linker, posix=True)
        self.assertIn('/winsysroot:' + root, args)   # (lld-link adds no Visual Studio's folders of its own)
        self.assertIn('winmm.lib', args)
        return [folder(a[len('-libpath:'):]) for a in args if a.lower().startswith('-libpath:')]

    def test_libraries_come_from_the_system_root(self):
        with tempfile.TemporaryDirectory(prefix='opensmash-root-') as root:
            for d in FOLDERS:
                os.makedirs(os.path.join(root, *d.split('/')))
            found = self.linker_folders(root)
            clang_own = folder(os.path.dirname(os.path.dirname(shutil.which(cc.CLANG) or cc.CLANG)))
            for d in (f'VC/Tools/MSVC/{MSVC}/lib/x64', f'Windows Kits/10/Lib/{SDK}/um/x64', f'Windows Kits/10/Lib/{SDK}/ucrt/x64'):
                self.assertIn(folder(os.path.join(root, *d.split('/'))), found)
            stray = [f for f in found if not f.startswith(folder(root)) and not f.startswith(clang_own)]
            self.assertEqual(stray, [], 'library folders from outside the system root')

    def test_no_root_no_root_arguments(self):
        flags, options = cc.link_flags(None)
        self.assertEqual(options, [])
        self.assertNotIn('/winsysroot', flags)


class WhatIsLinked(unittest.TestCase):
    """2026-12-25: a new runtime file whose name the build does not take was left out, the link failed, and the linker
    removed the program there was: the launcher then began its first-time setup."""

    def test_every_runtime_file_is_compiled(self):
        import re
        text = (Path(__file__).resolve().parent.parent / 'tools' / 'recomp.py').read_text(encoding='utf-8')
        rule = re.search(r"sources = \[n for n in os\.listdir\(cc\.RUNTIME\) if re\.fullmatch\(r\"(.+?)\", n\)\]", text).group(1)
        runtime = Path(__file__).resolve().parent.parent / 'runtime'
        left = {f.name for f in runtime.glob('*.c') if not re.fullmatch(rule, f.name)}
        self.assertEqual(left, {'cpu_check.c', 'difftest.c', 'functest.c', 'smoke.c'})   # (compiled by themselves, or tools of their own)

    def test_a_failed_link_keeps_the_program(self):
        import os
        import subprocess
        import tempfile
        from unittest import mock
        with tempfile.TemporaryDirectory() as d:
            exe = os.path.join(d, 'ssbu.exe')
            works = [False]

            def run(cmd, **kw):   # (a linker that fails leaves no program)
                if works[0]:
                    Path(exe).write_text('new')
                elif os.path.exists(exe):
                    os.remove(exe)
                return subprocess.CompletedProcess(cmd, 0 if works[0] else 1, '', '' if works[0] else 'error: undefined symbol: ui_sound_mix')
            with mock.patch.object(cc, 'BUILT_CODECS', []), mock.patch.object(cc, 'manifest_res', lambda p: p), \
                    mock.patch.object(cc.subprocess, 'run', run), mock.patch('builtins.print'):
                for before in (None, 'old'):
                    if before:
                        Path(exe).write_text(before)
                        os.utime(exe, (1000, 1000))
                    with self.assertRaisesRegex(RuntimeError, 'ui_sound_mix'):
                        cc.link([], exe, keep=True)
                    self.assertEqual(os.path.exists(exe), bool(before))
                self.assertEqual((Path(exe).read_text(), os.path.getmtime(exe)), ('old', 1000))
                works[0] = True
                cc.link([], exe, keep=True)
                self.assertEqual(Path(exe).read_text(), 'new')
                self.assertFalse(os.path.exists(exe + '.before'))
                works[0] = False
                with self.assertRaises(RuntimeError):
                    cc.link([], exe)
                self.assertFalse(os.path.exists(exe))


if __name__ == '__main__':
    unittest.main()
