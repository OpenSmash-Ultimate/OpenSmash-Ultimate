"""A desync's report counts how many frames a resync ran again and how many came out as before (hle_rb_core.c: ap_old, ap_ours); the rule
"no second resync after one that changed nothing" stands on it. A wrong guess that shows in the very step that asks for the resync must not
count as "changed", whether its pads came before or after. That code, taken out of the file as it is, with the real hle_rb_net.c."""
from pathlib import Path
import os
import re
import subprocess
import tempfile
import unittest

from test_rb_net import HAVE_CLANG, ROOT, build

HEAD = r'''
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "hle_rb_net.h"
typedef uint8_t u8; typedef uint32_t u32; typedef uint64_t u64;
static int net_resync_pending;
'''
MAIN = r'''
/* 40 frames; player 2's pads came up to 30, those after were guessed. Pads 31 to 34 come now and 33 on was guessed wrong; the resync to
 * frame 20 is asked for in the same step, before (order 0) or after (1) them. Every frame run again comes out as before, but for those
 * the wrong guess touched (33 on). */
static int run(int order, int wrong_too) {
    RbnPad none, a; memset(&none, 0, sizeof none); a = none; a.buttons = 1;
    rbn_reset(2, 0, 0); ap_reset(); net_resync_pending = 0;
    for (u32 f = 1; f <= 30; f++) { rbn_local(f, none); rbn_remote(1, f, none); }
    for (u32 f = 31; f <= 40; f++) { rbn_local(f, none); rbn_get(1, f, NULL); }
    for (u32 f = 1; f <= 40; f++) ap_ours(f, 1000 + f);
    for (int k = 0; k < 2; k++) {
        if (k == order) { net_resync_pending = 1; rbn_put_mismatch(20); }
        else for (u32 f = 31; f <= 34; f++) rbn_remote(1, f, wrong_too && f >= 33 ? a : none);
    }
    u32 m = rbn_take_mismatch(); ap_old(m, 40); rbn_put_mismatch(m);       /* net_receive's end */
    m = rbn_take_mismatch(); if (m != 20) { printf("back to %u, not 20\n", m); return 1; }
    ap_rs.on = 1; ap_rs.from = 20; ap_rs.at = 40; ap_rs.conf = rbn_confirmed(); net_resync_pending = 0;   /* (ap_resync_ran) */
    ap_old(m, 40);                                                         /* net_rollback */
    for (u32 f = 20; f <= 40; f++) ap_ours(f, wrong_too && f >= 33 ? 5000 + f : 1000 + f);
    int want = wrong_too ? 13 : 15;                                        /* 20 to 32, or to 34: the pads in when it ran */
    printf("order %d, wrong guess %d: %lld of %lld came out as before\n", order, wrong_too, ap_rs.same, ap_rs.again);
    return ap_rs.same != want || ap_rs.again != want;
}
int main(void) { int bad = 0; for (int k = 0; k < 4; k++) bad += run(k & 1, k >> 1); return bad; }
'''


@unittest.skipUnless(HAVE_CLANG, 'needs clang')
class ResyncCount(unittest.TestCase):
    def run_with(self, change=lambda s: s):
        core = (ROOT / 'runtime' / 'hle_rb_core.c').read_text(encoding='utf-8')
        part = core[core.index('#define AP_KEEP 512'):core.index('static void ap_theirs(')]
        changed = change(part)
        with tempfile.TemporaryDirectory(prefix='resynccount ') as d:
            src = Path(d) / 'resynccount.c'
            src.write_text(HEAD.replace('"hle_rb_net.h"', '"%s"' % (ROOT / 'runtime' / 'hle_rb_net.h').as_posix()) + changed + MAIN, encoding='utf-8')
            r = subprocess.run([build(d, 'resynccount', [src, 'runtime/hle_rb_net.c'])], capture_output=True, text=True, timeout=60)
        return changed != part, r

    def test_a_wrong_guess_in_the_same_step(self):
        _, r = self.run_with()
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)

    def test_the_test_can_fail(self):   # (the rule before: every frame the resync's)
        changed, r = self.run_with(lambda s: re.sub(r' && !\(wrong && f >= wrong\)', '', s))
        self.assertTrue(changed)
        self.assertEqual(r.returncode, 2, r.stdout + r.stderr)


if __name__ == '__main__':
    unittest.main()
