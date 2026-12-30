"""Delayed spectating (runtime/hle_rb_spec.c, tools/dev/rbspectest.c; no game): two players run a toy fight through the real
rollback queues (hle_rb_net.c) over a lossy link, watchers follow it from player 1's stream over a worse one. A watcher plays every
frame with the players' final pads, and the players' run is the same with no watcher and with several."""
import concurrent.futures
import re
import shutil
import subprocess
import tempfile
import unittest

from test_rb_net import HAVE_CLANG, ROOT, build


@unittest.skipUnless(HAVE_CLANG, 'needs clang-cl on Windows, or clang')
class Spec(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.dir = tempfile.mkdtemp(prefix='rbspectest ')
        cls.exe = build(cls.dir, 'rbspectest', ['tools/dev/rbspectest.c', 'runtime/hle_rb_spec.c', 'runtime/hle_rb_net.c'])

    @classmethod
    def tearDownClass(cls):
        shutil.rmtree(cls.dir, ignore_errors=True)

    def run_all(self, cases):
        def one(c):
            return c, subprocess.run([self.exe, *map(str, c)], capture_output=True, text=True, timeout=120).stdout
        with concurrent.futures.ThreadPoolExecutor(4) as ex:
            return list(ex.map(one, cases))

    def test_watchers_follow_and_the_players_do_not_notice(self):
        """seed, delay, the players' loss, the watchers' loss, how many watch, the frames they keep in hand"""
        links = [(0, 0), (0, 1), (15, 4), (40, 2)]
        got = {}
        for c, out in self.run_all([(s, d, 10, loss, n, 20) for s in (1, 2, 3) for d in (1, 6) for loss, n in links]):
            self.assertTrue(out.startswith('PASS'), (c, out))
            got.setdefault(c[:2], set()).add(out.split()[2])   # the players' run, as a number
        for key, runs in got.items():
            self.assertEqual(len(runs), 1, key)

    def test_a_fault_is_seen(self):
        """a pad changed, a frame left out, a guess sent as final: the comparison has to fail"""
        for c, out in self.run_all([(s, 3, 5, 10, 1, 60, fault) for s in (1, 2) for fault in ('flip', 'skip', 'guess')]):
            self.assertTrue(out.startswith('FAIL'), (c, out))


class Source(unittest.TestCase):
    def test_a_watcher_says_nothing_to_the_players(self):
        relay = (ROOT / 'runtime' / 'hle_rb_relay.c').read_text(encoding='utf-8')
        self.assertIn('if (online && local >= link_players) return;', relay)

    def test_a_game_that_does_not_know_it_keeps_the_old_way(self):
        core = (ROOT / 'runtime' / 'hle_rb_core.c').read_text(encoding='utf-8')
        self.assertIn('if (online_up.p[i].heard <= RBM_ARENA_MS && !rbw_can_said(seen[i], 30000)) others = 0;', core)

    def test_no_two_messages_share_a_number(self):
        """(12 was the mods' message and the watchers' pads at once: whoever looks first at what comes takes the other's)"""
        numbers = {}
        for name in ('hle_rb_net.h', 'hle_rb_link.h', 'hle_rb_spec.h', 'hle_rb_watch.c'):
            text = (ROOT / 'runtime' / name).read_text(encoding='utf-8')
            for word, value in re.findall(r'\b(RBN_MSG_[A-Z]+|RBS_MSG_[A-Z]+) = (\d+)|\Z', text) + re.findall(r'#define (RBL_[A-Z]+_MSG|RBW_MSG) +(\d+)', text):
                if word:
                    numbers.setdefault(int(value), []).append(word)
        self.assertGreater(len(numbers), 13)
        self.assertEqual({k: v for k, v in numbers.items() if len(v) > 1}, {})


if __name__ == '__main__':
    unittest.main()
