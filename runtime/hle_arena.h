/* Battle Arenas opened and joined without the game's menus (hle_arena.c): from the main menu, or any of its sub-screens,
 * straight into an arena. Windows; game 13.0.5. Asked from any thread; the game's own thread does it. */
#pragma once

enum { ARENA_IDLE, ARENA_LEAVING, ARENA_SEARCHING, ARENA_CONNECTING, ARENA_DONE, ARENA_NOT_FOUND, ARENA_FAILED };
#define ARENA_ID_LEN 5

void arena_install(void);               /* (hle_fs.c) once, before the main menu runs */
int arena_can_start(void);              /* 1 while the main menu is up and nothing is under way */
int arena_open(void);                   /* an arena of the player's own, with the rules saved last; 0: not from here */
int arena_join(const char *id);         /* the arena with that ID on this lobby; 0: not from here, or no such ID */
int arena_cancel(void);                 /* 1 when it was still time to */
int arena_status(int *joining);         /* ARENA_... */
void arena_status_clear(void);          /* an end that was shown: idle again */
void arena_own_id(char id[ARENA_ID_LEN + 1]);   /* the arena the player is in ("" not known) */
