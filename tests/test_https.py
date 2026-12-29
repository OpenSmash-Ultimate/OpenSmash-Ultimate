"""tools/https.py: a certificate Python refuses is asked for again through curl, for every download of the plugins, mods and
HDR; what the player reads when that fails too. A server on this PC; nothing from the internet."""
import http.server
import io
import ssl
import sys
import tempfile
import threading
import unittest
import urllib.error
import urllib.request
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'tools'))
import hdr  # noqa: E402
import https  # noqa: E402
import mods  # noqa: E402
import msvc_deps  # noqa: E402
import os_mods  # noqa: E402
import std_plugins  # noqa: E402

BODY = bytes(range(256)) * 8192   # 2 MB
OVER = urllib.error.URLError(ssl.SSLCertVerificationError(1, '[SSL: CERTIFICATE_VERIFY_FAILED] certificate verify failed: certificate has expired (_ssl.c:1081)'))


class Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a):
        pass

    def do_GET(self):
        self.server.asked.append((self.path, {k.lower(): v for k, v in self.headers.items()}))   # (urllib writes User-agent)
        if self.path == '/moved':
            self.send_response(302)
            self.send_header('Location', '/files/a%20mod.zip')
            self.send_header('Content-Length', '0')
            return self.end_headers()
        if self.path == '/gone':
            return self.send_error(404)
        first = int((self.headers.get('Range') or 'bytes=0-')[6:-1])
        self.send_response(206 if first else 200)
        self.send_header('Content-Length', str(len(BODY) - first))
        self.end_headers()
        self.wfile.write(BODY[first:len(BODY) // 2 if self.path == '/cut' else None])


@unittest.skipUnless(msvc_deps.curl(), 'no curl here')
class ThroughCurl(unittest.TestCase):
    def setUp(self):
        self.server = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Handler)
        self.server.asked = []
        threading.Thread(target=self.server.serve_forever, daemon=True).start()
        self.addCleanup(self.server.server_close)
        self.addCleanup(self.server.shutdown)
        self.at = f'http://127.0.0.1:{self.server.server_port}'
        refused = mock.patch('urllib.request.urlopen', side_effect=OVER)
        refused.start()
        self.addCleanup(refused.stop)

    def test_the_file_its_headers_and_where_it_was(self):
        req = urllib.request.Request(self.at + '/moved', headers={'User-Agent': 'OpenSmash', 'Authorization': 'secret'})
        with https.open_url(req, 10) as r:
            self.assertEqual((r.status, r.headers.get('Content-Length'), r.url), (200, str(len(BODY)), self.at + '/files/a%20mod.zip'))
            got = b''
            while chunk := r.read(1 << 20):
                got += chunk
        self.assertTrue(got == BODY)
        self.assertEqual([h.get('user-agent') for _path, h in self.server.asked], ['OpenSmash'] * 2)
        self.assertNotIn('authorization', self.server.asked[0][1])

    def test_the_rest_of_a_file(self):
        with https.open_url(urllib.request.Request(self.at + '/x', headers={'Range': 'bytes=1000-'}), 10) as r:
            self.assertEqual(r.status, 206)
            self.assertTrue(r.read() == BODY[1000:])

    def test_an_answer_that_is_no_file(self):
        with self.assertRaises(urllib.error.HTTPError) as e:
            https.open_url(self.at + '/gone', 10)
        self.assertEqual(e.exception.code, 404)

    def test_half_a_file_is_an_error(self):
        with self.assertRaises(https.Refused), https.open_url(self.at + '/cut', 10) as r:
            r.read()

    def test_every_download_uses_it(self):
        self.assertTrue(std_plugins.download(self.at + '/p.nro') == BODY)
        with mock.patch.object(mods, 'GAMEBANANA', self.at), self.assertRaises(ValueError):   # (the answer came: it is no JSON)
            mods.gamebanana_get('/x')
        import hashlib
        with tempfile.TemporaryDirectory() as folder:
            target = Path(folder, 'x.bin')
            target.write_bytes(BODY[:5000])
            hdr.fetch_asset({'url': self.at + '/x', 'size': len(BODY), 'sha256': hashlib.sha256(BODY).hexdigest()}, str(target), None, lambda s: None, zip_only=False)
            self.assertTrue(target.read_bytes() == BODY)
            self.assertEqual(self.server.asked[-1][1].get('range'), 'bytes=5000-')

    def test_another_failure_is_not_asked_again(self):
        with mock.patch('urllib.request.urlopen', side_effect=OSError('timed out')), self.assertRaisesRegex(OSError, 'timed out'):
            https.open_url(self.at + '/x', 10)
        self.assertEqual(self.server.asked, [])


class Said(unittest.TestCase):
    """curl fails too: a stand-in for it, as each reason is said by Windows' curl.exe and by the others"""
    def said(self, stderr):
        ended = mock.Mock(stdout=io.BytesIO(), stderr=io.BytesIO(stderr), wait=lambda: 60, poll=lambda: 60)
        with mock.patch('urllib.request.urlopen', side_effect=OVER), mock.patch.object(msvc_deps, 'curl', lambda: 'curl'), \
                mock.patch('subprocess.Popen', return_value=ended) as ran, self.assertRaises(https.Refused) as e:
            https.open_url('https://gamebanana.com/dl/1', 10)
        command = ran.call_args[0][0]
        self.assertEqual(command[:2], ['curl', '-q'])
        self.assertFalse({'-k', '--insecure', '--ssl-no-revoke'} & set(command))
        return str(e.exception)

    def test_the_date_only_when_curl_says_so_too(self):
        date = "gamebanana.com: Check your PC's date and time."
        self.assertEqual(self.said(b'curl: (60) schannel: SEC_E_CERT_EXPIRED (0x80090328) - The received certificate has expired.\r\n'), date)
        self.assertEqual(self.said(b'curl: (60) SSL certificate problem: certificate is not yet valid\n'), date)

    def test_anything_else_is_the_connection(self):
        said = self.said(b'curl: (6) Could not resolve host: gamebanana.com\r\n')
        self.assertEqual(said, 'gamebanana.com (curl: (6) Could not resolve host: gamebanana.com): Check your internet connection, then try again.')

    def test_the_plugins_say_it_in_words(self):
        for error, words in ((https.Refused("gamebanana.com: Check your PC's date and time."), "gamebanana.com: Check your PC's date and time."),
                             (urllib.error.URLError('no route'), 'libone_slot_eff.nro (no route): Check your internet connection, then try again.')):
            with tempfile.TemporaryDirectory() as root, mock.patch.object(std_plugins, 'fetch', side_effect=error), \
                    self.assertRaises(mods.Error) as e:
                os_mods.fetch_plugins(mods.Tree(root), False, lambda s: None)
            self.assertEqual(str(e.exception), words)


if __name__ == '__main__':
    unittest.main()
