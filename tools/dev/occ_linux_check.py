#!/usr/bin/env python3
"""OpenSmash's own compiler (tools/occ_opt.c) on a Linux PC: everything there is to prove and to measure, in one command that can be stopped and run again.

Usage: occ_linux_check.py --work DIR [--jobs N] [--save DIR] [--steps compiler,exceptions,...] [--again STEP] [--want FILE] [--clang] [--pairs 3] [--seconds 60]
       occ_linux_check.py --make-list          (on any system: writes tools/dev/occ_linux_objects.tsv, by this source)
       occ_linux_check.py --make-build-list DIR   (writes tools/dev/occ_linux_build.tsv, from DIR/build as SSBU_OCC_SYSTEM=linux recomp.py all --generate-only made it)

Run it in an OpenSmash folder set up by install-opensmash.sh (its dump/ and its tools: --skip-build --no-update is enough), with nothing else at work. The steps, each written down in
<work>/done.json when it has passed, and skipped then (--again: this one once more); the first that fails ends it (but for stack and same-build):
  stack       what the rollback saves of a thread's stack (tools/dev/stacktest.c): with the top runtime/linux/win32.c had until 0.6.4-rc.3 the system's own
              thread data must be found in it, with today's none.
  compiler    tools/occ_opt.c compiled here by the system's clang writes, for whole modules and both instruction sets, the very objects that were
              checked on Windows (occ_linux_objects.tsv: their SHA-256; occsweep.py --sysv 1 runs that code).
  exceptions  occ_linux_eh.py: guest exceptions through mixed chains of occ's, clang's and C++ frames, with the system's own unwinder; its --faults too.
  build-occ   the game with our compiler, <work>/occ/build-linux/ssbu, and what it took.
  same-build  its generated C and our objects, module by module, are those the same source made on Windows (occ_linux_build.tsv: SHA-256).
  build-clang (--clang) the game by clang alone (SSBU_OCC=0), hours on a small PC: a stopped build goes on where it was.
  fight       one scripted, repeatable fight (docs/TESTING-RUNS.md) twice: the same fight, frame for frame; and the same as --want's, the fight hash of the
              same fight run on another PC (<work>/fight_occ0.hash there), and as clang's own two runs with --clang.
  speed       (--clang) the same fight as fast as it goes, in turns (occ, clang, clang, occ, ...): the frames' times and the processor time a frame.
Without --jobs: as many as tools/build_game.py takes for this PC's memory and processors.
--save: a folder with save/ in it (python3 tools/dev/rb_bench.py save DIR makes it from a save that has been to the main menu); fight and speed need it.
What to send back: <work>/report.txt (no names, no paths outside the work folder, no address)."""
import hashlib
import json
import os
import platform
import shutil
import statistics
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
TOOLS = os.path.dirname(HERE)
ROOT = os.path.dirname(TOOLS)
sys.path[:0] = [TOOLS, HERE]
LIST = os.path.join(HERE, "occ_linux_objects.tsv")
MODULES = ("lua2cpp_mario", "lua2cpp_common", "subsdk0", "sdk", "main")
BUILT = os.path.join(HERE, "occ_linux_build.tsv")
STEPS = ("stack", "compiler", "exceptions", "build-occ", "same-build", "build-clang", "fight", "speed")
CLANG_STEPS = ("build-clang", "speed")   # (only with --clang, or named in --steps)
FIGHT = """@fight 520
60:SRIGHT/50 10:A 25:A 40:SLEFT/50 10:B 40:X 30:SLEFT/30 10:A 40:SRIGHT/20 5:A 60:Y/4 20:A 40:SDOWN/20 10:X
60:SRIGHT/50 10:A 25:A 40:SLEFT/50 10:B 40:X 30:SLEFT/30 10:A 40:SRIGHT/20 5:A 60:Y/4 20:A 40:SUP/6 10:X """
MENUS = "@movie 60 @until:2500-9000/30:A/120 60:SUP/30 20:SLEFT/18 30:A 90:PLUS 100:A @untilmark:module:lua2cpp_fox:A+PLUS/40/6 "   # (tools/dev/stutter_run.py's)


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def objects(name, isas=("avx2", "x86-64-v2")):
    """[(instruction set, functions, SHA-256 of the Linux object)] of a whole module, as occ_opt.c in this folder writes it."""
    import cc
    import occ_opt
    import recomp
    from eh import landing_pads
    from lift import Lifter
    from nso import Module
    from occtest import as_built
    dump = os.path.join(ROOT, "dump") if arg("--dump") is None else arg("--dump")
    path = next(p for p in (os.path.join(dump, "exefs", name), os.path.join(dump, "nro", name + ".nro")) if os.path.exists(p))
    base = recomp.MODULES.get(name) or 0x7200000000   # (a script module's own address depends on what else is installed)
    mod = Module(path)
    found, funcs = recomp.functions(mod)
    lifter = Lifter(bytes(mod.image).ljust((len(mod.image) + 3) & ~3, b"\0"), set(found), base, pads=landing_pads(mod), **as_built(dump, mod, name, base, found, funcs))
    some = [(a, z // 4 * 4) for a, z in funcs if z >= 4]
    module, out = occ_opt.Module(lifter, some, [a for a, _z in funcs]), []
    module.sysv = module.elf = True
    was, tmp = cc.ISA, os.path.join(os.path.abspath(arg("--work", ".")), name + ".tmp.o")
    try:
        for cc.ISA in isas:
            done = module.compile(some, tmp)[0]
            with open(tmp, "rb") as f:
                out.append((cc.ISA, len(done), hashlib.sha256(f.read()).hexdigest()))
    finally:
        cc.ISA = was
        if os.path.exists(tmp):
            os.remove(tmp)
    with open(path, "rb") as f:
        return hashlib.sha256(f.read()).hexdigest(), out


def make_list():
    import occ_opt
    rows = [f"# tools/dev/occ_linux_check.py: the Linux objects of whole modules, by tools/occ_opt.c {occ_opt.digest()}: module, its file's SHA-256, instruction set, functions, the object's SHA-256."]
    for name in MODULES:
        sha, some = objects(name)
        rows += ["\t".join((name, sha, isa, str(n), h)) for isa, n, h in some]
        print(name, some, flush=True)
    with open(LIST, "w", encoding="ascii", newline="\n") as f:
        f.write("\n".join(rows) + "\n")


def stored(path):
    """An object's bytes, also where the build keeps it compressed after the link (tools/linux/objstore.py)."""
    if os.path.exists(path):
        with open(path, "rb") as f:
            return f.read()
    sys.path.append(os.path.join(TOOLS, "linux"))
    import objstore
    with open(path + objstore.END, "rb") as f:
        return objstore.codec()[1](f.read())


def ours(folder, isa):
    """How many objects of our compiler a module's folder has for this instruction set, plain or stored compressed; 0 when one its list names is not there whole."""
    import occ_build
    listing = os.path.join(folder, occ_build.LISTING)
    rows = [x.split("\t") for x in open(listing, encoding="ascii").read().splitlines()] if os.path.exists(listing) else []
    try:
        return len(rows) if all(row[2] == isa and len(stored(os.path.join(folder, row[0]))) == int(row[1]) for row in rows) else 0
    except OSError:
        return 0


def built(build):
    """{module: (its file's SHA-256, its base, instruction set, objects, SHA-256 of our objects, C files, SHA-256 of the C)} of a build folder of Linux."""
    import occ_build
    import recomp
    out = {}
    paths = recomp.module_paths(os.path.join(ROOT, "dump", "exefs") if arg("--dump") is None else os.path.join(arg("--dump"), "exefs"))
    for name, path in paths.items():
        folder = next((d for d in (os.path.join(build, name), os.path.join(build, "nro", name)) if os.path.exists(os.path.join(d, "manifest.tsv"))), None)
        if not folder:
            continue
        with open(os.path.join(folder, "manifest.tsv")) as f:
            code = sorted([x.split("\t")[0] for x in f if x.strip()] + ["g_module.c"])
        listing = os.path.join(folder, occ_build.LISTING)
        rows = [x.split("\t") for x in open(listing, encoding="ascii").read().splitlines()] if os.path.exists(listing) else []
        sums = []
        for names in (sorted(x[0] for x in rows), code):
            h = hashlib.sha256()
            for n in names:
                data = stored(os.path.join(folder, n))
                h.update(n.encode() + b"\0" + hashlib.sha256(data.replace(b"\r\n", b"\n") if n.endswith(".c") else data).digest())
            sums.append((len(names), h.hexdigest()))
        with open(path, "rb") as f:
            sha = hashlib.sha256(f.read()).hexdigest()
        out[name] = (sha, f"{recomp.base_of(path):x}", rows[0][2] if rows else "-", str(sums[0][0]), sums[0][1], str(sums[1][0]), sums[1][1])
    return out


def make_build_list(tree):
    import occ_opt
    with open(BUILT, "w", encoding="ascii", newline="\n") as f:
        f.write(f"# tools/dev/occ_linux_check.py: the Linux build's C and objects, by tools/occ_opt.c {occ_opt.digest()}: module, its file's SHA-256, its address, "
                "instruction set, our objects, their SHA-256, C files, their SHA-256.\n")
        for name, row in sorted(built(os.path.join(tree, "build")).items()):
            f.write("\t".join((name, *row)) + "\n")


def lists(tree=ROOT):
    """The hook points and code patches of the standard plugins in <tree>/dump/skyline, which are part of the game's C (tools/skyline_seed), as the installer's
    plugin step leaves them: added when that step has not run yet. What to say about it, or None."""
    import skyline
    p = skyline.Paths(tree)

    def count():
        n = 0
        for name in ("hooks.txt", "patches.txt"):
            path = os.path.join(p.skyline, name)
            n += len(open(path, encoding="utf-8").read().splitlines()) if os.path.exists(path) else 0
        return n
    before = count()
    if not skyline.standard(p.tree):
        return "NOTE: no standard plugins in skyline/plugins: the installer's plugin step has not run, and the game's C is without their hook points (same-build will differ)"
    skyline.hook_lists(p)
    return f"{count() - before} hook points and code patches of the standard plugins added to dump/skyline, as the installer's plugin step does" if count() != before else None


class Check:
    def __init__(self):
        self.work = os.path.abspath(arg("--work") or sys.exit(__doc__))
        os.makedirs(self.work, exist_ok=True)
        import build_game
        import ladder
        self.memory = ladder.installed_mb()
        jobs, writers = build_game.jobs_for_pc(self.memory / 1024, os.cpu_count() or 4)
        self.jobs, self.writers = arg("--jobs", str(min(jobs, os.cpu_count() or 4))), arg("--gen-jobs", str(min(writers, os.cpu_count() or 4)))
        self.state = os.path.join(self.work, "done.json")
        self.done = json.load(open(self.state)) if os.path.exists(self.state) else {}

    def say(self, text):
        print(text, flush=True)
        with open(os.path.join(self.work, "report.txt"), "a", encoding="utf-8") as f:
            f.write(text.replace(self.work, "<work>").replace(ROOT, "<OpenSmash>").replace(os.path.expanduser("~"), "~") + "\n")

    def run(self, what, cmd, env=None, log=None):
        """A command with its output in <work>/<log>: its exit code. (its last lines are said when it fails)"""
        path = os.path.join(self.work, log or what + ".log")
        with open(path, "a", encoding="utf-8", errors="replace") as f:
            code = subprocess.run(cmd, cwd=ROOT, env={**os.environ, **(env or {})}, stdout=f, stderr=subprocess.STDOUT).returncode
        if code:
            with open(path, encoding="utf-8", errors="replace") as f:
                self.say(f"  {what} ended with {code}; the end of {path}:\n" + "".join("    " + x for x in f.readlines()[-25:]))
        return code

    # ---- the steps: each returns whether it passed
    def stack(self):
        import occ_opt
        with open(os.path.join(ROOT, "runtime", "linux", "win32.c"), encoding="utf-8") as f:
            now = f.read()
        line = "tib.StackBase = entry_frame ? entry_frame : thread_base;"
        if now.count(line) != 1:
            self.say("  runtime/linux/win32.c has another way to the top of the stack than this step knows")
            return False
        said = {}
        for what, text in (("without", now.replace(line, "tib.StackBase = thread_base;")), ("with", now)):
            src, exe = os.path.join(self.work, f"win32_{what}.c"), os.path.join(self.work, f"stacktest_{what}")
            with open(src, "w", encoding="utf-8", newline="\n") as f:
                f.write(text)
            if self.run("stack", [occ_opt.linux_clang(), "-O2", "-w", "-I", "runtime/macos/include", "-I", "runtime/linux/include", "-I", "runtime", "-I", "runtime/linux",
                                  os.path.join("tools", "dev", "stacktest.c"), src, "-lpthread", "-o", exe]):
                return False
            try:
                r = subprocess.run([exe], capture_output=True, text=True, timeout=60)
                code, out = r.returncode, r.stdout
            except subprocess.TimeoutExpired as e:
                code, out = "no end in 60 s", (e.stdout or b"").decode(errors="replace")
            said[what] = code, "INSIDE" in out
            self.say(f"  {what} the change: ended with {code}\n" + "".join("    " + x + "\n" for x in out.splitlines()).rstrip("\n"))
        if not said["without"][1]:
            self.say("  NOTE: the old top holds none of the system's data here: it is not what made the rollback crash on this system")
        return said["with"] == (0, False)

    def compiler(self):
        import occ_opt
        t = time.time()
        occ_opt.dll(anew=True)
        self.say(f"  tools/occ_opt.c {occ_opt.digest()} compiled in {time.time() - t:.1f} s by {self.clang()}")
        with open(LIST, encoding="ascii") as f:
            head, rows = f.readline(), [x.rstrip("\n").split("\t") for x in f]
        if occ_opt.digest() not in head:
            self.say("  occ_linux_objects.tsv is of another tools/occ_opt.c: --make-list where the objects were checked")
            return False
        want, bad = {}, 0
        for name, sha, isa, n, h in rows:
            want.setdefault((name, sha), []).append((isa, int(n), h))
        for (name, sha), some in want.items():
            t = time.time()
            file, got = objects(name)
            same = file == sha and got == some
            bad += not same
            self.say(f"  {name}: {got[0][1]:,} functions, 2 instruction sets: " + ("the same objects, byte for byte" if same else "another game file: not compared" if file != sha else f"DIFFERENT ({got} for {some})") + f" ({time.time() - t:.0f} s)")
        return not bad

    def clang(self):
        import occ_opt
        import cc
        r = subprocess.run([occ_opt.linux_clang() if sys.platform.startswith("linux") else cc.CLANG, "--version"], capture_output=True, text=True)
        return (r.stdout.splitlines() or ["?"])[0]

    def exceptions(self):
        import occ_opt
        log = "exceptions.log"
        code = self.run("exceptions", [sys.executable, os.path.join(HERE, "occ_linux_eh.py"), "--work", os.path.join(self.work, "eh"), "--chains", "4000", "--mixes", "8", "--clang", occ_opt.linux_clang(), "--faults"], log=log)
        with open(os.path.join(self.work, log), encoding="utf-8", errors="replace") as f:
            self.say("".join("  " + x for x in f.readlines()[-12:]).rstrip())
        return not code

    def build(self, arm):
        """The arm's tree: <work>/<arm>/build (the C, and our objects) and <work>/<arm>/build-linux (the program). The runtime and the installer's own
        vkd3d-shader are this folder's."""
        tree, env, t = os.path.join(self.work, arm), {"SSBU_OCC": "1" if arm == "occ" else "0"}, time.time()
        os.makedirs(tree, exist_ok=True)
        os.makedirs(os.path.join(ROOT, "dump", "modules"), exist_ok=True)   # (the installer's data step makes it, after the modules are there; recomp.py writes the modules' images in it)
        note = lists()
        if note:
            self.say("  " + note)
        import build_game
        import isa
        tc = build_game.linux_toolchain()
        vkd3d = os.path.join(tc.VKD3D_BUILD, "linux")   # (as tools/build_game.py's build_linux_program: --prepare-only leaves it out)
        if not os.path.isfile(os.path.join(vkd3d, "libvkd3d-shader.a")) or (isa.recorded(vkd3d) or (None,))[0] != tc.ISA:
            if self.run("vkd3d", [sys.executable, os.path.join("tools", "linux", "build_vkd3d.py"), "linux"]):
                return False
        import objstore
        objstore.unpack(tree, log=lambda line: self.say("  " + line))   # (as the installer does: a build run again finds its objects)
        times = self.done.setdefault("seconds", {}).setdefault(arm, {})
        for part, cmd in (("write", [os.path.join("tools", "recomp.py"), "all", os.path.join("dump", "exefs"), "--out", os.path.join(tree, "build"), "--jobs", self.writers, "--generate-only"]),
                          ("compile", [os.path.join("tools", "linux", "build_linux.py"), "--port", tree, "--out", os.path.join(tree, "build-linux"), "--jobs", self.jobs])):
            t = time.time()
            code = self.run("build-" + arm, [sys.executable, *cmd], env)
            times[part] = times.get(part, 0) + time.time() - t   # (with what a stopped build took before)
            self.write()
            if code:
                return False
        exe = os.path.join(tree, "build-linux", "ssbu")
        self.say(f"  {arm}: the C {times['write']:.0f} s, with {self.writers} writers, compiled and linked {times['compile']:.0f} s with {self.jobs} jobs; the biggest process {self.biggest():,.0f} MB; the program {os.path.getsize(exe) / 2**20:,.0f} MB")
        if arm == "occ":
            import glob
            target = isa.recorded(os.path.join(tree, "build-linux"))[0]
            some = sum(ours(d, target) for d in glob.glob(os.path.join(tree, "build", "*")) + glob.glob(os.path.join(tree, "build", "nro", "*")) if os.path.isdir(d))
            self.say(f"  objects of our compiler in it: {some}")
            return some > 0
        return True

    def biggest(self):
        """The most memory one process of those that ended had, in MB. (the link's, as a rule: most of it its files, which the system can drop)"""
        import resource
        return resource.getrusage(resource.RUSAGE_CHILDREN).ru_maxrss / 1024

    def same_build(self):
        import occ_opt
        if not os.path.exists(BUILT):
            self.say("  no occ_linux_build.tsv here: NOT COMPARED")
            return False
        with open(BUILT, encoding="ascii") as f:
            head, rows = f.readline(), {x.split("\t")[0]: tuple(x.rstrip("\n").split("\t")[1:]) for x in f}
        if occ_opt.digest() not in head:
            self.say("  occ_linux_build.tsv is of another tools/occ_opt.c")
            return False
        got, same, other, bad = built(os.path.join(self.work, "occ", "build")), 0, [], []
        for name, row in got.items():
            if name not in rows or rows[name][:3] != row[:3]:
                other.append(name)   # (another file, another address or another instruction set: other code by right)
            elif rows[name] == row:
                same += 1
            else:
                bad.append(name + (" (our objects)" if rows[name][3:5] != row[3:5] else " (the C)"))
        self.say(f"  {same} modules the same, byte for byte; not compared {len(other)} {other[:8]}; DIFFERENT {len(bad)} {bad[:8]}")
        note = lists() if bad else None
        if note:
            self.say(f"  {note}\n  This build was made without them: when they are there, --again build-occ, then compare again")
        return not bad and {"main", "sdk", "subsdk0"} <= set(got) - set(other)

    def game(self, arm, tag, extra, seconds=1800):
        """One run of the arm's program with a fresh copy of the save: (exit code, seconds of processor time)."""
        import resource
        save = arg("--save")
        if not save or not os.path.isdir(os.path.join(save, "save")):
            raise SystemExit("--save: a folder with save/ in it (python3 tools/dev/rb_bench.py save DIR)")
        if not os.path.isfile(os.path.join(ROOT, "dump", "modules", "romfs.cfg")):
            raise SystemExit("no dump/modules/romfs.cfg here: the game's data is not connected (install-opensmash.sh --skip-build --no-update)")
        data = os.path.join(self.work, "run", tag)
        shutil.rmtree(data, ignore_errors=True)
        shutil.copytree(os.path.join(save, "save"), os.path.join(data, "save"))
        env = {k: v for k, v in os.environ.items() if not k.startswith("SSBU_")}
        env.update(SSBU_DATA_ROOT=data, SSBU_SKIP_MOVIES="1", SSBU_VOLUME="0", SSBU_FIXED_SEED="1", SSBU_DETERMINISTIC="1", SSBU_SPEED="0", SSBU_SEQ=MENUS + FIGHT * 4,
                   SSBU_DEBUG_MATCH="p1=mario,p2=fox,p2=cpu,cpu=9,stage=battle_field,stock=9,items=off,hazards=off", SSBU_DEBUG_END=arg("--seconds", "60") + "s", **extra)
        before = resource.getrusage(resource.RUSAGE_CHILDREN)
        with open(os.path.join(self.work, tag + ".log"), "w") as f:
            p = subprocess.Popen([os.path.join(self.work, arm, "build-linux", "ssbu"), os.path.join("dump", "modules"), "--status", "30"], cwd=ROOT, env=env, stdout=f, stderr=subprocess.STDOUT)
            try:
                code = p.wait(timeout=seconds)
            except subprocess.TimeoutExpired:
                p.kill()
                p.wait()
                code = "no end in %d s" % seconds
        after = resource.getrusage(resource.RUSAGE_CHILDREN)
        if code:
            with open(os.path.join(self.work, tag + ".log"), errors="replace") as f:
                self.say(f"  {tag}: ended with {code}; the end of its log:\n" + "".join("    " + x for x in f.readlines()[-15:]))
        return code, after.ru_utime + after.ru_stime - before.ru_utime - before.ru_stime

    def fight(self):
        want, runs = arg("--want"), {}
        if want and not os.path.isfile(want):
            raise SystemExit("--want: no such file")
        arms = ("occ", "clang") if "build-clang" in self.done else ("occ",)
        for tag in [f"fight_{arm}{k}" for k in (0, 1) for arm in arms]:
            runs[tag] = os.path.join(self.work, tag + ".hash")
            if self.game(tag[6:-1], tag, {"SSBU_FIGHT_HASH": runs[tag]})[0]:
                return False
        pairs = [("ours twice", runs["fight_occ0"], runs["fight_occ1"])]
        if len(arms) > 1:
            pairs += [("clang twice", runs["fight_clang0"], runs["fight_clang1"]), ("ours against clang's", runs["fight_occ0"], runs["fight_clang0"])]
        if want:
            pairs += [("ours against the other PC's", runs["fight_occ0"], want)]
        ok = True
        for what, a, b in pairs:
            r = subprocess.run([sys.executable, os.path.join(HERE, "fight_hash_diff.py"), a, b], capture_output=True, text=True)
            ok &= not r.returncode
            self.say(f"  {what}: " + (r.stdout.strip().splitlines() or ["?"])[-1] + ("" if not r.returncode else "  DIFFERENT\n" + r.stdout[:1500]))
        if len(pairs) == 1:
            self.say("  NOTE: compared with itself only: --want FILE for another PC's, --clang for clang's")
        return ok

    def speed(self):
        times = {"occ": [], "clang": []}
        for k, arm in enumerate(["occ", "clang", "clang", "occ"] * ((int(arg("--pairs", "3")) + 1) // 2)):
            frames, hashes = (os.path.join(self.work, f"speed_{k}.{x}") for x in ("frames", "hash"))
            code, cpu = self.game(arm, f"speed_{k}", {"SSBU_PERF_FRAMES": frames, "SSBU_FIGHT_HASH": hashes})
            if code:
                return False
            with open(frames) as f:
                ms = [float(x) for x in f.read().split()]
            with open(hashes, errors="replace") as f:
                fight = sum(1 for x in f if x.startswith("F ")) // 2
            ms = sorted(ms[-max(600, fight - 600):])   # (the fight's frames, without its first ten seconds)
            times[arm].append((statistics.median(ms), ms[int(len(ms) * 0.99)], 1000 * cpu / max(1, fight)))
            self.say(f"  {arm}: a frame {times[arm][-1][0]:.2f} ms, 99th percentile {times[arm][-1][1]:.2f} ms; the whole run's processor time {times[arm][-1][2]:.1f} ms for each of {fight} fight frames")
        for i, what in enumerate(("a frame", "99th percentile", "processor time")):
            a, b = (statistics.median(x[i] for x in times[arm]) for arm in ("occ", "clang"))
            self.say(f"  {what}: ours {a:.2f} ms, clang's {b:.2f} ms ({100 * (a / b - 1):+.1f} %)")
        return True

    def write(self):
        with open(self.state + ".tmp", "w") as f:
            json.dump(self.done, f, indent=1)
        os.replace(self.state + ".tmp", self.state)

    def main(self):
        self.done.pop(arg("--again"), None)
        steps = arg("--steps", ",".join(x for x in STEPS if x not in CLANG_STEPS or "--clang" in sys.argv)).split(",")
        self.say(f"\n== {time.strftime('%Y-%m-%d %H:%M')} {platform.system()} {platform.release()}, {' '.join(platform.libc_ver())}, Python {platform.python_version()}, {os.cpu_count()} processors, {self.memory / 1024:.1f} GB")
        failed = 0
        for step in STEPS:
            if step not in steps:
                continue
            if step in self.done:
                self.say(f"{step}: passed before ({self.done[step]})")
                continue
            self.say(f"{step}:")
            t = time.time()
            ok = self.build(step[6:]) if step.startswith("build-") else getattr(self, step.replace("-", "_"))()
            self.say(f"{step}: {'PASSED' if ok else 'FAILED'} in {time.time() - t:.0f} s")
            if not ok:
                if step in ("stack", "same-build"):   # (nothing after them needs them)
                    failed = 1
                    continue
                return 1
            self.done[step] = time.strftime("%Y-%m-%d %H:%M")
            self.write()
        return failed


if __name__ == "__main__":
    if "--make-list" in sys.argv:
        make_list()
    elif "--make-build-list" in sys.argv:
        make_build_list(arg("--make-build-list"))
    else:
        sys.exit(Check().main())
