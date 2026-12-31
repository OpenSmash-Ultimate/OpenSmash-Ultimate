"""tools/certs.py: macOS's certificates for a Python that has none of its own - in the installer, and in the downloads of
plugins and mods the launcher starts later, which stopped with CERTIFICATE_VERIFY_FAILED. No Mac needed."""
from pathlib import Path
import os
import ssl
import sys
import tempfile
import types
import unittest
from unittest import mock

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import certs  # noqa: E402
import mods  # noqa: E402
import os_mods  # noqa: E402
import std_plugins  # noqa: E402

NOWHERE = ssl.DefaultVerifyPaths('/no/cert.pem', '/no/certs', 'SSL_CERT_FILE', '/no/cert.pem', 'SSL_CERT_DIR', '/no/certs')


class CertificateTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix='certs-test-')
        self.addCleanup(temp.cleanup)
        self.pem = os.path.join(temp.name, 'deps', 'roots.pem')
        self.answer = types.SimpleNamespace(returncode=0, stdout='-----BEGIN CERTIFICATE-----\n')
        self.asked = []
        env = {k: v for k, v in os.environ.items() if k != 'SSL_CERT_FILE'}
        for patch in (mock.patch.dict(os.environ, env, clear=True), mock.patch.object(certs.sys, 'platform', 'darwin'),
                      mock.patch.object(ssl, 'get_default_verify_paths', lambda: NOWHERE),
                      mock.patch.object(certs.subprocess, 'run', lambda command, **_kw: self.asked.append(command) or self.answer)):
            patch.start()
            self.addCleanup(patch.stop)

    def test_macos_own_when_python_has_none(self):
        certs.use_system(self.pem)
        self.assertEqual(os.environ.get('SSL_CERT_FILE'), self.pem)
        self.assertIn('BEGIN CERTIFICATE', Path(self.pem).read_text())
        certs.use_system(self.pem)
        self.assertEqual(len(self.asked), 1)   # (once a run)

    def test_the_last_list_when_macos_gives_none(self):
        self.answer.returncode = 1
        certs.use_system(self.pem)
        self.assertNotIn('SSL_CERT_FILE', os.environ)
        os.makedirs(os.path.dirname(self.pem))
        Path(self.pem).write_text('kept')
        certs.use_system(self.pem)
        self.assertEqual((os.environ.get('SSL_CERT_FILE'), Path(self.pem).read_text()), (self.pem, 'kept'))

    def test_left_alone(self):
        with mock.patch.dict(os.environ, {'SSL_CERT_FILE': '/mine.pem'}):
            certs.use_system(self.pem)
            self.assertEqual(os.environ['SSL_CERT_FILE'], '/mine.pem')
        for system in ('win32', 'linux'):
            with mock.patch.object(certs.sys, 'platform', system):
                certs.use_system(self.pem)
        self.assertEqual((self.asked, os.environ.get('SSL_CERT_FILE')), ([], None))

    def test_the_downloads_ask_for_them(self):
        for download in (lambda: std_plugins.download('https://x/'), lambda: mods.gamebanana_get('/x')):
            with mock.patch.object(certs, 'use_system') as used, mock.patch('urllib.request.urlopen', side_effect=OSError('no network here')):
                self.assertRaises(OSError, download)
            used.assert_called_once_with()

    def test_a_mods_picture_asks_for_them(self):
        with tempfile.TemporaryDirectory() as kept, mock.patch.object(certs, 'use_system') as used, \
                mock.patch.object(os_mods, '_no_answer', False), mock.patch('urllib.request.urlopen', side_effect=OSError('no network here')):
            self.assertEqual(os_mods.url_thumb('https://x/p.png', kept, 'a'), '')
            self.assertEqual(os_mods.url_thumb('https://x/q.png', kept, 'b', fetch=False), '')
        used.assert_called_once_with()   # (not when nothing is fetched)


if __name__ == '__main__':
    unittest.main()
