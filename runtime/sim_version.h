/* The simulation version: a number of the port's own, which the online lobby's protocol version 3
 * parts players by, with the game's build id, its mods and the lobby code (tools/ssbu_relay.py,
 * "Version 3's key"): two games of different simulation versions never share a room or a match.
 * net_relay.c sends it in version 3's JOIN.
 *
 * Bump it whenever the lifter or the runtime changes what the game computes: anything that can make
 * two games' matches differ - an instruction lifted otherwise, the compiler flags that pin floating
 * point, a system call or a guest function answered otherwise, a fix that changes a function's
 * results. Drawing, sound, loading and logging alone change nothing here. When unsure, bump it: a
 * bump only keeps players of different versions apart, a missed one lets their matches drift apart.
 * Never a number per OS or per CPU: Windows, Linux and macOS builds of one version, avx2 and
 * x86-64-v2 alike, must compute the same and meet. */
#pragma once

/* 2 = 0.6.4: a match of 0.6.3 with it can drift apart (seen with the Ice Climbers, 24/12/2026), and everybody updates to
 * play online: the two never meet.
 * 3 = the second test version of 0.6.4: only the newest version plays online, so it does not meet 0.6.4-rc.5 and those before it.
 * 4 = the third test version, for the same reason: not with 0.6.4-rc.6 and those before it.
 * 5 = 0.6.4 itself (the final), for the same reason: not with 0.6.4-rc.7 and those before it.
 * 6 = plugins run live (hle_live.c), and rooms of players who know each other take other mods (hle_mod_share.c): a game
 * before it takes no mod set for "no mods". */
#define SIM_VERSION 6u
