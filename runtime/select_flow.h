/* How the character select's (and the stage select's) icons are placed (hle_select_screens.c): sizes and rows from the
 * room there is. Plain arithmetic, no game in it: tests/test_select_flow.py runs it as it is.
 * x to the right and y up, as the game's layouts have them; an icon's place is its middle. */
#ifndef SELECT_FLOW_H
#define SELECT_FLOW_H

typedef struct { float cx, cy, w, h; } SelArea;          /* the room: its middle and its size */
typedef struct { float x, y, w, h; } SelBox;             /* an icon: its middle and its size */

/* The biggest icon of shape `aspect` (width over height) with which n of them, `gap` apart, fit the area - in rows of
 * per_row, or (0) in as many rows as makes them biggest, as the game does for few fighters: 8 fill the screen. */
static void sel_fill(int n, float aspect, const SelArea *a, float gap, int per_row, float *w, float *h, int *cols) {
    *w = *h = 1;
    *cols = n > 0 ? n : 1;
    float best = 0;
    for (int c = 1; c <= n; c++) {
        if (per_row > 0 && c != (per_row < n ? per_row : n)) continue;
        int rows = (n + c - 1) / c;
        float iw = (a->w - gap * (float)(c - 1)) / (float)c, ih = (a->h - gap * (float)(rows - 1)) / (float)rows;
        if (iw > ih * aspect) iw = ih * aspect;
        if (iw > best) { best = iw; *w = iw; *h = iw / aspect; *cols = c; }
    }
}

/* n boxes (w and h set) placed in rows, each row in the middle, all of them in the middle of the area: per_row to a row,
 * or (0) as many as fit across. Too tall or too wide together: all made smaller by the same amount until they fit.
 * Returns the rows. */
static int sel_flow(int n, SelBox *b, const SelArea *a, float gap, int per_row) {
    enum { MOST = 160 };
    int from[MOST + 1], rows = 0;
    float wide[MOST], tall[MOST], total = 0, widest = 0;
    if (n <= 0) return 0;
    if (n > MOST) n = MOST;
    for (int i = 0; i < n;) {
        float rw = 0, rh = 0;
        int k = 0;
        from[rows] = i;
        while (i < n && (per_row > 0 ? k < per_row : k == 0 || rw + gap + b[i].w <= a->w + 0.5f)) {
            rw += (k ? gap : 0) + b[i].w;
            if (b[i].h > rh) rh = b[i].h;
            i++;
            k++;
        }
        wide[rows] = rw;
        tall[rows] = rh;
        total += (rows ? gap : 0) + rh;
        if (rw > widest) widest = rw;
        rows++;
    }
    from[rows] = n;
    float s = 1;
    if (total > a->h) s = a->h / total;
    if (widest * s > a->w) s = a->w / widest;
    float y = a->cy + total * s / 2;
    for (int r = 0; r < rows; r++) {
        float x = a->cx - wide[r] * s / 2;
        for (int i = from[r]; i < from[r + 1]; i++) {
            b[i].w *= s;
            b[i].h *= s;
            b[i].x = x + b[i].w / 2;
            b[i].y = y - tall[r] * s / 2;
            x += b[i].w + gap * s;
        }
        y -= (tall[r] + gap) * s;
    }
    return rows;
}
#endif
