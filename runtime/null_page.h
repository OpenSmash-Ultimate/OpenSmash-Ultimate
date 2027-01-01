/* The guest's page at address 0, read and written as an emulator does it (runtime/hle_null_page.c).
 *
 * Mods are mostly made and tried on emulators, and yuzu's family (Eden, Suyu, Citron...) goes on after a read
 * of unmapped memory: it gives 0, and a write is dropped ("Unmapped Read64 @ 0x188" in its log). So a plugin
 * that follows an empty pointer once in a while plays there. Example: Empoleon's side air (GameBanana's
 * emperte_falco) makes a weapon cloned from K. Rool's, whose set-up reads the parameters of a fighter that is
 * not in the match: *(0 + 0x188), a crash here and 0 there.
 *
 * How: the host instruction that faulted is run again, alone (the trap flag), with the register its address
 * comes from moved so that the address lands in a page of zeros of the thread's own; then the register gets its
 * value back. That does every form clang writes (mov, movzx, SSE, AVX, an add from memory, cmpxchg...) without
 * emulating one of them. This file is the part with no exception and no thread: which register that is, for
 * tests/test_null_page.py. */
#pragma once
#include <stdint.h>

#define NULL_PAGE_SIZE 0x10000u    /* (nothing of the guest's or of Windows' is ever below 64 KB) */

typedef struct NullPageOp {
    int reg;         /* the register to move, as x86 numbers them (0 rax .. 15 r15) */
    int loads_it;    /* 1: the instruction may write that register too (a load over its own base) */
} NullPageOp;

/* The instruction at p, whose memory operand is at fault. 1: *op says which register to move. 0: a form that is
 * not done this way (no base register, a call or jump through the operand, a string instruction, FS: or GS:, a
 * register that is both the address and a number the instruction works with): the fault is a crash, as before. */
static int null_page_decode(const uint8_t *p, NullPageOp *op) {
    int rex = 0, map = 1, vex = 0, vvvv = -1, i = 0;
    for (;; i++) {   /* the legacy prefixes */
        uint8_t b = p[i];
        if (b == 0x64 || b == 0x65 || b == 0x67) return 0;
        if (b != 0x66 && b != 0xF2 && b != 0xF3 && b != 0xF0 && b != 0x2E && b != 0x36 && b != 0x3E && b != 0x26) break;
        if (i > 8) return 0;
    }
    if ((p[i] & 0xF0) == 0x40) rex = p[i++];
    if (p[i] == 0xC5) {   /* VEX, 2 bytes: R only */
        vex = 1; map = 2; rex = p[i + 1] & 0x80 ? 0 : 4; vvvv = ~p[i + 1] >> 3 & 15; i += 2;
    } else if (p[i] == 0xC4) {   /* VEX, 3 bytes: R X B, the opcode map, W */
        uint8_t a = p[i + 1];
        vex = 1; rex = (a & 0x80 ? 0 : 4) | (a & 0x40 ? 0 : 2) | (a & 0x20 ? 0 : 1); map = (a & 31) + 1; vvvv = ~p[i + 2] >> 3 & 15; i += 3;
    } else if (p[i] == 0x62) return 0;   /* (AVX-512: no build has it) */
    else if (p[i] == 0x0F) {
        i++; map = 2;
        if (p[i] == 0x38) { map = 3; i++; } else if (p[i] == 0x3A) { map = 4; i++; }
    }
    uint8_t code = p[i++], modrm = p[i++];
    if (map == 1) {   /* the one-byte opcodes with a ModRM byte (the others: string instructions, push, moffs...) */
        int alu = code < 0x40 && (code & 7) < 4;
        int other = code == 0x63 || code == 0x69 || code == 0x6B || (code >= 0x80 && code <= 0x8B) || code == 0xC0 || code == 0xC1 ||
                    code == 0xC6 || code == 0xC7 || (code >= 0xD0 && code <= 0xD3) || code == 0xF6 || code == 0xF7 || code == 0xFE || code == 0xFF;
        if (!alu && !other) return 0;
        if (code == 0xFF && (modrm >> 3 & 7) > 1) return 0;   /* (call, jmp, push through it) */
    }
    if (vex && map == 3 && code >= 0x90 && code <= 0x93) return 0;   /* (gathers: many addresses) */
    int mod = modrm >> 6, rm = modrm & 7, reg = (modrm >> 3 & 7) | (rex & 4) << 1, base;
    if (mod == 3) return 0;
    if (rm == 4) {   /* a SIB byte */
        uint8_t sib = p[i];
        base = (sib & 7) | (rex & 1) << 3;
        if ((sib & 7) == 5 && mod == 0) {   /* no base: the index, when it counts once */
            base = (sib >> 3 & 7) | (rex & 2) << 2;
            if (base == 4 || sib >> 6) return 0;
        } else {
            int index = (sib >> 3 & 7) | (rex & 2) << 2;
            if (index != 4 && index == base) return 0;   /* (it would move twice) */
        }
    } else {
        if (rm == 5 && mod == 0) return 0;   /* (relative to the instruction) */
        base = rm | (rex & 1) << 3;
    }
    if (base == 4) return 0;   /* (rsp) */
    /* The register as an operand too: a plain load writes it (its new value stays), a plain store's value is
     * dropped anyway; with anything else its moved value would be worked with. (An SSE or AVX register has
     * the same number and is not it, but for the few that move to or from a general one: taken as if it were.) */
    int load = 0, store = 0, vector = 0;
    if (map == 1) { load = code == 0x8B || code == 0x8A || code == 0x63; store = code == 0x89 || code == 0x88 || code == 0xC6 || code == 0xC7; }
    else if (map == 2) {
        load = !vex && (code == 0xB6 || code == 0xB7 || code == 0xBE || code == 0xBF);
        vector = (code >= 0x10 && code <= 0x17) || (code >= 0x28 && code <= 0x2B) || code == 0x2E || code == 0x2F || (code >= 0x51 && code <= 0x7F) ||
                 code == 0xC2 || code == 0xC6 || code >= 0xD0;
        if (code >= 0x90 && code <= 0x9F) reg = -1;   /* (setcc: no register) */
    } else {
        vector = code < 0xF0;
        /* (BMI's, on general registers: vvvv is one too, and mulx works with rdx) */
        if (vex && !vector && (vvvv == base || (code == 0xF6 && base == 2))) return 0;
    }
    /* (group opcodes: ModRM's reg field is part of the opcode, no register) */
    int group = map == 1 && (code == 0x80 || code == 0x81 || code == 0x83 || code == 0xC0 || code == 0xC1 || code == 0xC6 || code == 0xC7 ||
                             (code >= 0xD0 && code <= 0xD3) || code == 0xF6 || code == 0xF7 || code == 0xFE || code == 0xFF);
    if (reg == base && !group && !load && !store && !vector) return 0;
    if (base == 0 && map == 1 && (code == 0xF6 || code == 0xF7) && (modrm >> 3 & 7) > 3) return 0;   /* (mul, div: rax is worked with) */
    if (base <= 2 && base != 1 && map == 2 && (code == 0xB0 || code == 0xB1 || code == 0xC7)) return 0;   /* (cmpxchg's own rax, rdx) */
    op->reg = base;
    op->loads_it = reg == base && load;
    return 1;
}
