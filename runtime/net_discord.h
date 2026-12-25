/* Discord's Social SDK in the game (net_discord.c): sign-in with Discord and Rich Presence with "Ask to Join" / "Join".
 * Off without discord_partner_sdk.dll and discord.txt beside the program, with SSBU_DISCORD=0, or in headless test runs. */
#pragma once
#include <stdint.h>
#include "net_discord_core.h"

void discord_start(void);        /* (once, at the start) */
int discord_on(void);            /* the SDK runs */
int discord_signed_in(void);     /* a Discord account is connected */

/* (hle_net.c, every second) the player's Local Wireless room: in one, its players and most, its host's address */
void discord_note_room(int in_room, int players, int max_players, uint32_t host_ip);

/* (OpenSmash mastery points) GET /mastery/me with the account's lobby ticket on each region's official lobby (a test
 * lobby's alone with net_region_override), summed into *out (discord_mastery_add); blocking, a few seconds at most.
 * 1: one lobby answered at least. Rich Presence's thread and the results' tag (hle_mastery_tag.c) ask it; with or
 * without Discord. 0 off Windows. */
int discord_mastery_fetch(DiscordMastery *out);
