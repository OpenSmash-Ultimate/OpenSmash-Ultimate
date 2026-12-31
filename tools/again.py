"""again.py <tool.py> [its arguments] (Windows): a tool of the build, run as it is, and begun again when it stops at what another try
can get past. Its exit code is the tool's; everything it prints is seen as it comes.

  A file another program has open (an antivirus reading what is new, most often), which Windows then refuses to delete, move or write:
  it is waited for (tools/patient.py), and once it is free the tool begins again and goes on where it stopped, TRIES times at most. Still
  held after patient.WAIT seconds: the last line names the file, and the program where Windows tells, and the exit code is KEPT.

  A file an antivirus blocks as a virus: the last line names it, and the exit code is VIRUS (POLICY: Windows' application control). Nothing is tried again or around it.

  The C compiler, there a moment ago and gone now (an antivirus took it away, most often): the exit code is GONE, and build_game.py
  gets it again, once.

  A value that cannot be, in the middle of the work (one player's PC, 0.6.4: "required argument is not an integer" in code that only
  ever has integers): the tool is run once more, in a new process: every step of it and every check, as the first time. The same fault
  twice is a mistake of OpenSmash's; none, or another, points at the PC's memory or processor.

build_game.py run() and the installer's Invoke-Python use it for every tool. The tools themselves know nothing of it: the sources of
some are part of the generated C's fingerprint (tools/modcache.py), and a change there writes and compiles the whole game again for
every player."""
import os
import runpy
import struct
import subprocess
import sys
import tempfile
import traceback

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))   # (the embeddable Python leaves it out: tests/test_tool_imports.py)
import patient  # noqa: E402

HELD, KEPT, FAULT, VIRUS, GONE, POLICY = 41, 42, 43, 44, 45, 46   # (exit codes: disk_room.EXIT is 28, cc.LINK_FAILED 29, cc.COMPILER_OLD 30)
FAULTS = (struct.error, TypeError, ValueError, KeyError, IndexError, AttributeError, OverflowError, ZeroDivisionError)
TRIES = 5   # (for held files)
BEFORE = "OPENSMASH_FAULT_FILE"   # (a file that keeps the first run's fault for the second)


def free(path):
    """Raises what Windows says while another program has the file or folder: it can be renamed, and a file written, only when free."""
    if os.path.lexists(path):
        os.rename(path, path)
        if os.path.isfile(path):
            open(path, "r+b").close()


def held(error, log=print):
    """After a refusal: HELD once the file is free, else KEPT."""
    path = error.filename2 or error.filename
    if not path or isinstance(path, int):
        return HELD   # (not named: the next run finds out)
    try:
        patient.again(lambda: free(path), "the use of " + os.path.join(os.path.basename(os.path.dirname(os.path.abspath(path))), os.path.basename(path)), log, path)
    except patient.Refused as e:
        log(f"\nERROR: {e}")
        return KEPT
    except OSError:
        pass   # (another refusal: the next run says it in full)
    return HELD


def fault(error, log=print):
    now = " ".join(f"{type(error).__name__}: {error}".split())[:500]
    keep, before = os.environ.get(BEFORE), None
    if keep:
        try:
            with open(keep, encoding="utf-8") as f:
                before = f.read()
        except OSError:
            pass
        with open(keep, "w", encoding="utf-8") as f:
            f.write(now)
    if before is not None:
        log("The same fault twice: this is a mistake of OpenSmash's." if before == now else
            f"Another fault than the first time ({before}): this PC's memory or processor may be giving wrong values.")
    return FAULT


def once(argv):
    """The tool in this process, as if it had been started alone."""
    script = argv[0]
    sys.argv = argv
    sys.path[0] = os.path.dirname(os.path.abspath(script))
    try:
        runpy.run_path(script, run_name="__main__")
    except OSError as e:
        blocked = patient.blocked(e)
        if blocked:   # (an antivirus, or Windows' application control: said, and nothing is tried again)
            traceback.print_exc()
            print("ERROR: " + blocked, file=sys.stderr, flush=True)
            sys.exit(POLICY if e.winerror == patient.POLICY else VIRUS)
        if patient.compiler_gone(e):
            traceback.print_exc()
            print("the compiler (clang-cl.exe) was there a moment ago and is gone: most likely an antivirus took it away", file=sys.stderr, flush=True)
            sys.exit(GONE)
        if not (isinstance(e, PermissionError) or getattr(e, "winerror", None) in patient.HELD):
            raise
        traceback.print_exc()
        sys.stderr.flush()
        sys.exit(held(e))
    except FAULTS as e:
        traceback.print_exc()
        sys.stderr.flush()
        sys.exit(fault(e))


def run(argv, log=lambda text: print(text, flush=True)):
    """The tool's exit code, after as many runs as it takes."""
    with tempfile.TemporaryDirectory(prefix="opensmash-again-", ignore_cleanup_errors=True) as tmp:
        env, files, faults = {**os.environ, BEFORE: os.path.join(tmp, "fault.txt")}, 0, 0
        while True:
            code = subprocess.run([sys.executable, os.path.abspath(__file__), "--once", *argv], env=env).returncode
            if code == HELD and files < TRIES:
                files += 1
                log("  the file another program had open is free: this step begins again and goes on where it stopped")
            elif code == FAULT and not faults:
                faults = 1
                log("  a value that cannot be (above): this step is done once more from its start, in a new process")
            else:
                if code == HELD:   # (refused every time, though nothing seems to have the file)
                    log(f"\nERROR: Windows refused it {files + 1} times (the message above says what). An antivirus does that most often.")
                    return KEPT
                if faults and not code:
                    log("  done without that fault the second time: this PC's memory or processor may have given a wrong value")
                return code


if __name__ == "__main__":
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    if sys.argv[1] == "--once":
        once(sys.argv[2:])
    else:
        sys.exit(run(sys.argv[1:]))
