# DLC and unlocks

[← README](../README.md) · [Setup guide](BUILDING.md) · [13.0.5 update](UPDATES.md) · [Multiplayer](MULTIPLAYER.md)

Three separate things are involved:

1. **Telling the game which DLC you own**, with a small list file called `aoc.cfg`.
2. **Building the DLC fighters' code**, which the normal build does by itself.
3. **Unlocking everything on your save.** The launcher does it by itself before each start (the [complete save](#the-complete-save)). `launchers\Unlock All Fighters.bat` still unlocks only the base-game fighters, by hand.

## Contents

- [The DLC fighters in 13.0.5](#the-dlc-fighters-in-1305)
- [Turn on your DLC](#turn-on-your-dlc)
- [The complete save](#the-complete-save)
- [Unlock every base-game fighter](#unlock-every-base-game-fighter)
- [Other ways to run the unlock tool](#other-ways-to-run-the-unlock-tool)
- [What the unlock tool changes](#what-the-unlock-tool-changes)

## The DLC fighters in 13.0.5

OpenSmash plays version 13.0.5, the game's last update, and 13.0.5 has every DLC fighter: Piranha Plant, Joker, Hero, Banjo & Kazooie, Terry, Byleth, Min Min, Steve, Sephiroth, Pyra/Mythra, **Kazuya** and **Sora**. Which of them you can play depends on the DLC you own and turn on ([below](#turn-on-your-dlc)).

The build extracts and compiles the 98 modules in the game archive's `prebuilt:/nro/release/` folder: fighters, but also shared logic, items and special modes. That doesn't mean every fighter, stage or mode has been tested in a match.

## Turn on your DLC

Without `aoc.cfg`, the game sees no DLC. **With `OpenSmash.exe`**, put your DLC `.nsp` files in the game folder you give it (loose, or in a folder named `dlc` there), next to the game and its 13.0.5 update, and run it: it makes `aoc.cfg` itself, and reads the DLC again each time it runs, so DLC added after the first build counts too. With an emulator's installed-content folder (yuzu's or Ryujinx's `registered`), install the DLC in the emulator and give that folder.

**DLC you get after the install:** in the launcher, open **Settings → DLC** (**Settings → Manage Install → DLC** in the Windows launcher) and press **Add DLC files** (your `.nsp` or `.nsz` files, or an `.xci` with the DLC in it) or **Add a folder** (a folder of them, or an emulator's `registered` folder). The launcher uses the keys folder of the install (it asks for one if that folder is gone), checks that each file is an add-on content of Super Smash Bros. Ultimate, and adds it to `aoc.cfg`: the DLC already on stays on. Nothing is copied and nothing is built again: the game reads the list when it starts. The tab shows how many add-on contents are on. A later update that reads the game folder's DLC again adds to this list instead of replacing it (`nca.py aoc-cfg --merge`).

To make `aoc.cfg` by hand from your own DLC files:

1. Put your DLC `.nsp` files in a folder, for example `D:\MyDump\dlc`. (An installed-content folder, such as an emulator's `registered` folder, works too.)
2. Open PowerShell in the OpenSmash folder ([how](BUILDING.md#step-6-open-powershell-in-the-opensmash-folder)) and run:

   ```powershell
   python tools/nca.py aoc-cfg "D:\MyDump\dlc" --keys "D:\MyKeys" --out dump/modules/aoc.cfg
   ```

   It answers `wrote dump/modules/aoc.cfg:` and how many add-ons it found.

3. If you've already built the game, build it again so it matches:

   ```powershell
   python tools/arc.py nro
   python tools/recomp.py all dump/exefs --out build --jobs 8
   ```

   (Use the `--jobs` number from [step 14](BUILDING.md#step-14-build-the-game).)

The next time the game starts, it may announce new fighters, stages, music or costumes. In multiplayer, every player should have the same DLC.

## The complete save

Without it, the game keeps announcing things you unlocked: a new challenger, a fighter who joined the battle, new songs, a milestone, a Challenges panel. The launcher's **complete save** gives your save all of that already given and already shown, so the game has nothing to announce:

- every base-game fighter selectable, and no challenger waiting;
- the Challenges board cleared, 124 of 124 (its rewards counted as given);
- every base-game song, known (no "new song" notice);
- the Mii Fighter outfits that are not paid add-ons, the Vault's movies, and the "how to play" pages a mode shows the first time;
- the milestones and notices the game would add for these, marked as already shown.

It is **on by default**. The launcher (`OpenSmash.exe`, and the Linux and macOS launcher) applies it **before each start of the game**, only while the game is closed. Once the save is complete, it changes nothing.

- **To turn it off:** in `OpenSmash.exe`, **Settings → Game → Complete save → Off**. The Linux and macOS launcher has no switch for it yet: write `off` in `config/complete_save.txt`. The environment variable `SSBU_COMPLETE_SAVE=0` turns it off too (`1` turns it on), whatever the setting says.
- **What it did:** `build\complete_save.log`.
- **Backup:** before it changes your save, it copies it to `save_backups\system_data.bin.before-complete-<date>`. To undo, close the game and copy that file back over `save\0123456789abcdeffedcba9876543210\save_data\system_data.bin`, then turn the complete save off.

It never touches:

- the DLC fighters, songs and outfits: the game unlocks those itself from the DLC you turned on, and announces them once, one screen per DLC fighter (press a button for each);
- your name tags, controls, rule sets, settings, records, replays, spirits, gold, Mii fighters and profile icon;
- online data and mastery points.

**A brand-new save:** the game makes its save the first time it starts, so the first session still starts locked. The launcher completes the save at the next start. On that start the game may still give you one spirit ("Congratulations!" and its picture), once.

The complete save knows 13.0.5's save only. It checks that the game built here is 13.0.5 and that the save was last written by 13.0.5. Otherwise it changes nothing and writes why in the log. It also waits when the game was stopped while it saved: the game finishes that save at its next start.

## Unlock every base-game fighter

With the [complete save](#the-complete-save) on (the default), you don't need this tool. It is for when the complete save is off and you want only the fighters.


The game starts with only the original eight fighters unlocked. `launchers\Unlock All Fighters.bat` unlocks the rest of the base-game roster on your own save.

1. Start the game once and wait for the main menu, so it creates a save. Then close it.
2. **Make sure every game window is closed.** The game keeps its save in memory and would overwrite the change.
3. Double-click **`launchers\Unlock All Fighters.bat`** in the OpenSmash folder.
4. Read what it says. It makes a dated backup of your save in `save_backups\` first: keep it.
5. Start the game again. Unlock notices appear for the new fighters: skip each with the **X** button (<kbd>C</kbd> on the keyboard).

**Mii Fighters** may need to be made first, under **Games & More → Mii Fighters**, before they appear on character select. To give them your own Miis' faces, import your Miis first ([Your own Miis](PLAYING.md#your-own-miis)).

The tool runs with Windows' built-in PowerShell, so it doesn't need Python. It refuses to run while the game is open, works only when the game built here is 13.0.5 (it changes nothing otherwise), and replaces the save only after making the backup. Running it again once every fighter is unlocked changes nothing.

**To undo:** close the game, then copy the backup the tool reported back over the `system_data.bin` it names.

## Other ways to run the unlock tool

From PowerShell in the OpenSmash folder. `--dry-run` (`-DryRun`) shows what would change without changing anything:

```powershell
python tools/unlock_all.py --dry-run
python tools/unlock_all.py
python tools/unlock_all.py --save "D:\MySave\system_data.bin" --dry-run
powershell -NoProfile -File tools/Unlock-All-Fighters.ps1 -DryRun
```

- Without `--save`, the tools use the OpenSmash folder's own save.
- They check that the game built here is 13.0.5, from its program's build ID.
- They know 13.0.5's `system_data.bin` layout, and change nothing for any other version.
- They don't convert saves (13.0.5 upgrades an older save itself, [below](#1305s-save)) and don't install DLC. They never need anyone else's save.

## What the complete save changes

All in `system_data.bin` (13.0.5's layout). Only bits are set, never cleared, and only where they are missing:

| Offset | What | Written |
|---|---|---|
| `0x53ff40` + 8 × fighter | fighter entries 0-73 | selectable, challenger state cleared, an encounter order when it has none |
| `0x54fed8` + 8 × record | milestone records | 0, 2-65 (the ones the game adds once every fighter is unlocked) and 133-134 (the Challenges board's), dated now, where missing |
| `0x5506a8` | one "already shown" bit per milestone | the same records |
| `0x555bb8` | the Challenges board, 3 bits per challenge | "cleared" and "shown" for all 124 |
| `0x1d0` / `0x5b45dc` | songs owned / songs known | every base-game song |
| `0x20` / `0x54` | Mii hats / bodies | those that are not paid add-ons |
| `0x30c` / `0x310` | Vault movies / "how to play" pages read | all |
| `0x328` | notices already shown | bit 4: "Spirit Board with up to 4 players" |

The lists of songs, outfits, movies and pages come from the game's own data: `python tools/complete_save_masks.py --check` reads them from your `data.arc` and compares them with the launcher's (`OpenSmash.Core/CompleteSave.cs`).

## What the unlock tool changes

Each base-game fighter has a selection and challenger entry, and a separate "joined a battle" milestone. The tool sets the selection flag, clears a pending challenger, gives the fighter an encounter order if it has none, and marks milestones 0 and 2-65 as reached and already shown (dated now where missing), at the same offsets as the launcher's complete save (`0x53ff40`, `0x54fed8`, `0x5506a8`). Every byte outside those tables stays as it was.

The tool before 0.6.0 put its milestone records 6 places early (`0x54fea8` + 8 × `save_no`), so Dark Samus's record landed at `0x54fec8`, just before the table. The tool and the launcher's complete save now clear that one record (dated, "how" 3) when they find it; the records the old tool wrote inside the table are kept.

### 13.0.5's save

If an older OpenSmash built your folder from 11.0.0 and it was then [set up again as 13.0.5](UPDATES.md#a-folder-built-from-another-version), your save was made by 11.0.0. 13.0.5 keeps 11.0.0's layout, so that save carries over:

- The save is the same size, with the same format number at offset 4 (`0x1b`). Offset 8 holds the version that last wrote it: `0xb000` for 11.0.0, `0xd005` for 13.0.5. When 13.0.5 loads an 11.0.0 save, it changes that field and a few counters and moves no tables.
- Fighter entries are indexed by `save_no` from `ui/param/database/ui_chara_db.prc`: 0–73 for the base game and 74–83 for the earlier DLC fighters, the same in both versions. 13.0.5 adds 84 (Kazuya) and 85 (Sora), with their milestones after the other DLC fighters'.
- The game sets the DLC fighters' flags itself when their DLC is installed, so the tools leave entries 74 and up alone.

This was checked on copies of saves: on 13.0.5, a partly locked save showed exactly the fighters its flags say, and after the tool ran, character select showed the full roster.
