"""A rename or a removal that Windows refuses for a moment, tried again for up to half a minute.

What was just downloaded or unpacked is read by other programs, an antivirus most often. While one has a file open,
Windows refuses to rename the file, or any folder it is in, and may refuse to delete it: "access denied" (WinError 5) or
"in use" (32). A tester's setup of 0.6.4-rc.4 stopped twice there with the whole compiler unpacked (deps/llvm.partial).
Other systems rename open files: there the first answer counts."""
import os
import shutil
import stat
import sys
import time

# (seconds: tried for so long; the first pause, each the double of the one before up to the longest; said once it lasts so long)
WAIT, PAUSE, LONGEST, SAY = 30, 0.25, 4, 2
# access denied, in use, a part of it locked, a folder "not empty" whose last deleted file another program still has open, mapped
# into another program's memory. Nothing else is waited for: a full disk stays full.
HELD = (5, 32, 33, 145, 1224)


# What Windows answers when an antivirus holds a file for a virus or unwanted software, or has taken it away for that. Never waited for,
# never tried in another way: whether to give the file back is the player's to say, in the antivirus.
VIRUS = (225, 226)
# And when its application control (Smart App Control, a company's policy, or an antivirus's own) lets a program not run. Nothing goes
# around that either.
POLICY = 4551


def program(e):
    """The program that was to start when the error came (Windows does not name it), or None."""
    at, name = e.__traceback__, None
    while not name and at:
        code, those = at.tb_frame.f_code, at.tb_frame.f_locals
        if code.co_name == "__init__" and os.path.basename(code.co_filename) == "subprocess.py" and those.get("args"):
            name = those.get("executable") or (those["args"] if isinstance(those["args"], str) else those["args"][0])
        at = at.tb_next
    return os.fsdecode(name) if name else None


def compiler_gone(e):
    """Whether the error is that the C compiler, there a moment ago, is no longer: an antivirus took it away, most likely (0.6.4:
    WinError 2 at the first file of the game, on four PCs of one evening)."""
    if getattr(e, "winerror", None) not in (2, 3):
        return False
    name = program(e)
    return bool(name) and os.path.basename(name).lower() in ("clang-cl", "clang-cl.exe") and not shutil.which(name)


def blocked(e):
    """The sentence for the player about a file or program that an antivirus or Windows' application control blocked, None for another
    error. The launcher knows it by its first words and shows it in the player's language (OpenSmash.Core/InstallGuards.cs)."""
    if getattr(e, "winerror", None) not in (*VIRUS, POLICY):
        return None
    name = e.filename2 or e.filename or program(e)
    name = os.fsdecode(name) if name else "a file of OpenSmash"
    root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    if os.path.isabs(name) and os.path.normcase(name).startswith(os.path.normcase(root) + os.sep):
        name = name[len(root) + 1:]
    if e.winerror == POLICY:
        return (f"Windows' application control blocked {name} (WinError {POLICY}). With Smart App Control on, Windows runs only programs it "
                "knows, and it has no exception for one program: OpenSmash is built on this PC, so it cannot run while that is on (Windows "
                "Security > App & browser control > Smart App Control settings). On a company's or a school's PC its administrator decides.")
    return (f"An antivirus blocked {name[:-4] if name.endswith('.new') else name} (Windows error {e.winerror}: a virus or unwanted software). "
            "Look in the antivirus's protection history (Windows Security > Virus & threat protection > Protection history): if you trust "
            "OpenSmash, restore the file there, then run this again; it carries on where it stopped.")


class Refused(PermissionError):
    """Still refused after WAIT seconds: str() is the sentence for the player."""


def holders(path):
    """The names of the programs that have the file open, as Windows' Restart Manager tells anyone who asks; [] when it does not know
    (an antivirus works below it), or on another system."""
    if os.name != "nt" or not os.path.isfile(path):
        return []
    import ctypes
    from ctypes import byref, c_uint32 as u32, c_wchar as wchar

    class Process(ctypes.Structure):   # (RM_PROCESS_INFO)
        _fields_ = [("pid", u32), ("started", u32 * 2), ("name", wchar * 256), ("service", wchar * 64), ("kind", u32), ("status", u32),
                    ("session", u32), ("restartable", u32)]
    try:
        rm = ctypes.WinDLL("rstrtmgr")
        session, key = u32(), ctypes.create_unicode_buffer(33)
        if rm.RmStartSession(byref(session), 0, key):
            return []
        try:
            needed, count, why, found = u32(), u32(16), u32(), (Process * 16)()
            files = (ctypes.c_wchar_p * 1)(os.path.abspath(path))
            if rm.RmRegisterResources(session, 1, files, 0, None, 0, None) or rm.RmGetList(session, byref(needed), byref(count), found, byref(why)):
                return []
            return sorted({p.name for p in found[:count.value] if p.name and p.pid != os.getpid()})
        finally:
            rm.RmEndSession(session)
    except (OSError, AttributeError):
        return []


def again(do, what, log=print, path=None):
    """do()'s result; tried again while Windows refuses it. `what` names the thing in the messages; path: the file, to say who has it."""
    began, said, pause = time.monotonic(), False, PAUSE
    while True:
        try:
            done = do()
        except OSError as e:
            if os.name != "nt" or not (isinstance(e, PermissionError) or getattr(e, "winerror", None) in HELD):
                raise
            waited = time.monotonic() - began
            if waited >= WAIT:
                who = holders(path) if path else []
                if who:
                    raise Refused(f"Windows refused {what} for {waited:.0f} s ({e}). It is open in: {', '.join(who)}. Close that, then run "
                                  "this again.") from e
                raise Refused(f"Windows refused {what} for {waited:.0f} s ({e}). Another program holds its files, most often an "
                              "antivirus that reads what is new. Wait until it is done, or leave the OpenSmash folder out of its "
                              "checks, then run this again.") from e
            if waited >= SAY and not said:
                said = True
                log(f"  Windows refuses {what} (another program holds its files, an antivirus most often): trying again for up to {WAIT} s")
            time.sleep(min(pause, max(0.05, WAIT - waited)))
            pause = min(2 * pause, LONGEST)
        else:
            if said:
                log(f"  {what}: done after {time.monotonic() - began:.0f} s")
            return done


def replace(new, name, what=None, log=print):
    """os.replace(new, name)"""
    return again(lambda: os.replace(new, name), what or "putting " + os.path.basename(name) + " in place", log)


def remove(path, log=print):
    """os.remove(path)"""
    return again(lambda: os.remove(path), "deleting " + os.path.join(os.path.basename(os.path.dirname(path)), os.path.basename(path)), log, path)


def _writable(do, path, error):
    """(shutil.rmtree's, for what it could not delete) A file marked "read-only" is refused with the same "access denied" as one
    another program holds, for as long as one waits: the mark is taken away and it is deleted."""
    e = error[1] if isinstance(error, tuple) else error
    if os.name != "nt" or not isinstance(e, PermissionError) or not os.lstat(path).st_file_attributes & stat.FILE_ATTRIBUTE_READONLY:
        raise e
    os.chmod(path, stat.S_IWRITE)
    do(path)


def rmtree(folder, log=print):
    """The folder and all in it deleted; nothing when it is not there."""
    def go():
        if os.path.lexists(folder):
            shutil.rmtree(folder, **{"onexc" if sys.version_info >= (3, 12) else "onerror": _writable})
    again(go, "deleting " + os.path.basename(folder), log)
