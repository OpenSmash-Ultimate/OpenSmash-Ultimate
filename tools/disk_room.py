"""The free space a build needs from where it is, and what the player is told when it is not there (Windows, macOS).

The installer's first check (tools/install_opensmash.ps1 Get-SetupNeedGb) asks for what an install takes when OpenSmash's own
compiler makes most of the game: 8 GB. On the few PCs where that compiler cannot run (Smart App Control, an antivirus:
tools/occ_build.py) clang makes all of it, and that needs more. Which of the two it is, is only known when the compiler is
there and has been tried, about a minute into an install and before the first of the game's C is written: recomp.py
build_all asks before_build() then. Too little room stops the build there, with the figure and the reason, rather than
an hour later on a full disk. The installer reads why our compiler did not run (build/occ/blocked.txt) and asks for the
higher figure from its first step on, so the setup that is started again does not get this far to be told a second time.

On macOS (tools/mac/gen_mac.py, by recomp.py build_all too) only a build that clang makes is asked for more: the installer's
first check (tools/mac/install_mac.py check_room) has asked for what one with our own compiler takes.

A disk that fills up all the same (other programs write to it too) ends in some tool's own error, or in none at all:
when a step fails and the disk is as good as full, build_game.py says that instead (when_full).

SSBU_DISK_ROOM=0: neither is looked at."""
import os
import shutil
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXIT = 28   # (recomp.py's exit code for "not enough room": build_game.py run() takes the text from SAID)
SAID = os.path.join("build", "disk_room.txt")
FULL_GB = 1.0   # (a tool that failed for want of space takes its half-written file away again: the library, 0.9 GB)
# What a build takes from its start on, in GB, when all of the game's C is written: with our compiler, with clang alone.
# (peaks, with 1 to 2 GB to spare for Windows; clang alone: 5.7 GB of C and 2.3 GB of objects, stored compressed as they
# are made, or as they are on a disk without that)
OURS, OURS_PLAIN, CLANG, CLANG_PLAIN = 2.0, 4.0, 6.5, 12.0
CLANG_MAC = 9.0   # (macOS, "Save disk space" on: the C is stored compressed only when ours writes it. An estimate from the same sizes)


def on():
    return sys.platform in ("win32", "darwin") and os.environ.get("SSBU_DISK_ROOM", "").strip() != "0"


def free_gb(path):
    """Free space where path is, in GB; None when the system does not say."""
    try:
        return shutil.disk_usage(path).free / 2**30
    except OSError:
        return None


def drive(path):
    return os.path.splitdrive(os.path.abspath(path))[0] or os.path.abspath(path)


def volume(path):
    """(the file system's name, its flags) of the disk path is on, past junctions and mounted folders; None when Windows does not say."""
    if sys.platform != "win32":
        return None
    import ctypes
    k = ctypes.windll.kernel32
    root, name, flags = ctypes.create_unicode_buffer(1024), ctypes.create_unicode_buffer(64), ctypes.c_uint32()
    if not k.GetVolumePathNameW(ctypes.c_wchar_p(os.path.realpath(path)), root, 1024):
        return None
    if not k.GetVolumeInformationW(root, None, 0, None, None, ctypes.byref(flags), name, 64):
        return None
    return name.value, flags.value


def stores_compressed(path):
    """Whether Windows can store files of this disk compressed (tools/compact.py): NTFS alone."""
    v = volume(path)
    return v is not None and v[0].upper() == "NTFS"


def need_gb(share, clang, compressed):
    """What the build still takes when `share` (0 to 1) of the game's code is to be written again."""
    if share <= 0:
        return 0.0
    whole = (CLANG_MAC if compressed and sys.platform == "darwin" else CLANG if compressed else CLANG_PLAIN) if clang else OURS if compressed else OURS_PLAIN
    return 1.0 + (whole - 1.0) * min(1.0, share)   # (1.0: the library, which any change links again)


def text(free, need, where, why_blocked=None, clang=False):
    more = max(0.1, need - free)
    why = ""
    if clang:
        why = (f"OpenSmash's own fast compiler could not run on this {'Mac' if sys.platform == 'darwin' else 'PC'}" + (f" ({why_blocked})" if why_blocked else "") + ", so the slower one "
               "has to build all of the game, and that needs more room than the setup asked for at its start.\n")
    return (f"{why}Not enough free space: {free:.1f} GB are free on {where} and the build needs {need:.1f} GB there from here on. Free at "
            f"least {more:.1f} GB more. Everything prepared so far is kept.")


def blocked(tree=ROOT):
    """Why our own compiler did not run (tools/occ_build.py BLOCKED), None when it did."""
    try:
        with open(os.path.join(tree, "build", "occ", "blocked.txt"), encoding="utf-8") as f:
            return f.read().strip().removeprefix("during the build: ") or None
    except (OSError, ValueError):
        return None


def before_build(share, clang, compressing, tree=ROOT):
    """recomp.py build_all's, once it knows what is to be written, who compiles it and whether the files are stored compressed as they
    are made (tools/tidy.py): ends the program (EXIT) with the text
    for the player when the room is not there."""
    mac = sys.platform == "darwin"
    if not on() or mac and not clang:
        return
    free = free_gb(tree)
    need = need_gb(share, clang, compressing and (mac or stores_compressed(tree)))
    if free is None or free >= need:
        return
    said = text(free, need, drive(tree), blocked(tree), clang)
    print(said, flush=True)
    try:
        with open(os.path.join(tree, SAID), "w", encoding="utf-8") as f:
            f.write(said)
    except OSError:
        pass
    raise SystemExit(EXIT)


def said(tree=ROOT):
    """What before_build said, once."""
    path = os.path.join(tree, SAID)
    try:
        with open(path, encoding="utf-8") as f:
            words = f.read().strip()
        os.remove(path)
        return words or None
    except OSError:
        return None


FULL = ("The disk was full, so the step above could not write its files. Free at least 3 GB there. Nothing is lost: the setup goes "
        "on from the last file it finished.")


def was_full(words, tree=ROOT):
    """Whether a step failed for want of space: asked as it fails (words: what its tool said), as the half-written files it takes
    away leave room again. macOS (tools/mac/build_mac.py), which ends with EXIT then."""
    return on() and ("No space left on device" in words or when_full(tree) is not None)


def when_full(tree=ROOT):
    """After a step that failed: the text for the player when the disk is as good as full, else None."""
    free = free_gb(tree) if on() else None
    if free is None or free >= FULL_GB:
        return None
    return (f"The disk is full: only {free:.1f} GB are free on {drive(tree)}, so the step above could not write its files. Free at least "
            f"{3 - free:.0f} GB more there. Nothing is lost: the setup goes on from the last file it finished.")
