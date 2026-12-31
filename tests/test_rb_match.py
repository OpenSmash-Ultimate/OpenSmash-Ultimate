"""Who plays an Online match, and with whom (runtime/hle_rb_match.h; tools/dev/rbmatchtest.c, no game): the match's own table
says how many, the addresses only who. A one-on-one within 30 s of another match counted that one's players too and was left
to the game's own netcode (0.6.4-rc.5, rows 4817 and 5072 of the testers' data)."""
import shutil
import subprocess
import tempfile
import unittest

from test_rb_net import HAVE_CLANG, ROOT, build


class Match(unittest.TestCase):
    @unittest.skipUnless(HAVE_CLANG, 'needs clang-cl on Windows, or clang')
    def test_cases(self):
        d = tempfile.mkdtemp(prefix='rbmatchtest ')
        try:
            r = subprocess.run([build(d, 'rbmatchtest', ['tools/dev/rbmatchtest.c'])], capture_output=True, text=True, timeout=60)
        finally:
            shutil.rmtree(d, ignore_errors=True)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn('word other_memory\n', r.stdout)

    def test_the_reason_reaches_the_data(self):
        read = lambda *p: ROOT.joinpath(*p).read_text(encoding='utf-8')
        core = read('runtime', 'hle_rb_core.c')
        self.assertIn('perf_fight_left(rbm_word(online_up.why), online_up.players, online_up.n);', core)
        for field in ('rb_left', 'rb_players', 'rb_seen'):
            self.assertIn(f'\\"{field}\\"', read('runtime', 'debug_perf_session.c'))

    def test_on_from_the_factory(self):
        """Rollback online: on with no setting on Windows, macOS and Linux (there with a kernel that watches the memory),
        off by the player's own hand alone: nothing but the menu's row writes the setting."""
        kernel = (ROOT / 'runtime' / 'kernel.c').read_text(encoding='utf-8')
        k = kernel[kernel.index('int kernel_rb_auto_allowed(void) {'):]
        k = k[:k.index('\n}\n')]
        self.assertIn('#if defined(_WIN32) || defined(__APPLE__)\n    return 1;', k)
        self.assertIn("return rt_ww_mode()[0] == 'k';", k)
        writers = [(p.name, x.strip()) for p in sorted((ROOT / 'runtime').glob('*.c')) for x in p.read_text(encoding='utf-8', errors='replace').splitlines()
                   if 'settings_line_write(config_path(CONFIG_ONLINE_ROLLBACK)' in x]
        self.assertEqual(writers, [('gpu_menu.c', 'settings_line_write(config_path(CONFIG_ONLINE_ROLLBACK), net.rollback ? "on" : "off");')])


if __name__ == '__main__':
    unittest.main()
