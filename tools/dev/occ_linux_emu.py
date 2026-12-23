"""A static x86-64 Linux program run in emulation (Unicorn), for the tests of occ's Linux objects on a PC without Linux: enough system calls for
glibc's start, memory, output and exit. No threads, files or signals; a fault prints where and ends with 139. x86-64-v2 (no AVX)."""
import struct
import sys


def run(path, args=(), out=None, limit=0):
    """(exit status, the output). limit: instructions at most."""
    import unicorn as U
    from unicorn import x86_const as X
    with open(path, "rb") as f:
        b = f.read()
    entry, phoff = struct.unpack_from("<QQ", b, 24)
    phnum = struct.unpack_from("<H", b, 56)[0]
    if struct.unpack_from("<H", b, 16)[0] != 2:
        raise SystemExit(f"{path}: not a program at a fixed address")
    uc = U.Uc(U.UC_ARCH_X86, U.UC_MODE_64)
    page = lambda v: v + 0xFFF & ~0xFFF
    top = phdr = 0
    pages = set()

    def have(lo, hi):   # (segments may share a page)
        for p in range(lo & ~0xFFF, page(hi), 0x1000):
            if p not in pages:
                pages.add(p)
                uc.mem_map(p, 0x1000)
    for k in range(phnum):
        kind, _fl, off, va, _pa, fsz, msz, _al = struct.unpack_from("<IIQQQQQQ", b, phoff + 56 * k)
        if kind == 1:
            have(va, va + msz)
            uc.mem_write(va, b[off:off + fsz])
            top = max(top, page(va + msz))
            if off <= phoff < off + fsz:
                phdr = va + phoff - off
    state = {"brk": top + 0x100000, "map": 0x7F0000000000, "status": None}
    uc.mem_map(state["brk"], 0x4000000)
    stack = 0x7FFF00000000
    uc.mem_map(stack - 0x800000, 0x800000)
    sp, where = stack - 0x100, []
    for s in [path, *args]:
        s = s.encode() + b"\0"
        sp -= len(s)
        uc.mem_write(sp, s)
        where.append(sp)
    sp -= 32
    rnd = sp = sp & ~15
    aux = [(3, phdr), (4, 56), (5, phnum), (6, 4096), (9, entry), (11, 1000), (12, 1000), (13, 1000), (14, 1000), (16, 0), (17, 100), (23, 0), (25, rnd), (0, 0)]
    words = [len(where), *where, 0, 0, *(v for a in aux for v in a)]
    sp = (sp - 8 * len(words)) & ~15
    uc.mem_write(sp, struct.pack(f"<{len(words)}Q", *words))
    text = []

    def say(data):
        text.append(data)
        if out:
            out.write(data.decode(errors="replace"))
            out.flush()

    def call(uc, _user):
        r = lambda n: uc.reg_read(n)
        n, a, a2, a3 = r(X.UC_X86_REG_RAX), r(X.UC_X86_REG_RDI), r(X.UC_X86_REG_RSI), r(X.UC_X86_REG_RDX)
        v = -38
        if n == 12:
            if state["brk"] < a < top + 0x100000 + 0x4000000:
                state["brk"] = a
            v = state["brk"]
        elif n == 9:
            size = page(a2)
            v = state["map"]
            state["map"] += size + 0x10000
            uc.mem_map(v, size)
        elif n == 1:
            say(bytes(uc.mem_read(a2, a3)))
            v = a3
        elif n == 20:
            v = 0
            for k in range(a3):
                p, z = struct.unpack("<QQ", uc.mem_read(a2 + 16 * k, 16))
                say(bytes(uc.mem_read(p, z)))
                v += z
        elif n == 158 and a == 0x1002:
            uc.reg_write(X.UC_X86_REG_FS_BASE, a2)
            v = 0
        elif n in (60, 231):
            state["status"] = a & 0xFF
            uc.emu_stop()
        elif n in (10, 11, 13, 14, 28, 202, 273):
            v = 0
        elif n in (39, 186, 218):
            v = 1000
        elif n == 318:
            uc.mem_write(a, bytes(range(a2 & 0xFF)))
            v = a2
        elif n in (200, 234, 62):
            state["status"] = 128 + (a2 if n != 234 else a3)
            uc.emu_stop()
        elif n == 5 or n == 262:
            v = -9
        elif n == 63:
            uc.mem_write(a, b"".join(x.ljust(65, b"\0") for x in (b"Linux", b"emulated", b"6.1.0", b"#1", b"x86_64", b"")))
            v = 0
        elif n in (228, 96, 201):
            v = 0
        uc.reg_write(X.UC_X86_REG_RAX, v & (1 << 64) - 1)
    uc.hook_add(U.UC_HOOK_INSN, call, None, 1, 0, X.UC_X86_INS_SYSCALL)
    uc.reg_write(X.UC_X86_REG_RSP, sp)
    try:
        uc.emu_start(entry, 0, count=limit)
    except U.UcError as e:
        say(f"\nFAULT: {e} at {uc.reg_read(X.UC_X86_REG_RIP):#x}, rsp {uc.reg_read(X.UC_X86_REG_RSP):#x}\n".encode())
        state["status"] = 139
    return state["status"], b"".join(text).decode(errors="replace")


if __name__ == "__main__":
    sys.exit(run(sys.argv[1], sys.argv[2:], sys.stdout)[0])
