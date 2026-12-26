/* The settings menu, drawn over the game (gpu_menu.c): Esc, the pad's Home / PS / Xbox button,
 * or Minus and Plus held together for a second open and close it. The game keeps running; while
 * the menu is open it sees every pad and the keyboard pressing nothing. */
#pragma once

int menu_is_open(void);
int menu_blocks_input(void);         /* open, or just closed and its keys or buttons still held */
int menu_takes_text(void);           /* open, and typed characters mean something in it: not while it waits for the key to bind */
int menu_visible(void);              /* open, or a message showing */
int menu_tab_visible(void);          /* (not menu_visible) only the NEWS tab on the game's main menu: menu_draw draws it */

/* The window's thread (Win32 window procedure, Linux's SDL loop): keys while the menu is open
 * (Esc also while it is closed), and typed characters (printable ASCII). */
enum { MENU_KEY_ESC = 1, MENU_KEY_UP, MENU_KEY_DOWN, MENU_KEY_LEFT, MENU_KEY_RIGHT, MENU_KEY_ENTER, MENU_KEY_BACKSPACE,
       MENU_KEY_TAB, MENU_KEY_SHIFT_TAB, MENU_KEY_DELETE, MENU_KEY_PAGE_UP, MENU_KEY_PAGE_DOWN };
void menu_key(int key);
void menu_char(unsigned ch);
/* The pointer while the menu is open: where it is, in any units as long as the window's size w x h
 * is in the same ones, and its button presses and wheel notches through menu_key. */
enum { MENU_MOUSE_LEFT = 32, MENU_MOUSE_RIGHT, MENU_WHEEL_UP, MENU_WHEEL_DOWN };
void menu_mouse_move(int x, int y, int w, int h);

/* The renderer, at each present before the overlay: the pads, the queued keys and what they
 * change. overlay is the frame-rate overlay's switch (F1). Returns MENU_SHOT when a screenshot
 * with the menu on it is wanted (F3 while it is open; SSBU_MENU_KEYS' SHOT). */
enum { MENU_SHOT = 1 };
int menu_frame(int *overlay, int f3);
/* The renderer, before menu_frame: the switch of the overlay's details (F2), so that Show FPS has its three steps. */
void menu_overlay_details(int *details);
/* (gpu_overlay.c) draws the menu or the message, in a w x h picture. */
void menu_draw(float w, float h);
/* The wait before the game's first picture, while the shaders are prepared (the renderer, before each present of that wait): shows
 * p, over everything; NULL ends it. Returns what the player chose under a preparation that failed: MENU_WAIT_AGAIN,
 * MENU_WAIT_ANYWAY (offered after the second failure), or 0. */
struct ShaderPrep;
enum { MENU_WAIT_AGAIN = 1, MENU_WAIT_ANYWAY };
int menu_shader_wait(const struct ShaderPrep *p);
/* The OpenSmash news (gpu_news.h), over the game like the menu: the start popup at the main menu: the first post not seen yet. Its buttons (the post's own, previous, next, Close) by the arrows / d-pad and Enter / A, or the pointer; the post's
 * button asks the launcher for its page (gpu_news.h news_open_page), else opens its link in the browser. Esc / B / a right
 * click: close; L / R, Tab, the wheel: the other posts. */
/* A message at the bottom of the picture for a few seconds (from any thread). */
void menu_toast(const char *text);
int menu_too_old(void);   /* the lobby or the host refuses this game for its version: said, and what to do (1); else 0 */
int menu_lobby_refused(void);   /* that, or the lobby's words when the player has to sign in first */
void menu_toast_for(const char *text, unsigned ms);   /* (the same, shown ms from its first draw) */
