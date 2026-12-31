# The launcher (OpenSmash.Avalonia)

The launcher on Windows, Linux and macOS, one program for all three:

- **Windows:** `OpenSmash.exe`. `release.yml`, `launcher-main.yml` and `launcher-release.yml` build it.
- **Linux and macOS** (since v0.5.0): `OpenSmash-linux-x64.tar.gz`, `OpenSmash-macos-arm64.tar.gz` and
  `OpenSmash-macos-x64.tar.gz`, listed in `opensmash-release.json`; `tools/launcher_fetch.py` installs it,
  `opensmash-launcher.sh` and `OpenSmash Launcher.command` start it, and the web launcher is the fallback.

`OpenSmash.Launcher` is the WinForms launcher that was `OpenSmash.exe` before. Nothing builds it for players any more. Its
source stays because this launcher compiles four of its files (`SettingDefaults`, `SettingCatalog`, `StickCalibration`,
`ShaderCache`), and because `tests/test_avalonia_old_install.py` updates from it.

Run it with the .NET 8 SDK:

```
dotnet run --project OpenSmash.Avalonia/OpenSmash.csproj
```

Make a package (`linux-x64` or `osx-arm64` on those platforms). It goes under `dist/avalonia/`, on Windows as
`OpenSmash.Avalonia.exe`; the workflows and `tools/build_launcher.ps1` give it its name:

```
python tools/publish_avalonia.py --rid win-x64
```

Build it into this folder, on Windows as `OpenSmash.exe`: `Build Launcher Windows.bat` (or
`python tools/build_avalonia.py --rid win-x64`).

On a PC that cannot keep up (three quarters of its frames come late), pictures stay still and a page rests as soon as its moves are
done; `OPENSMASH_MOTION=full` or `plain` chooses by hand, and `less` is what a system set to less motion gets. Where Windows has no usable graphics card, the processor paints the window
directly; `OPENSMASH_RENDERER=cpu` or `gpu` chooses. `dotnet run --project tests/desktop -c Release -- --frame-rate both two large`
compares the two in turn, with two processors.

To measure a start, set `OPENSMASH_START_TIMES` to a file. Each start adds one line: the milliseconds from the
program's start to each step. `opened` is the empty window, `drawn` the first page, `answers` the moment a key
is handled after it, and `processor` the processor time used until then. The first start after an install or a
restart of the PC reads the program from the disk; leave it out when comparing two builds, or give it separately.

The layout helper only adds missing compatibility aliases. It never deletes old entrypoints or rewrites installer backends.

## Windows

- Started from anywhere, it opens the folder it is in, else the install a launcher on this PC set up
  (`%LOCALAPPDATA%\OpenSmash\project_folder.txt`), else its first-start screen. `--first-run` always shows that screen.
- The first start downloads the latest release's sources. The setup and an update's rebuild get the release's tag.
- `--play` starts the game without a window; `--updated` waits for the launcher it replaces.

`tests/test_avalonia_windows.py` starts the published program on a real Windows desktop and checks these.

### Existing installs

The file name stays `OpenSmash.exe` and only its content changed. The shortcuts, `OpenSmash.exe --play`, RecompLauncher's
package, the installer and every launcher since v0.3.0-alpha.3 look for that name, so none of them had to be changed:

1. A player's launcher finds the release, downloads its `OpenSmash.exe`, checks its SHA-256, puts it in its own place and
   starts it with `--updated`, as for any release. Older ones without that updater get it from the installer's
   `Update-LauncherExe`, and copies with the .NET SDK build it with `tools/build_launcher.ps1`.
2. The new program opens the same folder. Nothing in it is moved or converted.

A program whose own file was replaced can fail on a part it has not loaded yet. So this launcher takes its own new version
first, starts it with `--updated`, and the new one goes on with the update (`UpdateLauncher.cs`). While it works it sets
`OPENSMASH_LAUNCHER_REBUILDS=1`, which tells the installer to leave `OpenSmash.exe` alone. If the new version does not start,
the one before is put back.

An `OpenSmash.exe` outside the game's folder (the downloaded one, opened from there) is not replaced this way. When it opens and
the folder's one is newer, it starts that one and closes. The installer it starts for an update also starts the folder's new
one with `--replace-copy <process>`: without a window, it waits until the launcher outside has closed and takes its place
(`OpenSmash.Core/LauncherCopy.cs`).

A copy that follows `main` without the .NET SDK takes main's launcher as its last step.

`tests/test_avalonia_old_install.py` takes a WinForms install through that update, and this launcher through its next one, on
Windows.
