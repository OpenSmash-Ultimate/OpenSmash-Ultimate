/* Ahead-of-time shader compiler: the game's programs found in data.arc (tools/shader_aot.py
 * packs them) into the renderer's disk cache, translated and compiled exactly as the renderer
 * would, so that a program's first use loads its DXBC instead of compiling it.
 *
 * Usage: shaderaot <pack> <cache dir> [<part> <parts>] [--dry] [--keys <file>] [--serve] [--spirv]
 *        shaderaot <compute pack> <cache dir> --compute
 *        shaderaot <pack> <cache dir> <part> <parts> --inputs
 *        shaderaot --spirv-version
 *        shaderaot <cache dir> --infos-names
 *   Part mode (the default, part 0 of 1): the process translates all vertex programs (their
 *   outputs are the paired pixel programs' inputs) and compiles the keys that are <part> modulo
 *   <parts> - by the key, not by where the program is in the pack (the same program is often
 *   packed more than once): each key is one part's, so the parts' counts add up to the distinct
 *   shaders. --dry translates only and prints the cache key of each program and its size in
 *   bytes ("vs <hash> <size>", "ps <hash> <vs outputs> <size>"); --keys compiles only the keys
 *   listed in a file of such lines. On stderr, "progress <done> <of>" lines say how far it is,
 *   in keys, and a last line what it did.
 *   Serve mode (--serve, what tools/shader_aot.py runs): no preamble; the programs are indexed
 *   by their hash, then each key read from stdin ("vs <hash>", "ps <hash> <vs outputs>") is
 *   compiled and answered on stdout with "done <key> <outcome> <ms>", outcome one of compiled,
 *   existing, tables, failed, untranslated, missing (not in the pack), until stdin ends. The
 *   last line on stderr says what it did, as in part mode.
 *   --spirv (Windows, ssbu_glslang.dll beside this program): each key's SPIR-V for the Vulkan
 *   back end too, made by glslang from the HLSL of its dialect as gpu_vk.c makes it at a first
 *   draw, in the same folder under gpu_shader_cache.h's shader_cache_file_spv name. A key is
 *   "existing" when both its files are there. --spirv-version prints the start of those names
 *   ("g<version>.<library>", what tools/shader_aot.py looks for in the cache) and nothing else;
 *   exit code 3 without the library.
 *   --spirv-only (serve mode, with --spirv): a key's SPIR-V alone, without compiling its DXBC first (fxc's
 *   compile is nearly all of a key's time, and the Vulkan back end never reads the DXBC): what
 *   tools/shader_aot.py does first, so a PC that draws with Vulkan has its shaders in minutes; the
 *   DXBC follows in a second pass. The same keys are left out (not translated, jump tables).
 *   --compute (Windows): the SPIR-V of the compute programs of a pack of their own (tools/shader_aot.py
 *   write_compute_pack), under the names the game looks for at their first launch. Those hold the launch's
 *   group size, which only the launch says: it is read from the program's own code (compute_group).
 *
 *   --inputs: "in <hash> <inputs>" on stdout for each of this part's pixel programs, the vertex outputs its code reads:
 *   by them tools/shader_aot.py tells which of a program's vertex outputs are likely (likely_keys). Nothing is made.
 *
 * Pack: "SAOT", u32 count; then per program u32 stage (0 vertex, 1 pixel), u32 length, u32 pairs,
 * u32 pair[pairs] (the vertex programs found before it in its containers), then its bytes
 * (the header, its code, and possibly bytes after its end).
 *
 * Files are written dated 2001-01-01 (gpu_shader_cache.h): the start's prewarm leaves them out
 * until the game has used them. Programs with indirect branches are left out: their key depends
 * on the constant buffers of a draw. Build: python tools/shader_aot.py builds it. */
#define _CRT_SECURE_NO_WARNINGS
#include <setjmp.h>
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <windows.h>
#ifndef _WIN32   /* (Linux: windows.h is the runtime's own, for the types; the files go through POSIX) */
#include <errno.h>
#include <fcntl.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>
#define _fseeki64 fseeko
#define _ftelli64 ftello
#endif

/* Milliseconds from a fixed point: how long a compile takes (serve mode). */
#ifdef _WIN32
static unsigned long long clock_ms(void) { return GetTickCount64(); }
#else
static unsigned long long clock_ms(void) {
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return (unsigned long long)t.tv_sec * 1000 + (unsigned long long)t.tv_nsec / 1000000;
}
#endif

#include "../runtime/gpu_shader_cache.h"
#include "../runtime/gpu_shader_info.h"
#if defined(_WIN32) || defined(__linux__)
#define SPV_PARTS   /* (the systems whose game draws with Vulkan) */
#include "../runtime/gpu_spirv.h"
#endif

u32 shader_size(const u8 *program, u32 max);
int shader_vertex_input(void);
int shader_exact_f16(void);   /* (gpu_shader.c: SSBU_EXACT_F16, #353) */
#define MAX_SIZE 0x40000   /* (what the renderer reads of a program at most) */

static jmp_buf on_fatal;
static char fatal_text[256];
_Noreturn void rt_fatal(const char *fmt, ...) {   /* the translator gave up on a program */
    va_list a;
    va_start(a, fmt);
    vsnprintf(fatal_text, sizeof fatal_text, fmt, a);
    va_end(a);
    longjmp(on_fatal, 1);
}

static u32 zero_cbuf(void *user, u32 bank, u32 offset) { (void)user; (void)bank; (void)offset; return 0; }

typedef struct Program {
    int stage; u32 length, npairs; const u32 *pairs; const u8 *bytes; u32 size; u64 hash; int ok; u32 outputs, ntables;
    u32 local[3];              /* a compute program's group size (--compute) */
    int mine;                  /* a vertex program this part compiles */
    u32 nmasks, masks[16];     /* a pixel program's keys: its vertex programs' distinct output masks */
} Program;

/* ---- jump tables ----------------------------------------------------------------------------------
 * A program with jump tables is one file for each content of theirs (gpu_vk.c table_hash), which a draw's constant buffer gives.
 * The lists of pipelines name the contents the game draws with, SSBU_SHADER_TABLES="<program>:<table hash>,..." (shader_aot.py), and the
 * words are in the program's own constants, behind its code in the game's files: they are where that hash says so. */
typedef struct Constants { const u8 *bytes; u32 size, at; } Constants;   /* (at: where constant buffer 1 begins) */
static u32 file_cbuf(void *user, u32 bank, u32 offset) {
    const Constants *c = user;
    u32 word = 0;
    if (bank == 1 && (u64)c->at + offset + 4 <= c->size) memcpy(&word, c->bytes + c->at + offset, 4);
    return word;
}
static int constants_find(const Program *p, const ShaderInfo *info, u64 table_hash, Constants *c) {
    *c = (Constants){p->bytes, p->length, (p->size + 3) & ~3u};
    for (u32 t = 0; t < info->ntables; t++) if (info->table[t].bank != 1) return 0;
    for (; c->at < c->size; c->at += 4) {
        u64 h = 0;
        for (u32 t = 0; t < info->ntables; t++)
            for (u32 e = 0; e < info->table[t].count; e++) h = (h ^ file_cbuf(c, 1, info->table[t].offset + 4 * e)) * 1099511628211ull;
        if (h == table_hash) return 1;
    }
    return 0;
}
/* The next table hash listed for a program, from *at on; 0: no more. */
static u64 table_listed(u64 hash, const char **at) {
    if (!*at && !(*at = getenv("SSBU_SHADER_TABLES"))) *at = "";
    for (unsigned long long h, table; sscanf(*at, "%llx:%llx", &h, &table) == 2;) {
        const char *next = strchr(*at, ',');
        *at = next ? next + 1 : "";
        if (h == hash && table) return table;
    }
    return 0;
}

#ifndef __APPLE__
static char *translate(Program *p, u32 vs_outputs, ShaderInfo *info) {
    if (setjmp(on_fatal)) return NULL;
    return shader_hlsl_ex(p->bytes, p->size, p->stage, vs_outputs, info, zero_cbuf, NULL);
}
#else
/* macOS (Metal): a key's file is its program in Metal's language, as macos/gpu_metal.m writes it at a first draw; Metal
 * compiles it when the game starts (prewarm_main there). There is no compiler to run here: well under a millisecond a key. */
#define shader_cache_file shader_cache_file_msl
static char *translate(Program *p, u32 vs_outputs, ShaderInfo *info) {
    if (setjmp(on_fatal)) return NULL;
    return shader_translate(SHADER_MSL, p->bytes, p->size, p->stage, vs_outputs, p->stage == SHADER_COMPUTE ? p->local : NULL, 0, info, zero_cbuf, NULL);
}
#define shader_hlsl_alpha_tested(...) shader_translate_alpha_tested(SHADER_MSL, __VA_ARGS__)
static char *translate_tables(Program *p, u32 vs_outputs, Constants *constants) {
    ShaderInfo info;
    if (setjmp(on_fatal)) return NULL;
    return shader_translate(SHADER_MSL, p->bytes, p->size, p->stage, vs_outputs, NULL, 0, &info, file_cbuf, constants);
}
#endif

#ifdef _WIN32
static int exists(const char *path) { return GetFileAttributesA(path) != INVALID_FILE_ATTRIBUTES; }
static unsigned long process_id(void) { return GetCurrentProcessId(); }

/* SSBU_SPV_STORE=xpress4k, xpress8k or xpress16k (tools/shader_aot.py, where "Save disk space" stores the shaders): a file just
 * written is stored compressed by Windows at once, as tools/compact.py would after them all. It reads as before. A file it gains nothing on, or a disk that cannot, stays plain. */
static void store_compressed(HANDLE h) {
    static int algorithm = -2;
    if (algorithm == -2) {
        const char *e = getenv("SSBU_SPV_STORE");
        algorithm = !e ? -1 : !strcmp(e, "xpress4k") ? 0 : !strcmp(e, "xpress8k") ? 2 : !strcmp(e, "xpress16k") ? 3 : -1;
    }
    LARGE_INTEGER size;
    if (algorithm < 0 || !GetFileSizeEx(h, &size) || size.QuadPart < 8192) return;   /* (compact.py's MIN_SIZE) */
    DWORD backing[5] = {1, 2, 1, (DWORD)algorithm, 0}, got;   /* WOF_EXTERNAL_INFO {version, WOF_PROVIDER_FILE}, FILE_PROVIDER_EXTERNAL_INFO_V1 */
    DeviceIoControl(h, 0x9030C /* FSCTL_SET_EXTERNAL_BACKING */, backing, sizeof backing, NULL, 0, &got, NULL);
}

/* A file written just now, dated as not yet used (SHADER_CACHE_UNPLAYED), then given its name. */
static void publish(const char *tmp, const char *path) {
    HANDLE h = CreateFileA(tmp, GENERIC_READ | GENERIC_WRITE, 0, NULL, OPEN_EXISTING, 0, NULL);
    if (h != INVALID_HANDLE_VALUE) {
        store_compressed(h);
        FILETIME t = {(DWORD)SHADER_CACHE_UNPLAYED, (DWORD)(SHADER_CACHE_UNPLAYED >> 32)};
        SetFileTime(h, NULL, NULL, &t);
        CloseHandle(h);
    }
    if (!MoveFileExA(tmp, path, 0)) DeleteFileA(tmp);   /* (another process wrote it first) */
}
/* A file written, stored, dated and named through one handle: with the 65,000 of a preparation, opening each again for the
 * date and again for the name (and the virus scanner's look at each opening) took longer than making it. */
static int write_file(const char *tmp, const char *path, const void *data, size_t n) {
    HANDLE h = CreateFileA(tmp, GENERIC_READ | GENERIC_WRITE | DELETE, FILE_SHARE_READ | FILE_SHARE_DELETE, NULL, CREATE_ALWAYS, 0, NULL);
    if (h == INVALID_HANDLE_VALUE) return 0;
    DWORD wrote;
    int ok = WriteFile(h, data, (DWORD)n, &wrote, NULL) && wrote == n;
    if (ok) {
        store_compressed(h);
        FILETIME t = {(DWORD)SHADER_CACHE_UNPLAYED, (DWORD)(SHADER_CACHE_UNPLAYED >> 32)};
        SetFileTime(h, NULL, NULL, &t);
        struct { FILE_RENAME_INFO info; WCHAR more[1200]; } to = {0};
        int len = MultiByteToWideChar(CP_ACP, 0, path, -1, to.info.FileName, 1200);
        to.info.FileNameLength = len > 0 ? (DWORD)(len - 1) * 2 : 0;
        if (len > 0 && SetFileInformationByHandle(h, FileRenameInfo, &to, sizeof to)) { CloseHandle(h); return 1; }
    }
    CloseHandle(h);
    if (ok && MoveFileExA(tmp, path, 0)) return 1;   /* (a disk that renames no open file) */
    DeleteFileA(tmp);
    return ok && exists(path);                       /* (another process wrote it first) */
}
#else
static int exists(const char *path) { return access(path, F_OK) == 0; }
static unsigned long process_id(void) { return (unsigned long)getpid(); }

static void publish(const char *tmp, const char *path) {
    /* the same date as a Windows FILETIME gives (the renderer reads both alike) */
    struct timespec t[2] = {{0, UTIME_OMIT}, {(time_t)((SHADER_CACHE_UNPLAYED - 116444736000000000ull) / 10000000ull), 0}};
    utimensat(AT_FDCWD, tmp, t, 0);
    if (link(tmp, path) && errno != EEXIST) rename(tmp, path);   /* (a disk without links: renamed over a file another wrote) */
    unlink(tmp);                                                   /* (if another process wrote it first, its file stays) */
}
static int write_file(const char *tmp, const char *path, const void *data, size_t n) {
    FILE *f = fopen(tmp, "wb");
    if (!f) return 0;
    int ok = fwrite(data, 1, n, f) == n;
    ok = fclose(f) == 0 && ok;
    if (ok) publish(tmp, path); else unlink(tmp);
    return ok && exists(path);
}
#endif

/* The distinct output masks of a pixel program's paired vertex programs (at most 16), into p->masks. */
static u32 pixel_masks(Program *p, const Program *prog, u32 total) {
    u32 n = 0;
    for (u32 k = 0; k < p->npairs && n < 16; k++) {
        const Program *v = p->pairs[k] < total ? &prog[p->pairs[k]] : NULL;
        if (!v || !v->ok) continue;
        u32 m = 0;
        for (; m < n && p->masks[m] != v->outputs; m++) {}
        if (m == n) p->masks[n++] = v->outputs;
    }
    return n;
}

static struct { u32 compiled, existing, tables, failed, translate_failed, keys, spirv, spirv_failed, unwritten; } count;   /* (unwritten: of the failed ones, no fault of the program) */

/* How far this part is, for shader_aot.py's progress bar: "progress <done> <of>" on stderr, counted
   in keys (one compile each, or a look in the cache): first the total, then every 16th and the last. */
static u32 progress_done, progress_of;
static void progress(void) {
    if (++progress_done % 16 == 0 || progress_done == progress_of) {
        fprintf(stderr, "progress %u %u\n", progress_done, progress_of);
        fflush(stderr);
    }
}

#ifdef __APPLE__
static int compile_to(const char *msl, const char *name, int stage, const char *path) {
    (void)stage;
    char tmp[1300];
    snprintf(tmp, sizeof tmp, "%s.%lu.tmp", path, process_id());
    FILE *f = fopen(tmp, "wb");
    int ok = f && fwrite(msl, 1, strlen(msl), f) == strlen(msl);
    if (f && fclose(f)) ok = 0;
    if (ok) publish(tmp, path);
    if (!ok || !exists(path)) {
        count.failed++;
        count.unwritten++;
        fprintf(stderr, "%s: the cache file could not be written: %s\n", name, tmp);
        unlink(tmp);
        return 0;
    }
    count.compiled++;
    return 1;
}
/* The files of a program with jump tables, one for each content listed: "tables" when there is none. */
static const char *compile_tables(Program *p, u32 vs_outputs, const ShaderInfo *info, const char *name, const char *dir) {
    const char *said = "tables", *at = NULL;
    for (u64 table; (table = table_listed(p->hash, &at)) != 0;) {
        char path[1200];
        Constants constants;
        shader_cache_file(path, sizeof path, dir, p->stage, p->hash, vs_outputs, table);
        if (exists(path)) { if (said[0] == 't') said = "existing"; continue; }
        if (!constants_find(p, info, table, &constants)) { fprintf(stderr, "%s: the listed jump table %016llx is not behind it\n", name, (unsigned long long)table); continue; }
        char *msl = translate_tables(p, vs_outputs, &constants);
        if (!msl) { count.translate_failed++; return "untranslated"; }
        int ok = compile_to(msl, name, p->stage, path);
        free(msl);
        if (!ok) return "failed";
        said = "compiled";
    }
    return said;
}
#else
/* Compile and write one cache file, dated as not yet used. 1 compiled, 0 failed (a compile the
 * compiler refused, or a file that could not be written: both said on stderr). */
static int compile_to(const char *hlsl, const char *name, int stage, const char *path) {
    ID3DBlob *code, *errors;
    int ok = 0;
    HRESULT hr = shader_cache_compile(hlsl, name, stage, &code, &errors);
    if (FAILED(hr)) {
        count.failed++;
        fprintf(stderr, "%s: shader compiler failed: %.300s\n", name, errors ? (const char *)errors->lpVtbl->GetBufferPointer(errors) : "?");
    } else {
        char tmp[1300];
        snprintf(tmp, sizeof tmp, "%s.%lu.tmp", path, process_id());
        FILE *f = fopen(tmp, "wb");
        size_t n = code->lpVtbl->GetBufferSize(code);
        ok = f && fwrite(code->lpVtbl->GetBufferPointer(code), 1, n, f) == n;
        if (f && fclose(f)) ok = 0;
        if (ok) publish(tmp, path);
        else if (f) remove(tmp);
        if (ok && (ok = exists(path)) != 0) count.compiled++;
        else {
            count.failed++;
            count.unwritten++;
            fprintf(stderr, "%s: the cache file could not be written: %s\n", name, tmp);
        }
    }
    if (code) code->lpVtbl->Release(code);
    if (errors) errors->lpVtbl->Release(errors);
    return ok;
}
#endif

/* ---- --spirv: the Vulkan back end's file of a key ------------------------------------------------- */
static int spirv_on;   /* --spirv, and glslang's library is there */
static int spirv_only; /* --spirv-only: no DXBC is compiled (serve mode) */
/* The SPIR-V's version in its names: with SSBU_EXACT_F16=1 (set by an AMD card's game for the preparation it runs,
 * gpu_vk.c) the exact-f32tof16 translation's, under names of its own (#353), as the game's spv_version. */
static inline unsigned spv_version(void) { return SHADER_CACHE_SPV_VERSION + (shader_exact_f16() ? SHADER_CACHE_SPV_EXACT_F16 : 0) + (shader_vertex_input() ? SHADER_CACHE_SPV_VERTEX_INPUT : 0); }
enum { SPV_OFF, SPV_EXISTING, SPV_MADE, SPV_TABLES, SPV_FAILED };

/* What each translation says of its program, one record beside its file (runtime/gpu_shader_info.h): the game then draws with
 * it at once. SSBU_SHADER_INFOS=0: not written (the programs in no list of what the game draws: it would not look there).
 * --infos-only: the records alone, for shader files made before there were any (0.6.4-rc.4's, of the same names): shader_aot.py
 * asks for the ones --infos-names does not say. --infos-check: a fresh translation of each key compared with its record. */
enum { INFOS_WITH_FILES, INFOS_ONLY, INFOS_CHECK };
static int infos_mode;
static int infos_wanted(void) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_SHADER_INFOS"); on = !(e && *e == '0'); }
    return on;
}

#ifdef SPV_PARTS
static char *translate_spirv(Program *p, int stage, u32 vs_outputs, int alpha, ShaderInfo *info, Constants *constants) {   /* (the glslang dialect's HLSL, NULL: failed) */
    char *volatile hlsl = NULL;
    if (!setjmp(on_fatal))
        hlsl = alpha ? shader_translate_alpha_tested(SHADER_HLSL_GLSLANG, p->bytes, p->size, vs_outputs, info, zero_cbuf, NULL)
                     : shader_translate(SHADER_HLSL_GLSLANG, p->bytes, p->size, stage, vs_outputs, p->local, 0, info, constants ? file_cbuf : zero_cbuf, constants);
    return hlsl;
}
/* (0: it could not be written, which counts as a file that could not) */
static int info_write(const char *dir, u64 file_hash, u32 vs_outputs, const ShaderInfo *info) {
    char path[1200];
    info_path(path, sizeof path, dir, spv_version(), spirv_glslang_version());
    if (info_add(path, spv_version(), spirv_glslang_version(), file_hash, vs_outputs, info) || !info_fits(info, info->stage)) return 1;
    count.unwritten++;
    fprintf(stderr, "a program's description could not be written: %s\n", path);
    return 0;
}
typedef struct InfoSeen { InfoRecord r; ShaderInfo info; int ok; u64 table; } InfoSeen;   /* (table: what the jump tables hold, INFO_TABLES) */
static InfoSeen *infos;
static u32 ninfos, infos_cap;
static void info_seen(const InfoRecord *r, const u8 *data, void *user) {
    (void)user;
    if (ninfos == infos_cap) { infos_cap = infos_cap * 2 + 1024; infos = realloc(infos, infos_cap * sizeof *infos); if (!infos) exit(1); }
    infos[ninfos].r = *r;
    infos[ninfos].table = 0;
    if (r->stage & INFO_TABLES && r->bytes >= 8) memcpy(&infos[ninfos].table, data, 8);
    infos[ninfos].ok = info_unpack(data, r->bytes, &infos[ninfos].info) && info_fits(&infos[ninfos].info, r->stage);
    ninfos++;
}
static void infos_load(const char *dir) {
    char path[1200];
    info_path(path, sizeof path, dir, spv_version(), spirv_glslang_version());
    FILE *f = fopen(path, "rb");
    if (!f) return;
    fseek(f, 0, SEEK_END);
    long n = ftell(f);
    fseek(f, 0, SEEK_SET);
    u8 *all = malloc((size_t)n + 1);
    if (all && fread(all, 1, (size_t)n, f) == (size_t)n) info_each(all, (size_t)n, spv_version(), spirv_glslang_version(), info_seen, NULL);
    free(all);
    fclose(f);
}
static int info_table_known(u64 hash, int stage, u32 vs_outputs, u64 table, const char *dir) {
    if (!infos) infos_load(dir);
    for (u32 i = 0; i < ninfos; i++)
        if (infos[i].table == table && infos[i].r.hash == hash && infos[i].r.stage == (stage | INFO_TABLES) && infos[i].r.vs_outputs == vs_outputs) return 1;
    return 0;
}
/* (--infos-check, --infos-only) one key: "same", "differs", "none" (no record), "made", "unwritten", "unfit" (it can have
 * none), "tables", "untranslated" */
static const char *info_key(Program *p, int stage, u32 vs_outputs, int alpha, u64 file_hash, const char *dir) {
    ShaderInfo info;
    memset(&info, 0, sizeof info);
    char *hlsl = translate_spirv(p, stage, vs_outputs, alpha, &info, NULL);
    if (!hlsl) return "untranslated";
    free(hlsl);
    if (info.ntables) return "tables";
    if (infos_mode == INFOS_ONLY) return !info_fits(&info, stage) ? "unfit" : info_write(dir, file_hash, vs_outputs, &info) ? "made" : "unwritten";
    if (!infos) infos_load(dir);
    const char *said = "none";
    for (u32 i = 0; i < ninfos; i++) {   /* (every record of the key, if it has more than one) */
        if (infos[i].r.hash != file_hash || infos[i].r.stage != stage || infos[i].r.vs_outputs != vs_outputs) continue;
        if (!infos[i].ok || memcmp(&infos[i].info, &info, sizeof info)) return "differs";
        said = "same";
    }
    return said;
}
static void info_name(const InfoRecord *r, const u8 *data, void *user) {
    ShaderInfo info;
    (void)user;
    if (info_unpack(data, r->bytes, &info) && info_fits(&info, r->stage)) printf("%016llx %u %08x\n", (unsigned long long)r->hash, r->stage, r->vs_outputs);
}
/* --infos-names: the programs that have a record the game would take, a line each */
static int print_infos(const char *dir) {
    char path[1200], why[300];
    if (!spirv_have_glslang(why, sizeof why)) { fprintf(stderr, "%s\n", why); return 3; }
    info_path(path, sizeof path, dir, spv_version(), spirv_glslang_version());
    FILE *f = fopen(path, "rb");
    if (!f) return 0;
    fseek(f, 0, SEEK_END);
    long n = ftell(f);
    fseek(f, 0, SEEK_SET);
    u8 *all = n > 0 ? malloc((size_t)n) : NULL;
    int ok = n <= 0 || (all && fread(all, 1, (size_t)n, f) == (size_t)n);
    if (all && ok) info_each(all, (size_t)n, spv_version(), spirv_glslang_version(), info_name, NULL);
    free(all);
    fclose(f);
    return ok ? 0 : 1;
}
/* A program in the glslang dialect (freed here) through glslang into its file, dated as not yet used. */
static int spirv_write(char *hlsl, int stage, const char *name, const char *path) {
    SpirvCode spv;
    char tmp[1300], err[600] = "";
    int ok = spirv_from_hlsl(hlsl, stage, &spv, err, sizeof err);
    free(hlsl);
    if (!ok) {
        count.spirv_failed++;
        fprintf(stderr, "%s: glslang failed: %.500s\n", name, err);
        return SPV_FAILED;
    }
    snprintf(tmp, sizeof tmp, "%s.%lu.tmp", path, process_id());
    int written = write_file(tmp, path, spv.code, spv.size);
    spirv_free(&spv);
    if (!written) {
        count.spirv_failed++;
        count.unwritten++;
        fprintf(stderr, "%s: the cache file could not be written: %s\n", name, tmp);
        return SPV_FAILED;
    }
    count.spirv++;
    return SPV_MADE;
}
/* The files of a program with jump tables, one for each content listed: SPV_TABLES when there is none; and what
 * the translation says of each (gpu_shader_info.h). */
static int spirv_tables(Program *p, int stage, u32 vs_outputs, const ShaderInfo *info, const char *name, const char *dir) {
    int got = SPV_TABLES;
    const char *at = NULL;
    for (u64 table; (table = table_listed(p->hash, &at)) != 0;) {
        char path[1200];
        Constants constants;
        ShaderInfo again;
        shader_cache_file_spv_v(path, sizeof path, dir, spv_version(), stage, p->hash, vs_outputs, table, spirv_glslang_version());
        int there = exists(path);
        if (there && (!infos_wanted() || info_table_known(p->hash, stage, vs_outputs, table, dir))) { if (got == SPV_TABLES) got = SPV_EXISTING; continue; }
        if (!constants_find(p, info, table, &constants)) { fprintf(stderr, "%s: the listed jump table %016llx is not behind it\n", name, (unsigned long long)table); continue; }
        char *hlsl = translate_spirv(p, stage, vs_outputs, 0, &again, &constants);
        if (!hlsl) { count.spirv_failed++; return SPV_FAILED; }
        if (infos_wanted()) {
            char infos_file[1200];
            info_path(infos_file, sizeof infos_file, dir, spv_version(), spirv_glslang_version());
            info_add_table(infos_file, spv_version(), spirv_glslang_version(), p->hash, vs_outputs, &again, table);
        }
        if (there) { free(hlsl); if (got == SPV_TABLES) got = SPV_EXISTING; continue; }
        if ((got = spirv_write(hlsl, stage, name, path)) == SPV_FAILED) return got;
    }
    return got;
}
/* A key's SPIR-V, if its file is not there yet: the program in the glslang dialect (gpu_vk.c's
 * find_shader), through glslang. file_hash: the cache's (an alpha-tested variant's salted one). */
static int spirv_to(Program *p, int stage, u32 vs_outputs, int alpha, u64 file_hash, const char *name, const char *dir) {
    if (!spirv_on) return SPV_OFF;
    char path[1200];
    shader_cache_file_spv_v(path, sizeof path, dir, spv_version(), stage, file_hash, vs_outputs, 0, spirv_glslang_version());
    if (exists(path)) return SPV_EXISTING;
    ShaderInfo info;
    char *hlsl = translate_spirv(p, stage, vs_outputs, alpha, &info, NULL);
    if (!hlsl) { count.spirv_failed++; return SPV_FAILED; }
    if (info.ntables) { free(hlsl); return alpha ? SPV_TABLES : spirv_tables(p, stage, vs_outputs, &info, name, dir); }   /* (its key depends on a draw's constant buffers) */
    int got = spirv_write(hlsl, stage, name, path);
    if (got == SPV_MADE && infos_wanted()) info_write(dir, file_hash, vs_outputs, &info);
    return got;
}
#else
static int spirv_to(Program *p, int stage, u32 vs_outputs, int alpha, u64 file_hash, const char *name, const char *dir) {
    (void)p; (void)stage; (void)vs_outputs; (void)alpha; (void)file_hash; (void)name; (void)dir;
    return SPV_OFF;   /* (glslang's library is made for Windows only) */
}
#endif

/* Sets of keys: the ones this process has seen (the same program is often packed more than
 * once), and --keys' list. */
typedef struct KeySet { u64 *slot; u32 cap; } KeySet;
static KeySet seen = {0, 1u << 18}, only = {0, 1u << 18}, counted = {0, 1u << 18};
/* (a slot holds its key, 0 marks it free: key 0 is kept as another value. Not key | 1, which made
   keys differing in bit 0 one - a pixel program's for vertex outputs 0x2 and 0x3, say - so one of
   them was never compiled, and which one depended on how the keys were split between parts) */
static u64 slot_key(u64 key) { return key ? key : 0x9E3779B97F4A7C15ull; }
static int add_key(KeySet *ks, u64 key) {   /* 1 if it was not there */
    if (!ks->slot) ks->slot = calloc(ks->cap, sizeof *ks->slot);
    u64 k = slot_key(key);
    for (u32 i = (u32)(k * 0x9E3779B97F4A7C15ull >> 47) & (ks->cap - 1);; i = (i + 1) & (ks->cap - 1)) {
        if (ks->slot[i] == k) return 0;
        if (!ks->slot[i]) { ks->slot[i] = k; return 1; }
    }
}
static int has_key(const KeySet *ks, u64 key) {
    u64 k = slot_key(key);
    for (u32 i = (u32)(k * 0x9E3779B97F4A7C15ull >> 47) & (ks->cap - 1);; i = (i + 1) & (ks->cap - 1)) {
        if (ks->slot[i] == k) return 1;
        if (!ks->slot[i]) return 0;
    }
}
static u32 part, parts;
static int ours(u64 key) { return key % parts == part; }   /* (a key is one part's) */
static int first_time(u64 key) { return ours(key) && add_key(&seen, key) && (!only.slot || has_key(&only, key)); }
/* the same, ahead of the compiling: for counting the keys to do (seen in the same order) */
static int to_count(u64 key) { return ours(key) && add_key(&counted, key) && (!only.slot || has_key(&only, key)); }

/* ---- serve mode: keys from stdin, one at a time, answered on stdout ------------------------------
 * No preamble: a pixel key brings its vertex outputs with it, so no vertex program need be
 * translated to find them. The programs are indexed by (stage, cache hash); the same program
 * packed more than once is indexed once. */
typedef struct Index { u64 *hash; u32 *at; u32 cap; } Index;   /* (at: pack index + 1; 0 marks a free slot) */

static void index_put(Index *x, u64 hash, int stage, u32 i) {
    u64 k = slot_key(hash * (stage == SHADER_VERTEX ? 3 : 5));
    for (u32 j = (u32)(k * 0x9E3779B97F4A7C15ull >> 40) & (x->cap - 1);; j = (j + 1) & (x->cap - 1)) {
        if (x->at[j] && x->hash[j] == k) return;
        if (!x->at[j]) { x->hash[j] = k; x->at[j] = i + 1; return; }
    }
}
static Program *index_get(const Index *x, Program *prog, u64 hash, int stage) {
    u64 k = slot_key(hash * (stage == SHADER_VERTEX ? 3 : 5));
    for (u32 j = (u32)(k * 0x9E3779B97F4A7C15ull >> 40) & (x->cap - 1);; j = (j + 1) & (x->cap - 1)) {
        if (!x->at[j]) return NULL;
        if (x->hash[j] == k) return &prog[x->at[j] - 1];
    }
}

static int serve_keys(Program *prog, u32 total, const char *dir) {
    Index x = {0, 0, 1u << 16};
    while (x.cap < 2 * total) x.cap <<= 1;
    x.hash = calloc(x.cap, sizeof *x.hash);
    x.at = calloc(x.cap, sizeof *x.at);
    if (!x.hash || !x.at) { fprintf(stderr, "out of memory\n"); return 1; }
    for (u32 i = 0; i < total; i++) {   /* (as the preamble sizes and hashes them, without translating) */
        Program *p = &prog[i];
        if (p->length <= 0x50) continue;
        p->size = shader_size(p->bytes, p->length);
        if (p->size <= 0x50 || p->size >= MAX_SIZE) { p->size = 0; continue; }
        p->hash = shader_cache_hash(shader_program_hash(p->bytes, p->size), p->bytes, p->size, p->stage);
        index_put(&x, p->hash, p->stage, i);
    }
#ifdef __APPLE__   /* (the alpha-tested variants by the hash their files have: the shipped list of pipelines names those) */
    Index xa = {calloc(x.cap, sizeof *x.hash), calloc(x.cap, sizeof *x.at), x.cap};
    if (!xa.hash || !xa.at) { fprintf(stderr, "out of memory\n"); return 1; }
    for (u32 i = 0; i < total; i++)
        if (prog[i].size && prog[i].stage == SHADER_PIXEL) index_put(&xa, (prog[i].hash ^ 0x616C706861743032ull) * 1099511628211ull, SHADER_PIXEL, i);
#endif
    fprintf(stderr, "serving %u programs\n", total);
    fflush(stderr);
    ShaderInfo info;
    char line[128], kind[4], path[1200], name[64];
    unsigned long long hash;
    unsigned mask;
    while (fgets(line, sizeof line, stdin)) {
        mask = 0;
        int n = sscanf(line, "%3s %llx %x", kind, &hash, &mask);
        int alpha = n == 3 && !strcmp(kind, "pa");   /* (a pixel program's alpha-tested variant: drawn_keys.txt's) */
        int stage = n >= 2 && !strcmp(kind, "vs") ? SHADER_VERTEX : n == 3 && (!strcmp(kind, "ps") || alpha) ? SHADER_PIXEL : -1;
        if (stage < 0) { fprintf(stderr, "bad key: %s", line); continue; }
        unsigned long long t0 = clock_ms();
        const char *outcome;
        u32 unwritten = count.unwritten;
        Program *p = index_get(&x, prog, hash, stage);
#ifdef __APPLE__
        if (!p && stage == SHADER_PIXEL && !alpha && (p = index_get(&xa, prog, hash, stage)) != NULL) alpha = 1;
#endif
        count.keys++;
        if (!p) outcome = "missing";
        else {
            u32 vs_outputs = stage == SHADER_VERTEX ? 0 : mask;
            snprintf(name, sizeof name, "%s_%016llx%s", stage == SHADER_VERTEX ? "vs" : "ps", hash, alpha ? "_alphatest" : "");
            /* (the alpha test's salt, as gpu_d3d11.c's find_shader_ex adds it to the cache key) */
            u64 file_hash = alpha ? (p->hash ^ 0x616C706861743032ull) * 1099511628211ull : p->hash;
#ifdef SPV_PARTS
            if (infos_mode) {
                outcome = info_key(p, stage, vs_outputs, alpha, file_hash, dir);
                goto told;
            }
#endif
            shader_cache_file(path, sizeof path, dir, stage, file_hash, vs_outputs, 0);
            int v = spirv_only ? spirv_to(p, stage, vs_outputs, alpha, file_hash, name, dir) : SPV_OFF;   /* (first: its own translation says the rest) */
            if (v == SPV_TABLES) { count.tables++; outcome = "tables"; }
            else if (v == SPV_EXISTING || v == SPV_MADE || exists(path)) outcome = "existing";
            else {
                char *hlsl = alpha ? shader_hlsl_alpha_tested(p->bytes, p->size, vs_outputs, &info, zero_cbuf, NULL) : translate(p, vs_outputs, &info);
                if (!hlsl) { count.translate_failed++; outcome = "untranslated"; }
#ifdef __APPLE__
                else if (info.ntables && !alpha && *(outcome = compile_tables(p, vs_outputs, &info, name, dir)) != 't') {}
#endif
                else if (info.ntables) { count.tables++; outcome = "tables"; }
                else if (spirv_only) outcome = "existing";   /* (its DXBC is the second pass's: only the SPIR-V below) */
                else outcome = compile_to(hlsl, name, stage, path) ? "compiled" : "failed";
                free(hlsl);
            }
            /* (the Vulkan back end's file too; a key is "existing" when nothing was left to make) */
            if (outcome[0] == 'e' || outcome[0] == 'c') {
                if (!spirv_only) v = spirv_to(p, stage, vs_outputs, alpha, file_hash, name, dir);
                if (v == SPV_FAILED) outcome = "failed";
                else if (v == SPV_MADE) outcome = "compiled";
            }
            if (outcome[0] == 'e') count.existing++;
#ifdef SPV_PARTS
        told:
#endif
            if (count.unwritten != unwritten) outcome = "unwritten";
            if (outcome[0] == 'f' || !strcmp(outcome, "untranslated"))
                fprintf(stderr, "not translated: %s %08x: %s\n", name, vs_outputs, outcome[0] == 'f' ? "the compiler refused it" : fatal_text[0] ? fatal_text : "?");
            fatal_text[0] = 0;
        }
        if (stage == SHADER_VERTEX) printf("done vs %016llx %s %llu\n", hash, outcome, clock_ms() - t0);
        else printf("done %s %016llx %08x %s %llu\n", alpha ? "pa" : "ps", hash, mask, outcome, clock_ms() - t0);
        fflush(stdout);
    }
    if (spirv_on) fprintf(stderr, "spirv: %u made, %u failures\n", count.spirv, count.spirv_failed);
    fprintf(stderr, "served: %u keys; %u compiled, %u already cached, %u with jump tables (left out), %u fxc failures, %u not translated\n",
            count.keys, count.compiled, count.existing, count.tables, count.failed, count.translate_failed);
    return 0;
}

/* ---- the vertex programs' translations, shared out ------------------------------------------------
 * Listing the keys translates every vertex program for what it outputs: 14 s in one process (13.0.5's 19,503).
 * "--vertex-share <i> <n> <file>" translates every n-th from the i-th and writes what the listing needs of each;
 * the listing with "--vertex-known <file>" (one for each share) reads it. A program no file tells of is translated
 * there, as without them, so a missing or cut file only costs time. */
typedef struct VertexInfo { u32 at, ok, outputs, ntables; } VertexInfo;
static VertexInfo *known;   /* (by pack index; at: the index + 1, 0 when no file told of it) */

static int write_vertex_share(Program *prog, u32 total, u32 first, u32 every, const char *path) {
    FILE *f = fopen(path, "wb");
    if (!f) { fprintf(stderr, "cannot write %s\n", path); return 1; }
    fwrite(&total, 4, 1, f);
    for (volatile u32 i = first; i < total; i += every) {
        Program *p = &prog[i];
        if (p->stage != SHADER_VERTEX || p->length <= 0x50) continue;
        if (setjmp(on_fatal)) continue;
        p->size = shader_size(p->bytes, p->length);
        if (p->size <= 0x50 || p->size >= MAX_SIZE) continue;
        ShaderInfo info;
        char *hlsl = translate(p, 0, &info);
        VertexInfo v = {i + 1, hlsl != NULL, hlsl ? info.outputs : 0, hlsl ? info.ntables : 0};
        free(hlsl);
        fwrite(&v, sizeof v, 1, f);
    }
    return fclose(f) != 0;
}

static void read_vertex_share(const char *path, u32 total) {
    FILE *f = fopen(path, "rb");
    u32 of = 0;
    VertexInfo v;
    if (f && fread(&of, 4, 1, f) == 1 && of == total)   /* (of this pack) */
        while (fread(&v, sizeof v, 1, f) == 1)
            if (v.at && v.at <= total) known[v.at - 1] = v;
    if (f) fclose(f);
}

#if defined SPV_PARTS || defined __APPLE__
/* A compute program's group size, from its code (at p, without a header): the game's programs number their threads with
 * ISCADD d = (S2R ctaid.x << n) + S2R tid.x, so their groups are 1 << n threads in one dimension. 0 when a program does not
 * say it like that, reads another dimension's numbers, or has shared memory (whose size its name holds too). */
static int compute_group(const u8 *p, u32 size, u32 local[3]) {
    u8 group[256] = {0}, thread[256] = {0};
    int found = 0;
    for (u32 a = 8; a + 8 <= size; a += 8) {
        if (a / 8 % 4 == 0) continue;   /* (a scheduling word) */
        u64 w;
        memcpy(&w, p + a, 8);
        u32 op = (u32)(w >> 48), d = w & 0xFF, sr = w >> 20 & 0xFF;
        if ((op & 0xFFF8) == 0xF0C8) {   /* S2R */
            if (sr == 0x20 || sr == 0x22 || sr == 0x23 || sr == 0x26 || sr == 0x27) return 0;   /* (tid, tid.yz, ctaid.yz) */
            if (!found) { group[d] = sr == 0x25; thread[d] = sr == 0x21; }
        } else if ((op & 0xFFF8) == 0xEF48 || (op & 0xFFF8) == 0xEF58 || op >> 8 == 0xEC || (op & 0xFF80) == 0xEE00) {
            return 0;   /* (LDS, STS, ATOMS, ATOMS.CAS) */
        } else if (!found && (op & 0xFFFE) == 0x5C18 && group[w >> 8 & 0xFF] && thread[w >> 20 & 0xFF]) {
            local[0] = 1u << (w >> 39 & 31);
            local[1] = local[2] = 1;
            found = 1;
        }
    }
    return found && local[0] <= 1024;
}

/* A compute program's size, group and the hash it is named by (gpu_vk.c's find_shader_new). code: 0x50 zero bytes, then the
 * program's. 0: not a program, or not one whose group its code says. */
static int compute_key(Program *p, u32 length, u64 *program_hash) {
    if (setjmp(on_fatal)) return 0;
    p->size = shader_size(p->bytes, 0x50 + length);
    if (p->size <= 0x50 || !compute_group(p->bytes + 0x50, p->size - 0x50, p->local)) return 0;
    u64 h = shader_program_hash(p->bytes + 0x50, p->size - 0x50);
    h = (h ^ ((u64)p->local[0] | (u64)p->local[1] << 16 | (u64)p->local[2] << 32)) * 1099511628211ull;   /* (no shared memory) */
    *program_hash = h;
    p->hash = shader_cache_hash(h, p->bytes, p->size, SHADER_COMPUTE);
    return 1;
}

/* --compute: each program of the pack, once. */
static int make_compute(const char *file, const char *dir) {
    char why[300], name[64];
#ifndef __APPLE__
    spirv_on = spirv_have_glslang(why, sizeof why);
    if (!spirv_on) { fprintf(stderr, "--compute: %s\n", why); return 3; }
    infos_load(dir);
#else
    (void)why;
#endif
    unsigned long long began = clock_ms();
    FILE *f = fopen(file, "rb");
    if (!f) { fprintf(stderr, "cannot open %s\n", file); return 1; }
    fseek(f, 0, SEEK_END);
    long n = ftell(f);
    fseek(f, 0, SEEK_SET);
    u8 *pack = n >= 12 ? malloc((size_t)n) : NULL;
    if (!pack || fread(pack, 1, (size_t)n, f) != (size_t)n || memcmp(pack, "SAOC", 4)) { fprintf(stderr, "bad pack\n"); return 1; }
    fclose(f);
    u32 nlisted, total, found = 0, there = 0, listed_found = 0, described = 0;
    memcpy(&nlisted, pack + 4, 4);
    memcpy(&total, pack + 8, 4);
    if (nlisted > ((size_t)n - 12) / 8) { fprintf(stderr, "bad pack\n"); return 1; }
    const u8 *listed = pack + 12, *q = listed + 8ull * nlisted, *end = pack + n;
    static u8 code[0x50 + MAX_SIZE];   /* (the translator reads a program behind 0x50 bytes of header: zeros, as the game's) */
    for (u32 i = 0; i < total && end - q >= 8; i++) {
        u32 sure, length;
        memcpy(&sure, q, 4);
        memcpy(&length, q + 4, 4);
        const u8 *bytes = q + 8;
        if (length > (size_t)(end - bytes)) break;
        q = bytes + length;
        if (length > MAX_SIZE) continue;
        memcpy(code + 0x50, bytes, length);
        Program p = {.stage = SHADER_COMPUTE, .bytes = code};
        u64 program_hash;
        if (!compute_key(&p, length, &program_hash)) continue;
        snprintf(name, sizeof name, "cs_%016llx", (unsigned long long)program_hash);
        int in_list = 0;
        for (u32 k = 0; k < nlisted && !in_list; k++) in_list = !memcmp(listed + 8ull * k, &p.hash, 8);
        if ((!sure && !in_list) || !add_key(&seen, p.hash)) continue;
        found++;
        listed_found += in_list;
#ifndef __APPLE__
        if (spirv_to(&p, SHADER_COMPUTE, 0, 0, p.hash, name, dir) != SPV_EXISTING) continue;
        there++;
        int has = !infos_wanted();   /* (its description too: without it the game translates it at its first use, in a match too) */
        for (u32 k = 0; k < ninfos && !has; k++) has = infos[k].ok && infos[k].r.hash == p.hash && infos[k].r.stage == SHADER_COMPUTE;
        ShaderInfo info;
        char *hlsl = has ? NULL : translate_spirv(&p, SHADER_COMPUTE, 0, 0, &info, NULL);
        if (hlsl && !info.ntables) described += info_write(dir, p.hash, 0, &info);
        free(hlsl);
#else
        char path[1200];
        ShaderInfo info;
        shader_cache_file(path, sizeof path, dir, SHADER_COMPUTE, p.hash, 0, 0);
        char *msl = exists(path) ? NULL : translate(&p, 0, &info);
        if (!msl) there += exists(path);
        else if (!info.ntables && compile_to(msl, name, SHADER_COMPUTE, path)) count.spirv++;
        free(msl);
#endif
    }
    printf("compute programs: %u found (%u of the %u the game is known to use), %u there already, %u made in %.1f s%s\n", found, listed_found, nlisted,
           there, count.spirv, (clock_ms() - began) / 1000.0, count.spirv_failed ? "; some could not be made" : "");
    if (described) printf("compute programs: %u descriptions made beside their files\n", described);
    if (count.unwritten) printf("compute programs, not written: %u\n", count.unwritten);
    return 0;
}
#endif

/* --inputs: what each distinct pixel program reads of its vertex program's outputs, this part's. One that cannot be translated is
 * left out: shader_aot.py then makes every key of it. */
static int print_inputs(Program *prog, u32 total) {
    for (volatile u32 i = 0; i < total; i++) {
        Program *p = &prog[i];
        if (p->stage != SHADER_PIXEL || p->length <= 0x50) continue;
        if (setjmp(on_fatal)) continue;
        p->size = shader_size(p->bytes, p->length);
        if (p->size <= 0x50 || p->size >= MAX_SIZE) continue;
        p->hash = shader_cache_hash(shader_program_hash(p->bytes, p->size), p->bytes, p->size, SHADER_PIXEL);
        if (!first_time(p->hash)) continue;
        ShaderInfo info;
        char *hlsl = translate(p, 0xFFFFFFFFu, &info);
        if (hlsl) printf("in %016llx %08x\n", (unsigned long long)p->hash, info.inputs);
        free(hlsl);
    }
    return 0;
}

/* "--sums <list>": a list of pipelines gets each record's sum (runtime/gpu_vk.c WarmRecord: kind, sum, the rest; desc_hash of the rest).
 * tools/shaders/computed.py writes the records and leaves the sums to this. */
static int write_sums(const char *path) {
    FILE *f = fopen(path, "r+b");
    u32 head[8], r[256];
    if (!f || fread(head, 4, 8, f) != 8 || head[2] < 12 || head[2] > sizeof r || head[2] % 4) { fprintf(stderr, "%s is no list of pipelines\n", path); return 1; }
    u32 words = head[2] / 4, n = 0;
    fseek(f, 0, SEEK_END);
    long long left = (ftell(f) - 32) / head[2];
    u32 *all = malloc((size_t)(left ? left : 1) * head[2]);
    fseek(f, 32, SEEK_SET);
    if (!all || fread(all, head[2], (size_t)left, f) != (size_t)left) { fprintf(stderr, "%s cannot be read\n", path); return 1; }
    for (; n < (u32)left; n++) {
        u64 h = 1469598103934665603ull;
        for (u32 i = 2; i < words; i++) h = (h ^ all[n * words + i]) * 0x100000001B3ull;
        all[n * words + 1] = (u32)(h >> 32 ^ h);
    }
    fseek(f, 32, SEEK_SET);
    int bad = fwrite(all, head[2], (size_t)left, f) != (size_t)left;
    if (fclose(f) || bad) { fprintf(stderr, "%s cannot be written\n", path); return 1; }
    return 0;
}
/* "--names <file>" (with --dry): the programs by their number in the pack, for tools/shaders/computed.py: each one's hash, what a vertex
 * program outputs, and 0 for a vertex program, 1 for a pixel program, 2 for one that no record can name (not translated, jump tables). */
static int write_names(const Program *prog, u32 total, const char *path) {
    FILE *f = fopen(path, "wb");
    if (!f) return 1;
    for (u32 i = 0; i < total; i++) {
        const Program *p = &prog[i];
        int vertex = p->stage == SHADER_VERTEX, good = vertex ? p->ok && !p->ntables : p->size > 0x50 && p->hash;
        struct { u64 hash; u32 outputs, kind; } name = {p->hash, vertex ? p->outputs : 0, good ? !vertex : 2};
        fwrite(&name, sizeof name, 1, f);
    }
    return fclose(f) != 0;
}

int main(int argc, char **argv) {
    if (argc == 3 && !strcmp(argv[1], "--sums")) return write_sums(argv[2]);
#ifdef SPV_PARTS
    if (argc == 2 && !strcmp(argv[1], "--spirv-version")) {
        char why[300];
        if (!spirv_have_glslang(why, sizeof why)) { fprintf(stderr, "%s\n", why); return 3; }
        printf("g%u.%08x\n", spv_version(), spirv_glslang_version());
        return 0;
    }
    if (argc == 3 && !strcmp(argv[2], "--infos-names")) return print_infos(argv[1]);
#endif
#if defined SPV_PARTS || defined __APPLE__
    if (argc == 4 && !strcmp(argv[3], "--compute")) return make_compute(argv[1], argv[2]);
#endif
    if (argc < 3) { fprintf(stderr, "usage: shaderaot <pack> <cache dir> [<part> <parts>] [--dry] [--keys <file>] [--serve] [--spirv]\n"); return 2; }
    const char *dir = argv[2];
    int dry = 0, serve = 0, positional = 0, spirv = 0, inputs = 0;
    const char *names = NULL, *share = NULL, **shares = calloc((size_t)argc, sizeof *shares);
    u32 share_first = 0, share_every = 1, nshares = 0;
    part = 0;
    parts = 1;
    for (int a = 3; a < argc; a++) {
        if (!strcmp(argv[a], "--dry")) dry = 1;
        else if (!strcmp(argv[a], "--serve")) serve = 1;
        else if (!strcmp(argv[a], "--inputs")) inputs = 1;
        else if (!strcmp(argv[a], "--vertex-share") && a + 3 < argc) {
            share_first = (u32)atoi(argv[a + 1]);
            share_every = (u32)atoi(argv[a + 2]);
            share = argv[a + 3];
            a += 3;
            if (!share_every) { fprintf(stderr, "bad share\n"); return 2; }
        }
        else if (!strcmp(argv[a], "--vertex-known") && a + 1 < argc) shares[nshares++] = argv[++a];
        else if (!strcmp(argv[a], "--names") && a + 1 < argc) names = argv[++a];
        else if (!strcmp(argv[a], "--spirv")) spirv = 1;
        else if (!strcmp(argv[a], "--spirv-only")) spirv = spirv_only = 1;
        else if (!strcmp(argv[a], "--infos-only")) { spirv = spirv_only = 1; infos_mode = INFOS_ONLY; }
        else if (!strcmp(argv[a], "--infos-check")) { spirv = spirv_only = 1; infos_mode = INFOS_CHECK; }
        else if (argv[a][0] != '-' && positional < 2) {   /* <part> <parts> */
            if (positional++ == 0) part = (u32)atoi(argv[a]); else parts = (u32)atoi(argv[a]);
        }
        else if (!strcmp(argv[a], "--keys") && a + 1 < argc) {
            FILE *k = fopen(argv[++a], "r");
            char kind[4];
            unsigned long long hash;
            unsigned mask = 0;
            char line[128];
            while (k && fgets(line, sizeof line, k)) {
                int n = sscanf(line, "%3s %llx %x", kind, &hash, &mask);
                if (n >= 2 && !strcmp(kind, "vs")) add_key(&only, hash * 3);
                else if (n == 3 && !strcmp(kind, "ps")) add_key(&only, hash * 5 ^ mask);
            }
            if (k) fclose(k);
            if (!only.slot) add_key(&only, 0);   /* (an empty list: nothing) */
        }
        else { fprintf(stderr, "unknown argument %s\n", argv[a]); return 2; }
    }
    if (!parts || part >= parts) { fprintf(stderr, "bad part %u of %u\n", part, parts); return 2; }
#ifdef SPV_PARTS
    if (spirv && !dry) {
        char why[300];
        spirv_on = spirv_have_glslang(why, sizeof why);
        if (!spirv_on) fprintf(stderr, "--spirv: %s: no SPIR-V is made\n", why);
    }
#else
    if (spirv) fprintf(stderr, "--spirv: glslang's library is made for Windows only: no SPIR-V is made\n");
#endif
    FILE *f = fopen(argv[1], "rb");
    if (!f) { fprintf(stderr, "cannot open %s\n", argv[1]); return 1; }
    _fseeki64(f, 0, SEEK_END);
    long long n = _ftelli64(f);
    _fseeki64(f, 0, SEEK_SET);
    u8 *pack = malloc((size_t)n);
    if (!pack || fread(pack, 1, (size_t)n, f) != (size_t)n || memcmp(pack, "SAOT", 4)) { fprintf(stderr, "bad pack\n"); return 1; }
    fclose(f);
    u32 total;
    memcpy(&total, pack + 4, 4);
    Program *prog = calloc(total, sizeof *prog);
    const u8 *q = pack + 8;
    for (u32 i = 0; i < total; i++) {
        u32 w[3];
        memcpy(w, q, 12);
        prog[i].stage = w[0] ? SHADER_PIXEL : SHADER_VERTEX;
        prog[i].length = w[1];
        prog[i].npairs = w[2];
        prog[i].pairs = (const u32 *)(q + 12);
        prog[i].bytes = q + 12 + 4ull * w[2];
        q = prog[i].bytes + w[1];
    }
    ShaderInfo info;
    char path[1200], name[64];
    if (serve) return serve_keys(prog, total, dir);
    if (inputs) return print_inputs(prog, total);
    if (share) return write_vertex_share(prog, total, share_first, share_every, share);
    known = calloc(total ? total : 1, sizeof *known);
    for (u32 s = 0; s < nshares; s++) read_vertex_share(shares[s], total);
    /* every vertex program: its key and outputs (what the pixel programs paired with it read);
       which of them are this part's to compile */
    for (u32 i = 0; i < total; i++) {
        Program *p = &prog[i];
        if (p->stage != SHADER_VERTEX || p->length <= 0x50) continue;
        if (setjmp(on_fatal)) { count.translate_failed += part == 0; continue; }   /* (every part translates them: counted once) */
        p->size = shader_size(p->bytes, p->length);
        if (p->size <= 0x50 || p->size >= MAX_SIZE) continue;   /* (no end found: not a program) */
        p->hash = shader_cache_hash(shader_program_hash(p->bytes, p->size), p->bytes, p->size, SHADER_VERTEX);
        if (known[i].at) {
            if (!known[i].ok) { count.translate_failed += part == 0; continue; }
            info.outputs = known[i].outputs;
            info.ntables = known[i].ntables;
        } else {
            char *hlsl = translate(p, 0, &info);
            if (!hlsl) { count.translate_failed += part == 0; continue; }
            free(hlsl);
        }
        p->ok = 1;
        p->outputs = info.outputs;
        p->ntables = info.ntables;
        p->mine = first_time(p->hash * 3);
        progress_of += p->mine;
    }
    /* the pixel programs' keys, this part's counted: one per distinct output mask of their vertex
       programs (or, with none, what the program reads) */
    for (u32 i = 0; i < total; i++) {
        Program *p = &prog[i];
        if (p->stage != SHADER_PIXEL || p->length <= 0x50) continue;
        if (setjmp(on_fatal)) { count.translate_failed += part == 0; continue; }
        p->size = shader_size(p->bytes, p->length);
        if (p->size <= 0x50 || p->size >= MAX_SIZE) continue;   /* (no end found: not a program) */
        p->hash = shader_cache_hash(shader_program_hash(p->bytes, p->size), p->bytes, p->size, SHADER_PIXEL);
        p->nmasks = pixel_masks(p, prog, total);
        if (!p->nmasks) {   /* no vertex program known: what it reads */
            char *probe = translate(p, 0xFFFFFFFFu, &info);
            if (!probe) { count.translate_failed += ours(p->hash); p->size = 0; continue; }
            free(probe);
            p->masks[p->nmasks++] = info.inputs;
        }
        for (u32 m = 0; m < p->nmasks; m++) progress_of += to_count(p->hash * 5 ^ p->masks[m]);
    }
    if (names && write_names(prog, total, names)) fprintf(stderr, "%s cannot be written\n", names);
    fprintf(stderr, "progress 0 %u\n", progress_of);   /* (the total, before the first compile) */
    fflush(stderr);
    /* this part's keys, in the pack's order: vertex and pixel ones come mixed, so the pace stays
       even and the time left holds from the start. A pixel program: once per mask. */
    for (u32 i = 0; i < total; i++) {
        Program *p = &prog[i];
        if (p->stage == SHADER_VERTEX && p->mine) {
            progress();
            count.keys++;
            snprintf(name, sizeof name, "vs_%016llx", (unsigned long long)p->hash);
            shader_cache_file(path, sizeof path, dir, SHADER_VERTEX, p->hash, 0, 0);
            if (dry) { printf("vs %016llx %u\n", (unsigned long long)p->hash, p->size); continue; }
            if (p->ntables) { count.tables++; continue; }
            int made = 1;
            if (exists(path)) made = 0;
            else {
                char *hlsl = translate(p, 0, &info);
                if (!hlsl) { count.translate_failed++; continue; }
                int ok = compile_to(hlsl, name, SHADER_VERTEX, path);
                free(hlsl);
                if (!ok) continue;
            }
            if (spirv_to(p, SHADER_VERTEX, 0, 0, p->hash, name, dir) <= SPV_EXISTING && !made) count.existing++;
            continue;
        }
        if (p->stage != SHADER_PIXEL || p->size <= 0x50) continue;
        for (u32 m = 0; m < p->nmasks; m++) {
            if (!first_time(p->hash * 5 ^ p->masks[m])) continue;
            progress();
            count.keys++;
            snprintf(name, sizeof name, "ps_%016llx", (unsigned long long)p->hash);
            shader_cache_file(path, sizeof path, dir, SHADER_PIXEL, p->hash, p->masks[m], 0);
            if (dry) { printf("ps %016llx %08x %u\n", (unsigned long long)p->hash, p->masks[m], p->size); continue; }
            int made = 1;
            if (exists(path)) made = 0;
            else {
                char *hlsl = translate(p, p->masks[m], &info);
                if (!hlsl) { count.translate_failed++; continue; }
                int ok = info.ntables ? (count.tables++, 0) : compile_to(hlsl, name, SHADER_PIXEL, path);
                free(hlsl);
                if (!ok) continue;
            }
            if (spirv_to(p, SHADER_PIXEL, p->masks[m], 0, p->hash, name, dir) <= SPV_EXISTING && !made) count.existing++;
        }
    }
    fprintf(stderr, "progress %u %u\n", progress_done, progress_of);
    if (spirv_on) fprintf(stderr, "spirv: %u made, %u failures\n", count.spirv, count.spirv_failed);
    fprintf(stderr, "part %u/%u: %u keys; %u compiled, %u already cached, %u with jump tables (left out), %u fxc failures, %u not translated\n",
            part, parts, count.keys, count.compiled, count.existing, count.tables, count.failed, count.translate_failed);
    return 0;
}
