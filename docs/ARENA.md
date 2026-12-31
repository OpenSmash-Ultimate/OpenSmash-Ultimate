# SSBU Arena hand-off contract (for the OpenSmash Ultimate launcher)

Status: protocol version **2** (draft for review). Version 1 was released in SSBU Arena **0.2.80** (03/12/2026); version 2
comes with SSBU Arena **0.2.81** or later. Everything of version 1 keeps working unchanged: version 2 only adds commands,
fields and exit codes.
The examples marked "real output" come from test runs of the protocol-2 branch on 03/12/2026, still numbered 0.2.80
(paths shortened to `D:\Games\...`).

Official ranked runs on SSBU Arena's engine. OpenSmash Ultimate's launcher installs SSBU Arena from the OpenSmash install
(sharing its 13.0.5 game data, no second 17 GB copy), plays it, and (version 2) shows and changes its settings, repairs it and
removes it, without SSBU Arena's own window. Both programs use the same accounts. This document is everything the OpenSmash
side needs: what to download, how to check it, how to run it, what it prints, what the exit codes mean and what to show.

Windows only (SSBU Arena's launcher is a .NET Framework 4.8 program, present on every Windows 10 / 11).

---

## 1. Download `SSBU-Arena.exe`

1. Read the latest release of `ssbuarena/ssbu-arena`:
   `GET https://api.github.com/repos/ssbuarena/ssbu-arena/releases/latest` (header `Accept: application/vnd.github+json`).
   When the API does not answer (its limit is 60 requests an hour per address, easily reached at a tournament), use
   `https://github.com/ssbuarena/ssbu-arena/releases/latest`: it redirects to `.../releases/tag/<tag>`, and every asset is
   then at `https://github.com/ssbuarena/ssbu-arena/releases/download/<tag>/<asset name>`. SSBU Arena's own launcher does
   exactly this.
2. The release's assets:

   | asset | what |
   |---|---|
   | `SSBU-Arena.exe` | the launcher: the only file to download and run |
   | `SHA256SUMS` | `<sha256>  <file name>` lines (the `sha256sum` format) for the three other assets |
   | `arena-release.json` | `{"version", "commit", "launcher": {"file", "sha256"}, "runtime": {"file", "sha256"}, "protocol", "min_protocol", "required"}` |
   | `ssbu-runtime-<commit>.zip` | the prebuilt runtime; SSBU Arena downloads and checks it itself, do not fetch it |

   (v2) `arena-release.json` of a release made with protocol 2 or later also has:
   - `"protocol"`: the hand-off protocol of that release's `SSBU-Arena.exe` (2);
   - `"min_protocol"`: the oldest protocol it still answers (1: every v1 command keeps working);
   - `"required"`: `true` when the update must be installed before SSBU Arena is played from OpenSmash (a protocol change,
     or a fix the ranked server will ask for), `false` when it is only offered.
   A release without these keys is protocol 1 and not required.
3. Download `SHA256SUMS` and `SSBU-Arena.exe` to a temporary name, compute the SHA-256 of the exe and compare it with the
   `SSBU-Arena.exe` line of `SHA256SUMS` (case-insensitive hex). Only on a match rename it to `SSBU-Arena.exe` and run it.
   Never run a file that did not match; delete it and say "download damaged, try again".
   - Releases made before `SHA256SUMS` existed: use `launcher.sha256` of `arena-release.json` instead (the same value SSBU
     Arena's own self-update checks). GitHub's API also gives each asset a `digest` (`sha256:<hex>`); it may be used as a
     third, equal check, not as the only one.
4. Where to put it: anywhere you can write (your own cache folder is fine). `--setup-from-opensmash` copies itself into the
   install folder it chooses and runs from there; from then on use the copy (`<install folder>\SSBU-Arena.exe`).

## 2. Find an existing SSBU Arena install

- `%LOCALAPPDATA%\SSBU Arena\install_path.txt`: one line, UTF-8, the folder holding `SSBU-Arena.exe`. SSBU Arena's
  launcher writes it at every start and the hand-off setup writes it when it finishes. A missing file, an empty line or a
  folder without `SSBU-Arena.exe` = not installed.
- Then run `"<folder>\SSBU-Arena.exe" --os-status` (no window, about a second) and read its one JSON line (see 3.3).
  `ready` = the game is built and can be played. Exit code 0 when installed (ready or not), 40 when not installed.
  `--os-status` came with 0.2.80; an older exe answers it with its normal window, so check `version` first: the file version
  of `SSBU-Arena.exe` (Windows file properties, `FileVersionInfo`) is the release version (`0.2.80.0` for 0.2.80).
- **Which protocol the installed exe speaks**: `"protocol"` of `--os-status` (missing = 1). Use a v2 command only when it
  is 2 or more, and the command is in `"commands"`.
- An update is available when the latest release's `version` (from `arena-release.json`) is higher than the installed one.

## 3. Commands

All commands: no window unless stated, one JSON object per line on standard output, exit code as in section 5. Put every
argument in its own quotes (paths have spaces). Only one command per run.

| command | protocol | window | section |
|---|---|---|---|
| `--setup-from-opensmash "<folder>" [options]` | 1 | no | 3.1 |
| `--play-ranked [--ticket-stdin]` | 1 | SSBU Arena's launcher | 3.2 |
| `--os-status` | 1 (v2 adds fields) | no | 3.3 |
| `--settings-get` | 2 | no | 3.4 |
| `--settings-set` (JSON on standard input) | 2 | no | 3.5 |
| `--play [--ticket-stdin] [--offline] [--allow-original-menu]` | 2 | no (only the game's) | 3.6 |
| `--action <name> [--full]` | 2 | no | 3.7 |
| `--page <page> --opensmash [--ticket-stdin]` | 2 | one page of SSBU Arena's window | 3.8 |
| `--uninstall [--keep-saves] [--dry-run]` | 2 | no | 3.9 |

Every command also takes `--status-file "<file>"`: the last JSON line is also written to that file (written whole, then
renamed over the old one: never half-written).

### 3.1 `--setup-from-opensmash "<OpenSmash folder>" [options]`

Installs SSBU Arena, or resumes / updates / repairs an existing install. Safe to run again at any time: finished steps are
skipped, an install already built only updates what changed.

| option | meaning |
|---|---|
| `--no-ui` (or `--quiet`) | never a message box, also on errors. **Always pass it** from the launcher. Without it a failure is also shown in a message box (for someone running it by hand). |
| `--status-file "<file>"` | also write the last JSON line to this file. Use it if you cannot keep the pipe. |
| `--install-dir "<folder>"` | where to install (only for a new install; an existing install is updated where it is). Default: see 4. |
| `--jobs <1-64>` | compiler processes (default: from the PC's RAM and threads). |
| `--priority low\|idle\|normal` | default `low` (below normal: the player can keep playing OpenSmash during the build). |
| `--cleanup A\|none` | default `A`: the generated C (about 3.8 GB, written compressed) is removed after each build, the compiled objects are kept (stored compressed) so updates stay incremental. `none` keeps everything. |
| `--shortcuts` | also make SSBU Arena's desktop / Start menu shortcuts (default: none). |
| `--dry-run` | for testing: everything up to the build, which then only says what it would do. |

What it does: checks the OpenSmash folder and its game data (it reads it in place, it never writes in the OpenSmash folder),
chooses the install folder, checks free space, downloads SSBU Arena's sources and prebuilt runtime from the same GitHub
release (SHA-256 checked), prepares its private Python and compilers, then translates and compiles the game's code **on this
PC** at low priority. Game code is never downloaded: it is built from the player's own game files. Typical times on a
6-core PC: about 20 minutes the first time (measured 19.5 min on a 6-core / 12-thread PC, 03/12/2026; slower PCs take
longer, up to an hour or more on 4 threads), about a minute when nothing changed.

### 3.2 `--play-ranked [--ticket-stdin]`

Opens SSBU Arena's launcher, which presses PLAY by itself once it is ready (its own update check, file checks and shader
preparation come first; a dialog that needs the player stops it until answered). The game opens on SSBU Arena's menu; the
**Ranked** tile there is online ranked matchmaking (one press). Online needs the account: see 6.

The process is SSBU Arena's launcher itself: it stays running (in the notification area) while the game runs, because it
renews the online pass and sends crash reports. If SSBU Arena's launcher was already open, the new process asks that one to
play and exits at once (`"state":"forwarded"`).

With protocol 2, prefer `--play` (3.6): no window, every problem as an exit code instead of a dialog. `--play-ranked` stays
for SSBU Arena 0.2.80 (protocol 1).

JSON lines (only if you keep standard output):

```json
{"v":1,"ev":"play","state":"launcher","handoff":"pipe","version":"0.2.80"}
{"v":1,"ev":"play","state":"sign_in"}                 (no session and no pass: SSBU Arena's sign-in is shown)
{"v":1,"ev":"play","state":"launching"}
{"v":1,"ev":"play","state":"game_started","online":true}
{"v":1,"ev":"play","state":"game_exited","exit_code":0}
{"v":1,"ev":"play","state":"gave_up"}                 (not ready within 15 minutes; the launcher stays open)
{"v":1,"ev":"error","ok":false,"code":40,"error":"not_installed","msg":"..."}
```

### 3.3 `--os-status`

One line; still `"v":1` (a v1 reader keeps working), with the v2 fields added. Real output of a test install (path
shortened):

```json
{"v":1,"ev":"status","installed":true,"ready":true,"version":"0.2.81","commit":"<40 hex>","install_dir":"D:\\Games\\SSBU Arena",
 "build_dir":"D:\\Games\\SSBU Arena\\build","exe":"D:\\Games\\SSBU Arena\\SSBU-Arena.exe","game_version":"13.0.5",
 "shared_from":"D:\\Games\\OpenSmash Ultimate","cleanup":"A","update_pending":false,
 "protocol":2,"min_protocol":1,"commands":["setup-from-opensmash","os-status","play-ranked","play","settings-get","settings-set","action","page","uninstall"],
 "game_running":false,"launcher_open":false,"setup_running":false,"play_running":false,"settings_rev":"879a26338f53932b"}
```

| field (v2) | meaning |
|---|---|
| `protocol`, `min_protocol` | the protocol this exe speaks, and the oldest one it still answers |
| `commands` | the commands this exe has (`page` = `--page ... --opensmash`) |
| `game_running` | SSBU Arena's game **of this install** is running |
| `launcher_open` | SSBU Arena's own window (its launcher, or a `--page`) is open: `--settings-set` would be refused (busy) |
| `setup_running` | an SSBU Arena setup (`--setup-from-opensmash`, or a repair from 3.7) is running on this PC |
| `play_running` | a `--play` is running on this PC |
| `settings_rev` | changes whenever SSBU Arena's settings files change (by `--settings-set`, its window or the game's F1 menu): read `--settings-get` again only when it changed |
| `shaders_state` | the shaders of the game, looked at without starting it: `ready`; `needed` (a first start, an update, a new graphics card or driver, a macOS update, a deleted cache, another list): run `--action prepare-shaders`, then offer Play; `failed` (that failed twice, as this computer is now): Play, and say so; `not_supported`: the game makes them while it is played. Not there (an older SSBU Arena): as before, `--play` prepares them |

### 3.4 `--settings-get` (v2)

`rooms_relay` ("Always use the relay") may carry `"asked": false`: SSBU Arena's rooms can connect two players directly, the other player can then
see the player's IP address, and this player was not told yet. Until the answer is written with `--settings-set` (`true` or `false`, also when it
is the value there already) SSBU Arena relays everything. The launcher says it once, for both games, before the first online start of either
(`MainWindow.Play.cs` `RoomsAnswered`) and hands the answer over with the other shared rows (`ArenaShared`); offline starts do not ask.

One line: every SSBU Arena setting OpenSmash can show, grouped, with its current value. **OpenSmash draws the rows from this
list** (labels, help, choices, ranges come from SSBU Arena): a setting SSBU Arena adds later shows up in OpenSmash without an
OpenSmash release. Real output of a test install, shortened (`...` = more of the same):

```json
{"v":2,"ev":"settings","ok":true,"version":"0.2.81","install_dir":"D:\\Games\\SSBU Arena","rev":"879a26338f53932b","game_running":false,"launcher_open":false,
 "groups":[
  {"id":"online","title":"Online","items":[
    {"id":"input_delay","label":"Input delay","type":"choice","value":"auto","choices":[["auto","Auto (from the ping, the same for both players)"],["1","1 frame"],["2","2 frames"],["3","3 frames"],["4","4 frames"],["5","5 frames"]],"help":"How many frames your own inputs wait in online rollback matches. ...","applies":"next_start","shared_with_opensmash":null},
    {"id":"region","label":"Server region","type":"choice","value":"auto","choices":[["auto","Auto (closest server)"],["eu","Europe"],["na-east","NA East"],["sa","South America"]],"help":"...","applies":"next_start","shared_with_opensmash":"region"},
    {"id":"ping","label":"Show ping on screen","type":"bool","value":true,"help":"...","applies":"next_start","shared_with_opensmash":"ping"},
    {"id":"crash_reports","label":"Send crash reports","type":"bool","value":true,"help":"...","applies":"live","shared_with_opensmash":"crash_reports"}]},
  {"id":"audio","title":"Audio","items":[
    {"id":"volume","label":"Volume","type":"slider","value":80,"min":0,"max":100,"step":1,"unit":"%","help":"...","applies":"next_start","shared_with_opensmash":null}]},
  {"id":"controllers","title":"Controllers","items":[
    {"id":"deadzone","label":"Dead zone","type":"slider","value":10,"min":0,"max":40,"step":1,"unit":"%","help":"...","applies":"live","shared_with_opensmash":null},
    ...
    {"id":"controls","label":"Controls and name tags","type":"page","page":"settings:controls","help":"...","applies":null,"shared_with_opensmash":null}]},
  {"id":"saves","title":"Saves","items":[
    {"id":"saves_folder","label":"Saves folder","type":"path","value":"D:\\Games\\SSBU Arena\\build\\saves","help":"...","applies":null,"shared_with_opensmash":null}, ...]},
  {"id":"files","title":"Game files","items":[
    {"id":"repair_files","label":"Check and repair","type":"action","action":"repair-files","help":"...","applies":null,"shared_with_opensmash":null}, ...]},
  ...]}
```

**The schema.** Groups, in order: `online`, `replays`, `video`, `audio`, `controllers`, `saves`, `files`, `more`. Each item:

| key | meaning |
|---|---|
| `id` | the setting's name (for `--settings-set`) |
| `label`, `help` | English texts to show (`help` may be `null`) |
| `type` | `bool` (`value` true/false), `choice` (`value` one of `choices[i][0]`; `choices` = `[value, label]` pairs), `slider` (`value` an integer, `min`, `max`, `step`, `unit`), `path` (read only: show it with an "Open folder" button), `action` (a button that runs `--action <action>`), `page` (a button that opens `--page <page> --opensmash`) |
| `applies` | `next_start`: read by the game when it starts; `live`: the running game reads it again within a second; `null` for path / action / page |
| `shared_with_opensmash` | `region`, `ping` or `crash_reports`: the same setting exists in OpenSmash. Show **one** row for both games and write it to both (OpenSmash's own setting, and `--settings-set` for SSBU Arena). Every other row is SSBU Arena's alone (window, size and volume stay separate: each game's F1 menu writes its own file). |
| `locked` | (only `region`, only when it is fixed) why it is fixed (a server set by hand, or an environment variable): show the value, do not offer to change it (`--settings-set` refuses it with `locked`) |

`window_size` may also hold a size set in the game's own menu that is not in the list: it is then added to `choices` as
`"<size> (set in the game)"`, the current value.

The settings today (SSBU Arena 0.2.81): `input_delay`, `region`, `ping`, `crash_reports`; `record_ranked`, `record_rooms`,
`record_arena`, `record_local`; `window`, `window_size`, `aspect`, `stage_bg`, `shader_load`, `shader_wait`, `fps`; `volume`;
`keyboard`, `deadzone`, `outer_zone`, `trigger_threshold`, `rumble`, `rumble_strength`, `invert_lx`, `invert_ly`,
`invert_rx`, `invert_ry`, `controls` (page); `complete_save`, `saves_folder` (path); the actions `repair_files`,
`repair_code`, `prepare_shaders`, `delete_shaders`, `make_stages`, `install_codecs`; the pages `replays_page`,
`bench_page`, `help_page`. Do not hard-code this list: draw what `--settings-get` returns, and ignore a `type` you do not know.

OpenSmash 0.6.0 does not show `input_delay`: Auto is the only input delay. A fixed value saved before (in SSBU Arena's own
window, or an older OpenSmash) is written back to `auto` with `--settings-set` when OpenSmash reads the settings, and before a
ranked start from OpenSmash (`ArenaShared.Fixed`).

### 3.5 `--settings-set` (v2)

Standard input: one JSON object `{"<id>": <value>, ...}` (only the settings to change), then close standard input. Values
may be given as JSON booleans / numbers / strings (`"3"` and `3` are the same; a bool also takes `"on"` / `"off"`). Answer:
one line.

```
> {"input_delay":3,"ping":false,"deadzone":15,"fps":"maybe"}
{"v":2,"ev":"settings","ok":true,"applied":["input_delay","ping","deadzone"],"changed":["input_delay","ping","deadzone"],"rejected":[{"id":"fps","why":"not_a_bool"}],"applies":"next_start","follow_up":[],"rev":"d793ff3c10eea5da"}
> {"stage_bg":"black"}
{"v":2,"ev":"settings","ok":true,"applied":["stage_bg"],"changed":["stage_bg"],"rejected":[],"applies":"next_start","follow_up":["make-stages"],"rev":"d877357fbd00614c"}
```

| field | meaning |
|---|---|
| `applied` | the ids taken (also when the value was already that one) |
| `changed` | the ids whose value changed (written) |
| `rejected` | `{"id","why"}`: `unknown` (no such id), `not_a_bool`, `not_a_choice`, `not_a_number`, `out_of_range`, `read_only` (path / action / page), `locked` (region fixed), `game_running` (a `next_start` setting while SSBU Arena's game runs: try again after it ends) |
| `applies` | `next_start` when a changed setting is read at the game's next start, else `live` (or `null`: nothing changed) |
| `follow_up` | actions to offer after this change: `make-stages` when a black / custom stage background needs the backgrounds made once |
| `rev` | the new `settings_rev` |

What is written is exactly what SSBU Arena's own window writes for the same change: the same files (`build\config\launcher.ini`,
`graphics.ini`, `controllers.ini`), the same functions. In `graphics.ini` only the keys that changed are written (a choice
made in the game's F1 menu is not put back); every other line stays as it was, byte for byte.

Errors: 2 `bad_arguments` (standard input is not a JSON object), 3 `busy` (SSBU Arena's window is open: it would write its own
settings when it closes; close it first), 40 `not_installed`. A rejected value is not an error: exit 0 with `rejected`.

### 3.6 `--play [--ticket-stdin] [--offline] [--allow-original-menu]` (v2)

**SSBU Arena's PLAY without its window.** The same steps as PLAY in SSBU Arena's launcher (the game files, the Arena menu,
the codecs, the game code, the shader preparation, the online pass), as `progress` lines; then the game starts on SSBU
Arena's menu. The process stays until the game ends: it renews the game's online pass from the pipe, then says how the game
ended and hands over a crash report. A problem that needs the player **never opens a dialog**: the run ends with an `error`
line whose `code` says what is wrong and whose `action` says what fixes it (5.3).

- Online (default) needs a lobby ticket in the pipe (`--ticket-stdin`, see 6) or `SSBU_ARENA_HANDOFF_TICKET`: without one,
  exit 56 `no_pass`. `--offline` plays without the Arena server (local matches, training; no pass needed).
- `--allow-original-menu`: when only the Arena menu is missing, start anyway on Smash's original menu (else exit 53).
- SSBU Arena's own sign-in is not used: the game plays as the ticket's account. SSBU Arena's window cannot open while
  `--play` runs (and `--play` refuses with 3 `busy` while the window is open).
- When a game of this install is already running online (an earlier `--play` that ended early), `--play --ticket-stdin`
  follows it instead (`"adopted":true`): its pass is renewed from the new pipe.

Lines of an offline run on a test install (real output):

```json
{"v":2,"ev":"start","op":"play","arena":"0.2.80","pid":6852}
{"v":2,"ev":"progress","phase":"check","title":"Checking the game files","percent":null,"eta_s":null,"detail":null}
{"v":2,"ev":"progress","phase":"shaders","title":"Preparing the shaders","percent":0,"eta_s":null,"detail":null}
{"v":2,"ev":"progress","phase":"launch","title":"Starting SSBU Arena","percent":null,"eta_s":null,"detail":null}
{"v":2,"ev":"play","state":"game_started","online":false,"pid":2692}
{"v":2,"ev":"play","state":"game_exited","exit_code":1}
{"v":2,"ev":"done","ok":true,"code":0,"result":"played","exit_code":1,"secs":69}
(exit_code 1: the test ended the game with taskkill; a normal close gives 0)
```

Lines of an online run against a local test lobby (real output; the ticket never appears):

```json
{"v":2,"ev":"start","op":"play","arena":"0.2.80","pid":6852}
{"v":2,"ev":"progress","phase":"check","title":"Checking the game files","percent":null,"eta_s":null,"detail":null}
{"v":2,"ev":"progress","phase":"ticket","title":"Getting your online pass","percent":null,"eta_s":null,"detail":null}
{"v":2,"ev":"progress","phase":"launch","title":"Starting SSBU Arena","percent":null,"eta_s":null,"detail":null}
{"v":2,"ev":"play","state":"game_started","online":true,"pid":8472}
{"v":2,"ev":"info","msg":"online pass renewed","renewed":true,"expires":1796296326}
{"v":2,"ev":"play","state":"game_exited","exit_code":1}
{"v":2,"ev":"done","ok":true,"code":0,"result":"played","exit_code":1,"secs":51}
```

| line | meaning |
|---|---|
| `progress` `phase` | `check` (files), `relink` (OpenSmash's game files changed: linked again), `shaders` (the preparation, with `percent` and `eta_s`), `ticket`, `launch` |
| `info` | for a log; `renewed:true` (+`expires`) when a new ticket from the pipe reached the game; `expiring:true` when the game's pass expires within 10 minutes and no newer one came; `account_changed:true` when this install's last online start was another account |
| `play` `game_started` | `online`, `pid`; `adopted:true` when an already running game is followed |
| `play` `game_exited` | `exit_code` (0 = closed normally); `hint:"graphics"` + `msg` when the graphics driver could not load the shader translator |
| `crash_report` | see 7 (only when the game crashed) |
| `done` | `result:"played"`, `exit_code`, `secs` |

**What OpenSmash can write on the pipe** (one JSON object per line; a line that does not start with `{` is a ticket, as in v1):

- `{"cmd":"ticket","t":"<ticket>"}` = a bare ticket line: the first one, and later each renewal.
- `{"cmd":"mastery","lines":["mario 1234", ...]}`: the player's mastery points (read by OpenSmash with its own session),
  before the game starts. SSBU Arena writes them to `build\cache\mastery.txt`, which the game shows. A line is
  `<fighter key> <values...>`, printable ASCII, up to 200 characters; up to 2000 lines; other lines are dropped.
- `{"cmd":"avatar","name":"<fighter key or icon_<n>>"}`: the profile icon written into the save before the game starts.
- Nothing else. Unknown commands are ignored. Never a token or a password (6).

Send `mastery` and `avatar` right after the ticket, before SSBU Arena reads the pipe's first 10 seconds out.

### 3.7 `--action <name> [--full]` (v2)

The buttons of SSBU Arena's Settings > Game files, without the window. Lines: `start`, `progress`, `info`, then `done` or `error`.

| action | what | `done` `result` |
|---|---|---|
| `repair-files` | checks the game files against the list the setup made (`--full`: their content too, minutes); missing or changed ones are made again by SSBU Arena's setup (resumable). No list yet: the list is made from the files as they are. | `ok`, `repaired`, `list_made` |
| `repair-code` | builds the game DLL again when it does not match this version (`--full`: also when it does). Minutes. | `up_to_date`, `repaired` |
| `prepare-shaders` | the shader preparation, without a window and before Play: `progress` with `phase` `shaders`, a `percent` that never goes back and an `eta_s` that never rises (`null` until it is known). Ended half way (macOS, Linux: SIGTERM, then up to 40 s to keep what is made) it goes on from there the next time. A failure is tried once more by itself; after the second one an `error` 41, and `shaders_state` is `failed` | `prepared`, `not_supported` |
| `delete-shaders` | deletes the prepared shaders (`shaders_state` is then `needed`) | `deleted` |
| `make-stages` | makes the stage backgrounds from the game files (about 240 MB) | `made`, `up_to_date` |
| `install-codecs` | installs the opening movie's Microsoft Store packages (winget) | `installed`, `up_to_date` |

`repair-files` and `repair-code` run SSBU Arena's own setup on the install as it is: they keep using OpenSmash's game files (the setup is told the OpenSmash folder the install shares) and make no shortcuts.

Every action needs SSBU Arena's window closed (3 `busy`) and, except `install-codecs`, its game closed (4 `game_running`).
`repair-files` and `repair-code` also refuse while a setup runs (3).

Real output of `repair-files` on a test install with one game file removed:

```json
{"v":2,"ev":"start","op":"repair-files","arena":"0.2.80","pid":1620}
{"v":2,"ev":"progress","phase":"check","title":"Checking the game files","percent":100,"eta_s":null,"detail":"138/138"}
{"v":2,"ev":"info","msg":"1 file(s) to repair","problems":["missing: sysdata\\fonts\\nintendo_ext_003.ttf"]}
...
{"v":2,"ev":"progress","phase":"repair","title":"Marking the files to make again","percent":5,"eta_s":null,"detail":null}
{"v":2,"ev":"progress","phase":"install","step":"inputs","title":"Find your game files","percent":10.4,"eta_s":null,"detail":null}
{"v":2,"ev":"progress","phase":"build","step":"convert","title":"Convert the game code","percent":14.2,"eta_s":410,"detail":null}
{"v":2,"ev":"progress","phase":"build","step":"lift","title":"Translate the game code","percent":14.4,"eta_s":408,"detail":null}
{"v":2,"ev":"progress","phase":"build","step":"compile","title":"Compile the game and the script modules","percent":14.5,"eta_s":398,"detail":null}
{"v":2,"ev":"progress","phase":"build","step":"link","title":"Link the game","percent":32.9,"eta_s":61,"detail":null}
{"v":2,"ev":"progress","phase":"build","step":"check","title":"Self-tests","percent":40.7,"eta_s":40,"detail":null}
{"v":2,"ev":"progress","phase":"finish","step":"menu","title":"SSBU Arena menu","percent":53.7,"eta_s":31,"detail":null}
{"v":2,"ev":"progress","phase":"finish","step":"files","title":"Record the files (for Check and repair)","percent":70.9,"eta_s":19,"detail":null}
{"v":2,"ev":"done","ok":true,"code":0,"result":"repaired","files":1}
(about one minute: only the steps that make that file again, and the checks, run again)
(since that run the check phase counts 0-5 % instead of 0-100 %, so the bar never goes back: `percent` of `--action` only grows)
```

### 3.8 `--page <page> --opensmash [--ticket-stdin]` (v2)

One page of SSBU Arena's own window, for what OpenSmash does not draw itself: `settings:controls` (Controls v3 and name tags),
`replays`, `settings:benchmark`, `settings:help` (send the logs), and any `settings:<section>`. With `--opensmash`:
only that page's tab is shown (no Home, no PLAY, no other tabs, no settings button), no sign-in screen over it, no update
check, the X closes it (never to the notification area). A ticket in the pipe (`--ticket-stdin`, 3 s) is taken as `--play`
takes it. While it is open, `--os-status` says `launcher_open:true` and `--settings-set` answers 3 `busy` (the page writes its
settings when it closes): read `--settings-get` again when the page process ends. `--play`, `--action` and
`--setup-from-opensmash` also answer 3 `busy` while a page is open (0.2.81; before, the Controls page's controllers' test, the game's
exe with `--pad-live`, was taken for a running game: the page said "The game is running" and `--play` got 4).

One line on standard output when the page opens:

```json
{"v":2,"ev":"page","state":"open","page":"settings:controls","handoff":"pipe","version":"0.2.80"}
```

### 3.9 `--uninstall [--keep-saves] [--dry-run]` (v2)

Removes SSBU Arena's install folder (and its build folder when it is elsewhere), `install_path.txt` when it names this install,
and finally the exe itself (a few seconds after the process ended). **Never anything of OpenSmash Ultimate**: an OpenSmash
folder is refused, a folder inside or around OpenSmash's is refused, and a link (junction) into OpenSmash's game files is
removed as a link, never followed; an OpenSmash folder found inside SSBU Arena's is left whole (listed in `left`). A
developer's git checkout is refused too. `--keep-saves` keeps the saves folder (the replays are in it). `--dry-run` only says what
it would remove. Needs the window and the game closed.

```json
$ --uninstall --dry-run
{"v":2,"ev":"start","op":"uninstall","arena":"0.2.80","pid":9228}
{"v":2,"ev":"progress","phase":"uninstall","title":"Measuring what would be removed","percent":0,"eta_s":null,"detail":null}
{"v":2,"ev":"done","ok":true,"code":0,"result":"dry_run","remove":["D:\\Games\\SSBU Arena"],"files":10,"gb":0,"kept":[],"install_path_file":false,"saves_outside":null}
$ --uninstall --keep-saves
{"v":2,"ev":"start","op":"uninstall","arena":"0.2.80","pid":10760}
{"v":2,"ev":"progress","phase":"uninstall","title":"Removing SSBU Arena","percent":0,"eta_s":null,"detail":null}
{"v":2,"ev":"done","ok":true,"code":0,"result":"removed","removed":["D:\\Games\\SSBU Arena"],"files":8,"gb":0,"kept":["D:\\Games\\SSBU Arena\\build\\saves"],"left":[],"install_path_file":false,"saves_outside":null}
```

## 4. Install folder and disk space

- An exe inside an SSBU Arena install always works on that install.
- Otherwise, in this order: `--install-dir`; the install named by `install_path.txt`; **`SSBU Arena` beside the OpenSmash
  folder** (for `D:\Games\OpenSmash Ultimate`: `D:\Games\SSBU Arena`), because that is the drive the player already chose
  for a big game, the shared game data is read from there, and the two programs are found together; if that place cannot
  be written, `Documents\SSBU Arena`.
- Never inside the OpenSmash folder, never a folder that holds other files (exit 14), never Program Files, a temporary
  folder or the top of a drive.
- Free space wanted on that drive before anything is written: **9 GB** for a new install (measured peak 5.9 GB while the
  generated code and the objects are both there, plus room for PCs with more compile jobs), 3 GB for an update, 6 GB for an
  update whose generated code was cleaned up. After a new install with cleanup A it uses **about 3-4 GB** (measured 3.2 GB),
  plus the graphics cache that grows while playing (up to about 3 GB). The game data stays only in the OpenSmash folder.
- If OpenSmash's game files move or change (an OpenSmash update re-extracts them), SSBU Arena links them again by itself at
  its next start (`--play`: the `relink` phase). Removing the OpenSmash install breaks SSBU Arena's game data: run
  `--setup-from-opensmash` with the new folder (exit 55 `shared_data` of `--play` says so).

## 5. Progress protocol and exit codes

### 5.1 Lines

Every line is one JSON object, ASCII only (other characters as `\uXXXX`), with `"v"` and `"ev"`. Lines of the v1 commands
have `"v":1`; lines of the v2 commands have `"v":2` (the same shape, with more fields). Unknown keys and unknown `ev` values
must be ignored (they may be added later without changing `v`).

| `ev` | fields | meaning |
|---|---|---|
| `start` | `op`, `arena` (version), `pid` | a run began (a second one follows when the setup's exe moved itself into the install folder) |
| `info` | `msg`, sometimes more | for a log or a detail line |
| `progress` | `phase`, `step`, `title`, `percent`, `eta_s`, `detail` | the card's state |
| `play` | `state`, ... | `--play-ranked` / `--play` (3.2, 3.6) |
| `settings` | ... | `--settings-get` / `--settings-set` (3.4, 3.5) |
| `page` | `state`, `page`, `handoff`, `version` | `--page ... --opensmash` (3.8) |
| `crash_report` | ... | 7 |
| `done` | `ok:true`, `code:0`, `result`, ... | the last line of a success |
| `error` | `ok:false`, `code`, `error`, `msg`, (v2) `action`, sometimes `step`, `need_gb`, `free_gb`, `drive`, `problems`, `missing`, `hint` | the last line of a failure |

- setup `phase`: `prepare`, `download`, `tools`, `check`, `install`, `build`, `finish`. `build` is the long one (the compile).
- `percent`: 0-100 for the whole run. In the setup it starts again from 1 once, at the second `start`; after that it does
  not go back. `eta_s`: seconds left, or `null` when not known yet; it is an estimate, show it rounded ("about 25 min left").
- `title`: a short English text for the current step; `detail` e.g. `"1234/5678"`.
- `result` of the setup's `done`: `installed`, `updated`, `repaired`, `up_to_date` or `dry_run`.
- `msg` of `error` is a sentence for the player (English) that says what to do.

Example of a setup (shortened):

```json
{"v":1,"ev":"start","op":"setup-from-opensmash","arena":"0.2.80","pid":8648}
{"v":1,"ev":"progress","phase":"prepare","step":null,"title":"Checking OpenSmash Ultimate's game files","percent":1,"eta_s":null}
{"v":1,"ev":"info","msg":"install folder: D:\\Games\\SSBU Arena (beside OpenSmash Ultimate: ...)","install_dir":"D:\\Games\\SSBU Arena"}
{"v":1,"ev":"progress","phase":"download","step":null,"title":"Downloading SSBU Arena 0.2.80","percent":3,"eta_s":null}
{"v":1,"ev":"progress","phase":"build","step":"compile","title":"Compile the game and the script modules","percent":47.2,"eta_s":1140,"detail":"812/2216"}
{"v":1,"ev":"done","ok":true,"code":0,"result":"installed","percent":100,"install_dir":"D:\\Games\\SSBU Arena","exe":"D:\\Games\\SSBU Arena\\SSBU-Arena.exe","version":"0.2.80","game_version":"13.0.5","shared_from":"D:\\Games\\OpenSmash Ultimate","cleanup":"A","secs":1712}
```

The status file (`--status-file`) holds the last of these lines. Read it with sharing allowed; if it cannot be parsed, keep
the previous state and read again a moment later.

### 5.2 Exit codes (also `code` / `error` of the last line)

| code | `error` | meaning | what OpenSmash offers |
|---|---|---|---|
| 0 | `ok` | done | Play |
| 2 | `bad_arguments` | a wrong command line (or, `--settings-set`, standard input that is not a JSON object) | (a bug on the calling side) |
| 3 | `busy` | another SSBU Arena setup runs, SSBU Arena's window (launcher or a `--page`) is open, or a `--play` runs (`msg` says which, since 0.2.81) | "Close SSBU Arena, then retry" |
| 4 | `game_running` | SSBU Arena's game is running (the controllers' test of a `--page settings:controls` is not a game: that page gives 3, since 0.2.81) | "Close the game, then retry" |
| 10 | `opensmash_not_found` | not an OpenSmash install, or its game files are not set up yet | "Finish OpenSmash's setup first" |
| 11 | `game_files_invalid` | OpenSmash's game data cannot be shared (modded data, the encrypted "save disk space" mode, incomplete or wrong bytes) | show `msg`; repair OpenSmash's game files |
| 12 | `game_version_unsupported` | the game update is not 13.0.2 / 13.0.4 / 13.0.5 | show `msg` |
| 13 | `disk_space` | not enough free space (`need_gb`, `free_gb`, `drive`) | "Free N GB on X:" |
| 14 | `install_dir_invalid` | the install folder cannot be used (`--uninstall`: the folder is refused) | show `msg`; another folder (`--install-dir`) |
| 15 | `opensmash_data_damaged` | (0.2.81) OpenSmash's game data is damaged: read whole, its data.arc is not the one of its game update (`sha256`, `expected_sha256`, `game_version`), often with blocks OpenSmash's own installer could not confirm (`unverified_blocks`, `unverified_list` = its `dump\modules\romfs.unverified.txt`). SSBU Arena never uses it. `missing`: the own game files it looked for instead and did not find | `action:"opensmash_files"`: show `msg` and offer OpenSmash's own way to dump / check its game files again, or let the player give SSBU Arena their own game files; then **Retry** |
| 20 | `download_failed` | GitHub did not answer, or a download did not match its SHA-256 | Retry later |
| 21 | `tools_failed` | SSBU Arena's private Python could not be prepared (often an antivirus) | show `msg`; Retry |
| 30 | `install_failed` | the setup (or a repair) stopped before the build | show `msg`; Retry (it resumes) |
| 31 | `build_failed` | the build stopped (`step`: lift, compile, link, check...) | show `msg`; Retry (it resumes) |
| 40 | `not_installed` | no built SSBU Arena there | Install |
| 41 | `launch_failed` | (v2) the game could not start, or the shaders could not be prepared (`hint:"graphics"`: the graphics driver) | show `msg`; Retry |
| 50 | `online_settings` | (v2, `--play`) the online settings cannot work (a region / server problem) | `action:"settings"`: open SSBU Arena's settings (3.4) |
| 51 | `game_files` | (v2, `--play`, `--action`) game files missing or changed (`problems`) | `action:"repair-files"` |
| 52 | `codecs` | (v2, `--play`) only the opening movie's codecs are missing (`missing`) | `action:"install-codecs"` |
| 53 | `arena_menu` | (v2, `--play`) only the Arena menu files are missing: the game would start on Smash's original menu | `action:"repair-files"`, or play with `--allow-original-menu` |
| 54 | `game_code` | (v2, `--play`) the game DLL was not built from this version's files (online, it would not be paired) | `action:"repair-code"` |
| 55 | `shared_data` | (v2, `--play`) OpenSmash's game files cannot be linked again (moved or removed) | `action:"setup"`: `--setup-from-opensmash` |
| 56 | `no_pass` | (v2, `--play`) online without a valid lobby ticket | `action:"ticket"`: get a fresh ticket and start again (or `--offline`) |
| 60 | `not_supported` | Wine / Proton / CrossOver | hide the card |
| 70 | `internal_error` | anything else | show `msg`; the log below |

### 5.3 `action` (v2)

Every v2 `error` line has `"action"`: what fixes it, or `null`. An `--action` name (`repair-files`, `repair-code`,
`install-codecs`), or `settings` (SSBU Arena's settings: 3.4 / 3.8), `setup` (`--setup-from-opensmash`), `ticket` (a fresh
lobby ticket), `opensmash_files` (0.2.81, code 15: OpenSmash's own game files are damaged; dump them again in OpenSmash or give
SSBU Arena the player's own game files; nothing SSBU Arena can repair). Code 15 also comes from `--setup-from-opensmash` (a v1
line, with `action` and the details added) and from `--action repair-files` / `repair-code`. Example:

```json
{"v":2,"ev":"error","ok":false,"code":54,"error":"game_code","msg":"The game DLL was not built from the files of this version (...). Repair builds it again (minutes).","action":"repair-code"}
```

Logs: `<install folder>\build\logs\os_setup.log` (setup), `os_play.log` (`--play`), `os_action.log` (`--action`), plus
`build\launcher_update.log` (every command adds a line there).

## 6. Account and the online pass

Both launchers sign in to the same accounts. Online needs a **lobby ticket**: a signed, short-lived pass
(`<user id>|<name>|<expiry>|<issued>.<signature>`, a few hours) made by the `lobby_ticket` database function that both
launchers' sign-in already uses with the player's own session. It lets that player's game into the lobby until it expires;
it is not the account, and it cannot sign in anywhere.

Rules (`--play-ranked`, `--play`, `--page`):

1. **Ask for a fresh ticket for this start**, right before starting SSBU Arena. Never reuse one your own game uses: the
   lobby takes one game per ticket, and a new game only with a ticket issued in the last 2 hours.
2. **Hand it over through a pipe (recommended)**: start `SSBU-Arena.exe --play --ticket-stdin` (or `--play-ranked
   --ticket-stdin`) with standard input redirected, write the ticket followed by `\n` at once (SSBU Arena waits up to 10
   seconds for it), and keep the pipe open. When your launcher renews the ticket, write the new one as another line: SSBU
   Arena gives it to the running game, so it stays online past the first ticket's life (`--play` says `renewed`). Close the
   pipe when you exit. Alternative: the environment variable `SSBU_ARENA_HANDOFF_TICKET` of the started process (one
   ticket, no renewal). SSBU Arena removes it from its own environment at once, so the game never inherits it.
3. **Never** on the command line (other programs can read command lines), never in a file, never in your logs.
4. Never hand over passwords, refresh tokens or access tokens: SSBU Arena accepts only a lobby ticket and refuses anything
   else (a token's shape is refused).
5. `--play-ranked`: if SSBU Arena already has its own session, it uses it (and ignores the ticket); with neither, SSBU Arena's
   own sign-in page is shown. `--play`: only the ticket (no sign-in, no window): without it, exit 56.
6. SSBU Arena logs only that a ticket came, from where and when it expires, never the ticket. Mastery lines and the avatar are
   logged by count / name only.
7. While the game runs, SSBU Arena gives it the current ticket the same way as for its own sign-in (the game's environment and
   a file in SSBU Arena's own cache folder that the game re-reads for renewals, deleted when the game ends).

## 7. Crash reports (v2)

When the game of a `--play` crashed (or ended abnormally), the line before `done` is `crash_report`. When SSBU Arena's
"Send crash reports" (`crash_reports`, shared with OpenSmash) is on, the report is written to SSBU Arena's
`build\crash_reports\` (the 10 newest are kept) and the line names it, for OpenSmash to upload with its own crash
pipeline; SSBU Arena itself does not send it in `--play` (it has no sign-in there). When it is off: `"send":false` and
nothing is written.

```json
{"v":2,"ev":"crash_report","kind":"crash","send":true,"product":"arena","stamp":"20261203-091354","crash_file":"D:\\Games\\SSBU Arena\\build\\crash_reports\\20261203-091354-crash.txt","log_file":"D:\\Games\\SSBU Arena\\build\\crash_reports\\20261203-091354-game.log","exception":"=== 2026-10-19 16:05:22  HOST EXCEPTION 0xc0000005 at 00007FF85E499940 (ssbu_game_eh_o1.dll + 0x1f959940)","stack":"  f_710396c050\n","gpu":"AMD Radeon RX 6800 XT","version":"0.2.80","commit":"b5fd7f0210e27816f921e1aef21a78e5fbe233d3","windows":"10.0.26100.0","exit_code":1}
```

| field | meaning |
|---|---|
| `kind` | `crash` (the game wrote a crash file) or `exit` (it ended with an abnormal exit code, no crash file) |
| `send` | false = the player turned crash reports off: do not upload |
| `product` | `"arena"` |
| `crash_file`, `log_file` | the cleaned crash entry and the game's log (no account data; paths under the user folder shortened) |
| `exception`, `stack`, `gpu`, `version`, `commit`, `windows`, `exit_code` | for the report's title and grouping |

## 8. What OpenSmash should show

| state | how to know | show |
|---|---|---|
| Not installed | no `install_path.txt` install, or `--os-status` exit 40 | "Ranked runs on SSBU Arena. Install it from your OpenSmash files: about 4 GB, 10-25 min of building in the background." Button **Install** (after a free-space hint: 9 GB on the drive of the OpenSmash folder) |
| Installing | a running `--setup-from-opensmash` | phase title, a bar from `percent`, "about N min left" from `eta_s` (hide when `null`), the player may keep playing OpenSmash. Button **Cancel** = end the process (it resumes next time) |
| Error | last line `ev:error` | `msg` and the offer of 5.2 / its `action`; **Retry** runs the same command again |
| Update available | installed `version` < latest release `version` | **Update** = `--setup-from-opensmash` again; when `required` is true, only `--play --offline` stays. It begins by itself when the launcher opens, once each time, after OpenSmash's own update; when it fails, the installed game plays offline |
| Update needed (the game left behind) | the same `version` as the latest release, but `update_pending` is true or `commit` is not the release's: an update replaces the launcher first, and this one stopped after that | **Update**, the same, by itself at the opening too; Play stays |
| Shaders | `shaders_state` `needed`, after an install or an update or before a start | begins by itself: "Preparing shaders", a bar, "about N min left", Cancel. No Play until they are ready; after a `failed`, Play with a sentence that says it. The game never opens a window for them |
| Ready | `--os-status` `ready:true` | version, **Play** = `--play --ticket-stdin` with a fresh ticket (protocol 2), `--play-ranked --ticket-stdin` (protocol 1) |
| Playing | `play` lines `game_started` .. `game_exited` | "SSBU Arena running" |
| Settings | protocol 2 | the rows of `--settings-get` (3.4); with protocol 1 only a button "Open SSBU Arena's settings" (`--page settings`, SSBU Arena's normal window) |

Do not start `--play` / `--play-ranked` / `--action` while a setup runs, and do not start two setups (the second ends with
`busy`).

## 9. Things that stay as they are

- Game code and anything lifted from the game are never distributed: they are built on the player's PC from the player's
  own files. The prebuilt runtime holds only SSBU Arena's own code.
- 13.0.2, 13.0.4 and 13.0.5 players are matched together as today.
- SSBU Arena's own launcher, its updates and its settings work as before; the hand-off only adds commands. SSBU Arena's
  saves and replays stay in SSBU Arena's folder, separate from OpenSmash's.

## 10. Linux and macOS

There is no `SSBU-Arena.exe` there and no window of SSBU Arena: a command line program, `tools/arena_cli/arena.py` (Python 3.10 or
newer, only its standard library), takes the same commands with the same JSON lines and exit codes. OpenSmash's Ranked card runs it
as it runs the exe on Windows. After the first setup the script `<install folder>/SSBU-Arena` starts it.

    python3 tools/arena_cli/arena.py --setup-from-opensmash "<OpenSmash folder>" --no-ui
    "<install folder>/SSBU-Arena" --play --ticket-stdin          (or --offline)

| | Windows | Linux and macOS |
|---|---|---|
| what to download | `SSBU-Arena.exe` | the archive `"cli"` of `arena-release.json` names for the system: `{"macos": {"file", "sha256"}, "linux": {"file", "sha256"}}`. Check its SHA-256 (its `SHA256SUMS` line too), unpack it, run the `tools/arena_cli/arena.py` in it. No entry for the system: SSBU Arena is not there yet |
| Python | none needed | any 3.10 or newer (OpenSmash's own `deps/venv` does); the start script made by the setup goes on with that one when it has no other |
| `install_path.txt` | `%LOCALAPPDATA%\SSBU Arena` | `~/.local/share/SSBU Arena` (`$XDG_DATA_HOME`), `~/Library/Application Support/SSBU Arena` |
| installed version | file version of the exe | `--os-status` `version` (the exe has none) |
| `--play-ranked`, `--page` | yes | no: not in `commands` |
| `--play` without `--offline` | online | online, with the pass on standard input as on Windows (sections 3.6 and 6: ticket, mastery, avatar, renewals); or one pass, never renewed, in the environment variable `SSBU_ARENA_HANDOFF_TICKET`. Exit 50 while the build has no online play; `--os-status` says `"online":false` |
| not said there | | `account_changed`, `adopted` |
| `crash_report` | `crash_file` only when the game wrote one | always (a game ended by a signal writes none: the file says the exit code); no `gpu`; `windows` holds the system's name and version |
| what the computer needs | nothing | macOS: Apple's Command Line Tools, which OpenSmash needs too (no Homebrew). Linux: nothing: the system's clang when it is 19 or newer with lld, opt and llc, else OpenSmash's build kit (`deps/linux-kit`; when it is not there SSBU Arena downloads the one `tools/linux/kit.py` names into its own folder). Looked at before anything is written, with `--dry-run` too: exit 21 when there is no compiler |
| SSBU Arena's program | downloaded by the setup | in the archive (`prebuilt/`); as on Windows only the game library is made on the computer |
| Python packages | in SSBU Arena's folder | in `<install folder>/deps/python`: numpy, lz4, zstandard, Pillow and pycryptodome, only the ones the Python that runs it lacks. OpenSmash's own folder is not changed |
| `--setup-from-opensmash` also takes | | `--tools <folder>`: build tools (`kit.json`) that build SSBU Arena's program here too (development) |

**An update never touches the version that is played** until the new one is complete: `versions/<version>-<sources>` is built
beside it, then the link `current` moves in one step and the old version is removed. A setup that is stopped
(cancel, power cut, an error) leaves the old version playable (`--os-status`: `ready` and `update_pending` true); the next
`--setup-from-opensmash` goes on from there. Settings, saves and the link to OpenSmash's game data (`data/`) are kept over the
versions; the game data is never copied. Free space wanted: 9 GB for a new install, 6 GB for an update, 3 GB to resume.

What differs between the two systems is in `tools/arena_cli/host.py`; `tests/arena_cli_test.py` compares the settings, the exit codes
and the save masks with the C# launcher's, `tests/arena_cli_online_test.py` (it runs on Windows too) the pass, the regions and the play.
`scripts/make_release_posix.py`, run on each system, makes its program (`ssbu-runtime-<system>-<commit>.zip`);
`scripts/make_cli_package.py <folder> macos=<zip> linux=<zip>` makes the archives, and a release folder for
`OPENSMASH_ARENA_RELEASE_DIR`; `tests/arena_cli_ready_test.py` covers this part, on every system.
