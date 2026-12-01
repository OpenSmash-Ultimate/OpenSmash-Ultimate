"""runtime/hle_rb_core.c SSBU_RB_WAIT_NOTE: a fight frame waiting for another player's pads shows the wait after 1 s, and
the stall clock of net_gone_check starts again with each fight (the time between two fights was taken as this game's own
stall, which pushed the "their game never started this fight" cut minutes past NET_SILENT_MS). Checked against the
source; the pair test is in the commit."""
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parent.parent
C = (ROOT / 'runtime' / 'hle_rb_core.c').read_text(encoding='utf-8')


def body(name):
    i = C.index(name)
    return C[i:C.index('\n}\n', i)]


class WaitNote(unittest.TestCase):
    def test_switch(self):
        self.assertIn('getenv("SSBU_RB_WAIT_NOTE")', C)
        self.assertIn("on = !(e && *e == '0')", body('static int net_wait_note_on(void) {'))   # default on, 0 off

    def test_stall_clock(self):
        g = body('static void net_gone_check(u32 key, double waited_ms) {')
        self.assertNotIn('static double last_check;', g)          # no longer a function's own static, kept from fight to fight
        self.assertIn('double last_check = net_gone_last_check;', g)
        self.assertIn('net_gone_last_check = now;', g)
        r = body('static void net_gone_reset(void) {')
        self.assertLess(r.index('net_fight_t0 = now_ms();'), r.index('if (net_wait_note_on()) net_gone_last_check = net_fight_t0;'))

    def test_wait_shown(self):
        i = C.index('while (!rbn_can_run(key + 1) && now_ms() - w0 < 600000) {')
        loop = C[i:C.index('net_wait_ms += now_ms() - w0;', i)]
        self.assertIn('if (!noted && now_ms() - w0 > 1000 && net_wait_note_on()) { noted = 1; net_wait_note(key, 1); }', loop)
        self.assertIn('if (noted) net_wait_note(key, 0);', loop)
        n = body('static void net_wait_note(u32 key, int on) {')
        self.assertIn('display_wait_popup("Waiting for the other player");', n)
        self.assertIn('display_wait_popup(NULL);', n)
        self.assertNotIn('watchdog_present', n)   # the watchdog still reports such a wait


if __name__ == '__main__':
    unittest.main()
