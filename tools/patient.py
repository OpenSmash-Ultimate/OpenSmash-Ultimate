"""A rename or a removal that Windows refuses for a moment, tried again for up to half a minute.

What was just downloaded or unpacked is read by other programs, an antivirus most often. While one has a file open,
Windows refuses to rename the file, or any folder it is in, and may refuse to delete it: "access denied" (WinError 5) or
"in use" (32). A tester's setup of 0.6.4-rc.4 stopped twice there with the whole compiler unpacked (deps/llvm.partial).
Other systems rename open files: there the first answer counts."""
import os
import shutil
import time

WAIT, PAUSE, SAY = 30, 0.5, 2   # (seconds: tried for so long, so far apart, and said once it lasts so long)


class Refused(PermissionError):
    """Still refused after WAIT seconds: str() is the sentence for the player."""


def again(do, what, log=print):
    """do()'s result; tried again while Windows refuses it. `what` names the thing in the messages."""
    began, said = time.monotonic(), False
    while True:
        try:
            done = do()
        except OSError as e:
            # (145: a folder "not empty", whose last deleted file another program still has open)
            if os.name != "nt" or not (isinstance(e, PermissionError) or getattr(e, "winerror", None) == 145):
                raise
            waited = time.monotonic() - began
            if waited >= WAIT:
                raise Refused(f"Windows refused {what} for {waited:.0f} s ({e}). Another program holds its files, most often an "
                              "antivirus that reads what is new. Wait until it is done, or leave the OpenSmash folder out of its "
                              "checks, then run this again.") from e
            if waited >= SAY and not said:
                said = True
                log(f"  Windows refuses {what} (another program holds its files, an antivirus most often): trying again for up to {WAIT} s")
            time.sleep(PAUSE)
        else:
            if said:
                log(f"  {what}: done after {time.monotonic() - began:.0f} s")
            return done


def replace(new, name, what=None, log=print):
    """os.replace(new, name)"""
    return again(lambda: os.replace(new, name), what or "putting " + os.path.basename(name) + " in place", log)


def rmtree(folder, log=print):
    """The folder and all in it deleted; nothing when it is not there."""
    def go():
        if os.path.lexists(folder):
            shutil.rmtree(folder)
    again(go, "deleting " + os.path.basename(folder), log)
