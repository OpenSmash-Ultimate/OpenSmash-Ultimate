"""The two random generators the games tell each other of for the log alone (runtime/hle_rb_core.c, between its GEN_CHECK
markers): the global one and script generator 1, which no hash the games compare holds. The code between the markers is built
alone with clang against the real messages (runtime/hle_rb_net.c), and plays this game against a made up other one: alike,
nothing is said but the count; one draw more there, the first frame apart is told once, for that generator only; and in no
case is a DESYNC counted. No game."""
import os
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
sys.path.insert(0, str(ROOT / 'tests'))
import cc
from test_rb_net import HAVE_CLANG

SOURCE = r'''
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include "hle_rb_net.h"
typedef unsigned char u8; typedef uint32_t u32; typedef uint64_t u64;
#define GLOBAL_GEN 0x71052391c0ull
#define SCRIPT 0x5000ull
static u64 *net_final; static u32 net_key0 = 1; static int net_mode = 2, net_local = 0, net_n = 2, gen_fight; static long long net_desyncs;
static u32 conf, state[2][2][4];   /* [game][generator]: the other game's are this test's own */
static int script_there = 1, sent[2];
static u64 rng_base(void) { return script_there ? SCRIPT : 0; }
static u32 ld32(u64 a) {   /* (this game's memory: the global generator, and the second of the nine script ones, 20 bytes each) */
    if (a >= GLOBAL_GEN && a < GLOBAL_GEN + 16) return state[0][0][(a - GLOBAL_GEN) / 4];
    if (a >= SCRIPT + 20 && a < SCRIPT + 36) return state[0][1][(a - SCRIPT - 20) / 4];
    printf("read from elsewhere: %llx\n", (unsigned long long)a); exit(1);
}
static u64 hfnv(u64 h, const void *p, size_t n) { const u8 *b = p; while (n--) h = (h ^ *b++) * 0x100000001b3ull; return h; }
u32 rbn_confirmed(void);
static u32 confirmed(void) { return conf; }
static u32 gone_after(int p) { (void)p; return 0; }
static int rbl_accept(int p) { return p; }
static void rbl_send(const void *b, int n) { RbnGen g; if (rbn_gen_parse(b, (size_t)n, &g) && g.player == net_local) sent[g.which]++; }
#define rbn_confirmed confirmed
#define rbn_gone_after gone_after
@@GEN_CHECK@@
static void draw(u32 *s) { u32 t = s[0]; t ^= t << 11; t ^= t >> 8; t ^= s[3] ^ s[3] >> 19; s[0] = s[1]; s[1] = s[2]; s[2] = s[3]; s[3] = t; }
int main(int argc, char **argv) {
    int which = atoi(argv[1]); u32 at = (u32)atoi(argv[2]); script_there = atoi(argv[3]); int newer = atoi(argv[4]);   /* from frame `at` the other game's generator `which` had one draw more; newer 0: it sends the global one only */
    static u32 theirs[2][1000]; net_final = calloc(1u << 20, 8); gen_reset();
    for (int g = 0; g < 2; g++) for (int q = 0; q < 2; q++) for (int k = 0; k < 4; k++) state[g][q][k] = 7u + (u32)k + 100u * (u32)q;
    { u32 x[4] = {1, 2, 3, 4}, y[4] = {1, 2, 3, 4}; draw(y); if (rbn_gen_draws(x, y, 2) != 1) { printf("not the game's step\n"); return 1; } }
    for (u32 f = 1; f < 900; f++) {
        for (int g = 0; g < 2; g++) for (int q = 0; q < 2; q++) if (f % (q ? 2 : 5) == 0) draw(state[g][q]);
        if (f == at) draw(state[1][which]);
        net_final[f - net_key0] = f; gen_note(f); conf = f > 6 ? f - 6 : 0;
        for (int q = 0; q < 2; q++) { u32 h = (u32)hfnv(0xcbf29ce484222325ull, state[1][q], 16); theirs[q][f] = h ? h : 1; }
        if (f % 16 == 5 && f > 40) for (int q = 0; q < (newer ? 2 : 1); q++) {   /* (the other game's message: its last 32 final frames) */
            RbnGen g = {1, 32, f - 38}; u8 b[RBN_GEN_HEAD + 4 * RBN_GEN_MAX]; g.which = q; for (int i = 0; i < 32; i++) g.h[i] = theirs[q][g.first + (u32)i];
            if (!net_gen_take(b, (int)rbn_gen_build(b, sizeof b, &g))) { printf("message not taken\n"); return 1; }
        }
        gen_step(f);
    }
    gen_report();
    printf("desyncs %lld sent %d %d\n", net_desyncs, sent[0], sent[1]);
    return 0;
}
'''


def block():
    core = (ROOT / 'runtime' / 'hle_rb_core.c').read_text(encoding='utf-8')
    a = core.index('/* GEN_CHECK begin */')
    return core[a:core.index('/* GEN_CHECK end */', a)]


@unittest.skipUnless(HAVE_CLANG, 'needs clang-cl on Windows (deps\\llvm, or Visual Studio\'s C++ Clang tools), or clang')
class GenCheck(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory(prefix='rbgencheck ')
        src, net = os.path.join(cls.tmp.name, 'gencheck.c'), str(ROOT / 'runtime' / 'hle_rb_net.c')
        Path(src).write_text(SOURCE.replace('@@GEN_CHECK@@', block()), encoding='utf-8')
        cls.exe = os.path.join(cls.tmp.name, 'gencheck.exe' if os.name == 'nt' else 'gencheck')
        if os.name == 'nt':
            cmd = [cc.CLANG, '/nologo', *cc.LINK_FLAGS, '/I', str(ROOT / 'runtime'), src, net, '/Fe' + cls.exe,
                   '/Fo' + cls.tmp.name + os.sep, '/link', *cc.LINK_OPTIONS]
        else:
            cmd = ['clang', '-O1', '-w', '-I', str(ROOT / 'runtime'), src, net, '-o', cls.exe]
        r = subprocess.run(cmd, capture_output=True, text=True)
        if r.returncode:
            raise AssertionError(r.stdout + r.stderr)

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()

    def play(self, which, at, script=1, newer=1):
        env = {k: v for k, v in os.environ.items() if k != 'SSBU_RB_GEN_CHECK'}
        r = subprocess.run([self.exe, str(which), str(at), str(script), str(newer)], capture_output=True, text=True, timeout=30, env=env)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn('desyncs 0 ', r.stdout)   # (never a DESYNC)
        return r.stdout, r.stderr

    def test_alike(self):
        out, log = self.play(0, 0)
        self.assertNotIn('apart', log)
        self.assertEqual(log.count('none different'), 2, log)
        self.assertRegex(out, r'sent ([1-9]\d*) \1\b')   # (both generators sent, as often)

    def test_one_draw_more(self):
        for which, name, other in ((1, 'script generator 1', 'global generator'), (0, 'global generator', 'script generator 1')):
            _, log = self.play(which, 500)
            self.assertEqual(log.count("the game's %s is apart from player 2's at logic frame 500 (last seen alike at 499;" % name), 1, log)
            self.assertIn('%s (information only): first apart from the other game\'s at logic frame 500 (last alike 499);' % name, log)
            self.assertNotIn("the game's %s is apart" % other, log)
            self.assertRegex(log, r'%s \(information only\): \d+ frames compared .* none different' % other)

    def test_nothing_to_compare(self):
        for args in ((0, 0, 0, 1), (1, 500, 1, 0)):   # (no script generators here; a game that sends the global one only)
            _, log = self.play(*args)
            self.assertNotIn('is apart', log)
            self.assertIn('script generator 1 (information only): not compared', log)
            self.assertIn('global generator (information only): ', log)


class GenWiring(unittest.TestCase):
    def test_not_in_the_hash(self):
        """What is compared for a DESYNC still leaves generator 1 out: it is told, not judged."""
        core = (ROOT / 'runtime' / 'hle_rb_core.c').read_text(encoding='utf-8')
        self.assertIn('for (int q = 0; q < 9 && rb; q++) if (q != 1) {', core)
        self.assertNotRegex(block(), r'net_desyncs\s*(\+\+|\+=|=)|resync')


if __name__ == '__main__':
    unittest.main()
