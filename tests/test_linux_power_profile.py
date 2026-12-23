"""The performance power profile while the game is open (runtime/linux/power_profile.c): asked for on a connection of the
game's own, which must stay open; not asked for with SSBU_POWER_PROFILE=0; without a bus or the service one line and on."""
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SOURCE = ROOT / 'runtime' / 'linux' / 'power_profile.c'
MAIN = '''#include <stdlib.h>
#include <unistd.h>
void rt_power_profile_hold(void);
int main(void) { rt_power_profile_hold(); usleep(700000); return 0; }
'''


class PowerProfileTests(unittest.TestCase):
    def test_the_game_asks_once_its_window_is_there(self):
        window = (ROOT / 'runtime' / 'linux' / 'window.c').read_text(encoding='utf-8')
        self.assertLess(window.index('window ready'), window.index('rt_power_profile_hold();'))

    @unittest.skipUnless(sys.platform == 'linux' and shutil.which('clang'), 'needs clang on Linux')
    def test_off_and_without_a_bus(self):
        with tempfile.TemporaryDirectory() as t:
            main, exe = os.path.join(t, 'main.c'), os.path.join(t, 'power')
            Path(main).write_text(MAIN)
            # (the PC's real bus is not to be asked by a test: neither place, whatever is running here)
            code = SOURCE.read_text(encoding='utf-8').replace('/run/host/run/dbus/', '/nowhere/')
            Path(t, 'power_profile.c').write_text(code)
            r = subprocess.run(['clang', '-O1', '-Wall', '-Werror', main, os.path.join(t, 'power_profile.c'), '-o', exe, '-lpthread', '-ldl'],
                               capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stderr)

            def run(**env):
                r = subprocess.run([exe], capture_output=True, text=True, timeout=30,
                                   env=dict(os.environ, DBUS_SYSTEM_BUS_ADDRESS='unix:path=/nowhere/bus', **env))
                self.assertEqual(r.returncode, 0, r.stderr)
                return r.stderr
            self.assertEqual(run(SSBU_POWER_PROFILE='0'), '')
            out = run(SSBU_POWER_PROFILE='1')
            self.assertEqual(out.count('\n'), 1, out)
            self.assertIn('the profile stays as it is', out)


if __name__ == '__main__':
    unittest.main()
