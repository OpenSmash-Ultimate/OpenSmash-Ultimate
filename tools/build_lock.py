"""One build of a folder at a time. Two of them write the same objects and lists: one PC's 0.6.4 build was still running when a launcher
opened again updated the folder to 0.6.5 and began its own; the first stopped at a file that had vanished under it, the second at the
link, with a module's functions missing.

hold(root): for the time of a build (tools/build_game.py, tools/skyline.py build). A second build waits until the first has ended, and
says so. wait(root): for what only must not run during one (an update putting the new sources in place; tools/install_opensmash.ps1
Wait-OtherBuild asks the same of the same file). The system lets go of it however the program that has it ends, so a PC that was
switched off or a build that was ended leaves nothing to clear. What a build starts itself does not wait for it (HELD). A file that
cannot be made or locked is no reason to stop a build: it goes on as before. SSBU_BUILD_LOCK=0: off."""
import contextlib
import json
import os
import sys
import time

HELD = "OPENSMASH_BUILD_HELD"   # (in the environment of what a build starts: the folder)
AT = 1 << 20                    # (the byte that is locked, past what the file says: that stays readable)
EVERY = 0.5
AGAIN = 120.0                   # (seconds: how often a wait is said)


def path(root):
    return os.path.join(root, "build", "building.lock")


def _lock(f):
    """False while another program has it."""
    try:
        if os.name == "nt":
            import msvcrt
            f.seek(AT)
            msvcrt.locking(f.fileno(), msvcrt.LK_NBLCK, 1)
        else:
            import fcntl
            fcntl.flock(f.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
    except OSError:
        return False
    return True


def _who(root):
    try:
        with open(path(root), encoding="utf-8") as f:
            said = json.loads(f.read())
        return f"begun at {said['at']}, process {int(said['pid'])}"
    except (OSError, ValueError, KeyError, TypeError):
        return "its process is not known"


def _take(root, log, every=EVERY):
    """The open file, locked, once no other build has it; None where there can be none."""
    said = 0.0
    while True:
        f = None
        try:
            os.makedirs(os.path.dirname(path(root)), exist_ok=True)
            f = open(path(root), "a+b")   # (closed by the caller: it is the lock)
        except PermissionError:           # (the installer's look at it, for a moment - or a folder that cannot be written)
            if not os.path.exists(path(root)) or not os.access(path(root), os.W_OK):
                return None
        except OSError:
            return None
        if f and _lock(f):
            return f
        if f:
            f.close()
        if not said or time.monotonic() - said >= AGAIN:
            said = time.monotonic()
            log(f"  another build of this folder is still running ({_who(root)}): waiting until it has ended. "
                "If nothing is being built, restart the PC, then open OpenSmash again.")
        time.sleep(every)


def off(root):
    return os.environ.get("SSBU_BUILD_LOCK", "1").strip() == "0" or os.environ.get(HELD) == os.path.normcase(os.path.abspath(root))


@contextlib.contextmanager
def hold(root, log=print):
    f = None if off(root) else _take(root, log)
    if not f:
        yield
        return
    try:
        with contextlib.suppress(OSError):
            f.seek(0)
            f.truncate()
            f.write(json.dumps({"pid": os.getpid(), "at": time.strftime("%H:%M:%S")}).encode())
            f.flush()
        os.environ[HELD] = os.path.normcase(os.path.abspath(root))
        yield
    finally:
        os.environ.pop(HELD, None)
        f.close()


def wait(root, log=print):
    if not off(root) and os.path.exists(path(root)):
        f = _take(root, log)
        if f:
            f.close()


if __name__ == "__main__":
    wait(sys.argv[1] if len(sys.argv) > 1 else os.path.dirname(os.path.dirname(os.path.abspath(__file__))), lambda m: print(m, flush=True))
