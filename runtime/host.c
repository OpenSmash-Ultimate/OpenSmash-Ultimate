/* Loader and dispatcher for the recompiled game: the console's dynamic linker, natively.
 *
 * Maps each recompiled module's image at its guest address, resolves symbols across the
 * modules in load order (plus native replacements), and then starts the process the way the
 * console does - by calling the SDK's nn::init::Start, which initialises the C library and
 * OS layer, runs the game's nninitStartup, asks the linker to run every module's static
 * constructors, and finally calls the game's nnMain.
 *
 * Usage: ssbu <directory with *.reloc.bin images> [--trace]
 * Built with the game's modules in a library of their own (tools/game_dll.py, runtime/game_dll.h),
 * also: ssbu --game-library, which loads and checks that library and stops (0: it can be used). */
#define _CRT_SECURE_NO_WARNINGS
#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>

#include "host.h"
char rt_romfs_warning[320];   /* (hle_fs.c fills it: unconfirmed game data, for crash reports) */   /* (every platform) */
#include "clock.h"
#include "cpu_count.h"
#include "display.h"
#include "hookable.h"
#include "host_open.h"
#include "input_seq.h"
#include "settings.h"
/* rt_cpu_needs: what this file was compiled for, which cpu_check.c checks the processor for first */
#define RT_CPU_DEFINE_NEEDS
#include "cpu_check.h"
#include "upper_halves.h"
#ifdef _WIN32
#include <dbghelp.h>
#include <signal.h>
#else
#include <fcntl.h>
#include <sys/stat.h>
#include <unistd.h>
#endif

#ifdef SSBU_GAME_DLL
/* The game's modules are in a library of their own (runtime/game_dll.h), which game_open loads at
 * start: the boot modules' tables are copied here, where the rest of the runtime finds them
 * (net_relay.c reads main's build id), and the NROs' list is the library's. */
#include "game_dll.h"
RtModule rt_module_main, rt_module_subsdk0, rt_module_sdk;
static const RtModule *const *game_nros;
static u32 game_nro_count;
#define rt_nro_modules game_nros
#define rt_nro_count game_nro_count
#endif
/* Told the faulting host module's file name (no folder) when the process crashes, before the report: gpu_vk.c's warm start
 * notes a crash inside the graphics driver's shader compiler (#430). Called from the report's thread; NULL: nobody. */
void (*rt_crash_module_hook)(const char *module);
#define BOOT_MODULES 3
#define MAX_MODULES 1024
/* Loaded modules in load (and symbol search) order: the three the process starts with, then
 * the NROs the game loads through nn::ro. */
static const RtModule *modules[MAX_MODULES] = {&rt_module_main, &rt_module_subsdk0, &rt_module_sdk};
static u32 module_count = BOOT_MODULES;
static GuestFn **code[MAX_MODULES];               /* per module, indexed by (address - base) / 4 */

/* Dispatch: which module covers each 16 MB of the module area (module index + 1). */
#define SLOT_BASE 0x7000000000ull
#define SLOT_SHIFT 24
#define SLOT_COUNT 1024
static u16 slot_module[SLOT_COUNT];
/* Script modules without an NRO (hle_fighter_registry.c: a new fighter's lua2cpp_<name>): an address
 * range of their own whose functions are a donor module's, or a fighter library's, by offset. Their
 * dispatch slots hold CLONE_FLAG | (index + 1); they are not loaded modules (nn::ro's lists, symbols). */
#define CLONE_FLAG 0x8000u
#define MAX_CLONES 32
static struct Clone { char name[64]; u64 base, image_size, text_size; GuestFn **code, **odd; } clones[MAX_CLONES];
static u32 clone_count;
static struct Native { GuestFn *fn; const char *name; } natives[8192];
static u32 native_count;
static __declspec(thread) u32 last_native;        /* which native slot the current thread just looked up */
static const char *phase = "start-up";
int rt_trace;
static int status_every;   /* seconds between thread dumps, 0 for none */
extern u64 gpu_stat_batches, gpu_stat_lists, gpu_stat_draws, gpu_stat_dispatches, gfx_stat_dispatched, gfx_stat_residents, gfx_stat_residents_retired, gfx_stat_clears, gfx_stat_drawn, gfx_stat_skipped,
    gfx_stat_shaders, gfx_stat_shader_failures, gfx_stat_textures, gfx_stat_unpacked, gfx_stat_watch_us, gfx_skip_shader, gfx_skip_topology,
    gfx_skip_target, gfx_stat_unmap_dropped;
u64 present_frames(void);
void movie_test_start(void);   /* (hle_movie_skip.c) SSBU_SKIP_MOVIES, SSBU_SEQ's mark movie */
void test_fight_start(void);   /* (hle_fight_test.c) SSBU_FIGHT_HASH, SSBU_DETERMINISTIC, SSBU_DEBUG_MATCH... */
void gfx_report_compiles(void (*line)(const char *text));
void gfx_status_lines(void);
int gfx_warm_shaders_main(const char *dir, const char *arg);   /* (gpu_d3d11.c, macos/gpu_metal_ready.h: ssbu --warm-shaders) */
const char *rt_data_dir;
/* This thread is reading another thread's stack (debug_profile.c): a fault there is expected and
 * handled where it happens, not a crash. */
__declspec(thread) int rt_probing;

/* ---- diagnostics ----------------------------------------------------------------- */
static struct HostFn { u64 host, guest; } *by_host;   /* guest == 0 marks runtime code */
static u32 by_host_count;

static int by_host_cmp(const void *a, const void *b) {
    u64 x = ((const struct HostFn *)a)->host, y = ((const struct HostFn *)b)->host;
    return x < y ? -1 : x > y;
}

const char *rt_describe(u64 addr, char *buf, size_t n) {
    for (u32 m = 0; m < module_count; m++)
        if (addr - modules[m]->base < modules[m]->image_size) {
            snprintf(buf, n, "%s+%#llx", modules[m]->name, addr - modules[m]->base);
            return buf;
        }
    for (u32 i = 0; i < clone_count; i++)
        if (addr - clones[i].base < clones[i].image_size) {
            snprintf(buf, n, "%s+%#llx", clones[i].name, addr - clones[i].base);
            return buf;
        }
    if (addr - NATIVE_BASE < (u64)__atomic_load_n(&native_count, __ATOMIC_ACQUIRE) * 16) snprintf(buf, n, "native:%s", natives[(addr - NATIVE_BASE) >> 4].name);
    else snprintf(buf, n, "%#llx", addr);
    return buf;
}

/* The module whose code (text) holds addr, and the offset there: NULL if none. */
const char *rt_code_offset(u64 addr, u64 *off) {
    for (u32 m = 0; m < module_count; m++)
        if (addr - modules[m]->base < modules[m]->text_size) { *off = addr - modules[m]->base; return modules[m]->name; }
    return NULL;
}

/* Guest function containing a host code address, or 0 for runtime code. */
static u64 guest_of(u64 pc) {
    u32 lo = 0, hi = by_host_count;
    while (lo < hi) {
        u32 mid = (lo + hi) / 2;
        if (by_host[mid].host <= pc) lo = mid + 1; else hi = mid;
    }
    return lo && pc - by_host[lo - 1].host <= (4u << 20) ? by_host[lo - 1].guest : 0;
}

/* A backtrace frame's guest function. A frame is a return address, looked up as its call (ra - 1),
 * unless it is a faulting or stopped context's own pc (is_pc). Looked up as it is, a return address
 * is the next function's first instruction when the call was the caller's last (to abort, rt_trap,
 * rt_fatal, a C++ terminate: noreturn), and names that function instead. */
static u64 guest_of_frame(u64 frame, int is_pc) { return guest_of(is_pc ? frame : frame - 1); }

/* A host code address in recompiled code, as the guest function's place ("main+0x1234"); NULL
 * for any other code (debug_profile.c's thread dumps). */
const char *rt_describe_host(u64 pc, char *buf, size_t n) {
    u64 guest = by_host ? guest_of(pc) : 0;
    return guest ? rt_describe(guest, buf, n) : NULL;
}

/* ---- reports: to the log, and for a crash or a stop also to reports\<kind>_<time>.txt ------ */
#ifdef _WIN32
static HANDLE report_file = INVALID_HANDLE_VALUE;
#else
static int report_fd = -1;   /* (Linux: a plain descriptor, so that writing a crash report allocates nothing) */
#endif

/* (no heap: a crash may have happened inside the allocator) */
static void out(const char *fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    int n = vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n < 0) return;
    if (n >= (int)sizeof buf) n = sizeof buf - 1;
    fputs(buf, stderr);
#ifdef _WIN32
    DWORD written;
    if (report_file != INVALID_HANDLE_VALUE) WriteFile(report_file, buf, (DWORD)n, &written, NULL);
#else
    if (report_fd >= 0 && write(report_fd, buf, (size_t)n) < 0) report_fd = -1;
#endif
}
static void out_line(const char *text) { out("%s", text); }

/* reports\<kind>_<date>_<time>.<ext>, in the current directory (the port root, where every
 * launcher starts the game) */
void rt_report_path(char *path, size_t n, const char *kind, const char *ext) {
    SYSTEMTIME st;
    GetLocalTime(&st);
    CreateDirectoryA("reports", NULL);
#ifdef _WIN32
    snprintf(path, n, "reports\\%s_%04u%02u%02u_%02u%02u%02u.%s", kind, st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond, ext);
#else
    snprintf(path, n, "reports/%s_%04u%02u%02u_%02u%02u%02u.%s", kind, st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond, ext);
#endif
}

static void report_open(const char *kind, char *path, size_t n) {
    rt_report_path(path, n, kind, "txt");
#ifdef _WIN32
    report_file = CreateFileA(path, GENERIC_WRITE, FILE_SHARE_READ, NULL, CREATE_ALWAYS, 0, NULL);
#else
    report_fd = open(path, O_WRONLY | O_CREAT | O_TRUNC | O_CLOEXEC, 0644);
#endif
}

const char *rt_build_commit(void);   /* hle_build_commit.c: the commit the build wrote into this program, or NULL */
void rt_build_commit_boot(void);

/* The report's last lines (the build's commit, where it is), and closed. */
static void report_close(const char *path) {
    const char *commit = rt_build_commit();
#ifdef _WIN32
    if (report_file == INVALID_HANDLE_VALUE) return;
    if (commit) out("build commit: %s\n", commit);
    out("report: %s\n", path);
    CloseHandle(report_file);
    report_file = INVALID_HANDLE_VALUE;
#else
    if (report_fd < 0) return;
    if (commit) out("build commit: %s\n", commit);
    out("report: %s\n", path);
    close(report_fd);
    report_fd = -1;
#endif
}

#ifdef _WIN32
/* ---- minidumps, written by a second process (this exe with --write-dump): a process dumping
 * itself can deadlock on a lock one of its suspended threads holds. The request goes through a
 * helper thread started with the process, so a faulting thread with no stack left needs none.
 * SSBU_MINIDUMP=0: none; =full: all memory (the guest's too: several GB). */
static struct { HANDLE request, done; char path[MAX_PATH]; DWORD tid; EXCEPTION_POINTERS *e; volatile LONG ok, busy; } dumper;

static DWORD WINAPI dump_helper(void *unused) {
    (void)unused;
    SetThreadDescription(GetCurrentThread(), L"minidump helper");
    for (;;) {
        WaitForSingleObject(dumper.request, INFINITE);
        wchar_t exe[MAX_PATH], cmd[2 * MAX_PATH + 160];
        GetModuleFileNameW(NULL, exe, MAX_PATH);
        _snwprintf(cmd, sizeof cmd / sizeof *cmd, L"\"%ls\" --write-dump %lu %lu %llx \"%hs\"", exe, GetCurrentProcessId(), dumper.tid,
                   (unsigned long long)(uintptr_t)dumper.e, dumper.path);
        STARTUPINFOW si = {sizeof si};
        PROCESS_INFORMATION pi;
        DWORD code = 1;
        if (CreateProcessW(exe, cmd, NULL, NULL, FALSE, CREATE_NO_WINDOW, NULL, NULL, &si, &pi)) {
            if (WaitForSingleObject(pi.hProcess, 120000) == WAIT_OBJECT_0) GetExitCodeProcess(pi.hProcess, &code);
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
        }
        InterlockedExchange(&dumper.ok, code == 0);
        SetEvent(dumper.done);
    }
}

/* A minidump of this process at path (with thread tid's exception, if e); 1 when written. */
int rt_write_dump(const char *path, DWORD tid, EXCEPTION_POINTERS *e, DWORD wait_ms) {
    if (!dumper.request || InterlockedExchange(&dumper.busy, 1)) return 0;
    snprintf(dumper.path, sizeof dumper.path, "%s", path);
    dumper.tid = tid;
    dumper.e = e;
    ResetEvent(dumper.done);
    SetEvent(dumper.request);
    int ok = WaitForSingleObject(dumper.done, wait_ms) == WAIT_OBJECT_0 && dumper.ok;
    InterlockedExchange(&dumper.busy, 0);
    return ok;
}

static void dump_helper_start(void) {
    const char *m = getenv("SSBU_MINIDUMP");
    if (m && !strcmp(m, "0")) return;
    dumper.request = CreateEventW(NULL, FALSE, FALSE, NULL);
    dumper.done = CreateEventW(NULL, TRUE, FALSE, NULL);
    CloseHandle(CreateThread(NULL, 0, dump_helper, NULL, 0, NULL));
}

/* The second process: ssbu --write-dump <pid> <thread id> <exception pointers, hex> <file> */
static int write_dump_main(char **argv) {
    DWORD pid = strtoul(argv[2], NULL, 10), tid = strtoul(argv[3], NULL, 10);
    unsigned long long ptrs = strtoull(argv[4], NULL, 16);
    HANDLE proc = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ | PROCESS_DUP_HANDLE, FALSE, pid);
    HMODULE dbghelp = LoadLibraryExW(L"dbghelp.dll", NULL, LOAD_LIBRARY_SEARCH_SYSTEM32);
    BOOL (WINAPI *write)(HANDLE, DWORD, HANDLE, MINIDUMP_TYPE, PMINIDUMP_EXCEPTION_INFORMATION, PMINIDUMP_USER_STREAM_INFORMATION,
                         PMINIDUMP_CALLBACK_INFORMATION) =
        dbghelp ? (BOOL (WINAPI *)(HANDLE, DWORD, HANDLE, MINIDUMP_TYPE, PMINIDUMP_EXCEPTION_INFORMATION, PMINIDUMP_USER_STREAM_INFORMATION,
                                   PMINIDUMP_CALLBACK_INFORMATION))(void *)GetProcAddress(dbghelp, "MiniDumpWriteDump") : NULL;
    if (!proc || !write) return 2;
    HANDLE f = CreateFileA(argv[5], GENERIC_WRITE, 0, NULL, CREATE_ALWAYS, 0, NULL);
    if (f == INVALID_HANDLE_VALUE) return 3;
    const char *m = getenv("SSBU_MINIDUMP");
    MINIDUMP_TYPE type = m && !_stricmp(m, "full")
                             ? (MINIDUMP_TYPE)(MiniDumpWithFullMemory | MiniDumpWithHandleData | MiniDumpWithThreadInfo | MiniDumpWithUnloadedModules)
                             : (MINIDUMP_TYPE)(MiniDumpWithThreadInfo | MiniDumpWithUnloadedModules | MiniDumpWithIndirectlyReferencedMemory);
    MINIDUMP_EXCEPTION_INFORMATION mei = {tid, (PEXCEPTION_POINTERS)(uintptr_t)ptrs, TRUE};
    BOOL ok = write(proc, pid, f, type, ptrs ? &mei : NULL, NULL, NULL);
    CloseHandle(f);
    if (!ok) DeleteFileA(argv[5]);
    return ok ? 0 : 4;
}
#else
/* Linux: no minidumps. A crash or freeze report is text only; the system's core dump, where it
 * keeps them (ulimit -c, systemd-coredump), has the rest. */
int rt_write_dump(const char *path, DWORD tid, EXCEPTION_POINTERS *e, DWORD wait_ms) {
    (void)path; (void)tid; (void)e; (void)wait_ms;
    return 0;
}
#endif

/* (from_pc: frames[0] is the faulting context's pc; every other frame is a return address) */
static void print_frames(void **frames, int n, int from_pc) {
    char name[96];
    out("guest backtrace (innermost first):\n");
    for (int i = 0, shown = 0; i < n && shown < 28; i++) {
        u64 guest = guest_of_frame((u64)frames[i], i == 0 && from_pc);
        if (!guest) {   /* runtime code: its offset in the executable (see the linker map) */
            static u64 image;
            if (!image) image = (u64)GetModuleHandleW(NULL);
            if (rt_trace || getenv("SSBU_HOST_FRAMES")) out("  [host +%#llx]\n", (u64)frames[i] - image);
            continue;
        }
        out("  %s\n", rt_describe(guest, name, sizeof name));
        shown++;
    }
}

#include "crash_blame.h"   /* (plugin_module: SSBU_CRASH_BLAME, below) */
u64 rt_module_named(const char *name, u64 *image_size, u64 *text_size);
static const char *loaded_copy(const char *plugin) {   /* (known_crash: the plugin, or a copy of it - plugin_, plugin__ ...) */
    static char name[80];
    for (int k = 0; k <= 4; k++) {
        snprintf(name, sizeof name, "%s%.*s", plugin, k, "____");
        if (rt_module_named(name, NULL, NULL)) return name;
    }
    return NULL;
}

/* After the crash report's first line: the plugin its innermost guest frames are in, when one of the first two is a
 * plugin's - " - in plugin X (X+0x...)" when the fault is in its code, " - in code called from plugin X (...)" when it
 * called the code that faulted (the game's or the runtime's). Field reports of 0.5.1-0.5.3 had a mod's plugin there
 * (its own code, or the game's called from it with what it passed) in about one crash in five; the launcher reads it
 * (OpenSmash.Core CrashBlame.cs) and suggests turning that mod off. Only the innermost two: a plugin deeper down is
 * on almost every stack of a modded game (Smashline runs the fighters' scripts) and says nothing.
 * Before those, a known crash (crash_blame.h known_crash, SSBU_CRASH_BLAME_KNOWN=0: not looked for): a null read in the
 * game's code seen only with one plugin loaded (the CSK Collection's, 0.5.4's most common crash) ends the line
 * " - with plugin X (a known crash with it loaded: main+0x...)". near_null: the fault is a read below 0x1000. */
static void crash_blame(void **frames, int n, int from_pc, int near_null) {
    const char *e = getenv("SSBU_CRASH_BLAME");
    if (e && e[0] == '0') return;
    char name[96];
    const char *k = getenv("SSBU_CRASH_BLAME_KNOWN");
    if (near_null && !(k && k[0] == '0')) {
        char described[KNOWN_DEPTH][96];
        const char *list[KNOWN_DEPTH];
        int nd = 0;
        for (int i = 0; i < n && nd < KNOWN_DEPTH; i++) {
            u64 guest = guest_of_frame((u64)frames[i], i == 0 && from_pc);
            if (guest) list[nd] = rt_describe(guest, described[nd], sizeof described[nd]), nd++;
        }
        const char *module = NULL, *frame = NULL;
        if (known_crash(list, nd, 1, loaded_copy, &module, &frame)) {
            out(" - with plugin %s (a known crash with it loaded: %s)", module, frame);
            return;
        }
    }
    for (int i = 0, seen = 0; i < n && seen < 2; i++) {
        u64 guest = guest_of_frame((u64)frames[i], i == 0 && from_pc);
        if (!guest) continue;
        const char *d = rt_describe(guest, name, sizeof name), *plus = strchr(d, '+');
        if (plus && plugin_module(d, (size_t)(plus - d))) {
            out(" - %s plugin %.*s (%s)", i == 0 && from_pc ? "in" : "in code called from", (int)(plus - d), d, d);
            {   /* (hle_skyline.c, SSBU_PLUGIN_VERSION_WARN: one of its function hooks was at a 13.0.4 address) */
                int skyline_plugin_built_for_1304(const char *name, size_t n);
                if (skyline_plugin_built_for_1304(d, (size_t)(plus - d))) out(", built for game 13.0.4");
            }
            return;
        }
        seen++;
    }
}

void rt_backtrace(void) {
    void *frames[62];
    print_frames(frames, CaptureStackBackTrace(1, 62, frames, NULL), 0);
}

#ifdef _WIN32
/* Unwind a host context, collecting return addresses. A stack word that cannot be read ends the walk, and the frames
 * found so far are the answer (as debug_profile.c's walk). It happens on a sound stack too: a thread stopped between a
 * function's last pops and its ret, where the compiler put a vzeroupper: Windows does not take that for a function's
 * end, undoes the whole frame a second time and reads past the stack's top (a 0.6.4-rc.4 report: the [status] lines,
 * in the middle of a fight). Guarded here, not by the caller: the walked thread is stopped meanwhile. */
static int unwind(CONTEXT ctx, void **frames, int max) {
    volatile int n = 0;
    int was = rt_probing;
    rt_probing = 1;
    __try {
        while (n < max && ctx.Rip) {
            frames[n++] = (void *)ctx.Rip;
            DWORD64 image;
            PRUNTIME_FUNCTION fn = RtlLookupFunctionEntry(ctx.Rip, &image, NULL);
            if (!fn) {   /* a leaf function: no unwind data, the return address is on top of the stack */
                if (!ctx.Rsp || IsBadReadPtr((void *)ctx.Rsp, 8)) break;
                ctx.Rip = *(DWORD64 *)ctx.Rsp;
                ctx.Rsp += 8;
                continue;
            }
            void *handler_data;
            DWORD64 establisher;
            RtlVirtualUnwind(UNW_FLAG_NHANDLER, image, ctx.Rip, fn, &ctx, &handler_data, &establisher, NULL);
        }
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
    rt_probing = was;
    return n;
}

/* SSBU_DEBUG_CAMERA_HUNT (ultrawide research): at frame ends, every 10 s, the heap and the
 * alias area are searched for perspective matrices of the game's 16:9 shape (the y scale 16/9 of
 * the x scale, no rotation terms, -1 or 1 in w), logged, and their pages made read-only for 2 s:
 * each game function that writes one is logged once with its callers, then the write goes on
 * (the page opened for one instruction, single-stepped, and closed again). Which code builds the
 * camera's projection, so its shape can be widened where the game makes it.
 * ponytail: page-protection tracer, one thread's write at a time; research only */
#define HUNT_MAX 16
static struct { u64 at; u8 *page; DWORD old; int armed; } hunt[HUNT_MAX];
static int nhunt;
static u64 hunt_until;
static volatile LONG hunt_logged;
static __declspec(thread) u8 *hunt_rearm;
static u64 hunt_seen[64];
static int nseen;

static volatile LONG64 hunt_wanted[HUNT_MAX];   /* (from the renderer's thread: gpu_d3d11.c cam_hunt_cb) */
static volatile LONG hunt_nwanted;
void camera_hunt_watch(u64 guest) {
    LONG k = InterlockedIncrement(&hunt_nwanted) - 1;
    if (k < HUNT_MAX) InterlockedExchange64(&hunt_wanted[k], (LONG64)guest);
}

/* (the game's thread, at frame ends: what to watch for 2 s - the renderer's camera matrices) */
static void hunt_scan(Cpu *c, const u64 args[8], void *ctx) {
    (void)c; (void)args; (void)ctx;
    static u64 last;
    if (rt_now_ns() - last < 3000000000ull) return;
    last = rt_now_ns();
    for (int i = 0; i < nhunt; i++)
        if (hunt[i].armed) { DWORD o; hunt[i].armed = 0; VirtualProtect(hunt[i].page, 4096, hunt[i].old, &o); }
    nhunt = 0;
    LONG n = InterlockedExchange(&hunt_nwanted, 0);
    if (n > HUNT_MAX) n = HUNT_MAX;
    for (LONG k = 0; k < n; k++) {
        u64 g = (u64)hunt_wanted[k];
        u8 *page = (u8 *)((uintptr_t)G2H(g) & ~(uintptr_t)4095);
        int dup = 0;
        for (int i = 0; i < nhunt; i++) dup |= hunt[i].page == page;
        if (!dup) { hunt[nhunt].at = g; hunt[nhunt].page = page; nhunt++; }
    }
    if (!nhunt) { fflush(stdout); return; }
    printf("[hunt] watching %d pages for 2 s\n", nhunt);
    fflush(stdout);
    hunt_until = rt_now_ns() + 2000000000ull;
    for (int i = 0; i < nhunt; i++) hunt[i].armed = VirtualProtect(hunt[i].page, 4096, PAGE_READONLY, &hunt[i].old) != 0;
}

#else
void camera_hunt_watch(u64 guest) { (void)guest; }   /* (SSBU_DEBUG_CAMERA_HUNT: Windows only, a research tool) */
#endif

/* ---- ultrawide (docs/ULTRAWIDE.md): the views and the HUD for a picture wider than 16:9, on Windows and
 * Linux (macOS is held at 16:9: display_shape_locked) ---------------------------------------------- */
#ifndef __APPLE__
#include <math.h>
#include "frame_hooks.h"
#include "select_screens.h"

/* SSBU_DEBUG_CAM_TRACE=<n> (research): every n fight frames, both cameras on one line, to see how the 16:9
 * camera behaves (docs/ULTRAWIDE.md). The fight frame is SSBU_FIGHT_HASH's (hle_fight_test.c), so its
 * lines - the fighters' positions - join on it; it counts only with SSBU_FIGHT_HASH (or
 * SSBU_DETERMINISTIC) set. Render camera: position (its inverse view, +0x280), field of view (+0x15c),
 * width (+0x164). Game camera manager M (main+0x52b8f00): the stage's camera range (+0xc20: left,
 * right, top, bottom), the blast zones (+0xc30), the visible range's centre (+0xeb0) and half height
 * (+0xf38 x +0xf68), its width / height (+0xf58). */
long long fight_test_frame0(void);   /* (hle_fight_test.c) */
static int wide_style_stage(void);   /* (below) */
static void cam_trace(Cpu *c, const u64 args[8], void *ctx) {
    (void)c; (void)args; (void)ctx;
    static long long last = -1;
    static int every = -1;
    if (every < 0) { every = atoi(getenv("SSBU_DEBUG_CAM_TRACE")); if (every < 1) every = 10; }
    long long f = fight_test_frame0();
    if (f <= 0 || f == last || f % every) return;
    last = f;
    u64 a = *P(u64, 0x7105337ce8ull), m = *P(u64, 0x71052b8f00ull);
    if (!a || !(a = *P(u64, a + 0x490)) || !m || !(m = *P(u64, m))) return;
    u64 cam = *P(u64, a + 0xd8) ? *P(u64, a + 0xe0) : 0x7105334060ull;
    const float *pos = P(float, cam + 0x280), *rg = P(float, m + 0xc20), *dz = P(float, m + 0xc30), *vc = P(float, m + 0xeb0);
    printf("[camtrace] F %lld | render pos %.2f %.2f %.2f fov %.2f width %.0f | range %.1f %.1f %.1f %.1f | dead %.1f %.1f %.1f %.1f"
           " | visible centre %.2f %.2f half-height %.2f aspect %.4f\n",
           f, pos[0], pos[1], pos[2], *P(float, cam + 0x15c), *P(float, cam + 0x164), rg[0], rg[1], rg[2], rg[3], dz[0], dz[1], dz[2], dz[3],
           vc[0], vc[1], *P(float, m + 0xf38) * *P(float, m + 0xf68), *P(float, m + 0xf58));
    {   /* (the views: the offset the picture's camera has from the game's, and its zoom) */
        extern float wide_now_x, wide_now_y, wide_now_z;
        extern volatile float shadow_k_out, stage_out_k, stage_out_l, stage_out_r;
        printf("[camwide] F %lld | offset %.2f %.2f %.2f k %.4f view %.1f %.1f\n", f, wide_now_x, wide_now_y, wide_now_z, wide_style_stage() ? stage_out_k : shadow_k_out,
               stage_out_l, stage_out_r);
    }
    {
        extern volatile LONG hud_calls[13];
        char line[200];
        int n = snprintf(line, sizeof line, "[hudcalls] F %lld |", f);
        for (int k = 0; k < 13; k++) n += snprintf(line + n, sizeof line - n, " %ld", (long)InterlockedExchange(&hud_calls[k], 0));
        printf("%s\n", line);
    }
    if (getenv("SSBU_DEBUG_CAM_TRACE_OBJ"))   /* (the render camera's start: its inputs) */
        for (u32 o = 0; o < 0x140; o += 0x20) {
            const float *v = P(float, cam + o);
            printf("[camobj] F %lld +%03x: %g %g %g %g  %g %g %g %g\n", f, o, v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7]);
        }
    fflush(stdout);
}

/* SSBU_DEBUG_FRAMING_DUMP=<n> (research, reads only): every n fight frames, the game camera that frames the
 * fight as f_71004fe4f0 gets it (x0), +0x40..+0x240, and the object at its +0x8 (where it takes its
 * aspect from, +0x128), +0x60..+0x140: where it keeps the fighters' box it frames. */
static int view_on(void);   /* (below) */
static GuestFn *fdump_orig;
static volatile float wide_goal_offset[3];   /* (the view's goal: its look-at minus the game's - zoomed: the shadow camera's; hybrid: the slide along the stage) */
static void framing_dump(Cpu *c) {
    static long long last = -1;
    static int every = -1;
    if (every < 0) { const char *e = getenv("SSBU_DEBUG_FRAMING_DUMP"); every = e ? atoi(e) : 0; if (e && every < 1) every = 30; }
    long long f = fight_test_frame0();
    if (every > 0 && f > 0 && f != last && f % every == 0) {
        last = f;
        u64 cam = c->x[0], src = *P(u64, cam + 0x8);
        printf("[framing] F %lld camera %#llx (source %#llx), s0 %g\n", f, (unsigned long long)cam, (unsigned long long)src, c->v[0].f[0]);
        for (u32 o = 0x40; o < 0x240; o += 0x20) {
            const float *v = P(float, cam + o);
            printf("[framing] cam+%03x: %g %g %g %g  %g %g %g %g\n", o, v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7]);
        }
        if (src)
            for (u32 o = 0x60; o < 0x140; o += 0x20) {
                const float *v = P(float, src + o);
                printf("[framing] src+%03x: %g %g %g %g  %g %g %g %g\n", o, v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7]);
            }
        fflush(stdout);
    }
    static int game_wide = -1;   /* (SSBU_DEBUG_REFERENCE_VIEW: the game's own framing widened - changes the fight) */
    if (game_wide < 0) game_wide = getenv("SSBU_DEBUG_REFERENCE_VIEW") != NULL;
    if (game_wide) {
        u64 cam = c->x[0], src = *P(u64, cam + 0x8);
        float a = display_aspect(), *own = P(float, cam + 0x134), *from = src ? P(float, src + 0x128) : NULL;
        if (from && fabsf(*from - 16.0f / 9) < 1e-3f) *from = a;
        if (fabsf(*own - 16.0f / 9) < 1e-3f) *own = a;
        if (fabsf(c->v[0].f[0] - 16.0f / 9) < 1e-3f) c->v[0].f[0] = a;
    }
    fdump_orig(c);
}
/* The views (wide, zoomed, hybrid): the render camera's matrices are copied for drawing, culling and the HUD
 * by f_7103555140 (dst x0 = the camera + 0x1d0, src x1 = its own); after that copy, that block is moved by the
 * view's offset and zoom: position (inverse view, +0xb0 of the block), look-at (+0x100) and the view's
 * translation (+0x30, minus the offset turned by the view). The wide view moves nothing (the game's own camera);
 * the zoomed view follows its shadow camera, the hybrid view slides and zooms within the stage. The game's
 * camera is not touched: the fight is the same. */
static int wide_style_stage(void), wide_style_shadow(void);   /* (below) */
static GuestFn *copy_orig;
static float wide_now[3];
float wide_now_x, wide_now_y, wide_now_z;   /* (a copy for SSBU_DEBUG_CAM_TRACE) */
static u64 render_camera(void);   /* (below) */
/* In a fight: the fighters' frame line ran in the last quarter second (a frame hook of its own). */
static volatile u64 fight_line_at;
static void fight_line(Cpu *c, const u64 args[8], void *ctx) { (void)c; (void)args; (void)ctx; fight_line_at = rt_now_ns(); }
static int line_on(void) { return fight_line_at && rt_now_ns() - fight_line_at < 250000000ull; }
/* A pause is still the fight: the line stops, the ready-go flag stays on (dropping the views there made
 * the picture jump to the game's own camera, most near the stage's edge, and the next frames start the
 * zoomed view's shadow camera afresh). */
int game_fight_on(void);   /* (hle_fight_test.c) */
static int in_fight(void) { return line_on() || (fight_line_at && game_fight_on()); }
/* The offset is on the block only while the frame is prepared for drawing (from this copy until the
 * scene set-up, f_7103747820, returns): game logic may ask where things are on screen (scripts have
 * sv_camera_manager::world_to_screen), and a moved camera changed a fighter's end-of-game pose. */
static struct { u64 block; float t[3], eye[3], at[3]; int on; } wide_applied;
static volatile float shadow_k = 1;
volatile float shadow_k_out = 1;   /* (for SSBU_DEBUG_CAM_TRACE) */   /* (stage style: the shadow's distance over the game's; d is then the look-at's shift) */
static void wide_apply(u64 block, const float d[3]) {
    float *v = P(float, block), *eye = P(float, block + 0xb0), *at = P(float, block + 0x100);
    wide_applied.block = block;
    memcpy(wide_applied.t, v + 12, 12); memcpy(wide_applied.eye, eye, 12); memcpy(wide_applied.at, at, 12);
    if (wide_style_stage() || wide_style_shadow()) {
        float k = shadow_k;
        for (int j = 0; j < 3; j++) {
            eye[j] = at[j] + (eye[j] - at[j]) * k + d[j];
            at[j] += d[j];
        }
        for (int j = 0; j < 3; j++) v[12 + j] = -(eye[0] * v[j] + eye[1] * v[4 + j] + eye[2] * v[8 + j]);   /* (row-vector view: t = -eye R) */
    } else
        for (int j = 0; j < 3; j++) {
            v[12 + j] -= d[0] * v[j] + d[1] * v[4 + j] + d[2] * v[8 + j];   /* (row-vector view: t' = t - d R) */
            eye[j] += d[j];
            at[j] += d[j];
        }
    wide_applied.on = 1;
}
static void wide_restore(void) {
    if (!wide_applied.on) return;
    u64 b = wide_applied.block;
    memcpy(P(float, b) + 12, wide_applied.t, 12); memcpy(P(float, b + 0xb0), wide_applied.eye, 12); memcpy(P(float, b + 0x100), wide_applied.at, 12);
    wide_applied.on = 0;
}
/* The hybrid view: the game's own camera, its view only widened, as long as that view stays inside
 * the stage's camera range (the camera manager's +0xc20: left, right); past it, the view first slides
 * along the stage and then zooms in, only as far as it must. The middle 16:9 - what the game framed -
 * always stays in view (zoom at most to the 16:9 width, slide at most the extra width). On the
 * fighters' plane (z = 0): half height = the eye's distance x tan(fov / 2). */
volatile float stage_out_k = 1, stage_out_dx, stage_out_l, stage_out_r;   /* (for SSBU_DEBUG_CAM_TRACE) */
static void stage_fit(u64 block) {
    u64 m = *P(u64, 0x71052b8f00ull), cam = render_camera();
    m = m ? *P(u64, m) : 0;
    float k = 1, dx = 0;
    if (m && cam) {
        const float *eye = P(float, block + 0xb0), *at = P(float, block + 0x100), *range = P(float, m + 0xc20);
        float fov = *P(float, cam + 0x15c) * 3.14159265f / 180, L = range[0], R = range[1];
        float a = display_aspect(), dir[3] = {at[0] - eye[0], at[1] - eye[1], at[2] - eye[2]};
        float dl = sqrtf(dir[0] * dir[0] + dir[1] * dir[1] + dir[2] * dir[2]);
        float t = dir[2] < -1e-3f ? -eye[2] / dir[2] : 0;   /* (the ray through the look-at, down to the fighters' plane z = 0) */
        float dist = t * dl;
        if (t > 0 && dist > 1 && fov > 0.01f && R - L > 1) {
            float hh = dist * tanf(fov / 2), hw = hh * a, hw169 = hh * (16.0f / 9), cx = eye[0] + dir[0] * t;
            if (hw > (R - L) / 2) k = (R - L) / 2 / hw;           /* (wider than the stage: zoom in) */
            if (k < hw169 / hw) k = hw169 / hw;                  /* (never less than what 16:9 shows) */
            float w = hw * k, room = w - hw169;   /* (how far the view may slide and keep the 16:9 middle) */
            if (room < 0) room = 0;
            if (cx - w < L) dx = L - (cx - w);
            else if (cx + w > R) dx = R - (cx + w);
            if (dx > room) dx = room;
            if (dx < -room) dx = -room;
            stage_out_l = cx + dx - w; stage_out_r = cx + dx + w;
        }
    }
    wide_goal_offset[0] = dx; wide_goal_offset[1] = 0; wide_goal_offset[2] = 0;
    shadow_k = k;
    stage_out_k = k; stage_out_dx = dx;
}

/* (2026-12-07) Another camera's drawing copy in a fight, with a perspective projection of the game's 16:9 shape (the y
 * scale 16/9 of the x scale): widened for drawing as the fight camera's is. A stage drawing part of itself with a camera
 * of its own - the fountain stage's waterfall at its edge and the fountain behind - had it drawn 16:9 across the wider
 * picture: the waterfall twice the stage's width, the fountain off its place and sliding as the camera moved (owner,
 * 32:9). The projection is the copy's +0xc0 (the fight camera's +0x290), its inverse +0x100 (+0x2d0); either matrix
 * order. Each camera so widened is logged once. SSBU_ASPECT_OTHER_CAMERAS=0: left as they are. */
static void other_camera_wide(u64 dst) {
    static int on = -1;
    if (on < 0) { const char *e = getenv("SSBU_ASPECT_OTHER_CAMERAS"); on = !(e && *e == '0'); }
    if (!on) return;
    float *pr = P(float, dst + 0xc0), *inv = P(float, dst + 0x100);
    int col = pr[11] == -1.0f && pr[15] == 0, row = pr[14] == -1.0f && pr[15] == 0;
    if (!(col || row) || pr[0] <= 0 || pr[5] <= 0 || pr[1] != 0 || pr[4] != 0) return;
    if (fabsf(pr[5] / pr[0] - 16.0f / 9) > 1e-3f) return;   /* (16:9: y scale = x scale x 16/9. Widened already, or another shape: left alone) */
    float wid = display_aspect() / (16.0f / 9);
    pr[0] /= wid;
    if (inv[0] != 0) inv[0] *= wid;
    static u64 said[16]; static int nsaid;
    int seen = 0;
    for (int i = 0; i < nsaid; i++) seen |= said[i] == dst;
    if (!seen && nsaid < 16) {
        said[nsaid++] = dst;
        fprintf(stderr, "[aspect] another camera's 16:9 projection widened for drawing: copy at %#llx (%s order, x scale %.4f, y %.4f)\n",
                (unsigned long long)dst, col ? "column" : "row", pr[0] * wid, pr[5]);
    }
}
static void wide_copy(Cpu *c) {
    u64 dst = c->x[0];
    copy_orig(c);
    u64 cam = render_camera();
    /* Training's camera is orthographic (+0x150 = 1; its box at +0x140: left, right, top, bottom), and the
     * game builds that projection (+0x290, inverse +0x2d0) from the box, 16:9 whatever +0x164 says: the
     * 3D was drawn stretched across a wider picture. Widened here for drawing, after the copy; only the
     * game's own 16:9 matrix is changed (the check), so a second copy in one frame leaves it alone. */
    if (cam && dst == cam + 0x1d0 && view_on() && *P(u32, cam + 0x150) == 1) {
        const float *box = P(float, cam + 0x140);
        float *pr = P(float, cam + 0x290), *inv = P(float, cam + 0x2d0), w = box[1] - box[0];
        if (w > 1e-3f && fabsf(pr[0] * w - 2) < 1e-3f) {
            pr[0] = 2 / (w * display_aspect() / (16.0f / 9));
            inv[0] = 1 / pr[0];
        }
    }
    if (cam && dst != cam + 0x1d0 && view_on() && in_fight()) other_camera_wide(dst);
    if (!cam || dst != cam + 0x1d0) return;   /* (another camera's copy: the views' state is left alone, or the zoom
                                                * was cleared each frame and a pause, which stops the shadow camera, kept 1) */
    if (!in_fight() || !view_on()) { wide_now[0] = wide_now[1] = wide_now[2] = 0; shadow_k = 1; return; }
    static int cycle = -1;   /* SSBU_TEST_VIEW_CYCLE=<n> (test): the next view every n fight frames, as the menu would */
    if (cycle < 0) { const char *e = getenv("SSBU_TEST_VIEW_CYCLE"); cycle = e ? atoi(e) : 0; }
    if (cycle > 0) { long long f = fight_test_frame0(); if (f > 0) display_set_view((int)(f / cycle % 3)); }
    if (wide_style_stage()) stage_fit(dst);   /* (sets wide_goal_offset and shadow_k) */
    else if (!wide_style_shadow()) {   /* the wide view: the game's own camera, the side areas added */
        shadow_k = 1;
        wide_goal_offset[0] = wide_goal_offset[1] = wide_goal_offset[2] = 0;
    }
    for (int i = 0; i < 3; i++) wide_now[i] = wide_goal_offset[i];
    {   /* Paused: the pause shot starts from the picture's view, whose offset fades out as the player
         * moves the pause camera from where it started (gone a quarter of the camera's distance away):
         * kept whole, it would push a zoomed-in pause shot off what it shows. */
        static int paused; static float eye0[3], dist0, now0[3], k0;
        const float *eye = P(float, dst + 0xb0), *at = P(float, dst + 0x100);
        if (!line_on()) {
            if (!paused) {
                paused = 1;
                memcpy(eye0, eye, 12); memcpy(now0, wide_now, 12); k0 = shadow_k;
                dist0 = sqrtf((eye[0] - at[0]) * (eye[0] - at[0]) + (eye[1] - at[1]) * (eye[1] - at[1]) + (eye[2] - at[2]) * (eye[2] - at[2]));
            }
            float moved = sqrtf((eye[0] - eye0[0]) * (eye[0] - eye0[0]) + (eye[1] - eye0[1]) * (eye[1] - eye0[1]) + (eye[2] - eye0[2]) * (eye[2] - eye0[2]));
            float fade = dist0 > 1 ? 1 - moved / (dist0 / 4) : 1;
            if (fade < 0) fade = 0;
            for (int i = 0; i < 3; i++) wide_now[i] = now0[i] * fade;
            shadow_k = 1 + (k0 - 1) * fade;
        } else paused = 0;
    }
    wide_now_x = wide_now[0]; wide_now_y = wide_now[1]; wide_now_z = wide_now[2];
    wide_applied.on = 0;   /* (the copy wrote fresh values: nothing of the last frame to put back) */
    wide_apply(dst, wide_now);
}
/* The zoomed view: a shadow camera. The game camera's update
 * (f_71004fdc10, x0 the camera) frames with f_71004fe4f0 (goal into the block at +0x70: look now +0x0,
 * goal +0x10, position now +0x20, goal +0x30) and moves it with f_71004fec80 (x3 = +0x110). Right after
 * it, both run again with the picture's aspect on a block of this file's own (kept from frame to frame,
 * so the game's easing, zoom limits and stage clamping act on it as on the real one); only the picture
 * follows it (wide_copy). The one write outside the block (camera manager +0xc80) is put back. */
static GuestFn *upd_orig;
static u8 shadow_block[0xa0], shadow_x3[8];
/* The two calls as the game made them this frame (every register, and x1's buffer, which the caller
 * fills), for the block at camera + 0x70: replayed on the shadow with only the block and the aspect
 * changed. */
typedef struct { Cpu c; u8 x1buf[0x80]; int valid; } CallRec;
static CallRec rec_frame, rec_move;
static GuestFn *frame_fn_orig, *move_fn_orig;
static u64 rec_cam;
static void rec_call(CallRec *r, Cpu *c, GuestFn *orig) {
    if (rec_cam && c->x[0] == rec_cam && c->x[2] == rec_cam + 0x70) {
        r->c = *c;
        memcpy(r->x1buf, G2H(c->x[1]), sizeof r->x1buf);
        r->valid = 1;
    }
    orig(c);
}
static void rec_frame_call(Cpu *c) { rec_call(&rec_frame, c, frame_fn_orig); }
static void rec_move_call(Cpu *c) { rec_call(&rec_move, c, move_fn_orig); }
static void replay_call(const CallRec *r, Cpu *base_c, u64 base, u64 blk, u64 x3, GuestFn *fn) {
    Cpu s = r->c;
    u64 out = base + 0x100;
    memcpy(G2H(out), r->x1buf, sizeof r->x1buf);
    s.x[1] = out;
    s.x[2] = blk;
    if (fn == move_fn_orig) s.x[3] = x3;
    s.v[0].f[0] = display_aspect();
    s.sp = base - 0x10;
    s.x[30] = 0;
    (void)base_c;
    fn(&s);
}
static u64 shadow_cam;
static int shadow_ready;
static void shadow_update(Cpu *c) {
    if (!view_on() || !wide_style_shadow()) { shadow_ready = 0; upd_orig(c); return; }   /* (another view now: the next zoomed one starts afresh) */
    u64 cam = c->x[0];
    rec_cam = cam;
    rec_frame.valid = rec_move.valid = 0;
    upd_orig(c);
    rec_cam = 0;
    if (!in_fight() || !rec_frame.valid || !rec_move.valid) { if (!in_fight()) shadow_ready = 0; return; }
    if (!shadow_ready || cam != shadow_cam) {   /* (a new fight: start from the game's camera) */
        memcpy(shadow_block, G2H(cam + 0x70), sizeof shadow_block);
        memcpy(shadow_x3, G2H(cam + 0x110), sizeof shadow_x3);
        shadow_cam = cam;
        shadow_ready = 1;
    }
    u64 base = (c->sp - 0x800) & ~0xFull, blk = base, x3 = base + 0xc0, out = base + 0x100;
    u64 m = *P(u64, 0x71052b8f00ull);
    m = m ? *P(u64, m) : 0;
    float keep_c80 = m ? *P(float, m + 0xc80) : 0;
    memcpy(G2H(blk), shadow_block, sizeof shadow_block);
    memcpy(G2H(x3), shadow_x3, sizeof shadow_x3);
    (void)out;
    replay_call(&rec_frame, c, base, blk, x3, frame_fn_orig);
    replay_call(&rec_move, c, base, blk, x3, move_fn_orig);
    memcpy(shadow_block, G2H(blk), sizeof shadow_block);
    memcpy(shadow_x3, G2H(x3), sizeof shadow_x3);
    if (m) *P(float, m + 0xc80) = keep_c80;
    /* the picture's change: the shadow's look-at minus the game's, and its distance over the game's */
    const float *sl = (const float *)shadow_block, *gl = P(float, cam + 0x70);
    const float *sp = (const float *)(shadow_block + 0x20), *gp = P(float, cam + 0x90);
    float d[3] = {sl[0] - gl[0], sl[1] - gl[1], sl[2] - gl[2]};
    float ds = sqrtf((sp[0] - sl[0]) * (sp[0] - sl[0]) + (sp[1] - sl[1]) * (sp[1] - sl[1]) + (sp[2] - sl[2]) * (sp[2] - sl[2]));
    float dg = sqrtf((gp[0] - gl[0]) * (gp[0] - gl[0]) + (gp[1] - gl[1]) * (gp[1] - gl[1]) + (gp[2] - gl[2]) * (gp[2] - gl[2]));
    if (dg > 1e-3f && ds == ds && ds / dg > 0.05f && ds / dg < 20) shadow_k = ds / dg;
    shadow_k_out = wide_style_shadow() ? shadow_k : 1;
    if (d[0] == d[0] && d[1] == d[1] && d[2] == d[2] && fabsf(d[0]) < 2000 && fabsf(d[1]) < 2000 && fabsf(d[2]) < 2000)
        memcpy((void *)wide_goal_offset, d, sizeof d);
}
/* (the view as set now: the settings menu changes it during a fight) */
static int wide_style_shadow(void) { return display_view() == VIEW_ZOOMED; }
static int wide_style_stage(void) { return display_view() == VIEW_HYBRID; }
/* The game's framing (f_71004fe4f0), one hook for every view: recorded for the zoomed view's shadow
 * camera, left alone for the wide and hybrid views. (The wide view once ran it again for the picture's
 * shape and eased toward that; the renderer's copies for other cameras cleared it every frame, so it
 * sat at 12% of it: owner, 2026-11-12, the game's own framing instead.) */
static void framing_hook(Cpu *c) {
    static int dump = -1;
    if (dump < 0) dump = getenv("SSBU_DEBUG_FRAMING_DUMP") != NULL;
    if (rec_cam) rec_call(&rec_frame, c, frame_fn_orig);
    else if (dump) framing_dump(c);
    else frame_fn_orig(c);
}

static GuestFn *prep_orig;
static void wide_prep(Cpu *c) { prep_orig(c); wide_restore(); }

static void hook_framing_dump(void) {
    u64 orig = rt_hook_function(0x71004fe4f0ull, rt_native(framing_dump, "framing dump"));
    if (orig) fdump_orig = rt_lookup(orig);
    printf("[framing] dump %s (main+0x4fe4f0)\n", orig ? "on" : "NOT hooked");
}

/* A wider picture: the fight camera told the picture's shape, so the game builds a
 * wide projection itself and culls, frames and checks the screen with it. The camera object (as
 * cam_dump finds it): +0x164 width, +0x168 height, +0x16c width / height, +0x178 1 / width - the
 * game's 1920, 1080, 16:9. Written at every frame end, before the next frame's camera update. */
int aspect_native(void);
/* A view (wide, zoomed, hybrid) frames the picture: whenever it is wider than 16:9, except with
 * SSBU_DEBUG_REFERENCE_VIEW, the reference view, which tells the game itself the picture's shape. */
static int view_on(void) {
    static int ref = -1;
    if (ref < 0) ref = getenv("SSBU_DEBUG_REFERENCE_VIEW") != NULL;
    return aspect_native() && !ref;
}
/* (the shape as drawn now: it changes between fights, display_aspect_take) */
int aspect_native(void) { return display_aspect() != 16.0f / 9; }   /* (the game draws the 3D wide whenever the picture is wider) */
/* Online play stays 16:9 (owner, 2026-11-11, until the views are checked online): whether a networked match is set
 * up or under way, asked on the game's thread at each frame end (net_match_on reads the lobby's room) and kept for
 * the renderer, which takes 16:9 for it between fights (display_aspect_take). */
static volatile int net_match_seen;
int net_match_on(void);   /* (hle_rb_core.c) */
static volatile int hud_wide_seen, menu_wide_seen;
static volatile u32 menu_frame;   /* (each frame's end: the menu rules' decisions, once a frame a pane) */
static int hud_wide_now(void);   /* (below) */
static int menu_wide_now(void);   /* (below) */
static int hud_fought, hud_over;   /* (hud_wide_now's latch: this scene had its fight, and the fight is over) */
static void net_match_watch(Cpu *c, const u64 args[8], void *ctx) {
    (void)c; (void)args; (void)ctx;
    net_match_seen = net_match_on();
    hud_wide_seen = hud_wide_now();   /* (first: a new scene clears the latch) */
    menu_wide_seen = menu_wide_now();
    menu_frame++;
    { void menu_bg_frame(void); menu_bg_frame(); }
    { void quickplay_rules(void); quickplay_rules(); }   /* (hle_online_delay.c) */
    if (game_fight_on()) hud_fought = 1;
    else if (hud_fought && !line_on()) hud_over = 1;   /* (the KO's finish after GAME! is still the fight: the fighters' line runs) */
}
/* (for the renderer: the HUD's panels reach the picture's edges, so its 2D may too - gpu_d3d11.c's 2D clip; and the
 * menus' backgrounds, menu_wide_now) */
int hud_wide_on(void) { return hud_wide_seen || menu_wide_seen; }
/* How much wider than the 16:9 screen the 2D may reach: a fight's HUD as wide as the picture, whatever it is; the menus
 * 32:9 at most (their pictures drawn out further than that are only blur, and the main menu's tiles made for ultrawide end
 * there): past it black, in the middle of a wider picture (aspect = window) */
#define MENU_WIDEST 2.0f
float hud_reach_most(void) { return hud_wide_seen ? 100.0f : MENU_WIDEST; }
static float menu_widening(void) {
    float g = display_aspect() / (16.0f / 9);
    return g > MENU_WIDEST ? MENU_WIDEST : g;
}
int net_match_now(void) { return net_match_seen; }
static void wide_camera(Cpu *c, const u64 args[8], void *ctx) {
    (void)c; (void)args; (void)ctx;
    u64 a = *P(u64, 0x7105337ce8ull);
    if (!a || !(a = *P(u64, a + 0x490))) return;
    u64 cam = *P(u64, a + 0xd8) ? *P(u64, a + 0xe0) : 0x7105334060ull;
    float *f = P(float, cam + 0x164);
    if (f[1] != 1080.0f) return;   /* (not the camera this was measured on) */
    static float written;   /* (the shape last written: at 16:9 nothing, once 16:9's own values are back) */
    float shape = display_aspect(), w = 1080.0f * shape;
    if (shape == 16.0f / 9 && written == 0) return;
    f[0] = w;                                        /* +0x164 */
    f[2] = shape;                                    /* +0x16c */
    written = shape == 16.0f / 9 ? 0 : shape;
}

/* A wider picture: the HUD's world-to-screen code - P1/CPU tags, magnifying glasses - given the
 * render camera's projection as 16:9 has it (+0x290, its inverse at +0x2d0: the x scale times the
 * widening, the inverse's divided), while it runs. The renderer squeezes the HUD into the middle
 * 16:9, so what it places lands on its fighter again; the 3D and its culling keep the wide one.
 * The game's own camera framing is left alone: widening it changed the fight (off-screen damage),
 * where this changes nothing a fight's hash sees.
 * ponytail: the 12 functions that read the projection in main+0x134..-0x143 (the HUD's, by place);
 * which of them place the tags is what this run shows
 * The last is the stage editor's own (only it calls it): where the handles and frames of a chosen piece stand. Its way back,
 * main+0x3192030, is 16:9's, and so is this one's other half - with the wide projection they stood off towards the middle. */
static const u64 hud_proj_fns[] = {0x7101341670ull, 0x710134c690ull, 0x710135ccb0ull, 0x71013955d0ull, 0x71013a3f50ull, 0x71013a53d0ull,
                                   0x71013a67c0ull, 0x71013adb10ull, 0x71013c8460ull, 0x71013ca580ull, 0x71013e29d0ull, 0x710142aed0ull, 0x7103192600ull};
#define NHUD (sizeof hud_proj_fns / sizeof *hud_proj_fns)
static GuestFn *hud_orig[NHUD];
static volatile LONG hud_depth;
static u64 render_camera(void) {
    u64 a = *P(u64, 0x7105337ce8ull);
    if (!a || !(a = *P(u64, a + 0x490))) return 0;
    return *P(u64, a + 0xd8) ? *P(u64, a + 0xe0) : 0x7105334060ull;
}
volatile LONG hud_calls[13];   /* (SSBU_DEBUG_CAM_TRACE: calls of each HUD world-to-screen function) */
static void hud_call(int k, Cpu *c) {
    InterlockedIncrement(&hud_calls[k]);
    if (!aspect_native()) { hud_orig[k](c); return; }   /* (16:9: the game's own, untouched) */
    u64 cam = render_camera();
    int wide_here = 0;   /* (the views: the HUD places things where the picture shows them) */
    if (cam && copy_orig && !wide_applied.on && in_fight() && (wide_now[0] != 0 || wide_now[1] != 0 || wide_now[2] != 0 || shadow_k != 1)) {
        float d[3] = {wide_now[0], wide_now[1], wide_now[2]};
        wide_apply(cam + 0x1d0, d);
        wide_here = 1;
    }
    /* The HUD's world-to-screen functions take the view from the camera's own matrix (+0x0), not
     * from the drawing block (+0x1d0) the views move: while one runs, the moved translation is put
     * there too (the rotation is the same; checked, so a different layout is left alone). */
    float view_t[3];
    int view_here = 0;
    if (cam && wide_applied.on && wide_applied.block == cam + 0x1d0 && !memcmp(P(float, cam), P(float, cam + 0x1d0), 48)) {
        memcpy(view_t, P(float, cam) + 12, 12);
        memcpy(P(float, cam) + 12, P(float, cam + 0x1d0) + 12, 12);
        view_here = 1;
    } else if (cam && wide_applied.on && wide_applied.block == cam + 0x1d0) {
        static int told;
        if (!told++) {
            const float *a = P(float, cam), *b = P(float, cam + 0x1d0);
            printf("[aspect] HUD view: the camera's +0x0 is not the block's view, left alone: %g %g %g / %g %g %g\n", a[0], a[1], a[2], b[0], b[1], b[2]);
        }
    }
    float *p = cam ? P(float, cam + 0x290) : NULL, *inv = cam ? P(float, cam + 0x2d0) : NULL;
    /* The widening the projection was built with (its y scale over its x scale is its shape), not the shape asked
     * for now: the renderer takes a new shape between two frames, and in the frame or two after it the camera's
     * projection and display_aspect disagreed - a tag sat off its fighter by their ratio (owner, 2026-11-14:
     * 21:9 -> 32:9 put it at 0.66 of the fighter's distance from the middle, for one capture). Training's
     * orthographic camera (+0x150 = 1) is 16:9 whatever the shape (wide_copy widens only its drawing copy). */
    float wide = display_aspect() / (16.0f / 9);
    if (p && hud_depth == 0 && *P(u32, cam + 0x150) != 1 && p[0] > 1e-6f) {   /* (an inner call sees the outer one's 16:9) */
        float built = p[5] / p[0];
        if (built > 1.7f && built < 30.0f) wide = built / (16.0f / 9);
    }
    int swap = p && *P(float, cam + 0x168) == 1080.0f && InterlockedIncrement(&hud_depth) == 1;   /* (outermost only) */
    float p0 = 0, i0 = 0;
    if (swap) { p0 = p[0]; i0 = inv[0]; p[0] = p0 * wide; inv[0] = i0 / wide; }
    hud_orig[k](c);
    if (view_here) memcpy(P(float, cam) + 12, view_t, 12);
    if (wide_here) wide_restore();
    if (swap) { p[0] = p0; inv[0] = i0; }
    if (p && *P(float, cam + 0x168) == 1080.0f) InterlockedDecrement(&hud_depth);
}
#define HUDW(k) static void hud_w##k(Cpu *c) { hud_call(k, c); }
HUDW(0) HUDW(1) HUDW(2) HUDW(3) HUDW(4) HUDW(5) HUDW(6) HUDW(7) HUDW(8) HUDW(9) HUDW(10) HUDW(11) HUDW(12)
static GuestFn *const hud_wrappers[NHUD] = {hud_w0, hud_w1, hud_w2, hud_w3, hud_w4, hud_w5, hud_w6, hud_w7, hud_w8, hud_w9, hud_w10, hud_w11, hud_w12};
/* The HUD's panels where their layouts put them against the screen's edges (owner, 2026-11-12). The
 * game lays its 2D out with nn::ui2d; f_71000589a0 (Pane::CalculateGlobalMatrixSelf, x0 the pane) works
 * out a pane's place from its position (+0x30), its size (+0x50) and scale (+0x48) about its own
 * origin (+0x5b, bits 0-1: 1 left edge, 2 right edge, else the centre), under its parent (+0x18). The
 * fight's layouts mark no anchors (the parent-anchor bits, +0x5b bits 4-5, are 0), so the anchor is read
 * from where the pane is: a pane whose parents up to the layout's root are all the screen (1920 x 1080)
 * and whose right edge is within 120 px of the screen's right edge (the timer, the pause menu,
 * Training's damage panel) is moved right by the picture's extra width on that side, whole and at its
 * own size; the left edge likewise (P1 PAUSE, the camera controls list); a pane reaching both, or
 * neither, stays. The renderer's 2D squeeze maps the wider range back onto the picture. The tags (set_cursor_*,
 * in the 720p layer) are left alone by name: the game places them on what they mark (hud_call). In fights only:
 * menus keep 16:9 (black sides, owner). */
static int screen_like(u64 p) {   /* (the screen's size, 1920 x 1080, or a little more: a frame just past its edges) */
    float w = *P(float, p + 0x50), h = *P(float, p + 0x54);
    return w >= 1919.5f && w <= 2100 && h >= 1079.5f && h <= 1200;
}
static int pane_extent(u64 p, float *l, float *r, int depth);   /* (below) */
/* A plain grouping pane at the screen's origin reaching both of its edges stands for the screen too: what is
 * under it is placed one by one (Training's menu_L holds its settings menu at the left and more at the right). */
static int screen_group(u64 p) {
    float l, r;
    return *P(u64, p) == 0x7104f3f810ull && fabsf(*P(float, p + 0x30)) < 0.5f && fabsf(*P(float, p + 0x48) - 1) < 1e-3f &&
           pane_extent(p, &l, &r, 0) && l <= -960 + 120 && r >= 960 - 120;
}
static int screen_chain(u64 p) {   /* (the pane and every parent up to the layout's root: the screen) */
    for (int depth = 0; p && depth < 16; depth++, p = *P(u64, p + 0x18))
        if (!screen_like(p) && !(*P(u64, p + 0x18) && screen_group(p))) return 0;
    return p == 0;
}
/* Where a pane reaches across, in its parent's units: its own box about its origin (+0x5b bits 0-1: 1 left
 * edge, 2 right edge, else the centre), or, for a plain grouping pane (nn::ui2d::Pane's own vtable, which
 * draws nothing) with panes under it, what its visible ones (+0x58 bit 0) reach. Returns 0 for nothing. */
static int pane_extent(u64 p, float *l, float *r, int depth) {
    float x = *P(float, p + 0x30), s = fabsf(*P(float, p + 0x48));
    if (*P(u64, p) == 0x7104f3f810ull && *P(u64, p + 0x28) != p + 0x20 && depth < 8) {
        float lo = 1e9f, hi = -1e9f;
        int any = 0, n = 0;
        for (u64 node = *P(u64, p + 0x28); node != p + 0x20 && n < 256; node = *P(u64, node + 8), n++) {
            float cl, cr;
            if ((*P(u8, node - 8 + 0x58) & 1) && pane_extent(node - 8, &cl, &cr, depth + 1)) { any = 1; lo = fminf(lo, cl); hi = fmaxf(hi, cr); }
        }
        if (!any) return 0;
        *l = x + s * lo; *r = x + s * hi;
        return 1;
    }
    float w = *P(float, p + 0x50) * s;
    int origin = *P(u8, p + 0x5b) & 3;
    *l = origin == 1 ? x : origin == 2 ? x - w : x - w / 2;
    *r = *l + w;
    return 1;
}
/* A fight's scene, from its loading on (the game's camera manager, main+0x52b8f00, exists only there): the
 * HUD's layouts are placed once when they load, before GO!, and again only when they change. Until the fight
 * is over: the results screens (the winner's pose, the cards) come in the same scene, the camera manager still
 * there, and are a menu - they stay in the middle 16:9 (owner, 2026-11-14: the cards were pushed apart to the
 * picture's sides). Over: the ready-go flag went off after it was on (a pause keeps it on), and the fighters' frame
 * line stopped (the finish after GAME! runs it: cut there, its effect lost the side areas). */
static u64 hud_scene;
static int hud_wide_now(void) {
    u64 m = *P(u64, 0x71052b8f00ull);
    if (m != hud_scene) { hud_scene = m; hud_fought = hud_over = 0; }
    return aspect_native() && m && !hud_over;
}
static GuestFn *pane_place_orig, *pane_calc_orig;
/* When the picture's shape changes inside a fight's scene, every layout is placed again for half a second
 * (Pane::Calculate, f_7100058700, with x3 = 1 at a root: its whole tree recomputed), so a panel that never
 * changes takes the new shape at once. Only then: a fight's loading places everything fresh anyway. */
static volatile u64 hud_again_until;
/* The 2D at 120/240 (owner, 2026-12-15: the menus' 2D moved at 60 at 240, jerkily). nn::ui2d's panes are laid out by
 * Pane::Calculate (f_7100058700, every class's Calculate ends in it) from each pane's own place - translate +0x30,
 * rotate +0x3c (degrees), scale +0x48, size +0x50, alpha +0x59 - its matrix (+0x70) worked out again when it is marked
 * (+0x58 bit 4) or its parent's was; the drawing then reads what Calculate made. The game's animations set those
 * values in its logic frames, 60 a second, so the pictures between showed the same 2D. Here each pane's values at
 * the last two logic frames are kept, and in the pictures between, while it is laid out again at every picture (seen
 * here at the picture before too: else nothing is done, and nothing delayed), it is laid out from values between
 * them - display.ini's motion as the 3D: interpolate shows prev + (last - prev) * k / n (k pictures since the change,
 * n a logic frame's), extrapolate last + (last - prev) * k / n - and its own values put back after. Its children are
 * laid out from its blended matrix as they are anyway, so they move with it, each blended once. A jump (a pane put
 * somewhere new: 700 units, a turn past 120 degrees, a scale or size 3 times or flipped) is shown at once. Only with
 * motion on above 60 a second (never online); a pane changing at every picture already (the mouse's hand) is left as
 * it is. SSBU_MOTION_2D=0: off. */
extern volatile LONG rt_refresh_mult;
extern volatile float rt_passes_per_logic;
extern volatile int rt_passes_short;                  /* (hle_frame_rate.c: logic frames come early now, making up for late pictures) */
int frame_rate_uneven(void);                          /* (hle_frame_rate.c: a rate 60 does not divide) */
float frame_rate_phase(u32 *frames, u32 *own);
enum { UI_N = 16384, UI_F = 11 };
typedef struct { u64 pane; u32 seen, changed, live_to, frames; u16 run; u8 has_prev, blended, at_logic; float cur[UI_F], prev[UI_F]; } UiMo;
static UiMo ui_mo[UI_N];
static u64 ui_blends, ui_jumps, ui_said_ns, ui_calcs, ui_per_pass;
static void ui_read(u64 p, float *v) {
    memcpy(v, P(float, p + 0x30), 3 * 4);       /* (translate) */
    memcpy(v + 3, P(float, p + 0x3c), 3 * 4);   /* (rotate) */
    memcpy(v + 6, P(float, p + 0x48), 2 * 4);   /* (scale) */
    memcpy(v + 8, P(float, p + 0x50), 2 * 4);   /* (size) */
    v[10] = *P(u8, p + 0x59);                   /* (alpha) */
}
static void ui_write(u64 p, const float *v) {
    memcpy(P(float, p + 0x30), v, 3 * 4);
    memcpy(P(float, p + 0x3c), v + 3, 3 * 4);
    memcpy(P(float, p + 0x48), v + 6, 2 * 4);
    memcpy(P(float, p + 0x50), v + 8, 2 * 4);
    float a = v[10] < 0 ? 0 : v[10] > 255 ? 255 : v[10];
    *P(u8, p + 0x59) = (u8)(a + 0.5f);
}
static int ui_jump(const float *a, const float *b) {
    for (int i = 0; i < 3; i++) if (fabsf(b[i] - a[i]) > 700) return 1;
    for (int i = 3; i < 6; i++) { float d = fmodf(fabsf(b[i] - a[i]), 360); if (d > 120 && d < 240) return 1; }
    for (int i = 6; i < 10; i++) {
        float x = a[i], y = b[i];
        if ((x < 0) != (y < 0) && x != 0 && y != 0) return 1;
        x = fabsf(x); y = fabsf(y);
        if (x > 1e-3f && y > 1e-3f && (x > 3 * y || y > 3 * x)) return 1;
    }
    return 0;
}
/* (before Calculate: the pane's own values; 1 when blended ones were put in, keep holding its own) */
static int ui_motion_in(u64 pane, float *keep) {
    static int on = -1;
    if (on < 0) on = !(getenv("SSBU_MOTION_2D") && *getenv("SSBU_MOTION_2D") == '0');
    float n = rt_passes_per_logic;
    int mode = display_motion();
    if (!on || rt_refresh_mult <= 1 || !mode || n < 1.5f) { if (!frame_rate_uneven() || !on || !mode || n <= 1) return 0; }
    int uneven = frame_rate_uneven();
    u32 frames = 0, own = 0;
    float past = uneven ? frame_rate_phase(&frames, &own) : 0;
    u32 pass = menu_frame;
    u32 h = (u32)((pane >> 4) * 2654435761u) & (UI_N - 1);
    UiMo *e = NULL;
    for (int k = 0; k < 8; k++) {
        UiMo *s = &ui_mo[(h + k) & (UI_N - 1)];
        if (s->pane == pane) { e = s; break; }
        if (!e && (!s->pane || pass - s->seen > 600)) e = s;   /* (a free slot, or one no Calculate has seen for a while) */
    }
    if (!e) e = &ui_mo[h];
    ui_read(pane, keep);
    ui_calcs++;
    u32 gap = pass - e->seen;
    if (e->pane != pane || gap > (u32)(2 * n + 1)) {   /* (new here, or not laid out for a while: its history taken afresh) */
        e->pane = pane; e->has_prev = 0; e->run = 0; e->blended = 0; e->changed = pass; e->live_to = pass; e->frames = frames; e->at_logic = 0;
        memcpy(e->cur, keep, sizeof e->cur);
    } else {
        if (gap == 1) { if (e->run < 1000) e->run++; } else if (gap) e->run = 0;
        if (memcmp(e->cur, keep, sizeof e->cur)) {
            /* (changed again sooner than a logic frame: moved at every picture already - the mouse's hand, a pane the
             * game animates per picture - left as it is until it has kept still for a logic frame) */
            /* (a PC under the rate set: a logic frame may come after 2 or 3 pictures of 4 - still one, not every picture) */
            if (uneven ? !own || !e->at_logic : pass - e->changed + 0.5f < (rt_passes_short && n > 2 ? 2 : n)) e->live_to = pass + (u32)(n + 0.5f);
            if (ui_jump(e->cur, keep)) { e->has_prev = 0; ui_jumps++; }
            else { memcpy(e->prev, e->cur, sizeof e->prev); e->has_prev = 1; }
            memcpy(e->cur, keep, sizeof e->cur);
            e->changed = pass; e->frames = frames; e->at_logic = own != 0;
        }
    }
    e->seen = pass;
    if (e->run) ui_per_pass++;
    u64 now = rt_now_ns();
    if (now - ui_said_ns > 10000000000ull) {
        if (ui_said_ns)
            printf("[motion] 2D: %llu panes' places blended in the last 10 s (%llu of %llu panes' layouts laid out again at every picture), %llu jumps shown at once\n",
                   (unsigned long long)ui_blends, (unsigned long long)ui_per_pass, (unsigned long long)ui_calcs, (unsigned long long)ui_jumps);
        ui_said_ns = now; ui_blends = ui_jumps = ui_calcs = ui_per_pass = 0;
    }
    u32 k = pass - e->changed;
    float a = uneven ? (float)(frames - e->frames) + past : (float)k / n;
    int blend = e->has_prev && e->run >= 1 && a < 1 && (int32_t)(pass - e->live_to) >= 0;
    if (!blend) {
        if (e->blended) { *P(u8, pane + 0x58) |= 0x10; e->blended = 0; }   /* (its own place again, laid out afresh) */
        return 0;
    }
    float v[UI_F];
    for (int i = 0; i < UI_F; i++) {
        float d = e->cur[i] - e->prev[i];
        if (i >= 3 && i < 6) d = d - 360 * floorf((d + 180) / 360);   /* (a turn: the short way round) */
        v[i] = mode == 2 ? e->cur[i] + d * a : e->prev[i] + d * a;
    }
    ui_write(pane, v);
    *P(u8, pane + 0x58) |= 0x10;   /* (its matrix worked out again from them) */
    e->blended = 1;
    ui_blends++;
    return 1;
}
void menu_mouse_root(u64 root);   /* (hle_cursor_mouse.c) */
int menu_bg_active(void);         /* (hle_menu_bg.c: the menus' backgrounds slower than the menus) */
int menu_bg_pane(u64 pane, const float *own, float *v, int jump(const float *, const float *), int *moved_back);
static void pane_calc(Cpu *c) {
    u64 pane = c->x[0];
    float keep[UI_F];
    int swapped = 0, back = 0, bg = 0;
    if (menu_bg_active()) {
        float v[UI_F];
        ui_read(pane, keep);
        bg = menu_bg_pane(pane, keep, v, ui_jump, &back);
        if (bg > 0) { ui_write(pane, v); swapped = 1; }
        if (bg > 0 || back) *P(u8, pane + 0x58) |= 0x10;
    }
    if (!bg) swapped = ui_motion_in(pane, keep);
    if (!*P(u64, c->x[0] + 0x18)) {
        static float placed_for;   /* (0: no fight's scene, and the menus not wide) */
        float now = *P(u64, 0x71052b8f00ull) || menu_wide_now() ? display_aspect() : 0;
        if (now != placed_for) {
            if (now && placed_for) hud_again_until = rt_now_ns() + 500000000ull;
            placed_for = now;
        }
        if (rt_now_ns() < hud_again_until) c->x[3] |= 1;
        if (!*P(u64, 0x71052b8f00ull)) menu_mouse_root(c->x[0]);
        if (!*P(u64, 0x71052b8f00ull)) sel_root(c->x[0], menu_wide_now() ? menu_widening() : 1);
    }
    pane_calc_orig(c);
    if (swapped) {   /* (its own values back: the game's logic reads them; laid out again at the next picture) */
        ui_write(pane, keep);
        *P(u8, pane + 0x58) |= 0x10;
    }
}
/* (2026-12-11) Leave online play's answer to the game's "A connection error has occurred.": for 20 s after it
 * (leave_popup_arm, gpu_menu.c), A pressed (150 ms, hle_hid.c) while a popup shows - a popup known by its dimming,
 * system/popup's set_bg_00 under anim_BG_00, visible (pane_place sees it each frame it is drawn). The first press 0.7 s
 * after the popup came, then one every second while it stays, 6 at most: one press at 0.5 s left the popup up (owner,
 * 2026-12-11). The press goes to every connected controller, not player 1's alone (the one answering may be any), and
 * the log says which ones got it, whether the rollback layer took it back, and when the popup went. The panes a popup
 * of another kind shows are logged meanwhile (their names, once), so one not recognised is told by the log. */
#define LEAVE_PRESSES 6
static volatile u64 leave_armed_ns, popup_seen_ns, popup_since_ns;
static volatile u64 leave_press_until, leave_last_press;
static volatile int leave_presses, leave_gone_said;
static volatile LONG leave_got, leave_kept;   /* (this press: the controllers given A; those whose A got through) */
static volatile LONG leave_reads[9];
static volatile u64 leave_reads_at;
void leave_popup_arm(void) {
    leave_presses = 0; leave_press_until = 0; leave_last_press = 0; popup_since_ns = 0; popup_seen_ns = 0; leave_gone_said = 0;
    leave_got = leave_kept = 0;
    leave_reads_at = 0;
    for (int i = 0; i < 9; i++) leave_reads[i] = 0;
    leave_armed_ns = rt_now_ns();
}
static void leave_popup_pane(u64 pane, u64 parent, const char *name) {
    if (!leave_armed_ns || rt_now_ns() - leave_armed_ns > 20000000000ull) return;
    int visible = *P(u8, pane + 0x58) & 1;
    const char *pn = parent ? P(char, parent + 0xb0) : "";
    if (visible && !strcmp(name, "set_bg_00") && !strcmp(pn, "anim_BG_00")) {
        u64 now = rt_now_ns();
        if (!popup_since_ns || now - popup_seen_ns > 200000000ull) popup_since_ns = now;
        popup_seen_ns = now;
    }
    if (visible && parent && (strstr(name, "popup") || strstr(name, "bg") || strstr(name, "BG") || strstr(name, "window") || strstr(name, "error"))) {
        static char seen[2048];
        char key[72];
        snprintf(key, sizeof key, "|%.30s<%.30s|", name, pn);
        if (!strstr(seen, key) && strlen(seen) + strlen(key) < sizeof seen) {
            strcat(seen, key);
            fprintf(stderr, "[leave] a pane shown after Leave online play: %s < %s\n", name, pn);
        }
    }
}
static void leave_press_said(void) {   /* (the last press's controllers, once it is over) */
    LONG got = InterlockedExchange(&leave_got, 0), kept = InterlockedExchange(&leave_kept, 0);
    if (!got) return;
    char a[40] = "", b[40] = "";
    for (int i = 0, k = 0, j = 0; i < 9; i++) {
        if (got >> i & 1) k += snprintf(a + k, sizeof a - k, "%s%d", k ? " " : "", i == 8 ? 0 : i + 1);
        if (!(kept >> i & 1) && got >> i & 1) j += snprintf(b + j, sizeof b - j, "%s%d", j ? " " : "", i == 8 ? 0 : i + 1);
    }
    fprintf(stderr, "[leave]   press %d went to controller%s %s (0: handheld)%s%s\n", leave_presses, strchr(a, ' ') ? "s" : "", a,
            b[0] ? "; taken back by the rollback layer on " : "", b);
}
static int leave_slot(u32 id) { return id < 8 ? (int)id : id == 0x20 ? 8 : -1; }
/* (hle_hid.c npad_state, each connected controller's state the game reads) the A press, while it lasts */
static void leave_reads_tick(u64 now, int slot) {   /* (once a second while armed: how often the game read each controller) */
    if (slot >= 0) InterlockedIncrement(&leave_reads[slot]);
    if (!leave_reads_at) { leave_reads_at = now; return; }
    if (now - leave_reads_at < 1000000000ull) return;
    leave_reads_at = now;
    char t[120] = "";
    int k = 0;
    for (int i = 0; i < 9; i++) {
        LONG n = InterlockedExchange(&leave_reads[i], 0);
        if (n) k += snprintf(t + k, sizeof t - k, "%s%d x%ld", k ? ", " : "", i == 8 ? 0 : i + 1, (long)n);
    }
    int popup = popup_seen_ns && now - popup_seen_ns < 200000000ull;
    fprintf(stderr, "[leave] the game read controller%s %s in the last second (the popup %s)\n", strchr(t, ',') ? "s" : "", t[0] ? t : "none",
            popup ? "showing" : "not showing");
}
u64 leave_popup_buttons(u32 id) {
    u64 now = rt_now_ns();
    if (!leave_armed_ns || now - leave_armed_ns > 20000000000ull) return 0;
    int slot = leave_slot(id);
    leave_reads_tick(now, slot);
    if (leave_press_until && now < leave_press_until) {
        if (slot >= 0) InterlockedOr(&leave_got, 1L << slot);
        return 1ull;   /* (A) */
    }
    if (leave_press_until && now >= leave_press_until) { leave_press_until = 0; leave_press_said(); }
    int popup = popup_seen_ns && now - popup_seen_ns < 200000000ull;
    if (!popup) {
        if (leave_presses && !leave_gone_said) {
            leave_gone_said = 1;
            fprintf(stderr, "[leave] the game's popup is gone (after %d press%s)\n", leave_presses, leave_presses == 1 ? "" : "es");
        }
        return 0;
    }
    leave_gone_said = 0;
    if (leave_presses < LEAVE_PRESSES && now - popup_since_ns >= 700000000ull && (!leave_last_press || now - leave_last_press >= 1000000000ull)) {
        leave_presses++;
        leave_last_press = now;
        leave_press_until = now + 150000000ull;
        if (slot >= 0) InterlockedOr(&leave_got, 1L << slot);
        fprintf(stderr, "[leave] the game's popup answered: A pressed (%d of %d at most; the popup up %.1f s)\n", leave_presses, LEAVE_PRESSES,
                (double)(now - popup_since_ns) / 1e9);
        return 1ull;
    }
    return 0;
}
/* (hle_hid.c, after the rollback layer's look at the pad) whether the A given above is still there */
void leave_popup_after(u32 id, u64 buttons) {
    int slot = leave_slot(id);
    if (slot >= 0 && (buttons & 1ull) && (leave_got >> slot & 1)) InterlockedOr(&leave_kept, 1L << slot);
}
/* The menus on a wider picture (2026-12-15): every button and its text stay where the 16:9 screen
 * has them; the pictures behind them that reach the screen's left or right edge - the backgrounds, the main menu's
 * tiles and their frames, the side bar's panel, the help bar - are stretched out to the picture's edge on that side
 * (both sides for a full-screen one). A menu's pictures are images, so stretched they still fill their place; the
 * buttons' icons and text are other panes, left alone. Out of the fights, but not on the character select and the
 * stage select (their edge panels are portraits), nor while HDR runs (its menus are its own: left as they were).
 * The 2D of such a menu then reaches the whole picture (hud_wide_on, the renderer's 2D clip), and a pane the game
 * parks just past the screen's edge is parked as far past the picture's. SSBU_MENU_WIDE=0: menus in the 16:9 middle.
 * nn::ui2d's classes, by their vtables (RTTI): Pane 0x7104f3f810, Picture 0x7104f3fa38, TextBox 0x7104f3fc60,
 * Window 0x7104f3ff48. A pane's place in the screen: its parents' positions and scales (rotation left out: the tilted
 * menus turn a few degrees), and where its parent-relative origin (+0x5b bits 4-5) puts it in its parent's box. */
#define VT_PANE 0x7104f3f810ull
#define VT_PICTURE 0x7104f3fa38ull
#define VT_WINDOW 0x7104f3ff48ull
#define MENU_EDGE 120.0f   /* (a picture this near the screen's edge reaches it) */
static GuestFn *stage_select_orig;
static volatile u64 stage_select_at;
void stage_mouse_before(u64 scene);   /* (hle_cursor_mouse.c) */
void stage_mouse_after(u64 scene);
static void stage_select_update(Cpu *c) {
    u64 scene = c->x[0];
    stage_select_at = rt_now_ns();
    sel_sss_update(scene, 0);
    stage_mouse_before(scene);
    stage_select_orig(c);
    stage_mouse_after(scene);
    { void sel_sss_pictures(Cpu *, u64); sel_sss_pictures(c, scene); }   /* (hle_select_screens.c: the big pictures on bigger icons) */
}   /* (main+0x1b29cb0: its tokens' update) */
int select_screen_up(void);   /* (hle_cursor_mouse.c) */
int hdr_running(void);
static int menu_wide_now(void) {
    static int env = -1;
    if (env < 0) env = !(getenv("SSBU_MENU_WIDE") && *getenv("SSBU_MENU_WIDE") == '0');
    u64 now = rt_now_ns();
    return env && aspect_native() && display_aspect() > 16.0f / 9 + 0.01f && !*P(u64, 0x71052b8f00ull) &&
           (sel_on() || (!select_screen_up() && now - stage_select_at > 250000000ull)) && !hdr_running();   /* (hle_select_screens.c: those two's own rules) */
}
/* (hle_cursor_mouse.c) how far what a menu has at the 16:9 picture's edge is moved out, to the wider one's */
float menu_dock_shift(void) { return menu_wide_now() ? 960 * (menu_widening() - 1) : 0; }
/* where a child stands in its parent's box: its parent-relative origin (+0x5b bits 4-5: 1 the left edge, 2 the right) */
static float rel_origin(u64 child, u64 parent) {
    int h = *P(u8, child + 0x5b) >> 4 & 3;
    float w = *P(float, parent + 0x50);
    return h == 1 ? -w / 2 : h == 2 ? w / 2 : 0;
}
/* v, in the units of pane's parent, in the screen's */
static float to_screen(u64 pane, float v) {
    u64 c = pane;
    for (int d = 0; d < 24; d++) {
        u64 q = *P(u64, c + 0x18);
        if (!q) break;
        v = *P(float, q + 0x30) + *P(float, q + 0x48) * (v + rel_origin(c, q));
        c = q;
    }
    return v;
}
static int screen_box(u64 pane, float *L, float *R) {
    float l, r;
    if (!pane_extent(pane, &l, &r, 0)) return 0;
    float a = to_screen(pane, l), b = to_screen(pane, r);
    *L = fminf(a, b);
    *R = fmaxf(a, b);
    return *R > *L;
}
static void menu_said(const char *what, u64 pane, float L, float R, float L2, float R2) {
    static int n;
    static char seen[16384];
    char key[72];
    const char *name = P(char, pane + 0xb0);
    u64 parent = *P(u64, pane + 0x18);
    snprintf(key, sizeof key, "|%.30s<%.30s|", name, parent ? P(char, parent + 0xb0) : "");
    if (n >= 400 || strstr(seen, key) || strlen(seen) + strlen(key) >= sizeof seen) return;
    strcat(seen, key);
    n++;
    char chain[160];
    int k = 0;
    for (u64 q = parent; q && k < (int)sizeof chain - 40; q = *P(u64, q + 0x18)) k += snprintf(chain + k, sizeof chain - k, " < %.24s", P(char, q + 0xb0));
    printf("[menu-wide] %s %-24.24s %.0f..%.0f -> %.0f..%.0f%s\n", what, name, L, R, L2, R2, chain);
}
/* What the menu rules do with a pane (the owner's looks, 2026-12-15; the panes' names and places from build/menu_panes.txt:
 * every pane but the plain grouping ones is of a class of the game's own, so they are told apart by name):
 *   - DOCK: a screen-sized layer whose panes sit in the screen's right (or left) 260 px - the side bar (pic_00 >
 *     all_anim, its labels just past the edge) - is moved whole to the picture's edge, and stays there while it opens;
 *   - MOVE: a preview image against an edge (preview*, anim_preview: the Smash menu's art, Spirits' and Games & More's
 *     pictures at the left) or a tile's circle part (circle*) is moved to the picture's edge on that side, at its own
 *     size; and a text pane mostly past the screen's edge (txt, text: a menu's labels waiting off the screen) as far
 *     past the picture's;
 *   - STRETCH: a picture reaching the screen's left edge, or the right one or the side bar's place (240 px from it), is
 *     stretched out by the picture's extra width on that side: a leaf (the tiles' frames, the backgrounds) or a mask_
 *     (a main-menu tile's moving background under it, no text under it); text and icons (txt, text, icon, icn) never;
 *   - PARK: a pane right under the screen parked past its edge is parked past the picture's.
 * A pane under one these rules moved goes with it. Decided once a frame a pane (menu_kind_cached). */
enum { MK_NONE, MK_PARK, MK_DOCK, MK_MOVE, MK_STRETCH };
#define MENU_RIGHT 240.0f
static int textish(const char *n) {
    return strstr(n, "txt") || strstr(n, "text") || !strncmp(n, "icon", 4) || strstr(n, "icn") || strstr(n, "copyright");
}
static int text_under(u64 p, int depth, int *left) {   /* (a text pane anywhere under p) */
    for (u64 node = *P(u64, p + 0x28); node != p + 0x20 && --*left > 0; node = *P(u64, node + 8)) {
        u64 k = node - 8;
        if (textish(P(char, k + 0xb0)) || (depth < 12 && text_under(k, depth + 1, left))) return 1;
    }
    return *left <= 0;   /* (too many to look at: taken as having text) */
}
static u64 docked[32][2];   /* (layers docked: the pane and its first child, so a layer made again at the same place is told) */
static int in_preview(u64 pane) {   /* (a preview's own pieces: under set_preview_* or set_menu_preview_*, not a menu's _bg) */
    u64 q = *P(u64, pane + 0x18);
    for (int d = 0; q && d < 3; d++, q = *P(u64, q + 0x18)) {
        const char *n = P(char, q + 0xb0);
        size_t k = strlen(n);
        if ((!strncmp(n, "set_preview", 11) || !strncmp(n, "set_menu_preview", 16)) && !(k > 3 && !strcmp(n + k - 3, "_bg"))) return 1;
    }
    return 0;
}
/* (240 px from the right edge only on the main menu's tiles - under its menu group or the cursor's crs_frame - where the
 * side bar stands: elsewhere 120, as the left edge; the title screen's logo reaches 812) */
static float right_margin(u64 parent) {
    for (u64 q = parent; q; q = *P(u64, q + 0x18))
        if (!strcmp(P(char, q + 0xb0), "menu") || !strcmp(P(char, q + 0xb0), "crs_frame")) return MENU_RIGHT;
    return MENU_EDGE;
}
/* nn::ui2d's classes and the game's own (build/menu_panes.txt: the menus' pictures and text are classes of the game's,
 * 0x7105240748, 0x71052400d8 for the tiles' masks, 0x7105241320 for text, made from nn::ui2d's): told by their 5th
 * virtual function, nn::ui2d::Picture's (main+0x5eb80) or TextBox's (main+0x626f0), which they keep */
static int is_picture(u64 p) { u64 vt = *P(u64, p); return vt && *P(u64, vt + 0x20) == 0x710005eb80ull; }
static int is_text(u64 p) { u64 vt = *P(u64, p); return vt && *P(u64, vt + 0x20) == 0x71000626f0ull; }
static int menu_kind(u64 pane, float *L, float *R) {
    u64 parent = *P(u64, pane + 0x18);
    if (!parent || !(*P(u8, pane + 0x58) & 1) || !screen_box(pane, L, R) || (sel_on() && sel_pane(pane))) return MK_NONE;
    const char *name = P(char, pane + 0xb0);
    int leaf = *P(u64, pane + 0x28) == pane + 0x20;
    u64 first = leaf ? 0 : *P(u64, pane + 0x28);
    for (int i = 0; i < 32; i++)
        if (docked[i][0] == pane) {
            if (docked[i][1] == first) return MK_DOCK;
            docked[i][0] = 0;
        }
    int preview = !strncmp(name, "preview", 7) || !strncmp(name, "anim_preview", 12);
    if (*L >= 960 || *R <= -960) return screen_chain(parent) || preview || textish(name) ? MK_PARK : MK_NONE;
    /* (a main-menu tile made for ultrawide by a menu mod - mods/Ultrawide Main Menu: its mask and frame 1920 wider, the
     * outer end already at the 32:9 picture's edge - left as it is, not drawn out again, owner 2026-12-15) */
    if ((!strncmp(name, "mask", 4) || !strcmp(name, "frame")) && (*L < -1400 || *R > 1400)) return MK_NONE;
    for (u64 q = parent; q; q = *P(u64, q + 0x18)) {   /* (and what is in it: its moving background, which the mod widens) */
        float ql, qr;
        if (!strncmp(P(char, q + 0xb0), "mask", 4) && screen_box(q, &ql, &qr) && (ql < -1400 || qr > 1400)) return MK_NONE;
    }
    if (screen_chain(parent)) {   /* (right under the screen: a panel in the edge's band, or a screen-sized layer of one) */
        float l = *L, r = *R;
        if (!leaf && screen_like(pane) && fabsf(*P(float, pane + 0x30)) < 1) {
            float lo = 1e9f, hi = -1e9f;
            for (u64 node = *P(u64, pane + 0x28); node != pane + 0x20; node = *P(u64, node + 8)) {
                float cl, cr;
                if ((*P(u8, node - 8 + 0x58) & 1) && screen_box(node - 8, &cl, &cr)) { lo = fminf(lo, cl); hi = fmaxf(hi, cr); }
            }
            l = lo; r = hi;
        }
        if (l < r && (l >= 960 - 260 || r <= -960 + 260)) {
            for (int i = 0; i < 32; i++)
                if (!docked[i][0]) { docked[i][0] = pane; docked[i][1] = first; break; }
            return MK_DOCK;
        }
    }
    /* (the main menu's eShop/mods button and its cursor frame: at the right end of Online, by the side bar - moved whole,
     * not drawn out across Online, owner 2026-12-15) */
    if ((!strcmp(name, "eshop") || !strcmp(name, "eshop_frame")) && *L + *R > 0) return MK_MOVE;
    int left = *L <= -960 + MENU_EDGE, right = *R >= 960 - right_margin(parent);
    if (textish(name) || is_text(pane)) return fabsf((*L + *R) / 2) > 960 ? MK_MOVE : MK_NONE;
    if (left == right && !(left && *P(u64, pane) != VT_PANE)) return MK_NONE;   /* (neither edge; both: a picture is stretched) */
    if (left != right && (preview || in_preview(pane) || strstr(name, "circle"))) return MK_MOVE;   /* (an image, at its own size) */
    if (!is_picture(pane) || *P(float, pane + 0x48) <= 0) return MK_NONE;   /* (only pictures drawn out: not text, hit boxes, groups) */
    int budget = 400;
    if (!(leaf || (!strncmp(name, "mask", 4) && !text_under(pane, 0, &budget)))) return MK_NONE;
    return left != right && *R - *L <= 300 ? MK_MOVE : MK_STRETCH;   /* (a narrow piece against one edge: moved, not drawn out) */
}
static int menu_kind_cached(u64 pane, float *L, float *R) {
    static struct { u64 pane; u32 frame; int kind; float l, r; } cache[8192];
    u32 h = (u32)((pane >> 4) * 2654435761u) & 8191, f = menu_frame;
    if (cache[h].pane == pane && cache[h].frame == f) { *L = cache[h].l; *R = cache[h].r; return cache[h].kind; }
    int k = menu_kind(pane, L, R);
    cache[h].pane = pane; cache[h].frame = f; cache[h].kind = k; cache[h].l = *L; cache[h].r = *R;
    return k;
}
/* Each menu layout's tree, once, into build/menu_panes.txt (name, kind, shown, place in the screen): what the next round of
 * the menu rules is decided from (SSBU_DEBUG_MENU_PANES=1: some MB a start, added to the file) */
static void menu_dump(u64 root) {
    static int on = -1, roots;
    static u64 done[64];
    if (on < 0) on = getenv("SSBU_DEBUG_MENU_PANES") && *getenv("SSBU_DEBUG_MENU_PANES") == '1';
    if (!on || roots >= 64) return;
    for (int i = 0; i < roots; i++) if (done[i] == root) return;
    done[roots++] = root;
    FILE *f = fopen("build/menu_panes.txt", "a");
    if (!f) return;
    fprintf(f, "== layout root %#llx\n", (unsigned long long)root);
    u64 stack[64]; int depth[64], sp = 0, lines = 0;
    stack[sp] = root; depth[sp++] = 0;
    while (sp && lines < 6000) {
        u64 p = stack[--sp]; int d = depth[sp];
        float L = 0, R = 0;
        int have = *P(u64, p + 0x18) ? screen_box(p, &L, &R) : 0;
        u64 vt = *P(u64, p);
        const char *kind = vt == VT_PANE ? "pane" : vt == VT_PICTURE ? "pic" : vt == 0x7104f3fc60ull ? "text" : vt == VT_WINDOW ? "win" : "other";
        fprintf(f, "%*s%s [%s %#llx%s] x %.0f size %.0f x %.0f scale %.2f origin %u", d * 2, "", P(char, p + 0xb0), kind, (unsigned long long)vt, (*P(u8, p + 0x58) & 1) ? "" : ", hidden",
                *P(float, p + 0x30), *P(float, p + 0x50), *P(float, p + 0x54), *P(float, p + 0x48), *P(u8, p + 0x5b));
        if (have) fprintf(f, " screen %.0f..%.0f", L, R);
        fputc('\n', f);
        lines++;
        if (d >= 14) continue;
        u64 kids[64]; int nk = 0;
        for (u64 node = *P(u64, p + 0x28); node != p + 0x20 && nk < 64; node = *P(u64, node + 8)) kids[nk++] = node - 8;
        for (int i = nk - 1; i >= 0 && sp < 64; i--) { stack[sp] = kids[i]; depth[sp++] = d + 1; }
    }
    fclose(f);
}
/* How a picture reaches the picture's edge (the owner, 2026-12-15: drawn out, the tiles' curved inner edges pulled away
 * from the middle picture - each tile's fill and outline is one image, the curve part of it):
 *   - SM_STRETCH: the whole image drawn out (backgrounds, bars: nothing shaped in them);
 *   - SM_EXTEND: a main-menu tile's mask (its fill) keeps its image where it was, the curve against the middle exactly as
 *     the game draws it, and only grows outward: its texture coordinates go on past the image's edge on that side, where
 *     the game's clamped sampling repeats the image's last column - the tile's flat fill (pic_calc);
 *   - SM_CROP: a tile's outline (frame, the cursor's crs/csr frames, high_light) keeps its image where it was, cut at the
 *     screen's edge: its part past the 16:9 edge (its closing side) left out, so the fill runs on alone.
 * SSBU_MENU_FILL / SSBU_MENU_OUTLINE = stretch, extend or crop: the tiles' fills and outlines another way. */
enum { SM_STRETCH, SM_EXTEND, SM_CROP, SM_TWO };
static int menu_mode_env(const char *name, int dflt) {
    const char *e = getenv(name);
    return !e ? dflt : !strcmp(e, "stretch") ? SM_STRETCH : !strcmp(e, "extend") ? SM_EXTEND : !strcmp(e, "crop") ? SM_CROP :
           !strcmp(e, "two") ? SM_TWO : dflt;
}
static int stretch_mode(u64 pane) {
    static int fill = -1, outline = -1;
    /* (drawn out whole, the default again - the owner, 2026-12-15: the two-piece draw matched other pictures' draws too, the
     * tiles' text drawn out with them, and the tiles still stopped short; the other ways stay for trying) */
    if (fill < 0) { fill = menu_mode_env("SSBU_MENU_FILL", SM_STRETCH); outline = menu_mode_env("SSBU_MENU_OUTLINE", SM_STRETCH); }
    const char *n = P(char, pane + 0xb0);
    if (!strncmp(n, "mask", 4)) return fill;
    if (!strcmp(n, "frame") || strstr(n, "crs") || strstr(n, "csr") || !strncmp(n, "high_light", 10)) return outline;
    return SM_STRETCH;
}
/* SM_TWO (the default for the tiles, the owner's pick 2026-12-15): the tile drawn twice by the renderer - its inner half as
 * the game draws it, its outer half again drawn out to the picture's edge (gpu_aspect.c). The pane is left as it is; each
 * frame its Calculate says its box and where it reaches (pic_calc), and the renderer knows its draws by that box. */
/* Known by its draw's constants: the memory they are written to (nn::ui2d::Material's: the draw info's constant buffer
 * [+0xc8] -> +0x38, plus the material's offset +0x30 - main+0x53dc0), a new place each frame of the buffer's ring. */
static struct { volatile u64 cb, at; volatile float l, r, l2, r2; } menu_two[1024];
int menu_two_find(u64 cb, float *l, float *r, float *l2, float *r2) {
    if (!cb) return 0;
    u32 h = (u32)((cb >> 4) * 2654435761u) & 1023;
    u64 now = rt_now_ns();
    for (int k = 0; k < 16; k++, h = (h + 1) & 1023) {
        if (menu_two[h].cb != cb) continue;
        if (now - menu_two[h].at > 500000000ull) return 0;
        *l = menu_two[h].l; *r = menu_two[h].r; *l2 = menu_two[h].l2; *r2 = menu_two[h].r2;
        static volatile LONG said;
        if (InterlockedIncrement(&said) <= 12)   /* (the renderer found it: the first few, for the log) */
            fprintf(stderr, "[menu-wide] drawn in two pieces: the picture at %.0f..%.0f, out to %.0f..%.0f\n", *l, *r, *l2, *r2);
        return 1;
    }
    return 0;
}
/* (the renderer's draws not found: a draw whose constants sit near a said picture's, for the log - an offset learned) */
void menu_two_miss(u64 cb) {
    static volatile LONG said, calls;
    if (!cb || said >= 8 || (InterlockedIncrement(&calls) & 63)) return;   /* (one draw in 64 looked at) */
    u64 now = rt_now_ns();
    for (int i = 0; i < 1024; i++) {
        u64 c = menu_two[i].cb;
        if (!c || now - menu_two[i].at > 500000000ull || cb == c) continue;
        if (cb + 0x10000 > c && cb < c + 0x10000 && InterlockedIncrement(&said) <= 8) {
            fprintf(stderr, "[menu-wide] a draw's constants at %#llx, a two-piece picture's said at %#llx (%+lld)\n", (unsigned long long)cb,
                    (unsigned long long)c, (long long)(cb - c));
            return;
        }
    }
}
static void menu_two_say(u64 cb, float l, float r, float l2, float r2) {
    if (!cb) return;
    u32 h = (u32)((cb >> 4) * 2654435761u) & 1023;
    u64 now = rt_now_ns();
    for (int k = 0; k < 16; k++, h = (h + 1) & 1023)
        if (menu_two[h].cb == cb || now - menu_two[h].at > 1000000000ull) break;
    menu_two[h].cb = 0;
    menu_two[h].l = l; menu_two[h].r = r; menu_two[h].l2 = l2; menu_two[h].r2 = r2;
    menu_two[h].at = now;
    menu_two[h].cb = cb;
}
static u64 picture_constants(u64 pane, u64 info) {   /* (the picture's draw constants, where Calculate writes them) */
    u64 m = *P(u64, pane + 0xd8), b;
    if (!m || !info || !(b = *P(u64, info + 0xc8)) || !(b = *P(u64, b + 0x38))) return 0;
    return b + *P(u32, m + 0x30);
}
/* Which pane's picture has its constants where, for gpu_motion.c (motion_draw): said by each picture's Calculate at every
 * picture, on the workers that lay the layouts out - a place taken by one of them alone, by its address - and asked by the
 * drawing thread a picture or two later. One said long ago (the memory is a ring, used over and over) is not believed. */
enum { UP_N = 32768, UP_OLD = 12 };
static struct { volatile u64 cb, pane; volatile u32 at; } ui_pic[UP_N];
static void ui_pic_say(u64 cb, u64 pane) {
    u32 h = (u32)((cb >> 4) * 2654435761u) & (UP_N - 1), now = menu_frame;
    for (int k = 0; k < 24; k++, h = (h + 1) & (UP_N - 1)) {
        u32 at = ui_pic[h].at;
        if (ui_pic[h].cb != cb) {
            if (at && now - at <= UP_OLD) continue;
            if (!__sync_bool_compare_and_swap(&ui_pic[h].at, at, now)) continue;   /* (another has just taken it) */
        }
        ui_pic[h].cb = 0;
        __atomic_store_n(&ui_pic[h].pane, pane, __ATOMIC_RELEASE);
        ui_pic[h].at = now;
        __atomic_store_n(&ui_pic[h].cb, cb, __ATOMIC_RELEASE);
        return;
    }
}
u64 ui_draw_pane(u64 cb) {
    u32 h = (u32)((cb >> 4) * 2654435761u) & (UP_N - 1), now = menu_frame;
    for (int k = 0; k < 24; k++, h = (h + 1) & (UP_N - 1)) {
        u32 at = ui_pic[h].at;
        if (!at) return 0;   /* (never taken: it is not further on) */
        if (__atomic_load_n(&ui_pic[h].cb, __ATOMIC_ACQUIRE) == cb && now - at <= UP_OLD) return ui_pic[h].pane;
    }
    return 0;
}
/* the box a stretched picture is given (in the screen's units), and how */
static int stretch_target(u64 pane, float L, float R, float more, float *L2, float *R2) {
    int left = L <= -960 + MENU_EDGE, right = R >= 960 - right_margin(*P(u64, pane + 0x18)), mode = stretch_mode(pane);
    if (mode == SM_TWO && left && right) mode = SM_STRETCH;   /* (a full-width one: nothing shaped against the middle) */
    if (mode == SM_CROP) { *L2 = left ? fmaxf(L, -960) : L; *R2 = right ? fminf(R, 960) : R; }
    else { *L2 = left ? L - more : L; *R2 = right ? R + more : R; }
    return mode;
}
static GuestFn *pic_calc_orig;
/* nn::ui2d::Picture::Calculate (main+0x5efe0; the game's pictures and the tiles' masks end in it): it places the pane
 * (CalculateGlobalMatrixSelf: menu_place gives a stretched one its box) and writes its draw's constants, the texture
 * coordinates among them (+0xf1 how many sets, +0xf8 the sets: left-top, right-top, left-bottom, right-bottom, u v
 * each). An extended or cropped picture's u are moved for that write, so the image keeps its place in the new box. */
static void pic_calc(Cpu *c) {
    u64 pane = c->x[0];
    float g = menu_widening(), L, R;
    u64 tc = 0;
    int n = 0;
    float keep[8 * 8], L2 = 0, R2 = 0;
    int two = 0;
    if (g > 1.001f && *P(u64, pane + 0x18) && menu_wide_now() && menu_kind_cached(pane, &L, &R) == MK_STRETCH) {
        int ok = 1;
        for (u64 q = *P(u64, pane + 0x18); q && *P(u64, q + 0x18) && ok; q = *P(u64, q + 0x18)) {   /* (as menu_place: one moved above) */
            float l, r;
            ok = menu_kind_cached(q, &l, &r) == MK_NONE;
        }
        int mode = ok ? stretch_target(pane, L, R, 960 * (g - 1), &L2, &R2) : SM_STRETCH;
        n = *P(u8, pane + 0xf1);
        tc = *P(u64, pane + 0xf8);
        float a = to_screen(pane, 1) - to_screen(pane, 0);
        if (mode == SM_TWO && (L2 != L || R2 != R)) { two = 1; n = 0; }
        else if (mode != SM_STRETCH && R > L && n > 0 && n <= 8 && tc && (L2 != L || R2 != R)) {
            float el = (L - L2) / (R - L), er = (R2 - R) / (R - L);   /* (the left and right growth, in the image's widths) */
            if (a < 0) { float t = el; el = er; er = t; }   /* (a mirrored parent: the screen's left is the image's right) */
            float *u = P(float, tc);
            memcpy(keep, u, (size_t)n * 32);
            for (int k = 0; k < n; k++)
                for (int row = 0; row < 2; row++) {   /* (the top pair, then the bottom pair) */
                    float *lt = u + k * 8 + row * 4, *rt = lt + 2, ul = *lt, ur = *rt;
                    *lt = ul - (ur - ul) * el;
                    *rt = ur + (ur - ul) * er;
                }
        } else n = 0;
    }
    u64 info = c->x[1], mat = rt_refresh_mult > 1 || frame_rate_uneven() ? *P(u64, pane + 0xd8) : 0;
    u32 at_was = 0;
    if (mat) { at_was = *P(u32, mat + 0x30); *P(u32, mat + 0x30) = ~0u; }   /* (where its constants are: written by the game if it is drawn) */
    pic_calc_orig(c);
    if (mat) {
        if (*P(u32, mat + 0x30) == ~0u) *P(u32, mat + 0x30) = at_was;   /* (hidden: not drawn) */
        else { u64 cb = picture_constants(pane, info); if (cb) ui_pic_say(cb, pane); }
    }
    if (n) memcpy(P(float, tc), keep, (size_t)n * 32);
    if (two) menu_two_say(picture_constants(pane, info), L, R, L2, R2);   /* (after: this frame's place for them) */
}
/* The menu rules for one pane, before the game works out its place: x, sx what was changed (put back after) */
static void menu_place(u64 pane, float g, float **x, float *x0, float **sx, float *sx0) {
    if (!*P(u64, pane + 0x18)) { menu_dump(pane); return; }
    float L, R;
    for (u64 q = *P(u64, pane + 0x18); q && *P(u64, q + 0x18); q = *P(u64, q + 0x18))   /* (a parent moved or stretched: this goes with it) */
        if (menu_kind_cached(q, &L, &R) != MK_NONE) return;
    int kind = menu_kind_cached(pane, &L, &R);
    if (kind == MK_NONE) return;
    float o = to_screen(pane, 0), a = to_screen(pane, 1) - o;   /* (the parent's units in the screen's) */
    if (fabsf(a) < 1e-4f) return;
    float more = 960 * (g - 1);
    if (kind == MK_PARK || kind == MK_DOCK || kind == MK_MOVE) {
        float d = (kind == MK_PARK ? L >= 960 : L + R > 0) ? more : -more;   /* (MOVE: textish(...) and the rest by their middle's side) */
        *x = P(float, pane + 0x30);
        *x0 = **x;
        **x = *x0 + d / a;
        menu_said(kind == MK_PARK ? "parked" : kind == MK_DOCK ? "docked" : "moved", pane, L, R, L + d, R + d);
        return;
    }
    float L2, R2, l, r;
    int mode = stretch_target(pane, L, R, more, &L2, &R2);
    pane_extent(pane, &l, &r, 99);   /* (its own box: a mask's moving background under it is stretched with it) */
    if (r - l < 1e-3f || (L2 == L && R2 == R)) return;
    if (mode == SM_TWO) { menu_said("in two pieces", pane, L, R, L2, R2); return; }   /* (the renderer draws it: pic_calc says it) */
    float l2 = (L2 - o) / a, r2 = (R2 - o) / a;
    if (l2 > r2) { float t = l2; l2 = r2; r2 = t; }
    *sx = P(float, pane + 0x48);
    *sx0 = **sx;
    *x = P(float, pane + 0x30);
    *x0 = **x;
    **sx = *sx0 * (r2 - l2) / (r - l);
    int origin = *P(u8, pane + 0x5b) & 3;
    **x = origin == 1 ? l2 : origin == 2 ? r2 : (l2 + r2) / 2;
    menu_said(mode == SM_EXTEND ? "extended" : mode == SM_CROP ? "cropped" : "stretched", pane, L, R, L2, R2);
}
/* The main menu's line of help (layout main_menu_footer: foot_bg, a black bar 1920 x 116 along the bottom, and footer, the
 * text on it): its bar reaches over the lower edge of the Spirits and Online tiles. Settings > Theme > Main menu's help text
 * "low" (2026-12-23): the bar goes down until HELP_BAR of it is left, the text into that, just over the
 * screen's edge. Both slide in and out from below, so what is taken off is a fixed part: from where each rests (measured,
 * the first guess from the layout). How far down in the screen's units; 0: another pane, or as the game has it. */
#define HELP_BAR 56.0f
int menu_text_bar_low(void);   /* (gpu_menu.c) */
static float help_bar_down(u64 pane, u64 parent, const char *name) {
    if (name[0] != 'f' || name[1] != 'o' || name[2] != 'o' || !parent || *P(u64, parent + 0x18)) return 0;
    int text = !strcmp(name, "footer");
    if (!text && strcmp(name, "foot_bg")) return 0;
    static float down[2] = {60, 30}, last[2] = {1e9f, 1e9f};
    static int still[2], said[2];
    float y = *P(float, pane + 0x34), at = y;
    if (text) {   /* (where its line's middle is: footer > anim_txt_out > set_txt_01) */
        if (*P(u64, pane + 0x28) == pane + 0x20) return 0;
        u64 in = *P(u64, pane + 0x28) - 8;
        if (strncmp(P(char, in + 0xb0), "anim_txt", 8) || *P(u64, in + 0x28) == in + 0x20) return 0;
        at += *P(float, in + 0x34) + *P(float, *P(u64, in + 0x28) - 8 + 0x34);
    } else if (*P(float, pane + 0x54) < 90 || *P(float, pane + 0x54) > 150) return 0;
    if (!menu_text_bar_low() || hdr_running()) return 0;
    still[text] = fabsf(y - last[text]) < 0.01f ? still[text] + 1 : 0;
    last[text] = y;
    if (still[text] == 30) {   /* (at rest) */
        float want = text ? at + 540 - HELP_BAR / 2 : at + *P(float, pane + 0x54) / 2 + 540 - HELP_BAR;
        if (want >= 15 && want <= 90 && (!said[text] || want > down[text] + 0.5f)) {   /* (put away it rests lower: not that) */
            down[text] = want;
            said[text] = 1;
            printf("[menu] the main menu's help %s rests at y %.0f: %.0f lower\n", text ? "text" : "bar", at, want);
        }
    }
    return down[text];
}
/* ---- the stage editor (2026-12-25: the mouse as its cursor) ----
 * Its layout edit_stage_menu keeps every group of buttons right under the root, slid in from outside by an animation, and the
 * editor tests a press against where a button is laid out in the 16:9 picture. On a wider one the rules above took the groups by
 * where they stood at the moment, one by one, and the cursor itself near an edge; and what they had moved was still pressed where
 * it had been. So here by name, whole: the left groups against the picture's left edge, the right ones against its right, the
 * rest left alone; and hle_cursor_mouse.c puts the same groups there for the editor's own test. Its other layout,
 * edit_stage_pallet (the handles and boxes around what is being edited), marks places in the stage: never moved. */
int edit_pane_side(const char *n) {   /* (-1 left, 1 right) */
    static const char *left[] = {"pos_btn_maintool", "pos_btn_playing", "pos_submenu_material", "pos_submenu_draw", "pos_submenu_rail", "pos_submenu_accesory", "anim_L_00"},
                      *right[] = {"pos_help_btn", "pos_function", "nul_property", "pos_btn_save", "pos_btn_decide"};
    for (size_t i = 0; i < sizeof left / sizeof *left; i++) if (!strcmp(n, left[i])) return -1;
    for (size_t i = 0; i < sizeof right / sizeof *right; i++) if (!strcmp(n, right[i])) return 1;
    return strncmp(n, "set_parts_keyhelp_", 18) ? 0 : 1;
}
float edit_side_shift(void) {   /* (how far; 0 at 16:9, and where the menus are left as the game has them) */
    float g = display_aspect() / (16.0f / 9);
    if (g <= 1.001f) return 0;
    return hud_wide_now() ? 960 * (g - 1) : menu_wide_now() ? 960 * (menu_widening() - 1) : 0;
}
static int edit_layout(u64 root) {   /* (1 its menu, 2 its handles, 0 another; looked at once a frame) */
    static volatile u64 seen[256];
    u64 k = root | (u64)(menu_frame & 0x3fff) << 50;
    volatile u64 *s = &seen[(u32)((root >> 4) * 2654435761u) >> 24];
    u64 v = *s;
    if ((v & ~3ull) == k) return (int)(v & 3);
    int kind = 0, left = 48;
    for (u64 node = *P(u64, root + 0x28); node && node != root + 0x20 && left-- > 0 && !kind; node = *P(u64, node + 8)) {
        const char *n = P(char, node - 8 + 0xb0);
        kind = !strcmp(n, "pos_btn_maintool") ? 1 : !strcmp(n, "set_null_startpoint") ? 2 : 0;
    }
    *s = k | (u64)kind;
    return kind;
}
int edit_cursor_place(u64 pane, float *x, float *y);   /* (hle_cursor_mouse.c: the mouse's place now) */
int edit_groups_out(void);                             /* (the same: they are put there already, for the editor's test) */
static int edit_place(Cpu *c, u64 pane, u64 parent, const char *name) {
    if (!parent) return 0;
    u64 root = parent;
    for (int d = 0; d < 24; d++) { u64 q = *P(u64, root + 0x18); if (!q) break; root = q; }
    int kind = edit_layout(root);
    if (!kind) return 0;
    float *x = P(float, pane + 0x30), *y = P(float, pane + 0x34), x0 = *x, y0 = *y, nx = x0, ny = y0;
    if (kind == 1 && parent == root) {
        int side = edit_pane_side(name);
        if (side && !edit_groups_out()) nx = x0 + (float)side * edit_side_shift();
        else if (!side && !strcmp(name, "set_pointer_cursor")) edit_cursor_place(pane, &nx, &ny);
    }
    *x = nx; *y = ny;
    pane_place_orig(c);
    *x = x0; *y = y0;
    return 1;
}
static void pane_place(Cpu *c) {
    u64 pane = c->x[0], parent = *P(u64, pane + 0x18);
    float *x = NULL, x0 = 0, *sx = NULL, sx0 = 0, g = display_aspect() / (16.0f / 9);
    int on = hud_wide_now();
    const char *name = P(char, pane + 0xb0);
    leave_popup_pane(pane, parent, name);
    if (edit_place(c, pane, parent, name)) return;
    float down = help_bar_down(pane, parent, name);
    if (down) *P(float, pane + 0x34) -= down;   /* (put back after, as x) */
    if (!strncmp(name, "set_parts_btn_", 14)) { void menu_mouse_pane(u64, const char *); menu_mouse_pane(pane, name); }   /* (the main menu's tiles, for the mouse) */
    if (parent && !*P(u64, parent + 0x18) && !strcmp(name, "time") && *P(u64, 0x71052b8f00ull)) {
        /* The fight's timer (display.ini timer, the Display page's "Timer position"; any shape): placed by its own box
         * (256 px, its right edge its origin), which holds a two-digit minute too, so no time is ever cut off. Right is
         * the game's place, at the picture's corner; left keeps the same margin from the picture's left edge; center
         * centres the box; hidden folds it away. */
        int where = display_timer();
        float gw = on ? g : 1, half = 960 * gw, w = *P(float, pane + 0x50) * fabsf(*P(float, pane + 0x48)), l0, r0;
        pane_extent(pane, &l0, &r0, 99);   /* (depth 99: its own box, not its digits) */
        x = P(float, pane + 0x30);
        x0 = *x;
        if (where == TIMER_HIDDEN) { sx = P(float, pane + 0x48); sx0 = *sx; *sx = 0; }
        else if (where == TIMER_CENTER) *x = x0 - (l0 + r0) / 2;
        else if (where == TIMER_LEFT) *x = x0 + (-half + (960 - r0)) - l0;
        else *x = x0 + 960 * (gw - 1);
        (void)w;
        pane_place_orig(c);
        *x = x0;
        if (sx) *sx = sx0;
        return;
    }
    if (*P(u64, 0x71052b8f00ull) && !hud_over && !strcmp(name, "edge_y")) {
        /* The yellow frame of set_parts_edge (1990 x 1150), its border just past the screen's edges, where the
         * console never shows it: hidden in a fight's scene (its drawing keeps its 16:9 shape whatever its size or
         * scale says, so on a wider picture its border would stand at the 16:9 edges). At every shape, 16:9 too,
         * where it is off the screen anyway: hidden only while wider, the frames the game had placed before a
         * switch from 16:9 showed it for a moment (owner, 2026-11-14) */
        sx = P(float, pane + 0x48);
        sx0 = *sx;
        *sx = 0;
    }
    /* (the damage meters: static, owner. info_melee's p1..p4 for up to 4 fighters, p1_2 p2_2 p3_2 p4_2 p5..p8 for 5 to 8 - by the side
     * rules only the row's ends moved, P1 to the picture's edge (owner, 2026-11-15, 8 fighters); and the online waiting room's
     * row of player slots, info_waiting's trans_players: player_00 and _03 went to the picture's edges, the middle two stayed) */
    int meter = (name[0] == 'p' && name[1] >= '1' && name[1] <= '8' && (!name[2] || !strcmp(name + 2, "_2"))) ||
                (parent && !strcmp(P(char, parent + 0xb0), "trans_players"));
    /* (the tags - P1/CPU set_cursor_p1.., items' set_cursor_00.. - and their layer, 720p: placed by the game's world-to-screen
     * (hud_call), they follow what they mark. Moved by the side rules they jumped 330 px near the 16:9 edges, every tag of the
     * layer at once when one of them made the layer reach an edge: owner, 2026-11-14, all three views) */
    int tag = !strncmp(name, "set_cursor_", 11) || !strcmp(name, "720p");
    /* (the triple arrows, set_parts_arrow_l_00.. (and the right side's, whatever their name: set_parts_arrow_*) under the HUD's
     * root: three arrows the game puts a fixed way inside the 16:9 edge, on the off-screen fighter's side, x -752 or so. Dynamic
     * (owner, 2026-11-14): as far from the picture's edge as they were from the 16:9 one, in every view - they only say "a
     * fighter is off this side", where the bubble marks a place (and is custom: by view, gpu_aspect.c)) */
    int arrows = !strncmp(name, "set_parts_arrow_", 16) && parent && !*P(u64, parent + 0x18);   /* (not the menus' set_parts_arrow_l/_r, under anim_POP_00) */
    if (arrows && on && g > 1.001f) {
        x = P(float, pane + 0x30);
        x0 = *x;
        if (fabsf(x0) > 960 * 0.5f) *x = x0 + (x0 < 0 ? -1 : 1) * 960 * (g - 1);
    }
    /* (TIME!, the timeup layout: its two copies, timeup_anim_base_00 from the right and timeup_anim_add_00 from the left,
     * slide in from x +-1500 and collide at 0 into one word. The side rules took each, its blur lines trailing on its
     * side, for a panel against that edge and stopped it 960 x (widening - 1) short: two words (owner, 2026-11-14,
     * every view). Their x is widened instead: they start past the picture's edges and still meet in the middle) */
    int timeup = parent && !strcmp(P(char, parent + 0xb0), "timeup");
    /* (the vs screen before a fight, system/matchup: each fighter's background, set_panel_bg_00.. (960 x 1080 at x +-480
     * with two fighters), stays in the 16:9 view, the side areas open. Moved by the side rules they left a gap in the
     * middle; widened, they stretched (owner, 2026-11-15: open ends until there is a better idea) */
    int vs_bg = parent && !strncmp(name, "set_panel_bg_", 13);
    /* (menus a cursor walks: Training's pause menu - menu_L, its settings list and menu_L_staying's Exit (btn_finish,
     * hit_finish) - and the top bar's buttons, anim_T_00's button set_btn1_00.., and the online waiting room's
     * option_menu (its Leave: moved 960 px to the picture's edge, it could not be picked, owner 2026-11-28).
     * The side rules took the ones reaching the left edge (Exit, three of the five top buttons) to the picture's edge
     * and left the rest: the game picks the next item by where it is, so up from the list found nothing and Exit
     * could not be reached on any shape but 16:9 (owner, 2026-11-28). Their panes are not put against the
     * picture's edges; parked a screen away (the pause menu while the fight runs) they are parked a picture away, below) */
    int menu = 0;
    for (u64 q = parent; q && !menu; q = *P(u64, q + 0x18)) {
        const char *qn = P(char, q + 0xb0);
        menu = !strcmp(qn, "menu_L") || !strcmp(qn, "anim_T_00") || !strcmp(qn, "option_menu");
    }
    if (!strcmp(name, "menu_L") || !strcmp(name, "anim_T_00") || !strcmp(name, "option_menu")) menu = 1;
    if (timeup && on && g > 1.001f) {
        x = P(float, pane + 0x30);
        x0 = *x;
        *x = x0 * g;
    }
    if (parent && on && g > 1.001f && !meter && !tag && !arrows && !timeup && !vs_bg && screen_chain(parent) && strncmp(name, "set_parts_message_", 18) && !screen_group(pane)) {
        x = P(float, pane + 0x30);
        x0 = *x;
        if (screen_like(pane)) {
            *x = x0 * g;                              /* (a screen: parked one screen away stays one picture away) */
            /* (the popup's dimming, system/popup's set_bg_00 (2000 x 1160) under anim_BG_00, is stretched across the picture:
             * it dimmed only the 16:9 middle behind "End the game?" (owner, 2026-11-15). By name: every screen-sized fill
             * stretched the results wipe's still of the fight's last frame too, which already fills the picture (it reads the
             * wide picture, so the renderer does not squeeze it) - the damage meters spread out for a few frames after GAME!) */
            if (!sx && !strcmp(name, "set_bg_00") && !strcmp(P(char, parent + 0xb0), "anim_BG_00")) {
                sx = P(float, pane + 0x48);
                sx0 = *sx;
                *sx = sx0 * g;
            }
        } else {
            float l = 0, r = 0;
            if (!pane_extent(pane, &l, &r, 0)) l = r = 0;   /* (nothing visible under it: left where it is) */
            int right = r >= 960 - 120, left = l <= -960 + 120;
            if (l >= 960 || r <= -960) *x = x0 * g;                        /* (parked off the screen: off the picture) */
            /* (a menu's panes: not against the picture's edge - its cursor walks them by place. Put away, the menu is parked a
             * screen away by its screen-sized root (Training's pause menu while the fight runs), which the screen rule above
             * parks a picture away: left at a screen, the panel stood in the side area beside the fight, owner 2026-11-28) */
            else if (right != left && !menu) *x = x0 + (right ? 1 : -1) * 960 * (g - 1);   /* (against one edge: against the picture's) */
        }
    }
    if (!x && !sx && !on && g > 1.001f && menu_wide_now()) menu_place(pane, menu_widening(), &x, &x0, &sx, &sx0);
    static int moved_log = -1;   /* SSBU_DEBUG_PANES_MOVED=1 (HUD research): each pane name the side, arrow or TIME! rules move, once, with its parents */
    if (moved_log < 0) moved_log = getenv("SSBU_DEBUG_PANES_MOVED") != NULL;
    if (moved_log && x && *x != x0) {
        static char seen[4096];
        char key[40];
        snprintf(key, sizeof key, "|%.30s|", name);
        if (!strstr(seen, key) && strlen(seen) + strlen(key) < sizeof seen) {
            strcat(seen, key);
            char chain[200];
            int n = 0;
            for (u64 q = parent; q && n < (int)sizeof chain - 40; q = *P(u64, q + 0x18))
                n += snprintf(chain + n, sizeof chain - n, " < %.24s", P(char, q + 0xb0));
            printf("[panes] moved %-24.24s x %g -> %g (vt %#llx)%s\n", name, x0, *x, (unsigned long long)*P(u64, pane), chain);
            fflush(stdout);   /* (a test run is stopped, not ended: an unflushed line is lost) */
        }
    }
    static const char *want = (const char *)-1;   /* SSBU_DEBUG_PANES=<text> (HUD research): the panes whose name, or a parent's, holds it */
    if (want == (const char *)-1) want = getenv("SSBU_DEBUG_PANES");   /* (read once: this runs for every pane, every game, every frame) */
    if (want) {
        u64 q = pane; int under = 0;
        for (int d = 0; q && d < 10; d++, q = *P(u64, q + 0x18)) if (strstr(P(char, q + 0xb0), want)) under = 1;
        static u64 t, burst;
        if (under && rt_now_ns() - t > 3000000000ull) { t = rt_now_ns(); burst = t; }
        if (under && rt_now_ns() - burst < 50000000ull)
            printf("[panes] %-22.22s < %-18.18s vt %#llx vis %d a %u origin %u pos %g %g size %g %g scale %g\n", name, P(char, parent + 0xb0), (unsigned long long)*P(u64, pane),
                   *P(u8, pane + 0x58) & 1, *P(u8, pane + 0x59), *P(u8, pane + 0x5b) & 3, *P(float, pane + 0x30), *P(float, pane + 0x34), *P(float, pane + 0x50), *P(float, pane + 0x54), *P(float, pane + 0x48));
    }
    pane_place_orig(c);
    if (down) *P(float, pane + 0x34) += down;
    if (x) *x = x0;
    if (sx) *sx = sx0;
}
static void hook_hud_anchors(void) {
    u64 orig = rt_hook_function(0x71000589a0ull, rt_native(pane_place, "ultrawide HUD anchors"));
    if (orig) pane_place_orig = rt_lookup(orig);
    u64 calc = rt_hook_function(0x7100058700ull, rt_native(pane_calc, "ultrawide HUD placed again"));
    if (calc) pane_calc_orig = rt_lookup(calc);
    if (!calc) orig = 0;
    printf("[aspect] the HUD's panels at the picture's edges: %s (main+0x589a0)\n", orig ? "on" : "NOT hooked");
    u64 pc = rt_hook_function(0x710005efe0ull, rt_native(pic_calc, "menus' wide pictures: their image kept in place"));
    if (pc) pic_calc_orig = rt_lookup(pc);
    else printf("[aspect] nn::ui2d::Picture::Calculate not hooked: the menus' tiles are drawn out whole\n");
    u64 sss = rt_hook_function(0x7101b29cb0ull, rt_native(stage_select_update, "the stage select seen (menus' wide 2D)"));
    if (sss) stage_select_orig = rt_lookup(sss);
    else printf("[aspect] the stage select's update not hooked: its pictures may be stretched too\n");
}
static void hook_hud_projection(void) {
    int n = 0;
    for (u32 k = 0; k < NHUD; k++) {
        u64 orig = rt_hook_function(hud_proj_fns[k], rt_native(hud_wrappers[k], "ultrawide HUD projection"));
        if (orig) { hud_orig[k] = rt_lookup(orig); n++; }
    }
    printf("[aspect] the HUD's world-to-screen given 16:9: %d of %d functions\n", n, (int)NHUD);
}

#else
int net_match_now(void) { return 0; }   /* (macOS: held at 16:9) */
/* (nor is anything of the menus out at a wider picture's edges, or the online menus' popup answered) */
float menu_dock_shift(void) { return 0; }
float edit_side_shift(void) { return 0; }
int edit_pane_side(const char *n) { (void)n; return 0; }
u64 ui_draw_pane(u64 cb) { (void)cb; return 0; }
void leave_popup_arm(void) {}
#endif   /* (ultrawide) */

u32 rt_module_count(void);
u64 rt_module_base(u32 i);
int hdr_running(void) {   /* (HDR's plugin among the modules: ARCropolis loads it at the start) */
    static int found;
    static u64 looked;
    if (found) return 1;
    u64 now = rt_now_ns();
    if (looked && now - looked < 2000000000ull) return 0;
    looked = now;
    char a[96];
    for (u32 i = 0; i < rt_module_count(); i++)
        if (!strncmp(rt_describe(rt_module_base(i), a, sizeof a), "hdr+", 4)) {
            found = 1;
            printf("[aspect] HDR runs: its menus keep 16:9\n");
            return 1;
        }
    return 0;
}

#ifdef _WIN32
static LONG CALLBACK hunt_fault(EXCEPTION_POINTERS *e) {
    DWORD code = e->ExceptionRecord->ExceptionCode;
    if (code == EXCEPTION_SINGLE_STEP && hunt_rearm) {
        DWORD o;
        for (int i = 0; i < nhunt; i++)
            if (hunt[i].page == hunt_rearm && hunt[i].armed && !VirtualProtect(hunt_rearm, 4096, PAGE_READONLY, &o)) hunt[i].armed = 0;
        hunt_rearm = NULL;
        return EXCEPTION_CONTINUE_EXECUTION;
    }
    if (code != EXCEPTION_ACCESS_VIOLATION || e->ExceptionRecord->ExceptionInformation[0] != 1) return EXCEPTION_CONTINUE_SEARCH;
    u8 *a = (u8 *)e->ExceptionRecord->ExceptionInformation[1];
    for (int i = 0; i < nhunt; i++) {
        if (!hunt[i].armed || a < hunt[i].page || a >= hunt[i].page + 4096) continue;
        DWORD o;
        VirtualProtect(hunt[i].page, 4096, hunt[i].old, &o);
        u8 *m = (u8 *)G2H(hunt[i].at);
        if (a >= m && a < m + 96 && hunt_logged < 400) {
            void *frames[16];
            int n = unwind(*e->ContextRecord, frames, 16);
            u64 key = 0;
            char line[1024];
            int l = snprintf(line, sizeof line, "[hunt] write to %#llx +%#x:", (unsigned long long)hunt[i].at, (unsigned)(a - m));
            for (int k = 0, shown = 0; k < n && shown < 8 && l < (int)sizeof line - 64; k++) {
                char d[64];
                u64 gfn = guest_of_frame((u64)frames[k], k == 0);
                if (!gfn) continue;
                key = key * 1099511628211ull ^ gfn;
                l += snprintf(line + l, sizeof line - l, " %s", rt_describe(gfn, d, sizeof d));
                shown++;
            }
            int seen = 0;
            for (int s = 0; s < nseen; s++) seen |= hunt_seen[s] == key;
            if (!seen && nseen < 64) {
                hunt_seen[nseen++] = key;
                InterlockedIncrement(&hunt_logged);
                printf("%s\n", line);
                fflush(stdout);
            }
        }
        if (rt_now_ns() > hunt_until) { hunt[i].armed = 0; return EXCEPTION_CONTINUE_EXECUTION; }
        hunt_rearm = hunt[i].page;
        e->ContextRecord->EFlags |= 0x100;   /* (one instruction, then the page closes again) */
        return EXCEPTION_CONTINUE_EXECUTION;
    }
    return EXCEPTION_CONTINUE_SEARCH;
}

void rt_backtrace_thread(HANDLE thread, int max_frames) {
    void *frames[96];
    char name[96];
    CONTEXT ctx = {0};
    ctx.ContextFlags = CONTEXT_FULL;
    if (SuspendThread(thread) == (DWORD)-1) return;
    int n = GetThreadContext(thread, &ctx) ? unwind(ctx, frames, 96) : 0;
    ResumeThread(thread);
    static int host_frames = -1;
    if (host_frames < 0) host_frames = getenv("SSBU_HOST_FRAMES") != NULL;
    u64 image = (u64)GetModuleHandleW(NULL);
    for (int i = 0, shown = 0; i < n && shown < max_frames; i++) {
        u64 guest = guest_of_frame((u64)frames[i], i == 0);   /* (frames[0]: its context's pc) */
        if (!guest) {
            if (host_frames && (u64)frames[i] - image < 0x40000000ull) fprintf(stderr, "      [host +%#llx]\n", (u64)frames[i] - image);
            else if (host_frames) {
                HMODULE mod = NULL;
                char path[MAX_PATH] = "?";
                GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                                   (LPCSTR)frames[i], &mod);
                if (mod) GetModuleFileNameA(mod, path, sizeof path);
                const char *base = strrchr(path, '\\');
                fprintf(stderr, "      [%s +%#llx]\n", base ? base + 1 : path, (u64)frames[i] - (u64)mod);
            }
            continue;
        }
        fprintf(stderr, "      %s\n", rt_describe(guest, name, sizeof name));
        shown++;
    }
}

/* A host fault inside recompiled code is a guest fault: report where, and what it touched.
 * The report is written by a thread of its own, the faulting one only waits: its stack may be
 * what ran out - and after a stack overflow, too little of it is left for writing a report (on
 * the graphics driver's threads, whose stacks are 64 KB, there is no room to keep for one). */
static struct { HANDLE go; EXCEPTION_POINTERS *e; DWORD tid; Cpu *cpu; } fault;   /* cpu: the faulting thread's guest registers; NULL: not a thread of the game's */
extern __thread Cpu *rt_thread_cpu;   /* kernel.c */
Cpu *rt_fiber_cpu(void);              /* hle_fiber.c */
void (*rt_crash_state_hook)(char *b, size_t n, const void *kthread);   /* hle_rb_state.c, once there is a savestate: how the rollback stood */

int kernel_fault_report(void (*line)(const char *), u64 g);    /* (kernel.c) */
void kernel_thread_states(void (*line)(const char *text));     /* (kernel.c) */
int profile_dump_threads(void (*line)(const char *text));      /* (debug_profile.c) */

#define CRASH_OUT out
#include "crash_address.h"   /* (crash_unknown_address: an address no loaded module holds, under "host pc") */
static int unknown_address_on(void) {   /* SSBU_CRASH_UNLOADED=0: not, as before */
    const char *v = getenv("SSBU_CRASH_UNLOADED");
    return !(v && v[0] == '0');
}

static _Noreturn void crash_report(EXCEPTION_POINTERS *e, DWORD tid) {
    DWORD code = e->ExceptionRecord->ExceptionCode;
    char name[96], report[MAX_PATH];
    fflush(stdout);
    report_open("crash", report, sizeof report);
    /* (the guest frames, now: the first line names a plugin among them, crash_blame. Taken under a guard - a stack
     * too broken to walk leaves them out, and the report goes on) */
    void *frames[62];
    volatile int nframes = 0;
    rt_probing = 1;
    __try {
        nframes = unwind(*e->ContextRecord, frames, 62);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        nframes = 0;
    }
    rt_probing = 0;
    out("\n*** host exception %#lx%s during %s", code, code == EXCEPTION_STACK_OVERFLOW ? " (stack overflow)" : "", phase);
    if (code == EXCEPTION_ACCESS_VIOLATION)
        out(": %s address %s", e->ExceptionRecord->ExceptionInformation[0] == 8 ? "executing" : e->ExceptionRecord->ExceptionInformation[0] ? "writing" : "reading",
            rt_describe(e->ExceptionRecord->ExceptionInformation[1], name, sizeof name));
    crash_blame(frames, nframes, 1, code == EXCEPTION_ACCESS_VIOLATION && e->ExceptionRecord->ExceptionInformation[0] == 0 &&
                                        e->ExceptionRecord->ExceptionInformation[1] < 0x1000);
    out("\n");
    if (rt_romfs_warning[0]) out("%s\n", rt_romfs_warning);   /* (hle_fs.c: wrong game data can be the cause) */
    /* (an address in guest memory that is not mapped: what the kernel's map says, and its recent changes there - the
     * r9n_1 crash, an alias address read on the character select screen while not committed) */
    u64 fault_addr = code == EXCEPTION_ACCESS_VIOLATION ? (u64)e->ExceptionRecord->ExceptionInformation[1] : 0;
    if (fault_addr) {
        out("memory at the address:\n");
        if (!kernel_fault_report(out_line, H2G((void *)(uintptr_t)fault_addr))) out("  not a guest address\n");
    }
    /* where on the host: the faulting instruction's module and offset (symbolize with tools/dev/hostsym.py) */
    HMODULE mod = NULL;
    char modname[MAX_PATH] = "?";
    u64 pc = (u64)e->ExceptionRecord->ExceptionAddress;
    if (GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCSTR)pc, &mod))
        GetModuleFileNameA(mod, modname, sizeof modname);
    WCHAR *desc = NULL;   /* (which thread: unnamed ones are the system's or the driver's) */
    HANDLE thread = OpenThread(THREAD_QUERY_LIMITED_INFORMATION, FALSE, tid);
    if (thread && FAILED(GetThreadDescription(thread, &desc))) desc = NULL;
    out("host pc %#llx: %s +%#llx (thread %lu%s%ls)\n", pc, strrchr(modname, '\\') ? strrchr(modname, '\\') + 1 : modname,
        pc - (u64)mod, tid, desc && desc[0] ? ", " : "", desc && desc[0] ? desc : L"");
    if (rt_crash_module_hook) rt_crash_module_hook(strrchr(modname, '\\') ? strrchr(modname, '\\') + 1 : modname);
    if (desc) LocalFree(desc);
    if (thread) CloseHandle(thread);
    {   /* (r22_1: the registers, and the stack's words either side of the stack pointer: a return through a wrong stack pointer shows there) */
        const CONTEXT *x = e->ContextRecord;
        out("  rax %#llx rcx %#llx rdx %#llx rbx %#llx rsp %#llx rbp %#llx rsi %#llx rdi %#llx\n  r8 %#llx r9 %#llx r10 %#llx r11 %#llx r12 %#llx r13 %#llx r14 %#llx r15 %#llx\n",
            x->Rax, x->Rcx, x->Rdx, x->Rbx, x->Rsp, x->Rbp, x->Rsi, x->Rdi, x->R8, x->R9, x->R10, x->R11, x->R12, x->R13, x->R14, x->R15);
        MEMORY_BASIC_INFORMATION mi;
        u64 lo = x->Rsp - 0xC0, hi = x->Rsp + 0x80;
        int stack_ok = VirtualQuery((void *)(uintptr_t)lo, &mi, sizeof mi) && mi.State == MEM_COMMIT && !(mi.Protect & (PAGE_GUARD | PAGE_NOACCESS))
                       && (u64)(uintptr_t)mi.BaseAddress + mi.RegionSize >= hi;
        if (stack_ok)
            for (u64 a = lo; a < hi; a += 32)
                out("  stack %+5lld: %#llx %#llx %#llx %#llx\n", (long long)(a - x->Rsp), *(u64 *)(uintptr_t)a, *(u64 *)(uintptr_t)(a + 8), *(u64 *)(uintptr_t)(a + 16), *(u64 *)(uintptr_t)(a + 24));
        /* (v0.5.5) code or data in no loaded module - a return into a hook whose DLL was unloaded (a 0.5.4 report:
         * "? +0x7ff9..." and nothing more): what the memory there is, and the DLLs unloaded so far (crash_unknown_address) */
        u64 data = code == EXCEPTION_ACCESS_VIOLATION && fault_addr >= 0x10000 && fault_addr != pc && !crash_in_module(fault_addr)
                   && !(fault_addr >= RT_MEMBASE && fault_addr - RT_MEMBASE < ASPACE_SIZE) ? fault_addr : 0;
        if (unknown_address_on() && (!mod || data)) { rt_probing = 1; crash_unknown_address(mod ? 0 : pc, data, stack_ok ? lo : 0, hi); rt_probing = 0; }
    }
    {   /* and the host frames above it (guarded, as unwind: a stack that cannot be walked ends these lines, not the report) */
        CONTEXT ctx = *e->ContextRecord;
        rt_probing = 1;
        __try {
            for (int i = 0; i < 24; i++) {
                DWORD64 image;
                PRUNTIME_FUNCTION f = RtlLookupFunctionEntry(ctx.Rip, &image, NULL);
                if (!f) break;
                void *handler;
                DWORD64 establisher;
                RtlVirtualUnwind(UNW_FLAG_NHANDLER, image, ctx.Rip, f, &ctx, &handler, &establisher, NULL);
                if (!ctx.Rip) break;
                mod = NULL;
                strcpy(modname, "?");
                if (GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCSTR)ctx.Rip, &mod))
                    GetModuleFileNameA(mod, modname, sizeof modname);
                out("  host frame %s +%#llx\n", strrchr(modname, '\\') ? strrchr(modname, '\\') + 1 : modname, ctx.Rip - (u64)mod);
            }
        } __except (EXCEPTION_EXECUTE_HANDLER) {
        }
        rt_probing = 0;
    }
    gfx_report_compiles(out_line);   /* (a fault in the driver's shader compiler names the program) */
    print_frames(frames, nframes, 1);   /* from the faulting frame (taken above) */
    if (rt_crash_state_hook) {
        char state[512] = "";
        rt_probing = 1;
        __try {
            rt_crash_state_hook(state, sizeof state, fault.cpu ? fault.cpu->thread : NULL);
        } __except (EXCEPTION_EXECUTE_HANDLER) {
            state[0] = 0;
        }
        rt_probing = 0;
        if (state[0]) out("%s\n", state);
    }
    if (fault_addr) {   /* (the other threads too: who else was at work on that memory) */
        out("\nGuest threads:\n");
        kernel_thread_states(out_line);
        out("\nEvery other thread's stack (innermost first):\n");
        profile_dump_threads(out_line);
    }
    char dump[MAX_PATH];
    snprintf(dump, sizeof dump, "%.*s.dmp", (int)strlen(report) - 4, report);
    int dumped = report_file != INVALID_HANDLE_VALUE && rt_write_dump(dump, tid, e, 100000);
    if (report_file != INVALID_HANDLE_VALUE) out("report: %s%s%s\n", report, dumped ? "; minidump: " : "", dumped ? dump : "");
    if (report_file != INVALID_HANDLE_VALUE) CloseHandle(report_file);
    fflush(stderr);
    ExitProcess(5);
}

static DWORD WINAPI crash_reporter(void *unused) {
    (void)unused;
    SetThreadDescription(GetCurrentThread(), L"crash reporter");
    WaitForSingleObject(fault.go, INFINITE);
    crash_report(fault.e, fault.tid);
}

static void crash_reporter_start(void) {
    fault.go = CreateEventW(NULL, FALSE, FALSE, NULL);
    HANDLE t = fault.go ? CreateThread(NULL, 0, crash_reporter, NULL, 0, NULL) : NULL;
    if (t) CloseHandle(t);
    else fault.go = NULL;
}

static LONG WINAPI on_fault(EXCEPTION_POINTERS *e) {
    DWORD code = e->ExceptionRecord->ExceptionCode;
    if (rt_probing) return EXCEPTION_CONTINUE_SEARCH;
    if (code != EXCEPTION_ACCESS_VIOLATION && code != EXCEPTION_ILLEGAL_INSTRUCTION && code != EXCEPTION_STACK_OVERFLOW &&
        code != EXCEPTION_INT_DIVIDE_BY_ZERO && code != EXCEPTION_IN_PAGE_ERROR)
        return EXCEPTION_CONTINUE_SEARCH;
    static volatile LONG faulting;
    if (InterlockedExchange(&faulting, 1)) {   /* another thread is reporting its fault: let it finish */
        Sleep(90000);
        TerminateProcess(GetCurrentProcess(), 6);
    }
    fault.e = e;
    fault.tid = GetCurrentThreadId();
    fault.cpu = rt_thread_cpu;   /* (only the game's threads have it: a driver's own fiber is not asked) */
    if (fault.cpu) { Cpu *f = rt_fiber_cpu(); if (f) fault.cpu = f; }
    if (fault.go && SetEvent(fault.go)) for (;;) Sleep(INFINITE);   /* (the reporter ends the process) */
    crash_report(e, fault.tid);
}

/* (v0.5.5) The last chance, without Windows Error Reporting: what on_fault does not take, one line in play.log before
 * the process ends - the code, its name, where (module +offset) and which thread - written with WriteFile from a
 * stack buffer (no heap: it may be what broke, no C runtime lock: a thread may hold it). Then the search goes on, and
 * the process ends with that code: the launcher, finding no report file, sends one made from the exit code and the end
 * of play.log (OpenSmash.Core ExitCodeReport.cs).
 *   covered, by on_fault (a report file): access violations, illegal instructions, stack overflows (while the
 *     reporter's own thread can still run), integer division by zero, in-page errors;
 *   covered here (a line in play.log): heap corruption (0xC0000374, raised as an exception by the heap), the
 *     assertion and fail-fast exceptions (0xC0000420, 0xC0000602), a callback's fatal exception (0xC000041D), seen
 *     first by a vectored handler; and any other exception nothing handles (a C++ exception out of a driver, a
 *     breakpoint): the unhandled-exception filter, unless a library put its own in front later;
 *   NOT catchable in the process: __fastfail (0xC0000409: /GS's stack buffer checks, Control Flow Guard, the C
 *     runtime's invalid-parameter and abort() paths, drivers' own checks) ends it in the kernel with no handler
 *     run; TerminateProcess from outside (Task Manager, taskkill, an anti-virus, a driver's watchdog), the
 *     system's out-of-memory end, a power loss. Only the launcher's exit-code report sees those.
 * OPENSMASH_EXIT_REPORT=0: none of this (nor play.log's flush once a second: host_main), as before. */
static int exit_report_on(void) {
    const char *v = getenv("OPENSMASH_EXIT_REPORT");
    return !(v && (!strcmp(v, "0") || !_stricmp(v, "off")));
}
static void last_chance_line(EXCEPTION_POINTERS *e, const char *how) {
    static volatile LONG once;
    if (InterlockedExchange(&once, 1)) return;
    DWORD code = e->ExceptionRecord->ExceptionCode;
    const char *name = code == 0xC0000374 ? "heap corruption" : code == 0xC0000409 ? "stack buffer overrun" : code == 0xC0000420 ? "assertion failure"
                       : code == 0xC0000602 ? "fail-fast exception" : code == 0xC000041D ? "fatal exception in a callback" : code == 0xE06D7363 ? "C++ exception"
                       : code == 0x80000003 ? "breakpoint" : code == EXCEPTION_ACCESS_VIOLATION ? "access violation" : "exception";
    u64 pc = (u64)e->ExceptionRecord->ExceptionAddress;
    HMODULE mod = NULL;
    char modname[MAX_PATH] = "?", line[640];
    if (GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, (LPCSTR)pc, &mod))
        GetModuleFileNameA(mod, modname, sizeof modname);
    const char *base = strrchr(modname, '\\') ? strrchr(modname, '\\') + 1 : modname;
    int n = snprintf(line, sizeof line, "\n*** last chance (%s): exception %#lx (%s) at %s +%#llx, thread %lu, during %s; no crash report "
                     "(the launcher sends one from the exit code)\n", how, code, name, base, pc - (u64)mod, GetCurrentThreadId(), phase);
    DWORD wrote;
    if (n > 0) WriteFile(GetStdHandle(STD_ERROR_HANDLE), line, (DWORD)(n < (int)sizeof line ? n : (int)sizeof line - 1), &wrote, NULL);
}
/* (0.6.4) Two of the fail-fasts do pass through this program's C runtime first: abort(), and a C function given an argument it
 * refuses. Each says who called it - module +offset, up to 10 callers, and the thread - with WriteFile from the stack, as above, and
 * the process then ends as it did: abort() goes on to its own fail-fast (7) when the handler returns; for the other the C runtime's own
 * default is __fastfail(FAST_FAIL_INVALID_ARG), called here (a handler that returned would let the program run on). Nothing runs
 * until one of them happens. Not seen: /GS, and the libraries with a C runtime of their own (Discord's, SDL3, the drivers): Windows'
 * event names those, which the launcher reads (OpenSmash.Core FaultEvent.cs). */
static void end_line(const char *what) {
    static volatile LONG once;
    if (InterlockedExchange(&once, 1)) return;
    void *pc[10];
    char line[1600];
    int count = RtlCaptureStackBackTrace(2, 10, pc, NULL), n = snprintf(line, sizeof line, "\n*** %s, thread %lu, during %s; called from", what, GetCurrentThreadId(), phase);
    for (int i = 0; i < count && n > 0 && n < (int)sizeof line - 120; i++) {
        MEMORY_BASIC_INFORMATION m = {0};
        char name[MAX_PATH] = "?";
        VirtualQuery(pc[i], &m, sizeof m);
        if (m.Type == MEM_IMAGE) K32GetMappedFileNameA(GetCurrentProcess(), pc[i], name, sizeof name);   /* (not GetModuleFileName: it waits for the loader's lock) */
        const char *base = strrchr(name, '\\') ? strrchr(name, '\\') + 1 : name;
        n += snprintf(line + n, sizeof line - n, "%s %.60s +%#llx", i ? "," : "", base, (u64)pc[i] - (u64)m.AllocationBase);
    }
    if (n > 0 && n < (int)sizeof line - 1) line[n++] = '\n';
    DWORD wrote;
    if (n > 0) WriteFile(GetStdHandle(STD_ERROR_HANDLE), line, (DWORD)(n < (int)sizeof line ? n : (int)sizeof line - 1), &wrote, NULL);
}
static void on_abort(int sig) { (void)sig; end_line("abort()"); }
static void on_invalid_parameter(const wchar_t *e, const wchar_t *f, const wchar_t *file, unsigned line, uintptr_t r) {
    (void)e; (void)f; (void)file; (void)line; (void)r;   /* (a release C runtime gives none of them) */
    end_line("invalid parameter to a C function");
    __fastfail(5 /* FAST_FAIL_INVALID_ARG */);
}
/* (0.6.4) What Windows holds this process to, which a player's own settings can add to (Exploit protection), and the Windows it is: one
 * line at the start. Control Flow Guard forced on ended the game at a fight's first rollback (hle_rb_state.c limits_scratch) with
 * nothing in the log that told such a PC from another. */
static void protections_line(void) {
    static const struct { int policy; const char *name; } P[] = {{ProcessControlFlowGuardPolicy, "control flow guard"}, {ProcessUserShadowStackPolicy, "shadow stack"},
        {ProcessStrictHandleCheckPolicy, "strict handles"}, {ProcessDynamicCodePolicy, "dynamic code"}};
    LONG (WINAPI *version)(OSVERSIONINFOW *) = (LONG (WINAPI *)(OSVERSIONINFOW *))(void *)GetProcAddress(GetModuleHandleA("ntdll.dll"), "RtlGetVersion");
    OSVERSIONINFOW v = {sizeof v};
    DWORD rev = 0, size = sizeof rev;
    if (version) version(&v);
    HMODULE adv = LoadLibraryA("advapi32.dll");   /* (not among the libraries linked) */
    LSTATUS (WINAPI *value)(HKEY, LPCSTR, LPCSTR, DWORD, DWORD *, void *, DWORD *) = adv ? (LSTATUS (WINAPI *)(HKEY, LPCSTR, LPCSTR, DWORD, DWORD *, void *, DWORD *))(void *)GetProcAddress(adv, "RegGetValueA") : NULL;
    if (value) value(HKEY_LOCAL_MACHINE, "SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion", "UBR", RRF_RT_REG_DWORD, NULL, &rev, &size);
    fprintf(stderr, "[host] Windows build %lu, revision %lu; protections:", v.dwBuildNumber, rev);
    for (int i = 0; i < 4; i++) {
        DWORD f = 0;
        if (GetProcessMitigationPolicy(GetCurrentProcess(), P[i].policy, &f, sizeof f)) fprintf(stderr, "%s %s %#lx", i ? "," : "", P[i].name, f);
        else fprintf(stderr, "%s %s ?", i ? "," : "", P[i].name);
    }
    fprintf(stderr, "\n");
}
static LONG WINAPI last_chance_first(EXCEPTION_POINTERS *e) {   /* (a vectored handler, the last one: codes that always end the process) */
    DWORD code = e->ExceptionRecord->ExceptionCode;
    if (!rt_probing && (code == 0xC0000374 || code == 0xC0000409 || code == 0xC0000420 || code == 0xC0000602 || code == 0xC000041D))
        last_chance_line(e, "first");
    return EXCEPTION_CONTINUE_SEARCH;
}
static LONG WINAPI last_chance_unhandled(EXCEPTION_POINTERS *e) {   /* (nothing handled it: the process ends with its code) */
    last_chance_line(e, "unhandled");
    return EXCEPTION_CONTINUE_SEARCH;
}
#else
/* ---- Linux and macOS: faults come through signals; other threads' stacks through a signal
 * (Linux) or by stopping the thread (macOS) ------------------------------------------------ */
#include <dlfcn.h>
#include <execinfo.h>
#include <signal.h>
#ifndef __APPLE__
#include <semaphore.h>
#include <sys/syscall.h>
#include <ucontext.h>
#endif

int rt_ww_fault(void *address);        /* (linux/win32.c; macos/memory.c) a write the protecting write watch takes */
#ifdef __linux__
int rt_veh_fault(void *address, u64 pc, u64 sp);   /* (linux/win32.c) a write a registered exception handler takes */
#endif
void rt_thread_signal_stack(void);

static void host_frame(const char *indent, void *pc) {   /* "[module +offset]" */
    Dl_info di;
    if (dladdr(pc, &di) && di.dli_fname) {
        const char *base = strrchr(di.dli_fname, '/');
        out("%s[%s +%#llx]%s%s\n", indent, base ? base + 1 : di.dli_fname, (u64)pc - (u64)di.dli_fbase,
            di.dli_sname ? " " : "", di.dli_sname ? di.dli_sname : "");
    } else out("%s[%#llx]\n", indent, (u64)pc);
}

#ifdef __APPLE__
/* A frame walk's second frame is the link register when the innermost function had not saved it:
 * not a frame of its own when it points back into that same (recompiled) function. (Allocates
 * and locks nothing: also for a stopped thread. lr is a return address, looked up as its call: as
 * it is, a caller that ended in its call to the innermost function, placed right after it, would
 * be taken for that function and dropped.) */
static int walk_frames(u64 pc, u64 lr, u64 fp, void **frames, int max) {
    int n = rt_frame_walk(pc, lr, fp, frames, max);
    if (n > 1 && (u64)frames[1] == lr && guest_of(pc) && guest_of_frame(lr, 0) == guest_of(pc)) {
        memmove(frames + 1, frames + 2, sizeof *frames * (size_t)(n - 2));
        n--;
    }
    return n;
}

/* Another thread's frames: it is stopped, its registers read and its frame pointers followed,
 * then it goes on (rt_frame_walk: no signal, nothing taken that it might hold). */
void rt_backtrace_thread(HANDLE thread, int max_frames) {
    RtTid tid = rt_thread_tid(thread);
    if (!tid) return;
    void *frames[96];
    int n, self = tid == pthread_mach_thread_np(pthread_self());   /* (another thread's walk starts at its pc; this one's are all return addresses) */
    u64 pc = 0, lr = 0;
    if (self) n = CaptureStackBackTrace(0, 96, frames, NULL);
    else if ((n = rt_thread_frames(tid, frames, 96, &pc, &lr)) > 1 && (u64)frames[1] == lr && guest_of(pc) && guest_of_frame(lr, 0) == guest_of(pc)) {
        memmove(frames + 1, frames + 2, sizeof *frames * (size_t)(n - 2));   /* (as walk_frames) */
        n--;
    }
    static int host_frames = -1;
    if (host_frames < 0) host_frames = getenv("SSBU_HOST_FRAMES") != NULL;
    char name[96];
    for (int i = 0, shown = 0; i < n && shown < max_frames; i++) {
        u64 guest = guest_of_frame((u64)frames[i], i == 0 && !self);
        if (!guest) { if (host_frames) host_frame("      ", frames[i]); continue; }
        fprintf(stderr, "      %s\n", rt_describe(guest, name, sizeof name));
        shown++;
    }
}
#else
/* Another thread's frames: it is interrupted and records its own stack. */
#define SIG_BACKTRACE (SIGRTMIN + 2)
static void *bt_frames[96];
static volatile int bt_count;
static sem_t bt_done;

static void on_backtrace_signal(int sig, siginfo_t *si, void *uc) {
    (void)sig; (void)si; (void)uc;
    int saved = errno;
    bt_count = backtrace(bt_frames, 96);
    sem_post(&bt_done);
    errno = saved;
}

void rt_backtrace_thread(HANDLE thread, int max_frames) {
    static pthread_mutex_t lock = PTHREAD_MUTEX_INITIALIZER;
    pid_t tid = rt_thread_tid(thread);
    if (!tid) return;
    pthread_mutex_lock(&lock);
    while (sem_trywait(&bt_done) == 0) {}   /* (an answer that came after its wait gave up) */
    bt_count = 0;
    struct timespec until;
    clock_gettime(CLOCK_REALTIME, &until);
    until.tv_nsec += 250000000L;
    if (until.tv_nsec >= 1000000000L) { until.tv_sec++; until.tv_nsec -= 1000000000L; }
    if (syscall(SYS_tgkill, getpid(), tid, SIG_BACKTRACE) == 0 && sem_timedwait(&bt_done, &until) == 0) {
        static int host_frames = -1;
        if (host_frames < 0) host_frames = getenv("SSBU_HOST_FRAMES") != NULL;
        char name[96];
        for (int i = 2, shown = 0; i < bt_count && shown < max_frames; i++) {   /* (past the handler and the signal frame) */
            u64 guest = guest_of_frame((u64)bt_frames[i], i == 2);   /* (bt_frames[2]: where the signal stopped it) */
            if (!guest) { if (host_frames) host_frame("      ", bt_frames[i]); continue; }
            fprintf(stderr, "      %s\n", rt_describe(guest, name, sizeof name));
            shown++;
        }
    }
    pthread_mutex_unlock(&lock);
}
#endif

#ifdef __linux__
#include "linux/include/read_guard.h"
#include "crash_torn.h"
#define GUEST_OUT out
#include "crash_guest.h"
extern __thread Cpu *rt_thread_cpu;   /* kernel.c */
Cpu *rt_fiber_cpu(void);              /* hle_fiber.c */
void (*rt_crash_state_hook)(char *b, size_t n, const void *kthread);   /* hle_rb_state.c, once there is a savestate: how the rollback stood */
_Thread_local RtReadGuard rt_read_guard;
#endif
/* A host fault inside recompiled code is a guest fault: report where, and what it touched.
 * (Writes to pages the protecting write watch guards are not faults: they are noted and go on.)
 * macOS: a protection fault is SIGBUS, and whether it was a write is the exception syndrome's
 * (ESR: a data abort, with WnR); the address it touched is the host's, the guest's RT_MEMBASE
 * below it. Nothing here touches a thread-local: Mach-O's first use of one on a thread
 * allocates. */
static void on_fault(int sig, siginfo_t *si, void *ucv) {
    ucontext_t *uc = ucv;
#ifdef __APPLE__
    u64 esr = uc->uc_mcontext->__es.__esr, addr = uc->uc_mcontext->__es.__far, pc = uc->uc_mcontext->__ss.__pc;
    int writing = ((esr >> 26) == 0x24 || (esr >> 26) == 0x25) && (esr >> 6 & 1);
    if ((sig == SIGSEGV || sig == SIGBUS) && writing && rt_ww_fault((void *)(uintptr_t)addr)) return;
    static volatile RtTid reporter;
    RtTid me = pthread_mach_thread_np(pthread_self()), none = 0;
    (void)si;
#else
    int writing = (uc->uc_mcontext.gregs[REG_ERR] & 2) != 0;
    if ((sig == SIGSEGV || sig == SIGBUS) && !writing) rt_read_guard_fault((uintptr_t)si->si_addr);   /* (a guarded read: does not return) */
    if (sig == SIGSEGV && writing && rt_ww_fault(si->si_addr)) return;
    if (sig == SIGSEGV && writing && rt_veh_fault(si->si_addr, (u64)uc->uc_mcontext.gregs[REG_RIP], (u64)uc->uc_mcontext.gregs[REG_RSP])) return;   /* (the rollback's state map: a read-only page of its own, writable now) */
    u64 addr = (u64)si->si_addr, pc = (u64)uc->uc_mcontext.gregs[REG_RIP];
    static volatile pid_t reporter;
    pid_t me = gettid(), none = 0;
    static TornFault first;
    static volatile int torn;
    if (reporter == me && !torn) { torn = 1; torn_report(2, report_fd, &first, (int)me, pc, sig, addr, rt_build_commit()); }
#endif
    if (reporter == me) _exit(6);   /* (a fault while reporting one) */
    if (!__atomic_compare_exchange_n(&reporter, &none, me, 0, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST)) for (;;) pause();   /* (one report at a time) */
#ifndef __APPLE__
    first = (TornFault){pc, addr, (u64)uc->uc_mcontext.gregs[REG_RSP], (u64)uc->uc_mcontext.gregs[REG_RBP], sig};
#endif
    char name[96], report[MAX_PATH];
    fflush(stdout);
    report_open("crash", report, sizeof report);
    /* a fault right at the stack pointer: the thread's stack ran out (this runs on its signal stack;
     * on macOS a stack's guard page faults as a protection fault, SIGBUS) */
#ifdef __APPLE__
    u64 sp = uc->uc_mcontext->__ss.__sp;
    int overflow = (sig == SIGSEGV || sig == SIGBUS) && addr + 65536 > sp && addr < sp + 65536;
#else
    u64 sp = (u64)uc->uc_mcontext.gregs[REG_RSP];
    int overflow = sig == SIGSEGV && addr + 65536 > sp && addr < sp + 65536;
#endif
    void *frames[64];
#ifdef __APPLE__   /* (from the faulting context: a leaf function's caller is in the link register) */
    int n = walk_frames(pc, uc->uc_mcontext->__ss.__lr, uc->uc_mcontext->__ss.__fp, frames, 64), from = 0, from_pc = 1;
#else
    int n = backtrace(frames, 64), from = 0, from_pc = 0;
    for (int i = 0; i < n; i++) if ((u64)frames[i] == pc) { from = i; from_pc = 1; break; }   /* (the faulting frame onwards) */
#endif
    out("\n*** host exception (signal %d: %s%s) during %s", sig, sig == SIGSEGV ? "access violation" : sig == SIGBUS ? "bus error" :
        sig == SIGILL ? "illegal instruction" : sig == SIGFPE ? "arithmetic" : sig == SIGTRAP ? "trap" : sig == SIGABRT ? "abort" : "?",
        overflow ? ", stack overflow" : "", phase);
#ifdef __APPLE__
    if (sig == SIGSEGV || sig == SIGBUS) {
        if (addr - RT_MEMBASE < ASPACE_BASE + ASPACE_SIZE) out(": %s address %s", writing ? "writing" : "reading", rt_describe(H2G(addr), name, sizeof name));
        else out(": %s host address %#llx (outside the guest's)", writing ? "writing" : "reading", addr);
    }
#else
    if (sig == SIGSEGV || sig == SIGBUS) out(": %s address %s", writing ? "writing" : "reading", rt_describe(addr, name, sizeof name));
#endif
#ifdef __APPLE__   /* (a guest's null pointer is the guest space's base here) */
    u64 low = addr - RT_MEMBASE < ASPACE_BASE + ASPACE_SIZE ? H2G(addr) : addr;
#else
    u64 low = addr;
#endif
    crash_blame(frames + from, n - from, from_pc, (sig == SIGSEGV || sig == SIGBUS) && !writing && low < 0x1000);
    out("\n");
    if (rt_romfs_warning[0]) out("%s\n", rt_romfs_warning);   /* (hle_fs.c: wrong game data can be the cause) */
    out("host pc %#llx (thread %d %s):\n", pc, (int)me, rt_thread_description(me));
    host_frame("  ", (void *)pc);
    for (int i = from + 1; i < n && i < from + 24; i++) host_frame("  host frame ", frames[i]);
    gfx_report_compiles(out_line);   /* (a fault in the shader compiler names the program) */
    print_frames(frames + from, n - from, from_pc);
#ifdef __linux__
    {   /* (last: should this fault too, what is above is written, and crash_torn.h says the rest) */
        static const int R[16] = {REG_RAX, REG_RBX, REG_RCX, REG_RDX, REG_RSI, REG_RDI, REG_RBP, REG_RSP, REG_R8, REG_R9, REG_R10, REG_R11, REG_R12, REG_R13, REG_R14, REG_R15};
        unsigned long long host[16], x[31];
        Cpu *c = rt_fiber_cpu();
        if (!c) c = rt_thread_cpu;
        for (int i = 0; i < 16; i++) host[i] = (unsigned long long)uc->uc_mcontext.gregs[R[i]];
        if (c) for (int i = 0; i < 31; i++) x[i] = c->x[i];
        if (c && rt_crash_state_hook) { char b[512]; rt_crash_state_hook(b, sizeof b, c->thread); out("%s\n", b); }
        guest_report(host, c ? x : NULL, c ? c->sp : 0);
    }
#endif
    report_close(report);
    fflush(stderr);
    _exit(5);
}

static void install_signals(void) {
    struct sigaction sa;
    memset(&sa, 0, sizeof sa);
    sa.sa_sigaction = on_fault;
    sa.sa_flags = SA_SIGINFO | SA_ONSTACK | SA_NODEFER;
    sigemptyset(&sa.sa_mask);
    sigaction(SIGSEGV, &sa, NULL);
    sigaction(SIGBUS, &sa, NULL);
    sigaction(SIGILL, &sa, NULL);
    sigaction(SIGFPE, &sa, NULL);
#ifdef __APPLE__   /* (arm64's traps - brk: __builtin_trap, the C++ library's checks - and abort: Metal's validation, a C++ terminate) */
    sigaction(SIGTRAP, &sa, NULL);
    sigaction(SIGABRT, &sa, NULL);
#else
    memset(&sa, 0, sizeof sa);
    sa.sa_sigaction = on_backtrace_signal;
    sa.sa_flags = SA_SIGINFO | SA_RESTART | SA_ONSTACK;
    sigemptyset(&sa.sa_mask);
    sigaction(SIG_BACKTRACE, &sa, NULL);
#endif
    signal(SIGPIPE, SIG_IGN);
#ifndef __APPLE__
    sem_init(&bt_done, 0, 0);
#endif
    rt_thread_signal_stack();
    void *warm[4];
    backtrace(warm, 4);   /* (its first call loads the unwinder: not inside a signal handler) */
}
#endif

_Noreturn void rt_fatal(const char *fmt, ...) {
    va_list ap;
    char text[768], report[MAX_PATH];
    fflush(stdout);
    va_start(ap, fmt);
    vsnprintf(text, sizeof text, fmt, ap);
    va_end(ap);
    report_open("stopped", report, sizeof report);
    out("\n*** stopped during %s: %s\n", phase, text);
    if (rt_romfs_warning[0]) out("%s\n", rt_romfs_warning);
    rt_backtrace();
    report_close(report);
    fflush(stderr);
    ExitProcess(3);
}

_Noreturn void rt_trap(Cpu *c, u64 pc, const char *why) {
    char name[96];
    (void)c;
    rt_fatal("guest trap at %s: %s", rt_describe(pc, name, sizeof name), why);
}

/* The original of a wrapped guest function (HLE_WRAP) no module of this build has (a made-up
 * game's, tools/mac/boottest; the game's own always has them, tools/recomp.py resolve_wraps):
 * tools/recomp.py links each f_<address>_orig no module defines to this one. Nothing calls it,
 * since nothing reaches that wrapper either. */
void rt_wrap_missing(Cpu *c) { rt_trap(c, 0, "wrapped guest function missing from this build's modules"); }

/* ---- dispatch -------------------------------------------------------------------- */
/* The tables are 2 bytes per byte of code (hundreds of MB), so a lookup in them mostly misses
 * the processor's caches; a small cache of recent ones goes first. Modules are never unloaded,
 * so an entry never goes stale. Its key is the address mixed with the function, so an entry
 * another thread is halfway through writing never matches. */
#define LOOKUP_CACHE 8192
static struct { volatile u64 key; GuestFn *volatile fn; } lookup_cache[LOOKUP_CACHE];
#define LOOKUP_MIX(fn) ((u64)(fn) * 0x9E3779B97F4A7C15ull)

u64 rt_moved_in_13_0_5(u64 at);   /* (hle_skyline.c) a 13.0.4 main address that moved in 13.0.5 */
GuestFn *rt_lookup(u64 addr) {
    char name[96];
    u32 h = (u32)((addr >> 2) * 0xD6E8FEB86659FD93ull >> 51) & (LOOKUP_CACHE - 1);
    GuestFn *hit = lookup_cache[h].fn;
    if ((lookup_cache[h].key ^ LOOKUP_MIX(hit)) == addr && hit) return hit;
    u64 slot = (addr - SLOT_BASE) >> SLOT_SHIFT;
    u16 slot_m = slot < SLOT_COUNT ? __atomic_load_n(&slot_module[slot], __ATOMIC_ACQUIRE) : 0;   /* (map_module publishes it last) */
    if (slot_m & CLONE_FLAG) {
        const struct Clone *k = &clones[(slot_m & ~CLONE_FLAG) - 1u];
        u64 off = addr - k->base;
        /* (an odd offset is a function that exists only in a fighter library's source: build_fighter.py) */
        GuestFn *fn = off >= k->text_size ? NULL : off & 3 ? ((off & 3) == 1 ? k->odd[off >> 2] : NULL) : k->code[off >> 2];
        if (fn) {
            lookup_cache[h].fn = fn;
            lookup_cache[h].key = addr ^ LOOKUP_MIX(fn);
            return fn;
        }
        rt_fatal("indirect call to %s+%#llx, which is not a function entry", k->name, off);
    }
    if (slot_m) {
        u32 m = slot_m - 1u;
        u64 off = addr - modules[m]->base;
        if (off < modules[m]->text_size) {
            GuestFn *fn = off & 3 ? NULL : code[m][off >> 2];
            /* A moveset built for 13.0.4 calls a main address that moved in 13.0.5. The cache key
             * stays the address it asked for. */
            if (!fn && !strcmp(modules[m]->name, "main")) {
                u64 slid = rt_moved_in_13_0_5(addr);
                if (slid != addr) {
                    off = slid - modules[m]->base;
                    fn = (off & 3) || off >= modules[m]->text_size ? NULL : code[m][off >> 2];
                }
            }
            if (fn) {
                lookup_cache[h].fn = fn;
                lookup_cache[h].key = addr ^ LOOKUP_MIX(fn);
                return fn;
            }
            rt_fatal("indirect call to %s, which is not a function entry", rt_describe(addr, name, sizeof name));
        }
    }
    u64 off = addr - NATIVE_BASE;
    if (off < (u64)__atomic_load_n(&native_count, __ATOMIC_ACQUIRE) * 16 && !(off & 15)) {
        last_native = (u32)(off >> 4);
        return natives[off >> 4].fn;
    }
    rt_fatal("indirect call to %#llx, which is outside every module", addr);
}

static void unresolved(Cpu *c);

/* The call sites of a DLL built with tools/lift.py's SSBU_ICACHE start as {key 1, fn NULL} (RT_SITE_TAG): their first
 * fill records them here, and ics_flush empties them where lookup_cache is emptied (a Skyline hook, a module mapped),
 * so a hook installed after a site has kept its target is still reached, as through rt_lookup. The import stubs' caches
 * start at zero and are never recorded: as before. A full table leaves the site unfilled (each call looks it up). */
#define RT_SITE_TAG 1u
#define ICS_TABLE (1u << 19)
static RtCache *volatile ics_table[ICS_TABLE];   /* (open addressing: each recorded site once) */
static RtCache *volatile ics_list[ICS_TABLE];    /* (the same sites, dense, for the flush) */
static volatile u32 ics_count, ics_gen;
static int ics_record(RtCache *k) {
    u32 h = (u32)(((u64)k >> 3) * 0x9E3779B97F4A7C15ull >> 40) & (ICS_TABLE - 1);
    for (u32 i = 0; i < 64; i++, h = (h + 1) & (ICS_TABLE - 1)) {
        RtCache *cur = __atomic_load_n(&ics_table[h], __ATOMIC_ACQUIRE);
        if (cur == k) return 1;
        if (!cur) {
            RtCache *want = NULL;
            if (__atomic_compare_exchange_n(&ics_table[h], &want, k, 0, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST)) {
                u32 n = __atomic_fetch_add(&ics_count, 1, __ATOMIC_SEQ_CST);
                __atomic_store_n(&ics_list[n], k, __ATOMIC_SEQ_CST);   /* (n < ICS_TABLE: one per table entry) */
                return 1;
            }
            if (want == k) return 1;
        }
    }
    return 0;
}
static void ics_flush(void) {
    __atomic_fetch_add(&ics_gen, 1, __ATOMIC_SEQ_CST);
    u32 n = __atomic_load_n(&ics_count, __ATOMIC_SEQ_CST);
    for (u32 i = 0; i < n; i++) {
        RtCache *k = __atomic_load_n(&ics_list[i], __ATOMIC_SEQ_CST);
        if (!k) continue;   /* (counted, its pointer not stored yet: that fill sees the generation move) */
        __atomic_store_n(&k->key, (u64)RT_SITE_TAG, __ATOMIC_SEQ_CST);
        __atomic_store_n(&k->fn, (GuestFn *)NULL, __ATOMIC_SEQ_CST);
    }
    if (n && getenv("SSBU_ICACHE_LOG")) fprintf(stderr, "[icache] a hook or a module: %u call sites emptied\n", n);   /* (tests) */
}

GuestFn *rt_lookup_cached(u64 addr, RtCache *cache) {
    u32 gen = __atomic_load_n(&ics_gen, __ATOMIC_SEQ_CST);
    GuestFn *fn = rt_lookup(addr);
    /* (tests, round 6) SSBU_ICACHE_FILL=0: no call site's cache is filled (import stubs' and, in a game DLL built with
     * tools/lift.py's SSBU_ICACHE, every blr's): each call looks its target up, as a DLL built without them does */
    static int fill = -1;
    if (fill < 0) fill = !(getenv("SSBU_ICACHE_FILL") && !strcmp(getenv("SSBU_ICACHE_FILL"), "0"));
    if (fn != unresolved && addr && fill) {   /* (that one finds its symbol from the lookup itself) */
        if (cache->key == RT_SITE_TAG && !cache->fn) {   /* (an SSBU_ICACHE site, not filled since the last flush) */
            if (!ics_record(cache)) return fn;
            __atomic_store_n(&cache->fn, fn, __ATOMIC_SEQ_CST);
            __atomic_store_n(&cache->key, addr ^ RT_CACHE_MIX(fn), __ATOMIC_SEQ_CST);
            if (__atomic_load_n(&ics_gen, __ATOMIC_SEQ_CST) != gen) {   /* (a flush ran meanwhile: fn may be the old one) */
                __atomic_store_n(&cache->key, (u64)RT_SITE_TAG, __ATOMIC_SEQ_CST);
                __atomic_store_n(&cache->fn, (GuestFn *)NULL, __ATOMIC_SEQ_CST);
            }
            return fn;
        }
        cache->fn = fn;
        cache->key = addr ^ RT_CACHE_MIX(fn);
    }
    return fn;
}

void rt_call(Cpu *c, u64 guest_addr) {
    c->x[30] = 0;
    rt_lookup(guest_addr)(c);
}

u64 rt_symbol(const char *name);

u64 rt_callsym(Cpu *c, const char *symbol, int n, ...) {
    u64 fn = rt_symbol(symbol);
    if (!fn) rt_fatal("native code called %s, which no module exports", symbol);
    va_list ap;
    va_start(ap, n);
    for (int i = 0; i < n; i++) c->x[i] = va_arg(ap, u64);
    va_end(ap);
    rt_call(c, fn);
    return c->x[0];
}

/* ---- the clock: cheap to ask, also where Windows' timer is slow (clock.h) ------------ */
u64 rt_clock_ns(void) { return clock_now_ns(); }

u64 rt_now_ns(void) {
    u64 t = clock_now_ns();   /* (sets up the clock, and clock_start_ns, the first time) */
    return t > clock_start_ns ? t - clock_start_ns : 0;
}

/* The second half of the native region holds small constant data handed to the guest. */
u64 rt_guest_copy(const void *data, size_t size) {
    static volatile LONG64 used;
    u64 at = NATIVE_BASE + 0x80000 + (u64)InterlockedExchangeAdd64(&used, (LONG64)((size + 15) & ~15ull));
    if (at + size > NATIVE_BASE + 0x100000) rt_fatal("native data region exhausted");
    memcpy(P(void, at), data, size);
    return at;
}

/* (one at a time; the count goes up only once the entry is written, for rt_lookup on other threads) */
u64 rt_native(GuestFn *fn, const char *name) {
    static SRWLOCK lock = SRWLOCK_INIT;
    AcquireSRWLockExclusive(&lock);
    u32 i = native_count;
    if (i == sizeof natives / sizeof *natives) { ReleaseSRWLockExclusive(&lock); rt_fatal("too many native functions"); }
    natives[i] = (struct Native){fn, name};
    __atomic_store_n(&native_count, i + 1, __ATOMIC_RELEASE);
    ReleaseSRWLockExclusive(&lock);
    return NATIVE_BASE + 16ull * i;
}

/* ---- symbols --------------------------------------------------------------------- */
/* missing: nothing defines the name yet (a module loaded later may). */
static struct Sym { const char *name; u64 addr; u8 missing; } *symtab;
static u32 symtab_size, unresolved_count;
static struct Sym *sym_slot(const char *name);

/* Relocations that refer to a missing symbol, patched when a loaded module defines it. */
static struct Site { struct Sym *sym; u64 at; i64 addend; } *sites;
static u32 site_count, site_cap;

/* Bound to symbols nothing defines: binds lazily, as the console's linker does for the
 * game's references into modules it loads later, or reports the missing symbol. */
static void unresolved(Cpu *c) {
    const char *name = natives[last_native].name;
    struct Sym *s = sym_slot(name);
    if (s->name && !s->missing) { rt_lookup(s->addr)(c); return; }
    rt_fatal("call to %s, which no module defines and has no native implementation", name);
}

static u32 hash(const char *s) {
    u32 h = 2166136261u;
    while (*s) h = (h ^ (u8)*s++) * 16777619u;
    return h;
}

static struct Sym *sym_slot(const char *name) {
    u32 i = hash(name) & (symtab_size - 1);
    while (symtab[i].name && strcmp(symtab[i].name, name)) i = (i + 1) & (symtab_size - 1);
    return &symtab[i];
}

u64 rt_symbol(const char *name) { return sym_slot(name)->addr; }

const char *rt_symbol_at(u64 addr, const char *prefix) {   /* (every export looked at: for start-up checks) */
    size_t n = strlen(prefix);
    for (u32 m = 0; m < module_count; m++)
        for (u32 i = 0; i < modules[m]->export_count; i++)
            if (modules[m]->exports[i].addr == addr && !strncmp(modules[m]->exports[i].name, prefix, n)) return modules[m]->exports[i].name;
    return NULL;
}

/* Functions the loader wraps so that progress through start-up is visible. */
static u64 real_startup, real_main;
void zstd_native_install(void);   /* (hle_zstd.c: SSBU_ZSTD_NATIVE, before any game code runs) */
static void wrap_startup(Cpu *c) { zstd_native_install(); phase = "nninitStartup"; printf("[boot] nninitStartup\n"); fflush(stdout); rt_call(c, real_startup); phase = "start-up after nninitStartup"; }
static void wrap_main(Cpu *c) { phase = "nnMain"; printf("[boot] nnMain entered\n"); fflush(stdout); rt_call(c, real_main); printf("[boot] nnMain returned\n"); }

static u64 resolve(const char *name, int weak) {
    struct Sym *s = sym_slot(name);
    if (s->name) return s->addr;
    u64 addr = 0;
    for (u32 k = 0; k < hle_count && !addr; k++)
        if (!strcmp(hle_table[k].name, name)) addr = rt_native(hle_table[k].fn, hle_table[k].name);
    int missing = !addr;
    if (!addr && !weak) {
        addr = rt_native(unresolved, name);
        unresolved_count++;
    }
    *s = (struct Sym){name, addr, (u8)missing};
    return addr;
}

/* Bind an exported name to a native function, for references linked from now on: the address it
 * had (0 if nothing defines it - then it stays as it was). The wrapper calls that one itself. */
u64 rt_wrap_symbol(const char *name, GuestFn *fn) {
    struct Sym *s = sym_slot(name);
    u64 real = s->name && !s->missing ? s->addr : 0;
    if (real) s->addr = rt_native(fn, name);
    return real;
}

#ifdef __APPLE__
void discord_init(void);   /* (macos/discord.c) */
#endif

/* ---- loading --------------------------------------------------------------------- */
int main(int argc, char **argv);
static DWORD WINAPI guest_main(LPVOID unused);
static u32 by_host_cap;

int kernel_rb_switch(void);                 /* (kernel.c: SSBU_RB, rollback netplay, on) */
void rb_mem_note(u64 at, u64 size);         /* (kernel.c: memory a rollback savestate copies whole) */

/* Map module m's image at its guest address and make its code reachable. */
static void map_module(u32 m, const char *dir) {
    const RtModule *mod = modules[m];
    char path[1024];
    snprintf(path, sizeof path, "%s/%s.reloc.bin", dir, mod->name);
    HANDLE f = host_open_patient(path, GENERIC_READ, 2000, 1);
    if (f == INVALID_HANDLE_VALUE) {
        DWORD e = GetLastError();
        rt_fatal("cannot open %s: system error %lu, %s", path, (unsigned long)e, host_open_why(e));
    }
    u64 size = (mod->image_size + 0xFFFF) & ~0xFFFFull, text = (mod->text_size + 0xFFF) & ~0xFFFull;
    u8 *image = VirtualAlloc(G2H(mod->base), size, MEM_COMMIT, PAGE_READWRITE);   /* inside its reservation (NROs) */
    /* (rollback netplay, SSBU_RB: modules' writes are watched, so a savestate copies only the pages written) */
    if (image != G2H(mod->base))
        image = VirtualAlloc(G2H(mod->base), size, MEM_RESERVE | MEM_COMMIT | (kernel_rb_switch() ? MEM_WRITE_WATCH : 0), PAGE_READWRITE);
    if (image != G2H(mod->base)) rt_fatal("cannot map %s at %#llx", mod->name, mod->base);
#ifdef __APPLE__
    rt_ww_prepare_write(image, mod->image_size);   /* (watched, SSBU_RB: read-only until written, and the system's own write is no fault to go on from) */
#endif
    u64 got = 0;
    for (DWORD n = 1; n && got < mod->image_size; got += n) {
        u64 left = mod->image_size - got;
        if (!ReadFile(f, image + got, left > 64u << 20 ? 64u << 20 : (DWORD)left, &n, NULL))
            rt_fatal("cannot read %s: system error %lu after %llu bytes", path, (unsigned long)GetLastError(), (unsigned long long)got);
    }
    if (got < mod->text_size) rt_fatal("%s is truncated", path);
    CloseHandle(f);
    /* code, read-only data, data: as the console maps them (plugins find a module's sections with
     * QueryMemory, hle_rtld.c). An NRO's header says where; the boot modules' are 13.0.5's. */
    u64 ro = text, data = text;
    static const struct { const char *name; u64 ro, data; } BOOT[] = {
        {"main", 0x39c9000, 0x4f17000}, {"subsdk0", 0x36d000, 0x5c7000}, {"sdk", 0x541000, 0xbda000}};
    if (*(u32 *)(image + 0x10) == 0x304F524E) { ro = *(u32 *)(image + 0x28); data = *(u32 *)(image + 0x30); }
    else for (u32 b = 0; b < 3; b++)
        if (!strcmp(mod->name, BOOT[b].name) && BOOT[b].ro == text) { ro = BOOT[b].ro; data = BOOT[b].data; }
    if (ro != text || data < ro || data > size) ro = data = text;
    /* (SSBU_RB: the savestate sees the new pages; nothing otherwise. The data only: code and read-only data are not in
     * the memory a savestate holds (kernel_rb_regions), and noted here they entered its layout all the same - 713 pages
     * of lua2cpp_samus and lua2cpp_fox, loaded after the copy at the set-up, that the next whole walk dropped.) */
    rb_mem_note(mod->base + data, size - data);
    kernel_add_region(mod->base, text, 3, 5);                        /* code */
    kernel_add_region(mod->base + ro, data - ro, 3, 1);              /* read-only data */
    kernel_add_region(mod->base + data, size - data, 4, 3);          /* data */

    for (u64 a = mod->base; a < mod->base + size; a += 1ull << SLOT_SHIFT) {
        u64 slot = (a - SLOT_BASE) >> SLOT_SHIFT;
        if (slot >= SLOT_COUNT || (slot_module[slot] && slot_module[slot] != m + 1))
            rt_fatal("%s at %#llx overlaps another module's dispatch slot", mod->name, mod->base);
    }
    code[m] = VirtualAlloc(NULL, mod->text_size * 2, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    if (by_host_count + mod->func_count > by_host_cap) {
        by_host_cap = (by_host_count + mod->func_count) * 2;
        by_host = realloc(by_host, sizeof *by_host * by_host_cap);
    }
    for (u32 i = 0; i < mod->func_count; i++) {
        code[m][(mod->funcs[i].addr - mod->base) >> 2] = mod->funcs[i].fn;
        by_host[by_host_count++] = (struct HostFn){(u64)mod->funcs[i].fn, mod->funcs[i].addr};
    }
    /* reachable last, its table filled: rt_lookup finds a module through its slots without the
     * loader's lock, on any thread (release, for a weakly ordered processor) */
    for (u64 a = mod->base; a < mod->base + size; a += 1ull << SLOT_SHIFT)
        __atomic_store_n(&slot_module[(a - SLOT_BASE) >> SLOT_SHIFT], (u16)(m + 1), __ATOMIC_RELEASE);
}

/* Publish module m's exports. The first module to define a name wins, except over a name
 * nothing defined yet: references to it already made are patched to the definition. */
static void publish_exports(u32 m) {
    const RtModule *mod = modules[m];
    int defined_missing = 0;
    for (u32 i = 0; i < mod->export_count; i++) {
        struct Sym *s = sym_slot(mod->exports[i].name);
        if (!s->name) *s = (struct Sym){mod->exports[i].name, mod->exports[i].addr, 0};
        else if (s->missing) { s->addr = mod->exports[i].addr; s->missing = 0; defined_missing = 1; }
    }
    if (!defined_missing) return;
    for (u32 i = 0; i < site_count;)
        if (!sites[i].sym->missing) {
            st64(sites[i].at, sites[i].sym->addr + (u64)sites[i].addend);
            sites[i] = sites[--site_count];
        } else i++;
}

/* Resolve module m's symbol references and apply its symbol relocations. */
static u32 bind_module(u32 m) {
    const RtModule *mod = modules[m];
    u64 *target = malloc(sizeof *target * (mod->import_count + 1));
    struct Sym **sym = malloc(sizeof *sym * (mod->import_count + 1));
    for (u32 i = 0; i < mod->import_count; i++) {
        target[i] = resolve(mod->imports[i], mod->import_weak[i]);
        sym[i] = sym_slot(mod->imports[i]);
    }
    for (u32 i = 0; i < mod->reloc_count; i++) {
        const RtReloc *r = &mod->relocs[i];
        st64(mod->base + r->offset, target[r->import] + (u64)r->addend);
        if (sym[r->import]->missing) {
            if (site_count == site_cap) sites = realloc(sites, sizeof *sites * (site_cap = site_cap * 2 + 1024));
            sites[site_count++] = (struct Site){sym[r->import], mod->base + r->offset, r->addend};
        }
    }
    free(target);
    free(sym);
    return mod->reloc_count;
}

static u32 nro_count_all(void);
static const RtModule *nro_by_index(u32 k);
static void load_plugin_dlls(void);

static void load(const char *dir) {
    u32 funcs = 0, exports = 0, relocs = 0, hooked = 0;
    load_plugin_dlls();
    for (u32 m = 0; m < module_count; m++) { funcs += modules[m]->func_count; exports += modules[m]->export_count; }
    for (u32 m = 0; m < nro_count_all(); m++) exports += nro_by_index(m)->export_count;
    for (RtHook *h = rt_hook_list(); h; h = h->next) hooked++;
    for (symtab_size = 1024; symtab_size < exports * 3 + 65536; symtab_size *= 2) {}
    symtab = calloc(symtab_size, sizeof *symtab);
    by_host_cap = funcs + hooked + 16;
    by_host = malloc(sizeof *by_host * by_host_cap);

    for (u32 m = 0; m < module_count; m++) {
        map_module(m, dir);
        publish_exports(m);
    }
    /* a hookable function's own code (hookable.h): the module's table holds only what calls it
     * through its slot */
    for (RtHook *h = rt_hook_list(); h; h = h->next) by_host[by_host_count++] = (struct HostFn){(u64)h->body, h->addr};
    /* The NROs the game loads later each have a fixed address: keep their ranges free now,
     * before the graphics driver and the heap start taking address space (they did, and a
     * fighter's module then could not be mapped). */
    for (u32 k = 0; k < nro_count_all(); k++) {
        const RtModule *nro = nro_by_index(k);
        u64 size = (nro->image_size + 0xFFFF) & ~0xFFFFull;
        if (VirtualAlloc(G2H(nro->base), size, MEM_RESERVE | (kernel_rb_switch() ? MEM_WRITE_WATCH : 0), PAGE_NOACCESS) != G2H(nro->base))   /* (SSBU_RB: watched, as above) */
            fprintf(stderr, "[ro] warning: cannot reserve %s's range at %#llx (error %lu)\n", nro->name, nro->base, (unsigned long)GetLastError());
    }
    GuestFn *own[] = {(GuestFn *)rt_call, (GuestFn *)rt_lookup, (GuestFn *)rt_backtrace, (GuestFn *)rt_fatal,
                      (GuestFn *)rt_trap, (GuestFn *)rt_svc, (GuestFn *)load, (GuestFn *)main, (GuestFn *)guest_main,
                      wrap_startup, wrap_main, unresolved};
    for (u32 i = 0; i < sizeof own / sizeof *own; i++) by_host[by_host_count++] = (struct HostFn){(u64)own[i], 0};
    qsort(by_host, by_host_count, sizeof *by_host, by_host_cmp);

    /* Wrap the two entry points the SDK calls back into, to report progress. */
    real_startup = rt_symbol("nninitStartup");
    real_main = rt_symbol("nnMain");
    sym_slot("nninitStartup")->addr = rt_native(wrap_startup, "nninitStartup");
    sym_slot("nnMain")->addr = rt_native(wrap_main, "nnMain");

    if (VirtualAlloc(G2H(NATIVE_BASE), 0x100000, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE) != G2H(NATIVE_BASE)) {
        fprintf(stderr, "cannot map the native-function region\n");
        exit(2);
    }
#ifdef __APPLE__
    discord_init();   /* (before the modules are linked: it wraps some of main's exports) */
#endif
    for (u32 m = 0; m < module_count; m++) relocs += bind_module(m);
    printf("loaded %u modules: %u functions, %u exported symbols, %u symbol relocations; "
           "%u symbols bound to native code, %u left undefined (%u NROs recompiled for loading later)\n",
           module_count, funcs, exports, relocs, hle_count, unresolved_count, nro_count_all());
}

/* Mod plugins translated on their own (tools/skyline.py): build/plugins/<name>.dll, listed in
 * dump/skyline/plugin_dlls.txt. Each one hands over its RtModule. A module the program already
 * has linked in is left to that copy. */
#define MAX_EXTRA_NROS 64
static const RtModule *extra_nros[MAX_EXTRA_NROS];
static u32 extra_nro_count;

static u32 nro_count_all(void) { return rt_nro_count + extra_nro_count; }
static const RtModule *nro_by_index(u32 k) {
    return k < rt_nro_count ? rt_nro_modules[k] : extra_nros[k - rt_nro_count];
}

static int nro_linked(const RtModule *mod) {
    for (u32 k = 0; k < rt_nro_count; k++)
        if (!strcmp(rt_nro_modules[k]->name, mod->name) || !strcmp(rt_nro_modules[k]->build_id, mod->build_id))
            return 1;
    return 0;
}

static void load_plugin_dlls(void) {
#ifdef _WIN32
    char list[1200], line[1200], root[1024];
    snprintf(list, sizeof list, "%s/../skyline/plugin_dlls.txt", rt_data_dir);
    FILE *f = fopen(list, "r");
    if (!f) return;
    snprintf(root, sizeof root, "%s/../..", rt_data_dir);
    while (fgets(line, sizeof line, f) && extra_nro_count < MAX_EXTRA_NROS) {
        char *s = line, full[1200];
        while (*s == ' ' || *s == '\t') s++;
        size_t n = strlen(s);
        while (n && (s[n - 1] == '\n' || s[n - 1] == '\r' || s[n - 1] == ' ')) s[--n] = 0;
        if (!*s || *s == '#') continue;
        if (s[1] == ':') snprintf(full, sizeof full, "%s", s);
        else snprintf(full, sizeof full, "%s/%s", root, s);
        for (char *p = full; *p; p++) if (*p == '/') *p = '\\';
        HMODULE lib = LoadLibraryA(full);
        if (!lib) {
            fprintf(stderr, "[plugins] %s did not load (error %lu)\n", full, (unsigned long)GetLastError());
            continue;
        }
        void (*bind)(GuestFn *(*)(u64), GuestFn *(*)(u64, RtCache *), void (*)(Cpu *, u64, const char *),
                     void (*)(Cpu *, u32)) = (void *)GetProcAddress(lib, "ssbu_plugin_bind");
        const RtModule *(*modfn)(void) = (void *)GetProcAddress(lib, "ssbu_plugin_module");
        if (!bind || !modfn) {
            fprintf(stderr, "[plugins] %s has no plugin entry\n", full);
            FreeLibrary(lib);
            continue;
        }
        bind(rt_lookup, rt_lookup_cached, rt_trap, rt_svc);   /* (a DLL built before rt_svc ignores the 4th) */
        const RtModule *mod = modfn();
        if (!mod || nro_linked(mod)) {
            FreeLibrary(lib);
            continue;
        }
        extra_nros[extra_nro_count++] = mod;
        fprintf(stderr, "[plugins] %s will load from %s\n", mod->name, full);
    }
    fclose(f);
#else
    (void)0;
#endif
}

/* nn::ro: load the recompiled module built from the NRO with this image - map it at its
 * fixed address, link it against everything loaded so far and run its initialiser. Returns
 * its load address, or 0 if no recompiled module matches the image. */
static u64 load_nro(Cpu *c, const char *id, const char *name);
void skyline_module_loaded(const char *name, u64 base);   /* (hle_skyline.c: the plugins' hooks into it) */
void rtld_module_loaded(u64 base, u64 size);               /* (hle_rtld.c: nn::ro's lists) */
void native_mods_module_loaded(void);                      /* (hle_native_mods.c) */
void fighter_src_module_loaded(const char *module, u64 base); /* (hle_fighter_src.c) */

u64 rt_load_nro(Cpu *c, u64 image) {
    char id[65];
    for (int i = 0; i < 32; i++) snprintf(id + 2 * i, 3, "%02X", *P(u8, image + 0x40 + i));
    for (int n = 64; n > 1 && id[n - 1] == '0'; n--) id[n - 1] = 0;
    return load_nro(c, id, NULL);
}

/* Load the recompiled NRO module with this build id (or, with id NULL, this name), as
 * rt_load_nro does. */
static u64 load_nro(Cpu *c, const char *id, const char *name) {
    static SRWLOCK lock = SRWLOCK_INIT;
    AcquireSRWLockExclusive(&lock);
    for (u32 m = BOOT_MODULES; m < module_count; m++)
        if (id ? !strcmp(modules[m]->build_id, id) : !strcmp(modules[m]->name, name)) { ReleaseSRWLockExclusive(&lock); return modules[m]->base; }
    const RtModule *mod = NULL;
    for (u32 k = 0; k < nro_count_all() && !mod; k++)
        if (id ? !strcmp(nro_by_index(k)->build_id, id) : !strcmp(nro_by_index(k)->name, name)) mod = nro_by_index(k);
    if (!mod || module_count == MAX_MODULES) { ReleaseSRWLockExclusive(&lock); return 0; }
    u32 m = module_count;
    modules[m] = mod;
    map_module(m, rt_data_dir);
    qsort(by_host, by_host_count, sizeof *by_host, by_host_cmp);
    publish_exports(m);
    u32 relocs = bind_module(m);
    module_count++;
    ReleaseSRWLockExclusive(&lock);
    printf("[ro] loaded %s at %#llx: %u functions, %u exports, %u symbol relocations\n",
           mod->name, mod->base, mod->func_count, mod->export_count, relocs);
    fflush(stdout);
    if (input_seq_on()) {   /* (SSBU_SEQ's @module:<name>) */
        char mark[SEQ_TEXT];
        snprintf(mark, sizeof mark, "module:%s", mod->name);
        input_seq_mark(mark);
    }
    rtld_module_loaded(mod->base, mod->image_size);
    if (mod->init != mod->base) rt_call(c, mod->init);
    skyline_module_loaded(mod->name, mod->base);
    native_mods_module_loaded();   /* (hle_native_mods.c: hooks by name waiting for this module) */
    fighter_src_module_loaded(mod->name, mod->base);   /* (hle_fighter_src.c: its fighter library's C++ scripts) */
    return mod->base;
}

/* Skyline plugins (hle_skyline.c): a recompiled NRO loaded by its module name, not by an image the
 * game hands over; 0 if no such module was recompiled in. */
u64 rt_load_nro_named(Cpu *c, const char *name) { return load_nro(c, NULL, name); }

/* A loaded module by name: its base, image and code sizes; 0 if it is not loaded. */
u64 rt_module_named(const char *name, u64 *image_size, u64 *text_size) {
    for (u32 m = BOOT_MODULES; m < module_count; m++)
        if (!strcmp(modules[m]->name, name)) {
            if (image_size) *image_size = modules[m]->image_size;
            if (text_size) *text_size = modules[m]->text_size;
            return modules[m]->base;
        }
    return 0;
}

/* A loaded module's exports (the module at that base), NULL if none is loaded there. */
const RtSym *rt_module_exports(u64 base, u32 *count) {
    for (u32 m = 0; m < module_count; m++)
        if (modules[m]->base == base) { *count = modules[m]->export_count; return modules[m]->exports; }
    *count = 0;
    return NULL;
}

/* (hle_fighter_registry.c) A script module without an NRO: `name` at its own range behind every
 * module the build has, whose functions are, by offset, the loaded module `donor`'s as they are now
 * (its dispatch table: hooks included). The range is reserved and never committed: its addresses are
 * names of functions, not memory. The tables come back for the caller to put a fighter library's
 * functions into (code: by offset / 4; odd: offset 4k + 1, a function only in the source). Returns
 * the base, 0 if the donor is not loaded or there is no room. */
u64 rt_module_clone(const char *donor, const char *name, GuestFn ***code_out, GuestFn ***odd_out) {
    static SRWLOCK lock = SRWLOCK_INIT;
    AcquireSRWLockExclusive(&lock);
    for (u32 i = 0; i < clone_count; i++)
        if (!strcmp(clones[i].name, name)) {
            *code_out = clones[i].code; *odd_out = clones[i].odd;
            ReleaseSRWLockExclusive(&lock);
            return clones[i].base;
        }
    u32 dm = 0;
    for (u32 m = BOOT_MODULES; m < module_count && !dm; m++) if (!strcmp(modules[m]->name, donor)) dm = m;
    if (!dm || clone_count == MAX_CLONES) { ReleaseSRWLockExclusive(&lock); return 0; }
    const RtModule *d = modules[dm];
    u64 end = SLOT_BASE;
    for (u32 k = 0; k < nro_count_all(); k++) {
        const RtModule *nro = nro_by_index(k);
        u64 e = nro->base + ((nro->image_size + 0xFFFF) & ~0xFFFFull);
        if (e > end) end = e;
    }
    for (u32 i = 0; i < clone_count; i++) if (clones[i].base + clones[i].image_size > end) end = clones[i].base + clones[i].image_size;
    u64 slot_size = 1ull << SLOT_SHIFT, base = ((end + slot_size - 1) & ~(slot_size - 1)) + slot_size;
    u64 size = (d->image_size + slot_size - 1) & ~(slot_size - 1);
    if ((base + size - SLOT_BASE) >> SLOT_SHIFT > SLOT_COUNT) { ReleaseSRWLockExclusive(&lock); return 0; }
    for (u64 a = base; a < base + size; a += slot_size)
        if (slot_module[(a - SLOT_BASE) >> SLOT_SHIFT]) { ReleaseSRWLockExclusive(&lock); return 0; }
    VirtualAlloc(G2H(base), size, MEM_RESERVE, PAGE_NOACCESS);
    struct Clone *k = &clones[clone_count];
    snprintf(k->name, sizeof k->name, "%s", name);
    k->base = base; k->image_size = d->image_size; k->text_size = d->text_size;
    u64 words = (d->text_size + 3) / 4;
    k->code = calloc(words, sizeof *k->code);
    k->odd = calloc(words, sizeof *k->odd);
    memcpy(k->code, code[dm], words * sizeof *k->code);
    clone_count++;
    for (u64 a = base; a < base + size; a += slot_size)
        __atomic_store_n(&slot_module[(a - SLOT_BASE) >> SLOT_SHIFT], (u16)(CLONE_FLAG | clone_count), __ATOMIC_RELEASE);
    memset((void *)lookup_cache, 0, sizeof lookup_cache);
    ics_flush();   /* (the SSBU_ICACHE call sites: rt_lookup_cached) */
    ReleaseSRWLockExclusive(&lock);
    *code_out = k->code; *odd_out = k->odd;
    return base;
}

/* The loaded modules, for nn::ro's lists (hle_rtld.c): boot modules first. */
u32 rt_module_count(void) { return module_count; }
u64 rt_module_base(u32 i) { return i < module_count ? modules[i]->base : 0; }
u64 rt_module_size(u32 i) { return i < module_count ? modules[i]->image_size : 0; }

/* The address a loaded module exports a name at, looked up in that module alone (every plugin
 * exports its own `main`); 0 if it does not. */
u64 rt_module_export(u64 base, const char *symbol) {
    for (u32 m = 0; m < module_count; m++)
        if (modules[m]->base == base)
            for (u32 i = 0; i < modules[m]->export_count; i++)
                if (!strcmp(modules[m]->exports[i].name, symbol)) return modules[m]->exports[i].addr;
    return 0;
}

/* What a weak reference to the name binds to: an export, else a native implementation (HLE),
 * else 0 - as nn::ro::LookupSymbol finds a name. */
u64 rt_resolve_weak(const char *name) { return resolve(name, 1); }

/* Whether a loaded module has a function entry at addr (hle_skyline.c: plugins built for another game version). */
int rt_is_function(u64 addr) {
    u64 slot = (addr - SLOT_BASE) >> SLOT_SHIFT;
    u16 slot_m = slot < SLOT_COUNT ? slot_module[slot] : 0;
    if (slot_m & CLONE_FLAG) return 0;
    u64 off = slot_m ? addr - modules[slot_m - 1]->base : ~0ull;
    return slot_m && off < modules[slot_m - 1]->text_size && !(off & 3) && code[slot_m - 1][off >> 2] != NULL;
}

/* Skyline's A64HookFunction. Indirect calls go through the dispatch table. Direct calls the
 * recompiler baked in land on the function's first bytes, so those bytes are patched to jump
 * to the hook (runtime/hle_detour.c) and the replaced bytes stay callable as the original.
 * A function the build already gave a hook slot (tools/hooks.txt `hookable`) is swapped in
 * that slot instead. Returns the address that still reaches the function as it was, 0 if
 * `target` is not a function entry. */
u64 rt_hook_function(u64 target, u64 replace) {
    static SRWLOCK lock = SRWLOCK_INIT;
    AcquireSRWLockExclusive(&lock);
    GuestFn *with = rt_lookup(replace);
    u64 slot = (target - SLOT_BASE) >> SLOT_SHIFT;
    u16 slot_m = slot < SLOT_COUNT ? slot_module[slot] : 0;
    if (slot_m & CLONE_FLAG) slot_m = 0;   /* (a script module without an NRO: not hooked this way) */
    u64 off = slot_m ? target - modules[slot_m - 1]->base : ~0ull;
    GuestFn **at = slot_m && off < modules[slot_m - 1]->text_size && !(off & 3) ? &code[slot_m - 1][off >> 2] : NULL;
    if (!at || !*at) { ReleaseSRWLockExclusive(&lock); return 0; }
    GuestFn *original_fn = *at;
    GuestFn **hook_slot = rt_hook_slot(target);
    if (hook_slot) {
        GuestFn *next = NULL;
        rt_hook_install(hook_slot, with, &next);
        if (next) original_fn = next;
    } else {
        /* Identical functions share one copy (the linker's folding). Patching that copy would
         * send every one of them into this hook. A shared copy is left alone: calls that already
         * go through the dispatch table still reach the hook, and a folded function's other
         * callers keep the original. */
        struct HostFn key = {(u64)*at, 0};
        struct HostFn *hit = by_host && by_host_count ? bsearch(&key, by_host, by_host_count, sizeof key, by_host_cmp) : NULL;
        int shared = hit && ((hit > by_host && hit[-1].host == key.host) ||
                             (hit + 1 < by_host + by_host_count && hit[1].host == key.host));
        if (!shared) {
            u32 room = 256;
            if (hit && hit + 1 < by_host + by_host_count && hit[1].host > (u64)*at) {
                u64 gap = hit[1].host - (u64)*at;
                room = gap > 256 ? 256 : (u32)gap;
            }
            GuestFn *tramp = rt_detour_entry(*at, with, hit != NULL, room);
            if (tramp) original_fn = tramp;
        }
    }
    u64 original = rt_native(original_fn, "original of a hooked function");
    if (!rt_hook_route(target, replace, at, hook_slot, with)) rt_fatal("out of memory recording a Skyline hook");
    memset((void *)lookup_cache, 0, sizeof lookup_cache);
    ics_flush();   /* (the SSBU_ICACHE call sites: rt_lookup_cached) */
    ReleaseSRWLockExclusive(&lock);
    return original;
}

/* ---- start-up -------------------------------------------------------------------- */
static void exception_handler_ready(Cpu *c) { (void)c; }

/* The linker's part of start-up: run each module's init routine, dependencies first. Each
 * routine registers its module with the C library and runs its static constructors. */
static void call_initializers(Cpu *c) {
    for (u32 m = BOOT_MODULES; m-- > 0;) {
        static char label[64];
        snprintf(label, sizeof label, "static constructors of %s", modules[m]->name);
        phase = label;
        printf("[boot] %s\n", label);
        fflush(stdout);
        rt_call(c, modules[m]->init);
    }
    phase = "start-up after static constructors";
}

static DWORD WINAPI guest_main(LPVOID unused) {
    (void)unused;
    SetThreadDescription(GetCurrentThread(), L"guest main thread");
    u32 handle;
    Cpu *c = kernel_main_thread(&handle);
    u64 start = rt_symbol("_ZN2nn4init5StartEmmPFvvES2_");
    if (!start) rt_fatal("the SDK does not export nn::init::Start");
    c->x[0] = handle;
    c->x[1] = 0;
    c->x[2] = rt_native(exception_handler_ready, "exception_handler_ready");
    c->x[3] = rt_native(call_initializers, "call_initializers");
#ifndef __APPLE__   /* (ultrawide: Windows and Linux) */
    if (!display_shape_locked()) hook_hud_projection();
    { void game_audio_start(void); game_audio_start(); }       /* (hle_game_audio.c: the settings menu's Audio page) */
    { void sel_install(void); sel_install(); }                 /* (hle_select_screens.c: the character select's textures) */
    { void ui_anim_install(void); ui_anim_install(); }         /* (hle_ui_anim.c: the select screens' animations not worked out again for nothing) */
    { void ui_speed_install(void); ui_speed_install(); }       /* (hle_ui_speed.c: the 2D animations' speed not the frame rate's) */
    { void only_two_install(void); only_two_install(); }   /* (hle_online_delay.c: Online > 1-on-1 only) */
    { void real_steps_install(void); real_steps_install(); }   /* (hle_real_steps.c: Motion between frames = real) */
    { void menu_bg_install(void); menu_bg_install(); }         /* (hle_menu_bg.c: the menus' backgrounds at their own speed) */
    { void menu_mouse_install(void); menu_mouse_install(); }   /* (hle_cursor_mouse.c: the mouse in the menus) */
    { void tagc_install(void); tagc_install(); }               /* (hle_tag_controls.c: the names' own controls) */
    hook_hud_anchors();   /* (the timer's place is a setting at any shape; the widening parts wait for a wider picture) */   /* (the shape can change between fights: in from the start, passing through at 16:9) */
    int views = !display_shape_locked() && !getenv("SSBU_DEBUG_REFERENCE_VIEW");   /* (every view's hooks: view and shape can change) */
    if (!views && (getenv("SSBU_DEBUG_FRAMING_DUMP") || getenv("SSBU_DEBUG_REFERENCE_VIEW"))) hook_framing_dump();
    if (views) {
        u64 orig = rt_hook_function(0x71004fdc10ull, rt_native(shadow_update, "ultrawide shadow camera"));
        if (orig) upd_orig = rt_lookup(orig);
        u64 f1 = rt_hook_function(0x71004fe4f0ull, rt_native(framing_hook, "ultrawide framing"));
        u64 f2 = rt_hook_function(0x71004fec80ull, rt_native(rec_move_call, "ultrawide move recorder"));
        if (f1) frame_fn_orig = fdump_orig = rt_lookup(f1);
        if (f2) move_fn_orig = rt_lookup(f2);
        if (!f1 || !f2) orig = 0;
        printf("[aspect] the views' game camera hooks: %s (main+0x4fdc10)\n", orig ? "on" : "NOT hooked");
    }
    if (views) {
        u64 orig = rt_hook_function(0x7103555140ull, rt_native(wide_copy, "ultrawide framing for the picture"));
        if (orig) copy_orig = rt_lookup(orig);
        frame_hook_add(FRAME_HOOK_LINE, 300, fight_line, NULL, NULL);
        u64 prep = rt_hook_function(0x7103747820ull, rt_native(wide_prep, "ultrawide framing put back"));
        if (prep) prep_orig = rt_lookup(prep);
        printf("[aspect] wide framing for the picture: %s (main+0x3555140)\n", orig ? "on" : "NOT hooked");
    }
#endif
    phase = "SDK initialisation (nn::init::Start)";
    printf("[boot] nn::init::Start\n");
    fflush(stdout);
    rt_call(c, start);
    return 0;
}

/* The status lines' list of the guest threads and where each one waits. Making it stops them one by one and holds the kernel's
 * lock all the while, 50 to 100 ms: in a fight against another PC, a big rollback every 30 s. There it is left out as long as
 * frames come; a fight that stands still gets it. */
static void status_threads(void) {
    int rb_net_fight_now(void);   /* (hle_rb_core.c) */
    static u64 frames_then = ~0ull;
    u64 frames = present_frames();
    if (rb_net_fight_now() && frames != frames_then) fprintf(stderr, "[status] the threads are not listed during a fight against another PC\n");
    else kernel_dump_threads();
    frames_then = frames;
}

static void print_status(void) {
    fprintf(stderr, "\n[status] %.0f s into %s; GPU: %llu submissions, %llu command lists, %llu draws, %llu clears, %llu compute launches (%llu run, %llu GPU-resident buffers made, %llu given up); %llu frames presented\n",
            (double)rt_now_ns() / 1e9, phase, gpu_stat_batches, gpu_stat_lists, gpu_stat_draws, gfx_stat_clears, gpu_stat_dispatches,
            gfx_stat_dispatched, gfx_stat_residents, gfx_stat_residents_retired,
            present_frames());
    fprintf(stderr, "[status] renderer: %llu draws drawn, %llu skipped (%llu shader, %llu topology, %llu target); %llu shaders (%llu failed), %llu textures (%llu unpacked); %llu ms watching writes; %llu buffers dropped after unmaps\n",
            gfx_stat_drawn, gfx_stat_skipped, gfx_skip_shader, gfx_skip_topology, gfx_skip_target, gfx_stat_shaders, gfx_stat_shader_failures, gfx_stat_textures, gfx_stat_unpacked,
            gfx_stat_watch_us / 1000, gfx_stat_unmap_dropped);
    gfx_status_lines();
    u32 fiber_slots, fibers_finalized;
    u64 fibers_made;
    fiber_counts(&fiber_slots, &fibers_finalized, &fibers_made);
    u32 hosts_alive;
    u64 hosts_back, hosts_bytes;
    fiber_host_counts(&hosts_alive, &hosts_back, &hosts_bytes);
    fprintf(stderr, "[status] fibers: %llu started, %u host fibers (%u finalized, kept for the next ones); %u host stacks now, %llu kept for savestates given back (%.1f MB)\n",
            (unsigned long long)fibers_made, fiber_slots, fibers_finalized, hosts_alive, (unsigned long long)hosts_back, (double)hosts_bytes / 1e6);
    kernel_map_status();
    kernel_thread_line("status");
    status_threads();
    fflush(stderr);
}

#ifndef _WIN32
int rt_window_init(void);                                  /* (linux/window.c; macos/window.m) */
_Noreturn void rt_window_loop(int every, void (*status)(void));

/* (the main thread runs the window's events: the status dumps, which stop every thread a
 * moment, go on a thread of their own so that input never waits for them) */
static DWORD WINAPI status_thread(LPVOID unused) {
    (void)unused;
    SetThreadDescription(GetCurrentThread(), L"status");
    for (;;) {
        Sleep((DWORD)status_every * 1000);
        print_status();
    }
}
#endif

#ifdef __APPLE__
#include <crt_externs.h>
#include <limits.h>
#include <sys/resource.h>
#include <sys/sysctl.h>

/* The log and the working folder, once: from mac_start, or before main from the first constructor that reads a settings
 * file (hle_rb_core.c's rb_init: display.ini, online_rollback.txt). Those are found from the working folder, once for the
 * whole run (hle_config.c): read from /, where `open` starts an app, the player's settings were not there. */
static int mac_log_failed;
static const char *mac_modules;   /* (the app's own dump/modules, no directory given) */
void mac_folder(void) {
    static int done;
    if (done) return;
    done = 1;
    const char *log = getenv("SSBU_LOG"), *cwd = getenv("SSBU_CWD");
    if (log && *log) {
        int fd = open(log, O_WRONLY | O_CREAT | O_TRUNC | O_CLOEXEC, 0644);
        if (fd >= 0) { dup2(fd, 1); dup2(fd, 2); close(fd); }
        else mac_log_failed = errno;
    }
    if (cwd && *cwd && chdir(cwd)) fprintf(stderr, "[boot] cannot work in %s (errno %d)\n", cwd, errno);
    if (*_NSGetArgc() >= 2 && (*_NSGetArgv())[1][0] != '-') return;
    static char tree[PATH_MAX], modules[PATH_MAX + 16];
    snprintf(tree, sizeof tree, "%s", rt_exe_path());
    char *slash;
    for (int up = 0; up < 3; up++) {   /* ssbu, MacOS, Contents: the app */
        if (!(slash = strrchr(tree, '/'))) return;
        *slash = 0;
    }
    size_t n = strlen(tree);
    if (n < 4 || strcmp(tree + n - 4, ".app")) return;   /* (not an app: the directory must be given) */
    for (int up = 0; up < 2; up++) {   /* the app, build-mac: the tree */
        if (!(slash = strrchr(tree, '/')) || slash == tree) return;
        *slash = 0;
    }
    snprintf(modules, sizeof modules, "%s/dump/modules", tree);
    mac_modules = modules;
    if (cwd && *cwd) return;
    char root[PATH_MAX], probe[PATH_MAX + 32];
    snprintf(root, sizeof root, "%s", tree);
    for (;;) {
        struct stat st;
        snprintf(probe, sizeof probe, "%s/tools/recomp.py", root);
        if (!stat(probe, &st)) { if (chdir(root)) fprintf(stderr, "[boot] cannot work in %s (errno %d)\n", root, errno); return; }
        if (!(slash = strrchr(root, '/')) || slash == root) return;
        *slash = 0;
    }
}

/* macOS, before anything else: the guest's address space (rt_guest_window: first, before the
 * system's allocations can take any of it - after only the log, which maps nothing), more open
 * files than macOS's 256 by default (the game's own, RomFS sources, sockets), and what a start
 * from Finder or `open` needs - no terminal and / as the working folder: SSBU_LOG=<file> takes
 * stdout and stderr, SSBU_CWD=<dir> the working folder. Run as the app
 * (<tree>/build-mac/OpenSmash.app/Contents/MacOS/ssbu) with no directory given, the tree's
 * dump/modules is the one, and (without SSBU_CWD) the port's root - the nearest folder up from
 * the tree with tools/recomp.py - the working folder, where reports/ goes as everywhere. *dir
 * and *options: the directory, and where options start. */
static void mac_start(const char **dir, int *options) {
    /* (the log first, so that a window that cannot be had is told there: started from Finder
     * or `open`, stderr goes nowhere) */
    mac_folder();
    if (!rt_guest_window()) {
        fprintf(stderr, "cannot reserve the guest's memory (512 GiB of address space at %#llx): see above\n", RT_MEMBASE);
        ExitProcess(2);
    }
    if (mac_log_failed) fprintf(stderr, "[boot] cannot write the log %s (errno %d)\n", getenv("SSBU_LOG"), mac_log_failed);
    int max_files = 0;
    size_t len = sizeof max_files;
    struct rlimit rl;
    if (sysctlbyname("kern.maxfilesperproc", &max_files, &len, NULL, 0) || max_files <= 0) max_files = 10240;
    if (!getrlimit(RLIMIT_NOFILE, &rl)) {
        rlim_t want = max_files < 10240 ? (rlim_t)max_files : 10240;
        if (rl.rlim_max != RLIM_INFINITY && want > rl.rlim_max) want = rl.rlim_max;
        if (rl.rlim_cur < want) { rl.rlim_cur = want; setrlimit(RLIMIT_NOFILE, &rl); }
    }
    if (mac_modules) { *dir = mac_modules; *options = 1; }
}
#endif

#ifdef SSBU_GAME_DLL
/* The game library cannot be used: why (detail, for the log), and what a player does about it. */
static int game_refused(int quiet, const char *path, const char *detail) {
    static const char text[] =
        "This OpenSmash's game library (" RT_GAME_LIBRARY ") is missing, or was built for another version of "
        "OpenSmash. Run OpenSmash.exe again: it builds the game for this version.";
    fprintf(stderr, "[boot] cannot use the game library %s: %s\n%s\n", path, detail, text);
#ifdef _WIN32
    if (!quiet) MessageBoxA(NULL, text, "OpenSmash", MB_OK | MB_ICONERROR);
#else
    (void)quiet;
#endif
    return 0;
}

#ifdef _WIN32
/* Why Windows did not load it, for the log: error 126 is "not found" for the file itself and for a library it needs. */
static void game_load_why(const wchar_t *path, DWORD error, char *out, size_t n) {
    int there = GetFileAttributesW(path) != INVALID_FILE_ATTRIBUTES;
    const char *why = !there ? "the file is not there: not built, or taken away since (an antivirus does that)"
                    : error == ERROR_MOD_NOT_FOUND ? "the file is there, a library it needs is not"
                    : "the file is there";
    snprintf(out, n, "it could not be loaded (error %lu): %s", error, why);
}
#endif

/* The game library (runtime/game_dll.h), from beside the program (on macOS the app's
 * Frameworks): loaded, its interface checked against this runtime's, then bound - each runtime
 * function it calls, by name; each HLE_WRAP's original; its hook slots, which its constructors
 * listed as it loaded (added here in their order, as the program's own would have been); its
 * modules. 0 if it cannot be used, said why. quiet: no message box (ssbu --game-library). */
static int game_open(int quiet) {
    char path[4096], detail[512];
#ifdef _WIN32
    wchar_t wide[MAX_PATH + 32];
    DWORD n = GetModuleFileNameW(NULL, wide, MAX_PATH);
    wchar_t *slash = n && n < MAX_PATH ? wcsrchr(wide, L'\\') : NULL;
    if (!slash) return game_refused(quiet, RT_GAME_LIBRARY, "the program's own folder is not known");
    wcscpy(slash + 1, L"" RT_GAME_LIBRARY);
    snprintf(path, sizeof path, "%ls", wide);
    HMODULE lib = LoadLibraryExW(wide, NULL, LOAD_WITH_ALTERED_SEARCH_PATH);
    if (!lib) {
        game_load_why(wide, GetLastError(), detail, sizeof detail);
        return game_refused(quiet, path, detail);
    }
    RtGameEntry *entry = (RtGameEntry *)(void *)GetProcAddress(lib, RT_GAME_ENTRY);
#else
#ifdef __APPLE__
    snprintf(path, sizeof path - 64, "%s", rt_exe_path());   /* <app>/Contents/MacOS/ssbu */
    char *slash = strrchr(path, '/');
    if (slash) { *slash = 0; slash = strrchr(path, '/'); }
    if (slash) snprintf(slash, sizeof path - (size_t)(slash - path), "/Frameworks/%s", RT_GAME_LIBRARY);
#else
    ssize_t len = readlink("/proc/self/exe", path, sizeof path - 64);
    path[len > 0 ? len : 0] = 0;
    char *slash = strrchr(path, '/');
    if (slash) snprintf(slash + 1, sizeof path - (size_t)(slash + 1 - path), "%s", RT_GAME_LIBRARY);
#endif
    if (!slash) return game_refused(quiet, RT_GAME_LIBRARY, "the program's own folder is not known");
    void *lib = dlopen(path, RTLD_NOW | RTLD_LOCAL);
    if (!lib) return game_refused(quiet, path, dlerror());
    RtGameEntry *entry = (RtGameEntry *)dlsym(lib, RT_GAME_ENTRY);
#endif
    if (!entry) return game_refused(quiet, path, "it has no " RT_GAME_ENTRY ": not a game library");
    const RtGameTables *t = entry();
    if (!t || t->abi != RT_GAME_ABI) {
        snprintf(detail, sizeof detail, "it is built for game interface %u, and this runtime's is %u", t ? t->abi : 0, RT_GAME_ABI);
        return game_refused(quiet, path, detail);
    }
    static const u32 sizes[4] = RT_GAME_SIZES;
    if (memcmp(t->sizes, sizes, sizeof sizes)) {
        snprintf(detail, sizeof detail, "its structures are not this runtime's (their sizes %u %u %u %u, here %u %u %u %u): "
                 "built from other runtime headers", t->sizes[0], t->sizes[1], t->sizes[2], t->sizes[3], sizes[0], sizes[1],
                 sizes[2], sizes[3]);
        return game_refused(quiet, path, detail);
    }
    if (!t->isa || strcmp(t->isa, RT_GAME_ISA)) {
        snprintf(detail, sizeof detail, "it is compiled for %s, and this runtime for %s", t->isa ? t->isa : "?", RT_GAME_ISA);
        return game_refused(quiet, path, detail);
    }
    /* the runtime functions it calls: each one this runtime must have, and every HLE and HLE_WRAP
     * it has must be among them (the game's C is written for one set of them: tools/recomp.py) */
    u32 hle = 0, wraps = 0, wraps_here = 0;
    for (u32 k = 0; k < rt_game_func_count; k++) wraps_here += !strncmp(rt_game_funcs[k].name, "hle_", 4);
    for (u32 i = 0; i < t->import_count; i++) {
        const char *name = t->imports[i].name;
        RtGameFn *fn = NULL;
        for (u32 k = 0; k < rt_game_func_count && !fn; k++)
            if (!strcmp(rt_game_funcs[k].name, name)) { fn = rt_game_funcs[k].fn; wraps += !strncmp(name, "hle_", 4); }
        for (u32 k = 0; k < hle_count && !fn && !strncmp(name, "hle_", 4); k++)
            if (!strcmp(hle_table[k].name, name + 4)) { fn = (RtGameFn *)hle_table[k].fn; hle++; }
        if (!fn) {
            snprintf(detail, sizeof detail, "it calls %s, which this runtime does not have: built from other runtime sources", name);
            return game_refused(quiet, path, detail);
        }
        *t->imports[i].slot = fn;
    }
    if (hle != hle_count || wraps != wraps_here) {
        snprintf(detail, sizeof detail, "it is built for other native functions (%u of this runtime's %u HLE, %u of its %u "
                 "HLE_WRAP): built from other runtime sources", hle, hle_count, wraps, wraps_here);
        return game_refused(quiet, path, detail);
    }
    for (u32 k = 0; k < rt_game_func_count; k++) {
        if (!rt_game_funcs[k].orig) continue;
        u32 i = 0;
        while (i < t->orig_count && t->origs[i].addr != rt_game_funcs[k].addr) i++;
        if (i == t->orig_count) {
            snprintf(detail, sizeof detail, "it has no original of HLE_WRAP(%llx): built from other runtime sources",
                     (unsigned long long)rt_game_funcs[k].addr);
            return game_refused(quiet, path, detail);
        }
        *rt_game_funcs[k].orig = t->origs[i].fn;
    }
    u32 hooks = 0;
    for (RtHook *h = *t->hooks; h; h = h->next) hooks++;
    RtHook **list = hooks ? malloc(hooks * sizeof *list) : NULL;
    if (hooks && !list) return game_refused(quiet, path, "no memory for its hook slots' list");
    u32 at = 0;
    for (RtHook *h = *t->hooks; h; h = h->next) list[at++] = h;
    while (at) rt_hook_add(list[--at]);   /* (rt_hook_add puts each in front: the oldest goes in first) */
    free(list);
    rt_module_main = *t->boot[0];
    rt_module_subsdk0 = *t->boot[1];
    rt_module_sdk = *t->boot[2];
    game_nros = t->nros;
    game_nro_count = t->nro_count;
    fprintf(stderr, "[boot] game library %s: interface %u, %u runtime functions bound, %u hook slots, %u NROs\n", path,
            t->abi, t->import_count, hooks, t->nro_count);
    return 1;
}
#endif

/* The game is version 13.0.5: its main module's build id (tools/game_version.py MAIN_BUILD_ID, which
 * tests/test_game_version.py checks this against). The build refuses other versions; a game built
 * from one before that (or by hand) says so plainly and stops - not a crash report, not a bug. */
#define REQUIRED_VERSION "13.0.5"
#define REQUIRED_MAIN_BUILD "21450C647B8C5940ED5B68218EA128FD3C5D597D"

static int game_version_ok(void) {
    const char *id = rt_module_main.build_id;
    if (id && !_stricmp(id, REQUIRED_MAIN_BUILD)) return 1;
    static const char text[] =
        "This OpenSmash was built from another version of the game, and OpenSmash needs version "
        REQUIRED_VERSION ". Put the game's " REQUIRED_VERSION " update (an .nsp file) in your game folder, next to the "
        "game, and run OpenSmash.exe again: it sets this folder up again, keeping your save and settings.";
    fprintf(stderr, "[boot] the game's main module is %s, not %s's (%s)\n%s\n", id ? id : "unknown",
            REQUIRED_VERSION, REQUIRED_MAIN_BUILD, text);
#ifdef _WIN32
    MessageBoxA(NULL, text, "OpenSmash", MB_OK | MB_ICONERROR);
#endif
    return 0;
}

/* SSBU_CRASH_TEST=<seconds>[,<guest address, hex>]: a deliberate fault then (to try the crash report and minidump):
 * a write to address 0, or a read of that guest address (an unmapped one: the report's memory section).
 * Linux, "stack" for the address: a fault with its frame pointer ruined, which the report itself falls over (crash_torn.h). */
static DWORD WINAPI crash_test(void *seconds) {
    Sleep((DWORD)(uintptr_t)seconds * 1000);
    const char *e = getenv("SSBU_CRASH_TEST"), *comma = e ? strchr(e, ',') : NULL;
#ifdef __linux__
    if (comma && !strcmp(comma + 1, "stack")) { fprintf(stderr, "[test] SSBU_CRASH_TEST: a fault with a ruined stack\n"); torn_test(); }
#endif
    if (comma) {
        u64 g = strtoull(comma + 1, NULL, 16);
        fprintf(stderr, "[test] SSBU_CRASH_TEST: reading guest address %#llx\n", g);
        (void)*(volatile u32 *)G2H(g);
    }
    fprintf(stderr, "[test] SSBU_CRASH_TEST: writing to address 0\n");
    *(volatile int *)0 = 0;
    return 0;
}

int main(int argc, char **argv) {
    const char *dir = argc >= 2 ? argv[1] : NULL;
    int options = 2;   /* (where the options after it start) */
#ifdef _WIN32
    if (argc == 2 && !strcmp(argv[1], "--yuzu-client-check")) { puts("yuzu-room-client protocol=1"); return 0; }
    if (argc >= 6 && !strcmp(argv[1], "--write-dump")) return write_dump_main(argv);
    if (argc >= 3 && !strcmp(argv[1], "--warm-shaders")) return gfx_warm_shaders_main(argv[2], argc >= 4 ? argv[3] : "");
#elif defined(__linux__) || defined(__APPLE__)
    /* (macOS: macos/gpu_metal_ready.h) */
    if (argc >= 3 && !strcmp(argv[1], "--warm-shaders")) return gfx_warm_shaders_main(argv[2], argc >= 4 ? argv[3] : "");
#endif
#ifdef __APPLE__
    mac_start(&dir, &options);
#endif
#ifdef SSBU_GAME_DLL
    if (argc == 2 && !strcmp(argv[1], "--game-library")) return game_open(1) ? 0 : 4;
#endif
    if (!dir) { fprintf(stderr, "usage: ssbu <directory with *.reloc.bin images> [--trace]\n"); return 2; }
    display_dpi_aware();
#ifdef _WIN32
    _setmaxstdio(2048);   /* (fopen's files open at once: 512 without this, mods and logs included) */
    {   /* which build this is, for reports */
        wchar_t exe[MAX_PATH];
        WIN32_FILE_ATTRIBUTE_DATA fa;
        SYSTEMTIME st = {0};
        GetModuleFileNameW(NULL, exe, MAX_PATH);
        if (GetFileAttributesExW(exe, GetFileExInfoStandard, &fa)) {
            FILETIME local;
            FileTimeToLocalFileTime(&fa.ftLastWriteTime, &local);
            FileTimeToSystemTime(&local, &st);
        }
        fprintf(stderr, "[boot] %ls, built %04u-%02u-%02u %02u:%02u\n", exe, st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute);
    }
    {   /* (SSBU_CPU_LIMIT=<n>[@<first>], tests: cpu_count.h) a smaller PC: the process on n logical processors */
        const char *e = getenv("SSBU_CPU_LIMIT");
        unsigned n = e && *e ? (unsigned)strtoul(e, NULL, 10) : 0, first = e && strchr(e, '@') ? (unsigned)strtoul(strchr(e, '@') + 1, NULL, 10) : 0;
        if (n && n + first <= 64) {
            DWORD_PTR m = (n >= 64 ? ~(DWORD_PTR)0 : (((DWORD_PTR)1 << n) - 1)) << first;
            fprintf(stderr, "[boot] SSBU_CPU_LIMIT: %u logical processors from %u (mask %llx): %s; pools sized for %u\n", n, first,
                    (unsigned long long)m, SetProcessAffinityMask(GetCurrentProcess(), m) ? "set" : "NOT set", rt_cpu_count());
        }
    }
    {   /* (PC test, 2026-12-07: when the game started, by the clock - beside the launcher's steps in build\work\launch_timing.log -
         * and the first 9 s sampled: what the start spends its time on. SSBU_BOOT_PROFILE=1: the sampling too) */
        const char *e = getenv("SSBU_BOOT_PROFILE");
        {
            SYSTEMTIME now; GetLocalTime(&now);
            FILETIME pc, pe, pk, pu, pn; double age = 0;
            if (GetProcessTimes(GetCurrentProcess(), &pc, &pe, &pk, &pu)) {
                GetSystemTimeAsFileTime(&pn);
                ULARGE_INTEGER a, b; a.LowPart = pc.dwLowDateTime; a.HighPart = pc.dwHighDateTime; b.LowPart = pn.dwLowDateTime; b.HighPart = pn.dwHighDateTime;
                age = b.QuadPart > a.QuadPart ? (double)(b.QuadPart - a.QuadPart) / 1e7 : 0;
            }
            fprintf(stderr, "[boot] started at %02u:%02u:%02u.%03u (the process %.2f s old)\n", now.wHour, now.wMinute, now.wSecond, now.wMilliseconds, age);
            void profile_start(double seconds);
            if (e && *e == '1') profile_start(9.0);
        }
    }
    {   /* started again from the settings (hle_settings.c settings_restart): the game before is
         * still letting go of its memory (with the shader prewarm, gigabytes) - wait for it, so the
         * two never hold theirs at once (a PC with little memory ran out on a restart) */
        const char *from = getenv("SSBU_RESTART_FROM");
        if (from && *from) {
            HANDLE before = OpenProcess(SYNCHRONIZE, FALSE, (DWORD)strtoul(from, NULL, 10));
            if (before) {
                DWORD w = WaitForSingleObject(before, 15000);
                CloseHandle(before);
                fprintf(stderr, "[boot] started again: the game before %s\n", w == WAIT_OBJECT_0 ? "has ended" : "is still ending (15 s waited)");
            }
            SetEnvironmentVariableA("SSBU_RESTART_FROM", NULL);
        }
    }
#else
    {   /* which build this is, for reports (and the time zone read now, not first in a crash report) */
        char exe[4096];
#ifdef __APPLE__
        snprintf(exe, sizeof exe, "%s", rt_exe_path());
        ssize_t len = (ssize_t)strlen(exe);
#else
        ssize_t len = readlink("/proc/self/exe", exe, sizeof exe - 1);
#endif
        exe[len > 0 ? len : 0] = 0;
        struct stat st;
        struct tm tm = {0};
        tzset();
        if (len > 0 && !stat(exe, &st)) localtime_r(&st.st_mtime, &tm);
        fprintf(stderr, "[boot] %s, built %04d-%02d-%02d %02d:%02d\n", exe, tm.tm_year + 1900, tm.tm_mon + 1, tm.tm_mday, tm.tm_hour, tm.tm_min);
    }
#endif
#ifdef SSBU_GAME_DLL
    if (!game_open(0)) return 4;
#endif
    rt_build_commit_boot();   /* (the commit this build is, and the sources': SSBU_BUILD_COMMIT_CHECK) */
    if (!game_version_ok()) return 4;
    for (int i = options; i < argc; i++) {
        if (!strcmp(argv[i], "--trace")) rt_trace = 1;
        if (!strcmp(argv[i], "--status") && i + 1 < argc) status_every = atoi(argv[++i]);
    }
    settings_args(argc, argv);   /* --online: the netplay settings from online_*.txt (hle_settings.c) */
#ifdef _WIN32
    crash_reporter_start();
    AddVectoredExceptionHandler(1, on_fault);
    protections_line();
    int exit_report = exit_report_on();
    if (exit_report) {
        AddVectoredExceptionHandler(0, last_chance_first); SetUnhandledExceptionFilter(last_chance_unhandled);
        signal(SIGABRT, on_abort); _set_invalid_parameter_handler(on_invalid_parameter);
    }
    if (getenv("SSBU_DEBUG_CAMERA_HUNT")) { AddVectoredExceptionHandler(1, hunt_fault); frame_hook_add(FRAME_HOOK_END, 300, NULL, hunt_scan, NULL); }
    dump_helper_start();
#else
    install_signals();
    setvbuf(stdout, NULL, _IOLBF, 0);
    fprintf(stderr, "[mem] write watch: %s\n", rt_ww_mode());
#endif
    if (getenv("SSBU_CRASH_TEST")) CloseHandle(CreateThread(NULL, 0, crash_test, (void *)(uintptr_t)atoi(getenv("SSBU_CRASH_TEST")), 0, NULL));
    rt_data_dir = dir;
    void mods_start(const char *data_dir);   /* (hle_mod_switch.c: a pending apply of the mods, the code patches' switch) */
    mods_start(dir);
    void discord_start(void);   /* (net_discord.c: Discord's sign-in and Rich Presence, when its SDK is beside the program) */
    discord_start();
    kernel_init();
    load(dir);
    void mod_refresh_init(void);
    mod_refresh_init();   /* material lifetime hooks, before guest threads start */
    movie_test_start();
    void h264_open_ahead(const char *folder);   /* (gpu_h264.c: a movie's decoder, whose first opening is slow) */
    const char *warm_only = getenv("SSBU_VK_WARM_ONLY"), *shaders = getenv("SSBU_SHADER_CACHE");
    if (!(warm_only && *warm_only == '1') && !getenv("SSBU_SKYLINE_PROBE")) {   /* (Prepare Shaders' pass, the plugins' test: no movies) */
        char folder[1024];
        if (shaders) snprintf(folder, sizeof folder, "%s", shaders);   /* (the shader cache's folder, as gpu_vk.c's cache_dir) */
        else snprintf(folder, sizeof folder, "%s/../shadercache", dir);
        h264_open_ahead(folder);
    }
    test_fight_start();
#ifndef _WIN32
#ifndef __APPLE__
    void gfx_nv_cache_early(void);   /* (gpu_d3d11.c, #638: NVIDIA's driver cache path before SDL loads the Vulkan driver) */
    gfx_nv_cache_early();
    void gfx_mesa_cache_early(void);   /* (the same for Mesa's drivers) */
    gfx_mesa_cache_early();
#endif
    rt_window_init();   /* (SDL wants its window and events on the main thread, which then runs them) */
#endif
#ifndef __APPLE__   /* (ultrawide: Windows and Linux; on Linux after the window, so "auto" knows the monitor) */
    if (!display_shape_locked()) {
        frame_hook_add(FRAME_HOOK_END, 300, NULL, wide_camera, NULL);
        frame_hook_add(FRAME_HOOK_END, 300, NULL, net_match_watch, NULL);
        printf("[aspect] native: the fight camera and its framing told %.4g\n", display_aspect());
    }
    if (getenv("SSBU_DEBUG_CAM_TRACE")) frame_hook_add(FRAME_HOOK_END, 300, NULL, cam_trace, NULL);
#endif
    /* Guest call depth becomes host call depth, so the guest runs on a thread with a large stack. */
    HANDLE t = CreateThread(NULL, 512ull << 20, guest_main, NULL, STACK_SIZE_PARAM_IS_A_RESERVATION, NULL);
#ifdef _WIN32
    if (!exit_report)
        while (WaitForSingleObject(t, status_every ? status_every * 1000 : INFINITE) == WAIT_TIMEOUT) print_status();
    else   /* (v0.5.5: stdout is fully buffered into a pipe or a file on Windows - _IOLBF is _IOFBF there - so its lines are
            * flushed once a second, here, on a thread that does nothing else; a process that dies suddenly (exit_report_on)
            * leaves at most a second of them out of play.log. stderr is unbuffered.) */
        for (ULONGLONG status_at = GetTickCount64() + (ULONGLONG)status_every * 1000; WaitForSingleObject(t, 1000) == WAIT_TIMEOUT;) {
            fflush(stdout);
            if (status_every && GetTickCount64() >= status_at) { status_at += (ULONGLONG)status_every * 1000; print_status(); }
        }
#else
    (void)t;
    if (status_every > 0) CloseHandle(CreateThread(NULL, 0, status_thread, NULL, 0, NULL));
    rt_window_loop(0, NULL);
#endif
    return 0;
}
