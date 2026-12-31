# OpenSmash on Linux

[← README](../README.md) · [Setup guide](BUILDING.md) · [Playing](PLAYING.md) · [Multiplayer](MULTIPLAYER.md) · [Technical guide](TECHNICAL.md)

The same recompiled game as the Windows build, as a native x86-64 Linux program. It is
**experimental**.

- The game draws with its own **Vulkan** renderer, as on Windows. When Vulkan can't start, or `renderer = direct3d11` says
  so, the Direct3D 11 renderer draws, running on Vulkan through **DXVK**.
- DXVK's shaders are compiled by **vkd3d-shader** when they aren't already in the shader cache. The
  cache from the Windows build comes with this folder.
- The window, controllers and sound use **SDL2**.

There are two ways to get it:

- **The OpenSmash Launcher** (the easiest): double-click `OpenSmash Launcher` in the folder, or run
  `bash opensmash-launcher.sh`. Setup, updates, Play, settings and the mod manager in a window, with a
  mouse or a game pad, no terminal. It works in Steam's Game Mode too. See
  [The OpenSmash Launcher](#the-opensmash-launcher).
- **Install it on Linux.** `install-opensmash.sh` sets up OpenSmash on the Linux machine and
  builds the game there from your own files, as `OpenSmash.exe` does on Windows. See
  [Installing on Linux](#installing-on-linux).
- **Copy over a package from Windows.** A Windows PC that has built the game can make an
  `ssbu-linux` folder to copy to a Linux machine or virtual machine. See [Setting up](#setting-up).

As on Windows, the game must be version 13.0.5, its last update
([which copies count](UPDATES.md#what-counts-as-1305)).

> [!IMPORTANT]
> A built game holds the game's code and data. It's for your own machines, not for sharing.

## Contents

- [The OpenSmash Launcher](#the-opensmash-launcher)
- [Installing on Linux](#installing-on-linux)
- [What you need](#what-you-need)
- [Setting up](#setting-up)
- [In a VMware virtual machine](#in-a-vmware-virtual-machine)
- [Controls](#controls)
- [Settings](#settings)
- [Other launchers](#other-launchers)
- [Saves](#saves)
- [If something goes wrong](#if-something-goes-wrong)
- [Building it](#building-it)

## The OpenSmash Launcher

**Since v0.5.0** the launcher on Linux is the same program as Windows': `OpenSmash-Launcher` in the
OpenSmash folder, with the account sign-in the official lobbies need (they let in only a signed-in
player's game). The setup puts it there (`tools/launcher_fetch.py`: built from the folder with the .NET 8
SDK when it is installed, else the newest release's `OpenSmash-linux-x64.tar.gz`, checked against the
SHA-256 the release names), and `OpenSmash Launcher` / `opensmash-launcher.sh` start it. Press **SIGN IN**
on its home page: the sign-in opens in your browser and comes back to the launcher. At Play it gives the
game a lobby ticket (`build/cache/online_pass.txt`, readable by you alone) and renews it while the game runs.
`play-ssbu.sh` started on its own uses the ticket the launcher wrote last while it is still good.

The web launcher below stays as the fallback: `bash opensmash-launcher.sh --web`, or automatically when
`OpenSmash-Launcher` is not there or stops at once (its reason goes to `build/launcher.log`). It cannot sign
in: on the official lobbies it uses a ticket a signed-in launcher left, and says to sign in when there is none.

`OpenSmash.exe` is Windows-only. On Linux the same features run in a browser window instead. The
launcher is a small server on your own computer (`tools/weblauncher/launcher.py`, Python's standard
library only, reachable from this computer alone and only with the key it opens the page with).

To start it, double-click **`OpenSmash Launcher`** in the OpenSmash folder. On KDE (SteamOS's and
Bazzite's Desktop Mode) choose *Launch* when it asks what to do with the file. On GNOME, right-click it and choose *Allow
Launching*. You can also run `bash opensmash-launcher.sh`. It needs Python 3.10 or newer, which
almost every distribution has. The first start adds **OpenSmash Launcher** to your applications menu.
The window is a Chrome, Chromium, Brave or Edge app window if one is installed (from the distribution
or as a Flatpak). Without one, the launcher opens in your default browser.

| Tab | What it does | What runs |
| :--- | :--- | :--- |
| **Play** | *Play* (online, the lobby in Settings), *Play offline*, *Play without mods*. Before the game starts, it applies the turned-on mods, and asks to build the mods' plugins into the game when they need it. It then shows the game's log while the game runs. | `play-ssbu.sh`, `launchers/play-ssbu-offline.sh`; `tools/os_mods.py apply`, `vanilla`, `build` |
| **Setup** | The first-run setup: your game, keys and firmware folders (found by themselves when an emulator has them; *Browse…* picks another), your online name, then the whole install and build with its log. *Build again* builds what changed; *Build game + launcher* also checks the Python launcher's syntax. | `tools/linux/install_linux.py`, `tools/build_game.py`, `tools/linux/rebuild-all.sh` |
| **Mods** | Opens OpenSmash Mods (GameBanana's mods: browse, install, turn on and off, modpacks) in the same window. *Back to the launcher* (or B) returns. *Build plugins into the game* compiles movesets' and new characters' code into the game. | `tools/modmanager/server.py`, `tools/os_mods.py build` |
| **Settings** | Display, online (name, public or private lobby, lobby code, your own server, direct connections) and controllers. These are the same files and values `OpenSmash.exe` and the game's own settings menu write. | `display.ini`, `controllers.ini`, `online_*.txt`, `launcher.ini` |
| **Update** | Checks GitHub for a newer OpenSmash and installs it (a `git pull`, or the newer files of a ZIP download). Your game files, save, settings and builds stay. | `install_linux.py --update-only` |

**Build game + launcher** shows the incremental build's live progress in the launcher. The Linux launcher is Python and has no separate binary to compile; the process checks its syntax after the game build. Run the same process outside the launcher with `bash tools/linux/rebuild-all.sh` (optionally followed by `--jobs N`).

The setup installs the build's packages with `sudo`. With no terminal, `sudo` asks for your password
in a dialog (`tools/linux/askpass.sh`: zenity, kdialog or ssh-askpass). The notes in
[Installing on Linux](#installing-on-linux) apply as they are:

- **Steam Deck (SteamOS), Bazzite, Bluefin, Aurora, Silverblue, Kinoite:** OpenSmash downloads a build kit of its own (54 MB)
  and adds nothing to the system: no packages, no password, no terminal. So does any other system whose own folders are
  read-only. See [Image-based systems](#image-based-systems).

Run the first setup in Desktop Mode: on a system that asks for your password, the dialog may not show in Game Mode.

### Image-based systems

Some systems come as one image: Fedora Silverblue and Kinoite, Universal Blue's (Bazzite, Bluefin, Aurora) and
SteamOS. Do not add OpenSmash's packages to the image. Packages layered with `rpm-ostree` can hold back or break the
system's updates, and some can't be added at all (Bazzite: `SDL2-devel`, #464, #666). What `pacman` adds to SteamOS
is gone after its next update. These systems come with a tool for this: **Toolbx** (`toolbox`) on Fedora's own,
**distrobox** on Universal Blue's and SteamOS. OpenSmash uses its build kit (1 below); without it, it is built in such a container and runs from it. The
container sees your home folder, the screen, the sound, the graphics card and the game pads.

Run the installer in a terminal, on the system itself:

```bash
bash install-opensmash.sh
```

1. If what the build needs is there already, it goes on without a container.
   So it does with the build kit: compiler, headers and libraries in one file, unpacked to `deps/linux-kit/`, with
   nothing added to the system. The installer downloads it by itself from OpenSmash's GitHub releases
   (`linux-kit-test1`) and checks its SHA-256, the one in `tools/linux/kit.py`. `SSBU_KIT_FILE=<path>` names a copy
   already on the PC instead (`tools/linux/make_kit.py` makes one). `SSBU_KIT=0` leaves it
   out. `deps/linux-kit/KIT.txt` lists its parts with their versions, licences and sources.
2. Otherwise it says what it would make (a container named `opensmash`: Fedora of your version, or Arch on SteamOS;
   about 500 MB to download, then its packages, about 4 GB of disk in all) and asks. *No* changes nothing. `--container` answers yes.
3. It then installs the packages in the container and builds there.

`build/container.txt` names the container, so the applications menu's entries, Steam's shortcut, `play-ssbu.sh` and
the launcher all go on in it by themselves. To use a distrobox or toolbox of your own, enter it and run the installer
there: it is remembered the same way. Build, shader preparation and game must run in the same one, since the shaders
are prepared for the graphics driver in it. Keep OpenSmash in your home folder, which the container sees. Remove the container with
`distrobox rm --force opensmash` or `toolbox rm --force opensmash`; the next installer run offers a new one.

`SSBU_CONTAINER=0` ignores the container. `--host-packages` adds the packages to the system itself after all, with
the risks above (SteamOS also needs `sudo steamos-readonly disable`). This flow has been checked with stand-ins for the
two tools only, not yet on one of these systems: please report how it goes.

### Steam Deck and Game Mode

1. In Desktop Mode, open Steam, choose *Games > Add a Non-Steam Game to My Library*, tick
   **OpenSmash Launcher** (the launcher's first start put it in the list), and press *Add Selected
   Programs*.
2. In Game Mode, start it from your library. In Game Mode (gamescope) the launcher fills the screen.
3. The page works with the controller:

   | Control | Action |
   | :--- | :--- |
   | D-pad or left stick | Move |
   | A | Press |
   | B | Back, or close a dialog |
   | LB / RB | Change tab |
   | Start | Play |
   | Right stick | Scroll |
   | Left or right on a list | Change the setting |

   The arrow keys, Enter and Escape do the same. If the pad does nothing, set the shortcut's
   controller layout to a *Gamepad* one in Steam, or to a keyboard-and-mouse layout, which also
   works. Steam's on-screen keyboard (Steam + X) types the name and the lobby code.
4. *Play* starts the game from the launcher, so Steam keeps counting it as running, and the game's
   window comes in front. Set *Window* to *Full screen* in Settings for Game Mode. When the game
   closes, the launcher comes back. When the launcher's window is closed (and no game or build is
   running), the launcher ends, and Steam sees the game as closed.

Its own log is `build/launcher.log`. The game's log is still `build/play.log`.

### Mods on Linux

The mod manager is the same as on Windows and macOS. These fixes make it work fully on Linux:

- **Movesets and new characters work.** *Build plugins into the game* (and the plugin build *Play*
  asks for) compiles the mods' plugins into `build-linux/ssbu`: the C written by
  `recomp.py all --generate-only`, then `tools/linux/build_linux.py`. Before, it ran the Windows
  link, which can't work on Linux, so a moveset's fighter stayed the original.
- **.7z and .rar mods unpack.** GNU tar reads neither. The mod manager now uses bsdtar, 7-Zip
  (`7zz`, `7z`, `7za`), `unrar` or `unar`, whichever is installed. The setup also adds `py7zr`,
  which opens .7z on its own. For .rar you need one of those programs. Arch and SteamOS usually have
  `bsdtar` already. On Fedora install `bsdtar` or `7zip`. On Bazzite and other image-based systems
  install `bsdtar` in OpenSmash's container (`sudo dnf install bsdtar` there). On Debian and Ubuntu install `libarchive-tools` or `7zip`.
- **The game being open is noticed.** The mod manager no longer applies mods under a running game
  on Linux.
- **Its window opens** in a Flatpak Chrome, Chromium, Brave or Edge, too.

## Installing on Linux

`install-opensmash.sh` does everything in one go: it gets the newest OpenSmash, installs what
the build needs, finds your game files, and builds the game. It needs:

- **An x86-64 PC with AVX2** (recommended) **or at the least SSE4.2** (x86-64-v2: the game is built for it, and is
  expected to run slower; [the instruction set](BUILDING.md#the-instruction-set)), a Vulkan driver, and 8 GB of RAM or
  more (16 GB builds faster).
- **15 GB of free space**, and an internet connection. The installer checks it and stops when there is less. Installed, OpenSmash
  takes about 8.1 GB. Your game files are not in that: they stay where they are. It needs 32 GB free with *Save disk space* off,
  and 22 GB when clang has to make the whole game. (1 GB is 1,000,000,000 bytes.)
- **Your password for `sudo`**, to install packages. It knows the package managers of Ubuntu,
  Debian, Linux Mint, Fedora, Arch, Manjaro and openSUSE, and the families built on them. It first looks at what is
  there already (a compiler that works, each library with its headers), whatever package it came from, and installs
  only the rest. On an image-based system (Silverblue, Kinoite, Bazzite, Bluefin, Aurora, SteamOS) it downloads
  a build kit of its own instead, and needs no password: [Image-based systems](#image-based-systems).
- **Your own game files**: the game (its `.nca` files, or an `.nsp` or `.xci`), with its 13.0.5
  update (unless your dump has 13.0.5 merged in) and your DLC if you have it; your keys
  (`prod.keys` and `title.keys`); and your firmware's `.nca` files. An emulator's own folders work
  as they are, with the game updated to 13.0.5 there.

1. **Download OpenSmash.** There are two versions; take one:

   - **The normal version**, to play: on the [GitHub page](https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate), click
     **Code > Download ZIP**, then unpack it in your home folder, for example as `~/OpenSmash`.
   - **A test version**, only for testers (its name ends in `-rc.` and a number): **not** *Code > Download ZIP*, which gives
     you the normal version. Open the test version's own page under
     [Releases](https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate/releases), download **Source code (zip)** there, and unpack it
     in a folder of its own, for example `~/OpenSmash-test`.
2. **Open a terminal in that folder.** Open the folder in your file manager, right-click an empty
   area, and choose **Open Terminal Here** (KDE) or **Open in Terminal** (GNOME).
3. **Run the installer:**

   ```bash
   bash install-opensmash.sh
   ```

4. **Answer its four questions.** They come in this order:

   | Question | What to give | For example |
   | :--- | :--- | :--- |
   | 1. Keys folder | the folder with `prod.keys` and `title.keys` | `~/MyKeys` |
   | 2. Firmware folder | optional: the folder with your firmware's `.nca` files; <kbd>Enter</kbd> goes on without it | `~/MyFirmware` |
   | 3. Game folder | the folder with the game's files, with its 13.0.5 update and DLC | `~/MyGame` |
   | 4. Online name | the name other players see | `Mario64` |

   Type the folder's path and press <kbd>Enter</kbd>. In KDE you can also drag the folder from the file manager into the
   terminal. It fills in yuzu's, its forks' (Eden, Citron, Sudachi, Suyu) or Ryujinx's own folders in [brackets] when it finds
   them, Flatpak installs included: <kbd>Enter</kbd> alone keeps what stands there. It checks each folder and says what it
   found. A game that isn't version 13.0.5 is refused, with what to add.
5. **Wait for "Everything is ready."** The first time it compiles the whole game and then makes the shaders: about
   12 minutes in all on a PC with 4 cores (measured on an i5-7400), longer on a slower one. (OpenSmash's own compiler makes most of it. When that one cannot
   run on your PC, the build says so and clang makes all of it, which takes one to a few hours; `SSBU_OCC=0` before the
   command asks for that.) Later ones redo only what changed. If it stops, run
   `bash install-opensmash.sh` again: it carries on where it stopped. Everything it says also
   goes to `install.log`. While it writes the game's code as C, then while it compiles it, a line
   now and then shows how far it has got and the time left. The time left appears once the first
   files are compiled. Most terminals also show it in the window's title.
6. **Play:** choose **OpenSmash** in your applications menu, or run `./play-ssbu.sh` in the folder.

The installer's steps:

| Step | What it does |
| :--- | :--- |
| 1. Update | Gets the newest OpenSmash from GitHub. Your game files, settings, save and build stay. |
| 2. This PC | Checks the processor, the memory and the free space. |
| 3. Packages | Installs clang, lld, bison, flex, SDL2, libopus, libvpx, the Vulkan loader and zenity from your distribution; on Ubuntu, Debian and Arch also FFmpeg's libavcodec, for the H.264 movies. |
| 4. Python | Makes a Python of OpenSmash's own in `deps/venv`, with the packages the tools use. |
| 5. DXVK and vkd3d | Downloads DXVK 3.1.1, vkd3d 2.1 and their headers into `deps/linux-toolchain`, each checked against its SHA-256. |
| 6. Your files | Asks for the three folders and the online name. |
| 7. Launchers | Adds OpenSmash to the applications menu. |
| 8. Build | Takes the program, fonts, data, DLC and fighters out of your files, builds `build-linux/ssbu`, then makes the shaders. |

Running it again later updates OpenSmash and builds again what the update changed. Its options:

| Option | What it does |
| :--- | :--- |
| `--game`, `--keys`, `--firmware` | Name a folder instead of being asked. |
| `--yes` | Take the folders found or named, without asking. |
| `--online-name <name>` | The name other players see. |
| `--jobs <n>` | How many files to compile at a time. The default goes by the memory: 4 under 16 GB, 8 with 16 GB, 16 with 32 GB or more. |
| `--skip-build` | Everything but compiling the game. |
| `--no-update` | Don't look for a newer OpenSmash. |
| `--no-packages` | Don't install packages: for a distribution it doesn't know, install them yourself first. |
| `--dry-run` | Say what each step would do, and do nothing. |

The launchers work like the Windows ones: `play-ssbu.sh` at the top of the folder, the others in
`launchers/`.

| Launcher | On Windows | What it does |
| :--- | :--- | :--- |
| `play-ssbu.sh` | `OpenSmash.exe` | The game, online through the lobby in `online_server.txt` ([Multiplayer](MULTIPLAYER.md)). |
| `launchers/play-ssbu-offline.sh` | the launcher's Offline lobby setting | The game, offline. |
| `launchers/host-ssbu-netplay.sh`, `launchers/join-ssbu-netplay.sh` | `Host/Join SSBU Netplay.bat` | A private room. |
| `launchers/unlock-all-fighters.sh` | `Unlock All Fighters.bat` | The unlock tool, on this folder's save. Run it with the game closed. |
| `launchers/prepare-shaders.sh` | the launcher's shader preparation | Compiles all of the game's shaders in advance ([below](#shaders-and-first-time-stutter)). |

The game reads its data in place from your game folder, or from the decrypted copy in
`dump/modules` when the game had to be decrypted first. If your game folder is on a disk or shared
folder that isn't mounted, the launchers say so. The [Controls](#controls), [Settings](#settings) and
[If something goes wrong](#if-something-goes-wrong) sections below apply here too. The save is in
`save/`, and the log goes to `build/play.log`.

### Updating

Run `bash install-opensmash.sh` again whenever you want the newest OpenSmash. It looks at
what changed and builds only that: your game files aren't asked for again (they are read once,
into `dump/`), and the game's code is compiled again only when the update changes it. An update
of the program's own parts (the graphics, the audio, the kernel: the files in `runtime/`) compiles
those files and links the program again, which takes minutes. An update that changes how the
game's code is translated (a performance change to the translator, say), the header the game's
code includes (`runtime/recomp.h`) or the compile flags, or a new compiler, compiles the game's
code again, once: about as long as the first build. To build from other
game files, name them: `bash install-opensmash.sh --game <folder>`.

A folder an older OpenSmash built from another game version, such as 11.0.0, is set up again
as 13.0.5 once your game folder has the 13.0.5 update; your save and settings stay
([a folder built from another version](UPDATES.md#a-folder-built-from-another-version)).

### Shaders and first-time stutter

The game's graphics programs (*shaders*) are made the first time each one is needed, which is why
a new effect can show a moment late once. To make them all in advance, run
`bash launchers/prepare-shaders.sh` from a terminal (on a Steam Deck: in Desktop Mode). It shows a
progress bar with the time left, runs at low priority, and keeps the PC awake meanwhile. A first run
takes about 5 minutes on a PC with 4 cores, longer on a slower one. You can stop it with Ctrl+C and
start it again later; what is done stays done. It
needs the game built first, and the game files where they were. It prepares the first step, the
shader programs themselves.

When the compile finishes, it also draws the cache once through DXVK
(`build-linux/ssbu --warm-shaders dump/shadercache`), so DXVK makes each Vulkan pipeline and the
graphics driver compiles its GPU code in advance, instead of during a match. The warm pass makes
no window, runs below normal priority and uses up to `SSBU_WARM_THREADS` threads (1–6). A full
pass uses one thread by default, and a later pass over a matching `warm.done` uses half the
processors (up to 6): on a full pass DXVK's shader-cache writer and the driver's cache writes are the
bottleneck, so more workers only wait at the end for them. It draws 512 programs between waits for
the GPU (the pipeline is made during its draw, so a wait per program was only round trips), which
lets DXVK's compiler threads work meanwhile: on a 16-thread desktop the full pass takes about
6.5 minutes from empty caches and about a minute when they already hold the programs.
`SSBU_WARM_THREADS` overrides the count. It writes `warm.log` in the shader cache
and remembers what it drew in `warm.done`; a lock file keeps two passes apart. A warm pass that
fails (no Vulkan GPU, say) does not fail Prepare Shaders: the compiled shaders are kept and the
game makes the missing GPU code at first use as before. `--no-warm` skips it.

While the game runs, both wait for it: the compile sends its workers no new shader, and the warm pass
stops after the programs it is drawing (or does not start), then carries on from `warm.done` once the
game has closed. Each game holds `dump/shadercache/game.lock` (shared) while it runs; that is how they
know. The launcher starts this preparation by itself in the background when shaders are missing, so a
game started meanwhile, on a Steam Deck especially, no longer shares its processor and graphics with it.

It runs after every successful compile, and draws only what `warm.done` says an earlier pass has
not drawn, so running Prepare Shaders again to compile a few new shaders costs little. `warm.done`
is keyed by this game, DXVK's libraries and the Vulkan driver's ICD manifest and library (Mesa's
version is in the manifest), so a Mesa/RADV, DXVK or other driver update draws everything again by
itself. `--rewarm` (or `SSBU_SHADER_WARM_ALL=1`) forces that, as does deleting `warm.done` (for
example after clearing `~/.cache/dxvk` and `~/.cache/mesa_shader_cache`).

Expect the first full pass to take a while and the caches to grow: the roughly 1,300 shaders the
game has played already use about 0.5 GB of DXVK/Mesa cache, and a 65,000-shader cache can add
several gigabytes (about 2.7 GB of DXBC itself, plus DXVK's and Mesa's caches), so check free disk
space. The pass draws each program in one default state (a 1x1
R8G8B8A8 target, no depth or blend), which covers DXVK's DXBC-to-SPIR-V translation and the
driver's code for that state; a different pipeline state, or a program whose synthetic partner
cannot be built, can still compile once at first use. On DXVK the renderer also waits up to 50 ms
for a shader that is already in the cache, instead of skipping the first draw that needs it, so a
new move's effect appears at once rather than a frame or two late; a shader that is not in the
cache is still skipped rather than waiting for a full compile.

On an NVIDIA card, the driver's compiled GPU code goes in `dump/shadercache/nvidia` (both the warm pass
and the game set `__GL_SHADER_DISK_CACHE_PATH` there), not in `~/.cache/nvidia/GLCache`. That shared folder is
capped as a whole by `__GL_SHADER_DISK_CACHE_SIZE` (the driver's default is small): when other programs had
filled it, the driver kept almost nothing the warm pass compiled, and new moves stuttered as if no shaders were
prepared. The game sets it before SDL makes its window, since SDL loads the Vulkan driver then and the driver
reads the variable as it loads (#638: before, the game's own runs kept using `~/.cache/nvidia/GLCache`;
`SSBU_NV_CACHE_EARLY=0` sets it later, as v0.5.4 did). With no size set, `__GL_SHADER_DISK_CACHE_SKIP_CLEANUP=1`
keeps the driver from trimming the game's folder, and `__GL_SHADER_DISK_CACHE_SIZE` is set to `SSBU_NV_CACHE_GB`
(8 GB by default, in bytes as the driver reads it; the driver's own default stopped a warm pass at about 1 GiB;
`SSBU_NV_CACHE_GB=0`: not set). Setting `__GL_SHADER_DISK_CACHE_PATH` yourself, or `SSBU_NV_CACHE=0`, keeps the
driver's own folder.

On AMD and Intel (Mesa), the warm pass puts the compiled GPU code in `~/.cache/opensmash/mesa`, up to
`SSBU_MESA_CACHE_GB` (4 by default), and the game uses that folder once it is there. Mesa's shared folder is kept under
1 GB by every program that writes to it, and a full warm pass alone is 942 MB (#753). A game started from Steam did
not see it either, since Steam points Mesa at a folder of its own. `MESA_SHADER_CACHE_DIR` of your own, or
`SSBU_MESA_CACHE=0`, keeps Mesa's choice.

DXVK keeps its converted shaders in `~/.cache/dxvk`. DXVK 3.1.1 throws the whole file away when its last entry is cut
short, which a game or warm pass that is killed leaves behind. Before it starts DXVK, the game now cuts such a file
back to its last whole entry, and only one copy of the game or warm pass uses the file at a time; a second one waits up
to 15 seconds, then runs without it. `SSBU_DXVK_CACHE_GUARD=0` turns both off.

With NVIDIA's own driver (555 or later), the Vulkan renderer lets the card fetch the vertices, and the driver compiles the
programs in about half the time. The game asks the card at its start for everything this needs. If something is missing,
the programs fetch the vertices, as on other cards, and the game leaves `vertices_by_program.txt` in `dump/shadercache` so that the
shader preparation makes those programs too. `SSBU_VK_VERTEX_INPUT=0` or `1` decides by hand; delete the prepared shaders after a change
only if you want their space back, since each kind has file names of its own.

A warm pass that is cut short (the launcher closed, the PC turned off) is taken up again at the launcher's next start;
`python tools/shader_aot.py --warm-only` does it by hand. It saves what it drew every minute, and renews its device
every 2,048 shaders, because a device keeps the memory of every pipeline it made (some 200 MB a thousand).

The rest of this guide is about the package from Windows, apart from those sections.

## What you need

These are for the package from Windows.

| | Requirement |
| :--- | :--- |
| **Linux** | 64-bit, with glibc 2.35 or newer: Ubuntu 22.04 or later, Debian 12 or later, Fedora 36 or later. |
| **Processor** | One with what the package was built for, which the program checks as it starts: AVX2 (Intel Haswell / AMD Excavator or newer), or SSE4.2 for a package built for older processors (x86-64-v2: Intel Nehalem / AMD Bulldozer or newer; [the instruction set](BUILDING.md#the-instruction-set)). Virtual machines normally pass AVX2 through. |
| **Graphics** | A Vulkan driver. Mesa's (`mesa-vulkan-drivers`) covers AMD, Intel and, without a GPU, the software renderer *lavapipe*. NVIDIA needs its proprietary driver. |
| **Memory** | About 6 GB for the game on top of the desktop, so 12 GB or more for the whole machine is comfortable. |
| **Game data** | The files the Windows build reads its RomFS from (its `romfs.cfg`): one NCA or RomFS image with 13.0.5 in it, or, when the Windows installer applied the 13.0.5 update itself, the game's own file and the update's `romfs_patch.bin`. |

## Setting up

Every command below runs in a terminal **inside this folder**. To open one, open the folder in
your file manager, right-click an empty area, and choose **Open in Terminal**. Paste a command
with <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>V</kbd> and press <kbd>Enter</kbd>.

1. **Copy this folder (`ssbu-linux`) to the Linux machine.** If you have `ssbu-linux.tar`, unpack
   it there instead, because the tar keeps the programs executable:

   ```bash
   tar xf ssbu-linux.tar
   ```

   Copying the folder also works: the launchers fix the permissions.

2. **Install what the game needs from the system** (SDL2, Vulkan, zenity):

   ```bash
   bash install-deps.sh
   ```

3. **Make the game data reachable.** The game reads its RomFS in place, without extracting
   anything. When the Windows installer applied the 13.0.5 update over the game's own data, the
   layer map `dump/modules/romfs.layers`, which comes with this folder, pieces it together from
   two files: the game's file and `romfs_patch.bin`. Either:

   - copy those files into `ssbu-linux/game/`, or
   - in a **VMware** virtual machine, share the Windows folder that holds them instead (*VM >
     Settings > Options > Shared Folders*, set to *Always enabled*). It appears under
     `/mnt/hgfs/`, where the launchers look. If `/mnt/hgfs` is empty, mount it:

     ```bash
     sudo mkdir -p /mnt/hgfs && sudo vmhgfs-fuse .host:/ /mnt/hgfs -o allow_other
     ```

   The launchers find the files by their name and size (as they were on Windows when this
   folder was made) on their first run. They search this folder, `game/`, `/mnt/hgfs`,
   `/media`, `/mnt` and your home folder, then note where the files are in
   `dump/modules/romfs.cfg`. If a file moves, they look for it again. If one can't be found,
   they say its name and where it was on Windows.

   To point at the files yourself, which also skips searching a large shared folder, set
   `SSBU_NCA=/path/to/<the game's file>` and, when there are two files,
   `SSBU_ROMFS_PATCH=/path/to/romfs_patch.bin`. The launchers remember them after that:

   ```bash
   SSBU_ROMFS_PATCH=~/romfs_patch.bin bash run.sh
   ```

4. **Play:**

   ```bash
   bash run.sh
   ```

   The log goes to `build/play.log` and to the terminal.

`run.sh` plays online, as `OpenSmash.exe` does on Windows: the game joins the online lobby named
in `online_server.txt`, and Local Wireless lists every room that players in the same lobby
create, on Windows or Linux ([Multiplayer](MULTIPLAYER.md)). The first time, it asks for the name other
players see and keeps it in `online_name.txt`.

- To play offline, use `bash run-offline.sh`, or write `off` in `online_server.txt`. If the lobby
  doesn't answer, the game plays offline by itself after a few seconds.
- **Always use the relay** in the settings (the word `on` in `config/online_rooms_relay.txt`, or no such file: the launcher asks before the first online game) keeps all
  of a room's or an arena's traffic going through the lobby, as on Windows: no direct connections, so
  the other players don't learn your internet address. Quickplay and Ranked always go through it.

## In a VMware virtual machine

- Turn on **Accelerate 3D graphics** (*VM > Settings > Display*).
- VMware gives Linux guests OpenGL but, as far as Mesa's drivers go, **no Vulkan GPU driver**. So
  DXVK runs on **lavapipe**, Mesa's software Vulkan renderer, which draws on the CPU, and the log
  says `[gfx] note: this is a software renderer`. Everything works, but the frame rate is low,
  especially in matches. A real GPU with a Vulkan driver should run at full speed, as the same
  renderer does on Windows, but that hasn't been measured on Linux yet.
- **More virtual CPU cores** help the software renderer most (*VM > Settings > Processors*). With
  4, menus run at only a few frames per second. Give the VM as many as the host can spare.
- **Enough memory:** 8 GB is tight with a desktop; 12 to 16 GB is better.
- To see what holds the frame rate back, press **F2**. *Present blocked … ms/frame* is the time
  the game waits each frame for the renderer to finish drawing, and *renderer … ms/frame*
  includes that wait. When nearly all of the renderer's time is the wait, it's the software
  renderer. In `top -H`, its threads are `llvmpipe-0`, `llvmpipe-1` and so on.
- `vulkaninfo --summary` shows which Vulkan device you have.
- Saving the VM's settings while *Shared Folders* is set to *Disabled* turns sharing off. Set it
  to *Always enabled*.
- **Multiplayer from the VM:** playing online (`run.sh`) and joining someone else's private room
  work with VMware's default NAT networking, because the game only sends to the server. Hosting a
  private room (`host-netplay.sh`) is different: other PCs can't reach a relay inside the VM.
  Either switch the VM's network adapter to *Bridged*, or forward UDP port 39420 in *Edit >
  Virtual Network Editor > VMnet8 > NAT Settings*.

## Controls

The same as on Windows.

**Gamepads:** up to 8 players on any pad SDL2 knows (Xbox, PlayStation, Switch Pro and most
others). Each pad that connects becomes the next free player, and a pad unplugged and plugged
back in gets its player back. Buttons go by position, as on a Switch pad: the bottom face button
is the console's B, and so on. **F2** lists the pads. A `gamecontrollerdb.txt` in this folder adds
SDL mappings for pads SDL doesn't know.

**Keyboard** (while the window has focus), on player 1 unless `controllers.ini` says otherwise:

| Switch button | Keyboard |
| :--- | :--- |
| Left stick | Arrow keys |
| A / B / X / Y | Z / X / C / V |
| L / R | A / S |
| ZL / ZR | Q / W |
| + / − | Enter (not with Alt) / Backspace |
| Right stick | I / J / K / L |

**Controllers > Keyboard controls** in the game's settings switches to the
[leverless layout](PLAYING.md#leverless-keyboard-controls) (W A S D) instead.

| Key | What it does |
| :--- | :--- |
| F1 | Overlay |
| F2 | Details |
| F3 | Screenshot (into `screenshots/`) |
| F4 | Log one frame's drawing |
| F5 | Depth sampling on or off |
| F6 | 10-second profile (`build/profile_*.txt`) |
| F11 or Alt+Enter | Switch between a window and full screen |

When the game asks for text (a name, a Smash Tag), a `zenity` text box opens.

## Settings

Two files in this folder, each written with its defaults and explanations the first time the game
starts (delete one to get the defaults back). They mean the same as on Windows
([docs/PLAYING.md](PLAYING.md) in the source):

**`controllers.ini`:** the keyboard's player, whether pads work while the window isn't focused,
players kept for one pad, `layout = positional` or `labels`, dead zone, rumble strength, trigger
threshold and button remaps, for every pad or for one type (`[device ps5]`), name or GUID. The
log names each pad as it connects, with its type and GUID.

**`display.ini`:**

| Setting | On Linux |
| :--- | :--- |
| `window`, `width`, `height` | `borderless` and `fullscreen` are both the desktop's full screen on the window's monitor, which keeps its resolution. The picture stays 16:9, with black bars when the window has another shape. Unlike on Windows, the window isn't held to 16:9 while you resize it. |
| `pacing = clock` (default) | A steady 60 frames a second. DXVK presents each frame the moment it's ready; a compositing desktop shows it at its next refresh, and full screen without one may tear. To prevent that, start the game with `DXVK_CONFIG="dxgi.tearFree = True" ./run.sh`. |
| `pacing = vrr` | The same clock, for FreeSync / G-Sync monitors with VRR turned on in the desktop or the driver. Best with `window = fullscreen`. |
| `pacing = display` | Follows the monitor's refreshes on Windows; on Linux, it's the clock. |
| `frame_rate`, `motion` | As on Windows: `120` or `240` frames a second in offline fights, with the game's logic at 60. Menus, movies and online matches run at 60. |
| `latency`, `hide_cursor` | As on Windows: 1–3 frames the GPU may work ahead, and hiding the idle mouse pointer. |
| `render_scale` | As on Windows: draws the picture this many times bigger than 1920 × 1080 (`0.5`–`4`, or `auto` to match the screen at start). On a software Vulkan driver such as llvmpipe, keep `1`. |
| `renderer` | As on Windows: `auto` (default) draws with Vulkan, and with Direct3D 11 through DXVK where Vulkan cannot start or stopped the game in its first seconds twice in a row. `vulkan` or `direct3d11` asks for that one. |

**Shaders:** this folder carries the Windows build's compiled shaders that the game has used. Any
other shader is compiled the first time it's needed, so a new effect can show a moment late once.
The start-up shader prewarm is on: while the game starts, its compiler threads make the shader
objects of the programs you have played before, so using one again takes no wait (it stops at a
third of the PC's memory; `SSBU_SHADER_PREWARM=0` turns it off, `SSBU_SHADER_PREWARM_MB` sets its
budget). On a PC with 12 GB of memory or more it also makes every program in the shader cache
that the game has not used yet; from 8 GB it makes the unused vertex programs (the ones a
match's first draws wait for), and below 8 GB only the played ones. `SSBU_SHADER_PREWARM_UNPLAYED`
overrides that: `=vs`, `=all` or `=0`. The first game start after Prepare Shaders' warm pass makes
**every** program once, even on a PC below those thresholds: on the earlier 65,283-program cache
that is about 22 seconds and 4.2 GB of RAM. While it runs, the middle of the picture shows
`Preparing shaders... N%` and a bar. The shader objects are the prewarm's part; DXVK makes its
Vulkan pipeline states when the game first draws a program with the match's state, and the title
screen's demo match draws those states. The first whole-cache start then counts the distinct draw
states it sees: it shows `Settling title screen... N states` while the demo match runs, and
`Ready to play` once no new state (or new state whose first draw took over 2 ms) has appeared for
3 s. The game's own input is held during the prewarm and this settle, so a match cannot start into
the remaining hitches; scripted runs (`SSBU_BENCH`, `SSBU_SEQ`, `SSBU_INPUT`) bypass the hold, and
the host's F1/F2 keys still work. `SSBU_SHADER_SETTLE` is now the longest it will settle, in
seconds (default 60; 0: no settle); later starts skip it. The log's `[gfx] prewarm: the whole
cache was prepared once` line says the shader objects are ready, `[gfx] prewarm: settling done...`
says how many draw states the demo match made, and `[status] pipeline states` tracks them later.
A match started before `Ready to play` can still wait on the programs the prewarm has not reached
(measured: 10 waits of 5–13 ms while the menus ran during preparation) or make DXVK's pipeline
states itself; after the settle, the first match made 269 first draws with none over 4 ms and no
shader wait. A marker in the cache (`prewarm-all.done`) stops the one-time whole-cache pass; later
starts follow the memory-based default above. Delete it, or run Prepare Shaders again, to do every
program again. A PC with less memory prewarms as many as fit in the budget; raise
`SSBU_SHADER_PREWARM_MB` for more (0: no limit).

The same threads also decode a sRGB block-compressed texture's clear margin off the render
thread (the stock icons' masks): the compressed texture draws until the decoded copy is ready, so
a texture's first use can show its margin as a black square for a frame.
`SSBU_ASYNC_DECODE=0` decodes on the render thread as before.
The Windows build's ahead-of-time shaders (`python tools\shader_aot.py`) aren't in the package (about
1.5 GB). On Linux, `bash launchers/prepare-shaders.sh` makes them, then draws them once through
DXVK so its pipelines and the driver's GPU code are made in advance
([above](#shaders-and-first-time-stutter)).

### The processor's speed

While its window is open the game asks the desktop's power profile service (power-profiles-daemon, or tuned-ppd on
Fedora and Bazzite) for the **performance** profile, as a program is allowed to; in the balanced one a processor can
stay at half its speed during a fight. The profile you had chosen is back as soon as the game ends, also after a crash.
It is not asked for on battery, nor with the power saver profile on. `SSBU_POWER_PROFILE=0` never asks, `=1` asks in
those two cases too. Without the service nothing changes; the log has one `[power]` line either way.
A game started from the launcher leaves this to the launcher: it asks once, at the first game, and holds the profile
until you close it, so that the service isn't asked at every start and every end (Fedora's can stop answering after a few).

## Other launchers

| Launcher | What it does |
| :--- | :--- |
| `run-offline.sh` | The game without going online, as the launcher's Offline lobby setting on Windows. |
| `host-netplay.sh`, `join-netplay.sh` | A private room, as `launchers\Host SSBU Netplay.bat` and `launchers\Join SSBU Netplay.bat` on Windows ([Multiplayer](MULTIPLAYER.md)). |
| `unlock-all-fighters.sh` | The unlock tool, on this folder's save. Run it with the game closed. Like `launchers\Unlock All Fighters.bat`, it knows 13.0.5's save layout (it checks that this folder's game is 13.0.5) and changes nothing otherwise. |

## Saves

`save/` is a copy of the Windows build's save (its `save\` folder), taken when this folder was
made. The two don't sync: copy `save/` back to that folder on Windows to carry progress
back.

> [!WARNING]
> Unpacking a newer `ssbu-linux.tar` over this folder replaces `save/`, so copy it somewhere
> first. It also replaces `online_server.txt`; `online_name.txt` stays.

## If something goes wrong

| What you see | What to do |
| :--- | :--- |
| *Some libraries the game needs are not installed* | Run `bash install-deps.sh`. |
| *`SDL.h` file not found*, or another `.h` file, while building | The package is installed without its header files (SteamOS does this). Run `bash install-opensmash.sh` again: it puts them back. |
| A black window, or `cannot create the window` / DXVK errors in the log | Run `vulkaninfo --summary`. If it lists no device, install `mesa-vulkan-drivers`. |
| Sephiroth's or Joker's Final Smash movie is black, with sound | The movie is H.264, and FFmpeg's libavcodec plays it. The log's `[nvdec] H.264:` line says what is missing. Install its development package (Debian, Ubuntu: `libavcodec-dev`; Arch: `ffmpeg`), delete `build-linux/rt/gpu_h264.o` and build again. Fedora's and openSUSE's own packages were not tested. |
| No sound | SDL uses PulseAudio or PipeWire. Check the log for `[audio]` lines. |
| A crash | It writes `reports/crash_<date>_<time>.txt`: the guest function and host frames (`*** host exception`), also at the end of the log. Send it with `build/play.log`. When the port stops the game itself (something it can't do yet), it writes `reports/stopped_*.txt`. |
| A freeze (no new picture for 15 seconds; `SSBU_FREEZE_CONFIRM=0`: 5 seconds, as before) | It writes `reports/freeze_*.txt`, again at 30 and 120 seconds: every thread's stack and who holds the renderer's locks. `SSBU_WATCHDOG=0` turns that off. Windows also writes minidumps; Linux doesn't, so a core dump, if your system keeps them, is the closest thing. |
| Stutter | `SSBU_HITCH=40 ./run.sh` logs every frame over 40 ms with what the game's main, vsync and renderer threads spent it on (`[hitch]` lines in the log). |
| Suspected trouble with write tracking | `SSBU_WRITE_WATCH=protect` makes the renderer track CPU writes with page protection instead of the kernel's write tracking (`userfaultfd` + `PAGEMAP_SCAN`, Linux 6.7 and later). Use it only to rule that out. The log's first lines say which one is in use. |

## Building it

On Linux, `install-opensmash.sh` builds it ([Installing on Linux](#installing-on-linux)). By hand:
`tools/build_game.py` prepares the game tree and then, on Linux, generates the game's C
(`tools/recomp.py all --generate-only`) and runs `build_vkd3d.py` and `build_linux.py` below with
the system's clang and lld. The third-party parts then live in `deps/linux-toolchain`, where the
installer puts them, and the overlay's font is drawn from the system's monospace font
(`tools/linux/make_overlay_font.py`, with Pillow).

Both compile for the instruction set [`tools/isa.py`](../tools/isa.py) chooses: `avx2`, or `x86-64-v2` on a processor
without AVX2 ([the instruction set](BUILDING.md#the-instruction-set)). Set `SSBU_ISA` to choose, for example for a
package for other PCs: by default it is this machine's processor. `build-linux/isa.txt` says what the game was
built for and `build-vkd3d/linux/isa.txt` what vkd3d-shader was; `build_linux.py` stops when they differ, or
when vkd3d-shader has none (an older version built it, with other flags), and `build_game.py` builds it again.
`build_linux.py --link-only` links only when nothing is left to compile, so that `build-linux/isa.txt` says
what all of it is compiled for.

On Windows, the Linux program is cross-compiled next to the Windows build. It compiles the same
generated C again, so build the game for Windows first (`tools/build_game.py`, or
`tools/recomp.py` by hand). You also need Visual Studio's Clang (`clang.exe` and `ld.lld.exe`, or name
their folder in `SSBU_LLVM_BIN`) and Python 3.

The third-party parts go in `linux-toolchain/`, next to the checkout (or in the folder named by
`SSBU_LINUX_TOOLCHAIN`):

| Folder | What goes there |
| :--- | :--- |
| `sysroot/` | These Ubuntu 22.04 (jammy) amd64 packages, each `.deb`'s data archive extracted into it: `libc6`, `libc6-dev`, `linux-libc-dev`, `libgcc-s1`, `libgcc-11-dev`, `libstdc++6`, `libsdl2-2.0-0`, `libsdl2-dev`, `libopus-dev`, `libvpx-dev`. Linking against 22.04's glibc keeps the program runnable on 22.04 and anything newer. |
| `dxvk-native/` | DXVK's native Linux build, version 3.1.1 (`dxvk-native-3.1.1-steamrt-sniper.tar.gz` from DXVK's releases), so that `dxvk-native/usr/lib` holds `libdxvk_d3d11.so.0` and `libdxvk_dxgi.so.0`. |
| `dxvk-headers/include/native/` | `include/native` from the DXVK 3.1.1 source, with mingw-directx-headers in its `directx/` folder (the commit DXVK 3.1.1 uses, `9df86f2`). |
| `src/vkd3d-2.1/` | The vkd3d 2.1 source. |
| `src/SPIRV-Headers-<version>/` | SPIRV-Headers, for example `vulkan-sdk-1.4.363.0`. |
| `winflexbison/` | win_flex_bison 2.5.25 (`win_bison.exe`, `win_flex.exe` and `data/`), for vkd3d's parsers. |
| `dxvk-win/dxvk-3.1.1/` | Optional: DXVK 3.1.1 for Windows, for `tools/linux/wintest.py`. |

Then, from the checkout, run these three in order:

```bash
python tools/linux/build_vkd3d.py linux
```

```bash
python tools/linux/build_linux.py --jobs 16
```

```bash
python tools/linux/package_linux.py --tar
```

| Command | What it does |
| :--- | :--- |
| `build_vkd3d.py` | Builds vkd3d-shader, once. |
| `build_linux.py` | Builds the checkout's game (its `dump/` and `build/`) into `build-linux/ssbu`, about 1.2 GB, with `ssbu.syms` for the profiler. `--port <folder>` builds another checkout's game instead; each output folder holds one game, so give that one its own `--out`. The first build compiles every game file again, about 25 minutes with 20 jobs; later builds only redo what changed. A file the compiler crashes on, or that runs past its time limit, is compiled again another way and listed in `build-linux/ladder_report.txt` ([the compile ladder](TECHNICAL.md#the-compile-ladder); `SSBU_COMPILE_LIMIT` as in [what the build does](BUILDING.md#what-the-build-does)). |
| `package_linux.py` | Makes `dist-linux/ssbu-linux` from it, and `ssbu-linux.tar` with `--tar`. `--build` and `--out` package another tree's build. |

To check the Linux renderer path without a Linux machine, `python tools/linux/wintest.py --vkd3d`
builds the Windows program with this runtime drawing through DXVK and compiling its shaders with
vkd3d-shader. `tools/linux/wintest_run.sh <program> <name>` runs it through the menus (no match)
with copies of the save and shader cache, and `tools/linux/compare_shots.py` compares two such
runs' captures.
