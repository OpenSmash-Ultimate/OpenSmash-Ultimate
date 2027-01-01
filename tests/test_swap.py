"""Mods without a restart (runtime/hle_swap.c): the game with the new mods gets ready behind the one played and takes its place - never in a
match, never with an older save, and without one that fails the played game goes on. tools/dev/swaptest.c, no game files needed."""
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / 'tools'))
if os.name == 'nt':
    import cc  # noqa: E402
    HAVE = os.path.exists(cc.CLANG)
else:
    HAVE = False


@unittest.skipUnless(HAVE, 'Windows with clang-cl only')
class Swap(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.dir = tempfile.TemporaryDirectory(prefix='swaptest ')
        cls.exe = os.path.join(cls.dir.name, 'swaptest.exe')
        r = subprocess.run([cc.CLANG, '/nologo', '/O1', '-D_CRT_SECURE_NO_WARNINGS', *cc.LINK_FLAGS, '/I', str(ROOT / 'runtime'),
                            str(ROOT / 'tools' / 'dev' / 'swaptest.c'), '/Fe' + cls.exe, '/Fo' + cls.dir.name + os.sep, '/link', *cc.LINK_OPTIONS],
                           capture_output=True, text=True)
        assert r.returncode == 0, r.stdout + r.stderr

    @classmethod
    def tearDownClass(cls):
        cls.dir.cleanup()

    def run_case(self, case):
        env = {k: v for k, v in os.environ.items() if not k.startswith('SSBU_')}
        env['SSBU_SWAP_NEED_MB'] = '1'
        # (the pipe ends once the next game has ended too)
        r = subprocess.run([self.exe, case], env=env, capture_output=True, text=True, timeout=60)
        self.assertNotIn('PROGRESS WENT BACK', r.stderr)
        return r.returncode, r.stderr.splitlines()

    def order(self, lines, *want):
        at = -1
        for w in want:
            at = next((i for i in range(at + 1, len(lines)) if w in lines[i]), None)
            self.assertIsNotNone(at, f'"{w}" is not there, in this order {want}:\n' + '\n'.join(lines))

    def test_takes_over(self):
        code, lines = self.run_case('ok')
        self.assertEqual(code, 0, lines)
        self.order(lines, 'begun 1 on 1', '[settings] starting the game again', '[settings] started again as process', 'child back=menu', 'placed 2', 'front 1',
                   'this game goes on', 'child plays, waiting 0')

    def test_new_mods_go_into_the_open_game(self):
        code, lines = self.run_case('into')   # (and it takes no memory for a second one)
        self.assertEqual(code, 8, lines)
        self.order(lines, 'begun 1 on 1', 'applied', 'asked for A mod', '1 in', 'the room is told', 'says Installed!', 'the lobby is told', 'still the first game, on 0, holds 0')
        self.assertFalse(any('child' in x for x in lines), lines)

    def test_others_take_a_second_game(self):
        for case, said in (('other', 'asked for A mod'), ('gone', 'more than new mods')):
            code, lines = self.run_case(case)
            self.assertEqual(code, 0, lines)
            self.order(lines, 'applied', said, '[settings] starting the game again', 'child plays, waiting 0')
            self.assertFalse(any('Installed!' in x and i < next(k for k, y in enumerate(lines) if 'child' in y) for i, x in enumerate(lines)), lines)

    def test_not_in_a_match(self):
        code, lines = self.run_case('fight')
        self.assertEqual(code, 0, lines)
        self.order(lines, 'once you are back in the menus', 'match over', 'progress A few more seconds', '[settings] starting the game again', 'child reads the save', 'child plays')
        self.assertFalse(any('was written since' in x for x in lines), lines)   # (the match's own save is before what the next game read)

    def test_never_an_older_save(self):
        code, lines = self.run_case('saved')
        self.assertEqual(code, 0, lines)
        self.order(lines, 'progress A few more seconds...', 'the save was written since', 'gets ready with the mods', 'the buttons rest until then', '[settings] starting the game again', 'child plays')
        self.assertEqual(sum('child plays' in x for x in lines), 1, lines)

    def test_one_that_fails_leaves_the_game(self):
        code, lines = self.run_case('fails')
        self.assertEqual(code, 8, lines)
        self.order(lines, 'it did not get there: made up', 'could not be made ready', 'still the first game, on 0, holds 0')

    def test_one_that_ends_as_it_takes_over(self):
        code, lines = self.run_case('late')
        self.assertEqual(code, 8, lines)
        self.order(lines, 'it ended as it took over', 'still the first game, on 0')

    def test_in_a_room_it_starts_again_instead(self):
        code, lines = self.run_case('dies')
        self.assertEqual(code, 5, lines)
        self.order(lines, 'it ended by itself', 'the game starts again instead', 'restart host')

    def test_session_copy_is_in_before_the_next_game_takes_over(self):
        code, lines = self.run_case('session')
        self.assertEqual(code, 0, lines)
        self.order(lines, 'session copies go along', '[settings] starting the game again')
        self.order(lines, 'child back=join', 'made, before the save 1', 'child reads the save', 'in, before ready 1', 'ready at', 'child plays, waiting 0')
        self.assertFalse(any('applied' in x for x in lines), lines)

    def test_session_copy_that_fails_neither_restarts_nor_changes_the_game(self):
        code, lines = self.run_case('session-fails')
        self.assertEqual(code, 8, lines)
        self.order(lines, 'it did not get there: no place for it', "the player's own copy stays", 'still the first game, on 0, holds 0')
        self.assertFalse(any('restart' in x for x in lines), lines)

    def test_ends_with_the_game_before(self):
        code, _ = self.run_case('closed')   # (run_case comes back only once both have ended)
        self.assertEqual(code, 7)

    def test_not_without_the_memory(self):
        code, lines = self.run_case('memory')
        self.assertEqual(code, 6, lines)
        self.order(lines, 'not enough memory free', 'begun 0 on 0')


if __name__ == '__main__':
    unittest.main()
