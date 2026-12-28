/* A name's own controls, changed on the character select (hle_tag_controls.c; drawn by gpu_menu_tags.h): the gear beside
 * each name in a panel's list of names opens them; the settings menu's Controllers page opens those of a player with no name.
 * What is changed is the game's own: the button settings its save keeps for each name. */
#pragma once
#include <stdint.h>

/* The game's record of one name's controls (from + 0x24 of the name's place in its list): a byte a button, what it does. */
enum { TC_BYTES = 43 };
enum { TC_ATTACK = 0, TC_SPECIAL = 1, TC_JUMP = 2, TC_SHIELD = 3, TC_GRAB = 4, TC_SMASH = 5, TC_TAUNT_UP = 10, TC_TAUNT_SIDE = 11, TC_TAUNT_DOWN = 12, TC_NONE = 13,
       TC_SHORT_HOP = 0x12, TC_TILT = 0x13, TC_PARRY = 0x14 };   /* (the last three: HewDraw Remix's own) */
enum { TC_PRO, TC_GC, TC_JOY, TC_TYPES };
enum { TC_KEY_UP, TC_KEY_DOWN, TC_KEY_LEFT, TC_KEY_RIGHT, TC_KEY_OK, TC_KEY_BACK, TC_KEY_PREV, TC_KEY_NEXT };

/* What is drawn: boxes in the window's own units (TC_W x TC_H, down the positive y). */
#define TC_W 860.0f
#define TC_H 396.0f
enum { TB_TAB, TB_BUTTON, TB_SWITCH, TB_DO, TB_ACTION };   /* (a controller; a button; a switch; defaults, undo, close; the list a button opens) */
enum { TC_DO_DEFAULT, TC_DO_UNDO, TC_DO_CLOSE };
typedef struct { int kind, id; float x, y, w, h; int on; char label[32], value[32]; } TagBox;   /* (on: a tab's or an action's: the one there is) */
#define TC_BOXES 48
typedef struct {
    int open;                /* 0 not, 1 on the character select, 2 in the settings menu */
    int type, sel, n, over;  /* the controller; the box chosen; over: from this box on the list a button opened (n: no list) */
    float x;                 /* its middle, in the screen's layout units (0 the picture's middle) */
    char name[48], over_what[32], missing[96];   /* (missing: the actions no button has, "") */
    int changed;
    TagBox box[TC_BOXES];
} TagView;
int tagc_view(TagView *v);
typedef struct { float x, y, size; int lit; } TagGear;    /* layout units, up the positive y */
int tagc_gears(TagGear *g, int max);

void tagc_key(int key);
int tagc_point(float x, float y);       /* the pointer, in the window's units: the box under it, -1 none */
int tagc_click(float x, float y);       /* the same, pressed: 1 on a box */
int tagc_open_noname(void);             /* for the settings menu; 0: the game's list is not there yet, or an online match is on */
void tagc_close(void);
int tagc_is_open(void);
int tagc_player(void);                  /* whose it is on the character select, -1 none */

/* (the game's side) */
void tagc_install(void);
void tagc_scene(uint64_t scene);     /* the character select's update: whose panel has which list */
int tagc_mouse(float x, float y, int moved, int click, int back);   /* player 1's pointer there, layout units: 0 not on anything of this, 1 so, 2 on a button */
uint64_t tagc_buttons(uint32_t id, uint64_t buttons, int *lx, int *ly, int *rx, int *ry, int *lt, int *rt);
