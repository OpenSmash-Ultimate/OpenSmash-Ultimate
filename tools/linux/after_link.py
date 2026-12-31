#!/usr/bin/env python3
"""What a first build still does once the program is linked, beside the shaders' preparation (Linux).

The program is whole, with its commit in it; left are what each source file held (build_commit.record_inputs) and the objects stored
compressed (objstore.after_link). Both mostly wait for the disk, and the shaders waited for both: 14 s of a first install on a PC
with 4 cores. build_linux.py starts them here (begin) when the shaders are prepared next (SSBU_SHADERS_EARLY=1), and tools/shader_aot.py
says at its end what they said (finish). Whatever reads the objects first waits for them too (objstore.py unpack, tidy).

build-linux/after_link.log is their output, and locked while they run: a lock that is free with no END in the file is a run that was
cut short. finish() then stores the objects itself and says so, but records nothing of the sources: they may be an update's by then, and
that record would say that the old program holds them (skyline.py changed_source: the update would never be built). Without it their dates
decide, as in a build that has none. Nothing here fails a build, as when the build did it: each part says its
own failure. SSBU_AFTER_LINK_BESIDE=0: done by the build, before the shaders."""
import os
import shutil
import subprocess
import sys

try:
    import fcntl
except ImportError:   # (Windows runs objstore.py's tests: there is never a file to wait for)
    fcntl = None

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
LOG = os.path.join("build-linux", "after_link.log")
END = "-- done --"
ROOM = 4 << 30   # (bytes free, at least: the shaders' files come beside the objects not packed yet)


def beside(tree, env=os.environ):
    """Whether they may run beside the shaders: those are made next, there is room, and no container, which may end with the build."""
    if env.get("SSBU_SHADERS_EARLY") != "1" or env.get("SSBU_AFTER_LINK_BESIDE", "").strip() == "0":
        return False
    if any(os.path.exists(p) for p in ("/run/.containerenv", "/run/.toolboxenv", "/.dockerenv")):
        return False
    try:
        return shutil.disk_usage(tree).free >= ROOM
    except OSError:
        return False


def work(tree, log=print, inputs=True):
    """Both parts. inputs=False: not what each source file held, as the program may not have been built from these."""
    sys.path[:0] = [p for p in (HERE, os.path.dirname(HERE)) if p not in sys.path]
    import build_commit
    import objstore
    if inputs:
        build_commit.record_inputs(os.path.join(tree, "build-linux", "ssbu"), tree)
    objstore.tidy(tree, log=log, wait=False)


def begin(tree):
    """Started, on its own (a launcher or a terminal that stops the shaders does not stop it). False: not, the caller does it."""
    path = os.path.join(tree, LOG)
    try:
        with open(path, "w", encoding="utf-8") as f:
            fcntl.flock(f, fcntl.LOCK_EX | fcntl.LOCK_NB)   # (the child's too, with the file it writes: free when it has ended)
            subprocess.Popen([sys.executable, "-u", os.path.abspath(__file__), tree], cwd=tree, stdin=subprocess.DEVNULL, stdout=f,
                             stderr=subprocess.STDOUT, start_new_session=True)
        return True
    except OSError as e:
        print(f"(the last of the build is not done beside the shaders: {e})")
        try:
            os.remove(path)
        except OSError:
            pass
        return False


def finish(tree=ROOT, log=print, redo=True):
    """Waits for them, says what they said, and stores the objects a run cut short left (redo). True when there was one. Never raises."""
    path = os.path.join(tree, LOG)
    try:
        with open(path, encoding="utf-8", errors="replace") as f:
            fcntl.flock(f, fcntl.LOCK_EX)
            lines = f.read().splitlines()
            os.remove(path)
    except FileNotFoundError:
        return False
    except OSError as e:
        log(f"(what the build did beside the shaders is not known: {e})")
        return False
    for line in lines:
        if line != END:
            log(line)
    if END not in lines:
        log("(the last of the build, beside the shaders, stopped before its end" + (": done now)" if redo else ")"))
        if redo:
            try:
                work(tree, log, inputs=False)
            except Exception as e:
                log(f"(it could not be done: {e})")
    return True


if __name__ == "__main__":
    work(sys.argv[1])
    print(END, flush=True)
