#!/usr/bin/env python3
"""Unlock every fighter in a save, without earning them.

Usage:
  unlock_all.py [--save <system_data.bin>] [--dry-run]

The save is by default the one the game uses, save/<user>/save_data/system_data.bin. Where the
tables are depends on the game version: the tool checks that the game is 13.0.5 (its main
module's build id, LAYOUTS) and otherwise changes nothing rather than write at the wrong place.
The save keeps two tables (the same offsets as the launcher's complete save, OpenSmash.Core/CompleteSave.cs),
indexed as below:
  FLAGS       8 bytes per fighter, by save_no from ui_chara_db.prc (0 Mario ... 73 Mii Gunner, 74-83 the DLC
              fighters, then 84 Kazuya (12.0.0) and 85 Sora (13.0.0): the game unlocks those itself when their
              add-on content is installed, so this tool leaves them alone): [0] 1 = selectable, [1..3] challenger
              state (a challenger the player lost to, still to be rematched), [4] the order fighters were first met.
  MILESTONES  the game's milestones, 8 bytes each: bits 0-11 year, 12-15 month, 16-20 day, 21-25 hour, 26-31
              minute, 32-37 second, 48-55 how, 63 set; and REACHED, a bit per milestone: "already shown".
Each locked fighter gets the flag set, the challenger state cleared and the next order number. Then the
milestones the game itself adds once every base-game fighter is unlocked (0 and 2-65, how 4) are written dated
now where missing, with their "already shown" bits, so the next start announces nothing (CompleteSave.cs's
FighterMilestones).
Before 0.6.0 this tool wrote a "joined the battle" record per fighter at 0x54fea8 + 8 * save_no: the milestone
table starts at 0x54fed8 (the game's own save section table), so those landed 6 milestones early, and Dark
Samus's at 0x54fec8, outside the table. Such a record there (how 3, bit 63; the game keeps 0 there) is cleared.
A copy of the save is written first, to save_backups/ beside the save folder
(system_data.bin.before-unlock-<time>); copy it back over system_data.bin to undo.
Run it only while the game is closed: the game writes its save from memory. It changes nothing
while a save the game was writing is unfinished (save/<user>.commit: the game finishes it at its
next start).
"""
import argparse
import datetime
import os
import shutil
import struct
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SAVE = os.path.join("save", "0123456789abcdeffedcba9876543210", "save_data", "system_data.bin")
# the save layout, by the build id of the game's main module (tools/game_version.py's; this file
# is copied into packages on its own): (game version, save size, FLAGS, MILESTONES, REACHED), as CompleteSave.cs
LAYOUTS = {
    "21450C647B8C5940ED5B68218EA128FD3C5D597D": ("13.0.5", 0x5B4AF8, 0x53FF40, 0x54FED8, 0x5506A8),
}
FIGHTER_MILESTONES = [0] + list(range(2, 66))   # (CompleteSave.cs)
OLD_DARK_SAMUS = 0x54FEC8                        # (where the tool before 0.6.0 put Dark Samus's record)
STARTERS = {0, 1, 2, 3, 5, 6, 7, 8}   # Mario, Donkey Kong, Link, Samus, Yoshi, Kirby, Fox, Pikachu
FIGHTERS = ["Mario", "Donkey Kong", "Link", "Samus", "Dark Samus", "Yoshi", "Kirby", "Fox", "Pikachu", "Luigi",
            "Ness", "Captain Falcon", "Jigglypuff", "Peach", "Daisy", "Bowser", "Ice Climbers", "Sheik", "Zelda",
            "Dr. Mario", "Pichu", "Falco", "Marth", "Lucina", "Young Link", "Ganondorf", "Mewtwo", "Roy", "Chrom",
            "Mr. Game & Watch", "Meta Knight", "Pit", "Dark Pit", "Zero Suit Samus", "Wario", "Snake", "Ike",
            "Pokemon Trainer", "Diddy Kong", "Lucas", "Sonic", "King Dedede", "Olimar", "Lucario", "R.O.B.",
            "Toon Link", "Wolf", "Villager", "Mega Man", "Wii Fit Trainer", "Rosalina & Luma", "Little Mac",
            "Greninja", "Palutena", "Pac-Man", "Robin", "Shulk", "Bowser Jr.", "Duck Hunt", "Ryu", "Ken", "Cloud",
            "Corrin", "Bayonetta", "Richter", "Inkling", "Ridley", "King K. Rool", "Simon", "Isabelle",
            "Incineroar", "Mii Brawler", "Mii Swordfighter", "Mii Gunner"]   # by save_no
HOW = 4


def record(t, how=HOW):
    return (t.year | t.month << 12 | t.day << 16 | t.hour << 21 | t.minute << 26 | t.second << 32
            | how << 48 | 1 << 63)


def unlock(data, now):
    """data (a save of the known layout, checked) unlocked in place; (fighters unlocked, milestones marked, old
    record cleared)"""
    _v, _size, FLAGS, MILESTONES, REACHED = next(iter(LAYOUTS.values()))
    flags = [data[FLAGS + 8 * n: FLAGS + 8 * n + 8] for n in range(len(FIGHTERS))]
    order = max(f[4] for f in flags)
    added = []
    for n, name in enumerate(FIGHTERS):
        if flags[n][0]:
            continue
        if not flags[n][4] and order < 255:
            order += 1
        data[FLAGS + 8 * n: FLAGS + 8 * n + 5] = bytes([1, 0, 0, 0, flags[n][4] or order])
        added.append(name)
    rec, marked = record(now), 0
    for m in FIGHTER_MILESTONES:
        has = struct.unpack_from("<Q", data, MILESTONES + 8 * m)[0] != 0
        reached = data[REACHED + m // 8] >> (m % 8) & 1
        if has and reached:
            continue
        if not has:
            struct.pack_into("<Q", data, MILESTONES + 8 * m, rec)
        data[REACHED + m // 8] |= 1 << (m % 8)
        marked += 1
    old = struct.unpack_from("<Q", data, OLD_DARK_SAMUS)[0]
    cleared = bool(old >> 63 and (old >> 48) & 0xFF == 3)
    if cleared:
        struct.pack_into("<Q", data, OLD_DARK_SAMUS, 0)
    return added, marked, cleared


def main_build_id(root):
    """The build id of the game's main module (an NSO: the id is in its header)."""
    with open(os.path.join(root, "dump", "exefs", "main"), "rb") as f:
        head = f.read(0x60)
    if head[:4] != b"NSO0":
        raise SystemExit(f"{root}: dump/exefs/main is not a game module")
    return head[0x40:0x60].hex().rstrip("0").upper()


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--root", default=ROOT, help=argparse.SUPPRESS)   # (the OpenSmash folder: tests)
    ap.add_argument("--save", help="the save to change (default: " + SAVE.replace(os.sep, "/") + ")")
    ap.add_argument("--dry-run", action="store_true", help="list what would be unlocked, change nothing")
    a = ap.parse_args()
    build_id = main_build_id(a.root)
    if build_id not in LAYOUTS:
        vt = os.path.join(a.root, "version.txt")
        version = open(vt).readline().strip() if os.path.exists(vt) else "unknown"
        raise SystemExit(f"{os.path.abspath(a.root)} has game version {version} (main {build_id[:16]}): this tool knows the save "
                         f"layout of {', '.join(v[0] for v in LAYOUTS.values())} only, so it changes nothing here")
    version, SAVE_SIZE, FLAGS, MILESTONES, _REACHED = LAYOUTS[build_id]
    a.save = a.save or os.path.join(a.root, SAVE)
    print(f"game version {version}: {a.save}")
    launcher = "launchers/Unlock All Fighters.command" if sys.platform == "darwin" else "Unlock All Fighters"
    if not os.path.isfile(a.save):   # (the game makes it: the first time it reaches the main menu)
        raise SystemExit(f"No save found ({a.save}). Start the game once, reach the main menu, close it, then run "
                         f"{launcher} again.")
    # save/<user>.commit: the game stopped while it saved; its next start finishes that save
    # (runtime/hle_fs.c), which could write over what this tool changes
    marker = os.path.dirname(os.path.dirname(os.path.abspath(a.save))) + ".commit"
    if os.path.exists(marker):
        raise SystemExit(f"The game was stopped while it saved ({marker} is there). Start the game once, reach the main "
                         f"menu (it finishes that save), close it, then run {launcher} again.")

    data = bytearray(open(a.save, "rb").read())
    if len(data) != SAVE_SIZE or struct.unpack_from("<I", data, 0)[0] != SAVE_SIZE:
        raise SystemExit(f"{a.save}: not a system_data.bin of the expected layout ({len(data)} bytes)")
    flags = [data[FLAGS + 8 * n: FLAGS + 8 * n + 8] for n in range(len(FIGHTERS))]
    if any(flags[n][0] != 1 for n in STARTERS) or any(f[0] > 1 or any(f[5:]) for f in flags):
        raise SystemExit("the fighter table does not look as expected: this save's layout is not what this tool knows")
    for m in FIGHTER_MILESTONES:
        old = struct.unpack_from("<Q", data, MILESTONES + 8 * m)[0]
        if old and not old >> 63:
            raise SystemExit(f"unexpected milestone {old:#x}: this save's layout is not what this tool knows")

    added, marked, cleared = unlock(data, datetime.datetime.now())
    if not added and not marked and not cleared:
        print("every fighter is already unlocked")
        return
    print(f"{'would unlock' if a.dry_run else 'unlocking'} {len(added)}: {', '.join(added) or '(none)'}"
          f"; {marked} milestones marked as already shown" + ("; the old tool's misplaced record cleared" if cleared else ""))
    if a.dry_run:
        return
    # save/<user>/save_data/system_data.bin -> save_backups/ beside save/, out of the game's folders
    backups = os.path.join(os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(a.save))))),
                           "save_backups")
    os.makedirs(backups, exist_ok=True)
    stamp = datetime.datetime.now().strftime("%Y%m%d_%H%M%S")
    backup = os.path.join(backups, f"system_data.bin.before-unlock-{stamp}")
    shutil.copy2(a.save, backup)
    with open(a.save, "wb") as f:
        f.write(data)
    print(f"saved; the previous save is {backup}")


if __name__ == "__main__":
    main()
