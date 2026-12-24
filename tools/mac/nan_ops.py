"""The macOS build's C generator: tools/recomp.py all --generate-only, with the guest's floating-point arithmetic written as
the very instruction it is.

Both sides are Arm, so an instruction left alone makes the guest's NaN. But C leaves clang free to swap a sum's or a product's
operands (which of two NaNs comes out) and to move a negation (-(a * b), a - -b, a * -1: a NaN's sign), and it does, where
Windows' build makes Arm's NaN by itself (runtime/recomp.h, RT_EXACT_NAN): another bit there is a desync. As inline assembly
that has no effect but its result the instruction stays the one it was; clang still schedules it, drops it when nothing uses it
and keeps registers around it. Not the comparisons, conversions, fmax and the like: recomp.h makes those exact everywhere.

SSBU_NAN_OPS=0: off, as before. Apple silicon only. A file of its own, as an edit to the shared generator would have every
Windows and Linux install write the whole game's C again; it takes part in the C's fingerprint here, so a Mac's C is written
once more when this comes in. It patches lift.Lifter when it is imported: the generator's worker processes import it too.

SETS (for tools/dev/mac/occarm_nan.py): "three": fnmul, fmla, fmls. "sign": those and fneg. "all": every one."""
import functools
import os
import platform
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path[:0] = [p for p in (os.path.dirname(HERE),) if p not in sys.path]
VERSION = 1   # (another text for the same instruction: one more)
SCALAR2 = {0: "fmul", 1: "fdiv", 2: "fadd", 3: "fsub", 8: "fnmul"}
FUSED = {(0, 0): "fmadd", (0, 1): "fmsub", (1, 0): "fnmadd", (1, 1): "fnmsub"}
SAME = {(0x19, 0, 0): "fmla", (0x19, 0, 1): "fmls", (0x1A, 0, 0): "fadd", (0x1A, 0, 1): "fsub", (0x1A, 1, 1): "fabd",
        (0x1B, 1, 0): "fmul", (0x1F, 1, 0): "fdiv", (0x1A, 1, 0): "faddp"}
THREE = {"fnmul", "fmla", "fmls"}
SIGN = THREE | {"fneg"}
ALL = SIGN | set(SCALAR2.values()) | set(FUSED.values()) | set(SAME.values())
SETS = {"three": THREE, "sign": SIGN, "all": ALL}


def decode(w):
    """(name, its form, S or D, lanes, the element or None) of an instruction of ALL, or None. form: 1, 2, 3 operands
    (scalar), "v1", "v2" or "v3" (a vector; v3 reads its destination)."""
    if w >> 24 == 0x1F and w >> 22 & 3 < 2:
        return FUSED[w >> 21 & 1, w >> 15 & 1], 3, "SD"[w >> 22 & 1], 1, None
    if w >> 24 == 0x1E and w >> 21 & 1 and w >> 22 & 3 < 2:
        if w >> 10 & 3 == 2 and w >> 12 & 15 in SCALAR2:
            return SCALAR2[w >> 12 & 15], 2, "SD"[w >> 22 & 1], 1, None
        return ("fneg", 1, "SD"[w >> 22 & 1], 1, None) if w >> 10 & 0x7FF == 0b00001010000 else None
    q, u, size, scalar = w >> 30 & 1, w >> 29 & 1, w >> 22 & 3, w >> 28 & 1
    if w >> 31 or w >> 25 & 7 != 7 or (scalar and not q):
        return None
    lanes = 1 if scalar else 2 if size & 1 else 4 if q else 2
    if not scalar and size & 1 and not q:
        return None
    kind = "SD"[size & 1]
    if not w >> 24 & 1 and w >> 21 & 1 and w >> 10 & 1:
        name = SAME.get((w >> 11 & 31, u, size >> 1))
        if scalar and name != "fabd":
            return None
        return (name, "v3" if name in THREE else "v2", kind, lanes, None) if name else None
    if not w >> 24 & 1 and w >> 17 & 31 == 0x10 and w >> 10 & 3 == 2 and w >> 12 & 31 == 0x0F and u and size >> 1:
        return None if scalar else ("fneg", "v1", kind, lanes, None)
    if scalar and u and not w >> 24 & 1 and w >> 17 & 0x1F == 0x18 and w >> 10 & 0x7F == 0x36 and not size >> 1:
        return "faddp", "pair", kind, 2, None
    if w >> 24 & 1 and not w >> 10 & 1 and size >> 1 and not u:       # by element
        name = {1: "fmla", 5: "fmls", 9: "fmul"}.get(w >> 12 & 15)
        if not name or (kind == "D" and w >> 21 & 1):
            return None
        h, l = w >> 11 & 1, w >> 21 & 1
        return name, "v3" if name in THREE else "v2", kind, lanes, h if kind == "D" else h * 2 + l
    return None


def statement(w, ops=frozenset(ALL)):
    """The C for w, or None when it is not one of ops."""
    got = decode(w)
    if not got or got[0] not in ops:
        return None
    name, form, kind, lanes, element = got
    d, n, m, a = w & 31, w >> 5 & 31, w >> 16 & 31, w >> 10 & 31
    f, r = ("f32", "s") if kind == "S" else ("f64", "d")
    if form in (1, 2, 3):
        regs = [n, m, a][:form]
        return (f'{{ {f} r_; __asm__("{name} %{r}0' + "".join(f", %{r}{i + 1}" for i in range(form)) + '" : "=w"(r_) : '
                + ", ".join(f'"w"(R{kind}({x}))' for x in regs) + f"); w{kind}(c, {d}, r_); }}")
    # (the operands lane by lane: clang takes from the registers what was written in parts just before, where a load of the
    # whole would wait for those stores; and no more than the instruction uses)
    t, field = (f, "fg"[kind == "D"]) if lanes == 1 else (f"RtN{lanes}{kind}", "fg"[kind == "D"])
    define = "" if lanes == 1 else f"typedef {f} {t} __attribute__((vector_size({lanes * (4 if kind == 'S' else 8)}))); "
    lane = lambda y: ", ".join(f"c->v[{y}].{field}[{i}]" for i in range(lanes))   # noqa: E731
    reg = (lambda i: f"%{r}{i}") if lanes == 1 else (lambda i: f"%{i}.{lanes}{r}")
    if form == "pair":
        return f'{{ {define}{t} a_ = {{{lane(n)}}}; {f} r_; __asm__("faddp %{r}0, %1.2{r}" : "=w"(r_) : "w"(a_)); w{kind}(c, {d}, r_); }}'
    text, args, last = f"{{ {define}{t} a_ = {{{lane(n)}}}, r_{f' = {{{lane(d)}}}' if form == 'v3' else ''}; ", ['"w"(a_)'], ""
    if form != "v1":
        text += f"{t} b_ = {{{lane(m)}}}; " if element is None else f"{f} b_ = c->v[{m}].{field}[{element}]; "
        last = ", " + (reg(2) if element is None else f"%2.{r}[0]")
        args.append('"w"(b_)')
    zero = "" if lanes * (4 if kind == "S" else 8) == 16 else f" c->v[{d}].d[1] = 0;"
    out = f"w{kind}(c, {d}, r_);" if lanes == 1 else f"memcpy(&c->v[{d}], &r_, sizeof r_);{zero}"
    return text + f'__asm__("{name} {reg(0)}, {reg(1)}{last}" : "{"+w" if form == "v3" else "=w"}"(r_) : {", ".join(args)}); {out} }}'


def patch(lifter, ops=frozenset(ALL)):
    """A lifter class whose C has the instructions of ops as themselves."""
    class Exact(lifter):
        def insn(self, w, pc):
            text, falls = super().insn(w, pc)
            return (statement(w, ops) or text), falls
    return Exact


def on():
    return os.environ.get("SSBU_NAN_OPS", "").strip() != "0" and sys.platform == "darwin" and platform.machine() == "arm64"


def join():
    """The generator of this process made that way, and its C's fingerprint with it."""
    import lift
    import recomp
    if not on() or hasattr(lift.Lifter, "nan_ops"):
        return
    insn, fingerprint = lift.Lifter.insn, recomp.tools_fingerprint

    @functools.wraps(insn)
    def exact(self, w, pc):
        text, falls = insn(self, w, pc)
        return (statement(w) or text), falls

    @functools.wraps(fingerprint)
    def marked(legacy=None):
        return f"{fingerprint(legacy)}-nan{VERSION}"
    lift.Lifter.insn, lift.Lifter.nan_ops, recomp.tools_fingerprint = exact, VERSION, marked


def main():
    """recomp.py all --generate-only, by this file: the processes it starts import the program that was started."""
    if len(sys.argv) < 3 or sys.argv[1] != "all":
        sys.exit("nan_ops.py all <exefs dir> --out <build dir> [--jobs N] [--gen-jobs N]")
    import recomp
    return recomp.build_all(sys.argv[2], recomp.arg("--out"), int(recomp.arg("--jobs", "20")), False, int(recomp.arg("--gen-jobs", "0")) or None)


if __name__ in ("__main__", "__mp_main__"):
    join()
if __name__ == "__main__":
    sys.exit(0 if main() else 1)
