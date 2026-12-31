"""The C of the game's program itself (main, subsdk0, sdk) written ahead of the build, beside the game data's steps.

    python tools/boot_c.py dump/exefs --out build --jobs 12

A first build writes main's C first, ~60 s of every processor, and it needs only the program (dump/exefs) and the standard
plugins' hook points (tools/skyline_seed): not the game data, whose steps (the update's data put together, the fighters
taken out) mostly wait for the disk. tools/build_game.py (BootC) runs this meanwhile, at a lower priority than they have.

The same functions as tools/recomp.py build_all's: the same C, with the same stamp (--generate-only's). recomp.py all then
finds each module's C up to date, or - other hook points since, this stopped half way, anything else - writes it again as
it always did. A module of its own, not a command of recomp.py, whose bytes are in every module's stamp."""
import os
import sys
import types
from concurrent.futures import ProcessPoolExecutor

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)

SIDE = ("subsdk0", "sdk")   # (main has this process, these another: what precedes the writing is one processor's work)
_mods = {}


def _look(exefs):
    """(the other process) What hook_imports reads of the side modules: {name: (build id, exports, module_graph)}."""
    import recomp as rc
    for name in SIDE:
        _mods[name] = rc.boot_module(os.path.join(exefs, name))
    return {name: (mod.build_id, mod.exports, rc.module_graph(name, mod)) for name, mod in _mods.items()}


def _side(exefs, out, todo, jobs, per_file, imports, stamp):
    """(the other process) The side modules' C; what it said but its progress lines."""
    import contextlib
    import io
    text = io.StringIO()
    with contextlib.redirect_stdout(text):
        for name in todo:
            _write(name, _mods[name], exefs, out, jobs, per_file, imports, stamp)
    return [line for line in text.getvalue().splitlines() if line and not line.lstrip().startswith("[")]


def _write(name, mod, exefs, out, jobs, per_file, imports, stamp):
    import modcache
    import recomp as rc
    path, target = os.path.join(exefs, name), os.path.join(out, name)
    rc.build(path, target, jobs, per_file, imports, mod)
    rc.module_image(path, mod)
    modcache.write_stamp(target, mod.build_id, rc.MODULES[name], name, stamp[name])


def compiler_there(coming):
    """tools/occ_opt.c needs the compiler, which a first install may still be downloading (coming: a pipe tools/build_game.py
    writes "ready" to; closed without it, the download failed and the build says so). Whether to go on."""
    import occ_build
    if occ_build.mode() and os.path.exists(occ_build.BLOCKED):
        return False   # (our compiler was blocked at the last build: the build itself tries it again, and says how it went)
    if coming and occ_build.mode():
        if coming.readline().strip() != b"ready":
            return False
        import importlib

        import cc
        importlib.reload(cc)   # (it chose its compiler when imported)
    occ_build.prepare()
    return True


def write(exefs, out, jobs, per_file=40000, coming=None):
    """Each boot module's C. Returns the names of those written (the others were up to date), or None: no compiler."""
    import occ_build
    import recomp as rc
    with ProcessPoolExecutor(1) as other:
        looking = other.submit(_look, exefs)
        known = rc.module_fingerprints(rc.BOOT_MODULES)
        main = rc.boot_module(os.path.join(exefs, "main"))
        graph = rc.module_graph("main", main)   # (main's build asks for the same functions and jumps: found once)
        looked = looking.result()
        ids = {"main": main.build_id, **{name: seen[0] for name, seen in looked.items()}}

        def current_now(names):   # (as recomp.build_all asks)
            clang = rc.module_fingerprints(names)
            return any(rc.c_current(os.path.join(out, name), ids[name], name, clang[name]) for name in names)
        if occ_build.stay_on_clang(rc.BOOT_MODULES, current_now, out=out):
            known = rc.module_fingerprints(rc.BOOT_MODULES)
        asked = occ_build.mode()
        stamp = {name: fps[0] for name, fps in known.items()}
        todo = [name for name in rc.BOOT_MODULES if not rc.c_current(os.path.join(out, name), ids[name], name, known[name])]
        if not todo:
            return todo
        mods = {"main": main, **{name: types.SimpleNamespace(build_id=seen[0], exports=seen[1]) for name, seen in looked.items()}}
        imports = rc.kept_imports(mods, known, make=False)
        if imports is None:
            imports = rc.keep_imports(mods, known, rc.hook_imports(mods, {"main": graph, **{n: s[2] for n, s in looked.items()}}))
        if not compiler_there(coming) or occ_build.mode() != asked:   # (the stamps say what was asked)
            return None
        side = other.submit(_side, exefs, out, [n for n in todo if n in SIDE], max(1, jobs // 3), per_file, imports, stamp)
        if "main" in todo:
            _write("main", main, exefs, out, jobs, per_file, imports, stamp)
        for line in side.result():
            print(line, flush=True)
    return todo


if __name__ == "__main__":
    import skyline
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    skyline.hook_lists(skyline.Paths(skyline.ROOT))   # (what skyline.py sync puts in the lists: main's stamp names them)
    if write(sys.argv[1], skyline.arg("--out", "build"), int(skyline.arg("--jobs", "8")),
             coming=sys.stdin.buffer if "--compiler-coming" in sys.argv else None) is None:
        sys.exit("there is no compiler for it")
