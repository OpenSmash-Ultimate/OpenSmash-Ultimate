/* The settings menu's drawing as it was before the game's own look (2026-12-22): Settings > Theme > Style "classic".
 * Part of gpu_menu.c, which includes it once: the rows, the pointer's places and everything else are the menu's one set. */
static void classic_box(float x, float y, float w, float h, float s)
{
    ovl_rect(x, y, w, h, OVL_RGBA(14, 16, 24, 245));
    ovl_rect(x, y, w, 3 * s, OVL_RGBA(225, 60, 60, 255));
}

/* A question or an editor over the menu: the menu dimmed, the box lighter and solid. */
static void classic_modal_box(float w, float h, float x, float y, float bw, float bh, float s)
{
    nhits = 0; /* (what is behind it can't be pointed at) */
    ovl_rect(0, 0, w, h, OVL_RGBA(0, 0, 0, 120));
    ovl_rect(x, y, bw, bh, OVL_RGBA(30, 34, 48, 255));
    ovl_rect(x, y, bw, 3 * s, OVL_RGBA(225, 60, 60, 255));
}

static void classic_toast(float w, float h, float s)
{
    char t[480];
    if (!toast_now(t, sizeof t))
        return;
    float size = 28 * s;
    char lines[600];
    wrap(t, (int)((w - 96 * s) / (size / 2)), lines, sizeof lines);
    float widest = 0;
    int n = 0;
    for (const char *at = lines; at; n++)
    {
        const char *nl = strchr(at, '\n');
        char line[600];
        snprintf(line, sizeof line, "%.*s", nl ? (int)(nl - at) : (int)strlen(at), at);
        float lw = text_w(line, size);
        widest = lw > widest ? lw : widest;
        at = nl ? nl + 1 : NULL;
    }
    float tw = widest + 48 * s, th = (float)n * size + 28 * s;
    float x = (w - tw) / 2, y = h - th - 40 * s;
    classic_box(x, y, tw, th, s);
    ovl_text(x + 24 * s, y + 14 * s, size, OVL_RGBA(240, 240, 240, 255), lines);
}

static void classic_mouse_button(float x, float y, float bw, float bh, float size, float s, int kind, unsigned color, const char *text)
{
    const Hit *t = hit_add(x, y, bw, bh, kind, 0, 0);
    ovl_rect(x, y, bw, bh, hit_at(NULL) == t ? OVL_RGBA(55, 62, 90, 255) : OVL_RGBA(40, 45, 62, 255));
    ovl_text(x + 12 * s, y + (bh - size) / 2, size, color, ui_text(text));
}

/* A pad button's picture (L, R beside the tabs: they switch the pages), and the pointer's too. */
static void classic_button_icon(float x, float y, float bw, float bh, float s, int kind, const char *text)
{
    const Hit *t = hit_add(x, y, bw, bh, kind, 0, 0);
    ovl_rect(x, y, bw, bh, hit_at(NULL) == t ? OVL_RGBA(100, 108, 140, 255) : OVL_RGBA(78, 84, 110, 255));
    ovl_rect(x, y + bh - 4 * s, bw, 4 * s, OVL_RGBA(40, 44, 60, 255));
    float size = 30 * s;
    ovl_text(x + (bw - text_w(text, size)) / 2, y + (bh - 4 * s - size) / 2, size, OVL_RGBA(240, 240, 245, 255), text);
}

/* Restart game, Quit game: under every page's rows (on: the cursor is on it). */
static void classic_foot_button(float x, float y, float bw, float bh, float s, int kind, int on, const char *text)
{
    const Hit *t = hit_add(x, y, bw, bh, kind, 0, 0);
    ovl_rect(x, y, bw, bh, on ? OVL_RGBA(225, 60, 60, 255) : hit_at(NULL) == t ? OVL_RGBA(55, 62, 90, 255) : OVL_RGBA(40, 45, 62, 255));
    float size = 26 * s;
    ovl_text(x + (bw - text_w(text, size)) / 2, y + (bh - size) / 2, size, OVL_RGBA(240, 240, 245, 255), text);
}

static void classic_draw(float w, float h, float s)
{
    nhits = 0;
    draw_w = w;
    draw_h = h;
    const unsigned WHITE = OVL_RGBA(240, 240, 245, 255), GREY = OVL_RGBA(150, 155, 170, 255), DIM = OVL_RGBA(110, 115, 130, 255),
                   AMBER = OVL_RGBA(245, 190, 90, 255), ACCENT = OVL_RGBA(225, 60, 60, 255);
    /* (Background opacity, as in the other looks: 60 is what this one had; 100 hides the game) */
    ovl_rect(0, 0, w, h, OVL_RGBA(0, 0, 0, look.opacity >= 100 ? 255 : look.opacity * 5 / 2));
    float px = w * 0.06f, py = h * 0.06f, pw = w * 0.88f, ph = h * 0.88f;
    classic_box(px, py, pw, ph, s);
    ovl_text(px + 32 * s, py + 22 * s, 44 * s, WHITE, page == P_PICKS ? picks_title : ui_text("Settings"));
    char banner[600] = "";
    char status[512];
    net_status(status, sizeof status);
    if (strstr(status, "Room:"))
        snprintf(banner, sizeof banner, ui_text("You are in a netplay room: the game keeps running while this menu is open."));
    else if (!strncmp(status, "Netplay: ", 9) && strchr(status, '\n'))
    { /* (refused, with what differs: its first line) */
        const char *nl = strchr(status, '\n') + 1;
        snprintf(banner, sizeof banner, ui_text("Can't join: %.*s (Online > Now)"), (int)strcspn(nl, "\n"), nl);
    }
    else if (restart_pending)
        snprintf(banner, sizeof banner, ui_text("Some changes take effect when the game starts again: Game > Restart the game."));
    char t[480];
    int have_toast = toast_now(t, sizeof t);
    if (have_toast)
        ovl_text(px + 300 * s, py + 34 * s, 24 * s, WHITE, t); /* (a message, in the menu: here) */
    else if (banner[0])
        ovl_text(px + 300 * s, py + 34 * s, 24 * s, strstr(status, "Room:") ? ACCENT : AMBER, banner);
    { /* a legend in the top right corner: what the amber square on a row means (left out when a message would run into it) */
        const char *key = ui_text("Takes effect on next start");
        float ls = 22 * s, lw = text_w(key, ls), sq = 14 * s, lx0 = px + pw - 32 * s - lw - sq - 10 * s;
        const char *msg = have_toast ? t : banner;
        if (page != P_PICKS && (!msg[0] || px + 300 * s + text_w(msg, 24 * s) + 24 * s < lx0))
        {
            ovl_rect(lx0, py + 40 * s, sq, sq, AMBER);
            ovl_text(lx0 + sq + 10 * s, py + 36 * s, ls, GREY, key);
        }
    }
    /* the pages: tabs across the top, between the L and R buttons that switch them */
    float tab_y = py + 92 * s, tab_h = 56 * s, icon = 56 * s;
    float lx = px + 32 * s, rx_icon = px + pw - 32 * s - icon;
    float tabs_x = lx + icon + 16 * s, tab_w = (rx_icon - 16 * s - tabs_x) / PAGES;
    if (page != P_PICKS) /* (the game's page of switches: no tabs, it is answered or backed out of) */
    {
        classic_button_icon(lx, tab_y + 4 * s, icon, tab_h - 8 * s, s, HIT_PREV, "L");
        classic_button_icon(rx_icon, tab_y + 4 * s, icon, tab_h - 8 * s, s, HIT_NEXT, "R");
    }
    float tab_size = 30 * s; /* (as big as lets the longest name into its tab) */
    for (int i = 0; i < PAGES; i++)
    {
        char name[32];
        snprintf(name, sizeof name, "%d %s", i + 1, ui_text(PAGE_NAMES[i]));
        float wide = text_w(name, 30 * s);
        if (wide > tab_w - 12 * s)
            tab_size = fminf(tab_size, 30 * s * (tab_w - 12 * s) / wide);
    }
    for (int i = 0; i < PAGES && page != P_PICKS; i++)
    {
        int on = page == i || (SUB_PAGE(page) && i == P_PADS);
        float x = tabs_x + (float)i * tab_w;
        const Hit *t = hit_add(x, tab_y, tab_w, tab_h, HIT_PAGE, i, 0);
        if (on)
        {
            ovl_rect(x + 2 * s, tab_y, tab_w - 4 * s, tab_h, OVL_RGBA(55, 62, 90, 255));
            ovl_rect(x + 2 * s, tab_y + tab_h - 4 * s, tab_w - 4 * s, 4 * s, ACCENT);
        }
        else if (hit_at(NULL) == t)
            ovl_rect(x + 2 * s, tab_y, tab_w - 4 * s, tab_h, OVL_RGBA(40, 45, 62, 255));
        char name[32];
        snprintf(name, sizeof name, "%d %s", i + 1, ui_text(PAGE_NAMES[i]));
        ovl_text(x + (tab_w - text_w(name, tab_size)) / 2, tab_y + 12 * s + (30 * s - tab_size) / 2, tab_size, on ? WHITE : GREY, name);
    }
    ovl_rect(px + 20 * s, tab_y + tab_h + 10 * s, pw - 40 * s, 2 * s, OVL_RGBA(60, 66, 90, 255));
    /* the rows */
    float rx = px + 32 * s, ry = tab_y + tab_h + 34 * s, rw = pw - 64 * s, rh = 50 * s, size = 29 * s;
    float help_y = py + ph - 150 * s;
    /* under the rows: Restart game and Quit game, on every page (the cursor goes there past the last row) */
    float fb_w = 220 * s, fb_h = 46 * s, fb_y = py + ph - 62 * s, quit_x = px + pw - 32 * s - fb_w, restart_x = quit_x - 16 * s - fb_w;
    classic_foot_button(restart_x, fb_y, fb_w, fb_h, s, HIT_RESTART, at_foot() && foot == 1, "Restart game");
    classic_foot_button(quit_x, fb_y, fb_w, fb_h, s, HIT_QUIT, at_foot() && foot == 2, "Quit game");
    float avail = help_y - 16 * s - ry;
    /* (how many rows fit from row a: a section's name is slimmer than a row) */
#undef FIT_FROM
#define FIT_FROM(a, out)                                                      do                                                                        {                                                                             float used_ = 0;                                                          (out) = 0;                                                                for (int q_ = (a); q_ < nrows; q_++)                                      {                                                                             used_ += rows[q_].id == R_HEADER ? (q_ == 0 ? rh * 1.1f : rh * 1.7f) : rh;                       if (used_ > avail + 0.01f)                                                    break;                                                                (out)++;                                                              }                                                                     } while (0)
    int fit;
    int *t0 = &top[page];
    if (*t0 < 0 || *t0 >= (nrows ? nrows : 1))
        *t0 = 0;
    FIT_FROM(*t0, fit);
    if (fit < 1)
        fit = 1;
    if (wheel_free_page == page && wheel_free_sel != sel[page])
        wheel_free_page = -1; /* (the cursor moved: the view follows it again) */
    int free_view = wheel_free_page == page && wheel_free_sel == sel[page]; /* the wheel scrolled; the cursor has not moved since */
    if (!free_view && sel[page] < *t0)
        *t0 = sel[page];
    while (!free_view && sel[page] >= *t0 + fit && *t0 < nrows - 1)
    {
        (*t0)++;
        FIT_FROM(*t0, fit);
        if (fit < 1)
            fit = 1;
    }
    while (*t0 > 0)
    { /* not further down than the last row at the bottom of the view */
        int f2;
        FIT_FROM(*t0 - 1, f2);
        if (*t0 - 1 + f2 < nrows)
            break;
        (*t0)--;
    }
    FIT_FROM(*t0, fit);
    if (fit < 1)
        fit = 1;
    view_fit = fit;
    { /* the cursor cannot go onto a row that cannot be chosen: when only such rows are above the view, show the top of the page */
        int above = 0;
        for (int k = 0; k < *t0; k++)
            above |= rows[k].kind != K_INFO;
        if (!free_view && !above && sel[page] < fit)
            *t0 = 0;
    }
    float vx = rx + rw * 0.40f, ycur = ry;
    for (int i = *t0; i < nrows && i < *t0 + fit; i++)
    {
        const Row *r = &rows[i];
        float y = ycur;
        ycur += r->id == R_HEADER ? (i == 0 ? rh * 1.1f : rh * 1.7f) : rh; /* (a section's name: space above it, but not at the top of the page) */
        int on = i == sel[page] && !at_foot();
        int pick = r->kind != K_INFO; /* a row that cannot be chosen is dimmed, with a line where the two kinds meet */
        float lx = rx + 16 * s;
        if (r->id == R_SPACER)
        { /* an empty row, a line across its middle: the rows that can be chosen meet those that cannot */
            ovl_rect(rx, y - 6 * s + (rh - 4 * s) / 2 - s, rw, 2 * s, OVL_RGBA(95, 103, 138, 255));
            continue;
        }
        if (r->id == R_HEADER)
        { /* a section's name: larger, with space above it (not at the top of the page) */
            ovl_text(lx, y + (i == 0 ? 0 : 25 * s), 34 * s, OVL_RGBA(215, 220, 235, 255), r->label);
            continue;
        }
        if (!on) /* a hairline under the row, in place of stripes: the eye follows a row from the label to its value */
            ovl_rect(rx + 8 * s, floorf(y - 6 * s + rh - 3 * s), rw - 16 * s, s < 1 ? 1 : floorf(s), OVL_RGBA(40, 46, 66, 255));
        if (on)
        { /* the row under the cursor: a rectangle round it, the row itself left as it is */
            /* whole pixels: a line on a fraction of a pixel is 2 pixels thick here and 3 there */
            float bx = floorf(rx + 0.5f), by = floorf(y - 6 * s + 0.5f), bw = floorf(rx + rw + 0.5f) - bx, bh = floorf(y - 6 * s + rh - 4 * s + 0.5f) - by;
            ovl_rect(bx, by, bw, bh, OVL_RGBA(225, 60, 60, 150)); /* the whole row filled with the menu's red (the bars' colour), translucent */
            ovl_rect(bx, by, floorf(6 * s + 0.5f), bh, ACCENT);   /* and a solid bar at its left edge */
        }
        ovl_text(lx, y, size, !pick ? DIM : WHITE, r->label);
        char v[480];
        if (r->kind == K_CHOICE && on)
            snprintf(v, sizeof v, "< %s >", (r->kind == K_TEXT || r->id == R_NET_NAME || r->id == R_NET_STATUS || r->id == R_MOD_CODE ? r->value : ui_text(r->value)));
        else
            snprintf(v, sizeof v, "%s", (r->kind == K_TEXT || r->id == R_NET_NAME || r->id == R_NET_STATUS || r->id == R_MOD_CODE ? r->value : ui_text(r->value)));
        /* the right edge: a note in words; otherwise nothing for "now" (most rows) and a small amber square for "next start"
         * (the help line says so in words) */
        const char *tag = r->note[0] ? r->note : "";
        float tag_size = 22 * s, tag_w = tag[0] ? text_w(tag, tag_size) : r->when == W_RESTART ? 14 * s : 0;
        int room = (int)((rx + rw - 24 * s - tag_w - vx) / (size / 2)) - 1;
        if (room > 0 && ui_text_columns(v) > room)
        {
            v[ui_prefix_bytes(v, room > 3 ? room - 3 : 0)] = 0;
            strcat(v, "...");
        }
        Hit *t = hit_add(rx, y - 6 * s, rw, rh, HIT_ROW, r->id, 0);
        snprintf(t->label, sizeof t->label, "%s", r->label);
        t->value_x = vx;
        t->value_mid = vx + text_w(v, size) / 2; /* (a choice: its left half steps back, the rest forward) */
        if (typed(r->id))
        {
            t->num0 = vx + (on ? text_w("< ", size) : 0);
            t->num1 = t->num0 + text_w(r->value, size);
            if (editing == r->id)
            { /* (the number being typed: highlighted until a digit takes its place) */
                snprintf(v, sizeof v, edit_all ? "%s" : "%s_", edit_buf);
                ovl_rect(vx - 6 * s, y - 2 * s, text_w(v[0] ? v : " ", size) + 12 * s, size + 6 * s, edit_all ? OVL_RGBA(38, 108, 236, 255) : OVL_RGBA(0, 0, 0, 255));
            }
        }
        ovl_text(vx, y, size, r->warn ? ACCENT : r->kind == K_INFO ? GREY
                                             : on                  ? WHITE
                                                                   : OVL_RGBA(200, 205, 220, 255),
                 v);
        if (tag[0])
            ovl_text(rx + rw - 16 * s - tag_w, y + 5 * s, tag_size, on ? OVL_RGBA(255, 225, 225, 255) : DIM, tag);
        else if (r->when == W_RESTART)
            ovl_rect(rx + rw - 16 * s - tag_w, y + 8 * s, 14 * s, 14 * s, on ? OVL_RGBA(255, 225, 225, 255) : AMBER);
    }
    if (nrows > fit)
    { /* a scroll bar at the right, outside the rows: the track the height of the visible rows, the thumb how much of the page shows and where */
        float tx = rx + rw + 12 * s, tw = 8 * s, ty = ry - 6 * s, th = (float)fit * rh - 4 * s;
        float thumb = th * (float)fit / (float)nrows;
        if (thumb < 30 * s)
            thumb = 30 * s;
        float at = ty + (th - thumb) * (float)*t0 / (float)(nrows - fit);
        ovl_rect(tx, ty, tw, th, OVL_RGBA(27, 31, 45, 255));
        ovl_rect(tx, at, tw, thumb, OVL_RGBA(110, 118, 150, 255));
    }
    /* the selected row's help, and the keys */
    ovl_rect(px + 20 * s, help_y - 8 * s, pw - 40 * s, 2 * s, OVL_RGBA(60, 66, 90, 255));
    const char *help = at_foot() ? (foot == 1 ? "Starts the game again (for the settings with an amber square). A match in progress is lost."
                                               : "Closes the game. A match in progress is lost.")
                       : sel[page] < nrows ? rows[sel[page]].help : NULL;
    if (help)
    {
        char wrapped[1800], full[1700];
        if (!at_foot() && sel[page] < nrows && rows[sel[page]].when == W_RESTART && !rows[sel[page]].note[0])
        { /* (the amber square at the row's right edge, in words) */
            snprintf(full, sizeof full, "%s %s", help, ui_text("Takes effect when the game starts again."));
            help = full;
        }
        wrap(help, (int)((pw - 80 * s) / (13 * s)), wrapped, sizeof wrapped);
        ovl_text(px + 36 * s, help_y + 4 * s, 26 * s, OVL_RGBA(200, 210, 230, 255), wrapped);
    }
    ovl_text(px + 36 * s, py + ph - 44 * s, 22 * s, DIM, ui_text(
             page == P_REMAP    ? "Up/Down: choose   A/Enter: press a new control   Y/Delete: default   B/Backspace: back   Esc: close"
             : page == P_KEYS   ? "Up/Down: choose   A/Enter: press a new key   Y/Delete: default   B/Backspace: back   Esc: close"
             : page == P_INPUTS ? "The numbers update live   B/Backspace: back   Esc: close"
             : page == P_PICKS && picks_live ? "Up/Down: choose   Left/Right, A/Enter: switch   A on Done: use   B/Esc: back"
             : page == P_PICKS  ? "Up/Down: choose   Left/Right, A/Enter: switch   A on Play!: start   B/Esc: back"
             : page == P_ASSIGN ? "A on a controller: its player (not on Back)   B/Backspace or A on Back: done   Esc: close"
             : page == P_STICKS || page == P_RUMBLE || page == P_CUSTOM || page == P_CTRLS ? "Up/Down: choose   Left/Right: change   A/Enter: select   B/Backspace: back   Esc: close"
                                : "Up/Down: choose   Left/Right: change   A/Enter: select   L/R, Q/E or Tab: page   B/Esc: close"));
    /* on top: a question, the text being typed, or a control being waited for */
    if (confirm)
    {
        float bw = 820 * s;
        const char *q = confirm == R_RESTART        ? "Start the game again?"
                        : confirm == R_QUIT         ? "Quit the game?"
                        : confirm == R_REMAP_RESET  ? "Reset buttons to defaults?"
                        : confirm == R_STICKS_RESET ? "Reset sticks to defaults?"
                        : confirm == R_RUMBLE_RESET ? "Reset rumble to defaults?"
                        : confirm == R_KEYS_RESET   ? "Reset keyboard keys to defaults?"
                                                    : "Reset controller to defaults?";
        const char *q2 = confirm == R_RESTART || confirm == R_QUIT ? "A match in progress is lost."
                         : confirm == R_REMAP_RESET  ? "Every button of this controller goes back to its default control."
                         : confirm == R_STICKS_RESET ? "Dead zone, range, calibration and stick taunts (and a GameCube adapter's scaling) go back to the defaults."
                         : confirm == R_RUMBLE_RESET ? "Rumble goes back on, at this controller's default strength."
                         : confirm == R_KEYS_RESET   ? "Every keyboard key goes back to its default."
                                                     : "This controller's face buttons, buttons, sticks, rumble, D-pad and triggers go back to the defaults.";
        float want = text_w(q2, 26 * s) + 72 * s; /* (as wide as the line, or the picture, then wrapped) */
        if (want > bw)
            bw = want < w - 40 * s ? want : w - 40 * s;
        char wrapped2[400];
        wrap(q2, (int)((bw - 72 * s) / (13 * s)), wrapped2, sizeof wrapped2);
        int lines2 = 1;
        for (const char *c = wrapped2; *c; c++)
            lines2 += *c == '\n';
        float extra = (float)(lines2 - 1) * 30 * s, bh = 200 * s + extra, bx = (w - bw) / 2, by = (h - bh) / 2;
        classic_modal_box(w, h, bx, by, bw, bh, s);
        ovl_text(bx + 36 * s, by + 34 * s, 34 * s, WHITE, ui_text(q));
        ovl_text(bx + 36 * s, by + 84 * s, 26 * s, GREY, wrapped2);
        classic_mouse_button(bx + 24 * s, by + 128 * s + extra, text_w("A / Enter: yes", 26 * s) + 24 * s, 50 * s, 26 * s, s, HIT_YES, AMBER, "A / Enter: yes");
        classic_mouse_button(bx + 300 * s, by + 128 * s + extra, text_w("B / Esc: no", 26 * s) + 24 * s, 50 * s, 26 * s, s, HIT_NO, AMBER, "B / Esc: no");
    }
    else if (cal_open)
    { /* a stick's edge as 16 marks, lit where it has been pushed all the way, and the stick as it is now */
        const PadInfo *pad = cal_pad();
        int reach = pad && pad->cal_phase == PAD_CAL_REACH, done = pad ? cal_done(pad) : 0;
        float bw = 900 * s, bh = 520 * s, bx = (w - bw) / 2, by = (h - bh) / 2;
        classic_modal_box(w, h, bx, by, bw, bh, s);
        ovl_text(bx + 36 * s, by + 34 * s, 34 * s, WHITE, ui_text(reach ? "Roll both sticks around their edge" : "Let go of both sticks"));
        for (int k = 0; k < 2 && pad; k++)
        {
            float cx = bx + bw * (k ? 0.72f : 0.28f), cy = by + 240 * s, r = 120 * s;
            for (int i = 0; i < PAD_CAL_TURNS; i++)
            {
                float a = (float)i * 6.2831853f / PAD_CAL_TURNS, m = (reach && pad->cal_turn[k] >> i & 1 ? 22 : 14) * s;
                ovl_rect(cx + cosf(a) * r - m / 2, cy + sinf(a) * r - m / 2, m, m, reach && pad->cal_turn[k] >> i & 1 ? OVL_RGBA(90, 210, 120, 255) : OVL_RGBA(78, 84, 110, 255));
            }
            float x = (float)(pad->axis[k * 2] - (reach ? pad->cal[k][0] : 0)) / 32767, y = (float)(pad->axis[k * 2 + 1] - (reach ? pad->cal[k][1] : 0)) / 32767, d = hypotf(x, y);
            if (d > 1) { x /= d; y /= d; }
            ovl_rect(cx + x * (r - 22 * s) - 11 * s, cy + y * (r - 22 * s) - 11 * s, 22 * s, 22 * s, done >> k & 1 ? OVL_RGBA(90, 210, 120, 255) : WHITE);
        }
        if (done)
            classic_mouse_button(bx + 24 * s, by + bh - 72 * s, text_w(ui_text("A / Enter: save"), 26 * s) + 24 * s, 50 * s, 26 * s, s, HIT_YES, AMBER, "A / Enter: save");
        classic_mouse_button(bx + 300 * s, by + bh - 72 * s, text_w(ui_text("B / Esc: cancel"), 26 * s) + 24 * s, 50 * s, 26 * s, s, HIT_NO, AMBER, "B / Esc: cancel");
    }
    else if (editing && !typed(editing))
    {
        float bw = 900 * s, bh = 600 * s, bx = (w - bw) / 2, by = (h - bh) / 2, cs = 56 * s;
        classic_modal_box(w, h, bx, by, bw, bh, s);
        ovl_text(bx + 36 * s, by + 28 * s, 30 * s, GREY, editing == R_OSK ? osk_title : ui_text(editing == R_NET_NAME ? "Your name"
                                                                                    : editing == R_NET_CODE   ? (net.mode == NET_HOST ? "Room name" : "Lobby code")
                                                                                                              : "Server (host:port)"));
        char t[80];
        snprintf(t, sizeof t, "%s_", edit_buf);
        ovl_rect(bx + 30 * s, by + 72 * s, bw - 60 * s, 56 * s, OVL_RGBA(16, 18, 26, 255));
        ovl_text(bx + 44 * s, by + 82 * s, 34 * s, WHITE, t);
        float gx = bx + (bw - GRID_COLS * cs) / 2, gy = by + 160 * s;
        for (int r = 0; r < GRID_ROWS; r++)
            for (int c = 0; c < grid_cols(r); c++)
            {
                char cell[16];
                float cx = gx + c * cs, cw = cs - 6 * s;
                if (r < GRID_ROWS - 1)
                    snprintf(cell, sizeof cell, "%c", GRID[r][c]);
                else if (c == 0)
                    snprintf(cell, sizeof cell, ":");
                else
                {
                    snprintf(cell, sizeof cell, "%s", ui_text(GRID_KEYS[c - 1]));
                    cx = gx + cs + (c - 1) * 2.75f * cs;
                    cw = 2.75f * cs - 6 * s;
                }
                int on = r == grid_r && c == grid_c;
                hit_add(cx, gy + r * cs, cw + 6 * s, cs, HIT_GRID, r, c);
                ovl_rect(cx, gy + r * cs, cw, cs - 6 * s, on ? OVL_RGBA(225, 60, 60, 255) : OVL_RGBA(40, 45, 62, 255));
                ovl_text(cx + (cw - text_w(cell, 30 * s)) / 2, gy + r * cs + 10 * s, 30 * s, WHITE, cell);
            }
        ovl_text(bx + 36 * s, by + bh - 52 * s, 22 * s, DIM, ui_text("Type, then Enter (Esc: cancel). Pad: A types, B deletes, + done, L cancels."));
    }
    else if (capture_key >= 0)
    {
        static const char *const KEYS = "a letter, digit, arrow, Enter, Space, Shift, Ctrl, Alt, Tab or the number pad";
        float want = text_w(KEYS, 26 * s) + 72 * s, bw = want > 900 * s ? want : 900 * s, bh = 200 * s, bx = (w - bw) / 2, by = (h - bh) / 2; /* (as wide as its longest line) */
        classic_modal_box(w, h, bx, by, bw, bh, s);
        char t[480];
        snprintf(t, sizeof t, ui_text("Press the key for %s"), pad_key_label(capture_key));
        ovl_text(bx + 36 * s, by + 34 * s, 34 * s, WHITE, t);
        ovl_text(bx + 36 * s, by + 84 * s, 26 * s, GREY, ui_text(KEYS));
        ULONGLONG now = GetTickCount64();
        snprintf(t, sizeof t, ui_text("Esc: cancel   (%d s)"), capture_until > now ? (int)((capture_until - now + 999) / 1000) : 0);
        ovl_text(bx + 36 * s, by + 140 * s, 26 * s, AMBER, t);
    }
    else if (capture_button >= 0)
    {
        float bw = 900 * s, bh = 200 * s, bx = (w - bw) / 2, by = (h - bh) / 2;
        classic_modal_box(w, h, bx, by, bw, bh, s);
        char t[480];
        PadInfo *pad = pad_slot >= 0 ? &pads[pad_slot] : NULL;
        snprintf(t, sizeof t, ui_text("Press the control for %s"), pad_button_name(capture_button));
        ovl_text(bx + 36 * s, by + 34 * s, 34 * s, WHITE, t);
        snprintf(t, sizeof t, "on %.60s", pad ? pad->name : "the controller");
        ovl_text(bx + 36 * s, by + 84 * s, 26 * s, GREY, t);
        ULONGLONG now = GetTickCount64();
        snprintf(t, sizeof t, ui_text("Esc: cancel   (%d s)"), capture_until > now ? (int)((capture_until - now + 999) / 1000) : 0);
        ovl_text(bx + 36 * s, by + 140 * s, 26 * s, AMBER, t);
    }
}
#undef FIT_FROM
