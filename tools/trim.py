#!/usr/bin/env python3
"""Give back the disk a finished Windows build no longer needs.

Usage:
  trim.py [--tree <dir>] [--dry] <what>...      what: c, nsp, map, img, or all

  c     the game's generated C (build\\<module>\\g*.c, about 6 GB): each module's is removed once every object of
        it is compiled and recorded (tools/objcache.py keeps each source's digest, so the objects stay current and
        a runtime-only update still only links). A later build that has to compile from it (another compiler, flag
        or runtime header; a changed lifter writes it again anyway) writes that module's C again first
        (tools/recomp.py c_needed): the price is the time to write it, minutes, on those updates only. A file the
        compile ladder compiled another way keeps its C (its key is made from the C: tools/ladder.py). Who calls whom
        in each file is written down first (tools/copied.py): a plugin's hook may ask later.
  nsp   the plain copy of a compressed package (dump\\nsz\\*.nsp, about 4 GB with a .nsz update): only read while
        the game's files are set up, so removed once they are (the program, data and DLC all in place). Setting
        the folder up again from the game's files makes it again (a minute or two). Not the copy the game's data is
        read from (the game itself given as an .nsz, with SSBU_DATA_IN_PLACE=1: romfs.crypt names it): that one stays.
        Nor one whose .nsz is not in the player's game folder any more, or a package someone put there: it may be the
        last copy there is.
  map   build\\ssbu.map (0.8 GB; Linux: build-linux/ssbu.map, 43 MB): only the profiler reads it. SSBU_LINK_MAP=0 stops the
        link writing a new one.
  img   build\\image-*.img (0.3 GB): each module's image as the C generator's workers read it (tools/recomp.py
        image_file), written again whenever the C is written; without them that build unpacks the modules itself.

Linux and macOS: nsp, map and img (OFF_WINDOWS); the C stays (c looks for Windows' .obj files).

The build does c and img itself on the way, module by module (tools/tidy.py): what is left of them goes here.
Nothing of the game's data, the objects or the program is touched. tools/build_game.py runs this after a build
that worked when SSBU_TRIM names what (SSBU_TRIM=c,nsp,map,img); without it nothing is removed, as before."""
import os
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
sys.path.insert(0, HERE)
import copied   # noqa: E402
import objcache   # noqa: E402

WHAT = ("c", "nsp", "map", "img")
OFF_WINDOWS = ("nsp", "map", "img")   # (what tools/build_game.py trims after a Linux or macOS build)


def module_folders(build):
    """The module build folders of a Windows build folder: build\\<module> and build\\nro\\<module>, each
    with a manifest (tools/recomp.py)."""
    out = []
    for base in (build, os.path.join(build, "nro")):
        if os.path.isdir(base):
            out += [os.path.join(base, n) for n in sorted(os.listdir(base))
                    if os.path.isfile(os.path.join(base, n, "manifest.tsv"))]
    return out


def trim_c(folder, dry=False):
    """Remove a module folder's generated C that is compiled and recorded: (bytes freed, files removed, why
    not when it is left whole). The record gets every source's digest first, and is read back before
    anything goes."""
    if not os.path.isfile(os.path.join(folder, "module.txt")):
        return 0, 0, "not compiled to the end (no module.txt)"
    with open(os.path.join(folder, "manifest.tsv")) as f:
        names = [line.split("\t")[0] for line in f.read().splitlines() if line.strip()]
    record = objcache.Record(folder, scan=(objcache.HOOK_SLOTS,), log=lambda _m: None)
    go = []
    for name in names:
        src = os.path.join(folder, name)
        obj = src[:-2] + ".obj"
        if not os.path.isfile(src):
            continue   # (removed by an earlier run)
        entry = record.recorded(obj)
        if not os.path.isfile(obj) or not entry:
            return 0, 0, f"{name} has no recorded object"
        if entry.get("ladder"):
            continue   # (compiled another way: its key is made from its C, which stays)
        record.source(src)
        go.append(src)
    if not go:
        return 0, 0, None
    freed = sum(os.path.getsize(p) for p in go)
    if dry:
        return freed, len(go), None
    try:
        copied.write(folder, names)
    except (OSError, ValueError) as e:
        return 0, 0, f"the list of its calls could not be written ({e})"
    record.recent.clear()   # (their digests are kept, however new the files: they are not written again)
    record.keep_all()
    record.save()
    marker = os.path.join(folder, objcache.TRIMMED)
    with open(marker, "w", newline="\n") as f:
        f.write("this module's generated C was removed after it compiled (tools/trim.py); "
                "a build that needs it writes it again\n")
    back = objcache.Record(folder, scan=(objcache.HOOK_SLOTS,), log=lambda _m: None)
    try:
        for src in go:
            back.sources[back.place(os.path.abspath(src))][2]
    except (KeyError, IndexError, TypeError):
        os.remove(marker)
        return 0, 0, "the record did not keep the sources' digests"
    for src in go:
        os.remove(src)
    return freed, len(go), None


def on_disk(path):
    try:
        if sys.platform == "linux":
            return os.stat(path).st_blocks * 512   # (a split copy's hole takes nothing)
        import compact
        return compact.allocated(path)
    except Exception:
        return os.path.getsize(path)


def data_files(tree):
    """What the game's data is described with (tools/nca.py, tools/update.py), as one lowercase text: a file it names is
    one the game reads."""
    out = []
    for n in ("romfs.cfg", "romfs.crypt", "romfs.layers", "romfs_base.cfg"):
        try:
            with open(os.path.join(tree, "dump", "modules", n), encoding="utf-8", errors="replace") as f:
                out.append(f.read())
        except OSError:
            pass
    return "\n".join(out).replace("/", "\\").lower()


def packages(tree):
    """The compressed packages that are there and can be read now, as {name of its plain copy, lowercase: {"size time" of
    each}}: in the folder the game was set up from (dump\\build_folders.txt) and one level of folders in it, where
    tools/gamefiles.py list_ncas takes them from."""
    import nsz
    found, game = {}, ""
    try:
        with open(os.path.join(tree, "dump", "build_folders.txt"), encoding="utf-8") as f:
            for line in f:
                if line.startswith("game="):
                    game = line[5:].strip()
    except (OSError, ValueError):
        return found
    if not os.path.isabs(game):
        return found

    def visit(folder, level):
        try:
            names = os.listdir(folder)
        except OSError:
            return
        for n in names:
            p = os.path.join(folder, n)
            if n.lower().endswith(".nsz"):
                try:
                    with open(p, "rb") as f:
                        if f.read(4) == b"PFS0":
                            found.setdefault(n[:-4].lower() + ".nsp", set()).add(nsz.stamp_of(p))
                except OSError:   # (there, but not to be read: as if it were gone)
                    pass
            elif level and os.path.isdir(p):
                visit(p, level - 1)
    visit(game, 1)
    return found


def made_from_one(copy, there):
    """Whether a plain copy can be made again: the .nsz it was made from (its size and time, in <copy>.src) is among `there`."""
    try:
        with open(copy + ".src", encoding="utf-8") as f:
            said = f.read().split()
    except (OSError, ValueError):   # (none: not made by tools/nsz.py, or not to its end)
        return False
    return " ".join(said[:2]) in there.get(os.path.basename(copy).lower(), ())


def trim_nsp(tree, dry=False):
    """dump\\nsz's plain copies, once the game's files are all set up (build_game.py --check-ready), but those the game's
    data is read from and those that cannot be made again (packages: never what may be a player's last copy)."""
    cache = os.path.join(tree, "dump", "nsz")
    if not os.path.isdir(cache):
        return 0, 0, None
    ready = subprocess.run([sys.executable, os.path.join(tree, "tools", "build_game.py"), "--check-ready"],
                           cwd=tree, capture_output=True).returncode == 0
    if not ready:
        return 0, 0, "the game's files are not all set up yet"
    freed = count = 0
    data, there = data_files(tree), packages(tree)
    copies = [n for n in os.listdir(cache) if n.lower().endswith(".nsp")]
    read = {n.lower() for n in copies if "\\nsz\\" + n.lower() in data}
    last = {n.lower() for n in copies if n.lower() not in read and not made_from_one(os.path.join(cache, n), there)}
    for n in os.listdir(cache):
        p = os.path.join(cache, n)
        if any(n.lower().startswith(r) for r in read | last):
            continue
        if os.path.isfile(p) and n.lower().endswith((".nsp", ".nsp.src", ".nsp.partial", ".nsp.split", ".nsp.body", ".nsp.tail")):
            freed += on_disk(p)   # (a split copy has a hole: tools/nsz.py)
            count += 1
            if not dry:
                os.remove(p)
    if last and not count:
        return 0, 0, "the .nsz it was made from is not in your game folder any more, so it may be the last copy: " + ", ".join(sorted(last))
    return freed, count, None


def trim_map(tree, dry=False):
    freed = count = 0
    for n in ("build/ssbu.map", "build/ssbu_game.map", "build-linux/ssbu.map"):
        p = os.path.join(tree, *n.split("/"))
        if os.path.isfile(p):
            freed += os.path.getsize(p)
            count += 1
            if not dry:
                os.remove(p)
    return freed, count, None


def trim_img(tree, dry=False):
    freed = count = 0
    build = os.path.join(tree, "build")
    for n in (os.listdir(build) if os.path.isdir(build) else []):
        p = os.path.join(build, n)
        if n.startswith("image-") and n.endswith(".img") and os.path.isfile(p):
            freed += os.path.getsize(p)
            count += 1
            if not dry:
                os.remove(p)
    return freed, count, None


def trim(tree, what, dry=False, log=print):
    """Trim `what` (names of WHAT) of a tree; the bytes freed."""
    total = 0
    would = "would be " if dry else ""
    if "c" in what:
        freed = files = 0
        for folder in module_folders(os.path.join(tree, "build")):
            b, n, why = trim_c(folder, dry)
            freed, files = freed + b, files + n
            if why:
                log(f"  {os.path.relpath(folder, tree)}: its C stays ({why})")
        log(f"  generated C: {files:,} files, {freed / 2**30:.2f} GB {would}freed")
        total += freed
    for name, fn, label in (("nsp", trim_nsp, "plain copies of compressed packages"), ("map", trim_map, "the program's map"),
                            ("img", trim_img, "the C generator's module images")):
        if name in what:
            b, n, why = fn(tree, dry)
            log(f"  {label}: " + (f"left ({why})" if why else f"{n} files, {b / 2**30:.2f} GB {would}freed"))
            total += b
    return total


def main():
    args = sys.argv[1:]
    tree = ROOT
    if "--tree" in args:
        k = args.index("--tree")
        tree = os.path.abspath(args[k + 1])
        del args[k:k + 2]
    dry = "--dry" in args
    what = {w for a in args if not a.startswith("--") for w in a.replace(",", " ").split()}
    if "all" in what:
        what = set(WHAT)
    if not what or what - set(WHAT):
        print(__doc__)
        return 1
    total = trim(tree, what, dry)
    print(f"{total / 2**30:.2f} GB {'would be ' if dry else ''}freed in {tree}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
