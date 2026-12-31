#!/usr/bin/env python3
"""Whether the code the build makes is the code tools/dev/occsweep.py checks, byte for byte.

Usage: occsame.py <tree with dump/> --work DIR [--modules main,sdk,...|all] [--jobs 10] [--out FILE]

The sweep calls the compiler itself, so a setting only the build gives it (a callee that sees all registers, a hook) would be
code no run has been over. Here recomp.build writes each module the way an install does with SSBU_OCC=1 (the tree's hooks,
patches and plugins, tools/hooks.txt, the hot list, its chunks), only the C of the functions that stay on clang left out, and
every function of its objects is compared with the one the sweep compiles: its code with every call, jump table, text and
helper it names, its unwind data and its landing pads. Then every copy of a function that the sweep checked once (scripts
have most of theirs in common) with the first one: the same code but for addresses in its own module.
(A copy that is not has another jump table, or something else after its end: 6 of 258,642. The sweep takes it for the first one, so
it is in --out, to be swept on its own.)
all: main, subsdk0, sdk and the scripts; the plugins by name. --out: the addresses of the functions that differ, for occsweep.py --only @FILE. Exit code 0: none."""
import contextlib
import hashlib
import io
import json
import os
import pickle
import struct
import sys
import time
from concurrent.futures import ProcessPoolExecutor, as_completed

import numpy as np

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


class Object:
    """An object of tools/occ_opt.c: its functions by address, each as what must be the same wherever it is put."""

    def __init__(self, path):
        d = open(path, "rb").read()
        n, (symbols, count) = struct.unpack_from("<H", d, 2)[0], struct.unpack_from("<II", d, 8)
        part = {}
        for k in range(n):
            o = 20 + 40 * k
            size, at, rel = struct.unpack_from("<III", d, o + 16)
            nrel, flags = struct.unpack_from("<H", d, o + 32)[0], struct.unpack_from("<I", d, o + 36)[0]
            if flags & 0x01000000:
                nrel = struct.unpack_from("<I", d, rel)[0]
            r = np.frombuffer(d, np.dtype([("at", "<u4"), ("sym", "<u4"), ("type", "<u2")]), nrel, rel) if nrel else np.zeros(0, [("at", "<u4"), ("sym", "<u4"), ("type", "<u2")])
            part[d[o:o + 8].rstrip(b"\0").decode()] = (d[at:at + size] if at else b"", r[1:] if flags & 0x01000000 else r)
        text, strings = bytearray(part[".text"][0]), symbols + 18 * count
        names, starts = [], []
        for k in range(count):
            o = symbols + 18 * k
            name = d[o:o + 8].rstrip(b"\0") if d[o:o + 4] != b"\0\0\0\0" else None
            if name is None:
                q = strings + struct.unpack_from("<I", d, o + 4)[0]
                name = d[q:d.index(b"\0", q)]
            name, (value, section) = name.decode(), struct.unpack_from("<Ih", d, o + 8)
            if name[:2] in ("f_", "g_") and section == 1:
                starts.append((value, int(name[2:], 16)))
            if section == 2:   # (a text: what it says)
                data = part[".rdata"][0]
                name = data[value:data.index(b"\0", value)]
            names.append(name)
        starts.sort()
        self.begin = np.array([v for v, _a in starts], "i8")
        self.address = [a for _v, a in starts]
        address = dict(zip(self.begin.tolist(), self.address))
        ends = [*self.begin[1:].tolist(), len(text)]
        self.calls = {a: {} for a in self.address}   # (offset: what is there)
        for at, sym, kind in part[".text"][1].tolist():
            k = int(np.searchsorted(self.begin, at, "right")) - 1
            name, add = names[sym], struct.unpack_from("<i", text, at)[0]
            if name == "$cache":   # (each call has a slot of its own)
                add = 0
            self.calls[self.address[k]][at - int(self.begin[k])] = (name, add, kind)
            text[at:at + 4] = b"\0\0\0\0"
        self.text, self.to = text, address
        self.code = {a: (int(b), int(e)) for (b, a), e in zip(starts, ends)}
        self.unwind = {a: [] for a in self.address}
        x, xrel = part.get(".xdata", (b"", []))
        handler = {int(at): names[sym] for at, sym, _t in xrel.tolist()} if len(xrel) else {}
        for begin, end, u in struct.iter_unpack("<III", part.get(".pdata", (b"", 0))[0]):
            k = int(np.searchsorted(self.begin, begin, "right")) - 1
            b, codes = int(self.begin[k]), 4 + 2 * (x[u + 2] + 1 & ~1)
            what = [begin - b, end - b, bytes(x[u:u + codes])]
            if x[u] >> 3:
                q, = struct.unpack_from("<I", x, u + codes + 4)
                what += [handler.get(u + codes), [v - b for v in struct.unpack_from(f"<{4 * q}I", x, u + codes + 8)]]
            self.unwind[self.address[k]].append(what)

    def function(self, a, calls=None):
        """(code, {offset: what it names}, unwind data). calls: the other object's, whose calls may be bound already here."""
        b, e = self.code[a]
        code, mine = self.text[b:e], dict(self.calls[a])
        for at, (name, add, kind) in (calls or {}).items():
            if at not in mine and at + 4 <= len(code) and not isinstance(name, bytes) and name.startswith("f_"):
                to = self.to.get(b + at + 4 + struct.unpack_from("<i", code, at)[0])
                if to is not None:
                    mine[at] = (f"f_{to:x}", 0, kind)
                    code[at:at + 4] = b"\0\0\0\0"
        return bytes(code.rstrip(b"\xcc")), mine, self.unwind[a]


class Here:
    """multiprocessing.Pool, in this process; the chunks of C (all but the ones for our compiler) are not written."""

    def __init__(self, jobs, init, args):
        init(*args)

    def __enter__(self):
        return self

    def __exit__(self, *_):
        pass

    def imap_unordered(self, f, tasks):
        for t in tasks:
            yield f(t) if t[3] else (None, set(), 0, 0, 0, [], [], [], None)


class Every(set):
    def __contains__(self, _):
        return False


def module(tree, path, work):
    """One module, both ways."""
    t0 = time.time()
    os.environ["SSBU_OCC"] = "1"
    dump = os.path.join(tree, "dump")
    os.environ.pop("SSBU_OWN_EXPORTS", None)
    with open(os.path.join(dump, "skyline", "plugins.json"), encoding="utf-8") as f:   # (recomp.standard_plugins, of this tree)
        if os.path.splitext(os.path.basename(path))[0] in {r["module"] for r in json.load(f).values()}:
            os.environ["SSBU_OWN_EXPORTS"] = "1"
            import coldcode
            import occ_build
            if not all(os.path.splitext(os.path.basename(path))[0] in coldcode._load(x) for x in (occ_build.HOT, occ_build.UNTESTED)):
                os.environ["SSBU_OCC"] = "all"   # (the lists do not have it yet)
    sys.argv = ["occsame.py", dump]
    import modcache
    import occ_opt
    import occsweep
    import recomp
    from nso import Module
    recomp.TREE, recomp.NRO_DIR, recomp.Pool = tree, os.path.join(dump, "nro"), Here
    recomp.MODULES.update({r[0]: int(r[1], 16) for r in modcache.read_bases(os.path.join(dump, "nro", "bases.txt"))})
    name, said = recomp.module_key(path), io.StringIO()
    out = os.path.join(work, name)
    os.makedirs(out, exist_ok=True)
    imports = recomp.hook_imports({n: Module(os.path.join(dump, "exefs", n)) for n in ("main", "subsdk0", "sdk")})
    with contextlib.redirect_stdout(said):
        recomp.build(path, out, 1, 40000, imports)
    built = {}
    for n in sorted(os.listdir(out)):
        if n.endswith("_occ.obj"):
            o = Object(os.path.join(out, n))
            built.update(dict.fromkeys(o.address, o))
    base, r = recomp.MODULES[name], {"name": name, "base": recomp.MODULES[name], "built": len(built), "was": [], "now": [], "gone": [], "why": {}}
    helpers = "".join(open(os.path.join(out, n), encoding="utf-8").read() for n in sorted(os.listdir(out)) if n.startswith("g_occ"))
    told = occsweep.as_built
    for key, settings in (("was", lambda *_: {}), ("now", told)):   # (was: the sweep before it had these settings)
        occsweep.as_built = settings
        s = occsweep.Sweep(path, None, base, os.path.join(work, "sweep"), Every(), 1)
        obj = os.path.join(out, "sweep.obj")
        s.module.compile(s.funcs, obj)
        o = Object(obj)
        for a in built:
            if a not in o.code:
                r["gone"].append(a)
                continue
            x = o.function(a)
            y = built[a].function(a, x[1])
            if x != y:
                r[key].append(a)
                if len(r["why"]) < 5 or key == "now" and len(r["why"]) < 10:
                    r["why"][f"{key} {a:x}"] = ("code" if x[0] != y[0] else "") + (" names" if x[1] != y[1] else "") + (" unwind" if x[2] != y[2] else "") + f" {len(x[0])} {len(y[0])}"
        texts = s.module.helpers()
    used = {n: t for n, t in texts.items() if n in helpers}   # (the helpers' C: of the ones the build has)
    r["helpers"] = len(used), sum(t not in helpers for t in used.values())
    size, same = dict(s.funcs), s.same
    with open(os.path.join(work, name + ".copies"), "wb") as f:
        pickle.dump([(s.key(same, a - base, size[a - base]), a, *built[a].function(a, o.function(a)[1])) for a in sorted(built) if a in o.code], f)
    for n in os.listdir(out):
        os.remove(os.path.join(out, n))
    r["said"], r["seconds"] = said.getvalue().splitlines()[-1:], time.time() - t0
    return r


def like(a, x, xb, b, y, yb, size):
    """Whether two copies have the same code but for addresses in their modules (x, y: function(); a, b: where they are)."""
    if len(x[0]) != len(y[0]) or x[1].keys() != y[1].keys() or x[2] != y[2]:
        return False
    for at, (n, add, kind) in x[1].items():
        m, add2, kind2 = y[1][at]
        if (add, kind) != (add2, kind2) or n != m and not (isinstance(n, str) and isinstance(m, str) and n[:2] == m[:2] and n[:2] in ("f_", "oc", "ow") and n.split("_")[2:] == m.split("_")[2:]):
            return False
    if x[0] == y[0]:
        return True
    p, q = np.frombuffer(x[0], "u1"), np.frombuffer(y[0], "u1")
    done, low = -1, 0xFFFFFFFF
    for at in np.nonzero(p != q)[0].tolist():
        if at <= done:
            continue
        for w in range(at, max(-1, at - 4), -1):
            if w <= done or w + 4 > len(p):
                continue
            u, v = struct.unpack_from("<I", x[0], w)[0], struct.unpack_from("<I", y[0], w)[0]
            if u == xb >> 32 and v == yb >> 32:   # (an address's upper half)
                done = w + 3
                break
            i, k = u - (xb & low) & low, v - (yb & low) & low
            if i < 1 << 27 and k < 1 << 27:
                i, k = i - (a - xb), k - (b - yb)   # (from the function's start: the same, or neither inside it)
                if i == k or not 0 <= i < size and not 0 <= k < size:
                    done = w + 3
                    break
        else:
            return False
    return True


def copies(work, names, bases):
    first, count, bad = {}, 0, []
    for n in names:
        with open(os.path.join(work, n + ".copies"), "rb") as f:
            rows = pickle.load(f)
        for key, a, *what in rows:
            old = first.setdefault(key, (a, what, bases[n]))
            if old[0] != a:
                count += 1
                if not like(old[0], old[1], old[2], a, what, bases[n], key[1]):
                    bad.append((a, old[0]))
    return len(first), count, bad


def main():
    tree, work, t0 = os.path.abspath(sys.argv[1]), os.path.abspath(arg("--work")), time.time()
    os.makedirs(work, exist_ok=True)
    nro = os.path.join(tree, "dump", "nro")
    paths = [os.path.join(tree, "dump", "exefs", n) for n in ("main", "sdk", "subsdk0")] + sorted(
        (os.path.join(nro, n) for n in os.listdir(nro) if n.endswith(".nro")), key=os.path.getsize, reverse=True)
    want = set(arg("--modules", "all").split(","))
    paths = [p for p in paths if ("all" in want and not (p.endswith(".nro") and not os.path.basename(p).startswith("lua2cpp_"))) or os.path.basename(p).removesuffix(".nro") in want]
    rows, bases = [], {}
    with ProcessPoolExecutor(int(arg("--jobs", "10"))) as pool:
        for f in as_completed([pool.submit(module, tree, p, work) for p in paths]):
            r = f.result()
            rows.append(r)
            bases[r["name"]] = r["base"]
            print(f"{r['name']}: {r['built']:,} functions the build makes; as swept so far {len(r['was'])} differ, with the build's settings {len(r['now'])}; "
                  f"{len(set(r['gone']))} not in the sweep; helpers {r['helpers'][0]}, {r['helpers'][1]} not the same; {r['seconds']:.0f} s"
                  + (f"  {r['why']}" if r["why"] else ""), flush=True)
    kinds, count, bad = copies(work, sorted(bases), bases)
    for n in bases:
        os.remove(os.path.join(work, n + ".copies"))
    print(f"copies: {count:,} of {kinds:,} different functions; {len(bad)} not the same code: {[(hex(a), hex(b)) for a, b in bad[:8]]}")
    differ = sorted({a for r in rows for k in ("was", "now", "gone") for a in r[k]} | {a for a, _b in bad})
    if arg("--out"):
        with open(arg("--out"), "w") as f:
            f.write(",".join(f"{a:x}" for a in differ))
    print(f"TOTAL {len(rows)} modules, {sum(r['built'] for r in rows):,} functions: as swept so far {sum(len(r['was']) for r in rows)} differ, with the build's settings "
          f"{sum(len(r['now']) for r in rows)}, not in the sweep {sum(len(set(r['gone'])) for r in rows)}, copies {len(bad)}; {time.time() - t0:.0f} s")
    return 1 if any(r["now"] or r["gone"] for r in rows) or bad else 0


if __name__ == "__main__":
    sys.exit(main())
