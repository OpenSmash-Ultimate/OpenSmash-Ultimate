/* Host runtime interface shared by the loader, the native kernel and native SDK code. */
#pragma once
#include <windows.h>

#include "module.h"
#include "rt_marks.h"

/* ---- guest address space ---------------------------------------------------------
 * Everything the guest can see lives below 2^39, as on the console. */
#define NATIVE_BASE  0x7300000000ull   /* guest addresses standing for native functions */
#define HEAP_BASE    0x7400000000ull   /* svcSetHeapSize */
#define HEAP_LIMIT   0x200000000ull
#define ALIAS_BASE   0x6000000000ull   /* 64 GiB, as on the console: the game reserves 62 GiB of it */
#define ALIAS_SIZE   0x1000000000ull
#define STACK_BASE   0x7700000000ull   /* thread stacks mapped by svcMapMemory, and the main stack */
#define STACK_SIZE   0x80000000ull
#define KERNEL_BASE  0x7780000000ull   /* thread-local regions */
#define KERNEL_THREADS 4000             /* guest threads a session can make: none's place is used again (kernel.c, hle_rb_state.c) */
#define SHARED_BASE  0x7800000000ull   /* memory system services share with the game (fonts) */
#define ASPACE_BASE  0x8000000ull
#define ASPACE_SIZE  0x7FF8000000ull

/* ---- native implementations of guest functions -------------------------------------
 * `HLE(name) { ... }` in any runtime source replaces the guest function exported under
 * that (mangled) name: the recompiler forwards the module's own function to it, and the
 * loader binds otherwise-undefined imports to it. Arguments arrive in the guest calling
 * convention (c->x[0..7], c->v[0..7]); results go back in c->x[0] / c->v[0]. */
#define HLE(sym) void hle_##sym(Cpu *c)
/* `HLE_WRAP(address) { ... }` wraps a guest function no module exports, at that (hex) address:
 * the recompiler keeps it as f_<address>_orig and sends every caller here instead. */
#define HLE_WRAP(addr) GuestFn f_##addr##_orig; void hle_wrap_##addr(Cpu *c)
/* `HLE_WRAP_EXPORT(name) { ... }` wraps the function exported under that (mangled) name in every
 * module that defines it, wherever the module lies (a fighter module's); `orig(c)` runs it. */
#define HLE_WRAP_EXPORT(sym) void hle_wrap_##sym(Cpu *c, GuestFn *orig)
/* Guest memory is mapped RT_MEMBASE above the guest's addresses (recomp.h: 0 but on macOS), so
 * a guest address handed to the host - as a pointer, to the C library, to the OS - goes through
 * these, as recomp.h's ld and st helpers do. */
#define P(T, addr) ((const T *)RT_HOST(addr))               /* guest pointer -> host pointer, to read */
#define G2H(addr) ((const void *)RT_HOST(addr))              /* guest address -> host pointer, to read */
#define PW(T, addr) ((T *)rt_writing(addr, sizeof(T)))       /* the same to write one T (rt_marks.h) */
#define G2W(addr, bytes) rt_writing(addr, bytes)             /* and to write so many bytes */
#define G2V(addr) RT_HOST(addr)                              /* for calls about the memory itself (VirtualAlloc ...) */
#define H2G(ptr) ((u64)(uintptr_t)(ptr) - RT_MEMBASE)        /* host pointer -> guest address */
#define RESULT(module, desc) ((u32)(module) | ((u32)(desc) << 9))
typedef struct HleEntry { const char *name; GuestFn *fn; } HleEntry;
extern const HleEntry hle_table[];
extern const u32 hle_count;

/* ---- loader ---------------------------------------------------------------------- */
void rt_call(Cpu *c, u64 guest_addr);                  /* call a guest function */
/* Call an exported guest function by name with up to six integer arguments; returns x0.
 * From native code running on a guest thread, using that thread's context. */
u64 rt_callsym(Cpu *c, const char *symbol, int n, ...);
u64 rt_now_ns(void);                                   /* monotonic time since the process started */
u64 rt_clock_ns(void);                                 /* monotonic time on the system timer's time line, cheap to ask */
u64 rt_guest_copy(const void *data, size_t size);      /* permanent guest-visible copy (e.g. a string) */
u64 rt_native(GuestFn *fn, const char *name);          /* guest address for a native function */
void rt_register_wrap(u64 addr, GuestFn **orig_slot);  /* keep an HLE_WRAP in front when rt_make_live runs in monolithic builds */
u64 rt_symbol(const char *name);                       /* guest address of an exported symbol, or 0 */
const char *rt_symbol_at(u64 addr, const char *prefix);   /* a name exported at that address starting so, or NULL */
const char *rt_describe(u64 guest_addr, char *buf, size_t n);   /* "module+0x1234" */
void rt_backtrace(void);
void rt_backtrace_thread(HANDLE thread, int max_frames);   /* another thread's guest frames */
void kernel_dump_threads(void);
void kernel_thread_line(const char *tag);              /* a log line: the guest threads so far */
_Noreturn void rt_fatal(const char *fmt, ...);         /* message + guest backtrace, then exit */
extern int rt_trace;
extern const char *rt_data_dir;                        /* where the module images (and romfs.cfg) live */
extern char rt_romfs_warning[320];                     /* (hle_fs.c) unconfirmed game data: a line for crash reports, or "" */
/* The game's three boot modules. The game's C defines them const; a --game-dll build
 * (SSBU_GAME_DLL) has them in a library of its own, and host.c holds copies of its tables,
 * filled in at load. */
#ifdef SSBU_GAME_DLL
extern RtModule rt_module_main, rt_module_subsdk0, rt_module_sdk;
#else
extern const RtModule rt_module_main, rt_module_subsdk0, rt_module_sdk;
#endif
u64 rt_load_nro(Cpu *c, u64 image);                     /* load the recompiled NRO; 0 if none matches */
u64 rt_load_nro_named(Cpu *c, const char *name);        /* the same by module name (Skyline plugins) */
u64 rt_module_export(u64 base, const char *symbol);     /* a loaded module's own export, or 0 */
u64 rt_resolve_weak(const char *name);                  /* export or native implementation, or 0 */
u64 rt_hook_function(u64 target, u64 replace);          /* redirect calls; returns the original */
GuestFn *rt_detour_entry(GuestFn *body, GuestFn *hook, int allow_new, u32 room); /* patch one function's direct calls */
void save_user(u64 uid[2]);                             /* (hle_env.c) that id itself */
void account_save_id(u64 uid[2]);                       /* (hle_env.c) the id naming a user's save folder */

/* ---- kernel ---------------------------------------------------------------------- */
void kernel_init(void);
void kernel_add_region(u64 base, u64 size, u32 state, u32 perm);   /* for svcQueryMemory */
int kernel_read64(u64 addr, u64 *out);                  /* 0 if no mapped memory holds addr */
void kernel_map_status(void);                           /* the status line of svcMapMemory's mappings */
Cpu *kernel_main_thread(u32 *handle);                  /* context + handle for the initial thread */
u32 kernel_new_session(void *session);                 /* a handle for a native IPC session */
void *kernel_session_of(u32 handle);
u32 kernel_create_event(void);                         /* a kernel event handle, for native code */
void kernel_copy_handle(u32 handle);                   /* native code hands the guest that handle again */
void fiber_counts(u32 *slots, u32 *finalized, u64 *made);   /* (hle_fiber.c) host fibers in use, spare; guest fibers started */
void fiber_host_counts(u32 *alive, u64 *back, u64 *bytes);   /* (hle_fiber.c) host stacks there are; those kept for savestates and given back since */

/* ---- native system services (ipc.c) ----------------------------------------------- */
void *ipc_connect(const char *port);                   /* a session on a named port, or NULL */
u32 ipc_request(Cpu *c, void *session, u64 message, u64 size);   /* handle one request in place */
void ipc_close(void *session);
void kernel_signal_event(u32 handle);
/* Point a guest nn::os::SystemEventType at a new kernel event; returns the event's handle. */
u32 rt_attach_system_event(Cpu *c, u64 system_event, int auto_clear);
