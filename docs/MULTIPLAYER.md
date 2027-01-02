# Multiplayer

[← README](../README.md) · [Setup guide](BUILDING.md) · [Playing](PLAYING.md) · [Linux](LINUX.md) · [Technical guide](TECHNICAL.md)

OpenSmash plays the game's **Local Wireless** mode over the internet. To the game, the other players look like Switches nearby. The game's own **Online** mode works too, for Quickplay against OpenSmash's own game server ([Online mode](#online-mode-quickplay)). Nintendo's online service isn't used.

> [!NOTE]
> **Tested so far:** connecting and finding rooms, including the online lobby with several games on one PC, through the public lobby, and between a Windows and a Linux PC. Full matches between two PCs, every DLC fighter online, and every kind of home network haven't been fully verified yet. Online mode is newer still: see [what works](#online-mode-quickplay).

## Contents

- [Choose how to play](#choose-how-to-play)
- [Before you play](#before-you-play)
- [Online lobby](#online-lobby)
- [Online mode (Quickplay)](#online-mode-quickplay)
- [Direct connections and your internet address](#direct-connections-and-your-internet-address)
- [Private room](#private-room)
- [If a room doesn't appear](#if-a-room-doesnt-appear)
- [A lobby of your own](#a-lobby-of-your-own)
- [Rollback netplay through the lobby or a private room](#rollback-netplay-through-the-lobby-or-a-private-room)
- [Logs and privacy](#logs-and-privacy)
- [Reference: environment variables](#reference-environment-variables)

## Choose how to play

| Way | Best for | Router setup | Start with |
| :--- | :--- | :--- | :--- |
| [**Online lobby**](#online-lobby) | Playing with anyone | None | `OpenSmash.exe` |
| [**Lobby code**](#friends-only-a-lobby-code) | Friends only, through the lobby | None | `OpenSmash.exe` |
| [**Online mode**](#online-mode-quickplay) | Quickplay with anyone searching (new) | None | `OpenSmash.exe` |
| [**Private room**](#private-room) | A group with one host | The host may need to open a port | `launchers\Host SSBU Netplay.bat` and `launchers\Join SSBU Netplay.bat` |
| [**Your own lobby**](#a-lobby-of-your-own) | Communities with a server | The server's port | `OpenSmash.exe` |

The online lobby is the easiest: nobody hosts anything outside the game, and nobody touches their router.

On Linux ([Linux guide](LINUX.md)), `run.sh`, `run-offline.sh`, `host-netplay.sh` and `join-netplay.sh` do what `OpenSmash.exe`, the launcher's Offline lobby setting, `launchers\Host SSBU Netplay.bat` and `launchers\Join SSBU Netplay.bat` do. Windows and Linux players play together.

## Before you play

Whichever way you choose:

1. **Everyone uses the same OpenSmash, with the game at version 13.0.5.** OpenSmash builds no other version, so every player can play with every other. The online lobby turns away a game an older OpenSmash built from another version: its overlay says `Netplay: OpenSmash needs game 13.0.5: run the installer again` ([what to do](UPDATES.md#a-folder-built-from-another-version)).
2. **Every PC is set up with its own game data**, following the [setup guide](BUILDING.md). Match the DLC between players too.
3. **Every PC keeps its own save and its own `netplay_id.txt`.** Never copy `netplay_id.txt` to another PC: two PCs with the same one look like one player.
4. **Check the game works offline first** with the launcher's Offline lobby setting, then close it.

A wider picture shape (`display.ini`'s `aspect`, [Playing](PLAYING.md)) goes back to 16:9 for each online match and returns after it: a wider picture is not yet proven safe online ([why](adr/0002-online-held-at-16-9.md)).

Each OpenSmash window is one player. A private room holds up to eight members, and the game's own room rules decide how many can play a match.

## Online lobby

This is what `OpenSmash.exe` does by default. Every Local Wireless room that anyone creates shows up for every player in the lobby.

1. Double-click **`OpenSmash.exe`**. The first time, the game picks the name other players see, such as `Player1234`, and shows it at the bottom of the screen. To change it, press <kbd>Esc</kbd> in the game, go to **Online**, choose **Your name**, then **Game → Restart the game** ([settings](PLAYING.md#settings)).
2. If Windows Security asks about `ssbu.exe`, click **Allow**. No port forwarding is needed: your game only sends to the lobby.
3. In the game's main menu, choose **Local Wireless**.
   - **To host:** choose **Create a Room**. When a challenger appears, accept them.
   - **To join:** open **Rooms List** and pick a room. Open rooms come first, fuller ones before emptier ones. The list shows up to 24 rooms (the game on its own stops at 10); scroll down for the rest. With more rooms than that in the lobby, any of them can be reached from the settings' **Lobby** page (version 3, below): pick a room there and it comes first in your Rooms List, or page the Rooms List 24 rooms at a time.
4. Press <kbd>F1</kbd> to see the connection, for example `Online: 37 players, 4 rooms - you are Alpha, ping 48 ms`. A second line lists the other players in your room and how each one is reached ([see below](#direct-connections-and-your-internet-address)).

`online_server.txt`, in the OpenSmash folder, names the lobby. Its first line that doesn't start with `#` is the lobby's address. The default, `auto`, joins the official lobby of your **server region**: EU (`eu.lobby.opensmashultimate.com:39421`), NA East (`na.lobby.opensmashultimate.com:39421`) or South America (`sa.lobby.opensmashultimate.com:39421`). The region is its own setting (Online > Server region in the launcher and in the game's settings menu, kept in `config/server_region.txt`): `auto`, the default, asks every region's lobby when the launcher or the game starts and plays on the one that answers soonest (shown as "Auto (Europe, 24 ms)"); `eu`, `na-east` or `sa` picks one. One account works on all of them, but matchmaking, rooms, the players online and the GSP leaderboard (`/leaderboard.json`) are each lobby's own: **players on another region are not listed**, so friends who want to meet pick the same region (a Discord invite carries the region, and the friend's game joins it). Any region's lobby address in `online_server.txt` means "the official lobby" as `auto` does; the older public lobbies' (`smash.recomps.wtf`, `opensmash-lobby.duckdns.org`), `na` and `eu` (a lobby code after them is kept) mean it too. Port 39421 is the lobby with the game server for [Online mode](#online-mode-quickplay); port 39420 is the older lobby without it, which older OpenSmash versions use. Rooms on one don't show up on the other, so everyone in a group should use the same one.

**Epic Online Services (EOS) are gone (OpenSmash 0.5.0).** The official lobbies take only signed-in players (a lobby ticket from the launcher's account). An `eos` line in `online_server.txt` (from an older version, a lobby code may follow), `SSBU_NET_RELAY=eos` or an older game's Discord invite naming `eos` now means the official lobby.

### Friends only: a lobby code

A lobby code hides your rooms from everyone who doesn't use the same code.

1. Press <kbd>Esc</kbd> in the game and go to **Online**.
2. Set **Online mode** to **private lobby**, choose **Lobby code**, and type your code.
3. Choose **Restart now**. Everyone in your group does the same, with the same code.

The window `OpenSmash.exe` opens before the game does the same: set **Lobby** to **Private lobby (a code)** and type your code.

Capital letters count: `OurCode` and `ourcode` are two different lobbies.

Or, with the game closed, add a space and your code after the address in `online_server.txt`, for example:

```text
eu.lobby.opensmashultimate.com:39421 ourcode
```

The overlay shows the code after `Online`. A lobby code is not a password: anyone who knows it can join.

### Sharing a selected moveset (Windows)

Both players need a build with the same sharing protocol. The game checks active movesets in the background and caches file hashes locally. In a private Local Wireless room it automatically exchanges moveset fingerprints with the other players in that room. Missing fighters also share their names, versions, sizes and portrait previews. Install fighters from a multi-mod pack in separate folders to share them individually.

- **Matching files** need no prompt. Every byte of every file counts (SHA-256), and where it is in the mod. Only files the game never reads are left out: `info.toml`, previews, readme, changelog, credits and license files beside them, `Thumbs.db` and `desktop.ini`. The same files under another folder name are the same mod. A file is read once, and again when its size, date or the disk's own record of its last change is different.
- **Turned-off copies** are found too. If yours is the same as theirs, the game asks whether to turn it on and downloads nothing.
- **An up arrow** means another player needs your moveset. Pick the fighter to offer it.
- **A down arrow** marks a fighter you can request. When the layout has room, missing fighters appear in grey at the end of the grid. Press A on one to ask for it, or Minus to ask again when another player has picked it. An install turns off mods occupying the same costume slots.
- **Different copies:** the game suggests the newer numeric `version` from `info.toml` (`1.10` is newer than `1.9`), even if the person who picked the fighter has the older one. A folder name isn't proof of a version. If the versions are missing, equal or unclear, the player asked to choose can select **OK** to request the other copy or **Not Now** to get a second prompt offering their own. Decline both to change nothing.

Both players must agree before files are sent. **Only accept movesets from someone you trust:** plugins are programs. Hashes verify that the files match, not that they're safe. Unchanged files are copied locally; only the file list and changed or missing files need downloading. The game verifies a fresh folder before replacing the old one. This removes obsolete files from play and saves the previous folder under `mods/.share-backups/`. For a linked moveset, the backup is the link; the external source stays untouched.

The owner can also agree **for this session only**. That copy is encrypted, is never added to your mods, and is gone when you close the game. If your own copy, or another mod on the same costume, is on, it is turned off for that session and the next game opens with theirs. Your files aren't changed, and your copy is turned on again once the game closes (after a crash or a power cut, at the next start).

**Skyline plugins** outside a mod are compared the same way. The request says how many you don't have and how many aren't the same file as yours. `build/play.log` names each one with both hashes.

A new fighter can often be [added without restarting](SKYLINE.md#mods-without-a-restart-windows). Replacing a loaded version needs a fresh game so the old plugin is no longer running. The game prepares it in the background or restarts if memory is low, then returns to the room. If the host updates, the room briefly closes and the host may have to let players back in. Wait for everyone to return before starting the match.

The game compresses files before sending them. For faster downloads in official private rooms, both players can turn off **Always use the relay** in **Online** and restart. A direct connection reveals your IP address to the other player. If either player prefers the relay or a direct connection fails, the lobby carries the download at about 300 KB/s in menus and 200 KB/s during play. The public lobby still requires matching mods. `SSBU_MOD_SHARE=0` turns sharing off.

> **Tested so far:** two games on one PC. Not yet: two PCs over the internet.

### Room browser and matchmaking (being tried out)

Netplay version 3 adds two things to the online lobby, on the **Lobby** page of the settings: a list of every room of your lobby code, the ones you can't join too, and matchmaking, which pairs you with another player who is searching. Version 2 is still the default.

1. Press <kbd>Esc</kbd> in the game and go to **Online**.
2. Set **Netplay version** to **3**, then choose **Restart now**.
3. Open the settings again and go to the **Lobby** page (the number key <kbd>5</kbd>).

- **Rooms** lists each room's host, players, and whether it is open. A room you can't join says why: another game version, another OpenSmash version (and whose is older), or other mods. With the cursor on a room, the help under the list shows its game build, OpenSmash (simulation) version and netplay version next to yours, and its mods, each marked **you don't have it** or **yours differs**; for a room you can't join, the mods only you have too (turn them off on the **Mods** page to join). ARCropolis' code patches count as a mod here. The list is asked for each time the page opens; select **Rooms** to ask again. It shows 30 rooms at a time: **More rooms** and **Earlier rooms** move through the rest, however many there are. To join a room, select it (it says **picked: first in your Rooms List**), close the settings and pick it in **Local Wireless → Rooms List**, where it now comes first. With more than 24 rooms you can join, **Game's Rooms List shows** pages that list too, 24 rooms at a time.
- **Find a match** searches for another player with the same game, OpenSmash, mods and lobby code. You can close the settings while it searches: a message says when a match is found and who hosts. The host creates a room (**Local Wireless → Create a Room**), and the other player finds it first in their **Rooms List**. **Stop searching** or **Leave the match** ends it.

With version 3 set, a lobby or private room of version 2 still works: the game joins it in version 2, and the Lobby page says why it has no rooms to show. Hosting a private room always uses version 2. `SSBU_NET_PROTOCOL=3` ([below](#reference-environment-variables)) or `3` in `online_protocol.txt` does the same as the setting.

### Playing offline

- the launcher's Offline lobby setting never goes online.
- To make `OpenSmash.exe` start offline too, set **Online mode** to **offline** in the settings (**Online** page), or write `off` in `online_server.txt` in place of the address.
- If the lobby doesn't answer for five seconds, the game plays offline by itself and keeps trying in the background.

## Online mode (Quickplay)

The game's own **Online** menu works with OpenSmash's game server, which runs inside the online lobby. **Quickplay** matches you with other OpenSmash players who are searching at the same time.

> [!WARNING]
> Online mode is new. Tested on one PC (two games, a lobby of their own): logging in, the Online menus, Quickplay's search, two players matched, the whole match with the game's own netcode and with [rollback](#rollback-in-online-mode), the results with GSP, and both games back in Quickplay for the next search. Not tested yet: two PCs, more than two players. The Linux version has Online mode built in, but it hasn't been tried there.

1. Start the game with **`OpenSmash.exe`**. `online_server.txt` must name a lobby with the game server: `auto`, the default (`eu.lobby.opensmashultimate.com:39421`), has one.
2. In the main menu, choose **Online**, then **Smash**, then **Quickplay**.
3. Choose your rules and fighter, then **Ready to fight**. The game waits in its practice room until it finds another player.

- **Who you meet:** players with the same lobby code (or none) who are searching too: the closest rating first, and, when nobody fits your search (a rating far from everyone else's), whoever is searching rather than nobody.
- **Your account:** the game server knows you by your `netplay_id.txt` and keeps your player name and ratings. Keep that file to keep your account, and don't give it to anyone: a copy of it plays as you.
- **Your connection:** the game reaches the game server through the lobby, over TCP and UDP on the lobby's port. Nobody needs to open a port. Once players are matched, the match's traffic goes through the lobby: in Quickplay always, in a Battle Arena when a [direct connection](#direct-connections-and-your-internet-address) doesn't open.

| What you see | What to check |
| :--- | :--- |
| An error as soon as you choose **Online** | Start the game with `OpenSmash.exe`, not the launcher's Offline lobby setting, and check that the overlay (<kbd>F1</kbd>) says `Online`. |
| An error code starting with **2306** | The game can't reach the game server. The lobby in `online_server.txt` has none (port 39420, or a lobby that runs without one), or something blocks TCP to it. |
| Quickplay keeps waiting | Nobody with your lobby code is searching right now. Find players on the [OpenSmash-Ultimate Discord](https://discord.gg/pkgyYGf3YB). |
| "The connection was interrupted due to excessive inactivity" or "... self-destructs" | The game's own Online rules: a player who stands still or falls off too often is sent back to the menu. |
| "Unsporting behaviour or disconnected ... temporarily banned" | You shouldn't see it any more: OpenSmash turns the game's online penalty off, so nobody is banned from Online mode, whatever happened in a match (a disconnection, a match cut short, a player who left). If you still see it, send your `play.log`: its `[net] penalty:` lines say what happened. |

### Battle Arenas

**Online > Smash > Battle Arenas** works with the same game server: make an arena with your own rules, find one, join it, and play its matches in turn.

> [!WARNING]
> Battle Arenas are newer still. Tested on one PC (two games, a lobby of their own): making an arena (its rules, name and arena ID), finding it with **Advanced search**, joining it, both players' tokens in the ring, **Start**, the match, its results, and the next match. Not tested yet: more than two players, two PCs.

- **Make one:** **Create Arena**, choose the rules, **Next** (<kbd>+</kbd>), type a name, **Create Arena**. The arena ID in the top-right corner is the one the game server gave it.
- **Find one:** **Find Arena > Advanced search** lists the open arenas with room of players with your lobby code (or none) that fit the search, the fullest first.
- **Join:** pick it, **Join**. Your token waits on the waiting platform; the fighter button by your name chooses your fighter.
- **Play:** pick up your token with the hand (<kbd>A</kbd>) and put it in the ring (<kbd>A</kbd> again, where it says **Join**). With two in the ring, **Start** (<kbd>+</kbd>) begins the match; each player confirms their fighter (<kbd>A</kbd>) before the seconds run out. Matches with two players are played with [rollback](#rollback-in-online-mode), as Quickplay's.
- **Not yet:** **Arena ID** search (wired, not tried from the game), friends' arenas (the game server has no friend lists), arenas with a password (not tried).

### Rollback in Online mode

> [!NOTE]
> On by default again (2026-11-11, after v0.3.0-alpha.4 had it off): a rollback's catch-up now fits in one frame almost always (over 16.7 ms in under 1 % of them at 40 ms one way, about 3-4 % at 120-150 ms), and the input delay grows with the measured trip, up to 9 frames online. **Online > Rollback netcode** set to **off** in the settings (Esc; it writes `off` in `online_rollback.txt`, from the next start) plays the game's own netcode, as `SSBU_RB=0` does. A match uses rollback only when both players have it on. A game started offline has no rollback at all and costs nothing for it.

With it, a Quickplay match is played with rollback netplay ([technical guide](TECHNICAL.md#rollback-netplay-ssbu_rb)) instead of the game's own delay-based netcode: your own inputs answer at once (after a small input delay), the other player's are guessed until they arrive, and the game quietly re-runs the few frames a wrong guess touched. Everything around the fight stays the game's own: matchmaking, the character screen, the results with GSP, the next search.

- **Both players need it.** As the match is set up, the two games agree on rollback within 15 seconds; when the other game has it off (or is an older build), the match is played with the game's own netcode, as without it. A build from before rollback was on by default has it off unless its player turned it on with `SSBU_RB=1` and `SSBU_RB_NET=online`.
- **Two players.** A Quickplay match of three or four players is played with the game's own netcode.
- **Input delay:** chosen from the round trip the two games measure as the match is set up (the same on both). Since 0.6.4 it is one frame shorter at every distance, never under 2 (40 ms 2, 80 ms 4, 125 ms 5; `SSBU_RB_AUTO_DELAY_LESS1=0`: as before). Auto is the only choice in the launcher (0.6.0); `SSBU_RB_NET=online,<frames>` sets it by hand, for tests only (the launcher never sets it).
- **Ping on screen:** in the fight, left of the other player's stock icons: a signal icon of four bars and the round trip to that player's game in ms (green up to 60, yellow up to 120, red above), then the input delay in frames and how it was chosen, for example `48  2f auto` (`fixed`: set by hand). The round trip is the median of the last five quarter-second measurements, so one late packet is no spike; `--` when nothing has come from that player for 3 seconds. In a rollback fight of three or four players the pings are one row at the top, `P2 48   P3 60   2f auto`. **Settings -> Online -> Ping in online fights** in the launcher turns it off (`net_ping = 0` in `display.ini`); `SSBU_NET_PING=0` / `1` wins over it. It also hides the ping list shown in a room outside fights. Only rollback fights show it: a match played with the game's own netcode has no ping of its own to show, and rollback runs on Windows only.
- **Desyncs and lost players:** both games compare a hash of the fight every few frames. If the other game stops answering for 8 seconds, or the two go out of sync, a box says so and the game writes `reports\rollback_<date>_<time>.txt` with its last rollback lines: send it with `play.log`.

How it behaves at a given round trip (two games on one PC, normal speed, the round trip simulated with `SSBU_NET_SIM`; a frame is 16.7 ms):

| Round trip | Input delay | Rollbacks in a 3-minute match (each game) | Frames re-run in one | Time to re-run them (mean, worst) | Waits for the other | Fight hashes at the end |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| ~1 ms (same PC) | 1 (auto) | 1-6 | 2 | 7-10 ms | none | identical |
| ~65 ms | 1 (auto) | 800-1200 | mostly 2-3 | 11-12 ms (27 ms) | none | identical |
| ~110 ms | 1 (forced) | 770-1300 | mostly 3-5 | 17-20 ms (40 ms and more) | none | identical |
| ~115 ms | 2 (auto) | 790-1280 | mostly 2-3 | 13-15 ms (41 ms) | none | identical |

A re-run under 16.7 ms is not seen; one over it shows as a frame late. That is why the delay is the one-way trip in frames less two (1 only under 15 ms round trip, a home network; otherwise at least 2, up to ~150 ms round trip 2, at most 9): with less, the re-runs get longer than a frame and the game waits for the other player's inputs; with more, every press waits longer. Since 2026-11-24 a catch-up costs about 3 ms plus 1.8 ms a frame re-run, so at 141 ms one way delay 6 (before: 8) had 1-3 % of catch-ups over the frame and almost no waits; delay 5 up to 18 %, and 4 or less waited for inputs hundreds of times a fight. (Before that, with costlier catch-ups, the rule was the trip less one, and from 100 ms one way the whole trip.) The floor of 2 comes from a live two-PC match at a 40 ms round trip, with people playing: delay 1 made 1263 rollbacks in one fight, ran at about 50 frames a second and desynced; delay 2 made 15 rollbacks in two fights, 60 frames a second, in sync. The table above is from before it. The bots of these tests press something every few frames, far more changes than a person makes, so a real match rolls back less. "Fight hashes at the end": every frame's hash, as each game kept it once both players' inputs were known, compared over the whole match.

Since 0.5.4 the Auto delay is SSBU Arena's Auto V2 (`SSBU_RB_AUTO_DELAY_V2`, default on; `=0` the rule above): `ceil(round trip / 2 / 16.7 ms + 0.25) - 1` frames, at least 2 (1 under 15 ms), at most 9. Round trip -> delay: 15-91 ms 2, 92-125 3, 126-158 4, 159-191 5, 192-225 6, 226-258 7, 259-291 8, then 9 - one frame more than before from 92 ms. Measured with the pad sent at its read (`SSBU_RB_EARLY_SEND`), pairs on one PC: frames over 25 ms on both games in a minute's fight went from 21-42 to 5 at 100 ms, from about 90 to 8 at 150 ms; the frame of delay buys back the catch-ups that miss the frame, which players see as stutter.

Two games on one PC against a local lobby on 127.0.0.1:39421, for a test (each game in a folder of its own, with its own save and `netplay_id.txt`):

```powershell
# both games: started with --online, online_server.txt (or SSBU_NET_RELAY) naming 127.0.0.1:39421: rollback is on by default
# tests only: SSBU_RB_NET_BOT=calm (a bot plays each game's player and stays on the stage; without it, the controllers play), SSBU_RB_DELAY_RULE=online (the Online mode's delay rule on the direct link: a pair under SSBU_NET_SIM chooses its own delay), SSBU_RB_NET_BOT_CSTICK=<player 1-8> (that player's bot jumps and pushes the C-stick in the air, its magnitude changing every frame: #181's case), SSBU_NET_SIM=<ms>[,<loss %>[,<jitter ms>]] (each game holds what it receives that long), SSBU_RB_ONLINE_MODE=<n> (the fight set up with melee mode n: 1 gives a Local Wireless room's fight the room's own mode back, as before #181's fix), SSBU_RB_TEST_TIME=<s> (the host's time limit set to that many seconds: with idle players, a tie and its sudden death), SSBU_RB_TEST_HAZARDS=<0|1> (outside the game's Online mode: this game keeps its own stage settings, with the hazards set so, instead of player 1's: with 0 on one game and 1 on the other the set-ups differ, which the log and a desync's report must say), SSBU_RB_TEST_OLD_PEERS=<n> (n addresses of an earlier match still among the recent ones at each online set-up), SSBU_RB_TEST_LATE_MS=<ms> (this game's online set-up that much later, with nothing said meanwhile), SSBU_RB_TEST_LEAVE=1 (this game leaves its online matches to the game's own netcode, and the other one hears it), SSBU_RB_SUDDEN_DEATH=0 (a tie ends the match at TIME! instead of the sudden death played under rollback)
```

Rollback's catch-up switches (each restores the older behaviour, for comparisons): `SSBU_RB_NET_HIDE=0` draws every frame run again (by default only a catch-up's last frame is drawn); `SSBU_RB_RERUN_LAZY=0` saves every frame run again (by default a catch-up keeps one state, at the newest frame whose pads are all real, and the next normal frame saves); `SSBU_RB_RERUN_KEEP_BACK=<n>` (8) keeps a state anyway once the newest would be more than n frames back; `SSBU_RB_LOAD_BESIDE_GPU=0` copies a load's memory only after the GPU's queue is drained (by default the pages the GPU cannot touch are copied while it drains).

## Direct connections and your internet address


**Quickplay and Ranked** are always relayed by the official lobby: the games never learn each other's address. In a **Local Wireless room** or a **Battle Arena**, on the official lobbies as on one of your own, the games send their traffic **straight to each other** whenever the players' routers allow it, with rollback netplay too, unless one of the two uses **Always use the relay**. The launcher asks which of the two you want before your first online game; until you answer, and in a game started without the launcher, everything is relayed. In a room of more than two, each pair of players finds its own way. The lobby introduces them, and the games open a path through their routers themselves (UDP hole punching), so nobody forwards a port for this either. Where that doesn't work, the traffic goes through the lobby itself. The order is always: direct, then the lobby's relay. A direct path that goes quiet falls back to the lobby within about a second, and the match goes on: from the first tenths of a second of silence, everything is sent both ways. A relayed one keeps being tried during the match and switches to direct as soon as it opens.

Through the lobby, the delay between two players is roughly both players' pings to the lobby added together: the traffic goes from one player to the lobby and on to the other. Quickplay, Ranked and every relayed pair play like that, so pick the server region near you (Auto does): two players in North America on the EU lobby would cross the Atlantic twice, about 100 ms or more, and on NA East they don't. Directly, it's just the delay between the two PCs.

**Routers that change ports.** Some routers give every destination a port of their own (a *symmetric NAT*: some providers' routers, many mobile networks, providers that share one address between many customers). The lobby then sees one port and the other player's game another. The game works around it on its own:

- it answers a player at the address that player's hellos really come from, which joins a router that changes ports with most others;
- it asks your router to forward its port (UPnP, NAT-PMP or PCP, as a console does), and tells the other players that port;
- where a router hands out ports in turn, the lobby sees two of them (its second port, the *NAT port*) and the other game tries the next few.

When none of these works (for example two routers that change ports at random), the room goes through the lobby, and the game says so in its log (`[net] no direct path to ...`) and on <kbd>F1</kbd>: `relayed (your router changes ports)` means turning on **UPnP** or **NAT-PMP** in your router's settings gives direct paths; `relayed (their router changes ports)` means the other player's router needs it. At the end the log counts the session: `direct paths this session: 3 of 4 players introduced; relayed 1 (...)`.

The overlay's second line shows each player in your room, for example `Room: Bravo direct 12 ms, Kim relayed`:

| Shown | Meaning |
| :--- | :--- |
| `direct 12 ms` | Straight to that player, 12 ms there and back. |
| `relayed` | Through the lobby. |
| `relayed (trying direct)` | Still opening a direct path. |
| `relayed (your router changes ports)` | Your router gives every destination its own port: turn on UPnP or NAT-PMP in it. |
| `relayed (their router changes ports)` | The same for that player's router. |
| `relayed (direct off)` | That player always uses the relay. |
| `relayed (direct off here)` | You always use the relay. |
| `relayed (older game)` | That player's OpenSmash is too old for direct connections. |

Direct connections need a lobby of this version (the public lobby is). With an older lobby, or a player with an older OpenSmash, play goes through the lobby as before.

> [!NOTE]
> **Your internet address.** The players in a room or an arena with you can learn your internet (IP) address, as they would when playing online on a console. In Quickplay and Ranked they can't. The lobby introduces only players whose games are already playing together in a room, and introduces each player in at most 20 rooms an hour.
>
> To keep your address to yourself, choose **Always use the relay** when the launcher asks, or turn it on later in the settings (**Online** page, in the launcher or in the game) and restart the game. It writes the word `on` in `config/online_rooms_relay.txt`; only the word `off` there allows direct connections. The answer goes for SSBU Arena's rooms too. All your traffic then goes through the lobby, which gives your address to nobody, and nobody's to you. On a lobby of your own the same setting is **Direct connections**, off (`online_direct.txt`).

Private rooms always go through the host.

## Private room

One player hosts a room on their own PC; the others join it with the host's address. Agree on a room name first, for example `smash`.

### From the launcher or the settings menu

No batch files and no server. In the launcher, **PLAY → Host / Join** starts the game once with your enabled mods (the host and the joiner need the same mods, as in any room); your mod list and settings stay as they are.

- **Host:** open **Host / Join**, then press **Host**. The game copies your room code to the clipboard (settings menu: **Online → Copy room code** copies it again). In the game: **Local Wireless → Create a Room**. The code contains your internet address: share it only with people you trust.
- **Friends:** open **Host / Join**, type or paste the host's room code, then **Join**. In the game: **Local Wireless → Rooms List**.

To host or join at every start instead, set **Online mode** in the game's settings menu (below); a typed room code also works as the launcher's **Your own server**.

In the game's settings menu these are **Online → Online mode → Host a room** and **Your own server**; in `online_server.txt`, the host's line is `host` (or `host ourroom`). The router and firewall notes below apply the same way.

### The host

1. Double-click **`launchers\Host SSBU Netplay.bat`**.
2. It asks three questions:
   - **Your player name:** type your name and press <kbd>Enter</kbd>.
   - **Room name:** type the name you agreed on and press <kbd>Enter</kbd>.
   - **UDP port:** press <kbd>Enter</kbd> to keep **39420**.
3. If Windows Security asks about `ssbu.exe`, click **Allow**. If you set up your firewall by hand, it must let in **UDP** on that port.
4. The launcher asks your router to open the port (UPnP). The address to give your friends, for example `203.0.113.7:39420`, appears in the launcher's window or in `netplay_address.txt`, and in the game's overlay (<kbd>F2</kbd>). Send it to the others. `netplay_address.txt` also has the same address as a **room code**, ten letters and digits such as `5ZQ9P-RK1Y8`, and one for friends on your own network: a friend can type the code wherever an address goes (case, dashes and spaces don't matter).
5. In the game's main menu, choose **Local Wireless** (the icon of a console with waves, in the right-hand column), then **Create a Room**. When a friend's challenge appears, accept it.

The address above is only an example. Use the one your own launcher shows, or a VPN or home-network address ([which address](#which-address-to-give)).

### Joining players

1. Double-click **`launchers\Join SSBU Netplay.bat`**.
2. It asks three questions:
   - **Host's address:** type the address the host sent you, including the `:` and port, and press <kbd>Enter</kbd>.
   - **Your player name:** type your name and press <kbd>Enter</kbd>.
   - **Room name:** type **exactly** the host's room name and press <kbd>Enter</kbd>.
3. In the game, press <kbd>F2</kbd> and check that the relay is reached and the player count looks right.
4. Choose **Local Wireless**, pick the host's room from **Rooms List**, and wait for the host to accept.
5. If the game asks for a Smash Tag, make your own.

Joining players don't need to change anything on their routers.

The host's game only lets in players whose game matches its own: the same game build, the same OpenSmash, and the same mods (ARCropolis' code patches included). A player who doesn't match is told why, in the overlay (<kbd>F2</kbd>), on the settings' **Online → Now** row and in the log: which build each side has, or which mods only one side has or has in another copy, or that the code patches are on for one and off for the other. A player on an older OpenSmash, which doesn't say its mods, is let in as before.

### On the same network: no address needed

Players on the host's own network (the same home router, or one PC running two games) can skip the address and the room code. The host's game announces its room on the local network every second while it hosts, and a game set to look for it joins it by itself.

1. The host starts hosting as above.
2. Each other player sets the settings' **Online → Online mode** to **LAN** and restarts the game (or writes `lan` in `online_server.txt`, or starts the game with `SSBU_NET_RELAY=lan`).
3. The game listens for about a second and a half, then joins the first room it heard from a game of the same version, in that host's room. The overlay (<kbd>F2</kbd>) and **Online → Now** say which, and the **Lobby** page shows **Rooms on this network** with the count. If no host has started yet, it says `no room on this network yet (still looking)` and keeps listening: it joins as soon as a host starts, and moves to the next host if its host leaves.

To join only one room among several hosts, give the room name too: `lan ourroom` in `online_server.txt`, or `SSBU_NET_ROOM=ourroom`. A room of another game build or OpenSmash version is heard but not joined (the Lobby page counts it apart). The host's game still checks the mods as for any joining player.

The announcement is a small UDP packet to the multicast group `239.255.13.13` and to the broadcast address, port **39501**, that routers don't pass on. The host's firewall must let in UDP on its relay port (39420), as for any player on its network; the looking game listens on port 39501, so Windows Security may ask about `ssbu.exe` the first time. The host doesn't announce its room while **Direct connections** is off (the player keeps their address to themselves) or with `SSBU_NET_LAN=0`: players on its network then use the room code for this network in `netplay_address.txt`, or its address.

**Two games on one PC**, to try it: start the host with `SSBU_NET_HOST=1`, and the second game with `SSBU_NET_RELAY=lan` (each in a folder and with a `netplay_id.txt` of its own). The second game finds the first one's room through the PC's own copy of the multicast packet.

### Which address to give

| Where the players are | Address the others type | What the host sets up |
| :--- | :--- | :--- |
| Same home network | Nothing: Online mode > LAN ([above](#on-the-same-network-no-address-needed)), or the host PC's local address and port | Let incoming UDP through the host's firewall. |
| Different homes, UPnP works | The public address the launcher shows | Nothing more: the launcher opened the port. |
| Different homes, port forwarded by hand | The host's public address and port | Forward **UDP 39420** on the router to the host PC; allow it in the firewall. |
| Everyone on one VPN or virtual LAN | The host's VPN address and port | Everyone joins the same virtual network and allows traffic between its members. |
| A relay on a server | The server's address and port | Everyone, the host included, uses `launchers\Join SSBU Netplay.bat`. |

If your internet provider uses carrier-grade NAT, or your router sits behind another router, forwarding a port at home may not be enough. A virtual LAN, a relay on a server, or the [online lobby](#online-lobby) is usually easier.

## If a room doesn't appear

| What you see | What to check |
| :--- | :--- |
| The overlay stays on `connecting` | The host's address and port, that the host's game is still running, the host's firewall rule for incoming UDP, the router's port mapping, and whether the relay can be reached. |
| `Netplay: no room on this network yet (still looking)` | Set to this network, the game hasn't heard a host of its version yet. Check that the host's game is hosting, that both PCs are on the same network (not a guest Wi-Fi that keeps devices apart), and that the host's **Direct connections** is on. With `SSBU_NET_LOG=1` the log names every room heard. |
| `no answer from … - playing offline` | The lobby in `online_server.txt` hasn't answered for five seconds. Check the address, and that the lobby is running. |
| `Netplay: OpenSmash needs game 13.0.5: run the installer again` | Your game was built from another version of the game, by an older OpenSmash. Put the game's 13.0.5 update in your game folder and run `OpenSmash.exe` again: it sets the folder up again as 13.0.5, keeping your save and settings ([how](UPDATES.md#a-folder-built-from-another-version)). |
| `Netplay: the host runs other mods` (or `another game version`) | The lines under it say what differs: the mods only the room has, the ones you have in another copy, the ones only you have, or the code patches on one side only. Turn mods on or off on the settings' **Mods** page (or in the launcher) to match, and restart. |
| `Netplay: update OpenSmash (the launcher) to play online` or `update OpenSmash to play online: ...` | Your OpenSmash is older than the lobby or the host takes. Close the game, start the launcher and let it update. To play online everybody needs 0.6.4 or newer: 0.6.3 and older no longer meet it. |
| `Netplay: the host must update OpenSmash to play online` | The host's OpenSmash is the older one: they have to update, not you. |
| Online, a room is missing from the list | Both players need the same lobby code (or none), and both overlays must say `Online`. The list refreshes every few seconds. |
| Both are connected, but in different groups | Private-room names must match exactly. |
| The relay count is right, but no Local Wireless room | The host must create a room in the game: being connected doesn't create one. Wait for the list to refresh. |
| Two people show up as one player | Their installs share an identity. Close the game on one PC and **rename** its `netplay_id.txt`, so a new one is made. Keep both saves. |
| *Communication error* after joining | Packet loss, whether the relay can be reached, matching DLC, and whether the host or relay closed or changed networks. |
| Works at home, not over the internet | The host's firewall, UDP port forwarding, double NAT or carrier-grade NAT. Or use a virtual LAN, a relay on a server, or the online lobby. |
| Online, a player is always `relayed` | Their router or yours doesn't allow direct paths (symmetric NAT, common on mobile networks), a firewall drops the game's packets, or the lobby is older than direct connections. Play still works through the lobby. If Windows Firewall was told to block `ssbu.exe`, allow it in **Windows Security → Firewall & network protection → Allow an app through firewall**. |
| It works, but feels delayed | Traffic through a relay or the lobby adds both players' pings to it. Pick a host or lobby close to the players, and check the overlay for players who aren't `direct`. |

In a private room, the host has no relay hop to itself; each joining player's traffic goes through the host's relay, including traffic between two joining players. Local Wireless was designed for players in the same room, so internet delay can change how the game behaves.

## A lobby of your own

The lobby server is not part of this repository. A community that runs a lobby gives its players an address: put it in `online_server.txt` (or the launcher's **Lobby** setting, **Your own server**, as `host:port`) and start the game with `OpenSmash.exe`. A lobby with Online mode needs **TCP as well as UDP** on its port.

To play with a group without any server, use a [private room](#private-room): the host's game is the relay. Players on one network can also pick **This network (LAN)**: the game finds a private room hosted on the network by itself.

The lobby checks where messages come from, limits how fast each player can send, and carries each room's traffic only between that room's players. A game accepts direct packets only from addresses the lobby gave it, carrying that pair's secret, and only from players in its own room. Even so, it's a transport for players you trust: lobby codes and room names aren't passwords, and the traffic isn't encrypted or authenticated.

## Rollback in Local Wireless rooms

Started with `OpenSmash.exe` (or the launcher), a Local Wireless room's 1-on-1 match is played with rollback too, as long as both players have it on (the default): the room is made and joined as usual (in the lobby, or in a private room), and as the match is set up the two games agree on rollback within 15 seconds, exactly as a [Quickplay match](#rollback-in-online-mode) does. The character screen, the stage and the results stay the room's own. When the other game has rollback off (or is an older build), or the room has three or four players, the match is played with the game's own netcode. The same switch turns it off: **Online > Rollback netcode** in the settings (on by default since 2026-11-11; off writes `off` in `online_rollback.txt`, as for Quickplay).

## Rollback netplay through the lobby or a private room

Rollback netplay (`SSBU_RB=1`, being tried out: [technical guide](TECHNICAL.md#rollback-netplay-ssbu_rb)) can carry its messages through the same connection as Local Wireless instead of its own UDP port: set netplay up as usual (the lobby, or a private room) and add `SSBU_RB_NET=relay`. Nobody opens a port for it; a private room's host needs only the relay port it already has. Games in one Local Wireless room of the lobby send straight to each other when their routers allow it, and through the lobby otherwise.

- **Who is player 1:** with `SSBU_RB_NET=relay` (or `relay,auto`), the players are numbered by their address in the room, lowest first, once the room has `SSBU_RB_NET_PLAYERS` players (2 by default; set the same on every PC). In a private room the host's game is player 1.
- **A lobby code without a room:** players of one lobby code (not `smash`) who aren't in a Local Wireless room together give their numbers instead: `relay,0` for the host, `relay,1` (or `relay,-1`: the host gives one) for the others, with `SSBU_NET_PROTOCOL=3`.

Two games on one PC through a local lobby on 127.0.0.1:39420, for a test:

```powershell
# host:   SSBU_RB=1 SSBU_NET_RELAY=127.0.0.1:39420 SSBU_NET_PROTOCOL=3 SSBU_NET_ROOM=rbtest SSBU_RB_NET=relay,0
# joiner: SSBU_RB=1 SSBU_NET_RELAY=127.0.0.1:39420 SSBU_NET_PROTOCOL=3 SSBU_NET_ROOM=rbtest SSBU_RB_NET=relay,1
```

## Logs and privacy

The launchers write `build\play.log`. For more network detail, set `SSBU_NET_LOG=1` before starting the game (`2` logs every call). Logs and the overlay can show player names, folder names and internet addresses, so read any excerpt before you share it. With Online mode, the lobby's game server also keeps your player name and ratings.

The public lobby's game server log names players by name, player ID and account tag: the first 8 hex digits of a SHA-256 of their account id. It never holds the account id itself or the login token. The account id is what logs a player in, so anyone who has it can play as them: keep `netplay_id.txt` to yourself.

## Reference: environment variables

| Variable | Meaning |
| :--- | :--- |
| `SSBU_NET_HOST=1` | Start a relay inside the game and join it (hosting a private room). |
| `SSBU_NET_RELAY=address[:port]` | Join the online lobby or the relay at this address. `lan`: join a private room hosted on this network, found by itself ([how](#on-the-same-network-no-address-needed)); `online_server.txt` takes `lan` too. |
| `SSBU_NET_ROOM` | The lobby code online, or the room name in a private room. Default `smash`, the public lobby. |
| `SSBU_NET_NAME` | The player name others see. |
| `SSBU_NET_PORT` | The relay's port. Default `39420`. |
| `SSBU_NET_UPNP=0` | Don't ask the router to open the port. |
| `SSBU_ONLINE_STUN=<host:port>` or `off` | When the router opens no port, the hosting game asks this STUN server (default `stun.l.google.com:19302`) how its relay looks from outside, and gives a room code for that address: it works with routers that keep the mapping for everyone. `off`: no STUN. |
| `SSBU_NET_BIND` | Limit which address the built-in relay listens on; used by local tests. A relay on `127.0.0.1` announces its room to this PC's loopback only. |
| `SSBU_NET_LAN=0` | Hosting, don't announce the room on the local network. |
| `SSBU_NET_LAN_PORT`, `SSBU_NET_LAN_TEST=1` | Local tests: the announcements' port (default `39501`), and announcements to `127.0.0.1` only, the looking game listening there. |
| `SSBU_NET_DIRECT=0` | Online, send all traffic through the lobby. `OpenSmash.exe` sets it when `online_direct.txt` says `off`. |
| `SSBU_NET_RESCUE=0` | When a direct connection was tried and did not open, and the lobby then hears the game no more, the game goes back to it on a new connection within a few seconds and keeps its room. `0`: it does not, and the room is lost. |
| `SSBU_NET_SEND_ERRORS=0` | Don't say in the log when the system refuses to send a packet (the first one of each reason is said, without any address). |
| `SSBU_NET_ROOMS_RELAY=1` | On the official lobbies, the same as **Always use the relay** (`online_rooms_relay.txt`: `on`, or no file). `0`: rooms and arenas go direct when they can, whatever the file says. |
| `SSBU_NET_PROTOCOL=3` | Being tried out: join the lobby in netplay version 3, which has the [room browser and matchmaking](#room-browser-and-matchmaking-being-tried-out). A lobby of version 2 says no, and the game joins it in version 2. `2`, the default, is version 2 only. Without it, `online_protocol.txt` decides (`3` or `2`; the settings' **Online → Netplay version** writes it). Hosting a private room is always version 2. |
| `SSBU_NET_UPNP=0` | Leave the router alone: no UPnP for a hosted room, and online no port mapping (UPnP, NAT-PMP, PCP) of the game's port. |
| `SSBU_NET_TEST_NAT=1`..`4`, `SSBU_NET_TEST_BLOCK=<seconds>` | Local tests: a router simulated in the game, `1` one that keeps the port and lets in only what comes from where it sent, `2` one that changes ports for every destination (at random), `3` the same in turn, `4` one that lets in anything from an address it sent to; or cut direct paths that many seconds after the start. `SSBU_NET_TEST_LOSE=<seconds>[,<seconds>]` or `=@<file>`: every direct packet is lost from the first time to the second, or while the file exists, and nobody is told. `SSBU_NET_TEST_UPNP=1`: that router forwards the game's port. `SSBU_NET_TEST_LEARN=0`: no address learnt from a player's hellos. `SSBU_NET_TEST_GATEWAY=<ip:port>`: the PCP / NAT-PMP gateway to ask (no UPnP). |
| `SSBU_NET_TEST_SAVE_ROOM=<file>`, `SSBU_NET_TEST_ROOMS=<file>[,<n>]` | Local tests of the Rooms List: a host writes its room's network to the file once a second; a game given that file also finds n rooms made from it at every scan (default 15, up to 24; `clone[,<n>]` copies the first room really found). They can't be joined. |
| `SSBU_NET_LOG=1` / `2` | Network logging: a summary, or more detail. |
| `SSBU_RB_NET=relay[,<player>[,<delay>,<frames>]]` | With `SSBU_RB=1`: rollback netplay's messages through this netplay connection. `<player>`: `auto` (by address in the room), `0`-`3`, or `-1` (the host gives one). With no `<delay>`, the host chooses it from the measured round trip at the start, with the same rule as Online matches (below) (before 2026-11-24 it was a fixed 2, which waited for the other player's pads almost every frame on a long trip). See [above](#rollback-netplay-through-the-lobby-or-a-private-room). |
| `SSBU_RB_NET=online[,<delay>]` | The game's own matches with rollback: Quickplay ([Rollback in Online mode](#rollback-in-online-mode)) and Local Wireless rooms ([Rollback in Local Wireless rooms](#rollback-in-local-wireless-rooms)); the players and their numbers come from each match. The default for a game started with `--online`. |
| `SSBU_NET_PING=0/1` | The ping and the input delay on screen in online rollback fights, and the room's ping list ([Rollback in Online mode](#rollback-in-online-mode)). Default `1`; over `display.ini`'s `net_ping`, which the launcher's **Ping in online fights** writes. |
| `SSBU_NET_PING_STEADY=0` | The pings as before 29 December: the room's list also while a rollback match loads and as soon as its fight ends, the icon moving with the number's digits. On by default: from a match's set-up to its end the ping has one place, and the log says how often it changed (`ping overlay: place changed 0 times`). |
| `SSBU_RB=0` | No rollback: the game's own netcode for every match, also when started with `--online` (as **Online > Rollback netcode** off). `SSBU_RB_NET=off` keeps the savestates but no rollback netplay. |
| `SSBU_NET_PENALTY=game` | Tests: the game's own online penalty and its temporary bans, as the game has them. Unset (the default), the penalty is off: no ban, its records dropped, `[net] penalty:` lines in the log (`SSBU_NET_PENALTY_LOG=0`: none). `SSBU_NET_PENALTY_TEST=<n>[,<frames>[,<kind>]]` adds n records of that kind (default 6, "disconnected") once, that many menu frames (1800) into an online start, and logs what the game's own check and OpenSmash's say. |
| `SSBU_ELITE_SMASH=game` | Tests: the game's own Elite Smash checks. Unset (the default), Elite Smash is off: no Elite badge, popup or button, no Elite notes, no Elite matchmaking, no Elite rows in the Records, whatever the server sends (OpenSmash has mastery points; ranked play is SSBU Arena's). |
| `SSBU_MASTERY_TAG=0` | The Online results' tag shows the game's own number (its Global Smash Power) instead of your mastery points of the fighter you played, before and after the match. On by default; the points before come from the official lobbies with your account, the points added are what the match should earn (the lobby's own count, in the launcher, can add the first win of the day or apply its caps). |
| `SSBU_MASTERY_PANEL=0` | The Online character select's panel shows the game's own numbers (Global Smash Power) instead of your mastery points of the fighter under the cursor (row 1) and "---" (rows 2 and 3). On by default. |
| `SSBU_ONLINE_COUNTRY` | The country Online mode reports, as two letters such as `GB`. Default `US`. |
| `SSBU_ONLINE_SERVER` | `off` turns Online mode off. Otherwise the game server's address inside the lobby, `10.13.0.1:60000` by default; only for tests. |

Without a host or relay setting, the game stays offline. the launcher's Offline lobby setting clears both; `OpenSmash.exe` takes the relay from `online_server.txt`; the host and join launchers set their own.
