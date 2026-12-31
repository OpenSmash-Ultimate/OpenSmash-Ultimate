"""A game that starts itself again (runtime/hle_settings.c settings_restart, Windows) hands on its log and no other open file. With all of them the
new game held the old one's NVIDIA cache files open itself, and the driver gave it an empty set: everything was compiled again.
By CheapCyborg (OpenSmash Next, GPL-3.0-or-later)."""
from pathlib import Path
import os
import subprocess
import sys
import tempfile
import time
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
sys.path.insert(0, str(ROOT / 'tests'))
import cc
from test_rb_net import HAVE_CLANG

PROGRAM = r'''
#include <windows.h>
#include <stdio.h>
#include <stdlib.h>
%s
int main(int argc, char **argv) {
    SECURITY_ATTRIBUTES all = {sizeof all, NULL, TRUE};   /* (as the driver opens its files) */
    if (argc > 1) {
        HANDLE before = OpenProcess(SYNCHRONIZE, FALSE, (DWORD)atoi(argv[1]));
        if (before) WaitForSingleObject(before, 10000);
        HANDLE f = CreateFileA("cache.bin", GENERIC_READ, 0, NULL, OPEN_EXISTING, 0, NULL);
        printf("second: %%s\n", f == INVALID_HANDLE_VALUE ? "held" : "free");
        return 0;
    }
    if (CreateFileA("cache.bin", GENERIC_READ | GENERIC_WRITE, 0, &all, CREATE_ALWAYS, 0, NULL) == INVALID_HANDLE_VALUE) return 2;
    HANDLE std[3] = {GetStdHandle(STD_INPUT_HANDLE), GetStdHandle(STD_OUTPUT_HANDLE), GetStdHandle(STD_ERROR_HANDLE)};   /* (the last two are one) */
    for (int i = 0; i < 3; i++) if (std[i] && std[i] != INVALID_HANDLE_VALUE) SetHandleInformation(std[i], HANDLE_FLAG_INHERIT, HANDLE_FLAG_INHERIT);
    STARTUPINFOW si = {sizeof si};
    si.dwFlags = STARTF_USESTDHANDLES; si.hStdInput = std[0]; si.hStdOutput = std[1]; si.hStdError = std[2];
    PROCESS_INFORMATION pi;
    wchar_t exe[MAX_PATH], cmd[MAX_PATH + 40];
    GetModuleFileNameW(NULL, exe, MAX_PATH);
    swprintf(cmd, MAX_PATH + 40, L"\"%%ls\" %%lu", exe, GetCurrentProcessId());
    return !start_with(std, exe, cmd, &si, &pi);
}
'''


@unittest.skipUnless(os.name == 'nt' and HAVE_CLANG, 'needs Windows and clang-cl')
class StartAgainHandles(unittest.TestCase):
    def test_the_log_goes_on_and_nothing_else(self):
        source = (ROOT / 'runtime' / 'hle_settings.c').read_text(encoding='utf-8')
        start = source.index('static BOOL start_with(')
        self.assertIn('if (!start_with(std, exe, cmd, &si, &pi)) {', source)
        with tempfile.TemporaryDirectory() as folder:
            Path(folder, 't.c').write_text(PROGRAM % source[start:source.index('\n}\n', start) + 3], encoding='utf-8')
            exe, log = Path(folder, 't.exe'), Path(folder, 'log.txt')
            made = subprocess.run([cc.CLANG, '/nologo', '/O1', '-w', *cc.LINK_FLAGS, str(Path(folder, 't.c')), '/Fo' + folder + os.sep, '/Fe' + str(exe), '/link',
                                   *cc.LINK_OPTIONS], capture_output=True, text=True)
            self.assertEqual(made.returncode, 0, made.stdout + made.stderr)
            with open(log, 'wb') as out:
                self.assertEqual(subprocess.run([str(exe)], cwd=folder, stdin=subprocess.DEVNULL, stdout=out, stderr=subprocess.STDOUT, timeout=30).returncode, 0)
            for _ in range(200):
                if log.read_bytes().endswith(b'\n'):
                    break
                time.sleep(0.05)
            self.assertEqual(log.read_text().split(), ['second:', 'free'])
            time.sleep(0.2)   # (it is out of the folder)


if __name__ == '__main__':
    unittest.main()
