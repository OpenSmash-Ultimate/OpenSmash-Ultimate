"""The published shared launcher on an install that OpenSmash.exe (the Windows launcher) made and used, for real on a Windows
desktop: both open it in turn and neither loses the other's settings, the shared launcher updates it to a newer release by
itself (the installer's own update step, from a stand-in of GitHub on this PC), and OpenSmash.exe opens it again after that.
Then the way every player gets it: a release whose OpenSmash.exe is the shared launcher, taken by the earlier OpenSmash.exe and
by the shared launcher itself, which replaces its own file, starts again and goes on with the update.

Made-up folders only. The installer's addresses are changed to the stand-in's and its last step, the game's build, is left out
(it needs the game's files); its Python step is the real one and downloads Python. Pictures of the windows go to
OPENSMASH_TEST_SCREENSHOT's folder, and into the log with OPENSMASH_TEST_LOG_PICTURES=1. Skipped off Windows and without both
programs (tools/publish_avalonia.py --rid win-x64; dotnet publish OpenSmash.Launcher -p:Version=99.0.0 -o dist/old-launcher). The
release's needs two more: publish_avalonia.py with --version 99.0.0 --output-root dist/next, and OpenSmash.Launcher without a
version into dist/older-launcher. The one of a launcher outside the game's folder needs, beside dist/next, launchers of a version
above 0.0.0 and below 99.0.0 in dist/outside, each an .exe: a public one from 0.6.4 on, or this one published with such a number."""
import base64
import ctypes
import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import tempfile
import threading
import time
import unittest
import zipfile

ROOT = Path(__file__).resolve().parents[1]
WINDOWS = os.name == 'nt'
NEW = ROOT / 'dist' / 'avalonia' / 'win-x64' / 'OpenSmash.Avalonia.exe'
OLD = ROOT / 'dist' / 'old-launcher' / 'OpenSmash.exe'
NEXT = ROOT / 'dist' / 'next' / 'win-x64' / 'OpenSmash.Avalonia.exe'
OLDER = ROOT / 'dist' / 'older-launcher' / 'OpenSmash.exe'
OUTSIDE = sorted((ROOT / 'dist' / 'outside').glob('*.exe'))
REPO = 'OpenSmash-Ultimate/OpenSmash-Ultimate'
BEFORE, AFTER, TAG = 'a' * 40, 'b' * 40, 'v99.0.0'

# what a player has: written by OpenSmash.exe, some of it only its own (theme_preset, window_w, telemetry)
SETTINGS = {
    'config/version.ini': 'version = 1',
    'config/display.ini': '; my notes\r\nwindow = borderless\r\nwidth = 1920\r\nheight = 1080\r\nrenderer = vulkan\r\nrenderer_menu = vulkan\r\nvolume = 60\r\n',
    'config/controllers.ini': '[general]\nkeyboard_player = 2\nbackground = 0\n',
    'config/launcher.ini': '[opensmash]\ncode = friends\nserver = 10.0.0.2:39420\njoin_code = 0123456789\nupnp_warn = off\ntheme_preset = violet\nwindow_w = 1200\n',
    'config/online_server.txt': '10.0.0.2:39420\n',
    'config/complete_save.txt': 'off\n',
    'config/telemetry.txt': 'off\n',
    'config/setup_reports.txt': 'off\n',
}
KEPT = {'save/system_data.bin': 'a save', 'mods/A skin/fighter/mario/a.nutexb': 'a mod', 'build/ssbu.exe': 'a game'}

if WINDOWS:
    from ctypes import wintypes
    user32 = ctypes.WinDLL('user32', use_last_error=True)
    user32.SetProcessDpiAwarenessContext.argtypes = (ctypes.c_void_p,)
    user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    CALLBACK = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)


def windows_of(pid):
    """the visible top-level windows of a process, the largest first"""
    found = []

    def visit(window, _):
        owner = wintypes.DWORD()
        user32.GetWindowThreadProcessId(window, ctypes.byref(owner))
        if owner.value == pid and user32.IsWindowVisible(window):
            rect = wintypes.RECT()
            user32.GetWindowRect(window, ctypes.byref(rect))
            if rect.right - rect.left > 200:
                found.append(((rect.right - rect.left) * (rect.bottom - rect.top), window))
        return True
    user32.EnumWindows(CALLBACK(visit), 0)
    return [window for _, window in sorted(found, reverse=True)]


class Running:
    """a program that this test did not start itself, asked as subprocess.Popen is"""
    def __init__(self, pid):
        kernel32 = ctypes.WinDLL('kernel32', use_last_error=True)
        kernel32.OpenProcess.restype = wintypes.HANDLE
        kernel32.GetExitCodeProcess.argtypes = (wintypes.HANDLE, ctypes.POINTER(wintypes.DWORD))
        self.pid, self.returncode, self.ask = pid, None, kernel32.GetExitCodeProcess
        self.handle = kernel32.OpenProcess(0x1000, False, pid)   # (PROCESS_QUERY_LIMITED_INFORMATION; the handle keeps the exit code)

    def poll(self):
        code = wintypes.DWORD()
        if self.ask(self.handle, ctypes.byref(code)) and code.value != 259:   # (STILL_ACTIVE)
            self.returncode = code.value
        return self.returncode


def running(path):
    """the ids of the processes that run this program file"""
    script = "Get-CimInstance Win32_Process -Filter \"Name = '%s'\" | ForEach-Object { \"$($_.ProcessId)|$($_.ExecutablePath)\" }" % path.name
    out = subprocess.run(['powershell', '-NoProfile', '-Command', '[Console]::OutputEncoding = [Text.Encoding]::UTF8; ' + script],
                         capture_output=True, text=True, encoding='utf-8', timeout=60).stdout
    return [int(pid) for pid, _, exe in (line.partition('|') for line in out.splitlines()) if exe and Path(exe) == path]


class GitHub(BaseHTTPRequestHandler):
    """GitHub's answers about one newer release, as the launcher and the installer ask for them"""
    files, old_files, old_lobby, zip = {}, [], '', b''

    def log_message(self, *_):
        pass

    def do_HEAD(self):
        self.do_GET()

    def do_GET(self):
        path = self.path.partition('?')[0]
        base = f'http://127.0.0.1:{self.server.server_port}'
        api, web = f'/api/repos/{REPO}', f'/web/{REPO}'
        commit = {'sha': AFTER, 'commit': {'committer': {'date': '2026-12-24T00:00:00Z'}, 'message': 'newer'}}
        body = None
        if path == api + '/releases/latest' or path == api + '/releases':
            release = {'tag_name': TAG, 'html_url': base + web, 'prerelease': False, 'draft': False, 'assets': [
                {'name': n, 'browser_download_url': f'{base}{web}/releases/download/{TAG}/{n}'} for n in self.files]}
            body = json.dumps(release if path.endswith('latest') else [release])
        elif path in (f'{api}/commits/{TAG}', f'{api}/commits/{AFTER}'):
            body = AFTER if 'sha' in self.headers.get('Accept', '') else json.dumps(commit)
        elif path.startswith(api + '/compare/'):
            ends = path.rpartition('/')[2].split('...')
            body = json.dumps({'status': 'identical' if ends[0] == ends[1] else 'ahead', 'ahead_by': 0 if ends[0] == ends[1] else 2, 'commits': [commit]})
        elif path == f'{api}/git/trees/{BEFORE}':
            body = json.dumps({'truncated': False, 'tree': [{'type': 'blob', 'path': f} for f in self.old_files]})
        elif path == f'/code/{REPO}/zip/{AFTER}':
            body = self.zip
        elif path == f'/raw/{REPO}/{BEFORE}/online_server.txt':
            body = self.old_lobby
        elif path.startswith(f'{web}/releases/download/{TAG}/'):
            body = self.files.get(path.rpartition('/')[2])
        self.server.asked.append(f'{200 if body is not None else 404} {self.path}')
        data = body.encode() if isinstance(body, str) else body or b''
        self.send_response(200 if body is not None else 404)
        self.send_header('Content-Length', str(len(data)))
        self.end_headers()
        if self.command != 'HEAD':
            self.wfile.write(data)


# WebView2 takes no WEBVIEW2_* variable from a process with administrator rights, by design since its version 150
# (MicrosoftEdge/WebView2Feedback issue 5640). GitHub's machines run with them. On your own PC run this test without them:
# the earlier launcher's mod browser otherwise writes into your own %LOCALAPPDATA%\OpenSmash\WebView2.
ELEVATED = WINDOWS and bool(ctypes.windll.shell32.IsUserAnAdmin())


@unittest.skipUnless(WINDOWS and NEW.is_file() and OLD.is_file(), 'needs Windows and both published launchers')
class OldInstallTests(unittest.TestCase):
    def setUp(self):
        self.dir = Path(tempfile.mkdtemp(prefix='opensmash old é ')).resolve()
        self.root = self.dir / 'OpenSmash'
        self.root.mkdir()
        self.server = ThreadingHTTPServer(('127.0.0.1', 0), GitHub)
        self.server.asked = []
        self.server.handle_error = lambda *_: None   # (a launcher that closes hangs up in the middle of an answer)
        threading.Thread(target=self.server.serve_forever, daemon=True).start()
        self.base = f'http://127.0.0.1:{self.server.server_port}'
        self.env = dict(os.environ, OPENSMASH_SETTINGS_DIR=str(self.dir / 'settings'), OPENSMASH_SETUP_REPORTS='0',
                        WEBVIEW2_USER_DATA_FOLDER=str(self.dir / 'webview'),   # (else the launchers' pages write into this PC's own; see ELEVATED)
                        OPENSMASH_GITHUB_API=self.base + '/api', OPENSMASH_GITHUB_WEB=self.base + '/web', OPENSMASH_SUPABASE_URL=self.base,
                        SSBU_BUILD_COMMIT_CHECK='0')   # (the made-up game does not say what it was built from)
        self.started = []

    def tearDown(self):
        for p in self.started:
            if p.poll() is None:
                subprocess.run(['taskkill', '/F', '/T', '/PID', str(p.pid)], capture_output=True)
        for pid in running(self.root / 'OpenSmash.exe'):   # (one that a launcher started: open, it keeps the next test's from opening)
            subprocess.run(['taskkill', '/F', '/T', '/PID', str(pid)], capture_output=True)
        self.server.shutdown()
        self.server.server_close()
        for _ in range(20):
            shutil.rmtree(self.dir, ignore_errors=True)
            if not self.dir.exists():
                break
            time.sleep(.25)

    def installer(self, data):
        for real, here in ((b'https://codeload.github.com/$', '/code/$'), (b'https://api.github.com/repos/$', '/api/repos/$'),
                           (b'https://raw.githubusercontent.com/$', '/raw/$'), (b'https://github.com/$RepoOwner/$RepoName/releases', '/web/$RepoOwner/$RepoName/releases')):
            self.assertIn(real, data)
            data = data.replace(real, (self.base + here).encode())
        build = b'function Invoke-UpdateGameBuild {'
        self.assertIn(build, data)
        return data.replace(build, build + b"\n    Write-Host 'the stand-in build'; return\n")

    def install(self, release=OLD):
        """a copy of this repository as an older release, used by OpenSmash.exe, and a newer release of it on the stand-in"""
        archive = subprocess.run(['git', 'archive', 'HEAD', '--', ':!tests', ':!ssbu-recomp'], cwd=ROOT, capture_output=True, check=True).stdout
        with tarfile.open(fileobj=io.BytesIO(archive)) as tar:
            tar.extractall(self.root, filter='data')
        script = self.root / 'tools' / 'install_opensmash.ps1'
        script.write_bytes(self.installer(script.read_bytes()))
        source = {f.relative_to(self.root).as_posix(): f.read_bytes() for f in self.root.rglob('*') if f.is_file()}
        self.write('tools/dropped_by_the_release.py', '# old')
        GitHub.old_files = [*source, 'tools/dropped_by_the_release.py']
        GitHub.old_lobby = source['online_server.txt'].decode()
        packed = io.BytesIO()
        with zipfile.ZipFile(packed, 'w', zipfile.ZIP_DEFLATED, compresslevel=1) as z:
            for name, data in {**source, 'README.md': b'the newer release', 'tools/release_version.txt': TAG[1:].encode(), 'tools/new_in_the_release.py': b'# new'}.items():
                z.writestr(f'OpenSmash-Ultimate-{AFTER}/{name}', data)
        GitHub.zip = packed.getvalue()
        exe = release.read_bytes()
        digest = hashlib.sha256(exe).hexdigest()
        GitHub.files = {'OpenSmash.exe': exe, 'OpenSmash.exe.sha256': f'{digest}  OpenSmash.exe', 'opensmash-release.json': json.dumps({
            'schema': 1, 'version': TAG[1:], 'commit': AFTER, 'channel': 'stable', 'launcher': {'windows-x64': {'file': 'OpenSmash.exe', 'sha256': digest}}, 'runtime': {}})}
        for name, text in {**SETTINGS, **KEPT}.items():
            self.write(name, text)
        self.commit(BEFORE)
        shutil.copy2(OLD, self.root / 'OpenSmash.exe')
        shutil.copy2(NEW, self.root / 'OpenSmash.Avalonia.exe')

    def commit(self, sha):
        self.write('tools/source_version.txt', sha + ' 2026-12-01\n')

    def write(self, name, text):
        file = self.root / name
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_bytes(text.encode())

    def wait(self, what, seconds, test):
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            got = test()
            if got:
                return got
            time.sleep(.25)
        self.picture('not-' + what.replace(' ', '-'))
        self.fail(f'{what}: not within {seconds} s\n' + self.logs())

    def logs(self):
        said = [f'\n--- {f.relative_to(self.root)}\n' + f.read_text(encoding='utf-8', errors='replace')[-3000:]
                for f in [self.root / 'install.log', *(self.root / 'build').rglob('*.log')] if f.is_file()]
        return ''.join(said) + '\n--- asked\n' + '\n'.join(self.server.asked[-40:])

    def picture(self, name):
        folder = os.environ.get('OPENSMASH_TEST_SCREENSHOT')
        if not folder:
            return
        file = Path(folder).parent / f'old-install-{name}.jpg'
        file.parent.mkdir(parents=True, exist_ok=True)
        script = ('Add-Type -AssemblyName System.Drawing, System.Windows.Forms; $s = [Windows.Forms.Screen]::PrimaryScreen.Bounds; '
                  '$b = New-Object Drawing.Bitmap $s.Width, $s.Height; [Drawing.Graphics]::FromImage($b).CopyFromScreen(0, 0, 0, 0, $b.Size); '
                  '$b.Save($env:PICTURE, [Drawing.Imaging.ImageFormat]::Jpeg)')
        subprocess.run(['powershell', '-NoProfile', '-Command', script], timeout=60, env=dict(os.environ, PICTURE=str(file)))
        if os.environ.get('OPENSMASH_TEST_LOG_PICTURES') == '1' and file.is_file():
            print('PICTURE', file.stem, base64.b64encode(file.read_bytes()).decode(), flush=True)

    def start(self, name):
        p = subprocess.Popen([str(self.root / name)], cwd=self.root, env=self.env)
        self.started.append(p)
        self.wait(name + ' opens', 60, lambda: windows_of(p.pid) or p.poll() is not None)
        self.assertIsNone(p.poll(), name + ' ended' + self.logs())
        return p

    def close(self, p, name):
        user32.PostMessageW(wintypes.HWND(windows_of(p.pid)[0]), 0x0010, 0, 0)   # (WM_CLOSE)
        self.wait(name + ' closes', 20, lambda: p.poll() is not None)
        self.assertEqual(p.returncode, 0, self.logs())

    def turn(self, name, picture, seen=lambda: None):
        """open, left open for a while, closed again: everything the player has is still there"""
        p = self.start(name)
        time.sleep(8)
        seen()
        self.picture(picture)
        self.assertIsNone(p.poll(), name + ' ended' + self.logs())
        self.close(p, name)
        self.kept(picture)

    def kept(self, when):
        for name, text in KEPT.items():
            self.assertEqual((self.root / name).read_bytes().decode(), text, f'{when}: {name}')
        for name, text in SETTINGS.items():
            now = (self.root / name).read_bytes().decode()
            if now != text:
                print(f'{when}: {name} is now {now!r}', flush=True)
            for line in text.splitlines():
                if line == 'background = 0' and 'background = 1' in now.splitlines(): continue   # (the new launcher turns it on: controllers always work in the background)
                self.assertIn(line, now.splitlines(), f'{when}: {name}')
        self.assertFalse((self.root / 'build' / 'launcher_crash.log').exists(), self.logs())

    def test_both_launchers_in_turn(self):
        self.install()
        self.commit(AFTER)   # (nothing to update: only what each does to the other's files)
        self.turn('OpenSmash.exe', '1-old', lambda: ELEVATED or self.wait('its mod browser in the made-up folder', 60, lambda: (self.dir / 'webview').is_dir()))
        self.turn('OpenSmash.Avalonia.exe', '2-new')
        self.turn('OpenSmash.exe', '3-old-again')
        self.turn('OpenSmash.Avalonia.exe', '4-new-again')

    def test_updates_the_install_and_goes_back(self):
        self.install()
        with (self.root / 'OpenSmash.exe').open('ab') as exe:
            exe.write(b'an older one')
        p = self.start('OpenSmash.Avalonia.exe')
        self.updated(p)
        self.close(p, 'OpenSmash.Avalonia.exe')
        self.kept('updated')
        self.turn('OpenSmash.exe', '7-old-after-update')
        self.turn('OpenSmash.Avalonia.exe', '8-new-after-update')
        print('asked:\n' + '\n'.join(self.server.asked))

    def answered(self, p):
        """what p may ask at the start: the update waits for no answer"""
        # (it begins before anything is asked, the shaders of the made-up game or the plugin that mods need, and brings Python;
        # a launcher from before that asked first, and Later went on)
        self.wait('Python is ready', 240, lambda: (self.root / 'deps/venv/.opensmash-ready').is_file())
        time.sleep(8)
        self.picture('5-asks')
        if p.poll() is not None:   # (outside the folder: the update is over, and it left the rest to the folder's one)
            return
        user32.SetForegroundWindow(wintypes.HWND(windows_of(p.pid)[0]))
        user32.keybd_event(0x1B, 0, 0, 0)   # (Escape: Later)
        user32.keybd_event(0x1B, 0, 2, 0)
        time.sleep(3)
        self.picture('5-updating')

    def updated(self, p):
        """p brings the install to the release by itself"""
        self.answered(p)
        self.wait('the sources are the release', 240, lambda: (self.root / 'tools/source_version.txt').read_text().startswith(AFTER) or p.poll() is not None)
        self.wait('the build after it', 420, lambda: 'the stand-in build' in self.text('build/logs/update_game_build.log') or p.poll() is not None)
        self.wait('the update ends', 60, lambda: not (self.root / 'config/update-game-build.pending').exists())
        time.sleep(6)
        self.picture('6-updated')
        self.assertIsNone(p.poll(), self.logs())
        self.assertEqual(self.text('README.md'), 'the newer release')
        self.assertTrue((self.root / 'tools/new_in_the_release.py').is_file())
        self.assertFalse((self.root / 'tools/dropped_by_the_release.py').exists())
        self.assertEqual((self.root / 'OpenSmash.exe').read_bytes(), GitHub.files['OpenSmash.exe'], "the Windows launcher is the release's")

    def takes_the_release(self, first, name):
        self.install(NEXT)
        exe = self.root / 'OpenSmash.exe'
        shutil.copy2(first, exe)
        p = self.start('OpenSmash.exe')
        self.wait("the release's launcher in place", 240, lambda: exe.is_file() and exe.stat().st_size == NEXT.stat().st_size and exe.read_bytes() == NEXT.read_bytes())
        self.wait('the one before it ends', 60, lambda: p.poll() is not None)
        print(name, 'ended with', hex(p.returncode & 0xffffffff), flush=True)
        successor = Running(self.wait('the new one runs', 60, lambda: running(exe))[0])
        self.started.append(successor)
        self.wait('the new one opens', 60, lambda: windows_of(successor.pid) or successor.poll() is not None)
        self.updated(successor)
        self.close(successor, 'OpenSmash.exe')
        self.kept(name)
        self.turn('OpenSmash.exe', name + '-again')
        return p.returncode

    @unittest.skipUnless(NEXT.is_file() and OLDER.is_file(), "needs the release's launcher and an earlier one")
    def test_the_earlier_launcher_becomes_this_one(self):
        self.takes_the_release(OLDER, '9-from-the-earlier-one')

    @unittest.skipUnless(NEXT.is_file(), "needs the release's launcher")
    def test_it_replaces_itself(self):
        self.assertEqual(self.takes_the_release(NEW, '10-from-itself'), 0)

    @unittest.skipUnless(NEXT.is_file() and OUTSIDE, "needs the release's launcher and one to lie outside the folder")
    def test_one_outside_the_folder(self):
        """the downloaded OpenSmash.exe, opened from Downloads every time: an update brings it up to date too, once it is closed"""
        for launcher in OUTSIDE:
            with self.subTest(launcher=launcher.name):
                self.outside(launcher)
            self.tearDown()
            self.setUp()

    def outside(self, launcher):
        self.install(NEXT)
        folders, downloads = self.root / 'OpenSmash.exe', self.dir / 'Downloads'
        copy = downloads / 'OpenSmash (1).exe'
        downloads.mkdir()
        (self.dir / 'settings').mkdir()
        (self.dir / 'settings' / 'project_folder.txt').write_text(str(self.root) + '\n', encoding='utf-8')
        shutil.copy2(launcher, folders)
        shutil.copy2(launcher, copy)

        def opened(exe):
            p = Running(self.wait(f'{exe.parent.name} opens', 90, lambda: [pid for pid in running(exe) if windows_of(pid)])[0])
            self.started.append(p)
            return p

        def from_downloads():
            self.started.append(subprocess.Popen([str(copy)], cwd=downloads, env=self.env))
        from_downloads()
        p = opened(copy)
        self.answered(p)
        self.wait('the build after it', 420, lambda: 'the stand-in build' in self.text('build/logs/update_game_build.log'))
        self.assertEqual(folders.read_bytes(), NEXT.read_bytes(), "the folder's is the release's")
        self.wait('the update ends', 60, lambda: not (self.root / 'config/update-game-build.pending').exists())
        time.sleep(6)
        if p.poll() is None:   # (one from before this: it stays open)
            self.assertEqual(copy.read_bytes(), launcher.read_bytes(), 'never while it runs')
            self.close(p, copy.name)
        else:                  # (it left the rest to the folder's one)
            self.assertEqual(p.returncode, 0)
            self.close(opened(folders), folders.name)
        self.wait('the one in Downloads is the release\'s', 30, lambda: copy.read_bytes() == NEXT.read_bytes())
        self.assertEqual([f.name for f in downloads.iterdir()], [copy.name])
        self.assertEqual(self.text('README.md'), 'the newer release')
        self.kept('from Downloads')
        from_downloads()
        p = opened(copy)
        time.sleep(8)
        self.picture('11-' + launcher.stem)
        self.close(p, copy.name)
        self.assertEqual((running(copy), running(folders)), ([], []))
        self.assertNotIn('stale launcher', self.text('build/launcher_update.log'))

    def text(self, name):
        file = self.root / name
        return file.read_text(encoding='utf-8', errors='replace') if file.is_file() else ''


if __name__ == '__main__':
    sys.stdout.reconfigure(encoding='utf-8')
    unittest.main()
