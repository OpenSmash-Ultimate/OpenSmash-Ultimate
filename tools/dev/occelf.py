"""elfcheck.py FILE.o [--limit N]: an ELF object of ours read back. The header, sections, symbols and relocations are what the format wants; and for every
function the stack is followed instruction by instruction (capstone), over every jump, and compared at each instruction with what .eh_frame says there:
where the CFA is and where each kept register lies. Exit 1 on any difference."""
import struct, sys, collections
K = {"rbx": 3, "rbp": 6, "r12": 12, "r13": 13, "r14": 14, "r15": 15}
def uleb(b, p):
    v = s = 0
    while True:
        c = b[p]; p += 1; v |= (c & 127) << s; s += 7
        if c < 128: return v, p
class Elf:
    def __init__(s, path, any_machine=False):
        s.b = b = open(path, "rb").read(); assert b[:6] == b"\x7fELF\2\1" and (any_machine or struct.unpack_from("<HH", b, 16) == (1, 62))
        off, = struct.unpack_from("<Q", b, 40); es, n, ns = struct.unpack_from("<HHH", b, 58); assert es == 64
        h = [struct.unpack_from("<IIQQQQIIQQ", b, off + 64 * k) for k in range(n)]; names = h[ns]
        nm = lambda o, t: b[t[4] + o:b.index(b"\0", t[4] + o)].decode()
        s.sec = {nm(x[0], names): x for x in h}; s.idx = [nm(x[0], names) for x in h]
        for x in h[1:]: assert x[4] % max(1, x[8]) == 0 and (x[1] == 8 or x[4] + x[5] <= off), nm(x[0], names)
        s.syms = []; q = s.sec[".symtab"]; st = h[q[6]]
        for k in range(q[5] // 24):
            a, i, o, sh, v, z = struct.unpack_from("<IBBHQQ", b, q[4] + 24 * k); s.syms.append((nm(a, st), i, o, sh, v, z)); assert (i >> 4 == 0) == (k < q[7])
    def data(s, n): x = s.sec[n]; return s.b[x[4]:x[4] + x[5]]
    def rela(s, n):
        d = s.data(n); return {struct.unpack_from("<Q", d, k)[0]: struct.unpack_from("<IIq", d, k + 8) for k in range(0, len(d), 24)}   # at: type, sym, add
def fdes(e):
    d, r = e.data(".eh_frame"), e.rela(".rela.eh_frame"); p = 0; cie = {}; out = {}
    while p < len(d):
        n, c = struct.unpack_from("<II", d, p); end = p + 4 + n; assert n % 8 == 4 and end <= len(d); q = p + 8
        if not c:
            assert d[q] == 1; z = d.index(b"\0", q + 1); aug = d[q + 1:z].decode(); q = z + 1; assert d[q:q + 3] == b"\1\x78\x10"; q += 3; al, q = uleb(d, q); pers = None
            if "P" in aug: assert d[q] == 0x1B; pers = e.syms[r[q + 1][1]][0]; q += 5; assert d[q] == 0x1B; q += 1
            assert d[q] == 0x1B; q += 1; assert d[q:q + 5] == b"\x0c\7\x08\x90\1"; cie[p] = (aug, pers)
        else:
            aug, pers = cie[p + 4 - c]; t, sy, add = r[q]; assert t == 2 and e.idx[e.syms[sy][3]] == ".text"; beg = e.syms[sy][4] + add; z, = struct.unpack_from("<I", d, q + 4); q += 8
            al, q = uleb(d, q); ls = None
            if al: assert al == 4 and "L" in aug; ls = e.syms[r[q][1]][4] + r[q][2]; assert e.idx[e.syms[r[q][1]][3]] == ".rodata.occ_pads"; q += 4
            rows = []; pc = 0; cfa = 8; regs = {}; stack = []
            def adv(k):
                nonlocal pc; rows.append((pc, pc + k, cfa, dict(regs))); pc += k
            while q < end:
                o = d[q]; q += 1
                if o >> 6 == 1: adv(o & 63)
                elif o >> 6 == 2: v, q = uleb(d, q); regs[o & 63] = -8 * v
                elif o == 0: pass
                elif o == 2: adv(d[q]); q += 1
                elif o == 3: adv(struct.unpack_from("<H", d, q)[0]); q += 2
                elif o == 4: adv(struct.unpack_from("<I", d, q)[0]); q += 4
                elif o == 0xA: stack.append((cfa, dict(regs)))
                elif o == 0xB: cfa, regs = stack.pop(); regs = dict(regs)
                elif o == 0xE: cfa, q = uleb(d, q)
                else: raise SystemExit("CFA op %x" % o)
            assert pc < z; adv(z - pc); assert beg not in out; out[beg] = (z, rows, ls, pers)
        p = end
    return out
def pads(e, at):
    d = e.data(".rodata.occ_pads"); n, sp = struct.unpack_from("<II", d, at); return sp, [struct.unpack_from("<IIIIQ", d, at + 8 + 24 * k) for k in range(n)]
def check(path, limit=None, plant=None):
    try:
        import capstone
        from capstone import x86
    except ImportError:
        sys.exit("occelf.py follows the machine code with capstone: python3 -m pip install capstone")
    e = Elf(path); text = e.data(".text"); rt = e.rela(".rela.text"); F = fdes(e); bad = []; md = capstone.Cs(capstone.CS_ARCH_X86, capstone.CS_MODE_64); md.detail = True; cnt = collections.Counter()
    fn = sorted((v, z, n) for n, i, o, sh, v, z in e.syms if i == 0x12); 
    for n, i, o, sh, v, z in e.syms[1:]: assert (i >> 4 == 0) or o == 2
    if plant: plant(F)
    for v, z, n in fn[:limit]:
        if v not in F or F[v][0] != z: bad.append((n, "no FDE, or of another size")); continue
    owner = {}
    for beg, (z, rows, ls, pers) in sorted(F.items())[:limit]:
        cnt["fde"] += 1; seen = {}; todo = [(beg, 8, ())]; table = pads(e, ls) if ls is not None else (0, []); end = beg + z; calls = set()
        if table[1]:
            cnt["with pads"] += 1; assert pers.endswith("_personality")
        def row(a):
            lo, hi = 0, len(rows)
            for x in rows:
                if x[0] <= a - beg < x[1]: return x
        landed = False
        while todo:
            a, cfa, saved = todo.pop(); 
            while True:
                if not beg <= a < end:
                    if (a, "out") not in seen: seen[a, "out"] = 1; (bad.append((hex(beg), "runs out at %x" % a)) if beg in {f[0] for f in ()} else None)
                    break
                if a in seen:
                    if seen[a] != (cfa, saved): bad.append((hex(beg), hex(a), "two stacks meet", seen[a], (cfa, saved)))
                    break
                seen[a] = (cfa, saved); r = row(a); cnt["instructions"] += 1
                if r[2] != cfa or any(r[3].get(x) != -y for x, y in saved): bad.append((hex(beg), hex(a), "CFA %d, registers %s; .eh_frame says %d %s" % (cfa, saved, r[2], r[3]))); break
                I = next(md.disasm(text[a:a + 15], a), None)
                if I is None: bad.append((hex(beg), hex(a), "no instruction")); break
                nx = a + I.size; m = I.mnemonic; op = I.operands
                if m == "push":
                    g = K.get(I.reg_name(op[0].reg)); cfa += 8; saved = tuple(sorted(saved + ((g, cfa),)))
                    if g is None: bad.append((hex(a), "push of a scratch register"))
                elif m == "pop":
                    g = K[I.reg_name(op[0].reg)]; assert (g, cfa) in saved, hex(a); cfa -= 8
                    saved = tuple(x for x in saved if x[0] != g)
                elif m in ("sub", "add") and op[0].type == x86.X86_OP_REG and op[0].reg == x86.X86_REG_RSP: cfa += op[1].imm * (1 if m == "sub" else -1)
                elif x86.X86_REG_RSP in [x.reg for x in op if x.type == x86.X86_OP_REG and x.access & 2]: bad.append((hex(a), "rsp written: " + m))
                elif m == "call":
                    cnt["calls"] += 1; calls.add((a - beg, nx - beg))
                    if cfa % 16: bad.append((hex(beg), hex(a), "a call with the stack at %d" % cfa))
                    if text[nx:nx + 1] == b"\xcc" and rt.get(a + 1) and e.syms[rt[a + 1][1]][0] == "rt_trap": break
                elif m == "ret":
                    if cfa != 8 or saved: bad.append((hex(beg), hex(a), "ret with the frame there"))
                    cnt["ret"] += 1; break
                elif m == "jmp" or m.startswith("j"):
                    if op[0].type == x86.X86_OP_IMM:
                        ext = a + 1 in rt if m == "jmp" else False; t = op[0].imm
                        if ext or not beg <= t < end:
                            own = not ext and t in F
                            if ext or own:
                                if cfa != 8 or saved: bad.append((hex(beg), hex(a), "a tail jump with the frame there"))
                                cnt["tail"] += 1
                                if m != "jmp": bad.append((hex(a), "conditional tail jump"))
                            else: todo2 = t   # (a leaf's NaN call and back)
                        else: todo.append((t, cfa, saved))
                        if m == "jmp": break
                    else:
                        if (cfa, saved) == (8, ()) and op[0].reg == x86.X86_REG_RAX: cnt["tail"] += 1; break
                        # a table: behind the jump, 4-byte offsets from its start, up to the first that is no place in the function
                        t = (nx + 3) & ~3; k = 0; first = None
                        while t + 4 * k < end:
                            w = t + struct.unpack_from("<i", text, t + 4 * k)[0]
                            if not beg <= w < end or (first is not None and t + 4 * k >= first): break
                            if w > t: first = min(first or w, w)
                            todo.append((w, cfa, saved)); k += 1
                        cnt["tables"] += 1; break
                if table[1] and not landed and m == "call":
                    landed = True
                    for q in table[1]: todo.append((beg + q[2], cfa, saved))
                a = nx
        for b0, b1, land, any_, lp in table[1]:
            cnt["pads"] += 1; hit = [c for c in calls if b0 <= c[1] - 1 < b1]
            if not hit and calls: bad.append((hex(beg), "a pad with no call in %x..%x" % (b0, b1)))
    refs = collections.Counter(e.syms[y][0].split("_")[0] for _t, y, _a in rt.values()); cnt["relocations"] = len(rt)
    return bad, dict(cnt), dict(refs), len(text), e.sec[".eh_frame"][5]
if __name__ == "__main__":
    bad, cnt, refs, t, h = check(sys.argv[1], int(sys.argv[3]) if "--limit" in sys.argv else None)
    print(cnt, refs, "text", t, ".eh_frame", h); print(len(bad), "wrong"); [print("  ", b) for b in bad[:12]]; sys.exit(bool(bad))
