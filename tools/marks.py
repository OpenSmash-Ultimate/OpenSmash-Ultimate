"""Whether the game's stores mark the guest memory they write (runtime/recomp.h rt_mark), for the rollback: the one place that
decides, asked by all that compiles for the game (tools/lift.py, occ_build.py, occ_opt.py, game_dll.py, skyline.py) and the
runtime (tools/cc.py). A library and a program must be made with the same answer (runtime/host.c game_open).

On by default on Windows, Linux and macOS. Elsewhere off, as the runtime has no place for the marks' table: a system whose runtime
makes it is added to SYSTEMS. SSBU_STORE_MARKS=0: off; 1: on, as by default; anything else, or empty: as if unset."""
import os
import sys

SYSTEMS = ("win32", "linux", "darwin")   # (sys.platform's names)


def on(env=None):
    asked = (os.environ if env is None else env).get("SSBU_STORE_MARKS", "").strip()
    here = sys.platform in SYSTEMS
    if asked == "1" and not here:   # (the game's first store would end it)
        raise SystemExit("SSBU_STORE_MARKS=1 is for Windows, Linux and macOS only: this system's runtime has no place for the marks. Remove the setting.")
    return here and asked != "0"
