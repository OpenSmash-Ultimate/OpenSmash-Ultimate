#!/usr/bin/env python3
"""The launcher's "Save disk space" (Settings > Storage; OpenSmash.Core DiskSpace.cs): config/save_disk.txt, "on" or
"off". One rule, read the same way by tools/build_game.py, tools/compact.py, tools/shader_aot.py, the installer
(tools/install_opensmash.ps1) and the launcher:

  - the file says "on" or "off": that (any case, any line ending);
  - no file, in an install whose game data was set up as a decrypted copy (dump/modules/romfs.cfg is there and
    romfs.crypt is not - an install from before Save disk space was the default, 0.6.3 or older, with it off): OFF,
    and "off" is written, so every later reader keeps it so. Such an install is left as it is: its data copy stays,
    it never starts to need the game's own file (which its player may have moved or deleted since);
  - no file otherwise (a new install, or one whose data is read in place already): ON, the default since 0.6.4.

On: the game data is read from the game's own file (no 14 GB decrypted copy, the file must stay where it is), the
disk a finished build no longer needs is given back, and the objects, the compiler and the shaders are stored
compressed by Windows. OPENSMASH_SAVE_DISK_DEFAULT=off: a missing file is off, as 0.6.3."""
import os

FILE = os.path.join("config", "save_disk.txt")


def copy_set_up(root):
    """The game data was set up as a decrypted copy, before Save disk space was the default (see above)."""
    modules = os.path.join(root, "dump", "modules")
    return os.path.isfile(os.path.join(modules, "romfs.cfg")) and not os.path.isfile(os.path.join(modules, "romfs.crypt"))


def saving(root, write=True):
    """True when "Save disk space" is on for the install in root (the rule above). write: an older install's "off" is
    written down (never fails: a read-only folder only means the rule is applied again next time)."""
    path = os.path.join(root, FILE)
    try:
        with open(path, encoding="utf-8-sig", errors="replace") as f:
            return f.read().strip().lower().startswith("on")
    except FileNotFoundError:
        pass
    except OSError:
        return False
    if os.environ.get("OPENSMASH_SAVE_DISK_DEFAULT", "").strip().lower() == "off":
        return False
    if copy_set_up(root):
        if write:
            try:
                os.makedirs(os.path.dirname(path), exist_ok=True)
                with open(path, "w", encoding="utf-8", newline="\n") as f:
                    f.write("off\n")
            except OSError:
                pass
        return False
    return True


if __name__ == "__main__":
    import sys
    root = sys.argv[1] if len(sys.argv) > 1 else os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    print("on" if saving(root) else "off")
