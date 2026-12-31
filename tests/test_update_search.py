"""The last blocks of the updated game data, looked for by their hash over a base with an earlier update merged in (tools/update.py
recover): found in the game's own encrypted file read in place (romfs.crypt, "Save disk space") as in a decrypted copy of it."""
import hashlib
import os
import random
import sys
import tempfile
import types
import unittest
from unittest import mock

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, 'tools'))
import aes_ctr  # noqa: E402
import nca  # noqa: E402
import update  # noqa: E402

BLOCK, BLOCKS = 0x4000, 12
AT, SECTION = 0x4200, 0x4000          # the NCA in its package, its data in the NCA
HIDDEN = 300_016                      # where the base has the right bytes of block 7 (16-byte steps of the cipher are not its own)


class SearchTests(unittest.TestCase):
    def install(self, encrypted):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        r = random.Random(5)
        image, key, counter = r.randbytes(BLOCK * BLOCKS), r.randbytes(16), r.randbytes(8)
        wrong = bytearray(image)
        wrong[7 * BLOCK + 9000:7 * BLOCK + 9202] = r.randbytes(202)   # (what the map takes for block 7: 202 bytes are another version's)
        wrong[9 * BLOCK:10 * BLOCK] = r.randbytes(BLOCK)              # (and one that is nowhere)
        data = bytes(wrong) + r.randbytes(HIDDEN - len(wrong)) + image[7 * BLOCK:8 * BLOCK] + r.randbytes(5003)
        base, cfg = os.path.join(temp.name, 'game.nsp'), os.path.join(temp.name, 'romfs.cfg')
        stored = aes_ctr.crypt(key, counter + (SECTION >> 4).to_bytes(8, 'big'), data) if encrypted else data
        with open(base, 'wb') as f:
            f.write(r.randbytes(AT + SECTION) + stored + r.randbytes(333))
        start = AT + SECTION
        if encrypted:
            nca.add_crypt(cfg, base, start, start + len(data), AT, key, counter)
        layers = os.path.join(temp.name, 'romfs.layers')
        nca.write_layers(layers, len(image), [(0, 0, start)])
        with open(cfg, 'w', encoding='utf-8', newline='\n') as f:
            f.write(f'layered\n{layers}\n{base}\n')
        hashes = [hashlib.sha256(image[b * BLOCK:(b + 1) * BLOCK]).digest() for b in range(BLOCKS)]
        patch = types.SimpleNamespace(block=BLOCK, blocks=BLOCKS, l6=0, l6size=len(image), hashes=b''.join(hashes),
                                      block_hash=hashes.__getitem__, pieces=lambda v, n: [], storage=None)
        return patch, cfg, base, start, image

    def read(self, cfg, b):
        img = nca.RomfsImage(cfg)
        try:
            return img.read(b * BLOCK, BLOCK)
        finally:
            img.close()

    def test_a_block_of_the_merged_base(self):
        for encrypted in (False, True):
            with self.subTest(encrypted=encrypted), mock.patch.object(update, 'log', lambda m: None), mock.patch.dict(os.environ, {'SSBU_VERIFY_JOBS': '1'}):
                patch, cfg, base, start, image = self.install(encrypted)
                bad = update.verify(patch, cfg)
                self.assertEqual(bad, [7, 9])   # (the check itself reads the encrypted file right)
                self.assertEqual(update.recover(patch, cfg, bad, dry_run=True), {7: (base, start + HIDDEN)})
                self.assertNotEqual(self.read(cfg, 7), image[7 * BLOCK:8 * BLOCK])
                self.assertEqual(update.recover(patch, cfg, bad), {7: (base, start + HIDDEN)})
                self.assertEqual(self.read(cfg, 7), image[7 * BLOCK:8 * BLOCK])
                self.assertEqual(update.verify(patch, cfg), [9])   # (said to the player as before: a warning, no stop)


if __name__ == '__main__':
    unittest.main()
