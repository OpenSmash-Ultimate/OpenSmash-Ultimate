"""The native amiibo reader (runtime/hle_nfp.c) and the HID style it needs.

These are source-level checks: the game's .bin files, SDL and the dump keys are not needed. When a
C compiler is installed the SHA-256/HMAC/AES helpers are also built and checked against published
vectors, and the raw <-> plain conversion is round-tripped, so a broken crypto edit does not only
fail when a real amiibo is scanned."""
import hashlib
import hmac
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
NFP = ROOT / 'runtime/hle_nfp.c'
OFFLINE = ROOT / 'runtime/hle_offline.c'
HID = ROOT / 'runtime/hle_hid.c'

NFP_HOOKS = [
    '_ZN2nn3nfp10InitializeEv',
    '_ZN2nn3nfp8FinalizeEv',
    '_ZN2nn3nfp8GetStateEv',
    '_ZN2nn3nfp10GetNfpStateEv',
    '_ZN2nn3nfp11ListDevicesEPNS0_12DeviceHandleEPii',
    '_ZN2nn3nfp14GetDeviceStateERKNS0_12DeviceHandleE',
    '_ZN2nn3nfp9GetNpadIdEPjRKNS0_12DeviceHandleE',
    '_ZN2nn3nfp14StartDetectionERKNS0_12DeviceHandleE',
    '_ZN2nn3nfp13StopDetectionERKNS0_12DeviceHandleE',
    '_ZN2nn3nfp5MountERKNS0_12DeviceHandleENS0_9ModelTypeE',
    '_ZN2nn3nfp7UnmountERKNS0_12DeviceHandleE',
    '_ZN2nn3nfp5FlushERKNS0_12DeviceHandleE',
    '_ZN2nn3nfp7RestoreERKNS0_12DeviceHandleE',
    '_ZN2nn3nfp10GetTagInfoEPNS0_7TagInfoERKNS0_12DeviceHandleE',
    '_ZN2nn3nfp12GetModelInfoEPNS0_9ModelInfoERKNS0_12DeviceHandleE',
    '_ZN2nn3nfp13GetCommonInfoEPNS0_10CommonInfoERKNS0_12DeviceHandleE',
    '_ZN2nn3nfp15GetRegisterInfoEPNS0_12RegisterInfoERKNS0_12DeviceHandleE',
    '_ZN2nn3nfp12GetAdminInfoEPNS0_9AdminInfoERKNS0_12DeviceHandleE',
    '_ZN2nn3nfp19OpenApplicationAreaERKNS0_12DeviceHandleEj',
    '_ZN2nn3nfp18GetApplicationAreaEPvPmRKNS0_12DeviceHandleEm',
    '_ZN2nn3nfp22GetApplicationAreaSizeERKNS0_12DeviceHandleEPj',
    '_ZN2nn3nfp21ExistsApplicationAreaERKNS0_12DeviceHandleEPb',
    '_ZN2nn3nfp21DeleteApplicationAreaERKNS0_12DeviceHandleE',
    '_ZN2nn3nfp18SetApplicationAreaERKNS0_12DeviceHandleEPKvm',
    '_ZN2nn3nfp21CreateApplicationAreaERKNS0_12DeviceHandleERKNS0_25ApplicationAreaCreateInfoE',
    '_ZN2nn3nfp23RecreateApplicationAreaERKNS0_12DeviceHandleERKNS0_25ApplicationAreaCreateInfoE',
    '_ZN2nn3nfp29AttachAvailabilityChangeEventEPNS_2os15SystemEventTypeE',
    '_ZN2nn3nfp19AttachActivateEventEPNS_2os15SystemEventTypeERKNS0_12DeviceHandleE',
    '_ZN2nn3nfp21AttachDeactivateEventEPNS_2os15SystemEventTypeERKNS0_12DeviceHandleE',
]


class NfpSourceTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.nfp = NFP.read_text()
        cls.offline = OFFLINE.read_text()
        cls.hid = HID.read_text()

    def test_sources_are_present_and_discovered(self):
        self.assertTrue(NFP.is_file())
        # The runtime build list is the regex in tools/recomp.py, not a CMake file; hle_* is picked up.
        recomp = (ROOT / 'tools/recomp.py').read_text()
        self.assertIn(r'(host|kernel|gpu\w*|hle\w*|ipc\w*|debug\w*|net\w*)\.c', recomp)
        self.assertRegex('hle_nfp.c', r'(host|kernel|gpu\w*|hle\w*|ipc\w*|debug\w*|net\w*)\.c')
        # (There is no runtime CMakeLists.txt to edit: tools/recomp.py is the source list.)

    def test_all_nfp_hooks_are_defined_once(self):
        for sym in NFP_HOOKS:
            self.assertEqual(self.nfp.count('HLE(' + sym + ')'), 1, sym)
        # The old offline stubs would collide at link time and must not come back.
        for sym in NFP_HOOKS:
            self.assertNotIn(sym, self.offline)

    def test_device_state_machine_and_dialog_guard(self):
        for value in ['NFP_INITIALIZED = 0', 'NFP_SEARCHING = 1', 'NFP_TAG_FOUND = 2',
                      'NFP_TAG_MOUNTED = 4', 'NFP_UNAVAILABLE = 5', 'NFP_FINALIZED = 6']:
            self.assertIn(value, self.nfp)
        self.assertIn('SDL_ShowOpenFileDialog', self.nfp)
        self.assertIn('N.dialog_open', self.nfp)
        self.assertIn('AcquireSRWLockExclusive(&N.lock)', self.nfp)
        self.assertIn('N.state = NFP_SEARCHING', self.nfp)
        self.assertIn('N.state = NFP_TAG_REMOVED', self.nfp)   # a new StartDetection may pick another dump
        self.assertIn('N.pending = 2', self.nfp)

    def test_amiibo_layout_and_crypto_positions(self):
        checks = [
            '#define NFP_DUMP_SIZE   540',
            '#define NFP_APP_OFFSET  0xDC',
            '#define NFP_APP_SIZE    0xD8',
            'memcpy(seed + 0x10, plain + 0x1d4, 8)',
            'memcpy(seed + 0x20, plain + 0x1e8, 32)',
            'aes128_ctr(dk, dk + 16, inner + 0x2c, plain + 0x2c, 0x188)',
            'hmac_update(&m, plain + 0x29, 0x18b)',
            'hmac_sha256(tk + 32, 16, plain + 0x1d4, 0x34, internal + 0x1b4)',
            'memcpy(in + 0x04c, tag + 0x0a0, 0x168)',
            'memcpy(tag + 0x080, in + 0x008, 0x020)',
            'got != sizeof raw || raw[31] > 16 || raw[111] > 16',
        ]
        for text in checks:
            self.assertIn(text, self.nfp)

    def test_application_area_is_the_plain_0xd8_region(self):
        self.assertIn('memcpy(N.plain + NFP_APP_OFFSET, P(void, src), n)', self.nfp)
        self.assertIn('memcpy(P(void, out), N.plain + NFP_APP_OFFSET, NFP_APP_SIZE)', self.nfp)
        self.assertIn('rd_be32(N.plain + 0xb6)', self.nfp)
        self.assertIn('N.plain[0x2c] |= 0x20', self.nfp)
        self.assertIn('wr_be32(N.plain + 0xb6, access)', self.nfp)
        self.assertIn('nfp_touch_stats();', self.nfp)
        self.assertIn('if (n > NFP_APP_SIZE) { ReleaseSRWLockExclusive(&N.lock); c->x[0] = NFP_WRONG_ARGUMENT; return; }', self.nfp)

    def test_info_struct_sizes(self):
        self.assertIn('memset(P(void, out), 0, 0x58);', self.nfp)   # TagInfo
        self.assertIn('memset(P(void, out), 0, 0x40);', self.nfp)   # Model/CommonInfo
        self.assertIn('memset(P(void, out), 0, 0x100);', self.nfp)  # RegisterInfo
        self.assertIn('st32(out + 0x20, 0xffffffffu);', self.nfp)
        self.assertIn('st32(out + 0x24, 0xffffffffu);', self.nfp)
        self.assertIn('st8(out + 3, N.plain[0x1e2]);', self.nfp)   # series, not figure type
        self.assertIn('st8(out + 6, N.plain[0x1df]);', self.nfp)   # figure type
        self.assertIn('.keys_state = -1', self.nfp)                # (0 would mean "keys absent")

    def test_hid_reports_fullkey_for_gc_pads(self):
        self.assertIn('npad_style(u32 id, u32 style)', self.hid)
        self.assertIn('have == STYLE_GC', self.hid)
        self.assertIn('pad_connected(id) ? STYLE_FULLKEY : 0', self.hid)
        self.assertIn('GetNpadSystemProperties', self.hid)
        self.assertIn('(1u << 11) | (1u << 12) | (1u << 13) | (1u << 14) | (1u << 15)', self.hid)


class NfpCryptoTests(unittest.TestCase):
    def test_key_derivation_includes_the_type_string_nul(self):
        """amiitool copies the type string with memccpy: its NUL is part of the signed seed."""
        compiler = shutil.which('clang') or shutil.which('cc')
        if not compiler:
            self.skipTest('C compiler not installed')
        source = NFP.read_text()
        begin = source.index('/* ---- SHA-256')
        end = source.index('static void nfp_derive_keys')
        words = bytes(range(64))
        master = bytearray(80)
        master[:16] = bytes(range(16))
        master[16:20] = b'Data'                 # the 14-byte field's NUL stays at 20
        master[31] = 14
        master[32:48] = bytes(range(0x80, 0x90))
        master[48:80] = bytes(range(0x20, 0x40))
        typ = b'Data\0'
        prepared = (typ + words[:2] + bytes(master[32:46]) + words[0x10:0x20] +
                    bytes(words[0x20 + i] ^ master[48 + i] for i in range(32)))
        want = (hmac.new(bytes(master[:16]), b'\0\0' + prepared, hashlib.sha256).digest() +
                hmac.new(bytes(master[:16]), b'\0\1' + prepared, hashlib.sha256).digest()[:16])
        harness = r'''
#define _CRT_SECURE_NO_WARNINGS
#include <stdint.h>
#include <stddef.h>
#include <stdio.h>
#include <string.h>
typedef uint8_t u8; typedef uint32_t u32; typedef uint64_t u64;
'''
        harness += source[begin:end]
        harness += r'''
static const unsigned char MASTER[80] = {%s};
static const unsigned char SEED[64] = {%s};
static const unsigned char WANT[48] = {%s};
int main(void) {
    unsigned char out[48];
    nfp_derive(MASTER, SEED, out);
    if (memcmp(out, WANT, 48)) { puts("key derivation wrong"); return 1; }
    return 0;
}
''' % (','.join(str(b) for b in master), ','.join(str(b) for b in words),
       ','.join(str(b) for b in want))
        with tempfile.TemporaryDirectory() as tmp:
            src = Path(tmp) / 'nfp_derive.c'
            exe = Path(tmp) / ('nfp_derive.exe' if os.name == 'nt' else 'nfp_derive')
            src.write_text(harness)
            build = subprocess.run([compiler, '-std=c11', '-Wall', '-Wextra', '-Werror', '-Wno-unused-function',
                                    str(src), '-o', str(exe)], capture_output=True, text=True)
            if build.returncode:
                self.fail(f"the key-derivation harness did not compile with {compiler}:\n{build.stdout}{build.stderr}")
            run = subprocess.run([str(exe)], capture_output=True, text=True)
            if run.returncode:
                self.fail(f"the key-derivation vector failed: {run.stdout}{run.stderr}")

    def test_published_hash_and_cipher_vectors(self):
        compiler = shutil.which('clang') or shutil.which('cc')
        if not compiler:
            self.skipTest('C compiler not installed')
        source = NFP.read_text()
        begin = source.index('/* ---- SHA-256')
        end = source.index('/* ---- amiitool key derivation')
        harness = r'''
#define _CRT_SECURE_NO_WARNINGS
#include <stdint.h>
#include <stddef.h>
#include <stdio.h>
#include <string.h>
typedef uint8_t u8; typedef uint32_t u32; typedef uint64_t u64;
'''
        harness += source[begin:end]
        harness += r'''
static int hex(const char *s, u8 *out, size_t n) {
    for (size_t i = 0; i < n; i++) {
        unsigned v;
        if (sscanf(s + 2 * i, "%2x", &v) != 1) return 0;
        out[i] = (u8)v;
    }
    return 1;
}
int main(void) {
    u8 got[32], want[32], key[16], in[16], out[16];
    Sha256 s;
    sha256_init(&s);
    sha256_update(&s, (const u8 *)"abc", 3);
    sha256_final(&s, got);
    hex("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", want, 32);
    if (memcmp(got, want, 32)) { puts("sha256 wrong"); return 1; }
    {
        Hmac m;
        hmac_init(&m, (const u8 *)"key", 3);
        hmac_update(&m, (const u8 *)"The quick brown fox jumps over the lazy dog", 43);
        hmac_final(&m, got);
        hex("f7bc83f430538424b13298e6aa6fb143ef4d59a14946175997479dbc2d1a3cd8", want, 32);
        if (memcmp(got, want, 32)) { puts("hmac wrong"); return 1; }
    }
    hex("000102030405060708090a0b0c0d0e0f", key, 16);
    hex("00112233445566778899aabbccddeeff", in, 16);
    hex("69c4e0d86a7b0430d8cdb78070b4c55a", want, 16);
    memset(out, 0, 16);
    aes128_ctr(key, in, out, out, 16);   /* an all-zero message turns CTR into the raw block function */
    if (memcmp(out, want, 16)) { puts("aes wrong"); return 1; }
    return 0;
}
'''
        with tempfile.TemporaryDirectory() as tmp:
            src = Path(tmp) / 'nfp_crypto.c'
            exe = Path(tmp) / ('nfp_crypto.exe' if os.name == 'nt' else 'nfp_crypto')
            src.write_text(harness)
            build = subprocess.run([compiler, '-std=c11', '-Wall', '-Wextra', '-Werror', '-Wno-unused-function',
                                    str(src), '-o', str(exe)], capture_output=True, text=True)
            if build.returncode:
                self.fail(f"the crypto harness did not compile with {compiler}:\n{build.stdout}{build.stderr}")
            run = subprocess.run([str(exe)], capture_output=True, text=True)
            if run.returncode:
                self.fail(f"the crypto vectors failed: {run.stdout}{run.stderr}")

    def test_pack_and_unpack_round_trip(self):
        """The raw <-> plain conversion in hle_nfp.c round-trips, and its HMACs verify after a repack."""
        compiler = shutil.which('clang') or shutil.which('cc')
        if not compiler:
            self.skipTest('C compiler not installed')
        source = NFP.read_text()
        begin = source.index('typedef struct Sha256')
        end = source.index('/* ---- dump files')
        harness = r"""
#define _CRT_SECURE_NO_WARNINGS
#include <stdint.h>
#include <stddef.h>
#include <stdio.h>
#include <string.h>
typedef uint8_t u8; typedef uint16_t u16; typedef uint32_t u32; typedef uint64_t u64;
#define NFP_DUMP_SIZE 540
typedef struct NfpKeys { u8 data[80]; u8 tag[80]; } NfpKeys;
typedef struct NfpState { NfpKeys keys; } NfpState;
static NfpState N;
"""
        harness += source[begin:end]
        harness += r"""
int main(void) {
    u8 plain[NFP_DUMP_SIZE], raw[NFP_DUMP_SIZE], out[NFP_DUMP_SIZE], orig[NFP_DUMP_SIZE];
    for (int i = 0; i < NFP_DUMP_SIZE; i++) { plain[i] = (u8)(i * 7 + 3); orig[i] = 0x5a; }
    plain[0x28] = 0xa5; plain[0x2b] = 0;            /* plain magic + format version */
    plain[0x29] = 0x12; plain[0x2a] = 0x34;         /* tag write counter (the seed) */
    for (int i = 0; i < 7; i++) plain[0x1d4 + i] = (u8)(0x40 + i);   /* UID */
    memset(&N, 0, sizeof N);
    for (int i = 0; i < 80; i++) { N.keys.data[i] = (u8)(0x11 + i); N.keys.tag[i] = (u8)(0x80 + i); }
    memcpy(N.keys.data + 16, "Data\0", 5); N.keys.data[31] = 16;
    memcpy(N.keys.tag + 16, "Tag\0", 4);  N.keys.tag[31] = 15;
    nfp_pack(plain, orig, raw);
    if (raw[0x10] != 0xa5 || raw[0x13] != 0) { puts("header magic not packed"); return 1; }
    if (memcmp(raw, plain + 0x1d4, 7)) { puts("UID not packed"); return 1; }
    if (!nfp_unpack(raw, out)) { puts("packed dump did not verify"); return 1; }
    for (int i = 0; i < NFP_DUMP_SIZE; i++) {
        if ((i >= 0x08 && i < 0x28) || (i >= 0x1b4 && i < 0x1d4)) continue;   /* the HMACs are recomputed */
        if (i >= 0x208) continue;   /* NTAG config pages: the raw side keeps the original dump's */
        if (out[i] != plain[i]) { printf("plain differs at %#x: %02x != %02x\n", i, out[i], plain[i]); return 1; }
    }
    if (!nfp_verify_plain(out)) { puts("plain tag HMAC does not verify"); return 1; }
    if (memcmp(raw + 0x208, orig + 0x208, NFP_DUMP_SIZE - 0x208)) { puts("NTAG config not preserved"); return 1; }
    raw[0x20] ^= 1;
    if (nfp_unpack(raw, out)) { puts("a corrupted dump still verified"); return 1; }
    return 0;
}
"""
        with tempfile.TemporaryDirectory() as tmp:
            src = Path(tmp) / 'nfp_pack.c'
            exe = Path(tmp) / ('nfp_pack.exe' if os.name == 'nt' else 'nfp_pack')
            src.write_text(harness)
            build = subprocess.run([compiler, '-std=c11', '-Wall', '-Wextra', '-Werror', '-Wno-unused-function',
                                    str(src), '-o', str(exe)], capture_output=True, text=True)
            if build.returncode:
                self.fail(f"the pack harness did not compile with {compiler}:\n{build.stdout}{build.stderr}")
            run = subprocess.run([str(exe)], capture_output=True, text=True)
            if run.returncode:
                self.fail(f"the pack round-trip failed: {run.stdout}{run.stderr}")


if __name__ == '__main__':
    unittest.main()
