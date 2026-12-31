# Test runs

[← Technical guide](TECHNICAL.md) · [Contributing](../CONTRIBUTING.md)

These switches make a scripted run of the game quicker and less dependent on the PC it runs on, and they are meant to make a fight repeat exactly. They are test aids, not settings for playing. Each one is off unless its environment variable is set, and with it unset the game runs exactly as before. They were ported from ssbu-recomp (`ssbu-recomp/tests/DEBUG_MODE.md` and `ssbu-recomp/fighter_sdk/fighter_host.c`). OpenSmash builds game version 13.0.5 only.

**Status: not yet run with the game.** The sequence parser, the step machine and the arithmetic of the speed and the movie count were tested offline on made-up input (`tests/test_test_runs.py`). So were the fight switches' logic and their hooks, on made-up guest memory (`tests/test_fight_test.py`), and the hash log comparison (`tests/test_fight_hash_diff.py`). The runtime files compile against the macOS shims. None of these switches has run with the game in OpenSmash, on any platform. Their Windows and Linux builds were not compiled either. This guide says what each switch is built to do. Where that rests on something ssbu-recomp measured, it says so. Each section ends with what a run still has to check.

| Variable | What it does |
| :--- | :--- |
| `SSBU_SPEED=<n>` | Fast-forward: one display refresh per frame shown, at n × 60 a second; `0` is uncapped. `1` or unset is normal pacing. |
| `SSBU_SEQ=<steps>` | Player 1's input as a sequence counted in the game's frames, not in seconds. Empty, or with no steps, it is the same as unset. |
| `SSBU_SEQ_LOG=<n>` | With `SSBU_SEQ`: logs the draw calls of the last frame shown every n polls, to find the ranges for `@draws`. |
| `SSBU_SEQ_KEYBOARD=1` | With `SSBU_SEQ`: the keyboard still plays. It is ignored otherwise. |
| `SSBU_LAT_TRACE=<file>` | Each refresh, frame queued, frame shown, player 1's first pad read of each game frame and each change of their buttons, all tagged with the game's frame (a count of its frame ends), and for each picture shown the game frame that drew it ([`ipc_vi.c`](../runtime/ipc_vi.c), [`gpu.c`](../runtime/gpu.c)), Direct3D 11 and Vulkan. [`tools/latency_trace.py`](../tools/latency_trace.py) gives each picture's age (pad read of its frame to its present), how many frames it is behind, and the time from each press to the first present that shows it; run at normal speed, never with `SSBU_PRESENT_HASH` (its read-back waits for the GPU every frame). `--calibrate` finds the game's own part once from two deterministic Direct3D 11 runs with `SSBU_PRESENT_HASH`. Check: `SSBU_FRAME_INDEX=2` reads one frame (16-17 ms) older than 1. |
| `SSBU_FRAME_INDEX=0/1/2` | Which of the game's three window textures it draws into ([`hle_latency.c`](../runtime/hle_latency.c), the less-lag mods' "index mode"): 1 (default) one frame behind, 2 the game's own (two behind, one frame more delay), 0 immediate (slower: the GPU waits). |
| `SSBU_LOW_LATENCY=0/1`, `SSBU_LOW_LATENCY_HOLD=0`, `SSBU_LOW_LATENCY_HOLD_NET=0`, `SSBU_LOW_LATENCY_MARGIN=<ms>`, `SSBU_LOW_LATENCY_RB_MS=<ms>` | display.ini's `low_latency` (on by default) over the file; `HOLD=0`: hold only the refresh signal, not the buffer shown before (the game starts its frame when that buffer comes free, so the signal alone changes nothing: [`ipc_vi.c`](../runtime/ipc_vi.c)); the margin left for the graphics card (4 ms), measured against both queue times and (when `SSBU_VI_READY` is on) GPU-drawn times. With savestates the hold is taken only in a net fight (Online, a relay's, a direct link's; not run-ahead, not the menus); `HOLD_NET=0`: online the signal only (as before 2026-11-24, except that the rollbacks' timing below applies to it too). A frame that ran a rollback's catch-up is timed whole and kept `RB_MS` (10000) so the next rollback still fits before the refresh. |
| `SSBU_VI_READY=0/2` | A queued picture shown only once the game has drawn it ([`ipc_vi.c`](../runtime/ipc_vi.c)): on by default offline (outside a net fight) and in an Online match of rollback's (and for a few refreshes after a load); `0` off; `2` (tests) in every frame, so a relay pair runs it as an Online match does. |
| `SSBU_VI_ORDER=0` | The window buffers handed to the game lowest free first, as before 2026-11-24, instead of in turn (0 1 2 0 1 2, as the console does: [`ipc_vi.c`](../runtime/ipc_vi.c)). Lowest free first could start the other way round when two were free at once, and the game then drew every picture into the buffer shown a frame later (2 logic frames behind in `SSBU_LAT_TRACE`, +16.7 ms) for the rest of the fight. With `SSBU_LAT_TRACE`, `Q` lines end with the buffer queued and `S` lines with the buffers still queued and the buffer shown. |
| `SSBU_FRIENDS_URL=<url>`, `SSBU_FRIENDS_KEYS=<seconds>:<key>,...` | The friends server, and keys pressed on the game's friends screen ([Friends](FRIENDS.md)). Without the first, friends are off. |
| `SSBU_SWKBD=text:<text>` | The game's software keyboard (an arena's name, a room's comment) answered at once with that text, or with the game's own text when it is empty (`text:`): no text grid or dialog, for headless runs walked by `SSBU_SEQ`. `SSBU_SWKBD=dialog` (Windows, Linux) asks with a dialog box instead of the grid. |
| `SSBU_WEB=<url>` | Every plugin's offline web page (HDR's custom game modes, held R at a ruleset) answered at once with that URL, as if the page had gone to it (`http://localhost/hitfall-airdash`): no page of switches on the menu, for headless runs walked by `SSBU_SEQ`. |
| `SSBU_SEQ2=<steps>` | With `SSBU_SEQ`: player 2's input as its own sequence (same language, counted in player 2's polls; marks such as `@fight` are shared). Player 2 is connected as a Pro Controller and its pad is not read. Use it with `p2=human`. |
| (no `SSBU_SEQ2`, `p2=human`) | A pad connected on controller slot 2 plays player 2 in the debug match. With `tools/dev/fakexi.c` built as `xinput1_4.dll` beside a test exe it is a scripted XInput pad (`FAKEXI_GO`, `FAKEXI_MASK`): controller remaps can be tested without a pad. |
| `SSBU_SKIP_MOVIES=<n>` | Every movie's stream ends after n samples (`1` means 12), and the game ends the movie as it ends any movie. |
| `SSBU_HEADLESS=1` | The window is placed off every screen and never takes the focus, so a test run draws as usual without covering the desktop (Windows). |
| `SSBU_FIGHT_HASH=<file>` | One line per fighter per fight frame, with a running hash, to `<file>` (`1`: to the standard output). |
| `SSBU_DETERMINISTIC=1` | Meant to make the same input give the same fight: fixed random generators (the 9 script ones and, from 2026-11-03, the game's global one, whose state at the fight depended on how long the menus took; from 2026-12-24 also the stage's own seed and history, which a networked match's host sends), no extra logic frames, `SSBU_SEQ` counted in fight frames. `SSBU_DET_OFF=<mask>` turns parts off. |
| `SSBU_FIXED_SEED=<n>` | The clock reads and random bytes the game seeds its generators from come from n. |
| `SSBU_DEBUG_MATCH=<settings>` | The fighters, stage and rules of the match, whatever the menus chose. `SSBU_DEBUG_MATCH_LIST=<file>` takes one line per match. |
| `SSBU_DEBUG_END=<n>s` | The run ends after n seconds of fight (`<n>` without `s`: n fight frames). |
| `SSBU_DEBUG_FINAL=<first>[,<every>]` | The fighters get their Final Smash one at a time, in turn: the first at fight frame `<first>`, the next `<every>` frames later (600 without it), and round again after the last. Forced on all of them at the same frame, which a normal match never does, the scripts broke (a Mega Man status script stopped the game with Dark Samus and Isabelle in the match). Each one: its `FIGHTER_INSTANCE_WORK_ID_FLAG_FINAL` turned on (`WorkModule::on_flag`, what breaking a Smash Ball gives) and its status asked to be `FIGHTER_STATUS_KIND_FINAL` (`StatusModule::change_status_request_from_script`): the Final Smash starts there. For the [pipeline sweep](#the-pipeline-sweep). |
| `SSBU_FIGHT_SCENE=0` | A match that was left (from its pause menu, or by a lost connection) counts as a fight until the next one is loaded, as before. Unset, the game's scene is looked at twice a second while its fight flag is set, and another one for two seconds ends the fight for the renderer's shader threads and cache saves (Vulkan) and for a pre-release's line of that fight (`perf_fights.jsonl`). |
| `SSBU_CHARACTERS=<folder>` | New fighters: each `<folder>\<name>\fighter.json` is a fighter of its own (kind 0x5E on), playable with `SSBU_DEBUG_MATCH=p1=<name>`. With `SSBU_FIGHTER_BIN` (its script libraries) and `SSBU_MODS` (the registry's components). Unset, nothing changes. |
| `SSBU_NET_RELAY=eos` | (Epic Online Services, gone in OpenSmash 0.5.0) The official lobby, as `auto` is. `SSBU_EOS`, `SSBU_EOS_FIRST`, `SSBU_EOS_WAIT`, `SSBU_EOS_DIRECT`, `SSBU_EOS_RELAY` and `SSBU_EOS_HUB_*` mean nothing any more; for "no direct path from the start" use `SSBU_NET_TEST_BLOCK=0`. |
| `SSBU_RESULTS_LOBBY=<host:port>` | The lobby each match played online is reported to (`POST /match/played`, its count of matches played: `net_results.c`, the lobby's `matches.py`). Default the official lobby the game plays on (its lobby or a private room on its relay; nothing on a server of the player's own); `off` sends nothing. Online test runs on the official lobby report to it too: set `off` or a local lobby there; tests: a local lobby. (Before 0.5.0, over EOS, also the player's GSP records and ranked statistics: gone with EOS.) |
| `SSBU_NET_SIM=<ms>[,<loss %>[,<jitter ms>]]` | A slow, lossy link, tests only. With the rollback link (`hle_rb_link.c`, `hle_rb_relay.c`): every rollback message held that long after it arrives, that share lost, up to `<jitter>` ms more on each. |

`SSBU_INPUT` (buttons on a timetable in seconds) is unchanged, and it still adds to player 1 when `SSBU_SEQ` is set.

## `SSBU_SPEED`

Normally the vsync thread gives the game 60 refreshes a second whether or not a frame is ready ([`ipc_vi.c`](../runtime/ipc_vi.c)). The game counts those refreshes and runs extra logic frames when it sees it has fallen behind, so a slow PC plays a slightly different game than a fast one.

With `n` other than 1 there is no refresh clock:

- **One refresh per frame shown.** The vsync thread waits for the frame the game queues, shows it and then gives exactly one refresh. The game should then step one frame per frame shown, however fast or slow the PC is. ssbu-recomp measured that at 4× and uncapped: 600 game steps per 600 frames shown. It also waited for the game to count each refresh, which this runtime does not do yet (see below).
- **No refresh without a frame.** While the game queues nothing (a load, a shader compile), it gets no refresh, however long that lasts. A refresh there would count as a dropped frame and run an extra logic frame. ssbu-recomp gave none either, and the game still booted to a fight at 2×, 4× and uncapped.
- **The pace is n × 60 frames a second at most** (`0`: as fast as the game draws, which can be slower than 60). After a stall such as a load, there is no burst to catch up.
- **Frames are shown at once.** They are not held to the monitor's refresh: Direct3D gets the tearing flag where the swap chain allows it, and macOS turns off the display sync.
- **The game's own waits in seconds don't speed up.** ssbu-recomp found that the movie's pre-roll and the loading threads take four times as many frames at 4×. Wait for screens with marks and `@draws`, not with counts of ticks.
- **A line a second:** `[display] speed: 240 frames shown in the last 1.00 s (240 a second)`. During a load it says 0 frames.

What it does not guarantee: the game counts refreshes on a thread of its own and compares the count at the end of each frame. If that thread runs late, one frame can still see two refreshes and run two logic frames. ssbu-recomp waited until the game had counted each refresh; this runtime does not read that count yet. The deterministic mode ([`SSBU_DETERMINISTIC`](#ssbu_deterministic)) removes those extra steps.

**Audio is not touched.** The sound device still sets the pace of the game's mixer ([`ipc_audio.c`](../runtime/ipc_audio.c)), so the sound does not speed up with the picture. OpenSmash has no switch to mute it (`SSBU_AUDIO` only picks the Windows output; ssbu-recomp's scripts used an `SSBU_AUDIO_MUTE` that OpenSmash doesn't have). Turn the volume down.

Not yet checked in a run:

- that boot reaches the menus and a fight at 4 and at 0 on Windows, macOS and Linux;
- that boot doesn't stall without refreshes. If the speed lines say 0 frames for good, the game is waiting for a refresh before it draws, which ssbu-recomp never saw: please report it;
- the rate in the speed lines;
- whether Direct3D without tearing support still runs faster than the monitor.

## `SSBU_SEQ`

ssbu-recomp found that the game reads player 1's controller once per frame (`ssbu-recomp/runtime/nnhid.c`). That has not been checked in OpenSmash yet. Each read (a *poll*) moves the sequence on by one *tick*. A hook can change that: `input_seq_set_steps` in [`input_seq.h`](../runtime/input_seq.h), which [`SSBU_DETERMINISTIC`](#ssbu_deterministic) uses to count fight frames instead. Fight frames stop while the game is paused, so after 30 polls of a pause the count goes back to one tick a poll, and a sequence can work the pause menu (and its camera controls) and resume.

Steps are separated by spaces or new lines, and `#` starts a comment that runs to the end of the line. Keys are the names `SSBU_INPUT` takes, joined by `+`: `A B X Y L R ZL ZR PLUS MINUS LEFT UP RIGHT DOWN LSTICK RSTICK`, and `SLEFT SUP SRIGHT SDOWN` for the left stick.

| Step | Meaning |
| :--- | :--- |
| `<n>` | Nothing for n ticks. |
| `<n>:<keys>[/<h>]` | Nothing for n ticks, then the keys for h ticks (8 if not given). |
| `@<mark>` | Wait until the mark has been raised (marks are listed below). |
| `@draws:<lo>-<hi>[/<n>]` | Wait until every frame shown has had lo to hi draw calls for n ticks in a row (20 if not given). A screen can be recognised by its draw count, whatever the loading time was. |
| `@until:<lo>-<hi>[/<n>]:<keys>[/<p>]` | Press the keys for 8 ticks until the draw count has been in range for n ticks in a row. The first press comes at once and the next p ticks after it began (200 if not given), each on a tick when the count is out of range. A press under way is finished first. |
| `@untilmark:<mark>:<keys>[/<p>[/<h>]]` | Press the keys for h ticks (8 if not given), at once and again every p ticks (200 if not given), until the mark has been raised. A press under way is finished first. |

ssbu-recomp found that `@until` can race a movie cut short: a press that lands just as the next screen appears can pass that screen too. With `SSBU_SKIP_MOVIES`, wait for that screen with `@draws` instead, as the example below does.

What the step machine does (tested offline on made-up sequences):

- **Exact counts.** A wait step ends on the tick its condition is met, and the next step starts on the tick after. Holds are exact: `0:A/3 2:B` is A on ticks 1-3, nothing on 4-5, then B on 6-13.
- **A sequence that doesn't parse stops the game at start**, naming the step and what is wrong with it. An empty `SSBU_SEQ`, or one with nothing but spaces and comments, is the same as unset: the log says so and player 1 plays as usual.

What the runtime does around it (not yet run with the game):

- **Player 1 is the sequence's.** Player 1's pad is not read, and player 1 is connected as a Pro Controller throughout. The keyboard plays for nobody unless `SSBU_SEQ_KEYBOARD=1`. Players 2-8 keep their pads, so unplug them for a run that has to repeat exactly.
- **Marks:** `movie` when a movie's stream is opened, `module:<name>` when the game has loaded that module (the name its `[ro] loaded` log line gives), and `fight` at the first battle frame (the frame line is watched for it whenever `SSBU_SEQ` is set, as with `SSBU_FIGHT_HASH` or `SSBU_DETERMINISTIC`), with `fight:<n>` for the n-th fight of the process: `fight` stays raised after the first, so a second fight is waited for with `@fight:2`. Up to 512 different marks are kept; past that the log says a mark was not kept, and a step waiting for it waits forever.
- **Draw counts** are the draw calls the GPU ran for each frame shown. They are not the same numbers as ssbu-recomp's, which counted at a higher level, so its ranges don't carry over: use `SSBU_SEQ_LOG` to find yours. With `SSBU_GPU_THREAD=0` they are approximate.
- **The log** has one line per press and per wait that ends: `[seq] poll 812: tick 812, step 3 (60:A): keys for 8 ticks`.

Not yet checked in a run:

- that player 1 is polled once per frame: count the polls against the frames shown;
- that the `movie` and `module:<name>` marks appear;
- that `SSBU_SEQ_LOG`'s draw counts are steady on a still screen;
- that a pad in slot 0 and the keyboard are ignored.

## `SSBU_SKIP_MOVIES`

After n samples (12 when n is 1) a movie's stream reports that it has no more data. The game should then end the movie through its normal end-of-stream path, as it did in ssbu-recomp. ssbu-recomp only tried this on the opening movie. It also found that an end before any sample is not one the game gets through, which is why the default is 12 and not 0. The count starts again when the game seeks the stream: it does that when a movie started late, and samples it read before the seek are no use to it.

It works on the movie library's `movie::Extractor` vtable in `subsdk0` ([`hle_movie_skip.c`](../runtime/hle_movie_skip.c)). If that vtable is not as expected, the log says so and movies play as usual.

**A known gap, which matters on a busy PC.** On a late start, the game can seek the stream while its player is still being prepared. By then the stream may already have ended after its 12 samples. The game's decoders have taken that end and offer no more input, so the movie waits forever and the title screen never comes. ssbu-recomp saw this in about 1 boot in 4 when two games booted at once. It fixed it by having its own decoders take inputs again after such a seek. Here the decoders are the game's own, so that fix is not possible. The log says when such a seek happens. On a machine that runs several games or jobs at once (CI), use a larger count: `SSBU_SKIP_MOVIES=120` should let the movie start playing before its stream ends. That is an inference from ssbu-recomp's analysis, not a measurement.

Not yet checked in a run:

- that the log says the `movie::Extractor` vtable was taken, not that movies are left alone;
- that the opening movie ends and the title screen comes, at 1 and at 120;
- how often the seek after an early end hangs here, on repeated boots of a busy PC.

## `SSBU_FIGHT_HASH`

One line for each fighter at each of its fight frames, written to the file, or to the standard output with `1` ([`hle_fight_test.c`](../runtime/hle_fight_test.c)). A fight frame is one call of the fighter's frame line, `lua2cpp::L2CFighterCommon::sys_line_system_control_fighter`, which the game runs for every fighter once a frame before its status scripts. The hook runs before that function, through its wrap by exported name ([`hle_each_frame.c`](../runtime/hle_each_frame.c), the frame hooks that rollback shares), so it holds wherever `lua2cpp_common` is loaded. The line is written as the frame line starts, so it shows the state the previous frame left. A made-up line:

```text
F 1200 e 0 st 1a mot 7fb997a80 mf 41200000 x c1a40000 y 00000000 dmg 41a80000 rngcalls 3124 rng 5e1d02a7 H 3c41f0a2d7b1e9c4  (-20.500 0.000 frame 10.00 21.00%)
```

- `F`: the fighter's fight frame, from 1 at its first call.
- `e`: its entry id (its player slot), the work variable `FIGHTER_INSTANCE_WORK_ID_INT_ENTRY_ID`. ssbu-recomp read that constant's value from a table its build made. Here it is asked of the game (`lib::lua_bind_get_value<int>`), and the log says whether that worked. If it didn't, `e` is -1 on every line, as in ssbu-recomp without its table.
- `st`, `mot`, `mf`: the status kind, the motion (a Hash40) and the motion's frame. `x`, `y`: the position. `dmg`: the damage percent. They come from the game's own `app::lua_bind` getters. Floats are written as their bits, so a difference in the last bit shows.
- `rngcalls`, `rng`: the 9 script random generators that `app::sv_math::rand` draws from (20 bytes each: 4 state words and a call count). The line has the sum of their call counts and their FNV-1a hash, folded to 32 bits.
- `H`: a running FNV-1a over everything logged so far, with the generators' whole hash. Two logs that agree on `H` at a line agree on every line before it.
- The part in brackets has the same numbers, for reading.

The line, its fields and their order are ssbu-recomp's, so logs of both can be compared. Lines are written out to the file every 64 fight frames, and when `SSBU_DEBUG_END` ends the run. To the standard output, each is written out as it is made, so that no other line of the log lands in the middle of one (on Windows the standard output is not line-buffered). A run stopped another way can leave its last line cut; [`fight_hash_diff.py`](#comparing-two-logs) leaves that line out. Every 300 fight frames of the first fighter, the log has a line with each generator's call count, how many fight frames each poll of player 1 saw, and how many dropped refreshes the game reported.

The first call of a fighter's frame line in the process is the **first battle frame**. The log says so, with the generators' state before it, and `SSBU_SEQ`'s mark `fight` is raised there. Up to 8 fighters of a fight are followed. A fighter not seen yet once a fight has ended (the game's ready-go cleared) starts the next fight (the next match, a sudden death): the list starts again, with that fight's own first battle frame, marks and fixed generators, and its frames count from 1 again. The fight's own fighters on the results screen are not a new fight.

What ssbu-recomp measured: its test for fighter mods compared two runs in the deterministic mode, an unedited copy of a fighter against the fighter it was copied from. Their hash logs were the same line for line, the random generators included (`ssbu-recomp/docs/NEW_FIGHTER.md`).

Not yet checked in a run:

- that the frame line is wrapped: hash lines appear from the first battle frame;
- that the entry id is found (the log's `FIGHTER_INSTANCE_WORK_ID_INT_ENTRY_ID is` line) and that `e` is 0 for player 1 and 1 for player 2. The mangled name of `lib::lua_bind_get_value<int>` was written by hand, not read from the game;
- that position, damage and status change as the fight goes;
- that the generators' address (`SCRIPT_RNG_ROOT` in [`game_addr.h`](../runtime/game_addr.h)) leads to 9 generators whose call counts go up in a fight;
- what the hook costs at normal speed.

## `SSBU_DETERMINISTIC`

Three things make two runs of a fight differ even with the same input. This switch removes each of them ([`hle_fight_test.c`](../runtime/hle_fight_test.c)):

- **The script random generators** are set to a fixed state at the first battle frame: ssbu-recomp's numbers, with every call count 0. Whatever happened in the menus, the fight starts from the same random numbers. With them the game's global generator (at the match set-up and at the fight's first frame) and the stage's own seed and history, from which a stage that changes picks its changes. The rollback loop mode (`SSBU_RB_NET=loop`) also presses nothing in the first 12 logic frames. One thing stays with the clock: on a loaded PC a fight's first logic frame can be a double one (`fight starts at logic frame 2` in the log): such a run differs from frame 0, repeat it.
- **No extra logic frames.** At the end of each frame, the game's graphics module compares the game's refresh count with the count at the last frame, and reports the difference as dropped refreshes. The game then runs that many extra logic frames on the same pad sample. How many depends on when the game's counting thread ran, which is wall time. The hook on that function (`FRAME_END` in [`game_addr.h`](../runtime/game_addr.h)) clears the report after each call, for the whole run.
- **`SSBU_SEQ` counts fight frames.** From the first battle frame on, each poll of player 1 moves the sequence on by the number of fight frames the first fighter has run since the last poll. That can be 0, 1 or more. A step then lands on the same fight frame in every run. After the fight (the game's ready-go flag cleared), each poll is one step again until the next fight.

`SSBU_DET_OFF=<mask>` turns parts off, to see which of them a difference comes from: 1 leaves the generators alone, 2 keeps counting polls, and 4 leaves the dropped refreshes. `SSBU_DETERMINISTIC=0` is the same as unset. ssbu-recomp also seeded the generators from an online match's agreed seed; that is online play, and it is not ported.

What ssbu-recomp measured, without this mode: the same scripted match was not the same fight twice, even at normal speed. From the first battle frame to the end of the match took 2960 frames in one run and 2280 in another, and the fight went apart after about 15 seconds with the same seed (`ssbu-recomp/tests/DEBUG_MODE.md`). The frame line ran 510 times in one run and 605 times in another during the same 462 polls after the first battle frame, which is why the sequence counts fight frames. The generators and the frame end are from ssbu-recomp's reading of the game. With the mode on, the two runs of its fighter-mod test gave the same hash log (see [`SSBU_FIGHT_HASH`](#ssbu_fight_hash)).

Not yet checked in a run:

- that two runs give the same hash log: [the Phase 2 gate](#the-phase-2-gate-the-fight-hash-across-two-runs);
- that the log says the generators were set at the first battle frame, and that the 300-frame lines (with `SSBU_FIGHT_HASH` set) count their calls up from 0;
- that `FRAME_END` is the function ssbu-recomp described, in 13.0.5: the 300-frame lines should count dropped refreshes at `SSBU_SPEED=0`;
- that the sequence follows fight frames: the 300-frame lines say how many fight frames each poll saw.

## `SSBU_FIXED_SEED`

Where the game seeds its random numbers from the clock or from random bytes, they come from n instead ([`hle_fight_test.c`](../runtime/hle_fight_test.c)). Any value that is not empty turns it on, `0` too. n is read by `strtoull` (`0x` for hex), and a value that is not a number counts as 0.

- **Clock reads.** ssbu-recomp found four clock reads whose results the game turns into Mersenne-twister seeds: two of the tick count and two of the time of day. `CLOCK_READ_1` to `CLOCK_READ_4` in [`game_addr.h`](../runtime/game_addr.h) are their return addresses. There, `nn::os::GetSystemTick` and its C name `nnosGetSystemTick` (each wrapped by its exported name) give 0x123456789, and the time of day (`hle_env.c`) gives 1700000000. If the SDK has the two names on one function, that function gets both wraps, one inside the other, and they answer alike. Every other clock read is untouched. The log says the first time each of the four gave its constant.
- **Random bytes.** `nn::os::GenerateRandomBytes` (wrapped by its exported name) and `nn::crypto::GenerateCryptographicallyRandomBytes` (`hle_offline.c`) fill their buffers from a splitmix64 stream that starts from n, as ssbu-recomp's did. The log lists the first 16 calls.
- **The kernel's entropy** (`svcGetInfo` 11, in `kernel.c`) is a function of n and the sub-id. That part is OpenSmash's own: here the SDK's code runs as the game's, where ssbu-recomp replaced those SDK functions.

What ssbu-recomp found: it fixed the random bytes so that a scripted match meets the same random stage and CPU fighter in every run, and it found the clock reads by logging every clock read's caller. A fixed seed alone did not make the fight repeat: the fight still went apart after about 15 seconds (`ssbu-recomp/tests/DEBUG_MODE.md`). That is what `SSBU_DETERMINISTIC` is for.

Not yet checked in a run:

- that the four clock reads happen and give their constant (the log's `fixed seed: the clock read at` lines);
- that two runs list the same first 16 random-byte calls, with the same callers and sizes;
- that the game still runs normally with the entropy fixed: what it does with it was not looked at.

## `SSBU_DEBUG_MATCH`

Sets the fighters, stage and rules of the match, whatever the menus chose ([`hle_fight_test.c`](../runtime/hle_fight_test.c)). The menus still have to be walked to the fight, with `SSBU_SEQ`: they only confirm. When *Ready to fight* is confirmed, the game builds each player's record of the match from that player's choice on the select screen (`PLAYER_RECORD_BUILDER` in [`game_addr.h`](../runtime/game_addr.h)). The hook changes the choice just before the game's function runs, so the record and everything that follows from it are the game's own work. The stage choice is changed at the same time, when player 1's record is built.

Settings are separated by commas. A setting left out keeps what the menus chose. Set but empty (`SSBU_DEBUG_MATCH=`), it is off, as every switch here is.

| Setting | Meaning |
| :--- | :--- |
| `p1=<fighter>`, `p2=<fighter>` | Player 1's or player 2's fighter, by the name in its `ui_chara_` id: `mario`, `donkey`, `kirby`, ... |
| `p3=<fighter>`, `p4=<fighter>` | Two more CPU players. A player 3 or 4 that the menus didn't make a CPU becomes one, with player 2's choice and its own colour. |
| `c1=<0-7>` ... `c4=<0-7>` | A player's costume (its colour on the select screen, `c00` to `c07`), as ssbu-recomp's `c1`..`c8`. |
| `p2=cpu`, `p2=human` | Player 2's type. |
| `cpu=<1-9>` | The CPU players' level. |
| `stage=<name>` | The stage, by the name in its `ui_stage_` id: `end`, `battle_field`, `mario_castle64`, ... `fd` and `final_destination` mean `end`; `battlefield` means `battle_field`. |
| `form=normal`, `form=battlefield`, `form=omega` | The stage's form. |
| `stock=<n>` | The stocks, in a stock match. |
| `items=on`, `items=off` | The rule's item appearance (2 or 0). |
| `hazards=on`, `hazards=off` | A flag byte that the stage's set-up takes. |
| `time=<minutes>` | The time limit (the match block's `+0x48`, in frames). |
| `tag1=<n>` ... `tag4=<n>` | The player plays with the save's name tag n (1: the list's first slot, 0: none; out of 0-60: none), as if picked on the select screen: the panel's `+0x214` (slot + 1) and, on a human's panel, `+0x450`. The tag brings its own controls (#152). The log line `name tag <a> from the screens, <b> played` gives both. Ignored in a networked match, whose tags come from the rollback handshake. |

The ids are worked out from the names (the Hash40 of `ui_chara_<name>` or `ui_stage_<name>`), so no list of fighters or stages is kept here. What the game does with a name it doesn't have was not tried. ssbu-recomp's log also named the fighter kind numbers from a bindings file of the game's. That table is game data and is not ported, so the log gives the numbers the game wrote.

The log has a line for each player record, and a line at the game's ready-go with what the match block holds: both fighters' kinds, player 2's type and CPU power, the stage id, form and hazards, and the stock and item rules.

`SSBU_DEBUG_MATCH_LIST=<file>` has one line of settings per match. Each new match set-up in the process takes the next line. A line's settings add to those before it, a blank line keeps the match as it was, and at the end of the file the last match stays. With `SSBU_DEBUG_MATCH` set too, it comes first and the list's lines add to it.

What ssbu-recomp measured (`ssbu-recomp/tests/DEBUG_MODE.md`): three matches set this way, with their fighters, CPU levels, player 2's type and stage in the match block at the game's ready-go. Each ran 1300 fight frames to a normal exit. The form was shown only by the stage id changing with it, and `stock=1` by its effect: the match ended after one KO. Players 3 and 4 got the fighters asked for. Three fights in one process with a list worked. Not verified there: that items then appear, and what the hazards byte does.

Not yet checked in a run:

- that the log has a record line for each player, and a ready-go line with the fighters, stage and rules asked for;
- that the stage choice and the match block are where ssbu-recomp found them, in 13.0.5 (`STAGE_CHOICES`, `STAGE_CHOICE_INDEX`, `STAGE_HAZARDS` and `MATCH_BLOCK` in [`game_addr.h`](../runtime/game_addr.h));
- players 3 and 4, a list of several matches, `items` and `hazards`.

## `SSBU_DEBUG_END`

`<n>s` ends the run after n seconds of fight, which is n × 60 frames; `<n>` ends it after n frames ([`hle_fight_test.c`](../runtime/hle_fight_test.c)). The frames counted are frames shown while the game's ready-go flag is up (in the game's FighterManager, where ssbu-recomp found it), and the count starts again at each fight. With `SSBU_SPEED` or `SSBU_DETERMINISTIC` set, a frame shown should be one game frame. When the count reaches n, the log says `[fight] SSBU_DEBUG_END: <n> fight frames at frame <m> shown: the run ends`, the hash log is written out, and the program ends with exit code 0, the way it does when its window is closed: `ExitProcess`, which runs no `atexit` handlers or libraries' destructors while the game's threads are still running mid-fight (on Linux and macOS the netplay relay's port mapping is removed first, if it made one). The log also has a line when each fight starts and ends.

What ssbu-recomp measured: runs ended this way at the count asked, with exit code 0. That was 1300 fight frames for each of the three matches above, and 1200 for the third fight of a list run (`ssbu-recomp/tests/DEBUG_MODE.md`). ssbu-recomp ended as a closed window does, as here.

Not yet checked in a run:

- that the run ends at the count asked, with that line and exit code 0, on each OS;
- that the ready-go flag is down in the menus and up in a fight (the log's `fight 1 on` and `fight off` lines).

## `SSBU_CHARACTERS`

New fighters, each a folder `<folder>\<name>` with a `fighter.json` (`name`, `donor`: the game's fighter it is built on, `dll`: its scripts) ([`hle_fighter_registry.c`](../runtime/hle_fighter_registry.c)). Read at start: kinds from 0x5E on in name order, one script module each (`lua2cpp_<name>`, a module with no NRO: the donor's code with the library's scripts in its dispatch table), and the game builds every path of the fighter with its own name (`fighter/<name>/c00`, `fighter/<name>/param/vl.prc`, `sound/bank/fighter/se_<name>_c00.nus3bank` ...). `SSBU_FIGHTER_BIN=<folder>` takes `<folder>\<name>.dll` before the folder's own library; `SSBU_MODS` defaults to `registry_bin\` beside the program (the registry's components: the kind and roster DLLs). With the variable unset the game runs as before.

A path the game's data has under the new name - a file, a directory (a load group: `fighter/<name>/c00`, `cmn/ai`, `c00/camera`) or a folder of the search tables (`fighter/<name>/motion/body/c00`, `effect/fighter/<name>`) - is the fighter's own; any other falls back to the donor's path. The log has one line per path: `[registry] path asked: fighter/waluigi/c00 (...) -> OWN directory of waluigi in the data`, or `... -> DONOR FALLBACK: fighter/dolly/c00`. The paths get into the data as a mod: `python tools/fighter_mod.py <folder>\<name> --tree <tree> --apply` puts the folder's data files into `<tree>/mods/<name>` with a `config.json` of `{"new-fighters": {"<name>": "<donor>"}}`, and `tools/mods.py apply` copies the donor's directories under the new name with the folder's files in the donor's place (`Table.clone_fighter`; a file named `0x<hash40 of its name>.<ext>` is taken by that hash). Give `--tree` a tree of your own: `apply` rewrites its `dump/modules/romfs.cfg`. mods.py needs a RomFS whose tables come after data.arc (the installer's); one made from an extracted romfs folder with its tables first has to be laid out again first.

Two more steps for a fighter's folder:

- **Its effects' shaders before its first match**: `fighter_mod.py ... --shaders` (or `python tools/shader_aot.py --files <folder> --tree <tree> --warm`) compiles the GPU programs of the folder's effect files into `<tree>/dump/shadercache` and dates them now, so the start's prewarm makes them. Without it a new fighter's effects compile while its first match loads: a freeze, and the effects not drawn until they are ready (the log's `skipped (N shader)` draws). Waluigi and Phantom Ganon: 385 programs, 276 of them in no cache before.
- **A skin made for the donor**: `python tools/fighter_skin.py <skin mod> <folder>` copies a skin mod made for the donor (`fighter/ganon/...`, `sound/bank/fighter_voice/vc_ganon_cNN`, `ui/replace/chara/chara_N/chara_N_ganon_NN`, `effect/fighter/ganon/ef_ganon_cNN.eff`) into the folder under the fighter's name, every colour; the colours' effect file, when they all have the same one, becomes the fighter's own effect file; a file the folder had under its name's hash is replaced; the mod's author goes into `fighter.json` `"credits"`. The folder stays local (the mods' authors' terms).

What was run (2026-11-03, 13.0.5, gate2 sequence, `SSBU_DETERMINISTIC=1 SSBU_FIXED_SEED=1`, `p2=donkey,p2=cpu,cpu=3,stage=end`): Waluigi (donor `dolly`) with his folder as a mod - all 21 paths asked are his own, 0 fallbacks; his model, portrait and stock icon in the fight; two runs with the same fight hash over 42,034 lines. A Mario copy (`n3test`) on the unmodded data and Mario on the modded data without the variable both give Mario's fight hash.

## More fighters than the select screen holds

The game's select screen has 91 tiles (13 x 7) and its own fighters fill 87. When the turned-on mods add more
(OpenSmash's new fighters, `config.json`'s `new-fighters`; Skyline plugins' select-screen entries, `dump/skyline/csk.json`),
`tools/mods.py apply` makes the screen's layout and table for 91 + that many tiles ([`tools/css_layout.py`](../tools/css_layout.py),
kept in `dump/mods/select_screen`; `python tools/css_layout.py plan <n>` shows the rows and tile size for n tiles) and
[`runtime/hle_select_screen.c`](../runtime/hle_select_screen.c) hides the tiles past 91 that the rows do not use. A mod with its own
`chara_icon_arrangement.prc` is used as it is. `SSBU_CSS_LOG=1` logs the layout's tiles and each grid (`[css] grid: 143 tiles
of 147, rows 16 16 16 .., size 17`); more fighters than the layout holds are left off with a `[css] WARNING` instead of the
game's abort. `SSBU_CSS_FIT=0` leaves the hook out. For a test with many tiles without as many fighters: the roster
component's `N3_ROWS=<n>` (copies of a donor's row, `ssbu-recomp/mods/mods_n6_src/n6_roster.cpp`) with a screen made by
`python tools/css_layout.py make --tiles <t> --out <tree>/mods/<name>`.

## The Vulkan renderer's switches

The Vulkan back end ([`gpu_vk.c`](../runtime/gpu_vk.c)) is chosen with `SSBU_RENDERER=vulkan` (or display.ini's `renderer`). These switches are for testing it; unset, each leaves the renderer as a player has it.

| Variable | What it does |
| :--- | :--- |
| `SSBU_VK_WARM=0` | No warm start: nothing is made from the warm list when the game starts, so every pipeline is made at its first draw, as on a first run. The list is still kept up to date. |
| `SSBU_VK_WARM_GROUPS=0` | The warm start without its groups (`media/vulkan_pipelines.groups`): the first frame waits for every listed pipeline, as before the groups. |
| `SSBU_SHADER_MATCH_WAIT=<s>` | The longest a match being set up waits, before it loads, for its pipelines (the warm start's groups: its fighters', its stage's and its stage pairs, any fight's; its fighters' `maybe` groups after those, `SSBU_SHADER_MATCH_PERHAPS=<s>` more at most, default 8, and 2 of those for the records any match may draw); default 30, `0`: no wait. |
| `SSBU_RB_LINUX=0` | Linux: rollback netplay off, the game's own netcode. On by default there since 0.6.4, as on Windows, where the kernel is 6.7 or newer; `=1` turns it on with an older one too. |
| `SSBU_RB_LOAD_APART=0` | Linux, Vulkan: a rollback's load waits until the frame just drawn has left the GPU's queue, as before and as on the other systems. Unset, that frame goes on beside the load with copies of its own (`runtime/linux/gpu_apart.inc`); the log's "apart:" line counts them. `2`: on, and the reads whose memory had been written again are counted. |
| `SSBU_RB_SETTLE_RUNS=0` | A rollback's load gives back and commits again the guest's pages one at a time, as before, not in whole runs. On Linux the runs are the default; elsewhere `=1` turns them on. |
| `SSBU_VK_SAVE_SAME=1` | The driver's pipeline cache is written again after a match although nothing in it is new, as before (some 350 MB each time). |
| `SSBU_HEAP_TRIM=0` | Linux: what the clean-up before a fight frees (the pipeline cache, older matches' pipelines) stays with the C library, as before, instead of going back to the system (`malloc_trim`, only in the first 3 s of a match's loading). |
| `SSBU_TEX_SCAN=0` | The Vulkan renderer decodes a whole sRGB block-compressed texture above 512 texels a side to learn whether it has clear texels to mend, as before, instead of looking at its blocks' alpha endpoints first. |
| `SSBU_VK_INFOS=0` | The stored descriptions of the shader programs (`gpu_shader_info.h`) are not read: a program first met in play is translated by a worker first, as before. `SSBU_VK_INFO_CHECK=1`: not used, but compared with each translation; the log says how many are the same. |
| `SSBU_VK_WARM_FIRST_S=<s>` | With `SSBU_VK_WARM_ONLY=1` and `SSBU_VK_WARM_FIRST=1` (the preparation's first step): the game counts as ready to play after that many seconds at the earliest, the menus' pipelines made and those any match may need as far as they came (`shader_aot.py` `FIRST_STEP_S`). |
| `SSBU_SHADER_BACKGROUND=0` | The shader preparation as before 24/12: every pipeline kept in memory up to the budget, the select screens' choices not made ahead, no wait for the `maybe` groups. |
| `SSBU_VK_WARM_KEEP=<n>` | How many pipelines stay in memory (default 6000: the menus', any fight's, this match's and the one's before); the others are made for the driver's disk cache and given back. `all`: every one is kept. |
| `SSBU_VK_REST_OUTSIDE=1` or `0` | Which process makes the pipelines of no match of this game's. `1`: the launcher's windowless pass alone, on any card (the default with NVIDIA's driver on Windows); the game makes the menus', any fight's and its matches' own. `0`: both, as before, and a crash of the pass ends it. |
| `SSBU_VK_WARM_MARKER=1` | The warm start's marker (`<list>.warming`) stays until the last thread has ended, as before. Unset, it is there while pipelines are being made and two seconds after, so a crash of the driver or a forced close in a fight is not counted as the warm start's. |
| `SSBU_VK_TEST_SLOW_SAVE=<ms>` | The pipeline cache's file is written with that pause after each 4 MB, as on a slow disk: to set a match up while a save is being written. |
| `SSBU_VK_TEST_SLOW_READ=<ms>` | The pipeline cache's file is read back after a fight with that pause after each 4 MB: to have the next match, or the close, come before it is back. |
| `SSBU_VK_TEST_CRASH=<sum>` | The windowless pass ends at the pipeline with that record sum as if the graphics driver had crashed there: it must be started again and go on without what it was making. The game with it set ends there too when its own warm start makes that pipeline, which it must not once the pass has crashed on it. |
| `SSBU_VK_TEST_LOST=<frame>` | From that frame on every submit counts as a lost device (`VK_ERROR_DEVICE_LOST`): the report, the message, the `.lost` file and what the next start draws with. |
| `SSBU_VK_LOST_KEEPS=0`, `2` | Windows, after a lost device: 0, the next `auto` start draws with Direct3D 11, as before 0.6.4; 2, this card is taken for an Intel one (the message's words). |
| `SSBU_VK_SAVE_APART=0` | The pipeline cache is saved while pipelines are being made, as before. Unset, a save waits up to a second for those at the driver, the warm threads take no new one meanwhile, and it is tried again five seconds later when a draw needs one. |
| `SSBU_VK_NET_PARK=0` | The warm threads stop at a networked match's loading, as before, not as its set-up begins. |
| `SSBU_VK_SAVE_MATCH=0` | The pipeline cache may be saved between a match's set-up and its fight, as before. |
| `SSBU_VK_CACHE_DROP=<0, 1, 2>` | The pipeline cache's copy in memory is let go as a match loads, when its file has all of it. `2`: read back after a fight only if a pipeline was made since. `1`: after every fight. `0`: it stays. Unset: `2` with AMD's driver on Windows, which has a cache of its own, `1` on any other card and on Linux. The log says "the pipeline cache dropped before the fight", "the pipeline cache back", or why it was "left out"; with `0` it says nothing. At the close one line sums up the session ("pipeline cache in this session"): the card's maker, the matches loaded, how often it was let go and read back, the MB, the failures. |
| `SSBU_VK_CLEAN_IDLE=0` | Linux: the clean-up of memory (the pipeline cache's copy, what the C library keeps) is done before an offline match only, as before 0.6.4. Unset, it is also done once everything listed is loaded, before the menus, and once a match is over, never from a match's set-up to its end: a networked match leaves its own out. The log says "memory clean-up outside a match". |
| `SSBU_VK_SPARE=0` | No empty 64 MB block of graphics memory is kept ready while a match is under way. Unset: one is (and an empty one of the memory the CPU writes is not given back until the match is over), asked for on a thread of its own, so that a fight's frame does not wait 9-10 ms for the driver (RX 6800 XT). |
| `SSBU_VK_DROP_UNSAVED=1` | The pipeline cache is let go before a fight whether or not its file has all of it, as before: what was made since the last save is lost from it, and with no file yet (a fresh install's first match) it is not saved in that session at all. Unset, it stays in memory for that match and is saved after it. |
| `SSBU_CSS_HINT=0` | The fighter under a select screen's cursor is not made ahead. `SSBU_CSS_LOG=1` lists the pictures the game asks for. |
| `SSBU_VK_TMP_CLEAN=0` | Half-written pipeline cache files (`vulkan_*.pipelines.<process>.tmp`, 70-400 MB each) that a game cut short left stay; else each start removes those older than 10 minutes whose process has ended. |
| `SSBU_VK_CLEAN_NET=1` | The memory clean-up before a networked match too. |
| `SSBU_VK_WARM_BG=<n>` | How many warm threads work behind the menus (default: a quarter of the processors; 1 on integrated graphics, which share the processor's power budget, #428). |
| `SSBU_SHADER_PREWARM_MB=<n>` | The warm start's memory budget, as Direct3D 11's prewarm has it: it stops once the process has grown by n MB (unset: a third of the PC's memory, 1 GB at least; 320 MB on a card whose driver's compiler crashed in a warm start before, `<list>.capped`). |
| `SSBU_VK_AUTO_VENDOR=<hex>` | The card maker `renderer=auto` takes for AMD, as a PCI vendor number (`10de` NVIDIA, `8086` Intel): the automatic choice, its trial and its fall back to Direct3D 11 tested on a PC without an AMD card. |
| `SSBU_VK_WAIT=1` | A draw waits for its shaders and its pipeline instead of being left out while they are made: every draw of every frame is drawn. For comparing pictures (`SSBU_CAPTURE`), not for timing. |
| `SSBU_VK_WAIT_BUDGET=<ms>` | What one frame may spend waiting for new pipelines and graphics programs, all together (default 6; 0: never wait). One not ready by then has its draw skipped while it is made, and draws from its next use. |
| `SSBU_PRESENT_HASH=<file>` | Direct3D 11: a line for each picture shown: its number, the fight frame, 1 if a hidden submission (a catch-up frame not drawn) ran since the last picture, a hash of the picture, its brightness on a 16 x 9 grid and (with `SSBU_LAT_TRACE`) the game frame that drew it and 1 if that is known. Two runs' pictures are not identical bit for bit, so compare the grids. |
| `SSBU_RB_RING_HIDE=1` | With `SSBU_RB_RING`: the ring test's catch-up frames, all but the last, are not drawn, as in a net catch-up. Together with `SSBU_PRESENT_HASH`, it checks the picture after a catch-up against a run that draws every frame. |
| `SSBU_VK_SPIRV=vkd3d` or `glslang` | The shader translator asked for, in a build that has both (glslang is the usual one); the other is taken when the one asked for is missing. |
| `SSBU_NV_CACHE=0` | NVIDIA's Vulkan driver keeps the game's GPU code where it would for any program (`%LOCALAPPDATA%\NVIDIA\GLCache`) instead of the game's own `<shader cache>\nvidia` ([`gpu_nvcache.c`](../runtime/gpu_nvcache.c)). A `__GL_SHADER_DISK_CACHE_PATH` set before the game starts is kept as it is. |
| `SSBU_NV_CACHE_MB=<n>` | The most the game's own NVIDIA folder may hold: at each Vulkan start its oldest sets (one per program path the driver saw: each build in another folder is one) go until it holds n MB; a set written in the last 10 minutes stays. Unset: 3072; 0: no limit. |
| `SSBU_NV_CACHE_CHECK=0` | No `[gfx] NVIDIA shader cache` line: the driver's Shader Cache Size setting (read through NvAPI) and how much its folders hold, with a warning when the renderer's folder is over it. |
| `SSBU_VK_GLSLANG_STAGES=<mask>` | With both translators: the stages glslang takes (1 vertex, 2 pixel, 4 compute); vkd3d-shader takes the others. For finding which stage a wrong picture comes from. |
| `SSBU_DUMP_HLSL=<folder>` | Each program's HLSL as it is given to the translator (glslang's dialect in files named `..._glslang`). |
| `SSBU_VK_MEMO=0` or `check` | The draw's lookup memo (the pipeline and descriptor sets of a draw that repeats) off, or checked against a full lookup on every hit. |
| `SSBU_VK_SYSMEM=1` / `=0` | The back end's upload memory (vertex streams, constant buffers, textures on their way) in system memory (`1`) or in the card's own memory that the CPU can write (`0`, where the card has some). The default is the card's, except on AMD cards: there draws read the stages' vertex data in the card's CPU-visible memory as nothing, so stages and backgrounds drew black while the fighters drew (#353; the old renderer's `SSBU_VK_BUFMEM=0`). The log's `[vulkan] upload memory ...` line says which, and a `[vulkan] BLACK OR MISSING GEOMETRY` line names data that could not be uploaded at all. |
| `SSBU_VK_WINDOW=1` | Memory only the CPU must see is taken from the first type the driver lists, even a card's small window (256 MB without Resizable BAR), as up to 0.6.5. By default the window is used only when there is no other: Linux's free NVIDIA driver (NVK) lists it first and gives more of it than fits. |
| `SSBU_VK_BLOCK_IDLE=<seconds>` | Vulkan: an upload block not used for so long is given back, outside fights (default 5; `0`: never, as before 0.6.4). The `[status] vulkan upload memory` line counts them. |
| `SSBU_TEXTURE_KEEP=<frames>` | Every renderer: how long a texture no draw uses stays, in frames shown (default 3600; `0`: never given back, as before 0.6.4). Only in menus and loading, and never one that the last two fights or the way between them used ([`gpu_texture_keep.h`](../runtime/gpu_texture_keep.h)). A fight's line in `reports\perf_fights.jsonl` has `tex_back`, `tex_back_mb`, `tex_remade_before` (made again on the way to it) and `tex_remade` (in it). |
| `SSBU_TEXTURE_BUDGET=<MB>` | The textures' budget above which they go sooner, after 600 frames (default an eighth of the card's own memory, 192 to 2048; macOS: of what Metal recommends an app to hold). A small value plays a small card. |
| `SSBU_VK_DRAWN_CLEARS=1` | Whole colour clears of floating-point targets are drawn as rectangles, as the masked ones are. |
| `SSBU_CAPTURE=<folder>` | Frames shown written as pictures; `SSBU_CAPTURE_EVERY`, `SSBU_CAPTURE_FROM`, `SSBU_CAPTURE_TO` and `SSBU_CAPTURE_MAX` say which. |
| `SSBU_F4_AT=<fight frame>` | Direct3D 11: F4 at that frame of a test fight (`SSBU_DEBUG_MATCH` or `SSBU_DEBUG_END`): every draw of the frame to the log, the render targets it samples and the textures to `screenshots/frame_<date>`. |
| `SSBU_CAPTURE_AT=<fight frame>,...` | Direct3D 11: one capture at each of these fight frames (the first frame shown at or past it), instead of `SSBU_CAPTURE_EVERY`: the same moments in runs that differ only in what they draw. |
| `SSBU_F4_AFTER_END=<frames>` | Direct3D 11: F4 that many frames shown after a test fight's last frame (TIME!, GAME!), as `SSBU_F4_AT`. |
| `SSBU_VK_NO_D24=1` | Vulkan: 24-bit depth buffers made 32-bit float with stencil, as on a card without D24S8 (AMD's), to check AMD's depth on another card. Run it with its own `SSBU_SHADER_CACHE`: its pipelines are new ones. |
| `SSBU_THREAD_LIMIT=<n>` | The kernel's table of guest threads has n places instead of 4000: the stop at its end, soon. |
| `SSBU_THREAD_TEST=<n>` | When the game starts its first thread, n guest threads that do nothing are made and ended first, each with a record in the rollback's table: a session that has gone on for hours, in a second. |
| `SSBU_THREAD_TEST_EVERY=<ms>[,<n>[,<s>]]` | From s seconds on (default 0), every ms milliseconds, n times (default 2000), a guest thread is made and ends, through the game's own system calls: threads that come and go while a fight is saved and loaded. |
| `SSBU_RB_IO_TRACE=1` | A line for each guest thread made (its entry, priority and core) and ended, and for the game files opened and closed. |
| `SSBU_HITCH=<ms>` | Both renderers: a `[hitch] frame N: X ms` line for every frame that took longer, with what the threads spent it on. |
| `SSBU_VK_GPU_TIME=<ms>` | Vulkan: GPU timestamps around each frame's work and after each rendering, launch, upload and draw. A `[gputime] frame N` line for each frame whose work on the GPU (or the renderer's wait for it) took longer, naming the stretch between two timestamps that took longest, then (`the draw:`) its rendering's size and targets, blend and depth state and first textures, and (`before it:`) the three stretches before it; every 512 frames, how many slow frames and others first drew with a pipeline, allocated memory or made a texture. Tells a GPU busy with our work from one held back. |
| `SSBU_VK_MAKE_LOG=0` | Vulkan: no `[vulkan] made in play:` lines. Otherwise each pipeline made after the shader loading gets one (how long the draw waited for it, and whether the warm list already had it: `LISTED` means the warm start should have made it), and so does each new program that was not listed or took 2 ms or more; the first 300. The status lines count them all (`[status] vulkan made in play`). |
| `SSBU_VK_STACK_LANDING=0` | Vulkan: the threads that make pipelines (makers, warm threads, the preparation) no longer put readable zero memory right past the top of their stacks (default on: NVIDIA's compiler on RTX 50 cards read a few bytes past a maker's stack top and crashed). The crash report's line `the compiling threads' landings` counts them. |
| `SSBU_VK_SKIP_PIPE=<sum>[,<sum>...]` | Vulkan: these pipelines are not given to the driver, in the warm start or in play (a draw that needs one is skipped). A sum is the 8 hex digits a crash report's `pipelines the graphics driver was making at the time` line names (also the `made in play` lines' `sum`); a 16-digit program hash leaves out every pipeline with that program, and that compute program. |
| `SSBU_VK_ZELDA_ARC=1/0` | Vulkan: the arc of Zelda's down smash (pipeline 77f31e8d) is left out on GeForce RTX 50 cards, which lost the graphics device as it was drawn. `1` draws it on every card, `0` leaves it out on every card. The log says when it is left out; a lost device's lines say how often it was asked for. |
| `SSBU_AOT_SPIRV=0` | Prepare Shaders (`tools/shader_aot.py`, also `--no-spirv`): the Vulkan renderer's SPIR-V files are not made. |
| `SSBU_SHADER_ALL=1` | On Windows with Direct3D 11: all its shaders before the game, not only those the game is known to draw with. Prepare Shaders: the SPIR-V of every program for every set of vertex outputs it is paired with in the game's files (52,000 files behind the first pipelines), not only the likely ones (14,000; `likely_keys` in `tools/shader_aot.py`). |
| `SSBU_SHADER_GAME_WAIT=<seconds>` | Prepare Shaders: how long the graphics driver's part waits for a game that is open, then ends as if it was closed (the setup's own window: 600; default: until the game is closed). |
| `SSBU_SHADER_PACK_KEEP=1` | Prepare Shaders: the programs taken from the game's files (`dump/aot/programs.pack`, 410 MB) stay once everything is made. They are removed otherwise; on Linux only with *Save disk space*. |
| `SSBU_SHADER_DROP_UNUSED=0` | Prepare Shaders: shader files that this version's game does not read stay: those an older version made (3.5 GB after an update from 0.6.3), and with only AMD cards the other translation's. They are removed otherwise with *Save disk space*. |
| `OPENSMASH_FREE_COPY=0` | The 14 GB copy of the game's data that a set-up of 0.6.3 or older made stays (`tools/free_copy.py`, which the launcher starts otherwise with *Save disk space*). |
| `SSBU_STORE_OBJECTS=0` | Linux: the build's objects stay as they are after the link. With *Save disk space* they are kept as `.zst` until the next build (`tools/linux/objstore.py`). |
| `SSBU_AFTER_LINK_BESIDE=0` | Linux, a first install: the objects stored compressed and the record of the source files are done by the build, before the shaders, not beside them (`tools/linux/after_link.py`, output in `build-linux/after_link.log`). |

**What is kept on disk, and when a stall is left.** The files are in the shader cache's folder (`dump/shadercache`, or `SSBU_SHADER_CACHE`):

- `g<version>.<library>_<stage>_<key>.spv`: a program's SPIR-V. `<version>` is `gpu_shader_cache.h`'s `SHADER_CACHE_SPV_VERSION` and `<library>` is what `ssbu_glslang.dll` says of itself (the shim's revision and glslang's version), so a new translator or a new DLL never reads the files of an older one. Prepare Shaders writes them with the DXBC files when `ssbu_glslang.dll` is beside its tool (`shaderaot --spirv`); the game writes the ones it had to translate itself. Programs with jump tables and compute programs are not in Prepare Shaders' pack: the game translates those at their first use.
- `vulkan_<vendor>_<device>.warm`: the warm list, one record for each pipeline and compute program the game used on this card. At the next start, threads below the game's priority load the listed programs' SPIR-V and make the pipelines again (from `vulkan_<vendor>_<device>.pipelines`, the driver's pipeline cache as Vulkan hands it over) before the game asks for them. The log says `[vulkan] warm start: N programs loaded and M pipelines made of K listed in S s`, and a `[status]` line repeats it. While those threads work there is a `vulkan_<vendor>_<device>.warm.warming` file beside the list: one found at a start means the last warm start did not finish (the driver crashed on a record, or the game was closed in those seconds), so the list is started again and nothing is warmed that once. The list only grows, to 65,536 records at most (the shipped ones and the card's own; one there is no room for is named in the log); deleting it is safe.
- `warm_picks.txt`: the fighters (human players') and stages this PC's matches were set up with, and how often (`<hash40> <count>`, the most played first). The next starts make their groups right after any fight's, so a first start of a new build, or one after a driver update, has the player's own fighters ready first. Test runs (`SSBU_HEADLESS=1`) read it but count nothing.

So after Prepare Shaders alone hardly any program is translated during play (an unlikely variant, `SSBU_SHADER_ALL`), but each pipeline is still made by the driver at its first draw; from the second start on, the pipelines a player has already seen are made before the first frame. To measure it: normal speed (no `SSBU_SPEED`), no `SSBU_VK_WAIT`, `SSBU_HITCH=25`, and the frames over 50 ms counted in the log; `SSBU_SHADER_CACHE=<an empty folder>` gives a cold run without touching the player's cache.

## The pipeline sweep

[`tools/dev/pipeline_sweep.py`](../tools/dev/pipeline_sweep.py) completes the two shipped lists of what the GPU makes: `media/vulkan_pipelines.warm` (the Vulkan warm start's records: every pipeline drawn with and every compute program, by their programs' keys and the pipeline's state) and `media/shader_prewarm.txt` (Direct3D 11's prewarm: the programs, `<stage>_<hash>_<vs outputs>_<tables>`, the same keys as the cache files). Only keys go in, no game code or data. Run it for each release, and after any change to the shader translator or to `PipeKey`:

```
python tools/dev/pipeline_sweep.py run --exe <a test exe of this checkout> --tree <the folder the game runs in> --jobs 3 --forms
python tools/dev/pipeline_sweep.py count media/vulkan_pipelines.warm
```

What it plays, headless, muted, `SSBU_SPEED=0`, Vulkan, the 100% save swapped in (and the tree's own put back after):

- the main menus, walked through (`menus.log`);
- one match per stage (every versus stage; with `--forms` also each one's Battlefield and Omega form, 900 fight frames), hazards on, items on, four fighters: player 1 is each fighter in turn, spamming every move through `SSBU_SEQ` (jabs, tilts, smash attacks, aerials, the four specials on the ground and in the air, charged, grabs and throws, shield, dodges, taunts), the other three level 9 CPU players a quarter of the list apart. `SSBU_DEBUG_FINAL=600,900` gives the four fighters their Final Smash in turn, at fight frames 600, 1500, 2400 and 3300; the run says for which fighters the hash log (`SSBU_FIGHT_HASH`) saw one start.

Each job has a shader cache of its own (`--work`/`cache<n>`, `SSBU_SHADER_CACHE`) holding the newest SPIR-V files of the tree's cache and no per-device list, and the exe's folder gets a `vulkan_pipelines.warm` that is not a list while it runs, so the shipped list is not joined in: the per-device lists hold what the sweep drew. At the end they are merged into `media/` (`merge` does it again from `--work`): the shipped records first, then the new ones in the order they were first drawn, at most 58,982 (nine tenths of the renderer's limit, `WARM_RECORDS`: past that it stops and writes nothing). A shipped list of an older translator keeps its records under the new header when the record layout is the same. A run that stalls 60 s is killed; its log stays in `--work`, and the end lists the runs that did not reach the end of their fight: `--redo <file> --keep` plays such matches again (a line each: `<stage> <form> <f1>,<f2>,<f3>,<f4>`) into the same lists. The Mii Fighters are left out: a debug match with one crashes as it loads (their Mii is chosen on the select screen, which `SSBU_DEBUG_MATCH` does not walk).

The first sweep (2026-11-12, this build, RTX 5000 Ada): 341 runs, 53 again with `--redo` (the Mii Fighters' matches); `media/vulkan_pipelines.warm` went from 8,090 records (8,011 programs) to 13,663 (12,311 programs), `media/shader_prewarm.txt` from 12,178 programs to 14,971; Final Smashes were seen start for 81 of the 83 fighters (not Samus' and Dark Samus', whose Final Smash may not pass through that status: not checked); and a start from a shader cache holding only the SPIR-V files (no pipeline cache, no per-device list) made every listed pipeline before the first frame and **none** during a fight of fighters never played there (Sora, Kazuya, Sephiroth, Steve on Pikmin Planet). The NVIDIA driver compiling them all from nothing took that start 241 s; its next starts take seconds.
The second sweep (2026-11-18, the v0.4.1 build, RTX 5000 Ada, two games at once) played what the first left out: 147 matches of every fighter in costumes 1 to 7 (four fighters a match, a costume each) and 83 matches of other fighter pairings, each on another stage (2,700 fight frames, items and hazards on, level 9 CPUs, player 1 spamming its moves, Final Smashes in turn), about 45 s a match. New records per 20 matches: 37, 101, 175, 177, 77, 67, 124, 262, 20, 71, 234, 24 (1,371 in 230 matches; the large steps were matches on Fountain of Dreams). Every fighter then on Fountain of Dreams (21 matches: about 140 new records a match, 2,891 in all) and on Midgar (21 matches: 112 in all, most of them in the first two). Fountain of Dreams draws every fighter again in its water, with programs of its own (3,348 records, 3,140 program pairs; the same match played again still found 34), so those were left out: with them the list would pass the renderer's 16,384 records, and with no group they would be made behind every player's menus for one stage. The other 1,077 records were merged: `media/vulkan_pipelines.warm` 13,663 -> 14,740 records, `media/shader_prewarm.txt` 14,971 -> 15,542 programs. The new records are in no group (`groups` was not run again).

Checked with a shader cache of the SPIR-V only (no pipeline cache, no per-device list), the same match with the old and the new list beside the exe: pipelines made during the fight that no list had, Pichu, Falco, Marth and Lucina in costumes 3-6 on Midgar 13 -> 0 (second start 1 -> 0), Inkling, Ridley, Simon and Richter in costumes 4-7 on Gamer 5 -> 1. The warm start before the first frame: 7.4 s for 1,117 records with the new list, 8.1 s for 1,115 with the old. Most pipelines a first start still makes during its first fight are listed ones the warm start has not reached yet (it makes the match's groups first and the rest behind the menus), which a longer list does not change.

### The groups: what the first start makes first

`python tools/dev/pipeline_sweep.py groups --exe <test exe> --tree <the folder the game runs in> --jobs 4` writes `media/vulkan_pipelines.groups` and `media/shader_prewarm_first.txt` (re-run it after a sweep). From an empty per-device list each time, it plays the menus, a base match (Mario against Mario on Final Destination), matches with items on, every fighter (player 1 spamming its moves, then the same fighter as a level 9 CPU) and every stage in each form, and sorts each record of the shipped list by what drew it: **boot** (the menus run and the base match before its set-up: title, menus, select screens), **common** (the base match's fight, the items matches, and what more than one fighter's or stage's run drew), **fighter `<ui_chara hash40>`** and **stage `<ui_stage hash40>`** (what that run alone drew, its forms together). The hash40s are the ones the game's records hold, read from the runs' logs.

`python tools/dev/pipeline_sweep.py assign --work <a sweep's work folder> [--add <list.warm>] [--picked kirby_fountain]` gives the records a sweep added a group without playing the group runs again, from the sweep's own runs: each job's per-device list holds its records in the order they were first drawn, so each record was first drawn by one run of each job (four fighters on one stage). One fighter in common between the two runs: **fighter**; the run's fighters, which one not known: **maybe `<ui_chara hash40>`** for each (made right after a match's groups and common, not waited for: the match would wait for the other three's too); no fighter but the stage in common: **stage**; drawn only on a `--picked` stage: **pair `<ui_stage hash40>` `<ui_chara hash40 or 0>`** (made only when that stage is played or chosen on the stage screen; with a fighter, made after the match's groups and not waited for, as `maybe`). `--add` joins a list's records to `media/vulkan_pipelines.warm` first (no programs added to `shader_prewarm.txt`). The groups lines are added after the file's own; a record may be in several groups, and the warm start makes it once.

The second sweep's records (2026-11-18): `assign --work <sweep 2> --add trim/fountain.warm --picked kirby_fountain` put Fountain of Dreams' 3,348 records into the list (14,740 -> 18,088) and gave groups to the records of no group the sweep had drawn: 550 to fighters, 3,291 to `maybe` fighters, 4,162 to Fountain of Dreams' pairs (738 of them the stage's own, `pair <stage> 0`), 202 to stages; 1,799 stay in no group (1,536 of them the sweep never drew).

Measured on a first start (a shader cache of the SPIR-V only: no pipeline cache, no card list, the NVIDIA driver's cache empty), normal speed, the movie skipped, RTX 5000 Ada, the main menu to the match in about 30 s, before -> after: Captain Falcon, Ganondorf, Ken and Wolf on Battlefield (items on), pipelines made during the fight 44 -> 26, the match's wait 6.8 s -> 6.6 s; Captain Falcon and Mario on Battlefield 0 -> 0, 4.8 s -> 4.9 s; the same on Fountain of Dreams 113 -> 2, 8.4 s -> 18.0 s (its 1,719 pipelines, once per driver cache); then with the pairs of a fighter made but not waited for (only the stage's own 738 waited for, as slower PCs reached the 30 s limit): 10 during the fight, a 7.4 s wait, while Battlefield's four-player match stayed at 6.7 s. No frame over 25 ms in those fights after (`SSBU_HITCH=25`). `warm_picks.txt` changed nothing there: in 30 s behind the menus the warm start had not finished common yet, so the played fighters' groups had not started. With the opening movie played (about 130 s behind it) and Captain Falcon and Ganondorf in the file, their groups were made before the select screen: the four-player match waited 0.0 s and made 7 pipelines during its fight.

The Vulkan warm start (runtime/gpu_vk.c) then makes the boot group before the first frame, on every processor but two; the rest behind the menus on a quarter of them, none while a fight is on. Behind the menus, common goes first; then the stage the stage screen chooses (read at each frame end outside fights) has its group and its pairs with the fighters played before made right after common, and the groups of the fighters and stages played most on this PC (`warm_picks.txt`) come next. As a match is set up (the player record builder) its fighters' and stage's groups (and its stage pairs) go first, and the match waits for them and common before it loads (`SSBU_SHADER_MATCH_WAIT`, 30 s at most), then, some seconds at most, its fighters' `maybe` groups; the threads then park until the match is over. The records in no group, then the other fighters' and stages' groups, are made behind the menus, none while a fight is on (a match that waited for the records in no group too froze a Radeon 760M for 120 s, #428). Direct3D 11's prewarm makes the boot group's programs (`shader_prewarm_first.txt`) before the played ones, which come newest first by the date a file was first written: the select screen's, played once long ago, used to be the ones over its budget.


## An example run

A made-up sequence for a run (its draw counts are made up too, so find yours with `SSBU_SEQ_LOG`):

<!-- example sequence: tests/test_test_runs.py parses it -->
```text
# wait for the opening movie, then for the next screen to hold still
@movie
@draws:40-60/30
# a second's pause, then into the menu
60:A
@draws:100-300/30
30:DOWN/4 10:A
# watch for ten seconds
600
```

Saved as `run.seq`, it runs at four times normal speed with the movies cut short:

```sh
SSBU_SPEED=4 SSBU_SKIP_MOVIES=1 SSBU_SEQ="$(cat run.seq)" SSBU_SEQ_LOG=60 ./build/ssbu.exe dump/modules > run.log 2>&1
```

The log then has the `[seq]` lines of each step, the `[display] speed:` line every second and the `[movie]` line of each movie's end.

## Comparing two logs

[`tools/dev/fight_hash_diff.py`](../tools/dev/fight_hash_diff.py) compares two hash logs over the lines both have, since two runs end a few frames apart. Each line is paired with the other log's line of the same frame and fighter, so a line one log lacks moves nothing after it. It prints the first line that differs, with its frame, the fighter's entry id, the fields that differ and the lines around it. Or it says how many lines are the same:

```sh
python tools/dev/fight_hash_diff.py run1.fh.txt run2.fh.txt
```

```text
run1.fh.txt vs run2.fh.txt: first difference at line 2417 of 3214 / 3208: frame 1209 fighter e 1: fields x rngcalls rng
```

Only whole hash lines are read, so a cut last line and the game's other output (with `SSBU_FIGHT_HASH=1`) are left out; where a log lacks lines the other has before its end, the tool says how many it left out. When only `H` differs, what differs is something the lines don't show: the generators' whole hash (a line has it folded to 32 bits), on that line or one before it, or the order of the lines before it. The exit status is 0 when the logs are the same, 1 when a line differs (or no frame and fighter is in both), and 2 when a log is missing or has no hash lines.

## The Phase 2 gate: the fight hash across two runs

The gate is passed when two runs of the same scripted match give the same hash log. First run on 2026-10-26 (Windows, Direct3D 11, `SSBU_SPEED=4`, `SSBU_FIXED_SEED=1`, Mario against a level 9 CPU Donkey Kong on Final Destination): two runs with player 1's input below were the same over 5,203 lines (2,602 fight frames), and two runs without player 1's input over 5,234. Wait for the fight with a plain `@fight`: an `@untilmark:fight:A` ends only once its press under way is over, so the fight's steps then start up to 8 ticks late, a different number in each run (two such runs went apart at the first input). Without `SSBU_FIXED_SEED` the fighters' starting sides changed from run to run, and once with it too, in a run with `SSBU_ROLLBACK_RING` on: something chosen before the fight still depends on timing. The recipe:

1. Build as usual. Player 1 is the sequence's; unplug the other pads, so that players 2 to 8 get no input.
2. Write the sequence, `gate.seq`. Your steps to *Ready to fight* go first: their draw counts are your build's, so find them with `SSBU_SEQ_LOG` ([an example run](#an-example-run) shows how). The fighters and stage you pick don't matter, as `SSBU_DEBUG_MATCH` replaces them. Then the fight, as below. From `@fight` on, a step is a fight frame, so the input lands on the same frame in both runs. The wait of 520 fight frames is for the countdown, as in ssbu-recomp's own sequence for this test (`ssbu-recomp/tests/seq_det_play.txt`). The input itself is made up.

<!-- gate sequence: tests/test_test_runs.py parses it -->
```text
# your steps to "Ready to fight" go here
# the fight: from the first battle frame on, a step is a fight frame
@fight
520
60:SRIGHT/50 10:A 25:A 40:SLEFT/50 10:B 40:X 30:SLEFT/30 10:A 40:SRIGHT/20 5:A 60:Y/4 20:A 40:SDOWN/20 10:X
60:SRIGHT/50 10:A 25:A 40:SLEFT/50 10:B 40:X 30:SLEFT/30 10:A 40:SRIGHT/20 5:A 60:Y/4 20:A 40:SUP/6 10:X
60:SRIGHT/50 10:A 25:A 40:SLEFT/50 10:B 40:X 30:SLEFT/30 10:A 40:SRIGHT/20 5:A 60:Y/4 20:A 40:SDOWN/20 10:X
60:SRIGHT/50 10:A 25:A 40:SLEFT/50 10:B 40:X 30:SLEFT/30 10:A 40:SRIGHT/20 5:A 60:Y/4 20:A 40:SUP/6 10:X
```

3. Run it twice, each run with a fresh copy of your save (`SSBU_DATA_ROOT`), then compare:

```sh
export SSBU_SPEED=0 SSBU_SKIP_MOVIES=1 SSBU_FIXED_SEED=1 SSBU_DETERMINISTIC=1 SSBU_DEBUG_END=20s
export SSBU_DEBUG_MATCH="p1=mario,p2=donkey,p2=cpu,cpu=3,stage=end,form=normal,stock=3,items=off"
export SSBU_SEQ="$(cat gate.seq)"
for run in run1 run2; do
    rm -rf "$run" && mkdir -p "$run" && cp -R save "$run/save"
    SSBU_DATA_ROOT="$run" SSBU_FIGHT_HASH="$run.fh.txt" ./build/ssbu.exe dump/modules > "$run.log" 2>&1
    echo "$run: exit code $?"
done
python tools/dev/fight_hash_diff.py run1.fh.txt run2.fh.txt
```

The gate is passed when:

- both runs end with exit code 0, after the `SSBU_DEBUG_END` line in their logs;
- both logs say that the generators were set to a fixed state and that the entry id was found;
- `fight_hash_diff.py` exits with 0 and says the logs are the same over at least 2400 lines: two fighters, for 20 seconds of fight after the countdown.

If they differ, the first differing line says at which fight frame and in which fields. A third run tells whether one of the two was odd, and `SSBU_DET_OFF` turns one part of the deterministic mode off at a time. Two runs on different PCs or OSes would be a stronger test of the same thing; that has not been tried either.

## The code

[`game_addr.h`](../runtime/game_addr.h) has the game addresses that the fight switches use, for 13.0.5. Each has the 13.0.4 address it came from beside it, and `tests/test_game_addr.py` checks them against ssbu-recomp's table. [`input_seq.h`](../runtime/input_seq.h) has the steps hook and the marks. [`fight_test.h`](../runtime/fight_test.h) has the fight switches' logic and [`hle_fight_test.c`](../runtime/hle_fight_test.c) their hooks. The frame line and the frame end are wrapped in [`hle_each_frame.c`](../runtime/hle_each_frame.c), whose frame hooks ([`frame_hooks.h`](../runtime/frame_hooks.h)) `hle_fight_test.c` registers on, as rollback will. [`tools/dev/testruntest.c`](../tools/dev/testruntest.c) checks the parser, the step machine, the arithmetic of the speed and the movie count, and the address mapping. [`fighttest.c`](../tools/dev/fighttest.c) checks the fight switches' logic, and [`fightruntest.c`](../tools/dev/fightruntest.c) runs their hooks on made-up guest memory. [`tools/mac/shimtest.c`](../tools/mac/shimtest.c) checks the kernel's entropy (`svcGetInfo` 11) on its made-up game, with `SSBU_FIXED_SEED` and without.

None of the six hooks has a code signature yet. By address: `HLE_WRAP(71038701e0)` (`FRAME_END`) and `HLE_WRAP(71017880c0)` (`PLAYER_RECORD_BUILDER`); `python tools/recomp.py wrap-sig dump/exefs/main <address>` prints the line to put above each, from the game. By exported name: the fighters' frame line, `_ZN7lua2cpp16L2CFighterCommon31sys_line_system_control_fighterEv` (`python tools/recomp.py wrap-sig dump/nro/<lua2cpp_common's .nro> <name>`), and in the SDK `_ZN2nn2os13GetSystemTickEv`, `nnosGetSystemTick` and `_ZN2nn2os19GenerateRandomBytesEPvm` (`python tools/recomp.py wrap-sig dump/exefs/sdk <name>`). `tests/test_wrap_signature.py` lists all six as waiting until then.

Not ported, as ssbu-recomp's research aids or online play: `SSBU_FIGHT_HASH_WORK`, `SSBU_WORK_RESEARCH`, `SSBU_TICK_CALLERS`, `SSBU_FRAMELOG`, the debug match's `SSBU_DEBUG_KEEP`, `SSBU_DEBUG_P34`, `SSBU_DEBUG_RESEARCH`, `SSBU_DEBUG_DUMP`, `SSBU_DEBUG_SCAN`, `SSBU_DEBUG_WATCH` and its other dumps, and the generators' seed from an online match.
