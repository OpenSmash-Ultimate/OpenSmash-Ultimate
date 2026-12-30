"""The published shared launcher (OpenSmash.Avalonia.exe) started for real on a Windows desktop: it opens the install
another launcher set up, runs once at a time, takes over from the launcher that started it, plays without a window
(--play), and can stand in for OpenSmash.exe, put in place by OpenSmash.exe's own updater. Made-up folders only; the
remembered folder goes to OPENSMASH_SETTINGS_DIR, never the real one. OPENSMASH_TEST_SCREENSHOT_DIR=<folder> keeps a
picture of each window. Skipped off Windows, without the program (tools/publish_avalonia.py --rid win-x64) and while an
OpenSmash launcher is open on this PC."""
import ctypes
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time
import unittest

ROOT = Path(__file__).resolve().parent.parent
WINDOWS = os.name == 'nt'
EXE = ROOT / 'dist' / 'avalonia' / 'win-x64' / 'OpenSmash.Avalonia.exe'
OLD = ROOT / 'OpenSmash.Launcher' / 'bin' / 'publish' / 'OpenSmash.exe'
NEXT = ROOT / 'OpenSmash.Launcher' / 'bin' / 'publish-next' / 'OpenSmash.exe'   # (built with -p:Version=99.0.0)
PICTURES = os.environ.get('OPENSMASH_TEST_SCREENSHOT_DIR')
INSTANCE = 'Global\\OpenSmashLauncher'
COMMIT = 'a' * 40

if WINDOWS:
    from ctypes import wintypes
    user32 = ctypes.WinDLL('user32', use_last_error=True)
    kernel32 = ctypes.WinDLL('kernel32', use_last_error=True)
    kernel32.CreateMutexW.restype = kernel32.OpenMutexW.restype = wintypes.HANDLE
    kernel32.CreateMutexW.argtypes = (ctypes.c_void_p, wintypes.BOOL, wintypes.LPCWSTR)
    kernel32.OpenMutexW.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.LPCWSTR)
    kernel32.ReleaseMutex.argtypes = kernel32.CloseHandle.argtypes = (wintypes.HANDLE,)
    user32.SetProcessDpiAwarenessContext.argtypes = (ctypes.c_void_p,)
    user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))   # (real pixels: at 125% the pictures were cropped)
    CALLBACK = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)


def launcher_open():
    handle = kernel32.OpenMutexW(0x00100000, False, INSTANCE)   # (SYNCHRONIZE)
    if handle:
        kernel32.CloseHandle(handle)
    return bool(handle)


def windows_of(pid):
    """the visible top-level windows of a process: (handle, width, height)"""
    found = []

    def visit(window, _):
        owner = wintypes.DWORD()
        user32.GetWindowThreadProcessId(window, ctypes.byref(owner))
        if owner.value == pid and user32.IsWindowVisible(window):
            rect = wintypes.RECT()
            user32.GetWindowRect(window, ctypes.byref(rect))
            if rect.right - rect.left > 200:
                found.append((window, rect.right - rect.left, rect.bottom - rect.top))
        return True
    user32.EnumWindows(CALLBACK(visit), 0)
    return found


def processes(path):
    """the ids of the processes running this program file"""
    script = "Get-CimInstance Win32_Process -Filter \"Name = '%s'\" | ForEach-Object { \"$($_.ProcessId)|$($_.ExecutablePath)\" }" % path.name
    out = subprocess.run(['powershell', '-NoProfile', '-Command', script], capture_output=True, text=True, timeout=60).stdout
    return [int(pid) for pid, _, exe in (line.partition('|') for line in out.splitlines()) if exe and os.path.samefile(exe, path)]


@unittest.skipUnless(WINDOWS and EXE.exists(), 'needs Windows and the published OpenSmash.Avalonia.exe')
class WindowsLauncherTests(unittest.TestCase):
    def setUp(self):
        if launcher_open():
            self.skipTest('an OpenSmash launcher is open on this PC')
        self.dir = Path(tempfile.mkdtemp(prefix='opensmash-windows-')).resolve()
        self.env = dict(os.environ, OPENSMASH_SETTINGS_DIR=str(self.dir / 'settings'), OPENSMASH_SETUP_REPORTS='0',
                        WEBVIEW2_USER_DATA_FOLDER=str(self.dir / 'webview'),   # (else the launchers' pages write into this PC's own)
                        OPENSMASH_ARENA_INSTALL_PATH_FILE=str(self.dir / 'arena_install_path.txt'))   # (else SSBU Arena's install of this PC is updated)
        self.started = []

    def tearDown(self):
        # (a launcher that another one started is not a child of this test: found by its program file)
        for pid in self.started + [p for exe in self.dir.rglob('OpenSmash*.exe') for p in processes(exe)]:
            subprocess.run(['taskkill', '/F', '/PID', str(pid)], capture_output=True)
        for _ in range(20):
            shutil.rmtree(self.dir, ignore_errors=True)
            if not self.dir.exists():
                break
            time.sleep(0.25)

    def project(self, name='install', built=False):
        root = self.dir / name
        (root / 'runtime').mkdir(parents=True)
        (root / 'tools').mkdir()
        (root / 'tools' / 'os_mods.py').write_text('')
        (root / 'tools' / 'install_opensmash.ps1').write_text('# installer')
        (root / 'tools' / 'source_version.txt').write_text(COMMIT + ' 2026-12-23')
        if built:   # (Python in the game's place: started as the game is, it runs dump/modules, which prints its arguments)
            (root / 'build').mkdir()
            (root / 'dump').mkdir()
            (root / 'dump' / 'modules').write_text('import sys; print("made-up game", sys.argv[1:])')
            home = Path(sys.base_prefix)
            shutil.copy2(home / 'python.exe', root / 'build' / 'ssbu.exe')
            for dll in [*home.glob('python3*.dll'), *home.glob('vcruntime*.dll')]:
                shutil.copy2(dll, root / 'build')
        return root

    def remember(self, root):
        (self.dir / 'settings').mkdir(exist_ok=True)
        (self.dir / 'settings' / 'project_folder.txt').write_text(str(root), encoding='utf-8')

    def put(self, folder, name='OpenSmash.Avalonia.exe'):
        folder.mkdir(exist_ok=True)
        return Path(shutil.copy2(EXE, folder / name))

    def start(self, exe, *args, **env):
        with open(self.dir / 'errors.txt', 'ab') as errors:
            p = subprocess.Popen([str(exe), *args], cwd=exe.parent, env=dict(self.env, **env), stderr=errors)
        self.started.append(p.pid)
        return p

    def wait(self, what, seconds, test):
        end = time.time() + seconds
        while time.time() < end:
            got = test()
            if got:
                return got
            time.sleep(0.25)
        self.fail(what + f': not within {seconds} s')

    def said(self, root):
        """what the launchers wrote: their unhandled errors and the update's log"""
        files = [self.dir / 'errors.txt', root / 'build' / 'launcher_update.log', root / 'build' / 'launcher_crash.log']
        # (.NET writes an unhandled error to Windows' event log, not to the output of a program with windows)
        events = subprocess.run(['powershell', '-NoProfile', '-Command', "Get-WinEvent -MaxEvents 3 -FilterHashtable @{LogName='Application'; "
                                 "ProviderName='.NET Runtime'; StartTime=(Get-Date).AddMinutes(-3)} | ForEach-Object Message"],
                                capture_output=True, text=True, errors='replace', timeout=60).stdout
        return '\n--- event log\n' + events + ''.join(f'\n--- {f.name}\n' + f.read_text(encoding='utf-8', errors='replace') for f in files if f.exists())

    def window(self, pid, picture):
        window, w, h = self.wait('a window of the launcher', 60, lambda: windows_of(pid))[0]
        self.assertGreater(h, 200)
        if PICTURES:
            time.sleep(3)   # (the entrance animation)
            Path(PICTURES).mkdir(parents=True, exist_ok=True)
            script = ('Add-Type -AssemblyName System.Drawing; $b = New-Object Drawing.Bitmap %d, %d; $g = [Drawing.Graphics]::FromImage($b); '
                      '$h = $g.GetHdc(); Add-Type -Name W -Namespace N -MemberDefinition \'[DllImport("user32.dll")] public static extern '
                      'bool PrintWindow(IntPtr w, IntPtr d, uint f);\'; [void][N.W]::PrintWindow([IntPtr]%d, $h, 2); $g.ReleaseHdc($h); '
                      '$b.Save($env:PICTURE)') % (w, h, window)
            subprocess.run(['powershell', '-NoProfile', '-Command', script], timeout=60, check=True,
                           env=dict(os.environ, PICTURE=str(Path(PICTURES) / (picture + '.png'))))
        return window

    def close(self, p, window):
        user32.PostMessageW(wintypes.HWND(window), 0x0010, 0, 0)   # (WM_CLOSE)
        self.assertEqual(p.wait(30), 0)

    def test_first_start_shows_the_folder_choice(self):
        p = self.start(self.put(self.dir / 'Downloads'))
        self.close(p, self.window(p.pid, 'windows-first-start'))

    def test_opens_the_install_already_on_this_pc_and_only_once(self):
        root = self.project()
        self.remember(root)
        exe = self.put(self.dir / 'Downloads')
        p = self.start(exe)
        window = self.window(p.pid, 'windows-setup')
        # (opening a folder writes the default lobby's line there: it is the remembered install that opened)
        self.wait('the install opened', 10, lambda: any(root.rglob('online_server.txt')))
        second = self.start(exe)
        self.assertEqual(second.wait(30), 0)
        self.assertIsNone(p.poll())
        self.close(p, window)

    def test_waits_for_the_launcher_it_takes_over_from(self):
        root = self.project()
        exe = self.put(root, 'OpenSmash.exe')
        before = root / 'OpenSmash.exe.old'   # (what a self-update leaves: gone once the new launcher has shown its first page, not before)
        before.write_text('the launcher of before')
        held = kernel32.CreateMutexW(None, True, INSTANCE)
        try:
            p = self.start(exe, '--updated')
            time.sleep(4)
            self.assertIsNone(p.poll())
            self.assertEqual(windows_of(p.pid), [])
        finally:
            kernel32.ReleaseMutex(held)
            kernel32.CloseHandle(held)
        seen = []   # (whether the old one was there at each look before the window)
        while not windows_of(p.pid) and len(seen) < 600:
            seen.append(before.exists())
            time.sleep(0.1)
        window = self.window(p.pid, 'windows-as-opensmash-exe')
        self.assertTrue(all(seen), seen)
        self.wait('the old launcher cleared away', 20, lambda: not before.exists())
        self.close(p, window)

    def test_play_starts_the_game_without_a_window(self):
        # (a player who answered the message about direct rooms: before the answer the window opens, the next test)
        root = self.project(built=True)
        (root / 'online_rooms_relay.txt').write_text('on\n')   # (an install without config/version.ini keeps its settings in its folder)
        p = self.start(self.put(root, 'OpenSmash.exe'), '--play', PYTHONHOME=sys.base_prefix)
        seen = []
        end = time.time() + 60
        while p.poll() is None and time.time() < end:
            seen += windows_of(p.pid)
            time.sleep(0.05)
        self.assertEqual(p.returncode, 0, self.said(root))
        self.assertEqual(seen, [])
        self.assertIn("made-up game ['--status', '30', '--online']", (root / 'build' / 'play.log').read_text())   # (as OpenSmash.exe names it: MainWindow.Play.cs GameLog)

    def test_play_asks_about_direct_rooms_before_the_first_game(self):
        # (the same install as in the test above but for the answer; what the window then asks: tests/desktop NewPlayerChecks.cs)
        root = self.project(built=True)
        p = self.start(self.put(root, 'OpenSmash.exe'), '--play', PYTHONHOME=sys.base_prefix)
        self.window(p.pid, 'windows-play-asks-first')
        time.sleep(5)
        self.assertIsNone(p.poll())
        self.assertFalse((root / 'build' / 'play.log').exists(), 'the game started before the answer')

    @unittest.skipUnless(OLD.exists(), 'needs OpenSmash.exe too (dotnet publish OpenSmash.Launcher into bin/publish)')
    def test_opensmash_exe_updates_itself_to_it(self):
        # a release whose OpenSmash.exe is the shared launcher: today's OpenSmash.exe takes it by its own updater
        self.update_to(EXE, 'windows-after-opensmash-exe-update')

    @unittest.skipUnless(OLD.exists() and NEXT.exists(), 'needs two versions of OpenSmash.exe')
    def test_opensmash_exe_updates_itself_to_its_own_next_version(self):
        # the same update as releases do it today, to compare with
        self.update_to(NEXT, 'windows-after-winforms-update')

    def update_to(self, program, picture):
        root = self.project(built=True)
        release = self.dir / 'release'
        release.mkdir()
        new = Path(shutil.copy2(program, release / 'OpenSmash.exe'))
        digest = hashlib.sha256(new.read_bytes()).hexdigest()
        (release / 'opensmash-release.json').write_text(json.dumps({
            'schema': 1, 'version': '99.0.0', 'commit': COMMIT, 'channel': 'stable',
            'launcher': {'windows-x64': {'file': 'OpenSmash.exe', 'sha256': digest}}, 'runtime': {}}))
        exe = root / 'OpenSmash.exe'
        shutil.copy2(OLD, exe)
        # (the error handling on, as on a player's PC, and this folder's reports off: nothing is sent)
        (root / 'config').mkdir()
        (root / 'config' / 'setup_reports.txt').write_text('off\n')
        # (another file under that name, asked without opening it: one that is being read here cannot be renamed, and the launcher
        # was refused by this test. Its content is compared at the end)

        def number():
            try:
                return exe.stat().st_ino
            except FileNotFoundError:
                return None
        before, was = time.time(), number()
        old = self.start(exe, OPENSMASH_RELEASE_DIR=str(release), OPENSMASH_SETUP_REPORTS='1')
        try:
            self.wait('the new launcher in place', 90, lambda: number() not in (None, was))
        except AssertionError as e:
            self.fail(f'{e}; in the folder: {sorted((f.name, f.stat().st_size) for f in root.glob("OpenSmash*"))}{self.said(root)}')
        print(f'the new launcher in place after {time.time() - before:.1f} s', file=sys.stderr)
        # Its exit code is not checked: OpenSmash.exe ends with an unhandled .NET error (0xE0434352) here on GitHub's
        # Windows runner, for its own next version just as for the shared launcher. What counts is that it ends.
        code = old.wait(60)
        print('the old launcher ended with', hex(code), self.said(root), file=sys.stderr)
        pid = self.wait('the new launcher started', 60, lambda: processes(exe))[0]
        self.started.append(pid)
        self.window(pid, picture)
        self.assertEqual(hashlib.sha256(exe.read_bytes()).hexdigest(), digest)


if __name__ == '__main__':
    unittest.main()
