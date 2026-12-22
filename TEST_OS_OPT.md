# OpenSmash test build 0.6.4-osopt.2 (branch `test/os-opt`)

**A test build, not a release.** It is v0.6.3 plus the 20-21/12 optimisation work, with the candidate switches turned on.
The game log says `[boot] OpenSmash TEST BUILD 0.6.4-osopt.2` at its start. Install it into a **new, empty folder**,
never over your normal OpenSmash.

## Fixed in test 2 (0.6.4-osopt.2)

- **The base game as a compressed `.nsz`:** with Save disk space on, the game stopped starting after the install ("Game file
  not found"). The set-up now keeps the unpacked copy the game reads (about 14.6 GB in `dump\nsz`). While it unpacks your
  `.nsz` it needs about 30 GB more free disk space than below. A base `.xci` or `.nsp` needs no copy.
- **The game file renamed or moved, then set up again:** the launcher no longer asks for the file at its old place.
- **Online rollback matches with Ice Climbers** no longer desync. The other player needs the fix too: v0.6.3 and test 1
  do not have it, so test this with someone who also has test 2.

## What changed (against v0.6.3)

Install size:
- **Save disk space is ON by default** for new installs: the game data is read from your XCI/NSP in place (no 13.5 GB
  copy), objects, compiler, shaders and the game DLL are stored compressed by Windows. A new install is ~7 GB instead of
  ~40 GB, and asks for ~30 GB free while it builds. Keep the game file where it was: if it moves, the launcher asks for it.
- On an all-AMD PC, Prepare Shaders makes only the shader translation the game uses; on a PC that draws with Vulkan the
  Direct3D 11 shaders are not made (they are made later if the game ever falls back to Direct3D 11).
- An install upgraded from 0.6.3 keeps its setting (Save disk stays OFF there unless you turn it on in Settings > Storage).

Runtime (each one can be turned off, see below):

| Switch (on in this build) | What it does | Measured on the dev PC |
|---|---|---|
| `SSBU_MODS_GATE_FAST=1` | the CSK Collection's wait for mods at boot ends as soon as the plugins have had their turn | boot -1.0 s |
| `SSBU_LOADING_ANIM_FAST=2`, `SSBU_LOADING_ANIM_STOP=1` | the loading animation draws its still parts once, and stops when nothing is shown | loading animation CPU -93 % |
| `SSBU_VK_MOD_DROP=2` (AMD cards only) | the warm start's shader modules are given back to the driver in a fight | -0.9 GB RAM |
| `SSBU_VK_CACHE_DROP=1` | the driver's pipeline cache leaves memory during a fight and comes back after it | -0.35 GB RAM |
| `SSBU_RB_LAZY_FIRST=1` | rollback: the first save no longer copies all 2.1 GB of game memory | rollback match peak -1.4 GB private, -2 GB working set |
| `SSBU_RB_KPOOL=1`, `SSBU_RB_LOAD_UNDO_SKIP=1`, `SSBU_RB_SM_COLD_NEAR=2` + `SSBU_RB_COOL_HASH=1`, `SSBU_RB_UNDO_NT=1` | rollback saves and loads do less work | save -1.1 ms, load -1.0 ms, -2.7 ms CPU a frame on 4 cores |
| `SSBU_VI_DEQUEUE_WAIT_MS=2` (already in this branch's default) | the main thread waits for a free display buffer instead of spinning | -12.9 ms main-thread CPU a frame |

Not in this build: native zstd (`SSBU_ZSTD_NATIVE`) and the generator switches (`SSBU_VCACHE`, `SSBU_ICACHE`).

## Install (Windows 10/11)

1. Make an **empty folder** on a drive with ~35 GB free, e.g. `C:\OpenSmash-test` (not the Desktop, Documents or a
   cloud-synced folder).
2. Extract `OpenSmash-0.6.4-osopt.2-test-Windows-x64.zip` into it (`OpenSmash.exe` must be right inside the folder).
3. Run `OpenSmash.exe` from that folder. The installer window opens: point it at your game files (13.0.5 update next to
   the base game), your keys and (optional) firmware, then **Set up and build**. It takes 30 min to a few hours; it
   resumes if stopped. Everything it prints is in `install.log`.
4. Press **Play** when it is done. Settings > Update should say this copy is **newer** than the latest release: do not
   look for an update; this build gets none until a newer release is out.

You can sign in and play online as usual: the online protocol is v0.6.3's, so you can meet 0.6.3 players.

## What to test (short checks are enough)

- Start the game: watch the loading animation (it should look as before) and note how long to the title screen.
- A few Smash matches, at least one on a stage with moving parts (Pokémon Stadium 2, Delfino, Town and City...).
- Spirits / World of Light, Classic mode, Training mode, the Mii Fighters menu.
- Settings, then quit and start again: are your settings and save kept?
- Mods: a skin mod and a stage mod in the launcher's Mods view; a CSK plugin that adds a character if you use one.
- **Online rollback matches** (Quickplay or a room): any freeze, desync message, rubber-banding or crash.
- If you have a weak PC (4 cores) or 8-16 GB of RAM: is it smoother, or does it use less memory than 0.6.3?

## Turning one optimisation off

Each switch above is turned off with `=0`. Start OpenSmash from a Command Prompt in the install folder:

```
set SSBU_RB_LAZY_FIRST=0
OpenSmash.exe
```

(one `set` line per switch; the setting lasts until that Command Prompt is closed). If a problem goes away with one
switch at 0, tell us which.

## What to send back

- What you tested and whether it was OK.
- For a problem: what you did, the time, and the files `build\play.log` and (if there is one) the newest file in
  `reports\`. These can hold folder names and your online name: read them before sending, and send them only to the
  OpenSmash team, not in a public channel.
- Your PC: processor, graphics card, RAM, and whether the drive is an SSD or a hard disk.
- Install: how long it took and the folder's size at the end (right click > Properties, "Size on disk").
