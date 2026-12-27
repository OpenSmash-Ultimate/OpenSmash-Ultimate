# OpenSmash on a Mac

[← README](../README.md) · [Setup guide](BUILDING.md) · [Playing](PLAYING.md) · [Multiplayer](MULTIPLAYER.md) · [Technical guide](TECHNICAL.md)

The same recompiled game as the Windows build, as a native program for Macs with Apple silicon, built
on your Mac from your own copy of the game. It is **experimental**, and newer than the Windows and
Linux versions.

- The game draws with **Metal**, through a renderer of its own that is new: the game's shaders are
  translated to Metal's shading language by the build, and compiled before the match that needs them.
- The window, controllers and sound use **SDL3**.
- `Install OpenSmash.command` sets it all up and builds the game, as `OpenSmash.exe` does
  on Windows.

As on Windows, the game must be version 13.0.5, its last update
([which copies count](UPDATES.md#what-counts-as-1305)). Full matches with four fighters run at 60 fps on
the Mac it is tested on, an M4 MacBook Air with 16 GB; other Macs have been tried little or not at all.

> [!IMPORTANT]
> OpenSmash doesn't include the game. You need your own copy of Super Smash Bros. Ultimate, dumped
> from your own Nintendo Switch, with your console's keys and firmware. A built game holds the game's
> code and data: it's for your own Mac, not for sharing.

## Contents

- [What you need](#what-you-need)
- [Install and build](#install-and-build)
- [What the installer does](#what-the-installer-does)
- [Playing](#playing)
- [Controls](#controls)
- [What macOS asks](#what-macos-asks)
- [Where things are](#where-things-are)
- [If something goes wrong](#if-something-goes-wrong)
- [Building it by hand](#building-it-by-hand)
- [For developers](#for-developers)
- [Project status](#project-status)

## What you need

| | Requirement |
| :--- | :--- |
| **Mac** | One with Apple silicon: M1 or newer. Intel Macs can't run it. |
| **macOS** | macOS 14 Sonoma or newer; on macOS 14, version 14.5 or newer, for the Command Line Tools the build needs. |
| **Memory** | 8 GB at least; 16 GB or more builds much faster. |
| **Free space** | About 8 GB on the disk OpenSmash goes on, plus your game files (about 17 GB), which have to stay there: the game reads its data from them. About 18 GB more if your game is an `.nsz`, and 40 GB in all with *Save disk space* turned off. |
| **Your game files** | The game (its `.nca` files, or an `.nsp` or `.xci`), with its **13.0.5 update** (unless your dump has 13.0.5 merged in) and your DLC if you have it; your keys (`prod.keys` and `title.keys`); and your firmware's `.nca` files. Ryujinx's and yuzu's forks' own folders work as they are, with the game updated to 13.0.5 there. |
| **Apple's Command Line Tools** | Apple's free compiler, version 16 or newer (with the macOS 15 SDK or newer: an older SDK lacks parts of Metal the game uses). The installer has macOS install them when they are missing; Xcode isn't needed. |
| **Time** | About 15 minutes of your own time, plus the time the Mac takes to build the game and prepare its shaders (8 minutes measured on an M4 MacBook Air with 16 GB, with the game as an `.xci` and the update as an `.nsz`; an older or smaller Mac takes longer). |

## Install and build

1. **Download OpenSmash.** There are two versions; take one:

   - **The normal version**, to play: on the [GitHub page](https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate), click
     **Code**, then **Download ZIP**.
   - **A test version**, only for testers (its name ends in `-rc.` and a number): **not** *Code > Download ZIP*, which gives
     you the normal version. Open the test version's own page under
     [Releases](https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate/releases) and download **Source code (zip)** there.

   Double-click the ZIP in your Downloads folder to unpack it, then move
   the folder to your home folder (the one with your name, in Finder's **Go** menu) and call it
   `OpenSmash` (a test version: `OpenSmash-test`). Keep it out of Desktop, Documents and Downloads: iCloud Drive may try to upload the
   build (some GB), and macOS asks for permission for those folders.
2. **Double-click `Install OpenSmash.command`** in that folder. The first time, macOS refuses to open
   it, because it was downloaded and isn't signed by a developer Apple knows: it says
   *"Install OpenSmash.command" Not Opened*. Click **Done**, then:
   1. Open **System Settings → Privacy & Security** and scroll down to **Security**.
   2. Next to *"Install OpenSmash.command" was blocked to protect your Mac*, click **Open Anyway**,
      and confirm with your password or Touch ID.
   3. Click **Open** in the box that follows.

   macOS asks this only once: the installer takes the download mark off OpenSmash's other files. (On
   macOS 14 the message says it is *from an unidentified developer*: Control-click the file, choose
   **Open**, then **Open** again.)
3. **A Terminal window opens** and shows each step as it goes; everything it shows is also kept in
   `install.log`. If Apple's Command Line Tools are missing, a window offers to install them: click
   **Install**, then **Agree**. They take 5 to 30 minutes; the installer waits.
4. **Choose your folders.** A window lists the folders it found for your game files, keys and firmware,
   with a line under each saying what is in it (✓ when it's fine, ✗ with what's missing, such as
   the 13.0.5 update when the game is another version). Click
   **Change…** to pick another folder, your online name, or the options; then **Set up and build**.
   The folder window shows hidden folders too, so Ryujinx's (`~/Library/Application Support/Ryujinx`)
   can be picked.
5. **Wait for the build.** The first one translates and compiles the whole game and prepares its shaders:
   about 8 minutes on an M4 MacBook Air, longer on an older Mac. The Mac stays awake meanwhile, and you can keep using it. If the build stops,
   double-click `Install OpenSmash.command` again: it carries on where it stopped. It's finished
   when the window says **Everything is ready**.
6. **Play:** open **Play SSBU** from the Desktop or Spotlight, or from the Applications folder in your
   home folder (`~/Applications`, not the one in Finder's sidebar: in Finder, **Go → Home**, then
   **Applications**), or double-click `Play SSBU.command` in the OpenSmash folder.

<details>
<summary><strong>Without Open Anyway: from Terminal</strong></summary>

<br>

macOS only checks programs you open from Finder. To start the installer from Terminal instead, open
**Terminal** (in Applications → Utilities), type `bash ` (with a space), drag `Install
OpenSmash.command` from Finder into the window, and press <kbd>Return</kbd>.

Or download and start everything with one command. This puts OpenSmash in `~/OpenSmash`:

```bash
mkdir -p ~/OpenSmash && curl -fL https://codeload.github.com/OpenSmash-Ultimate/OpenSmash-Ultimate/tar.gz/refs/heads/main | tar -xz -C ~/OpenSmash --strip-components 1 && bash ~/OpenSmash/"Install OpenSmash.command"
```

</details>

The installer's options, for a Terminal window in the OpenSmash folder
(`./"Install OpenSmash.command" --help`):

| Option | What it does |
| :--- | :--- |
| `--game`, `--keys`, `--firmware` | Name a folder instead of choosing it. |
| `--online-name <name>` | The name other players see (up to 32 characters). |
| `--no-wizard` | Ask in the Terminal window instead of in dialogs. |
| `--no-launcher` | Don't put Play SSBU in `~/Applications` and on the Desktop. |
| `--keep-launcher` | Play SSBU only where it is already: one you didn't want, or threw away, doesn't come back. The launcher's update uses it. |
| `--yes` | Take the folders found or named, without asking. |
| `--jobs <n>` | How many files to compile at a time. The default goes by the Mac's processor and its memory (3 GB of it are left for everything else). |
| `--skip-build` | Everything but compiling the game. |
| `--no-update` | Don't look for a newer OpenSmash. |
| `--dry-run` | Say what each step would do, and do nothing. |

**To update OpenSmash**, double-click `Install OpenSmash.command` again. It downloads the newest
OpenSmash if there is one, and builds again what the update changed. Your game
files, settings, save and online name stay as they are. A folder an older OpenSmash built from
another game version is set up again as 13.0.5 once your game folder has the 13.0.5 update
([a folder built from another version](UPDATES.md#a-folder-built-from-another-version)).

## What the installer does

Each step is skipped when it is already done, so running it again never repeats work.

| Step | What it does |
| :--- | :--- |
| 1. Update | Asks GitHub whether a newer OpenSmash is out than the one in your folder, and if so replaces the files that changed, then carries on as the new version. A folder made with Git is updated with `git pull` instead, when it is on the `main` branch with no changes of its own. |
| 2. This Mac | Checks for Apple silicon (and that Terminal isn't running under Rosetta), macOS 14 or newer, the memory and the free space, and warns when the folder is in iCloud Drive, Downloads, or on a disk that isn't APFS. |
| 3. Command Line Tools | Has macOS install Apple's Command Line Tools (the compiler, the macOS SDK and Git) when they are missing, then builds and runs a test program with them, and checks that their macOS SDK is 15 or newer. |
| 4. Python | Makes a Python of OpenSmash's own in `deps/venv`, with the packages the tools use. When the Mac has no Python 3.10 or newer, `Install OpenSmash.command` first puts one into `deps/python` (a [python-build-standalone](https://github.com/astral-sh/python-build-standalone) Python 3.14, checked against its SHA-256). Nothing else on the Mac changes. |
| 5. SDL3 | Copies `SDL3.framework` out of SDL's own release (`SDL3-<version>.dmg`) into `deps/SDL3`, checked against the SHA-256 the release lists. Then it builds and runs a test program as the game is built (`tools/build_game.py --check`), so a missing piece shows before the questions. |
| 6. Your files | Finds your keys, firmware and game in Ryujinx's folders (and the folders Ryujinx lists its games in) and in those of yuzu's forks (Eden, Citron, Sudachi, Suyu, Torzu), and asks for the folders, your online name and the options. |
| 7. Build | Takes the program, fonts, data, DLC and fighters out of your files, then builds `build-mac/OpenSmash.app`, with the Mac kept awake. |
| 8. Launchers | Puts **Play SSBU** in `~/Applications`, with a link to it on the Desktop. |
| 9. Firewall | Only when the macOS firewall is on and you left that option ticked: lets the game take incoming connections, for hosting a private room. macOS asks for your password. With the firewall off (macOS's default) nothing is needed. |

## Playing

Every launcher starts the game from the OpenSmash folder. The ones ending in `.command` open a
Terminal window that shows the game's log as it goes; closing that window leaves the game running.

| Launcher | On Windows | What it does |
| :--- | :--- | :--- |
| **`OpenSmash Launcher.command`** | `OpenSmash.exe` | Setup, updates, Play, settings and the mod manager in a browser window, no Terminal commands ([below](#the-opensmash-launcher)). |
| **Play SSBU** (`~/Applications`, Desktop) | the desktop shortcut | The game, online, through the lobby in `online_server.txt` ([Multiplayer](MULTIPLAYER.md)). It asks its questions in small windows and shows no log. |
| `Play SSBU.command` | `OpenSmash.exe` | The same, with the log in Terminal. |
| `launchers/Play SSBU Offline.command` | the launcher's Offline lobby setting | The game, offline. |
| `launchers/Host SSBU Netplay.command` | `Host SSBU Netplay.bat` | Hosts a private room, and shows the address to give the others. |
| `launchers/Join SSBU Netplay.command` | `Join SSBU Netplay.bat` | Joins a host's private room. |
| `launchers/Unlock All Fighters.command` | `Unlock All Fighters.bat` | Unlocks every base-game fighter on your save ([DLC and unlocks](DLC-AND-UNLOCKS.md)). Close the game first. |
| `launchers/Build OpenSmash.command` | `python tools/build_game.py` | Builds the game from your files, when the installer has set up the tools. |
| `tools/mac/rebuild-all.command` | — | Rebuilds the game incrementally and checks the Python launcher syntax. |

- The first time you play online, it asks for the name other players see and keeps it in
  `online_name.txt`.
- There is no **Prepare Shaders** on a Mac, and none to press: the build writes the shaders' Metal texts
  from your game (some 15 seconds, 160 MB, and 1.5 GB more for that moment), and the game has Metal compile
  what a match needs before it starts, the chosen fighters and stage first. The first match after a build
  waits for that some 15 seconds, later ones a second or less, most of them not at all. When that step was
  cut short, the next run of the installer makes them. An effect that no list knows can still show a moment
  late the first time; your Mac remembers it. `SSBU_SHADER_PREWARM=0`
  turns it off, `SSBU_SHADER_MATCH_WAIT=<s>` is the longest wait (30).
- `controllers.ini` and `display.ini` in the OpenSmash folder's `config` folder work as on Windows
  ([Playing](PLAYING.md#controllers)). In `display.ini`, the window's width and height are points,
  as macOS sizes windows: on a Retina display each point is 2×2 pixels. `borderless` and
  `fullscreen` are both macOS's full screen, in a space of its own. `render_scale` draws the
  picture bigger than 1920 × 1080, as on Windows; `auto` counts the window's pixels, so a 1280 × 720
  window on a Retina display (2560 × 1440 pixels) draws at 1.33, and full screen at the screen's size.
- **Settings:** press <kbd>Esc</kbd> in the game, or a controller's **Home** button, as on Windows
  ([Settings](PLAYING.md#settings)). The Mac has no **Graphics card** row, and **Open
  controllers.ini** opens the file in your text editor.
- When the game asks for text, such as a name, a small window opens over the game for you to type
  it in.

### The OpenSmash Launcher

**Since v0.5.0** the launcher on a Mac is the same program as Windows': `OpenSmash.Avalonia.app` in the
OpenSmash folder, with the account sign-in the official lobbies need (they let in only a signed-in
player's game). The setup puts it there (`tools/launcher_fetch.py`: built with the .NET 8 SDK when it is
installed - `Build Launcher macOS.command` does that too - else the newest release's
`OpenSmash-macos-arm64.tar.gz` or `-x64`, checked against the SHA-256 the release names). Double-click it,
or `OpenSmash Launcher.command`, which opens it when it is there. Press **SIGN IN**: the sign-in opens in
your browser and comes back to the launcher. At Play it gives the game a lobby ticket
(`build/cache/online_pass.txt`, readable by you alone) and renews it while the game runs; Play SSBU started
on its own uses the ticket the launcher wrote last while it is still good. The web launcher below stays as the
fallback (`OpenSmash Launcher.command --web`, or when the app is not there); it cannot sign in.

Its setup page has two options fewer than on Windows, which a Mac has no use for: the shaders are prepared by
the build itself, and macOS asks about its firewall when you first host a room ([below](#what-macos-asks)).
Without **Make a desktop shortcut** neither the Desktop nor `~/Applications` gets Play SSBU.

`OpenSmash Launcher.command` gives a Mac the Windows launcher's features in one window. Double-click
it in Finder; it runs `tools/weblauncher/launcher.py`, a small server on this Mac only. Its page opens
as an app window of Chrome, Edge or Brave if one is in `/Applications`, else in your default browser.
Keep the Terminal window open while you use it.

| Tab | What it does |
| :--- | :--- |
| **Play** | *Play*, *Play offline*, *Play without mods* (`tools/mac/launch.sh`). The turned-on mods are applied first, and a plugin build is offered when the mods need one. |
| **Setup** | Your game, keys and firmware folders and your online name, then `tools/mac/install_mac.py` with them (the same steps as `Install OpenSmash.command`, without its dialogs). *Build again* runs `tools/build_game.py`; *Build game + launcher* also checks the Python launcher's syntax. |
| **Mods** | OpenSmash Mods in the same window, with *Back to the launcher*. |
| **Settings** | Display, online and controllers: the same files `OpenSmash.exe` and the game's settings menu write. macOS has no renderer or graphics-card choice; the game draws with Metal. |
| **Update** | Checks GitHub and installs the newer version (`install_mac.py --update-only`). |

**Build game + launcher** shows the incremental build's live progress in the launcher. The macOS launcher is Python and has no separate binary to compile; the process checks its syntax after the game build. Outside the launcher, run `bash tools/mac/rebuild-all.command` (optionally followed by `--jobs N`).

It needs Python 3.10 or newer. Run `Install OpenSmash.command` once if the Mac has none, since the
installer gets one. A game pad works on the page too: the D-pad moves, A presses, B goes back, and
LB/RB change tab ([the Linux guide](LINUX.md#steam-deck-and-game-mode) lists every control).

## Controls

The same as on Windows ([Playing](PLAYING.md#controls)): plug in a controller and press a button, and
each pad becomes the next free player, up to eight. The keyboard plays as player 1.

A Wii U GameCube adapter (in Wii U mode) works too ([GameCube controllers](PLAYING.md#gamecube-controllers)),
with [GCAdapterDriver](https://github.com/secretkeysio/GCAdapterDriver) on and libusb installed
(`brew install libusb`): the game reads it through libusb, as Dolphin does. Its controllers play as
GameCube controllers, with the game's own GameCube controls. `SSBU_GC_USB=0` leaves the adapter alone.

| Switch button | Keyboard |
| :--- | :--- |
| Left stick | Arrow keys |
| A / B / X / Y | <kbd>Z</kbd> / <kbd>X</kbd> / <kbd>C</kbd> / <kbd>V</kbd> |
| L / R | <kbd>A</kbd> / <kbd>S</kbd> |
| ZL / ZR | <kbd>Q</kbd> / <kbd>W</kbd> |
| + / − | <kbd>Return</kbd> / <kbd>Delete</kbd> |
| Right stick | <kbd>I</kbd> <kbd>J</kbd> <kbd>K</kbd> <kbd>L</kbd> |

**Controllers → Keyboard controls** in the game's settings switches to the
[leverless layout](PLAYING.md#leverless-keyboard-controls) (W A S D) instead.

On a Mac keyboard the top row controls the brightness, volume and so on, and the F keys need
<kbd>fn</kbd>. The <kbd>⌘ Command</kbd> + number keys do the same without it:

| Key | Or | What it does |
| :--- | :--- | :--- |
| <kbd>Esc</kbd> | | Opens or closes the [settings](PLAYING.md#settings). |
| <kbd>F1</kbd> | <kbd>⌘</kbd>+<kbd>1</kbd> | Shows or hides the overlay: frame rate and, online, the connection. |
| <kbd>F2</kbd> | <kbd>⌘</kbd>+<kbd>2</kbd> | Shows more details, including the connected pads and the host's address. |
| <kbd>F3</kbd> | <kbd>⌘</kbd>+<kbd>3</kbd> | Takes a screenshot (into `screenshots/`). |
| <kbd>F4</kbd> to <kbd>F6</kbd> | <kbd>⌘</kbd>+<kbd>4</kbd> to <kbd>6</kbd> | The keys for troubleshooting, as on Windows ([Playing](PLAYING.md#controls)). |
| <kbd>⌥ Option</kbd>+<kbd>Return</kbd> or <kbd>⌘</kbd>+<kbd>Ctrl</kbd>+<kbd>F</kbd> | <kbd>F11</kbd> | Switches between a window and full screen. (macOS keeps <kbd>F11</kbd> for showing the desktop unless you change that in System Settings → Keyboard → Keyboard Shortcuts.) |

## What macOS asks

macOS asks before a program uses some of the Mac's features, once for each. These are the ones
OpenSmash may meet:

| What macOS asks | When | What to do |
| :--- | :--- | :--- |
| *"Install OpenSmash.command" Not Opened* | The first double-click on the installer. | **Open Anyway**, as in [Install and build](#install-and-build). |
| *"OpenSmash" would like to find and connect to devices on your local network* | The first time the game goes online. | **Allow.** The game then can open your router's port for a private room (UPnP), and connect straight to players on your own network. The online lobby works either way. Changed your mind? System Settings → Privacy & Security → Local Network. |
| *… would like to access files in your Desktop / Documents / Downloads folder*, or *on a removable volume* | The game reads its data where your game files are; Terminal makes the Desktop link. | **Allow**, or keep your game files elsewhere, for example in a folder in your home folder. |
| *… would like to receive keystrokes from any application* (Input Monitoring) | Some controllers are read through macOS's input devices, and macOS may ask for that. | **Allow** for those controllers; the keyboard and most pads work without it. System Settings → Privacy & Security → Input Monitoring. |
| *Do you want the application "OpenSmash.app" to accept incoming network connections?* | Hosting a private room with the macOS firewall on. | **Allow**, or let the installer add the rule (its firewall option). |

## Where things are

All of these are in the OpenSmash folder, unless the table says otherwise:

| What | Where |
| :--- | :--- |
| The game | `build-mac/OpenSmash.app` |
| Its log | `build/play.log` |
| Your save | `save/`. Back it up now and then, with the game closed. |
| Screenshots | `screenshots/` |
| Crash and freeze reports | `reports/`, and macOS's own in `~/Library/Logs/DiagnosticReports` (`ssbu-*.ips`). |
| Settings | `config/`: `controllers.ini`, `display.ini`, `online_name.txt` and the others (an older OpenSmash had them in the OpenSmash folder itself: they are copied from there). `online_server.txt` stays in the OpenSmash folder. |
| The installer's log | `install.log` |
| OpenSmash's own tools | `deps/`: `venv` (its Python), `python` (when the Mac had none), `SDL3`. |
| The generated C and objects | `build/`, `build-mac/obj/` (under 1 GB, stored compressed). |
| Play SSBU | `~/Applications/Play SSBU.app`, and a link on the Desktop. It starts the game from this folder; if you move the folder, double-click `Install OpenSmash.command` in its new place to make Play SSBU again. |

> [!TIP]
> Time Machine backs up the build too. To leave out what can be made again, run
> `tmutil addexclusion build build-mac deps` in Terminal in the OpenSmash folder (keep `save/` in
> the backup).

## If something goes wrong

The installer stops with a message saying what went wrong and what to do; `install.log` keeps
everything it showed.

| What you see | What to do |
| :--- | :--- |
| *Not Opened* or *cannot be opened because Apple cannot check it* | **Open Anyway** in System Settings → Privacy & Security ([Install and build](#install-and-build)), or start it from Terminal. |
| *could not be executed because you do not have appropriate access privileges* | The ZIP was unpacked by a program that dropped the files' permissions. Unpack it again with Finder (a double-click), or start it from Terminal with `bash "Install OpenSmash.command"`. |
| *needs a Mac with Apple silicon* | OpenSmash builds for Apple silicon only: an Intel Mac can't run it. |
| The Command Line Tools' window doesn't appear, or their install fails | Install them from System Settings → General → Software Update, or download *Command Line Tools for Xcode* from [Apple's developer site](https://developer.apple.com/download/all/), then run the installer again. The window may open behind Terminal; if you close it, the installer says so and stops. |
| *the game needs the macOS 15 SDK or newer* / *cannot compile the game's runtime* | The Command Line Tools are too old. Update them in System Settings → General → Software Update (on macOS 14, update macOS to 14.5 or newer first), or download *Command Line Tools for Xcode* 16 or newer from [Apple's developer site](https://developer.apple.com/download/all/). |
| *Xcode's licence has not been accepted yet* | With Xcode installed and chosen as the developer tools, its licence must be accepted once: open Xcode, or run `sudo xcodebuild -license` in Terminal. |
| *Not enough free space* / *The disk is full* | Free as much as it says, then run the installer again: it carries on from the last file it finished. Turn *Save disk space* back on if you turned it off. |
| *OpenSmash's own fast compiler could not run on this Mac* | The build goes on with Apple's compiler: it takes much longer, and needs 9 GB free when it begins. |
| Play SSBU says that the last build was stopped | Run `Install OpenSmash.command` again: it finishes the build. |
| The build stops after a long time, the Mac very slow | It may have run out of memory: run the installer again with fewer jobs, in Terminal: `./"Install OpenSmash.command" --jobs 4`. |
| *The game data is not where it was when the game was built* | The game reads its data in place. Connect the disk it is on again, or run the installer to set it up from where it is now. |
| *OpenSmash needs version 13.0.5* | Your game files are another version of the game. Put the game's 13.0.5 update `.nsp` in your game folder, next to the game (with Ryujinx or a yuzu fork, install the update there), then run the installer again ([which copies count](UPDATES.md#what-counts-as-1305)). |
| *… set up from version 11.0.0 of the game* (or another version) | An older OpenSmash built this folder from another game version. With the 13.0.5 update in your game folder, the installer sets it up again as 13.0.5; your save and settings stay ([more](UPDATES.md#a-folder-built-from-another-version)). |
| *The game isn't built here yet* | Run `Install OpenSmash.command`. |
| The game window doesn't appear, or closes at once | Look at the end of `build/play.log` and at the newest file in `reports/`. Play SSBU says when the game stopped with an error. |
| No sound, or a controller does nothing | Check the log's `[audio]` and `[input]` lines. Press <kbd>F2</kbd> to see the pads the game knows. |
| Hosting a room: nobody can join | Allow the game on the local network (above), and through the firewall if it is on. The [multiplayer guide](MULTIPLAYER.md#which-address-to-give) says which address to give. |
| The log says *macOS keeps the game off your local network* | The game was not allowed on the local network: allow OpenSmash in System Settings → Privacy & Security → Local Network, then start the game again. |

When you report a problem, include the end of `build/play.log`, the report from `reports/`, and your Mac's
chip and macOS version ([Getting help](../README.md#getting-help)).

## Building it by hand

`launchers/Build OpenSmash.command` builds only the game. To rebuild the game and check the launcher
too, run `bash tools/mac/rebuild-all.command`; both processes are incremental. By hand, in Terminal in
the OpenSmash folder:

1. **The tools:** Apple's Command Line Tools 16 or newer (`xcode-select --install`), and a Python 3.10
   or newer, running as arm64, of OpenSmash's own. The `python3` that comes with the Command Line
   Tools (`/usr/bin/python3`) is Python 3.9: too old. Use another, such as Homebrew's
   (`brew install python@3.13`, then `python3.13` below), or the one `Install OpenSmash.command`
   downloads into `deps/python` when the Mac has none (`deps/python/bin/python3`).

   ```bash
   python3.13 -m venv deps/venv
   deps/venv/bin/python -m pip install -r requirements.txt
   ```

2. **SDL3:** from SDL's release `SDL3-<version>.dmg`, copy `SDL3.xcframework/macos-arm64_x86_64/SDL3.framework`
   into `deps/SDL3/` with `ditto`, which keeps its links.
3. **The build**, with your own folders:

   ```bash
   deps/venv/bin/python tools/build_game.py --game ~/MyDump --keys ~/MyKeys --firmware ~/MyFirmware
   ```

`tools/build_game.py` prepares the game tree as on Windows ([setup guide](BUILDING.md)), then generates
the game's C (`tools/mac/gen_mac.py all`: `tools/recomp.py`, and on Apple silicon our own compiler,
`tools/mac/occ_arm.c`, for nearly all functions, straight to objects; `SSBU_OCC=split` leaves the hot ones
to clang, as on Windows, and `SSBU_OCC=0` all of them) and compiles and links it with Apple's clang (`tools/mac/build_mac.py`) into
`build-mac/OpenSmash.app`, signed for this Mac. The installer itself is `tools/mac/install_mac.py`; the
launchers share `tools/mac/launch.sh`.

## For developers

- **The build:** `tools/mac/build_mac.py [--port <tree>] [--out <dir>] [--jobs N] [--runtime-only]
  [--link-only] [--replace]` compiles the C that `tools/mac/gen_mac.py all` wrote into
  `<tree>/build/`, with the runtime, and links them and our own compiler's objects (beside the C) into
  `<tree>/build-mac/OpenSmash.app` (the program is `Contents/MacOS/ssbu`). It compiles again a
  file whose source changed, a game object whose C is not the file it was compiled from
  (`obj/game_sources.tsv`), and everything
  when the compile flags change; `--replace` starts the game's objects over. A file the compiler
  crashes on, or that runs past its time limit, is compiled again another way, kept that way until
  its C changes, and listed in `build-mac/ladder_report.txt`
  ([the compile ladder](TECHNICAL.md#the-compile-ladder)). Beside the app are
  `obj/` (the objects), `gen/` (the files the build makes), `codecs/` (libopus and libvpx;
  `tools/codec_libs.py --out <dir>` builds them alone) and `ssbu.syms`, which names the program's
  functions for the profiler (<kbd>F6</kbd>) and the hitch log. `tools/build_game.py --check` checks
  the tools: it builds and runs a small C, C++ and Objective-C program with SDL3, Metal and the
  codecs' headers.
- **Tests:** besides the Python ones (`tests/test_mac_build.py`, `test_mac_installer.py`,
  `test_lift_macos.py`), test programs whose first lines say how to build them:
  `tools/mac/shimtest.c` (the Windows API layer: memory, the write watch, fibers, waits, the
  profiler; with the loader and kernel, a made-up game's start and crashes), `tools/mac/msltest.m`
  (the shader translator's Metal output, run on the GPU), `tools/mac/gfxtest.m` (the Metal renderer,
  off screen), which `tests/test_mac_build.py` builds and runs, and `tools/mac/boottest/` (the whole
  program on a small made-up game, started as the launchers start it, its window shown a moment:
  `deps/venv/bin/python tools/mac/boottest/boottest.py`, which builds it in
  `~/Library/Caches/OpenSmash/boottest`, outside the OpenSmash folder).
- **Debugging:** the variables of the [Technical guide](TECHNICAL.md), and the Metal renderer's own
  forms: `SSBU_DUMP_MSL=<folder>` (or `SSBU_DUMP_HLSL`) saves each shader as compiled, as
  `<name>.metal`; `SSBU_GFX_PS_FILE` takes Metal source with a `fragment ... ps_main`;
  `SSBU_GPU_TIMES` logs each command buffer's GPU time (Apple's GPUs don't time single draws);
  `MTL_DEBUG_LAYER=1` and `MTL_SHADER_VALIDATION=1` turn on Metal's own checks. After a crash, the
  shaders that were being compiled are in `dump/shadercrash/*.metal`. The shader cache keeps
  `m<version>_*.metal` files, next to the Windows build's `v<version>_*.dxbc` ones.

## Project status

| Area | Where it stands |
| :--- | :--- |
| **Overall** | Experimental, and the newest of the three versions. Expect problems that Windows doesn't have. |
| **Game version** | **13.0.5**, the only one OpenSmash builds, runs its opening movie, the menus and full matches with four fighters at 60 fps (on an M4 MacBook Air with 16 GB). |
| **Graphics** | A new Metal renderer. The shaders the game is known to use are compiled before a match needs them. |
| **Controllers, sound** | Through SDL3, as on Windows. Testing with real pads has been limited. |
| **Multiplayer** | The same online lobby and private rooms as on Windows and Linux. Rollback is on by default as on Windows (the game's settings, **Online > Rollback netcode**, turn it off); a match uses it when the other player has it on too. Matches between a Mac and a Linux PC on a home network have stayed in step in tests; over the internet, and with many other computers, it has been tried little. |
| **Macs** | Apple silicon with macOS 14.5 or newer. Not tried yet: M1 to M3, a Mac with 8 GB, and OpenSmash on an external disk. Intel Macs aren't supported. |
