# Launcher2 roadmap

Where Launcher2 stands, and what is left before it can be the only OpenSmash launcher (the one shipped as
`OpenSmash.exe`, with SSBU Arena's window no longer needed). README.md covers what is built and how it is tested;
this file covers what is not built yet, in the order we plan to build it.

## Where it stands (feat/launcher-v2)

Built and checked on a sandbox copy with `tests/launcher2_screens`:

- **Settings:** every SettingCatalog row, SSBU Arena's settings, in six tabs (General, Graphics, Audio, Controls,
  Online, Advanced), controller panels (pads, remap, sticks), and Online (where you play, its numbers, rollback and
  the room browser protocol). The theme is a palette in the top bar.
- **Manage install:** Update, Game files, Storage, SSBU Arena.
- **Play:** Ranked, Vanilla, Modded (presets) and HDR. Also private rooms, the Yuzu room, sign-in, Ranked's
  leaderboard and its fixes, the last mode, Back to the game, Report a problem, setup reports, the update check
  and shaders at start, the online numbers in the bottom strip, and the server picker (Auto or a region, with pings).
- **Mods:** Installed (switches, groups, costume colors, presets edited from the list, Check mods, share codes
  and lists, new mods), Plugins, Presets, and Browse mods (GameBanana in a web view).

Not built yet: shipping as `OpenSmash.exe` (it runs beside the release launcher today), first run, the account
card, Discord, controller navigation, Ranked's replays and name tags, and **News**.

## Suggested order

| # | Milestone | Why this order |
|---|-----------|----------------|
| 1 | ~~**Mods page**~~ | Done (see below for what it covers). |
| 2 | **News page** | Small, and the nav already has the tab. It also feeds the game's start popup (`build\work\news`). |
| 3 | **Ship as OpenSmash.exe** | Releases build Launcher2 instead of OpenSmash.Launcher, and it updates itself. Needs 1 and 2, or players lose features. |
| 4 | **First run / install** | A new player has no `OpenSmash.exe` to start from until this exists. Same release as 3. |
| 5 | **Account card, Discord, replays and name tags** | Retires SSBU Arena's window for Ranked. |
| 6 | **Controller navigation** | Couch use (pick a mode and press Play with a pad). Can come any time after 1. |

Steps 3 and 4 must land together: once releases ship Launcher2, it is the only launcher a player has.

---

## 1. Mods page (done)

Built as planned below, with option A for Browse. Kept here as the record of what it covers. Still to try: Browse's
web view on Linux and macOS (WebKit), and on a machine without the WebView2 runtime.

### What the page does

The page is a front end to `tools/os_mods.py`; it doesn't reimplement the mod manager. The header of
`tools/os_mods.py` lists every command. `status` prints one JSON object; the other commands print `LOG ...` lines
and end with a `RESULT {...}` line.

| Feature | os_mods.py | Notes |
|---|---|---|
| List mods: thumbnail, title, on/off, files, online-safe | `status` (`mods[]`) | Fields per mod include `name`, `title`, `enabled`, `files`, `thumb`, `online`, `group`, `group_title`, `group_thumb`. |
| Groups and variants (one pick per group) | `status` (`group`) | Show a group as one card with a variant picker, as the Avalonia launcher does. |
| Turn on/off | `enable` / `disable <folder>...` | `:code_patches` is ARCropolis' code patches: a switch row only, never removed. |
| Remove | `remove <folder>`, `remove-id <gb id>` | Confirm first. |
| Add a folder / Open the mods folder | (none: a file copy into `mods\`, then `status`) | Pickers.FolderAsync, Tools.Open. |
| Plugins: list, fetch, build, custom `.nro` | `status` (`plugins[]`, `needs_build`, `needs_refresh`), `fetch`, `build`, `refresh` | `build` is Windows-only today (it calls `Get-CimInstance`). Play already runs the build when it is needed. |
| Check mods | `conflicts`, `updates` | Two buttons, or one check that runs both. |
| Share | `export-code`, `export-list <file>`, `plan-list`, `import-list <file>` | Import shows `plan-list`'s result first (install / already / missing), then asks. |
| Presets (Play's Modded mode) | `OpenSmash.Core/LaunchPresets.cs` | Editor: name, which mods, apply. Old launcher's version: `LauncherForm.PresetEditor.cs`. |
| New mods found since last time | `OpenSmash.Avalonia/Core/ModChanges.cs` | Link that file into Launcher2 rather than copy it. A dot on the Mods tab, like Update's dot. |
| GameBanana browser | `install <gb id> [file id]` | See below. |

### GameBanana browser

The release launcher shows GameBanana inside a WebView. The page source is `MarketplaceHtml`:
`OpenSmash.Launcher/LauncherForm.cs` builds it, and the Avalonia port is `OpenSmash.Avalonia/Visuals/Marketplace.cs`
with `MarketplaceBridge.cs`. Launcher2 options:

- **A: Avalonia.Controls.WebView** (WebView2 on Windows, WebKit elsewhere). Reuses MarketplaceHtml and its install
  messages as they are. Preferred, if the package works with Avalonia 12.1. (Done; the page is now Launcher2's own
  copy, `Assets/BrowseMods.html`, restyled to the launcher with the same messages.)
- **B: native list from GameBanana's API.** It matches the rest of the launcher better, but means rewriting search,
  categories and file picking.

Start with A behind its own tab ("Browse"). The installed list ("My mods") comes first and must not wait on it.

### Gotchas

- **`status` is slow** (thumbnails, groups, the compiler check). Show the last result from
  `build\work\modstatus.json` straight away, refresh it in the background, then write it back.
- **Results from old calls:** quick switches can start several `status` runs. Number each run and drop any result
  that isn't the newest.
- **Python must be there** before the first call. See *Python at start* below.
- The strip's "N mods on" and Play's preset text should update from the same `status` result.

---

## 2. News page

- **Source:** `OpenSmash.Core/Notices.cs`. Notices come from `notices/launcher.json` on main, fetched once per
  start. They are text, a picture and one button, with links limited to an allow-list. `OPENSMASH_NOTICES_URL`
  points it at a test file.
- **Page:** cards in the file's order (newest first). The button opens a launcher page (`Notices.Pages`, today only
  `ranked`) or the link.
- **Unread dot** on the News tab until opened: `Notices.MarkRead` and `config\news_read.txt`. Reuse the
  nav dot added for Update.
- **The game's news popup:** `OpenSmash.Core/NewsExport.cs` writes `build\work\news\news.txt` and a card picture per
  post. The game shows these at its main menu. The release launcher draws the cards in WinForms
  (`LauncherForm.Notices.cs` NewsCard). Launcher2 must draw the same card with Avalonia and save it to an image file
  (RenderTargetBitmap). Until it does, the game shows no news when started from Launcher2.
- **The game asks for a page:** the game's news button can ask the launcher to open `ranked`. Hook this up to the
  Play page's Ranked mode.

---

## 3. Ship as OpenSmash.exe

Today releases build `OpenSmash.Launcher` and Launcher2 runs beside it from its own folder. To swap them:

- **Build:** set `AssemblyName` to `OpenSmash`, `PublishSingleFile`, `SelfContained`, `RuntimeIdentifier` win-x64
  (later linux-x64 and osx). Places that build the launcher today:
  - `.github/workflows/release.yml` (the "Build OpenSmash.exe" step, `dotnet publish OpenSmash.Launcher/...`)
  - `tools/build_launcher.ps1` (`$Project`)
  - `tools/release/make_release.py`
- **Version:** done. Release builds pass `-p:Version`, and a local build is `0.0.0-dev`, so it never hides an
  update. Once Launcher2 is `OpenSmash.exe`, `Updater.Current` is the install's version, so StaleGame's
  launcher/sources check works again (it skips local builds today). After that, `InstallVersion` can go.
- **Self-update:** `OpenSmash.Core/Updater.cs` (`ReplaceLauncherAsync`) replaces the exe and restarts. Today
  Launcher2 passes `OPENSMASH_LAUNCHER_REBUILDS=1` so the update leaves OpenSmash.exe alone; drop that.
  Also needed: the forced-update screen (`LauncherForm.ForcedUpdate.cs`) for a release that says the old launcher
  can't play online.
- **One copy at a time:** the `Global\OpenSmashLauncher` mutex, and a second start brings the first window forward
  (`OpenSmash.Launcher/Program.cs`).
- **`--play`:** the desktop shortcut starts the game without the window (`ProjectSetup.cs` makes the shortcut).
- **Hide while playing:** optional, as the release launcher does. Leave the window as is, but stop the polling
  loops (online numbers, leaderboard) while the game runs.
- **Linux/macOS:** the Avalonia launcher's start-up path and `install.sh`. Launcher2 already runs there, but release
  packaging doesn't exist yet.

## 4. First run / install

- A player who has only `OpenSmash.exe`: pick a folder and a game dump, then install. The release launcher has
  `FirstRunForm.cs` and `InstallerForm.cs`, and the Avalonia launcher has `Bootstrap.cs` and `Core/ProjectBootstrap.cs`.
  Both run `tools/install_opensmash.ps1` (Windows) or `install.sh`.
- One page with the steps (folder, dump, keys, download, build) and the install's own progress, using the same
  Jobs panel as Update and Game files.
- **Python at start:** `OpenSmash.Avalonia/PythonPreparation.cs` checks Python and its packages before any tool
  runs. Launcher2 assumes they're there today.

## 5. Ranked without SSBU Arena's window

- **Account card / profile:** name and tag, rank, tier, record, and per-fighter mastery
  (`OpenSmash.Core/Mastery.cs`). Also showing yourself on the lobby board (`LobbyBoard.SetShownAsync`), and crash
  attribution (`CrashBlame.cs`). Old launcher's version: `LauncherForm.Account.cs`. Avalonia's: `MainWindow.Account.cs`.
- **Replays and name tags:** these are still SSBU Arena pages. `ArenaHandoff.OpenPageAsync(page, account)` already
  opens them; next we add links to them from the account card. Rebuilding them in Launcher2 can wait.
- **Discord presence:** `DiscordPresence.cs` (both older launchers) with `build\discord_partner_sdk.dll` and
  `config\discord.txt`. Stop it before the game starts, as they do, so the game's own presence takes over.

## 6. Controller navigation

- Read pads with SDL, as `PadProbe.cs` does. Map D-pad/stick to focus moves, A to press, B to Back/Escape, and the
  shoulder buttons to switch tabs.
- Release SDL whenever the window isn't in front, so the game gets the pad.
- Show button hints in the bottom strip, per page ("A Play · B Back · LB/RB Mode").
- Focus styles: every button and row needs a visible focus ring. Check them with a pad, not only Tab.

---

## How each piece is checked

As so far: a `--<name>-check` in `tests/launcher2_screens` against a sandbox copy (never a real install), with
screenshots at 1440x900 and 1000x620, and `OPENSMASH_SETUP_REPORTS=0`. The Mods page has `--mods-check`, with a
stand-in `os_mods.py` that records its calls, as `--play-check` does.
