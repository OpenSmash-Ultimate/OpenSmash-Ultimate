# OpenSmash.Launcher2

The new launcher: Avalonia 12, XAML views, view models with CommunityToolkit.Mvvm. It sits beside the two current
launchers (`OpenSmash.Launcher`, `OpenSmash.Avalonia`) and changes neither.

```
dotnet run --project OpenSmash.Launcher2 -- --project <OpenSmash folder> [--arena off]
```

`--project` picks the OpenSmash folder (default: found the way the other launchers find it). Point it at a **copy** of a
`config` folder while working on it: changing a setting writes the real files. `--arena off` leaves SSBU Arena out;
without it, changing an SSBU Arena row changes that install's settings.

## Where things are

| Folder | What |
|---|---|
| `Views/` | how each page looks (`.axaml`, like HTML) |
| `ViewModels/` | what each page shows and does (`FooViewModel` goes with `Views/FooView`) |
| `Styles/Tokens.axaml` | sizes, fonts, default colors (like CSS variables) |
| `Styles/Controls.axaml` | the styles (like a CSS file); the window-size rules (`ContainerQuery`, like `@container`) are at its end |
| `Services/` | everything that is not drawing: settings files, SSBU Arena, themes, jobs, dialogs, the log |
| `Controls/` | drawn pieces: icons, the slash background |

Two differences from CSS worth knowing: when two styles match, the **later one in the file wins** (not the more specific
one), and colors are `{DynamicResource AccentBrush}` and friends, so they follow the chosen theme.

## Adding a page (Mods, News, ...)

1. `ViewModels/ModsViewModel.cs`: a class deriving from `PageViewModel`. Override `OnShown()` to refresh when the page
   is chosen, and `OnWindowActivated()` for when the window comes back to the front.
2. `Views/ModsView.axaml` (+ `.axaml.cs` with `InitializeComponent()`), `x:DataType="vm:ModsViewModel"`. The outer panel
   takes `Classes="page"` for the page margins (smaller in small windows), and the title `Classes="display"`.
3. In `MainWindowViewModel`, put it in the top bar: `Nav.Add(new NavItemViewModel("Mods", new ModsViewModel(...)))`.

Nothing to register: `ViewLocator.cs` finds `Views/ModsView` from the name `ModsViewModel`, and keeps the view while the
launcher runs (so a page comes back scrolled where it was).

4. Add it to `tests/launcher2_screens/Program.cs` (`model.Show("Mods"); Capture("mods");`) and look at the pictures at
   the three sizes below.

## Shared pieces a page can use

- **Background work**: `var job = Jobs.Instance.Start("Downloading", cancel: ...)`, then `job.Report("12 of 40 files",
  30)`, `job.Finish()` or `job.Fail("why")`. A card at the bottom right shows it, whichever page is open.
- **A question**: `if (await Dialogs.Instance.ConfirmAsync("Remove this mod?", "...", "Remove", danger: true))`.
- **A notice on a page**: `Border Classes="notice"` (or `notice error`), as Settings uses.
- **Cards**: `Border Classes="card"`.
- **Text**: `UiText.T("English text")` translates through `locales/*.json` (English when a language lacks it).
- **The log**: `AppLog.Write("...")` goes to `build\launcher_update.log` in the OpenSmash folder, with the other
  launchers' lines. An error nothing caught is logged there too and shown as a failed job.

## Checking how it looks

`tests/launcher2_screens` draws every page off screen and saves PNGs, with no window and nothing to click:

```
dotnet run --project tests/launcher2_screens -- <copy of an OpenSmash folder> <output folder> ^
    [--arena-json <saved SSBU-Arena.exe --settings-get line>] [--size 1280x720] [--no-tall] [--theme "Solarized Light"] [--write-check]
```

Worth checking each change at `1440x900`, `1280x720` (a 1080p screen at 150 %) and `1000x620` (the smallest window),
and with a light theme. `--write-check` changes a few settings the way the page does: run it on a copy and `git diff`
the copy to see exactly what was written.

## Not built yet

- Play (the button is there, greyed out), Mods, News.
- Settings rows still greyed out: Add DLC or change game files, Button layout, Calibrate sticks, Preload shaders (each
  is a screen or a job of its own).
- What the Windows launcher has under Settings > Manage install: Update, DLC, Storage; and SSBU Arena's install, update
  and remove.
- Signing in (the top bar shows "Not signed in").
