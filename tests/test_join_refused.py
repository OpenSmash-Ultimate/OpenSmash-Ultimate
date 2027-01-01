"""Why a host refused this player (the launcher's Join): every reason reaches the message on screen. runtime/gpu_menu.c's
private_play_notices and what it asks of runtime/net_relay.c, taken from the sources and built alone with clang."""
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

HAVE_CLANG = (os.name == 'nt' and os.path.exists(cc.CLANG)) or shutil.which(cc.CLANG if os.name == 'nt' else 'clang') is not None

SOURCE = r'''#include <stdio.h>
#include <string.h>
typedef unsigned long long ULONGLONG;
typedef int SRWLOCK;
#define SRWLOCK_INIT 0
#define AcquireSRWLockShared(l) (void)(l)
#define ReleaseSRWLockShared(l) (void)(l)
#define AcquireSRWLockExclusive(l) (void)(l)
#define ReleaseSRWLockExclusive(l) (void)(l)
#define R_CLIENT_LEVEL 8
enum { NET_JOIN_TRYING, NET_JOIN_JOINED, NET_JOIN_UNREACHABLE, NET_JOIN_REFUSED };
static ULONGLONG clock_ms = 1000;
static ULONGLONG GetTickCount64(void) { return clock_ms; }
static void *net_backend;
static int configured = 1, joined, ui_locale_initialized = 1;
static char no_port[64];
static void start(void) {}
static int net_unreachable(void) { return 0; }
static int net_private_play(void) { return 2; }   /* (Join) */
static int net_private_lobby(void) { return 0; }   /* (... with a friend's own code, not a Host online one) */
static int net_share_code(char *code) { (void)code; return 0; }
static void copy_room_code(void) {}
static int game_fight_on(void) { return 0; }
static int game_fight_stale(void) { return 0; }
static const char *display_ini_path(void) { return ""; }
static void ui_locale_load(const char *path) { (void)path; }
static const char *ui_text(const char *s) { return s; }
static int reject_reason;
static char reject_text[80], reject_detail[600];
static SRWLOCK reject_lock;
static char toast[480];
static ULONGLONG toast_until, toast_ms;
static SRWLOCK toast_lock;
@@FUNCTIONS@@
static int says(int reason, const char *text, const char *detail, const char *want) {
    reject_say(reason, text, detail);
    toast[0] = 0;
    clock_ms += 31000;   /* (the same words again after half a minute) */
    private_play_notices();
    if (!strcmp(toast, want)) return 1;
    printf("reason %d: on screen \"%s\", not \"%s\"\n", reason, toast, want);
    return 0;
}
#define REFUSED "The host refused the connection:\n"
int main(void) {
    int ok = says(3, "the room is full", "", REFUSED "the room is full");
    ok &= says(2, "another netplay version", "", REFUSED "another netplay version");
    ok &= says(6, "different mods", "The room has: A 1.0\nyou do not", REFUSED "different mods\nThe room has: A 1.0\nyou do not");
    ok &= says(6, "another game version", "Game build differs: the room's (or lobby's) is 11111111, yours 22222222",
               REFUSED "another game version\nGame build differs: the room's (or lobby's) is 11111111, yours 22222222");
    ok &= says(0, "the game's own words", "", REFUSED "the game's own words");
    ok &= says(6, "another OpenSmash", "Update OpenSmash to play online: yours is older",
               "Your OpenSmash is too old to play online. Close the game and update it in the launcher.\n"
               "another OpenSmash\nUpdate OpenSmash to play online: yours is older");
    puts(ok ? "ok" : "failed");
    return !ok;
}
'''


def function(rel, head):
    """One function of a source file, from its first line to the brace that closes it."""
    m = re.search(r'^' + re.escape(head) + r'.*?^\}\n', (ROOT / rel).read_text(encoding='utf-8'), re.M | re.S)
    if not m:
        raise AssertionError(f'{head} is not in {rel}')
    return m.group(0)


@unittest.skipUnless(HAVE_CLANG, 'needs clang-cl on Windows (deps\\llvm, or Visual Studio\'s C++ Clang tools), or clang')
class JoinRefused(unittest.TestCase):
    def test_every_reason_is_said(self):
        parts = [function('runtime/net_relay.c', h) for h in ('static void reject_say(', 'static int reject_words(', 'int net_join_state(', 'int net_too_old(')]
        parts += [function('runtime/gpu_menu.c', h) for h in ('static void toast_for(', 'int menu_too_old(void)', 'static void private_play_notices(void)')]
        with tempfile.TemporaryDirectory(prefix='joinrefused ') as tmp:
            src = os.path.join(tmp, 'joinrefused.c')
            Path(src).write_text(SOURCE.replace('@@FUNCTIONS@@', '\n'.join(parts)), encoding='utf-8')
            exe = os.path.join(tmp, 'joinrefused.exe')
            if os.name == 'nt':
                cmd = [cc.CLANG, '/nologo', *cc.LINK_FLAGS, src, '/Fe' + exe, '/Fo' + tmp + os.sep, '/link', *cc.LINK_OPTIONS]
            else:
                cmd = ['clang', '-O1', '-w', src, '-o', exe]
            r = subprocess.run(cmd, capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            r = subprocess.run([exe], capture_output=True, text=True, timeout=30)
            self.assertEqual((r.returncode, r.stdout.strip()), (0, 'ok'), r.stdout)


if __name__ == '__main__':
    unittest.main()
