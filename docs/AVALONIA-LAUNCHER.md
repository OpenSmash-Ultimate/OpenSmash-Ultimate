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
