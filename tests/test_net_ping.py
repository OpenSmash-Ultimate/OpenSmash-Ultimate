"""The ping overlay (runtime/net_ping.h; drawn by runtime/gpu_overlay.c, measured by runtime/hle_rb_core.c): the ping
shown is the median of the last 5 windows of round trips (each window's least), "--" once nothing has come for 3 s;
the colours, bars and text; where a 2-player fight's item goes; the switch (SSBU_NET_PING, display.ini net_ping) and
the launchers' row for it. The header is built alone with clang (clang-cl on Windows); the rest is read as text."""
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

if os.name == 'nt':
    HAVE_CLANG = os.path.exists(cc.CLANG) or shutil.which(cc.CLANG) is not None
else:
    HAVE_CLANG = shutil.which('clang') is not None

SOURCE = r'''#include <stdio.h>
#include <string.h>
#include "net_ping.h"
#define CHECK(x) do { if (!(x)) { printf("failed: %s (line %d)\n", #x, __LINE__); return 1; } } while (0)
int main(void) {
    NetPingHist h; char t[16];
    net_ping_reset(&h);
    CHECK(net_ping_shown(&h, 1000) == -1);
    /* the first round trip is shown at once */
    net_ping_sample(&h, 1000, 48.4);
    CHECK(net_ping_shown(&h, 1000) == 48);
    /* then each 250 ms window's least: 60 samples a second, late by up to a frame */
    double now = 1000;
    for (int i = 0; i < 60; i++) { now += 1000.0 / 60; net_ping_sample(&h, now, 50 + (i * 7) % 17); }
    CHECK(h.n == 4 || h.n == 5);
    CHECK(net_ping_shown(&h, now) >= 50 && net_ping_shown(&h, now) <= 52);
    /* one late packet is no spike: a window of 400 ms among 50s */
    net_ping_reset(&h);
    net_ping_sample(&h, 10, 50);
    double ws[] = {50, 400, 51, 50, 52, 50};
    now = 10;
    for (int k = 0; k < 6; k++) { now += 300; net_ping_sample(&h, now, ws[k]); }
    CHECK(net_ping_shown(&h, now) == 50 || net_ping_shown(&h, now) == 51);
    /* the median of the last 5 windows, not of all */
    net_ping_reset(&h);
    net_ping_sample(&h, 1, 200);
    now = 1;
    for (int k = 0; k < 10; k++) { now += 260; net_ping_sample(&h, now, 30); }
    CHECK(net_ping_shown(&h, now) == 30);
    /* nothing for 3 s: not known */
    CHECK(net_ping_shown(&h, now + 2999) == 30);
    CHECK(net_ping_shown(&h, now + 3001) == -1);
    /* nonsense is not a round trip */
    net_ping_reset(&h);
    net_ping_sample(&h, 5, 0); net_ping_sample(&h, 5, -3); net_ping_sample(&h, 5, 6000);
    CHECK(h.n == 0 && net_ping_shown(&h, 5) == -1);
    /* SSBU Arena's colours and bars */
    CHECK(net_ping_level(0) == 0 && net_ping_level(30) == 0 && net_ping_level(31) == 1 && net_ping_level(60) == 1);
    CHECK(net_ping_level(61) == 2 && net_ping_level(-1) == 2);
    CHECK(net_ping_bars(20) == 4 && net_ping_bars(21) == 3 && net_ping_bars(40) == 3 && net_ping_bars(65) == 2);
    CHECK(net_ping_bars(66) == 1 && net_ping_bars(-1) == 0);
    net_ping_text(t, sizeof t, 48); CHECK(!strcmp(t, "48"));
    /* the numbers shown are each one's own part: through the server the ping to it and what is left of the way, else half each */
    CHECK(net_ping_own(80, 30) == 30 && net_ping_own(80, 0) == 0 && net_ping_own(80, -1) == 40 && net_ping_own(81, -1) == 41);
    CHECK(net_ping_own(-1, 30) == 30 && net_ping_own(-1, -1) == -1 && net_ping_own(0, -1) == 0);
    CHECK(net_ping_theirs(80, 30) == 50 && net_ping_theirs(80, -1) == 40 && net_ping_theirs(81, -1) == 40 && net_ping_theirs(-1, 30) == -1);
    CHECK(net_ping_theirs(20, 25) == 0 && net_ping_theirs(-1, -1) == -1);
    for (int trip = 0; trip < 300; trip++) CHECK(net_ping_own(trip, -1) + net_ping_theirs(trip, -1) == trip);
    net_ping_text(t, sizeof t, 5000); CHECK(!strcmp(t, "999"));
    net_ping_text(t, sizeof t, -1); CHECK(!strcmp(t, "--"));
    net_ping_delay_text(t, sizeof t, 2, NET_DELAY_AUTO); CHECK(!strcmp(t, "2f auto"));
    net_ping_delay_text(t, sizeof t, 3, NET_DELAY_FIXED); CHECK(!strcmp(t, "3f fixed"));
    net_ping_delay_text(t, sizeof t, 4, NET_DELAY_UNKNOWN); CHECK(!strcmp(t, "4f"));
    net_ping_delay_text(t, sizeof t, -1, NET_DELAY_AUTO); CHECK(!t[0]);
    /* where it goes: 1920 x 1080, and a 21:9 picture whose HUD stays in the middle 16:9 */
    float r, b;
    net_ping_anchor(1920, 1080, 0, &r, &b); CHECK(r > 466 && r < 467 && b > 1056 && b < 1057);
    net_ping_anchor(1920, 1080, 1, &r, &b); CHECK(r > 1205 && r < 1206);
    net_ping_anchor(2560, 1080, 1, &r, &b); CHECK(r > 320 + 1205 && r < 320 + 1206);
    /* two players' places on this screen by the game's own numbers; anything but a 0 and a 1: player 1 left */
    int at[2];
    unsigned one[2] = {0, 1}, two[2] = {1, 0}, unset[2] = {0xffffffffu, 0xffffffffu}, same[2] = {0, 0}, both[2] = {1, 1}, far_[2] = {2, 3}, wrap[2] = {2, 0xffffffffu};
    net_ping_places(one, at); CHECK(at[0] == 0 && at[1] == 1);
    net_ping_places(two, at); CHECK(at[0] == 1 && at[1] == 0);
    const unsigned *odd[5] = {unset, same, both, far_, wrap};
    for (int i = 0; i < 5; i++) { net_ping_places(odd[i], at); CHECK(at[0] == 0 && at[1] == 1); }
    CHECK(net_ping_dot(1080) == 2 && net_ping_size(1080) == 26);
    CHECK(net_ping_width(1080, 2, 0) == 4 * 2 + 3 * 1 + 4 + 2 * 13);
    CHECK(net_ping_width(1080, 2, 7) == 4 * 2 + 3 * 1 + 4 + 2 * 13 + 6 + 7 * 13);
    puts("ok");
    return 0;
}
'''


def read(rel):
    return (ROOT / rel).read_text(encoding='utf-8-sig')


@unittest.skipUnless(HAVE_CLANG, 'needs clang-cl on Windows (deps\\llvm, or Visual Studio\'s C++ Clang tools), or clang')
class NetPingHeader(unittest.TestCase):
    def test_rules(self):
        with tempfile.TemporaryDirectory(prefix='netping ') as tmp:
            src = os.path.join(tmp, 'netping.c')
            Path(src).write_text(SOURCE)
            if os.name == 'nt':
                exe = os.path.join(tmp, 'netping.exe')
                cmd = [cc.CLANG, '/nologo', *cc.LINK_FLAGS, '/I', str(ROOT / 'runtime'), src, '/Fe' + exe, '/Fo' + tmp + os.sep,
                       '/link', *cc.LINK_OPTIONS]
            else:
                exe = os.path.join(tmp, 'netping')
                cmd = ['clang', '-O1', '-w', '-I', str(ROOT / 'runtime'), src, '-o', exe]
            r = subprocess.run(cmd, capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            r = subprocess.run([exe], capture_output=True, text=True, timeout=30)
            self.assertEqual((r.returncode, r.stdout.strip()), (0, 'ok'), r.stdout)


class NetPingWiring(unittest.TestCase):
    def test_switch(self):
        """SSBU_NET_PING wins over display.ini's net_ping; on unless either says 0; the default display.ini has it."""
        display = read('runtime/gpu_display.c')
        self.assertIn('getenv("SSBU_NET_PING")', display)
        self.assertRegex(display, r'"net_ping = 1\\n"')
        self.assertIn('!_stricmp(key, "net_ping")', display)
        self.assertIn('int display_net_ping(void);', read('runtime/display.h'))

    def test_overlay_off_asks_nothing(self):
        """Off: neither the fight's ping nor the room's badge is asked for or drawn."""
        ovl = read('runtime/gpu_overlay.c')
        for fn in ('static int fight_ping_wanted(void) {', 'static int badge_wanted(void) {'):
            body = ovl[ovl.index(fn):]
            body = body[:body.index('\n}\n')]
            first = [l.strip() for l in body.split('\n')[1:] if l.strip() and not l.strip().startswith('static u64')][0]
            self.assertTrue(first.startswith('if (!display_net_ping()) return 0;'), (fn, first))
        # both renderers' entry points draw it (Direct3D 11's overlay_present, Vulkan's overlay_quads)
        self.assertEqual(ovl.count('if (fping) fight_ping((float)w, (float)h);'), 2)
        self.assertEqual(ovl.count('fping = !menu && fight_ping_wanted()'), 2)

    def test_one_place_in_a_match(self):
        """From a rollback match's set-up to some seconds after its end the room's list stays away; the icon has room for 3 digits."""
        ovl, core = read('runtime/gpu_overlay.c'), read('runtime/hle_rb_core.c')
        self.assertLess(ovl.index('if (ping_match(t) && ping_steady()) return 0;'), ovl.index('return badge_n > 0 && !game_fight_on();'))
        self.assertIn('#define NET_PING_DIGITS 3 ', read('runtime/net_ping.h'))
        self.assertIn('net_ping_width(h, ping_steady() ? NET_PING_DIGITS : fp.tlen[i], mine ? 0 : fp.dlen)', ovl)
        self.assertIn('int rb_net_match_on(void) { return 0; }', core)   # (no rollback: none)
        self.assertRegex(core, r'net_armed = c->x\[30\] == MATCH_SETUP_CALLER; net_armed_at = S\.fights;')

    def test_measured_and_shown_only(self):
        """The rollback side feeds the overlay and its view, and the HELLO says how the delay was chosen."""
        core = read('runtime/hle_rb_core.c')
        self.assertEqual(core.count('net_ping_sample(&ping_hist[p], now_ms(), rtt);'), 2)
        self.assertIn('int rb_net_ping_view(NetPingView *v) { memset(v, 0, sizeof *v); return 0; }', core)   # (no rollback: none)
        self.assertIn('h.delay_how = net_delay_how;', core)
        self.assertIn('net_delay_how = h.delay_how;', core)
        net = read('runtime/hle_rb_net.c')
        self.assertIn('b[7] = (uint8_t)(h->delay_how == 1 || h->delay_how == 2 ? h->delay_how : 0);', net)

    def test_own_part_shown(self):
        """Each player's place has that player's own part of the way, and its colours go by it; the delay and the log keep the whole round trip."""
        ovl, core, relay = read('runtime/gpu_overlay.c'), read('runtime/hle_rb_core.c'), read('runtime/net_relay.c')
        self.assertIn('net_ping_text(fp.t[i], sizeof fp.t[i], v.part[i]);', ovl)
        self.assertIn('fp.ms[i] = v.part[i];', ovl)   # (level and bars)
        self.assertIn('net_ping_places(order, v->place);', core)   # (by the game's own order on this screen: Quickplay has this game's player on the left)
        self.assertIn('net_ping_anchor(w, h, fp.place[i], &right, &bottom);', ovl)
        self.assertIn('int server = net_rb_straight_now() ? -1 : net_server_ping();', core)
        self.assertIn('v->part[local] = net_ping_own(longest, server);', core)
        self.assertIn('v->part[p] = v->ms[p] == -2 ? -2 : net_ping_theirs(v->ms[p], server);', core)
        self.assertNotIn('part[', read('runtime/hle_rb_net.c'))
        self.assertIn('o->rtt_ms = direct ? net_ping_theirs((int)q->rtt, -1) : -1;', relay)
        self.assertIn('badge_own = badge_n ? net_server_ping() : -1;', ovl)
        self.assertIn('peers[i].name, peer_state(&peers[i], t, st, 1));', relay)

    def test_launchers(self):
        """The Online page of both launchers has the row; it writes display.ini's net_ping, default 1 as the game's."""
        self.assertIn('("display.ini", "", "net_ping", "1")', read('OpenSmash.Launcher/SettingDefaults.cs'))
        catalog = read('OpenSmash.Launcher/SettingCatalog.cs')   # (both launchers' rows: tests/test_setting_catalog.py)
        self.assertRegex(catalog, r'new\(\) \{ Key = "net_ping", Tab = "Online",')
        self.assertNotRegex(catalog, r'Key = "net_ping",[^\n]*In = ')   # (in both launchers)
        for rel in ('OpenSmash.Launcher/LauncherForm.cs', 'OpenSmash.Avalonia/Visuals/SettingsDefinitions.cs'):
            text = read(rel)
            self.assertIn('Rows("Online")', text, rel)
            lists = re.findall(r'foreach \(string key in new\[\] \{([^}]*)\}\)', text)
            display_lists = [l for l in lists if '"overlay"' in l]
            self.assertEqual(len(display_lists), 2, rel)   # (read and written with display.ini's other keys)
            for l in display_lists:
                self.assertIn('"net_ping"', l, rel)

if __name__ == '__main__':
    unittest.main()
