/* The settings menu, drawn over the game (gpu_menu.c): Esc, the pad's Home / PS / Xbox button,
 * or Minus and Plus held together for a second open and close it. The game keeps running; while
 * the menu is open it sees every pad and the keyboard pressing nothing. */
#pragma once

int menu_is_open(void);
int menu_blocks_input(void);         /* open, or just closed and its keys or buttons still held */
int menu_visible(void);              /* open, or a message showing */
int menu_tab_visible(void);          /* (not menu_visible) only the NEWS tab on the game's main menu, or menu_corner's line: menu_draw draws it */
void menu_corner(const char *text);  /* a line kept at the picture's top right ("": none): the modes on, at the character select */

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
/* (gpu_overlay.c) draws the menu or the message, in a w x h picture. */
void menu_draw(float w, float h);
/* The OpenSmash news (gpu_news.h), over the game like the menu: the start popup at the main menu: the first post not seen yet. Its buttons (the post's own, previous, next, Close) by the arrows / d-pad and Enter / A, or the pointer; the post's
 * button asks the launcher for its page (gpu_news.h news_open_page), else opens its link in the browser. Esc / B / a right
 * click: close; L / R, Tab, the wheel: the other posts. */
/* A message at the bottom of the picture for a few seconds (from any thread). */
void menu_toast(const char *text);
void menu_toast_for(const char *text, unsigned ms);   /* (the same, shown ms from its first draw) */

/* A page of choices the game's thread asks for and waits on (hle_applet.c: a web page that is a list of switches,
 * HDR's custom game modes): a Play row, one row cycling through cycle[] (left out when ncycle is 0) and a switch a
 * toggle, at most max_on of them on. on[] and *cycle_at go in as the choices shown first and come back as picked.
 * 1: Play, 0: backed out (B, Esc, the menu closed), -1: no frame to draw it over (the caller answers by itself). */
typedef struct MenuPick { char id[32], label[64], help[320]; } MenuPick;
enum { MENU_PICKS = 32 };
int menu_picks_run(const char *title, const MenuPick *toggles, int ntoggles, int max_on, const MenuPick *cycle, int ncycle,
                   int *on, int *cycle_at);
