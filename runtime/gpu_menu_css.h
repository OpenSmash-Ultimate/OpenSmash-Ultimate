/* The settings menu's page of the character select's and the stage select's arrangement (gpu_menu.c includes it; the
 * arranging itself is hle_select_screens.c; sel_scr says which of the two). On the character select it is a panel over the
 * players' half, on the stage select one at the left, over the stage's preview, and the icons beside it are the
 * preview: every change shows there at once, a click on a fighter chooses it, dragging it takes it along through the others'
 * places, and dragging one of its corners makes it bigger or smaller. Nothing is kept until Save; Cancel, B or Esc put the screen back as it was. */
static int css_editing, css_who = -1, css_drag = -1;   /* (who: the fighter chosen, -1 all; drag: the one held) */
#define CSS_STAGE (sel_scr == 1)
/* what the colour bar is about: the effect behind the fighters (its three layers, two colours each), or the lines behind it */
enum { PART_ALL, PART_FX, PART_LINES = PART_FX + 6, PARTS_N };
static int css_part;
static int css_color(void) { return CSS_STAGE || css_part == PART_LINES ? sel_cfg.hue : sel_cfg.fx[css_part == PART_ALL ? 0 : css_part - PART_FX]; }
static void css_color_set(int v)
{
    if (CSS_STAGE || css_part == PART_LINES)
        sel_cfg.hue = v;
    else if (css_part != PART_ALL)
        sel_cfg.fx[css_part - PART_FX] = v;
    else
    { /* (a family of them: beside it on the wheel, and lighter towards the front) */
        int h = v % 360, k = v < 0 ? 0 : v >= SEL_WHITE ? 3 : v / 360;
        const int q[6] = {v, (h + 28) % 360 + 360 * k, (h + 340) % 360 + (k == 2 ? 720 : 0), h + (k == 2 ? 0 : 360), h + 360, SEL_WHITE};
        for (int i = 0; i < 6; i++)
            sel_cfg.fx[i] = v < 0 ? -1 : k == 3 ? v : q[i];
    }
}
#define CSS_T(chara, stage) (CSS_STAGE ? stage : chara)
static struct { int i, cx, cy; float w, h, px, py, x, y; } css_grab = {-1}; /* (a corner held: whose, which, its size and the pointer and the corner then) */
static int css_held, css_from[2];                                        /* (it is held at another icon's width, 1, or height, 2; the icon's size as it was taken) */
static void css_open(void)
{
    if (!css_editing)
        sel_edit_begin();
    css_editing = 1;
    css_prof = 0;
    css_who = css_drag = css_grab.i = -1;
    css_bar = 0;
    page = P_CSS;
    sel[P_CSS] = top[P_CSS] = 0;
    foot = 0;
}
static void css_drop(void) /* (what was not saved is undone) */
{
    css_prof = 0;
    if (!css_editing)
        return;
    if (sel_edit_changed())
        menu_toast(ui_text(CSS_T("Character select: the changes were not saved.", "Stage select: the changes were not saved.")));
    sel_edit_cancel();
    css_editing = 0;
}
static void css_arranged(void) /* (a size or a place of one's own: not the game's arrangement any more) */
{
    int w, h;
    if (sel_mode_now() != SEL_GAME)
        return;
    sel_icon_size(-1, &w, &h);
    sel_cfg.mode = SEL_CUSTOM;
    sel_cfg.w = w;
    sel_cfg.h = h;
}
static void prof_rows(void);
static const char *const CSS_MODES[SEL_MODES] = {"automatic", "the game's own", "fill the screen", "custom size"};
static int css_removing(void) { return CSS_STAGE && !css_prof && sel[page] < nrows && rows[sel[page]].id == R_CSS_ONLINE; }   /* (a click takes a stage out) */
static void css_rows(void)
{
    if (css_prof)
    {
        prof_rows();
        return;
    }
    static const char *const REACH[] = {"the whole screen", "21:9", "16:9"};
    int w, h, all = css_who < 0 || css_who >= sel_count();
    if (all)
        css_who = -1;
    Row *r = add(R_CSS_MODE, K_CHOICE, W_NOW, "Layout",
                 CSS_T("automatic: the game's own on a 16:9 screen, the fighters made bigger to fill a wider one. fill the screen: always as big as fits. "
                       "custom size: the width and height set here.",
                       "automatic: the game's own on a 16:9 screen, the stages made bigger to fill a wider one. fill the screen: always as big as fits. "
                       "custom size: the width and height set here. A stage bigger than the game's has its sharper preview picture."));
    snprintf(r->value, sizeof r->value, "%s", ui_text(CSS_MODES[sel_cfg.mode]));
    r = add(R_CSS_REACH, K_CHOICE, W_NOW, "How far across", CSS_T("How much of a wide screen the fighters may use (32:9 at most).", "How much of a wide screen the stages may use."));
    snprintf(r->value, sizeof r->value, "%s", ui_text(REACH[sel_cfg.span]));
    r = add(R_CSS_ROW, K_CHOICE, W_NOW, CSS_T("Fighters in a row", "Stages in a row"), "auto: as many as makes them biggest, or as fit across at a custom size.");
    if (sel_cfg.per_row)
        snprintf(r->value, sizeof r->value, "%d", sel_cfg.per_row);
    else
        snprintf(r->value, sizeof r->value, "%s", ui_text("auto"));
    r = add(R_CSS_GAP, K_CHOICE, W_NOW, "Space between", CSS_T("The space between the fighters' icons.", "The space between the stages."));
    snprintf(r->value, sizeof r->value, "%d", sel_cfg.gap);
    r = add(R_CSS_BLACK, K_CHOICE, W_NOW, "Black background", CSS_T("The black behind the fighters' icons. off: the menu's own background shows there.", "The black behind the stages, and the color round it. off: the menu's own background shows there."));
    snprintf(r->value, sizeof r->value, "%s", on_off(sel_cfg.black));
    if (CSS_STAGE)
    {
        r = add(R_CSS_SHARP, K_CHOICE, W_NOW, "Sharp pictures", "always: every stage has its sharp preview picture, whatever its size, and always fills its place: the small, blurry pictures and shrunken icons are not used. "
                                                              "They come in as the game loads them. bigger ones: only on stages bigger than the game's own.");
        snprintf(r->value, sizeof r->value, "%s", ui_text(sel_cfg.sharp ? "always" : "bigger ones"));
        r = add(R_CSS_ONLINE, K_CHOICE, W_NOW, "Online stages", "The stages your game picks from in Quickplay. While this row is chosen, click on a stage to remove it or to put it back: the dark ones are removed. "
                                                               "With a controller: choose a stage under Change, then come back here. You can still play on every stage offline.");
        if (!all && sel_online_stage(css_who) >= 0)
            snprintf(r->value, sizeof r->value, "%s", ui_text(sel_online_stage(css_who) ? "this one: in" : "this one: removed"));
        else
            snprintf(r->value, sizeof r->value, "%s (%d)", ui_text(ONLINE_STAGES[sel_online_mode()]), sel_online_count());
    }
    if (!CSS_STAGE)
    {
        static const char *const PART[PARTS_N] = {"the whole effect", "background", "background, 2nd", "splashes", "splashes, 2nd", "sparks", "sparks, 2nd", "lines of light"};
        r = add(R_CSS_PART, K_CHOICE, W_NOW, "Color of", "The effect behind each fighter: a background, splashes of color over it, and sparks. Each goes from its color to its 2nd one and back. "
                                                        "the whole effect: all six at once, matched to one color. lines of light: those behind the icons.");
        snprintf(r->value, sizeof r->value, "%s", ui_text(PART[css_part]));
    }
    r = add(R_CSS_HUE, K_CHOICE, W_NOW, CSS_T("Color", "Moving lines' color"), CSS_T("Click on the bar: lighter at its top, darker at its bottom, white and black at its right end. Or Left and Right. The box at its left: the game's own colors.",
                                                                                 "The lines of light behind the icons. Click on the bar, or Left and Right. The box at its left: the game's own."));
    if (css_color() < 0)
        snprintf(r->value, sizeof r->value, "%s", ui_text("the game's own"));
    else
        snprintf(r->value, sizeof r->value, "%d", css_color());
    r = add(R_CSS_WHO, K_CHOICE, W_NOW, "Change", CSS_T("All fighters, or one: click on it above, or go through them with Left and Right. With the mouse: drag it to another place, or drag its corner to make it bigger. It stops for a bit at the others' width and height: hold Ctrl to move freely.",
                                                       "All stages, or one: click on it, or go through them with Left and Right. With the mouse: drag it to another place, or drag its corner to make it bigger. It stops for a bit at the others' width and height: hold Ctrl to move freely."));
    snprintf(r->value, sizeof r->value, "%s", all ? ui_text(CSS_T("all fighters", "all stages")) : sel_icon_name(css_who));
    sel_icon_size(css_who, &w, &h);
    r = add(R_CSS_W, K_CHOICE, W_NOW, "Icon width", CSS_T("Wider or narrower. The picture, the name and the lines keep their shape. An icon tall and wide enough shows the whole fighter. (All made smaller together if they do not fit.)",
                                                    "Wider or narrower. The picture keeps its shape, and fills the icon. (All made smaller together if they do not fit.)"));
    snprintf(r->value, sizeof r->value, "%d", w);
    r = add(R_CSS_H, K_CHOICE, W_NOW, "Icon height", CSS_T("Taller or flatter. The picture, the name and the lines keep their shape. An icon tall and wide enough shows the whole fighter. (All made smaller together if they do not fit.)",
                                                     "Taller or flatter. The picture keeps its shape, and fills the icon. (All made smaller together if they do not fit.)"));
    snprintf(r->value, sizeof r->value, "%d", h);
    r = add(R_CSS_PLACE, K_CHOICE, W_NOW, "Place", CSS_T("Moves the fighter chosen forward or back. With the mouse: drag it through the others.", "Moves the stage chosen forward or back. With the mouse: drag it through the others."));
    if (all)
        snprintf(r->value, sizeof r->value, "%s", ui_text(CSS_T("choose a fighter first", "choose a stage first")));
    else
        snprintf(r->value, sizeof r->value, "%d / %d", sel_icon_place(css_who) + 1, sel_count());
    if (!CSS_STAGE)
    {
        static const char *const RENDER[RENDER_MODES] = {"automatic", "every fighter", "off"};
        r = add(R_CSS_RENDER, K_CHOICE, W_NOW, "Full renders", "The whole fighter on its icon in place of the small, cut off picture. automatic: on icons drawn out wide and on big ones. "
                                                             "every fighter: whatever the icons' size. off: never.");
        snprintf(r->value, sizeof r->value, "%s", ui_text(RENDER[sel_cfg.render]));
        r = add(R_CSS_CLOSER, K_CHOICE, W_NOW, "Render size", "100%: the whole fighter. More: closer, from the head down, the feet out of the icon.");
        snprintf(r->value, sizeof r->value, "%d%%", 100 + sel_cfg.closer);
    }
    add(R_CSS_PROFS, K_ACTION, W_NONE, "Profiles", "Arrangements kept under names: save this one as a new profile, or load another.");
    add(R_CSS_RESET, K_ACTION, W_NONE, "Back to the start", "Everything on this page as it was at first. Kept only with Save.");
    static char save_help[2][160];
    if (sel_prof_now() >= 0)
        snprintf(save_help[sel_scr], sizeof save_help[0], ui_text("Keeps this arrangement, in the profile %s too, and closes."), sel_prof_name(sel_prof_now()));
    r = add(R_CSS_SAVE, K_ACTION, W_NONE, "Save", CSS_T("Keeps this arrangement (config/character_select.ini) and closes.", "Keeps this arrangement (config/stage_select.ini) and closes."));
    if (sel_prof_now() >= 0)
        r->help = save_help[sel_scr];
    add(R_CSS_CANCEL, K_ACTION, W_NONE, "Cancel", CSS_T("Puts the character select back as it was.", "Puts the stage select back as it was."));
}
/* ---- the profiles --------------------------------------------------------------------------- */
/* The page's second face: the list, the one in use marked, and what is done with it. A profile loaded is on the icons behind
 * at once, and saved as the arrangement; Save on the first face keeps changes in the profile in use. */
static int prof_top;       /* (the first of the list that is shown) */
static int prof_seen = -1; /* (the row the list was last brought to: the wheel moves the view alone) */
static void prof_wheel(int dir)
{
    prof_top += dir; /* (kept inside the list where it is drawn) */
}
static void prof_rows(void)
{
    static char help[3][160];
    int n = sel_prof_count(), now = sel_prof_now();
    for (int k = 0; k < n; k++)
    {
        Row *r = add(R_PROF_FIRST + k, K_ACTION, W_NONE, "", k == now ? "The profile in use: Save keeps your changes in it." : "Loads this profile: the icons are arranged as it has them.");
        snprintf(r->label, sizeof r->label, "%s", sel_prof_name(k));
        if (k == now)
            snprintf(r->value, sizeof r->value, "%s", ui_text(sel_prof_kept() ? "in use" : "in use, changed"));
    }
    if (now >= 0 && !sel_prof_kept())
    {
        snprintf(help[2], sizeof help[2], ui_text("Keeps the icons and settings as they are now in the profile in use, %s."), sel_prof_name(now));
        add(R_PROF_KEEP, K_ACTION, W_NONE, "Save the changes", "")->help = help[2];
    }
    add(R_PROF_NEW, K_ACTION, W_NONE, "Save as a new profile", "Keeps the icons and settings as they are now under a new name. The profile you had in use stays as it was saved.");
    if (now >= 0)
    {
        snprintf(help[0], sizeof help[0], ui_text("Gives the profile in use, %s, another name."), sel_prof_name(now));
        snprintf(help[1], sizeof help[1], ui_text("Deletes the profile in use, %s. The icons stay as they are now."), sel_prof_name(now));
        add(R_PROF_NAME, K_ACTION, W_NONE, "Rename", "")->help = help[0];
        add(R_PROF_DELETE, K_ACTION, W_NONE, "Delete", "")->help = help[1];
    }
    add(R_PROF_BACK, K_ACTION, W_NONE, "Back", "Back to arranging the icons.");
}
static void prof_close(void)
{
    css_prof = 0;
    sel[page] = 0;
}
static void prof_load(int k)
{
    char t[120];
    if (sel_prof_load(k))
        snprintf(t, sizeof t, ui_text("Profile %s loaded."), sel_prof_name(k));
    else
        snprintf(t, sizeof t, "%s", ui_text("That profile could not be read."));
    menu_toast(t);
}
static void prof_ask_yes(int id) /* (a question answered yes) */
{
    if (id == R_PROF_DELETE)
    {
        sel_prof_delete();
        sel[page] = 0;
    }
    else if (id < R_PROF_KEEP)
        prof_load(id - R_PROF_FIRST);
}
static void prof_action(int id)
{
    if (id < R_PROF_KEEP)
    {
        int k = id - R_PROF_FIRST;
        if (sel_prof_kept())
        { /* (nothing would be lost) */
            if (k != sel_prof_now())
                prof_load(k);
        }
        else
            confirm = id;
    }
    else if (id == R_PROF_KEEP)
    {
        char t[120];
        sel_edit_save();
        snprintf(t, sizeof t, ui_text(sel_prof_kept() ? "Saved in the profile %s." : "The profile could not be saved."), sel_prof_name(sel_prof_now()));
        menu_toast(t);
        sel[page] = sel_prof_now() >= 0 ? sel_prof_now() : 0;
    }
    else if (id == R_PROF_NEW)
    {
        if (sel_prof_new())
        {
            sel[page] = sel_prof_now();
            start_edit(R_PROF_NAME);
        }
        else
            menu_toast(ui_text(sel_prof_count() >= SEL_PROFS ? "There is no room for more profiles: delete one first." : "The profile could not be saved."));
    }
    else if (id == R_PROF_NAME)
        start_edit(R_PROF_NAME);
    else if (id == R_PROF_DELETE)
        confirm = id;
    else
        prof_close();
}
static void prof_named(const char *name)
{
    if (!sel_prof_rename(name))
        menu_toast(ui_text("The profile could not be saved."));
}

static int css_change(int id, int dir)
{
    int w, h, n = sel_count();
    switch (id)
    {
    case R_CSS_MODE:
        sel_cfg.mode = cycle(sel_cfg.mode, SEL_MODES, dir);
        return 1;
    case R_CSS_REACH:
        sel_cfg.span = cycle(sel_cfg.span, 3, dir);
        return 1;
    case R_CSS_ROW: /* (auto, then 3 to 45) */
        sel_cfg.per_row = !sel_cfg.per_row ? (dir > 0 ? 3 : 45) : sel_cfg.per_row + dir < 3 || sel_cfg.per_row + dir > 45 ? 0 : sel_cfg.per_row + dir;
        if (sel_cfg.per_row)
            css_arranged();
        return 1;
    case R_CSS_GAP:
        sel_cfg.gap = sel_cfg.gap + dir < 0 ? 0 : sel_cfg.gap + dir > 60 ? 60 : sel_cfg.gap + dir;
        return 1;
    case R_CSS_BLACK:
        sel_cfg.black = !sel_cfg.black;
        return 1;
    case R_CSS_SHARP:
        sel_cfg.sharp = !sel_cfg.sharp;
        return 1;
    case R_CSS_ONLINE:
        if (css_who >= 0 && sel_online_stage(css_who) >= 0)
            sel_online_flip(css_who);
        else
            sel_online_next(dir);
        return 1;
    case R_CSS_PART:
        css_part = cycle(css_part, PARTS_N, dir);
        return 1;
    case R_CSS_HUE: /* (the game's, then round the wheel, round it lighter and darker, white and black) */
    {
        int v = css_color();
        if (v >= SEL_WHITE)
            v = v + dir >= SEL_COLORS ? -1 : v + dir < SEL_WHITE ? SEL_WHITE - 10 : v + dir;
        else if (v < 0)
            v = dir > 0 ? 0 : SEL_BLACK;
        else
            v = v + dir * 10 < 0 ? -1 : v + dir * 10 > SEL_WHITE ? SEL_WHITE : v + dir * 10;
        css_color_set(v);
        return 1;
    }
    case R_CSS_WHO: /* (all, then in the order they stand) */
    {
        int at = css_who < 0 ? 0 : sel_icon_place(css_who) + 1;
        if (n <= 0)
            return 1;
        at = cycle(at, n + 1, dir);
        css_who = -1;
        for (int i = 0; at && i < n; i++)
            if (sel_icon_place(i) == at - 1)
                css_who = i;
        return 1;
    }
    case R_CSS_W:
    case R_CSS_H:
        sel_icon_size(css_who, &w, &h);
        if (css_who < 0)
        { /* (everyone's: from here on a custom size) */
            sel_cfg.mode = SEL_CUSTOM;
            sel_cfg.w = w;
            sel_cfg.h = h;
        }
        else
            css_arranged();
        sel_icon_resize(css_who, w + (id == R_CSS_W ? dir * 4 : 0), h + (id == R_CSS_H ? dir * 4 : 0));
        return 1;
    case R_CSS_PLACE:
        if (css_who >= 0)
        {
            css_arranged();
            sel_icon_move(css_who, sel_icon_place(css_who) + dir);
        }
        return 1;
    case R_CSS_RENDER:
        sel_cfg.render = cycle(sel_cfg.render, RENDER_MODES, dir);
        return 1;
    case R_CSS_CLOSER:
        sel_cfg.closer = sel_cfg.closer + dir * 10 < 0 ? 0 : sel_cfg.closer + dir * 10 > 200 ? 200 : sel_cfg.closer + dir * 10;
        return 1;
    case R_CSS_PROFS:
        css_prof = 1;
        css_who = css_drag = css_grab.i = -1;
        prof_top = 0;
        prof_seen = -1;
        sel[page] = sel_prof_now() >= 0 ? sel_prof_now() : sel_prof_count();
        return 1;
    case R_CSS_RESET:
        sel_edit_reset();
        css_who = -1;
        return 1;
    case R_CSS_SAVE:
        sel_edit_save();
        css_editing = 0;
        {
            char t[120];
            if (sel_prof_now() >= 0)
                snprintf(t, sizeof t, ui_text("Saved in the profile %s."), sel_prof_name(sel_prof_now()));
            else
                snprintf(t, sizeof t, "%s", ui_text(CSS_T("Character select saved.", "Stage select saved.")));
            menu_toast(t);
        }
        close_menu();
        return 1;
    case R_CSS_CANCEL:
        css_drop();
        close_menu();
        return 1;
    }
    return 0;
}

/* ---- the mouse on the preview -------------------------------------------------------------- */
static int css_point(float *x, float *y) /* (the pointer as the icons are placed: 1080 high, y up) */
{
    LONG at = mouse_at;
    if (at == -1 || draw_h <= 0)
        return 0;
    *x = ((float)((u32)at >> 16) / 65534.0f - 0.5f) * 1080 * draw_w / draw_h;
    *y = (0.5f - (float)((u32)at & 0xFFFF) / 65534.0f) * 1080;
    return 1;
}
static int css_under(void) /* (the fighter under the pointer, or -1) */
{
    float x, y;
    return css_point(&x, &y) ? sel_icon_at(x, y) : -1;
}
/* the corner under the pointer: the chosen icon's before the one it is over (icons side by side share theirs) */
static int css_corner(int *cx, int *cy)
{
    float x, y, b[4];
    if (!css_point(&x, &y))
        return -1;
    int two[2] = {css_who, sel_icon_at(x, y)};
    for (int k = 0; k < 2; k++)
    {
        if (two[k] < 0 || !sel_icon_box(two[k], b))
            continue;
        float in = fminf(16, fminf(b[2], b[3]) / 4), out = k ? 0 : 10;
        float ex = fabsf(x - b[0]) - b[2] / 2, ey = fabsf(y - b[1]) - b[3] / 2; /* (outside its sides; less than 0 inside) */
        if (ex < -in || ex > out || ey < -in || ey > out)
            continue;
        *cx = x > b[0] ? 1 : -1;
        *cy = y > b[1] ? 1 : -1;
        return two[k];
    }
    return -1;
}
static int css_over_panel(void);
static int css_hover(void) /* (the pointer moved; 1: something is held) */
{
    float x, y;
    int cx, cy, i;
    if (css_grab.i >= 0)
    {
        if (css_point(&x, &y))
        {
            float dx = x - css_grab.px, dy = y - css_grab.py;
            /* (it stops for a bit at the others' sizes; Ctrl held: it does not) */
            css_held = sel_icon_stretch(css_grab.i, css_grab.cx, css_grab.cy, css_grab.x + dx, css_grab.y + dy, css_grab.w, css_grab.h, dx, dy, GetAsyncKeyState(VK_CONTROL) & 0x8000 ? NULL : css_from);
        }
        return 1;
    }
    if (css_drag >= 0)
    {
        if (css_point(&x, &y) && !hit_at(NULL) && css_under() != css_drag)
        {
            css_arranged();
            sel_icon_carry(css_drag, x, y);
        }
        return 1;
    }
    i = css_docked() && !css_prof && !css_removing() && !hit_at(NULL) && !css_over_panel() ? css_corner(&cx, &cy) : -1;
    InterlockedExchange(&pointer_shape, i < 0 ? 0 : cx * cy < 0 ? 1 : 2);
    return 0;
}
static void css_bar_at(void)
{
    for (int i = 0; i < nhits; i++)
        if (hits[i].kind == HIT_HUE && mouse_at != -1)
        {
            float x = (float)((u32)mouse_at >> 16) / 65534.0f * draw_w, u = (x - hits[i].value_x) / (hits[i].value_mid - hits[i].value_x);
            float d = ((float)((u32)mouse_at & 0xFFFF) / 65534.0f * draw_h - hits[i].num0) / (hits[i].num1 - hits[i].num0); /* (down the bar) */
            css_color_set(u < 0 ? -1 : u >= 1 ? (d < 0.5f ? SEL_WHITE : SEL_BLACK) : (int)(u * 360) + (d < 0.333f ? 360 : d > 0.667f ? 720 : 0));
        }
}
static int css_over_panel(void) /* (what is under it is not clicked through it) */
{
    if (mouse_at == -1 || !CSS_STAGE)
        return 0;
    float s = draw_h / 1080, p = draw_w / 2 - 304 * s < 690 * s ? draw_w / 2 - 304 * s : 690 * s;
    return (float)((u32)mouse_at >> 16) / 65534.0f * draw_w < p && (float)((u32)mouse_at & 0xFFFF) / 65534.0f * draw_h < 982 * s;
}
static int css_mouse(int v, const Hit *t) /* (1: it was this page's) */
{
    if (page != P_CSS)
        return 0;
    if (v == MENU_MOUSE_LEFT_UP)
    {
        css_hover(); /* (as far as the pointer came) */
        css_drag = css_grab.i = -1;
        css_bar = 0;
        css_hover();
        return 1;
    }
    if (v != MENU_MOUSE_LEFT)
        return 0;
    if (t && t->kind == HIT_HUE)
    {
        css_bar = 1;
        for (int i = 0; i < nrows; i++)
            if (rows[i].id == R_CSS_HUE)
                sel[page] = i;
        css_bar_at();
        return 1;
    }
    if (!t && css_docked() && !css_prof && !css_over_panel())
    {
        if (css_removing())
        { /* (neither held nor dragged) */
            css_who = -1;
            sel_online_flip(css_under());
            return 1;
        }
        int cx = 0, cy = 0, i = css_corner(&cx, &cy);
        float b[4];
        if (i >= 0 && css_point(&css_grab.px, &css_grab.py) && sel_icon_box(i, b))
        {
            css_arranged();
            css_who = css_grab.i = i;
            css_held = 0;
            sel_icon_size(i, &css_from[0], &css_from[1]);
            css_grab.cx = cx;
            css_grab.cy = cy;
            css_grab.x = b[0] + (float)cx * b[2] / 2;
            css_grab.y = b[1] + (float)cy * b[3] / 2;
            css_grab.w = b[2];
            css_grab.h = b[3];
            return 1;
        }
        css_who = css_drag = css_under();
        return 1;
    }
    return 0;
}

/* ---- drawn ----------------------------------------------------------------------------------- */
static unsigned css_rgb(int v)
{
    float c[3];
    sel_rgb(v, c);
    return OVL_RGBA((unsigned)(255 * c[0]), (unsigned)(255 * c[1]), (unsigned)(255 * c[2]), 255);
}
static void css_frame(int i, float w, float h, float s, int moving)
{
    float b[4];
    if (!sel_icon_box(i, b))
        return;
    float x = w / 2 + (b[0] - b[2] / 2) * s, y = h / 2 - (b[1] + b[3] / 2) * s, bw = b[2] * s, bh = b[3] * s, e = 5 * s;
    unsigned c = moving ? OVL_RGBA(255, 255, 255, 255) : wave_color(0.5f + 0.5f * sinf((float)fmod(menu_secs() * 3, 6.2831853)));
    ovl_rect(x - e, y - e, bw + 2 * e, e, c);
    ovl_rect(x - e, y + bh, bw + 2 * e, e, c);
    ovl_rect(x - e, y, e, bh, c);
    ovl_rect(x + bw, y, e, bh, c);
}
static void css_corners(int i, float w, float h, float s) /* (an angle in each corner) */
{
    float b[4];
    if (!sel_icon_box(i, b))
        return;
    float n = fminf(20, fminf(b[2], b[3]) / 3) * s, e = 5 * s;
    for (int k = 0; k < 4; k++)
    {
        float cx = k & 1 ? 1.f : -1.f, cy = k & 2 ? 1.f : -1.f, x = w / 2 + (b[0] + cx * b[2] / 2) * s, y = h / 2 - (b[1] + cy * b[3] / 2) * s;
        for (int o = 1; o >= 0; o--)
        {
            float q = (float)o * 2 * s;
            unsigned c = o ? NIGHT : SNOW;
            ovl_rect((cx > 0 ? x - n : x) - q, (cy > 0 ? y : y - e) - q, n + 2 * q, e + 2 * q, c);
            ovl_rect((cx > 0 ? x - e : x) - q, (cy > 0 ? y : y - n) - q, e + 2 * q, n + 2 * q, c);
        }
    }
}
static void prof_draw(float px, float pw, float top_y, int side, float s)
{
    int n = sel_prof_count(), fit = 7;
    float cw = side ? pw : (pw - 24 * s) / 2, rh = (side ? 54 : 42) * s, size = 25 * s, y0 = top_y + (side ? 60 : 46) * s;
    if (sel[page] < n && sel[page] != prof_seen)
    { /* (the one under the cursor stays in sight) */
        if (sel[page] < prof_top)
            prof_top = sel[page];
        if (sel[page] >= prof_top + fit)
            prof_top = sel[page] - fit + 1;
    }
    prof_seen = sel[page];
    if (prof_top > n - fit)
        prof_top = n > fit ? n - fit : 0;
    if (prof_top < 0)
        prof_top = 0;
    if (!n)
    {
        ovl_game_font(3);
        char wrapped[300];
        wrap_w(ui_text("No profiles yet. Save as a new profile keeps the icons as they are now under a name."), 23 * s, cw - 40 * s, wrapped, sizeof wrapped);
        ovl_text(px + 18 * s, y0 + 8 * s, 23 * s, INK, wrapped);
        ovl_game_font(2);
    }
    for (int i = 0; i < nrows; i++)
    {
        const Row *r = &rows[i];
        int on = i == sel[page], list = i < n;
        if (list && (i < prof_top || i >= prof_top + fit))
            continue;
        int at = list ? i - prof_top : i - n;
        float x = px + (list || side ? 0 : cw + 24 * s), y = y0 + (float)(at + (side && !list ? fit : 0)) * rh, rw = cw - (list && n > fit ? 20 * s : 0);
        const Hit *over = hit_at(NULL);
        pill(x, y, rw, rh - 7 * s, s, on, over && over->kind == HIT_ROW && over->a == r->id);
        Hit *t = hit_add(x, y - 3 * s, rw, rh, HIT_ROW, r->id, 0);
        snprintf(t->label, sizeof t->label, "%s", r->label);
        ovl_game_font(1);
        if (!list)
            pill_text(x, y, rw, rh - 7 * s, size, s, on, r->label);
        else
        {
            const char *v = r->value;
            float ty = y + (rh - 7 * s - size) / 2 - 2 * s;
            if (on)
                edged(x + 16 * s, ty, size, 1.6f * s, SNOW, r->label);
            else
                ovl_text(x + 16 * s, ty, size, INK, r->label);
            float vx = x + rw - 20 * s - ovl_text_w(size, v);
            if (v[0] && on)
                edged(vx, ty, size, 1.6f * s, OVL_RGBA(255, 232, 60, 255), v);
            else if (v[0])
                ovl_text(vx, ty, size, SEA, v);
        }
        ovl_game_font(2);
    }
    if (n > fit)
    { /* (where in the list) */
        float bh = (float)fit * rh - 7 * s;
        ovl_rect(px + cw - 10 * s, y0, 8 * s, bh, OVL_RGBA(0, 0, 0, 60));
        ovl_rect(px + cw - 10 * s, y0 + bh * (float)prof_top / (float)n, 8 * s, bh * (float)fit / (float)n, SEA);
    }
}
static void css_draw(float w, float h, float s)
{
    nhits = 0;
    draw_w = w;
    draw_h = h;
    enum { LEFT = 7 }; /* (the rows of the left column: the whole screen's; the right one's: the fighters' and Save) */
    int side = CSS_STAGE; /* (the stages take the whole height: the panel stands at the left, one column) */
    float top_y = side ? 8 * s : h - 412 * s, help_h = side ? 250 * s : 66 * s, pw = w * 0.96f < h * 1.72f ? w * 0.96f : h * 1.72f, px = floorf((w - pw) / 2);
    float bx0 = 0, bw_ = w, by1 = h; /* (the panel: from there, so wide, down to there) */
    if (side)
    { /* (up to the first stages: 294 of 960 left of the middle) */
        bw_ = w / 2 - 304 * s < 690 * s ? w / 2 - 304 * s : 690 * s;
        px = 16 * s;
        pw = bw_ - 32 * s;
        by1 = 60 * s + 13 * 50 * s + 24 * s + help_h;
    }
    if (css_removing()) /* (the stages Quickplay leaves out: dark, a line through them) */
        for (int i = 0; i < sel_count(); i++)
        {
            float b[4];
            if (sel_online_stage(i) != 0 || !sel_icon_box(i, b))
                continue;
            float x = w / 2 + (b[0] - b[2] / 2) * s, y = h / 2 - (b[1] + b[3] / 2) * s;
            ovl_rect(x, y, b[2] * s, b[3] * s, OVL_RGBA(0, 0, 0, 185));
            ovl_rect(x + b[2] * 0.3f * s, y + (b[3] / 2 - 3) * s, b[2] * 0.4f * s, 6 * s, OVL_RGBA(226, 44, 60, 255));
        }
    if (css_drag < 0 && css_grab.i < 0 && !css_prof && !css_removing())
    { /* (the one under the pointer: its corners, to be taken) */
        int at = css_docked() && !css_over_panel() ? css_under() : -1;
        if (at >= 0 && at != css_who)
            css_corners(at, w, h, s);
    }
    if (css_who >= 0)
    {
        css_frame(css_who, w, h, s, css_drag >= 0);
        css_corners(css_who, w, h, s);
    }
    float gb[4];
    if (css_grab.i >= 0 && sel_icon_box(css_grab.i, gb))
    { /* (its size, while it changes) */
        char t[32];
        int iw, ih;
        sel_icon_size(css_grab.i, &iw, &ih);
        snprintf(t, sizeof t, "%d x %d", iw, ih);
        unsigned gold = OVL_RGBA(255, 232, 60, 255);
        char tw_[16];
        snprintf(tw_, sizeof tw_, "%d", iw);
        ovl_game_font(1);
        float tw = ovl_text_w(24 * s, t), tx = w / 2 + gb[0] * s - tw / 2, ty = h / 2 - gb[1] * s - 16 * s;
        ovl_rect(tx - 12 * s, ty - 4 * s, tw + 24 * s, 36 * s, OVL_RGBA(0, 0, 0, 200));
        ovl_text(tx, ty, 24 * s, css_held & 2 ? gold : SNOW, t); /* (a width or a height it is held at: gold) */
        if (css_held == 1 || css_held == 2)
            ovl_text(tx, ty, 24 * s, css_held == 1 ? gold : SNOW, tw_);
        ovl_game_font(2);
    }
    ovl_rect(bx0, side ? 0 : top_y, bw_, side ? by1 : by1 - top_y, AIR_(244));
    if (side)
        ovl_rect(bw_ - 5 * s, 0, 5 * s, by1, SEA);
    else
        ovl_rect(0, top_y, w, 5 * s, SEA);
    ovl_rect(bx0, by1 - help_h, bw_, help_h, NIGHT);
    {
        ovl_game_font(1);
        const char *title = css_prof ? ui_text("Profiles") : ui_text(CSS_T("Character select", "Stage select"));
        float tw = ovl_text_w(30 * s, title);
        plate(px, top_y - 6 * s, tw + 70 * s, 44 * s, 14 * s, NIGHT, NIGHT);
        ovl_letter_shadow(0);
        ovl_text(px + 34 * s, top_y, 30 * s, SKY, title);
        ovl_letter_shadow(1);
        ovl_game_font(2);
    }
    char t_[480];
    if (toast_now(t_, sizeof t_))
        ovl_text(px + (side ? 270 : 420) * s, top_y + 9 * s, 24 * s, INK, t_);
    if (css_prof)
    {
        prof_draw(px, pw, top_y, side, s);
        goto help;
    }
    float cw = side ? pw : (pw - 24 * s) / 2, rh = (side ? 50 : 42) * s, size = 25 * s;
    for (int i = 0; i < nrows; i++)
    {
        const Row *r = &rows[i];
        int col = !side && i >= LEFT, on = i == sel[page];
        float x = px + (float)col * (cw + 24 * s), y = top_y + (side ? 60 : 46) * s + (float)(col ? i - LEFT : i) * rh, rw = cw;
        if (r->kind == K_ACTION)
        { /* (the four buttons, side by side under the right column's rows; where there is less room each as wide as its words ask) */
            int k = r->id - R_CSS_PROFS;
            rw = (cw - 36 * s) / 4;
            x = px + (side ? 0 : cw + 24 * s) + (float)k * (rw + 12 * s);
            if (side)
            {
                float tw[4], all = 0;
                ovl_game_font(1);
                for (int j = 0; j < 4; j++)
                    all += tw[j] = ovl_text_w(size, rows[i - k + j].label);
                ovl_game_font(2);
                float more = (cw - 36 * s - all) / 4;
                x = px;
                for (int j = 0; j < k; j++)
                    x += tw[j] + more + 12 * s;
                rw = tw[k] + more;
            }
            y = side ? top_y + 72 * s + 12 * rh : top_y + 46 * s + 6 * rh;
        }
        const Hit *over = hit_at(NULL);
        pill(x, y, rw, rh - 7 * s, s, on, over && over->kind == HIT_ROW && over->a == r->id);
        Hit *t = hit_add(x, y - 3 * s, rw, rh, HIT_ROW, r->id, 0);
        snprintf(t->label, sizeof t->label, "%s", r->label);
        ovl_game_font(1);
        if (r->kind == K_ACTION)
        {
            pill_text(x, y, rw, rh - 7 * s, size, s, on, r->label);
            ovl_game_font(2);
            continue;
        }
        float vx = x + cw * 0.44f, ty = y + (rh - 7 * s - size) / 2 - 2 * s;
        if (on)
            edged(x + 16 * s, ty, size, 1.6f * s, SNOW, r->label);
        else
            ovl_text(x + 16 * s, ty, size, INK, r->label);
        if (r->id == R_CSS_HUE)
        { /* the bar: the game's own colour in a box, then round the wheel */
            int v = css_color();
            float bx = vx + 44 * s, bw = x + rw - 50 * s - bx, by = y + 5 * s, bh = rh - 17 * s, ex = bx + bw + 6 * s, third = bh / 3;
            ovl_rect(vx - 2 * s, by - 2 * s, 34 * s, bh + 4 * s, v < 0 ? OVL_RGBA(255, 232, 60, 255) : NIGHT);
            if (CSS_STAGE || css_part == PART_LINES)
                ovl_rect(vx + s, by + s, 28 * s, bh - 2 * s, OVL_RGBA(119, 162, 207, 255));
            else
            { /* (the game's: blue and gold) */
                ovl_rect(vx + s, by + s, 14 * s, bh - 2 * s, OVL_RGBA(52, 172, 236, 255));
                ovl_rect(vx + 15 * s, by + s, 14 * s, bh - 2 * s, OVL_RGBA(236, 190, 40, 255));
            }
            ovl_rect(bx - 2 * s, by - 2 * s, bw + 4 * s, bh + 4 * s, NIGHT);
            for (int d = 0; d < 3; d++) /* (lighter, itself, darker) */
                for (int k = 0; k < 72; k++)
                    ovl_rect(bx + bw * (float)k / 72, by + third * (float)d, bw / 72 + 0.5f, third + 0.5f, css_rgb(k * 5 + (d == 0 ? 360 : d == 2 ? 720 : 0)));
            ovl_rect(ex - 2 * s, by - 2 * s, 30 * s, bh + 4 * s, NIGHT);
            ovl_rect(ex, by, 26 * s, bh / 2, css_rgb(SEL_WHITE));
            if (v >= 0)
            {
                float mx = v >= SEL_WHITE ? ex + 13 * s : bx + bw * (float)(v % 360) / 360, mh = v >= SEL_WHITE ? bh / 2 : third;
                float my = by + (v >= SEL_WHITE ? (float)(v == SEL_BLACK) : v / 360 == 1 ? 0.f : v / 360 == 2 ? 2.f : 1.f) * mh;
                ovl_rect(mx - 5 * s, my - 2 * s, 10 * s, mh + 4 * s, NIGHT);
                ovl_rect(mx - 3 * s, my, 6 * s, mh, SNOW);
            }
            Hit *q_ = hit_add(vx - 2 * s, y, x + rw - vx, rh - 7 * s, HIT_HUE, r->id, 0);
            q_->value_x = bx;
            q_->value_mid = bx + bw;
            q_->num0 = by;
            q_->num1 = by + bh;
            ovl_game_font(2);
            continue;
        }
        char v[380];
        snprintf(v, sizeof v, on ? "< %s >" : "%s", r->value);
        t->value_x = vx;
        t->value_mid = vx + ovl_text_w(size, v) / 2;
        if (on)
            edged(vx, ty, size, 1.6f * s, OVL_RGBA(255, 232, 60, 255), v);
        else
            ovl_text(vx, ty, size, INK, v);
        ovl_game_font(2);
    }
help:;
    const char *help = sel[page] < nrows ? rows[sel[page]].help : NULL;
    if (help)
    {
        char wrapped[1200];
        ovl_game_font(3);
        float hs = 24 * s;
        int n = 1;
        for (;; hs -= s)
        {
            n = 1;
            wrap_w(help, hs, pw - 40 * s, wrapped, sizeof wrapped);
            for (const char *c = wrapped; *c; c++)
                n += *c == '\n';
            if (n <= (side ? 8 : 2) || hs <= 13 * s)
                break;
        }
        float y = by1 - help_h / 2 - (float)n * hs / 2;
        for (const char *c = wrapped; c; y += hs)
        {
            const char *nl = strchr(c, '\n');
            char line[1200];
            snprintf(line, sizeof line, "%.*s", nl ? (int)(nl - c) : (int)strlen(c), c);
            ovl_text(bx0 + (bw_ - ovl_text_w(hs, line)) / 2, y, hs, SNOW, line);
            c = nl ? nl + 1 : NULL;
        }
        ovl_game_font(2);
    }
    boxes_draw(w, h, s);
}
/* the button on either screen, while the menu is closed: the hand presses it (hle_select_screens.c) */
static int is_stage_button(void) { return sel_any_up() == 2; }
static void css_button(float w, float h, float s)
{
    float b[4];
    if (!sel_button_box(b))
        return;
    int over = sel_button_hand();
    ovl_game_font(1);
    float x = w / 2 + (b[0] - b[2] / 2) * s, y = h / 2 - (b[1] + b[3] / 2) * s;
    pill(x, y, b[2] * s, b[3] * s, s, over, 0);
    pill_text(x, y, b[2] * s, b[3] * s, 24 * s, s, over, is_stage_button() ? "Arrange stages" : "Arrange icons");
    ovl_game_font(0);
}
