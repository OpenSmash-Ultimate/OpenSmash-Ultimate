"""AES-128-CTR for tools/nca.py and tools/nsz.py: pycryptodomex's, and on a Mac the system's own (CommonCrypto), which uses
the Arm processor's AES where pycryptodomex's is plain C there (5.0 against 0.43 GB a second on an M4)."""
import ctypes
import functools
import sys

from Cryptodome.Cipher import AES


@functools.lru_cache(maxsize=None)
def _system():
    """CommonCrypto's calls, or None where they are not (or on another system than macOS)."""
    if sys.platform != "darwin":
        return None
    try:
        lib = ctypes.CDLL("/usr/lib/libSystem.B.dylib")
        make, update, release = lib.CCCryptorCreateWithMode, lib.CCCryptorUpdate, lib.CCCryptorRelease
    except (OSError, AttributeError):
        return None
    make.argtypes = [ctypes.c_uint32] * 4 + [ctypes.c_char_p, ctypes.c_char_p, ctypes.c_size_t, ctypes.c_char_p, ctypes.c_size_t,
                                             ctypes.c_int, ctypes.c_uint32, ctypes.POINTER(ctypes.c_void_p)]
    update.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_size_t, ctypes.c_void_p, ctypes.c_size_t, ctypes.POINTER(ctypes.c_size_t)]
    release.argtypes = [ctypes.c_void_p]
    return make, update, release


def crypt_here(key, counter, at, size):
    """crypt in place, `size` bytes of memory at address `at`; whether it was done (False: crypt does it)."""
    calls = _system()
    if not calls or int.from_bytes(counter[8:], "big") + (size + 15) // 16 >= 1 << 64:
        return False
    make, update, release = calls
    ref, done = ctypes.c_void_p(), ctypes.c_size_t()
    if make(0, 4, 0, 0, bytes(counter), bytes(key), len(key), None, 0, 0, 2, ctypes.byref(ref)):   # (encrypt, CTR, AES, no padding; 2: big-endian)
        return False
    try:
        return update(ref, at, size, at, size, ctypes.byref(done)) == 0 and done.value == size
    finally:
        release(ref)


def crypt(key, counter, data):
    """data encrypted, or decrypted (the same in CTR), with the 16-byte big-endian counter its first byte has."""
    # (the system's does not carry from the counter's lower half into the upper one: such a piece is pycryptodomex's)
    if data and _system():
        out = bytearray(data)
        if crypt_here(key, counter, ctypes.addressof(ctypes.c_char.from_buffer(out)), len(out)):
            return out
    return AES.new(key, AES.MODE_CTR, nonce=b"", initial_value=int.from_bytes(counter, "big")).decrypt(data)
