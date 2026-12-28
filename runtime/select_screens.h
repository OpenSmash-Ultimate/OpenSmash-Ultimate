/* The character select and the stage select on a wide picture, and the player's own arrangement of the character select's
 * icons (hle_select_screens.c); the settings menu's page of it (gpu_menu.c). */
#ifndef SELECT_SCREENS_H
#define SELECT_SCREENS_H
#include <stdint.h>

enum { SEL_AUTO, SEL_GAME, SEL_FILL, SEL_CUSTOM, SEL_MODES };
typedef struct {
    int mode;      /* auto: the game's own at 16:9, the screen filled when it is wider */
    int span;      /* how wide the icons may reach: 0 the whole picture (32:9 at most), 1 21:9, 2 16:9 */
    int per_row;   /* 0: worked out */
    int w, h;      /* an icon's size with SEL_CUSTOM (1080 high) */
    int gap;
    int black;     /* the black behind the icons */
    int hue;       /* the moving streaks' colour (sel_rgb); -1 the game's */
    int fx[6];     /* the effect behind the fighters' icons, two colours for each of its layers: the ground, the splashes, the sparks */
    int sharp;     /* (the stage select) the preview's big pictures on every icon, not only the bigger ones, and no icon drawn smaller than its place */
    int render;    /* (the character select) the fighters' full renders: RENDER_AUTO.. */
    int closer;    /* them drawn so many % bigger than fits whole, from the head down */
    int online;    /* (the stage select) the stages of Quickplay: SEL_ONLINE_LEGAL.. */
} SelCfg;
enum { SEL_ONLINE_LEGAL, SEL_ONLINE_ALL, SEL_ONLINE_OWN, SEL_ONLINE_MODES };
enum { RENDER_AUTO, RENDER_ALL, RENDER_OFF, RENDER_MODES };   /* auto: icons with the room for one, and those drawn out wide */
enum { SEL_PROFS = 24, SEL_PROF_NAME = 33 };
/* a colour: 0..359 round the wheel, and 360 on the lighter, 720 on the darker, then white and black */
enum { SEL_WHITE = 1080, SEL_BLACK, SEL_COLORS };
static inline void sel_rgb(int v, float c[3]) {
    if (v < 0 || v >= SEL_WHITE) { c[0] = c[1] = c[2] = v == SEL_BLACK ? 0.02f : 1; return; }
    float t = (float)(v % 360) / 60, lo = v / 360 == 1 ? 0.55f : v / 360 == 2 ? 0.04f : 0.10f, hi = v / 360 == 2 ? 0.45f : 0.97f;
    int i = (int)t % 6;
    float f = t - (float)i, up = lo + (hi - lo) * f, dn = hi - (hi - lo) * f;
    c[0] = i == 0 || i == 5 ? hi : i == 1 ? dn : i == 4 ? up : lo;
    c[1] = i == 1 || i == 2 ? hi : i == 3 ? dn : i == 0 ? up : lo;
    c[2] = i == 3 || i == 4 ? hi : i == 5 ? dn : i == 2 ? up : lo;
}

extern SelCfg sel_cfgs[2];                  /* the character select's, the stage select's */
extern int sel_scr;                         /* the one the page is about: all below is that one's */
#define sel_cfg (sel_cfgs[sel_scr])
int sel_mode_now(void);                     /* what the layout comes to: auto is one of the others */
int sel_css_up(void);                       /* that screen is up */
int sel_any_up(void);                       /* 1 the character select is, 2 the stage select, 0 neither */
int sel_count(void);                        /* its icons */
int sel_icon_box(int i, float box[4]);      /* icon i as it stands: its middle and size, 1080 high, y up */
const char *sel_icon_name(int i);
int sel_icon_at(float x, float y);          /* the icon there, or -1 */
void sel_icon_size(int i, int *w, int *h);  /* its size of its own, else everyone's (i -1: everyone's) */
void sel_icon_resize(int i, int w, int h);  /* (0, 0: everyone's again) */
void sel_icon_move(int i, int to);          /* in the order the icons are placed */
int sel_icon_place(int i);
int sel_icon_carry(int i, float x, float y);   /* held by the mouse there: in that place at once */
/* by a corner; from: its size when it was taken, and it is held for a bit at the others' sizes (NULL: it is not). What it is held at: bit 0 a width, bit 1 a height */
int sel_icon_stretch(int i, int cx, int cy, float x, float y, float w0, float h0, float dx, float dy, const int *from);
void sel_edit_begin(void);                  /* the arrangement as it is, kept: sel_edit_cancel puts it back */
void sel_edit_cancel(void);
void sel_edit_save(void);
void sel_edit_reset(void);
int sel_edit_changed(void);
/* arrangements kept under names (sel_scr's); one may be in use: sel_edit_save keeps the arrangement in it too */
int sel_prof_count(void);
const char *sel_prof_name(int k);
int sel_prof_now(void);                     /* the one in use, or -1 */
int sel_prof_kept(void);                    /* the arrangement now is what the one in use holds */
int sel_prof_new(void);                     /* the arrangement now as a new one ("Profile n"), in use from here; 0: no room, or not written */
int sel_prof_load(int k);                   /* it is the arrangement, saved, and in use */
int sel_prof_rename(const char *name);      /* the one in use */
void sel_prof_delete(void);                 /* the one in use: the arrangement stays */
/* the stages this game draws from for a Quickplay match (hle_online_stages.c) */
int sel_online_mode(void);
int sel_online_has(uint64_t id);            /* a ui_stage_id is one of them */
void sel_online_next(int dir);              /* the next of the three lists, kept with Save */
int sel_online_keep(int mode);              /* that one, kept at once */
int sel_online_stage(int i);                /* the stage select's icon i: 1 in, 0 out, -1 no stage (Random) */
int sel_online_count(void);
void sel_online_flip(int i);                /* out, or in again: the player's own list from here */
int sel_button_box(float box[4]);           /* the button on the screen that is up: 0 while there is none */
int sel_button_hand(void);                  /* (a hand is on it) */
int sel_take_open(void);                    /* it was pressed: the menu opens the page (sel_scr set to that screen) */
uint64_t sel_buttons(uint32_t player, uint64_t buttons);   /* (hle_hid.c) */

/* host.c: the layouts laid out each frame; what the root is (0: none of these screens) */
int sel_root(uint64_t root, float wide);
int sel_pane(uint64_t pane);
int sel_on(void);
/* the screens' updates (hle_cursor_mouse.c, host.c): before and after the game's */
void sel_css_update(uint64_t scene, int after);
void sel_sss_update(uint64_t scene, int after);
#endif
