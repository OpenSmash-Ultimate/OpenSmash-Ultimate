"""tools/modcache.py replace_file: a file held open for a moment (an antivirus, the indexer) is replaced once it is let go."""
from pathlib import Path
import os
import sys
import tempfile
import threading
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent.parent / 'tools'))
import modcache  # noqa: E402


class ReplaceFileTests(unittest.TestCase):
    def test_plain(self):
        with tempfile.TemporaryDirectory() as d:
            p = os.path.join(d, 'g.c')
            modcache.replace_file(p, 'one')
            modcache.replace_file(p, 'two')
            with open(p) as f:
                self.assertEqual(f.read(), 'two')
            self.assertFalse(os.path.exists(p + '.tmp'))

    @unittest.skipUnless(os.name == 'nt', 'a file held open blocks a rename only on Windows')
    def test_held_for_a_moment(self):
        with tempfile.TemporaryDirectory() as d:
            p = os.path.join(d, 'g.c')
            modcache.replace_file(p, 'old')
            held = open(p)
            threading.Timer(0.4, held.close).start()
            modcache.replace_file(p, 'new')
            with open(p) as f:
                self.assertEqual(f.read(), 'new')


if __name__ == '__main__':
    unittest.main()
