#!/usr/bin/env python3
"""Guest exceptions on Linux through the frames occ writes (tools/occ_opt.c, ELF): the unwind data, the pad table and the personality routine
(tools/occ.py PERSONALITY_C), with the system's own unwinder.

Usage: occ_linux_eh.py --work DIR [--chains 200] [--mixes 6] [--sysroot DIR] [--clang PATH] [--emulate] [--faults]
Twelve guest functions, with a landing pad, one that takes any stack pointer, or none, call one another in random chains, functions more than
once in a chain, and exceptions go from the last to landing pads further out, from there on to others. Each chain runs with clang's functions
(the C++ the Linux build makes of them) and then with occ's, clang's and C++ frames with a destructor mixed: the guest's registers, memory and
the way there must be the same, the registers a host call keeps must come back, and a backtrace from the deepest frame must reach main.
On Linux it runs as it is, with the compiler, headers and libraries the build takes there (tools/linux/toolchain.py: the build kit's, or the
system's) unless --clang or --sysroot name others. --emulate (a PC without Linux, with --sysroot: Ubuntu's libraries): a static program in occ_linux_emu.py.
--faults: the object spoilt in several ways; each must be seen."""
import os
import shutil
import struct
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path[:0] = [os.path.join(HERE, ".."), HERE]
BASE, N = 0x7100000000, 12
LINUX = sys.platform.startswith("linux")


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def guest():
    """The functions as assembly. go (offset 0) is a tail jump to x8; the rest differ in how many registers they keep, in a loop, and in their pad."""
    far = lambda r, v: f"movz {r}, #{v & 0xFFFF}\nmovk {r}, #{v >> 16 & 0xFFFF}, lsl #16\nmovk {r}, #{v >> 32}, lsl #32\n"
    out = [".text\ngo: br x8\nnop\nnop\nnop\n"]
    for k in range(N):
        some = [28 - k % 5, *range(19, 28 - k % 5)]   # (x28, or a register near it, is always one)
        out.append(f".balign 16\nlvl{k}:\nstp x29, x30, [sp, #-{112 + 16 * (k % 3)}]!\nmov x29, sp\n")
        out += [f"stp x{r}, x{r + 1}, [sp, #{8 * (r - 17)}]\n" for r in range(19, 29, 2)]
        out.append(f"add x{some[0]}, x0, #{k + 1}\n")
        out += [f"eor x{r}, x{some[0]}, x{some[0]}, lsl #{r - 12}\n" for r in some[1:]]
        if k % 2:   # a loop that keeps values in registers over calls
            out.append(f"mov x19, #3\nmov x20, xzr\nagain{k}: add x20, x20, x{some[0]}\nmov x0, x20\nsubs x19, x19, #1\nb.ne again{k}\n")
        out.append(f"mov x0, #{k}\n" + far("x9", BASE + 0x900010) + f"blr x9\nmov x0, x{some[0]}\n")
        out.append(f"call{k}: " + ("bl go\n" if k % 4 == 3 else "blr x8\n") + f"behind{k}:\n")
        out += [f"add x0, x{r}, x0, lsl #1\n" for r in sorted(some)]   # (only what it set itself: the rest is its caller's, and need not be in the context)
        out.append(f"done{k}: str x0, [sp, #{104 + 16 * (k % 3)}]\n")
        out += [f"ldp x{r}, x{r + 1}, [sp, #{8 * (r - 17)}]\n" for r in range(19, 29, 2)]
        out.append(f"ldp x29, x30, [sp], #{112 + 16 * (k % 3)}\nret\n")
        if k % 4 != 2:
            out.append(f"pad{k}: mov x21, x0\n" + far("x9", BASE + 0x900020) + "blr x9\n")
            out += [f"eor x21, x21, x{r}, ror #{r}\n" for r in some if r != 21]
            out.append(f"mov x0, x21\nb done{k}\n")
        out.append(f"end{k}:\n")
    return "".join(out)


def gcc_folder(root):
    """The newest GCC's folder in a sysroot (the kit's has 12, Ubuntu 22.04's own packages 11), or None: clang looks for it itself."""
    top = os.path.join(root, "usr", "lib", "gcc", "x86_64-linux-gnu")
    some = [n for n in (os.listdir(top) if os.path.isdir(top) else []) if n.split(".")[0].isdigit() and os.path.exists(os.path.join(top, n, "crtbegin.o"))]
    return os.path.join(top, max(some, key=lambda n: [int(x) for x in n.split(".") if x.isdigit()])) if some else None


def symbols(path):
    from occelf import Elf
    e = Elf(path, any_machine=True)
    return e.data(".text"), {n: v for n, _i, _o, sh, v, _z in e.syms if sh and e.idx[sh] == ".text"}


def main():
    work = os.path.abspath(arg("--work"))
    os.makedirs(work, exist_ok=True)
    p = lambda n: os.path.join(work, n)
    clang = arg("--clang")
    root = arg("--sysroot")
    emulate = "--emulate" in sys.argv
    os.environ["SSBU_ISA"] = "x86-64-v2" if emulate else os.environ.get("SSBU_ISA", "auto")
    os.environ["SSBU_OCC_SYSTEM"] = "linux"
    if LINUX:
        sys.path.append(os.path.join(HERE, "..", "linux"))
        import toolchain
        clang = clang or toolchain.CLANG
        if not root and toolchain.KIT and clang == toolchain.CLANG:   # (the kit's clang knows no other headers than the kit's)
            root = toolchain.SYSROOT
    import cc
    import isa
    import occ
    import occ_opt
    from lift import ANY_SP, Lifter

    def sh(cmd):
        r = subprocess.run(cmd, capture_output=True, text=True)
        if r.returncode:
            raise SystemExit(" ".join(cmd)[:400] + "\n" + (r.stdout + r.stderr)[:4000])
    with open(p("guest.s"), "w", newline="\n") as f:
        f.write(guest())
    sh([clang, "--target=aarch64-linux-gnu", "-c", p("guest.s"), "-o", p("guest.o")])
    img, at = symbols(p("guest.o"))
    funcs = [(0, 4)] + [(at[f"lvl{k}"], at[f"end{k}"] - at[f"lvl{k}"]) for k in range(N)]
    pads = {at[f"lvl{k}"]: [(at[f"call{k}"], at[f"behind{k}"], at[f"pad{k}"] | (ANY_SP if k % 4 == 1 else 0))] for k in range(N) if k % 4 != 2}
    make = lambda: Lifter(img, {a for a, _z in funcs}, BASE, pads=pads)
    with open(p("guest.h"), "w", newline="\n") as f:
        f.write(f"#define BASE {BASE:#x}ull\nenum {{ FUNCS = {N} }};\n#define LEVELS(X) " + " ".join(f"X({k}, {BASE + at[f'lvl{k}']:x})" for k in range(N)) +
                "\nstatic const u64 ADDR[] = {" + ", ".join(str(at[f"lvl{k}"]) for k in range(N)) + "}, PAD_OF[] = {" + ", ".join(str(at.get(f"pad{k}", 0)) for k in range(N)) + "};\nstatic const u8 ANY[] = {" + ", ".join(str(int(k % 4 == 1)) for k in range(N)) + "};\n")
    lifter = make()
    text = ['#include "recomp.h"\nextern "C" {\n'] + [f"GuestFn f_{BASE + a:x};\n" for a, _z in funcs]
    for a, z in funcs:
        c, why, _callees = lifter.lift_function(a, z)
        assert not why and ("__try" in c) == (a in pads), (hex(a), why)
        text.append(c + "\n")
    with open(p("clang.cpp"), "w", newline="\n") as f:
        f.write("".join(text) + "}\n")
    m = occ_opt.Module(make(), funcs, [a for a, _z in funcs])
    m.open = m.sysv = m.elf = True
    done, left, _missing, stats = m.compile(funcs, p("occ.o"))
    assert len(done) == len(funcs) and not left, (left, stats)
    with open(p("helpers.c"), "w", newline="\n") as f:
        f.write(occ.helpers_c(m.tag, m.helpers()))
    target = ["--target=x86_64-linux-gnu", "--sysroot=" + root] if root else []
    if root:
        target += ["-isystem", os.path.join(root, "usr", "include", "x86_64-linux-gnu")]
    flags = [*target, *isa.CLANG["x86-64-v2" if emulate else cc.ISA], "-fno-strict-aliasing", "-ffp-contract=off", "-fno-pic", "-fno-plt", "-w", "-fasynchronous-unwind-tables", "-I", cc.RUNTIME, "-I", work, "-c"]
    cxx = ["-x", "c++", "-std=gnu++20", "-fexceptions"]
    for src, obj, more in ((p("clang.cpp"), "clang.o", cxx), (p("helpers.c"), "helpers.o", []), (os.path.join(HERE, "occ_linux_eh.cpp"), "main.o", cxx), (os.path.join(cc.RUNTIME, "linux", "eh.cpp"), "eh.o", cxx)):
        sh([clang, *flags, *more, "-O2", src, "-o", p(obj)])

    def link_run(obj, exe, chains, mixes):
        gcc = ["--gcc-install-dir=" + gcc_folder(root)] if root and gcc_folder(root) else []
        sh([clang, *target, *gcc, "-fuse-ld=lld", "-no-pie", *(["-static", "-Wl,--eh-frame-hdr"] if emulate else []), p("main.o"), p("clang.o"), p("helpers.o"), p("eh.o"), obj, "-o", exe, "-lstdc++", "-lm"])
        if emulate:
            import occ_linux_emu
            return occ_linux_emu.run(exe, [str(chains), str(mixes)])
        r = subprocess.run([exe, str(chains), str(mixes)], capture_output=True, text=True)
        return r.returncode, r.stdout + r.stderr
    status, said = link_run(p("occ.o"), p("eh"), int(arg("--chains", "200")), int(arg("--mixes", "6")))
    print(said.strip(), f"(status {status})")
    if status or "--faults" not in sys.argv:
        return status
    from occelf import Elf
    with open(p("occ.o"), "rb") as f:
        good = f.read()
    e, missed = Elf(p("occ.o")), 0
    eh, tab = e.sec[".eh_frame"][4], e.sec[".rodata.occ_pads"][4]
    zeh, ztab = e.sec[".eh_frame"][5], e.sec[".rodata.occ_pads"][5]

    def spoil(what, where, value):
        nonlocal missed
        b = bytearray(good)
        for w in where:
            b[w:w + len(value)] = value
        with open(p("bad.o"), "wb") as f:
            f.write(b)
        code, text = link_run(p("bad.o"), p("bad"), 24, 4)
        missed += not code
        print(f"  {what}: " + (f"seen (status {code}: {(text.strip().splitlines() or [''])[0][:110]})" if code else "MISSED"))
    rule = lambda reg: [eh + k for k in range(zeh - 1) if good[eh + k] == 0x80 | reg and 2 <= good[eh + k + 1] <= 7 and good[eh + k - 2] == 0x0E]
    for name, reg, slot in (("rbx", 3, 3), ("rbp", 6, 2), ("r12", 12, 2), ("r13", 13, 2), ("r14", 14, 2), ("r15", 15, 2)):
        spoil(f"where {name} is saved", rule(reg), bytes([0x80 | reg, slot]))
    spoil("where the guest SP is kept", [tab + 4], struct.pack("<I", 0x20))
    lps = [tab + k for k in range(0, ztab, 8) if good[tab + k + 4:tab + k + 8] == struct.pack("<I", BASE >> 32)]
    spoil("which pad a call has", lps, struct.pack("<I", 0x100))
    spoil("the calls' ranges", [x - 16 for x in lps], struct.pack("<II", 0, 1))
    if missed:
        print(f"{missed} faults MISSED")
    return int(missed > 0)


if __name__ == "__main__":
    sys.exit(main())
