/* This game's mods, as compared with the other player's (hle_mod_play.c; what counts: mod_play.h) */
#pragma once
#include "mod_play.h"
/* data.arc's top folders (tools/mods.py TOP): what a mod's folder holds beside them is not the game's */
#define TOP_FOLDERS \
    "assist", "boss", "camera", "common", "effect", "enemy", "fighter", "fighter_pass", "finding", "item", "menu", "miihat", "param", "pokemon", \
    "prebuilt;", "render", "replay", "shader", "snapshot", "sound", "sp_enemy", "spirits", "stage", "standard", "stream;", "ui"
void mod_play_start(void);              /* (once, as the game starts: read on its own thread) */
const ModPlay *mod_play_own(void);      /* (NULL: not read yet, or off) */
const char *mod_play_names(int was);    /* (the folders of its mods that change the game, for the player: "A, B, +2"; was: by 0.6.6's rule) */
