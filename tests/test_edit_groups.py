"""The stage editor's groups of buttons on a wider picture (runtime/host.c, edit_place): by name to the picture's edges, whole; the
arrow, the handles around a part and other menus' panes of the same names left alone. The real code, on panes made in memory."""
import re
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CC = shutil.which('clang') or shutil.which('gcc')
MAIN = r'''
static char mem[1 << 16]; static u64 at;
static u64 pane(u64 parent, const char *name, float x) {
    u64 p = (u64)mem + at + 16 & ~15ull; at += 0x140;
    *P(u64, p + 0x18) = parent; *P(u64, p + 0x20) = *P(u64, p + 0x28) = p + 0x20; *P(float, p + 0x30) = x;
    strcpy(P(char, p + 0xb0), name);
    if (parent) { u64 e = parent + 0x20, l = *P(u64, e), n = p + 8; *P(u64, n) = l; *P(u64, n + 8) = e; *P(u64, l + 8) = n; *P(u64, e) = n; }
    return p;
}
static float drawn;
static void place(Cpu *c) { drawn = *P(float, c->x[0] + 0x30); }
static void look(u64 p) {
    Cpu c; c.x[0] = p; drawn = -1;
    float was = *P(float, p + 0x30);
    int r = edit_place(&c, p, *P(u64, p + 0x18), P(char, p + 0xb0));
    printf("%d %.0f %d\n", r, drawn, *P(float, p + 0x30) == was);
}
int main(int argc, char **argv) {
    pane_place_orig = place;
    aspect = (float)atof(argv[1]); hud = atoi(argv[2]);
    u64 ed = pane(0, "RootPane", 0), other = pane(0, "RootPane", 0), h = pane(0, "RootPane", 0), t, u;
    u64 cur = pane(ed, "set_pointer_cursor", 900);
    t = pane(ed, "pos_btn_maintool", -960); u = pane(t, "set_01_draw", 109);
    look(t); look(u); look(cur); look(pane(ed, "pos_submenu_draw", -742)); look(pane(ed, "pos_btn_decide", 900)); look(pane(ed, "set_parts_keyhelp_00", 645));
    look(pane(ed, "pos_costgage", 135));
    look(pane(other, "set_parts_keyhelp_00", 645));
    u = pane(h, "set_null_handle", 900); pane(h, "set_null_startpoint", -900); menu_frame++; look(u);
    out = 1; look(t);
    return 0;
}
'''


@unittest.skipUnless(CC, 'a C compiler')
class EditGroups(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.dir = tempfile.TemporaryDirectory()
        h = (ROOT / 'runtime' / 'host.c').read_text(encoding='utf-8')
        code = h[h.index('int edit_pane_side(const char *n)'):h.index('static void pane_place(Cpu *c) {')]
        c = Path(cls.dir.name) / 'e.c'
        c.write_text('#include <stdio.h>\n#include <stdlib.h>\n#include <string.h>\ntypedef unsigned long long u64; typedef unsigned u32; typedef struct { u64 x[31]; } Cpu; typedef void GuestFn(Cpu *);\n'
                     '#define P(t, a) ((t *)(a))\nstatic float aspect; static int hud, out; static volatile u32 menu_frame; static GuestFn *pane_place_orig;\n'
                     'static float display_aspect(void) { return aspect; }\nstatic int hud_wide_now(void) { return hud; }\nstatic int menu_wide_now(void) { return 1; }\n'
                     'static float menu_widening(void) { float g = aspect / (16.0f / 9); return g > 2 ? 2 : g; }\n' + code +
                     '\nint edit_cursor_place(u64 p, float *x, float *y) { return 0; }\nint edit_groups_out(void) { return out; }\n' + MAIN)
        r = subprocess.run([CC, '-w', '-O1', str(c), '-o', str(Path(cls.dir.name) / 'e')], capture_output=True, text=True)
        if r.returncode: raise AssertionError(r.stderr[-1500:])

    @classmethod
    def tearDownClass(cls):
        cls.dir.cleanup()

    def look(self, aspect, hud=0):
        r = subprocess.run([str(Path(self.dir.name) / 'e'), str(aspect), str(hud)], capture_output=True, text=True, timeout=20)
        self.assertEqual(r.returncode, 0)
        rows = [tuple(int(v) for v in l.split()) for l in r.stdout.split('\n') if l]
        self.assertEqual({x[2] for x in rows}, {1})   # (its own place put back)
        return [x[:2] for x in rows]

    def test_wide(self):
        for hud in (0, 1):
            self.assertEqual(self.look(32 / 9, hud), [(1, -1920), (1, 109), (1, 900), (1, -1702), (1, 1860), (1, 1605), (1, 135), (0, -1), (1, 900), (1, -960)])

    def test_16_9(self):
        self.assertEqual(self.look(16 / 9), [(1, -960), (1, 109), (1, 900), (1, -742), (1, 900), (1, 645), (1, 135), (0, -1), (1, 900), (1, -960)])


if __name__ == '__main__':
    unittest.main()
