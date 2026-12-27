"""The game's encrypted data read in place on a Mac (runtime/hle_fs.c, romfs.crypt): the Arm AES code cut out of the
source, compiled as the game is and compared with pycryptodomex, for keys, places and lengths of every alignment."""
import ctypes
import os
import platform
import random
import subprocess
import sys
import tempfile
import unittest

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, 'tests'))
from own_toolchain import toolchain_of  # noqa: E402
try:
    from Cryptodome.Cipher import AES
except ImportError:
    AES = None
MAC = sys.platform == 'darwin' and platform.machine() == 'arm64'


def aes_part():
    with open(os.path.join(ROOT, 'runtime', 'hle_fs.c'), encoding='utf-8') as f:
        s = f.read()
    a = s.index('typedef struct { u64 from, to, nca; u8 rk[11][16]')
    b = s.index('/* pread_all of a RomFS source, with what romfs.crypt')
    return '\n'.join(l for l in s[a:b].splitlines() if not l.startswith('static char rom_paths') and 'rom_crypt[ROM_SOURCES' not in l)


@unittest.skipUnless(MAC and AES, 'a Mac with Apple silicon, and pycryptodomex')
class RomCryptMac(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        with toolchain_of('mac'):
            import toolchain
        cls.dir = tempfile.TemporaryDirectory()
        src, lib = os.path.join(cls.dir.name, 'aes.c'), os.path.join(cls.dir.name, 'aes.dylib')
        with open(src, 'w') as f:
            f.write('#include <stdint.h>\n#include <string.h>\ntypedef uint8_t u8; typedef uint32_t u32; typedef uint64_t u64;\n' + aes_part() +
                    '__attribute__((visibility("default"))) int crypt(const u8 *key, const u8 *ctr, u64 pos, u8 *p, u64 n) {\n'
                    '    RomCrypt c; memcpy(c.ctr, ctr, 8); memcpy(c.rk[0], key, 16); rom_aes_key(c.rk); rom_aes_ctr(&c, pos, p, n); return rom_aes_ok(); }\n')
        subprocess.run([toolchain.CLANG, '-O2', *toolchain.CFLAGS, '-dynamiclib', src, '-o', lib], check=True)
        cls.crypt = ctypes.CDLL(lib).crypt
        cls.crypt.argtypes = [ctypes.c_char_p, ctypes.c_char_p, ctypes.c_uint64, ctypes.c_void_p, ctypes.c_uint64]

    @classmethod
    def tearDownClass(cls):
        cls.dir.cleanup()

    def same(self, key, ctr, pos, data):
        pad = pos & 15
        iv = int.from_bytes(ctr + (pos >> 4).to_bytes(8, 'big'), 'big')
        want = AES.new(key, AES.MODE_CTR, nonce=b'', initial_value=iv).decrypt(bytes(pad) + data)[pad:]
        guard = b'\xA5' * 16
        buf = ctypes.create_string_buffer(guard + data + guard, len(data) + 32)
        self.assertEqual(self.crypt(key, ctr, pos, ctypes.addressof(buf) + 16, len(data)), 1)
        self.assertEqual(buf.raw[16:-16], want, (pos, len(data)))
        self.assertEqual((buf.raw[:16], buf.raw[-16:]), (guard, guard))

    def test_the_same_as_pycryptodomex(self):
        r = random.Random(1)
        for skip in range(16):
            for n in (0, 1, 15, 16, 17, 63, 64, 65, 79, 80, 127, 128, 200, 4096):
                self.same(r.randbytes(16), r.randbytes(8), (r.getrandbits(33) << 4) + skip, r.randbytes(n))
        for _ in range(500):
            self.same(r.randbytes(16), r.randbytes(8), r.getrandbits(36), r.randbytes(r.randrange(3000)))
        self.same(bytes(16), bytes(8), 0xFFFFFFFF0, bytes(256))   # (the block number past 32 bits)


if __name__ == '__main__':
    unittest.main()
