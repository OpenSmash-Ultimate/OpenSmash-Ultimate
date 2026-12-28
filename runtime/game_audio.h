/* The game's own sound settings (hle_game_audio.c), for the settings menu's Audio page. */
#pragma once
enum { GAME_AUDIO_EQ, GAME_AUDIO_MUSIC, GAME_AUDIO_EFFECTS, GAME_AUDIO_VOICES, GAME_AUDIO_N };
int game_audio_get(int what);            /* 0 to 100; the equalization 0 more bass, 1 normal, 2 more treble */
void game_audio_set(int what, int v);    /* heard at once, kept in display.ini and the game's own options */
int game_audio_known(void);              /* the game has its own by now */
void game_audio_start(void);
