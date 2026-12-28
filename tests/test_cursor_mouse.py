"""The mouse on the character select (runtime/hle_cursor_mouse.c): the mouse's moves put player 1's hand as the game
puts it, and the token the game has it holding with it; its buttons are player 1's A and B there alone (hle_hid.c);
the window hides the pointer there and tells the mouse's own moves (gpu_window.c). Read from the sources: the wrap is
of a game function."""
from pathlib import Path
import sys
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))


def src(name):
    return (ROOT / 'runtime' / name).read_text(encoding='utf-8')


class Mouse(unittest.TestCase):
    def test_signature(self):
        import recomp
        self.assertEqual(recomp.hle_wraps().get(0x7101a2b570), (16, 'bb16467d9f1c2142'))

    def test_hand_before_the_update_token_after(self):
        m = src('hle_cursor_mouse.c')
        def body(head):
            f = m[m.index(head):]
            return f[:f.index('\n}\n')]
        w = body('HLE_WRAP(7101a2b570) {')
        orig = w.index('f_7101a2b570_orig(c);')
        self.assertLess(w.index('hand_before(hand, was_up, &dx, &dy)'), orig)
        self.assertLess(orig, w.index('hand_after(ld64(scene + 0xdf0), hand, dx, dy);'))
        before = body('static int hand_before(')
        self.assertIn('place(hand + 0x60, hand + 0x70, ld64(hand + 0x38), tgt_x, tgt_y);', before)
        self.assertIn('tgt_x = clampf(tgt_x + dx, x0, x1);', before)   # (the hand's own bounds, as the game's)
        self.assertIn('place(t + 0xe0, t + 0xf0, tp, hx, hy);', body('static void hand_after('))
        stage = src('host.c')   # (the stage select: the same, around its update)
        stage = stage[stage.index('static void stage_select_update(Cpu *c) {'):]
        self.assertLess(stage.index('stage_mouse_before(scene);'), stage.index('stage_select_orig(c);'))
        self.assertLess(stage.index('stage_select_orig(c);'), stage.index('stage_mouse_after(scene);'))
        held = m[m.index('static u64 held_token(u64 mgr, u64 hand) {'):]
        self.assertIn('ld8(t + 0x11f)', held[:held.index('\n}\n')])   # (the game's own "held", not a guess)
        p = m[m.index('static void place(u64 at, u64 to, u64 pane, float x, float y) {'):]
        self.assertIn('st8(pane + 0x58, ld8(pane + 0x58) | 0x10);', p[:p.index('\n}\n')])
        self.assertNotIn('cursor_mouse_stick', src('hle_hid.c'))   # (no stick pushed: the mouse's own speed)

    def test_settings(self):
        menu = src('gpu_menu.c')
        self.assertIn('{H, "Mouse"}, {R_MOUSE_CURSOR, 0}, {R_MOUSE_LOCK, 0},', menu)
        self.assertIn('set_display("mouse_cursor", on ? "1" : "0");', menu)
        self.assertIn('set_display("mouse_lock", on ? "1" : "0");', menu)
        self.assertIn('return env && display_mouse_cursor();', src('hle_cursor_mouse.c'))
        disp = src('gpu_display.c')
        tail = disp[disp.index('int display_window_mode(void) { load(); return cfg.mode; }'):]
        tail = tail[tail.index('\n#endif\n'):]
        self.assertIn('int display_mouse_cursor(void)', tail)   # (every system: out of the non-Windows part)
        self.assertIn('int display_fullscreen_now(void)', tail)

    def test_lock(self):
        w = src('gpu_window.c')
        f = w[w.index('static void mouse_lock(HWND h, int active) {'):]
        f = f[:f.index('\n}\n')]
        self.assertIn('display_mouse_lock() && display_fullscreen_now()', f)
        self.assertIn('ClipCursor(&mi.rcMonitor);', f)          # (the monitor, not the window's inside: never a point)
        self.assertIn('ClipCursor(NULL);', f)
        self.assertIn("if (msg == WM_ACTIVATE) mouse_lock(h, LOWORD(w) != WA_INACTIVE);", w)
        self.assertIn('if (msg == WM_KILLFOCUS) mouse_lock(h, 0);', w)

    def test_player_1_on_the_select_screen(self):
        m = src('hle_cursor_mouse.c')
        b = m[m.index('u64 cursor_mouse_buttons(void) {'):]
        self.assertIn('if (!cursor_mouse_wants()) return 0;', b[:b.index('\n}\n')])
        hid = src('hle_hid.c')
        state = hid[hid.index('static void npad_state('):]
        state = state[:state.index('\n}\n')]
        self.assertIn('if (ph == NPAD_NO1 && !bench_on()) {', state[:state.index('cursor_mouse_buttons()')])
        self.assertLess(state.index('cursor_mouse_buttons()'), state.index('menu_blocks_input()'))

    def test_window(self):
        w = src('gpu_window.c')
        f = w[w.index('static int cursor_mouse(HWND h, UINT msg, WPARAM w, LPARAM l, LRESULT *result) {'):]
        f = f[:f.index('\n}\n')]
        self.assertIn('if (menu_is_open() && msg != WM_LBUTTONUP && msg != WM_RBUTTONUP)', f)
        self.assertIn('SetCursor(NULL);', f)
        self.assertNotIn('SetCursorPos', f)   # (never kept in the window: it leaves it as ever)
        self.assertIn('WM_MOUSELEAVE', f)
        self.assertIn('ReleaseCapture()', f)
        self.assertIn('case WM_INPUT:', f)                        # (the mouse's own moves: not stopped at the screen's edge)
        self.assertIn('RegisterRawInputDevices(&d, 1, sizeof d)', f)
        self.assertIn('if (last.x != -100000 && !raw_seen) {', f)


if __name__ == '__main__':
    unittest.main()
