"""display.ini's frame_rate 120/240 (gpu_display.c display_refresh_mult): on Windows and Linux in offline fights only.
A networked match, the menus, a movie, SSBU_SPEED and run-ahead stay at 60, and macOS always does. Linux may have it because
the networked matches are seen there (hle_rb_core.c net_match_on is the real one, not the stand-in that says no)."""
from pathlib import Path
import os
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent

sys.path.insert(0, str(ROOT / 'tools'))
import cc  # noqa: E402

# (no system header: the function is compiled for each system on any of them)
STUBS = r'''
char *getenv(const char *); int atoi(const char *);
static struct { double speed; } cfg = {1};
static int fps, net, fight, stale, menu, movie;
static volatile int display_frame_rate_refused;
static void load(void) {}
static int display_frame_rate(void) { return fps; }
static int net_match_now(void) { return net; }
static int game_fight_on(void) { return fight; }
static int game_fight_stale(void) { return stale; }
static int menu_is_open(void) { return menu; }
static int display_movie_playing(void) { return movie; }
'''

MAIN = r'''
#define IS(line, want) do { if (display_refresh_mult() != ((want) > 1 && !HIGH ? 1 : (want))) return line; } while (0)
int main(void) {
    fps = 60; fight = 1; IS(1, 1);
    fps = 120; IS(2, 2);
    fps = 240; IS(3, 4);
    fight = 0; IS(4, 1);                       /* the menus */
    fight = 1; stale = 1; IS(14, 1); stale = 0; /* a fight left from its pause menu: the menus again */
    menu = 1; IS(5, 1); menu = 0;                /* the settings menu over a fight */
    movie = 1; IS(6, 1); movie = 0;            /* a Final Smash's movie */
    cfg.speed = 2; IS(7, 1); cfg.speed = 1;    /* SSBU_SPEED */
    display_frame_rate_refused = 1; IS(8, 1); display_frame_rate_refused = 0;   /* not 13.0.5 */
    IS(9, 4);
    net = 1; IS(10, 1);                        /* a networked match */
    net = 0; IS(11, 1);                        /* ... the flag dropped mid-fight: 60 until the fight is over */
    fight = 0; IS(12, 1);
    fight = 1; IS(13, 4);                      /* the next offline fight */
    return 0;
}
'''


def block(source, start_token, end_token):
    start = source.index(start_token)
    return source[start:source.index(end_token, start)]


class FrameRatePlatformTests(unittest.TestCase):
    def run_as(self, defines, high):
        source = (ROOT / 'runtime/gpu_display.c').read_text(encoding='utf-8')
        fn = block(source, 'int display_refresh_mult(void) {', '\n}') + '\n}\n'
        # the real systems' macros are taken off in the source, so each system's version is built on any of them
        off = ''.join(f'#undef {m}\n' for m in ('_WIN32', '__linux__', '__APPLE__'))
        on = ''.join(f'#define {m} 1\n' for m in defines)
        with tempfile.TemporaryDirectory() as d:
            src, exe = Path(d) / 't.c', Path(d) / ('t.exe' if os.name == 'nt' else 't')
            src.write_text(f'#define HIGH {int(high)}\n' + STUBS + off + on + fn + MAIN, encoding='utf-8')
            built = subprocess.run(
                [cc.CLANG, '/nologo', *cc.LINK_FLAGS, str(src), '/Fo' + d + os.sep, '/Fe' + str(exe),
                 '/link', *cc.LINK_OPTIONS] if os.name == 'nt' else
                ['cc', '-std=c11', str(src), '-o', str(exe)],
                capture_output=True, text=True)
            self.assertEqual(built.returncode, 0, built.stdout + built.stderr)
            env = {k: v for k, v in os.environ.items() if k != 'SSBU_RUNAHEAD'}
            self.assertEqual(subprocess.run([str(exe)], env=env).returncode, 0, 'the check of that number failed')
            env['SSBU_RUNAHEAD'] = '1'   # (run-ahead: 60, so the first check of a higher rate fails where there is one)
            self.assertEqual(subprocess.run([str(exe)], env=env).returncode, 2 if high else 0)

    def test_windows(self):
        self.run_as(['_WIN32'], True)

    def test_linux(self):
        self.run_as(['__linux__'], True)

    def test_macos_stays_at_60(self):
        self.run_as(['__APPLE__'], False)

    def test_linux_sees_networked_matches(self):
        core = (ROOT / 'runtime/hle_rb_core.c').read_text(encoding='utf-8')
        stand_ins = block(core, '#if !defined(_WIN32) && !defined(__linux__)', '\n#else')
        self.assertIn('int net_match_on(void) { return 0; }', stand_ins)
        self.assertEqual(core.count('int net_match_on(void) {'), 2)   # (the stand-in and the real one)
        host = (ROOT / 'runtime/host.c').read_text(encoding='utf-8')
        self.assertIn('net_match_seen = net_match_on();', host)
        self.assertIn('frame_hook_add(FRAME_HOOK_END, 300, NULL, net_match_watch, NULL);', host)


if __name__ == '__main__':
    unittest.main()
