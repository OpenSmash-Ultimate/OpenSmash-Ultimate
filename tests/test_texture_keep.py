# SPDX-License-Identifier: GPL-3.0-or-later
"""runtime/gpu_texture_keep.h: which textures the renderers give back, and when. Its rules on a made-up cache, without a game:
nothing in a fight, just after one or with an online match set up; what the last two fights and the way between them used
stays; the budget makes it sooner; one made again is counted. Any system with a C compiler the tools know."""
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc  # noqa: E402

HAVE = sys.platform == 'win32' and bool(cc.CLANG) and os.path.exists(cc.CLANG)

SOURCE = r'''#include <stdio.h>
#include "gpu_texture_keep.h"
unsigned long long gfx_stat_tex_back, gfx_stat_tex_back_bytes, gfx_stat_tex_remade;
static int fight, net;
int game_fight_on(void) { return fight; }
int net_match_now(void) { return net; }
#define N 4096
static struct { unsigned long long guest, used, bytes; unsigned tic[8]; int here; } t[N];
static unsigned n;
static unsigned long long tick;
static TexKeep keep;
static int bad, most;
static void use(unsigned i) {
    if (i >= n) n = i + 1;
    if (!t[i].here) { t[i].here = 1; t[i].guest = 0x1000ull * i; t[i].tic[0] = i; t[i].bytes = 1 << 20; tex_keep_made(t[i].guest, t[i].tic); }
    t[i].used = ++tick;
}
static void frame(void) {
    int drops = 0, may = tex_keep_frame(&keep, tick);
    if (may && (fight || net)) bad++;
    for (int k = 0; may && k < TEX_KEEP_LOOKS && drops < TEX_KEEP_DROPS; k++) {
        int i = tex_keep_next(&keep, n);
        if (i < 0) break;
        if (!t[i].here) continue;
        if (!tex_keep_old(&keep, t[i].used)) { keep.pass_bytes += t[i].bytes; continue; }
        tex_keep_dropped(&keep, t[i].guest, t[i].tic, t[i].bytes);
        t[i].here = 0; drops++;
    }
    if (drops > most) most = drops;
}
/* `frames` frames that draw with textures [a, b) */
static void show(int frames, unsigned a, unsigned b) { while (frames-- > 0) { for (unsigned i = a; i < b; i++) use(i); frame(); } }
static int here(unsigned a, unsigned b) { int c = 0; for (unsigned i = a; i < b; i++) c += t[i].here; return c; }
int main(void) {
    tex_keep_start(&keep, 16ull << 30);
    printf("budget %llu\n", keep.budget >> 20);
    /* menus are 0..99, fight k's 100 + 100 k .. */
    show(700, 0, 100);
    for (int k = 0; k < 6; k++) {
        show(100, 100 + 100 * k, 200 + 100 * k);
        fight = 1; show(4000, 100 + 100 * k, 200 + 100 * k); fight = 0;
        if (k == 5) net = 1;
        show(4000, 0, 100);
        printf("after fight %d: menus %d, by fight", k + 1, here(0, 100));
        for (int j = 0; j <= k; j++) printf(" %d", here(100 + 100 * j, 200 + 100 * j));
        printf("\n");
    }
    net = 0; show(200, 0, 100);
    printf("the match over: %d of fight 4\n", here(400, 500));
    use(150); use(151);
    printf("back %llu again %llu bad %d most %d\n", gfx_stat_tex_back, gfx_stat_tex_remade, bad, most);
    /* a small budget: the last fights' go too, after 600 frames; what is drawn stays */
    keep.budget = 150ull << 20;
    show(1500, 0, 100);
    printf("small budget: menus %d all %d\n", here(0, 100), here(0, n));
    return 0;
}
'''


@unittest.skipUnless(HAVE, 'Windows with clang-cl only')
class TextureKeep(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.dir = tempfile.TemporaryDirectory(prefix='texkeep ')
        tmp = cls.dir.name
        src, cls.exe = os.path.join(tmp, 't.c'), os.path.join(tmp, 't.exe')
        Path(src).write_text(SOURCE)
        r = subprocess.run([cc.CLANG, '/nologo', '/O2', '/W3', '-D_CRT_SECURE_NO_WARNINGS', *cc.LINK_FLAGS, '/I', str(ROOT / 'runtime'), src,
                            '/Fe' + cls.exe, '/Fo' + tmp + os.sep, '/link', *cc.LINK_OPTIONS], capture_output=True, text=True)
        assert r.returncode == 0, r.stdout + r.stderr
        assert 'warning' not in r.stdout + r.stderr, r.stdout + r.stderr

    @classmethod
    def tearDownClass(cls):
        cls.dir.cleanup()

    def run_it(self, **env):
        e = {k: v for k, v in os.environ.items() if not k.startswith('SSBU_')}
        e.update(env)
        return subprocess.run([self.exe], env=e, capture_output=True, text=True, timeout=60, check=True).stdout.splitlines()

    def test_rules(self):
        out = self.run_it()
        self.assertEqual(out, ['budget 2048',
                               'after fight 1: menus 100, by fight 100',
                               'after fight 2: menus 100, by fight 100 100',
                               'after fight 3: menus 100, by fight 0 100 100',
                               'after fight 4: menus 100, by fight 0 0 100 100',
                               'after fight 5: menus 100, by fight 0 0 0 100 100',
                               'after fight 6: menus 100, by fight 0 0 0 100 100 100',   # (an online match set up: nothing goes)
                               'the match over: 0 of fight 4',
                               'back 400 again 2 bad 0 most 16',
                               'small budget: menus 100 all 102'])   # (the two just made again stay: it is below the budget)

    def test_off(self):
        out = self.run_it(SSBU_TEXTURE_KEEP='0')
        self.assertIn('after fight 5: menus 100, by fight 100 100 100 100 100', out)
        self.assertIn('back 0 again 0 bad 0 most 0', out)

    def test_budget_by_hand(self):
        self.assertEqual(self.run_it(SSBU_TEXTURE_BUDGET='64')[0], 'budget 64')


if __name__ == '__main__':
    unittest.main()
