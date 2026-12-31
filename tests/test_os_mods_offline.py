"""os_mods.py status: the mods' list, which every start of the game waits for, is not held up by GameBanana."""
import sys
import tempfile
import unittest
import urllib.error
import urllib.request
from pathlib import Path
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'tools'))
import os_mods  # noqa: E402


class Offline(unittest.TestCase):
    def setUp(self):
        os_mods._no_answer = False
        self.addCleanup(setattr, os_mods, '_no_answer', False)

    def ask(self, error, **how):
        # (nothing is fetched where Pillow is missing, as on GitHub's machines: a stand-in, no picture is opened here)
        with tempfile.TemporaryDirectory() as cache, mock.patch.dict(sys.modules, PIL=mock.MagicMock()), \
                mock.patch.object(urllib.request, 'urlopen', side_effect=error) as asked:
            got = [os_mods.url_thumb(f'https://images.example/{i}.jpg', cache, f'mod {i}', **how) for i in range(5)]
        self.assertEqual(got, [''] * 5)
        return asked.call_count

    def test_no_connection_is_tried_once(self):
        self.assertEqual(self.ask(OSError('timed out')), 1)

    def test_one_missing_picture_does_not_stop_the_others(self):
        self.assertEqual(self.ask(urllib.error.HTTPError('https://images.example', 404, 'gone', {}, None)), 5)

    def test_no_fetch_asks_nothing(self):
        self.assertEqual(self.ask(OSError('timed out'), fetch=False), 0)


if __name__ == '__main__':
    unittest.main()
