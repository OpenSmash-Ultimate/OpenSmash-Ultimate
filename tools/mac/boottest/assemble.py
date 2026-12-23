"""The boot test's made-up game as the real one comes: modules of the console's machine code (NSO and NRO files) for the whole
way of a macOS build, tools/mac/gen_mac.py included (boottest.py --generated).

main, subsdk0 and sdk are this folder's hand-written C read back into the instructions it was written from (a statement is an
instruction, in tools/lift.py's forms), assembled, with the tables a module has: symbols, relocations, unwind information with
the landing pad. The NROs are tools/dev/mac/occarm_programs.py's random programs: nothing loads them; they are there to be
generated, compiled and linked. No game files."""
import os
import re
import struct
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
MAC = os.path.dirname(HERE)
RODATA, DATA, TABLES, END = 0x8000, 0x9000, 0xB000, 0x20000
SETJMP = 0x7000   # (main's own, exported: calls to it become the host's)
NUM = r"(0x[0-9A-Fa-f]+|\d+)(?:ull|u)?"
COND = {"zf": "eq", "!zf": "ne", "cf": "hs", "!cf": "lo"}


def constant(r, v):
    parts = [(v >> s & 0xFFFF, s) for s in (0, 16, 32, 48) if v >> s & 0xFFFF] or [(0, 0)]
    return [f"mov{'k' if i else 'z'} x{r}, #{p}, lsl #{s}" for i, (p, s) in enumerate(parts)]


def signed(text):
    v = int(text, 0)
    return v - (v >> 63 << 64)


def add(d, a, v):
    """x<d> = <a> + v (a: x<n> or sp)."""
    v, d = signed(v), f"x{d}"
    if abs(v) >> 24:
        return [*constant(17, v), f"add {d}, {a}, x17"]
    op, v = ("sub", -v) if v < 0 else ("add", v)
    if v >> 12 and v & 0xFFF:
        return [f"{op} {d}, {a}, #{v >> 12}, lsl #12", f"{op} {d}, {d}, #{v & 0xFFF}"]
    return [f"{op} {d}, {a}, #{v >> 12}, lsl #12" if v >> 12 else f"{op} {d}, {a}, #{v}"]


def at(base, off):
    return f"[{'sp' if base == 'SP' else 'x' + base[2:-1]}, #{signed(off)}]"


REG = r"(SP|X\(\d+\))"
RULES = [(re.compile(p), f) for p, f in (
    (r"u32 nf = 0.*", lambda: []),
    (r"return;", lambda: ["ret"]),
    (r"goto (L_\w+);", lambda t: ["b " + t]),
    (r"(L_\w+):;", lambda t: ([f".org 0x{t[2:]}"] if t in ("L_e00", "L_ff0") else []) + [t + ":"]),
    (r"if \((!?[zc]f)\) goto (L_\w+);", lambda c, t: [f"b.{COND[c]} {t}"]),
    (r"if \((\(u32\))?X\((\d+)\) != 0\) goto (L_\w+);", lambda w, r, t: [f"cbnz {'w' if w else 'x'}{r}, {t}"]),
    (r"rt_svc\(c, " + NUM + r"\);", lambda n: [f"svc #{n}"]),
    (r"rt_trap\(.*\);", lambda: ["udf #0"]),
    (r"rt_zva\(X\((\d+)\)\);", lambda r: [f"dc zva, x{r}"]),
    (r"X\(30\) = \w+; (f_\w+)\(c\);", lambda f: ["bl " + f]),
    (r"TAIL\((f_\w+)\)", lambda f: ["b " + f]),
    (r"\{ u64 t_ = X\((\d+)\); X\(30\) = \w+; rt_lookup\(t_\)\(c\); \}", lambda r: [f"blr x{r}"]),
    (r"if \(!RT_SETJMP\(.*", lambda: ["bl guest_setjmp"]),
    (r"\{ u64 sp_ = SP; .*RT_HOOK\(rt_hook_(\w+)\).*", lambda a: ["site:", f"bl f_{a}"]),
    (r"\{ u64 a_ = " + REG + r" \+ " + NUM + r"; st64\(a_, \(u64\)X\((\d+)\)\); st64\(a_ \+ 8, \(u64\)X\((\d+)\)\);( SP = a_;)? \}",
     lambda b, o, x, y, w: [f"stp x{x}, x{y}, {at(b, o)}" + "!" * bool(w)]),
    (r"\{ u64 a_ = " + REG + r" \+ " + NUM + r"; X\((\d+)\) = ld64\(a_\); X\((\d+)\) = ld64\(a_ \+ 8\); \}",
     lambda b, o, x, y: [f"ldp x{x}, x{y}, {at(b, o)}"]),
    (r"\{ u(32|64) a_ = (?:\(u32\))?X\((\d+)\), b_ = X\((\d+)\), .*\(void\)\(r_\); \}", lambda w, a, b: [f"cmp x{a}, x{b}"]),
    (r"\{ u(32|64) a_ = (?:\(u32\))?X\((\d+)\), b_ = " + NUM + r", .*\(void\)\(r_\); \}",
     lambda w, a, v: [f"cmp {'w' if w == '32' else 'x'}{a}, #{v}"]),
    (r"\{ u64 a_ = X\((\d+)\), b_ = " + NUM + r", .*X\((\d+)\) = r_; \}", lambda a, v, d: [f"subs x{d}, x{a}, #{v}"]),
    (r"\{ ex_a = X\((\d+)\); ex_v = lda32\(ex_a\); X\((\d+)\) = ex_v; \}", lambda a, d: [f"ldaxr w{d}, [x{a}]"]),
    (r"\{ u32 ok_ = \(X\((\d+)\) == ex_a && cas32\(ex_a, ex_v, X\((\d+)\)\)\); ex_a = 0; X\((\d+)\) = .*",
     lambda a, v, s: [f"stlxr w{s}, w{v}, [x{a}]"]),
    (r"st64\(" + REG + r" \+ " + NUM + r", \(u64\)X\((\d+)\)\);", lambda b, o, r: [f"str x{r}, {at(b, o)}"]),
    (r"st32\(" + REG + r" \+ " + NUM + r", \(u32\)X\((\d+)\)\);", lambda b, o, r: [f"str w{r}, {at(b, o)}"]),
    (r"st8\(" + REG + r" \+ " + NUM + r", \(u8\)X\((\d+)\)\);", lambda b, o, r: [f"strb w{r}, {at(b, o)}"]),
    (r"X\((\d+)\) = ld64\(" + REG + r" \+ " + NUM + r"\);", lambda d, b, o: [f"ldr x{d}, {at(b, o)}"]),
    (r"X\((\d+)\) = ld32\(" + REG + r" \+ " + NUM + r"\);", lambda d, b, o: [f"ldr w{d}, {at(b, o)}"]),
    (r"sta(32|64)\(X\((\d+)\), \(u\d+\)X\((\d+)\)\);", lambda w, a, r: [f"stlr {'w' if w == '32' else 'x'}{r}, [x{a}]"]),
    (r"X\((\d+)\) = lda(32|64)\(X\((\d+)\)\);", lambda d, w, a: [f"ldar {'w' if w == '32' else 'x'}{d}, [x{a}]"]),
    (r"X\((\d+)\) = " + NUM + r";", lambda d, v: constant(d, int(v, 0))),
    (r"SP = SP \+ " + NUM + r";", lambda v: [f"add sp, sp, #{signed(v)}"]),
    (r"X\((\d+)\) = X\((\d+)\);", lambda d, a: [f"mov x{d}, x{a}"]),
    (r"X\((\d+)\) = \(u32\)X\((\d+)\);", lambda d, a: [f"mov w{d}, w{a}"]),
    (r"X\((\d+)\) = " + REG + r" \+ " + NUM + r";", lambda d, a, v: add(int(d), "sp" if a == "SP" else "x" + a[2:-1], v)),
    (r"X\((\d+)\) = X\((\d+)\) ([-+^&|]) X\((\d+)\);",
     lambda d, a, op, b: [f"{dict(zip('-+^&|', ('sub', 'add', 'eor', 'and', 'orr')))[op]} x{d}, x{a}, x{b}"]),
    (r"X\((\d+)\) = \(u32\)\(\(u32\)X\((\d+)\) \+ " + NUM + r"\);", lambda d, a, v: [f"add w{d}, w{a}, #{v}"]),
    (r"X\((\d+)\) = \(u32\)\(\(u32\)X\((\d+)\) \^ \(u32\)X\((\d+)\)\);", lambda d, a, b: [f"eor w{d}, w{a}, w{b}"]),
    (r"X\((\d+)\) = \(u32\)\(\(u32\)X\((\d+)\) \^ " + NUM + r"\);",   # (0x5 is no logical immediate)
     lambda d, a, v: [f"movz w16, #{v}", f"eor w{d}, w{a}, w16"]),
)]


def instructions(line):
    line = re.sub(r"\s*/\*.*?\*/", "", line).strip()
    if not line:
        return []
    for rule, how in RULES:
        m = rule.fullmatch(line)
        if m:
            lines = how(*m.groups())
            far = re.fullmatch(r"(.*\[\w+), #(\d+)\]", lines[0]) if lines else None
            if far and int(far.group(2)) >> 12:   # (out of an instruction's reach)
                return [*constant(17, int(far.group(2))), far.group(1) + ", x17]"]
            return lines
    if "; " in line and "{" not in line:   # (two statements)
        first, rest = line.split("; ", 1)
        return instructions(first + ";") + instructions(rest)
    raise SystemExit(f"tools/mac/boottest: no instruction for `{line}`")


def apart(code):
    """main's nnMain with its setjmp check in a function of its own: a function that calls setjmp is always clang's, and the rest
    of nnMain (the landing pad above all) is to be ours."""
    m = re.search(r"^    X\(0\) = 0x7100009100ull;\n(?:.*\n)*?    if \(X\(9\) != 0\) goto L_ff0;\n(?=    X\(30\) = 0x7100000788ull)", code, re.M)
    if not m:
        return code
    save = "{ u64 a_ = SP + 0xFFFFFFFFFFFFFFF0ull; st64(a_, (u64)X(29)); st64(a_ + 8, (u64)X(30)); SP = a_; }"
    back = "{ u64 a_ = SP + 0x0ull; X(29) = ld64(a_); X(30) = ld64(a_ + 8); }"
    return (code[:m.start()] + "    X(30) = 0x0ull; f_7100006000(c);\n" + code[m.end():]
            + f"\nvoid f_7100006000(Cpu *c) {{\n    {save}\n    X(29) = SP + 0x0ull;\n{m.group().replace('L_ff0', 'L_bad')}    {back}\n"
              "    SP = SP + 0x10ull;\n    return;\nL_bad:;\n    X(30) = 0x0ull; f_7100001300(c);\n    rt_trap(c, 0x0ull, \"udf\");\n}\n")


def assembly(code, base):
    """The module's text: assembler source, the functions' offsets, and its import stubs {offset: slot}."""
    code, parts, starts, stubs = apart(code), {}, [], {}
    for name, line, lines in re.findall(r"^(?:RT_HOOKABLE )?void f_(\w+)\(Cpu \*c\) \{(?: (.*) \}$|\n((?:.*\n)*?)\}$)", code, re.M):
        body = line or lines
        a = int(name.replace("_body", ""), 16) - base
        if "TAIL(RT_HOOK" in body:   # (what the lifter writes around a hookable function)
            continue
        out = parts[a] = [f".org {a:#x}", f"f_{base + a:x}:"]
        starts.append(a)
        if "rt_unwind_jumpto" in body:   # (libunwind's, as recomp.py knows it: the runtime's runs in its place)
            out += ["ldp x2, x3, [x0, #0x10]", "ldr x30, [x0, #0x100]", "ret"]
        elif "rt_target" in body:
            page, off = (int(v, 16) for v in re.search(r"X\(16\) = (\w+)ull;.*?ld64\(X\(16\) \+ (\w+)ull\)", body, re.S).groups())
            stubs[a] = page + off - base
            pages = (page - base) >> 12   # (from page 0x7000: adrp's pages are of the instruction's own address)
            out += [f".inst {0x90000010 | (pages - (a >> 12) & 3) << 29 | (pages - (a >> 12)) >> 2 << 5:#x}",
                    f"ldr x17, [x16, #{off}]", f"add x16, x16, #{off}", "br x17"]
        else:
            for line in body.split("\n"):
                out += instructions(line)
    if any("bl guest_setjmp" in out for out in parts.values()):
        parts[SETJMP] = [f".org {SETJMP:#x}", "guest_setjmp:", "ret"]
        starts.append(SETJMP)
    return "\n".join([".text", ".inst 0xd503201f, 0", *(l for a in sorted(parts) for l in parts[a]), f".org {RODATA:#x}", ""]), sorted(starts), stubs


def assembled(text, folder, name, clang):
    """(the bytes of .text, {label: offset}) of assembler source with no relocations."""
    os.makedirs(folder, exist_ok=True)
    src, obj = os.path.join(folder, name + ".s"), os.path.join(folder, name + ".o")
    with open(src, "w") as f:
        f.write(text)
    subprocess.run([clang, "-target", "aarch64-none-elf", "-c", src, "-o", obj], check=True)
    with open(obj, "rb") as f:
        raw = f.read()
    shoff, (size, count, _names) = struct.unpack_from("<Q", raw, 40)[0], struct.unpack_from("<3H", raw, 58)
    sections = [struct.unpack_from("<IIQQQQIIQQ", raw, shoff + size * i) for i in range(count)]
    code = next(s for s in sections if s[1] == 1 and s[2] & 4)
    assert not any(s[1] in (4, 9) for s in sections), "a relocation"
    labels = {}
    for s in sections:
        if s[1] == 2:
            names = sections[s[6]]
            for p in range(s[4], s[4] + s[5], 24):
                n, _i, _o, shndx, value, _z = struct.unpack_from("<IBBHQQ", raw, p)
                if shndx:
                    labels[raw[names[4] + n:raw.index(b"\0", names[4] + n)].decode()] = value
    return raw[code[4]:code[4] + code[5]], labels


def uleb(v):
    out = b""
    while True:
        out += bytes([v & 0x7F | (v > 0x7F) << 7])
        v >>= 7
        if not v:
            return out


def tables(where, funcs, pads, exports, relocs, init, bss):
    """What a module's own tables hold, laid out from offset `where`: (bytes, MOD0's offset). funcs: [(offset, size)]; pads:
    {function: [(start, end, landing pad)]}; exports: {name: (offset, is code)}; relocs: [(slot, name, weak, is a stub's)]."""
    out = bytearray()

    def put(data, align=8):
        out.extend(b"\0" * (-(where + len(out)) % align))
        out.extend(data)
        return where + len(out) - len(data)
    names, strings = {}, bytearray(b"\0")
    for n in [r[1] for r in relocs] + list(exports):
        if n not in names:
            names[n] = len(strings)
            strings += n.encode() + b"\0"
    order, symbols = {}, bytearray(24)
    for _slot, n, weak, _stub in relocs:
        if n not in order:
            order[n] = len(symbols) // 24
            symbols += struct.pack("<IBBHQQ", names[n], 0x20 if weak else 0x10, 0, 0, 0, 0)
    for n, (off, code) in exports.items():
        symbols += struct.pack("<IBBHQQ", names[n], 0x12 if code else 0x11, 0, 1, off, 0)
    symtab, strtab = put(symbols), put(strings)
    hashed = put(struct.pack("<4I", 1, len(symbols) // 24, 0, 0))
    rela = put(b"".join(struct.pack("<QQq", slot, order[n] << 32 | (1026 if stub else 1025), 0) for slot, n, _w, stub in relocs))
    lsda = {}
    for f, sites in pads.items():   # (no @LPStart and no types; call sites in ULEB128)
        rows, last = b"", f
        for a, b, pad in sorted(sites):
            rows += (uleb(last - f) + uleb(a - last) + b"\0\0" if a > last else b"") + uleb(a - f) + uleb(b - a) + uleb(pad - f) + b"\0"
            last = b
        lsda[f] = put(b"\xff\xff\x01" + uleb(len(rows)) + rows, 4)
    cie = put(struct.pack("<IIB", 20, 0, 1) + b"zLR\0" + b"\x04\x78\x1e" + b"\x02\x1b\x1b" + b"\x0c\x1f\x00" + b"\0" * 2, 4)
    out[cie - where:cie - where + 4] = struct.pack("<I", where + len(out) - cie - 4)
    rows = []
    for a, size in funcs:
        p = where + len(out)
        fde = struct.pack("<Ii", 20, p + 4 - cie) + struct.pack("<iI", a - (p + 8), size) + b"\x04"
        # (0, not from here, for none: eh.py takes an LSDA of offset <= 0 for none)
        rows.append((a, put(fde + struct.pack("<i", lsda[a] - (p + 17) if a in lsda else -(p + 17)) + b"\0" * 3, 1)))
    put(b"\0" * 4, 4)
    hdr = put(b"", 4)
    put(b"\x01\x1b\x03\x3b" + struct.pack("<iI", 0, len(rows)) + b"".join(struct.pack("<ii", a - hdr, p - hdr) for a, p in rows), 4)
    hdr_end = where + len(out)
    dynamic = [(4, hashed), (5, strtab), (6, symtab), (10, len(strings)), (11, 24)]
    dynamic += [(7, rela), (8, 24 * len(relocs)), (9, 24)] if relocs else []
    dynamic += [(12, init)] if init else []
    dyn = put(b"".join(struct.pack("<QQ", *d) for d in dynamic + [(0, 0)]))
    mod = where + len(out)
    end = -(-(mod + 0x40) // 0x1000) * 0x1000
    put(struct.pack("<4s6i", b"MOD0", dyn - mod, end - mod, max(end, bss) - mod, hdr - mod, hdr_end - mod, 0), 1)
    return bytes(out).ljust(end - where, b"\0"), mod


def build_id(text):
    return bytes.fromhex(text.ljust(64, "0"))


def nso(path, image, segments, bss, ident, stamp):
    import hashlib
    raw = bytearray(0x100)
    raw[:4], raw[0x40:0x60] = b"NSO0", ident
    struct.pack_into("<I", raw, 0x0C, 0x38)
    struct.pack_into("<I", raw, 0x3C, bss)
    for i, (a, b) in enumerate(segments):
        struct.pack_into("<III", raw, 0x10 + i * 16, 0x100 + a, a, b - a)
        struct.pack_into("<I", raw, 0x60 + i * 4, b - a)
        raw[0xA0 + i * 32:0xC0 + i * 32] = hashlib.sha256(image[a:b]).digest()
    write(path, bytes(raw) + bytes(image), stamp)


def write(path, data, stamp):
    """A module's file; its generated C's stamp goes when it is another (the build id is the same)."""
    if os.path.exists(path):
        with open(path, "rb") as f:
            if f.read() == data:
                return
    if os.path.exists(stamp):
        os.remove(stamp)
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "wb") as f:
        f.write(data)


def module(name, build, out, image, clang):
    """One of the three, from its C here and its image (boottest.py): out/<name>, an NSO file."""
    with open(os.path.join(HERE, name, "g0000.c")) as f, open(os.path.join(HERE, name, "g_module.c")) as g:
        code, table = f.read(), g.read()
    base = int(re.search(r'"' + name + r'", 0x(\w+)ull', table).group(1), 16)
    source, starts, stubs = assembly(code, base)
    text, labels = assembled(source, os.path.join(build, "assembled"), name, clang)
    assert len(text) == RODATA, hex(len(text))
    exports = {n: (int(a, 16) - base, int(a, 16) - base < RODATA) for n, a in re.findall(r'\{"(\w+)", 0x(\w+)ull\}', table)}
    if SETJMP in starts:
        exports["setjmp"] = (SETJMP, True)
    imports = re.findall(r'^    "(\w+)",$', table, re.M)
    weak = re.search(r"import_weak\[\] = \{([\d,]+)\}", table).group(1).split(",")
    relocs = [(int(o, 16), imports[int(i)], weak[int(i)] == "1", int(o, 16) in stubs.values())
              for o, i in re.findall(r"\{0x(\w+)ull, 0, (\d+)\}", table)]
    init, ident = re.search(r'0x8000ull, 0x(\w+)ull,.*"(\w+)",\n\};', table, re.S).groups()
    # (a function is described up to the next; the stubs are not, as in the game: told by their shape after the last one)
    described = [a for a in starts if a not in stubs]
    ends = described[1:] + [min(stubs, default=RODATA)]
    pads = {0x300: [(labels["site"], labels["site"] + 4, labels["L_e00"])]} if "site" in labels else {}
    extra, mod = tables(TABLES, [(a, b - a) for a, b in zip(described, ends)], pads, exports, relocs, int(init, 16) - base, END)
    whole = bytearray(image[:TABLES]) + extra
    whole[:RODATA] = text
    struct.pack_into("<I", whole, 4, mod)
    nso(os.path.join(out, name), whole, ((0, RODATA), (RODATA, DATA), (DATA, len(whole))), END - len(whole), build_id(ident),
        os.path.join(build, name, "module.txt"))
    return len(starts), len(exports), len(relocs)


def fighter(path, sample, ident, stamp):
    """An NRO file of a sample's functions (occarm_programs.Sample; its first page is not code): its size."""
    first, last = min(a for a, _ in sample.funcs), max(a + z for a, z in sample.funcs)
    lo, hi = first & -4096, -(-last // 4096) * 4096
    assert lo >= 4096
    image = bytearray(sample.img).ljust(-(-len(sample.img) // 4096) * 4096, b"\0")
    where, hi = len(image), min(hi, len(image))
    pads = {f: [(a, max(b, a + 4), p & 0xFFFFFFFF) for a, b, p in sites] for f, sites in sample.how.get("pads", {}).items()}
    extra, mod = tables(where, sample.funcs, pads, {"first_of_" + ident: (sample.funcs[0][0], True)}, [(0x88, "boottest_absent", True, False)], 0, 0)
    image += extra
    head = bytearray(0x90)
    struct.pack_into("<I", head, 4, mod)
    head[0x10:0x14] = b"NRO0"
    struct.pack_into("<7I", head, 0x20, lo, hi - lo, hi, where - hi, where, len(extra), 0)
    head[0x40:0x60] = build_id(ident)
    image[:0x90] = head
    write(path, bytes(image), stamp)
    return len(image)
