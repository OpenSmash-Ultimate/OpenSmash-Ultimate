# The 13.0.5 update

[← README](../README.md) · [Setup guide](BUILDING.md) · [DLC and unlocks](DLC-AND-UNLOCKS.md) · [Technical guide](TECHNICAL.md)

OpenSmash builds and plays one version of the game: **13.0.5**, its last update. Among other things, 13.0.5 adds **Kazuya and Sora** (Challenger Packs 10 and 11), so it has every DLC fighter.

One version for everyone means that anyone can play with anyone (the online lobby and Quickplay only put players of the same game together), and that a bug is found and fixed in one game rather than several.

**What has been checked on 13.0.5:** the game data (every block, see [below](#how-the-update-is-applied)), a build of `main` and all 98 fighter modules, and scripted runs through the menus. The title screen reads *Ver. 13.0.5*, the unlock sequence for the new content plays, and character select shows the full roster, Kazuya and Sora included. Matches haven't been checked as thoroughly.

## Contents

- [What counts as 13.0.5](#what-counts-as-1305)
- [How the installer applies it](#how-the-installer-applies-it)
- [A folder built from another version](#a-folder-built-from-another-version)
- [Doing it by hand](#doing-it-by-hand)
- [How the update is applied](#how-the-update-is-applied)

## What counts as 13.0.5

Any of these, from your own Switch:

- **The game and its 13.0.5 update** (an `.nsp`) in your game folder, side by side. The installer applies the update for you. The game as first released (1.0.0) is the best base: the update applies over it exactly. A game with an earlier update merged in works too ([how](#patching-a-merged-base)).
- **The game installed in yuzu or Ryujinx, with its 13.0.5 update installed.** The emulator's installed-content folder holds both.
- **A dump with 13.0.5 merged in already.**
- For the [step-by-step setup](BUILDING.md#part-2-gather-your-game-files): the 13.0.5 update's program `.nca`, and a `romfs.bin` with the 13.0.5 update applied.

Anything else is refused, with what to do:

| Where | What you see |
| :--- | :--- |
| The installer's window | The line under **Game files** turns red: *OpenSmash needs version 13.0.5, and this is …*, followed by what to add. **Set up and build** doesn't go on until the line is fixed: put the 13.0.5 update in the game folder and click **Check files**. |
| The build | Step 4 checks the game's program and step 6 its data. Another version stops the build with *OpenSmash needs version 13.0.5 …* and what to do. |
| The game | A game built from another version doesn't start: it says *This OpenSmash was built from another version of the game*, and what to do. |
| The online lobby | It turns away a game built from another version, such as one an older OpenSmash built from 11.0.0. The overlay (<kbd>F1</kbd>) says *Netplay: OpenSmash needs game 13.0.5: run the installer again*. |

The answer is the same each time: put the game's 13.0.5 update (an `.nsp` file) in your game folder, next to the game, and run `OpenSmash.exe` again. If you made `romfs.bin` by hand, make it again with the 13.0.5 update applied.

## How the installer applies it

When your game folder has the game and its 13.0.5 update side by side, the installer applies the update while it prepares your game files (`tools/build_game.py`, step 6):

1. It takes the game's program from the update and checks that it is 13.0.5's.
2. It reads the game's own data where it is, or first decrypts it into `dump\modules` (about 15 GB) when it is still encrypted as the Switch stores it.
3. `tools/update.py` lays the update over that data. The update's own data goes into `dump\modules\romfs_patch.bin` (about 3.6 GB), and `romfs.layers` maps where each piece of the updated data comes from. Nothing else is copied. This takes a few minutes.
4. Every 16 KB block of the result is checked against the update's own SHA-256 hashes.

- **Over the game as first released (1.0.0),** the update applies exactly, as it does on a Switch, and every block matches.
- **Over a game with an earlier update merged in** (for example 11.0.0 rebuilt into one file, or the game as a console dumps it, already updated), the update is rebuilt over it ([how](#patching-a-merged-base)). Each block that still doesn't match is then looked for by its hash in your game's file and the update's data. With 13.0.5 over a merged 13.0.4, every block matched in the end.
- **When some blocks still can't be confirmed,** the install goes on: `dump\modules\romfs.unverified.txt` lists them with the files each one falls in, and the installer prints a WARNING with their number. If the game then crashes while loading its data, the crash may come from these blocks: the game's log and every crash report say so. A player's merged base once left the files of one model (LoupeSubstance) wrong this way, and the game crashed at boot. The game's original release (1.0.0) with the 13.0.5 update next to it, or a dump with 13.0.5 merged in, always gives data with every block confirmed.

Leave your game files where they are afterwards: the game reads its data from them.

### The 14 GB copy an older version made

An install set up with 0.6.3 or older may still have a decrypted copy of the game's data, about 14 GB, in `dump\modules`. With **Settings > Storage > Save disk space** on (as it is unless you turned it off), the launcher removes that copy by itself while it is open and no game runs. There is nothing to install again. It does it in this order:

1. It finds your own game file in the game folder and compares all of its data with the copy. The file has to be an `.xci`, `.nsp` or `.nca`, not a compressed `.nsz` or `.xcz`, and on a drive inside your computer.
2. It makes the game read your file, and starts the game once, hidden, to see that it does. If SSBU Arena uses the copy, its link is made again too.
3. Only then it deletes the copy, and tells you how much space is free again.

You can play meanwhile: it waits, and goes on afterwards. If any step fails, the copy stays, the game works as before, and **Save disk space** says why. From then on the game needs your game file: if you move it, the launcher asks where it is.

## A folder built from another version

OpenSmash used to build other versions of the game too, and many OpenSmash folders were set up from 11.0.0. Such a folder is **set up again as 13.0.5** the next time you run the installer (`OpenSmash.exe`; on Linux `install-opensmash.sh`, on a Mac `Install OpenSmash.command`), once your game folder has the 13.0.5 update:

1. Put the game's 13.0.5 update `.nsp` in your game folder, next to the game. (With yuzu or Ryujinx, install the update there.)
2. Run the installer. It says *This folder was set up from version 11.0.0 of the game. OpenSmash needs 13.0.5 now*, and sets the folder up again from your game folder.
3. It clears what your old game files made: the game's program, the game data's settings and the update's files, the DLC list, the fighters and the built game. A decrypted copy of the game, if the installer made one, stays, and the update is applied over it. Then it builds the game again, as 13.0.5.

**What stays:** your save, your settings (`controllers.ini`, `display.ini`, the `online_*.txt` files), your multiplayer identity (`netplay_id.txt`), the fonts, and the shaders already prepared. The first time 13.0.5 loads an 11.0.0 save, it upgrades it itself ([13.0.5's save](DLC-AND-UNLOCKS.md#1305s-save)).

Without the update in the game folder, the installer stops before it clears anything and says what to add. The game built before stays as it was until then, but the online lobby turns it away.

> [!TIP]
> **Had a `v13.0.5` folder?** The version tool OpenSmash had before put 13.0.5 in a folder of its own, `v13.0.5\`, with a save of its own. OpenSmash doesn't use that folder any more, and the installer says so when it sets your folder up again. To play on from the save in it, close the game and copy `v13.0.5\save` over the OpenSmash folder's `save\` (keep a copy of the old `save\` if you may want it back). Then `v13.0.5\` can be deleted.

## Doing it by hand

For the [step-by-step setup](BUILDING.md), when you have the game's data without the update (its `romfs.bin`, or a decrypted program `.nca`) and the update's `.nsp`, apply the update yourself, from the OpenSmash folder:

1. Do steps 1 to 9 of the setup guide. In [step 10](BUILDING.md#step-10-connect-your-game-data), connect the game's own data, without the update: its `romfs.bin`, or, with the decrypted `.nca` way, the game's own program `.nca` (not the update's).
2. Keep that configuration under another name, as the update's base:

   ```powershell
   Copy-Item dump\modules\romfs.cfg dump\modules\romfs_base.cfg
   ```

3. Apply the update (example paths):

   ```powershell
   python tools/update.py apply "D:\MyDump\update.nsp" --base dump/modules/romfs_base.cfg --keys "D:\MyKeys"
   ```

4. Go on with steps 11 to 14 (DLC, controllers, fighters, build).

- `apply` writes the update's program into `dump/exefs`, in place of the one from step 8, and the updated data's `dump/modules/romfs.cfg`.
- It takes a few minutes, and ends by reading the whole result back and checking every block. `python tools/update.py verify "D:\MyDump\update.nsp" --keys "D:\MyKeys"` repeats that check on its own.
- Don't move or delete the base's file or `romfs_patch.bin` afterwards: the game reads both.

## How the update is applied

### What it makes

| Where | What |
| :--- | :--- |
| `dump/exefs` | The update's program: `main`, `sdk`, `subsdk0`, `rtld`, `main.npdm`. |
| `dump/modules` | The updated data: `romfs.cfg`, `romfs.layers` and `romfs_patch.bin` (the update's own data, about 3.6 GB), plus `romfs.unverified.txt` when some blocks couldn't be confirmed. The installer also keeps the base's configuration here (`romfs_base.cfg`), and its decrypted copy of the game when it made one. |

Git ignores `dump/`.

### Patching a merged base

An update's data is a patch over the data of the game's **original release**: a map of the new image whose pieces are either the update's own data or bytes of the original release at given places.

If your base is the original release, unpacked, those places are right. `update.py` checks that first (256 blocks across the image against the update's hashes), and then applies the patch exactly. If your base already has an earlier update merged in (for example 11.0.0 rebuilt into one plain file), they aren't, and applying the patch the usual way would give a corrupt game. So `update.py` finds the pieces again:

1. **Files.** data.arc's file tables, in both versions, give every file's place in the new image and in your base. A file the patch takes from the original release is found under its path in the base, or as another file of exactly the same size. Music and movies come from their own table. The padding between files is taken from its neighbours, or is zeros.
2. **Checking.** The update carries a SHA-256 hash for every 16 KB block of the new image, so every guess is checked. A block that fails is solved again with more candidates: the shift of the nearest confirmed data in the original release's own order, the same bytes elsewhere in the image, or zeros. First one piece at a time, then several.
3. **Looking for a block by its hash.** A block still unconfirmed once the whole image is written is looked for as a whole: any 16 KB run, at any offset, of your base's file or of `romfs_patch.bin` whose SHA-256 is the one the update has for that block. Hashing 16 KB at every offset of 16 GB would take far too long, so runs of 32 bytes anchor the search: the block's certain bytes (the update's own data in it), and pieces of its best guess, which is most often wrong in only a few hundred bytes. Only the places where an anchor occurs are hashed, in one pass over each file for all the blocks (under a minute for a 16 GB base). A block found is mapped there in `romfs.layers`.

With 13.0.5 over a merged 13.0.4 base, steps 1 and 2 confirmed **1,074,276 of 1,074,277 blocks**. The last one (inside four model files) was all original-release data, its best guess wrong in 202 bytes; step 3 found it in the base 4 KB before its place, and **every block matched**. With 13.0.5 over a merged 11.0.0 base, steps 1 and 2 had left 8 blocks (inside a few models' material, texture and helper-bone files).

Blocks still unconfirmed after step 3 keep the best guess and are listed in `romfs.unverified.txt`, each with what it holds: data.arc's files by offset, size and path hash (data.arc stores only hashes of its paths), its streams, other RomFS files, or padding. The install goes on, since most players can't dump the original release (a console dumps the game already updated) and a merged base is what they have. `tools/build_game.py` prints a WARNING with their number, the game logs `[fs] warning: game data: N blocks of 16 KB unconfirmed ...` at start, and every crash report carries that line. With the original release's data as the base, the patch applies exactly.

An install made before step 3 existed can be finished in place: `python tools/update.py recover <the 13.0.5 update> --keys <dir>` verifies `dump\modules\romfs.cfg`, looks for the unconfirmed blocks and maps those it finds (`--dry-run` only says which it would find, and where, and changes nothing).

13.0.5 carries a hash of its own for every block. An update that takes some of its hashes from the original release isn't 13.0.5's, and `update.py` refuses it.

### Reading it

The runtime reads the result in place (`runtime/hle_fs.c`). `romfs.cfg` starts with the word `layered`, then names the layer map and its sources: your base file and `romfs_patch.bin`. Nothing else is extracted, and the plain `romfs.cfg` format still works.
