"""The integer and memory instructions tools/occ.py emits inline instead of calling the Lifter's statement as a helper.

Each form here is the machine form of the C tools/lift.py writes for it (the function named in each comment), the
guest registers read from and written to the context; anything not listed (and every encoding the Lifter rejects,
which it has already done by the time emit() is called) goes to the helper. tools/dev/occtest.py checks these against
the helpers and against unicorn."""
import struct

import occ_x64 as X
from a64 import sx
from lift import decode_bit_masks
from occ_x64 import RAX, RBX, RCX, RDX, RSP

XO = lambda n: 8 * n
SPO = 248
VO = lambda n: 256 + 16 * n
F = 0x20
NF, ZF, CF, VF = F, F + 4, F + 8, F + 12
M64 = (1 << 64) - 1


class Native:
    def __init__(self):
        self.counts = {}

    # ------------------------------------------------------------------ helpers
    def get(self, a, reg, n, sf, sp=False):
        """reg = reg(n, sf, sp) (lift.py's a64.reg): 31 is zero, or SP where sp."""
        if n == 31 and not sp:
            a.alu_rr("xor", reg, reg, 0)
        elif n == 31:
            a.load(reg, (RBX, SPO), 8 if sf else 4)
        else:
            a.load(reg, (RBX, XO(n)), 8 if sf else 4)

    def put(self, a, n, reg, sp=False):
        """wr(n, ...): the value (already zero-extended for a 32-bit result) to Xn, SP for 31 where sp, else nowhere."""
        if n == 31 and not sp:
            return
        a.store((RBX, SPO if n == 31 else XO(n)), reg, 8)

    def imm(self, a, reg, v, sf):
        a.mov_ri(reg, v & (M64 if sf else 0xFFFFFFFF))

    def flags4(self, a, n_cc, z_cc, c_cc, v_cc):
        a.setcc_m(n_cc, (RSP, NF))
        a.setcc_m(z_cc, (RSP, ZF))
        a.setcc_m(c_cc, (RSP, CF))
        a.setcc_m(v_cc, (RSP, VF))

    def shifted(self, a, reg, kind, amount, sf):
        """lift.shifted: LSL, LSR, ASR, ROR by an immediate, at the operation's width."""
        if amount == 0:
            return
        a.shift_ri(("shl", "shr", "sar", "ror")[kind], reg, amount, sf)

    def extended(self, a, reg, option, shift):
        """lift.extended (before the (u32) of a 32-bit operation, which the 32-bit op does): reg holds X(rm)."""
        if option == 0:
            a.raw(X._rex(0, reg, 0, reg) + b"\x0F\xB6" + bytes([0xC0 | (reg & 7) << 3 | (reg & 7)]))   # movzx r32, r8
        elif option == 1:
            a.raw(X._rex(0, reg, 0, reg) + b"\x0F\xB7" + bytes([0xC0 | (reg & 7) << 3 | (reg & 7)]))   # movzx r32, r16
        elif option == 2:
            a.raw(X._rex(0, reg, 0, reg) + b"\x89" + bytes([0xC0 | (reg & 7) << 3 | (reg & 7)]))       # mov r32, r32
        elif option == 4:
            a.raw(X._rex(1, reg, 0, reg) + b"\x0F\xBE" + bytes([0xC0 | (reg & 7) << 3 | (reg & 7)]))   # movsx r64, r8
        elif option == 5:
            a.raw(X._rex(1, reg, 0, reg) + b"\x0F\xBF" + bytes([0xC0 | (reg & 7) << 3 | (reg & 7)]))   # movsx r64, r16
        elif option == 6:
            a.raw(X._rex(1, reg, 0, reg) + b"\x63" + bytes([0xC0 | (reg & 7) << 3 | (reg & 7)]))       # movsxd r64, r32
        if shift:
            a.shift_ri("shl", reg, shift, 1)

    def addsub_out(self, a, sf, sub, setflags, rd, rd_sp):
        """After rax op= rcx (flags from it): the flags (lift.addsub) and the result."""
        if setflags:
            self.flags4(a, X.S, X.E, X.AE if sub else X.B, X.O)
        self.put(a, rd, RAX, sp=rd_sp)

    # ------------------------------------------------------------------ entry
    def emit(self, e, text, w, pc):
        a = e.a
        op0 = (w >> 25) & 0xF
        try:
            if op0 in (8, 9):
                ok = self.dp_imm(e, a, w, pc)
            elif op0 & 7 == 5:
                ok = self.dp_reg(e, a, w)
            elif op0 & 5 == 4:
                ok = self.load_store(e, a, w, pc)
            else:
                ok = False
        except _NotHere:
            ok = False
        return ok

    # ------------------------------------------------------------------ data processing (immediate): Lifter.dp_imm
    def dp_imm(self, e, a, w, pc):
        op = (w >> 23) & 7
        sf, rd, rn = w >> 31, w & 31, (w >> 5) & 31
        size = 64 if sf else 32
        base = e.L.base
        if op in (0, 1):
            imm = sx((((w >> 5) & 0x7FFFF) << 2) | ((w >> 29) & 3), 21)
            val = (pc & ~0xFFF) + (imm << 12) if sf else pc + imm
            if rd != 31:
                a.mov_ri(RAX, (base + val) & M64)
                self.put(a, rd, RAX)
            return True
        if op == 2:
            imm = ((w >> 10) & 0xFFF) << (12 if (w >> 22) & 1 else 0)
            sub, setflags = (w >> 30) & 1, (w >> 29) & 1
            self.get(a, RAX, rn, sf, sp=True)
            a.alu_ri("sub" if sub else "add", RAX, imm, sf)
            self.addsub_out(a, sf, sub, setflags, rd, not setflags)
            return True
        immr, imms, n = (w >> 16) & 63, (w >> 10) & 63, (w >> 22) & 1
        if op == 4:
            opc = (w >> 29) & 3
            mask = decode_bit_masks(n, imms, immr, size)
            self.get(a, RAX, rn, sf)
            if mask < 1 << 31 or (not sf):
                if mask >= 1 << 31:   # (32-bit: the imm32 is the mask's bits)
                    a.alu_ri(("and", "or", "xor", "and")[opc], RAX, mask - (1 << 32), 0)
                else:
                    a.alu_ri(("and", "or", "xor", "and")[opc], RAX, mask, sf)
            elif mask >= (1 << 64) - (1 << 31):
                a.alu_ri(("and", "or", "xor", "and")[opc], RAX, mask - (1 << 64), 1)
            else:
                a.mov_ri(RCX, mask)
                a.alu_rr(("and", "or", "xor", "and")[opc], RAX, RCX, 1)
            if opc == 3:
                self.flags4(a, X.S, X.E, X.B, X.O)   # (and: CF = OF = 0)
                self.put(a, rd, RAX)
            else:
                self.put(a, rd, RAX, sp=True)
            return True
        if op == 5:
            opc, shift, imm16 = (w >> 29) & 3, ((w >> 21) & 3) * 16, (w >> 5) & 0xFFFF
            if opc == 0:
                if rd != 31:
                    self.imm(a, RAX, ~(imm16 << shift), sf)
                    self.put(a, rd, RAX)
                return True
            if opc == 2:
                if rd != 31:
                    self.imm(a, RAX, imm16 << shift, sf)
                    self.put(a, rd, RAX)
                return True
            # movk: (Xd & ~(0xFFFF << shift)) | imm16 << shift
            if rd == 31:
                return True
            self.get(a, RAX, rd, sf)
            self.imm(a, RCX, ~(0xFFFF << shift), sf)
            a.alu_rr("and", RAX, RCX, sf)
            if imm16:
                self.imm(a, RCX, imm16 << shift, sf)
                a.alu_rr("or", RAX, RCX, sf)
            self.put(a, rd, RAX)
            return True
        if op == 6:
            opc = (w >> 29) & 3
            if rd == 31:
                return True
            self.get(a, RAX, rn, sf)
            if imms >= immr:
                width = imms - immr + 1
                m = (1 << width) - 1
                if opc == 2:     # ((src >> immr) & m)
                    a.shift_ri("shl", RAX, size - 1 - imms, sf) if size - 1 - imms else None
                    a.shift_ri("shr", RAX, size - width, sf) if size - width else None
                elif opc == 0:   # (t)((s)((t)src << (size - 1 - imms)) >> (size - width))
                    a.shift_ri("shl", RAX, size - 1 - imms, sf) if size - 1 - imms else None
                    a.shift_ri("sar", RAX, size - width, sf) if size - width else None
                else:            # (dst & ~m) | ((src >> immr) & m)
                    a.shift_ri("shl", RAX, size - 1 - imms, sf) if size - 1 - imms else None
                    a.shift_ri("shr", RAX, size - width, sf) if size - width else None
                    self.get(a, RCX, rd, sf)
                    self.imm(a, RDX, ~m, sf)
                    a.alu_rr("and", RCX, RDX, sf)
                    a.alu_rr("or", RAX, RCX, sf)
            else:
                width, lsb = imms + 1, size - immr
                m = (1 << width) - 1
                if opc == 2:     # ((src & m) << lsb)
                    a.shift_ri("shl", RAX, size - width, sf) if size - width else None
                    a.shift_ri("shr", RAX, size - width - lsb, sf) if size - width - lsb else None
                elif opc == 0:   # (t)((s)((t)src << (size - width)) >> (size - width - lsb))
                    a.shift_ri("shl", RAX, size - width, sf) if size - width else None
                    a.shift_ri("sar", RAX, size - width - lsb, sf) if size - width - lsb else None
                else:            # (dst & ~(m << lsb)) | ((src & m) << lsb)
                    a.shift_ri("shl", RAX, size - width, sf) if size - width else None
                    a.shift_ri("shr", RAX, size - width - lsb, sf) if size - width - lsb else None
                    self.get(a, RCX, rd, sf)
                    self.imm(a, RDX, ~(m << lsb), sf)
                    a.alu_rr("and", RCX, RDX, sf)
                    a.alu_rr("or", RAX, RCX, sf)
            self.put(a, rd, RAX)
            return True
        if op == 7:
            rm = (w >> 16) & 31
            if rd == 31:
                return True
            if imms == 0:
                self.get(a, RAX, rm, sf)
            else:   # (rm >> imms) | (rn << (size - imms))
                self.get(a, RAX, rm, sf)
                a.shift_ri("shr", RAX, imms, sf)
                self.get(a, RCX, rn, sf)
                a.shift_ri("shl", RCX, size - imms, sf)
                a.alu_rr("or", RAX, RCX, sf)
            self.put(a, rd, RAX)
            return True
        return False

    # ------------------------------------------------------------------ data processing (register): Lifter.dp_reg
    def dp_reg(self, e, a, w):
        sf, rm, rn, rd = w >> 31, (w >> 16) & 31, (w >> 5) & 31, w & 31
        size = 64 if sf else 32
        if not (w >> 28) & 1:
            kind, imm6 = (w >> 22) & 3, (w >> 10) & 63
            if not (w >> 24) & 1:   # logical (shifted register)
                opc = (w >> 29) & 3
                if opc != 3 and rd == 31:
                    return True
                self.get(a, RAX, rn, sf)
                self.get(a, RCX, rm, sf)
                self.shifted(a, RCX, kind, imm6, sf)
                if (w >> 21) & 1:
                    a.unary(2, RCX, sf)   # not
                a.alu_rr(("and", "or", "xor", "and")[opc], RAX, RCX, sf)
                if opc == 3:
                    self.flags4(a, X.S, X.E, X.B, X.O)
                self.put(a, rd, RAX)
                return True
            sub, setflags = (w >> 30) & 1, (w >> 29) & 1
            if not (w >> 21) & 1:   # add / sub (shifted register)
                if not setflags and rd == 31:
                    return True
                self.get(a, RAX, rn, sf)
                self.get(a, RCX, rm, sf)
                self.shifted(a, RCX, kind, imm6, sf)
                a.alu_rr("sub" if sub else "add", RAX, RCX, sf)
                self.addsub_out(a, sf, sub, setflags, rd, False)
                return True
            # add / sub (extended register)
            self.get(a, RAX, rn, sf, sp=True)
            self.get(a, RCX, rm, 1)
            self.extended(a, RCX, (w >> 13) & 7, (w >> 10) & 7)
            a.alu_rr("sub" if sub else "add", RAX, RCX, sf)
            self.addsub_out(a, sf, sub, setflags, rd, not setflags)
            return True
        if (w >> 24) & 1:   # three-source
            op31, o0, ra = (w >> 21) & 7, (w >> 15) & 1, (w >> 10) & 31
            if rd == 31:
                return True
            if op31 == 0:   # acc +- a * b
                self.get(a, RAX, rn, sf)
                self.get(a, RCX, rm, sf)
                a.imul_rr(RAX, RCX, sf)
                self.get(a, RCX, ra, sf)
                if o0:
                    a.alu_rr("sub", RCX, RAX, sf)
                    a.mov_rr(RAX, RCX, sf)
                else:
                    a.alu_rr("add", RAX, RCX, sf)
                self.put(a, rd, RAX)
                return True
            if op31 in (1, 5):   # X(ra) +- ext32(X(rn)) * ext32(X(rm)), 64-bit
                signed = op31 == 1
                for reg, src in ((RAX, rn), (RCX, rm)):
                    self.get(a, reg, src, 1)
                    self.extended(a, reg, 6 if signed else 2, 0)
                a.imul_rr(RAX, RCX, 1)
                self.get(a, RCX, ra, 1)
                if o0:
                    a.alu_rr("sub", RCX, RAX, 1)
                    a.mov_rr(RAX, RCX, 1)
                else:
                    a.alu_rr("add", RAX, RCX, 1)
                self.put(a, rd, RAX)
                return True
            if op31 in (2, 6):   # smulh / umulh: rdx:rax = rax * rcx
                self.get(a, RAX, rn, 1)
                self.get(a, RCX, rm, 1)
                a.unary(5 if op31 == 2 else 4, RCX, 1)
                self.put(a, rd, RDX)
                return True
            return False
        op2 = (w >> 21) & 0xF
        setflags = (w >> 29) & 1
        if op2 == 0 and not (w >> 10) & 63:   # adc / sbc: a + b + cf, b inverted for sbc
            if not setflags and rd == 31:
                return True
            sbc = (w >> 30) & 1
            self.get(a, RAX, rn, sf)
            self.get(a, RCX, rm, sf)
            a.alu_mi("cmp", (RSP, CF), 1, 0) if sbc else None   # sbc: CF (borrow) = !cf: cmp cf, 1 sets CF when cf == 0
            if not sbc:
                a.raw(b"\x0F\xBA\x64\x24", CF, 0)   # bt dword [rsp + CF], 0: CF = cf
            a.alu_rr("sbb" if sbc else "adc", RAX, RCX, sf)
            if setflags:
                self.flags4(a, X.S, X.E, X.AE if sbc else X.B, X.O)
            self.put(a, rd, RAX)
            return True
        if op2 == 2 and setflags and not (w >> 10) & 1 and not (w >> 4) & 1:   # ccmp / ccmn
            cond, nzcv = (w >> 12) & 15, w & 15
            sub = (w >> 30) & 1
            other = ("L", ("ccmp", a.here()))
            done = ("L", ("ccmpd", a.here()))
            if cond < 14:
                cc = e.flags_cond(cond)
                a.jcc(cc ^ 1, other)
            self.get(a, RAX, rn, sf)
            if (w >> 11) & 1:
                a.alu_ri("sub" if sub else "add", RAX, rm, sf)
            else:
                self.get(a, RCX, rm, sf)
                a.alu_rr("sub" if sub else "add", RAX, RCX, sf)
            self.flags4(a, X.S, X.E, X.AE if sub else X.B, X.O)
            if cond < 14:
                a.jmp(done)
                a.label(other)
                for off, bit in ((NF, 3), (ZF, 2), (CF, 1), (VF, 0)):
                    a.store_imm32((RSP, off), (nzcv >> bit) & 1, 4)
                a.label(done)
            return True
        if op2 == 4 and not setflags and not (w >> 11) & 1:   # csel family
            cond = (w >> 12) & 15
            if rd == 31:
                return True
            self.get(a, RDX, rn, sf)   # (flags_cond uses rax)
            self.get(a, RCX, rm, sf)
            alt = ((w >> 30) & 1) * 2 + ((w >> 10) & 1)
            if alt == 1:
                a.alu_ri("add", RCX, 1, sf)
            elif alt == 2:
                a.unary(2, RCX, sf)
            elif alt == 3:
                a.unary(3, RCX, sf)
            if cond < 14:
                cc = e.flags_cond(cond)
                a.cmov(cc ^ 1, RDX, RCX, sf)
            self.put(a, rd, RDX)
            return True
        if op2 == 6 and not setflags:
            opcode = (w >> 10) & 63
            if (w >> 30) & 1:   # one-source
                if rd == 31:
                    return True
                if opcode == 3 and sf or opcode == 2 and not sf:   # rev (64), rev (32): bswap
                    self.get(a, RAX, rn, sf)
                    a.bswap(RAX, sf)
                    self.put(a, rd, RAX)
                    return True
                return False
            if opcode in (8, 9, 10, 11):   # lslv, lsrv, asrv, rorv: the count masked to the width, as x86's
                if rd == 31:
                    return True
                self.get(a, RAX, rn, sf)
                self.get(a, RCX, rm, sf)
                a.shift_cl(("shl", "shr", "sar", "ror")[opcode - 8], RAX, sf)
                self.put(a, rd, RAX)
                return True
            return False
        return False

    # ------------------------------------------------------------------ loads / stores: Lifter.load_store, access
    def access(self, a, vec, load, bits, signed, to64, rt, mem):
        """Lifter.access at the address [mem] (rcx-based)."""
        nbytes = bits // 8
        if vec:
            if load:
                if bits == 128:
                    a._rm(b"\x0F\x10", 0, mem, 0)                    # movups xmm0, [mem]
                    a._rm(b"\x0F\x11", 0, (RBX, VO(rt)), 0)          # movups [v], xmm0
                else:
                    a.load(RAX, mem, nbytes)
                    a.store((RBX, VO(rt)), RAX, 8)
                    a.store_imm32((RBX, VO(rt) + 8), 0, 8)
            else:
                if bits == 128:
                    a._rm(b"\x0F\x10", 0, (RBX, VO(rt)), 0)
                    a._rm(b"\x0F\x11", 0, mem, 0)
                else:
                    a.load(RAX, (RBX, VO(rt)), nbytes)
                    a.store(mem, RAX, nbytes)
            return
        if not load:
            if rt == 31:
                a.alu_rr("xor", RAX, RAX, 0)
            else:
                a.load(RAX, (RBX, XO(rt)), nbytes)
            a.store(mem, RAX, nbytes)
            return
        if rt == 31:   # (void)(ld(...)): nothing is read (the C path's /O2 drops the load)
            return
        if not signed or bits == 64:
            a.load(RAX, mem, nbytes)
        else:
            a.load(RAX, mem, nbytes, signed=True, to64=bool(to64))
        a.store((RBX, XO(rt)), RAX, 8)

    def load_store(self, e, a, w, pc):
        group, vec = (w >> 27) & 7, (w >> 26) & 1
        size, rn, rt = w >> 30, (w >> 5) & 31, w & 31
        if group == 1:
            if vec:
                return False
            o2, load, o1 = (w >> 23) & 1, (w >> 22) & 1, (w >> 21) & 1
            if o1 or not o2:   # exclusives: helpers
                return False
            bits = 8 << size
            self.get(a, RCX, rn, 1, sp=True)
            if load:   # ldar: lda (seq_cst load: a plain load on x86)
                if rt != 31:
                    a.load(RAX, (RCX, 0), bits // 8)
                    a.store((RBX, XO(rt)), RAX, 8)
                else:
                    return False
            else:      # stlr: sta (seq_cst store: xchg)
                if rt == 31:
                    a.alu_rr("xor", RAX, RAX, 0)
                else:
                    a.load(RAX, (RBX, XO(rt)), bits // 8)
                a.xchg_mr((RCX, 0), RAX, bits // 8)
            return True
        if group == 3 and not (w >> 24) & 3:   # literal
            addr = pc + (sx((w >> 5) & 0x7FFFF, 19) << 2)
            if vec:
                a.mov_ri(RCX, (e.L.base + addr) & M64)
                self.access(a, 1, 1, 32 << size, False, 1, rt, (RCX, 0))
                return True
            if size == 3:
                return True
            v = struct.unpack_from("<I" if size == 0 else "<i" if size == 2 else "<Q", e.L.img, addr)[0]
            if rt != 31:
                a.mov_ri(RAX, v & M64)
                self.put(a, rt, RAX)
            return True
        if group == 5:   # pair
            mode, load, rt2 = (w >> 23) & 3, (w >> 22) & 1, (w >> 10) & 31
            if vec:
                bits, signed = 32 << size, False
            else:
                bits, signed = (64, False) if size == 2 else (32, size == 1)
            imm = sx((w >> 15) & 0x7F, 7) * (bits // 8)
            self.get(a, RCX, rn, 1, sp=True)
            if mode != 1:
                if imm:
                    a.lea(RCX, (RCX, imm))
            self.access(a, vec, load, bits, signed, 1, rt, (RCX, 0))
            self.access(a, vec, load, bits, signed, 1, rt2, (RCX, bits // 8))
            if mode == 1:
                if imm:
                    a.lea(RCX, (RCX, imm))
                self.put(a, rn, RCX, sp=True)
            elif mode == 3:
                self.put(a, rn, RCX, sp=True)
            return True
        if group != 7:
            return False
        opc = (w >> 22) & 3
        if vec:
            bits, load, signed, to64 = (128 if opc >= 2 else 8 << size), opc & 1, False, 1
        else:
            bits, load = 8 << size, opc != 0
            signed, to64 = opc >= 2, opc != 3
            if opc == 2 and size == 3:   # prfm (the Lifter returned ";" or raised)
                return True
        scale = bits.bit_length() - 4
        if (w >> 24) & 1:   # unsigned immediate
            self.get(a, RCX, rn, 1, sp=True)
            off = ((w >> 10) & 0xFFF) << scale
            self.access(a, vec, load, bits, signed, to64, rt, (RCX, off))
            return True
        mode = (w >> 10) & 3
        if not (w >> 21) & 1:
            imm = sx((w >> 12) & 0x1FF, 9)
            self.get(a, RCX, rn, 1, sp=True)
            if mode == 0:
                self.access(a, vec, load, bits, signed, to64, rt, (RCX, imm))
                return True
            if mode == 1:   # post-index: { a_ = base; access; base = a_ + imm; }
                self.access(a, vec, load, bits, signed, to64, rt, (RCX, 0))
                a.lea(RCX, (RCX, imm))
                self.put(a, rn, RCX, sp=True)
                return True
            if mode == 3:   # pre-index: { a_ = base + imm; access; base = a_; }
                a.lea(RCX, (RCX, imm))
                self.access(a, vec, load, bits, signed, to64, rt, (RCX, 0))
                self.put(a, rn, RCX, sp=True)
                return True
            return False
        if mode != 2:
            return False
        option = (w >> 13) & 7
        self.get(a, RCX, rn, 1, sp=True)
        self.get(a, RDX, (w >> 16) & 31, 1)
        self.extended(a, RDX, option, scale if (w >> 12) & 1 else 0)
        a.alu_rr("add", RCX, RDX, 1)
        self.access(a, vec, load, bits, signed, to64, rt, (RCX, 0))
        return True


class _NotHere(Exception):
    pass
