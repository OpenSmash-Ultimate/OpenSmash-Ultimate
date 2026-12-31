"""A static x86-64 Linux program run in emulation (Unicorn), for the tests of occ's Linux objects on a PC without Linux: enough system calls for
glibc's start, memory, output, threads and exit. Threads take turns: one runs until it waits, yields or ends (nothing is found out about races). No files
or signals; a fault prints where and ends with 139. x86-64-v2 (no AVX)."""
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
    # Threads: each one's registers while it does not run, what it waits for (a futex, None: it can run) and how that would end.
    now = {"id": 1000, "ctx": None, "wait": None, "timed": False, "clear": 0}
    threads, turn = [now], {}

    def leave(v):   # (this thread stops at its system call, whose result is v; go_on takes the next)
        rip = uc.reg_read(X.UC_X86_REG_RIP)
        uc.reg_write(X.UC_X86_REG_RAX, v & (1 << 64) - 1)
        turn["rip"] = rip + 2 if bytes(uc.mem_read(rip, 2)) == b"\x0f\x05" else rip
        uc.emu_stop()

    def wake(at, n):
        some = [t for t in threads if t["wait"] == at][:n]
        for t in some:
            t["wait"] = None
        return len(some)

    def say(data):
        text.append(data)
        if out:
            out.write(data.decode(errors="replace"))
            out.flush()

    def call(uc, _user):
        r = lambda n: uc.reg_read(n)
        n, a, a2, a3 = r(X.UC_X86_REG_RAX), r(X.UC_X86_REG_RDI), r(X.UC_X86_REG_RSI), r(X.UC_X86_REG_RDX)
        v = -38
        t = threads[0]
        if n == 202 and a2 & 0x7F in (0, 9):   # (futex: wait)
            if struct.unpack("<I", uc.mem_read(a, 4))[0] != a3 & 0xFFFFFFFF:
                v = -11
            else:
                t["wait"], t["timed"] = a, r(X.UC_X86_REG_R10) != 0
                return leave(0)
        elif n == 202:
            v = wake(a, a3) if a2 & 0x7F in (1, 10) else -38
        elif n == 56:   # (clone: glibc's thread)
            state["ids"] = state.get("ids", 1000) + 1
            new = {"id": state["ids"], "wait": None, "timed": False, "clear": r(X.UC_X86_REG_R10) if a & 0x200000 else 0, "stack": a2, "tls": r(X.UC_X86_REG_R8), "ctx": "new"}
            if a & 0x100000:
                uc.mem_write(a3, struct.pack("<I", new["id"]))
            threads.append(new)
            turn["made"] = new
            return leave(new["id"])
        elif n == 60 and len(threads) > 1:   # (a thread's end)
            if t["clear"]:
                uc.mem_write(t["clear"], b"\0\0\0\0")
                wake(t["clear"], 1)
            turn["ended"] = True
            return leave(0)
        elif n in (24, 35, 230):   # (sched_yield, nanosleep)
            return leave(0)
        elif n == 218:
            t["clear"], v = a, t["id"]
        elif n in (39, 186):
            v = 1000 if n == 39 else t["id"]
        elif n == 12:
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
        elif n in (10, 11, 13, 14, 28, 131, 273):
            v = 0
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
        elif n in (228, 96):   # (the time: 0.1 ms later at each question)
            state["ns"] = state.get("ns", 10**18) + 100000
            sec, ns = divmod(state["ns"], 10**9)
            at = a2 if n == 228 else a
            if at:
                uc.mem_write(at, struct.pack("<qq", sec, ns if n == 228 else ns // 1000))
            v = 0
        elif n == 201:
            v = state.get("ns", 10**18) // 10**9
        uc.reg_write(X.UC_X86_REG_RAX, v & (1 << 64) - 1)
    uc.hook_add(U.UC_HOOK_INSN, call, None, 1, 0, X.UC_X86_INS_SYSCALL)
    uc.reg_write(X.UC_X86_REG_RSP, sp)

    def go_on():   # (after leave: the next thread's registers, or None when there is nothing left to run)
        rip, t = turn.pop("rip"), threads.pop(0)
        uc.reg_write(X.UC_X86_REG_RIP, rip)
        if not turn.pop("ended", False):
            t["ctx"], t["fs"] = uc.context_save(), uc.reg_read(X.UC_X86_REG_FS_BASE)
            threads.append(t)
        new = turn.pop("made", None)
        if new:
            uc.reg_write(X.UC_X86_REG_RAX, 0)
            uc.reg_write(X.UC_X86_REG_RSP, new["stack"])
            new["ctx"], new["fs"] = uc.context_save(), new["tls"]
        k = next((i for i, t in enumerate(threads) if t["wait"] is None), None)
        if k is None:   # (all wait: a wait with a time limit comes to its end)
            k = next((i for i, t in enumerate(threads) if t["timed"]), None)
            if k is None:
                say(b"\nSTUCK: every thread waits\n")
                state["status"] = 124
                return None
        late = threads[k]["wait"] is not None
        threads.insert(0, threads.pop(k))
        t = threads[0]
        t["wait"] = None
        uc.context_restore(t["ctx"])
        uc.reg_write(X.UC_X86_REG_FS_BASE, t["fs"])
        if late:
            uc.reg_write(X.UC_X86_REG_RAX, -110 & (1 << 64) - 1)
        return uc.reg_read(X.UC_X86_REG_RIP)
    try:
        at = entry
        while at is not None:
            uc.emu_start(at, 0, count=limit)
            at = go_on() if "rip" in turn else None
    except U.UcError as e:
        say(f"\nFAULT: {e} at {uc.reg_read(X.UC_X86_REG_RIP):#x}, rsp {uc.reg_read(X.UC_X86_REG_RSP):#x}\n".encode())
        state["status"] = 139
    return state["status"], b"".join(text).decode(errors="replace")


if __name__ == "__main__":
    sys.exit(run(sys.argv[1], sys.argv[2:], sys.stdout)[0])
