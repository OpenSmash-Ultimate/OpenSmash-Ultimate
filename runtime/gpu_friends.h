/* The friends screen in the game (gpu_friends.c), drawn over it like the news: a FRIENDS tab on the main menu and a button
 * in a Battle Arena (both opened with -), the list, invites, and the cover while an arena is opened or joined. gpu_menu.c
 * calls it on the present thread: friends_ui_frame before the draw, friends_ui_draw in it. */
#pragma once

enum { FK_UP = 1, FK_DOWN = 2, FK_LEFT = 4, FK_RIGHT = 8, FK_A = 16, FK_B = 32, FK_L = 64, FK_R = 128, FK_Y = 256, FK_X = 512, FK_MINUS = 1024 };
int friends_ui_open(void);        /* its window, a card or the cover is up: it has the keys, the game gets none */
int friends_ui_visible(void);     /* anything of it is on screen */
/* pressed: FK_... new this frame; free: nothing of the menu's own is over the game; tab: the main menu's top screen is up */
void friends_ui_frame(unsigned pressed, int free, int tab);
void friends_ui_pointer(float x, float y, int click);   /* 0..1 of the picture; click: the left button went down */
/* slide: 0..1, how far the tab has come in; after_news: the NEWS tab is up too (this one goes beside it) */
void friends_ui_draw(float w, float h, float slide, int after_news);
void friends_ui_say(const char *text, int good);   /* a line at the top for a few seconds; any thread */
