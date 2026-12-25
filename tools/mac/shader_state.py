"""macOS: what `shader_aot.py --state` answers there, and the preparation it asks for: Metal's archives of every listed pipeline, made
by the game's own program without playing (`ssbu --warm-shaders <cache>`, runtime/macos/gpu_metal_ready.h). prepared.json is the other systems'
(tools/shader_ready.py): after a macOS update, on another Mac, with another list or translator, the launcher prepares again before Play.
A program that has no such pass answers "none", and so does SSBU_SHADER_READY=0: Play is open and the game makes them itself."""
import contextlib
import mmap
import os
import queue
import re
import shutil
import subprocess
import sys
import threading
import time

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.append(os.path.join(ROOT, "tools"))
import shader_ready as R  # noqa: E402

LISTS = ("vulkan_pipelines.warm", "metal_pipelines.more")
MARK = b"metal_ready_"     # (the archives' names, in a program that makes them)
LINE = re.compile(r"shaders: (\d+) of (\d+)")
NOT_MADE = re.compile(r"(\d+) not made")
ROOM = 3 << 30             # (what the pass needs free; 0.3 to 0.4 GB of it stay)
STUCK_S = 120              # (nothing finished: no pipeline more, which the pass says every 5 s, and no archive that came or grew)
R.WHY = dict(R.WHY, driver="macOS is another version", cards="it is another Mac")


def program(root):
    return os.path.join(root, "build-mac", "OpenSmash.app", "Contents", "MacOS", "ssbu")


def can(root):
    if os.environ.get("SSBU_SHADER_READY") == "0":
        return False
    try:
        with open(program(root), "rb") as f, mmap.mmap(f.fileno(), 0, access=mmap.ACCESS_READ) as m:
            return m.find(MARK) >= 0
    except (OSError, ValueError):
        return False


def parts(root, cache, cards=None):
    """What the archives depend on (shader_ready.key_of). None: a file that says it is missing. (Not in it: the archives' own form,
    gpu_metal_ready.h ReadyHead. Whoever changes that adds it here, or --state says ready while the game reads none of them.)"""
    try:
        with open(os.path.join(root, "runtime", "gpu_shader_cache.h"), encoding="utf-8") as f:
            text = f.read()
        version = [re.search(p, text).group(1) for p in (r"#define SHADER_CACHE_VERSION (\d+)", r"#define SHADER_CACHE_MSL_VERSION \(SHADER_CACHE_VERSION \* 100 \+ (\d+)\)")]
    except (OSError, AttributeError):
        return None
    lists = [os.path.join(root, "media", n) for n in LISTS]
    if not os.path.exists(lists[0]):
        return None
    cards = (R.cards() or R.known(cache)) if cards is None else cards
    return {"files": version, "list": R.digest(*lists), "cards": [c[0] for c in cards], "driver": [c[1] for c in cards], "draws": "metal",
            "exe": os.path.abspath(program(root))}


def state(root, cache):
    if not can(root):
        return dict(R.answer(cache, {}), state="none", why="")
    return R.answer(cache, parts(root, cache))


@contextlib.contextmanager
def alone(cache, waiting):
    """One preparation at a time: the set-up's window, or a launcher's."""
    import fcntl
    since = time.time()
    with open(os.path.join(cache, "prepare_mac.lock"), "w") as f:
        while True:
            try:
                fcntl.flock(f, fcntl.LOCK_EX | fcntl.LOCK_NB)
                break
            except BlockingIOError:
                waiting(since)
                time.sleep(1)
            except OSError:   # (a disk without locks)
                break
        yield since


def free(cache):
    try:
        return shutil.disk_usage(cache).free
    except OSError:
        return ROOM


def low(cache):
    """The disk_full failure's reason, or "" with room enough."""
    left = free(cache)
    return "" if left >= ROOM else f"3 GB of free space are needed to prepare the shaders, {left / (1 << 30):.1f} GB are there"


def archives(cache):
    """The archives as they are now: one that grew or came is work done, also where no line says so."""
    found = []
    with contextlib.suppress(OSError):
        for e in os.scandir(cache):
            if e.name.startswith("metal_ready_"):
                with contextlib.suppress(OSError):
                    s = os.stat(e.path)   # (Windows keeps an open file's size out of the folder's list)
                    found.append((e.name, s.st_size, s.st_mtime))
    return sorted(found)


def make(command, root, cache, run, stuck=STUCK_S, look=5.0):
    """The program's pass, its lines said on and counted: (exit code, how many it could not make). None: it hung and was ended."""
    p = subprocess.Popen(command, cwd=root, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding="utf-8", errors="replace")
    lines, first, lost = queue.Queue(), None, 0

    def read():
        for line in p.stdout:
            lines.put(line.rstrip())
        lines.put(None)
    threading.Thread(target=read, daemon=True).start()
    moved, was, looked = time.monotonic(), archives(cache), time.monotonic()
    try:
        while True:
            with contextlib.suppress(queue.Empty):
                line = lines.get(timeout=min(1.0, look))
                if line is None:
                    return p.wait(), lost
                print(line, flush=True)
                m, n = LINE.search(line), NOT_MADE.search(line)
                if n:
                    lost = int(n.group(1))
                if m:
                    done, total = int(m.group(1)), int(m.group(2))
                    first = done if first is None else first
                    if run.steps["pipelines"][0] < done:
                        moved = time.monotonic()
                    run.progress("pipelines", done, total, new=done - first)
            now = time.monotonic()
            if now - looked >= look:
                if now - looked > look + 15:   # (the Mac slept)
                    moved = now
                looked, seen = now, archives(cache)
                if seen != was:
                    was, moved = seen, now
            if now - moved > stuck:
                return None, lost
    finally:
        if p.poll() is None:
            p.kill()
            p.wait()


def opened(command, root):
    """All opened once as a start does it, in a process of its own: its exit code. 1: not every pipeline came from the archives;
    below 0: that stopped it, as it would the game at every start (Apple's driver has done so); None: it was not over in time."""
    p = subprocess.Popen([c for c in command if c != "rewarm"] + ["check"], cwd=root, stdin=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    try:
        return p.wait(STUCK_S)
    except subprocess.TimeoutExpired:
        return None
    finally:
        if p.poll() is None:
            p.kill()
            p.wait()


def prepare(root, cache, again=False, command=None, texts=None):
    """Everything the launcher waits for. The exit code (shader_ready.EXIT); prepared.json says the rest."""
    if not can(root):
        print("macOS: this program has no pass that makes the shaders ahead: the game makes them itself", flush=True)
        return 0
    os.makedirs(cache, exist_ok=True)
    was = R.load(cache)
    run = None

    def begin():
        r = R.Run(cache, parts(root, cache) or {})
        r.beat()
        return r

    def waiting(since):
        nonlocal run
        if run:
            run.waiting("Waiting for another preparation", since)
        elif not (was and was["state"] == "running" and R.alive(was)):
            run = begin()
    try:
        t = time.time()
        with alone(cache, waiting) as since:
            if time.time() - t >= 1 and not again and state(root, cache)["state"] == "ready":
                print("every shader was prepared meanwhile by the other preparation: nothing to do", flush=True)
                return run.end() if run else 0
            run = run or begin()
            return steps(root, cache, again, run, command, texts)
    except KeyboardInterrupt:
        return run.stopped() if run else R.STOPPED
    except Exception as e:
        why = f"{type(e).__name__}: {e}"[:200]
        print(f"the shaders are NOT all prepared: {why}", flush=True)
        if not run:
            return R.EXIT["other"]
        return run.end("program" if isinstance(e, (FileNotFoundError, PermissionError)) else "other", why)


def steps(root, cache, again, run, command, texts):
    def failed(kind, why):
        if kind != "disk_full" and free(cache) < 150 << 20:
            kind, why = "disk_full", "the disk is full"
        print(f"the shaders are NOT all prepared: {why}", flush=True)
        return run.end(kind, why)
    if low(cache):
        return failed("disk_full", low(cache))
    run.say("Reading the game's files")
    texts = texts or [sys.executable, os.path.join(root, "tools", "mac", "shader_ahead.py"), "--tree", root, "--if-needed"]
    if subprocess.run(texts, cwd=root, stdin=subprocess.DEVNULL).returncode:
        return failed(*(("disk_full", low(cache)) if low(cache) else ("other", "the shaders' texts could not be made")))
    run.say("Preparing the shaders")
    command = command or [program(root), "--warm-shaders", cache] + (["rewarm"] if again else [])
    code, lost = make(command, root, cache, run)
    if code is None:
        return failed("other", "nothing was finished for 2 minutes")
    if code == 2:   # (its texts are there, made above: this macOS has no Metal 3. Nothing to prepare, and asked again after an update)
        print("this macOS has no Metal 3: the game makes its shaders as it plays", flush=True)
        run.missing({"no_metal3": 1}, ["every pipeline: no Metal 3"])
    elif code:
        return failed(*(("disk_full", low(cache)) if low(cache) else ("other", f"the pass that makes the shaders ended with code {code}")))
    else:   # (what Metal refuses is no reason to fail: another run would find the same)
        run.say("Checking the shaders")
        count, names = {"refused": lost}, [f"{lost} pipelines Metal refused"] if lost else []
        checked = opened(command, root)
        if checked is None:   # (slow is no refusal: the files stay, and the player plays)
            print(f"the check of the compiled shaders was not over in {STUCK_S // 60} minutes: they are kept", flush=True)
            count["check_slow"] = 1
            names.append("the check of the compiled shaders was not over in time")
        elif checked < 0:
            print("this macOS does not open the compiled shaders: they are removed, and the game makes them behind its menus", flush=True)
            for name, _, _ in archives(cache):
                os.remove(os.path.join(cache, name))
            count, names = {"not_opened": 1}, ["every pipeline: the archives stop this macOS's program"]
        elif checked:
            print(f"not every shader came from the compiled ones (the check ended with code {checked}): the game makes those behind its menus", flush=True)
            count["check"] = checked
            names.append(f"the check of the compiled shaders ended with code {checked}")
        run.missing(count, names)
    now = parts(root, cache)
    if not now:
        return failed("program", "a file of OpenSmash is missing")
    run.made_for(now)
    return run.end()
