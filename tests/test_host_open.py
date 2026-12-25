"""runtime/host_open.h: a file of the installation held by another program for a moment is opened after it (a fight stopped
on "cannot open ... reloc.bin", 24/12), one held for longer or not there is told apart by the system's error. Windows only:
nothing locks a file against others elsewhere."""
from pathlib import Path
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
import cc  # noqa: E402

SOURCE = r'''
#include <stdio.h>
#include <stdlib.h>
#include "host_open.h"
static HANDLE held; static DWORD hold_ms;
static DWORD WINAPI let_go(LPVOID u) { (void)u; Sleep(hold_ms); CloseHandle(held); return 0; }
int main(int argc, char **argv) {   /* <file> <held for ms, 0: not held> <wait at most ms> */
    (void)argc; hold_ms = (DWORD)atoi(argv[2]);
    if (hold_ms) {
        held = CreateFileA(argv[1], GENERIC_READ, 0, NULL, OPEN_EXISTING, 0, NULL);
        if (held == INVALID_HANDLE_VALUE) return 9;
        CreateThread(NULL, 0, let_go, NULL, 0, NULL);
    }
    ULONGLONG t0 = GetTickCount64();
    HANDLE h = host_open_patient(argv[1], GENERIC_READ, (DWORD)atoi(argv[3]), 1);
    DWORD e = h == INVALID_HANDLE_VALUE ? GetLastError() : 0;
    printf("%lu %llu %s\n", e, GetTickCount64() - t0, e ? host_open_why(e) : "-");
    return 0;
}
'''


@unittest.skipUnless(os.name == 'nt' and (os.path.exists(cc.CLANG) or shutil.which(cc.CLANG)), 'needs clang-cl on Windows')
class HostOpen(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.dir = tempfile.mkdtemp(prefix='host open ')
        cls.addClassCleanup(shutil.rmtree, cls.dir, True)
        src, cls.exe = os.path.join(cls.dir, 'open.c'), os.path.join(cls.dir, 'open.exe')
        Path(src).write_text(SOURCE)
        r = subprocess.run([cc.CLANG, '/nologo', '/O1', '/I' + str(ROOT / 'runtime'), *cc.LINK_FLAGS, *cc.BASE_CFLAGS, src, '/Fe' + cls.exe,
                            '/Fo' + os.path.join(cls.dir, 'open.obj'), '/link', *cc.LINK_OPTIONS], cwd=ROOT, capture_output=True, text=True)
        if r.returncode:
            raise AssertionError(r.stdout + r.stderr)
        cls.file = os.path.join(cls.dir, 'a.reloc.bin')
        Path(cls.file).write_bytes(b'x')

    def ask(self, *args):
        r = subprocess.run([self.exe, *map(str, args)], capture_output=True, text=True, timeout=30)
        self.assertEqual(r.returncode, 0)
        e, ms, why = r.stdout.strip().split(' ', 2)
        return int(e), int(ms), why

    def test_free(self):
        self.assertEqual(self.ask(self.file, 0, 2000)[0], 0)

    def test_held_for_a_moment(self):
        e, ms, _ = self.ask(self.file, 300, 2000)
        self.assertEqual(e, 0)
        self.assertGreaterEqual(ms, 200)

    def test_held_for_too_long(self):
        e, ms, why = self.ask(self.file, 5000, 250)
        self.assertEqual((e, why), (32, 'another program holds it'))
        self.assertLess(ms, 2000)

    def test_not_there_is_said_at_once(self):
        e, ms, why = self.ask(self.file + 'x', 0, 2000)
        self.assertEqual((e, why), (2, 'the file is not there'))
        self.assertLess(ms, 200)


if __name__ == '__main__':
    unittest.main()
