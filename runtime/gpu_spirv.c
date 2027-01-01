/* SPIR-V for the Vulkan back end (gpu_spirv.h: the binding map). DXBC through vkd3d-shader: the
 * same DXBC the Direct3D 11 back end makes and caches (gpu_shader.c's HLSL, gpu_shader_cache.h's
 * files, tools/shader_aot.py's cache filled ahead of time). Or the HLSL through glslang, in
 * ssbu_glslang.dll (tools/glslang_shim.c), loaded here at the first ask. */
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "gpu_spirv.h"

#ifdef SSBU_HAVE_VKD3D
#ifndef _WIN32
#define COBJMACROS
#include <windows.h>   /* (before vkd3d's own HRESULT) */
#endif
#include <vkd3d_types.h>
#undef VKD3D_IMPORT
#define VKD3D_IMPORT   /* (a static library: tools/vkd3d_lib.py) */
#include <vkd3d_shader.h>

/* (gpu_shader.h's stages, repeated so this file needs no runtime header) */
enum { STAGE_VERTEX, STAGE_PIXEL, STAGE_COMPUTE };

int spirv_have_vkd3d(void) { return 1; }

/* One binding a register of each kind, for one stage's visibility and set. */
static unsigned map_stage(struct vkd3d_shader_resource_binding *b, enum vkd3d_shader_visibility visibility, unsigned set) {
    /* (each binding for buffers and images alike: a register is one or the other in a program) */
    static const struct { enum vkd3d_shader_descriptor_type type; unsigned count, first; } KINDS[] = {
        {VKD3D_SHADER_DESCRIPTOR_TYPE_CBV, SPIRV_CBVS, SPIRV_BINDING_CBV(0)},
        {VKD3D_SHADER_DESCRIPTOR_TYPE_SRV, SPIRV_SRVS, SPIRV_BINDING_SRV(0)},
        {VKD3D_SHADER_DESCRIPTOR_TYPE_SAMPLER, SPIRV_SAMPLERS, SPIRV_BINDING_SAMPLER(0)},
        {VKD3D_SHADER_DESCRIPTOR_TYPE_UAV, SPIRV_UAVS, SPIRV_BINDING_UAV(0)},
    };
    unsigned n = 0;
    for (unsigned k = 0; k < sizeof KINDS / sizeof *KINDS; k++)
        for (unsigned r = 0; r < KINDS[k].count; r++, n++) {
            memset(&b[n], 0, sizeof b[n]);
            b[n].type = KINDS[k].type;
            b[n].register_index = r;
            b[n].shader_visibility = visibility;
            b[n].flags = VKD3D_SHADER_BINDING_FLAG_BUFFER | VKD3D_SHADER_BINDING_FLAG_IMAGE;
            b[n].binding.set = set;
            b[n].binding.binding = KINDS[k].first + r;
            b[n].binding.count = 1;
        }
    return n;
}

int spirv_from_dxbc(const void *dxbc, size_t size, int stage, SpirvCode *out, char *err, size_t err_size) {
    enum { PER_STAGE = SPIRV_CBVS + SPIRV_SRVS + SPIRV_SAMPLERS + SPIRV_UAVS };
    struct vkd3d_shader_resource_binding bindings[PER_STAGE];
    unsigned count = stage == STAGE_VERTEX ? map_stage(bindings, VKD3D_SHADER_VISIBILITY_VERTEX, SPIRV_SET_VERTEX)
                   : stage == STAGE_PIXEL ? map_stage(bindings, VKD3D_SHADER_VISIBILITY_PIXEL, SPIRV_SET_PIXEL)
                   : map_stage(bindings, VKD3D_SHADER_VISIBILITY_COMPUTE, SPIRV_SET_COMPUTE);
    struct vkd3d_shader_interface_info iface = {VKD3D_SHADER_STRUCTURE_TYPE_INTERFACE_INFO};
    iface.bindings = bindings;
    iface.binding_count = count;
    struct vkd3d_shader_spirv_target_info target = {VKD3D_SHADER_STRUCTURE_TYPE_SPIRV_TARGET_INFO};
    target.next = &iface;
    target.entry_point = "main";
    target.environment = VKD3D_SHADER_SPIRV_ENVIRONMENT_VULKAN_1_1;
    /* Shader Model 5's float rules (32-bit denormals flushed) need SPV_KHR_float_controls: the device
     * gets VK_KHR_shader_float_controls (core in Vulkan 1.2) */
    static const enum vkd3d_shader_spirv_extension EXTENSIONS[] = {VKD3D_SHADER_SPIRV_EXTENSION_KHR_FLOAT_CONTROLS};
    target.extensions = EXTENSIONS;
    target.extension_count = sizeof EXTENSIONS / sizeof *EXTENSIONS;
    /* buffers read or written as storage buffers (not texel buffers: no format, any size) */
    struct vkd3d_shader_compile_option options[] = {
        {VKD3D_SHADER_COMPILE_OPTION_API_VERSION, VKD3D_SHADER_API_VERSION_2_1},
        {VKD3D_SHADER_COMPILE_OPTION_STRIP_DEBUG, 1},
        {VKD3D_SHADER_COMPILE_OPTION_BUFFER_UAV, VKD3D_SHADER_COMPILE_OPTION_BUFFER_UAV_STORAGE_BUFFER},
    };
    struct vkd3d_shader_compile_info info = {VKD3D_SHADER_STRUCTURE_TYPE_COMPILE_INFO};
    info.next = &target;
    info.source.code = dxbc;
    info.source.size = size;
    info.source_type = VKD3D_SHADER_SOURCE_DXBC_TPF;
    info.target_type = VKD3D_SHADER_TARGET_SPIRV_BINARY;
    info.options = options;
    info.option_count = sizeof options / sizeof *options;
    info.log_level = VKD3D_SHADER_LOG_WARNING;
    struct vkd3d_shader_code code = {0};
    char *messages = NULL;
    int ret = vkd3d_shader_compile(&info, &code, &messages);
    if (err_size) snprintf(err, err_size, "%s", messages && *messages ? messages : ret < 0 ? "vkd3d-shader failed" : "");
    vkd3d_shader_free_messages(messages);
    out->code = NULL;
    out->size = 0;
    if (ret < 0 || !code.size) {
        /* (not freed: vkd3d-shader 2.1 frees a failed compile's code itself and leaves the pointer
         * in place, so freeing it again would free it twice) */
        if (err_size && !*err) snprintf(err, err_size, "vkd3d-shader made no code (%d)", ret);
        return 0;
    }
    if (!(out->code = malloc(code.size))) {
        vkd3d_shader_free_shader_code(&code);
        if (err_size) snprintf(err, err_size, "out of memory");
        return 0;
    }
    memcpy(out->code, code.code, code.size);
    out->size = code.size;
    vkd3d_shader_free_shader_code(&code);
    return 1;
}
#else
int spirv_have_vkd3d(void) { return 0; }

int spirv_from_dxbc(const void *dxbc, size_t size, int stage, SpirvCode *out, char *err, size_t err_size) {
    (void)dxbc; (void)size; (void)stage;
    out->code = NULL;
    out->size = 0;
    if (err_size) snprintf(err, err_size, "this build has no vkd3d-shader (tools/vkd3d_lib.py builds it for Windows)");
    return 0;
}
#endif

/* gpu_shader.c's vertex programs whose attributes the card fetches (shader_vertex_input) read them as a block of uint4 at
 * binding 31, which this makes the inputs they are: attribute n at Location n, each read of the block one of that input. A
 * read it does not expect: 0 (the program is not made). Done here, not in hlsl_spirv.h, which Windows' prebuilt DLL is made
 * from (glslang_lib.py prebuilt_key). */
static int block_to_inputs(uint32_t **words, size_t *count) {
    enum { DECORATE = 71, ENTRY = 15, NAME = 5, CONSTANT = 43, TYPE_INT = 21, TYPE_VECTOR = 23, VARIABLE = 59, CHAIN = 65, INBOUNDS = 66, FUNCTION = 54 };
    uint32_t *w = *words, var = 0, uint_ = 0, uint4_ = 0, used = 0, bound = w[3];
    size_t n = *count, entry = 0, types = 0;
    for (size_t i = 5; i < n; i += w[i] >> 16) {
        if (!(w[i] >> 16) || i + (w[i] >> 16) > n) return 0;
        if ((w[i] & 0xFFFF) == DECORATE && w[i + 2] == 33 && w[i + 3] == 31) var = w[i + 1];
    }
    if (!var) return 1;   /* (a program without attributes) */
    uint32_t *value = calloc(bound, sizeof *value);   /* (a constant's value + 1) */
    if (!value) return 0;
    for (size_t i = 5; i < n; i += w[i] >> 16) {
        uint32_t op = w[i] & 0xFFFF;
        if (op == ENTRY) entry = i;
        else if (op == TYPE_INT && w[i + 2] == 32 && !w[i + 3]) uint_ = w[i + 1];
        else if (op == TYPE_VECTOR && uint_ && w[i + 2] == uint_ && w[i + 3] == 4) uint4_ = w[i + 1];
        else if (op == CONSTANT && w[i + 2] < bound) value[w[i + 2]] = w[i + 3] + 1;
        else if (op == FUNCTION && !types) types = i;
        else if (op == CHAIN || op == INBOUNDS) {
            if (w[i + 3] != var) continue;
            uint32_t len = w[i] >> 16, k = len == 7 || len == 8 ? value[w[i + 6]] : 0;   /* (block's member, struct's member, element, component) */
            if (!k || k > 32) { free(value); return 0; }
            used |= 1u << (k - 1);
        }
    }
    size_t extra = 32 * (1 + 4 + 4) + 8;
    uint32_t *o = entry && types && uint4_ ? malloc((n + extra) * 4) : NULL;
    if (!o) { free(value); return 0; }
    /* new ids: an input for each attribute, the pointers to a uint4 and to a uint of the inputs */
    uint32_t in[32], ptr4 = bound, ptr1 = bound + 1, next = bound + 2;
    for (uint32_t k = 0; k < 32; k++) in[k] = used >> k & 1 ? next++ : 0;
    size_t m = 5;
    memcpy(o, w, 20);
    o[3] = next;
    int decorated = 0;
    for (size_t i = 5; i < n;) {
        uint32_t op = w[i] & 0xFFFF, len = w[i] >> 16;
        size_t at = i;
        i += len;
        if (op == DECORATE && !decorated++)
            for (uint32_t k = 0; k < 32; k++)
                if (in[k]) { o[m++] = 4u << 16 | DECORATE; o[m++] = in[k]; o[m++] = 30; o[m++] = k; }
        if (at == types) {
            o[m++] = 4u << 16 | 32; o[m++] = ptr4; o[m++] = 1; o[m++] = uint4_;
            o[m++] = 4u << 16 | 32; o[m++] = ptr1; o[m++] = 1; o[m++] = uint_;
            for (uint32_t k = 0; k < 32; k++) if (in[k]) { o[m++] = 4u << 16 | VARIABLE; o[m++] = ptr4; o[m++] = in[k]; o[m++] = 1; }
        }
        if ((op == DECORATE || op == NAME) && w[at + 1] == var) continue;
        if (op == VARIABLE && w[at + 2] == var) continue;
        if ((op == CHAIN || op == INBOUNDS) && w[at + 3] == var) {
            o[m++] = (len - 3) << 16 | op; o[m++] = len == 8 ? ptr1 : ptr4; o[m++] = w[at + 2]; o[m++] = in[value[w[at + 6]] - 1];
            if (len == 8) o[m++] = w[at + 7];
            continue;
        }
        memcpy(o + m, w + at, len * 4);
        size_t head = m;
        m += len;
        if (op == ENTRY) for (uint32_t k = 0; k < 32; k++) if (in[k]) { o[m++] = in[k]; o[head] += 1u << 16; }
    }
    free(value);
    free(w);
    *words = o;
    *count = m;
    return 1;
}
/* (every translator's way out: files whose block was left as it is drew a black picture, and said nothing) */
static int spirv_vertex_inputs(const char *hlsl, int stage, uint32_t **words, size_t *count, char *err, size_t err_size) {
    if (stage != 0 || !strstr(hlsl, "cbuffer VertexInputs") || block_to_inputs(words, count)) return 1;
    if (err_size) snprintf(err, err_size, "its vertex inputs");
    return 0;
}

/* ---- glslang (ssbu_glslang.dll) ---------------------------------------------------------- */
#ifdef _WIN32
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

typedef int (*HlslToSpirv)(int stage, const char *hlsl, unsigned **words, size_t *count, char *log, size_t log_size);
typedef void (*SpirvWordsFree)(unsigned *words);
static HlslToSpirv glslang_compile;
static SpirvWordsFree glslang_free;
static unsigned glslang_version;
static char glslang_why[300];
static INIT_ONCE glslang_once = INIT_ONCE_STATIC_INIT;

/* The DLL beside the program (not one found elsewhere on the search path). */
static BOOL CALLBACK glslang_load(PINIT_ONCE once, PVOID arg, PVOID *ctx) {
    (void)once; (void)arg; (void)ctx;
    wchar_t path[4096];   /* (wide: a folder named outside the system's code page) */
    DWORD n = GetModuleFileNameW(NULL, path, 4000);
    if (!n || n >= 4000) { snprintf(glslang_why, sizeof glslang_why, "the program's folder is unknown"); return TRUE; }
    wchar_t *slash = wcsrchr(path, L'\\');
    wcscpy(slash ? slash + 1 : path, L"ssbu_glslang.dll");
    HMODULE m = LoadLibraryExW(path, NULL, LOAD_WITH_ALTERED_SEARCH_PATH);
    if (!m) {
        DWORD e = GetLastError();
        snprintf(glslang_why, sizeof glslang_why, e == ERROR_MOD_NOT_FOUND && GetFileAttributesW(path) != INVALID_FILE_ATTRIBUTES
                 ? "ssbu_glslang.dll needs the Visual C++ runtime (vcruntime140.dll, msvcp140.dll), which this PC lacks"
                 : "no ssbu_glslang.dll beside the program (tools/glslang_lib.py makes it; error %lu)", (unsigned long)e);
        return TRUE;
    }
    glslang_compile = (HlslToSpirv)(void (*)(void))GetProcAddress(m, "ssbu_hlsl_to_spirv");
    glslang_free = (SpirvWordsFree)(void (*)(void))GetProcAddress(m, "ssbu_spirv_free");
    if (!glslang_compile || !glslang_free) {
        glslang_compile = NULL;
        snprintf(glslang_why, sizeof glslang_why, "ssbu_glslang.dll is not this program's (its functions are missing)");
        return TRUE;
    }
    unsigned (*version)(void) = (unsigned (*)(void))(void (*)(void))GetProcAddress(m, "ssbu_glslang_version");
    if (version) glslang_version = version();   /* (a DLL from before it had one: 0) */
    return TRUE;
}

int spirv_have_glslang(char *err, size_t err_size) {
    InitOnceExecuteOnce(&glslang_once, glslang_load, NULL, NULL);
    if (!glslang_compile && err_size) snprintf(err, err_size, "%s", glslang_why);
    return glslang_compile != NULL;
}

unsigned spirv_glslang_version(void) { return spirv_have_glslang(NULL, 0) ? glslang_version : 0; }

int spirv_from_hlsl(const char *hlsl, int stage, SpirvCode *out, char *err, size_t err_size) {
    out->code = NULL;
    out->size = 0;
    if (!spirv_have_glslang(err, err_size)) return 0;
    unsigned *words = NULL;
    size_t count = 0;
    if (!glslang_compile(stage, hlsl, &words, &count, err, err_size) || !words || !count) {
        if (words) glslang_free(words);
        if (err_size && !*err) snprintf(err, err_size, "glslang made no SPIR-V");
        return 0;
    }
    /* (copied: the DLL has a C runtime of its own, so its memory is given back to it) */
    if (!(out->code = malloc(count * 4))) {
        glslang_free(words);
        if (err_size) snprintf(err, err_size, "out of memory");
        return 0;
    }
    memcpy(out->code, words, count * 4);
    glslang_free(words);
    uint32_t *code = out->code;
    int ok = spirv_vertex_inputs(hlsl, stage, &code, &count, err, err_size);
    out->code = code;
    out->size = count * 4;
    if (!ok) { free(code); out->code = NULL; out->size = 0; }
    return ok;
}
#elif defined(SSBU_OWN_SPIRV)
/* Linux: tools/glslang_shim.c's own translator (hlsl_spirv.h, which knows gpu_shader.c's dialect: all of the game's
 * 65,234 programs) is linked in, without glslang. A program it doesn't know - a mod's, say - goes the long way through
 * vkd3d-shader: HLSL to DXBC, DXBC to SPIR-V (SSBU_HLSL=vkd3d: every program, to test it). */
#include <windows.h>
#include <d3dcompiler.h>
#include <stdint.h>
int ssbu_hlsl_to_spirv(int stage, const char *hlsl, uint32_t **words, size_t *count, char *log, size_t log_size);
unsigned ssbu_glslang_version(void);

int spirv_have_glslang(char *err, size_t err_size) { (void)err; (void)err_size; return 1; }
unsigned spirv_glslang_version(void) { return ssbu_glslang_version(); }

static int spirv_the_long_way(const char *hlsl, int stage, SpirvCode *out, char *err, size_t err_size) {
    /* (vkd3d-shader's HLSL has no isnan, which the compute programs ask: said by the bits, which no optimiser takes away) */
    static const char isnan_[] = "bool isnan(float x) { return (asuint(x) & 0x7fffffffu) > 0x7f800000u; }\n";
    ID3DBlob *code = NULL, *errors = NULL;
    char *with = NULL;
    if (strstr(hlsl, "isnan(")) {
        size_t n = strlen(hlsl);
        if (!(with = malloc(sizeof isnan_ + n))) return 0;
        memcpy(with, isnan_, sizeof isnan_ - 1);
        memcpy(with + sizeof isnan_ - 1, hlsl, n + 1);
        hlsl = with;
    }
    HRESULT hr = D3DCompile(hlsl, strlen(hlsl), NULL, NULL, NULL, "main", stage == 0 ? "vs_5_0" : stage == 1 ? "ps_5_0" : "cs_5_0", 0, 0, &code, &errors);
    int ok = 0;
    if (SUCCEEDED(hr) && code) ok = spirv_from_dxbc(ID3D10Blob_GetBufferPointer(code), ID3D10Blob_GetBufferSize(code), stage, out, err, err_size);
    else if (err_size) snprintf(err, err_size, "vkd3d-shader: %s", errors ? (const char *)ID3D10Blob_GetBufferPointer(errors) : "no code");
    if (code) ID3D10Blob_Release(code);
    if (errors) ID3D10Blob_Release(errors);
    free(with);
    return ok;
}

int spirv_from_hlsl(const char *hlsl, int stage, SpirvCode *out, char *err, size_t err_size) {
    static int by = -1;
    if (by < 0) { const char *e = getenv("SSBU_HLSL"); by = e && !strcmp(e, "vkd3d") ? 2 : e && !strcmp(e, "own") ? 1 : 0; }
    uint32_t *words = NULL;
    size_t count = 0;
    char why[300] = "";
    out->code = NULL;
    out->size = 0;
    if (by != 2) {
        if (ssbu_hlsl_to_spirv(stage, hlsl, &words, &count, why, sizeof why) && words && count) {
            if (!spirv_vertex_inputs(hlsl, stage, &words, &count, err, err_size)) { free(words); return 0; }
            out->code = (void *)words;
            out->size = count * 4;
            return 1;
        }
        free(words);
        if (err_size) snprintf(err, err_size, "%s", why);
        if (by == 1) return 0;
    }
    return spirv_the_long_way(hlsl, stage, out, err, err_size);
}
#else
int spirv_have_glslang(char *err, size_t err_size) {
    if (err_size) snprintf(err, err_size, "glslang's library is made for Windows only");
    return 0;
}

unsigned spirv_glslang_version(void) { return 0; }

int spirv_from_hlsl(const char *hlsl, int stage, SpirvCode *out, char *err, size_t err_size) {
    (void)hlsl; (void)stage;
    out->code = NULL;
    out->size = 0;
    spirv_have_glslang(err, err_size);
    return 0;
}
#endif

int spirv_available(void) { return spirv_have_vkd3d() || spirv_have_glslang(NULL, 0); }

void spirv_free(SpirvCode *code) {
    free(code->code);
    code->code = NULL;
    code->size = 0;
}
