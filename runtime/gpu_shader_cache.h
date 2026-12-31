/* The disk cache of compiled shaders (DXBC files), shared by the renderer (gpu_d3d11.c) and the
 * ahead-of-time compiler (tools/shaderaot.c), so that both key, name and compile a program alike.
 *
 * A file is "<dir>/v<version>_<vs|ps|cs>_<program hash>_<vs outputs>_<jump tables' hash>.dxbc".
 * The ahead-of-time compiler dates its files 2001-01-01 until the game first uses them (the
 * renderer then dates them now): the start's prewarm makes only shaders the game has used.
 *
 * The Metal renderer (macOS) keeps MSL source under the same key, named apart so that the two
 * never mix: "<dir>/m<MSL version>_<vs|ps|cs>_<...the same...>.metal" (shader_cache_file_msl),
 * dated the same way. There is no fxc there: the D3D part below is left out. */
#pragma once
#include <stdio.h>
#include <string.h>
#ifndef __APPLE__
#include <d3dcompiler.h>
#endif

#include "gpu_shader.h"

/* Bump when the translator changes what it generates: older files are then ignored. */
#define SHADER_CACHE_VERSION 10
/* DXBC files' version: the translator's, and the Direct3D 11 HLSL dialect's own revision
 * (bump the last digits for a change to D3D11 HLSL alone, so SPIR-V and MSL keep their caches).
 * 1001: VERTEX_FETCH_COMPACT (gpu_shader.c). 1002: clustered-light vertex programs at fxc's optimisation level 0 (shader_cache_compile). */
#define SHADER_CACHE_DXBC_VERSION (SHADER_CACHE_VERSION * 100 + 2)
/* MSL files' version: the translator's, and the MSL dialect's own revision (bump the last
 * digits for a change to MSL alone).
 * 1004: constants at fixed addresses read without a check, branches as ifs. */
#define SHADER_CACHE_MSL_VERSION (SHADER_CACHE_VERSION * 100 + 4)
static inline u32 shader_msl_version(void) { return shader_msl_old() ? SHADER_CACHE_VERSION * 100 + 3 : SHADER_CACHE_MSL_VERSION; }
#define SHADER_CACHE_UNPLAYED 0x01C07385C89DC000ull   /* FILETIME 2001-01-01 */
#define SHADER_CACHE_PLAYED   0x01C1925741648000ull   /* written after 2002-01-01: the game used it */
#define SHADER_CACHE_UNPLAYED_UNIX 978307200ll        /* the same two, as Unix times */
#define SHADER_CACHE_PLAYED_UNIX   1009843200ll

/* FNV-1a over a program's bytes (a vertex or pixel program: its header and code). */
static inline u64 shader_program_hash(const u8 *p, u32 size) {
    u64 h = 1469598103934665603ull;
    for (u32 i = 0; i < size; i++) h = (h ^ p[i]) * 1099511628211ull;
    return h;
}

/* The hash a program's cache files are named by: shader_program_hash's (and a compute
 * program's group size), mixed with a salt for the few programs whose translation takes the
 * render scale into account (shader_uses_pixels), and another for those with SSY/PBK stacks,
 * translated without them since (shader_uses_stacks), so that their files from before are not
 * used. Every other program keeps its files. */
#define SHADER_SCALE_SALT 0x7273636C30303031ull   /* "rscl0001" */
#define SHADER_STACK_SALT 0x7374636B30303031ull   /* "stck0001" */
static inline u64 shader_cache_hash(u64 hash, const u8 *program, u32 size, int stage) {
    if (shader_uses_pixels(program, size, stage)) hash = (hash ^ SHADER_SCALE_SALT) * 1099511628211ull;
    if (shader_uses_stacks(program, size)) hash = (hash ^ SHADER_STACK_SALT) * 1099511628211ull;
    return hash;
}

/* The compute program that spreads Inkling's ink over the ground: its key and its name. Its DXBC is made at fxc's
 * optimisation level 0 (shader_cache_compile); that file alone is named apart, by the salt in the table's field, so
 * that the one made before is not read and no other DXBC file is made again. */
#define SHADER_INK_HASH 0xa885d0020d2f6cf3ull
#define SHADER_INK_NAME "cs_a39053218e84f7f0"
#define SHADER_INK_SALT 0x696E6B3030303031ull   /* "ink00001" */
static inline void shader_cache_file(char *out, size_t n, const char *dir, int stage, u64 hash, u32 vs_outputs, u64 table_hash) {
    if (stage == SHADER_COMPUTE && hash == SHADER_INK_HASH) table_hash ^= SHADER_INK_SALT;
    snprintf(out, n, "%s/v%u_%s_%016llx_%08x_%016llx.dxbc", dir, SHADER_CACHE_DXBC_VERSION,
             stage == SHADER_VERTEX ? "vs" : stage == SHADER_PIXEL ? "ps" : "cs", (unsigned long long)hash, vs_outputs,
             (unsigned long long)table_hash);
}

/* The Vulkan back end's SPIR-V made by glslang from the HLSL (gpu_spirv.h's spirv_from_hlsl), under
 * the same key: "<dir>/g<version>.<library>_<vs|ps|cs>_<...the same...>.spv". Its version: the
 * translator's, and the glslang dialect's own revision (bump the last digits for a change to it
 * alone). `library` is what made the SPIR-V (gpu_spirv.h's spirv_glslang_version: the shim's
 * revision and glslang's version, in hex), so that another ssbu_glslang.dll - a newer glslang, a
 * changed shim - never reads this one's files: it makes its own. */
#define SHADER_CACHE_SPV_VERSION (SHADER_CACHE_VERSION * 100 + 3)
/* The SPIR-V of the exact-f32tof16 translation (gpu_shader.h shader_exact_f16: AMD cards, #353) is another, under
 * names of its own: version SHADER_CACHE_SPV_VERSION + this. Every other card's names stay as they are. */
#define SHADER_CACHE_SPV_EXACT_F16 50
/* A program with a jump table (table_hash is not 0: gpu_vk.c table_hash) ends at a jump backwards since (gpu_shader.c,
 * OP_BRX): only its files are named apart, by this. Its keys in the lists of pipelines stay as they were. */
#define SHADER_TABLE_SALT 0x7461626C30303031ull   /* "tabl0001" */
/* (Linux) And of the translation whose vertices the card fetches (gpu_shader.h shader_vertex_input): + this. */
#define SHADER_CACHE_SPV_VERTEX_INPUT 20
static inline void shader_cache_file_spv_v(char *out, size_t n, const char *dir, unsigned version, int stage, u64 hash, u32 vs_outputs,
                                           u64 table_hash, unsigned library) {
    if (table_hash) table_hash ^= SHADER_TABLE_SALT;
    snprintf(out, n, "%s/g%u.%08x_%s_%016llx_%08x_%016llx.spv", dir, version, library,
             stage == SHADER_VERTEX ? "vs" : stage == SHADER_PIXEL ? "ps" : "cs", (unsigned long long)hash, vs_outputs,
             (unsigned long long)table_hash);
}
static inline void shader_cache_file_spv(char *out, size_t n, const char *dir, int stage, u64 hash, u32 vs_outputs, u64 table_hash,
                                         unsigned library) {
    shader_cache_file_spv_v(out, n, dir, SHADER_CACHE_SPV_VERSION, stage, hash, vs_outputs, table_hash, library);
}

static inline void shader_cache_file_msl(char *out, size_t n, const char *dir, int stage, u64 hash, u32 vs_outputs, u64 table_hash) {
    snprintf(out, n, "%s/m%u_%s_%016llx_%08x_%016llx.metal", dir, shader_msl_version(),
             stage == SHADER_VERTEX ? "vs" : stage == SHADER_PIXEL ? "ps" : "cs", (unsigned long long)hash, vs_outputs,
             (unsigned long long)table_hash);
}

#ifdef __APPLE__
#include <sys/stat.h>
#include <sys/time.h>

/* (macOS) A file's date: written after 2002 (the game used it), or not. */
static inline int shader_cache_played(const char *path) {
    struct stat st;
    return !stat(path, &st) && (long long)st.st_mtime >= SHADER_CACHE_PLAYED_UNIX;
}

/* A file the ahead-of-time translator wrote, now used by the game: dated now. */
static inline void shader_cache_touch(const char *path) {
    struct stat st;
    if (!stat(path, &st) && (long long)st.st_mtime < SHADER_CACHE_PLAYED_UNIX) utimes(path, NULL);
}

/* How the ahead-of-time translator dates what it writes: 2001-01-01, not yet used. */
static inline int shader_cache_unplayed(const char *path) {
    struct timeval t[2] = {{(time_t)SHADER_CACHE_UNPLAYED_UNIX, 0}, {(time_t)SHADER_CACHE_UNPLAYED_UNIX, 0}};
    return utimes(path, t);
}
#else
/* fxc as the renderer runs it: dispatch-loop programs ("npc_") without fxc's optimiser (they
 * compile much faster, and the driver optimises the bytecode anyway). Not the vertex programs with
 * the clustered point-light loop (light grid cb15, lights cb14): with D3DCOMPILE_SKIP_OPTIMIZATION
 * their light colour comes out wrong (the Battlefield pond turns purple), so those are compiled at
 * optimisation level 0. Nor the program that spreads Inkling's ink over the ground (SHADER_INK_NAME):
 * without the optimiser NVIDIA's driver runs it without writing anything, so the ground stayed clean
 * (#823), where the processor (WARP) writes the ink from the same bytecode. Not every compute program:
 * at level 0 one of them takes fxc 70 s in place of 4. Any other program, or one that fails at these levels, again without the
 * optimiser (it has internal errors on some). */
static inline HRESULT shader_cache_compile(const char *hlsl, const char *name, int stage, ID3DBlob **code, ID3DBlob **errors) {
    const char *target = stage == SHADER_VERTEX ? "vs_5_0" : stage == SHADER_PIXEL ? "ps_5_0" : "cs_5_0";
    UINT flags = !strstr(hlsl, "npc_") ? D3DCOMPILE_OPTIMIZATION_LEVEL1
               : stage == SHADER_VERTEX && strstr(hlsl, "cb14.Load") && strstr(hlsl, "cb15.Load") ? D3DCOMPILE_OPTIMIZATION_LEVEL0
               : stage == SHADER_COMPUTE && !strcmp(name, SHADER_INK_NAME) ? D3DCOMPILE_OPTIMIZATION_LEVEL0
               : D3DCOMPILE_SKIP_OPTIMIZATION;
    *code = *errors = NULL;
    HRESULT hr = D3DCompile(hlsl, strlen(hlsl), name, NULL, NULL, "main", target, flags, 0, code, errors);
    if (FAILED(hr) && flags != D3DCOMPILE_SKIP_OPTIMIZATION) {
        if (flags == D3DCOMPILE_OPTIMIZATION_LEVEL0) fprintf(stderr, "[shader] %s: fxc failed at level 0, compiled without the optimiser\n", name);
        if (*errors) (*errors)->lpVtbl->Release(*errors);
        *errors = NULL;
        hr = D3DCompile(hlsl, strlen(hlsl), name, NULL, NULL, "main", target, D3DCOMPILE_SKIP_OPTIMIZATION, 0, code, errors);
    }
    return hr;
}
#endif
