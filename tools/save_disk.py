#!/usr/bin/env python3
"""The launcher's "Save disk space" (Settings > Storage; OpenSmash.Core DiskSpace.cs): config/save_disk.txt, "on" or
"off". One rule, read the same way by tools/build_game.py, tools/compact.py, tools/shader_aot.py, the installer
(tools/install_opensmash.ps1) and the launcher:

  - the file says "on" or "off": that (any case, any line ending);
  - no file: ON, the default since 0.6.4, in a new install and in one updated from an older version.

An install whose game data is a decrypted copy (0.6.3 or older with it off: dump/modules/romfs.cfg without romfs.crypt)
keeps that copy: an update does not set the data up again (tools/build_game.py romfs_done), and nothing removes it - it can
be made again only while its player still has the game's own file. Such an install gives back what the build can make again,
and does not start to need the game's file.

On: the game data is read from the game's own file (no 14 GB decrypted copy, the file must stay where it is), the
disk a finished build no longer needs is given back, and the objects, the compiler and the shaders are stored
compressed by Windows. OPENSMASH_SAVE_DISK_DEFAULT=off: a missing file is off, as 0.6.3."""
import os

FILE = os.path.join("config", "save_disk.txt")


def saving(root, write=True):
    """True when "Save disk space" is on for the install in root (the rule above). write: not used any more (an older
    install got "off" written, up to 0.6.4's fourth test version)."""
    path = os.path.join(root, FILE)
    try:
        with open(path, encoding="utf-8-sig", errors="replace") as f:
            return f.read().strip().lower().startswith("on")
    except FileNotFoundError:
        pass
    except OSError:
        return False
    return os.environ.get("OPENSMASH_SAVE_DISK_DEFAULT", "").strip().lower() != "off"


if __name__ == "__main__":
    import sys
    root = sys.argv[1] if len(sys.argv) > 1 else os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    print("on" if saving(root) else "off")
