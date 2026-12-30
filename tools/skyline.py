#!/usr/bin/env python3
"""Skyline plugins: the code moveset and new-character mods ship (plugin.nro), made part of the
game (docs/SKYLINE.md).

Usage:
  skyline.py sync  [--tree <dir>] [--jobs N]    the turned-on mods' plugins: recompiled, listed to load
  skyline.py build [--tree <dir>] [--jobs N]    translate each mod plugin once; link the game only when it must
  skyline.py status [--tree <dir>]              what is listed, and whether the game has it built in
  skyline.py probe [--tree <dir>]               start the game once for the plugins' select-screen entries; apply the mods again if they changed
  skyline.py uptodate [--tree <dir>]            exit 0 when the game needs no build (the installer skips it), else 1, saying why

sync (tools/mods.py apply runs it): each turned-on mod's plugin goes into dump/nro/ (named and
placed by tools/recomp.py, as a game NRO the runtime harvested would be), its C is generated
(build/nro/<name>/) when it is new, and dump/skyline/plugins.txt lists the plugins to load, in
the mods' order. The plugins the runtime provides itself (Smashline 2, lib_paramconfig,
ARCropolis, nro_hook, the CSK Collection) are left out wherever a mod ships them. A plugin that
is listed but not compiled into the game yet is left out at start-up (the log says so): build
compiles it - the runtime and the plugins only, a minute or two, not the whole game.

Hooks: plugins hook game functions with Skyline's A64HookFunction; the runtime does that
through the dispatch tables, which reach every indirect call. A function the game calls
directly as well needs it built in: the runtime lists every hook target it is asked for in
dump/skyline/hooks.txt, and the targets the generated C calls directly are made hookable
(tools/recomp.py HOOKABLE) by the next build, which regenerates the C of the modules they are in
(that takes long for main: tens of minutes)."""
import contextlib
import filecmp
import functools
import hashlib
import json
import os
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import threading
import time

HERE = os.path.dirname(os.path.abspath(__file__))
RECOMPILER = ("recomp.py", "lift.py", "lift_simd.py", "regcache.py", "plugin_eh.py", "eh.py")   # (what makes a plugin's C)
sys.path.insert(0, HERE)
ROOT = os.path.dirname(HERE)

import bigdir  # noqa: E402
import copied  # noqa: E402
import marks  # noqa: E402
import progress  # noqa: E402  (a neighbour: after HERE is on sys.path, for python -P)

# Game functions runtime/hle_skyline.c hooks itself that the game also calls directly (the CSK
# Collection's select-screen redirect: the fighter set-up and the portrait paths)
NATIVE_HOOKS = ("main 66dcf0", "main 3238a70", "main 64b730", "main 6079d0",
                # get_param_int / int64 / float (lib_paramconfig; native toml path in hle_paramconfig.c)
                "main 4e53a0", "main 4e53b0", "main 4e53e0") + tuple(   # (+ Smashline's cloned-weapon swaps, inline)
    f"main {o:x} inline" for o in (0x33b6bd8, 0x33ad528, 0x33af3e8, 0x33ae488, 0x33ac5f0, 0x17e0a0c, 0x33ad42c, 0x33af2ec,
                                   0x33ae38c, 0x33ac504, 0x17e094c, 0x33b6de0, 0x33b6fa0, 0x33b72c4, 0x33ad43c, 0x33af2fc,
                                   0x33ae39c, 0x33ac514))
# (provided natively by runtime/hle_skyline.c, or linked into the plugins that use them)
NATIVE = {"libsmashline_plugin.nro", "libsmashline_hook.nro", "libparam_config.nro", "libarcropolis.nro",
          "libnro_hook.nro", "libthe_csk_collection.nro", "libskyline.nro"}


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


class Paths:
    def __init__(self, tree):
        self.tree = os.path.abspath(tree)
        self.nro = os.path.join(self.tree, "dump", "nro")
        self.modules = os.path.join(self.tree, "dump", "modules")
        self.skyline = os.path.join(self.tree, "dump", "skyline")
        self.list = os.path.join(self.skyline, "plugins.txt")
        self.record = os.path.join(self.skyline, "plugins.json")   # build id -> module name, mod, source
        self.hooks = os.path.join(self.skyline, "hooks.txt")
        self.build = os.path.join(self.tree, "build", "nro")


def load_record(p):
    try:
        with open(p.record, encoding="utf-8") as f:
            return json.load(f)
    except (OSError, ValueError):
        return {}


STANDARD = ("skyline", "plugins")   # (<tree>/skyline/plugins: the community plugins OpenSmash ships, run as they are)


def standard(tree):
    """[(label, plugin file)] of the standard plugins (<tree>/skyline/plugins/*.nro), by name. HDR only (tools/hdr.py
    set_only): only the ones it lists - the others stay built into the game, not loaded."""
    folder = os.path.join(tree, *STANDARD)
    names = sorted(n for n in os.listdir(folder) if n.lower().endswith(".nro")) if os.path.isdir(folder) else []
    try:
        with open(os.path.join(tree, "mods", "mods.json"), encoding="utf-8") as f:
            only = json.load(f).get("hdr_only")
    except (OSError, ValueError, AttributeError):
        only = None
    if isinstance(only, dict) and only.get("plugins"):
        keep = {n.lower() for n in only["plugins"]}
        names = [n for n in names if n.lower() in keep]
    return [("(standard) " + n, os.path.join(folder, n)) for n in names]


def turned_on(tree):
    """[(mod name, plugin file)]: the standard plugins, then the turned-on mods' in their order. A
    mod's own copy of a standard plugin (or of one the runtime provides) is left out."""
    import mods
    t = mods.Tree(tree)
    state = t.load()
    out = standard(tree)
    have = {os.path.basename(f).lower() for _n, f in out}
    for name in mods.seen(t, state):   # (and HDR's, once installed: ARCropolis runs its plugin in HDR's workspace)
        for rel in mods.plugins(os.path.join(t.mods, name)):
            if os.path.basename(rel).lower() in NATIVE | have:
                continue
            out.append((name, os.path.join(t.mods, name, rel)))
    return out


def recomp(p, *args):
    cmd = [sys.executable, os.path.join(HERE, "recomp.py"), *args, "--tree", p.tree]
    r = subprocess.run(cmd, capture_output=True, text=True)
    if r.returncode:
        raise SystemExit(f"recomp.py {' '.join(args)} failed:\n{r.stdout[-2000:]}{r.stderr[-2000:]}")
    return r.stdout


def recomp_stream(p, log, *args):
    """recomp.py with its progress bar forwarded as it runs (a captured run only keeps the last line,
    so generating a module's C looked stuck)."""
    cmd = [sys.executable, os.path.join(HERE, "recomp.py"), *args, "--tree", p.tree]
    if run_logged(cmd, log):
        raise SystemExit(f"recomp.py {' '.join(args)} failed")


def mod_slug(mod):
    """The character a mod folder names: "(Moveset) Kratos" -> kratos."""
    words = re.findall(r"[A-Za-z0-9]+", mod)
    name = (words[-1] if words else "plugin").lower()
    return name if name[0].isalpha() else "n_" + name


def template_module(name):
    return name == "smashline_test" or name.startswith("smashline_test_")


def with_module_name(data, m, name):
    """The NRO's bytes (`data`, module `m`) with the module name `name`. Smashline identifies a plugin
    by the length-prefixed name at the start of rodata, not by the file name. Only the old name's bytes
    are written over: what follows it is the plugin's own data (MOD0 can be 50 KB further on), so a
    longer name is cut to the old one's length. Unchanged when there is no such name."""
    start = m.rodata.mem + 8
    old = struct.unpack_from("<I", data, start - 4)[0] if start <= len(data) else 0
    if not 0 < old <= 0x200 or start + old > len(data):
        return bytes(data)
    raw = name.encode("ascii", "ignore")[:old]
    if not raw:
        return bytes(data)
    blob = struct.pack("<I", len(raw)) + raw + b"\0" * (old - len(raw))
    out = bytearray(data)
    out[m.rodata.mem + 4:m.rodata.mem + 4 + len(blob)] = blob
    return bytes(out)


def write_module_name(path, name):
    """with_module_name, written into the file at `path` (a copy in dump/nro/, never a mod's own file)."""
    from nso import Module
    m = Module(path)
    with open(path, "rb") as f:
        data = with_module_name(f.read(), m, name)
    with open(path, "wb") as f:
        f.write(data)
    return Module(path).module_name()


def identity(m, prefer, p):
    """The module name a plugin's copy gets: a Skyline template leaves every moveset named
    smashline_test. Smashline then treats the second one as the first, and its character never
    reaches the select screen, so the copy is named after the character the mod folder names.
    None: the plugin keeps its own name."""
    if not prefer or not template_module(m.module_name()):
        return None
    taken = set()
    bases = os.path.join(p.nro, "bases.txt")
    if os.path.isfile(bases):
        for line in open(bases, encoding="utf-8"):
            row = line.split()
            if len(row) == 4 and row[3] != m.build_id:
                taken.add(row[0])
    # (the copy's name slot holds no more than the template's name: cut before choosing, so two long
    # names stay two names; with_module_name would otherwise cut them back to the same one)
    limit = max(1, len(m.module_name().encode("ascii", "ignore")))
    base = prefer.encode("ascii", "ignore").decode("ascii")[:limit] or prefer[:limit]
    name, n = base, 0
    while name in taken and n < limit:
        n += 1
        name = base[:limit - n] + "_" * n
    return name


def placed_bytes(source, m, name):
    """What dump/nro/ holds for the plugin at `source` (module `m`): its bytes, under `name` (identity)
    when it has one. The mod's own file is only read."""
    with open(source, "rb") as f:
        data = f.read()
    return with_module_name(data, m, name) if name else data


def place(path, data):
    """Write a plugin's copy unless it already holds these bytes (its date then stays as it is)."""
    if os.path.isfile(path):
        with open(path, "rb") as f:
            if f.read() == data:
                return
    tmp = path + ".tmp"
    with open(tmp, "wb") as f:
        f.write(data)
    os.replace(tmp, path)


def rename_template(p, build_id, current, prefer):
    """Smashline's sample project is named smashline_test, so a second moveset built from it
    would be smashline_test_ and the two would share one name. Name each after its character,
    in the file's own identity and in the record."""
    if not prefer or not template_module(current):
        return current
    bases = os.path.join(p.nro, "bases.txt")
    rows = [l.split() for l in open(bases, encoding="utf-8") if l.strip()]
    taken = {r[0] for r in rows if len(r) == 4 and r[3] != build_id}
    name = prefer
    while name in taken:
        name += "_"
    src, dst = os.path.join(p.nro, current + ".nro"), os.path.join(p.nro, name + ".nro")
    if name != current and os.path.isfile(src):
        if os.path.isfile(dst):
            os.remove(dst)
        os.replace(src, dst)
    if os.path.isfile(dst):
        write_module_name(dst, name)
    if name != current:
        for r in rows:
            if len(r) == 4 and r[3] == build_id:
                r[0] = name
        with open(bases, "w", encoding="utf-8", newline="\n") as f:
            f.writelines(" ".join(r) + "\n" for r in rows)
    return name


def retire_older(p, source, build_id, record):
    """Forget the earlier builds of the plugin at `source` (the record's entries for the same file under
    another build id): their rows of bases.txt, their copies in dump/nro/ and their record entries. Returns
    the module name the latest of them had (the new build keeps it), or None."""
    rel = os.path.relpath(source, p.tree)
    older = [(b, e["module"]) for b, e in record.items()
             if b != build_id and isinstance(e, dict) and e.get("module") and
             os.path.normcase(os.path.normpath(e.get("file", ""))) == os.path.normcase(os.path.normpath(rel))]
    if not older:
        return None
    bases = os.path.join(p.nro, "bases.txt")
    rows = [l.split() for l in open(bases, encoding="utf-8") if l.strip()] if os.path.isfile(bases) else []
    gone = {b for b, _name in older}
    names = {r[0] for r in rows if len(r) == 4 and r[3] in gone}
    with open(bases, "w", encoding="utf-8", newline="\n") as f:
        f.writelines(" ".join(r) + "\n" for r in rows if not (len(r) == 4 and r[3] in gone))
    for name in names:
        copy = os.path.join(p.nro, name + ".nro")
        if os.path.isfile(copy):
            os.remove(copy)
    for b in gone:
        del record[b]
    kept = [name for _b, name in older if name in names]
    return kept[-1] if kept else None


def module_of(p, source, record, prefer=None):
    """The module name tools/recomp.py gives the plugin: placed in dump/nro/ if it is new."""
    import recomp as rc
    from nso import Module
    m = Module(source)
    placed = os.path.join(p.nro, record[m.build_id]["module"] + ".nro") if m.build_id in record else None
    if placed and os.path.exists(placed):
        # (same build, other bytes: a ported plugin, tools/port_plugin.py)
        named = record[m.build_id]["module"] if prefer and template_module(m.module_name()) else None
        place(placed, placed_bytes(source, m, named))
        return m.build_id, rename_template(p, m.build_id, record[m.build_id]["module"], prefer)
    rc.NRO_DIR = p.nro
    # (a new build of a plugin the game has: it takes the old one's place and name, not a name with a _ more)
    reused = retire_older(p, source, m.build_id, record)
    named = (reused or identity(m, prefer, p)) if prefer and template_module(m.module_name()) else None
    place(os.path.join(p.nro, m.build_id[:16] + ".nro"), placed_bytes(source, m, named))
    rc.nro_modules()   # (names it after the module, gives it an address: bases.txt)
    for row in open(os.path.join(p.nro, "bases.txt"), encoding="utf-8").read().splitlines():
        parts = row.split()
        if len(parts) == 4 and parts[3] == m.build_id:
            return m.build_id, rename_template(p, m.build_id, parts[0], prefer)
    raise SystemExit(f"{source}: recomp.py did not place it")


def c_stale(table):
    """Whether a plugin's C (its g_module.c) is missing or older than the recompiler: a fix made in it
    since reaches the plugin only when its C is made again. (SSBU_GEN_FINGERPRINT, on unless 0) Older than its
    files but made by a recompiler that does the same (tools/modcache.py meaning: an update that changed only
    recomp.py's link step, a comment or a message) is current: generator.txt beside it says which one made it. When that
    one does something else the C is stale whatever the dates: the files of an update can be older than a plugin the version
    before made, whose stores then would not mark what they write (tools/marks.py).
    The game's build leaves a g_module.c that came out the same alone, with its old date, so the module's stamp
    (module.txt, written once its C and objects are current) counts as its date too: without that, an update whose
    recompiler changed wrote the C of the standard plugins twice and linked the game twice.
    Without that, every mod plugin was translated again at every update that touched recomp.py. 0: by date only."""
    made_by = max(os.path.getmtime(os.path.join(HERE, n)) for n in RECOMPILER if os.path.exists(os.path.join(HERE, n)))
    if not os.path.exists(table):
        return True
    import modcache
    if not modcache.by_meaning():
        return os.path.getmtime(table) < made_by
    mark = os.path.join(os.path.dirname(table), "generator.txt")
    now = modcache.fingerprint("plugin C" + "\nstore marks" * marks.on(), legacy=False)
    try:
        with open(mark, encoding="utf-8") as f:
            return f.read().strip() != now
    except OSError:   # (just written: modcache.clear_stamp takes the one of the C before away)
        pass
    stamp = os.path.join(os.path.dirname(table), "module.txt")
    made = max(os.path.getmtime(x) for x in (table, stamp) if os.path.exists(x))
    if made < made_by:
        return True
    try:   # (made by these very files: say so, for a later recompiler that does the same)
        modcache.replace_file(mark, now + "\n")
    except OSError:
        pass
    return False


def build_jobs():
    """How many files to write or compile at once. The launcher used to pin this at 3, so a 22-thread
    machine spent the long part of a plugin build (rewriting a module's C, then compiling it) mostly
    idle. Leave two cores for the launcher, and stop at 12 so the compile of the biggest files still
    fits in memory."""
    cpus = os.cpu_count() or 4
    return max(4, min(cpus - 2, 12))


def default_jobs():
    """`build` without --jobs (the installer's and the launcher's way): what the first build uses for this PC's
    memory (build_game.jobs_for_ram), and no more than build_jobs. It was 2: a plugin build that writes main's C
    again then compiled its changed files (51 on a first install) two at a time on any PC."""
    try:
        import build_game
        gb = build_game.installed_ram_gb()
        return max(1, min(build_jobs(), build_game.jobs_for_ram(gb) if gb else 4))
    except Exception:   # (never a reason to stop a build: the old number)
        return 2


def generate(p, name, log, own_exports=False, jobs=1):
    """The plugin's image and C, if missing or older than the plugin. own_exports: a standard plugin,
    whose exports stay its own (not the runtime's native versions of the same names)."""
    if generate_image(p, name):
        write_c(p, [(name, own_exports)], log, jobs)


def generate_image(p, name):
    """generate's first half: the plugin's image when missing or older than the plugin (or its C is to be written);
    whether its C is to be written (write_c). One plugin after another: the images are placed in this order."""
    nro = os.path.join(p.nro, name + ".nro")
    img = os.path.join(p.modules, name + ".reloc.bin")
    table = os.path.join(p.build, name, "g_module.c")
    fresh_c = c_stale(table) or os.path.getmtime(table) < os.path.getmtime(nro)
    # (the image goes with the C: its size, and the unwind tables recomp.py adds to a plugin's)
    if fresh_c or not os.path.exists(img) or os.path.getmtime(img) < os.path.getmtime(nro):
        recomp(p, "image", nro, "--out", img)
    return fresh_c


def write_c(p, todo, log, jobs=1):
    """generate's second half: each plugin's C, for [(name, own_exports)]. (SSBU_PLUGIN_C_PARALLEL, on unless 0) Several
    plugins at once, each in its own recomp.py: most of a plugin's ~10 s is the recompiler loading main, the SDK and
    subsdk0 for their import stubs, one processor's work, and a first install wrote the five standard plugins' C one
    after another (60 s). Each plugin's C is its own folder's; the same C either way. One at a time as before with 0,
    or for a single plugin."""
    if not todo:
        return
    workers = min(len(todo), max(1, (os.cpu_count() or 2) // 2), 6)
    if os.environ.get("SSBU_PLUGIN_C_PARALLEL", "1").strip() == "0" or workers == 1:
        for name, own in todo:
            log(f"writing {name}'s C")
            if own:
                os.environ["SSBU_OWN_EXPORTS"] = "1"
            try:
                recomp_stream(p, log, "build", os.path.join(p.nro, name + ".nro"), "--out", os.path.join(p.build, name),
                              "--jobs", str(max(1, jobs)))
            finally:
                os.environ.pop("SSBU_OWN_EXPORTS", None)
            os.utime(os.path.join(p.build, name, "g_module.c"))   # (made now: c_stale goes by this date)
        return
    from concurrent.futures import ThreadPoolExecutor
    each = max(1, max(1, jobs) // workers)   # (the files of one plugin's C: the jobs shared out)

    def one(item):
        name, own = item
        env = dict(os.environ)
        env.pop("SSBU_OWN_EXPORTS", None)
        if own:
            env["SSBU_OWN_EXPORTS"] = "1"
        cmd = [sys.executable, os.path.join(HERE, "recomp.py"), "build", os.path.join(p.nro, name + ".nro"),
               "--out", os.path.join(p.build, name), "--jobs", str(each), "--tree", p.tree]
        r = subprocess.run(cmd, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding="utf-8",
                           errors="replace")
        return name, r.returncode, r.stdout
    log("writing the C of " + ", ".join(n for n, _o in todo) + f" ({workers} at a time)")
    with ThreadPoolExecutor(max_workers=workers) as pool:
        results = list(pool.map(one, todo))
    failed = []
    for name, rc, output in results:   # (in the plugins' order, as one at a time)
        for line in output.splitlines():
            if re.search(r"error|failed|warning: .*(undeclared|implicit)|did not compile", line, re.I):
                log(line[:400])
        if rc:
            log(f"writing {name}'s C stopped (code {rc}); its last lines:")
            for line in [l for l in output.splitlines() if l.strip()][-60:]:
                log("  " + line[:400])
            failed.append(name)
        else:
            os.utime(os.path.join(p.build, name, "g_module.c"))   # (made now: c_stale goes by this date)
    if failed:
        raise SystemExit(f"recomp.py build failed for {', '.join(failed)}")


SEED = os.path.join(HERE, "skyline_seed")   # (tools/skyline_seed: hooks.txt, patches.txt the standard plugins need, 13.0.5)


def seed_lists(p):
    """The standard plugins' hook points and code patches (what their probe boots and a first match
    would record: tools/skyline_seed), added to dump/skyline's lists, so the first build has them."""
    if not standard(p.tree):
        return
    for name in ("hooks.txt", "patches.txt"):
        seed = os.path.join(SEED, name)
        if not os.path.exists(seed):
            continue
        dest = os.path.join(p.skyline, name)
        have = open(dest, encoding="utf-8").read().splitlines() if os.path.exists(dest) else []
        new = [l for l in open(seed, encoding="utf-8").read().splitlines() if l.strip() and l not in have]
        if new:
            with open(dest, "a", encoding="utf-8", newline="\n") as f:
                f.writelines(l + "\n" for l in new)


def hook_lists(p):
    """dump/skyline's lists as a sync leaves them before any plugin has run: the standard plugins' seed, and the
    functions the runtime hooks itself (NATIVE_HOOKS)."""
    os.makedirs(p.skyline, exist_ok=True)
    seed_lists(p)
    have = open(p.hooks, encoding="utf-8").read().split("\n") if os.path.exists(p.hooks) else []
    missing = [h for h in NATIVE_HOOKS if h not in have]
    if missing:
        with open(p.hooks, "a", encoding="utf-8", newline="\n") as f:
            f.writelines(h + "\n" for h in missing)


def prune_patches(p, live, log=print):
    """Drop from dump/skyline/patches.txt the code patches of plugins no longer loaded (turned off,
    removed, or another build of one, under a new module name): compiled into the game, they'd go on
    changing its code for a plugin that isn't there (Smashline 2.0.0's, left after going back to
    1.6.8, crashed every match). A line without its plugin (from before the runtime named it) is kept
    if the standard plugins' seed has it, else dropped: a loaded plugin's is listed again as it runs."""
    path = os.path.join(p.skyline, "patches.txt")
    if not os.path.exists(path):
        return
    seed = os.path.join(SEED, "patches.txt")
    seed = set(open(seed, encoding="utf-8").read().splitlines()) if os.path.exists(seed) else set()
    lines = open(path, encoding="utf-8").read().splitlines()
    keep, dropped = [], {}
    for line in lines:
        parts = line.split()
        if len(parts) == 5 and parts[4] not in live and parts[4] != "?":
            dropped[parts[4]] = dropped.get(parts[4], 0) + 1
        elif len(parts) == 4 and line not in seed:
            dropped["no plugin named"] = dropped.get("no plugin named", 0) + 1
        elif line.strip():
            keep.append(line)
    if dropped:
        with open(path, "w", encoding="utf-8", newline="\n") as f:
            f.writelines(l + "\n" for l in keep)
        log("code patches of plugins no longer loaded dropped (the next build leaves them out): "
            + ", ".join(f"{n} ({k})" for n, k in sorted(dropped.items())))


# ---- plugins that run live (runtime/hle_live.c, build/ssbu_jit.dll) ------------------------------------------------------
# The game reads each plugin's own .nro and translates it as it runs, and so with the game's functions a plugin changes:
# nothing is compiled, linked or tried out first. Put a plugin or a moveset in, press Play. (SSBU_LIVE_MODS=0: the plugins
# compiled into the game, as before 0.6.5. macOS and Linux: as before too, until they have their own translator.)
JIT = "ssbu_jit.dll"
LIVE_LIST = "live_plugins.txt"   # (dump/skyline: "<module name> <file>", the plugins the game runs itself; there = live)


def live(tree):
    """Whether this install's game runs the plugins live."""
    if os.name != "nt" or os.environ.get("SSBU_LIVE_MODS", "1").strip() == "0":
        return False
    return any(os.path.isfile(os.path.join(tree, *d, JIT)) for d in (("build",), ("jit", "bin")))


def place_jit(tree, log=print):
    """build/ssbu_jit.dll, from the one the sources bring (jit/bin), when that is another."""
    src, dst = os.path.join(tree, "jit", "bin", JIT), os.path.join(tree, "build", JIT)
    if not os.path.isfile(src) or os.path.isfile(dst) and filecmp.cmp(src, dst, shallow=False):
        return
    try:
        shutil.copyfile(src, dst + ".tmp")
        os.replace(dst + ".tmp", dst)
    except OSError as e:   # (the game is open: the next time)
        log(f"{JIT} could not be put in place: {e}")


def live_module(source, record, used):
    """(build id, module name) of a plugin that runs live: the name inside it, a "_" more when another of them has it."""
    from nso import Module
    build_id = nro_build_id(source)
    inside = re.split(r"[\\/]", Module(source).module_name().rstrip("\0"))[-1].split(".")[0]
    name = re.sub(r"[^a-z0-9_]", "_", inside.lower())[:63] or "plugin"
    old = record.get(build_id)
    if isinstance(old, dict) and old.get("module") and old["module"] not in used:
        name = old["module"]
    while name in used:
        name += "_"
    used.add(name)
    return build_id, name


def write_live_list(tree, rows):
    """dump/skyline/live_plugins.txt, and no plugin DLL listed (an older build's would come before the plugin's own file)."""
    p = Paths(tree)
    _write_text(os.path.join(p.skyline, LIVE_LIST),
                "".join(f"{name} {os.path.relpath(source, p.tree).replace(os.sep, '/')}\n" for name, source in rows))
    _write_text(os.path.join(p.skyline, "plugin_dlls.txt"), "")


def sync(tree, log=print, jobs=1, c_later=False):
    """Recompile the turned-on mods' plugins and list them to load; returns the list. c_later (sync --c-later): a build
    of the whole game follows, which writes every plugin's C itself (recomp.py all: this one's has no stamp, so it was
    written again there): not here too."""
    p = Paths(tree)
    hook_lists(p)
    record = load_record(p)
    names = []
    owner = {}   # (each plugin's mod: plugins_all.txt, write_list)
    direct = set()
    c_todo = []   # (the plugins whose C is to be written: write_c, after their images are placed)
    skip, for_hdr = skip_list(tree), hdr_turned_on(tree)
    alive, used, files = live(tree), set(), []   # (files: what runs live, [(name, its .nro)])
    if alive:
        place_jit(tree, log)
    for mod, source in turned_on(tree):
        prefer = None if mod.startswith("(standard) ") else mod_slug(mod)
        if alive:
            try:
                build_id, name = live_module(source, record, used)
            except (Exception, SystemExit) as e:   # (a damaged file: the other plugins play on)
                log(f"{mod}: {os.path.basename(source)} is not a plugin that can be read, left out ({e})")
                continue
        else:
            build_id, name = module_of(p, source, record, prefer)
        if ((name in skip or os.path.relpath(source, os.path.join(tree, "mods")).replace(os.sep, "/") in skip)
                and shipped_name(name, mod) not in for_hdr):   # (turned on for HDR: listed, and write_list keeps it out of Play)
            log(f"{mod}: plugin {os.path.relpath(source, os.path.join(tree, 'mods', mod))} left out (dump/skyline/skip.txt)")
            continue
        record[build_id] = {"module": name, "mod": mod, "file": os.path.relpath(source, tree)}
        if not alive and generate_image(p, name) and name not in [n for n, _o in c_todo]:
            c_todo.append((name, mod.startswith("(standard) ")))
        # ARCropolis discovers only a mod's plugin.nro. Other names (for example the
        # original Training Modpack libraries) still need their entries run by Skyline.
        if mod.startswith("(standard) ") or os.path.basename(source).lower() != "plugin.nro":
            direct.add(name)
            files.append((name, source))
        if name not in names:
            names.append(name)
            owner[name] = mod
            log(f"{mod}: plugin {os.path.basename(source)} -> {name}")
    if not c_later:
        write_c(p, c_todo, log, jobs)   # (before the record is written, as when each plugin's C followed its image)
    if alive:
        write_live_list(tree, files)
    else:
        prune_patches(p, set(names), log)
        with contextlib.suppress(OSError):   # (there, the game would run its functions live all the same)
            os.remove(os.path.join(p.skyline, LIVE_LIST))
    with open(p.record, "w", encoding="utf-8") as f:
        json.dump(record, f, indent=1)
    import mods
    t = mods.Tree(tree)
    state = t.load()
    lines = []   # ([mods folder], data root): each data root of a mod (a pack keeps its mods in subfolders)
    for n in mods.seen(t, state):   # (the turned-on mods, and HDR's once installed: arc_workspace.py picks between them)
        folder = os.path.join(t.mods, n)
        for r in mods.find_roots(folder) or [folder]:
            lines.append((n, os.path.relpath(r, t.mods).replace(os.sep, "/")))
    for extra in (mods.CHARACTERS, mods.HDR_SHARES):   # (the plugins' new characters, HDR's costumes' shares: last)
        if os.path.isdir(os.path.join(t.mods, extra)):
            lines.append((extra, extra))
    written = []
    for _n, rel in lines:
        if rel not in written:   # (once each: a pack and its parts can name the same folder)
            written.append(rel)
    # (0.6.2) every folder, HDR's too, in mods_all.txt; mods.txt - what the game mounts - is the mode's part of it
    # (write_mods_list): HDR's folders alone in HDR mode, none of them in Play. ARCropolis' workspaces stay as a second
    # guard, but they no longer decide alone: an install whose ARCropolis settings could not be read here, or a preset
    # changed in its own menu, loaded HDR with the user's mods in PLAY MODDED (Discord 15/12, E3)
    _write_text(os.path.join(p.skyline, MODS_ALL), "".join(rel + "\n" for rel in written))
    import arc_workspace
    try:   # (ARCropolis' workspaces: HDR's folders in HDR's alone, the others' new mods turned on where they belong)
        arc_workspace.update(t, written, state, log)
    except Exception as e:
        log(f"ARCropolis' workspaces: not updated: {e}")
    write_mods_list(tree, log)
    try:
        import paramconfig
        paramconfig.write(t, log)
    except Exception as e:
        log(f"paramconfig: not updated: {e}")
    # Leave plugin.nro to ARCropolis so it is not initialized twice. Named libraries are
    # not chainload candidates and must stay in the direct-load list, in dependency order.
    if any(m == "(standard) libarcropolis.nro" for m, _s in turned_on(tree)):
        names = [n for n in names if n in direct]
    with open(os.path.join(p.skyline, "plugins_all.txt"), "w", encoding="utf-8", newline="\n") as f:
        f.write("".join(f"{n}\t{owner.get(n, '')}\n" for n in names))
    write_list(tree, log)
    missing = [] if alive else [n for n in names if not built_in(tree, n)]
    if missing:
        log("not in the game yet (build them: Mods app > Build plugins into the game, or tools/skyline.py build): " + ", ".join(missing))
    return names


MODS_ALL = "mods_all.txt"   # (dump/skyline: every mods folder sync lists, HDR's too; mods.txt is the mode's part)


def _write_text(path, text):
    old = None
    try:
        with open(path, encoding="utf-8") as f:
            old = f.read()
    except OSError:
        pass
    if text != old:
        tmp = path + ".tmp"
        with open(tmp, "w", encoding="utf-8", newline="\n") as f:
            f.write(text)
        os.replace(tmp, path)


def hdr_line(rel, hdr):
    """Whether a mods.txt line is one of HDR's folders (hdr: their names, and HDR's shares folder)."""
    return rel.split("/")[0] in hdr


def write_mods_list(tree, log=print):
    """dump/skyline/mods.txt, the mods folders the game mounts (sd:/ultimate/mods as ARCropolis sees it), from
    mods_all.txt (sync's): in the launcher's HDR mode HDR's folders alone; otherwise every one but HDR's - PLAY MODDED
    and Vanilla never load HDR (0.6.2: HDR is a profile of its own, not a mod among the user's). The Mods app's own
    "HDR with my mods" switch (hdr.py on: mods.json "hdr_in_play") is the one exception. Needs no build. The lines
    written, or None without mods_all.txt (an install from before: Play's list is still cleaned of HDR's folders)."""
    import mods
    p = Paths(tree)
    t = mods.Tree(tree)
    state = t.load()
    hdr = set(mods.hdr_seen(t)) | {mods.HDR_SHARES}
    mode = mods.hdr_mode(state)
    with_play = bool(state.get("hdr_in_play")) and not mode
    listed = os.path.join(p.skyline, "mods.txt")
    try:
        with open(os.path.join(p.skyline, MODS_ALL), encoding="utf-8") as f:
            every = [ln.strip() for ln in f if ln.strip()]
    except OSError:
        every = None
    if every is None:
        if mode or not mods.hdr_seen(t) or with_play or not os.path.exists(listed):
            return None
        with open(listed, encoding="utf-8") as f:   # (Play: HDR's folders out of the list there is)
            every = [ln.strip() for ln in f if ln.strip()]
        lines = [r for r in every if not hdr_line(r, hdr)]
        if len(lines) != len(every):
            _write_text(listed, "".join(r + "\n" for r in lines))
            log("Play: HDR's folders taken out of the mods the game mounts (HDR runs with PLAY HDR only)")
        return lines
    if not mods.hdr_seen(t):
        lines = [r for r in every if not hdr_line(r, hdr)]
    elif mode:
        lines = [r for r in every if hdr_line(r, hdr)]
    elif with_play:
        lines = every
    else:
        lines = [r for r in every if not hdr_line(r, hdr)]
    _write_text(listed, "".join(r + "\n" for r in lines))
    return lines


# HDR mode's plugins the game runs itself: the ones HDR's own package brings (ARCropolis, Smashline, nro_hook, its
# stage plugins) - with the CSK Collection, One Slot Effects, param_hook and the Training Modpack running too, HDR's
# matches stopped in Smashline ("unreachable smashline script called") a few seconds in. More, a name a line:
# dump/hdr/plugins_extra.txt
HDR_PLUGINS = ("arcropolis", "nro_hook", "smashline", "stage_alts", "stage_config")


def shipped_name(name, owner):
    """The name a plugin OpenSmash or HDR's package brings goes by, whatever this install calls it. recomp.py's
    nro_modules ends a name that is taken already with a "_" (a release placed beside an older one), and HDR mode, which
    picks its plugins by name, then left stage_alts_ out of every start without a word (rc.5's reports, 26/12). A mod's
    plugin keeps its name as it is: "smashline_" from a mod is not Smashline."""
    import hdr
    file = owner[len("(standard) "):] if owner.startswith("(standard) ") else ""
    return name.rstrip("_") if is_own(owner) or file in hdr.PLUGINS else name


def skip_list(tree):
    """dump/skyline/skip.txt: the plugins left out, by module name or mod-relative file (one that does not run yet, or
    one the player wants off)."""
    try:
        with open(os.path.join(tree, "dump", "skyline", "skip.txt"), encoding="utf-8") as f:
            return {ln.split("#")[0].strip() for ln in f} - {""}
    except OSError:
        return set()


def hdr_turned_on(tree):
    """dump/hdr/plugins_on.txt: the plugins of skip.txt the player turned on for HDR (hdr.turn_on)."""
    try:
        with open(os.path.join(tree, "dump", "hdr", "plugins_on.txt"), encoding="utf-8") as f:
            return {ln.split("#")[0].strip() for ln in f} - {""}
    except OSError:
        return set()


VANILLA_LIST = "plugins_vanilla.txt"   # (dump/skyline: there while plugins.txt is Vanilla's; what it left out)


def is_own(owner):
    """Whether a plugins_all.txt line's plugin is one OpenSmash brings itself (tools/std_plugins.py) - not a mod's, nor
    one the player or HDR put among them."""
    import std_plugins
    return owner.startswith("(standard) ") and owner[len("(standard) "):] in std_plugins.PLUGINS


def write_list(tree, log=print, vanilla=False):
    """dump/skyline/plugins.txt, the plugins the game runs itself (not ARCropolis' chainload), from plugins_all.txt
    (sync's): all of them, but in the launcher's HDR mode (mods.hdr_mode) only HDR_PLUGINS and HDR's own - a mod's
    plugin with a name of its own (not plugin.nro) runs whatever ARCropolis' workspace says, and community plugins
    HDR doesn't ship with crash its matches. The game reads it as it starts, so this
    needs no build. The names written, or None without plugins_all.txt.
    vanilla (0.6.4, mods.play_vanilla): OpenSmash's own alone. A mod's plugin with a name of its own ran in PLAY VANILLA
    too, and one that stops the game (HDR's own launcher for the console) left the player no way in. plugins_all.txt keeps
    every one, so the next start with mods has them again; VANILLA_LIST tells the launcher that such a start is due one."""
    import mods
    p = Paths(tree)
    try:
        with open(os.path.join(p.skyline, "plugins_all.txt"), encoding="utf-8") as f:
            rows = [ln.rstrip("\n").split("\t") + [""] for ln in f if ln.strip()]
    except OSError:
        return None
    t = mods.Tree(tree)
    hdr = mods.hdr_mode(t.load())
    keep = set(mods.hdr_seen(t))
    allowed = set(HDR_PLUGINS)
    try:
        with open(os.path.join(tree, "dump", "hdr", "plugins_extra.txt"), encoding="utf-8") as f:
            allowed |= {ln.split("#")[0].strip() for ln in f if ln.split("#")[0].strip()}
    except OSError:
        pass
    # Play with HDR switched off: HDR's stage plugins (installed for good, so the game is built with them) left out -
    # they change stages (stage-alts' forms), and online the other player's game would not have them
    hdr_on = all(t.load()["mods"].get(m, {}).get("enabled") for m in mods.HDR_FOLDERS[:3])
    stage = {"stage_alts", "stage_config"} if keep and not hdr and not hdr_on else set()
    shipped = {r[0]: shipped_name(r[0], r[1]) for r in rows}
    names = [r[0] for r in rows if (not hdr or r[0] in allowed or shipped[r[0]] in allowed or r[1] in keep) and shipped[r[0]] not in stage]
    if not hdr:   # (in the list for HDR alone: off everywhere else, as the player has it)
        skip, for_hdr = skip_list(tree), hdr_turned_on(tree)
        off = {r[0] for r in rows if shipped[r[0]] in for_hdr and skip & {r[0], "../skyline/plugins/" + r[1][len("(standard) "):]}}
        names = [n for n in names if n not in off]
    left = [r[0] for r in rows if r[0] in names and not is_own(r[1])] if vanilla else []
    if vanilla:
        names = [n for n in names if n not in left]
        if left:
            log("Vanilla: plugins that aren't OpenSmash's own left out: " + ", ".join(left))
    if stage & set(shipped.values()):
        log("Play: HDR's stage plugins left out (they run in HDR mode, or with HDR switched on)")
    if hdr and len(names) < len(rows):
        log("HDR mode: plugins HDR doesn't ship with left out: " + ", ".join(r[0] for r in rows if r[0] not in names)
            + " (more for HDR mode: dump/hdr/plugins_extra.txt)")
    text = "".join(f"{n}\n" for n in names)
    old = open(p.list, encoding="utf-8").read() if os.path.exists(p.list) else ""
    if text != old:
        with open(p.list, "w", encoding="utf-8", newline="\n") as f:
            f.write(text)
    mark = os.path.join(p.skyline, VANILLA_LIST)
    if left:
        _write_text(mark, "".join(n + "\n" for n in left))
    elif os.path.exists(mark):
        os.remove(mark)
    return names


def built_in(tree, name):
    """Whether the game's program has the plugin compiled in (its nro_table names it), from C the
    current recompiler made (an older one's can carry bugs fixed since), and compiled since (Apply
    makes a plugin's C again; only Build plugins compiles it into the program)."""
    c = os.path.join(tree, "build", "nro", name, "g_module.c")
    if c_stale(c):
        return False
    programs = [os.path.join(tree, "build-mac", "OpenSmash.app", "Contents", "MacOS", "ssbu"), os.path.join(tree, "build", "ssbu.exe"),
                os.path.join(tree, "build-linux", "ssbu")]
    built = max((os.path.getmtime(x) for x in programs if os.path.exists(x)), default=0)
    if os.path.getmtime(c) > built:
        return False
    for table in (os.path.join(tree, "build-mac", "gen", "nro_table.c"), os.path.join(tree, "build", "rt", "nro_table.c"),
                  os.path.join(tree, "build-linux", "gen", "nro_table.c")):
        if os.path.exists(table) and f"rt_module_{name}," in open(table, encoding="utf-8").read():
            return True
    return False


def nro_build_id(path):
    """The build id in an NRO or NSO header. The mod list only needs this, not the whole module."""
    with open(path, "rb") as f:
        head = f.read(0x60)
    if len(head) < 0x60 or (head[0x10:0x14] != b"NRO0" and head[:4] != b"NSO0"):
        raise ValueError(path)
    return head[0x40:0x60].hex().rstrip("0").upper() or "0"


def plugin_state(tree, mod, rels):
    """[{"file", "module", "built"}] of a mod's code plugins (`rels`: paths in its folder) the game
    runs: built is whether the game's program has it compiled in (None: never recompiled - the mod
    was not turned on and applied yet). The plugins OpenSmash provides itself are left out."""
    record = load_record(Paths(tree))
    out = []
    for rel in rels:
        if os.path.basename(rel).lower() in NATIVE:
            continue
        try:
            entry = record.get(nro_build_id(os.path.join(tree, "mods", mod, rel)))
        except Exception:   # (not an NRO the recompiler reads)
            entry = None
        name = entry and entry["module"]
        # (Windows: live, or its own DLL, cache_mod_plugins; macOS and Linux: compiled into the program)
        built = True if live(tree) else (dll_current(tree, name) if os.name == "nt" else built_in(tree, name)) if name else None
        out.append({"file": rel, "module": name, "built": built})
    return out


def hook_targets(p):
    """{module: {offset}} of the hook targets the runtime listed (dump/skyline/hooks.txt)."""
    out = {}
    if os.path.exists(p.hooks):
        for line in open(p.hooks, encoding="utf-8"):
            m = re.match(r"(\w+)\s+([0-9a-f]+)$", line.strip())
            if m:
                out.setdefault(m.group(1), set()).add(int(m.group(2), 16))
    return out


def inline_targets(p):
    """{module: {offset}} of the inline hook points the runtime listed ("<module> <offset> inline")."""
    out = {}
    if os.path.exists(p.hooks):
        for line in open(p.hooks, encoding="utf-8"):
            m = re.match(r"(\w+)\s+([0-9a-f]+)\s+inline$", line.strip())
            if m:
                out.setdefault(m.group(1), set()).add(int(m.group(2), 16))
    return out


def patch_lines(p):
    """{module: text} of the plugins' code patches (dump/skyline/patches.txt), as recomp.py records
    the ones a module's C was generated with (<build dir>/plugin_patches.txt)."""
    out = {}
    path = os.path.join(p.skyline, "patches.txt")
    if os.path.exists(path):
        for line in open(path, encoding="utf-8"):
            parts = line.split()
            if len(parts) in (4, 5):   # (the plugin that made it, the fifth: not in recomp.py's record)
                out[parts[0]] = out.get(parts[0], "") + " ".join(parts[1:4]) + "\n"
    return out


def _hook_sources(tree):
    """(module, folder of its generated C) for every module with an inline hook or a code patch, and
    (Windows: copied_hooks) a function hook."""
    p = Paths(tree)
    inline, patches = inline_targets(p), patch_lines(p)
    functions = hook_targets(p) if os.name == "nt" else {}
    found = []
    for mod in sorted(set(inline) | set(patches) | set(functions)):
        table = os.path.join(tree, "build", mod, "g_module.c") if mod in ("main", "subsdk0", "sdk") else \
            os.path.join(tree, "build", "nro", mod, "g_module.c")
        found.append((mod, os.path.dirname(table), inline, patches))
    return found


# (bump when what _stale_hooks decides changes: an answer cached by an earlier version is asked again)
HOOKS_CHECK_VERSION = 3   # (3: a module whose C is gone - versions before said that nothing was copied)


def _hooks_sig(tree):
    """Changes when the hook lists or the generated C that carries them change, or the check itself."""
    p = Paths(tree)
    parts = [f"v{HOOKS_CHECK_VERSION}"]
    for path in (p.hooks, os.path.join(p.skyline, "patches.txt")):
        if os.path.exists(path):
            st = os.stat(path)
            parts.append(f"{os.path.basename(path)}:{st.st_mtime_ns}:{st.st_size}")
        else:
            parts.append(os.path.basename(path) + ":missing")
    for mod, folder, _inline, _patches in _hook_sources(tree):
        newest = 0
        if os.path.isdir(folder):
            for n in os.listdir(folder):
                if n.startswith("g") and n.endswith(".c"):
                    newest = max(newest, os.stat(os.path.join(folder, n)).st_mtime_ns)
        rec = os.path.join(folder, "plugin_patches.txt")
        if os.path.exists(rec):
            newest = max(newest, os.stat(rec).st_mtime_ns)
        calls = os.path.join(folder, copied.RECORD)
        parts.append(f"{mod}:{newest}" + (f":{os.stat(calls).st_mtime_ns}" if os.path.exists(calls) else ""))
    return "|".join(parts)


def stale_hooks(tree):
    """The game modules whose generated C lacks an inline hook or a code patch the runtime listed,
    or (Windows) has a function hook the compiler copied into a caller (copied_hooks). Any other
    function hook (A64HookFunction) is patched into that function when the game starts
    (runtime/hle_detour.c), so it is not a reason to rebuild the program. The answer is cached:
    reading every generated file is what made the mods page wait."""
    return _hooks_state(tree)["mods"]


def copied_hooks(tree):
    """The modules of stale_hooks that are there for a function hook the compiler copied into a
    caller in the same file. The patch at the function's start does not reach that copy, so the
    module's C is generated again with the function behind its dispatcher (recomp.py hookable)."""
    return _hooks_state(tree)["copied"]


def unknown_hooks(tree):
    """The modules of copied_hooks of which it is only not known whether the hooked function was copied:
    their C was removed by a version that kept no list of its calls (tools/copied.py). An update writes one."""
    return _hooks_state(tree)["unknown"]


LEFT = os.path.join("build", "work", "hooks_left.json")


def _note_left(tree):
    """After a build that linked for the plugins' hooks: what is still missing (a point in no function of the game,
    say) no further build adds either. Kept with the lists and the C it was built from, so it is not asked again."""
    path = os.path.join(tree, LEFT)
    try:
        if stale_hooks(tree):
            with open(path, "w", encoding="utf-8") as f:
                json.dump({"sig": _hooks_sig(tree)}, f)
        elif os.path.exists(path):
            os.remove(path)
    except OSError:
        pass


def hooks_left(tree):
    """Whether the last build already tried to add the hooks that are missing, and could not."""
    try:
        with open(os.path.join(tree, LEFT), encoding="utf-8") as f:
            return json.load(f)["sig"] == _hooks_sig(tree)
    except (OSError, ValueError, KeyError, TypeError):
        return False


def hooks_need_update(tree):
    """A plugin that is on has a hook or a code patch that this build of the game does not run, and an update adds
    it: starting without that update leaves the plugin half working (0.6.4-rc.3: the Training Modpack looked for a pane
    its missing hook had not made, and ended the game)."""
    return not live(tree) and bool(program(tree)) and bool(stale_hooks(tree)) and not hooks_left(tree)


_ASK_ONLY = threading.local()
ASK_ONLY_SIG = "|ask-only"


@contextlib.contextmanager
def cached_inlining_only():
    """For a page that only asks (os_mods.status): inlined_functions answers from build/work/inlined.json
    and compiles nothing, so opening the mods page never waits on the compiler. A file it has no answer
    for counts as not copied; that answer is kept for the page only: the next build (the probe's check) compiles it.
    Per thread: the Mods app builds in the same process."""
    old = getattr(_ASK_ONLY, "on", False)
    _ASK_ONLY.on, _ASK_ONLY.missed = True, False
    try:
        yield
    finally:
        _ASK_ONLY.on = old


def _hooks_state(tree):
    cache = os.path.join(tree, "build", "work", "stale_hooks.json")
    sig = _hooks_sig(tree)
    try:
        with open(cache, encoding="utf-8") as f:
            saved = json.load(f)
        # (an answer made without the compiler (cached_inlining_only) serves only another such ask)
        ok = saved.get("sig") == sig or (getattr(_ASK_ONLY, "on", False) and saved.get("sig") == sig + ASK_ONLY_SIG)
        if ok and all(isinstance(saved.get(k), list) for k in ("mods", "copied", "unknown")):
            return saved
    except (OSError, ValueError, AttributeError):
        pass
    _ASK_ONLY.missed = False
    mods, in_callers, unknown = _stale_hooks(tree)
    out = {"sig": sig + (ASK_ONLY_SIG if getattr(_ASK_ONLY, "missed", False) else ""), "mods": mods, "copied": in_callers,
           "unknown": unknown}
    try:
        os.makedirs(os.path.dirname(cache), exist_ok=True)
        with open(cache, "w", encoding="utf-8") as f:
            json.dump(out, f)
    except OSError:
        pass
    return out


INLINED_REMARK = re.compile(r"'f_([0-9a-f]+)' inlined into ")
DEFINITION = re.compile(r"void (f_[0-9a-f]+)\(Cpu \*c\)")


def _defined_in(folder, names):
    """{name: generated file} of the functions among `names` the module's files lift. One the build
    forwards (a runtime wrap, an export it hands on: a one-line `{ other(c); }`) is left out: no
    rebuild gives it a dispatcher, so asking for one would ask after every update."""
    want, out = set(names), {}
    for n in sorted(os.listdir(folder)):
        if not want:
            break
        if not (n.startswith("g") and n.endswith(".c")) or n == "g_module.c":
            continue
        with open(os.path.join(folder, n), encoding="utf-8") as f:
            for line in f:
                m = DEFINITION.match(line) if line.startswith("void f_") else None
                if m and m.group(1) in want and line.rstrip().endswith("{"):
                    out[m.group(1)] = os.path.join(folder, n)
                    want.discard(m.group(1))
    return out


def inlined_functions(tree, src):
    """Guest addresses of the functions clang copies into a caller when it compiles generated file
    `src` (its -Rpass=inline remarks), at the level the build compiled it (compile_times.json); None
    if it did not compile. The ladder may have compiled it with fewer functions optimised, which
    only copies fewer. Kept in build/work/inlined.json by the file's content and the compile command,
    so each file is compiled once for this."""
    import cc
    import ladder
    build = os.path.join(tree, "build")
    rel = os.path.relpath(src, build).replace(os.sep, "/")
    try:
        with open(os.path.join(build, ladder.TIMES_FILE), encoding="utf-8") as f:
            level = json.load(f)["files"][rel]["level"]
    except (OSError, ValueError, KeyError, TypeError):
        level = "/O2"
    path = os.path.join(build, "work", "inlined.json")
    try:
        with open(path, encoding="utf-8") as f:
            saved = json.load(f)
    except (OSError, ValueError):
        saved = {}
    saved = saved if isinstance(saved, dict) else {}
    with tempfile.TemporaryDirectory(prefix="inlined ") as tmp:
        cmd = cc.compile_command(src, os.path.join(tmp, "x.obj"), level, cc.GAME_CFLAGS)
        cmd[1:1] = ["/clang:-Rpass=inline"]
        with open(src, "rb") as f:
            key = hashlib.sha256(f.read() + "\0".join([level, *cc.GAME_CFLAGS]).encode("utf-8")).hexdigest()
        entry = saved.get(rel)
        if isinstance(entry, dict) and entry.get("key") == key and isinstance(entry.get("copied"), list):
            return {int(a, 16) for a in entry["copied"]}
        if getattr(_ASK_ONLY, "on", False):   # (cached_inlining_only: not compiled here)
            _ASK_ONLY.missed = True
            return set()
        try:
            r = subprocess.run(cmd, capture_output=True, text=True)
        except OSError:   # (no compiler: the hook stays patched at the function's start, as before)
            return set()
    if r.returncode:
        return None
    found = sorted({int(a, 16) for a in INLINED_REMARK.findall(r.stdout + r.stderr)})
    saved[rel] = {"key": key, "copied": [f"{a:x}" for a in found]}
    try:
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path + ".tmp", "w", encoding="utf-8") as f:
            json.dump(saved, f)
        os.replace(path + ".tmp", path)
    except OSError:
        pass
    return set(found)


def _no_dispatcher(folder, base, offsets):
    """{name: address} of a module's function hook targets (offsets) its C has no dispatcher for."""
    with open(os.path.join(folder, "g_module.c"), encoding="utf-8") as f:
        table = f.read()
    return {f"f_{base + o:x}": base + o for o in offsets if f"f_{base + o:x}_orig" not in table}


def _c_gone(folder):
    """Whether some of a module folder's generated C was removed (tools/trim.py)."""
    try:
        with open(os.path.join(folder, "manifest.tsv"), encoding="utf-8") as f:
            names = [line.split("\t")[0] for line in f.read().splitlines() if line.strip()]
    except OSError:
        return False
    return any(not os.path.isfile(os.path.join(folder, n)) for n in names)


def _seed_targets(mod):
    """The function hooks of the standard plugins (SEED): listed before the game is first written, so one of them
    without a dispatcher is one no rebuild gives any (a function the runtime wraps)."""
    out = set()
    with contextlib.suppress(OSError), open(os.path.join(SEED, "hooks.txt"), encoding="utf-8") as f:
        for line in f:
            p = line.split()
            if len(p) == 2 and p[0] == mod:
                out.add(int(p[1], 16))
    return out


def _unknown_targets(mod, base, names):
    """Of the targets `names` ({name: address}, _no_dispatcher) of a module whose C is gone and that has no list of
    its calls (tools/copied.py): those of which it is not known whether they were copied."""
    seed = _seed_targets(mod)
    return {a for a in names.values() if a - base not in seed}


def copies_unknown(tree, folder):
    """Whether a plugin hooks a function of this module folder of which nobody knows if clang copied it: its C is
    gone and what is there does not say (tools/recomp.py c_needed writes the C again then, and with it the list)."""
    mod = os.path.basename(os.path.normpath(folder))
    offsets = hook_targets(Paths(tree)).get(mod)
    base = _module_base(tree, mod) if offsets and os.path.exists(os.path.join(folder, "g_module.c")) else None
    if not base or not _c_gone(folder):
        return False
    names = _no_dispatcher(folder, base, offsets)
    return bool(_unknown_targets(mod, base, names)) and copied.functions(folder, {n[2:] for n in names}) is None


def _module_base(tree, mod):
    import recomp as rc
    rc.TREE = tree
    return rc.MODULES.get(mod) or rc.nro_modules().get(mod)


def _copied_targets(tree, mod, folder, base, offsets):
    """(copied, unknown): of a module's function hook targets (offsets), the addresses of those its C has no
    dispatcher for yet that the compiler copied into a caller (inlined_functions; one that did not compile:
    taken as copied), and of those nobody knows it of. With the C gone (tools/trim.py) the list of its calls
    and its objects answer (tools/copied.py)."""
    names = _no_dispatcher(folder, base, offsets)
    if names and _c_gone(folder):
        found = copied.functions(folder, {n[2:] for n in names})
        if found is None:
            return set(), _unknown_targets(mod, base, names)
        return {names["f_" + n] for n in found}, set()
    by_file = {}
    for name, src in _defined_in(folder, names).items():
        by_file.setdefault(src, set()).add(names[name])
    out = set()
    for src, addrs in sorted(by_file.items()):
        inlined = inlined_functions(tree, src)
        out |= addrs if inlined is None else addrs & inlined
    return out, set()


def _stale_hooks(tree):
    """(stale_hooks, copied_hooks, unknown_hooks)."""
    out, in_callers, unknown = [], [], []
    functions = hook_targets(Paths(tree)) if os.name == "nt" else {}
    for mod, folder, inline, patches in _hook_sources(tree):
        table = os.path.join(folder, "g_module.c")
        base = _module_base(tree, mod) if os.path.exists(table) else None
        if not base:
            continue
        found, unsure = _copied_targets(tree, mod, folder, base, functions[mod]) if functions.get(mod) else ((), ())
        if found or unsure:
            out.append(mod)
            in_callers.append(mod)
            if not found:
                unknown.append(mod)
            continue
        rec = os.path.join(folder, "plugin_patches.txt")
        if patches.get(mod, "") != (open(rec, encoding="utf-8").read() if os.path.exists(rec) else ""):
            out.append(mod)
            continue
        listed = os.path.join(folder, "inline_hooks.txt")   # (tools/recomp.py: the points its C was written with)
        if inline.get(mod) and os.path.exists(listed):
            with open(listed, encoding="utf-8") as f:
                have = {base + int(h, 16) for h in f.read().split()}
            if any(base + o not in have for o in inline[mod]):
                out.append(mod)
        elif inline.get(mod) and os.path.exists(os.path.join(folder, "c_trimmed.txt")):
            pass   # (no list and its C removed, tools/trim.py: the module's stamp has its hook points - recomp.py module_fingerprint)
        elif inline.get(mod):   # (a folder from before that list - the C files: is each point's rt_inline_hook in one?)
            have = set()
            for n in os.listdir(folder):
                if n.startswith("g") and n.endswith(".c") and n != "g_module.c":
                    have |= {int(h, 16) for h in re.findall(r"rt_inline_hook\(c, 0x([0-9A-Fa-f]+)ull\)", open(os.path.join(folder, n), encoding="utf-8").read())}
            if any(base + o not in have for o in inline[mod]):
                out.append(mod)
    return out, in_callers, unknown


def programs(tree, platform=None):
    """The game's programs a tree can hold, this system's first (a folder can hold another system's
    build too: a Windows build cross-compiled for Linux keeps build/ssbu.exe beside build-linux/ssbu)."""
    platform = platform or sys.platform
    mac = os.path.join(tree, "build-mac", "OpenSmash.app", "Contents", "MacOS", "ssbu")
    win = os.path.join(tree, "build", "ssbu.exe")
    linux = os.path.join(tree, "build-linux", "ssbu")
    if platform.startswith("linux"):
        return [linux, win, mac]
    if platform == "darwin":
        return [mac, win, linux]
    return [win, mac, linux]


def program(tree):
    for exe in programs(tree):
        if os.path.exists(exe):
            return exe
    return None


def link_commands(tree, jobs, platform=None):
    """The commands that link the game again with the turned-on mods' plugins, on this system: macOS's
    build_mac.py; on Linux the C written into build/ (recomp.py all --generate-only: recomp.py's own
    compile is the Windows one, clang-cl and the MSVC libraries, which a Linux PC does not have), then
    compiled and linked into build-linux/ssbu by build_linux.py, as tools/build_game.py's build does;
    on Windows recomp.py all, which compiles and links build/ssbu.exe."""
    platform = platform or sys.platform
    exefs = os.path.join(tree, "dump", "exefs")
    if platform == "darwin":
        return [[sys.executable, os.path.join(HERE, "mac", "build_mac.py"), "--port", tree, "--jobs", str(jobs)]]
    if platform.startswith("linux"):
        out = os.path.join(tree, "build-linux")
        import game_dll
        dll = ["--game-dll"] if os.path.exists(os.path.join(out, game_dll.SO)) else []   # (built that way before: kept)
        return [[sys.executable, os.path.join(HERE, "recomp.py"), "all", exefs, "--out", os.path.join(tree, "build"),
                 "--jobs", str(jobs), "--tree", tree, "--generate-only"],
                [sys.executable, os.path.join(HERE, "linux", "build_linux.py"), "--port", tree, "--out", out,
                 "--jobs", str(jobs), *dll]]
    return [[sys.executable, os.path.join(HERE, "recomp.py"), "all", exefs, "--out", os.path.join(tree, "build"),
             "--jobs", str(jobs), "--tree", tree, *(["--game-dll"] if windows_game_dll(tree) else [])]]


def windows_game_dll(tree):
    """Whether the Windows game is built as a program and its game library (build/ssbu_game.dll, tools/game_dll.py: a
    release install, v0.5.0 on): the library is there, or build/build_commit.txt names one (a plugin build of 0.5.x-0.5.10
    linked without it, leaving one ~1 GB ssbu.exe and no library - linked as a library again here), or the launcher
    names a release tag (OPENSMASH_RELEASE_TAG, as tools/install_opensmash.ps1's build). The plugin link keeps it so."""
    import game_dll
    build = os.path.join(tree, "build")
    if os.path.exists(os.path.join(build, game_dll.DLL)):
        return True
    try:
        with open(os.path.join(build, "build_commit.txt"), encoding="utf-8") as f:
            if any(line.split()[:1] == ["library"] for line in f):
                return True
    except OSError:
        pass
    return bool(re.match(r"^v\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?$", os.environ.get("OPENSMASH_RELEASE_TAG", "")))


def loading_marks(tree):
    """What a start of the game notes while it loads the shaders, and leaves if it ends before they are loaded (runtime/gpu_vk.c)."""
    folder, out = os.path.join(tree, "dump", "shadercache"), {}
    for n in bigdir.listdir(folder) if os.path.isdir(folder) else []:   # (os.listdir: 11 minutes in one install's folder, twice: bigdir.py)
        if n.endswith((".warm.warming", ".warm.at-driver")):
            try:
                with open(os.path.join(folder, n), "rb") as f:
                    out[os.path.join(folder, n)] = f.read()
            except OSError:
                pass
    return out


def put_back_marks(tree, before):
    """The plugins' test boot ended by itself, on a new PC in the middle of that loading: no start that failed. (Five in a row, and
    the game loads the menus' shaders alone. Every new install had one.)"""
    for path, now in loading_marks(tree).items():
        try:
            if path not in before:
                os.remove(path)
            elif now != before[path]:
                with open(path, "wb") as f:
                    f.write(before[path])
        except OSError:
            pass


class ProbeFell(RuntimeError):
    """The test start ran and ended with an error code: probe.log is that start's own (not after a timeout, or an error before it)."""


def probe(tree, log=print):
    """Start the game until its plugins have loaded (SSBU_SKYLINE_PROBE): what they add to the select
    screen goes to dump/skyline/csk.json. The window stays hidden. True if that changed."""
    exe, p = program(tree), Paths(tree)
    if not exe or not os.path.exists(p.list):
        return False
    with open(p.list, encoding="utf-8") as listed:
        if not listed.read().strip():
            return False
    # ARCropolis reads the mods itself. A checkout that previously applied them into
    # data.arc must restore the original archive before the first discovery boot:
    # the expanded native tables cannot be read by ARCropolis' share lookup builder.
    if os.path.isfile(os.path.join(tree, "skyline", "plugins", "libarcropolis.nro")):
        import mods
        view = mods.Tree(tree)
        if view.is_modded() and not (view.applied() or {}).get("arcropolis"):
            log("preparing the original game archive for ARCropolis (keeping the enabled mods)")
            mods.apply(view, log)
    path = os.path.join(p.skyline, "csk.json")

    def entries():   # (as data: a plugin's maps come out in a different order each start)
        try:
            with open(path, encoding="utf-8") as f:
                return json.load(f)
        except (OSError, ValueError):
            return None
    def outputs():   # (the files plugins' file callbacks are for, and what they made: dump/skyline/arc/*.out)
        out = {}
        for n in ["callbacks.txt"] + [os.path.join("arc", x) for x in sorted(os.listdir(os.path.join(p.skyline, "arc")))
                                       if x.endswith(".out")] if os.path.isdir(os.path.join(p.skyline, "arc")) else ["callbacks.txt"]:
            try:
                with open(os.path.join(p.skyline, n), "rb") as f:
                    out[n] = hashlib.sha256(f.read()).hexdigest()
            except OSError:
                pass
        return out
    before = entries(), outputs()
    # The discovery boot must not use the player's saves or an inherited native-mod/input
    # configuration. Start with fresh, empty data: no copied plugins, cache or save files.
    env = {k: v for k, v in os.environ.items() if not k.startswith("SSBU_")}
    env.update(SSBU_SKYLINE_PROBE="1", SDL_AUDIO_DRIVER="dummy", SSBU_CWD=tree,
               SSBU_TESTRUN="skyline-probe", SSBU_RB="0", SSBU_RUNAHEAD="0",
               SSBU_HEADLESS="1", SSBU_ERROR_DIALOG="0")
    quick = probe_quick(tree)
    if quick:
        env["SSBU_SKYLINE_PROBE_EARLY"] = "1"
    log("loading the plugins once, with no window, for their select-screen entries")
    probe_log = os.path.join(p.skyline, "probe.log")
    marks = loading_marks(tree)
    with tempfile.TemporaryDirectory(prefix="skyline-probe-") as data:
        env["SSBU_DATA_ROOT"] = data
        try:
            with open(probe_log, "w", encoding="utf-8") as output, \
                    counting(log, "testing the plugins in the game", PROBE_QUICK if quick else PROBE):
                ran = subprocess.run([exe, os.path.join(tree, "dump", "modules")], env=env,
                                     timeout=180, cwd=tree, stdout=output, stderr=subprocess.STDOUT)
        except subprocess.TimeoutExpired:
            raise RuntimeError("The plugin probe timed out (dump/skyline/probe.log)") from None
        if ran.returncode:
            raise ProbeFell(probe_failure(probe_log, ran.returncode))
    put_back_marks(tree, marks)
    return (entries(), outputs()) != before


def probe_quick(tree):
    """(SSBU_SKYLINE_PROBE_QUICK, on unless 0) Whether the test boot may end early: no turned-on mod brings a plugin of
    its own (the standard plugins alone - a new install, or mods without plugins). The runtime waited 60 s after the
    plugins' mains for ARCropolis to chainload the mods' plugins (runtime/hle_skyline.c probe_timer); with
    SSBU_SKYLINE_PROBE_EARLY it ends 1 s after the mods-mounted callbacks are done instead (~8 s into the boot), with
    the same entries, file outputs and ARCropolis caches. The two test boots of a first install were ~130 of its
    plugin check's ~150 s. A runtime without SSBU_SKYLINE_PROBE_EARLY waits the 60 s as before."""
    if os.environ.get("SSBU_SKYLINE_PROBE_QUICK", "1").strip() == "0":
        return False
    try:
        return all(mod.startswith("(standard) ") for mod, _source in turned_on(tree))
    except Exception:   # (the mods' state unreadable: the full wait, as before)
        return False


def probe_failure(probe_log, code):
    """The probe's error for the player: what probe.log shows when it is a known case, else its code. (0.6.2) HDR's
    plugin built for Smashline 2.0 on a game with Smashline 1.x stopped as "code 3" (Discord 15/12, E2)."""
    try:
        with open(probe_log, encoding="utf-8", errors="replace") as f:
            text = f.read()[-400_000:]
    except OSError:
        text = ""
    m = re.search(r"Failed to lookup '(smashline_\w+)'", text) or re.search(r"LookupSymbol (smashline_\w+): 0\b", text)
    if m:
        return (f"A plugin needs Smashline 2.0, and the game has an older Smashline ({m.group(1)} is missing). "
                "Press UPDATE PLUGINS (or PLAY HDR again): OpenSmash fetches Smashline 2.0.0 and builds it in. "
                f"(code {code}; dump/skyline/probe.log)")
    return f"The plugin probe failed (code {code}; dump/skyline/probe.log)"


def hdr_start_went_far(tree):
    """After a test start that fell (ProbeFell): it was in HDR mode, and had come to the title screen. The plugins have hooked
    the game and its fighter modules by then, so hooks.txt and patches.txt are whole and PLAY HDR need not stop for it: such a
    start fell right there where real ones do not (26/12, 2 of 3), and the player read "HDR couldn't start" after minutes of
    building. The modules' own lines are too early: load_nro prints them before the plugins hook the module (316 hooks and 154
    patches come after lua2cpp_common's). The title's line is HDR's own; without it the fall is an error, as before."""
    import mods
    if not mods.hdr_mode(mods.Tree(tree).load()):
        return False
    try:
        with open(os.path.join(tree, "dump", "skyline", "probe.log"), encoding="utf-8", errors="replace") as f:
            _, loaded, after = f.read().partition("[ro] loaded lua2cpp_item at ")
    except OSError:
        return False
    return bool(loaded) and "Transitioning to scene: 'TitleScene'" in after


def probe_and_apply(tree, log=print):
    """Probe, and apply the mods again while that changed what the plugins add (at most 3 times: the
    file callbacks need an apply for their input, a start for their output, an apply to put it in). With no mod turned on
    (a first install: the standard plugins alone) the apply puts nothing anywhere, so a second start would read what the
    first one read: once."""
    import mods
    if live(tree):
        return
    for _ in range(3):
        if not probe(tree, log):
            return
        log("the plugins' select-screen entries or file changes changed: applying the mods again")
        view = mods.Tree(tree)
        mods.apply(view, log)
        if not any(m.get("enabled") for m in view.load()["mods"].values()):
            return


def probe_hdr(tree, log=print):
    """After HDR's install, once for each release of it: a test start in HDR mode, so what its plugins hook and patch is
    listed and goes into the build's second link. The usual test start leaves them out (write_mods_list, write_list), and
    the first PLAY HDR ran without 138 hooks and 123 code patches, the second one behind another build. Nothing without
    HDR. The marker (hdr_only) goes on first, and off before the lists: a stop in between always leaves it or HDR's folders in
    mods.txt, and the launcher turns HDR mode off before any start that isn't HDR's (HdrInstall.cs MustLeave)."""
    import arc_workspace
    import hdr
    import mods
    t = mods.Tree(tree)
    version, note = hdr.installed(t), os.path.join(tree, "dump", "hdr", "plugins_tested.txt")
    # (any marker there already: HDR mode on, or an old version's, which holds every mod's switch: hdr.py _restore_legacy)
    if not version or t.load().get("hdr_only") or (os.path.exists(note) and open(note, encoding="utf-8").read() == version):
        return
    csk = os.path.join(tree, "dump", "skyline", "csk.json")   # (HDR mode's select-screen entries aren't Play's)
    kept = open(csk, encoding="utf-8").read() if os.path.exists(csk) else None

    def mode(on):
        if not on:
            arc_workspace.activate(tree, False, log)
        state = t.load()
        state.pop("hdr_only", None)
        if on:
            state["hdr_only"] = {"workspace": True, "mods": list(hdr.own_mods(t))}
        t.save(state)
        write_list(tree, log)
        write_mods_list(tree, log)
        if on:
            arc_workspace.activate(tree, True, log)
    try:
        mode(True)
        probe(tree, log)
        _write_text(note, version)
    except (RuntimeError, OSError, mods.Error) as e:   # (HDR is installed all the same: its next start asks for the build, as before)
        if isinstance(e, ProbeFell) and hdr_start_went_far(tree):   # (the lists are whole: nothing to repeat at the next build)
            _write_text(note, version)
            log(f"HDR's plugins are listed; their test start ended at the title screen ({e})")
        else:
            log(f"HDR's plugins could not be tested: {e}")
    finally:
        mode(False)
        if kept is not None:
            _write_text(csk, kept)


_BAR = re.compile(r"^\[[#-]+\]\s+(\d+)%\s+(.*?)\s*(?:\(\s*(.*?)\s*\))?\s*$")
# A plugin build relinking the game (main's hooks, the plugins, the link), before its own bar has a time left.
# (one guess for every PC: 3-4 min on a fast one; the build's own bar replaces it as soon as it has a time left)
RELINK = 180.0
# A test boot (probe): runtime/hle_skyline.c's probe_timer ends it a fixed 60 s after the plugins have loaded (the
# real ARCropolis), and getting there took about 5 s (i5-12600K). The game says nothing meanwhile: the bar goes by this.
PROBE = 65.0
PROBE_QUICK = 15.0   # (no mod plugin to chainload: probe_quick; about 9 s on a Ryzen 5 3600)
_CHAIN = None


def chain():
    """This run's one bar (progress.Chain) across every program run_logged starts: the Mods app's
    bar follows one command (os_mods.py build), so it does not start over at each program."""
    global _CHAIN
    if _CHAIN is None:
        _CHAIN = progress.Chain()
    return _CHAIN


@contextlib.contextmanager
def counting(log, label, seconds, every=2.0):
    """While a program of known length runs and prints nothing (the test boot), the bar goes on by its time,
    a line every `every` seconds: `label — percent%, time left`, as run_logged's."""
    whole, stop, t0 = chain(), threading.Event(), time.time()
    whole.start(0.0)

    def tick():
        while not stop.wait(every):
            spent = time.time() - t0
            frac, left = whole.update(min(spent / seconds, 0.99), max(seconds - spent, 5.0))
            log(f"{label} — {int(frac * 100)}%, {progress.left_text(frac, left)}")
    thread = threading.Thread(target=tick, daemon=True)
    thread.start()
    try:
        yield
    finally:
        stop.set()
        thread.join()


def run_logged(cmd, log, keep=60, later=None):
    """Run the game's build with its output in `log` (the Mods app's window and manager.log - its
    pythonw.exe has no console, and a failed build said nothing of why): what reads as a problem as
    it comes, and when it fails, its last `keep` lines. Each progress line becomes
    `what it is doing — percent%, time left`, the percent and the time left being the whole run's
    (chain(); `later`: seconds estimated for what comes after this program), so a bar can follow it."""
    proc = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding="utf-8",
                            errors="replace", bufsize=1)
    whole = chain()
    whole.start(later)
    tail, detail = [], "building the game"
    for line in proc.stdout:
        line = line.rstrip()
        if not line:
            continue
        tail = (tail + [line])[-keep:]
        bar = _BAR.match(line.strip())
        if bar:
            detail = (bar.group(3) or detail).strip()   # (its last line, "100%  done", names nothing)
            frac, left = whole.update(int(bar.group(1)) / 100, progress.seconds_left(bar.group(2) or ""))
            log(f"{detail} — {int(frac * 100)}%, {progress.left_text(frac, left)}")
        elif re.search(r"error|failed|warning: .*(undeclared|implicit)|did not compile|LNK\d", line, re.I):
            log(line[:400])
        elif re.search(r"generating its C|C up to date|modules reused|linking the|applying the mods", line, re.I):
            log(line[:300])
    rc = proc.wait()
    if rc:
        log(f"the build stopped (code {rc}); its last lines:")
        for line in tail:
            log("  " + line[:400])
    return rc


def dll_path(tree, name):
    """Where a mod plugin's translated code is kept."""
    return os.path.join(tree, "build", "plugins", name + ".dll")


def dll_current(tree, name):
    """Whether that file is newer than the plugin's C and its objects."""
    dll = dll_path(tree, name)
    folder = os.path.join(tree, "build", "nro", name)
    table = os.path.join(folder, "g_module.c")
    nro = os.path.join(tree, "dump", "nro", name + ".nro")
    if not os.path.isfile(dll) or not os.path.isfile(table) or c_stale(table):
        return False
    newest = max(os.path.getmtime(table), os.path.getmtime(nro) if os.path.isfile(nro) else 0)
    try:
        for n in os.listdir(folder):
            if n.endswith(".obj"):
                newest = max(newest, os.path.getmtime(os.path.join(folder, n)))
    except OSError:
        return False
    return os.path.getmtime(dll) >= newest


_BIND = """\
#include <windows.h>
#include "module.h"
/* A moveset that catches a C++ exception calls this. It lives in the game too; the plugin's
 * own file needs a copy or the plugin does not link. */
int rt_eh_filter(struct _EXCEPTION_POINTERS *e, u64 sp, u64 lp) {{
    EXCEPTION_RECORD *r = e->ExceptionRecord;
    if (r->ExceptionCode != 0xE0E4C5A0u || r->NumberParameters < 2) return 0;
    return r->ExceptionInformation[0] == lp && (r->ExceptionInformation[1] == sp || sp == ~0ull) ? 1 : 0;
}}
extern const RtModule rt_module_{name};
static GuestFn *(*plugin_lookup)(u64);
static GuestFn *(*plugin_lookup_cached)(u64, RtCache *);
static void (*plugin_trap)(Cpu *, u64, const char *);
static void (*plugin_svc)(Cpu *, u32);
GuestFn *rt_lookup(u64 addr) {{ return plugin_lookup(addr); }}
GuestFn *rt_lookup_cached(u64 addr, RtCache *cache) {{ return plugin_lookup_cached(addr, cache); }}
void rt_trap(Cpu *c, u64 pc, const char *why) {{ plugin_trap(c, pc, why); }}
/* A plugin whose code makes a system call (an svc: Raichu's svcQueryMemory) calls this. */
void rt_svc(Cpu *c, u32 number) {{ plugin_svc(c, number); }}
#ifdef SSBU_STORE_MARKS   /* (its stores set the game's marks, runtime/recomp.h rt_mark: host.c asks) */
__declspec(dllexport) const int ssbu_store_marks = 1;
#endif
__declspec(dllexport) const RtModule *ssbu_plugin_module(void) {{ return &rt_module_{name}; }}
__declspec(dllexport) void ssbu_plugin_bind(GuestFn *(*lookup)(u64), GuestFn *(*lookup_cached)(u64, RtCache *),
                                            void (*trap)(Cpu *, u64, const char *), void (*svc)(Cpu *, u32)) {{
    plugin_lookup = lookup; plugin_lookup_cached = lookup_cached; plugin_trap = trap; plugin_svc = svc;
}}
"""


def warn_old_compiler(log):
    """(Windows) Said before a plugin is compiled, or the game is linked again with one: the compiler is too old for it
    (cc.MIN_CLANG). It goes on: a plugin that needs nothing newer still compiles. True when it is too old. This program is
    run by itself (the installer's last step, the Mods app), so build_game.py's check of the compiler does not cover it."""
    if os.name != "nt":
        return False
    import cc
    old = cc.too_old()
    if old:
        log(f"WARNING: {old}")
    return bool(old)


def cache_mod_plugins(tree, jobs, log=print, quiet=False):
    """Compile each turned-on mod's plugin into build/plugins/<name>.dll and list those files.
    The standard plugins stay in the program. Returns the module names that translated."""
    if os.name != "nt":   # (macOS and Linux load no plugin DLLs: a mod's plugin is compiled into the program,
        return []         # which game_link_reason links again for: unbuilt_mod_plugin)
    if live(tree):   # (the game reads each plugin.nro as it is)
        return []
    import cc
    import recomp
    p = Paths(tree)
    out_dir = os.path.join(tree, "build", "plugins")
    os.makedirs(out_dir, exist_ok=True)
    ready, old = [], None   # (old: whether the compiler is too old, looked at once, when there is something to compile)
    for mod, source in turned_on(tree):
        if mod.startswith("(standard) "):
            continue
        record = load_record(p)
        _build_id, name = module_of(p, source, record, mod_slug(mod))
        folder = os.path.join(tree, "build", "nro", name)
        if not os.path.isfile(os.path.join(folder, "manifest.tsv")):
            log(f"{mod}: {name} has no C yet")
            continue
        if not dll_current(tree, name):
            if old is None:
                old = warn_old_compiler(log)
            log(f"translating {name}")
            if not recomp.compile_dir(folder, max(1, jobs)):
                log(f"{name}: this plugin did not compile, so its mod will not run" +
                    (" (the compiler is too old: the WARNING above says how to mend it)" if old else ""))
                continue
            bind = os.path.join(out_dir, name + "_bind.c")
            text = _BIND.format(name=name)
            if not os.path.isfile(bind) or open(bind, encoding="utf-8").read() != text:
                with open(bind, "w", encoding="utf-8", newline="\n") as f:
                    f.write(text)
            obj = bind[:-2] + ".obj"
            r = subprocess.run(cc.compile_command(bind, obj, "/O1", cc.GAME_CFLAGS), capture_output=True, text=True)
            if r.returncode:
                log(f"{name}: the plugin loader did not compile\n{(r.stdout + r.stderr)[:1500]}")
                continue
            objs = sorted(os.path.join(folder, n) for n in os.listdir(folder) if n.endswith(".obj"))
            objs.append(obj)
            try:
                cc.link_library(objs, dll_path(tree, name))
            except RuntimeError as e:
                log(f"{name}: the plugin did not link\n{e}")
                continue
            log(f"{name}: saved ({os.path.getsize(dll_path(tree, name)):,} bytes)")
        else:
            if not quiet:
                log(f"{name}: already translated")
        ready.append(name)
    listed = "".join(f"build/plugins/{n}.dll\n" for n in ready)
    path = os.path.join(p.skyline, "plugin_dlls.txt")
    old = open(path, encoding="utf-8").read() if os.path.exists(path) else ""
    if listed != old:
        with open(path, "w", encoding="utf-8", newline="\n") as f:
            f.write(listed)
    return ready


def unbuilt_standard(tree):
    """A community plugin in skyline/plugins whose file is not the one compiled into the game, or None.
    A moveset's plugin.nro is not one of these: that file is refreshed as its own DLL."""
    p = Paths(tree)
    record = load_record(p)
    for _label, source in standard(tree):
        base = os.path.basename(source)
        if base.lower() in NATIVE:
            continue
        try:
            entry = record.get(nro_build_id(source))
        except ValueError:
            continue
        name = entry["module"] if entry else None
        placed = os.path.join(p.nro, name + ".nro") if name else ""
        if not name or not built_in(tree, name) or not os.path.isfile(placed) or not filecmp.cmp(source, placed, shallow=False):
            return f"the plugin {base} isn't in the game"
    return None


def unbuilt_mod_plugin(tree):
    """macOS and Linux: a turned-on mod's plugin the program doesn't have compiled in, or None (on
    Windows each is its own DLL, which the game loads at start: cache_mod_plugins)."""
    record = load_record(Paths(tree))
    for mod, source in turned_on(tree):
        if mod.startswith("(standard) "):
            continue
        try:
            entry = record.get(nro_build_id(source))
        except ValueError:
            continue
        name = entry["module"] if entry else None
        if not name or not built_in(tree, name):
            return f"{mod}'s plugin isn't in the game"
    return None


def unfinished(tree):
    """macOS: the last build was killed between its link and the app's signature (tools/mac/build_mac.py UNFINISHED). What is in the
    program's place then is newer than everything, and may be the few KB signing.py puts there."""
    # (only there: no build of another system takes the mark away from a folder brought from a Mac)
    return sys.platform == "darwin" and os.path.exists(os.path.join(tree, "build-mac", "ssbu.unfinished"))


def any_mod_on(tree):
    import mods
    t = mods.Tree(tree)
    return bool(mods.seen(t, t.load()))


def standard_needed(tree):
    """Whether the game here needs every standard plugin (tools/std_plugins.py). macOS and Linux: their installers fetch
    none, and the game without mods needs none; the build for a mod fetches them."""
    return os.name == "nt" or any_mod_on(tree)


def changed_source(tree, exe, than=None, skip=None, by_date=False):
    """Why a file of runtime/ or tools/ that goes into the program (all but skip: NOT_BUILT) means exe must be built
    again, or None. A file newer than exe (than: another time), whose content is not what exe was linked from
    (tools/build_commit.py load_inputs); without that record, or by_date, any newer one."""
    import build_commit
    than = os.path.getmtime(exe) if than is None else than
    skip = NOT_BUILT if skip is None else skip
    files = None if by_date else build_commit.load_inputs(exe)
    for rel, path in build_commit._listed(tree):
        if rel.startswith(skip) or os.path.getmtime(path) <= than:
            continue
        if files is None:
            return f"{rel} is newer than the game"
        if not build_commit.unchanged(tree, rel, files):
            return f"{rel} changed since the game was built"
    return None


def game_link_reason(tree, mods=True):
    """Why the program itself must be linked again, or None. On Windows a mod plugin's own file is not
    a reason: the game loads that at start. On macOS and Linux it is compiled into the program.
    mods=False (Play without mods): only what the game and the community plugins need, not the mods'
    plugins or the hook points and code patches the plugins asked for (the lists don't say whose)."""
    exe = program(tree)
    if not exe:
        return "the game isn't built"
    if unfinished(tree):
        return "the last build was stopped before its end"
    built = os.path.getmtime(exe)
    why = changed_source(tree, exe)
    if why:
        return why
    p = Paths(tree)
    alive = live(tree)
    patches = os.path.join(p.skyline, "patches.txt")
    if mods and not alive and os.path.exists(patches) and os.path.getmtime(patches) > built:
        return "dump/skyline/patches.txt is newer than the game"
    import std_plugins
    needed = os.name == "nt" or (mods and standard_needed(tree))
    for name, plugin in std_plugins.PLUGINS.items():
        if needed and plugin[5] == "runs" and not os.path.exists(os.path.join(std_plugins.folder(tree), name)):
            return f"{name} isn't fetched"
    for name in std_plugins.outdated(tree):   # (0.6.2: Smashline 1.6 where 2.0 is OpenSmash's - HDR's plugin needs it)
        return f"{name} {std_plugins.PLUGINS[name][0]} isn't fetched (an older release is there)"
    if alive:   # (a plugin's own file is what runs, whatever it hooks: no reason to link)
        return None
    missing = unbuilt_standard(tree) or (unbuilt_mod_plugin(tree) if mods and os.name != "nt" else None)
    if missing:
        return missing
    listed = os.path.join(p.skyline, "plugins.txt")
    names = [l.split("#")[0].strip() for l in open(listed, encoding="utf-8")] if os.path.exists(listed) else []
    dynamic = set()
    if os.name == "nt":
        dlls = os.path.join(p.skyline, "plugin_dlls.txt")
        if os.path.isfile(dlls):
            with open(dlls, encoding="utf-8") as listed:
                dynamic = {os.path.splitext(os.path.basename(line.strip()))[0] for line in listed if line.strip()}
    for name in names:
        if name and name not in dynamic and not built_in(tree, name):
            return f"the standard plugin {name} isn't in the game"
    if mods and stale_hooks(tree):
        if set(stale_hooks(tree)) <= set(unknown_hooks(tree)):
            return "not known whether a plugin's hook reaches every call in this build of the game"
        if set(stale_hooks(tree)) <= set(copied_hooks(tree)):
            return "a plugin hooks a function the game copied into its callers"
        return "a plugin hooks a function the game has no slot for"
    return None


CHECK_OPEN = os.path.join("dump", "skyline", "check_open.txt")


def says_when_cut(build):
    """A file for as long as build runs (CHECK_OPEN; tools/install_opensmash.ps1 writes it too, before the game's own build). A
    launcher or PC closed in the middle leaves it, and the update that goes on finds the game itself current: without it the
    plugins' test start and the build it may ask for were never made up for (27/12). A build that ends by itself, also with an
    error, takes it away. Read on Windows alone: the other installers make no such check."""
    @functools.wraps(build)
    def run(tree, *args, **kw):
        path = os.path.join(tree, CHECK_OPEN)
        try:
            open(path, "w").close()   # (no dump/skyline yet: no plugin either)
        except OSError:
            pass
        try:
            code = build(tree, *args, **kw)
        except Exception:
            _check_ended(path)
            raise
        _check_ended(path)   # (not after Ctrl+C or a step that said to stop: that is no end of it)
        return code
    return run


def _check_ended(path):
    try:
        os.remove(path)
    except OSError:
        pass


@says_when_cut
def build(tree, jobs, log=print, again=True):
    """Translate each turned-on mod plugin into its own file (Windows; on macOS and Linux it is linked
    into the program). Link the game only when a plugin it should have is missing, the runtime
    changed, or a plugin's inline hook or code patch is not in it.
    A function hook is patched into that one function when the game starts."""
    global _CHAIN
    if again:   # (a bar of its own: the Mods app runs every build in one process, and would start at the last one's end)
        _CHAIN = progress.Chain()
    alive = live(tree)
    chain().later = (RELINK if game_link_reason(tree) else 0.0) + (0.0 if alive else PROBE)   # (the bar: a relink, then a test boot)
    sync(tree, log, jobs)
    cache_mod_plugins(tree, jobs, log)
    reason = game_link_reason(tree)
    if reason:
        exefs = os.path.join(tree, "dump", "exefs")
        # (recomp.py all writes again the C of a module whose hooks or code patches changed - its fingerprint
        # has them - so writing it here first was done twice: main's, the biggest. macOS's link, build_mac.py,
        # writes no C: there it is written here.)
        for mod in stale_hooks(tree) if sys.platform == "darwin" else ():
            log(f"writing {mod}'s C again")
            src = os.path.join(exefs, mod) if mod in ("main", "subsdk0", "sdk") else os.path.join(tree, "dump", "nro", mod + ".nro")
            out = os.path.join(tree, "build", mod) if mod in ("main", "subsdk0", "sdk") else os.path.join(tree, "build", "nro", mod)
            if run_logged([sys.executable, os.path.join(HERE, "mac", "gen_mac.py"), "build", src, "--out", out, "--jobs", str(jobs), "--tree", tree], log):
                raise SystemExit(f"tools/mac/gen_mac.py build {mod} failed")
        log(f"linking the game once ({reason})")
        warn_old_compiler(log)   # (a standard plugin, ARCropolis, is compiled here)
        for cmd in link_commands(tree, jobs):
            log(" ".join(cmd))
            rc = run_logged(cmd, log, later=0.0 if alive else PROBE)
            if rc:
                return rc
    else:
        log("the plugins run from their own files: nothing to build" if alive else
            "the mod plugins are translated; the game itself was left as it is")
    if alive:   # (no hook can be missing, and the plugins add their characters as they load: no test start)
        return 0
    try:
        probe_and_apply(tree, log)
    except ProbeFell as e:
        if not hdr_start_went_far(tree):
            raise
        log(f"the test start in HDR mode ended at the title screen, after all plugins had hooked the game: the build goes on ({e})")
    if again:
        probe_hdr(tree, log)
    if again and (stale_hooks(tree) or game_link_reason(tree)):
        log("the plugins asked for more hook points: building once more")
        return build(tree, jobs, log, again=False)
    _note_left(tree)
    return 0


# What isn't part of the game's program: an update that changes only these needs no build (the Mods
# app's files are read as it runs; the tools here run as they are)
NOT_BUILT = ("tools/modmanager/", "tools/weblauncher/", "tools/app_window.py", "tools/linux/askpass.sh",
             "tools/dev/", "tools/mods.py", "tools/os_mods.py", "tools/progress.py", "tools/std_plugins.py",
             "tools/csk.py", "tools/miis.py", "tools/unlock_all.py", "tools/install_opensmash.ps1", "tools/install_windowsmash.ps1",
             "tools/update.py", "tools/arc.py", "tools/prc.py", "tools/msbt.py",
             "tools/skyline.py", "tools/shader_aot.py", "tools/find_python.bat", "tools/hdr.py", "tools/hdr_motion.py", "tools/hdr_menu.py",
             "tools/arc_workspace.py", "tools/nro_repair.py", "tools/boot_c.py",
             # (run on their own, beside the game or before and after its build: nothing of them is in the program)
             "tools/hdr_queue.py", "tools/hdr_pin.json", "tools/https.py", "tools/online_files.py", "tools/discord_fetch.py",
             "tools/data_location.py", "tools/complete_save_masks.py", "tools/fighter_mod.py", "tools/fighter_skin.py",
             "tools/css_layout.py", "tools/shader_prewarm_list.py", "tools/shaderaot.c", "tools/trim.py")
# (0.6.2) Another system's build files are not part of this one's program: 0.6.1 changed tools/linux/ only (and runtime
# sources under #ifdef __linux__), and every Windows game was rebuilt for it. runtime/*.c stay: they build everywhere.
OTHER_SYSTEMS = {"windows": ("tools/linux/", "tools/mac/", "runtime/linux/", "runtime/macos/",
                             "tools/localization.py"),   # (only the table it makes; the others make their font with it)
                 "macos": ("tools/linux/",),
                 "linux": ("tools/mac/", "runtime/macos/")}
_EVERYWHERE = NOT_BUILT
NOT_BUILT += OTHER_SYSTEMS["windows" if os.name == "nt" else "macos" if sys.platform == "darwin" else "linux"]
# (SSBU_UPDATE_GATE, on unless 0) Nor these: the commit the sources are at, which the installer's updater writes last,
# so at EVERY update (tools/install_opensmash.ps1 Update-FromZip) - with it, an update that changed only the launcher
# rebuilt: build_game.py's steps, the plugins built in again and their test boot (a minute or more) - and the
# launchers', the releases' and the prebuilt runtime's own tools. 0: only the list above, as before.
NOT_BUILT_UPDATE = ("tools/source_version.txt", "tools/release/", "tools/build_avalonia.", "tools/build_launcher.ps1",
                    "tools/publish_avalonia.py", "tools/rebuild_avalonia_after_update.", "tools/rebuild_launcher_after_update.ps1",
                    "tools/rebuild-all.ps1", "tools/find_python.ps1", "tools/launcher.ps1", "tools/launcher_fetch.py", "tools/make_recomplauncher_zip.py",
                    "tools/recomplauncher_prepare.ps1", "tools/runtime_fetch.py", "tools/yuzu_client.ps1",
                    "tools/yuzu_client_deps.py", "tools/latency_trace.py", "tools/runahead_trace.py",
                    "tools/Unlock-All-Fighters.ps1")
if os.environ.get("SSBU_UPDATE_GATE", "1").strip() != "0":
    NOT_BUILT += NOT_BUILT_UPDATE
    _EVERYWHERE += NOT_BUILT_UPDATE
# (the launcher writes these at its first opening, after the build)
_WRITTEN = tuple(f"tools/{system}/{name}" for system in ("mac", "linux") for name in ("install.sh", "play.sh"))
NOT_BUILT += _WRITTEN
_EVERYWHERE += _WRITTEN


def not_built(system):
    """NOT_BUILT of a build for "windows", "linux" or "macos"."""
    return _EVERYWHERE + OTHER_SYSTEMS[system]


def plugin_refresh_reason(tree):
    """Why a turned-on mod's plugin DLL has to be made again, or None. A replaced plugin.nro
    (new bytes, or a build id that has no DLL yet) is this. The game program is left as it is."""
    import mods
    if live(tree):
        return None
    t = mods.Tree(tree)
    state = t.load()
    for n in state["order"]:
        if state["mods"][n].get("enabled"):
            for s in plugin_state(tree, n, mods.plugins(os.path.join(t.mods, n))):
                if s["module"]:
                    if not s["built"]:
                        return f"{n}'s plugin isn't translated yet"
                elif s["built"] is None:
                    return f"{n}'s plugin isn't recompiled yet"
    return None


def needs_build(tree):
    """Why the game's program needs building again, or None: it's missing, a file that goes into it
    (the runtime, the recompiler, the build's tools, the plugins' hook lists) is newer than it, a
    standard plugin isn't fetched, or a plugin that runs isn't compiled in (current)."""
    programs = [os.path.join(tree, "build-mac", "OpenSmash.app", "Contents", "MacOS", "ssbu"), os.path.join(tree, "build", "ssbu.exe"),
                os.path.join(tree, "build-linux", "ssbu")]
    exe = max((x for x in programs if os.path.exists(x)), key=os.path.getmtime, default=None)
    if not exe:
        return "it isn't built"
    if unfinished(tree):
        return "the last build was stopped before its end"
    built = os.path.getmtime(exe)
    # (SSBU_BUILD_COMMIT_CHECK, on unless 0) the commit build/ssbu.exe says it was built from, against the sources':
    # an update whose build was skipped or failed left a program its dates call current (tools/build_commit.py)
    import build_commit
    why = build_commit.reason(tree, os.path.join(tree, "build", "ssbu.exe"))
    if why:
        return why
    # (0.6.2, BFDDE6B5) a module dump/nro/bases.txt lists whose file is gone: the build takes it out again
    # (tools/nro_repair.py), so "Verify files" and an update do not skip the build and leave it missing
    import nro_repair
    gone = nro_repair.missing(os.path.join(tree, "dump", "nro"))
    if gone:
        return f"dump/nro/{gone[0]}.nro is missing" + (f" (and {len(gone) - 1} more)" if len(gone) > 1 else "")
    why = changed_source(tree, exe)
    if why:
        return why
    p = Paths(tree)
    patches = os.path.join(p.skyline, "patches.txt")
    if not live(tree) and os.path.exists(patches) and os.path.getmtime(patches) > built:
        return "dump/skyline/patches.txt is newer than it"
    import std_plugins
    for name, plugin in std_plugins.PLUGINS.items():
        if plugin[5] == "runs" and not os.path.exists(os.path.join(std_plugins.folder(tree), name)):
            return f"{name} isn't fetched"
    for name in std_plugins.outdated(tree):   # (0.6.2: Smashline 1.6 where 2.0 is OpenSmash's - HDR's plugin needs it)
        return f"{name} {std_plugins.PLUGINS[name][0]} isn't fetched (an older release is there)"
    return plugin_refresh_reason(tree) or game_link_reason(tree)


def status(tree):
    p = Paths(tree)
    names = open(p.list, encoding="utf-8").read().split() if os.path.exists(p.list) else []
    if not names:
        print("no plugins listed")
    for n in names:
        print(f"{n}: {'built in' if built_in(tree, n) else 'NOT built in yet'}")
    for mod, offs in sorted(hook_targets(p).items()):
        print(f"hooks in {mod}: " + " ".join(f"{o:#x}" for o in sorted(offs)))


if __name__ == "__main__":
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    tree = os.path.abspath(arg("--tree", ROOT))
    if sys.argv[1] == "sync":
        sync(tree, jobs=int(arg("--jobs", str(default_jobs()))), c_later="--c-later" in sys.argv)
    elif sys.argv[1] == "bases":   # (the game's own fighter modules named and placed, dump/nro/bases.txt: build_game.py
        import recomp as generator   # plugins_first. Not a command of recomp.py: its bytes are in every module's stamp)
        generator.nro_modules()
    elif sys.argv[1] == "build":
        sys.exit(build(tree, int(arg("--jobs", str(default_jobs())))))
    elif sys.argv[1] == "status":
        status(tree)
    elif sys.argv[1] == "probe":   # (the plugins' select-screen entries again, and the mods applied if they changed)
        probe_and_apply(tree)
    elif sys.argv[1] == "uptodate":
        why = needs_build(tree)
        print(f"the game needs a build: {why}" if why else "the game is up to date: no build needed")
        sys.exit(1 if why else 0)
    else:
        sys.exit(__doc__)
