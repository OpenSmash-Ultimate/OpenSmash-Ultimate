"""tools/romfs_hash.py (macOS and Linux): the same digests as tools/update.py's own reading, on made-up images whose pieces, encrypted regions
and ends fall anywhere."""
import os
import random
import sys
import tempfile
import unittest
from unittest import mock

sys.path.insert(0, os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'tools'))
import nca  # noqa: E402
import update  # noqa: E402

BLOCK = 0x4000


@unittest.skipIf(sys.platform == 'win32', 'for macOS and Linux')
class RomfsHashTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.temp, self.r = temp.name, random.Random(3)

    def file(self, name, size):
        path = os.path.join(self.temp, name)
        with open(path, 'wb') as f:
            f.write(self.r.randbytes(size))
        return path

    def same(self, cfg, size):
        blocks = -(-size // BLOCK)
        for first, count in ((0, blocks), (blocks // 3, blocks // 2), (max(0, blocks - 3), 3)):
            ours = update.hash_blocks(cfg, BLOCK, first, count)
            with mock.patch.object(sys, 'platform', 'win32'):
                theirs = update.hash_blocks(cfg, BLOCK, first, count)
            self.assertEqual(len(ours), 32 * count)
            self.assertEqual(ours, theirs)

    def config(self, *lines):
        cfg = os.path.join(self.temp, 'romfs.cfg')
        with open(cfg, 'w') as f:
            f.write('\n'.join(map(str, lines)) + '\n')
        return cfg

    def test_one_file(self):
        path = self.file('a', 9_000_123)
        cfg = self.config(path, 0x1230)
        self.same(cfg, 9_000_123 - 0x1230)
        nca.add_crypt(cfg, path, 0x5010, 7_000_000, 0x200, bytes(range(16)), bytes(8))
        self.same(cfg, 9_000_123 - 0x1230)

    def test_layers(self):
        for turn in range(12):
            with self.subTest(turn):
                sizes = [self.r.randrange(5_000_000, 12_000_000) for _ in range(2)]
                paths = [self.file(f'{turn}{i}', n) for i, n in enumerate(sizes)]
                size, at, entries = self.r.randrange(6_000_000, 20_000_000), 0, []
                while at < size:
                    n = self.r.choice((self.r.randrange(1, 60_000), self.r.randrange(1, 5_000_000), BLOCK))
                    src = self.r.choice((0, 0, 1, 1, nca.LAYER_ZERO))
                    entries.append((at, src, 0 if src == nca.LAYER_ZERO else self.r.randrange(0, sizes[src] - n)))
                    at += n
                layers = os.path.join(self.temp, 'layers')
                nca.write_layers(layers, size, entries)
                cfg = self.config('layered', layers, *paths)
                base = 0x200 * self.r.randrange(4)
                # (a counter that wraps in the region, and a region that begins anywhere)
                nca.add_crypt(cfg, paths[0], base + self.r.randrange(100_000), sizes[0] - self.r.randrange(100_000), base, os.urandom(16), os.urandom(8))
                self.same(cfg, size)


if __name__ == '__main__':
    unittest.main()
