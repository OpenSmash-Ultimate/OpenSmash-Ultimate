/* Ephemeral per-process stream encryption for temporary session-only borrowed mods.
 * Key lives only in process RAM (passed to child mod_share.py / live_table.py via
 * SSBU_SESSION_KEY env var, never written to disk). Avoids Windows EFS certificate
 * backup popups and works on all Windows editions and filesystems.
 *
 * Cipher: 4096-byte page-addressed SHA-256 keystream:
 *   page_key[32] = SHA-256(session_key[32] || le64(offset >> 12))
 *   byte at offset `pos` ^= page_key[pos & 31]
 * Supports O(1) random-access decryption in hle_fs.c open_add_read(). */
#pragma once
#ifdef _WIN32
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <windows.h>
#ifndef _CRT_RAND_S   /* (stdlib.h may have been read before without it) */
errno_t __cdecl rand_s(unsigned int *value);
#endif

static void sc_sha256_compress(uint32_t h[8], const uint8_t blk[64]) {
    static const uint32_t K[64] = {
        0x428a2f98u,0x71374491u,0xb5c0fbcfu,0xe9b5dba5u,0x3956c25bu,0x59f111f1u,0x923f82a4u,0xab1c5ed5u,
        0xd807aa98u,0x12835b01u,0x243185beu,0x550c7dc3u,0x72be5d74u,0x80deb1feu,0x9bdc06a7u,0xc19bf174u,
        0xe49b69c1u,0xefbe4786u,0x0fc19dc6u,0x240ca1ccu,0x2de92c6fu,0x4a7484aau,0x5cb0a9dcu,0x76f988dau,
        0x983e5152u,0xa831c66du,0xb00327c8u,0xbf597fc7u,0xc6e00bf3u,0xd5a79147u,0x06ca6351u,0x14292967u,
        0x27b70a85u,0x2e1b2138u,0x4d2c6dfcu,0x53380d13u,0x650a7354u,0x766a0abbu,0x81c2c92eu,0x92722c85u,
        0xa2bfe8a1u,0xa81a664bu,0xc24b8b70u,0xc76c51a3u,0xd192e819u,0xd6990624u,0xf40e3585u,0x106aa070u,
        0x19a4c116u,0x1e376c08u,0x2748774cu,0x34b0bcb5u,0x391c0cb3u,0x4ed8aa4au,0x5b9cca4fu,0x682e6ff3u,
        0x748f82eeu,0x78a5636fu,0x84c87814u,0x8cc70208u,0x90befffau,0xa4506cebu,0xbef9a3f7u,0xc67178f2u
    };
    uint32_t w[64];
    for (int i = 0; i < 16; i++)
        w[i] = ((uint32_t)blk[4*i]<<24)|((uint32_t)blk[4*i+1]<<16)|((uint32_t)blk[4*i+2]<<8)|blk[4*i+3];
    for (int i = 16; i < 64; i++) {
        uint32_t s0 = ((w[i-15]>>7)|(w[i-15]<<25)) ^ ((w[i-15]>>18)|(w[i-15]<<14)) ^ (w[i-15]>>3);
        uint32_t s1 = ((w[i-2]>>17)|(w[i-2]<<15)) ^ ((w[i-2]>>19)|(w[i-2]<<13)) ^ (w[i-2]>>10);
        w[i] = w[i-16] + s0 + w[i-7] + s1;
    }
    uint32_t a=h[0],b=h[1],c=h[2],d=h[3],e=h[4],f=h[5],g=h[6],j=h[7];
    for (int i = 0; i < 64; i++) {
        uint32_t S1 = ((e>>6)|(e<<26)) ^ ((e>>11)|(e<<21)) ^ ((e>>25)|(e<<7));
        uint32_t ch = (e & f) ^ ((~e) & g);
        uint32_t t1 = j + S1 + ch + K[i] + w[i];
        uint32_t S0 = ((a>>2)|(a<<30)) ^ ((a>>13)|(a<<19)) ^ ((a>>22)|(a<<10));
        uint32_t maj = (a & b) ^ (a & c) ^ (b & c);
        uint32_t t2 = S0 + maj;
        j=g; g=f; f=e; e=d+t1; d=c; c=b; b=a; a=t1+t2;
    }
    h[0]+=a; h[1]+=b; h[2]+=c; h[3]+=d; h[4]+=e; h[5]+=f; h[6]+=g; h[7]+=j;
}

static void sc_sha256(const uint8_t *msg, size_t len, uint8_t out[32]) {
    uint32_t h[8] = {
        0x6a09e667u,0xbb67ae85u,0x3c6ef372u,0xa54ff53au,0x510e527fu,0x9b05688cu,0x1f83d9abu,0x5be0cd19u
    };
    size_t off = 0;
    while (len - off >= 64) { sc_sha256_compress(h, msg + off); off += 64; }
    uint8_t blk[64];
    memset(blk, 0, sizeof blk);
    size_t rem = len - off;
    if (rem) memcpy(blk, msg + off, rem);
    blk[rem] = 0x80;
    if (rem >= 56) { sc_sha256_compress(h, blk); memset(blk, 0, sizeof blk); }
    uint64_t bits = (uint64_t)len * 8;
    for (int i = 0; i < 8; i++) blk[63 - i] = (uint8_t)(bits >> (8 * i));
    sc_sha256_compress(h, blk);
    for (int i = 0; i < 8; i++) {
        out[4*i] = (uint8_t)(h[i]>>24); out[4*i+1] = (uint8_t)(h[i]>>16);
        out[4*i+2] = (uint8_t)(h[i]>>8); out[4*i+3] = (uint8_t)h[i];
    }
}

static void sc_sha256_block(const uint8_t *msg, size_t len, uint8_t out[32]) {
    sc_sha256(msg, len, out);
}

static void sc_hex_bytes(char *out, const uint8_t *b, size_t n) {
    static const char HEX[] = "0123456789abcdef";
    for (size_t i = 0; i < n; i++) { out[2*i] = HEX[b[i] >> 4]; out[2*i+1] = HEX[b[i] & 15]; }
    out[2*n] = 0;
}

/* Opaque on-disk paths for temporary session-only borrowed mods: neither the
 * mod's folder name nor its relative filenames appear anywhere on disk. */
static const char *session_borrow_dir(char *out, size_t cap, const char *run, const char *name) {
    uint8_t h[32];
    char id[17];
    sc_sha256((const uint8_t *)name, strlen(name), h);
    sc_hex_bytes(id, h, 8);
    snprintf(out, cap, "%s/borrowed/b_%s", run, id);
    return out;
}

static const char *session_borrow_file(char *out, size_t cap, const char *run, const char *name, const char *rel) {
    char dir[1200], norm[512], fid[25];
    uint8_t h[32];
    session_borrow_dir(dir, sizeof dir, run, name);
    while (*rel == '/' || *rel == '\\') rel++;
    size_t n = 0;
    for (; rel[n] && n + 1 < sizeof norm; n++) {
        unsigned char c = (unsigned char)rel[n];
        if (c == '\\') c = '/';
        else if (c >= 'A' && c <= 'Z') c = (unsigned char)(c - 'A' + 'a');
        norm[n] = (char)c;
    }
    norm[n] = 0;
    sc_sha256((const uint8_t *)norm, n, h);
    sc_hex_bytes(fid, h, 12);
    snprintf(out, cap, "%s/d/%s.dat", dir, fid);
    return out;
}

static int sc_hex_val(char c) {
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    if (c >= 'A' && c <= 'F') return c - 'A' + 10;
    return -1;
}

static int session_crypt_key(uint8_t key[32]) {
    char hex[80] = "";
    DWORD n = GetEnvironmentVariableA("SSBU_SESSION_KEY", hex, sizeof hex);
    if (n == 64) {
        for (int i = 0; i < 32; i++) {
            int hi = sc_hex_val(hex[2*i]), lo = sc_hex_val(hex[2*i+1]);
            if (hi < 0 || lo < 0) return 0;
            key[i] = (uint8_t)((hi << 4) | lo);
        }
        return 1;
    }
    return 0;
}

static void session_crypt_init(void) {
    uint8_t key[32];
    if (session_crypt_key(key)) return;
    unsigned int r;
    for (int i = 0; i < 8; i++) {
        if (rand_s(&r) != 0) r = (unsigned int)(GetTickCount64() ^ (uintptr_t)&key ^ (unsigned)(i * 2654435761u));
        memcpy(key + 4 * i, &r, 4);
    }
    static const char HEX[] = "0123456789abcdef";
    char hex[65];
    for (int i = 0; i < 32; i++) { hex[2*i] = HEX[key[i] >> 4]; hex[2*i+1] = HEX[key[i] & 15]; }
    hex[64] = 0;
    SetEnvironmentVariableA("SSBU_SESSION_KEY", hex);
}

static int session_crypt_xor(uint8_t *buf, uint64_t size, uint64_t off) {
    uint8_t key[32];
    if (!session_crypt_key(key)) return 0;
    uint8_t in[40], pk[32];
    memcpy(in, key, 32);
    uint64_t cur_page = ~0ull;
    for (uint64_t i = 0; i < size; i++) {
        uint64_t pos = off + i;
        uint64_t page = pos >> 12;
        if (page != cur_page) {
            cur_page = page;
            for (int k = 0; k < 8; k++) in[32 + k] = (uint8_t)(page >> (8 * k));
            sc_sha256_block(in, 40, pk);
        }
        buf[i] ^= pk[pos & 31];
    }
    return 1;
}
#else   /* session-only sharing is Windows only: nothing is ever borrowed elsewhere */
#include <stddef.h>
#include <stdint.h>
static inline const char *session_borrow_dir(char *out, size_t cap, const char *run, const char *name) {
    (void)run; (void)name;
    if (cap) *out = 0;
    return out;
}
static inline const char *session_borrow_file(char *out, size_t cap, const char *run, const char *name, const char *rel) {
    (void)rel;
    return session_borrow_dir(out, cap, run, name);
}
static inline int session_crypt_xor(uint8_t *buf, uint64_t size, uint64_t off) { (void)buf; (void)size; (void)off; return 0; }
#endif
