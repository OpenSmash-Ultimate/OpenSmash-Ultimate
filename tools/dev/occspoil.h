/* OCC_SPOIL: the last thing a function does that code of tools/occ_opt.c calls in a check (occsweep.py, occtest.py): junk in every
 * register the calling convention lets it change, below its stack, and all arithmetic flags set. System V: rax, rcx, rdx, rsi, rdi,
 * r8-r11 and all of ymm0-15; Windows: rax, rcx, rdx, r8-r11, ymm0-5 and the upper halves of ymm6-15. C compiled by clang leaves most
 * of them as they were: rsi and rdi, which only System V lets a callee change, came back whole from every stub, and code that
 * trusted them passed. OCC_SPOIL_KEEP: the same but rax, for a function that returns something. (A processor with AVX.) */
#pragma once
#define OCC_JUNK "0x5AA5C33C96690FF1"
#define OCC_SPOIL_COMMON "movabsq $" OCC_JUNK ", %%rcx\n" "movq %%rcx, %%rdx\n" "movq %%rcx, %%r8\n" "movq %%rcx, %%r9\n" "movq %%rcx, %%r10\n" "movq %%rcx, %%r11\n" \
    "vmovq %%rcx, %%xmm0\n" "vpunpcklqdq %%xmm0, %%xmm0, %%xmm0\n" "vinsertf128 $1, %%xmm0, %%ymm0, %%ymm0\n" \
    "vmovaps %%ymm0, %%ymm1\n" "vmovaps %%ymm0, %%ymm2\n" "vmovaps %%ymm0, %%ymm3\n" "vmovaps %%ymm0, %%ymm4\n" "vmovaps %%ymm0, %%ymm5\n" \
    "movq %%rcx, -8(%%rsp)\n" "movq %%rcx, -16(%%rsp)\n" "movq %%rcx, -24(%%rsp)\n" "movq %%rcx, -32(%%rsp)\n" "movq %%rcx, -64(%%rsp)\n" "movq %%rcx, -128(%%rsp)\n"
#define OCC_SPOIL_FLAGS "pushfq\n" "orq $0x8D5, (%%rsp)\n" "popfq\n"      /* (carry, parity, half carry, zero, sign, overflow) */
#define OCC_SPOIL_REGS "rcx", "rdx", "r8", "r9", "r10", "r11", "xmm0", "xmm1", "xmm2", "xmm3", "xmm4", "xmm5", "cc", "memory"
#ifdef OCC_SYSV
#define OCC_SPOIL_KEEP __asm__ volatile(OCC_SPOIL_COMMON "movq %%rcx, %%rsi\n" "movq %%rcx, %%rdi\n" \
    "vmovaps %%ymm0, %%ymm6\n" "vmovaps %%ymm0, %%ymm7\n" "vmovaps %%ymm0, %%ymm8\n" "vmovaps %%ymm0, %%ymm9\n" "vmovaps %%ymm0, %%ymm10\n" \
    "vmovaps %%ymm0, %%ymm11\n" "vmovaps %%ymm0, %%ymm12\n" "vmovaps %%ymm0, %%ymm13\n" "vmovaps %%ymm0, %%ymm14\n" "vmovaps %%ymm0, %%ymm15\n" \
    OCC_SPOIL_FLAGS : : : "rsi", "rdi", "xmm6", "xmm7", "xmm8", "xmm9", "xmm10", "xmm11", "xmm12", "xmm13", "xmm14", "xmm15", OCC_SPOIL_REGS)
#define OCC_CONV __attribute__((sysv_abi))
#else
#define OCC_SPOIL_KEEP __asm__ volatile(OCC_SPOIL_COMMON \
    "vinsertf128 $1, %%xmm0, %%ymm6, %%ymm6\n" "vinsertf128 $1, %%xmm0, %%ymm7, %%ymm7\n" "vinsertf128 $1, %%xmm0, %%ymm8, %%ymm8\n" "vinsertf128 $1, %%xmm0, %%ymm9, %%ymm9\n" "vinsertf128 $1, %%xmm0, %%ymm10, %%ymm10\n" \
    "vinsertf128 $1, %%xmm0, %%ymm11, %%ymm11\n" "vinsertf128 $1, %%xmm0, %%ymm12, %%ymm12\n" "vinsertf128 $1, %%xmm0, %%ymm13, %%ymm13\n" "vinsertf128 $1, %%xmm0, %%ymm14, %%ymm14\n" "vinsertf128 $1, %%xmm0, %%ymm15, %%ymm15\n" \
    OCC_SPOIL_FLAGS : : : OCC_SPOIL_REGS)
#define OCC_CONV
#endif
#define OCC_SPOIL do { __asm__ volatile("movabsq $" OCC_JUNK ", %%rax" : : : "rax"); OCC_SPOIL_KEEP; } while (0)
