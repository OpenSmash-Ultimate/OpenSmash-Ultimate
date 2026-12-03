"""The game's online penalty is off (runtime/hle_online_delay.c, #709, #686, #640): no player is ever banned, whatever
happened in a match, and the list of penalty records is kept empty; SSBU_NET_PENALTY=game gives the game's own penalty
back (with #481's settling of a rollback match's record). Read from the sources, as tests/test_rb_online.py does: the
ban check and the ban's end are wraps of the game's functions, which only a build with the game runs."""
from pathlib import Path
import sys
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))


def src(name):
    return (ROOT / 'runtime' / name).read_text(encoding='utf-8')


def body(text, head):
    """The text of the function that starts with head, to its closing brace at the start of a line."""
    start = text.index(head)
    return text[start:text.index('\n}\n', start) + 3]


class OnlineBanOff(unittest.TestCase):
    def test_wraps(self):
        # (the ban check and the ban's end, each with the signature of 13.0.5's function: recomp.py checks it)
        import recomp
        wraps = recomp.hle_wraps()
        self.assertEqual(wraps.get(0x7101705be0), (16, '48d077dac9b83857'))
        self.assertEqual(wraps.get(0x7101705d60), (16, 'bceb56e125fe8cf1'))

    def test_off_unless_game(self):
        step = src('hle_online_delay.c')
        game = body(step, 'static int penalty_game(void) {')
        self.assertIn('getenv("SSBU_NET_PENALTY")', game)
        self.assertIn('game = e && !strcmp(e, "game");', game, 'off by default: only "game" gives the game\'s own penalty')

    def test_ban_check_says_no(self):
        step = src('hle_online_delay.c')
        check = body(step, 'HLE_WRAP(7101705be0) {')
        self.assertIn('if (penalty_game()) {\n        f_7101705be0_orig(c);', check)
        self.assertTrue(check.rstrip().endswith('c->x[0] = 0;\n}'), 'with the ban off the answer is 0, not banned')
        self.assertIn('penalty_clear(p, "the game\'s ban check");', check)
        end = body(step, 'HLE_WRAP(7101705d60) {')
        self.assertIn('if (penalty_game()) { f_7101705d60_orig(c); return; }\n    c->x[0] = 0;', end)

    def test_list_kept_empty(self):
        step = src('hle_online_delay.c')
        watch = body(step, 'void online_penalty_watch(const char *where) {')
        self.assertIn('if (!penalty_game()) { penalty_clear(p, where); return; }', watch)
        clear = body(step, 'static int penalty_clear(u64 p, const char *where) {')
        self.assertIn('for (int i = 0; i < PENALTY_RECORDS; i++) {', clear)
        self.assertIn('st64(r, 0); st8(r + 8, 0);', clear)
        self.assertIn('the online ban is off, no ban', clear, 'the log says so (SSBU_NET_PENALTY_LOG)')
        self.assertIn('#define PENALTY_LIST 0xd30ull', step)
        self.assertIn('#define PENALTY_RECORDS 100', step)

    def test_settle_only_with_the_games_penalty(self):
        # (#481: a rollback match's provisional record settled at its end - with the ban off there is nothing to settle)
        step = src('hle_online_delay.c')
        settle = body(step, 'static void penalty_settle(Cpu *c) {')
        self.assertIn('if (!on || !p || !penalty_game()) return;', settle)
        self.assertLess(settle.index('online_penalty_watch("the match\'s end");'), settle.index('!penalty_game()'),
                        'the match\'s end still empties the list')

    def test_the_test_switch(self):
        step = src('hle_online_delay.c')
        test = body(step, 'void online_penalty_test(Cpu *c) {')
        self.assertIn('getenv("SSBU_NET_PENALTY_TEST")', test)
        self.assertIn('rt_call(c, PENALTY_ADD);', test)
        self.assertIn('f_7101705be0_orig(c);', test)
        self.assertIn('rt_call(c, 0x7101705be0ull);', test)
        core = src('hle_rb_core.c')
        self.assertIn('if (net_mode == 2 && !S.in_fight) { void online_penalty_test(Cpu *c); online_penalty_test(c); }', core)


if __name__ == '__main__':
    unittest.main()
