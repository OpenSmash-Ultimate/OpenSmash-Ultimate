# Experimental Avalonia launcher (step a)

**v0.5.0:** on Linux and macOS this is now the launcher that ships (release.yml publishes
`OpenSmash-linux-x64.tar.gz`, `OpenSmash-macos-arm64.tar.gz`, `OpenSmash-macos-x64.tar.gz`, listed in
`opensmash-release.json`; `tools/launcher_fetch.py` installs it; `opensmash-launcher.sh` and
`OpenSmash Launcher.command` start it, the web launcher is the fallback). It signs in with the same
`OpenSmash.Core.Account` as `OpenSmash.exe` (`MainWindow.Account.cs`) and gives the game the lobby ticket.
On Windows `OpenSmash.exe` (WinForms) stays the shipping launcher. The notes below are the prototype's.

An opt-in app alongside the shipping Windows and web launchers, not a replacement.
Existing release workflows, installers, shortcuts and frontend tests are unchanged.

Run with the .NET 8 SDK:

```
dotnet run --project OpenSmash.Avalonia/OpenSmash.csproj
```

Publish an experimental package:

```
python tools/publish_avalonia.py --rid win-x64
```

Use linux-x64 or osx-arm64 on those platforms. Packages go under dist/avalonia/.
The executable is OpenSmash.Avalonia, never the shipping OpenSmash executable.
Install it explicitly with python tools/build_avalonia.py --rid win-x64.

This is the earlier prototype, not a claim of parity. Follow-ups must port
#383/#420/#427 update compatibility, #431 problem reporting, #432 leaderboard
pictures, #435 renderer_menu compatibility, and #438 live shared settings.
The app compiles the existing SettingDefaults source instead of duplicating it.
Avoid editing settings with both the prototype and game until the live refresh
port lands. Linux/macOS hardware, real-controller, Discord and old-install
update checks remain necessary before any switch of production defaults.

On a PC that cannot keep up (three quarters of its frames come late), pictures stay still and a page rests as soon as its moves are
done; `OPENSMASH_MOTION=full` or `plain` chooses by hand, and `less` is what a system set to less motion gets. Where Windows has no usable graphics card, the processor paints the window
directly; `OPENSMASH_RENDERER=cpu` or `gpu` chooses. `dotnet run --project tests/desktop -c Release -- --frame-rate both two large`
compares the two in turn, with two processors.

To measure a start, set `OPENSMASH_START_TIMES` to a file. Each start adds one line: the milliseconds from the
program's start to each step. `opened` is the empty window, `drawn` the first page, `answers` the moment a key
is handled after it, and `processor` the processor time used until then. The first start after an install or a
restart of the PC reads the program from the disk; leave it out when comparing two builds, or give it separately.

The layout helper only adds missing compatibility aliases. It never deletes
old entrypoints or rewrites existing installer backends. Existing launchers
and all their tests remain. This workflow uploads artifacts, not releases.

## Windows

`OpenSmash.exe` (WinForms) is still what players get. This launcher is opt-in: `Build Launcher Windows.bat` puts
`OpenSmash.Avalonia.exe` beside it. Both open the same install, settings, mods, account and save, and only one of the two
runs at a time.

- Started from anywhere, it opens the folder it is in, else the install a launcher on this PC set up
  (`%LOCALAPPDATA%\OpenSmash\project_folder.txt`), else its first-start screen. `--first-run` always shows that screen.
- The first start downloads the latest release's sources. The setup and an update's rebuild get the release's tag, so they
  make the same build as `OpenSmash.exe`.
- `--play` starts the game without a window; `--updated` waits for the launcher it replaces.
- The desktop shortcuts, and the launcher the installer updates, are `OpenSmash.exe`. This one is updated by building it again.

`tests/test_avalonia_windows.py` starts the published program on a real Windows desktop and checks these.

### Moving existing installs to it (not done)

The file name stays `OpenSmash.exe` and only its content changes. The shortcuts, `OpenSmash.exe --play`, RecompLauncher's
package, the installer and every launcher since v0.3.0-alpha.3 look for that name, so none of them has to be changed:

1. The release workflow builds `OpenSmash.exe` from `OpenSmash.Avalonia` (also `launcher-main.yml`, `launcher-release.yml`
   and `tools/build_launcher.ps1`, for copies that follow main or build it themselves).
2. A player's launcher finds the release, downloads that file, checks its SHA-256, puts it in its own place and starts it with
   `--updated`, as for any release. Older ones without that updater get it from the installer's `Update-LauncherExe`.
3. The new program opens the same folder. Nothing in it is moved or converted.

Before that switch:

- every page of the Windows launcher is here (launch presets, HDR, DLC, SSBU Arena, performance statistics);
- on the testing channel this launcher takes its own new version from that channel. Today the installer swaps
  `OpenSmash.exe`, and it only knows the latest stable release;
- it ends right after the installer's `Update-LauncherExe` has swapped it. A program whose own file was replaced can fail on a
  part it has not loaded yet: in several test runs `OpenSmash.exe` closed with an error (0xE0434352) after updating
  itself, to its own next version too, though the new one was open by then;
- the release also carries the WinForms program under another name for a release or two, for a PC where the new one does not
  start. `OpenSmash.exe.old` does not do: it is deleted at the next start;
- the testing channel gets the switch first, then the stable one.
