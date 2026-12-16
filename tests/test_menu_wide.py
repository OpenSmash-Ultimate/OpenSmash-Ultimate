"""The menus on a wider picture (runtime/host.c menu_place): the pictures reaching the screen's edges stretched out to
the picture's, buttons and text left where they are; not in fights, on the character or stage select, or with HDR.
Read from the sources: the rules act on the game's own layout panes."""
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parent.parent


def src(name):
    return (ROOT / 'runtime' / name).read_text(encoding='utf-8')


class MenuWide(unittest.TestCase):
    def test_scope(self):
        h = src('host.c')
        f = h[h.index('static int menu_wide_now(void) {'):]
        f = f[:f.index('\n}\n')]
        for need in ('!*P(u64, 0x71052b8f00ull)', '!select_screen_up()', 'stage_select_at', '!hdr_running()', 'SSBU_MENU_WIDE'):
            self.assertIn(need, f)
        self.assertIn('int select_screen_up(void) {', src('hle_cursor_mouse.c'))

    def test_only_pictures_stretched(self):
        h = src('host.c')
        f = h[h.index('static void menu_place(u64 pane'):]
        f = f[:f.index('\n}\n')]
        self.assertIn('int mode = stretch_target(pane, L, R, more, &L2, &R2);', f)
        self.assertIn('else { *L2 = left ? L - more : L; *R2 = right ? R + more : R; }', h)   # (out by the side area)
        self.assertIn('if (menu_kind_cached(q, &L, &R) != MK_NONE) return;', f)      # (under a moved pane: goes with it)
        k = h[h.index('static int menu_kind(u64 pane'):]
        k = k[:k.index('\n}\n')]
        self.assertIn('if (textish(name) || is_text(pane)) return', k)   # (text never stretched)
        self.assertIn('(leaf || (!strncmp(name, "mask", 4) && !text_under(pane, 0, &budget)))', k)   # (a tile's mask, no text under it)
        self.assertIn('screen_chain(parent) || preview || textish(name) ? MK_PARK : MK_NONE', k)   # (a tile's moving pieces are not parked)
        self.assertIn('return MK_DOCK;', k)   # (the side bar's layer)
        self.assertIn('if ((!strcmp(name, "eshop") || !strcmp(name, "eshop_frame")) && *L + *R > 0) return MK_MOVE;', k)
        self.assertIn('if ((!strncmp(name, "mask", 4) || !strcmp(name, "frame")) && (*L < -1400 || *R > 1400)) return MK_NONE;', k)   # (a mod's natively wide tile left as it is)
        self.assertIn('screen_box(q, &ql, &qr) && (ql < -1400 || qr > 1400)) return MK_NONE;', k)   # (and what is in its mask)
        self.assertLess(k.index('*R > 1400)) return MK_NONE;'), k.index('return left != right && *R - *L <= 300'))
        self.assertIn('if (!is_picture(pane)', k)   # (by class: nn::ui2d::Picture's 5th virtual function)
        self.assertIn('*P(u64, vt + 0x20) == 0x710005eb80ull', h)

    def test_tiles_keep_their_shape(self):
        h = src('host.c')
        f = h[h.index('static void pic_calc(Cpu *c) {'):]
        f = f[:f.index('\n}\n')]
        self.assertLess(f.index('memcpy(keep, u, (size_t)n * 32);'), f.index('pic_calc_orig(c);'))   # (moved for the game's write)
        self.assertIn('if (n) memcpy(P(float, tc), keep, (size_t)n * 32);', f)                         # (and put back after)
        m = h[h.index('static int stretch_mode(u64 pane) {'):]
        m = m[:m.index('\n}\n')]
        self.assertIn('menu_mode_env("SSBU_MENU_FILL", SM_STRETCH)', m)      # (drawn out whole, as the owner chose)
        self.assertIn('menu_mode_env("SSBU_MENU_OUTLINE", SM_STRETCH)', m)
        self.assertIn('rt_hook_function(0x710005efe0ull, rt_native(pic_calc', h)

    def test_two_pieces_in_both_renderers(self):
        a = src('gpu_aspect.c')
        self.assertIn('if (!menu_two_find(g, &bl, &br, &L2, &R2)) menu_two_miss(g);', a)
        self.assertIn('o->extra_t = (1 - k) * C / (cx * d->wide);', a)
        d3d = src('gpu_d3d11.c')
        self.assertIn('draw_extra = ao;', d3d)
        self.assertIn('p2.fix[0] *= draw_extra.extra_k;', d3d)
        vk = src('gpu_vk.c')
        self.assertIn('extra = ao;', vk)
        self.assertIn('p2.fix[0] *= extra.extra_k;', vk)
        self.assertIn('if (rec_on()) { DrawRec *r2 = rec_take(); *r2 = again; rec_push(); }', vk)

    def test_put_back_and_renderer(self):
        h = src('host.c')
        p = h[h.index('static void pane_place(Cpu *c) {'):]
        self.assertIn('menu_place(pane, g, &x, &x0, &sx, &sx0);', p)
        self.assertLess(p.index('menu_place(pane, g'), p.index('pane_place_orig(c);\n    if (x) *x = x0;'))
        self.assertIn('int hud_wide_on(void) { return hud_wide_seen || menu_wide_seen; }', h)


if __name__ == '__main__':
    unittest.main()


class Motion2D(unittest.TestCase):
    """The 2D at 120/240: nn::ui2d's panes laid out from values between their last two logic frames' (host.c pane_calc)."""
    def test_blend_around_calculate(self):
        h = src('host.c')
        f = h[h.index('static void pane_calc(Cpu *c) {'):]
        f = f[:f.index('\n}\n')]
        self.assertLess(f.index('int swapped = ui_motion_in(pane, keep);'), f.index('pane_calc_orig(c);'))
        self.assertLess(f.index('pane_calc_orig(c);'), f.index('ui_write(pane, keep);'))   # (its own values put back after)
        m = h[h.index('static int ui_motion_in(u64 pane, float *keep) {'):]
        m = m[:m.index('\n}\n')]
        self.assertIn('if (!on || rt_refresh_mult <= 1 || !mode || n < 1.5f) return 0;', m)   # (motion on, above 60, never online)
        self.assertIn('e->run >= 1', m)                     # (only a pane laid out again at every picture)
        self.assertIn('(int32_t)(pass - e->live_to) >= 0', m)   # (not one moving at every picture already)
        self.assertIn('*P(u8, pane + 0x58) |= 0x10;', m)    # (its matrix worked out again)
        self.assertIn('rt_hook_function(0x7100058700ull, rt_native(pane_calc', h)
