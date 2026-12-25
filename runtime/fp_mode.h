/* fp_mode.h: the floating point mode of the threads that run the game's code (rounding, flush to zero, trapped exceptions), kept as the
 * console has it. A Switch thread starts with FPCR 0: round to nearest, numbers too small for the normal range kept (not flushed to
 * zero), nothing trapped. The game never asks for anything else: no FPCR write in main nor in the fighters' modules (24/12/2026; the
 * SDK's own fesetround and exception return have them, nobody outside it names fesetround). x86-64's mode for that is MXCSR 1F80, what
 * a Windows thread starts with, Arm's is FPCR 0. The recompiled code relies on it and never sets it (the guest's FPCR is a word of its
 * context). But a library in this process - a driver, an overlay, a capture tool - can leave another on a thread of the game's; that PC
 * alone then rounds differently, and an online match comes apart by a last bit. fp_mode_check: a register read and a compare. */
#pragma once
#include <stdint.h>
#if defined(__aarch64__) || defined(_M_ARM64)
#define FP_MODE_MASK 0x07C89F07u   /* FPCR: AHP, DN, FZ, RMode, FZ16, NEP, AH, FIZ, and the traps (IDE, IXE to IOE) */
#define FP_MODE_USUAL 0u
static inline uint32_t fp_mode_get(void) { uint64_t v; __asm__ __volatile__("mrs %0, fpcr" : "=r"(v)); return (uint32_t)v; }
static inline void fp_mode_set(uint32_t v) { uint64_t w = v; __asm__ __volatile__("msr fpcr, %0" : : "r"(w)); }
#else
#include <xmmintrin.h>
#define FP_MODE_MASK 0xFFC0u       /* MXCSR but for its flags of what has happened (bits 0-5) */
#define FP_MODE_USUAL 0x1F80u
static inline uint32_t fp_mode_get(void) { return _mm_getcsr(); }
static inline void fp_mode_set(uint32_t v) { _mm_setcsr(v); }
#endif
/* 0: the thread's mode is the usual one. Else what it was (its mode bits), or'ed with 1 << 31 so that Arm's or x86's 0 is told too;
 * put back if `repair` (the flags of what has happened stay). */
#define FP_MODE_ODD 0x80000000u
static inline uint32_t fp_mode_check(int repair) {
    uint32_t v = fp_mode_get();
    if (__builtin_expect((v & FP_MODE_MASK) == FP_MODE_USUAL, 1)) return 0;
    if (repair) fp_mode_set((v & ~FP_MODE_MASK) | FP_MODE_USUAL);
    return (v & FP_MODE_MASK) | FP_MODE_ODD;
}
