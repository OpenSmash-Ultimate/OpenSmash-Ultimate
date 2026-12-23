"""The macOS build's C generator: tools/recomp.py, with our own compiler for Apple silicon (tools/mac/occ_arm.py) in the place
Windows' has there (tools/occ_build.py), clang's part with the guest's own arithmetic (tools/mac/nan_ops.py), and the disk given back as it goes
(tools/tidy.py).

  gen_mac.py all    <exefs dir> --out <build dir> [--jobs N]          as recomp.py all --generate-only
  gen_mac.py build  <main|sdk|subsdk0|*.nro> --out <dir> [--jobs N]   as recomp.py build
  (--tree <dir>, --gen-jobs N: recomp.py's)

It is a file of its own so that nothing of the shared generator changes: its sources are fingerprinted (tools/modcache.py), and
an edit there would have every Windows and Linux install write the whole game's C again.

Which functions go where: ours takes all it can of the modules tools/coverage's lists hold, the ones that take a fight's time too
(measured in fights, where this compiler's code costs the processor what clang -O2's does: docs/MACOS.md); clang -O2 has what is
left, and whole a module the lists do not hold or whose file is another. Ours are objects beside the module's C (g####_occ.obj,
listed in occ.tsv), which build_mac.py links.

SSBU_OCC: unset or 1: that. split: Windows' split (tools/occ_build.py), clang having the lists' hot and untested functions. 0: off,
clang makes everything. all: every function ours can take, of any module (for the tests). Unset, a
build folder that clang made whole stays so while its C is current. Apple silicon only; elsewhere it is off.

This file patches occ_build when it is imported, not only when it is run: the generator's worker processes import it too."""
import functools
import hashlib
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
TOOLS = os.path.dirname(HERE)
sys.path[:0] = [p for p in (HERE, TOOLS) if p not in sys.path]
import occ_arm  # noqa: E402
import nan_ops  # noqa: E402
import occ_build  # noqa: E402

VAR = "SSBU_OCC_MAC"   # (SSBU_OCC as this was started with: recomp.py's build_all sets that one to 0 for the C alone)
STORE = "SSBU_OCC_MAC_STORE"   # (generate_all's word to its processes: the objects are stored compressed)
UNTESTED = os.path.join(TOOLS, "coverage", "13.0.5_untested_macos.txt")   # (functions with a way through this compiler no test has been over)
chosen_there = occ_build.chosen


def mode(env=None):
    """"" (off), "hot" (all but the hot functions) or "all"."""
    env = env or os.environ
    text = (env.get(VAR) or env.get("SSBU_OCC", "")).strip().lower() or "1"
    if text == "0" or not occ_arm.supported():
        return ""
    return "all" if text == "all" else "hot"


def split(env=None):
    """Whether clang keeps the lists' functions, as on Windows (SSBU_OCC=split)."""
    env = env or os.environ
    return (env.get(VAR) or env.get("SSBU_OCC", "")).strip().lower() == "split"


def stay_on_clang(names, current, log=print, out=None):
    """occ_build.stay_on_clang for this compiler's switch: a folder whose C clang was given whole stays so while it is current."""
    if not mode() or os.environ.get("SSBU_OCC_MAC_TOLD") or (out and occ_build.made_in(out)):
        return False
    names = [n for n in names if occ_build.fingerprint_tag(n)]
    was, os.environ[VAR] = os.environ.get(VAR, ""), "0"
    if names and current(names):
        log("  this folder's program was compiled by clang alone and stays so (SSBU_OCC=1: again with our own compiler)")
        return True
    os.environ[VAR] = was
    return False


def prepare(log=print):
    """The compiler itself compiled, once, before the generator's processes start. When that fails, clang makes everything."""
    if not mode():
        return
    try:
        occ_arm.dll()
    except (OSError, RuntimeError, AttributeError) as e:
        log("  OpenSmash's own fast compiler could not run on this Mac, so this build uses the slower one and takes longer")
        log(f"  (the reason: {(str(e).splitlines() or [type(e).__name__])[0]})")
        os.environ[VAR] = "0"


def store(path):
    """The object just made stored compressed ("Save disk space") by the process that made it: they are a gigabyte in all, and
    left to tidy's one thread the build waited for it at the end. What fails here tidy does later."""
    if not os.environ.get(STORE):
        return
    import compact
    try:
        if os.path.getsize(path) >= compact.MIN_SIZE:
            compact.compress([path], os.environ.get("SSBU_COMPACT_ALGO", "").strip().lower() or compact.DEFAULT_ALGO)
    except (OSError, RuntimeError, ValueError):
        pass


def emit(lifter, funcs, defined, path):
    """occ_build.emit: the object of funcs. No helper functions: what this compiler has no form for is left to clang."""
    import occ
    left = {a: why for a, z in funcs for why in [occ.eligible(lifter, a, z, plugins=True)] if why}
    some = [f for f in funcs if f[0] not in left]
    if not some:
        return [], left, {}, {"insns": 0, "traps": 0, "callees": set()}
    done, more, missing, stats = occ_arm.Module(lifter, some, defined).compile(path)
    store(path)
    left.update(more)
    return done, left, {}, {**stats, "callees": missing}


def chosen(name, path, funcs, log=print, env=None):
    """occ_build.chosen, with the lists' functions too (but for split), less what this compiler's own list names."""
    import coldcode
    ours = chosen_there(name, path, funcs, log, env)
    if ours and not split(env):   # (none: a module that stays on clang whole)
        ours = {a for a, _size in funcs}
    e = coldcode._load(UNTESTED).get(name) if ours and mode(env) == "hot" else None
    return ours - e[2] if e else ours


@functools.lru_cache(maxsize=None)
def tools_digest():
    """What our code depends on: the compiler, its list, and the runtime headers whose layout it writes into code."""
    import objcache
    h = hashlib.sha256(occ_arm.digest().encode() + b"\nsplit" * split())
    if os.path.exists(UNTESTED):
        with open(UNTESTED, "rb") as f:
            h.update(f.read().replace(b"\r\n", b"\n"))
    h.update(objcache.digest_files(objcache.header_files(os.path.join(os.path.dirname(TOOLS), "runtime"), "recomp.h")).encode())
    return h.hexdigest()[:16]


def join():
    occ_build.mode, occ_build.tier, occ_build.prepare, occ_build.emit = mode, lambda env=None: 2, prepare, emit
    occ_build.stay_on_clang, occ_build.chosen, occ_build._tools_digest = stay_on_clang, chosen, tools_digest
    occ_build._compiler_listed = lambda: True   # (the list of Windows' compiler stays on clang here too, whichever it was made with)
    occ_build.helper_files = lambda tag, helpers: []


join()
nan_ops.join()   # (the C clang gets: NaNs as Windows')


def generate_all(rc, exefs, out, jobs, gen_jobs):
    """recomp.build_all, the C only; the disk it no longer needs is given back: the modules' images, and the C and our
    objects stored compressed ("Save disk space")."""
    import tidy
    clean, from_env, stamp, order = None, tidy.from_env, rc.modcache.write_stamp, rc.gen_order

    def scripts_first(paths, plugins=()):
        """The scripts' modules are handed to their processes first, not after main, sdk and subsdk0: what precedes the writing
        of those is one processor's work, which the others need not wait for. (Ours only: clang's C takes more memory to write.)"""
        items = order(paths, plugins)
        if not mode() or gen_jobs and gen_jobs < 4:
            return items
        return sorted(items, key=lambda kv: os.path.dirname(os.path.abspath(kv[1])) != os.path.abspath(rc.NRO_DIR))

    def mine(tree, log=print):   # (build_all asks for none when it does not compile)
        nonlocal clean
        clean = from_env(tree or rc.ROOT, log)
        if clean.objects and mode():
            try:
                import compact
                compact.mac_tool()   # (made here, once, before the processes that use it)
                os.environ[STORE] = "1"
            except (OSError, RuntimeError):
                pass
        return clean

    def stamped(target, *a, **k):   # (a module is written: with our own compiler build_all hands no C over)
        stamp(target, *a, **k)
        if clean and clean.objects and mode():
            clean._do(clean._store, [os.path.join(target, n) for n in os.listdir(target) if n.startswith("g") and n.endswith((".c", occ_build.SUFFIX))])
    tidy.from_env, rc.modcache.write_stamp, rc.gen_order = mine, stamped, scripts_first
    try:
        return rc.build_all(exefs, out, jobs, False, gen_jobs)
    finally:
        tidy.from_env, rc.modcache.write_stamp, rc.gen_order = from_env, stamp, order
        if clean:
            clean.all_written()
            clean.finish()


def main():
    if len(sys.argv) < 3 or sys.argv[1] not in ("all", "build"):
        sys.exit(__doc__)
    told = os.environ.get("SSBU_OCC", "").strip()
    os.environ[VAR] = told or "1"
    os.environ.pop("SSBU_OCC_MAC_TOLD", None)
    if told:
        os.environ["SSBU_OCC_MAC_TOLD"] = "1"
    import recomp as rc
    cmd, what, jobs = sys.argv[1], sys.argv[2], int(rc.arg("--jobs", "20"))
    if cmd == "all":
        return generate_all(rc, what, rc.arg("--out"), jobs, int(rc.arg("--gen-jobs", "0")) or None)
    # (recomp.py's own `build`, which has no function to call)
    imports = None
    prepare()
    if any(kind in rc.EXACT_CALLEES for kind, _a in rc.hook_list()):
        exefs = rc.arg("--exefs", os.path.join(rc.ROOT, "dump", "exefs"))
        if not all(os.path.isfile(os.path.join(exefs, n)) for n in ("main", "subsdk0", "sdk")):
            sys.exit(f"tools/hooks.txt has exact-callees, and finding the import stubs bound to them needs main, subsdk0 and sdk: "
                     f"not all in {exefs} (--exefs <dir>)")
        imports = rc.hook_imports({n: rc.Module(os.path.join(exefs, n)) for n in ("main", "subsdk0", "sdk")})
    rc.build(what, rc.arg("--out"), jobs, int(rc.arg("--per-file", "40000")), imports)
    return True


if __name__ == "__main__":
    sys.exit(0 if main() else 1)
