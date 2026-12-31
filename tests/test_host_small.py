"""Two small functions of runtime/host.c, as they are there: the status lines leave the threads' list out during a fight against
another PC (it stopped the game for 50 to 100 ms, a big rollback every 30 s), and what the log says when the game library does
not load (error 126 is the file's own absence or that of a library it needs)."""
from pathlib import Path
import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc  # noqa: E402

SOURCE = r'''
#include <windows.h>
#include <stdio.h>
#include <string.h>
typedef unsigned long long u64;
static int fight, listed; static u64 frame;
int rb_net_fight_now(void) { return fight; }
u64 present_frames(void) { return frame; }
void kernel_dump_threads(void) { listed++; }
/*FUNCTIONS*/
static int lists(int in_fight, u64 at) { int before = listed; fight = in_fight; frame = at; status_threads(); return listed - before; }
#define CHECK(x) do { if (!(x)) { printf("failed: %s\\n", #x); return 1; } } while (0)
int wmain(int argc, wchar_t **argv) {   /* <a file that is there> <one that is not> */
    CHECK(argc == 3);
    CHECK(lists(0, 100) == 1);    /* menus, a fight on this PC: as before */
    CHECK(lists(0, 100) == 1);
    CHECK(lists(1, 1900) == 0);   /* a fight against another PC */
    CHECK(lists(1, 3700) == 0);
    CHECK(lists(1, 3700) == 1);   /* it stands still */
    CHECK(lists(1, 3800) == 0);
    CHECK(lists(0, 5600) == 1);   /* over */
    char why[512];
    game_load_why(argv[1], 126, why, sizeof why); CHECK(strstr(why, "error 126") && strstr(why, "a library it needs is not"));
    game_load_why(argv[1], 193, why, sizeof why); CHECK(strstr(why, "error 193") && strstr(why, "the file is there") && !strstr(why, "needs"));
    game_load_why(argv[2], 126, why, sizeof why); CHECK(strstr(why, "the file is not there"));
    return 0;
}
'''


def function(name):
    text = (ROOT / 'runtime/host.c').read_text(encoding='utf-8')
    return re.search(r'^static void ' + name + r'\(.*?^}\n', text, re.M | re.S).group(0)


@unittest.skipUnless(os.name == 'nt' and (os.path.exists(cc.CLANG) or shutil.which(cc.CLANG)), 'needs clang-cl on Windows')
class HostSmall(unittest.TestCase):
    def test_them(self):
        with tempfile.TemporaryDirectory(prefix='host small ') as tmp:
            src, exe, there = (os.path.join(tmp, n) for n in ('small.c', 'small.exe', 'there \u30b2.dll'))
            Path(src).write_text(SOURCE.replace('/*FUNCTIONS*/', function('status_threads') + function('game_load_why')))
            Path(there).write_bytes(b'x')
            r = subprocess.run([cc.CLANG, '/nologo', '/O1', *cc.LINK_FLAGS, *cc.BASE_CFLAGS, src, '/Fe' + exe, '/Fo' + os.path.join(tmp, 'small.obj'),
                                '/link', *cc.LINK_OPTIONS], cwd=ROOT, capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            r = subprocess.run([exe, there, os.path.join(tmp, 'gone.dll')], capture_output=True, text=True, timeout=30)
            self.assertEqual((r.returncode, r.stdout), (0, ''))


if __name__ == '__main__':
    unittest.main()
