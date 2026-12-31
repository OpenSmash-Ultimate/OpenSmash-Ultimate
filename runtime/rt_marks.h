/* Store marks: what was written to guest memory since the last savestate (hle_rb_state.c). One byte for each 256-byte block,
 * at a fixed address, set to 1 by every write: the compiled game's own (recomp.h's stores, tools/occ*), and through here
 * whatever native writes guest memory. P and G2H (host.h) give pointers that can only be read, so that the compiler finds what
 * forgets to; PW and G2W give one to write, and mark.
 *
 * The idea, the block's size, what a mark covers and the names PW, G2W, G2V, rt_wrote and rt_writing are AlephZeroChill's, from osu-dragoon
 * (runtime/rt_marks.h, GPL-3.0), as are most of the places in the runtime that use them.
 *
 * A mark at address m stands for the bytes m .. m + RT_MARK_REACH, past its block's end too: so one mark at the lowest address is
 * enough for stores close together, and for one across two blocks. Compiled code sets it after its stores, before any call. Stores
 * at SP plus a constant set none: a stack's pages are compared whole. */
#pragma once
#include "recomp.h"

#ifdef SSBU_STORE_MARKS   /* (recomp.h has the table's place and what a mark covers) */
#if !defined(_WIN32) && !defined(__linux__) && !defined(__APPLE__)
#error "SSBU_STORE_MARKS is for Windows, Linux and macOS only: nothing here makes the marks' table (host.c marks_reserve)"
#endif
#define RT_MARK_BLOCK       (1u << RT_MARK_SHIFT)
#define RT_MARK_TABLE       (uintptr_t)RT_MARK_OF(RT_MARK_LOW)
#define RT_MARK_TABLE_BYTES (RT_MARK_BYTES >> RT_MARK_SHIFT)
extern int rt_marks_on;                    /* the table is there, and the game's library marks its stores (host.c) */
/* (host.c) From here on, and until the game is closed, rollback does not go by the marks: something is about to write guest memory
 * that sets none, such as a mod's own library with plain pointers. Said before its first write; at any time, in a fight too: the next
 * save or load compares every open page whole, as without marks. why: a string that stays. */
extern const char *volatile rt_marks_refused;   /* why, or NULL */
void rt_marks_refuse(const char *why, const char *what);
/* Guest memory [addr, addr + bytes) was written: after the write. For a thread that a save does not wait for (the GPU's, the
 * sound's) and for a system call a save may come in between. Others may say it before (rt_writing). */
static inline void rt_wrote(u64 addr, u64 bytes) {
    if (!rt_marks_on || !bytes || addr - RT_MARK_LOW >= RT_MARK_BYTES || bytes > RT_MARK_LOW + RT_MARK_BYTES - addr) return;
    u8 *m = RT_MARK_OF(addr), *last = RT_MARK_OF(addr + bytes - 1);
    __atomic_thread_fence(__ATOMIC_RELEASE);
    do __atomic_store_n(m, 1, __ATOMIC_RELEASE); while (++m <= last);
}
/* The blocks said to be written before they are, since the last save (by the block's number, its low 16 bits): hle_rb_look.h leaves
 * their marks alone. */
extern u8 rt_held[1u << 16];
extern volatile int rt_held_any;
static inline void rt_holding(u64 addr, u64 bytes) {
    if (!rt_marks_on || !bytes) return;
    u64 b = addr >> RT_MARK_SHIFT, n = ((addr + bytes - 1) >> RT_MARK_SHIFT) - b + 1;
    if (n > sizeof rt_held) n = sizeof rt_held;
    for (; n; n--, b++) __atomic_store_n(&rt_held[(u16)b], 1, __ATOMIC_RELAXED);
    __atomic_store_n(&rt_held_any, 1, __ATOMIC_RELAXED);
}
void rb_look_start(void);                  /* (hle_rb_look.h) */
void rb_look_end(void);
#else
static inline void rt_wrote(u64 addr, u64 bytes) { (void)addr; (void)bytes; }
static inline void rt_holding(u64 addr, u64 bytes) { (void)addr; (void)bytes; }
static inline void rt_marks_refuse(const char *why, const char *what) { (void)why; (void)what; }
#endif
/* Guest memory that the caller writes now, before it waits for anything or calls guest code. */
static inline void *rt_writing(u64 addr, u64 bytes) { rt_holding(addr, bytes); rt_wrote(addr, bytes); return RT_HOST(addr); }
