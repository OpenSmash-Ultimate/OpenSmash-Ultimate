"""#686: a match the game's own netcode played ends with the Online melee scene's own end of the step (main+0x16ce7c0
with code 1, "kind 2: cut short, code 1" in the log), never with "over" in a clean match - kind 1 comes from the
penalty evaluator alone. runtime/hle_online_delay.c counts that end as over (the lobby's count of matches played and
mastery points) under its conditions, SSBU_NET_GAME_OVER=0 restoring 0.5.8. Read from the sources, as
tests/test_online_ban_off.py does: the step is a wrap of the game's function, which only a build with the game runs."""
from pathlib import Path
import sys
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))


def src(name):
    return (ROOT / 'runtime' / name).read_text(encoding='utf-8')


def body(text, head):
    start = text.index(head)
    return text[start:text.index('\n}\n', start) + 3]


class MatchEndGameNetcode(unittest.TestCase):
    def test_counted_only_under_its_conditions(self):
        b = body(src('hle_online_delay.c'), 'static void gn_match_end(u64 self, u8 state) {')
        self.assertIn('if (!gn_over_on()) return;', b)
        self.assertIn('code != 1', b)                            # (the scene's end only: the network checks ask code 2)
        self.assertIn('gn_rb_played || rb_online_match_now() > 0', b)   # (rollback's matches keep their own end)
        self.assertIn('state != 4', b)
        self.assertIn('ld8(self + 0x5F) & 1', b)                 # (stations apart: not counted)
        self.assertIn('net_recent_peers(ips, 8, 5000)', b)       # (the others heard in the last 5 s)
        self.assertIn('online_match_over();', b)

    def test_switch_and_call_site(self):
        d = src('hle_online_delay.c')
        self.assertIn('getenv("SSBU_NET_GAME_OVER")', d)
        self.assertIn('if (end == 2) gn_match_end(self, state);', d)
        self.assertIn('gn_rb_played = 1; gn_match = 0;', d)      # (the step left out for rollback: its match)

    def test_fight_read_for_mastery(self):
        core = src('hle_rb_core.c')
        self.assertIn('if (!S.in_fight) ms_gn_frame();', core)
        self.assertIn('int rb_gn_fight_over(void) { return -1; }', core)   # (the stub of builds without rollback)
        self.assertIn('if (net_mode == 2 && !ms_gn_ending)', core)          # (rollback's lost players not read for it)
        f = body(core, 'static void ms_gn_frame(void) {')
        self.assertIn('!net_armed && online_gn_match_now() && fight_flag()', f)

    def test_no_game_rebuild(self):
        # (a runtime change alone: no wrap, hook or native name added, so the game's modules are not generated again)
        import recomp
        wraps = recomp.hle_wraps()
        self.assertEqual(wraps.get(0x71016d7730), (16, '7e149cf38a92e47e'))
        self.assertNotIn(0x71015696e0, wraps)
        self.assertNotIn(0x71016ce7c0, wraps)


if __name__ == '__main__':
    unittest.main()
