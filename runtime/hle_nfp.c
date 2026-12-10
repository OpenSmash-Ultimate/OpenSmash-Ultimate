/* nn::nfp, natively: amiibo on the PC's file system.
 *
 * The game's amiibo screens ask nn::nfp for a reader; here the "reader" is the native file dialog.
 * StartDetection opens it (the game polls GetDeviceState while it is up), the chosen .bin is
 * read as a 540-byte NTAG215 dump, and Flush writes the Figure Player's application area and the
 * write counters back to the same file. The scan never goes through nn::hid::NfcXcdDevice: a Pro
 * Controller is reported for every active slot by hle_hid.c, so the game takes its NFC path.
 */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

#include "host.h"

#if defined(SSBU_HAVE_SDL3)
#include <stdbool.h>
#include <SDL3/SDL.h>
#include <SDL3/SDL_dialog.h>
#endif

#define NFP_DUMP_SIZE   540
#define NFP_APP_OFFSET  0xDC
#define NFP_APP_SIZE    0xD8
#define NFP_PLAIN_MAGIC 0x28
#define NFP_RAW_MAGIC   0x10

#define NFP_RES(desc) RESULT(115, desc)
#define NFP_DEVICE_NOT_FOUND NFP_RES(64)
#define NFP_WRONG_ARGUMENT   NFP_RES(65)
#define NFP_WRONG_STATE      NFP_RES(73)
#define NFP_WRITE_FAILED     NFP_RES(88)
#define NFP_TAG_NOT_FOUND    NFP_RES(97)
#define NFP_AREA_NULL        NFP_RES(128)
#define NFP_AREA_WRONG_ID    NFP_RES(152)
#define NFP_AREA_EXISTS      NFP_RES(168)

enum { NFP_INITIALIZED = 0, NFP_SEARCHING = 1, NFP_TAG_FOUND = 2, NFP_TAG_REMOVED = 3,
       NFP_TAG_MOUNTED = 4, NFP_UNAVAILABLE = 5, NFP_FINALIZED = 6 };

typedef struct NfpKeys {
    u8 data[80];
    u8 tag[80];
} NfpKeys;

typedef struct NfpState {
    SRWLOCK lock;
    int initialized;
    int state;
    int dialog_open;
    int pending;             /* 0 none, 1 a path, 2 cancelled */
    char pending_path[1024];
    char path[1024];
    int encrypted;           /* the file was a raw/encrypted dump */
    size_t file_size;        /* (520 for a plain dump without NTAG config, else 540) */
    int mounted;
    int app_opened;
    u8 plain[NFP_DUMP_SIZE];
    u8 raw[NFP_DUMP_SIZE];
    u64 activate_event, deactivate_event, availability_event;
    int keys_state;           /* -1 untried, 0 absent (retried next scan), 1 loaded */
    NfpKeys keys;
} NfpState;

static NfpState N = {.lock = SRWLOCK_INIT, .keys_state = -1};

/* ---- small endian helpers --------------------------------------------------------- */
static u16 rd_be16(const u8 *p) { return (u16)((u16)p[0] << 8 | p[1]); }
static u32 rd_be32(const u8 *p) { return (u32)p[0] << 24 | (u32)p[1] << 16 | (u32)p[2] << 8 | p[3]; }
static u64 rd_be64(const u8 *p) { return (u64)rd_be32(p) << 32 | rd_be32(p + 4); }
static void wr_be16(u8 *p, u16 v) { p[0] = (u8)(v >> 8); p[1] = (u8)v; }
static void wr_be32(u8 *p, u32 v) { p[0] = (u8)(v >> 24); p[1] = (u8)(v >> 16); p[2] = (u8)(v >> 8); p[3] = (u8)v; }

/* ---- SHA-256 and HMAC-SHA-256 ----------------------------------------------------- */
typedef struct Sha256 { u32 h[8]; u64 bytes; u8 buf[64]; size_t used; } Sha256;

static u32 nfp_ror32(u32 x, int n) { return (x >> n) | (x << (32 - n)); }

static void sha256_block(Sha256 *s, const u8 *p) {
    static const u32 K[64] = {
        0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5,
        0xd807aa98, 0x12835b01, 0x243185be, 0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174,
        0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa, 0x5cb0a9dc, 0x76f988da,
        0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967,
        0x27b70a85, 0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85,
        0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3, 0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070,
        0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f, 0x682e6ff3,
        0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2};
    u32 w[64];
    for (int i = 0; i < 16; i++) w[i] = (u32)p[4 * i] << 24 | (u32)p[4 * i + 1] << 16 | (u32)p[4 * i + 2] << 8 | p[4 * i + 3];
    for (int i = 16; i < 64; i++) {
        u32 a = w[i - 15], b = w[i - 2];
        w[i] = w[i - 16] + (nfp_ror32(a, 7) ^ nfp_ror32(a, 18) ^ (a >> 3)) + w[i - 7] +
               (nfp_ror32(b, 17) ^ nfp_ror32(b, 19) ^ (b >> 10));
    }
    u32 a = s->h[0], b = s->h[1], c = s->h[2], d = s->h[3], e = s->h[4], f = s->h[5], g = s->h[6], h = s->h[7];
    for (int i = 0; i < 64; i++) {
        u32 t1 = h + (nfp_ror32(e, 6) ^ nfp_ror32(e, 11) ^ nfp_ror32(e, 25)) + ((e & f) ^ (~e & g)) + K[i] + w[i];
        u32 t2 = (nfp_ror32(a, 2) ^ nfp_ror32(a, 13) ^ nfp_ror32(a, 22)) + ((a & b) ^ (a & c) ^ (b & c));
        h = g; g = f; f = e; e = d + t1; d = c; c = b; b = a; a = t1 + t2;
    }
    s->h[0] += a; s->h[1] += b; s->h[2] += c; s->h[3] += d;
    s->h[4] += e; s->h[5] += f; s->h[6] += g; s->h[7] += h;
}

static void sha256_init(Sha256 *s) {
    static const u32 H[8] = {0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a,
                             0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19};
    memcpy(s->h, H, sizeof H);
    s->bytes = 0;
    s->used = 0;
}

static void sha256_update(Sha256 *s, const u8 *p, size_t n) {
    s->bytes += n;
    while (n) {
        size_t take = 64 - s->used;
        if (take > n) take = n;
        memcpy(s->buf + s->used, p, take);
        s->used += take; p += take; n -= take;
        if (s->used == 64) { sha256_block(s, s->buf); s->used = 0; }
    }
}

static void sha256_final(Sha256 *s, u8 out[32]) {
    u64 bits = s->bytes * 8;
    u8 pad[72];
    size_t padn = (s->used < 56) ? 56 - s->used : 120 - s->used;
    memset(pad, 0, sizeof pad);
    pad[0] = 0x80;
    for (int i = 0; i < 8; i++) pad[padn + i] = (u8)(bits >> (56 - 8 * i));
    sha256_update(s, pad, padn + 8);
    for (int i = 0; i < 8; i++) {
        out[4 * i] = (u8)(s->h[i] >> 24); out[4 * i + 1] = (u8)(s->h[i] >> 16);
        out[4 * i + 2] = (u8)(s->h[i] >> 8); out[4 * i + 3] = (u8)s->h[i];
    }
}

typedef struct Hmac { Sha256 inner, outer; } Hmac;

static void hmac_init(Hmac *m, const u8 *key, size_t keylen) {
    u8 k[64], ipad[64], opad[64];
    memset(k, 0, sizeof k);
    if (keylen > sizeof k) { Sha256 s; sha256_init(&s); sha256_update(&s, key, keylen); sha256_final(&s, k); }
    else memcpy(k, key, keylen);
    for (int i = 0; i < 64; i++) { ipad[i] = k[i] ^ 0x36; opad[i] = k[i] ^ 0x5c; }
    sha256_init(&m->inner); sha256_update(&m->inner, ipad, sizeof ipad);
    sha256_init(&m->outer); sha256_update(&m->outer, opad, sizeof opad);
}
static void hmac_update(Hmac *m, const u8 *p, size_t n) { sha256_update(&m->inner, p, n); }
static void hmac_final(Hmac *m, u8 out[32]) {
    u8 inner[32];
    sha256_final(&m->inner, inner);
    sha256_update(&m->outer, inner, sizeof inner);
    sha256_final(&m->outer, out);
}
static void hmac_sha256(const u8 *key, size_t keylen, const u8 *p, size_t n, u8 out[32]) {
    Hmac m;
    hmac_init(&m, key, keylen);
    hmac_update(&m, p, n);
    hmac_final(&m, out);
}

/* ---- AES-128 (encryption only: CTR mode) ------------------------------------------ */
typedef struct Aes128 { u8 rk[176]; } Aes128;

static const u8 AES_SBOX[256] = {
    0x63,0x7c,0x77,0x7b,0xf2,0x6b,0x6f,0xc5,0x30,0x01,0x67,0x2b,0xfe,0xd7,0xab,0x76,
    0xca,0x82,0xc9,0x7d,0xfa,0x59,0x47,0xf0,0xad,0xd4,0xa2,0xaf,0x9c,0xa4,0x72,0xc0,
    0xb7,0xfd,0x93,0x26,0x36,0x3f,0xf7,0xcc,0x34,0xa5,0xe5,0xf1,0x71,0xd8,0x31,0x15,
    0x04,0xc7,0x23,0xc3,0x18,0x96,0x05,0x9a,0x07,0x12,0x80,0xe2,0xeb,0x27,0xb2,0x75,
    0x09,0x83,0x2c,0x1a,0x1b,0x6e,0x5a,0xa0,0x52,0x3b,0xd6,0xb3,0x29,0xe3,0x2f,0x84,
    0x53,0xd1,0x00,0xed,0x20,0xfc,0xb1,0x5b,0x6a,0xcb,0xbe,0x39,0x4a,0x4c,0x58,0xcf,
    0xd0,0xef,0xaa,0xfb,0x43,0x4d,0x33,0x85,0x45,0xf9,0x02,0x7f,0x50,0x3c,0x9f,0xa8,
    0x51,0xa3,0x40,0x8f,0x92,0x9d,0x38,0xf5,0xbc,0xb6,0xda,0x21,0x10,0xff,0xf3,0xd2,
    0xcd,0x0c,0x13,0xec,0x5f,0x97,0x44,0x17,0xc4,0xa7,0x7e,0x3d,0x64,0x5d,0x19,0x73,
    0x60,0x81,0x4f,0xdc,0x22,0x2a,0x90,0x88,0x46,0xee,0xb8,0x14,0xde,0x5e,0x0b,0xdb,
    0xe0,0x32,0x3a,0x0a,0x49,0x06,0x24,0x5c,0xc2,0xd3,0xac,0x62,0x91,0x95,0xe4,0x79,
    0xe7,0xc8,0x37,0x6d,0x8d,0xd5,0x4e,0xa9,0x6c,0x56,0xf4,0xea,0x65,0x7a,0xae,0x08,
    0xba,0x78,0x25,0x2e,0x1c,0xa6,0xb4,0xc6,0xe8,0xdd,0x74,0x1f,0x4b,0xbd,0x8b,0x8a,
    0x70,0x3e,0xb5,0x66,0x48,0x03,0xf6,0x0e,0x61,0x35,0x57,0xb9,0x86,0xc1,0x1d,0x9e,
    0xe1,0xf8,0x98,0x11,0x69,0xd9,0x8e,0x94,0x9b,0x1e,0x87,0xe9,0xce,0x55,0x28,0xdf,
    0x8c,0xa1,0x89,0x0d,0xbf,0xe6,0x42,0x68,0x41,0x99,0x2d,0x0f,0xb0,0x54,0xbb,0x16};

static u8 xtime(u8 x) { return (u8)((x << 1) ^ ((x & 0x80) ? 0x1b : 0)); }

static void aes128_init(Aes128 *a, const u8 key[16]) {
    u8 *r = a->rk;
    memcpy(r, key, 16);
    u8 rcon = 1;
    for (int i = 16; i < 176; i += 4) {
        u8 t[4];
        memcpy(t, r + i - 4, 4);
        if (i % 16 == 0) {
            u8 first = t[0];
            t[0] = (u8)(AES_SBOX[t[1]] ^ rcon);
            t[1] = AES_SBOX[t[2]];
            t[2] = AES_SBOX[t[3]];
            t[3] = AES_SBOX[first];
            rcon = xtime(rcon);
        }
        for (int j = 0; j < 4; j++) { r[i + j] = (u8)(r[i - 16 + j] ^ t[j]); }
    }
}

static void aes128_block(const Aes128 *a, const u8 in[16], u8 out[16]) {
    u8 s[16];
    memcpy(s, in, 16);
    for (int i = 0; i < 16; i++) s[i] ^= a->rk[i];
    for (int round = 1; round <= 10; round++) {
        for (int i = 0; i < 16; i++) s[i] = AES_SBOX[s[i]];
        u8 t;
        t = s[1]; s[1] = s[5]; s[5] = s[9]; s[9] = s[13]; s[13] = t;             /* ShiftRows */
        t = s[2]; s[2] = s[10]; s[10] = t;
        t = s[6]; s[6] = s[14]; s[14] = t;
        t = s[15]; s[15] = s[11]; s[11] = s[7]; s[7] = s[3]; s[3] = t;
        if (round != 10) {
            for (int c = 0; c < 4; c++) {
                u8 *p = s + 4 * c;
                u8 all = (u8)(p[0] ^ p[1] ^ p[2] ^ p[3]);
                u8 p0 = p[0];
                p[0] ^= (u8)(all ^ xtime((u8)(p[0] ^ p[1])));
                p[1] ^= (u8)(all ^ xtime((u8)(p[1] ^ p[2])));
                p[2] ^= (u8)(all ^ xtime((u8)(p[2] ^ p[3])));
                p[3] ^= (u8)(all ^ xtime((u8)(p[3] ^ p0)));
            }
        }
        for (int i = 0; i < 16; i++) s[i] ^= a->rk[16 * round + i];
    }
    memcpy(out, s, 16);
}

static void aes128_ctr(const u8 key[16], const u8 iv[16], const u8 *in, u8 *out, size_t n) {
    Aes128 a;
    u8 counter[16], stream[16];
    aes128_init(&a, key);
    memcpy(counter, iv, 16);
    while (n) {
        aes128_block(&a, counter, stream);
        size_t take = n < 16 ? n : 16;
        for (size_t i = 0; i < take; i++) out[i] = (u8)(in[i] ^ stream[i]);
        for (int i = 15; i >= 0; i--) { if (++counter[i] != 0) break; }
        in += take; out += take; n -= take;
    }
}

/* ---- amiitool key derivation and dump conversion ---------------------------------- */
static void nfp_seed(const u8 *plain, u8 seed[64]) {
    memset(seed, 0, 64);
    seed[0] = plain[0x29]; seed[1] = plain[0x2a];                    /* tag write counter */
    memcpy(seed + 0x10, plain + 0x1d4, 8);                            /* UID */
    memcpy(seed + 0x18, plain + 0x1d4, 8);                            /* UID again */
    memcpy(seed + 0x20, plain + 0x1e8, 32);                           /* ID entry tail */
}

static void nfp_derive(const u8 master[80], const u8 seed[64], u8 out[48]) {
    u8 prep[78], digest[32];
    size_t p = 0;
    for (int i = 0; i < 14; i++) {                 /* (memccpy: the type string's NUL is part of it) */
        prep[p++] = master[16 + i];
        if (!master[16 + i]) break;
    }
    size_t magic = master[31] > 16 ? 16 : master[31];
    size_t lead = 16 - magic;
    memcpy(prep + p, seed, lead); p += lead;
    memcpy(prep + p, master + 32, magic); p += magic;
    memcpy(prep + p, seed + 0x10, 16); p += 16;
    for (int i = 0; i < 32; i++) prep[p + i] = (u8)(seed[0x20 + i] ^ master[48 + i]);
    p += 32;
    u8 block[80];
    block[0] = 0; block[1] = 0;
    memcpy(block + 2, prep, p);
    hmac_sha256(master, 16, block, p + 2, digest);
    memcpy(out, digest, 32);
    block[1] = 1;
    hmac_sha256(master, 16, block, p + 2, digest);
    memcpy(out + 32, digest, 16);
}

static void nfp_tag_to_internal(const u8 *tag, u8 *in) {
    memcpy(in + 0x000, tag + 0x008, 0x008);
    memcpy(in + 0x008, tag + 0x080, 0x020);
    memcpy(in + 0x028, tag + 0x010, 0x024);
    memcpy(in + 0x04c, tag + 0x0a0, 0x168);
    memcpy(in + 0x1b4, tag + 0x034, 0x020);
    memcpy(in + 0x1d4, tag + 0x000, 0x008);
    memcpy(in + 0x1dc, tag + 0x054, 0x02c);
}

static void nfp_internal_to_tag(const u8 *in, u8 *tag) {
    memcpy(tag + 0x008, in + 0x000, 0x008);
    memcpy(tag + 0x080, in + 0x008, 0x020);
    memcpy(tag + 0x010, in + 0x028, 0x024);
    memcpy(tag + 0x0a0, in + 0x04c, 0x168);
    memcpy(tag + 0x034, in + 0x1b4, 0x020);
    memcpy(tag + 0x000, in + 0x1d4, 0x008);
    memcpy(tag + 0x054, in + 0x1dc, 0x02c);
}

static void nfp_derive_keys(const u8 *plain, u8 data[48], u8 tag[48]) {
    u8 seed[64];
    nfp_seed(plain, seed);
    nfp_derive(N.keys.data, seed, data);
    nfp_derive(N.keys.tag, seed, tag);
}

/* Decrypt a raw tag image. Returns 1 when both HMACs still verify (a dump edited after its last
 * signing will not, but it is still usable: the game may have written it with another tool). */
static int nfp_unpack(const u8 *raw, u8 *plain) {
    u8 inner[NFP_DUMP_SIZE] = {0}, dk[48], tk[48], h[32];   /* (the tag map stops at 0x208) */
    nfp_tag_to_internal(raw, inner);
    memcpy(plain, inner, NFP_DUMP_SIZE);
    nfp_derive_keys(inner, dk, tk);
    aes128_ctr(dk, dk + 16, inner + 0x2c, plain + 0x2c, 0x188);
    int ok = 1;
    hmac_sha256(tk + 32, 16, plain + 0x1d4, 0x34, h);
    if (memcmp(h, plain + 0x1b4, 32)) ok = 0;
    {
        Hmac m;
        hmac_init(&m, dk + 32, 16);
        hmac_update(&m, plain + 0x29, 0x18b);
        hmac_update(&m, h, 32);                 /* (the tag HMAC just recomputed) */
        hmac_update(&m, plain + 0x1d4, 0x34);
        hmac_final(&m, h);
    }
    if (memcmp(h, plain + 0x08, 32)) ok = 0;
    return ok;
}

/* A plain image whose tag HMAC verifies: used only to tell a plain dump from an encrypted one
 * when both magic positions happen to look valid. Edited plain dumps still load (below). */
static int nfp_verify_plain(const u8 *plain) {
    u8 dk[48], tk[48], h[32];
    nfp_derive_keys(plain, dk, tk);
    hmac_sha256(tk + 32, 16, plain + 0x1d4, 0x34, h);
    return memcmp(h, plain + 0x1b4, 32) == 0;
}

/* Sign and encrypt a plain image into a raw tag image. The original dump's NTAG configuration
 * pages are not part of the amiibo data and are copied through. */
static void nfp_pack(const u8 *plain, const u8 *original, u8 *raw) {
    u8 internal[NFP_DUMP_SIZE], dk[48], tk[48];
    nfp_derive_keys(plain, dk, tk);
    memcpy(internal, plain, NFP_DUMP_SIZE);
    hmac_sha256(tk + 32, 16, plain + 0x1d4, 0x34, internal + 0x1b4);
    {
        Hmac m;
        hmac_init(&m, dk + 32, 16);
        hmac_update(&m, plain + 0x29, 0x18b);
        hmac_update(&m, internal + 0x1b4, 0x20);
        hmac_update(&m, plain + 0x1d4, 0x34);
        hmac_final(&m, internal + 0x08);
    }
    aes128_ctr(dk, dk + 16, plain + 0x2c, internal + 0x2c, 0x188);
    memcpy(raw, original, NFP_DUMP_SIZE);
    nfp_internal_to_tag(internal, raw);
}

/* ---- dump files ------------------------------------------------------------------- */
static FILE *nfp_fopen(const char *path, const char *mode) {
#ifdef _WIN32
    wchar_t wp[1024], wm[16];
    if (!MultiByteToWideChar(CP_UTF8, 0, path, -1, wp, 1024)) return NULL;
    if (!MultiByteToWideChar(CP_UTF8, 0, mode, -1, wm, 16)) return NULL;
    return _wfopen(wp, wm);
#else
    return fopen(path, mode);
#endif
}

static int nfp_read_file(const char *path, u8 *buf, size_t *len) {
    FILE *f = nfp_fopen(path, "rb");
    if (!f) return 0;
    memset(buf, 0, NFP_DUMP_SIZE);
    size_t got = fread(buf, 1, NFP_DUMP_SIZE, f);
    int extra = fgetc(f) != EOF;
    fclose(f);
    if (got < 520 || extra) return 0;
    *len = got;
    return 1;
}

static int nfp_write_file(const char *path, const u8 *buf, size_t len) {
    FILE *f = nfp_fopen(path, "wb");
    if (!f) return 0;
    int ok = fwrite(buf, 1, len, f) == len;
    if (fflush(f)) ok = 0;
    if (fclose(f)) ok = 0;
    return ok;
}

static int nfp_keys(void) {
    if (N.keys_state == 1) return 1;   /* (a missing key file is probed again on the next scan) */
    N.keys_state = 0;
    char path[1024], cand[5][1024];
    const char *env = getenv("SSBU_AMIIBO_KEYS");
    FILE *f = NULL;
    int n = 0;
    if (env && *env) snprintf(cand[n++], sizeof cand[0], "%s", env);
    snprintf(cand[n++], sizeof cand[0], "key_retail.bin");
    snprintf(cand[n++], sizeof cand[0], "amiibo/key_retail.bin");
    if (rt_data_dir) {
        snprintf(cand[n++], sizeof cand[0], "%s/../../key_retail.bin", rt_data_dir);
        snprintf(cand[n++], sizeof cand[0], "%s/../../amiibo/key_retail.bin", rt_data_dir);
    }
    for (int i = 0; i < n && !f; i++) {
        f = nfp_fopen(cand[i], "rb");
        if (f) snprintf(path, sizeof path, "%s", cand[i]);
    }
    if (!f) {
        fprintf(stderr, "[nfp] no key_retail.bin (SSBU_AMIIBO_KEYS names one): only decrypted dumps can be read\n");
        return 0;
    }
    u8 raw[160];
    size_t got = fread(raw, 1, sizeof raw, f);
    fclose(f);
    if (got != sizeof raw || raw[31] > 16 || raw[111] > 16) {
        fprintf(stderr, "[nfp] %s is not a 160-byte key_retail.bin\n", path);
        return 0;
    }
    memcpy(N.keys.data, raw, 80);
    memcpy(N.keys.tag, raw + 80, 80);
    N.keys_state = 1;
    fprintf(stderr, "[nfp] keys from %s\n", path);
    return 1;
}

static int nfp_load_dump(const char *path) {
    u8 raw[NFP_DUMP_SIZE] = {0}, plain[NFP_DUMP_SIZE] = {0};
    size_t len = 0;
    if (!nfp_read_file(path, raw, &len)) {
        fprintf(stderr, "[nfp] %s is not an amiibo dump (it needs at least 520 bytes)\n", path);
        return 0;
    }
    int raw_magic = raw[NFP_RAW_MAGIC] == 0xa5 && raw[NFP_RAW_MAGIC + 3] == 0;
    int plain_magic = raw[NFP_PLAIN_MAGIC] == 0xa5 && raw[NFP_PLAIN_MAGIC + 3] == 0;
    int has_keys = raw_magic ? nfp_keys() : 0;   /* (a plain dump needs no keys) */
    int encrypted = 0;
    if (raw_magic && has_keys) {
        int verified = nfp_unpack(raw, plain);
        if (!verified && plain_magic && nfp_verify_plain(raw)) {
            memcpy(plain, raw, NFP_DUMP_SIZE);           /* (a plain dump whose bytes also look raw) */
        } else {
            encrypted = 1;
            if (!verified) fprintf(stderr, "[nfp] %s: HMAC mismatch (an edited dump), reading it anyway\n", path);
        }
    } else if (plain_magic) {
        memcpy(plain, raw, NFP_DUMP_SIZE);                 /* amiitool's decrypted form */
    } else if (raw_magic) {
        fprintf(stderr, "[nfp] %s is encrypted: put key_retail.bin beside the port or set SSBU_AMIIBO_KEYS\n", path);
        return 0;
    } else {
        fprintf(stderr, "[nfp] %s is not an amiibo dump (no 0xA5 magic)\n", path);
        return 0;
    }
    AcquireSRWLockExclusive(&N.lock);
    snprintf(N.path, sizeof N.path, "%s", path);
    memcpy(N.plain, plain, NFP_DUMP_SIZE);
    memcpy(N.raw, raw, NFP_DUMP_SIZE);
    N.encrypted = encrypted;
    N.file_size = len;
    N.mounted = 0;
    N.app_opened = 0;
    N.state = NFP_TAG_FOUND;
    ReleaseSRWLockExclusive(&N.lock);
    return 1;
}

/* ---- the file dialog --------------------------------------------------------------- */
static void nfp_dialog_done(const char *const *files, int cancelled) {
    AcquireSRWLockExclusive(&N.lock);
    N.dialog_open = 0;
    if (!cancelled && files && files[0] && files[0][0]) {
        snprintf(N.pending_path, sizeof N.pending_path, "%s", files[0]);
        N.pending = 1;
    } else {
        N.pending = 2;
    }
    ReleaseSRWLockExclusive(&N.lock);
}

#if defined(SSBU_HAVE_SDL3)
static void SDLCALL nfp_dialog_callback(void *user, const char *const *files, int filter) {
    (void)user; (void)filter;
    nfp_dialog_done(files, 0);
}
#if defined(_WIN32)
typedef void (SDLCALL *NfpDialogFn)(SDL_DialogFileCallback, void *, SDL_Window *,
                                    const SDL_DialogFileFilter *, int, const char *, bool);
static NfpDialogFn nfp_dialog_fn;
static int nfp_show_dialog(void) {
    if (!nfp_dialog_fn) {
        HMODULE m = GetModuleHandleW(L"SDL3.dll");
        if (!m) m = LoadLibraryA("SDL3.dll");
        if (m) nfp_dialog_fn = (NfpDialogFn)(void (*)(void))GetProcAddress(m, "SDL_ShowOpenFileDialog");
    }
    if (!nfp_dialog_fn) {
        fprintf(stderr, "[nfp] SDL3.dll has no SDL_ShowOpenFileDialog: no file picker\n");
        return 0;
    }
    static const SDL_DialogFileFilter filters[] = {{"amiibo dump", "*.bin"}};
    nfp_dialog_fn(nfp_dialog_callback, NULL, NULL, filters, 1, NULL, false);
    return 1;
}
#else
static void nfp_show_dialog_main(void *unused) {
    static const SDL_DialogFileFilter filters[] = {{"amiibo dump", "*.bin"}};
    (void)unused;   /* (the guest runs on its own thread; AppKit's panels belong on the main one) */
    SDL_ShowOpenFileDialog(nfp_dialog_callback, NULL, NULL, filters, 1, NULL, false);
}
static int nfp_show_dialog(void) {
    if (!SDL_RunOnMainThread(nfp_show_dialog_main, NULL, false)) {
        fprintf(stderr, "[nfp] cannot open the file picker on the main thread: %s\n", SDL_GetError());
        return 0;
    }
    return 1;
}
#endif
#elif defined(SSBU_HAVE_SDL2) && !defined(_WIN32)
static int nfp_show_dialog(void) {
    FILE *p = popen("zenity --file-selection --title='Choose an amiibo' --file-filter='amiibo dump | *.bin' 2>/dev/null", "r");
    char line[1024];
    int got = 0;
    if (p) {
        if (fgets(line, sizeof line, p)) {
            size_t n = strlen(line);
            while (n && (line[n - 1] == '\n' || line[n - 1] == '\r')) line[--n] = 0;
            if (n) { nfp_dialog_done((const char *const *)(const char *[]){line}, 0); got = 1; }
        }
        pclose(p);
    }
    if (!got) nfp_dialog_done(NULL, 1);
    return got;
}
#else
static int nfp_show_dialog(void) {
    fprintf(stderr, "[nfp] no native file dialog on this build\n");
    return 0;
}
#endif

static void nfp_pump(void) {
    char path[1024];
    int pending;
    AcquireSRWLockExclusive(&N.lock);
    pending = N.pending;
    N.pending = 0;
    if (pending == 1) snprintf(path, sizeof path, "%s", N.pending_path);
    if (pending && N.state != NFP_SEARCHING) pending = 0;   /* cancelled or stopped meanwhile */
    ReleaseSRWLockExclusive(&N.lock);
    if (pending == 2) {
        AcquireSRWLockExclusive(&N.lock);
        if (N.state == NFP_SEARCHING) N.state = NFP_INITIALIZED;
        ReleaseSRWLockExclusive(&N.lock);
    } else if (pending == 1) {
        if (!nfp_load_dump(path)) {
            AcquireSRWLockExclusive(&N.lock);
            if (N.state == NFP_SEARCHING) N.state = NFP_INITIALIZED;
            ReleaseSRWLockExclusive(&N.lock);
        } else {
            u64 e;
            AcquireSRWLockExclusive(&N.lock);
            e = N.activate_event;
            ReleaseSRWLockExclusive(&N.lock);
            if (e) kernel_signal_event((u32)e);
        }
    }
}

/* ---- application area helpers ------------------------------------------------------ */
static void nfp_date_read(u8 *plain, size_t at, i16 *year, i8 *month, i8 *day) {
    u16 v = rd_be16(plain + at);
    *day = (i8)(v & 0x1f);
    *month = (i8)((v >> 5) & 0xf);
    *year = (i16)(2000 + ((v >> 9) & 0x7f));
}

static void nfp_date_write(u8 *plain, size_t at, time_t now) {
    struct tm t;
#ifdef _WIN32
    localtime_s(&t, &now);
#else
    localtime_r(&now, &t);
#endif
    int year = t.tm_year + 1900 - 2000;
    if (year < 0) year = 0;
    if (year > 0x7f) year = 0x7f;
    u16 v = (u16)((year << 9) | ((t.tm_mon + 1) << 5) | t.tm_mday);
    wr_be16(plain + at, v);
}

static void nfp_touch_stats(void) {
    u16 header = rd_be16(N.plain + 0x29);
    u16 settings = rd_be16(N.plain + 0xb4);
    if (header != 0xffff) wr_be16(N.plain + 0x29, (u16)(header + 1));
    if (settings != 0xffff) wr_be16(N.plain + 0xb4, (u16)(settings + 1));
    nfp_date_write(N.plain, 0x32, time(NULL));
}

static int nfp_has_area(void) { return (N.plain[0x2c] & 0x20) != 0; }

/* ---- HLE --------------------------------------------------------------------------- */
HLE(_ZN2nn3nfp10InitializeEv) {
    AcquireSRWLockExclusive(&N.lock);
    N.initialized = 1;
    N.state = NFP_INITIALIZED;
    N.mounted = 0;
    N.app_opened = 0;
    N.pending = 0;
    ReleaseSRWLockExclusive(&N.lock);
    c->x[0] = 0;
}

HLE(_ZN2nn3nfp8FinalizeEv) {
    AcquireSRWLockExclusive(&N.lock);
    N.initialized = 0;
    N.state = NFP_FINALIZED;
    N.mounted = 0;
    N.app_opened = 0;
    N.dialog_open = 0;
    N.pending = 0;
    ReleaseSRWLockExclusive(&N.lock);
    c->x[0] = 0;
}

HLE(_ZN2nn3nfp8GetStateEv) {
    AcquireSRWLockShared(&N.lock);
    c->x[0] = N.initialized ? 1 : 0;
    ReleaseSRWLockShared(&N.lock);
}
HLE(_ZN2nn3nfp10GetNfpStateEv) {
    AcquireSRWLockShared(&N.lock);
    c->x[0] = N.initialized ? 1 : 0;
    ReleaseSRWLockShared(&N.lock);
}

HLE(_ZN2nn3nfp11ListDevicesEPNS0_12DeviceHandleEPii) {
    if ((i32)c->x[2] < 1) { c->x[0] = NFP_WRONG_ARGUMENT; return; }
    AcquireSRWLockShared(&N.lock);
    int on = N.initialized;
    ReleaseSRWLockShared(&N.lock);
    if (!on) { c->x[0] = NFP_WRONG_STATE; return; }
    st64(c->x[0], 0);
    st32(c->x[1], 1);
    c->x[0] = 0;
}

HLE(_ZN2nn3nfp14GetDeviceStateERKNS0_12DeviceHandleE) {
    nfp_pump();
    AcquireSRWLockShared(&N.lock);
    c->x[0] = N.initialized ? (u32)N.state : (u32)NFP_UNAVAILABLE;
    ReleaseSRWLockShared(&N.lock);
}

HLE(_ZN2nn3nfp9GetNpadIdEPjRKNS0_12DeviceHandleE) {
    st32(c->x[0], 0);
    c->x[0] = 0;
}

HLE(_ZN2nn3nfp14StartDetectionERKNS0_12DeviceHandleE) {
    int open = 0;
    AcquireSRWLockExclusive(&N.lock);
    if (!N.initialized) { ReleaseSRWLockExclusive(&N.lock); c->x[0] = NFP_WRONG_STATE; return; }
    if (N.state == NFP_SEARCHING) { ReleaseSRWLockExclusive(&N.lock); c->x[0] = 0; return; }
    if (N.state == NFP_TAG_FOUND || N.state == NFP_TAG_MOUNTED) { ReleaseSRWLockExclusive(&N.lock); c->x[0] = 0; return; }
    N.state = NFP_SEARCHING;
    N.pending = 0;
    if (!N.dialog_open) { N.dialog_open = 1; open = 1; }
    ReleaseSRWLockExclusive(&N.lock);
    if (open && !nfp_show_dialog()) {
        AcquireSRWLockExclusive(&N.lock);
        N.dialog_open = 0;
        if (N.state == NFP_SEARCHING) N.state = NFP_INITIALIZED;
        ReleaseSRWLockExclusive(&N.lock);
    }
    c->x[0] = 0;
}

HLE(_ZN2nn3nfp13StopDetectionERKNS0_12DeviceHandleE) {
    AcquireSRWLockExclusive(&N.lock);
    if (N.state == NFP_SEARCHING) N.state = NFP_INITIALIZED;
    N.pending = 0;
    ReleaseSRWLockExclusive(&N.lock);
    c->x[0] = 0;
}

HLE(_ZN2nn3nfp5MountERKNS0_12DeviceHandleENS0_9ModelTypeE) {
    nfp_pump();
    AcquireSRWLockExclusive(&N.lock);
    if (!N.initialized) c->x[0] = NFP_WRONG_STATE;
    else if (N.state == NFP_TAG_MOUNTED) c->x[0] = 0;
    else if (N.state != NFP_TAG_FOUND) c->x[0] = N.state == NFP_TAG_REMOVED ? NFP_TAG_NOT_FOUND : NFP_WRONG_STATE;
    else { N.mounted = 1; N.state = NFP_TAG_MOUNTED; c->x[0] = 0; }
    ReleaseSRWLockExclusive(&N.lock);
}

HLE(_ZN2nn3nfp7UnmountERKNS0_12DeviceHandleE) {
    u64 e;
    AcquireSRWLockExclusive(&N.lock);
    if (N.mounted) { N.mounted = 0; N.app_opened = 0; N.state = NFP_TAG_REMOVED; }
    e = N.deactivate_event;
    ReleaseSRWLockExclusive(&N.lock);
    if (e) kernel_signal_event((u32)e);
    c->x[0] = 0;
}

HLE(_ZN2nn3nfp5FlushERKNS0_12DeviceHandleE) {
    u8 out[NFP_DUMP_SIZE];
    AcquireSRWLockExclusive(&N.lock);
    if (!N.mounted) { ReleaseSRWLockExclusive(&N.lock); c->x[0] = NFP_WRONG_STATE; return; }
    nfp_touch_stats();
    if (N.encrypted) nfp_pack(N.plain, N.raw, out);
    else memcpy(out, N.plain, NFP_DUMP_SIZE);
    int ok = nfp_write_file(N.path, out, N.file_size ? N.file_size : NFP_DUMP_SIZE);
    if (ok && N.encrypted) memcpy(N.raw, out, NFP_DUMP_SIZE);
    ReleaseSRWLockExclusive(&N.lock);
    if (!ok) fprintf(stderr, "[nfp] could not write %s\n", N.path);
    c->x[0] = ok ? 0 : NFP_WRITE_FAILED;
}

HLE(_ZN2nn3nfp7RestoreERKNS0_12DeviceHandleE) {
    char path[1024];
    AcquireSRWLockShared(&N.lock);
    int mounted = N.mounted;
    snprintf(path, sizeof path, "%s", N.path);
    ReleaseSRWLockShared(&N.lock);
    if (!mounted) { c->x[0] = NFP_WRONG_STATE; return; }
    if (!nfp_load_dump(path)) { c->x[0] = NFP_WRITE_FAILED; return; }
    AcquireSRWLockExclusive(&N.lock);
    N.mounted = 1;
    N.state = NFP_TAG_MOUNTED;
    ReleaseSRWLockExclusive(&N.lock);
    c->x[0] = 0;
}

/* TagInfo: 0x58 bytes; Uuid[10], UuidLength at 0xA, reserved[0x15], Protocol 0x20, TagType 0x24,
 * reserved[0x30]. The UID is the 7-byte NTAG serial at plain 0x1D4. */
HLE(_ZN2nn3nfp10GetTagInfoEPNS0_7TagInfoERKNS0_12DeviceHandleE) {
    nfp_pump();
    AcquireSRWLockShared(&N.lock);
    if (N.state != NFP_TAG_FOUND && N.state != NFP_TAG_MOUNTED) { ReleaseSRWLockShared(&N.lock); c->x[0] = NFP_TAG_NOT_FOUND; return; }
    u64 out = c->x[0];
    memset(P(void, out), 0, 0x58);
    memcpy(P(void, out), N.plain + 0x1d4, 7);
    st8(out + 0x0a, 7);
    st32(out + 0x20, 0xffffffffu);   /* Protocol::All */
    st32(out + 0x24, 0xffffffffu);   /* TagType::All */
    ReleaseSRWLockShared(&N.lock);
    c->x[0] = 0;
}

/* ModelInfo (libnx NfpModelInfo): u16 game+character id 0, character variant 2, series 3,
 * model number 4 (host endian), figure type 6, reserved 7..0x3F. From the plain ID entry at 0x1DC. */
HLE(_ZN2nn3nfp12GetModelInfoEPNS0_9ModelInfoERKNS0_12DeviceHandleE) {
    nfp_pump();
    AcquireSRWLockShared(&N.lock);
    if (N.state != NFP_TAG_FOUND && N.state != NFP_TAG_MOUNTED) { ReleaseSRWLockShared(&N.lock); c->x[0] = NFP_TAG_NOT_FOUND; return; }
    u64 out = c->x[0];
    memset(P(void, out), 0, 0x40);
    st16(out + 0, (u16)((u16)N.plain[0x1dc] << 8 | N.plain[0x1dd]));
    st8(out + 2, N.plain[0x1de]);                 /* character variant */
    st8(out + 3, N.plain[0x1e2]);                 /* series */
    st16(out + 4, rd_be16(N.plain + 0x1e0));      /* model number */
    st8(out + 6, N.plain[0x1df]);                 /* figure type */
    ReleaseSRWLockShared(&N.lock);
    c->x[0] = 0;
}

/* CommonInfo: AmiiboDate (s16 year, s8 month, s8 day), write counter, version,
 * application-area size, reserved[0x34]. */
HLE(_ZN2nn3nfp13GetCommonInfoEPNS0_10CommonInfoERKNS0_12DeviceHandleE) {
    nfp_pump();
    AcquireSRWLockShared(&N.lock);
    if (N.state != NFP_TAG_FOUND && N.state != NFP_TAG_MOUNTED) { ReleaseSRWLockShared(&N.lock); c->x[0] = NFP_TAG_NOT_FOUND; return; }
    u64 out = c->x[0];
    i16 year; i8 month, day;
    nfp_date_read(N.plain, 0x32, &year, &month, &day);
    memset(P(void, out), 0, 0x40);
    st16(out + 0, (u16)year);
    st8(out + 2, (u8)month);
    st8(out + 3, (u8)day);
    st16(out + 4, rd_be16(N.plain + 0xb4));
    st16(out + 6, 1);
    st32(out + 8, NFP_APP_SIZE);
    ReleaseSRWLockShared(&N.lock);
    c->x[0] = 0;
}

/* AdminInfo: the settings block converted to host byte order. */
HLE(_ZN2nn3nfp12GetAdminInfoEPNS0_9AdminInfoERKNS0_12DeviceHandleE) {
    nfp_pump();
    AcquireSRWLockShared(&N.lock);
    if (N.state != NFP_TAG_FOUND && N.state != NFP_TAG_MOUNTED) { ReleaseSRWLockShared(&N.lock); c->x[0] = NFP_TAG_NOT_FOUND; return; }
    u64 out = c->x[0];
    memset(P(void, out), 0, 0x40);
    st64(out + 0x00, rd_be64(N.plain + 0xac));            /* application program id */
    st32(out + 0x08, rd_be32(N.plain + 0xb6));            /* access id */
    st16(out + 0x0c, rd_be16(N.plain + 0x2e));            /* settings CRC counter */
    st8(out + 0x0e, (u8)((N.plain[0x2c] >> 4) & 3));      /* AmiiboFlag bits */
    st8(out + 0x0f, 2);                                   /* amiibo version */
    st8(out + 0x10, nfp_has_area() ? 3 : 0xff);           /* application area version */
    ReleaseSRWLockShared(&N.lock);
    c->x[0] = 0;
}

static size_t nfp_utf16be(const u8 *in, size_t chars, char *out, size_t cap) {
    size_t o = 0;
    for (size_t i = 0; i < chars; i++) {
        u32 cp = (u32)in[2 * i] << 8 | in[2 * i + 1];
        if (!cp) break;
        u8 tmp[4]; size_t n;
        if (cp < 0x80) { tmp[0] = (u8)cp; n = 1; }
        else if (cp < 0x800) { tmp[0] = (u8)(0xc0 | (cp >> 6)); tmp[1] = (u8)(0x80 | (cp & 0x3f)); n = 2; }
        else { tmp[0] = (u8)(0xe0 | (cp >> 12)); tmp[1] = (u8)(0x80 | ((cp >> 6) & 0x3f)); tmp[2] = (u8)(0x80 | (cp & 0x3f)); n = 3; }
        if (o + n >= cap) break;
        memcpy(out + o, tmp, n); o += n;
    }
    if (cap) out[o] = 0;
    return o;
}

/* RegisterInfo: MiiCharInfo[0x58], first-write date, UTF-8 nickname[0x29], font region,
 * reserved[0x7A]. The amiibo's Mii is the plain settings' 0x20..0x78. */
HLE(_ZN2nn3nfp15GetRegisterInfoEPNS0_12RegisterInfoERKNS0_12DeviceHandleE) {
    nfp_pump();
    AcquireSRWLockShared(&N.lock);
    if (N.state != NFP_TAG_FOUND && N.state != NFP_TAG_MOUNTED) { ReleaseSRWLockShared(&N.lock); c->x[0] = NFP_TAG_NOT_FOUND; return; }
    u64 out = c->x[0];
    i16 year; i8 month, day;
    memset(P(void, out), 0, 0x100);
    memcpy(P(void, out), N.plain + 0x4c, 0x58);               /* plain 0x2C + settings 0x20 */
    nfp_date_read(N.plain, 0x30, &year, &month, &day);       /* settings 0x04 */
    st16(out + 0x58, (u16)year);
    st8(out + 0x5a, (u8)month);
    st8(out + 0x5b, (u8)day);
    nfp_utf16be(N.plain + 0x38, 10, (char *)P(void, out + 0x5c), 0x29);
    st8(out + 0x85, 0);                                      /* font region (unknown here) */
    ReleaseSRWLockShared(&N.lock);
    c->x[0] = 0;
}

HLE(_ZN2nn3nfp19OpenApplicationAreaERKNS0_12DeviceHandleEj) {
    u32 access = (u32)c->x[1];
    AcquireSRWLockExclusive(&N.lock);
    if (!N.mounted) c->x[0] = NFP_WRONG_STATE;
    else if (!nfp_has_area()) c->x[0] = NFP_AREA_NULL;
    else if (rd_be32(N.plain + 0xb6) != access) c->x[0] = NFP_AREA_WRONG_ID;
    else { N.app_opened = 1; c->x[0] = 0; }
    ReleaseSRWLockExclusive(&N.lock);
}

HLE(_ZN2nn3nfp18GetApplicationAreaEPvPmRKNS0_12DeviceHandleEm) {
    u64 out = c->x[0], sizep = c->x[1], max = c->x[3];
    AcquireSRWLockShared(&N.lock);
    if (!N.mounted || !N.app_opened || !nfp_has_area()) c->x[0] = NFP_AREA_NULL;
    else if (max < NFP_APP_SIZE) c->x[0] = NFP_WRONG_ARGUMENT;
    else {
        memcpy(P(void, out), N.plain + NFP_APP_OFFSET, NFP_APP_SIZE);
        if (sizep) st64(sizep, NFP_APP_SIZE);
        c->x[0] = 0;
    }
    ReleaseSRWLockShared(&N.lock);
}

HLE(_ZN2nn3nfp22GetApplicationAreaSizeERKNS0_12DeviceHandleEPj) {
    u64 out = c->x[1];
    AcquireSRWLockShared(&N.lock);
    if (!N.mounted) c->x[0] = NFP_WRONG_STATE;
    else if (!nfp_has_area()) c->x[0] = NFP_AREA_NULL;
    else { if (out) st32(out, NFP_APP_SIZE); c->x[0] = 0; }
    ReleaseSRWLockShared(&N.lock);
}

HLE(_ZN2nn3nfp21ExistsApplicationAreaERKNS0_12DeviceHandleEPb) {
    u64 out = c->x[1];
    AcquireSRWLockShared(&N.lock);
    if (!N.mounted) c->x[0] = NFP_WRONG_STATE;
    else { if (out) st8(out, nfp_has_area() ? 1 : 0); c->x[0] = 0; }
    ReleaseSRWLockShared(&N.lock);
}

HLE(_ZN2nn3nfp21DeleteApplicationAreaERKNS0_12DeviceHandleE) {
    AcquireSRWLockExclusive(&N.lock);
    if (!N.mounted) c->x[0] = NFP_WRONG_STATE;
    else if (!nfp_has_area()) c->x[0] = NFP_AREA_NULL;
    else {
        N.plain[0x2c] &= (u8)~0x20;
        memset(N.plain + 0xb6, 0, 4);
        memset(N.plain + NFP_APP_OFFSET, 0, NFP_APP_SIZE);
        N.app_opened = 0;
        c->x[0] = 0;
    }
    ReleaseSRWLockExclusive(&N.lock);
}

HLE(_ZN2nn3nfp18SetApplicationAreaERKNS0_12DeviceHandleEPKvm) {
    u64 src = c->x[1], n = c->x[2];
    AcquireSRWLockExclusive(&N.lock);
    if (!N.mounted || !N.app_opened || !nfp_has_area()) { ReleaseSRWLockExclusive(&N.lock); c->x[0] = NFP_AREA_NULL; return; }
    if (n > NFP_APP_SIZE) { ReleaseSRWLockExclusive(&N.lock); c->x[0] = NFP_WRONG_ARGUMENT; return; }
    memcpy(N.plain + NFP_APP_OFFSET, P(void, src), n);
    if (n < NFP_APP_SIZE) memset(N.plain + NFP_APP_OFFSET + n, 0, NFP_APP_SIZE - n);
    ReleaseSRWLockExclusive(&N.lock);
    c->x[0] = 0;
}

static void nfp_create_area(Cpu *c, int replace) {
    u64 info = c->x[1];
    u32 access = ld32(info + 0), n = ld32(info + 0x10);
    u64 src = ld64(info + 8);
    AcquireSRWLockExclusive(&N.lock);
    if (!N.mounted) { ReleaseSRWLockExclusive(&N.lock); c->x[0] = NFP_WRONG_STATE; return; }
    if (!replace && nfp_has_area()) {
        ReleaseSRWLockExclusive(&N.lock); c->x[0] = NFP_AREA_EXISTS; return;
    }
    if (n > NFP_APP_SIZE) { ReleaseSRWLockExclusive(&N.lock); c->x[0] = NFP_WRONG_ARGUMENT; return; }
    N.plain[0x2c] |= 0x20;
    wr_be32(N.plain + 0xb6, access);
    if (src && n) memcpy(N.plain + NFP_APP_OFFSET, P(void, src), n);
    else if (n) memset(N.plain + NFP_APP_OFFSET, 0, n);
    if (n < NFP_APP_SIZE) memset(N.plain + NFP_APP_OFFSET + n, 0, NFP_APP_SIZE - n);
    N.app_opened = 1;
    ReleaseSRWLockExclusive(&N.lock);
    c->x[0] = 0;
}

HLE(_ZN2nn3nfp21CreateApplicationAreaERKNS0_12DeviceHandleERKNS0_25ApplicationAreaCreateInfoE) {
    nfp_create_area(c, 0);
}
HLE(_ZN2nn3nfp23RecreateApplicationAreaERKNS0_12DeviceHandleERKNS0_25ApplicationAreaCreateInfoE) {
    nfp_create_area(c, 1);
}

/* Events: made once each, signalled when a dump appears (activate) or the tag is unmounted
 * (deactivate). Availability never changes here after initialization. */
static void nfp_event(Cpu *c, u64 event, u64 *slot) {
    if (event && !*slot) *slot = rt_attach_system_event(c, event, 0);   /* libnx: autoclear off */
    c->x[0] = 0;
}
HLE(_ZN2nn3nfp29AttachAvailabilityChangeEventEPNS_2os15SystemEventTypeE) { nfp_event(c, c->x[0], &N.availability_event); }
HLE(_ZN2nn3nfp19AttachActivateEventEPNS_2os15SystemEventTypeERKNS0_12DeviceHandleE) { nfp_event(c, c->x[0], &N.activate_event); }
HLE(_ZN2nn3nfp21AttachDeactivateEventEPNS_2os15SystemEventTypeERKNS0_12DeviceHandleE) { nfp_event(c, c->x[0], &N.deactivate_event); }

/* The settings applets on the console are not implemented; the game's own amiibo screens use the
 * calls above. Failing these keeps a caller on the normal path instead of pretending to have
 * started a settings UI. */
HLE(_ZN2nn3nfp13StartRestorerEPNS0_12DeviceHandleERKNS0_24AmiiboSettingsStartParamERKNS0_7TagInfoE) { c->x[0] = RESULT(124, 300); }
HLE(_ZN2nn3nfp19StartGameDataEraserEPNS0_12DeviceHandleERKNS0_24AmiiboSettingsStartParamERKNS0_7TagInfoE) { c->x[0] = RESULT(124, 300); }
HLE(_ZN2nn3nfp29StartNicknameAndOwnerSettingsEPNS0_12DeviceHandleEPbPNS0_12RegisterInfoERKNS0_24AmiiboSettingsStartParamERKNS0_7TagInfoE) { c->x[0] = RESULT(124, 300); }
HLE(_ZN2nn3nfp29StartNicknameAndOwnerSettingsEPNS0_12DeviceHandleEPbPNS0_12RegisterInfoERKNS0_24AmiiboSettingsStartParamERKNS0_7TagInfoERKS4_) { c->x[0] = RESULT(124, 300); }
