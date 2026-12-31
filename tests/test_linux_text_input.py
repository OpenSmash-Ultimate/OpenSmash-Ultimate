"""The desktop's text input (runtime/linux/window.c): off while the game has the keyboard, on only while the settings menu takes
typed characters. With it on, an input method (KDE's plasma-keyboard) keeps the letters that have accents: Z, X, C, A and S, the
keyboard's A, B, X, L and R, never reached the game."""
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
WINDOW = (ROOT / 'runtime' / 'linux' / 'window.c').read_text(encoding='utf-8')
MENU = (ROOT / 'runtime' / 'gpu_menu.c').read_text(encoding='utf-8')
MAIN = '''#include <stdio.h>
static int open_, capture_key = -1, capture_button = -1;
static void SDL_StartTextInput(void) { putchar('+'); }
static void SDL_StopTextInput(void) { putchar('-'); }
%s
%s
static void turn(const char *what) { putchar(' '); fputs(what, stdout); text_input(menu_takes_text()); text_input(menu_takes_text()); }
int main(void) {
    text_input(0); turn("game");
    open_ = 1; turn("menu");
    capture_key = 3; turn("key");
    capture_key = -1; turn("menu");
    capture_button = 2; turn("button");
    capture_button = -1; turn("menu");
    open_ = 0; turn("game");
    return 0;
}
'''


class TextInputTests(unittest.TestCase):
    def test_off_from_the_window_on_and_followed_at_every_turn(self):
        start, loop = WINDOW.index('int rt_window_init(void)'), WINDOW.index('void rt_window_loop(')
        self.assertLess(WINDOW.index('SDL_CreateWindow(', start), WINDOW.index('text_input(0);', start))
        self.assertLess(WINDOW.index('text_input(0);', start), loop)
        self.assertIn('text_input(menu_takes_text());', WINDOW[loop:])
        self.assertEqual(len(re.findall(r'SDL_St(?:art|op)TextInput\(', WINDOW)), 2)
        # (a Steam Deck's on-screen keyboard does not come up with the menu)
        self.assertLess(WINDOW.index('SDL_SetHint(SDL_HINT_ENABLE_SCREEN_KEYBOARD, "0");', start), WINDOW.index('SDL_Init(SDL_INIT_VIDEO', start))

    @unittest.skipUnless(sys.platform == 'linux' and shutil.which('clang'), 'needs clang on Linux')
    def test_on_only_while_the_menu_takes_characters(self):
        window = re.search(r'^static void text_input\(int on\) \{.*?^\}', WINDOW, re.S | re.M)[0]
        menu = re.search(r'^int menu_takes_text\(void\).*$', MENU, re.M)[0]
        with tempfile.TemporaryDirectory() as t:
            main, exe = Path(t, 'main.c'), Path(t, 'text')
            main.write_text(MAIN % (window, menu))
            r = subprocess.run(['clang', '-Wall', '-Werror', str(main), '-o', str(exe)], capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stderr)
            said = subprocess.run([str(exe)], capture_output=True, text=True).stdout
        self.assertEqual(said, '- game menu+ key- menu+ button- menu+ game-')


if __name__ == '__main__':
    unittest.main()
