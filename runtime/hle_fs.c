/* nn::fs, natively.
 *
 *   rom:     the game's RomFS, read in place from its NCA (the section is not encrypted), so
 *            the 16.9 GB data.arc is served by positional reads with no extraction; or, with
 *            an update applied (tools/update.py), pieced together from several files by a
 *            layer map - the base's NCA and the update's own data
 *   arc:     ARCropolis' read-only view of the original files inside data.arc
 *   save:    save data, a host folder per user (native-port/save/<user>), journaled as on the
 *            console: nothing the game writes reaches that folder before nn::fs::Commit, and a
 *            commit lands whole or not at all (see "the save data journal" below)
 *   cache:   cache storage, a host folder (native-port/cache), written directly
 *
 * Paths are "<mount>:/<path>". Handles are indices into a table; reads are positional, so
 * any number of game threads can read at once. Results use the SDK's file-system codes so
 * the game's own error handling (first boot: no save yet, and so on) takes its usual paths. */
#define _CRT_SECURE_NO_WARNINGS
#include <stdio.h>
#include <stdlib.h>

#include "host.h"
#include "links.h"
#include "swap.h"
#include "arc_settings.h"
#include "language.h"     /* (the save's text language) */
#include "mod_refresh.h"

#ifndef _WIN32   /* (the save journal's few calls Windows has no stand-in for in runtime/linux) */
#include <fcntl.h>
#include <signal.h>
#include <sys/file.h>
#include <unistd.h>
#endif

#define R_PATH_NOT_FOUND RESULT(2, 1)
#define R_PATH_EXISTS RESULT(2, 2)
#define R_OUT_OF_RANGE RESULT(2, 3005)
#define R_NOT_MOUNTED RESULT(2, 1001)
#define R_TOO_MANY_HANDLES RESULT(2, 6604)
#define R_INVALID_HANDLE RESULT(2, 6602)
#define R_MOUNT_EXISTS RESULT(2, 60)
#define R_UNSUPPORTED RESULT(2, 6300)
#define R_WRITE_FILE_OPEN RESULT(2, 6457)   /* Commit while a file of the mount is open for writing */
#define R_HOST_FAILURE RESULT(2, 500)       /* (no console counterpart: the PC refused a save file operation) */

enum { DIR_ENTRY = 0, FILE_ENTRY = 1 };          /* nn::fs::DirectoryEntryType */
enum { OPEN_READ = 1, OPEN_WRITE = 2, OPEN_APPEND = 4 };
enum { LIST_DIRS = 1, LIST_FILES = 2 };

/* ---- the RomFS -------------------------------------------------------------------- */
/* A layer: image bytes [at, the next layer's at) are source `src` from `off` on (LAYER_ZERO:
 * zeros). The map file (tools/nca.py write_layers): "SSBUROM1", u64 image size, u32 count,
 * u32 0, then the layers in image order. */
typedef struct { u64 at, off; u32 src, pad; } RomLayer;
#define LAYER_ZERO 0xFFFFFFFFu
#define ROM_SOURCES 8

static struct {
    HANDLE file;
    u64 base;           /* plain: where the RomFS image starts in the NCA */
    HANDLE sources[ROM_SOURCES];   /* layered: the files the layers come from */
    RomLayer *layers;
    u32 nlayers;
    u64 size;           /* layered: the image's size */
    u8 *dirs, *files;   /* directory and file metadata tables */
    u64 data;           /* file data offset within the image */
} rom;

typedef struct { u32 parent, sibling, child_dir, child_file, hash, name_len; char name[]; } RomDir;
typedef struct { u32 parent, sibling; u64 offset, size; u32 hash, name_len; char name[]; } RomFile;
#define NONE 0xFFFFFFFFu

void rb_guest_writing(void *p, u64 n);   /* (hle_rb_state.c: the rollback state map's read-only pages opened for the system's write) */
static int pread_all(HANDLE h, u64 offset, void *buf, u64 size) {
    u8 *p = buf;
    rb_guest_writing(buf, size);
    while (size) {
        OVERLAPPED o = {0};
        o.Offset = (DWORD)offset;
        o.OffsetHigh = (DWORD)(offset >> 32);
        DWORD chunk = size > (1u << 30) ? (1u << 30) : (DWORD)size, got = 0;
        if (!ReadFile(h, p, chunk, &got, &o) || !got) return 0;
        p += got; offset += got; size -= got;
    }
    return 1;
}


/* ---- a source that is the game's own encrypted file, read in place (romfs.crypt) -----------------------------
 * The game as the Switch stores it has its RomFS section encrypted (AES-128-CTR); the installer used to decrypt
 * it into a copy (14 GB) for the reads above. With SSBU_DATA_IN_PLACE=1 at install (tools/build_game.py,
 * tools/nca.py --in-place) there is no copy: romfs.cfg names the game's own file and romfs.crypt, beside it,
 * lists that file's encrypted bytes: "<file>\t<from>\t<to>\t<nca>\t<key>\t<counter>" for file bytes [from, to),
 * the counter block of a byte being <counter> (8 bytes) then (offset - <nca>) / 16, big-endian. What is read of
 * those bytes is decrypted here, with the processor's AES instructions, or by rom_aes_plain_* below where there are
 * none: a few processors that run the game never had them, and a PC's BIOS or a virtual machine can turn them off on
 * any other (0.6.4-rc.5: a 12th generation Intel, stopped at every start by an instruction that was not there). Without
 * a romfs.crypt nothing here runs. Its first line, "#romfs.crypt\t<lines>\t<crc32>" (tools/nca.py crypt_sum), says how
 * many there are: one lost or damaged would leave encrypted bytes taken for the game's. */
enum { ROM_SAMPLE_MAX = 65536 };
typedef struct { u64 from, to, nca; u8 rk[11][16]; u8 ctr[8]; } RomCrypt;
/* The game's key is not left on the stack: a crash report holds the words around the stack pointer (host.c). So the readers
 * below take each round key from where it is kept (rk: at any address, no aligned load) and make no copy of them; a key is
 * read in there and its round keys are worked out there, in functions of their own (noinline, and given
 * rk alone: the compiler keeps values on the stack by itself, or hands them over there, where no wiping reaches them); and its text is wiped (volatile: that may not be left out). */
static inline u32 rom_aes_word(const u8 *p) { u32 w; memcpy(&w, p, 4); return w; }
static inline void rom_aes_put(u8 *p, u32 w) { memcpy(p, &w, 4); }
static inline void rom_wipe(void *p, u64 n) { for (volatile u8 *q = p; n--;) *q++ = 0; }
static struct { RomCrypt *v; u32 n; } rom_crypt[ROM_SOURCES + 1];   /* by source; the last: the plain image's file. In order, none over another: an update read in place has thousands, searched */
static char rom_paths[ROM_SOURCES + 1][1024];

#if defined(__x86_64__) || defined(_M_X64)
#include <immintrin.h>
#ifdef _WIN32
#include <intrin.h>
#else
#include <cpuid.h>
#endif
#define ROM_AES __attribute__((target("aes,sse4.1")))
static int rom_aes_ok(void) {
#ifdef _WIN32
    int r[4];
    __cpuid(r, 1);
    return (r[2] >> 25) & 1;
#else
    unsigned a, b, c, d;
    return __get_cpuid(1, &a, &b, &c, &d) && ((c >> 25) & 1);
#endif
}
ROM_AES static __m128i rom_aes_next(__m128i k, __m128i g) {
    g = _mm_shuffle_epi32(g, 0xFF);
    k = _mm_xor_si128(k, _mm_slli_si128(k, 4));
    k = _mm_xor_si128(k, _mm_slli_si128(k, 4));
    k = _mm_xor_si128(k, _mm_slli_si128(k, 4));
    return _mm_xor_si128(k, g);
}
ROM_AES __attribute__((noinline)) static void rom_aes_key(u8 rk[11][16]) {   /* (rk[0]: the key) */
    __m128i k = _mm_loadu_si128((const __m128i *)rk[0]);
#define ROM_AES_STEP(i, rcon) k = rom_aes_next(k, _mm_aeskeygenassist_si128(k, rcon)); _mm_storeu_si128((__m128i *)rk[i], k);
    ROM_AES_STEP(1, 0x01) ROM_AES_STEP(2, 0x02) ROM_AES_STEP(3, 0x04) ROM_AES_STEP(4, 0x08) ROM_AES_STEP(5, 0x10)
    ROM_AES_STEP(6, 0x20) ROM_AES_STEP(7, 0x40) ROM_AES_STEP(8, 0x80) ROM_AES_STEP(9, 0x1B) ROM_AES_STEP(10, 0x36)
#undef ROM_AES_STEP
}
ROM_AES static __m128i rom_aes_counter(const RomCrypt *c, u64 block) {
    u8 iv[16];
    memcpy(iv, c->ctr, 8);
    for (int i = 0; i < 8; i++) iv[8 + i] = (u8)(block >> (56 - 8 * i));
    return _mm_loadu_si128((const __m128i *)iv);
}
/* p[0..n): the bytes at offset pos of the NCA, decrypted in place (CTR: the same for encrypting). */
ROM_AES static void rom_aes_ctr(const RomCrypt *c, u64 pos, u8 *p, u64 n) {
#define ROM_RK(i) _mm_loadu_si128((const __m128i *)c->rk[i])
    u64 block = pos >> 4;
    u32 skip = (u32)(pos & 15);
    while (n) {
        if (!skip && n >= 64) {   /* four blocks at a time: the processor runs their rounds side by side */
            __m128i s0 = _mm_xor_si128(rom_aes_counter(c, block), ROM_RK(0)), s1 = _mm_xor_si128(rom_aes_counter(c, block + 1), ROM_RK(0));
            __m128i s2 = _mm_xor_si128(rom_aes_counter(c, block + 2), ROM_RK(0)), s3 = _mm_xor_si128(rom_aes_counter(c, block + 3), ROM_RK(0));
            for (int i = 1; i < 10; i++) {
                s0 = _mm_aesenc_si128(s0, ROM_RK(i)); s1 = _mm_aesenc_si128(s1, ROM_RK(i));
                s2 = _mm_aesenc_si128(s2, ROM_RK(i)); s3 = _mm_aesenc_si128(s3, ROM_RK(i));
            }
            s0 = _mm_aesenclast_si128(s0, ROM_RK(10)); s1 = _mm_aesenclast_si128(s1, ROM_RK(10));
            s2 = _mm_aesenclast_si128(s2, ROM_RK(10)); s3 = _mm_aesenclast_si128(s3, ROM_RK(10));
            __m128i *q = (__m128i *)p;
            _mm_storeu_si128(q, _mm_xor_si128(_mm_loadu_si128(q), s0));
            _mm_storeu_si128(q + 1, _mm_xor_si128(_mm_loadu_si128(q + 1), s1));
            _mm_storeu_si128(q + 2, _mm_xor_si128(_mm_loadu_si128(q + 2), s2));
            _mm_storeu_si128(q + 3, _mm_xor_si128(_mm_loadu_si128(q + 3), s3));
            p += 64; n -= 64; block += 4;
            continue;
        }
        __m128i s = _mm_xor_si128(rom_aes_counter(c, block), ROM_RK(0));
        for (int i = 1; i < 10; i++) s = _mm_aesenc_si128(s, ROM_RK(i));
        s = _mm_aesenclast_si128(s, ROM_RK(10));
        u8 ks[16];
        _mm_storeu_si128((__m128i *)ks, s);
        u32 m = 16 - skip < n ? 16 - skip : (u32)n;
        for (u32 i = 0; i < m; i++) p[i] ^= ks[skip + i];
        p += m; n -= m; skip = 0; block++;
    }
#undef ROM_RK
}
#elif defined(__APPLE__) && defined(__aarch64__)
/* The same with Arm's AES instructions, which every Apple silicon processor has (-mcpu=apple-m1 turns them on). aese is
 * the round key's xor, then the bytes' substitution and the rows' shift; aesmc the columns' mix: so a block's rounds
 * take the keys one step earlier than x86's aesenc, and the last key is xored by itself. */
#include <arm_neon.h>
static int rom_aes_ok(void) { return 1; }
__attribute__((noinline)) static void rom_aes_key(u8 rk[11][16]) {   /* (rk[0]: the key) */
    for (int i = 1, rcon = 1; i < 11; i++, rcon = rcon << 1 ^ (rcon >> 7) * 0x11B) {
        const u8 *p = rk[i - 1];
        u8 *q = rk[i];
        u32 t;
        /* (four equal columns: the rows' shift changes nothing, which leaves the substitution alone) */
        t = vgetq_lane_u32(vreinterpretq_u32_u8(vaeseq_u8(vreinterpretq_u8_u32(vdupq_n_u32(rom_aes_word(p + 12))), vdupq_n_u8(0))), 0);
        rom_aes_put(q, rom_aes_word(p) ^ (t >> 8 | t << 24) ^ (u32)rcon);
        for (int j = 4; j < 16; j += 4) rom_aes_put(q + j, rom_aes_word(p + j) ^ rom_aes_word(q + j - 4));
    }
}
static inline uint8x16_t rom_aes_counter(uint8x16_t iv, u64 block) {
    return vreinterpretq_u8_u64(vsetq_lane_u64(__builtin_bswap64(block), vreinterpretq_u64_u8(iv), 1));
}
/* p[0..n): the bytes at offset pos of the NCA, decrypted in place (CTR: the same for encrypting). */
static void rom_aes_ctr(const RomCrypt *c, u64 pos, u8 *p, u64 n) {
#define ROM_RK(i) vld1q_u8(c->rk[i])
    uint8x16_t iv = vcombine_u8(vld1_u8(c->ctr), vdup_n_u8(0));
    u64 block = pos >> 4;
    u32 skip = (u32)(pos & 15);
    while (n) {
        if (!skip && n >= 64) {   /* four blocks at a time: the processor runs their rounds side by side */
            uint8x16_t s0 = rom_aes_counter(iv, block), s1 = rom_aes_counter(iv, block + 1);
            uint8x16_t s2 = rom_aes_counter(iv, block + 2), s3 = rom_aes_counter(iv, block + 3);
            for (int i = 0; i < 9; i++) {
                s0 = vaesmcq_u8(vaeseq_u8(s0, ROM_RK(i))); s1 = vaesmcq_u8(vaeseq_u8(s1, ROM_RK(i)));
                s2 = vaesmcq_u8(vaeseq_u8(s2, ROM_RK(i))); s3 = vaesmcq_u8(vaeseq_u8(s3, ROM_RK(i)));
            }
            s0 = veorq_u8(vaeseq_u8(s0, ROM_RK(9)), ROM_RK(10)); s1 = veorq_u8(vaeseq_u8(s1, ROM_RK(9)), ROM_RK(10));
            s2 = veorq_u8(vaeseq_u8(s2, ROM_RK(9)), ROM_RK(10)); s3 = veorq_u8(vaeseq_u8(s3, ROM_RK(9)), ROM_RK(10));
            vst1q_u8(p, veorq_u8(vld1q_u8(p), s0)); vst1q_u8(p + 16, veorq_u8(vld1q_u8(p + 16), s1));
            vst1q_u8(p + 32, veorq_u8(vld1q_u8(p + 32), s2)); vst1q_u8(p + 48, veorq_u8(vld1q_u8(p + 48), s3));
            p += 64; n -= 64; block += 4;
            continue;
        }
        uint8x16_t s = rom_aes_counter(iv, block);
        for (int i = 0; i < 9; i++) s = vaesmcq_u8(vaeseq_u8(s, ROM_RK(i)));
        u8 ks[16];
        vst1q_u8(ks, veorq_u8(vaeseq_u8(s, ROM_RK(9)), ROM_RK(10)));
        u32 m = 16 - skip < n ? 16 - skip : (u32)n;
        for (u32 i = 0; i < m; i++) p[i] ^= ks[skip + i];
        p += m; n -= m; skip = 0; block++;
    }
#undef ROM_RK
}
#else
static int rom_aes_ok(void) { return 0; }
static void rom_aes_key(u8 rk[11][16]) { (void)rk; }
static void rom_aes_ctr(const RomCrypt *c, u64 pos, u8 *p, u64 n) { (void)c; (void)pos; (void)p; (void)n; }
#endif

#if defined(__APPLE__) && defined(__aarch64__)
#define rom_crypt_choose() ((void)rom_aes_ok())   /* (every Apple silicon processor has the instructions) */
#define rom_crypt_key rom_aes_key
#define rom_crypt_ctr rom_aes_ctr
#else
/* The same in plain C, for a processor without the instructions: about 10 times slower (300 MB a second on a Zen 2). A
 * round is four table look-ups a column (the bytes' substitution and the columns' mix in one). Same round keys, byte for byte. */
static int rom_aes_plain;   /* chosen once, by rom_crypt_choose, before anything is read: 1, the functions here */
static u8 rom_aes_sub[256];
static u32 rom_aes_mix[4][256];   /* a substituted byte's part of its column, by the row it came from */
static void rom_aes_plain_tables(void) {
    u8 p = 1, q = 1;   /* (q: p's inverse, p going through every byte but 0: 3 times the one before) */
    do {
        p = (u8)(p ^ p << 1 ^ (p >> 7) * 0x1B);
        q ^= (u8)(q << 1); q ^= (u8)(q << 2); q ^= (u8)(q << 4); q ^= (u8)((q >> 7) * 0x09);
        rom_aes_sub[p] = (u8)(0x63 ^ q ^ (q << 1 | q >> 7) ^ (q << 2 | q >> 6) ^ (q << 3 | q >> 5) ^ (q << 4 | q >> 4));
    } while (p != 1);
    rom_aes_sub[0] = 0x63;
    for (int i = 0; i < 256; i++) {
        u32 b = rom_aes_sub[i], b2 = (b << 1 ^ (b >> 7) * 0x1B) & 0xFF, w = b2 | b << 8 | b << 16 | (b2 ^ b) << 24;
        for (int r = 0; r < 4; r++, w = w << 8 | w >> 24) rom_aes_mix[r][i] = w;
    }
}
static u32 rom_aes_sub4(u32 a, u32 b, u32 c, u32 d) {   /* one byte of each, in its row */
    return rom_aes_sub[a & 0xFF] | (u32)rom_aes_sub[b >> 8 & 0xFF] << 8 | (u32)rom_aes_sub[c >> 16 & 0xFF] << 16 | (u32)rom_aes_sub[d >> 24] << 24;
}
__attribute__((noinline)) static void rom_aes_plain_key(u8 rk[11][16]) {   /* (rk[0]: the key) */
    for (u32 i = 1, rcon = 1; i < 11; i++, rcon = rcon << 1 ^ (rcon >> 7) * 0x11B) {
        const u8 *p = rk[i - 1];
        u8 *q = rk[i];
        u32 t = rom_aes_word(p + 12);
        t = rom_aes_sub4(t, t, t, t);
        rom_aes_put(q, rom_aes_word(p) ^ (t >> 8 | t << 24) ^ rcon);
        for (int j = 4; j < 16; j += 4) rom_aes_put(q + j, rom_aes_word(p + j) ^ rom_aes_word(q + j - 4));
    }
}
static inline void rom_aes_plain_block(const u8 (*rk)[16], u32 s[4]) {   /* one block encrypted; s: its four columns */
#define ROM_RK(i, column) rom_aes_word(rk[i] + 4 * (column))
    u32 a = s[0] ^ ROM_RK(0, 0), b = s[1] ^ ROM_RK(0, 1), c = s[2] ^ ROM_RK(0, 2), d = s[3] ^ ROM_RK(0, 3);
#define ROM_AES_COLUMN(w, x, y, z) (rom_aes_mix[0][(w) & 0xFF] ^ rom_aes_mix[1][(x) >> 8 & 0xFF] ^ rom_aes_mix[2][(y) >> 16 & 0xFF] ^ rom_aes_mix[3][(z) >> 24])
    for (int i = 1; i < 10; i++) {
        u32 a1 = ROM_AES_COLUMN(a, b, c, d) ^ ROM_RK(i, 0), b1 = ROM_AES_COLUMN(b, c, d, a) ^ ROM_RK(i, 1);
        u32 c1 = ROM_AES_COLUMN(c, d, a, b) ^ ROM_RK(i, 2), d1 = ROM_AES_COLUMN(d, a, b, c) ^ ROM_RK(i, 3);
        a = a1; b = b1; c = c1; d = d1;
    }
#undef ROM_AES_COLUMN
    s[0] = rom_aes_sub4(a, b, c, d) ^ ROM_RK(10, 0); s[1] = rom_aes_sub4(b, c, d, a) ^ ROM_RK(10, 1);
    s[2] = rom_aes_sub4(c, d, a, b) ^ ROM_RK(10, 2); s[3] = rom_aes_sub4(d, a, b, c) ^ ROM_RK(10, 3);
#undef ROM_RK
}
/* p[0..n): the bytes at offset pos of the NCA, decrypted in place (CTR: the same for encrypting). */
static void rom_aes_plain_ctr(const RomCrypt *c, u64 pos, u8 *p, u64 n) {
    u32 iv[2], ks[4], w[4];
    memcpy(iv, c->ctr, sizeof iv);
    u32 skip = (u32)(pos & 15);
    for (u64 block = pos >> 4; n; block++) {
        ks[0] = iv[0]; ks[1] = iv[1]; ks[2] = __builtin_bswap32((u32)(block >> 32)); ks[3] = __builtin_bswap32((u32)block);
        rom_aes_plain_block((const u8 (*)[16])c->rk, ks);
        if (!skip && n >= 16) {
            memcpy(w, p, 16);
            for (int i = 0; i < 4; i++) w[i] ^= ks[i];
            memcpy(p, w, 16);
            p += 16; n -= 16;
            continue;
        }
        u32 m = 16 - skip < n ? 16 - skip : (u32)n;
        for (u32 i = 0; i < m; i++) p[i] ^= ((const u8 *)ks)[skip + i];
        p += m; n -= m; skip = 0;
    }
}
static void rom_crypt_choose(void) {
    const char *e = getenv("SSBU_ROM_AES");   /* (0: as if the processor had no AES instructions, to test it on one that has) */
    int has = rom_aes_ok();
    if (has && !(e && !strcmp(e, "0"))) return;
    rom_aes_plain_tables();
    rom_aes_plain = 1;
    fprintf(stderr, "[fs] RomFS: %s: the game's data is decrypted without them, more slowly\n",
            has ? "the processor's AES instructions are not used (SSBU_ROM_AES=0)" : "this processor has no AES instructions, or they are turned off (BIOS, virtual machine)");
}
static void rom_crypt_key(u8 rk[11][16]) { if (rom_aes_plain) rom_aes_plain_key(rk); else rom_aes_key(rk); }
static void rom_crypt_ctr(const RomCrypt *c, u64 pos, u8 *p, u64 n) { if (rom_aes_plain) rom_aes_plain_ctr(c, pos, p, n); else rom_aes_ctr(c, pos, p, n); }
#endif

/* pread_all of a RomFS source, with what romfs.crypt says is encrypted of it decrypted. */
static int rom_src_read(u32 src, HANDLE h, u64 offset, void *buf, u64 size) {
    if (!pread_all(h, offset, buf, size)) return 0;
    u32 k = 0;
    for (u32 hi = rom_crypt[src].n; k < hi;) {   /* the first that ends after `offset` */
        u32 mid = (k + hi) / 2;
        if (rom_crypt[src].v[mid].to <= offset) k = mid + 1; else hi = mid;
    }
    for (; k < rom_crypt[src].n; k++) {
        const RomCrypt *c = &rom_crypt[src].v[k];
        if (c->from >= offset + size) break;
        u64 lo = offset > c->from ? offset : c->from, hi = offset + size < c->to ? offset + size : c->to;
        if (lo < hi) rom_crypt_ctr(c, lo - c->nca, (u8 *)buf + (lo - offset), hi - lo);
    }
    return 1;
}

static int rom_same_path(const char *a, const char *b) {
    for (;; a++, b++) {
        char x = *a == '/' ? '\\' : *a, y = *b == '/' ? '\\' : *b;
        if (x >= 'A' && x <= 'Z') x += 32;
        if (y >= 'A' && y <= 'Z') y += 32;
        if (x != y) return 0;
        if (!x) return 1;
    }
}

static int rom_hex(const char *s, u8 *out, u32 n) {
    for (u32 i = 0; i < n; i++) {
        unsigned v;
        if (sscanf(s + 2 * i, "%2x", &v) != 1) return 0;
        out[i] = (u8)v;
    }
    return 1;
}

static u32 rom_crc32(u32 crc, const char *p, size_t n) {   /* (zlib's) */
    for (crc = ~crc; n--; p++) {
        crc ^= (u8)*p;
        for (int i = 0; i < 8; i++) crc = crc >> 1 ^ (0xEDB88320u & (0u - (crc & 1)));
    }
    return ~crc;
}

static int rom_crypt_order(const void *a, const void *b) {
    u64 x = ((const RomCrypt *)a)->from, y = ((const RomCrypt *)b)->from;
    return x < y ? -1 : x > y;
}

/* Samples of a file read in place ("<file>\t=\t<at>\t<size>\t<crc32>" in romfs.crypt, tools/update.py patch_samples), looked at at
 * each start: a file that was changed, replaced or cut short under its name would be read as the game's data. */
typedef struct { u64 at; u32 src, size, crc; } RomSample;
static HANDLE rom_source(u32 s) { return s == ROM_SOURCES ? rom.file : rom.sources[s]; }

static void rom_samples_check(const RomSample *v, u32 n) {
    if (!n) return;
    ULONGLONG t0 = GetTickCount64();
    char *p = malloc(ROM_SAMPLE_MAX);
    for (u32 i = 0; i < n; i++)
        if (!rom_src_read(v[i].src, rom_source(v[i].src), v[i].at, p, v[i].size) || rom_crc32(0, p, v[i].size) != v[i].crc)
            rt_fatal("%s is not the file OpenSmash was set up with any more: it was changed, replaced or cut short. Put the same file back, "
                     "or set the game's data up again from your game files.", rom_paths[v[i].src]);
    free(p);
    fprintf(stderr, "[fs] RomFS: %u samples of the files read in place are right (%llu ms)\n", n, (unsigned long long)(GetTickCount64() - t0));
}

/* romfs.crypt beside romfs.cfg, once the sources are open (rom_paths: their names as romfs.cfg has them). */
static void rom_crypt_open(void) {
    char path[1100], line[2048], key[40];
    snprintf(path, sizeof path, "%s/romfs.crypt", rt_data_dir);
    FILE *f = fopen(path, "r");
    if (!f) return;
    rom_crypt_choose();
    u32 found = 0, lines = 0, sum = 0, want_lines = 0, want_sum = 0;
    int headed = 0;
    RomSample *samples = NULL;
    u32 nsamples = 0;
    while (fgets(line, sizeof line, f)) {
        size_t len = strcspn(line, "\r\n");
        if (!len) continue;
        line[len] = 0;
        char *tab = strchr(line, '\t');
        if (!lines && !headed && !strncmp(line, "#romfs.crypt", 12)) {
            headed = 1;
            if (!tab || sscanf(tab + 1, "%u\t%x", &want_lines, &want_sum) != 2) want_lines = 0xFFFFFFFFu;
            continue;
        }
        const char *rest = tab ? tab + 1 : line;
        sum = rom_crc32(rom_crc32(sum, rest, strlen(rest)), "\n", 1);
        lines++;
        if (!tab) continue;
        *tab = 0;
        unsigned long long from, to, nca;
        char ctr[24];
        RomSample one;
        if (sscanf(tab + 1, "=\t%llu\t%u\t%x", &from, &one.size, &one.crc) == 3) {
            if (one.size > ROM_SAMPLE_MAX) {
                rom_wipe(line, sizeof line); rom_wipe(key, sizeof key);   /* (an earlier line's) */
                rt_fatal("%s: a sample of %u bytes", path, one.size);
            }
            for (one.at = from, one.src = 0; one.src <= ROM_SOURCES; one.src++)
                if (rom_paths[one.src][0] && rom_same_path(rom_paths[one.src], line)) {
                    samples = realloc(samples, sizeof one * (nsamples + 1));
                    samples[nsamples++] = one;
                    break;   /* (a file named twice is the same file) */
                }
            continue;
        }
        if (sscanf(tab + 1, "%llu\t%llu\t%llu\t%32s\t%16s", &from, &to, &nca, key, ctr) != 5 || strlen(key) != 32 || strlen(ctr) != 16) continue;
        for (u32 s = 0; s <= ROM_SOURCES; s++) {
            if (!rom_paths[s][0] || !rom_same_path(rom_paths[s], line)) continue;
            RomCrypt *c;
            rom_crypt[s].v = realloc(rom_crypt[s].v, sizeof *c * (rom_crypt[s].n + 1));
            c = &rom_crypt[s].v[rom_crypt[s].n];
            memset(c, 0, sizeof *c);
            c->from = from; c->to = to; c->nca = nca;
            if (!rom_hex(key, c->rk[0], 16) || !rom_hex(ctr, c->ctr, 8)) {
                rom_wipe(line, sizeof line); rom_wipe(key, sizeof key);
                rt_fatal("%s: a line's key cannot be read", path);
            }
            rom_crypt_key(c->rk);
            rom_crypt[s].n++;
            found++;
        }
    }
    fclose(f);
    rom_wipe(line, sizeof line); rom_wipe(key, sizeof key);
    if (headed && (lines != want_lines || sum != want_sum))
        rt_fatal("%s is damaged (cut short or changed): the game's data can't be read with it. Set the game's data up again: "
                 "run the installer, or Repair in the launcher.", path);
    for (u32 s = 0; s <= ROM_SOURCES; s++) {
        if (!rom_crypt[s].n) continue;
        qsort(rom_crypt[s].v, rom_crypt[s].n, sizeof *rom_crypt[s].v, rom_crypt_order);
        /* (a line that is there twice would have its bytes decrypted twice, which encrypts them again; and two that differ cannot both be right) */
        RomCrypt *v = rom_crypt[s].v;
        u32 n = 1;
        for (u32 k = 1; k < rom_crypt[s].n; k++) {
            if (!memcmp(&v[k], &v[n - 1], sizeof *v)) continue;
            if (v[k].from < v[n - 1].to)
                rt_fatal("%s has two different lines for the same part of %s: the game's data can't be read with it. Set the game's data up again: "
                         "run the installer, or Repair in the launcher.", path, rom_paths[s]);
            if (n != k) v[n] = v[k];
            n++;
        }
        rom_crypt[s].n = n;
    }
    if (found) fprintf(stderr, "[fs] RomFS: %u encrypted region%s of the game's own file read in place, decrypted as read (%s)\n", found, found == 1 ? "" : "s", path);
    rom_samples_check(samples, nsamples);
    free(samples);
}

/* Read image bytes [at, at + size). */
static int rom_read(u64 at, void *buf, u64 size) {
    if (!rom.layers) return rom_src_read(ROM_SOURCES, rom.file, rom.base + at, buf, size);
    if (at + size > rom.size) return 0;
    u32 lo = 0, hi = rom.nlayers;   /* the last layer starting at or before `at` */
    while (hi - lo > 1) {
        u32 mid = (lo + hi) / 2;
        if (rom.layers[mid].at <= at) lo = mid; else hi = mid;
    }
    u8 *p = buf;
    for (u32 k = lo; size; k++) {
        const RomLayer *l = &rom.layers[k];
        u64 end = k + 1 < rom.nlayers ? rom.layers[k + 1].at : rom.size;
        u64 n = end - at < size ? end - at : size;
        if (l->src == LAYER_ZERO) memset(p, 0, n);
        else if (!rom_src_read(l->src, rom.sources[l->src], l->off + (at - l->at), p, n)) return 0;
        p += n; at += n; size -= n;
    }
    return 1;
}

static HANDLE rom_file_open(const char *path) {
    HANDLE h = CreateFileA(path, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, FILE_FLAG_RANDOM_ACCESS, NULL);
    if (h == INVALID_HANDLE_VALUE) {
        /* (the folder was moved or copied: romfs.cfg names its own files by their old full path. A file inside the
         * old dump folder is looked for in this one's - "cannot find the path" after a move, 2026-11-03's report) */
        const char *rest = NULL;
        for (const char *s = path; (s = strstr(s, "dump")) != NULL; s += 4)
            if ((s == path || s[-1] == '/' || s[-1] == '\\') && (s[4] == '/' || s[4] == '\\')) rest = s + 5;   /* (the last dump folder named) */
        if (rest && !_strnicmp(rest, "modules", 7) && (rest[7] == '/' || rest[7] == '\\')) {   /* (only this folder's own dump\modules files: the game's files elsewhere are not guessed) */
            char moved[1100];
            snprintf(moved, sizeof moved, "%s/../%s", rt_data_dir, rest);
            h = CreateFileA(moved, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, FILE_FLAG_RANDOM_ACCESS, NULL);
            if (h != INVALID_HANDLE_VALUE) fprintf(stderr, "[fs] romfs.cfg names %s, which is not there: using %s (the folder was moved)\n", path, moved);
        }
    }
    if (h == INVALID_HANDLE_VALUE)
        rt_fatal("The game needs this file and can't open it: %s. It was moved, renamed or deleted, or its drive is not connected. Put it back, or press Play in "
                 "the OpenSmash launcher and show where it is now. (The whole folder moved to another PC: run the installer there once.)", path);
    return h;
}

/* romfs.unverified.txt beside romfs.cfg (tools/update.py): 16 KB blocks of the updated RomFS whose
 * bytes could not be confirmed against the update's hashes, one "<block> <image offset>" line each
 * (what each holds indented below it). A player's merged base left LoupeSubstance's model files
 * wrong there, and the game crashed at boot with nothing to say why: every crash report now
 * carries this line (host.c). Empty when there is no such file. */
/* (rt_romfs_warning: host.c's, which every build links - a crash report reads it) */

extern unsigned rt_romfs_blocks_open;   /* (debug_perf_session.c: the fight's row) */
static void rom_unverified_note(void) {
    char path[1100], line[512];
    snprintf(path, sizeof path, "%s/romfs.unverified.txt", rt_data_dir);
    FILE *f = fopen(path, "r");
    if (!f) return;
    unsigned blocks = 0;
    while (fgets(line, sizeof line, f))
        if (line[0] >= '0' && line[0] <= '9') blocks++;   /* (not "#" notes, nor the indented lines under a block) */
    fclose(f);
    if (!blocks) return;
    rt_romfs_blocks_open = blocks;
    snprintf(rt_romfs_warning, sizeof rt_romfs_warning,
             "game data: %u blocks of 16 KB unconfirmed (dump/modules/romfs.unverified.txt) - the base had an update "
             "merged in; a crash may come from them", blocks);
    fprintf(stderr, "[fs] warning: %s\n", rt_romfs_warning);
}

/* romfs.cfg: "<file>\n<byte offset>\n" (the image in place in one file), or "layered\n<layer
 * map>\n<source 0>\n<source 1>...\n" (tools/update.py). */
static void rom_open(void) {
    char cfg[1024], path[1024];
    snprintf(cfg, sizeof cfg, "%s/romfs.cfg", rt_data_dir);
    FILE *f = fopen(cfg, "r");
    if (!f || !fgets(path, sizeof path, f)) rt_fatal("cannot read %s", cfg);
    path[strcspn(path, "\r\n")] = 0;
    if (!strcmp(path, "layered")) {
        char map[1024];
        if (!fgets(map, sizeof map, f)) rt_fatal("%s: no layer map", cfg);
        map[strcspn(map, "\r\n")] = 0;
        u32 n = 0;
        while (n < ROM_SOURCES && fgets(path, sizeof path, f)) {
            path[strcspn(path, "\r\n")] = 0;
            if (path[0]) { snprintf(rom_paths[n], sizeof rom_paths[n], "%s", path); rom.sources[n++] = rom_file_open(path); }
        }
        rom_crypt_open();
        HANDLE m = rom_file_open(map);
        u8 head[24];
        if (!pread_all(m, 0, head, sizeof head) || memcmp(head, "SSBUROM1", 8)) rt_fatal("%s: not a layer map", map);
        memcpy(&rom.size, head + 8, 8);
        memcpy(&rom.nlayers, head + 16, 4);
        rom.layers = malloc(sizeof *rom.layers * rom.nlayers);
        if (!rom.nlayers || !pread_all(m, sizeof head, rom.layers, sizeof *rom.layers * rom.nlayers))
            rt_fatal("%s: cannot read its %u layers", map, rom.nlayers);
        CloseHandle(m);
        for (u32 k = 0; k < rom.nlayers; k++)
            if (rom.layers[k].src != LAYER_ZERO && rom.layers[k].src >= n) rt_fatal("%s: layer %u names source %u of %u", map, k, rom.layers[k].src, n);
        fprintf(stderr, "[fs] RomFS: %llu bytes in %u layers from %u files (%s)\n", rom.size, rom.nlayers, n, cfg);
    } else {
        if (fscanf(f, "%llu", &rom.base) != 1) rt_fatal("cannot read %s", cfg);
        rom.file = rom_file_open(path);
        snprintf(rom_paths[ROM_SOURCES], sizeof rom_paths[ROM_SOURCES], "%s", path);
        rom_crypt_open();
    }
    fclose(f);
    rom_unverified_note();
    u64 h[10];
    if (!rom_read(0, h, sizeof h) || h[0] != 0x50) rt_fatal("%s: no RomFS image there", cfg);
    rom.dirs = malloc(h[4]);
    rom.files = malloc(h[8]);
    if (!rom_read(h[3], rom.dirs, h[4]) || !rom_read(h[7], rom.files, h[8]))
        rt_fatal("cannot read the RomFS tables");
    rom.data = h[9];
}

static RomDir *rom_dir(u32 off) { return (RomDir *)(rom.dirs + off); }
static RomFile *rom_file(u32 off) { return (RomFile *)(rom.files + off); }

/* Resolve a RomFS path: sets *dir or *file (offsets into the tables); returns 0 if absent. */
static int rom_lookup(const char *path, u32 *dir, u32 *file) {
    u32 d = 0;
    *file = NONE;
    while (*path == '/') path++;
    while (*path) {
        size_t n = strcspn(path, "/");
        u32 next = NONE;
        for (u32 k = rom_dir(d)->child_dir; k != NONE; k = rom_dir(k)->sibling)
            if (rom_dir(k)->name_len == n && !memcmp(rom_dir(k)->name, path, n)) { next = k; break; }
        if (next == NONE) {
            if (path[n]) return 0;   /* only the last component may be a file */
            for (u32 k = rom_dir(d)->child_file; k != NONE; k = rom_file(k)->sibling)
                if (rom_file(k)->name_len == n && !memcmp(rom_file(k)->name, path, n)) { *file = k; return 1; }
            return 0;
        }
        d = next;
        path += n;
        while (*path == '/') path++;
    }
    *dir = d;
    return 1;
}

/* ---- mounts and handles ---------------------------------------------------------- */
typedef enum { M_ROM = 1, M_HOST, M_SAVE, M_ARC } MountKind;
static struct Mount {
    char name[32]; MountKind kind; char root[512];
    u64 accessor;           /* arc: ARCropolis' guest nn-fuse IFileSystem */
    u32 id;                 /* tells this mount's handles from those of an earlier mount in the slot */
    char work[540];         /* save: the working folder (the journal, below) */
    char **tomb; int ntomb; /* save: paths deleted since the last commit */
    int pending;            /* save: a commit was decided but not all of it applied yet */
} mounts[16];

typedef struct Handle {
    int used, kind, mode;
    u32 mount;                /* the mount's id */
    HANDLE host;              /* host file */
    char texture_path[600];
    int system_save;          /* the game's system save (system_data.bin): its text language is the chosen one */
    int new_save_language;    /* no file: ARCropolis' question before there is a save (new_save_language), the answer + 1 */
    int encrypted;            /* temporary session-only borrowed file: decrypt with session_crypt_xor on read */
    u64 offset, size;         /* rom file: data offset in the RomFS image and length */
    u64 accessor;             /* arc file: guest nn-fuse IFile */
    char **names; u8 *types; u64 *sizes; i64 count, next;   /* directory listing */
    size_t list_cap;
    int list_failed;
} Handle;
static Handle handles[512];
static CRITICAL_SECTION lock;      /* the mount and handle tables */
static CRITICAL_SECTION jlock;     /* save mounts' working state (taken before `lock`, never after) */
static INIT_ONCE once = INIT_ONCE_STATIC_INIT;

static BOOL CALLBACK init_fs(PINIT_ONCE o, PVOID p, PVOID *ctx) {
    (void)o; (void)p; (void)ctx;
    InitializeCriticalSection(&lock);
    InitializeCriticalSection(&jlock);
    rom_open();
    return TRUE;
}
static void ready(void) { InitOnceExecuteOnce(&once, init_fs, NULL, NULL); }

static struct Mount *find_mount(const char *path, const char **rest) {
    const char *colon = strchr(path, ':');
    if (!colon) return NULL;
    for (int i = 0; i < 16; i++)
        if (__atomic_load_n(&mounts[i].kind, __ATOMIC_ACQUIRE) && strlen(mounts[i].name) == (size_t)(colon - path) &&
            !memcmp(mounts[i].name, path, colon - path)) {
            *rest = colon + 1;
            return &mounts[i];
        }
    return NULL;
}

static struct Mount *mount_named(const char *name) {
    for (int i = 0; i < 16; i++)
        if (__atomic_load_n(&mounts[i].kind, __ATOMIC_ACQUIRE) && !strcmp(mounts[i].name, name)) return &mounts[i];
    return NULL;
}

static void make_dirs(const char *path) {   /* every folder of the chain */
    char tmp[1024];
    snprintf(tmp, sizeof tmp, "%s", path);
    for (char *p = tmp + 3; *p; p++)
        if (*p == '/' || *p == '\\') { char k = *p; *p = 0; CreateDirectoryA(tmp, NULL); *p = k; }
    CreateDirectoryA(tmp, NULL);
}

static u32 add_mount(const char *name, MountKind kind, const char *root, const char *work, u64 accessor) {
    static u32 serial;
    EnterCriticalSection(&lock);
    for (int i = 0; i < 16; i++)
        if (mounts[i].kind && !strcmp(mounts[i].name, name)) { LeaveCriticalSection(&lock); return R_MOUNT_EXISTS; }
    for (int i = 0; i < 16; i++)
        if (!mounts[i].kind) {
            snprintf(mounts[i].name, sizeof mounts[i].name, "%s", name);
            snprintf(mounts[i].root, sizeof mounts[i].root, "%s", root);
            snprintf(mounts[i].work, sizeof mounts[i].work, "%s", work ? work : "");
            mounts[i].tomb = NULL;
            mounts[i].ntomb = mounts[i].pending = 0;
            mounts[i].accessor = accessor;
            mounts[i].id = ++serial;
            if (kind == M_HOST) make_dirs(root);
            __atomic_store_n(&mounts[i].kind, kind, __ATOMIC_RELEASE);   /* (last: find_mount looks without the lock) */
            LeaveCriticalSection(&lock);
            return 0;
        }
    LeaveCriticalSection(&lock);
    return R_MOUNT_EXISTS;
}

#ifdef _WIN32
/* (fs_run_folder's own folders only: no link in them is followed) */
static void run_folder_gone(const char *at, int deep) {
    char path[1300];
    WIN32_FIND_DATAA fd;
    snprintf(path, sizeof path, "%s/*", at);
    HANDLE h = deep < 32 ? FindFirstFileA(path, &fd) : INVALID_HANDLE_VALUE;
    while (h != INVALID_HANDLE_VALUE) {
        if (strcmp(fd.cFileName, ".") && strcmp(fd.cFileName, "..")) {
            snprintf(path, sizeof path, "%s/%s", at, fd.cFileName);
            if (!(fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)) DeleteFileA(path);
            else if (fd.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) RemoveDirectoryA(path);
            else run_folder_gone(path, deep + 1);
        }
        if (!FindNextFileA(h, &fd)) { FindClose(h); break; }
    }
    RemoveDirectoryA(at);
}
static int copy_folder(const char *from, const char *to, int deep) {
    char path[1300], dest[1300];
    WIN32_FIND_DATAA fd;
    int ok = 1;
    snprintf(path, sizeof path, "%s/*", from);
    HANDLE h = deep < 32 ? FindFirstFileA(path, &fd) : INVALID_HANDLE_VALUE;
    if (h == INVALID_HANDLE_VALUE) return 0;
    CreateDirectoryA(to, NULL);
    do {
        if (!strcmp(fd.cFileName, ".") || !strcmp(fd.cFileName, "..")) continue;
        snprintf(path, sizeof path, "%s/%s", from, fd.cFileName);
        snprintf(dest, sizeof dest, "%s/%s", to, fd.cFileName);
        ok &= fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY ? copy_folder(path, dest, deep + 1) : CopyFileA(path, dest, FALSE) != 0;
    } while (FindNextFileA(h, &fd));
    FindClose(h);
    return ok;
}
#endif

/* ARCropolis' mods: - every turned-on mod's files as one tree, a later mod's file over an earlier's
 * (<data dir>/../skyline/mods.txt: the mods' folders in order, which tools/skyline.py writes). */
static char **mods_list;   /* (any number, any length: a big modpack has hundreds of folders) */
static int mods_count = -1, mods_first;   /* (mods_first: as many as the game started with) */

/* A folder of this game's own (its process's number is its name), for what must stay as it is while the game is open: gone with
 * a later start, once the game is. NULL: none could be made. */
const char *fs_run_folder(void) {
#ifdef _WIN32
    static char made[1100];
    static INIT_ONCE once = INIT_ONCE_STATIC_INIT;
    BOOL first = FALSE;
    if (InitOnceBeginInitialize(&once, 0, &first, NULL) && first) {
        char all[1024], path[1300], cmd[1400];
        WIN32_FIND_DATAA fd;
        snprintf(all, sizeof all, "%s/../skyline/run", rt_data_dir);
        CreateDirectoryA(all, NULL);
        snprintf(path, sizeof path, "%s/*", all);
        HANDLE h = FindFirstFileA(path, &fd);
        while (h != INVALID_HANDLE_VALUE) {
            DWORD pid = strtoul(fd.cFileName, NULL, 10);
            if (pid && strspn(fd.cFileName, "0123456789") == strlen(fd.cFileName) && fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY
                && !(fd.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT)) {
                HANDLE p = OpenProcess(SYNCHRONIZE, FALSE, pid);
                int runs = p ? WaitForSingleObject(p, 0) == WAIT_TIMEOUT : GetLastError() == ERROR_ACCESS_DENIED;
                if (p) CloseHandle(p);
                snprintf(cmd, sizeof cmd, "%s/%s/borrowed/handoff.json", all, fd.cFileName);   /* (for a game that starts now: tools/mod_share.py adopt) */
                WIN32_FILE_ATTRIBUTE_DATA fresh;
                FILETIME t;
                GetSystemTimeAsFileTime(&t);
                if (!runs && GetFileAttributesExA(cmd, GetFileExInfoStandard, &fresh) &&
                    ((u64)t.dwHighDateTime << 32 | t.dwLowDateTime) - ((u64)fresh.ftLastWriteTime.dwHighDateTime << 32 | fresh.ftLastWriteTime.dwLowDateTime) < 6000000000ull) runs = 1;
                snprintf(cmd, sizeof cmd, "%s/%s", all, fd.cFileName);
                if (!runs || pid == GetCurrentProcessId()) run_folder_gone(cmd, 0);
            }
            if (!FindNextFileA(h, &fd)) { FindClose(h); break; }
        }
        snprintf(path, sizeof path, "%s/%lu", all, GetCurrentProcessId());
        if (CreateDirectoryA(path, NULL)) snprintf(made, sizeof made, "%s", path);
        InitOnceComplete(&once, 0, NULL);
    }
    return made[0] ? made : NULL;
#else
    return NULL;
#endif
}

/* mods/.characters is made again whenever the mods change (tools/mods.py), also while the game is open, and ARCropolis took the
 * sizes of its files as the game started: this game reads the copy it started with. */
static char characters_at[1200];
/* Write once, before publishing each newly mounted mod to the readers. */
#include "session_crypt.h"
static const char *session_mods[256];
static int session_count;
static int is_session_mod(const char *root) {
    int count = __atomic_load_n(&session_count, __ATOMIC_ACQUIRE);
    for (int i = 0; i < count; i++) if (!strcmp(root, session_mods[i])) return 1;
    return 0;
}
int fs_mod_session(const char *root) { return is_session_mod(root); }
static const char *mod_place(char *out, size_t n, const char *root) {   /* (a mod's folder on the disk) */
    if (characters_at[0] && !strcmp(root, ".characters")) snprintf(out, n, "%s", characters_at);
    else {
#ifdef _WIN32
        if (is_session_mod(root)) return session_borrow_dir(out, n, fs_run_folder(), root);
#endif
        snprintf(out, n, "%s/../../mods/%s", rt_data_dir, root);
    }
    return out;
}
static void keep_characters(void) {
#ifdef _WIN32
    int live_game(void);
    char from[1200], to[1200];
    const char *run = live_game() ? fs_run_folder() : NULL;
    if (!run) return;
    snprintf(from, sizeof from, "%s/../../mods/.characters", rt_data_dir);
    snprintf(to, sizeof to, "%s/characters", run);
    if (copy_folder(from, to, 0)) snprintf(characters_at, sizeof characters_at, "%s", to);
#endif
}

static void load_mods_list(void) {
    if (mods_count < 0) {
        char path[1024], line[4096];
        snprintf(path, sizeof path, "%s/../skyline/mods.txt", rt_data_dir);
        FILE *f = fopen(path, "r");
        int cap = 0;
        mods_count = 0;
        while (f && fgets(line, sizeof line, f)) {
            line[strcspn(line, "\r\n")] = 0;
            if (!*line) continue;
            if (mods_count == cap) {
                char **more = realloc(mods_list, (cap = cap ? cap * 2 : 64) * sizeof *mods_list);
                if (!more) break;
                mods_list = more;
            }
            if (!(mods_list[mods_count] = _strdup(line))) break;
            if (!strcmp(line, ".characters")) keep_characters();
            mods_count++;
        }
        if (f) fclose(f);
        mods_first = mods_count;
    }
}
const char *fs_mod_listed(int i, int *since) {   /* (hle_open_add.c, hle_mod_switch.c) */
    load_mods_list();
    if (since) *since = i >= mods_first;
    return i >= 0 && i < mods_count ? mods_list[i] : NULL;
}

/* (hle_open_add.c) a mod added to the open game: its files are in mods: from now on, over the others'. (Other threads may be
 * reading the list: they get the longer one, or the one before.) */
void fs_mod_added(const char *folder, int temporary) {
    load_mods_list();
    char **more = malloc((mods_count + 1) * sizeof *more), *name = _strdup(folder);
    if (!more || !name) return;
    if (mods_count) memcpy(more, mods_list, mods_count * sizeof *more);
    if (temporary && session_count < 256) {
        session_mods[session_count] = name;
        __atomic_store_n(&session_count, session_count + 1, __ATOMIC_RELEASE);
    }
    more[mods_count] = name;
    __atomic_store_n(&mods_list, more, __ATOMIC_RELEASE);
    __atomic_store_n(&mods_count, mods_count + 1, __ATOMIC_RELEASE);
}

/* sd:/ultimate/mods as ARCropolis sees it: the turned-on mods only (dump/skyline/mods.txt), each data
 * root a folder of its own - a pack's "Pack/(Moveset) X" is "Pack - (Moveset) X" there. */
static void mod_folder_name(char *out, size_t n, const char *root) {
    if (*root == '.') { snprintf(out, n, "WindowSmash %s", root + 1); return; }   /* (mods/.characters: tools/mods.py; a dot would hide it) */
    snprintf(out, n, "%s", root);
    for (char *p = out; *p; p++) if (*p == '/') { memmove(p + 3, p + 1, strlen(p + 1) + 1); memcpy(p, " - ", 3); p += 2; }
}
static const char *mod_root_named(const char *name, size_t len) {
    char flat[4200];
    load_mods_list();
    for (int i = 0; i < mods_count; i++) {
        mod_folder_name(flat, sizeof flat, mods_list[i]);
        if (strlen(flat) == len && !_strnicmp(flat, name, len)) return mods_list[i];
    }
    return NULL;
}

/* A mod's own copy of a file mods/.characters has with the plugins' characters added (tools/mods.py
 * characters_mod writes dump/skyline/hidden.txt): left out of ARCropolis' listing, so that one is used. */
static int hidden_from_arcropolis(const char *dir, const char *name) {
    static char hidden[256][600];
    static int hidden_n = -1;
    if (hidden_n < 0) {
        char path[1024], line[600];
        snprintf(path, sizeof path, "%s/../skyline/hidden.txt", rt_data_dir);
        FILE *f = fopen(path, "r");
        hidden_n = 0;
        while (f && hidden_n < 256 && fgets(line, sizeof line, f)) {
            line[strcspn(line, "\r\n")] = 0;
            if (*line) snprintf(hidden[hidden_n++], sizeof hidden[0], "%s", line);
        }
        if (f) fclose(f);
    }
    if (!hidden_n) return 0;
    dir += strspn(dir, "/");
    if (_strnicmp(dir, "ultimate/mods/", 14)) return 0;
    dir += 14;
    const char *slash = strchr(dir, '/');
    size_t len = slash ? (size_t)(slash - dir) : strlen(dir);
    const char *root = mod_root_named(dir, len);
    char full[600];
    snprintf(full, sizeof full, "%s%s/%s", root ? root : "", slash ? slash : "", name);
    for (int i = 0; i < hidden_n; i++)
        if (!_stricmp(hidden[i], full)) return 1;
    return 0;
}

/* Which mods have a folder of the game's (fighter/kamui), looked up again every second: a mod's plugin may ask for a file of
 * each fighter's every costume (Potemkin's: 24,000, most in no mod), and with 30 mods each such file was 30 questions to
 * Windows - half a minute in which the plugins after it had not run, so their fighters missed the select screen. */
enum { FOLDER_MODS = 512 };
typedef struct { char name[60]; int mods; u64 when; u64 has[FOLDER_MODS / 64]; } ModFolder;
static ModFolder mod_folders[512];
static SRWLOCK mod_folders_lock = SRWLOCK_INIT;
static int mods_with_folder(const char *rest, int mods, u64 *has) {   /* 0: not a path with two folders, every mod is to be asked */
    ModFolder f = {0};
    rest += strspn(rest, "/");
    const char *end = strchr(rest, '/');
    end = end ? strchr(end + 1, '/') : NULL;
    if (!end || !end[1] || (size_t)(end - rest) >= sizeof f.name || strstr(rest, "..") || strstr(rest, "//")) return 0;
    u32 h = 2166136261u;
    for (int i = 0; i < end - rest; i++) h = (h ^ (u8)(f.name[i] = rest[i])) * 16777619u;
    ModFolder *slot = &mod_folders[(h ^ h >> 16) % 512];
    u64 now = GetTickCount64();
    AcquireSRWLockShared(&mod_folders_lock);
    int known = slot->mods == mods && now - slot->when < 1000 && !strcmp(slot->name, f.name);
    if (known) memcpy(has, slot->has, sizeof f.has);
    ReleaseSRWLockShared(&mod_folders_lock);
    if (known) return 1;
    for (int i = 0; i < mods && i < FOLDER_MODS; i++) {
        if (is_session_mod(mods_list[i])) { f.has[i / 64] |= 1ull << i % 64; continue; }
        char at[1300], path[1400];
        snprintf(path, sizeof path, "%s/%s", mod_place(at, sizeof at, mods_list[i]), f.name);
        if (GetFileAttributesA(path) != INVALID_FILE_ATTRIBUTES) f.has[i / 64] |= 1ull << i % 64;
    }
    f.mods = mods;
    f.when = now;
    memcpy(has, f.has, sizeof f.has);
    AcquireSRWLockExclusive(&mod_folders_lock);
    *slot = f;
    ReleaseSRWLockExclusive(&mod_folders_lock);
    return 1;
}
static void mods_path_ex(char *out, size_t n, const char *rest, int *encrypted) {
    u64 has[FOLDER_MODS / 64];
    load_mods_list();
    int mods = __atomic_load_n(&mods_count, __ATOMIC_ACQUIRE), sure = mods_with_folder(rest, mods, has);
    if (encrypted) *encrypted = 0;
    for (int i = mods; i-- > 0;) {
        char at[1300];
        if (sure && i < FOLDER_MODS && !(has[i / 64] >> i % 64 & 1)) continue;
#ifdef _WIN32
        if (is_session_mod(mods_list[i])) {
            session_borrow_file(out, n, fs_run_folder(), mods_list[i], rest);
            if (GetFileAttributesA(out) != INVALID_FILE_ATTRIBUTES) {
                if (encrypted) *encrypted = 1;
                return;
            }
            continue;
        }
#endif
        snprintf(out, n, "%s/%s", mod_place(at, sizeof at, mods_list[i]), rest);
        if (GetFileAttributesA(out) != INVALID_FILE_ATTRIBUTES) return;
    }
    snprintf(out, n, "%s/../skyline/sd/ultimate/no-mod/%s", rt_data_dir, rest);
}

/* ARCropolis keeps its settings - which mods are on - in a folder named by the user's id, and the id online is another one
 * (hle_env.c user_id): a player's first online start had an empty list there, so no mod at all. One list for both, as with the
 * save (account_save_id). */
static const char *arcropolis_user(const char *rest, char *buf, size_t n) {
    static const char AT[] = "ultimate/arcropolis/config/";
    if (_strnicmp(rest, AT, sizeof AT - 1)) return rest;
    unsigned long long a, b;
    int end = 0;
    if (sscanf(rest + sizeof AT - 1, "%llu/%llu%n", &a, &b, &end) != 2 || !end) return rest;
    u64 id[2] = {a, b};
    account_save_id(id);
    snprintf(buf, n, "%s%llu/%llu%s", AT, (unsigned long long)id[0], (unsigned long long)id[1], rest + sizeof AT - 1 + end);
    return buf;
}

/* (hle_skyline.c, before ARCropolis runs) the mods turned on since the last start put in ARCropolis' own list: arc_settings.h */
void fs_arcropolis_mods(void) {
    char base[1024], dir[1200], root[4200], flat[4200], path[1400];
    u64 id[2];
    save_user(id);
    snprintf(base, sizeof base, "%s/../skyline/sd/ultimate/arcropolis", rt_data_dir);
    snprintf(dir, sizeof dir, "%s/config/%llu/%llu", base, (unsigned long long)id[0], (unsigned long long)id[1]);
    make_dirs(dir);
    load_mods_list();
    snprintf(path, sizeof path, "%s/../hdr/installed.json", rt_data_dir);
    int hdr = GetFileAttributesA(path) != INVALID_FILE_ATTRIBUTES;
    char **roots = calloc((size_t)mods_count + 1, sizeof *roots);
    size_t n = 0;
    for (int i = 0; roots && i < mods_count; i++) {
        const char *m = mods_list[i];
        size_t top = strcspn(m, "/");
        static const char *const HDR[] = {"hdr", "hdr-assets", "hdr-stages", "hdr-motion", ".hdr-shares"};   /* (tools/mods.py HDR_FOLDERS: arc_workspace.py's) */
        int skip = 0;
        for (size_t k = 0; hdr && k < sizeof HDR / sizeof *HDR; k++) skip |= strlen(HDR[k]) == top && !strncmp(m, HDR[k], top);
        if (skip) continue;
        mod_folder_name(flat, sizeof flat, m);
        snprintf(root, sizeof root, "sd:/ultimate/mods/%s", flat);
        if ((roots[n] = _strdup(root))) n++;
    }
    int changed = 0, added = roots ? arc_mods_new(dir, (const char *const *)roots, n, &changed) : -1;
    if (changed) {   /* (its saved scan is of the mods before) */
        WIN32_FIND_DATAA fd;
        snprintf(path, sizeof path, "%s/cache/*", base);
        HANDLE h = FindFirstFileA(path, &fd);
        if (h != INVALID_HANDLE_VALUE) {
            do {
                snprintf(path, sizeof path, "%s/cache/%s/discovery.cache", base, fd.cFileName);
                if (fd.cFileName[0] != '.') DeleteFileA(path);
            } while (FindNextFileA(h, &fd));
            FindClose(h);
        }
    }
    if (added) fprintf(stderr, added > 0 ? "[arcropolis] %d new mod%s, on from this start\n" : "[arcropolis] its settings could not be read: a new mod may show later\n",
                       added, added == 1 ? "" : "s");
    for (size_t i = 0; i < n; i++) free(roots[i]);
    free(roots);
}

static void host_path_ex(char *out, size_t n, struct Mount *m, const char *rest, int *encrypted) {
    char user[1024];
    if (encrypted) *encrypted = 0;
    while (*rest == '/') rest++;
    if (!strcmp(m->name, "sd")) rest = arcropolis_user(rest, user, sizeof user);
    if (!strcmp(m->name, "mods")) { mods_path_ex(out, n, rest, encrypted); return; }
    /* (Skyline plugins' SD card: its ultimate/mods is the mods folder, tools/mods.py's) */
    if (!strcmp(m->name, "sd") && !_strnicmp(rest, "ultimate/mods", 13) && (!rest[13] || rest[13] == '/')) {
        const char *sub = rest + 13 + (rest[13] == '/'), *end = strchr(sub, '/');
        size_t len = end ? (size_t)(end - sub) : strlen(sub);
        const char *root = len ? mod_root_named(sub, len) : NULL;
        char at[1300];
#ifdef _WIN32
        if (root && is_session_mod(root) && end && end[1]) {
            session_borrow_file(out, n, fs_run_folder(), root, end + 1);
            if (encrypted) *encrypted = 1;
        } else
#endif
        if (root) snprintf(out, n, "%s%s", mod_place(at, sizeof at, root), end ? end : "");
        else snprintf(out, n, "%s/../../mods%s", rt_data_dir, rest + 13);
    } else
        snprintf(out, n, "%s/%s", m->root, rest);
    for (char *p = out; *p; p++) if (*p == '/') *p = '\\';
}
static void host_path(char *out, size_t n, struct Mount *m, const char *rest) { host_path_ex(out, n, m, rest, NULL); }

/* (rollback netplay, SSBU_RB: hle_rb_state.c) A handle is host state the game names from guest memory: one opened
 * before a savestate and closed after it is gone (or its slot reused) once that state is loaded, and the game's next
 * use of it fails - the case of FrankyFromEarthBound's OpenSmash-Ultimate PR #53 (a0b0616: the resource loader
 * mid-load across a rollback). fs_rb_mark() is a count of opens and closes; fs_rb_closed_since(mark) says whether a
 * handle that existed at that mark has been closed since (the last 256 such closes are kept; older ones count as
 * yes). Off, nothing is counted. */
static u64 rb_seq;
static u64 rb_closes[256][3];   /* (when closed, when opened, 1: a read-only RomFS file a state puts back: fs_rb_save) */
static u32 rb_nclose;
static int rb_fs = -1;
static u64 rb_born[512];        /* (by slot) when its handle was opened */
int kernel_rb_switch(void);   /* (kernel.c: SSBU_RB, or run-ahead) */
static int rb_fs_on(void) { if (rb_fs < 0) rb_fs = kernel_rb_switch(); return rb_fs; }
/* SSBU_RB_IO_TRACE=1 (test aid, off by default): every handle opened and closed while rollback counts them, with the
 * guest path and the count, to name the file behind a "LOAD refused: a game file open at the save was closed since" */
static int rb_io_trace = -1;
static __declspec(thread) const char *rb_trace_path;   /* (the path the open being made names) */
static int rb_io_tracing(void) {
    if (rb_io_trace < 0) { const char *e = getenv("SSBU_RB_IO_TRACE"); rb_io_trace = e && *e == '1'; }
    return rb_io_trace;
}
/* (2026-11-20) SSBU_RB_FS_ROM (default on; =0: off, every close refuses as before): a read-only file of the game's RomFS
 * (rom:/data.arc, the resource loader's) is no host state at all - its handle is a slot holding an offset and a size into
 * the image this file already has open. A state keeps the RomFS handles open at its save (fs_rb_save) and its load puts
 * them back in their slots (fs_rb_load), and frees the RomFS handles opened since, which belong to the frames the load
 * undoes. So closing one no longer makes every older state unloadable: the resource loader opens and closes data.arc five
 * times for a load in the middle of a fight (30 s before a timed match's end), and a wrong guess just before that found no
 * state it could load (the Local Wireless room desync of 2026-11-19). Other handles (save files, the host's files) keep the
 * rule above. */
static int rb_fs_rom = -1;
static int rb_fs_rom_on(void) { if (rb_fs_rom < 0) { const char *e = getenv("SSBU_RB_FS_ROM"); rb_fs_rom = !(e && *e == '0'); } return rb_fs_rom; }
static int rb_rom_handle(const Handle *h) {   /* (the lock held) */
    if (!rb_fs_rom_on() || !h->used || h->kind != FILE_ENTRY || h->host || (h->mode & OPEN_WRITE) || h->system_save || h->names) return 0;
    for (int m = 0; m < 16; m++) if (mounts[m].id == h->mount) return mounts[m].kind == M_ROM;
    return 0;
}
typedef struct FsRomRec { u32 slot, mount; int mode; u64 born, offset, size; } FsRomRec;
typedef struct FsRomSave { u32 n; FsRomRec r[]; } FsRomSave;
static void rb_closing(const Handle *h) {   /* (the lock held) */
    if (!rb_fs_on()) return;
    u32 i = (u32)(h - handles);
    u32 k = rb_nclose++ % 256;
    rb_closes[k][0] = ++rb_seq; rb_closes[k][1] = i < 512 ? rb_born[i] : 0; rb_closes[k][2] = rb_rom_handle(h);
    if (rb_io_tracing()) fprintf(stderr, "[rb-io] close: handle %u (opened at #%llu) closed at #%llu\n", i, (unsigned long long)rb_closes[k][1],
                                 (unsigned long long)rb_seq);
}
u64 fs_rb_mark(void) { ready(); EnterCriticalSection(&lock); u64 m = rb_seq; LeaveCriticalSection(&lock); return m; }
/* the RomFS handles open now, for a state (hle_rb_state.c rb_save; NULL: none, or SSBU_RB_FS_ROM=0) */
static u64 rb_last_save_seq;   /* (the count at the newest state's save: a handle opened after it closes freely) */
void *fs_rb_save(void) {
    if (!rb_fs_on()) return NULL;
    ready();
    EnterCriticalSection(&lock); rb_last_save_seq = rb_seq; LeaveCriticalSection(&lock);
    if (!rb_fs_rom_on()) return NULL;
    EnterCriticalSection(&lock);
    u32 n = 0;
    for (u32 i = 1; i < 512; i++) n += rb_rom_handle(&handles[i]);
    FsRomSave *f = n ? malloc(sizeof *f + n * sizeof f->r[0]) : NULL;
    if (f) {
        f->n = 0;
        for (u32 i = 1; i < 512; i++)
            if (rb_rom_handle(&handles[i]))
                f->r[f->n++] = (FsRomRec){ i, handles[i].mount, handles[i].mode, rb_born[i], handles[i].offset, handles[i].size };
    }
    LeaveCriticalSection(&lock);
    return f;
}
static const FsRomRec *rom_saved(const FsRomSave *f, u32 slot, u64 born) {
    for (u32 j = 0; f && j < f->n; j++) if (f->r[j].slot == slot && f->r[j].born == born) return &f->r[j];
    return NULL;
}
/* Whether a handle open at the save (mark) was closed since and cannot be put back: a RomFS one kept in the state
 * (fs: fs_rb_save's) can, unless its slot now holds another kind of handle. */
int fs_rb_closed_since(u64 mark, const void *fs) {
    const FsRomSave *f = fs;
    int yes = 0;
    ready();
    EnterCriticalSection(&lock);
    u32 n = rb_nclose < 256 ? rb_nclose : 256;
    for (u32 j = 0; j < n && !yes; j++) {
        const u64 *c = rb_closes[(rb_nclose - 1 - j) % 256];
        if (c[0] <= mark) break;   /* (newest first: the rest are older than the mark) */
        if (c[1] <= mark && !(c[2] && f)) yes = 1;
        if (j == 255) yes = 1;     /* (more closes since than kept) */
    }
    for (u32 j = 0; f && j < f->n && !yes; j++) {   /* (a slot kept that a host or save handle took since) */
        const Handle *h = &handles[f->r[j].slot];
        if (h->used && rb_born[f->r[j].slot] != f->r[j].born && !rb_rom_handle(h)) yes = 1;
    }
    LeaveCriticalSection(&lock);
    return yes;
}
/* A load (after fs_rb_closed_since said no): the state's RomFS handles back in their slots, the RomFS handles opened
 * since its save freed. Returns how many were put back or freed. */
static long long rb_fs_put_back, rb_fs_freed;
int fs_rb_load(const void *fs, u64 mark) {
    const FsRomSave *f = fs;
    if (!rb_fs_on() || !rb_fs_rom_on()) return 0;
    int k = 0;
    ready();
    EnterCriticalSection(&lock);
    for (u32 i = 1; i < 512; i++)
        if (rb_born[i] > mark && rb_rom_handle(&handles[i]) && !rom_saved(f, i, rb_born[i])) {
            memset(&handles[i], 0, sizeof handles[i]); rb_born[i] = 0; k++; rb_fs_freed++;
            if (rb_io_tracing()) fprintf(stderr, "[rb-io] load: RomFS handle %u opened since the state freed\n", i);
        }
    for (u32 j = 0; f && j < f->n; j++) {
        const FsRomRec *r = &f->r[j];
        Handle *h = &handles[r->slot];
        if (h->used && rb_born[r->slot] == r->born) continue;   /* (still open) */
        memset(h, 0, sizeof *h);
        h->used = 1; h->kind = FILE_ENTRY; h->mode = r->mode; h->mount = r->mount; h->offset = r->offset; h->size = r->size;
        rb_born[r->slot] = r->born; k++; rb_fs_put_back++;
        if (rb_io_tracing()) fprintf(stderr, "[rb-io] load: RomFS handle %u (opened at #%llu) put back\n", r->slot, (unsigned long long)r->born);
    }
    LeaveCriticalSection(&lock);
    return k;
}
void fs_rb_counts(long long *put_back, long long *freed) { *put_back = rb_fs_put_back; *freed = rb_fs_freed; }

static u64 new_handle(Handle h) {
    EnterCriticalSection(&lock);
    for (u32 i = 1; i < 512; i++)
        if (!handles[i].used) {
            handles[i] = h;
            handles[i].used = 1;
            if (rb_fs_on()) rb_born[i] = ++rb_seq;
            if (rb_fs_on() && rb_io_tracing())
                fprintf(stderr, "[rb-io] open: handle %u at #%llu: %s %s\n", i, (unsigned long long)rb_seq, h.kind == DIR_ENTRY ? "directory" : "file",
                        rb_trace_path ? rb_trace_path : "?");
            LeaveCriticalSection(&lock);
            return 0x46530000ull | i;
        }
    LeaveCriticalSection(&lock);
    return 0;
}

static Handle *get_handle(u64 value) {
    u32 i = (u32)(value & 0xFFFF);
    return (value >> 16) == 0x4653 && i < 512 && handles[i].used ? &handles[i] : NULL;
}

static const char *data_root(char *out, size_t n, const char *leaf) {   /* native-port/<leaf>, or under SSBU_DATA_ROOT (test runs) */
    const char *root = getenv("SSBU_DATA_ROOT");
    if (root) snprintf(out, n, "%s/%s", root, leaf);
    else snprintf(out, n, "%s/../../%s", rt_data_dir, leaf);
    return out;
}

/* ---- the save data journal --------------------------------------------------------
 * On the console nothing the game writes to its save is kept until nn::fs::Commit, and a
 * commit is all or nothing: a crash or power cut mid-save leaves the last committed save.
 * Here, as in ssbu-recomp (runtime/nnfs.c):
 *   - save/<user> holds the committed save. Only a commit writes there.
 *   - Mounting makes the working folder save/<user>.work.<process id>. A file is copied
 *     there the first time it is opened for writing; new files and folders are made there;
 *     deletions are remembered (tombstones). Every open, listing and query sees the working
 *     folder over the committed one, without the deleted paths.
 *   - Commit flushes the changed files, writes the list of changes to the journal
 *     save/<user>.journal.<process id>, flushes it and renames it to save/<user>.commit (never
 *     over another): the commit is decided there. Once that name is flushed to the disk, the
 *     changes are applied (deletions, new folders, each file moved over the committed one) and
 *     that marker deleted; a flush that fails leaves the commit pending, applied later. Every step can be done again, so
 *     a process stopped after the rename has its commit finished by the next mount, by any
 *     process; one stopped before leaves the committed save as it was.
 *   - Unmount discards uncommitted changes, as the console does; so does the next mount, for
 *     a process that ended without unmounting.
 * Deletions are written with the kind of entry they delete (Dd a folder, Df a file), and only
 * for what the new save does not replace with the same kind: doing them again once the new
 * files are in place never touches those. (ssbu-recomp's journal deletes the old path whole,
 * so a commit that deletes a file or folder and makes it again lost the new one when it was
 * finished a second time.)
 * Moves and deletions try again for about a second when a file is held (an antivirus scan). On
 * Windows a committed file still open for reading is replaced as POSIX does it, and a read-only
 * mark is cleared first.
 * One process at a time commits or recovers: a lock file beside the save (save/<user>.lock),
 * on Windows a named mutex. When the lock cannot be taken the journal goes on without it, as it
 * always did, and says so in the log; with SSBU_FS_LOCK_STRICT=1 nothing is done without it: the
 * mount fails, Commit fails and a decided commit waits (another process may be applying it). One
 * process mounts a save once. */
#include "host_open.h"
#define SHARE_ALL (FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE)   /* (a commit can move a file someone reads) */
#define JOURNAL_FORMAT "ssbu-save-journal 1"   /* the journal's first line */
#ifndef ERROR_SHARING_VIOLATION
#define ERROR_SHARING_VIOLATION 32
#endif
#ifndef ERROR_LOCK_VIOLATION
#define ERROR_LOCK_VIOLATION 33
#endif

#ifdef _WIN32
typedef HANDLE SaveLock;   /* (NULL: not taken) */
static SaveLock lock_saves(const char *root) {
    (void)root;
    HANDLE mx = CreateMutexA(NULL, FALSE, "Local\\ssbu-save-journal");
    DWORD w = mx ? WaitForSingleObject(mx, INFINITE) : WAIT_FAILED;
    if (w == WAIT_OBJECT_0 || w == WAIT_ABANDONED) return mx;   /* (WAIT_ABANDONED: its holder died; it is ours now) */
    DWORD err = GetLastError();
    if (mx) CloseHandle(mx);
    SetLastError(err);
    return NULL;
}
static int saves_locked(SaveLock mx) { return mx != NULL; }
static void unlock_saves(SaveLock mx) { if (mx) { ReleaseMutex(mx); CloseHandle(mx); } }
static int pid_alive(DWORD pid) {
    HANDLE p = OpenProcess(SYNCHRONIZE, FALSE, pid);
    if (!p) return GetLastError() == ERROR_ACCESS_DENIED;   /* (one we may not open is running) */
    int alive = WaitForSingleObject(p, 0) == WAIT_TIMEOUT;
    CloseHandle(p);
    return alive;
}
/* NTFS logs a folder's changes in order, so none is on the disk without those before it (the
 * marker's rename without the flushed files it lists, its deletion without the moves). The log
 * goes to the disk within seconds, not when MoveFileEx returns (MOVEFILE_WRITE_THROUGH is
 * documented for moves done as a copy): a power cut just after a commit can bring back the save
 * before it, whole. */
static int flush_dir(const char *path) { (void)path; return 1; }
#else
typedef int SaveLock;   /* (-1: not taken) */
static SaveLock lock_saves(const char *root) {   /* (flock: the shim's objects have no names) */
    char path[1024], unix_path[1024];
    snprintf(path, sizeof path, "%s.lock", root);
    int fd = open(rt_unix_path(path, unix_path, sizeof unix_path), O_RDWR | O_CREAT | O_CLOEXEC, 0644), r = -1;
    if (fd < 0 && (errno == EACCES || errno == EROFS))   /* (flock needs no write access: a lock file left read-only, or another user's) */
        fd = open(unix_path, O_RDONLY | O_CLOEXEC);
    while (fd >= 0 && (r = flock(fd, LOCK_EX)) && errno == EINTR) {}
    if (fd >= 0 && r) { int err = errno; close(fd); errno = err; fd = -1; }
    if (fd < 0) SetLastError(rt_win32_error(errno));
    return fd;
}
static int saves_locked(SaveLock fd) { return fd >= 0; }
static void unlock_saves(SaveLock fd) { if (fd >= 0) close(fd); }
static int pid_alive(DWORD pid) { return pid && pid <= 0x7FFFFFFF && (kill((pid_t)pid, 0) == 0 || errno == EPERM); }
/* The names in a folder: POSIX makes them durable only so. 0 if that failed (an I/O error). Some
 * file systems cannot flush a folder at all (EINVAL, ENOTSUP, ENOSYS: some network and FUSE
 * ones): there the save goes on as it did before folders were flushed, with no promise about a
 * power cut, said once in the log - failing would leave the save unmountable for good. */
static int flush_dir(const char *path) {
    static int unflushable_said;
    char unix_path[1024];
    int fd = open(rt_unix_path(path, unix_path, sizeof unix_path), O_RDONLY | O_CLOEXEC), r = -1;
    if (fd < 0) { SetLastError(rt_win32_error(errno)); return 0; }
#ifdef __APPLE__
    if ((r = fcntl(fd, F_FULLFSYNC)))   /* (fsync leaves it in the drive's cache) */
#endif
        r = fsync(fd);
    int err = errno;
    close(fd);
    if (r && (err == EINVAL || err == ENOTSUP || err == ENOSYS)) {
        if (!__atomic_exchange_n(&unflushable_said, 1, __ATOMIC_RELAXED))
            fprintf(stderr, "[fs] %s: this file system cannot flush a folder (errno %d); saves go on without it\n", path, err);
        return 1;
    }
    if (r) { fprintf(stderr, "[fs] %s: flushing the folder failed (errno %d)\n", path, err); SetLastError(rt_win32_error(err)); }
    return !r;
}
#endif

/* Whether to go on when the save lock was not taken (`refused` says what is not done otherwise).
 * By default yes, as before the lock could fail: one process loses nothing, only two at once
 * could apply or drop each other's commit. SSBU_FS_LOCK_STRICT=1 refuses instead. It is not the
 * default because a file system without locks (NFS without its lock daemon: ENOLCK) or a
 * non-file where the lock file goes would then leave the save unmountable. (Read at each call:
 * fstest switches it.) */
static int saves_go_on(SaveLock l, const char *root, const char *refused) {
    if (saves_locked(l)) return 1;
    DWORD err = GetLastError();
    const char *e = getenv("SSBU_FS_LOCK_STRICT");
    int strict = e && !strcmp(e, "1");
    fprintf(stderr, "[fs] %s: the save lock could not be taken (error %lu): %s\n", root, (unsigned long)err,
            strict ? refused : "going on without it (SSBU_FS_LOCK_STRICT=1 refuses)");
    return !strict;
}

#ifdef FS_TEST
/* tools/dev/fstest.c: SSBU_FS_CRASH_AT=n ends the process at the n-th of these, as a crash would */
static void crash_point(void) {
    static int at = -1, count;
    if (at < 0) { const char *s = getenv("SSBU_FS_CRASH_AT"); at = s ? atoi(s) : 0; }
    if (++count != at) return;
#ifdef _WIN32
    TerminateProcess(GetCurrentProcess(), 99);
#endif
    _exit(99);
}
#else
#define crash_point() ((void)0)
#endif

static DWORD attributes(const char *p) { return GetFileAttributesA(p); }
static int absent(const char *p) {   /* nothing there - not a path that could not be looked at (no access, a disk error) */
    if (attributes(p) != INVALID_FILE_ATTRIBUTES) return 0;
    DWORD e = GetLastError();
    return e == ERROR_FILE_NOT_FOUND || e == ERROR_PATH_NOT_FOUND;
}
static int is_dir(const char *p) { DWORD a = attributes(p); return a != INVALID_FILE_ATTRIBUTES && (a & FILE_ATTRIBUTE_DIRECTORY); }
static int is_file(const char *p) { DWORD a = attributes(p); return a != INVALID_FILE_ATTRIBUTES && !(a & FILE_ATTRIBUTE_DIRECTORY); }
static void join(char *out, size_t n, const char *dir, const char *rel) {   /* (dir "": rel alone) */
    if (dir[0] && rel[0]) snprintf(out, n, "%s\\%s", dir, rel); else snprintf(out, n, "%s", dir[0] ? dir : rel);
}
static void make_parents(const char *path) {   /* the folders above `path` */
    char tmp[1024];
    snprintf(tmp, sizeof tmp, "%s", path);
    char *s = strrchr(tmp, '\\');
    if (s) { *s = 0; make_dirs(tmp); }
}
static void parent_of(char *out, size_t n, const char *path) {
    snprintf(out, n, "%s", path);
    char *s = strrchr(out, '\\');
    if (s) *s = 0; else snprintf(out, n, ".");
}

#ifdef _WIN32
/* Windows will not replace or delete a file marked read-only (a save copied from read-only
 * media): the mark goes first. */
static void not_read_only(const char *path) {
    DWORD a = GetFileAttributesA(path), b = a & ~(FILE_ATTRIBUTE_READONLY | FILE_ATTRIBUTE_DIRECTORY);
    if (a != INVALID_FILE_ATTRIBUTES && (a & FILE_ATTRIBUTE_READONLY)) SetFileAttributesA(path, b ? b : FILE_ATTRIBUTE_NORMAL);
}
/* MoveFileEx will not replace a file another handle has open, even one that shares deletion
 * (the game reading a committed file it then saves): ERROR_ACCESS_DENIED. A POSIX-style rename
 * does (NTFS, Windows 10 1607 and later), and that handle keeps reading the file it opened.
 * 0 with the move's own error if it cannot. */
typedef struct { DWORD flags; HANDLE root; DWORD len; WCHAR name[1024]; } RenameInfo;   /* FILE_RENAME_INFO, with Flags */
static int replace_open_file(const char *from, const char *to) {
    RenameInfo info = {.flags = 0x1 | 0x2};   /* FILE_RENAME_FLAG_REPLACE_IF_EXISTS | FILE_RENAME_FLAG_POSIX_SEMANTICS */
    DWORD err = GetLastError();
    int n = err == ERROR_ACCESS_DENIED ? MultiByteToWideChar(CP_ACP, 0, to, -1, info.name, 1024) : 0, ok = 0;
    HANDLE f = n > 0 ? CreateFileA(from, DELETE | SYNCHRONIZE, SHARE_ALL, NULL, OPEN_EXISTING, 0, NULL) : INVALID_HANDLE_VALUE;
    if (f != INVALID_HANDLE_VALUE) {
        info.len = (DWORD)(n - 1) * sizeof(WCHAR);
        ok = SetFileInformationByHandle(f, (FILE_INFO_BY_HANDLE_CLASS)22 /* FileRenameInfoEx */, &info,
                                        (DWORD)(FIELD_OFFSET(RenameInfo, name) + info.len + sizeof(WCHAR))) != 0;
        CloseHandle(f);
    }
    if (!ok) SetLastError(err);
    return ok;
}
#else
#define not_read_only(path) ((void)0)   /* (POSIX: a file's own permissions never stop a rename or a deletion) */
#define replace_open_file(from, to) 0   /* (rename replaces an open file) */
#endif

/* The game's own opens: a moment's wait while another program holds the file (its thread waits with it: a quarter of a
 * second at most), and a line in the log for any reason but "not there" - the game is told "path not found" for all of
 * them, and nothing showed that a file could not be opened at all. */
static HANDLE open_for_game(const char *path, DWORD access) {
    HANDLE h = host_open_patient(path, access, 250, 0);
    DWORD e = h == INVALID_HANDLE_VALUE ? GetLastError() : 0;
    static volatile LONG said;
    if (e && e != ERROR_FILE_NOT_FOUND && e != ERROR_PATH_NOT_FOUND && !is_dir(path) && InterlockedIncrement(&said) <= 32)
        fprintf(stderr, "[fs] cannot open %s: system error %lu, %s\n", path, (unsigned long)e, host_open_why(e));
    if (e) SetLastError(e);
    return h;
}

/* Windows: a file someone holds open (an antivirus scan, a backup) cannot be moved or deleted
 * for a moment - tried again for about a second. */
static int held(void) { DWORD e = GetLastError(); return e == ERROR_SHARING_VIOLATION || e == ERROR_LOCK_VIOLATION || e == ERROR_ACCESS_DENIED; }
static int move_file(const char *from, const char *to) {
    not_read_only(to);
    for (DWORD wait = 1;; wait *= 2) {
        if (MoveFileExA(from, to, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH) || replace_open_file(from, to)) return 1;
        if (!held() || wait > 512) return 0;
        Sleep(wait);
    }
}
/* A move that never replaces (0 if something is at `to`), on the disk when it returns: the
 * journal becoming the marker. */
static int move_new(const char *from, const char *to) {
    for (DWORD wait = 1;; wait *= 2) {
        if (MoveFileExA(from, to, MOVEFILE_WRITE_THROUGH)) return 1;
        if (!held() || wait > 512) return 0;
        Sleep(wait);
    }
}
static int delete_file(const char *path) {
    not_read_only(path);
    for (DWORD wait = 1;; wait *= 2) {
        if (DeleteFileA(path) || !is_file(path)) return 1;
        if (!held() || wait > 512) return 0;
        Sleep(wait);
    }
}
static void remove_tree(const char *dir) {
    char pat[1024], sub[1024];
    WIN32_FIND_DATAA fd;
    snprintf(pat, sizeof pat, "%s\\*", dir);
    HANDLE h = FindFirstFileA(pat, &fd);
    if (h != INVALID_HANDLE_VALUE) {
        do {
            if (!strcmp(fd.cFileName, ".") || !strcmp(fd.cFileName, "..")) continue;
            join(sub, sizeof sub, dir, fd.cFileName);
            if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) remove_tree(sub); else delete_file(sub);
        } while (FindNextFileA(h, &fd));
        FindClose(h);
    }
    not_read_only(dir);
    RemoveDirectoryA(dir);
}
static int folder_empty(const char *dir) {
    char pat[1024];
    WIN32_FIND_DATAA fd;
    int empty = 1;
    snprintf(pat, sizeof pat, "%s\\*", dir);
    HANDLE h = FindFirstFileA(pat, &fd);
    if (h == INVALID_HANDLE_VALUE) return 1;
    do empty = !strcmp(fd.cFileName, ".") || !strcmp(fd.cFileName, "..");
    while (empty && FindNextFileA(h, &fd));
    FindClose(h);
    return empty;
}
static int write_all(HANDLE h, const void *data, size_t n) {
    const u8 *p = data;
    while (n) {
        DWORD chunk = n > (1u << 30) ? (1u << 30) : (DWORD)n, put = 0;
        if (!WriteFile(h, p, chunk, &put, NULL) || !put) return 0;
        p += put; n -= put;
    }
    return 1;
}
static int copy_file(const char *from, const char *to) {
    HANDLE a = CreateFileA(from, GENERIC_READ, SHARE_ALL, NULL, OPEN_EXISTING, FILE_FLAG_SEQUENTIAL_SCAN, NULL);
    if (a == INVALID_HANDLE_VALUE) return 0;
    HANDLE b = CreateFileA(to, GENERIC_WRITE, SHARE_ALL, NULL, CREATE_ALWAYS, 0, NULL);
    int ok = b != INVALID_HANDLE_VALUE;
    u8 *buf = ok ? malloc(1 << 16) : NULL;
    for (ok = ok && buf;;) {
        DWORD got = 0;
        if (!ok || !ReadFile(a, buf, 1 << 16, &got, NULL)) { ok = 0; break; }
        if (!got) break;
        if (!write_all(b, buf, got)) { ok = 0; break; }
    }
    free(buf);
    CloseHandle(a);
    if (b != INVALID_HANDLE_VALUE) CloseHandle(b);
    if (!ok) DeleteFileA(to);
    return ok;
}
static char *read_text(const char *path) {   /* the whole file, NUL-terminated; NULL if unreadable */
    HANDLE f = CreateFileA(path, GENERIC_READ, SHARE_ALL, NULL, OPEN_EXISTING, 0, NULL);
    if (f == INVALID_HANDLE_VALUE) return NULL;
    LARGE_INTEGER s;
    char *t = NULL;
    if (GetFileSizeEx(f, &s) && s.QuadPart < (16 << 20) && (t = malloc((size_t)s.QuadPart + 1))) {
        if (s.QuadPart && !pread_all(f, 0, t, (u64)s.QuadPart)) { free(t); t = NULL; }
        else t[s.QuadPart] = 0;
    }
    CloseHandle(f);
    return t;
}

/* "save:/a//b/" -> "a\b", the path within the mount; 0 for one leaving it (".."). */
static int rel_path(char *out, size_t n, const char *rest) {
    size_t k = 0;
    for (;;) {
        while (*rest == '/' || *rest == '\\') rest++;
        size_t len = strcspn(rest, "/\\");
        if (!len) break;
        if (len == 2 && rest[0] == '.' && rest[1] == '.') return 0;
        if (!(len == 1 && rest[0] == '.')) {
            if (k + len + 2 > n) return 0;
            if (k) out[k++] = '\\';
            memcpy(out + k, rest, len);
            k += len;
        }
        rest += len;
    }
    out[k] = 0;
    return 1;
}

/* tombstones */
static int tomb_hides(struct Mount *m, const char *rel) {   /* rel, or a folder it is in, was deleted */
    for (int i = 0; i < m->ntomb; i++) {
        size_t n = strlen(m->tomb[i]);
        if (!_strnicmp(m->tomb[i], rel, n) && (rel[n] == 0 || rel[n] == '\\')) return 1;
    }
    return 0;
}
static void tomb_add(struct Mount *m, const char *rel) {
    for (int i = 0; i < m->ntomb; i++) if (!_stricmp(m->tomb[i], rel)) return;
    m->tomb = realloc(m->tomb, sizeof *m->tomb * (size_t)(m->ntomb + 1));
    m->tomb[m->ntomb++] = _strdup(rel);
}
static void tomb_clear(struct Mount *m) {
    for (int i = 0; i < m->ntomb; i++) free(m->tomb[i]);
    free(m->tomb);
    m->tomb = NULL;
    m->ntomb = 0;
}

/* Where `rel` is in the save as the game sees it: 2 a folder, 1 a file, 0 nowhere; `out` its
 * host path (the working copy first). */
static int view(struct Mount *m, const char *rel, char *out, size_t n) {
    join(out, n, m->work, rel);
    DWORD a = attributes(out);
    if (a == INVALID_FILE_ATTRIBUTES && !tomb_hides(m, rel)) { join(out, n, m->root, rel); a = attributes(out); }
    return a == INVALID_FILE_ATTRIBUTES ? 0 : a & FILE_ATTRIBUTE_DIRECTORY ? 2 : 1;
}
static int view_parent_is_dir(struct Mount *m, const char *rel) {
    char parent[512], path[1024];
    snprintf(parent, sizeof parent, "%s", rel);
    char *s = strrchr(parent, '\\');
    if (!s) return 1;   /* (the mount's root) */
    *s = 0;
    return view(m, parent, path, sizeof path) == 2;
}

/* The journal's text. */
typedef struct { char *p; size_t n, cap; int bad, lines; } Text;
static void text_line(Text *t, const char *op, const char *arg) {
    size_t need = strlen(op) + strlen(arg) + 3;
    if (t->n + need + 1 > t->cap) {
        size_t cap = (t->cap + need) * 2;
        char *p = realloc(t->p, cap);
        if (!p) { t->bad = 1; return; }
        t->p = p;
        t->cap = cap;
    }
    if (arg[0]) t->n += (size_t)sprintf(t->p + t->n, "%s\t%s\n", op, arg);
    else t->n += (size_t)sprintf(t->p + t->n, "%s\n", op);
    t->lines++;
}

/* What a commit deletes under the deleted path `rel`: what the committed folder has there that
 * the working folder does not replace with the same kind of entry. */
static void journal_deletes(Text *t, struct Mount *m, const char *rel) {
    char r[1024], w[1024], pat[1024], sub[512];
    join(r, sizeof r, m->root, rel);
    join(w, sizeof w, m->work, rel);
    DWORD ra = attributes(r), wa = attributes(w);
    if (ra == INVALID_FILE_ATTRIBUTES) return;
    int rdir = (ra & FILE_ATTRIBUTE_DIRECTORY) != 0;
    if (wa == INVALID_FILE_ATTRIBUTES || rdir != ((wa & FILE_ATTRIBUTE_DIRECTORY) != 0)) { text_line(t, rdir ? "Dd" : "Df", rel); return; }
    if (!rdir) return;   /* (a file the new one replaces) */
    WIN32_FIND_DATAA fd;
    snprintf(pat, sizeof pat, "%s\\*", r);
    HANDLE h = FindFirstFileA(pat, &fd);
    if (h == INVALID_HANDLE_VALUE) return;
    do {
        if (!strcmp(fd.cFileName, ".") || !strcmp(fd.cFileName, "..")) continue;
        join(sub, sizeof sub, rel, fd.cFileName);
        journal_deletes(t, m, sub);
    } while (FindNextFileA(h, &fd));
    FindClose(h);
}

/* Every folder (M) and file (F) of the working folder, parents first; each file and folder
 * flushed. 0 if one could not be: the commit then fails before it is decided. */
static int journal_work(Text *t, const char *work, const char *rel) {
    char dir[1024], pat[1024], sub[512], full[1024];
    WIN32_FIND_DATAA fd;
    int ok = 1;
    join(dir, sizeof dir, work, rel);
    snprintf(pat, sizeof pat, "%s\\*", dir);
    HANDLE h = FindFirstFileA(pat, &fd);
    if (h == INVALID_HANDLE_VALUE) return 1;
    do {
        if (!strcmp(fd.cFileName, ".") || !strcmp(fd.cFileName, "..")) continue;
        join(sub, sizeof sub, rel, fd.cFileName);
        if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) {
            text_line(t, "M", sub);
            ok &= journal_work(t, work, sub);
        } else {
            join(full, sizeof full, work, sub);
            HANDLE f = CreateFileA(full, GENERIC_READ | GENERIC_WRITE, SHARE_ALL, NULL, OPEN_EXISTING, 0, NULL);
            ok &= f != INVALID_HANDLE_VALUE && FlushFileBuffers(f);
            if (f != INVALID_HANDLE_VALUE) CloseHandle(f);
            text_line(t, "F", sub);
        }
    } while (FindNextFileA(h, &fd));
    FindClose(h);
    ok &= flush_dir(dir);
    return ok;
}

static int journal_rel_ok(const char *rel) {   /* (a marker names paths inside the save only) */
    char check[512];
    return rel[0] && !strchr(rel, ':') && rel[0] != '\\' && rel[0] != '/' && rel_path(check, sizeof check, rel) && !strcmp(check, rel);
}

/* Apply the decided commit in <root>.commit. Each step can be done again, so a commit cut
 * short is finished by running this once more. 1: done, the marker is gone (or there was none);
 * 0: the marker was incomplete and is dropped, the save stays as it was; -1: a step failed, the
 * marker stays. */
static int journal_apply(const char *root) {
    char marker[1024], parent[1024], work[1024] = "", a[1024], b[1024];
    snprintf(marker, sizeof marker, "%s.commit", root);
    parent_of(parent, sizeof parent, root);
    if (absent(marker)) return 1;
    char *text = read_text(marker);   /* (NULL too when the marker could not be looked at: tried again later) */
    if (!text) return -1;
    size_t len = strlen(text), head = strlen(JOURNAL_FORMAT "\n");
    if (len < head + 2 || memcmp(text, JOURNAL_FORMAT "\n", head) || strcmp(text + len - 2, "E\n") || (len > head + 2 && text[len - 3] != '\n')) {
        free(text);
        fprintf(stderr, "[fs] %s: an incomplete save journal, ignored (the save stays as it was)\n", marker);
        if (!delete_file(marker)) return -1;
        flush_dir(parent);
        return 0;
    }
    if (!flush_dir(parent)) {   /* (nothing moved over the committed save before the marker's name is on the disk) */
        free(text);
        fprintf(stderr, "[fs] %s: the save's folder could not be flushed (error %lu); applied later\n", marker, (unsigned long)GetLastError());
        return -1;
    }
    int ok = 1;
    for (char *line = text + head, *next; ok && *line; line = next) {
        next = strchr(line, '\n');
        *next++ = 0;
        char *arg = strchr(line, '\t');
        if (arg) *arg++ = 0; else arg = line + strlen(line);
        if (!strcmp(line, "E")) break;
        if (!strcmp(line, "W")) {
            ok = arg[0] && strspn(arg, "0123456789") == strlen(arg);
            snprintf(work, sizeof work, "%s.work.%s", root, arg);
            continue;
        }
        if (!work[0] || !journal_rel_ok(arg)) { ok = 0; break; }
        join(a, sizeof a, root, arg);
        if (!strcmp(line, "Dd")) {   /* a folder that goes */
            if (is_dir(a)) remove_tree(a);
            parent_of(b, sizeof b, a);
            ok = !is_dir(a) && (!is_dir(b) || flush_dir(b));   /* (an I/O error fails the step: the marker must not go before it is on the disk) */
        } else if (!strcmp(line, "Df")) {   /* a file that goes */
            ok = !is_file(a) || delete_file(a);
            parent_of(b, sizeof b, a);
            ok = ok && (!is_dir(b) || flush_dir(b));
        } else if (!strcmp(line, "M")) {   /* a folder the save has now */
            if (!is_dir(a)) { make_parents(a); CreateDirectoryA(a, NULL); }
            parent_of(b, sizeof b, a);
            ok = is_dir(a) && flush_dir(b);
        } else if (!strcmp(line, "F")) {   /* a file: the working copy moves over the committed one */
            join(b, sizeof b, work, arg);
            if (!absent(b)) { make_parents(a); ok = move_file(b, a); }   /* (absent: moved already; one that cannot be looked at fails the move) */
            else { parent_of(b, sizeof b, a); ok = !is_dir(b) || flush_dir(b); }   /* (moved by a try whose flush failed: flushed now, before the marker goes) */
        } else ok = 0;
        crash_point();
    }
    free(text);
    if (!ok) {
        fprintf(stderr, "[fs] %s: could not finish applying a save (error %lu); tried again later\n", marker, (unsigned long)GetLastError());
        return -1;
    }
    crash_point();
    if (!delete_file(marker)) return -1;
    flush_dir(parent);   /* (before anything else goes into the working folder: the marker must not be applied twice.
                          * An I/O error here is logged, not a failure: the commit is applied, and its marker gone) */
    crash_point();
    return 1;
}

/* A commit applied: the working folder starts again empty. */
static void journal_done(struct Mount *m) {
    tomb_clear(m);
    remove_tree(m->work);
    CreateDirectoryA(m->work, NULL);
    m->pending = 0;
}

/* A decided commit of this mount that is not all applied: try it again (or note that another
 * process finished it). 1 when none is left. */
static int journal_settle(struct Mount *m) {
    if (!m->pending) return 1;
    SaveLock l = lock_saves(m->root);
    if (saves_go_on(l, m->root, "a decided commit waits") && journal_apply(m->root) >= 0) journal_done(m);
    unlock_saves(l);
    return !m->pending;
}

/* Before a save is mounted: finish a commit that was decided, then drop the working folders
 * and half-written journals of processes that no longer run. */
static u32 journal_recover(const char *root) {
    char pat[1024], parent[1024], path[1024];
    const char *leaf = strrchr(root, '\\') ? strrchr(root, '\\') + 1 : root;
    size_t n = strlen(leaf);
    snprintf(path, sizeof path, "%s.commit", root);
    int decided = attributes(path) != INVALID_FILE_ATTRIBUTES, applied = journal_apply(root);
    if (applied < 0) return R_HOST_FAILURE;   /* (nothing is dropped while a commit still needs its files) */
    if (decided && applied) fprintf(stderr, "[fs] finished applying a save that was committed but cut short (%s)\n", root);
    snprintf(pat, sizeof pat, "%s.*", root);
    parent_of(parent, sizeof parent, root);
    WIN32_FIND_DATAA fd;
    HANDLE h = FindFirstFileA(pat, &fd);
    if (h == INVALID_HANDLE_VALUE) return 0;
    do {
        const char *name = fd.cFileName, *pid = NULL;
        if (_strnicmp(name, leaf, n) || name[n] != '.') continue;
        if (!_strnicmp(name + n + 1, "work.", 5)) pid = name + n + 6;
        else if (!_strnicmp(name + n + 1, "journal.", 8)) pid = name + n + 9;
        if (!pid || !pid[0] || strlen(pid) > 10 || strspn(pid, "0123456789") != strlen(pid)) continue;
        unsigned long long id = strtoull(pid, NULL, 10);
        if (id > 0xFFFFFFFFull || (DWORD)id == GetCurrentProcessId() || pid_alive((DWORD)id)) continue;
        join(path, sizeof path, parent, name);
        if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) remove_tree(path); else delete_file(path);
        fprintf(stderr, "[fs] dropped %s, not committed by a run that ended (process %llu)\n", name, id);
    } while (FindNextFileA(h, &fd));
    FindClose(h);
    return 0;
}

static int writer_open(u32 mount) {   /* a file of the mount is open for writing */
    int found = 0;
    EnterCriticalSection(&lock);
    for (int i = 1; i < 512 && !found; i++)
        found = handles[i].used && handles[i].kind == FILE_ENTRY && handles[i].mount == mount && (handles[i].mode & OPEN_WRITE);
    LeaveCriticalSection(&lock);
    return found;
}

/* Whether the marker is this process's journal: it starts as journal_commit writes one, with this
 * process's id on its W line. (Not readable: not known to be, so not.) */
static int marker_is_mine(const char *marker, const char *pid) {
    char want[64], *text = read_text(marker);
    snprintf(want, sizeof want, "%s\nW\t%s\n", JOURNAL_FORMAT, pid);
    int mine = text && !strncmp(text, want, strlen(want));
    free(text);
    return mine;
}

static volatile LONG save_commits;
long fs_save_commits(void) { return save_commits; }   /* (hle_swap.c) */
static u32 journal_commit(struct Mount *m) {
    char journal[1024], marker[1024], pid[16];
    if (writer_open(m->id)) return R_WRITE_FILE_OPEN;   /* ([sdk] FileSystemAccessor::Commit refuses too) */
    if (swap_waiting()) return 0;   /* (behind the game being played, whose save it is: with the first commit after its turn) */
    SaveLock l = lock_saves(m->root);
    if (!saves_go_on(l, m->root, "the commit is refused")) return R_HOST_FAILURE;
    if (journal_apply(m->root) < 0) { unlock_saves(l); return R_HOST_FAILURE; }   /* (a decided commit first, whichever process made it) */
    if (m->pending) journal_done(m);
    if (!m->ntomb && folder_empty(m->work)) { unlock_saves(l); return 0; }   /* (nothing changed) */
    snprintf(pid, sizeof pid, "%lu", (unsigned long)GetCurrentProcessId());
    snprintf(journal, sizeof journal, "%s.journal.%s", m->root, pid);
    snprintf(marker, sizeof marker, "%s.commit", m->root);
    Text t = {0};
    text_line(&t, JOURNAL_FORMAT, "");
    text_line(&t, "W", pid);
    for (int i = 0; i < m->ntomb; i++) {
        int covered = 0;   /* (a deleted folder's walk has it) */
        for (int k = 0; k < m->ntomb && !covered; k++) {
            size_t n = strlen(m->tomb[k]);
            covered = k != i && !_strnicmp(m->tomb[k], m->tomb[i], n) && m->tomb[i][n] == '\\';
        }
        if (!covered) journal_deletes(&t, m, m->tomb[i]);
    }
    int ok = journal_work(&t, m->work, ""), changes = t.lines - 2;
    text_line(&t, "E", "");
    ok = ok && !t.bad;
    HANDLE f = ok ? CreateFileA(journal, GENERIC_WRITE, SHARE_ALL, NULL, CREATE_ALWAYS, 0, NULL) : INVALID_HANDLE_VALUE;
    if (f != INVALID_HANDLE_VALUE) {
        ok = write_all(f, t.p, t.n / 2);
        crash_point();   /* (half the journal written) */
        ok = ok && write_all(f, t.p + t.n / 2, t.n - t.n / 2) && FlushFileBuffers(f);
        CloseHandle(f);
    } else ok = 0;
    free(t.p);
    crash_point();
    /* the decision: the journal takes the marker's name, never over another marker (journal_apply
     * above left none). A move that went through but whose flush failed is decided but not known
     * to be on the disk: left pending, not applied now */
    int synced = ok && move_new(journal, marker);
    DWORD move_error = GetLastError();
    if (ok && !synced) {   /* (journal_apply above left no marker, but without the lock another process may have put its
                            * own there in between: a marker counts as this decision only if its W line is this process) */
        ok = marker_is_mine(marker, pid);
        if (ok && !absent(journal)) DeleteFileA(journal);   /* (a link-then-unlink move cut short: one file under both names) */
    }
    SetLastError(move_error);
    if (!ok) {   /* not decided: the committed save is as it was */
        fprintf(stderr, "[fs] commit of %s failed before it was decided (error %lu)\n", m->root, (unsigned long)GetLastError());
        DeleteFileA(journal);
        unlock_saves(l);
        return R_HOST_FAILURE;
    }
    crash_point();   /* (decided) */
    m->pending = 1;
    if (!synced) fprintf(stderr, "[fs] commit of %s decided, but its flush failed (error %lu); applied later\n", m->root, (unsigned long)GetLastError());
    else if (journal_apply(m->root) >= 0) journal_done(m);
    unlock_saves(l);
    if (!m->pending) { InterlockedIncrement(&save_commits); fprintf(stderr, "[fs] save committed (%d changes)\n", changes); }
    return m->pending ? R_HOST_FAILURE : 0;   /* (pending: every call on the mount tries it again first; the next mount finishes it) */
}

static int save_mounted(const char *root) {   /* (a second mount would share the first's working folder) */
    for (int i = 0; i < 16; i++)
        if (__atomic_load_n(&mounts[i].kind, __ATOMIC_ACQUIRE) == M_SAVE && !_stricmp(mounts[i].root, root)) return 1;
    return 0;
}

static u32 journal_mount(const char *name, const char *where) {
    char root[512], work[540], journal[540];
    snprintf(root, sizeof root, "%s", where);
    for (char *p = root; *p; p++) if (*p == '/') *p = '\\';
    EnterCriticalSection(&jlock);
    u32 r = mount_named(name) || save_mounted(root) ? R_MOUNT_EXISTS : 0;
    if (!r) {
        make_dirs(root);
        SaveLock l = lock_saves(root);
        r = saves_go_on(l, root, "the save is not mounted") ? journal_recover(root) : R_HOST_FAILURE;   /* (strict: nothing recovered or dropped without it) */
        if (!r) {   /* (left by a process that had this number before) */
            snprintf(work, sizeof work, "%s.work.%lu", root, (unsigned long)GetCurrentProcessId());
            snprintf(journal, sizeof journal, "%s.journal.%lu", root, (unsigned long)GetCurrentProcessId());
            remove_tree(work);
            DeleteFileA(journal);
            if (!CreateDirectoryA(work, NULL)) r = R_HOST_FAILURE;
        }
        unlock_saves(l);
        if (r) fprintf(stderr, "[fs] cannot mount the save in %s (error %lu)\n", root, (unsigned long)GetLastError());
        else r = add_mount(name, M_SAVE, root, work, 0);
    }
    LeaveCriticalSection(&jlock);
    return r;
}

/* The save mount's own versions of the file calls; with jlock held. */
static u32 save_rel(struct Mount *m, const char *rest, char *rel, size_t n) {
    if (!journal_settle(m)) return R_HOST_FAILURE;
    return rel_path(rel, n, rest) ? 0 : R_PATH_NOT_FOUND;
}

static u32 save_open(struct Mount *m, const char *rest, Handle *h) {
    char rel[512], path[1024], w[1024];
    u32 r = save_rel(m, rest, rel, sizeof rel);
    if (r) return r;
    if (view(m, rel, path, sizeof path) != 1) return R_PATH_NOT_FOUND;
    if (h->mode & OPEN_WRITE) {   /* copy-on-write: a committed file is never opened for writing (one already open for
                                   * reading keeps reading the committed copy, without this handle's writes) */
        join(w, sizeof w, m->work, rel);
        if (strcmp(w, path)) {
            make_parents(w);
            if (!copy_file(path, w)) return R_HOST_FAILURE;
            snprintf(path, sizeof path, "%s", w);
        }
    }
    h->host = open_for_game(path, GENERIC_READ | (h->mode & OPEN_WRITE ? GENERIC_WRITE : 0));
    return h->host == INVALID_HANDLE_VALUE ? R_PATH_NOT_FOUND : 0;
}

/* ARCropolis takes the game's region from the text language in the save, and US English when there is no save. The game makes
 * its save in the language it is given (GetDesiredLanguage), so at the first start in any other one ARCropolis had made room
 * for the mods' files in the wrong region: HDR's title screen was cut at the size of the game's own and the game crashed
 * there (0.6.2: 11 reports, none of them in US English; hidden test starts, which always have a new save), and a mod's
 * file for one region (+eu_it) was left out. Asked for that file with no save there, it is told the language the new save
 * will have, as it reads at every later start. Only it: the game and every other caller still find no save.
 * SSBU_ARC_NEW_SAVE_LANGUAGE (on unless 0). The save's text language, or -1. */
int save_language_new(const char **code);   /* (hle_env.c) */
static int new_save_language(Cpu *c, const char *rest) {
    char from[128];
    if (!language_asked_by_arcropolis(rt_describe(c->x[30], from, sizeof from), rest)) return -1;
    const char *e = getenv("SSBU_ARC_NEW_SAVE_LANGUAGE"), *code;
    if (e && *e == '0') return -1;
    int v = save_language_new(&code);
    static volatile LONG logged;
    if (!InterlockedExchange(&logged, 1))
        fprintf(stderr, "[fs] no save yet: ARCropolis is told the language the new one will have: %d (%s)\n", v, code);
    return v;
}

static u32 save_create(struct Mount *m, const char *rest, i64 size, int dir) {
    char rel[512], path[1024];
    u32 r = save_rel(m, rest, rel, sizeof rel);
    if (r) return r;
    if (!rel[0] || view(m, rel, path, sizeof path)) return R_PATH_EXISTS;
    if (!view_parent_is_dir(m, rel)) return R_PATH_NOT_FOUND;
    join(path, sizeof path, m->work, rel);
    make_parents(path);
    if (dir) return CreateDirectoryA(path, NULL) ? 0 : R_HOST_FAILURE;
    HANDLE f = CreateFileA(path, GENERIC_WRITE, SHARE_ALL, NULL, CREATE_NEW, 0, NULL);
    if (f == INVALID_HANDLE_VALUE) return R_HOST_FAILURE;
    LARGE_INTEGER s;
    s.QuadPart = size;
    SetFilePointerEx(f, s, NULL, FILE_BEGIN);
    SetEndOfFile(f);
    CloseHandle(f);
    return 0;   /* (a deleted file of this name stays deleted: the commit deletes it, then moves this one in) */
}

static void listing_add(Handle *h, const char *name, size_t len, int type, u64 size);
static void listing_free(Handle *h);
/* A host folder's entries into a listing, without those a tombstone of `m` hides. `merge`: an
 * entry already listed (the committed copy of a working file) takes this one's size instead. */
static int listing_host(Handle *h, const char *dir, int mode, struct Mount *m, const char *rel, int merge) {
    char pat[1024], sub[512];
    WIN32_FIND_DATAA fd;
    snprintf(pat, sizeof pat, "%s\\*", dir);
    HANDLE fh = FindFirstFileA(pat, &fd);
    if (fh == INVALID_HANDLE_VALUE) return 0;
    do {
        int isdir = (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
        u64 size = (u64)fd.nFileSizeHigh << 32 | fd.nFileSizeLow;
        if (!strcmp(fd.cFileName, ".") || !strcmp(fd.cFileName, "..") || !(mode & (isdir ? LIST_DIRS : LIST_FILES))) continue;
        if (!link_followed(dir, &fd, &size)) continue;
        if (m) { join(sub, sizeof sub, rel, fd.cFileName); if (tomb_hides(m, sub)) continue; }
        i64 k = merge ? 0 : h->count;
        while (k < h->count && _stricmp(h->names[k], fd.cFileName)) k++;
        if (k < h->count) { h->types[k] = isdir ? DIR_ENTRY : FILE_ENTRY; h->sizes[k] = size; }
        else listing_add(h, fd.cFileName, strlen(fd.cFileName), isdir ? DIR_ENTRY : FILE_ENTRY, size);
    } while (!h->list_failed && FindNextFileA(fh, &fd));
    FindClose(fh);
    return 1;
}

static u32 save_list(struct Mount *m, const char *rest, int mode, Handle *h) {   /* committed entries, then the working folder's */
    char rel[512], path[1024];
    u32 r = save_rel(m, rest, rel, sizeof rel);
    if (r) return r;
    if (view(m, rel, path, sizeof path) != 2) return R_PATH_NOT_FOUND;
    if (!tomb_hides(m, rel)) { join(path, sizeof path, m->root, rel); listing_host(h, path, mode, m, rel, 0); }
    join(path, sizeof path, m->work, rel);
    listing_host(h, path, mode, NULL, NULL, 1);
    return h->list_failed ? R_HOST_FAILURE : 0;
}

static u32 save_delete(struct Mount *m, const char *rest, int dir) {
    char rel[512], path[1024];
    u32 r = save_rel(m, rest, rel, sizeof rel);
    if (r) return r;
    if (!rel[0] || view(m, rel, path, sizeof path) != (dir ? 2 : 1)) return R_PATH_NOT_FOUND;
    if (dir) {   /* only an empty folder, as the host's own RemoveDirectory */
        Handle h = {0};
        r = save_list(m, rest, LIST_DIRS | LIST_FILES, &h);
        i64 n = h.count;
        listing_free(&h);
        if (r) return r;
        if (n) return R_PATH_NOT_FOUND;
    }
    join(path, sizeof path, m->work, rel);
    if (dir ? is_dir(path) && !RemoveDirectoryA(path) : is_file(path) && !delete_file(path)) return R_HOST_FAILURE;
    join(path, sizeof path, m->root, rel);
    if (attributes(path) != INVALID_FILE_ATTRIBUTES) tomb_add(m, rel);
    return 0;
}

/* ---- mounting -------------------------------------------------------------------- */
HLE(_ZN2nn2fs12SetAllocatorEPFPvmEPFvS1_mE) { (void)c; ready(); }
HLE(_ZN2nn2fs22QueryMountRomCacheSizeEPm) { ready(); st64(c->x[0], 0x1000); c->x[0] = 0; }
void skyline_load_plugins(Cpu *c);        /* (hle_skyline.c) */
void native_mods_load(void);             /* (hle_native_mods.c) */

/* Skyline mounts the SD card as sd: for its plugins: here <data dir>/../skyline/sd, with the mods
 * folder as its ultimate/mods (host_path). */
void fs_mount_sd(void) {
    char root[1024];
    snprintf(root, sizeof root, "%s/../skyline/sd", rt_data_dir);
    add_mount("sd", M_HOST, root, NULL, 0);
    add_mount("mods", M_HOST, root, NULL, 0);   /* (host_path: the mods' files) */
}
int skyline_provides(const char *path);
void select_screen_install(void);   /* (hle_select_screen.c) */
void replay_video_install(void);    /* (hle_offline.c) */
#ifdef _WIN32
void rb_map_install(void);   /* (hle_rb_map.c) */
#else
static void rb_map_install(void) {}
#endif
/* (once the RomFS is there, Skyline's plugins load, as on the console) */
HLE(_ZN2nn2fs8MountRomEPKcPvm) {
    ready();
    u32 r = add_mount(P(char, c->x[0]), M_ROM, "", NULL, 0);
    if (!r) { select_screen_install(); replay_video_install(); skyline_load_plugins(c); native_mods_load(); rb_map_install(); }   /* (rb_map_install: hle_rb_map.c, the rollback state map's allocator hooks) */   /* (more select-screen tiles: hle_select_screen.c; the fighter SDK's hook.h mods: hle_native_mods.c) */
    c->x[0] = r;
}
HLE(_ZN2nn2fs17MountCacheStorageEPKc) {
    char root[512];
    ready();
    c->x[0] = add_mount(P(char, c->x[0]), M_HOST, data_root(root, sizeof root, "cache"), NULL, 0);
}
HLE(_ZN2nn2fs13MountSaveDataEPKcRKNS_7account3UidE) {
    char leaf[64], root[512];
    ready();
    u64 uid[2] = {ld64(c->x[1]), ld64(c->x[1] + 8)};
    account_save_id(uid);   /* (a netplay install's own id keeps the usual save) */
    snprintf(leaf, sizeof leaf, "save/%016llx%016llx", uid[0], uid[1]);
    c->x[0] = journal_mount(P(char, c->x[0]), data_root(root, sizeof root, leaf));
}
HLE(_ZN2nn2fs14EnsureSaveDataERKNS_7account3UidE) { ready(); c->x[0] = 0; }
HLE(_ZN2nn2fs18IsSaveDataExistingERKNS_7account3UidE) { ready(); c->x[0] = 1; }
HLE(_ZN2nn2fs15GetSaveDataSizeEPlS1_RKNS_7account3UidE) {
    st64(c->x[0], 64ull << 20);
    if (c->x[1]) st64(c->x[1], 64ull << 20);
    c->x[0] = 0;
}
/* ARCropolis' nn-fuse accessors use C++ vtable layout. Keep the vanilla
 * data.arc lookup and decompression in ARCropolis; only adapt nn::fs calls.
 * The scratch word is guest stack space, not a pointer into native memory. */
enum { FUSE_DELETE = 1, FUSE_ENTRY_TYPE = 10, FUSE_OPEN_FILE = 13, FUSE_READ = 2, FUSE_SIZE = 6 };
static u32 arc_call(Cpu *c, u64 self, unsigned slot, u64 a1, u64 a2, u64 a3, u64 a4, u64 *out) {
    Cpu saved = *c;
    if (out) {
        c->sp -= 16;
        st64(c->sp, 0);
        a1 = c->sp;
    }
    c->x[0] = self;
    c->x[1] = a1;
    c->x[2] = a2;
    c->x[3] = a3;
    c->x[4] = a4;
    c->x[5] = 0;    /* ReadOption */
    rt_call(c, ld64(ld64(self) + 8ull * slot));
    u32 r = (u32)c->x[0];
    if (out) *out = ld64(saved.sp - 16);
    *c = saved;
    return r;
}

HLE(_ZN2nn2fs7UnmountEPKc) {   /* uncommitted changes to a save are discarded, as on the console */
    ready();
    const char *name = P(char, c->x[0]);
    EnterCriticalSection(&jlock);
    struct Mount *m = mount_named(name);
    if (m && m->kind == M_SAVE) {
        if (journal_settle(m)) remove_tree(m->work);
        else fprintf(stderr, "[fs] %s: a save is not all applied yet; finished at the next start\n", m->root);
        tomb_clear(m);
    }
    EnterCriticalSection(&lock);
    u64 accessor = m && m->kind == M_ARC ? m->accessor : 0;
    if (m) __atomic_store_n(&m->kind, 0, __ATOMIC_RELEASE);
    LeaveCriticalSection(&lock);
    LeaveCriticalSection(&jlock);
    if (accessor) arc_call(c, accessor, FUSE_DELETE, 0, 0, 0, 0, NULL);
}
HLE(_ZN2nn2fs6CommitEPKc) {
    ready();
    EnterCriticalSection(&jlock);
    struct Mount *m = mount_named(P(char, c->x[0]));
    c->x[0] = !m ? R_NOT_MOUNTED : m->kind == M_SAVE ? journal_commit(m) : m->kind == M_ARC ? R_UNSUPPORTED : 0;
    LeaveCriticalSection(&jlock);
}

/* ---- queries --------------------------------------------------------------------- */
HLE(_ZN2nn2fs12GetEntryTypeEPNS0_18DirectoryEntryTypeEPKc) {
    const char *rest;
    ready();
    struct Mount *m = find_mount(P(char, c->x[1]), &rest);
    if (!m) { c->x[0] = R_NOT_MOUNTED; return; }
    if (m->kind == M_ROM) {
        u32 d, f = 0;
        if (skyline_provides(rest)) { /* a plugin provides this path as an empty file */ }
        else if (!rom_lookup(rest, &d, &f)) { c->x[0] = R_PATH_NOT_FOUND; return; }
        st32(c->x[0], f == NONE ? DIR_ENTRY : FILE_ENTRY);
    } else if (m->kind == M_ARC) {
        c->x[0] = *rest == '/' ? arc_call(c, m->accessor, FUSE_ENTRY_TYPE, c->x[0], H2G(rest), 0, 0, NULL) : R_PATH_NOT_FOUND;
        return;
    } else if (m->kind == M_SAVE) {
        char rel[512], path[1024];
        EnterCriticalSection(&jlock);
        u32 r = save_rel(m, rest, rel, sizeof rel);
        int type = r ? 0 : view(m, rel, path, sizeof path);
        LeaveCriticalSection(&jlock);
        if (!r && !type && new_save_language(c, rest) >= 0) type = 1;
        if (r || !type) { c->x[0] = r ? r : R_PATH_NOT_FOUND; return; }
        st32(c->x[0], type == 2 ? DIR_ENTRY : FILE_ENTRY);
    } else {
        char path[1024];
        host_path(path, sizeof path, m, rest);
        DWORD a = GetFileAttributesA(path);
        if (a == INVALID_FILE_ATTRIBUTES) { c->x[0] = R_PATH_NOT_FOUND; return; }
        st32(c->x[0], a & FILE_ATTRIBUTE_DIRECTORY ? DIR_ENTRY : FILE_ENTRY);
    }
    c->x[0] = 0;
}

/* ---- files ----------------------------------------------------------------------- */
HLE(_ZN2nn2fs8OpenFileEPNS0_10FileHandleEPKci) {
    const char *rest;
    ready();
    rb_trace_path = P(char, c->x[1]);
    struct Mount *m = find_mount(P(char, c->x[1]), &rest);
    int mode = (int)c->x[2];
    if (!m) { c->x[0] = R_NOT_MOUNTED; return; }
    Handle h = {0};
    h.kind = FILE_ENTRY;
    h.mode = mode;
    h.mount = m->id;
    if (m->kind == M_ROM) {
        u32 d, f;
        if (mode & OPEN_WRITE && (skyline_provides(rest) || rom_lookup(rest, &d, &f))) { c->x[0] = R_UNSUPPORTED; return; }
        if (skyline_provides(rest)) {   /* (an empty file: the plugin is native) */
            h.offset = rom.data;
            h.size = 0;
        } else {
            if (!rom_lookup(rest, &d, &f) || f == NONE) { c->x[0] = R_PATH_NOT_FOUND; return; }
            if (mode & OPEN_WRITE) { c->x[0] = R_UNSUPPORTED; return; }
            h.offset = rom.data + rom_file(f)->offset;
            h.size = rom_file(f)->size;
        }
    } else if (m->kind == M_ARC) {
        if (mode != OPEN_READ || *rest != '/') { c->x[0] = mode != OPEN_READ ? R_UNSUPPORTED : R_PATH_NOT_FOUND; return; }
        u32 r = arc_call(c, m->accessor, FUSE_OPEN_FILE, 0, H2G(rest), OPEN_READ, 0, &h.accessor);
        if (r || !h.accessor) { c->x[0] = r ? r : R_HOST_FAILURE; return; }
    } else if (m->kind == M_SAVE) {
        const char *leaf = rest;
        for (const char *s = rest; *s; s++) if (*s == '/' || *s == '\\' || *s == ':') leaf = s + 1;
        h.system_save = !(mode & OPEN_WRITE) && !_stricmp(leaf, "system_data.bin");
        if (h.system_save) swap_save_turn();
        EnterCriticalSection(&jlock);   /* (held until the handle is in the table: Commit looks for writers there) */
        u32 r = save_open(m, rest, &h);
        if (r == R_PATH_NOT_FOUND && !h.host && h.system_save) {   /* (not there: save_open did not come to opening it) */
            h.new_save_language = new_save_language(c, rest) + 1;
            h.size = LANGUAGE_SAVE_FILE_SIZE;
            if (h.new_save_language) r = 0;
        }
        u64 v = r ? 0 : new_handle(h);
        if (!r && !v) { if (h.host) CloseHandle(h.host); r = R_TOO_MANY_HANDLES; }
        LeaveCriticalSection(&jlock);
        if (r) { c->x[0] = r; return; }
        st64(c->x[0], v);
        c->x[0] = 0;
        return;
    } else {
        char path[1024];
        int enc = 0;
        host_path_ex(path, sizeof path, m, rest, &enc);
        if (enc && (mode & OPEN_WRITE)) { c->x[0] = R_UNSUPPORTED; return; }
        h.host = open_for_game(path, GENERIC_READ | (mode & OPEN_WRITE ? GENERIC_WRITE : 0));
        if (h.host == INVALID_HANDLE_VALUE) { c->x[0] = R_PATH_NOT_FOUND; return; }
        h.encrypted = enc;
        static int mod_files = -1;   /* (SSBU_MOD_FILES_LOG=1, a test aid: every mod file the game opens) */
        if (mod_files < 0) { const char *e = getenv("SSBU_MOD_FILES_LOG"); mod_files = e && *e == '1'; }
        if (mod_files && strstr(path, "\\mods\\")) fprintf(stderr, "[modfile] %s\n", strstr(path, "\\mods\\") + 6);
        const char *extension = strrchr(path, '.');
        if (!(mode & OPEN_WRITE) && extension && !_stricmp(extension, ".nutexb"))
            snprintf(h.texture_path, sizeof h.texture_path, "%s", path);
    }
    u64 v = new_handle(h);
    if (!v) {
        if (h.host) CloseHandle(h.host);
        if (h.accessor) arc_call(c, h.accessor, FUSE_DELETE, 0, 0, 0, 0, NULL);
        c->x[0] = R_TOO_MANY_HANDLES; return;
    }
    st64(c->x[0], v);
    c->x[0] = 0;
}

static u64 file_size(Handle *h) {
    if (!h->host) return h->size;
    LARGE_INTEGER s;
    GetFileSizeEx(h->host, &s);
    return (u64)s.QuadPart;
}

/* The game keeps its text language in its system save, written once when the save is made
 * (language.h), and shows its text in that one whatever language it is given: a save made in
 * another language (a downloaded one) kept the game in that language (#362). When the player
 * chose a language, the save is read with that one; the game writes it back at its next save. */
int save_language_wanted(const char **code);   /* (hle_env.c) */
static void system_save_language(u64 total, i64 offset, u8 *buf, u64 size) {
    if (total != LANGUAGE_SAVE_FILE_SIZE || (u64)offset > LANGUAGE_SAVE_OFFSET || LANGUAGE_SAVE_OFFSET - (u64)offset >= size) return;
    const char *code = NULL;
    int want = save_language_wanted(&code);
    u8 *at = buf + (LANGUAGE_SAVE_OFFSET - (u64)offset);
    static volatile LONG logged;
    if (want < 0 || *at == (u8)want) {
        if (!InterlockedExchange(&logged, 1))
            fprintf(stderr, "[fs] the save's text language: %u%s\n", *at, want < 0 ? " (no language chosen: the save's stays)" : ", the chosen one");
        return;
    }
    if (!InterlockedExchange(&logged, 1))
        fprintf(stderr, "[fs] the save's text language: %u; read as %d, the chosen language's (%s)\n", *at, want, code);
    *at = (u8)want;
}

/* A mod's files added while the game is open (hle_open_add.c): the file table has their data from OPEN_ADD_AT on, far past
 * data.arc's end, and it is read from these files, each at the place after the one before. */
#define OPEN_ADD_AT (1ll << 40)
static struct { HANDLE file; u64 at, size; int encrypted; } open_added[64];
static LONG open_added_n;
u64 open_add_next(void) {
    LONG n = open_added_n;
    return n ? (open_added[n - 1].at + open_added[n - 1].size + 15) & ~15ull : (u64)OPEN_ADD_AT;
}
int open_add_data_enc(const char *path, int encrypted) {
    LONG n = open_added_n;
    if (n == (LONG)(sizeof open_added / sizeof *open_added)) return 0;
    HANDLE f = CreateFileA(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, NULL, OPEN_EXISTING, FILE_FLAG_RANDOM_ACCESS, NULL);
    LARGE_INTEGER s;
    if (f == INVALID_HANDLE_VALUE) return 0;
    GetFileSizeEx(f, &s);
    open_added[n].file = f; open_added[n].at = open_add_next(); open_added[n].size = (u64)s.QuadPart;
    open_added[n].encrypted = encrypted;
    InterlockedIncrement(&open_added_n);
    return 1;
}
int open_add_data(const char *path) { return open_add_data_enc(path, 0); }
static u64 open_add_read(u64 at, void *buf, u64 size) {
    for (LONG i = 0, n = open_added_n; i < n; i++)
        if (at - open_added[i].at < open_added[i].size) {
            u64 off = at - open_added[i].at;
            u64 left = open_added[i].size - off;
            if (size > left) size = left;
            int ok = pread_all(open_added[i].file, off, buf, size);
            if (ok && open_added[i].encrypted && !session_crypt_xor((u8 *)buf, size, off)) ok = 0;
            rt_wrote(H2G(buf), size);
            return ok ? size : ~0ull;
        }
    return ~0ull;
}

/* Read up to `size` bytes at `offset`; returns the count, or ~0 on a host error. */
static u64 read_at(Handle *h, i64 offset, void *buf, u64 size) {
    if (offset >= OPEN_ADD_AT && !h->host) return open_add_read((u64)offset, buf, size);
    u64 total = file_size(h);
    if (offset < 0 || (u64)offset > total) return ~0ull;
    if (size > total - (u64)offset) size = total - (u64)offset;
    if (!size) return 0;
    if (h->new_save_language) {
        rb_guest_writing(buf, size);
        memset(buf, 0, size);
        if ((u64)offset <= LANGUAGE_SAVE_OFFSET && LANGUAGE_SAVE_OFFSET - (u64)offset < size)
            ((u8 *)buf)[LANGUAGE_SAVE_OFFSET - (u64)offset] = (u8)(h->new_save_language - 1);
        return size;
    }
    int ok = h->host ? pread_all(h->host, (u64)offset, buf, size) : rom_read(h->offset + (u64)offset, buf, size);
#ifdef _WIN32
    if (ok && h->encrypted && !session_crypt_xor((u8 *)buf, size, (u64)offset)) ok = 0;
#endif
    rt_wrote(H2G(buf), size);   /* (after it: a save may come while this reads) */
    if (ok && h->system_save) system_save_language(total, offset, buf, size);
    /* Costume inference reads headers, not pixels: only a full load needs a snapshot. */
    if (ok && offset == 0 && size == total && h->texture_path[0]) mod_refresh_file_opened(h->texture_path);
    return ok ? size : ~0ull;
}

HLE(_ZN2nn2fs8ReadFileENS0_10FileHandleElPvm) {   /* (handle, offset, buffer, size): all or nothing */
    Handle *h = get_handle(c->x[0]);
    if (!h) { c->x[0] = R_INVALID_HANDLE; return; }
    if (h->accessor) {
        u64 n;
        u32 r = (i64)c->x[1] < 0 ? R_OUT_OF_RANGE : arc_call(c, h->accessor, FUSE_READ, 0, c->x[1], c->x[2], c->x[3], &n);
        c->x[0] = r ? r : n == c->x[3] ? 0 : R_OUT_OF_RANGE;
        return;
    }
    u64 n = read_at(h, (i64)c->x[1], G2W(c->x[2], c->x[3]), c->x[3]);
    c->x[0] = n == c->x[3] ? 0 : R_OUT_OF_RANGE;
}
HLE(_ZN2nn2fs8ReadFileEPmNS0_10FileHandleElPvm) {  /* (read*, handle, offset, buffer, size) */
    Handle *h = get_handle(c->x[1]);
    if (!h) { c->x[0] = R_INVALID_HANDLE; return; }
    if (h->accessor) {
        c->x[0] = (i64)c->x[2] < 0 ? R_OUT_OF_RANGE : arc_call(c, h->accessor, FUSE_READ, c->x[0], c->x[2], c->x[3], c->x[4], NULL);
        return;
    }
    u64 n = read_at(h, (i64)c->x[2], G2W(c->x[3], c->x[4]), c->x[4]);
    if (n == ~0ull) { c->x[0] = R_OUT_OF_RANGE; return; }
    st64(c->x[0], n);
    c->x[0] = 0;
}
HLE(_ZN2nn2fs9WriteFileENS0_10FileHandleElPKvmRKNS0_11WriteOptionE) {   /* (handle, offset, data, size, option) */
    Handle *h = get_handle(c->x[0]);
    if (!h || !h->host || !(h->mode & OPEN_WRITE)) { c->x[0] = R_INVALID_HANDLE; return; }
    OVERLAPPED o = {0};
    o.Offset = (DWORD)c->x[1];
    o.OffsetHigh = (DWORD)(c->x[1] >> 32);
    DWORD put = 0;
    WriteFile(h->host, P(void, c->x[2]), (DWORD)c->x[3], &put, &o);
    c->x[0] = put == (DWORD)c->x[3] ? 0 : R_OUT_OF_RANGE;
}
HLE(_ZN2nn2fs11GetFileSizeEPlNS0_10FileHandleE) {
    Handle *h = get_handle(c->x[1]);
    if (!h) { c->x[0] = R_INVALID_HANDLE; return; }
    if (h->accessor) {
        c->x[0] = arc_call(c, h->accessor, FUSE_SIZE, c->x[0], 0, 0, 0, NULL);
        return;
    }
    st64(c->x[0], file_size(h));
    c->x[0] = 0;
}
/* (rollback, SSBU_RB_IO_BARRIER: hle_rb_core.c) A close a load could not undo - a handle open at the newest state's save
 * that is not a RomFS one put back by the load - waits, in a networked fight, until no rollback can cross it. */
extern int (*kernel_rb_io_enter)(void *kthread, const char *what);
extern void (*kernel_rb_io_leave)(int token);
static int rb_close_barrier(Cpu *c, Handle *h) {
    if (!kernel_rb_io_enter || !rb_fs_on()) return 0;
    EnterCriticalSection(&lock);
    u32 i = (u32)(h - handles);
    int need = h->used && i < 512 && rb_born[i] <= rb_last_save_seq && !rb_rom_handle(h);
    LeaveCriticalSection(&lock);
    return need ? kernel_rb_io_enter(c->thread, "a game file closed") : 0;
}
HLE(_ZN2nn2fs9CloseFileENS0_10FileHandleE) {
    Handle *h = get_handle(c->x[0]);
    if (!h) return;
    int io = rb_close_barrier(c, h);
    if (h->host) CloseHandle(h->host);
    if (h->accessor) arc_call(c, h->accessor, FUSE_DELETE, 0, 0, 0, 0, NULL);
    EnterCriticalSection(&lock);
    rb_closing(h);
    memset(h, 0, sizeof *h);
    LeaveCriticalSection(&lock);
    if (io && kernel_rb_io_leave) kernel_rb_io_leave(io);
}
HLE(_ZN2nn2fs10CreateFileEPKcl) {   /* (path, size) */
    const char *rest;
    ready();
    struct Mount *m = find_mount(P(char, c->x[0]), &rest);
    if (!m || m->kind == M_ROM || m->kind == M_ARC) { c->x[0] = m ? R_UNSUPPORTED : R_NOT_MOUNTED; return; }
    if (m->kind == M_SAVE) {
        EnterCriticalSection(&jlock);
        c->x[0] = save_create(m, rest, (i64)c->x[1], 0);
        LeaveCriticalSection(&jlock);
        return;
    }
    char path[1024];
    host_path(path, sizeof path, m, rest);
    HANDLE f = CreateFileA(path, GENERIC_WRITE, SHARE_ALL, NULL, CREATE_NEW, 0, NULL);
    if (f == INVALID_HANDLE_VALUE) { c->x[0] = GetLastError() == ERROR_FILE_EXISTS ? R_PATH_EXISTS : R_PATH_NOT_FOUND; return; }
    LARGE_INTEGER size;
    size.QuadPart = (i64)c->x[1];
    SetFilePointerEx(f, size, NULL, FILE_BEGIN);
    SetEndOfFile(f);
    CloseHandle(f);
    c->x[0] = 0;
}
HLE(_ZN2nn2fs10DeleteFileEPKc) {
    const char *rest;
    ready();
    struct Mount *m = find_mount(P(char, c->x[0]), &rest);
    if (!m || m->kind == M_ROM || m->kind == M_ARC) { c->x[0] = m ? R_UNSUPPORTED : R_NOT_MOUNTED; return; }
    if (m->kind == M_SAVE) {
        EnterCriticalSection(&jlock);
        c->x[0] = save_delete(m, rest, 0);
        LeaveCriticalSection(&jlock);
        return;
    }
    char path[1024];
    host_path(path, sizeof path, m, rest);
    c->x[0] = DeleteFileA(path) ? 0 : R_PATH_NOT_FOUND;
}
HLE(_ZN2nn2fs15CreateDirectoryEPKc) {
    const char *rest;
    ready();
    struct Mount *m = find_mount(P(char, c->x[0]), &rest);
    if (!m || m->kind == M_ROM || m->kind == M_ARC) { c->x[0] = m ? R_UNSUPPORTED : R_NOT_MOUNTED; return; }
    if (m->kind == M_SAVE) {
        EnterCriticalSection(&jlock);
        c->x[0] = save_create(m, rest, 0, 1);
        LeaveCriticalSection(&jlock);
        return;
    }
    char path[1024];
    host_path(path, sizeof path, m, rest);
    BOOL made = CreateDirectoryA(path, NULL);
    if (!made && (GetLastError() == ERROR_PATH_NOT_FOUND || GetLastError() == ERROR_FILE_NOT_FOUND)) {   /* (POSIX: ENOENT, runtime/linux/win32.c) */
        /* (its parents too: Skyline's create_dir_all makes only the last folder, so a plugin that
         * writes under sd:/atmosphere/contents/<title>/ - skyline-web's pages - counts on a console
         * SD card having the rest; here the SD card starts empty) */
        for (char *p = strchr(path, '\\'); p; p = strchr(p + 1, '\\')) {
            if (p == path || p[-1] == ':' || !p[1]) continue;
            *p = 0;
            CreateDirectoryA(path, NULL);
            *p = '\\';
        }
        made = CreateDirectoryA(path, NULL);
    }
    c->x[0] = made ? 0 : GetLastError() == ERROR_ALREADY_EXISTS ? R_PATH_EXISTS : R_PATH_NOT_FOUND;
}
HLE(_ZN2nn2fs15DeleteDirectoryEPKc) {
    const char *rest;
    ready();
    struct Mount *m = find_mount(P(char, c->x[0]), &rest);
    if (!m || m->kind == M_ROM || m->kind == M_ARC) { c->x[0] = m ? R_UNSUPPORTED : R_NOT_MOUNTED; return; }
    if (m->kind == M_SAVE) {
        EnterCriticalSection(&jlock);
        c->x[0] = save_delete(m, rest, 1);
        LeaveCriticalSection(&jlock);
        return;
    }
    char path[1024];
    host_path(path, sizeof path, m, rest);
    c->x[0] = RemoveDirectoryA(path) ? 0 : R_PATH_NOT_FOUND;
}

/* ---- directories ----------------------------------------------------------------- */
static void listing_add(Handle *h, const char *name, size_t len, int type, u64 size) {
    if (h->list_failed) return;
    if ((size_t)h->count == h->list_cap) {
        /* Large mod directories used to resize all three arrays for every entry. Grow
         * geometrically; keep every successful allocation owned if a later one fails. */
        if (h->list_cap > SIZE_MAX / 2 / sizeof *h->names) { h->list_failed = 1; return; }
        size_t cap = h->list_cap ? h->list_cap * 2 : 32;
        char **names = realloc(h->names, cap * sizeof *names);
        if (!names) { h->list_failed = 1; return; }
        h->names = names;
        u8 *types = realloc(h->types, cap * sizeof *types);
        if (!types) { h->list_failed = 1; return; }
        h->types = types;
        u64 *sizes = realloc(h->sizes, cap * sizeof *sizes);
        if (!sizes) { h->list_failed = 1; return; }
        h->sizes = sizes;
        h->list_cap = cap;
    }
    if (len == SIZE_MAX) { h->list_failed = 1; return; }
    char *copy = malloc(len + 1);
    if (!copy) { h->list_failed = 1; return; }
    memcpy(copy, name, len);
    copy[len] = 0;
    h->names[h->count] = copy;
    h->types[h->count] = (u8)type;
    h->sizes[h->count++] = size;
}
static void listing_free(Handle *h) {
    for (i64 i = 0; i < h->count; i++) free(h->names[i]);
    free(h->names); free(h->types); free(h->sizes);
    h->names = NULL; h->types = NULL; h->sizes = NULL;
    h->count = h->next = 0; h->list_cap = 0; h->list_failed = 0;
}

HLE(_ZN2nn2fs13OpenDirectoryEPNS0_15DirectoryHandleEPKci) {   /* (handle*, path, mode) */
    const char *rest;
    ready();
    rb_trace_path = P(char, c->x[1]);
    struct Mount *m = find_mount(P(char, c->x[1]), &rest);
    int mode = (int)c->x[2];
    if (!m) { c->x[0] = R_NOT_MOUNTED; return; }
    if (m->kind == M_ARC) { c->x[0] = R_UNSUPPORTED; return; }
    Handle h = {0};
    h.kind = DIR_ENTRY;
    h.mount = m->id;
    if (m->kind == M_ROM) {
        u32 d, f;
        if (!rom_lookup(rest, &d, &f) || f != NONE) { c->x[0] = R_PATH_NOT_FOUND; return; }
        if (mode & LIST_DIRS)
            for (u32 k = rom_dir(d)->child_dir; k != NONE && !h.list_failed; k = rom_dir(k)->sibling)
                listing_add(&h, rom_dir(k)->name, rom_dir(k)->name_len, DIR_ENTRY, 0);
        if (mode & LIST_FILES)
            for (u32 k = rom_dir(d)->child_file; k != NONE && !h.list_failed; k = rom_file(k)->sibling)
                listing_add(&h, rom_file(k)->name, rom_file(k)->name_len, FILE_ENTRY, rom_file(k)->size);
    } else if (!strcmp(m->name, "sd") && !_strnicmp(rest + strspn(rest, "/"), "ultimate/mods", 13) &&
               (!rest[strspn(rest, "/") + 13] || !strcmp(rest + strspn(rest, "/") + 13, "/"))) {
        load_mods_list();   /* (the turned-on mods only) */
        char flat[4200];
        for (int i = 0; i < mods_count && (mode & LIST_DIRS) && !h.list_failed; i++) {
            mod_folder_name(flat, sizeof flat, mods_list[i]);
            listing_add(&h, flat, strlen(flat), DIR_ENTRY, 0);
        }
    } else if (!strcmp(m->name, "mods")) {
        /* every turned-on mod's files as one tree: a later mod's entry over an earlier one's */
        load_mods_list();
        int found = 0;
        for (int i = 0; i < mods_count && !h.list_failed; i++) {
            char path[4400];
            char at[1300];
            snprintf(path, sizeof path, "%s/%s", mod_place(at, sizeof at, mods_list[i]), rest + strspn(rest, "/"));
            for (char *q = path; *q; q++) if (*q == '/') *q = '\\';
            char folder[4400];
            snprintf(folder, sizeof folder, "%s", path);
            strcat(path, "\\*");
            WIN32_FIND_DATAA fd;
            HANDLE fh = FindFirstFileA(path, &fd);
            if (fh == INVALID_HANDLE_VALUE) continue;
            found = 1;
            do {
                int dir = (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
                if (!strcmp(fd.cFileName, ".") || !strcmp(fd.cFileName, "..")) continue;
                if (!(mode & (dir ? LIST_DIRS : LIST_FILES))) continue;
                u64 size = (u64)fd.nFileSizeHigh << 32 | fd.nFileSizeLow;
                if (!link_followed(folder, &fd, &size)) continue;
                i64 k = 0;
                while (k < h.count && _stricmp(h.names[k], fd.cFileName)) k++;
                if (k < h.count) { h.types[k] = dir ? DIR_ENTRY : FILE_ENTRY; h.sizes[k] = size; }
                else listing_add(&h, fd.cFileName, strlen(fd.cFileName), dir ? DIR_ENTRY : FILE_ENTRY, size);
            } while (!h.list_failed && FindNextFileA(fh, &fd));
            FindClose(fh);
        }
        if (!found) { listing_free(&h); c->x[0] = R_PATH_NOT_FOUND; return; }
    } else if (m->kind == M_SAVE) {
        EnterCriticalSection(&jlock);
        u32 r = save_list(m, rest, mode, &h);
        LeaveCriticalSection(&jlock);
        if (r) { listing_free(&h); c->x[0] = r; return; }
    } else {
        char path[1024];
        host_path(path, sizeof path, m, rest);
        if (!listing_host(&h, path, mode, NULL, NULL, 0)) { listing_free(&h); c->x[0] = R_PATH_NOT_FOUND; return; }
        if (!strcmp(m->name, "sd")) {   /* a mod's own copy of a file .characters provides is not shown to ARCropolis */
            for (i64 k = 0; k < h.count; ) {
                if (h.types[k] == FILE_ENTRY && hidden_from_arcropolis(rest, h.names[k])) {
                    free(h.names[k]);
                    memmove(h.names + k, h.names + k + 1, (h.count - k - 1) * sizeof *h.names);
                    memmove(h.types + k, h.types + k + 1, h.count - k - 1);
                    memmove(h.sizes + k, h.sizes + k + 1, (h.count - k - 1) * sizeof *h.sizes);
                    h.count--;
                } else k++;
            }
        }
    }
    if (h.list_failed) { listing_free(&h); c->x[0] = R_HOST_FAILURE; return; }
    u64 v = new_handle(h);
    if (!v) { listing_free(&h); c->x[0] = R_TOO_MANY_HANDLES; return; }
    st64(c->x[0], v);
    c->x[0] = 0;
}
HLE(_ZN2nn2fs13ReadDirectoryEPlPNS0_14DirectoryEntryENS0_15DirectoryHandleEl) {   /* (count*, entries, handle, max) */
    Handle *h = get_handle(c->x[2]);
    if (!h) { c->x[0] = R_INVALID_HANDLE; return; }
    i64 n = 0;
    for (; n < (i64)c->x[3] && h->next < h->count; n++, h->next++) {   /* DirectoryEntry: 0x310 bytes */
        u64 e = c->x[1] + 0x310ull * (u64)n;
        memset(G2W(e, 0x310), 0, 0x310);
        strncpy(G2W(e, 0x300), h->names[h->next], 0x300);
        st8(e + 0x304, h->types[h->next]);
        st64(e + 0x308, h->sizes[h->next]);
    }
    st64(c->x[0], (u64)n);
    c->x[0] = 0;
}
HLE(_ZN2nn2fs22GetDirectoryEntryCountEPlNS0_15DirectoryHandleE) {
    Handle *h = get_handle(c->x[1]);
    if (!h) { c->x[0] = R_INVALID_HANDLE; return; }
    st64(c->x[0], (u64)h->count);
    c->x[0] = 0;
}
HLE(_ZN2nn2fs14CloseDirectoryENS0_15DirectoryHandleE) {
    Handle *h = get_handle(c->x[0]);
    if (!h) return;
    int io = rb_close_barrier(c, h);
    listing_free(h);
    EnterCriticalSection(&lock);
    rb_closing(h);
    memset(h, 0, sizeof *h);
    LeaveCriticalSection(&lock);
    if (io && kernel_rb_io_leave) kernel_rb_io_leave(io);
}

/* ---- what Skyline plugins ask of nn::fs that the game doesn't ----------------------- */
/* (installed on the SDK's functions' dispatch entries when plugins load: fs_plugin_shims, from
 * hle_skyline.c - the game's own calls never reach them) */
static void set_file_size(Cpu *c) {   /* (handle, size) */
    Handle *h = get_handle(c->x[0]);
    if (!h || !h->host || !(h->mode & OPEN_WRITE)) { c->x[0] = R_INVALID_HANDLE; return; }
    LARGE_INTEGER size;
    size.QuadPart = (i64)c->x[1];
    c->x[0] = SetFilePointerEx(h->host, size, NULL, FILE_BEGIN) && SetEndOfFile(h->host) ? 0 : R_OUT_OF_RANGE;
}
static void flush_file(Cpu *c) {   /* (handle) */
    Handle *h = get_handle(c->x[0]);
    if (h && h->host) FlushFileBuffers(h->host);
    c->x[0] = h ? 0 : R_INVALID_HANDLE;
}
static void rename_entry(Cpu *c) {   /* (from, to): a file or a directory */
    const char *rest_a, *rest_b;
    ready();
    struct Mount *a = find_mount(P(char, c->x[0]), &rest_a), *b = find_mount(P(char, c->x[1]), &rest_b);
    if (!a || !b || a->kind != M_HOST || b->kind != M_HOST) { c->x[0] = a && b ? R_UNSUPPORTED : R_NOT_MOUNTED; return; }
    char from[1024], to[1024];
    host_path(from, sizeof from, a, rest_a);
    host_path(to, sizeof to, b, rest_b);
    c->x[0] = MoveFileExA(from, to, 0) ? 0 : R_PATH_NOT_FOUND;
}
static void file_time_stamp(Cpu *c) {   /* (FileTimeStamp *, path) */
    memset(G2W(c->x[0], 32), 0, 32);
    c->x[0] = 0;
}
static void fsa_register(Cpu *c) {   /* (name, unique_ptr<IFileSystem>&&) */
    if (!strcmp(P(char, c->x[0]), "arc")) {
        ready();
        u64 accessor = ld64(c->x[1]);
        u32 r = accessor ? add_mount("arc", M_ARC, "", NULL, accessor) : R_HOST_FAILURE;
        if (!r) {
            st64(c->x[1], 0);   /* the mount now owns it */
            fprintf(stderr, "[fs] ARCropolis' read-only arc: mounted\n");
        }
        c->x[0] = r;
        return;
    }
    fprintf(stderr, "[fs] a plugin registered a file system \"%s\": not served (the runtime's own mounts stay)\n", P(char, c->x[0]));
    void skyline_mods_mounted(void);   /* (hle_skyline.c: ARCropolis' mods: is up, its callbacks next) */
    if (!strcmp(P(char, c->x[0]), "mods")) skyline_mods_mounted();
    c->x[0] = 0;
}
void fs_plugin_shims(void) {
    static const struct { const char *name; GuestFn *fn; } SHIMS[] = {
        {"_ZN2nn2fs11SetFileSizeENS0_10FileHandleEl", set_file_size},
        {"_ZN2nn2fs9FlushFileENS0_10FileHandleE", flush_file},
        {"_ZN2nn2fs10RenameFileEPKcS2_", rename_entry},
        {"_ZN2nn2fs15RenameDirectoryEPKcS2_", rename_entry},
        {"_ZN2nn2fs24GetFileTimeStampForDebugEPNS0_13FileTimeStampEPKc", file_time_stamp},
        {"_ZN2nn2fs3fsa8RegisterEPKcONSt3__110unique_ptrINS1_11IFileSystemENS4_14default_deleteIS6_EEEE", fsa_register},
    };
    for (u32 i = 0; i < sizeof SHIMS / sizeof *SHIMS; i++) {
        u64 at = rt_symbol(SHIMS[i].name);
        if (at) rt_hook_function(at, rt_native(SHIMS[i].fn, SHIMS[i].name));
    }
}
