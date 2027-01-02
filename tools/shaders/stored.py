"""Which shader files have still to be stored compressed ("Save disk space").

The tool that makes them stores each as it writes it. Only the others are looked at: those the game wrote as it was played, and those of a
time when nothing was stored. Asking Windows about all 30,000 to 65,000 of them was 13 of the 14 last seconds of every preparation."""
import os

NOTE = "stored.txt"   # (in the cache folder: how, and until when every file has been seen to)


def _read(cache):
    try:
        with open(os.path.join(cache, NOTE), encoding="utf-8") as f:
            how, until = f.read().split()
        return how, float(until)
    except (OSError, ValueError):
        return "", 0.0


def left(cache, how, began):
    """The files to be stored, for a run that began then and whose own SPIR-V files are stored as they are made."""
    was, until = _read(cache)
    since = until if was == how else 0.0
    out = []
    with os.scandir(cache) as files:
        for f in files:
            own = f.name.endswith(".spv")
            if own or f.name.endswith(".dxbc"):
                made = f.stat(follow_symlinks=False).st_ctime   # (when it was put there: its date says when it was last used)
                if made >= since and not (own and made >= began):
                    out.append(f.path)
    return out


def note(cache, how, began):
    """All of them are, up to when this run began: what a game writes from then on is looked at the next time."""
    try:
        with open(os.path.join(cache, NOTE), "w", encoding="utf-8", newline="\n") as f:
            f.write(f"{how} {began:.3f}\n")
    except OSError:
        pass
