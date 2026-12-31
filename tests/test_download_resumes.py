"""tools/https.py fetch: a download the server cuts goes on from where it was; one that cannot is said with how much came.
A server of this test's own, on 127.0.0.1."""
import hashlib
import http.server
import os
import sys
import tempfile
import threading
import unittest
import urllib.request
from unittest import mock

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'tools'))
import https  # noqa: E402
import mods  # noqa: E402

DATA = bytes(range(256)) * 4096   # (1 MiB)


class Server(http.server.BaseHTTPRequestHandler):
    cut, ranges, asked = 0.3, True, []

    def do_GET(self):
        at = self.headers.get('Range')
        Server.asked.append(at)
        start = int(at[6:-1]) if at and Server.ranges else 0
        body = DATA[start:]
        self.send_response(206 if at and Server.ranges else 200)
        self.send_header('Content-Length', str(len(body)))
        self.end_headers()
        self.wfile.write(body[:max(0, int(len(DATA) * Server.cut))] if Server.cut else body)
        self.close_connection = True

    def log_message(self, *a):
        pass


class Resumes(unittest.TestCase):
    def setUp(self):
        self.server = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Server)
        threading.Thread(target=self.server.serve_forever, daemon=True).start()
        self.addCleanup(self.server.server_close)
        self.addCleanup(self.server.shutdown)
        Server.cut, Server.ranges, Server.asked = 0.3, True, []
        sleep = mock.patch.object(https.time, 'sleep')
        sleep.start()
        self.addCleanup(sleep.stop)
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.target = os.path.join(tmp.name, 'mod.zip')

    def fetch(self):
        req = urllib.request.Request(f'http://127.0.0.1:{self.server.server_port}/mod.zip')
        seen = []
        got = https.fetch(req, 10, None, self.target, 0, lambda done, total: seen.append((done, total)))
        self.assertTrue(all(total == len(DATA) for _done, total in seen))
        with open(self.target, 'rb') as f:
            return got, f.read()

    def test_goes_on(self):
        self.assertEqual(self.fetch(), ((len(DATA), len(DATA)), DATA))
        cut = int(len(DATA) * 0.3)
        self.assertEqual(Server.asked, [None, *(f'bytes={cut * n}-' for n in (1, 2, 3))])

    def test_whole_at_once(self):
        Server.cut = 0
        self.assertEqual(self.fetch(), ((len(DATA), len(DATA)), DATA))
        self.assertEqual(Server.asked, [None])

    def test_a_server_that_only_sends_the_whole(self):
        Server.ranges = False
        (done, total), data = self.fetch()
        self.assertEqual((done, total, data), (int(len(DATA) * 0.3), len(DATA), DATA[:done]))
        self.assertLessEqual(len(Server.asked), 6)

    def test_said(self):
        Server.ranges = False
        file = {'_idRow': 7, '_sFile': 'pot.zip', '_sDownloadUrl': f'http://127.0.0.1:{self.server.server_port}/mod.zip',
                '_sMd5Checksum': hashlib.md5(DATA).hexdigest(), '_nFilesize': len(DATA)}
        with mock.patch.object(mods, 'gamebanana_get', lambda path: ({'_sName': 'Pot', '_aFiles': [file]}, None)), \
                mock.patch.object(mods, 'install', lambda tree, path, name, meta: [name]):
            with self.assertRaisesRegex(mods.Error, r'pot\.zip did not download whole \(0 of 1 MB\): Check your internet connection'):
                mods.gamebanana_install(None, 1, 7)
            Server.ranges = True
            self.assertEqual(mods.gamebanana_install(None, 1, 7), ['Pot'])
            file['_sMd5Checksum'] = '0' * 32
            with self.assertRaisesRegex(mods.Error, 'checksum differs'):
                mods.gamebanana_install(None, 1, 7)


if __name__ == '__main__':
    unittest.main()
