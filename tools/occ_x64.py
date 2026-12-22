"""x86-64 machine code and COFF objects for tools/occ.py (OpenSmash's own code compiler).

Only what occ.py emits: a handful of integer, memory and control-flow encodings, and a COFF object writer (sections,
symbols, relocations, the .pdata / .xdata unwind tables the Windows unwinder needs)."""
import struct

RAX, RCX, RDX, RBX, RSP, RBP, RSI, RDI = range(8)
R8, R9, R10, R11, R12, R13, R14, R15 = range(8, 16)
# condition codes (the low nibble of jcc / setcc / cmovcc)
O, NO, B, AE, E, NE, BE, A, S, NS, P, NP, L, GE, LE, G = range(16)
# group-1 ALU (op r/m, r form opcode; /ext for the immediate forms)
ALU = {"add": (0x01, 0), "or": (0x09, 1), "adc": (0x11, 2), "sbb": (0x19, 3), "and": (0x21, 4), "sub": (0x29, 5),
       "xor": (0x31, 6), "cmp": (0x39, 7)}
SHIFT = {"rol": 0, "ror": 1, "shl": 4, "shr": 5, "sar": 7}

REL32, ADDR32NB, ADDR64 = 4, 3, 1


def _rex(w, r, x, b, force=False):
    v = 0x40 | (w << 3) | ((r >> 3) & 1) << 2 | ((x >> 3) & 1) << 1 | ((b >> 3) & 1)
    return bytes([v]) if v != 0x40 or force else b""


def _modrm_mem(reg, base, disp, index=None, scale=1):
    """ModRM (+SIB, +displacement) for [base + index * scale + disp]."""
    r = (reg & 7) << 3
    ss = {1: 0, 2: 1, 4: 2, 8: 3}[scale]
    if disp == 0 and base & 7 != 5:
        mod, dbytes = 0, b""
    elif -128 <= disp < 128:
        mod, dbytes = 1, struct.pack("<b", disp)
    else:
        mod, dbytes = 2, struct.pack("<i", disp)
    if index is not None:
        return bytes([mod << 6 | r | 4, ss << 6 | (index & 7) << 3 | (base & 7)]) + dbytes
    if base & 7 == 4:   # rsp / r12: a SIB with no index
        return bytes([mod << 6 | r | 4, 0x24]) + dbytes
    return bytes([mod << 6 | r | (base & 7)]) + dbytes


class Asm:
    """A growing .text; labels by key, rel32 fixups to them, and relocations to symbols."""

    def __init__(self):
        self.b = bytearray()
        self.relocs = []   # (offset, symbol name, type): the field already holds the addend
        self.fix = []      # (offset of rel32, label key)
        self.labels = {}

    # ---------------------------------------------------------------- raw
    def raw(self, *bs):
        for x in bs:
            self.b += x if isinstance(x, (bytes, bytearray)) else bytes([x])

    def here(self):
        return len(self.b)

    def label(self, key):
        self.labels[key] = len(self.b)

    def rel32_label(self, key):
        self.fix.append((len(self.b), key))
        self.b += b"\0\0\0\0"

    def rel32_sym(self, sym, addend=0):
        self.relocs.append((len(self.b), sym, REL32))
        self.b += struct.pack("<i", addend)

    def resolve(self):
        for at, key in self.fix:
            struct.pack_into("<i", self.b, at, self.labels[key] - (at + 4))
        self.fix = []

    # ---------------------------------------------------------------- memory operands: (base, disp) or (base, disp, index, scale)
    def _rm(self, opcode, reg, mem, w=1, prefix=b"", byte_reg=False):
        base, disp = mem[0], mem[1]
        index = mem[2] if len(mem) > 2 else None
        scale = mem[3] if len(mem) > 3 else 1
        force = byte_reg and reg in (RSP, RBP, RSI, RDI)
        self.b += prefix + _rex(w, reg, index or 0, base, force) + opcode + _modrm_mem(reg, base, disp, index, scale)

    def _rr(self, opcode, reg, rm, w=1, byte_reg=False):
        force = byte_reg and (reg in (RSP, RBP, RSI, RDI) or rm in (RSP, RBP, RSI, RDI))
        self.b += _rex(w, reg, 0, rm, force) + opcode + bytes([0xC0 | (reg & 7) << 3 | (rm & 7)])

    # ---------------------------------------------------------------- moves
    def load(self, reg, mem, size=8, signed=False, to64=True):
        """reg = [mem] of `size` bytes, zero- or sign-extended (to 64 bits, or to 32 for to64=False)."""
        if size == 8:
            self._rm(b"\x8B", reg, mem, 1)
        elif size == 4:
            self._rm(b"\x63", reg, mem, 1) if signed and to64 else self._rm(b"\x8B", reg, mem, 0)
        elif size == 2:
            self._rm(b"\x0F\xBF" if signed else b"\x0F\xB7", reg, mem, 1 if signed and to64 else 0)
        else:
            self._rm(b"\x0F\xBE" if signed else b"\x0F\xB6", reg, mem, 1 if signed and to64 else 0)

    def store(self, mem, reg, size=8):
        if size == 8:
            self._rm(b"\x89", reg, mem, 1)
        elif size == 4:
            self._rm(b"\x89", reg, mem, 0)
        elif size == 2:
            self._rm(b"\x89", reg, mem, 0, prefix=b"\x66")
        else:
            self._rm(b"\x88", reg, mem, 0, byte_reg=True)

    def store_imm32(self, mem, imm, size=8):
        """[mem] = imm (sign-extended imm32 for size 8)."""
        if size == 8:
            self._rm(b"\xC7", 0, mem, 1)
            self.b += struct.pack("<i", imm)
        elif size == 4:
            self._rm(b"\xC7", 0, mem, 0)
            self.b += struct.pack("<I", imm & 0xFFFFFFFF)
        else:
            raise ValueError(size)

    def mov_ri(self, reg, imm):
        imm &= (1 << 64) - 1
        if imm < 1 << 32:
            self.b += _rex(0, 0, 0, reg) + bytes([0xB8 | (reg & 7)]) + struct.pack("<I", imm)
        elif imm >= (1 << 64) - (1 << 31):   # sign-extended imm32
            self.b += _rex(1, 0, 0, reg) + b"\xC7" + bytes([0xC0 | (reg & 7)]) + struct.pack("<i", imm - (1 << 64))
        else:
            self.b += _rex(1, 0, 0, reg) + bytes([0xB8 | (reg & 7)]) + struct.pack("<Q", imm)

    def mov_rr(self, dst, src, w=1):
        self._rr(b"\x89", src, dst, w)

    def lea(self, reg, mem):
        self._rm(b"\x8D", reg, mem, 1)

    def lea_rip_sym(self, reg, sym, addend=0):
        self.b += _rex(1, reg, 0, 0) + b"\x8D" + bytes([(reg & 7) << 3 | 5])
        self.rel32_sym(sym, addend)

    def load_rip_sym(self, reg, sym, addend=0):
        self.b += _rex(1, reg, 0, 0) + b"\x8B" + bytes([(reg & 7) << 3 | 5])
        self.rel32_sym(sym, addend)

    def lea_rip_label(self, reg, key):
        self.b += _rex(1, reg, 0, 0) + b"\x8D" + bytes([(reg & 7) << 3 | 5])
        self.rel32_label(key)

    # ---------------------------------------------------------------- ALU
    def alu_rr(self, op, dst, src, w=1):
        self._rr(bytes([ALU[op][0]]), src, dst, w)

    def alu_rm(self, op, reg, mem, w=1):
        """reg op= [mem]"""
        self._rm(bytes([ALU[op][0] + 2]), reg, mem, w)

    def alu_ri(self, op, dst, imm, w=1):
        ext = ALU[op][1]
        if -128 <= imm < 128:
            self._rr(b"\x83", ext, dst, w)
            self.b += struct.pack("<b", imm)
        else:
            self._rr(b"\x81", ext, dst, w)
            self.b += struct.pack("<i", imm) if imm < 0 else struct.pack("<I", imm & 0xFFFFFFFF)

    def alu_mi(self, op, mem, imm, w=1):
        """[mem] op= imm (imm8 / imm32 sign-extended)"""
        ext = ALU[op][1]
        if -128 <= imm < 128:
            self._rm(b"\x83", ext, mem, w)
            self.b += struct.pack("<b", imm)
        else:
            self._rm(b"\x81", ext, mem, w)
            self.b += struct.pack("<i", imm)

    def test_rr(self, a, b, w=1):
        self._rr(b"\x85", b, a, w)

    def shift_ri(self, op, reg, n, w=1):
        self._rr(b"\xC1", SHIFT[op], reg, w)
        self.b += bytes([n & 0xFF])

    def shift_cl(self, op, reg, w=1):
        self._rr(b"\xD3", SHIFT[op], reg, w)

    def unary(self, ext, reg, w=1):   # 2 not, 3 neg, 4 mul, 5 imul (rdx:rax)
        self._rr(b"\xF7", ext, reg, w)

    def imul_rr(self, dst, src, w=1):
        self._rr(b"\x0F\xAF", dst, src, w)

    def bt_ri(self, reg, bit, w=1):
        self._rr(b"\x0F\xBA", 4, reg, w)
        self.b += bytes([bit])

    def bswap(self, reg, w=1):
        self.b += _rex(w, 0, 0, reg) + bytes([0x0F, 0xC8 | (reg & 7)])

    def setcc_r(self, cc, reg):
        self._rr(bytes([0x0F, 0x90 | cc]), 0, reg, 0, byte_reg=True)

    def setcc_m(self, cc, mem):
        self._rm(bytes([0x0F, 0x90 | cc]), 0, mem, 0)

    def movzx_r8(self, dst, src):
        self._rr(b"\x0F\xB6", dst, src, 0, byte_reg=True)

    def cmov(self, cc, dst, src, w=1):
        self._rr(bytes([0x0F, 0x40 | cc]), dst, src, w)

    def xchg_mr(self, mem, reg, size=8):
        if size == 8:
            self._rm(b"\x87", reg, mem, 1)
        elif size == 4:
            self._rm(b"\x87", reg, mem, 0)
        elif size == 2:
            self._rm(b"\x87", reg, mem, 0, prefix=b"\x66")
        else:
            self._rm(b"\x86", reg, mem, 0, byte_reg=True)

    def lock_cmpxchg(self, mem, reg, size=8):
        """lock cmpxchg [mem], reg (rax: expected)."""
        if size == 8:
            self._rm(b"\x0F\xB1", reg, mem, 1, prefix=b"\xF0")
        elif size == 4:
            self._rm(b"\x0F\xB1", reg, mem, 0, prefix=b"\xF0")
        elif size == 2:
            self._rm(b"\x0F\xB1", reg, mem, 0, prefix=b"\xF0\x66")
        else:
            self._rm(b"\x0F\xB0", reg, mem, 0, prefix=b"\xF0", byte_reg=True)

    def mfence(self):
        self.b += b"\x0F\xAE\xF0"

    # ---------------------------------------------------------------- control
    def jcc(self, cc, key):
        self.b += bytes([0x0F, 0x80 | cc])
        self.rel32_label(key)

    def jmp(self, key):
        self.b += b"\xE9"
        self.rel32_label(key)

    def jmp_sym(self, sym):
        self.b += b"\xE9"
        self.rel32_sym(sym)

    def call_sym(self, sym):
        self.b += b"\xE8"
        self.rel32_sym(sym)

    def call_r(self, reg):
        self._rr(b"\xFF", 2, reg, 0)

    def jmp_r(self, reg):
        self._rr(b"\xFF", 4, reg, 0)

    def jmp_r_tail(self, reg):
        """rex.w jmp reg: the form the Windows unwinder takes for an epilogue's indirect tail jump."""
        self._rr(b"\xFF", 4, reg, 1)

    def ret(self):
        self.b += b"\xC3"


# ---------------------------------------------------------------------------- COFF
SCN_TEXT = 0x60500020    # code, align 16, execute, read
SCN_RDATA = 0x40400040   # initialized data, align 8, read
SCN_DATA = 0xC0400040    # initialized data, align 8, read, write
SCN_PDATA = 0x40300040   # initialized data, align 4, read
SCN_NRELOC_OVFL = 0x01000000


class Section:
    def __init__(self, name, flags):
        self.name, self.flags = name, flags
        self.data = bytearray()
        self.relocs = []   # (offset, symbol name, type)


def write_coff(path, sections, defined, undefined):
    """sections: [Section]; defined: [(name, section index (1-based), value, is_function)]; undefined: iterable of
    names. Relocations name symbols: a defined or undefined name, or a section's own name (.text, .rdata, ...),
    which stands for that section's symbol (the field holds the offset)."""
    names = []   # (name, value, section, type, class, aux bytes)
    for i, s in enumerate(sections, 1):
        aux = struct.pack("<IHHIHB3x", len(s.data), min(len(s.relocs), 0xFFFF), 0, 0, 0, 0)
        names.append((s.name, 0, i, 0, 3, aux))
    for name, sec, value, fn in defined:
        names.append((name, value, sec, 0x20 if fn else 0, 2, b""))
    for name in sorted(set(undefined)):
        names.append((name, 0, 0, 0x20, 2, b""))
    # symbol indices (an aux record takes an index)
    index, k = {}, 0
    for n in names:
        index.setdefault(n[0], k)
        k += 1 + (1 if n[5] else 0)
    nsyms = k
    strtab = bytearray(4)
    symtab = bytearray()
    for name, value, sec, typ, cls, aux in names:
        raw = name.encode()
        if len(raw) <= 8:
            nm = raw.ljust(8, b"\0")
        else:
            nm = struct.pack("<II", 0, len(strtab))
            strtab += raw + b"\0"
        symtab += nm + struct.pack("<IhHBB", value, sec, typ, cls, 1 if aux else 0)
        if aux:
            symtab += aux
    struct.pack_into("<I", strtab, 0, len(strtab))
    # layout: header, section headers, then each section's data and relocations
    out = bytearray(20 + 40 * len(sections))
    headers = []
    for s in sections:
        while len(out) % 4:
            out += b"\0"
        data_at = len(out)
        out += s.data
        while len(out) % 2:
            out += b"\0"
        rel_at = len(out) if s.relocs else 0
        flags = s.flags
        if len(s.relocs) > 0xFFFF:
            flags |= SCN_NRELOC_OVFL
            out += struct.pack("<IIH", len(s.relocs) + 1, 0, 0)
        for off, sym, typ in s.relocs:
            out += struct.pack("<IIH", off, index[sym], typ)
        headers.append((s, data_at, rel_at, flags))
    sym_at = len(out)
    out += symtab + strtab
    struct.pack_into("<HHIIIHH", out, 0, 0x8664, len(sections), 0, sym_at, nsyms, 0, 0)
    for i, (s, data_at, rel_at, flags) in enumerate(headers):
        nrel = 0xFFFF if len(s.relocs) > 0xFFFF else len(s.relocs)
        struct.pack_into("<8sIIIIIIHHI", out, 20 + 40 * i, s.name.encode().ljust(8, b"\0"), 0, 0, len(s.data),
                         data_at if s.data else 0, rel_at, 0, nrel, 0, flags)
    with open(path, "wb") as f:
        f.write(out)
