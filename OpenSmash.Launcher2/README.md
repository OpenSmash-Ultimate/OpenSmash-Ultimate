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
   `OnHidden()` is called when another page is chosen or the window closes (stop timers, release controllers there).

Nothing to register: `ViewLocator.cs` finds `Views/ModsView` from the name `ModsViewModel`. The window makes a page's
view the first time it is chosen and keeps it in the window, hidden while another page shows (`NavItemViewModel.ShownPage`,
each page its own `page` size container), so a page comes back as it was left and a switch only shows and hides:
taking a page's controls out of the window and back costs 100 ms and more.

4. Add it to `tests/launcher2_screens/Program.cs` (`model.Show("Mods"); Capture("mods");`) and look at the pictures at
   the three sizes below.

### Where a setting goes

Settings has six tabs, named for what a player looks for: General (language, saves, privacy, replays), Graphics
(window, quality, on screen), Audio, Controls, Online (server, in a match) and Advanced. The rows come from the shared
`OpenSmash.Launcher/SettingCatalog.cs` (left as the other launchers use it); `Services/SettingsLayout.cs` places them
here, by key, in its `Places` list's order, SSBU Arena's rows too (`arena:<id>`). A new row: one line there. The theme
is not a row: it is the palette button in the top bar (`MainWindowViewModel.Themes`).

### A screen inside Settings

Settings shows either its rows or one **panel**: a class deriving from `PanelViewModel` (a `PageViewModel` with a
`Title`, and `Escape()` for the Esc key), drawn by its own `Views/...View.axaml` like any page.

- A tab of its own in the side list: `new SettingsTabViewModel("Storage", new StorageViewModel(root))` in
  `SettingsViewModel` (Update, Game files, Storage and SSBU Arena are made this way, under the "Manage install" heading).
- A screen opened by a row's button (Back returns to the tab): set `Screen` in `SettingsViewModel.Run(key)`.
- A panel over a tab's rows: the third argument of `SettingsTabViewModel` (`Top`). Controls has one,
  `ControllerViewModel`: the connected controllers as cards, the chosen one's sticks (live, calibrated: `SticksViewModel`)
  and its buttons (click a button's box, press the pad's button: `RemapViewModel`). Both are `PadPart`s of the panel.
- Rows under one heading are drawn in one box (`Border.group` in `Styles/Controls.axaml`); the heading folds it
  (Advanced's and ranked's files start folded). Switches that belong together are one row of toggles
  (`Services/RowGroups.cs`: the stick inverts, which matches ranked records).
- Controller panels derive from `PadPanelViewModel`: it lists the pads (read through the game's own SDL3), polls them
  every 16 ms while shown, and writes `config/controllers.ini`.

## Shared pieces a page can use

- **Background work**: `var job = Jobs.Instance.Start("Downloading", cancel: ...)`, then `job.Report("12 of 40 files",
  30)`, `job.Finish()` or `job.Fail("why")`. A card at the bottom right shows it, whichever page is open.
- **A question**: `if (await Dialogs.Instance.ConfirmAsync("Remove this mod?", "...", "Remove", danger: true))`;
  `ConfirmWithCheckAsync(...)` adds a check box ("Keep my saves") and returns both answers.
- **Picking files or a folder**: `Pickers.FolderAsync(title)`, `Pickers.FilesAsync(title, "Game files", "*.nsp")`.
- **Running a tool of the project**: `Tools.Project(root)` (null unless it is a full OpenSmash folder), then
  `Tools.RunAsync(project, Tools.Python(project, "tools/x.py", args), "x.log", line => ..., cancel)`: it returns the exit
  code and the last lines, and keeps a log in `build\logs`.
- **Shaders**: `ShaderService` (one, in `SettingsViewModel.Shaders`) compiles them in the background and says how far
  along it is; Update runs it after updating.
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

`--arena-install <SSBU Arena folder | default>` adds the SSBU Arena tab, reading that install's state (read only: it
installs, updates and removes nothing). Controller screens are drawn with a pretend Xbox pad (`FakePads` in the
harness), so no pad needs to be plugged in.

Worth checking each change at `1440x900`, `1280x720` (a 1080p screen at 150 %) and `1000x620` (the smallest window),
and with a light theme. `--write-check` changes a few settings the way the page does: run it on a copy and `git diff`
the copy to see exactly what was written.

`--play-check` presses the Play page's buttons (Vanilla, a preset, the plugin question, HDR's install and start, Host,
Join, a game that stops at once, a crash, the Yuzu room) and prints what the tools and the game were given. It starts
the game, so it refuses a folder whose `tools\os_mods.py` is not a stand-in: make a copy with a stand-in `os_mods.py`
(it records its arguments in `build\fake_tools.txt`) and a stand-in `build\ssbu.exe` (records its arguments and
`SSBU_*` variables in `build\fake_game_runs.txt`, prints `[gfx] window ready`, exits with `build\fake_exit.txt`'s code).

`--ranked-plan` prints Ranked's buttons for every error SSBU Arena can answer with (`ArenaCodes`): which fix each
one offers. No SSBU Arena is needed. Test runs never send setup error reports (`OPENSMASH_SETUP_REPORTS=0`).

`--online-check` reads Settings > Online's card on the copy (an HDR queue code left as a Friends code, then Back to
Public; HDR mode's queue line with its `dump\hdr\queue.json` mark), prints the Play page's online lines, and switches
Advanced's Rollback netcode and Room browser rows off and on again. Run it on a copy: it writes `online_server.txt`.
It asks the official lobby how busy it is, as the launchers do.

`--mods-check` uses the Mods page's switches, color picks, delete, add a folder, Check mods, preset editing, Plugins,
Presets, Share and Browse's messages on the copy, and prints each `os_mods.py` call. It deletes mods, so it refuses a
folder whose `tools\os_mods.py` is not the Mods stand-in (it says "Mods page checks"; it records its calls in
`build\fake_tools.txt` and takes the mods' details from `build\fake_mods.json`). Browse's web view is not made in
the harness (`OPENSMASH_WEBVIEW=0`); the page's messages are sent to its view model instead, and it checks the page
has its fonts and theme and that a theme chosen while it is open is sent to it. To look at the page itself, open
`Assets/BrowseMods.html` in a browser (it reads GameBanana as it does in the launcher; its messages go to the console).
`--mods-perf` (on a copy with the stand-in and many mods) times page switches with the Mods page read, and fails when
the list makes all its rows rather than those in view.

## Play

`Services/PlayService.cs` starts the game the way the Windows launcher does: HDR's workspace entered or left, the
Modded preset switched on (`os_mods.py switch`), plugins that need building asked about, `os_mods.py vanilla` or
`apply`, `online_files.py`, the account's lobby ticket (`Services/AccountLink.cs`, the shared `config\session.dat`),
then `build\ssbu.exe` through `GameLaunch` (linked from OpenSmash.Avalonia) with its output in `build\play.log`. The
launcher minimizes when the game's window opens and comes back when it ends; a game that stopped at its start or
crashed is said, and the crash and performance reports go out after it (signed in, and on in the settings).
`ViewModels/PlayViewModel.cs` has the modes, the Private room panel (Host / Join by code, with the router and host
checks) and the Yuzu room panel (Settings > Online's Yuzu room: `tools\yuzu_client.ps1` connects and starts the game).
The page opens on the mode played last (`build\launch_mode.txt`, the other launchers' file). Play while the game runs
brings its window forward. Report a problem (bottom strip) shows `build\play.log` in its folder and opens the bug form.
A game that stops as it starts, or that was not rebuilt after an update (`StaleGame`), sends a setup error report
when the player has them on (`Services/SetupReports.cs`, as the Windows launcher: the update's and the rebuild's
failures, and this launcher's own crashes in `build\launcher_crash.log`, are reported the same way).
Ranked is SSBU Arena's `--play` (`ArenaHandoff.PlayAsync`), after HDR's workspace is left. Its buttons follow SSBU
Arena's state (`PlayViewModel.Plan`): a fix of its own for each error it offers one for (Repair, Install codecs,
Rebuild, Link again, Check game files, Choose a folder, Try again, Play with the original menu), with Send logs,
Details and Cancel as links; at its right is the ranked
leaderboard (`ViewModels/LeaderboardViewModel.cs`: the accounts service's public `ranked_board`, top 10 for every region
or one, the player's own row marked or pinned under them, Full leaderboard opens ssbuarena.com's). Under its buttons a
line says the player's mods stay off (`PlayViewModel.ModsNote`): SSBU Arena plays OpenSmash's unmodded game files and
refuses modded ones (`docs/ARENA.md`, exit 11). The reference's "Incompatible mods are skipped for Ranked" is not used
because no mods load for Ranked at all, so nothing is filtered. Vanilla's and HDR's descriptions already say what
happens to the mods, so they have no such line.

### The Play page's look

The look follows `docs/launcher-refresh/Ranked.png` and `Play-First.md`. Each mode has its own color
(`PlayModeViewModel.Accent`: Ranked red-orange, Vanilla gold, Modded blue, HDR green). On this page it takes the place
of the theme's accent: `PlayView.SetAccent` puts the `Accent*` colors and brushes in the view's resources. It fades
between modes, and on light themes it is darkened. The nav and the other pages keep the theme's accent. The mode tabs
and the Play buttons are slanted (`Button.slant`, `ListBox.modes`), and the title is slanted too
(`TextBlock.display.hero.slant`), with a hard shadow under it in the mode's color (a `DropShadowEffect` without blur).
The mode tabs' list has a little padding: a skewed tab's corners reach past its own box, and the list would cut them
off.

The icons of the modes, of the top bar's pages and of the Play button are solid ones (`Icon.Filled`; `Icons.TrophySolid`,
`GamepadSolid`, `MailSolid`, and the closed line shapes filled: `Puzzle`, `Zap`, `Play`, `Gear`). The pages' icons
(`Icons.ForPage`) are left out when the top bar is narrower than 1180. Everything else keeps its line icons.

Behind the words is a stage (`Controls/FighterStage.cs`), run like a fighting game's attract mode. One fighter at a
time holds it: a silhouette in the mode's color with a thin light rim (the lighter of the theme's text and background),
its glow breathing, sparks rising and the camera slowly pushing in. Behind it:

- its after-images: its outline, peeling off back along the slant and fading, in the theme's own accent (`Second`,
  which `PlayView.axaml.cs` takes from the app's `AccentColor`, since this page's `Accent*` are the mode's). The floor's
  line, a stripe of the name plate and a share of the sparks and streaks take the theme's accent too: the mode's color
  and the theme's together;
- its name as a wall: rows of it, huge, running along the page's slant, each row the other way from the one above,
  one in outline and the next a faint fill, so it reads wherever the fighter does not cover it. It is gone behind the
  hero's words;
- a stage from the game (`FighterArt.Stages`: Final Destination for Ranked, Battlefield for Vanilla, Skyloft for
  Modded, Pokemon Stadium 2 for HDR), faded into the background and tinted the mode's color, with a light pooled on
  the floor, streaks and halftone patches.

In front, by its feet, is its name plate, made as the tabs are: a dark slanted plate edged in the mode's color, a slab
of the color at its head, wiping in after the fighter lands and out before the cut. Every few seconds comes a cut: a
slash of light rips across at the page's slant, the fighter is blasted off along it, a few others from the roster
streak through, and the next one slams in with a white flash, speed lines and a ring along the floor. Changing the
mode cuts at once, to that mode's roster and color; a mode come back to goes on with the fighter after the one it last
showed, not its first again.

The fighter stands in the band the page leaves free: right of the hero's words (`Words`, their right edge) and left of
the leaderboard (`Reserve`), both set by `PlayView.axaml.cs` from where those are. Its size and place come from its
shape, measured once per picture (`FighterStage.Shape`), not from its picture's box, since the game's renders differ a
lot (a small fighter whole, a tall one from the waist up with a sword held far out):

- its size is by the area it covers (`Weight`): each is as much of a figure as the others, and none taller than
  `Tallest` of the page;
- it stands with its body in the middle of the band. The body is the middle 84% of its weight across, so a sword or
  a cape held out does not push it off to one side;
- in a band too narrow for it (Ranked beside the board, in the window's first size) it is as big as keeps its body in
  the band. What is held out beyond may run behind the words, where it is dim so they always read, and a little under
  the board, which is a dark glass over the stage (`GlassBrush`);
- a render that is cut off (at the waist or the knees, as the taller fighters' are; sometimes at a side) fades out
  toward its cut, by how much of it is cut, and stands a little into the floor: no cut shows as a straight edge. One
  cut straight across has no reflection and no ring.

The name plate is set smaller for a long name in a narrow band, and left out only where it would be too small to
read (the smallest window, on Ranked). A change of the band (another mode's words, the board) is glided to. The stage
stops drawing while the game runs, while the window is minimized or hidden, and holds one fighter still when Windows'
animations are off or `OPENSMASH_REDUCED_MOTION=1`.

Who is on the stage (`PlayViewModel.StageKeys`): Ranked shows the player's own ranked fighters and no one else
(SSBU Arena's `RankedRow.Fighters`, the most played first, DLC too). Until SSBU Arena has answered, the ones it gave
last time are used (`build\work\fighter_art\mains.txt`), so the stage does not start with someone else and then
change. With fewer than three, others follow them so there is still a cut to make; with none (not signed in, not
placed yet) Ranked is as the other modes. Those are dealt from one shuffle of `FighterArt.Pool` made when the launcher
starts, each mode its own part of it, so no fighter is on two modes' stages and every start is different. Pyra and
Mythra are one fighter, the two together (`FighterArt.Stands`), however SSBU Arena or the game names them.

The silhouettes come from the player's own game, never from this repository or the web. `Services/FighterArt.cs`
asks `tools\arc.py get` for each fighter's `chara_3_<name>_00.bntx`, in `ui/replace/chara/chara_3/` and, for the DLC
fighters, `ui/replace_patch/chara/chara_3/` (every updated game has those, whether the DLC is owned or not; Pyra and
Mythra together are `eflame_first`). It is one call, logged to `fighter_art.log`.
It decodes them itself (`Services/Bntx.cs`: Tegra swizzle and BC7), keeps only their shape (white, alpha from the
render's alpha), crops them, shrinks them to at most 640 pixels high with an area filter (smooth edges when drawn
smaller) and saves them as PNGs in `build\work\fighter_art\<data.arc version>-m3\` (the `data.arc` line of
`version.txt`, so a game update makes them again; the folders of earlier versions are removed). The stages' backdrops
come the same way from `ui/replace/stage/stage_2/stage_2_<name>.bntx`, kept as their light only (`stage.<name>.png`).
A fighter that is in neither place gets a `<name>.none` mark and is not asked for again. The modes other than Ranked
pick from `FighterArt.Pool` (61 fighters, the DLC's among them). The first time, this takes some ten seconds. Until it
is done, or with no tools, no game or `OPENSMASH_FIGHTER_ART=0` (only what is already made is used), the stage draws
three drawn stand-in figures.
The harness uses only what is already made (`OPENSMASH_FIGHTER_ART=0`) and holds the stage still; `--stage-frames`
(with `--play-only`) runs it on its own clock instead and saves a frame each 0.1 s for 12 s (`play-motion-NNN.png`: a
landing, a cut, and a change to Ranked at 9 s), and `--stage-lineup N` saves Ranked's and Vanilla's next N fighters at
rest (`play-lineup-<mode>-NN.png`: how each one's size and place come out; worth a look at `--size 1366x768`, a
window a little smaller than the one it opens with, where Ranked's band beside the board is narrow). `--make-fighter-art`
(`<game folder> <out> --make-fighter-art`) makes them for a folder and says which are missing. Copy
`build\work\fighter_art` into the harness's copy to draw the real silhouettes.

## At the start

A few seconds after it opens, the launcher looks for an OpenSmash update (a dot on Settings and on its Update tab when
there is one) and prepares the shaders in the background when they are not done (`OPENSMASH_SHADERS_AUTO=0`: not by
itself), as the Windows launcher does.

## Online

One name a code: the **Friends code** (Settings > Online: only players with the same code meet you), the **Room code**
(Play > Private room), and **HDR's queue** (hdr1 NA, hdr2 EU, hdr3 SA), said only on the Play page's HDR mode.
`Services/OnlineStatus.cs` reads where the game plays the way the game does (`online_server.txt`), with HDR mode's
queue line told apart from the player's choice (`dump\hdr\queue.json`, `tools/hdr_queue.py`): while it is there,
Settings shows and changes the line from before HDR (it does not call this out: which mode the next Play is, it cannot know). A leftover hdr code with no mark gets one quiet line with Back to Public. It also asks how busy the official servers are (the region's
players from the accounts service every 5 minutes, open rooms from the lobby's `/status.json` every minute, the
player's ranked row when signed in), only while Settings > Online or Play is shown. Settings > Online's card
(`ViewModels/OnlineSummaryViewModel.cs`) says the mode in plain words and how matches connect; Play says where each
start plays: on the official servers, with the server picker (Auto or a region, each with its ping and bars:
`ServerRegion.MeasureAll`, again when the list opens after a minute; Auto writes `auto`, which Settings' region row
cannot); elsewhere with a Change link to Settings > Online. The netcode rows the game's menu has are on Advanced > Online: Rollback netcode
(`online_rollback.txt`) and Room browser and matchmaking (netplay version 3, `online_protocol.txt`). Input delay is
automatic and is not a row.

## Mods

The Mods page (`ViewModels/ModsViewModel.cs`) is a front end to `tools/os_mods.py` (`Services/ModsService.cs`): one
call at a time, each a job card. It shows the last `build\work\modstatus.json` at once and reads `status` again
behind it. Tabs:

- **Installed** (`MyModsViewModel`): a row per mod, or per download for a mod in parts (a chevron shows the parts),
  or one row with a color list for a costume pack. The row's state says what matters online ("Offline only",
  "Everyone online needs it"). Search, All/On/Off/Warnings, the `…` menu (add a folder, Check mods, share codes and
  lists), mods new in `mods\`, and plugins to build. The Preset list makes the switches edit a launch preset
  (`config\launch_presets.json`) instead of turning mods on and off.
  A friend's list (`ShareModsViewModel`, `tools/mods.py` `import_list`) makes the mods match the sharer's: a pack is
  one download for its parts, each part gets its own switch, a part the sharer took out is left out, and a listed
  mod here in another version is swapped for the list's (said before the download, with the parts turned off).
  Check mods' updates are one per downloaded file and replace the old version (`install … --replace <file>`), not a
  second copy beside it; installing a file that is already here replaces it too.
- **Plugins** (`PluginsViewModel`): `status`'s plugins, download, rebuild, add `.nro` files by hand.
- **Presets** (`PresetsViewModel`): rename, the default (star), code patches, choose its mods, delete.
- **Browse mods** (`BrowseModsViewModel`): GameBanana in a web view (`Avalonia.Controls.WebView`, WebView2), with
  Launcher2's own page, `Assets/BrowseMods.html`: the release launcher's `MarketplaceHtml.html` (which the other
  launchers keep) in this launcher's look, with the same messages to the view model. Category pills, a search ("/"
  goes to it), a sort menu, and the list goes on as it is scrolled (24 at a time, with the total). A card's Install
  takes the mod's one file; a moveset, or a mod with more than one file, opens its page to choose. A mod's page: its
  pictures, likes, views and downloads, Install (the newest file) or Remove, a description that opens with
  "Show more", Ultimate Moveset Compatibility's facts and requirements for a moveset (with Get for each), and every
  file. The page takes the theme's colors (`ThemeService.Applied` sends a new theme to an open page) and only says
  what the launcher's job cards do not: errors, and a result with no job behind it. Ids are numbers only; plugins
  only from the pinned GitHub list.

While a change runs, Play waits (`PlayService.ModsBusy`). Play's Modded mode links here ("Manage mods and presets").

Kept quick for long lists: a spinner until the first `status` of the session answers; the rows are made only while
in view (`VirtualizingStackPanel`: the list's own template passes `ItemsPanel` to its `ItemsPresenter`, or every row is
made); showing the page again makes the list again only when the mods or the presets changed; a group's "N parts" button puts its parts in or takes them out without making the
list again; pictures are decoded off the window's thread; a `status` that answers what the last one did changes nothing.
Scrolling the list down folds the page's title and notes away (`ModsViewModel.IsCompact`).

Pictures: a preview in the mod's folder (`status`'s `thumb`), else its GameBanana picture (mods.json `image`, kept
by every GameBanana install), downloaded once by `Services/ModArt.cs` into `build\work\modthumbs\gb-*` (only from
`images.gamebanana.com`; `OPENSMASH_MOD_ART=0` turns the downloads off, as the harness does). New mods: a folder that
is in neither `build\work\known_mods.txt` nor the mods.json the launcher started with, as the release launcher counts them.

## Not built yet

- News.
- Ranked's replays and name tags: SSBU Arena's window still has them.
- Shipping as OpenSmash.exe, first run, the account card, Discord, controller navigation.

ROADMAP.md has the plan and order for all of these.
