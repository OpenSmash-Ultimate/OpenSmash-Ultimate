/* What the translation says of a program (gpu_shader.h ShaderInfo: its textures, buffers, inputs), kept beside the shader
 * files, so the first draw with a program does not wait for a translation: tools/shaderaot.c writes one record for each
 * program it makes a file for, the game reads them all at its start (gpu_vk.c infos_open: ~13,000 records, about 1 MB).
 *
 * "<shader cache>/shader_infos1_g<version>.<glslang>.bin", records one after another, each added in one write (so several
 * processes can add at once). A record is tied to the program's code (hash: the cache's 64-bit hash of it, with the vertex
 * outputs a pixel program was made for) and, by the seed of its sum, to the translator's version, glslang's and the
 * struct's layout: one that does not fit is not taken, and the program is then translated at its first use, as before.
 * A program with jump tables depends on a draw's constant buffers: a record for each content of the tables that is known, its stage with
 * INFO_TABLES in it and the content's hash (gpu_vk.c table_hash) before the bytes. */
#pragma once
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "gpu_shader.h"
#ifndef _WIN32
#include <fcntl.h>
#include <unistd.h>
#endif

typedef struct InfoRecord { u64 hash; u32 vs_outputs, sum; u16 stage, bytes; u32 magic; } InfoRecord;   /* (then the bytes, filled up to 8) */
#define INFO_MAGIC 0x31495353u
#define INFO_TABLES 0x8000u
enum { INFO_PACKED_MAX = 2 * sizeof(ShaderInfo) + 16 };

static inline void info_path(char *path, size_t size, const char *dir, unsigned spv, unsigned glslang) {
    snprintf(path, size, "%s/shader_infos1_g%u.%08x.bin", dir, spv, glslang);
}
static inline u32 info_sum(const InfoRecord *r, const u8 *data, unsigned spv, unsigned glslang) {
    u32 seed[] = {spv, glslang, (u32)sizeof(ShaderInfo), (u32)offsetof(ShaderInfo, tex), (u32)offsetof(ShaderInfo, unsupported),
                  (u32)offsetof(ShaderInfo, stores), (u32)r->hash, (u32)(r->hash >> 32), r->vs_outputs, r->stage, r->bytes};
    u64 h = 0xCBF29CE484222325ull;
    for (u32 i = 0; i < sizeof seed / sizeof *seed; i++) h = (h ^ seed[i]) * 0x100000001B3ull;
    for (u32 i = 0; i < r->bytes; i++) h = (h ^ data[i]) * 0x100000001B3ull;
    return (u32)(h ^ h >> 32);
}
/* (most of the struct is zeros: a count of zeros, a count of bytes, the bytes, and again) */
static inline u32 info_pack(const ShaderInfo *info, u8 *out) {
    const u8 *p = (const u8 *)info;
    u32 n = 0, end = sizeof *info;
    while (end && !p[end - 1]) end--;
    for (u32 i = 0; i < end;) {
        u32 z = 0, k = 0;
        while (i + z < end && z < 255 && !p[i + z]) z++;
        i += z;
        while (i + k < end && k < 255 && (p[i + k] || (i + k + 1 < end && p[i + k + 1]))) k++;
        out[n++] = (u8)z;
        out[n++] = (u8)k;
        memcpy(out + n, p + i, k);
        n += k;
        i += k;
    }
    return n;
}
static inline int info_unpack(const u8 *in, u32 bytes, ShaderInfo *info) {
    u8 *p = (u8 *)info;
    u32 at = 0;
    memset(info, 0, sizeof *info);
    for (u32 i = 0; i < bytes;) {
        if (i + 2 > bytes) return 0;
        u32 z = in[i], k = in[i + 1];
        i += 2;
        if (i + k > bytes || at + z + k > sizeof *info) return 0;
        at += z;
        memcpy(p + at, in + i, k);
        at += k;
        i += k;
    }
    return 1;
}
/* (fit to be used: what a translation can say, as gpu_vk.c's own stored translations are looked at) */
static inline int info_fits(const ShaderInfo *info, int stage) {
    if (info->stage != stage || info->ntables || info->ntex > 32 || info->sb_count > 16 || info->cbuf_mask >> 18 ||
        !memchr(info->unsupported, 0, sizeof info->unsupported)) return 0;
    for (u32 i = 0; i < info->ntex; i++)
        if (info->tex[i].type > TEX_ARRAY_CUBE || info->tex[i].shadow > 1) return 0;
    return 1;
}
/* The same for one with jump tables. */
static inline int info_fits_tables(const ShaderInfo *info, int stage) {
    ShaderInfo k = *info;
    k.ntables = 0;
    return info->ntables && info->ntables <= sizeof info->table / sizeof *info->table && info_fits(&k, stage);
}
/* One record added at the file's end. table: the hash of what the program's jump tables hold, 0 for a program without. */
static inline int info_add_table(const char *path, unsigned spv, unsigned glslang, u64 hash, u32 vs_outputs, const ShaderInfo *info, u64 table) {
    union { InfoRecord r; u8 b[sizeof(InfoRecord) + INFO_PACKED_MAX + 8]; } u;
    if (!(table ? info_fits_tables(info, info->stage) : info_fits(info, info->stage))) return 0;
    memset(&u, 0, sizeof u);
    u32 before = table ? sizeof table : 0, n = before + info_pack(info, u.b + sizeof(InfoRecord) + before);
    if (table) memcpy(u.b + sizeof(InfoRecord), &table, sizeof table);
    u.r = (InfoRecord){hash, vs_outputs, 0, (u16)(info->stage | (table ? INFO_TABLES : 0)), (u16)n, INFO_MAGIC};
    u.r.sum = info_sum(&u.r, u.b + sizeof(InfoRecord), spv, glslang);
    u32 size = (u32)sizeof(InfoRecord) + ((n + 7) & ~7u);
#ifdef _WIN32
    HANDLE f = CreateFileA(path, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, NULL, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (f == INVALID_HANDLE_VALUE) return 0;
    DWORD put = 0;
    WriteFile(f, u.b, size, &put, NULL);
    CloseHandle(f);
    return put == size;
#else
    int f = open(path, O_WRONLY | O_APPEND | O_CREAT, 0644);
    if (f < 0) return 0;
    long put = (long)write(f, u.b, size);
    close(f);
    return put == (long)size;
#endif
}
static inline int info_add(const char *path, unsigned spv, unsigned glslang, u64 hash, u32 vs_outputs, const ShaderInfo *info) {
    return info_add_table(path, spv, glslang, hash, vs_outputs, info, 0);
}
/* Each record of a file read whole that fits: told to `each`. A cut or foreign one is passed over, a byte at a time,
 * to the next. */
static inline u32 info_each(const u8 *file, size_t size, unsigned spv, unsigned glslang,
                            void (*each)(const InfoRecord *r, const u8 *data, void *user), void *user) {
    u32 found = 0;
    for (size_t at = 0; at + sizeof(InfoRecord) <= size;) {
        InfoRecord r;
        memcpy(&r, file + at, sizeof r);
        size_t whole = sizeof r + (((size_t)r.bytes + 7) & ~(size_t)7);
        if (r.magic != INFO_MAGIC || r.bytes > INFO_PACKED_MAX || at + whole > size || r.sum != info_sum(&r, file + at + sizeof r, spv, glslang)) { at++; continue; }
        each(&r, file + at + sizeof r, user);
        found++;
        at += whole;
    }
    return found;
}
