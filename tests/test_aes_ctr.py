"""tools/aes_ctr.py: the same bytes from the system's AES-CTR as from pycryptodomex's, whatever the length and the counter."""
import os
import sys
import unittest
from unittest import mock

sys.path.insert(0, os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "tools"))
import aes_ctr  # noqa: E402


class AesCtrTests(unittest.TestCase):
    def test_nist(self):   # (SP 800-38A F.5.1)
        key = bytes.fromhex("2b7e151628aed2a6abf7158809cf4f3c")
        got = aes_ctr.crypt(key, bytes.fromhex("f0f1f2f3f4f5f6f7f8f9fafbfcfdfeff"), bytes.fromhex("6bc1bee22e409f96e93d7e117393172a"))
        self.assertEqual(bytes(got).hex(), "874d6191b620e3261bef6864990db6ce")

    def test_same_as_pycryptodomex(self):
        key, data = os.urandom(16), os.urandom(100_003)
        for counter in (bytes(16), os.urandom(16), os.urandom(8) + b"\xff" * 8, b"\xff" * 16):   # (carries out of the lower half too)
            for size in (0, 1, 15, 16, 17, 4096, 100_003):
                ours = bytes(aes_ctr.crypt(key, counter, memoryview(data)[:size]))
                with mock.patch.object(aes_ctr, "_system", return_value=None), mock.patch.object(aes_ctr, "_openssl", return_value=None):
                    self.assertEqual(ours, bytes(aes_ctr.crypt(key, counter, memoryview(data)[:size])), (counter.hex(), size))


if __name__ == "__main__":
    unittest.main()
