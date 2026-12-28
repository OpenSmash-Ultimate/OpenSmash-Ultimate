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
import contextlib
import errno
import functools
import hashlib
import os
import pickle
import sys
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
TOOLS = os.path.dirname(HERE)
sys.path[:0] = [p for p in (HERE, TOOLS) if p not in sys.path]
import occ_arm  # noqa: E402
import lift  # noqa: E402
import nan_ops  # noqa: E402
import occ_build  # noqa: E402

VAR = "SSBU_OCC_MAC"   # (SSBU_OCC as this was started with: recomp.py's build_all sets that one to 0 for the C alone)
STORE = "SSBU_OCC_MAC_STORE"   # (generate_all's word to its processes: the objects are stored compressed)
UNTESTED = os.path.join(TOOLS, "coverage", "13.0.5_untested_macos.txt")   # (functions with a way through this compiler no test has been over)
WINDOWS_LIST = os.path.join(TOOLS, "coverage", "13.0.5_untested_macos_split.txt")   # (Windows' list as it was on 24/12/2026, for split: its newer ones say nothing about this compiler)
chosen_there, tail_calls_there = occ_build.chosen, lift.tail_calls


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
    leave_first(sys.modules.get("recomp") or sys.modules["__main__"])
    ours = chosen_there(name, path, funcs, log, env)
    if ours and not split(env):   # (none: a module that stays on clang whole)
        ours = {a for a, _size in funcs}
    e = coldcode._load(UNTESTED).get(name) if ours and mode(env) == "hot" else None
    return ours - e[2] if e else ours


@functools.lru_cache(maxsize=None)
def tools_digest():
    """What our code depends on: the compiler, its list, and the runtime headers whose layout it writes into code."""
    import objcache
    marks = os.environ.get("SSBU_STORE_MARKS", "1").strip() != "0"
    mk_kind = os.environ.get("SSBU_MARK_STORE", "").strip().encode() if marks else b""
    h = hashlib.sha256(occ_arm.digest().encode() + b"\nsplit" * split() + b"\nmarks" * marks + (b"\nmk=" + mk_kind if mk_kind else b""))
    if os.path.exists(UNTESTED):
        with open(UNTESTED, "rb") as f:
            h.update(f.read().replace(b"\r\n", b"\n"))
    h.update(objcache.digest_files(objcache.header_files(os.path.join(os.path.dirname(TOOLS), "runtime"), "recomp.h")).encode())
    return h.hexdigest()[:16]


def tail_calls(image, funcs, entries):
    """lift.tail_calls, by our compiler's library when it is in use."""
    if mode():
        try:
            calls = occ_arm.tail_calls(image, funcs, entries)
        except (OSError, RuntimeError, AttributeError):
            calls = None
        if calls is not None:
            return calls
    return tail_calls_there(image, funcs, entries)


def join():
    lift.tail_calls = tail_calls
    occ_build.mode, occ_build.tier, occ_build.prepare, occ_build.emit = mode, lambda env=None: 2, prepare, emit
    occ_build.stay_on_clang, occ_build.chosen, occ_build._tools_digest = stay_on_clang, chosen, tools_digest
    occ_build.untested_list = lambda: WINDOWS_LIST
    occ_build._compiler_listed = lambda: True   # (the list of Windows' compiler stays on clang here too, whichever it was made with)
    occ_build.helper_files = lambda tag, helpers: []


join()
nan_ops.join()   # (the C clang gets: NaNs as Windows')


def leave_first(rc):
    """recomp.build in one process closes the module's image when it is done: our compiler, which reads that very one, leaves it first."""
    here = getattr(rc, "_Here", None)
    if here and not hasattr(here, "left_first"):
        close = here.__exit__

        def leave(self, *exc):
            occ_arm.Shared.forget()
            return close(self, *exc)
        here.__exit__, here.left_first = leave, True


def read_once(rc):
    """The runtime's sources read once a process for the names and the wraps they hold, not again for each of 100 modules."""
    for name in ("hle_names", "runtime_wraps"):
        f = getattr(rc, name)
        if not hasattr(f, "cache_info"):
            setattr(rc, name, functools.cache(f))


def one_of_many(args):
    """(a process of build_all's own pool) recomp._generate"""
    import recomp as rc
    read_once(rc)
    return rc._generate(args)


def begin(init, path):
    """(a process of pool's) init, with what the file holds"""
    with open(path, "rb") as f:
        args = pickle.load(f)
    import recomp as rc
    read_once(rc)
    init(*args)


@contextlib.contextmanager
def pool(jobs, init, args):
    """multiprocessing.Pool, with what its processes are given in a file. macOS starts each as a new Python, handed its
    arguments through a pipe: main's (every function's address) do not fit one, so each start waited for that process to read
    them, one after the other, and ten took 1.3 seconds."""
    import multiprocessing
    with tempfile.TemporaryDirectory(prefix="opensmash-gen-") as folder:
        path = os.path.join(folder, "args")
        with open(path, "wb") as f:
            pickle.dump(args, f, pickle.HIGHEST_PROTOCOL)
        with multiprocessing.Pool(jobs, begin, (init, path)) as p:
            yield p


def one_module(nso, target, per_file, imports):
    """(a process of its own) recomp.build for a module, by this process alone; what it printed but its progress lines."""
    import io
    import recomp as rc
    read_once(rc)
    text = io.StringIO()
    with contextlib.redirect_stdout(text):
        rc.build(nso, target, 1, per_file, imports, rc.Module(nso))
    return "".join(line + "\n" for line in text.getvalue().splitlines() if line and not line.lstrip().startswith("["))


def generate_all(rc, exefs, out, jobs, gen_jobs):
    """recomp.build_all, the C only; the disk it no longer needs is given back: the modules' images, and the C and our
    objects stored compressed ("Save disk space")."""
    import tidy
    clean, from_env, stamp, order, build = None, tidy.from_env, rc.modcache.write_stamp, rc.gen_order, rc.build
    beside, others = {}, None   # (subsdk0 and sdk, written while main is)

    def scripts_first(paths, plugins=()):
        """The scripts' modules are handed to their processes first, not after main, sdk and subsdk0: what precedes the writing
        of those is one processor's work, which the others need not wait for. (Ours only: clang's C takes more memory to write.)"""
        items = order(paths, plugins)
        if not mode() or gen_jobs and gen_jobs < 4:
            return items
        return sorted(items, key=lambda kv: os.path.dirname(os.path.abspath(kv[1])) != os.path.abspath(rc.NRO_DIR))

    def together(nso, target, workers, per_file, imports=None, mod=None):
        """recomp.build. With main, in a folder with nothing in it, subsdk0 and sdk are begun too, by a process each: they
        waited for main, and each for workers of its own."""
        nonlocal others
        name = os.path.basename(nso)
        if name == "main" and mode() and workers >= 4:
            from concurrent.futures import ProcessPoolExecutor
            some = [n for n in ("sdk", "subsdk0") if not rc.modcache.build_info(os.path.join(out, n))]
            if some:
                others = ProcessPoolExecutor(len(some))
                beside.update((n, others.submit(one_module, os.path.join(os.path.dirname(nso), n), os.path.join(out, n), per_file, imports))
                              for n in some)
        if name in beside:
            sys.stdout.write(beside.pop(name).result())
        else:
            build(nso, target, workers, per_file, imports, mod)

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
            some = (occ_build.suffix(),) if clean.c else (occ_build.suffix(), ".c")   # (the little C left is gone once it is compiled)
            clean._do(clean._store, [os.path.join(target, n) for n in os.listdir(target) if n.startswith("g") and n.endswith(some)])
    tidy.from_env, rc.modcache.write_stamp, rc.gen_order, rc.build = mine, stamped, scripts_first, together
    there = rc._generate, rc.Pool, rc.hle_names, rc.runtime_wraps
    rc._generate, rc.Pool = one_of_many, pool
    read_once(rc)
    try:
        return rc.build_all(exefs, out, jobs, False, gen_jobs)
    finally:
        tidy.from_env, rc.modcache.write_stamp, rc.gen_order, rc.build = from_env, stamp, order, build
        rc._generate, rc.Pool, rc.hle_names, rc.runtime_wraps = there
        if others:
            others.shutdown(wait=True, cancel_futures=True)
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
    rc.Pool = pool
    if any(kind in rc.EXACT_CALLEES for kind, _a in rc.hook_list()):
        exefs = rc.arg("--exefs", os.path.join(rc.ROOT, "dump", "exefs"))
        if not all(os.path.isfile(os.path.join(exefs, n)) for n in ("main", "subsdk0", "sdk")):
            sys.exit(f"tools/hooks.txt has exact-callees, and finding the import stubs bound to them needs main, subsdk0 and sdk: "
                     f"not all in {exefs} (--exefs <dir>)")
        imports = rc.hook_imports({n: rc.Module(os.path.join(exefs, n)) for n in ("main", "subsdk0", "sdk")})
    rc.build(what, rc.arg("--out"), jobs, int(rc.arg("--per-file", "40000")), imports)
    return True


if __name__ == "__main__":
    try:
        sys.exit(0 if main() else 1)
    except OSError as e:
        if e.errno != errno.ENOSPC:
            raise
        import disk_room
        print(e)
        sys.exit(disk_room.EXIT)   # (said by build_game.py: what this step takes away as it ends leaves room again)
