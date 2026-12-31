"""Guest code to compare tools/mac/occ_arm.c on, none of it the game's (tools/dev/mac/occarm.py):

  corpus  Opus and libvpx, the repository's own copies, compiled for the console's processor
  words   a function for each of many single instructions: every class, edge cases, random words (also those the lifter does
          not know: both must trap alike)
  mix     random programs: branches, loops, calls, jump tables with wild indices, exclusives, system instructions, code only
          reached by a jump, big functions; memory accesses that mostly hit
  pads    mix with landing pads, which other code runs into and jumps to as well"""
import os
import random
import struct
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
TOOLS = os.path.dirname(os.path.dirname(HERE))
ROOT = os.path.dirname(TOOLS)
sys.path[:0] = [p for p in (HERE, os.path.join(TOOLS, "mac"), os.path.join(TOOLS, "dev"), TOOLS) if p not in sys.path]
import difftest_words as dw  # noqa: E402
import lift  # noqa: E402
from lift import ANY_SP, Lifter, Unsupported  # noqa: E402

BASE = 0x7100000000
NOP, RET = 0xD503201F, 0xD65F03C0


class Sample:
    """An image and the functions of it to compare. lifter(): a new Lifter set up for it. entries: every function start of the
    image, when funcs is a part of them; defined: those the module's build defines."""

    def __init__(self, img, funcs, base=BASE, entries=None, defined=None, memory=None, xfer=False, **how):
        self.img, self.funcs, self.base, self.how = img, funcs, base, how
        self.xfer = xfer              # (a Skyline plugin's: its flags cross calls)
        self.memory = memory or img   # (what the image's addresses hold when the code runs)
        self.entries = entries or {a for a, _ in funcs}
        self.defined = defined or self.entries

    def lifter(self, kind=Lifter):
        L = kind(self.img, self.entries, self.base, **self.how)
        L.xfer = self.xfer
        return L


# ---------------------------------------------------------------------------------- compiled code
def corpus(work):
    import codec_libs as cl
    import toolchain as tc
    folder = os.path.join(work, "corpus")
    os.makedirs(folder, exist_ok=True)
    flags = ["-target", "arm64-apple-macos14", "-isysroot", tc.SDK, "-mcpu=cortex-a57", "-O2", "-w", "-fPIC", "-fno-stack-protector"]

    def sh(*a):
        r = subprocess.run(a, capture_output=True, text=True)
        if r.returncode:
            raise SystemExit(" ".join(a)[-300:] + "\n" + r.stderr[:1500])
    dylib = os.path.join(folder, "corpus.dylib")
    if not os.path.exists(dylib):
        from concurrent.futures import ThreadPoolExecutor
        jobs = []
        for root, folders, inc, defs, name in (
                (cl.OPUS, [f for f in cl.OPUS_FOLDERS if "x86" not in f], cl.OPUS_INCLUDES, [d for d in cl.OPUS_DEFINES if "X86" not in d], "opus"),
                (cl.VPX, cl.VPX_FOLDERS, cl.VPX_INCLUDES_ARM64, cl.VPX_DEFINES, "vpx")):
            for s in cl.sources(root, folders):
                if "/x86/" in s or s.startswith("x86/"):
                    continue
                s = s if os.path.isabs(s) else os.path.join(root, s)
                o = os.path.join(folder, name + "_" + os.path.relpath(s, root).replace("/", "_")[:-2] + ".o")
                jobs.append((o, [tc.CLANG, "-c", *flags, *cl.static_flags([], root, inc, defs), s, "-o", o]))
        with ThreadPoolExecutor(6) as pool:
            list(pool.map(lambda j: os.path.exists(j[0]) or sh(*j[1]), jobs))
        sh(tc.CLANG, *flags[:4], "-dynamiclib", "-Wl,-undefined,dynamic_lookup", "-Wl,-no_fixup_chains", "-Wl,-no_deduplicate",
           "-lSystem", *[o for o, _ in jobs], "-o", dylib)
    with open(dylib, "rb") as f:
        raw = f.read()
    at, segs, text = 32, [], None
    for _ in range(struct.unpack_from("<I", raw, 16)[0]):
        cmd, size = struct.unpack_from("<II", raw, at)
        if cmd == 0x19:   # (LC_SEGMENT_64)
            segs.append((raw[at + 8:at + 24].rstrip(b"\0"), *struct.unpack_from("<4Q", raw, at + 24)))
            for k in range(struct.unpack_from("<I", raw, at + 64)[0]):
                s = at + 72 + 80 * k
                if raw[s:s + 16].rstrip(b"\0") == b"__text":
                    text = struct.unpack_from("<2Q", raw, s + 32)
        at += size
    segs = [s for s in segs if s[0] != b"__LINKEDIT"]
    img = bytearray(max(s[1] + s[2] for s in segs))
    for _n, vm, _vs, fo, fs in segs:
        img[vm:vm + fs] = raw[fo:fo + fs]
    lo, hi = text[0], text[0] + text[1]
    starts = set()
    for line in subprocess.run([tc.NM, "-n", dylib], capture_output=True, text=True).stdout.splitlines():
        p = line.split()
        if len(p) == 3 and p[1] in "tT" and lo <= int(p[0], 16) < hi:
            starts.add(int(p[0], 16))
    starts = sorted(starts) + [hi]
    funcs = [(a, b - a) for a, b in zip(starts, starts[1:])]
    rng = random.Random("corpus")   # (some hooked: every register right before the call, read again after it)
    pick = lambda n: {a for a, _ in rng.sample(funcs, n)}
    return Sample(bytes(img), funcs, exact_callees=pick(30), exact_callers=pick(30))


# ---------------------------------------------------------------------------------- made-up code
def pack(funcs, rng, data=b"", pad=4096):
    img, out = bytearray(rng.randbytes(pad)), []
    for ws in funcs:
        out.append((len(img), 4 * len(ws)))
        img += struct.pack(f"<{len(ws)}I", *ws)
    img += b"\0" * (-len(img) % 4096)
    return bytes(img + data + rng.randbytes(pad)), out


def words(seed, draws):
    rng, seen, fs = random.Random(f"w{seed}"), set(), []

    def put(*ws):
        if ws not in seen:
            seen.add(ws)
            fs.append([*ws, RET])
    for e in dw.CLASSES:
        for _ in range(draws):
            w = dw.draw(e, rng)
            if w is not None:
                put(w)
    if seed == 1:
        for _, make in dw.EDGES:
            for w in make(rng):
                put(w)
        for _, make in dw.SEQUENCES:
            for _l, ws in make(rng):
                put(*ws)
        for reg in (0, 5, 30, 31):   # (system registers, dc zva, svc, clrex, barriers, blr of the link register)
            for op in (0xD53BD040, 0xD53BD060, 0xD53B4400, 0xD53B4420, 0xD53BE040, 0xD53BE020, 0xD53BE000, 0xD53B00E0, 0xD53B0020,
                       0xD51BD040, 0xD51B4400, 0xD51B4420, 0xD50B7420):
                put(op | reg)
            put(0xD63F0000 | reg << 5)
            put(0xD61F0000 | reg << 5)
            put(0xD63F0000 | reg << 5, 0xAA1E03E0)
        for n in (0, 1, 0x7F, 0x123, 0xFFFF):
            put(0xD4000001 | n << 5)
            put(0xD4200000 | n << 5)
        put(0xC85F7C20, 0xD503305F, 0xC8027C23)   # (ldxr, clrex, stxr: fails)
        put(0xC85F7C20, 0xF9000024, 0xC8027C23)   # (... a store between: the value changed)
        put(0xC85F7C20, 0xC8027C83, 0xC8057C23)   # (... at another address, then again)
        for n in range(16):   # (each size of ldxr with each of stxr; a store between, the size of the stxr's half)
            put(0x085F7C20 | (n & 3) << 30, 0x08027C23 | (n >> 2) << 30)
            put(0x085F7C20 | (n & 3) << 30, 0x39000C24, 0x08027C23 | (n >> 2) << 30)
    for _ in range(draws * 4):
        put(rng.getrandbits(32))
        put(rng.getrandbits(32) & ~0x1E000000 | rng.choice((7, 15, 4, 6, 12, 14)) << 25)
    return fs


def _pointers(w):
    """The general registers a load or store takes its address from: (base, index or None)."""
    pair, reg_form = (w >> 27) & 7 == 5, (w >> 27) & 7 == 7 and not w >> 24 & 1 and w >> 21 & 1
    return (w >> 5) & 31, (w >> 16) & 31 if reg_form and not pair else None


def mix(seed, count, size=0, calls=False, source=()):
    """[words], the jump tables' data. size: every function that long (0: from 8 to 150). source: words of real code to draw
    from besides the classes."""
    rng = random.Random(f"m{seed}")
    L = Lifter(bytes(64), set(), BASE)
    pool, memory = [], []
    L.fstart, L.fend, L.i, L.leaders = 0, 4, 0, set()
    cands = list(source)
    for e in dw.CLASSES:
        cands += [w for w in (dw.draw(e, rng) for _ in range(150)) if w is not None]
    for w in cands:
        g = w >> 25 & 15
        if g in (10, 11):
            continue
        L.i, L.words = 0, (w,)
        try:
            st, _f = L.insn(w, 0)
        except Unsupported:
            continue
        if st == ";" or "TAIL" in st or ("rt_" in st and "trap" in st):
            continue
        if g & 5 != 4:
            pool.append(w)
        elif w >> 27 & 7 != 3 or w >> 24 & 3:
            memory.append(w)

    def safe(w):   # (x29 stays a pointer: nothing writes it; no address is made from it or SP but on purpose)
        mem = w >> 25 & 5 == 4
        return w & 31 != 29 and not (mem and ((w >> 10 & 31) == 29 or (w >> 5 & 31) in (29, 31) or (w >> 16 & 31) == 29))
    pool = [w for w in pool if safe(w) and not (w & 31 == 31 and w >> 23 & 63 in (0x22, 0x24))]
    memory = [w for w in memory if safe(w)]
    import occ_arm   # (one instruction of a form left to clang leaves the whole function)
    some = pool + memory
    img, funcs = pack([[w, RET] for w in some], rng)
    done = set(occ_arm.Module(Lifter(img, {a for a, _ in funcs}, BASE), funcs, set()).compile(os.devnull)[0])
    ok = {w for w, (a, _) in zip(some, funcs) if a in done}
    pool, memory = [w for w in pool if w in ok], [w for w in memory if w in ok]
    flags = [w for w in pool if w >> 29 & 1 and w >> 25 & 7 in (0, 1, 5)]
    fs, to_fix, tables = [], [], []   # (to_fix: (function, instruction, what) that need addresses)
    for f in range(count):
        n, ws, jumps = size or rng.choice((8, 20, 60, 150)), [], []
        use, vs = rng.sample(range(29), rng.choice((3, 6, 12, 29))), rng.sample(range(32), rng.choice((3, 8, 20)))

        def pick(w, at, some):
            return w & ~(31 << at) | rng.choice(some) << at if w >> at & 31 not in (29, 31) else w

        def regs(w):   # (its registers from the program's few, mostly)
            g, v = w >> 25 & 7, w >> 26 & 1
            if rng.random() < .1 or g == 7:
                return w
            if g & 5 == 4:
                return pick(pick(w, 5, use), 0, vs if v else use)
            w = pick(pick(w, 0, use), 5, use)
            return pick(w, 16, use) if g == 5 and (w >> 21 & 7 or not w >> 28 & 1) else w
        while len(ws) < n:
            r, a, b = rng.random(), rng.choice(use), rng.choice(use)
            if r < .22:
                w = regs(rng.choice(memory))
                base, index = _pointers(w)
                if not safe(w) or base == index or w & 31 == base or (w >> 27 & 7 == 5 and w >> 10 & 31 in (base, w & 31)):
                    continue
                exclusive = w >> 24 & 0x3F == 8 and not w >> 23 & 1
                ws.append((0x927C3000 if exclusive else 0x927D3400) | base << 5 | base)   # and xb, xb, #0x1fff8 (0x1fff0)
                ws.append(0x8B1D0000 | base << 5 | base)                                  # add xb, xb, x29
                if index not in (None, 31):
                    ws.append(0x92401C00 | index << 5 | index)                            # and xm, xm, #0xff
                ws.append(w)
            elif r < .30:
                jumps.append(len(ws))
                ws.append(rng.choice((0x54000000 | rng.randrange(14), 0x54000000 | rng.randrange(14), 0x14000000,
                                      0x34000000 | rng.getrandbits(1) << 24 | rng.getrandbits(1) << 31 | a,
                                      0x36000000 | rng.getrandbits(1) << 24 | rng.getrandbits(1) << 31 | rng.getrandbits(5) << 19 | a)))
            elif r < (.42 if calls else .36):   # (and mostly a cmp: else the flags live over it)
                to_fix.append((f, len(ws), "call"))
                ws += [0x94000000, 0xEB00001F | a << 5 | b << 16][:rng.choice((1, 2, 2))]
            elif r < .37:
                ws += [0xD63F0000 | rng.choice((a, a, 30)) << 5, 0xEB00001F | a << 5][:rng.choice((1, 2, 2))]
            elif r < .375:
                to_fix.append((f, len(ws), "tail"))   # (a conditional jump to another function)
                ws.append(rng.choice((0x54000000 | rng.randrange(14), 0x34000000 | rng.getrandbits(1) << 24 | rng.getrandbits(1) << 31 | a)))
            elif r < .38:
                ws += [0xD4000001 | rng.getrandbits(16) << 5, 0xEB00001F | a << 5][:rng.choice((1, 2))]
            elif r < .385:
                ws += rng.choice(([0xD53BE040 | a, 0xEB00001F | b << 5], [0xD53BE040 | a], [0xD53BD040 | a], [0xD51B4400 | a], [0xD51B4420 | a], [0xD53B4400 | a],
                                  [0x927D3400 | a << 5 | a, 0x8B1D0000 | a << 5 | a, 0xD50B7420 | a]))
            elif r < .39 and a != b and len(use) > 3:   # a jump table: the index may be past it
                c = rng.choice([x for x in use if x not in (a, b)])
                to_fix.append((f, len(ws), "table"))
                ws += [0x90000000 | a, 0x91000000 | a << 5 | a, 0x92400C00 | b << 5 | c, 0xB8A07800 | c << 16 | a << 5 | c,
                       0x8B000000 | a << 16 | c << 5 | c, 0xD61F0000 | c << 5]
            elif r < .395:   # ldxr, something, stxr
                ws += [0x927C3000 | a << 5 | a, 0x8B1D0000 | a << 5 | a, 0xC85FFC00 | a << 5 | b]
                ws += rng.choice(([], [0xD503305F], [0xF9000000 | a << 5 | b], [0x91000400 | b << 5 | b])) if a != b else []
                c = rng.choice([x for x in range(19) if x not in (a, b)])
                ws.append(0xC800FC00 | c << 16 | a << 5 | b)
            elif r < .42:
                ws.append(regs(rng.choice(flags)))
            elif r < .44:
                k = rng.randrange(16, 500) * 16
                ws.append((0xD10003FF if rng.getrandbits(1) else 0x910003FF) | (k & 0xFF0) << 10)
            elif r < .47:   # (the stack: ldr, str, stp and ldp with writeback, of x and d)
                ws.append(rng.choice((0xF94003E0, 0xF90003E0, 0xA9BF7BE0, 0xA8C17BE0, 0xFD0003E0, 0xFD4003E0, 0xF81F0FE0, 0xF84107E0)) | a)
            elif r < .49:   # (constants, and arithmetic on them)
                ws += [0xD2800000 | rng.getrandbits(16) << 5 | a, 0xF2A00000 | rng.getrandbits(18) << 5 & 0x7FFFFF | 0xF2A00000 | a][:rng.choice((1, 2))]
                ws.append(0x91000000 | rng.getrandbits(12) << 10 | a << 5 | b)
            elif r < .50:
                ws.append(0x90000000 | rng.getrandbits(2) << 29 | rng.randrange(8) << 5 | a)   # (adrp)
            else:
                w = regs(rng.choice(pool))
                if safe(w):
                    ws.append(w)
        for i in jumps:
            ahead = rng.random() < .96 or size > 999
            t = rng.randrange(i + 1, min(len(ws), i + 3000) + 1) if ahead else rng.randrange(0, len(ws))
            d, w = t - i, ws[i]
            ws[i] = w | (d & 0x3FFFFFF if w >> 26 == 5 else (d & 0x3FFF) << 5 if w >> 25 & 63 == 0x1B else (d & 0x7FFFF) << 5)
        ws.append(RET)
        fs.append(ws)
    starts, at = [], 4096
    for ws in fs:
        starts.append(at)
        at += 4 * len(ws)
    data_at, data = at + (-at % 4096), bytearray()
    for f, i, what in to_fix:
        pc, ws = starts[f] + 4 * i, fs[f]
        if what in ("call", "tail"):
            d = (starts[rng.randrange(len(fs))] - pc) // 4
            ws[i] |= d & 0x3FFFFFF if what == "call" else (d & 0x7FFFF) << 5
            continue
        table, targets = data_at + len(data), [starts[f] + 4 * rng.randrange(len(ws)) for _ in range(rng.randrange(2, 14))]
        data += struct.pack(f"<{len(targets)}i", *(t - table for t in targets)) + struct.pack("<16I", *[0x7FFFFFFF] * 16)
        pages = (table >> 12) - (pc >> 12)
        ws[i] |= (pages & 3) << 29 | (pages >> 2 & 0x7FFFF) << 5
        ws[i + 1] |= (table & 0xFFF) << 10
    return fs, bytes(data)


def sample(kind, seed=1, count=0, size=0, work=None):
    if kind == "corpus":
        return corpus(work)
    rng = random.Random(f"p{seed}")
    if kind == "words":
        return Sample(*pack(words(seed, count or 150), rng))
    fs, data = mix(seed, count or 1200, size, kind in ("pads", "plugin"))
    img, funcs = pack(fs, rng, data)
    pads = {}
    for (a, _s), ws in zip(funcs, fs) if kind in ("pads", "plugin") else ():
        calls = [i for i, w in enumerate(ws) if w >> 26 == 0x25 or w & 0xFFFFFC1F == 0xD63F0000]
        if calls and rng.random() < .8:
            pads[a] = [(a + 4 * i, a + 4 * i + 4, (a + 4 * rng.choice([q + 1 for q in calls])) | (ANY_SP if rng.random() < .2 else 0))
                       for i in calls if rng.random() < .8] or [(a, a, a)]
    some = [a for a, _ in funcs]
    return Sample(img, funcs, xfer=kind == "plugin", pads=pads, exact_callees=set(rng.sample(some, len(some) // 25)), exact_callers=set(rng.sample(some, len(some) // 25)))
