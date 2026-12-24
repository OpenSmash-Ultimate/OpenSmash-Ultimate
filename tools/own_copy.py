# SPDX-License-Identifier: GPL-3.0-or-later
"""The launcher's "Make my own copy" (Settings > Storage): the update's data, read from the player's own update file until now, is
copied into the install (3.8 GB), and that file is not needed any more (tools/update.py own_copy).

    python tools/own_copy.py        0: done, or done before; 1: not done, and the last line says why; nothing was changed then"""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import update  # noqa: E402


def main():
    for out in (sys.stdout, sys.stderr):
        out.reconfigure(encoding="utf-8", errors="replace")
    modules = os.path.join(update.DUMP, "modules")
    try:
        made = update.own_copy(modules)
    except (update.NoCopy, update.CryptDamaged, OSError) as e:
        half = os.path.join(modules, "romfs_patch.bin.partial")
        try:
            os.remove(half)
        except OSError:
            pass
        print(e)
        return 1
    print("The update's data is OpenSmash's own copy now: the update file can be moved or deleted." if made else
          "The update's data is OpenSmash's own copy already.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
