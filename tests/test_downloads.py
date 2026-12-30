"""Downloads of the setup against a local server: a slow line is shown as it comes, a connection that stands still or is
cut is given up for a new one and that is said, and at the end the message is clear. Nothing from the internet."""
import hashlib
import http.server
import os
import re
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path[:0] = [str(ROOT / 'tools'), str(ROOT / 'tools/linux')]
import install_linux as il  # noqa: E402
import msvc_deps  # noqa: E402

PS = Path(os.environ.get('SystemRoot', r'C:\Windows')) / 'System32/WindowsPowerShell/v1.0/powershell.exe'
BODY = bytes(range(256)) * 4096   # 1 MB


class Server:
    """how each request in turn is answered: ok, bare (no length named), slow (a piece every 0.2 s), stuck (half, then
    nothing), mute (not even an answer), cut (half, then closed), or an HTTP code; the last one again for every later one"""
    def __init__(self, *ways):
        self.ways, self.asked, self.over = list(ways), 0, threading.Event()
        outer = self

        class Handler(http.server.BaseHTTPRequestHandler):
            def log_message(self, *a):
                pass

            def do_GET(self):
                way = outer.ways[min(outer.asked, len(outer.ways) - 1)]
                outer.asked += 1
                if way == 'mute':
                    return outer.over.wait(30)
                if isinstance(way, int):
                    return self.send_error(way)
                self.send_response(200)
                if way != 'bare' and way != 'slow':
                    self.send_header('Content-Length', str(len(BODY)))
                self.end_headers()
                try:
                    if way == 'slow':
                        for i in range(0, len(BODY), len(BODY) // 16):
                            self.wfile.write(BODY[i:i + len(BODY) // 16])
                            outer.over.wait(0.2)   # (time.sleep is stood in for in some tests)
                    else:
                        self.wfile.write(BODY if way in ('ok', 'bare') else BODY[:len(BODY) // 2])
                    if way == 'stuck':
                        self.wfile.flush()
                        outer.over.wait(30)
                except OSError:
                    pass
        self.http = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Handler)
        self.http.daemon_threads = True
        self.url = f'http://127.0.0.1:{self.http.server_port}/f.zip'
        threading.Thread(target=self.http.serve_forever, daemon=True).start()

    def close(self):
        self.over.set()
        self.http.shutdown()
        self.http.server_close()


class Base(unittest.TestCase):
    def setUp(self):
        d = tempfile.TemporaryDirectory(prefix='opensmash [dl] ')   # (#757: a folder with [ ])
        self.addCleanup(d.cleanup)
        self.dest = Path(d.name, 'deps', 'f.zip')

    def server(self, *ways):
        s = Server(*ways)
        self.addCleanup(s.close)
        return s


@unittest.skipUnless(PS.exists(), 'Windows PowerShell only')
class InstallerDownload(Base):
    def run_it(self, server, stall=2):
        command = (f". '{ROOT / 'tools/install_opensmash.ps1'}'; $DownloadSaySeconds = 1; $DownloadStallSeconds = {stall}; $DownloadPauseSeconds = 0; "
                   f"try {{ Invoke-Download '{server.url}' '{self.dest}' 'OpenSmash abc1234'; 'DONE' }} catch {{ 'STOPPED: ' + $_.Exception.Message }}")
        t = time.monotonic()
        r = subprocess.run([str(PS), '-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', command], capture_output=True, text=True, timeout=60)
        self.took = time.monotonic() - t
        return r.stdout + r.stderr

    def whole(self, out):
        self.assertIn('DONE', out)
        self.assertEqual(self.dest.read_bytes(), BODY)
        self.assertFalse(Path(str(self.dest) + '.partial').exists())

    def test_whole_with_and_without_a_length(self):
        for way in ('ok', 'bare'):
            out = self.run_it(self.server(way))
            self.whole(out)
            self.assertNotIn('trying again', out)

    def test_slow_line_is_shown(self):
        s = self.server('slow')
        out = self.run_it(s)
        self.whole(out)
        self.assertGreaterEqual(len(re.findall(r'OpenSmash abc1234: 0[.,]\d MB so far, [\d.,\s]+ KB/s', out)), 2, out)
        self.assertEqual(s.asked, 1)

    def test_standstill_is_said_and_tried_again(self):
        for way in ('stuck', 'mute'):
            s = self.server(way, 'ok')
            out = self.run_it(s, stall=5)   # (the line that says it comes once a second: a busy PC has five chances, not two)
            self.whole(out)
            self.assertIn('nothing new for', out)
            self.assertIn('OpenSmash abc1234: nothing came for 5 s; trying again over a new connection (2 of 3)', out)
            self.assertEqual(s.asked, 2)

    def test_always_stuck_ends_with_a_clear_message(self):
        s = self.server('stuck')
        out = ' '.join(self.run_it(s, stall=1).split())
        self.assertIn('STOPPED: OpenSmash abc1234 could not be downloaded after 3 tries: nothing came for 1 s. Check the internet connection', out)
        self.assertEqual(s.asked, 3)
        self.assertLess(self.took, 20)
        self.assertFalse(self.dest.exists())

    def test_small_answers_are_not_waited_for_without_end(self):
        for ask in ('Get-Json', 'Get-Text'):
            s = self.server('mute')
            command = f". '{ROOT / 'tools/install_opensmash.ps1'}'; $DownloadStallSeconds = 2; try {{ {ask} '{s.url}' }} catch {{ 'STOPPED' }}"
            t = time.monotonic()
            r = subprocess.run([str(PS), '-NoProfile', '-ExecutionPolicy', 'Bypass', '-Command', command], capture_output=True, text=True, timeout=25)
            self.assertIn('STOPPED', r.stdout + r.stderr)
            self.assertLess(time.monotonic() - t, 20)

    def test_cut_and_server_errors_again_not_found_once(self):
        s = self.server('cut', 503, 'ok')
        self.whole(self.run_it(s))
        self.assertEqual(s.asked, 3)
        self.dest.unlink()
        s = self.server(404)
        self.assertIn('could not be downloaded: the server answered HTTP 404', self.run_it(s))
        self.assertEqual(s.asked, 1)


class LinuxMacDownload(Base):
    def run_it(self, server, **more):
        lines = []
        with mock.patch.object(il, 'info', lines.append), mock.patch.object(il, 'STALL', 1), mock.patch.object(il, 'PAUSE', 0):
            try:
                il.download(server.url, str(self.dest), 'OpenSmash abc1234', **more)
            except il.Stop as e:
                lines.append('STOPPED: ' + str(e))
        return '\n'.join(lines)

    def test_stuck_mute_and_cut_are_tried_again(self):
        for way, why in (('stuck', 'nothing came for 1 s'), ('mute', 'nothing came for 1 s'), ('cut', 'the connection ended early')):
            s = self.server(way, 'ok')
            out = self.run_it(s, sha256=hashlib.sha256(BODY).hexdigest())
            self.assertEqual(self.dest.read_bytes(), BODY, out)
            self.assertIn(why, out)
            self.assertIn('trying again over a new connection (2 of 3)', out)
            self.assertEqual(s.asked, 2)

    def test_end_message_and_no_second_try_of_a_missing_file(self):
        s = self.server('stuck')
        self.assertIn(f'STOPPED: Could not download OpenSmash abc1234 from {s.url} (nothing came for 1 s)', self.run_it(s))
        self.assertEqual(s.asked, 3)
        s = self.server(404)
        self.assertIn('404', self.run_it(s))
        self.assertEqual(s.asked, 1)

    def test_a_wrong_file_is_still_refused(self):
        s = self.server('ok')
        self.assertIn('does not match its SHA-256', self.run_it(s, sha256='0' * 64))
        self.assertEqual((s.asked, self.dest.exists()), (1, False))


class CompilerDownload(Base):
    def run_it(self, server, curl=False, say=10):
        lines = []
        with mock.patch.object(msvc_deps, 'log', lines.append), mock.patch.object(msvc_deps, 'STALL', 1), \
                mock.patch.object(msvc_deps, 'SAY', say), mock.patch.object(msvc_deps.time, 'sleep'), \
                mock.patch.object(msvc_deps, '_through_curl', [True] if curl else []):
            p = msvc_deps.Progress('LLVM', 100 * len(BODY))
            try:
                got = msvc_deps.download(server.url, str(self.dest), hashlib.sha256(BODY).hexdigest(), progress=p)
                self.assertEqual((got, p.done, self.dest.read_bytes() == BODY), (len(BODY), len(BODY), True))
            except msvc_deps.Failed as e:
                lines.append('FAILED ' + str(e))
                self.assertEqual(p.done, 0)
        return '\n'.join(lines)

    def test_slow_is_shown_and_stuck_tried_again(self):
        self.assertRegex(self.run_it(self.server('slow'), say=0.5), r'LLVM: 0\.\d of 105 MB')
        s = self.server('stuck', 'ok')
        self.dest.unlink()
        self.assertIn('f.zip: nothing came for 1 s; trying again (2 of 3)', self.run_it(s))
        self.dest.unlink()
        self.assertIn('nothing came for 1 s. Check the internet connection', self.run_it(self.server('stuck')))

    @unittest.skipUnless(msvc_deps.curl(), 'no curl here')
    def test_through_curl(self):
        self.assertRegex(self.run_it(self.server('slow'), curl=True, say=0.5), r'LLVM: \d\.\d of 105 MB')
        self.dest.unlink()
        s = self.server('stuck', 'ok')
        self.run_it(s, curl=True)
        self.assertEqual(self.dest.read_bytes(), BODY)
        self.assertEqual(s.asked, 2)


if __name__ == '__main__':
    unittest.main()
