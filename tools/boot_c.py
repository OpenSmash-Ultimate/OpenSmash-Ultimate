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

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)


def write(exefs, out, jobs, per_file=40000):
    """Each boot module's C, main's first. Returns the names of those written (the others were up to date)."""
    import modcache
    import recomp as rc
    from nso import Module
    paths = {name: os.path.join(exefs, name) for name in rc.BOOT_MODULES}
    mods = {name: Module(path) for name, path in paths.items()}
    known = rc.module_fingerprints(mods)
    ids = {name: mod.build_id for name, mod in mods.items()}
    todo = [name for name in paths if not rc.c_current(os.path.join(out, name), ids[name], name, known[name])]
    imports = rc.hook_imports(mods) if todo else {}
    del mods
    for name in todo:
        target = os.path.join(out, name)
        image = os.path.join(rc.ROOT, "dump", "modules", name + ".reloc.bin")
        if not os.path.exists(image) or os.path.getmtime(image) < os.path.getmtime(paths[name]):
            rc.image(paths[name], image)
        rc.build(paths[name], target, jobs, per_file, imports)
        modcache.write_stamp(target, ids[name], rc.MODULES[name], name, known[name][0])
    return todo


if __name__ == "__main__":
    import skyline
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    skyline.hook_lists(skyline.Paths(skyline.ROOT))   # (what skyline.py sync puts in the lists: main's stamp names them)
    write(sys.argv[1], skyline.arg("--out", "build"), int(skyline.arg("--jobs", "8")))
