# Shader preparation: made once, and ready when it says so

How the Vulkan renderer's shaders are prepared, on Windows and Linux, and why. For the other back ends see [TECHNICAL.md](TECHNICAL.md).
**Every number here is from one PC: Ryzen 7 7800X3D, RTX 4090, driver 621.40, Windows 11**, one run each, measured on 2026-12-30 on the code between 0.6.5 and 0.6.7. AMD, Intel, Mesa and the Steam Deck were not run.

## Words

- **Program:** one of the game's shaders. We translate it, once for a kind of card.
- **Pipeline:** programs plus drawing state, compiled by the graphics driver for one card and one driver version. This is what costs time.
- **Listed:** pipelines seen in play, shipped in `media/vulkan_pipelines.warm`. **Computed:** those the game's files allow and nobody was seen to draw.
- **Driver's cache:** the driver's own store on the disk.

## Why a prepared game still stopped at a move's first use

| Cause | What is done now |
|---|---|
| **The work was in the wrong file.** NVIDIA's driver fills a second set of files when any other `ssbu.exe` is open, also one still closing, and later games read the first set alone | A start puts the fuller set where the driver looks (`gpu_nvcache_order.c`). Repairs a cache that is already in that state |
| **The game's own preparation was made twice.** The driver reads its cache as a process begins, so the game compiled everything again itself | The game starts itself once more after it (`start_again`) |
| **A game that started itself again locked itself out.** It was handed the old one's open files, NVIDIA's among them, so its driver took an empty set. Also after a changed setting | It is handed its log alone (`hle_settings.c start_with`) |
| **Our own pipeline file spoiled NVIDIA's cache.** Prepared with it there, every later start took 2 to 3 s and 900 MB more | NVIDIA on Windows keeps its own alone, as AMD did already (`driver_keeps`) |
| **The list lacked pipelines.** Effects are drawn into pictures of two colour formats; play had met many in one of them only | The missing ones are computed from the game's files: 53,565 more |
| **A cleaned-out cache still said "ready"** | Each start asks the driver for 64 pipelines. If they are gone, they are made before the menus |
| **What was not loaded was left out of the picture** until compiled, though the driver had it | It is taken from the driver as it is drawn, 0.2 to 0.3 ms |
| **Files were made for the wrong card** in a PC with two makers' cards | The game itself is asked which card it draws with |

## How it works

```mermaid
flowchart LR
  G[Game files] --> P[Programs] --> S[Translated programs]
  G --> C[Computed list]
  L[Shipped list, own list] --> D
  C --> D[Driver, in a process of its own]
  S --> D
  D --> R[Ready: Play opens]
  R --> Q{Start: 64 asked for}
  Q -->|there| M[Listed ones loaded, menus]
  Q -->|gone| D
  M --> W[Drawn and not loaded:<br/>asked from the driver]
```

1. **The card** (`gpu_vk_card.c`, `tools/shaders/card.py`): `ssbu --drawing-card` says which one the game draws with and which translation it reads. No other card counts.
2. **The computed list** (`tools/shaders/effects.py`, `models.py`, `computed.py`): made on the player's PC in half a second, from its own game files. Hashes and state, no shader.
3. **The preparation** (`tools/shader_aot.py`, `gpu_vk.c`): missing files first, then the driver. Computed pipelines come last and have an end: as long as everything before them took, 90 s at least.
4. **Only the driver** (`shader_aot.only_the_driver`): if the files were made from what is there now, nothing is read or listed again. So a new driver, another card of the same
   kind, a moved folder and a preparation that a game interrupted go straight to the driver.
5. **The question at the start** (`gpu_vk_ready.c`): 32 listed and 32 computed pipelines, "only if you have it". More than one in eight missing, and they are prepared again. About 40 ms.
6. **The question at a draw** (`gpu_vk_ask.c`): the same, for one pipeline, 3 ms a frame at most. A driver that turns out to compile is not asked again. What it lacks goes to a maker thread as before.

## What makes a new preparation

| Changed | What is done |
|---|---|
| Nothing | nothing; asked for anyway, 4 s |
| Graphics driver, card of the same kind, folder | the driver's part alone; what it kept costs seconds |
| Shipped list | files looked through (about 13 s), then the driver for the new ones |
| Translator, or the game's files | the programs, then the driver |
| Driver's cache emptied | noticed at the next start, made before the menus |
| Emptied again by the next start (shader cache turned off, clean-up program) | nothing, not at every start (`<list>.not-kept`); the loading screen and the log say so. Once more when the driver has kept what the game compiled, or after two weeks |
| Our own copy of the pipelines (cards that need one) cannot be saved | nothing, where the driver can be asked: it says what it has |
| Another game has the driver's cache open | nothing. A start first waits up to 2 s for a game that is closing |
| Another graphics chip in the PC, the groups file | nothing |

Play stays shut until the computed ones are through too. A first version let the player in before them. It was dropped: all of it together is faster than the old
preparation was without them.

## Not done

- **Parts and links** (`VK_EXT_graphics_pipeline_library`): would have saved some 18% of the driver's work. The computed list covers what they were for.
- **Loading the computed ones at the start:** 1.6 GB of memory and 1.7 s.

## Open

- **Mesa's and Intel's drivers get the listed pipelines alone, as before.** Elsewhere the driver keeps the computed ones itself; what these would keep of 84,000 is not known, and in
  our own file, read whole at each start, they would cost more than they save. `SSBU_VK_COMPUTED=1` tries it.
- **AMD on Windows was run once, by Piaka11** (PR #932): a PC with an RTX 5060 Ti and a Radeon iGPU (driver 2.0.353), prepared for each in turn. 64 of 64 there after
  each. It found that an empty set of NVIDIA's, newer than the full one, took its place after a preparation for the other card; mended.
- **Intel, Mesa and the Steam Deck were not run.** The fault of the second set is known of NVIDIA on Windows only.
- Mods are not in the computed list. A mod's effect is missing for some frames at its first use, once.
- A compute program on no list holds the game for up to 250 ms and is then skipped. None was met.
- One lost file among many is not noticed by the question at the start: the game translates that program when it is drawn.
- What could not be prepared is counted (`prepared_missing.txt`) and not yet shown in the launcher.
- Some 30,000 loose files; packs are for later.

## Switches, for tests

| Switch | What it does |
|---|---|
| `SSBU_VK_ASK=0` | A pipeline or program that is not loaded is not asked for as it is drawn: a maker thread makes it, as before |
| `SSBU_VK_COMPUTED=0` / `1` | `0`: the game does not read the computed list. `1`: also on a card of Mesa's or Intel's drivers (see *Open*). `SSBU_SHADER_COMPUTED=0`: the preparation does not make the list |
| `SSBU_VK_COMPUTED_S=<seconds>` | How long a preparation goes on with the computed ones at most |
| `SSBU_VK_START_AGAIN=0` | The game does not start itself once more after a preparation of its own |

`SSBU_SHADERS_PREPARED` is the game's own word to the start that follows such a preparation, not for use by hand.

# What was measured

## Before and now

| | Before | Now |
|---|---|---|
| Preparation from nothing | 163 s, 31,041 pipelines | **146 s, 84,613 pipelines** (translating 25 s, driver 112 s) |
| Preparation with nothing to do | 66 s | **4 s** |
| Match with 300 pipelines held back: draws left out | 553 | **0** |
| Menus: draws left out at each start | 16 | **0** |
| Driver's cache emptied behind the game's back | says "ready" | noticed in 25 ms, prepared again before the menus (117 s) |
| The first frame after the game's own preparation | compiled everything again: 13,344 programs loaded in 50 s, not done when the run was ended | waited 1.9 s |
| Shader memory | 4,267 MB | 2,660 to 2,905 MB |
| Start's shader loading | 1.0 s | 1.1 s, and 25 to 90 ms for the question |
| Card's time a frame | 0.925 ms (one run) | 0.86 to 0.93 ms (four runs): no difference shown |
| Our own pipeline file on the disk | 343 MB | 2 MB |

- **Same fight:** the fight hash is that of the old engine in every run, also with 300 pipelines held back.
- **Same picture** as far as compared: 24 pictures of one match; 0.03 to 0.07% of their pixels differ by more than 8. Two outcomes some 1% apart exist between runs of the old engine too.
- First start and first match on a folder prepared from nothing, with fighters not used before: nothing made at a draw, nothing left out, one frame of 33 ms.

## The driver's second set of files

A likely cause of "prepared, and it still stutters", and in no source we read. NVIDIA's driver keeps `<number>.bin` and `.toc` for a program's path. Shown with a small program and 60 pipelines:

| Filled | A later process, alone, finds |
|---|---|
| alone | 60 of 60 |
| while another process of the same program was open: a second set, number + 1 | **0 of 60** |
| the same, the second set renamed to the first | 60 of 60 |

- A process that has made its device does not see what others add, with a new device and a new instance either.
- On the real cache: 45 of 64 there, minutes after a whole preparation; after the renaming 64 of 64, nothing compiled again.
- How many players it reaches is not known. Any `ssbu.exe` of the same path does it: a game still closing, one that hangs, the game's own preparation.
- Our own pipeline file does not help: with it in place and the driver's folder gone, 4 of 64 were there. It did harm: below.

## A game that starts itself again locks itself out

`settings_restart` handed the new game every open file that could be handed on, the driver's cache files among them. The new game then held them itself, and its driver
took an empty set. Small program: with all handles 1 set held after the first process had ended, with the log's alone 0. A restart after a changed
setting did the same. Mended since 0.6.8.

The game's own preparation with an older, partial first set in the way (menus, one run each):

| | At the start | After the preparation and the restart |
|---|---|---|
| All handles handed on | 30 of 64 | 30 of 64; 10,424 compiled again, first frame waited 29 s |
| The log's alone | 29 of 64 | 64 of 64, waited 1.6 s |
| The driver keeps again after it did not (the listed ones there, the computed ones gone) | 45 of 64 | 64 of 64, waited 2.2 s, the mark removed |

## Our own pipeline file spoiled NVIDIA's

With our file there and the driver's own cache empty, a preparation filled the driver's with the same 35,675 entries, but of nearly all the content differed, and every later
start paid for it. One run each, all 31,084 found every time:

| The driver's cache was filled | Took 5 ms or more | First frame waited | Memory |
|---|---|---|---|
| from nothing | 0 to 6 | 0.0 s | 2,671 to 2,930 MB |
| by the game's own preparation, our file there | 1,841 to 3,164 | 1.6 to 2.7 s | 3,557 to 3,569 MB |
| by the launcher's preparation, our file there | 3,101 | not noted | 3,571 MB |
| by the game's own preparation, without our file | 0 to 9 | 0.0 s | 2,647 to 2,665 MB |

So NVIDIA on Windows is treated as AMD was already (`driver_keeps`): the driver has them all itself, nothing of the list goes into ours, and an earlier version's file is removed.
Why the driver keeps them in another form is not known. A PC whose NVIDIA cache is turned off loses what our file spared it: about a third of the listed ones came from it.

## Tried and not kept

- **Parts and links:** some 18% of the driver's work saved.
- **Loading the computed ones at the start:** 4,298 MB and 2.7 s, against 2,660 MB and 1.1 s.
- **Letting the player in before the computed ones are made:** no longer needed, the whole is faster than the old preparation.
- **Making room before a fight:** 6,663 and 6,668 MB, nothing gained.
