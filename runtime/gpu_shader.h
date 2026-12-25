/* Maxwell shader programs translated to HLSL (Shader Model 5) for the D3D11 back end, or to
 * Metal Shading Language for the Metal one (its layout: SHADER_MSL below).
 *
 * Resource layout the generated HLSL expects:
 *   t0..t17    constant buffers 0..17 of the stage, as raw buffers
 *   t18..t49   vertex streams 0..31 (vertex shaders), as raw buffers
 *   t64+i      texture i of the shader's texture table, s0+i its sampler
 *   t96+i      storage buffer i (ShaderInfo.sb_offset), as raw buffers (compute: u0+i, writable)
 *   b0         per-draw parameters (vertex attribute formats, viewport fix-up), see DrawParams */
#pragma once
#include "host.h"

enum { SHADER_VERTEX, SHADER_PIXEL, SHADER_COMPUTE };

enum { TEX_1D, TEX_ARRAY_1D, TEX_2D, TEX_ARRAY_2D, TEX_3D, TEX_ARRAY_3D, TEX_CUBE, TEX_ARRAY_CUBE };

typedef struct ShaderTexture {
    u32 handle_offset;   /* byte offset of the texture handle in the bindless constant buffer */
    u8 type;             /* TEX_* */
    u8 shadow;           /* depth compare */
} ShaderTexture;

typedef struct ShaderInfo {
    int stage;
    u32 cbuf_mask;                 /* constant buffer slots read */
    u32 cbuf_extent[18];           /* bytes of each read at most (~0u: indexed, so all of it) */
#ifdef __APPLE__   /* (Windows and Linux keep this structure on disk: theirs stays as it was) */
    u32 cbuf_fixed[18];            /* MSL: bytes of each its fixed addresses need, read without a check: the renderer binds as many, zeros past the buffer's own end */
#endif
    u32 inputs;                    /* generic attributes read (vertex: from streams; pixel: interpolated) */
    u32 outputs;                   /* vertex: generic attributes written */
    u8 interp[32];                 /* pixel: per generic input, 1 flat, 2 perspective, 3 linear */
    u32 color_mask;                /* pixel: render targets written */
    int writes_depth;
    ShaderTexture tex[32];
    u32 ntex;
    int kills;
    char unsupported[256];         /* first instruction the translator could not handle, if any */
    u32 ntables;                   /* indirect branches' jump tables, read from constant buffers */
    struct { u32 bank, offset, count; } table[4];
    u32 sb_count;                  /* global memory: the storage buffers it may fall in, */
    u32 sb_offset[16];             /* by the offset of their descriptor in constant buffer 0 */
    int stores;                    /* compute: writes global memory */
} ShaderInfo;

/* NVN describes storage buffers in constant buffer 0, 16 bytes each from SB_FIRST: the GPU
 * address (64 bits), then the size. Global memory accesses are resolved against them. */
#define SB_FIRST 0x110
#define SB_END   0x610

/* Translate one program (the 0x50-byte header, then code). For a pixel shader,
 * `vs_outputs` is the generic-attribute mask the paired vertex shader writes: the pixel
 * shader's input signature is made identical to it, as Direct3D requires. Returns
 * malloc'd HLSL source. */
char *shader_hlsl(const u8 *program, u32 size, int stage, u32 vs_outputs, ShaderInfo *info);

/* The same, able to read the stage's constant buffers: indirect branches (BRX) take their
 * targets from a jump table in one, and knowing them keeps the generated code small. */
typedef u32 CbufReader(void *user, u32 bank, u32 offset);
char *shader_hlsl_ex(const u8 *program, u32 size, int stage, u32 vs_outputs, ShaderInfo *info, CbufReader *read, void *user);

/* A pixel shader that also does the fixed-function alpha test (ALPHA_TEST): render target 0's
 * alpha compared with DrawParams.frag[3], the pixel discarded when the outcome (less, equal,
 * greater, or unordered) is not one of the bits in frag[2] (see alpha_test_mask). Draws with the
 * test on use it in place of the plain one. */
char *shader_hlsl_alpha_tested(const u8 *program, u32 size, u32 vs_outputs, ShaderInfo *info, CbufReader *read, void *user);

/* A compute program (no header: pass it with 0x50 bytes of anything in front, so that its
 * addresses line up with those of the other stages), its workgroup size and shared memory. */
char *shader_hlsl_cs(const u8 *program, u32 size, const u32 local[3], u32 shared, ShaderInfo *info, CbufReader *read, void *user);

/* The alpha test's passing outcomes for a D3D11_COMPARISON_FUNC (NEVER 1 .. ALWAYS 8): bit 0 the
 * alpha less than the reference, 1 equal, 2 greater - the function less one - and 3 unordered
 * (a NaN), which only NOT_EQUAL and ALWAYS pass. */
static inline u32 alpha_test_mask(u32 func) { return (func - 1) | (func == 6 || func == 8 ? 8u : 0u); }

/* Output languages: HLSL for fxc (Windows), HLSL within what vkd3d-shader compiles (Linux, or
 * SSBU_HLSL_FOR_VKD3D; shader_hlsl* write the build's), Metal Shading Language (macOS), and HLSL
 * for glslang's HLSL front end (the Vulkan back end's SPIR-V without vkd3d-shader: gpu_spirv.h):
 * vkd3d-shader's HLSL with the buffers only read (constant buffers, vertex streams, a draw's
 * storage buffers) as Buffer<uint>, read a word at a time - uniform texel buffers in SPIR-V, the
 * descriptors gpu_vk.c binds for them, as vkd3d-shader's SPIR-V of the DXBC has them. */
enum { SHADER_HLSL_FXC, SHADER_HLSL_VKD3D, SHADER_MSL, SHADER_HLSL_GLSLANG };

/* Any stage in any of them: `local` and `shared` are a compute program's (as shader_hlsl_cs
 * takes them; otherwise ignored), `vs_outputs` a pixel program's. Safe to call from several
 * threads at once in MSL (HLSL names texture results by a count shared by every program). */
char *shader_translate(int lang, const u8 *program, u32 size, int stage, u32 vs_outputs, const u32 local[3], u32 shared,
                       ShaderInfo *info, CbufReader *read, void *user);
/* And a pixel shader with the alpha test, as shader_hlsl_alpha_tested's, in any of them. */
char *shader_translate_alpha_tested(int lang, const u8 *program, u32 size, u32 vs_outputs, ShaderInfo *info, CbufReader *read, void *user);

/* SSBU_MSL_OLD=1: Metal's texts as version 1003 had them, under that version's names (shader_msl_version), to compare. */
int shader_msl_old(void);

/* ---- Metal (SHADER_MSL) -------------------------------------------------------------------
 * Entry points vs_main, ps_main, cs_main, each with, in its stage's argument tables:
 *   buffer(0)     DrawParams (set*Bytes)
 *   buffer(1)     ShaderBinds: the stage's raw buffers by GPU address and size (set*Bytes, its first
 *                 shader_binds_size(stage) bytes); each buffer made resident (useResource, a
 *                 residency set or a heap). Words past a size read 0, and are not written - but a constant
 *                 buffer's words at fixed addresses are read as they are: at least ShaderInfo.cbuf_fixed
 *                 bytes must be there, zeros where the buffer is shorter, also for one not bound at all
 *   texture(k)    texture k of ShaderInfo.tex, of the type shader_msl_texture says
 *   sampler(k)    its sampler, for k < shader_msl_samplers(info)
 * A pixel shader's outputs are typed by function constant SHADER_MSL_RT_TYPES (a uint, 2 bits a
 * render target: 0 float, 1 uint, 2 int - the attachment's format's kind - and SHADER_MSL_DUAL_SOURCE
 * when blending takes source 1: target 1's output, or 0 without one, is then attachment 0's second
 * source, and a program writing no target 0 writes 0 as its first - so any program takes it): ps_main
 * must always be specialised (newFunctionWithName:constantValues:), with 0 for float targets alone.
 * Metal's pipeline validation, which aborts the process even without MTL_DEBUG_LAYER, has two rules
 * for source 1: a pipeline whose blending takes it has no colour attachment but 0, and Source1
 * factors are attachment 0's alone. So macos/gpu_metal.m's dual_source() sets SHADER_MSL_DUAL_SOURCE
 * only when target 0's blend takes source 1 and the program writes target 1; such a draw goes into
 * target 0 (and depth) alone, in a render pass of its own. Any other Source1 factor is read with
 * source 1 as 0 (Source1* becomes Zero, OneMinusSource1* One).
 * vs_main writes [[point_size]] (1): its pipelines' inputPrimitiveTopology must stay unspecified
 * (or be points). Compile with MTLMathModeSafe (fastMathEnabled = NO before macOS 15) and
 * preserveInvariance. tools/mac/msltest.m binds and runs programs so, as an example. */
#define SHADER_MSL_PARAMS 0
#define SHADER_MSL_BINDS 1
#define SHADER_MSL_SAMPLERS 16
#define SHADER_MSL_RT_TYPES 0
#define SHADER_MSL_DUAL_SOURCE 0x10000u
typedef struct ShaderBind {
    u64 address;           /* MTLBuffer.gpuAddress + offset, a multiple of 4 (0 with size 0: none) */
    u32 size, pad;         /* bytes the shader may read (compute storage buffers: and write) */
} ShaderBind;
typedef struct ShaderBinds {
    ShaderBind cb[18];     /* constant buffers 0..17 */
    ShaderBind gm[16];     /* storage buffers (ShaderInfo.sb_offset; compute: writable) */
    ShaderBind vb[32];     /* vertex shaders: each generic attribute's vertex stream */
} ShaderBinds;
static inline u32 shader_binds_size(int stage) { return stage == SHADER_VERTEX ? (u32)sizeof(ShaderBinds) : 34 * (u32)sizeof(ShaderBind); }

/* How many of a program's textures have a sampler argument (texture k < this: sampler(k)): all of
 * them up to Metal's 16. With more, the rest share default samplers declared in the shader
 * (linear, clamping to the edge; a comparing one for shadow textures, comparing never, as
 * Direct3D's default) - which count against the 16, so fewer arguments then. */
static inline u32 shader_msl_samplers(const ShaderInfo *info) {
    if (info->ntex <= SHADER_MSL_SAMPLERS) return info->ntex;
    for (u32 n = SHADER_MSL_SAMPLERS - 1;; n--) {
        u32 kinds = 0;
        for (u32 k = n; k < info->ntex; k++) kinds |= info->tex[k].shadow ? 2u : 1u;
        if (n + (kinds & 1) + (kinds >> 1) <= SHADER_MSL_SAMPLERS) return n;
    }
}

/* The type texture k is declared with: TEX_2D, TEX_ARRAY_2D, TEX_3D, TEX_CUBE or TEX_ARRAY_CUBE
 * (1D textures are 2D ones: Metal's 1D textures have no mips), a depth texture (depth2d...) when
 * it is a shadow one, but for 3D (none in Metal: compares on it fail to compile, as in HLSL). */
static inline int shader_msl_texture(const ShaderTexture *t) {
    static const signed char type[8] = {TEX_2D, TEX_ARRAY_2D, TEX_2D, TEX_ARRAY_2D, TEX_3D, TEX_2D, TEX_CUBE, TEX_ARRAY_CUBE};
    return type[t->type & 7];
}

/* Per-draw parameters (cbuffer b0), shared by both stages. */
typedef struct DrawParams {
    u32 attr[32][4];       /* vertex attribute: format word, stream stride, instance divisor (0: per vertex), stream bound */
    float fix[4];          /* clip-space fix-up: x sign, y sign, z scale, z offset */
    float frag[4];         /* fragment y: flip (nonzero), render target height; alpha test: passing outcomes (bits, not a float), reference */
    u32 base[4];           /* base vertex, base instance; 1 / the render targets' render scale in x, y (float bits) */
    u32 swz[2][32];        /* per texture of each stage (vertex, pixel): component sources, 3 bits each; a render target's render
                            * scale (4.12, 0: 1) in bits 16-31 - MSL: bits 12-24 the sampler's LOD bias, and the scale in sb */
    u32 sb[2][16][4];      /* per storage buffer of each stage: GPU address low, high, size; MSL: in the fourth word, textures 2i
                            * and 2i + 1's render scale, as swz has it in HLSL (the low half texture 2i's) */
} DrawParams;

/* A vertex attribute's words as glslang's HLSL reads them (VERTEX_FETCH_WORDS), from DrawParams' (raw: as the comment of
 * attr says) and the draw's base instance, each draw being one instance:
 *   x  bits: 0 components of 32 bits, 1 of 16 (neither: 8, or 10, 10, 10, 2), 2 signed, 3 made floats (divided by z), 4 not
 *      under -1, 5 float from all 32 bits unsigned, 6 half floats, 7 to 10 has x, y, z, w (else 0, 0, 0, 1), 11 that 1 is
 *      1.0f, 12 there is something to read; from 20 the stride
 *   y  where vertex 0 is in the stream, in bytes
 *   z  the divisor, a float
 *   w  how far up x's, y's and z's bits go (5 bits each: w's are at the top of its word), then how far down those three
 *      and w's (5 each); from 25 w's own divisor, 0: z's.
 * 0 when there is a component order it can't say (32 or 16 bits with red and blue swapped: none seen in the game). */
static inline int shader_attr_format(u32 out[4], u32 fmt) {   /* (the format's part: x without the stride, z, w) */
    u32 size = (fmt >> 21) & 0x3F, type = (fmt >> 27) & 7, swap = fmt >> 31, bits, n;
    out[0] = out[1] = out[2] = out[3] = 0;
    switch (size) {
    case 0x01: n = 4; bits = 32; break; case 0x02: n = 3; bits = 32; break; case 0x04: n = 2; bits = 32; break; case 0x12: n = 1; bits = 32; break;
    case 0x03: n = 4; bits = 16; break; case 0x05: n = 3; bits = 16; break; case 0x0F: n = 2; bits = 16; break; case 0x1B: n = 1; bits = 16; break;
    case 0x0A: case 0x33: n = 4; bits = 8; break; case 0x13: n = 3; bits = 8; break; case 0x18: case 0x32: n = 2; bits = 8; break;
    case 0x1D: case 0x34: n = 1; bits = 8; break; case 0x30: n = 4; bits = 10; break;
    default: return 1;   /* (0, 0, 0, 1.0f, as when nothing is bound) */
    }
    int conv = type == 1 || type == 2 || type == 5 || type == 6, sgn = type == 1 || type == 3 || type == 6;
    u32 has = (1u << n) - 1, down = 32 - bits, up[3];
    for (u32 i = 0; i < 3; i++) up[i] = bits == 32 ? 0 : bits == 16 ? (i & 1 ? 0 : 16) : 32 - bits * (i + 1);
    if (swap) { u32 t = up[0]; up[0] = up[2]; up[2] = t; has = (has & 10) | (has & 1) << 2 | (has >> 2 & 1); }
    out[0] = (bits == 32) | (bits == 16) << 1 | sgn << 2 | conv << 3 | (type == 1) << 4 | (conv && !sgn && bits == 32) << 5 | (type == 7 && bits == 16) << 6
           | has << 7 | (conv || type == 7) << 11 | 1u << 12;
    float full = bits == 32 ? 4294967295.0f : (float)((1u << bits) - 1), by = type == 2 ? full : type == 1 ? full * 0.5f - 0.5f : 1.0f;
    memcpy(&out[2], &by, 4);
    out[3] = up[0] | up[1] << 5 | up[2] << 10 | down << 15 | (bits == 10 ? 30 : down) << 20 | (bits == 10 ? (type == 2 ? 3u : 1u) : 0) << 25;
    return !(swap && bits >= 16);
}
typedef struct AttrMemo { u32 known, fmt, words[4]; } AttrMemo;   /* (an attribute's last format: most draws' is the one before's) */
static inline int shader_attr_words(u32 out[4], const u32 raw[4], u32 base_instance, AttrMemo *m) {
    u32 fmt = raw[0] & 0xFFE00000u, stride = raw[1] & 0xFFF, at = (raw[0] >> 7) & 0x3FFF;
    if (raw[0] & 0x40 || !raw[3]) { out[0] = out[1] = out[2] = out[3] = 0; return 1; }
    if (!m->known || m->fmt != fmt) { m->known = shader_attr_format(m->words, fmt) ? 1 : 2; m->fmt = fmt; }
    out[0] = m->words[0] | (raw[2] ? 0 : stride << 20);
    out[1] = raw[2] ? at + base_instance * stride : at;   /* (instance 0 of the draw) */
    out[2] = m->words[2];
    out[3] = m->words[3];
    return m->known == 1;
}

/* Bytes of a program up to its end (header included), reading at most `max`. */
u32 shader_size(const u8 *program, u32 max);
/* Does the program read its pixel's position or step in texels (its translation then takes the
 * render scale into account)? */
int shader_uses_pixels(const u8 *program, u32 size, int stage);
/* Does the program use the SSY/PBK stacks (translated without them since)? */
int shader_uses_stacks(const u8 *program, u32 size);
/* glslang's HLSL with Direct3D's f32tof16 written out bit by bit (AMD's PackHalf2x16 gave NaNs: #353): off
 * unless set, SSBU_EXACT_F16=0 / 1 over what is set. Set it before the first translation; the SPIR-V's file
 * names follow it (gpu_shader_cache.h shader_cache_spv_version). */
void shader_set_exact_f16(int on);
int shader_exact_f16(void);
/* (Linux, Vulkan) glslang's HLSL of vertex programs without the vertex fetch: each attribute is an input the card fetches
 * itself (VK_EXT_vertex_input_dynamic_state: gpu_vk.c vertex_input). The game sets it for NVIDIA's cards that
 * have the extensions, SSBU_VK_VERTEX_INPUT=0 / 1 over that; the tools ask that variable alone (shader_aot.py vertices_by_card). As exact_f16: set before the first translation, its SPIR-V under names of its own. */
void shader_set_vertex_input(int on);
int shader_vertex_input(void);
