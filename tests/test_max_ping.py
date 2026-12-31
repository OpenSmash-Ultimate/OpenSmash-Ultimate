"""Max ping (runtime/net_maxping.h; 0.6.6): the ping accepted in the Quickplay search. The file's reading, the menu's
steps, when a search begins, goes on or ends, and the bytes at the end of a PING and a PONG are checked on the header
alone (clang-cl on Windows); where it is sent, read, shown and set is read as text."""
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

HAVE_CLANG = (os.path.exists(cc.CLANG) or shutil.which(cc.CLANG) is not None) if os.name == 'nt' else shutil.which('clang') is not None

SOURCE = r'''#include <stdio.h>
#include <string.h>
#include "net_maxping.h"
#define CHECK(x) do { if (!(x)) { printf("failed: %s (line %d)\n", #x, __LINE__); return 1; } } while (0)
int main(void) {
    CHECK(max_ping_parse("off") == 0 && max_ping_parse("") == 0 && max_ping_parse("banana") == 0 && max_ping_parse("-50") == 0 && max_ping_parse("0") == 0);
    CHECK(max_ping_parse("25") == 25 && max_ping_parse(" 50\n") == 50 && max_ping_parse("200") == 200);
    CHECK(max_ping_parse("60") == 50 && max_ping_parse("63") == 75 && max_ping_parse("999") == 200 && max_ping_parse("99999999999999999999") == 200);
    /* the menu: Off, 25 .. 200, round both ways */
    int v = 0;
    for (int i = 1; i <= 8; i++) { v = max_ping_next(v, 1); CHECK(v == i * 25); }
    CHECK(max_ping_next(200, 1) == 0 && max_ping_next(0, -1) == 200 && max_ping_next(75, -1) == 50);

    MaxPingSearch s = {0};
    CHECK(!max_ping_watch(&s, 0, 0, 1000) && s.id == 0);
    CHECK(max_ping_watch(&s, 1, 0, 2000) && s.on && s.id == 1 && s.began == 2000);
    CHECK(!max_ping_watch(&s, 1, 0, 9000) && s.began == 2000);
    /* the game asks again by itself: the same search, the same clock */
    CHECK(max_ping_watch(&s, 0, 0, 10000) && !s.on);
    CHECK(max_ping_watch(&s, 1, 0, 12000) && s.id == 1 && s.began == 2000);
    /* begun again much later: another one */
    CHECK(max_ping_watch(&s, 0, 0, 20000));
    CHECK(max_ping_watch(&s, 1, 0, 20000 + MAX_PING_AGAIN_MS) && s.id == 2 && s.began == 20000 + MAX_PING_AGAIN_MS);
    /* a match found ends it, though the gathering stays; after a match every search is another one */
    CHECK(max_ping_watch(&s, 1, 1, 60000) && !s.on);
    CHECK(!max_ping_watch(&s, 1, 1, 61000) && !max_ping_watch(&s, 0, 0, 62000));
    CHECK(max_ping_watch(&s, 1, 0, 63000) && s.id == 3 && s.began == 63000);
    /* never 0: that is "not searching" */
    s.on = 0; s.id = 255; s.played = 1;
    CHECK(max_ping_watch(&s, 1, 0, 70000) && s.id == 1);

    unsigned char t[MAX_PING_TAIL];
    max_ping_tail(t, 50, 3, 18);
    CHECK(!memcmp(t, "ML\1\0\x32\3\0\x12", 8));
    max_ping_tail(t, 200, 0, 400);   /* (not searching: no time) */
    CHECK(!memcmp(t, "ML\1\0\xC8\0\0\0", 8));
    max_ping_tail(t, 0, 255, 100000);
    CHECK(!memcmp(t, "ML\1\0\0\xFF\xFF\xFF", 8));

    int limit = -1, left = -1;
    unsigned char p[29 + 7] = {0};
    memcpy(p + 29, "ML\1\0\x32\0\xFC", 7);
    CHECK(max_ping_answer(p, 36, 17, &limit, &left) && limit == 50 && left == 252);
    CHECK(!max_ping_answer(p, 29, 17, &limit, &left));   /* a lobby of before */
    CHECK(!max_ping_answer(p + 29, 7, 17, &limit, &left));
    p[31] = 2;
    CHECK(!max_ping_answer(p, 36, 17, &limit, &left));   /* another version */

    /* the lobby's wish that this game searches again: 4 bytes before the tail, which is read as ever */
    unsigned char q[29 + 11] = {0};
    memcpy(q + 29, "MS\1\7ML\1\0\x32\0\xFC", 11);
    limit = left = -1;
    CHECK(max_ping_answer(q, 40, 17, &limit, &left) && limit == 50 && left == 252);
    CHECK(max_ping_again(q, 40, 17) == 7 && max_ping_again(q + 12, 28, 17) == 7 && !max_ping_again(q + 13, 27, 17));
    CHECK(!max_ping_again(q, 33, 17));   /* the wish alone, no tail after it */
    q[31] = 2;
    CHECK(!max_ping_again(q, 40, 17));
    memcpy(p + 29, "ML\1\0\x32\0\xFC", 7);
    CHECK(!max_ping_again(p, 36, 17));   /* no wish */
    puts("ok");
    return 0;
}
'''


def read(rel):
    return (ROOT / rel).read_text(encoding='utf-8-sig')


@unittest.skipUnless(HAVE_CLANG, 'needs clang-cl on Windows (deps\\llvm, or Visual Studio\'s C++ Clang tools), or clang')
class MaxPingHeader(unittest.TestCase):
    def test_rules(self):
        with tempfile.TemporaryDirectory(prefix='maxping ') as tmp:
            src = os.path.join(tmp, 'maxping.c')
            Path(src).write_text(SOURCE)
            if os.name == 'nt':
                exe = os.path.join(tmp, 'maxping.exe')
                cmd = [cc.CLANG, '/nologo', *cc.LINK_FLAGS, '/I', str(ROOT / 'runtime'), src, '/Fe' + exe, '/Fo' + tmp + os.sep,
                       '/link', *cc.LINK_OPTIONS]
            else:
                exe = os.path.join(tmp, 'maxping')
                cmd = ['clang', '-O1', '-w', '-I', str(ROOT / 'runtime'), src, '-o', exe]
            r = subprocess.run(cmd, capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            r = subprocess.run([exe], capture_output=True, text=True, timeout=30)
            self.assertEqual((r.returncode, r.stdout.strip()), (0, 'ok'), r.stdout)


class MaxPingWiring(unittest.TestCase):
    def test_messages(self):
        """The tail is the PING's last, after every field of before; said always; a search's start and end send one at once."""
        relay = read('runtime/net_relay.c')
        self.assertIn('u8 p[PING_EXT_SIZE + 8 + MAX_PING_TAIL];', relay)
        self.assertIn('max_ping_tail(p + PING_EXT_SIZE + 8, net_max_ping_setting(), id,', relay)
        self.assertIn('t - last_ping >= 1000 || InterlockedExchange(&mp_soon, 0)', relay)
        self.assertIn('max_ping_answer(buf, n, 17, &limit, &left)', relay)

    def test_search(self):
        """Read at every frame's end, with and without rollback; the Online step running is a match, not a search."""
        self.assertIn('online_search_frame();', read('runtime/hle_fight_test.c'))
        step = read('runtime/hle_online_delay.c')
        self.assertIn('int in = penalty_session_state() == 2, match = step_seen_ms && t - step_seen_ms < 2000;', step)
        self.assertIn('    if (!in) search_met = 0;\n    else if (match) search_met = 1;\n    net_search_now(in, match);', step)
        self.assertEqual(step.count('step_seen_ms = GetTickCount64();'), 1)

    def test_again(self):
        """The lobby's wish: once per number, and only a player alone with nothing under way searches again, by the game's own clock."""
        relay, step = read('runtime/net_relay.c'), read('runtime/hle_online_delay.c')
        self.assertIn('if (wish && wish != wish_was) {', relay)
        self.assertIn('(LONG64)last_pong + MAX_PING_WISH_MS', relay)
        self.assertIn('if (who && !(who & (who - 1)) && !ld64(m + 0x30) && !ld64(m + 0x60) && !ld32(m + 0x70)) {', step)
        self.assertLess(step.index('st64(m + 0x26a48, 1);'), step.index('    f_7101686850_orig(c);'))
        self.assertIn('HLE_WRAP(7101686850) {\n    if (net_search_again(0)) {', step)   # (called directly by the game: a run-time hook sees that on Windows only)

    def test_shown(self):
        """The line only while the server holds a limit, in both renderers' entry points."""
        ovl = read('runtime/gpu_overlay.c')
        self.assertIn('if (net_max_ping_now(&limit, &left))', ovl)
        self.assertEqual(ovl.count('if (srch) search_draw((float)w);'), 2)

    def test_setting(self):
        """One file, one list, one default: the game's menu and both launchers."""
        header, defaults, catalog = read('runtime/net_maxping.h'), read('OpenSmash.Launcher/SettingDefaults.cs'), read('OpenSmash.Launcher/SettingCatalog.cs')
        step, top = (int(re.search(r'#define MAX_PING_%s (\d+)' % n, header).group(1)) for n in ('STEP', 'TOP'))
        self.assertIn(f'MaxPingStep = {step}, MaxPingTop = {top};', defaults)
        self.assertIn('("online_max_ping.txt", "", "", "off")', defaults)
        self.assertRegex(catalog, r'new\(\) \{ Key = "max_ping", Tab = "Online",')
        menu = read('runtime/gpu_menu.c')
        self.assertIn('settings_line_write(config_path(CONFIG_ONLINE_MAX_PING), most ? v : "off");', menu)
        label = re.search(r'Key = "max_ping"[^\n]*GameLabel = "([^"]+)"', catalog).group(1)
        self.assertIn(f'add(R_NET_MAX_PING, K_CHOICE, W_NOW, "{label}",', menu)
        for rel in ('OpenSmash.Launcher/LauncherForm.cs', 'OpenSmash.Avalonia/Visuals/SettingsDefinitions.cs'):
            text = read(rel)
            self.assertIn('"online_max_ping.txt"), _iniValues.GetValueOrDefault("max_ping"', text, rel)
            self.assertIn('SettingDefaults.MaxPing(', text, rel)


if __name__ == '__main__':
    unittest.main()
