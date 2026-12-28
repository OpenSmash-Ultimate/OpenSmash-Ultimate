"""The settings menu (runtime/gpu_menu.c): its pages as tabs switched with L / R, every row reachable with a
pad (Restart game and Quit game under each page's rows), the text grid the game's software keyboard is
typed on (the one the menu's own names use: pad and keyboard), and its Lobby page: the online lobby's room browser and
matchmaking in netplay version 3, and Online > Netplay version (online_protocol.txt), through
tools/dev/lobbymenutest.c (the menu and the game's netplay client with no game around them, driven
line by line), against fake lobbies that answer by hand and the real one (the lobby server: tests/netproto.py) on
127.0.0.1. Checks what the page shows (the rooms, with why one can't be joined; matchmaking's states;
version 2's "needs netplay version 3"), what its keys do and send, which version the game asks for,
and that the other pages keep their rows. Made-up data only, loopback only; waits are for conditions.

Built as tests/test_net_client_v3.py builds netv3test.c, with runtime/net_relay.c and
runtime/hle_settings.c beside it; off Windows with a stand-in d3d11.h (gpu_overlay.h names three of
its types). Skipped where that test is."""
from pathlib import Path
import os
import re
import queue
import shutil
import socket
import struct
import subprocess
import sys
import tempfile
import threading
import time
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
sys.path.insert(0, str(ROOT / 'tests'))
import cc  # noqa: E402
import netproto as R  # noqa: E402
from netproto import BUILD, HAVE_LOBBY, NO_LOBBY, OTHER_BUILD, mods, need_lobby, until  # noqa: E402
from test_net_client_v3 import FAKE_COOKIE, FAKE_IP, HAVE_CLANG, SIM, FakeLobby, Server, V2OnlyLobby, V3Player, free_udp_port  # noqa: E402

D3D11_STAND_IN = ('typedef struct ID3D11Device ID3D11Device;\ntypedef struct ID3D11DeviceContext ID3D11DeviceContext;\n'
                  'typedef struct ID3D11RenderTargetView ID3D11RenderTargetView;\n')
LOBBY_PAGE = 5   # (the Lobby page's number in the menu, less one)
PAGES = 9        # (Display, Controllers, Online, Game, Audio, Lobby, Mods, Experimental, Theme)
NO_ANSWER = 'no answer from the lobby (A: ask again)'


def build(folder, yuzu=False):
    src = ['tools/dev/lobbymenutest.c', 'runtime/net_relay.c', 'runtime/net_region.c', 'runtime/hle_settings.c']
    if yuzu:
        src += ['runtime/net_yuzu.c', 'runtime/net_yuzu_wire.c']
    if os.name == 'nt':   # (as tests/test_net_client_v3.py builds netv3test.c)
        exe = os.path.join(folder, 'lobbymenutest.exe')
        cmd = [cc.CLANG, '/nologo', '/O1', *cc.LINK_FLAGS, *cc.CFLAGS, *src, '/Fe' + exe, '/Fo' + folder + os.sep, '/link', *cc.LINK_OPTIONS]
    else:
        exe = os.path.join(folder, 'lobbymenutest')
        Path(folder, 'd3d11.h').write_text(D3D11_STAND_IN)
        layer = ['runtime/linux/win32.c']
        layer += ['runtime/macos/memory.c', 'runtime/macos/platform.c'] if sys.platform == 'darwin' else ['-lpthread', '-lm']
        cmd = ['clang', '-O1', '-w', '-I', folder, '-I', 'runtime/macos/include', '-I', 'runtime/linux/include', '-I', 'runtime', *src, *layer,
               '-o', exe]
    r = subprocess.run(cmd, cwd=ROOT, capture_output=True, text=True)
    if r.returncode:
        raise AssertionError('lobbymenutest.c did not build:\n' + r.stdout + r.stderr)
    return exe


class Menu:
    """One game's settings menu and netplay client (a lobbymenutest), in a folder of its own for the
    settings files, configured as the launchers configure the game: a command in, its answer out."""
    def __init__(self, exe, top, relay=None, protocol=None, room='menu', name='Alpha', args=(), files=None, **more):
        env = {k: v for k, v in os.environ.items() if not k.upper().startswith('SSBU_') and k.upper() != 'LOBBYMENUTEST_BUILD'}
        env.update(SSBU_NET_UPNP='0', SSBU_UI_LANGUAGE='en', LOBBYMENUTEST_BUILD=BUILD)
        for k, v in (('SSBU_NET_RELAY', relay), ('SSBU_NET_PROTOCOL', protocol), ('SSBU_NET_ROOM', room), ('SSBU_NET_NAME', name)):
            if v is not None:
                env[k] = str(v)
        env.update({k: str(v) for k, v in more.items()})
        self.dir = Path(tempfile.mkdtemp(prefix='menu ', dir=top))
        for f, text in (files or {}).items():
            (self.dir / f).parent.mkdir(parents=True, exist_ok=True)   # (config/server_region.txt)
            (self.dir / f).write_text(text, encoding='utf-8')
        self.name = name
        self.p = subprocess.Popen([exe, *args], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding="utf-8", env=env,
                                  cwd=self.dir)
        self.answers, self.log = queue.Queue(), []
        for stream, keep in ((self.p.stdout, self.answers.put), (self.p.stderr, self.log.append)):
            threading.Thread(target=lambda s=stream, k=keep: [k(line) for line in s], daemon=True).start()

    def answer(self, wait=15.0):
        try:
            return self.answers.get(timeout=wait).rstrip('\n')
        except queue.Empty:
            raise AssertionError(f'{self.name}: no answer; its log:\n' + ''.join(self.log)) from None

    def ask(self, line, wait=15.0):
        self.p.stdin.write(line + '\n')
        self.p.stdin.flush()
        return self.answer(wait)

    def ok(self, line):
        got = self.ask(line)
        assert got == 'ok', (line, got)

    def key(self, name, n=1):
        self.ok(f'key {name} {n}')

    def type(self, text):
        self.ok(f'type {text}')

    def pad(self, buttons, n=1):
        """Pad 1's buttons (A B X Y L R PLUS UP DOWN LEFT RIGHT, joined by +) pressed and let go, n times."""
        self.ok(f'pad {buttons} {n}')

    def cursor(self):
        """(page, the cursor's row, on Restart game (1) / Quit game (2) or 0)."""
        _, page, sel, _ = self.page()
        return page, sel, self.foot

    def osk(self, initial='', title='', guide='', least=0, most=20):
        """The game asks for text (its software keyboard, as hle_applet.c asks), on a thread of its own."""
        self.ok(f'osk {least} {most} {initial}|{title}|{guide}')

    def osk_state(self):
        """(open, the grid's row, its column, the text)."""
        head, text = self.ask('oskstate').split('|', 1)
        return (*map(int, head.split()[1:]), text)

    def osk_result(self, wait=3.0):
        """(1 typed / 0 cancelled, the text), or None while the game still waits."""
        got = self.ask(f'oskresult {wait}', wait + 10)
        if got == 'oskresult pending':
            return None
        ok, text = got[len('oskresult '):].split('|', 1)
        return int(ok), text

    def picks(self, most=3, n=4, cycle=True):
        """The game asks for its page of switches (as hle_applet.c's web pages ask), on a thread of its own."""
        self.ok(f'picks {most} {n} {int(cycle)}')

    def picks_result(self, wait=3.0):
        """(1 Play / 0 backed out, the overhaul's place, '0'/'1' a switch), or None while the game still waits."""
        got = self.ask(f'picksresult {wait}', wait + 10)
        if got == 'picksresult pending':
            return None
        ok, at, ons = got.split()[1:]
        return int(ok), int(at), ons

    def frames(self, secs):
        self.ok(f'frame {secs}')

    def page(self):
        """(open, page, the cursor's row, [rows]): each row a dict of id, kind, label, value, note, help."""
        head = self.ask('rows').split()
        is_open, page, sel, n, self.foot = map(int, head[1:6])
        out = []
        for _ in range(n):
            ids, label, value, note, helptext = self.answer().split('|')
            rid, kind = map(int, ids.split()[1:3])
            gaps = float(ids.split()[3])
            out.append(dict(id=rid, kind=kind, gaps=gaps, label=label, value=value, note=note, help=helptext))
        return is_open, page, sel, out

    def rows(self):
        return self.page()[3]

    def row(self, label):
        """The row of that label (None: none)."""
        return next((r for r in self.rows() if r['label'] == label), None)

    def labels(self):
        return [r['label'] for r in self.rows()]

    def at(self):
        """The row under the cursor."""
        _, _, sel, rows = self.page()
        return rows[sel]

    def value_until(self, label, cond, wait=5.0):
        """Waits until the value of that row passes cond: the value (asserting it came)."""
        got = []
        ok = until(lambda: got.append((self.row(label) or {}).get('value')) or cond(got[-1]), wait)
        assert ok, f'{self.name}: {label} is {got[-1]!r}; its log:\n' + ''.join(self.log)
        return got[-1]

    def draw(self):
        n = int(self.ask('draw').split()[1])
        return [self.answer() for _ in range(n)]

    def toast(self):
        return self.ask('toast')[len('toast '):]

    def toast_when(self, text, wait=5.0):
        """The message, waiting up to `wait` s for that one: match_follow says it on a later frame than the row's value
        when the lobby's answer comes between the two, and "toast" runs no frame, so frames go on here."""
        got = [self.toast()]
        until(lambda: got[-1] == text or self.frames(0.02) or got.append(self.toast()), wait)
        return got[-1]

    def net(self, wait=5):
        """(version asked for, version spoken (0: not joined), joined to a lobby)."""
        return tuple(map(int, self.ask(f'net {wait}', wait + 10).split()[1:]))

    def file(self, name):
        p = self.dir / name
        return p.read_text().strip() if p.exists() else None

    def open_lobby(self):
        self.key('ESC')
        self.type('6')

    def go_to(self, label):
        """Moves the cursor to that row (down)."""
        for _ in range(40):
            if self.at()['label'] == label:
                return
            self.key('DOWN')
        raise AssertionError(f'{self.name}: no row {label}')

    def close(self):
        if self.p.poll() is None:
            try:
                self.p.stdin.write('quit\n')
                self.p.stdin.flush()
                self.p.wait(10)
            except (OSError, subprocess.TimeoutExpired):
                self.p.kill()
                self.p.wait(10)
        for f in (self.p.stdin, self.p.stdout, self.p.stderr):
            try:
                f.close()
            except OSError:
                pass


class AnsweringLobby:
    """A fake lobby that answers a JOIN with WELCOME (these flags, in the JOIN's version) and each PING
    with PONG (these counts) on a thread of its own, and keeps every other packet for the test, which
    answers it by hand."""
    def __init__(self, flags=31, players=4, rooms=2, searching=3, code_players=9, refuses=None):
        self.refuses = refuses   # ((reason, words): every JOIN gets this REJECT)
        self.s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.s.bind(('127.0.0.1', 0))
        self.s.settimeout(0.05)
        self.address = f'127.0.0.1:{self.s.getsockname()[1]}'
        self.flags, self.counts = flags, (players, rooms, searching, code_players)
        self.got, self.at, self.version, self.stop = queue.Queue(), None, None, False
        self.thread = threading.Thread(target=self.run, daemon=True)
        self.thread.start()

    def run(self):
        while not self.stop:
            try:
                p, at = self.s.recvfrom(65536)
            except (socket.timeout, ConnectionResetError):
                continue
            except OSError:
                return
            if len(p) < 4 or p[:2] != b'SN':
                continue
            if p[3] == R.JOIN:
                self.at, self.version = at, p[2]
                if self.refuses:
                    self.s.sendto(b'SN' + bytes((p[2], R.REJECT)) + p[4:12] + bytes((self.refuses[0],)) + self.refuses[1].ljust(64, b'\0'), at)
                    continue
                self.s.sendto(b'SN' + bytes((p[2], R.WELCOME)) + p[4:12] + struct.pack('>IQB', FAKE_IP, FAKE_COOKIE,
                              self.flags if p[2] == R.V3 else 3) + b'\0', at)
            elif p[3] == R.PING:
                players, rooms, searching, code_players = self.counts
                self.s.sendto(b'SN' + bytes((p[2], R.PONG)) + p[12:20] + struct.pack('>HHB', players, rooms, 1) +
                              (struct.pack('>HH', searching, code_players) if p[2] == R.V3 else b''), at)
            else:
                self.got.put(p)

    def next(self, kind, wait=3.0):
        """The body (after the header) of the next packet of that kind (the others before it passed over)."""
        try:
            while True:
                p = self.got.get(timeout=wait)
                if p[3] == kind:
                    return p[4:]
        except queue.Empty:
            raise AssertionError(f'no packet of kind {kind} came') from None

    def kinds(self, wait=0.6):
        out = []
        try:
            while True:
                out.append(self.got.get(timeout=wait)[3])
        except queue.Empty:
            return out

    def send(self, kind, body):
        self.s.sendto(b'SN' + bytes((R.V3, kind)) + body, self.at)

    def rooms(self, seq, *rooms):
        """Answers a ROOMS (seq: its body's last 4 bytes) with these ROOM_INFOs, then ROOMS_END."""
        for r in rooms:
            self.send(R.ROOM_INFO, seq + r)
        self.send(R.ROOMS_END, seq + bytes((len(rooms),)))

    def close(self):
        self.stop = True
        self.thread.join(2)
        self.s.close()


def room(host, name, players=2, most=4, flags=1 | 8, build=BUILD, sim=SIM, mod_set=b'\0'):
    """A ROOM_INFO's body after its seq (flags 1 open, 2 yours, 4 mods known, 8 of your key)."""
    return (struct.pack('>IBBB', host, players, most, flags) + name.encode().ljust(32, b'\0') + build.encode().ljust(40, b'\0') +
            struct.pack('>I', sim) + mod_set)


def match_sent(lobby, op, other_than=None):
    """The search id of the next MATCH of that op (1 a search, 0 a cancel), passing over the ones before
    it (a search is sent again every 2 s) and, for a search, the ones of the search other_than."""
    while True:
        body = lobby.next(R.MATCH)
        if body[8] == op and body[9:13] != other_than:
            return body[9:13]


def match_state(sid, state, role=0, flags=0, peer=0, name=b'', searching=1, players=4, waited=0):
    """A MATCH_STATE's body (states 0 idle, 1 searching, 2 matched, 3 timeout, 4 left, 5 together, 6 expired)."""
    return sid + struct.pack('>BBBI', state, role, flags, peer) + name.ljust(32, b'\0') + struct.pack('>HHH', searching, players, waited)


@unittest.skipUnless(HAVE_CLANG, 'needs clang on x86-64 Linux or an Apple silicon Mac, or clang-cl on Windows (deps\\llvm, or Visual Studio\'s C++ Clang tools)')
class MenuTest(unittest.TestCase):
    exe = None

    @classmethod
    def setUpClass(cls):
        if MenuTest.exe is None:   # (built once for every class here)
            MenuTest.folder = tempfile.mkdtemp(prefix='lobbymenutest ')
            MenuTest.exe = build(MenuTest.folder)

    def setUp(self):
        self.menus, self.fakes = [], []

    def tearDown(self):
        for m in self.menus:
            m.close()
        for f in self.fakes:
            f.close()

    def menu(self, relay=None, **kw):
        m = Menu(self.exe, self.folder, relay, **kw)
        self.menus.append(m)
        return m

    def lobby(self, **kw):
        f = AnsweringLobby(**kw)
        self.fakes.append(f)
        return f

    def v3(self, **kw):
        """A menu joined to a fake lobby of version 3, on the Lobby page: (menu, lobby)."""
        lobby = self.lobby(**kw)
        m = self.menu(lobby.address, protocol=3)
        self.assertEqual(m.net(), (3, 3, 1))
        m.open_lobby()
        return m, lobby


def tearDownModule():
    if MenuTest.exe is not None:
        shutil.rmtree(MenuTest.folder, ignore_errors=True)


class TooOld(MenuTest):
    """The lobby or the host refuses this game for its version: said in the player's language, with the server's own words
    below, once per try."""
    SAYS = 'Your OpenSmash is too old to play online. Close the game and update it in the launcher./'

    def refused(self, reason, words, **kw):
        lobby = self.lobby(refuses=(reason, words))
        m = self.menu(lobby.address, protocol=3, **kw)
        m.ask('net 0.1')
        return m

    def test_said_at_each_try(self):
        m = self.refused(8, b'update OpenSmash (the launcher) to play online')
        self.assertTrue(until(lambda: m.ask('old') == 'old 1', 5))
        self.assertEqual(m.toast(), self.SAYS + 'update OpenSmash (the launcher) to play online')
        m.frames(0.5)
        self.assertEqual(m.toast(), '')   # (nothing by itself)
        self.assertEqual(m.ask('old'), 'old 1')   # (the next try)
        self.assertTrue(m.toast().startswith(self.SAYS))
        m.open_lobby()   # (the Lobby page: why, instead of "connecting..." for ever, and no row that needs the lobby)
        said = [r for r in m.rows() if r['value'] == 'update your OpenSmash']
        self.assertEqual([r['help'] + '/' for r in said], [self.SAYS])
        self.assertIsNone(m.row('Find a match'))
        self.assertIsNone(m.row('Rooms'))

    def test_other_refusals(self):
        m = self.refused(1, b'the lobby is full')
        self.assertFalse(until(lambda: m.ask('old') == 'old 1', 1))
        self.assertEqual(m.toast(), '')

    def test_not_signed_in_is_not_too_old(self):
        m = self.refused(7, b'sign in to OpenSmash (the launcher) to play online')   # (rb_oslobby: 7 the account, 8 the version)
        self.assertTrue(until(lambda: m.ask('refused') == 'refused 1', 5))
        self.assertEqual(m.toast(), 'Sign in to OpenSmash in the launcher to play online.')   # (instead of 2124-0300)
        self.assertEqual(m.ask('old'), 'old 0')
        self.assertEqual(m.toast(), '')
        for language, words, says in (('de', b'sign in to OpenSmash (the launcher) to play online', 'Melde dich im Launcher bei OpenSmash an, um online zu spielen.'),
                                      ('en', b'this account is closed', 'Sign in to OpenSmash in the launcher to play online./this account is closed')):
            m = self.refused(7, words, SSBU_UI_LANGUAGE=language)
            self.assertTrue(until(lambda: m.ask('refused') == 'refused 1', 5))
            self.assertEqual(m.toast(), says)

    def test_after_the_fight(self):
        """The launcher's Join, the host back with a newer version while a fight goes on here: said after it."""
        lobby = self.lobby(refuses=(6, b"update OpenSmash to play online: the host's is newer"))
        m = self.menu(None, SSBU_PRIVATE_PLAY=lobby.address)
        m.ok('fight 1')
        for _ in range(10):
            m.ok('present')
            self.assertEqual(m.toast(), '')
            time.sleep(0.15)
        self.assertEqual(m.ask('old'), 'old 1')   # (it was refused by then)
        m.toast()
        m.ok('fight 0')
        said = []
        self.assertTrue(until(lambda: m.ok('present') or said.append(m.toast()) or said[-1], 5), said)
        self.assertTrue(said[-1].startswith(self.SAYS), said)

    def test_in_german(self):
        m = self.refused(8, b'update OpenSmash (the launcher) to play online', SSBU_UI_LANGUAGE='de')
        self.assertTrue(until(lambda: m.ask('old') == 'old 1', 5))
        self.assertTrue(m.toast().startswith('Dein OpenSmash ist zu alt, um online zu spielen.'))

    def test_a_friend_s_room(self):
        """The launcher's Join: once, not every 30 seconds, and not as a refusal of the host's."""
        lobby = self.lobby(refuses=(6, b"update OpenSmash to play online: the host's is newer"))
        m = self.menu(None, SSBU_PRIVATE_PLAY=lobby.address)
        said = []
        self.assertTrue(until(lambda: m.ok('present') or said.append(m.toast()) or said[-1], 5), said)
        self.assertEqual(said[-1], self.SAYS + "update OpenSmash to play online: the host's is newer")
        for _ in range(8):
            time.sleep(0.15)
            m.ok('present')
        self.assertEqual(m.toast(), '')


class Pages(MenuTest):
    """The pages, their keys, and the other pages' rows as before."""
    def test_page_keys(self):
        m = self.menu()   # (offline)
        m.key('ESC')
        self.assertEqual(m.page()[:2], (1, 0))
        m.type('6')
        self.assertEqual(m.page()[1], LOBBY_PAGE)
        m.key('TAB')
        self.assertEqual(m.page()[1], LOBBY_PAGE + 1)   # (after the Lobby: Mods)
        m.key('TAB')
        self.assertEqual(m.page()[1], LOBBY_PAGE + 2)   # (then Experimental)
        m.key('TAB')
        self.assertEqual(m.page()[1], LOBBY_PAGE + 3)   # (then Theme)
        m.key('TAB')
        self.assertEqual(m.page()[1], 0)   # (then Display again)
        m.key('SHTAB', 4)
        self.assertEqual(m.page()[1], LOBBY_PAGE)
        m.type('4')
        self.assertEqual(m.page()[1], 3)
        m.key('TAB')
        self.assertEqual(m.page()[1], LOBBY_PAGE - 1)   # (Audio)
        m.key('TAB')
        self.assertEqual(m.page()[1], LOBBY_PAGE)
        drawn = m.draw()
        for i, name in enumerate(('Display', 'Controllers', 'Online', 'Game', 'Audio', 'Lobby', 'Mods', 'Experimental', 'Theme')):
            self.assertIn(f'{i + 1} {name}', drawn)
        self.assertIn('Up/Down: choose   Left/Right: change   A/Enter: select   L/R, Q/E or Tab: page   B/Esc: close', drawn)
        for icon in ('L', 'R', 'Restart game', 'Quit game'):   # (the tab bar's buttons, and under the rows)
            self.assertIn(icon, drawn)
        m.key('PGDN')
        self.assertEqual(m.page()[1], LOBBY_PAGE + 1)
        m.key('PGUP')
        m.key('PGUP')
        self.assertEqual(m.page()[1], LOBBY_PAGE - 1)
        m.type('e')
        self.assertEqual(m.page()[1], LOBBY_PAGE)
        m.type('Q')
        self.assertEqual(m.page()[1], LOBBY_PAGE - 1)
        m.key('ESC')
        self.assertEqual(m.page()[0], 0)

    def test_other_pages_as_before(self):
        m = self.menu()
        m.key('ESC')
        renderer = ['Renderer'] if sys.platform != 'darwin' else []   # (#429: in sight, under Picture)
        rate = ['Frame rate', 'Motion between frames', 'Real: input delay', "Characters' motion between frames", 'High frame rate online'] if os.name == 'nt' else []   # (120 and 240 fps: Windows only)
        fps = ['Show FPS'] + (['Looks, place and size'] if sys.platform != 'darwin' else [])
        display = ['Window mode', 'Window size', 'Render scale', 'Aspect ratio', 'Viewtype', *renderer, 'Frame pacing', *rate, *fps,
                   'Mouse on the character select', 'Keep the mouse in the window', 'Show advanced settings']
        self.assertEqual(m.labels(), display)   # (the everyday rows; the rest are behind the switch)
        m.key('DOWN', sum(1 for r in m.rows()[:m.labels().index('Frame pacing')] if r['kind'] != 0))   # (read-only rows are passed over)
        self.assertEqual(m.at()['label'], 'Frame pacing')   # (Viewtype is passed over at 16:9)
        m.key('DOWN', 3 + len(rate) + len(fps))   # (the frame rate's rows, the two Mouse rows)
        self.assertEqual(m.at()['label'], 'Show advanced settings')
        m.key('RIGHT')
        display = ['Window mode', 'Window size', 'Render scale', 'Aspect ratio', 'Viewtype', *renderer, 'Frame pacing', *rate, *fps,
                   'Mouse on the character select', 'Keep the mouse in the window', 'Show advanced settings', 'Hide mouse cursor',
                   'Timer position', 'Frames queued ahead'] + (['Graphics card'] if os.name == 'nt' else [])   # (the advanced rows under the switch)
        self.assertEqual(m.labels(), display)   # (in sections: Window, Picture, Smoothness, Graphics)
        self.assertIn('show_advanced = 1', (m.dir / 'display.ini').read_text())
        m.type('2')
        self.assertEqual(m.labels(), ['Controllers', 'Keyboard player', 'Keyboard controls', "No Name's buttons...", 'Keyboard keys...', 'Controllers in background',
                                      'Open controllers.ini'])
        for _ in range(6):   # (the keyboard's page: Back, a row a binding, the defaults; Backspace back)
            if m.labels()[m.page()[2]] == 'Keyboard keys...':
                break
            m.key('DOWN')
        m.key('ENTER')
        labels = m.labels()
        self.assertEqual((labels[0], len(labels), labels[-1]), ('< Back', 28, 'Reset keys to defaults'))   # (24 bindings, MODX and MODY)
        m.key('BKSP')
        self.assertEqual(m.labels()[4], 'Keyboard keys...')
        m.type('3')
        self.assertEqual(m.labels(), ['Now', 'Online mode', 'Your name', 'Direct connections', 'Input delay'] + ['Rollback netcode']
                         + ['1-on-1 only', 'Quickplay stages', 'Omega stages', 'Netplay version'])   # (offline: no code)
        m.type('7')
        self.assertEqual(m.labels(), ['Mods', 'ARCropolis code patches', 'No mod installed'])   # (the harness has no mods)
        m.type('8')
        self.assertEqual(m.labels(), (['Frame preview', 'Hold frame rate online'] if os.name == 'nt' else []) + ['Ultrawide online']
                         + (['Open log folder'] if os.name == 'nt' else []))   # (frame preview's savestates, Explorer: Windows only)
        m.type('4')
        keys = (['F1, Cmd+1', 'F2, Cmd+2', 'F3, Cmd+3', 'Option+Return'] if sys.platform == 'darwin'
                else ['F1', 'F2', 'F3', 'F11, Alt+Enter'])
        self.assertEqual(m.labels(), ['Interface language', 'Game language', 'News tab', 'Restart the game', 'Quit the game', 'Esc / Home button', *keys, 'Game version', 'OpenSmash (recomp)', 'Launcher'])

    def test_show_fps_has_three_steps(self):
        """Display > Show FPS: Off, FPS, Details, saved as overlay = 0, 1, 2 (the launcher's row has the same three)."""
        m = self.menu()
        m.key('ESC')
        m.go_to('Show advanced settings')
        m.key('RIGHT')
        m.go_to('Show FPS')
        self.assertEqual(m.row('Show FPS')['value'], 'Off')
        seen = []
        for _ in range(3):
            m.key('RIGHT')
            seen.append((m.row('Show FPS')['value'], re.search(r'^overlay\s*=\s*(\w+)', m.file('display.ini'), re.M).group(1)))
        self.assertEqual(seen, [('FPS', '1'), ('Details', '2'), ('Off', '0')])
        m.key('LEFT')
        self.assertEqual(m.row('Show FPS')['value'], 'Details')

    @unittest.skipIf(sys.platform == 'darwin', 'the Mac program has no Renderer row (Metal only)')
    def test_renderer_row(self):
        """Display > Renderer: auto (since 0.6.4 on Linux too), then direct3d11, then Vulkan, saved in display.ini for
        the next start (runtime/renderer.h's names). macOS has Metal alone, and no such row."""
        own = 'Auto (Direct3D 11)' if os.name == 'nt' else 'Auto (DXVK)'   # (auto says which one this start drew with)
        m = self.menu()   # (#429: the row shows without the advanced switch)
        m.key('ESC')
        if sys.platform == 'darwin':
            self.assertNotIn('Renderer', m.labels())
            return
        labels = m.labels()
        at = labels.index('Renderer')
        self.assertEqual(m.row('Renderer')['value'], own)
        self.assertIn('Vulkan on an AMD, NVIDIA or Intel card' if os.name == 'nt' else 'auto: Vulkan, and DXVK', m.row('Renderer')['help'])
        m.key('DOWN', sum(1 for r in m.rows()[:at] if r['kind'] != 0))   # (read-only rows are passed over: Viewtype at 16:9)
        self.assertEqual(m.at()['label'], 'Renderer')
        m.key('RIGHT')
        self.assertEqual(m.row('Renderer')['value'], 'Direct3D 11' if os.name == 'nt' else 'DXVK')
        self.assertIn('renderer = direct3d11', (m.dir / 'display.ini').read_text())
        self.assertIn('renderer_menu = direct3d11', (m.dir / 'display.ini').read_text())   # (kept over an older launcher's d3d11)
        m.key('RIGHT')
        self.assertEqual(m.row('Renderer')['value'], 'Vulkan')
        self.assertIn('renderer = vulkan', (m.dir / 'display.ini').read_text())
        m.key('RIGHT')
        self.assertEqual(m.row('Renderer')['value'], own)
        self.assertIn('renderer = auto', (m.dir / 'display.ini').read_text())
        m.key('LEFT')
        self.assertEqual(m.row('Renderer')['value'], 'Vulkan')

    def test_offline(self):
        m = self.menu()
        m.open_lobby()
        is_open, page, sel, rows = m.page()
        self.assertEqual([(r['label'], r['value']) for r in rows], [('Lobby', 'offline'), ('Netplay version', '2')])
        self.assertEqual(sel, 1)   # (the Lobby row is information: the cursor is on the next)
        self.assertIn('choose a lobby in Online > Online mode', rows[0]['help'])


class Mouse(MenuTest):
    """The pointer on the menu. Places are menu_draw's at 1920 x 1080, where its scale is 1."""
    GAME_PAGE = 3
    LOOK = 'classic'   # (the one it comes with; the class below: the others' places)
    TABS, TAB_Y, ROWS, ROW, CHOICE_BACK = (218.5, 1482), 185, 262, 50, 805
    BUTTONS_Y, RESTART_X, QUIT_X, PREV_X, NEXT_X = 978, 1426, 1662, 175, 1745

    def menu(self, relay=None, **kw):
        files = dict(kw.pop('files', None) or {})
        files.setdefault('display.ini', f'menu_look = {self.LOOK}\n')
        return super().menu(relay, files=files, **kw)

    def click(self, m, x, y, button='L', width=1920, height=1080):
        m.ok(f'mouse {x} {y} {width} {height}')
        time.sleep(0.2)   # (the menu slides in as it is first drawn: its controls where they stay)
        m.ok(f'mouse {x} {y} {width} {height}')
        m.ok(f'click {button}')

    def tab(self, i):
        return round(self.TABS[0] + self.TABS[1] / PAGES * (i + 0.5)), self.TAB_Y   # (the tabs across the top, sharing the bar between L and R)

    def row_y(self, j):
        assert j < 14   # (the rows that fit: the first ones, with nothing scrolled)
        return int(self.ROWS + self.ROW * j)

    def index(self, m, label):
        rows = m.rows()   # (its place on the screen: the empty rows above it count)
        i = [r['label'] for r in rows].index(label)
        return i + rows[i]['gaps']

    def test_page_tab(self):
        m = self.menu()
        m.key('ESC')
        self.click(m, *self.tab(self.GAME_PAGE))
        self.assertEqual(m.page()[1], self.GAME_PAGE)

    def test_hover_selects_and_a_still_pointer_leaves_the_keys_alone(self):
        m = self.menu()
        m.key('ESC')
        j = self.index(m, 'Frame pacing')
        m.ok(f'mouse 500 {self.row_y(j)}')
        self.assertEqual(m.at()['label'], 'Frame pacing')
        m.key('DOWN')
        m.ok(f'mouse 500 {self.row_y(j)}')   # (the same place again: not a move)
        self.assertNotEqual(m.at()['label'], 'Frame pacing')

    def test_choice_steps_by_side(self):
        m = self.menu()
        m.key('ESC')
        y = self.row_y(self.index(m, 'Frame pacing'))
        self.click(m, 1500, y)   # (right of the value: forward)
        forward = re.search(r'pacing\s*=\s*(\w+)', m.file('display.ini')).group(1)
        self.click(m, self.CHOICE_BACK, y)    # (the value's left half: back)
        back = re.search(r'pacing\s*=\s*(\w+)', m.file('display.ini')).group(1)
        self.assertNotEqual(forward, back)

    def test_bars_are_left_out_of_the_place(self):
        m = self.menu()
        m.key('ESC')
        x, y = self.tab(self.GAME_PAGE)
        self.click(m, x + 320, y, width=2560, height=1080)   # (an ultrawide: 320 of bar on each side)
        self.assertEqual(m.page()[1], self.GAME_PAGE)
        m.type('1')
        self.click(m, x // 2, y // 2, width=960, height=540)   # (a window in other units than the picture)
        self.assertEqual(m.page()[1], self.GAME_PAGE)
        m.type('1')
        self.click(m, 100, y, width=2560, height=1080)   # (on the bar: nothing)
        self.assertEqual(m.page()[1], 0)

    def test_quit_asks_and_what_is_behind_is_out_of_reach(self):
        m = self.menu()
        m.key('ESC')
        m.type(str(self.GAME_PAGE + 1))
        y = self.row_y(self.index(m, 'Quit the game'))
        self.click(m, 500, y)
        self.assertIn('Quit the game?', m.draw())
        self.click(m, *self.tab(0))   # (a page tab, behind the question)
        self.assertEqual(m.page()[1], self.GAME_PAGE)
        self.assertIn('Quit the game?', m.draw())
        self.click(m, 900, 590)   # (no)
        self.assertNotIn('Quit the game?', m.draw())
        self.click(m, 500, y)
        self.click(m, 500, y, 'R')   # (right: as B)
        self.assertNotIn('Quit the game?', m.draw())
        self.assertEqual(m.page()[0], 1)
        self.click(m, 500, y)
        m.ok('mouse 600 590')
        m.p.stdin.write('click L\n')   # (yes: it ends with no answer)
        m.p.stdin.flush()
        self.assertEqual(m.p.wait(10), 0)

    def test_restart_and_quit_buttons_on_every_page(self):
        m = self.menu()
        m.key('ESC')
        for page in (1, 5, 6):
            m.type(str(page))
            self.click(m, self.RESTART_X, self.BUTTONS_Y)   # (restart: under the rows, right)
            self.assertIn('Start the game again?', m.draw())
            self.click(m, 900, 590)   # (no)
            self.click(m, self.QUIT_X, self.BUTTONS_Y)   # (quit: right of it)
            self.assertIn('Quit the game?', m.draw())
            self.click(m, 900, 590)   # (no)
            self.assertEqual(m.page()[:2], (1, page - 1))

    def test_l_and_r_buttons(self):
        m = self.menu()
        m.key('ESC')
        self.click(m, self.PREV_X, self.TAB_Y)   # (R's twin at the left: L)
        self.assertEqual(m.page()[1], PAGES - 1)
        self.click(m, self.NEXT_X, self.TAB_Y)   # (R)
        self.assertEqual(m.page()[1], 0)

    def test_text_grid(self):
        m = self.menu(files={'online_name.txt': 'Al\n'})
        m.key('ESC')
        m.type('3')
        self.click(m, 500, self.row_y(self.index(m, 'Your name')))
        self.click(m, 610, 415)    # (the grid's first cell: A)
        self.click(m, 500, 300, 'R')   # (right, typing: not a deletion)
        self.click(m, 1000, 700)   # (done)
        self.assertEqual(m.file('online_name.txt'), 'AlA')

    def test_cursor_stays_on_its_row_when_a_page_is_shown_again(self):
        m = self.menu()
        m.key('ESC')
        m.type('3')   # (Online: rows with empty rows between them)
        m.key('DOWN')
        before = m.at()['label']
        for _ in range(3):
            m.type('2')
            m.type('3')
            self.assertEqual(m.at()['label'], before)

    def test_display_cursor_stays_when_the_page_is_shown_again(self):
        m = self.menu()
        m.key('ESC')
        m.type('1')
        m.key('DOWN', 4)
        before = m.at()['label']
        for _ in range(3):
            m.type('3')
            m.type('1')
            self.assertEqual(m.at()['label'], before)

    def test_wheel(self):
        m = self.menu()
        m.key('ESC')
        m.type('8')   # (Experimental: a page that fits; the wheel never moves the cursor, here it does nothing at all)
        before = m.at()['label']
        m.ok('wheel D')
        self.assertEqual(m.at()['label'], before)
        m.ok('wheel U')
        self.assertEqual(m.at()['label'], before)
        m.key('ESC')
        m.type('1')   # (Display: a scroll bar; the wheel scrolls the view, the cursor stays on its row)
        before = m.at()['label']
        for _ in range(3):
            m.ok('wheel D')
        self.assertEqual(m.at()['label'], before)


class MouseNewLook(Mouse):
    """The same with the menu's other look (Settings > Theme)."""
    LOOK = 'light'
    TABS, TAB_Y, ROWS, ROW, CHOICE_BACK = (180, 1558), 138, 213, 52, 900
    BUTTONS_Y, RESTART_X, QUIT_X, PREV_X, NEXT_X = 943, 1464, 1700, 136, 1782


class Typed(MenuTest):
    """A number of its own (the frame rate, the volumes): a step at a time, or typed over."""
    def rate(self, m):
        return m.row('Frame rate')['value']

    @unittest.skipUnless(os.name == "nt", "the rates above 60 are Windows' only")
    def test_frame_rate_one_by_one_and_typed(self):
        m = self.menu()
        m.key('ESC')
        while m.at()['label'] != 'Frame rate':
            m.key('DOWN')
        self.assertEqual(self.rate(m), '60')
        m.key('RIGHT')
        self.assertEqual(self.rate(m), '61')
        for typed, kept in (('144', '144'), ('90', '90'), ('9', '60'), ('999', '360')):   # (60 to 360)
            m.key('ENTER')
            m.type(typed)   # (the first digit takes the whole number's place)
            m.key('ENTER')
            self.assertEqual(self.rate(m), kept)
        m.key('ENTER')
        m.type('140')
        m.key('ESC')   # (as it was; the menu stays)
        self.assertEqual((self.rate(m), m.page()[0]), ('360', 1))
        m.key('ENTER')
        m.key('BKSP')   # (nothing typed: as it was)
        m.key('ENTER')
        self.assertEqual(self.rate(m), '360')

    def test_audio(self):
        m = self.menu()
        m.key('ESC')
        m.type('5')
        self.assertEqual([(r['label'], r['value']) for r in m.rows()],
                         [('Music', '70'), ('SFX', '70'), ('Voices', '70'), ('Equalization', 'Normal'), ('Overall volume', '80')])
        m.key('LEFT')
        self.assertEqual(m.row('Music')['value'], '69')
        m.key('DOWN')
        m.key('ENTER')
        m.type('0')
        m.key('ENTER')
        self.assertEqual((m.row('Music')['value'], m.row('SFX')['value'], m.row('Voices')['value']), ('69', '0', '70'))
        m.key('DOWN', 2)
        m.key('RIGHT')
        self.assertEqual(m.row('Equalization')['value'], 'More Treble')


class Pad(MenuTest):
    """The menu with a pad alone: L / R switch the pages, and every row of every page, Restart game and
    Quit game included, is reached with the d-pad."""
    def test_l_and_r_switch_pages(self):
        m = self.menu()
        m.key('ESC')
        m.pad('R')
        self.assertEqual(m.page()[1], 1)
        m.pad('R', 4)
        self.assertEqual(m.page()[1], 5)
        m.pad('R', 4)
        self.assertEqual(m.page()[1], 0)   # (round, past Mods, Experimental and Theme)
        m.pad('L')
        self.assertEqual(m.page()[1], PAGES - 1)
        m.pad('L', 4)
        self.assertEqual(m.page()[1], 4)

    def test_every_row_reachable(self):
        m = self.menu()
        m.key('ESC')
        for p in range(PAGES):
            _, page, _, rows = m.page()
            self.assertEqual(page, p)
            wanted = {i for i, r in enumerate(rows) if r['kind'] != 0}   # (K_INFO rows are read, not chosen)
            seen, feet = set(), set()
            for _ in range(len(rows) + 3):   # (down: each row, then Restart game, then round to the first)
                _, sel, foot = m.cursor()
                if foot:
                    feet.add(foot)
                else:
                    seen.add(sel)
                m.pad('DOWN')
            self.assertEqual(seen, wanted, rows)
            self.assertEqual(feet, {1})
            while m.cursor()[2] != 1:
                m.pad('DOWN')
            m.pad('RIGHT')
            self.assertEqual(m.cursor()[2], 2)
            m.pad('A')
            self.assertIn('Quit the game?', m.draw())
            m.pad('B')   # (no)
            self.assertNotIn('Quit the game?', m.draw())
            m.pad('LEFT')
            m.pad('A')
            self.assertIn('Start the game again?', m.draw())
            m.pad('B')
            self.assertEqual(m.page()[:2], (1, p))
            m.pad('UP')   # (back up: the last row)
            self.assertEqual(m.cursor()[1:], (max(wanted), 0) if wanted else (m.cursor()[1], 1))
            m.pad('R')
        self.assertEqual(m.page()[1], 0)

    def test_up_from_the_first_row(self):
        m = self.menu()
        m.key('ESC')
        first = m.cursor()[1]
        m.pad('UP')
        self.assertEqual(m.cursor()[2], 1)   # (Restart game, under the last row)
        m.pad('DOWN')
        self.assertEqual(m.cursor()[1:], (first, 0))

    def test_rows_scroll(self):
        m = self.menu()
        m.key('ESC')
        m.pad('R')   # (Controllers)
        m.go_to('Keyboard keys...')
        m.pad('A')
        labels = m.labels()
        self.assertGreater(len(labels), 12)   # (more than fit)
        self.assertNotIn(labels[-1], m.draw())
        m.pad('DOWN', len(labels) - 1)
        self.assertEqual(m.at()['label'], labels[-1])
        drawn = m.draw()
        self.assertIn(labels[-1], drawn)
        self.assertNotIn(labels[0], drawn)   # (scrolled past)
        m.pad('B')
        self.assertEqual(m.labels()[4], 'Keyboard keys...')

    def test_keyboard_controls(self):
        """Controllers > Keyboard controls: [keyboard] movement in controllers.ini, and Leverless's keys page (a row more:
        MODX and MODY for WALK), whose reset leaves [keyboard]'s own keys alone."""
        m = self.menu()
        ini = m.dir / 'controllers.ini'
        ini.write_text('[keyboard]\nA = J\nmovement = full\n[leverless]\nA = J\n')
        m.key('ESC')
        m.pad('R')   # (Controllers)
        m.go_to('Keyboard controls')
        self.assertIn('< Standard >', m.draw())
        m.key('RIGHT')
        self.assertIn('movement = ssf2', ini.read_text())
        self.assertIn('< Smash Flash 2 >', m.draw())
        m.key('RIGHT')
        self.assertIn('movement = leverless', ini.read_text())
        self.assertIn('< Leverless (WASD) >', m.draw())
        m.go_to('Keyboard keys...')
        m.pad('A')
        self.assertEqual(len(m.labels()), 28)   # (27, and MODY)
        m.go_to('Reset keys to defaults')
        m.pad('A')
        m.pad('A')
        self.assertNotIn('A = J', ini.read_text().split('[leverless]')[1])   # (Leverless's own, and not [keyboard]'s)
        self.assertEqual(ini.read_text().count('A = J'), 1)

    def test_reset_asks_first(self):
        m = self.menu()
        m.key('ESC')
        m.pad('R')   # (Controllers)
        m.go_to('Keyboard keys...')
        m.pad('A')
        m.go_to('Reset keys to defaults')
        m.pad('A')
        self.assertIn('Reset keyboard keys to defaults?', m.draw())   # (a question first, not the reset itself)
        m.pad('B')
        self.assertNotIn('Reset keyboard keys to defaults?', m.draw())

    def test_reset_sticks_takes_the_range_too(self):
        """Reset sticks, and Reset controller: the dead zone and range of both sticks, which the launcher saves for a controller."""
        os.environ['LOBBYMENUTEST_PCPAD'] = '2'   # (one controller, named "PC mode adapter")
        self.addCleanup(os.environ.pop, 'LOBBYMENUTEST_PCPAD', None)
        sticks = 'deadzone = 20\ndeadzone_right = 15\nouter_zone = 88\nouter_zone_right = 90\nstick_taunts = on\n'
        for page, row, left in (('Sticks...', 'Reset sticks to defaults', ['layout = label']), (None, 'Reset controller to defaults', [])):
            m = self.menu()
            ini = m.dir / 'controllers.ini'
            ini.write_text('[device other]\nouter_zone = 70\n[device PC mode adapter]\nlayout = label\n' + sticks)
            m.key('ESC')
            m.pad('R')   # (Controllers)
            m.go_to('Customize controllers...')
            m.pad('A')
            if 'Player 1' in m.labels():
                m.go_to('Player 1')
                m.pad('A')
            if page:
                m.go_to(page)
                m.pad('A')
            m.go_to(row)
            m.pad('A')
            self.assertIn('outer_zone = 88', ini.read_text())   # (asked first)
            m.pad('A')
            own = ini.read_text().split('[device PC mode adapter]')
            self.assertEqual([l for l in own[1].splitlines() if l.strip()], left)
            self.assertIn('outer_zone = 70', own[0])   # (another controller's stays)


class ShaderWait(MenuTest):
    """The wait before the game's first picture while it prepares the shaders itself (menu_shader_wait), by keys, pad and pointer."""
    RUNNING, FAILED = 1, 3

    def wait(self, m, state, tries=0, done=0, total=0, left=-1, code='none', why=''):
        """(what the player had chosen: 1 again, 2 play anyway, 0 nothing; the game's input held back)."""
        return tuple(map(int, m.ask(f'wait {state} {tries} {done} {total} {left} {code} {why}'.rstrip()).split()[1:]))

    def test_progress(self):
        m = self.menu()
        self.assertEqual(self.wait(m, self.RUNNING, 0, 50, 200, 170), (0, 1))
        self.assertEqual(m.draw(), ['PREPARING SHADERS', '25 %', 'The game starts by itself when they are done.', 'about 3 min left', 'Quit the game'])
        self.wait(m, self.RUNNING, 0, 199, 200, 59)
        self.assertEqual(m.draw()[1:4:2], ['99 %', 'less than a minute left'])
        self.wait(m, self.RUNNING, 0, 1, 200, 5400)
        self.assertEqual(m.draw()[-2], 'about 1 h 30 min left')
        self.wait(m, self.RUNNING)   # (nothing known yet: no number is made up)
        self.assertEqual(m.draw(), ['PREPARING SHADERS', 'The game starts by itself when they are done.', 'Quit the game'])
        for key in ('ENTER', 'ESC'):   # (nothing is chosen by itself while it runs, and the settings stay shut)
            m.key(key)
        m.pad('A')
        self.assertEqual(self.wait(m, self.RUNNING), (0, 1))
        self.assertEqual(m.page()[0], 0)

    def test_quit_while_it_runs(self):
        m = self.menu()
        self.wait(m, self.RUNNING, 0, 1, 200, 5400)
        m.pad('DOWN')
        self.wait(m, self.RUNNING, 0, 2, 200, 5400)   # (what is done changes, the cursor stays)
        m.p.stdin.write('pad A\n')
        m.p.stdin.flush()
        self.assertEqual(m.p.wait(10), 0)

    def test_ready_ends_it(self):
        for state in (0, 2):
            m = self.menu()
            self.wait(m, self.RUNNING)
            self.wait(m, state)
            m.frames(0.05)
            self.assertEqual(self.wait(m, state), (0, 0))
            m.key('ESC')
            self.assertEqual(m.page()[0], 1)

    def test_home_held_over_the_end(self):
        m = self.menu()
        self.wait(m, self.RUNNING)
        m.ok('home 1')
        m.ask('wait off')
        m.frames(0.05)
        self.assertEqual(m.page()[0], 0)
        m.ok('home 0')
        m.ok('home 1')
        self.assertEqual(m.page()[0], 1)   # (pressed anew: it opens them)

    def test_other_buttons_put_the_cursor_back(self):
        m = self.menu()
        self.wait(m, self.FAILED, 1)
        m.key('RIGHT')   # (on Quit the game)
        self.wait(m, self.FAILED, 2)
        m.key('ENTER')
        self.assertEqual(self.wait(m, self.FAILED, 2), (1, 1))   # (TRY AGAIN, not PLAY ANYWAY)

    def test_first_failure_offers_no_play(self):
        m = self.menu()
        self.wait(m, self.FAILED, 1, code='disk_full', why='No space left on device')
        shown = m.draw()
        self.assertIn('The shaders could not be prepared.', shown)
        self.assertTrue(any(t.startswith('The disk is full.') for t in shown), shown)
        self.assertIn('No space left on device', shown)
        self.assertEqual(shown[-2:], ['Try again', 'Quit the game'])
        m.key('ENTER')
        self.assertEqual(self.wait(m, self.RUNNING), (1, 1))
        self.assertEqual(self.wait(m, self.RUNNING), (0, 1))   # (said once)

    def test_second_failure_by_pad(self):
        m = self.menu()
        self.wait(m, self.FAILED, 2, code='driver')
        self.assertEqual(m.draw()[-3:], ['Try again', 'Play anyway', 'Quit the game'])
        m.pad('RIGHT')
        m.pad('A')
        self.assertEqual(self.wait(m, self.FAILED, 2, code='driver'), (2, 1))
        m.ask('wait off')
        m.frames(0.05)
        self.assertEqual(int(m.ask('wait off').split()[2]), 0)   # (over, nothing held: the game has its input)
        m.key('ESC')
        self.assertEqual(m.page()[0], 1)   # (and the settings open as ever)

    def test_pointer(self):
        m = self.menu()
        self.wait(m, self.FAILED, 2, code='other')
        m.ok('mouse 960 710')
        m.ok('click L')
        self.assertEqual(self.wait(m, self.FAILED, 2, code='other'), (2, 1))

    def test_a_key_from_before_chooses_nothing(self):
        m = self.menu()
        self.wait(m, self.RUNNING)
        m.key('ENTER', 3)
        self.assertEqual(self.wait(m, self.FAILED, 1), (0, 1))
        self.assertEqual(self.wait(m, self.FAILED, 1), (0, 1))

    def test_quit(self):
        m = self.menu()
        self.wait(m, self.FAILED, 1)
        m.key('RIGHT')
        m.p.stdin.write('key ENTER\n')
        m.p.stdin.flush()
        self.assertEqual(m.p.wait(10), 0)


class PcModeSticks(MenuTest):
    """A GameCube adapter in PC mode on the Sticks page (a stub pad_info, LOBBYMENUTEST_PCPAD)."""
    def sticks_page(self, mode):
        m = self.menu(LOBBYMENUTEST_PCPAD=mode)
        m.key('ESC')
        m.type('2')   # (Controllers)
        # (Controllers > Customize controllers... > the controller's row > Sticks...: #402's list of controllers)
        for want in (('Customize controllers...',), ('Player 1', 'No player'), ('Sticks...',)):
            for _ in range(20):
                if m.labels()[m.page()[2]] in want:
                    break
                m.key('DOWN')
            self.assertIn(m.labels()[m.page()[2]], want)
            m.key('ENTER')
        return m

    def test_scaled(self):
        m = self.sticks_page('1')
        self.assertIn('GameCube stick scaling', m.labels())
        self.assertEqual(m.row('GameCube stick scaling')['value'], '1:1 Switch')
        self.assertNotIn('Recalibrate sticks', m.labels())   # (the adapter's own scaling: nothing to measure)
        self.assertEqual(m.row('Stick dead zone')['value'], 'none (1:1 Switch)')

    def test_zone_of_its_own(self):
        m = self.sticks_page('2')
        self.assertIn('GameCube stick scaling', m.labels())
        self.assertEqual(m.row('Stick dead zone')['value'], '25%')


    def test_calibrate(self):
        m = self.sticks_page('3')
        ini = lambda: (m.dir / 'controllers.ini').read_text(encoding='utf-8') if (m.dir / 'controllers.ini').exists() else ''
        self.assertNotIn('Recalibrate sticks', m.labels())
        m.go_to('Calibrate sticks')
        m.key('ENTER')
        self.assertIn('Let go of both sticks', m.draw())
        m.key('ENTER')   # (nothing measured yet: nothing to save)
        m.ok('cal ffff 7fff')
        drawn = m.draw()
        self.assertIn('Roll both sticks around their edge', drawn)
        self.assertIn('A / Enter: save', drawn)
        m.pad('DOWN')    # (the sticks and the d-pad do not move the menu behind it)
        self.assertEqual(m.at()['label'], 'Calibrate sticks')
        m.pad('B')       # (cancelled)
        self.assertNotIn('Roll both sticks around their edge', m.draw())
        self.assertNotIn('left_calibration = 1', ini())
        m.key('ENTER')
        m.ok('cal ffff 7fff')
        m.pad('A')
        self.assertIn('[device 0300]', ini())
        self.assertIn('left_calibration = 100, -200, 30000, 31000, 29000, 32000', ini())
        self.assertNotIn('right_calibration', ini().split('[device 0300]')[1])   # (not rolled all the way around)


class Keyboard(MenuTest):
    """The game's software keyboard (an arena's name...) on the menu's text grid, the one its own names use:
    a pad or the keyboard types, the game's limits kept, the game waits for the answer."""
    def test_pad_types(self):
        m = self.menu()
        m.osk(title='Arena name', most=10)
        self.assertEqual(m.osk_state(), (1, 0, 0, ''))
        drawn = m.draw()
        self.assertIn('Arena name', drawn)
        m.pad('A')            # A
        m.pad('DOWN')
        m.pad('RIGHT')
        m.pad('A')            # O
        m.pad('A')            # O
        self.assertEqual(m.osk_state(), (1, 1, 1, 'AOO'))
        m.pad('B')            # (delete)
        self.assertEqual(m.osk_state()[3], 'AO')
        self.assertIsNone(m.osk_result(0.2))   # (the game still waits)
        m.pad('PLUS')
        self.assertEqual(m.osk_result(), (1, 'AO'))
        self.assertEqual(m.page()[0], 0)   # (the menu closed with it)

    def test_keyboard_types(self):
        m = self.menu()
        m.osk(initial='Hi', title='Arena name', guide='Name', most=5)
        self.assertEqual(m.osk_state()[3], 'Hi')
        m.type('qeabcdef')   # (q and e: letters here, not the pages)
        self.assertEqual(m.osk_state()[3], 'Hiqea')   # (5 at most)
        m.key('BKSP')
        self.assertEqual(m.osk_state()[3], 'Hiqe')
        m.key('ENTER')
        self.assertEqual(m.osk_result(), (1, 'Hiqe'))

    def test_guide_as_title(self):
        m = self.menu()
        m.osk(guide='Arena comment')
        self.assertIn('Arena comment', m.draw())
        m.key('ESC')
        self.assertEqual(m.osk_result(), (0, ''))

    def test_cancel(self):
        m = self.menu()
        m.osk(initial='x')
        m.key('ESC')
        self.assertEqual(m.osk_result(), (0, ''))
        m.osk()
        m.pad('L')   # (the pad's cancel)
        self.assertEqual(m.osk_result(), (0, ''))
        self.assertEqual(m.page()[0], 0)

    def test_shortest(self):
        m = self.menu()
        m.osk(least=3)
        m.type('ab')
        m.key('ENTER')
        self.assertIsNone(m.osk_result(0.3))
        self.assertEqual(m.toast(), 'At least 3 characters')
        m.type('c')
        m.key('ENTER')
        self.assertEqual(m.osk_result(), (1, 'abc'))


class Picks(MenuTest):
    """The game's page of switches (HDR's custom game modes, hle_applet.c): a Play row, the overhaul row and a row a
    switch, at most so many on, Play answering with what was picked and B or Esc backing out; the game waits for it."""
    PAGE = 17   # (P_PICKS)

    def test_pick_and_play(self):
        m = self.menu()
        m.picks(most=2, n=4)
        is_open, page, sel, rows = m.page()
        self.assertEqual((is_open, page, sel), (1, self.PAGE, 0))
        self.assertEqual([r['label'] for r in rows], ['Play!', 'Overhaul', 'Mode 1', 'Mode 2', 'Mode 3', 'Mode 4'])
        self.assertEqual(rows[0]['value'], 'No modes')
        self.assertEqual(rows[2]['value'], 'Off')
        self.assertIn('Made-up Modes', m.draw())
        m.pad('DOWN', 2)
        m.pad('A')            # Mode 1 on
        m.pad('DOWN')
        m.pad('RIGHT')        # Mode 2 on
        m.pad('DOWN')
        m.pad('A')            # Mode 3: one too many
        self.assertEqual(m.toast(), 'At most 2 modes: switch one off first')
        self.assertEqual(m.row('Mode 3')['value'], 'Off')
        m.pad('UP', 3)
        m.pad('RIGHT', 2)     # Overhaul: none, Big, Small
        self.assertEqual(m.row('Overhaul')['value'], 'Small')
        m.pad('LEFT')
        self.assertEqual(m.row('Play!')['value'], 'Big, Mode 1, Mode 2')
        m.pad('L')
        m.pad('R')
        self.assertEqual(m.page()[1], self.PAGE)   # (no other page until it is answered)
        self.assertIsNone(m.picks_result(0.2))     # (the game still waits)
        m.pad('UP')
        m.pad('A')
        self.assertEqual(m.picks_result(), (1, 1, '1100'))
        self.assertEqual(m.page()[0], 0)   # (the menu closed with it)

    def test_back_out(self):
        m = self.menu()
        m.picks(n=2, cycle=False)
        self.assertEqual(m.labels(), ['Play!', 'Mode 1', 'Mode 2'])
        m.pad('DOWN')
        m.pad('A')
        m.pad('B')
        self.assertEqual(m.picks_result(), (0, 0, '00'))   # (backed out: what was picked is not handed back)
        m.picks(n=2, cycle=False)
        m.key('ESC')
        self.assertEqual(m.picks_result()[0], 0)
        self.assertEqual(m.page()[0], 0)

    def test_corner(self):
        """The character select's button: the modes on, drawn with the menu closed, and where a hand presses it."""
        m = self.menu()
        m.ok('corner -')
        text = m.draw()
        self.assertIn('Custom Modes', text)
        self.assertNotIn('Custom Modes:', text)
        self.assertEqual(m.ask('cornerhit 60 500'), 'cornerhit 1')
        self.assertEqual(m.ask('cornerhit 500 500'), 'cornerhit 0')   # (right of it)
        self.assertEqual(m.ask('cornerhit 60 400'), 'cornerhit 0')    # (under it)
        self.assertEqual(m.ask('cornerhit 0 500'), 'cornerhit 0')     # (the title)
        m.ok('corner Hitfalling, Airdashes')
        self.assertIn('Custom Modes: Hitfalling, Airdashes', m.draw())
        self.assertEqual(m.ask('cornerhit 500 500'), 'cornerhit 1')   # (as wide as its text)
        m.key('ESC')
        self.assertNotIn('Custom Modes', m.draw())
        m.key('ESC')
        m.ok('corner')
        self.assertNotIn('Custom Modes', m.draw())
        self.assertEqual(m.ask('cornerhit 60 500'), 'cornerhit 0')

    def test_live(self):
        """The list over a running game: nobody waits; Done hands the picks over, backing out changes nothing."""
        m = self.menu()
        m.ok('livepicks')
        self.assertEqual(m.labels(), ['Done', 'Mode 1', 'Mode 2'])
        self.assertEqual(m.ask('livepicks'), 'error')   # (one at a time)
        m.pad('DOWN')
        m.pad('A')
        self.assertEqual(m.ask('livedone'), 'livedone -1 00')
        m.pad('UP')
        m.pad('A')
        self.assertEqual(m.ask('livedone'), 'livedone 1 10')
        m.ok('livepicks')
        m.pad('B')
        self.assertEqual(m.ask('livedone'), 'livedone 0 00')
        m.picks(n=1, cycle=False)                       # (the page the game waits for is as before)
        self.assertEqual(m.labels(), ['Play!', 'Mode 1'])
        m.pad('B')
        self.assertEqual(m.picks_result()[0], 0)

    def test_page_before(self):
        """The menu opens on the page it was on before, next time."""
        m = self.menu()
        m.key('ESC')
        m.key('TAB')
        self.assertEqual(m.page()[1], 1)
        m.key('ESC')
        m.picks()
        m.pad('B')
        self.assertEqual(m.picks_result()[0], 0)
        m.key('ESC')
        self.assertEqual(m.page()[:2], (1, 1))


class Version(MenuTest):
    """Online > Netplay version (online_protocol.txt), and which version the game asks for."""
    def test_setting_saved(self):
        m = self.menu()
        m.open_lobby()
        m.key('RIGHT')
        self.assertEqual(m.row('Netplay version')['value'], '3 (being tried out)')
        self.assertEqual(m.file('online_protocol.txt'), '3')
        self.assertIn('Restart now', m.labels())   # (next start)
        self.assertIn('Takes effect when the game starts again', ' '.join(m.draw()))
        m.type('3')
        r = m.row('Netplay version')
        self.assertEqual((r['value'], r['note'], r['kind']), ('3 (being tried out)', '', 1))
        self.assertIn('Restart now', m.labels())
        m.go_to('Netplay version')
        m.key('LEFT')
        self.assertEqual(m.file('online_protocol.txt'), '2')
        m.key('RIGHT')
        m.key('ESC')
        m.key('ESC')   # (opened again: read from the file)
        self.assertEqual(m.row('Netplay version')['value'], '3 (being tried out)')

    def join_of(self, **kw):
        """The first JOIN a menu's game sends to a fake lobby."""
        lobby = FakeLobby()
        self.fakes.append(lobby)
        m = self.menu(lobby.address, **kw)
        m.ask('net 0')   # (the client starts when first asked, as the game's overlay asks)
        return lobby.next(R.JOIN)[0], m

    def test_file_asks_for_3(self):
        join, m = self.join_of(files={'online_protocol.txt': '# netplay version\n3\n'})
        self.assertEqual((join[2], len(join)), (3, R.V3_JOIN_SIZE + 4))   # (+ 'C' 'V' and the online level: net_relay.c send_join)
        self.assertEqual(m.net(0)[0], 3)

    def test_no_file_as_before(self):
        tail = 2 + 4 + 1 + 4   # (version 2's JOIN ends with 'W' 'S', the simulation version and a mod set, then 'C' 'V' and the online level: net_relay.c send_join)
        join, _ = self.join_of()
        self.assertEqual((join[2], len(join), join[R.JOIN_SIZE:R.JOIN_SIZE + 2]), (2, R.JOIN_SIZE + tail, b'WS'))
        join, _ = self.join_of(files={'online_protocol.txt': '4\n'})   # (not a version: the default)
        self.assertEqual((join[2], len(join)), (2, R.JOIN_SIZE + tail))

    def test_variable_wins(self):
        join, m = self.join_of(protocol=2, files={'online_protocol.txt': '3\n'})
        self.assertEqual(join[2], 2)
        m.key('ESC')
        m.type('3')
        r = m.row('Netplay version')
        self.assertEqual((r['value'], r['note']), ('3 (being tried out)', 'SSBU_NET_PROTOCOL set'))   # (the file's, and what wins)
        join, _ = self.join_of(protocol=3, files={'online_protocol.txt': '2\n'})
        self.assertEqual(join[2], 3)

    def test_online_files(self):
        """Started with --online (Play SSBU.bat): the lobby and code from online_server.txt, the version from online_protocol.txt."""
        lobby = FakeLobby()
        self.fakes.append(lobby)
        m = self.menu(room=None, name=None, args=['--online'],
                      files={'online_server.txt': f'{lobby.address} ourcode\n', 'online_name.txt': 'Alpha\n', 'online_protocol.txt': '3\n'})
        m.ask('net 0')
        join = lobby.next(R.JOIN)[0]
        self.assertEqual((join[2], join[12:20], join[44:49]), (3, b'ourcode\0', b'Alpha'))

    def test_two_hosts_on_one_port(self):
        """The launcher's Host with its port taken: said, also where the other game's room lets this one in or nobody answers; once."""
        port = free_udp_port()
        first = self.menu(None, SSBU_PRIVATE_PLAY='host', SSBU_NET_PORT=port, SSBU_NET_BIND='127.0.0.1')
        self.assertEqual(first.net(), (2, 2, 0))
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as silent:   # (another program's port)
            silent.bind(('127.0.0.1', 0))
            for taken in (port, silent.getsockname()[1]):
                with self.subTest(taken == port and 'a game' or 'another program'):
                    m = self.menu(None, SSBU_PRIVATE_PLAY='host', SSBU_NET_PORT=taken, SSBU_NET_BIND='127.0.0.1')
                    m.ask('net 1')
                    time.sleep(0.3)   # (the client's thread has cleared the lobby's words by now)
                    said = []
                    self.assertTrue(until(lambda: m.ok('present') or said.append(m.toast()) or 'cannot' in said[-1], 5), said)
                    self.assertEqual(said[-1], f'cannot use port {taken} for the relay (in use?)')
                    self.assertFalse(until(lambda: m.ok('present') or m.toast(), 1))

    def test_hosting_stays_2(self):
        port = free_udp_port()
        m = self.menu(None, files={'online_protocol.txt': '3\n'}, SSBU_NET_HOST=1, SSBU_NET_PORT=port, SSBU_NET_BIND='127.0.0.1')
        self.assertEqual(m.net(), (2, 2, 0))
        m.open_lobby()
        self.assertEqual(m.row('Lobby')['value'], 'hosting a private room')
        self.assertIn('Netplay version', m.labels())   # (on this page too: version 3 can be set back to 2 from here)
        m.type('3')
        self.assertEqual(m.row('Netplay version')['note'], 'hosting: 2')
        guest = self.menu(f'127.0.0.1:{port}', protocol=3, name='Guest')   # (a private room's relay: version 2, after a REJECT)
        self.assertEqual(guest.net(), (3, 2, 0))
        guest.open_lobby()
        self.assertEqual(guest.row('Lobby')['value'], 'in a private room')


class Region(MenuTest):
    """Online > Server region (config/server_region.txt, runtime/net_region.c): Auto with its pick and the pick's ping,
    or a region; shown with the official lobby only; an install's own official server instead. Nothing is sent to a
    lobby: the answer times are SSBU_REGION_TEST_PINGS's."""
    def online(self, server='auto', files=None, **more):
        m = self.menu(None, files={'online_server.txt': server + '\n', **(files or {})}, SSBU_REGION_TEST_PINGS='eu=24,na-east=120', **more)
        m.key('ESC')
        m.type('3')
        return m

    def test_official_lobby_is_the_default_and_eos_reads_as_it(self):
        """(#448 on main named the default 'public (worldwide, Epic)'. Here "auto" is the official lobby, relay only,
        shown as the launchers name it: Official servers. Epic Online Services are gone (0.5.0): an "eos" line reads as the official lobby.)"""
        m = self.online()
        self.assertEqual(m.row('Online mode')['value'], 'Official servers')
        self.assertIn('Server region', m.labels())
        e = self.online('eos')
        self.assertEqual(e.row('Online mode')['value'], 'Official servers')
        self.assertIn('Server region', e.labels())
        self.assertNotIn('Epic', ' '.join(e.labels()))
        e.go_to('Online mode')
        e.key('LEFT')   # (the first choice: around to the last, Host a room; then LAN)
        e.key('LEFT')
        self.assertEqual((e.row('Online mode')['value'], e.file('online_server.txt')), ('LAN', 'lan'))

    def test_auto_then_each_region(self):
        m = self.online(files={'config/server_region_auto.txt': 'eu 24 1700000000\n'})
        r = m.row('Server region')
        self.assertEqual((r['value'], r['kind']), ('Auto (Europe, 24 ms)', 1))
        self.assertIn('Players on another region are not listed.', r['help'])
        self.assertEqual(m.labels().index('Server region'), m.labels().index('Online mode') + 1)
        m.go_to('Server region')
        for value, saved in (('Europe', 'eu'), ('North America East', 'na-east'), ('South America', 'sa'), ('Auto (Europe, 24 ms)', 'auto')):
            m.key('RIGHT')
            self.assertEqual((m.row('Server region')['value'], m.file('config/server_region.txt')), (value, saved))
        m.key('LEFT')
        self.assertEqual((m.row('Server region')['value'], m.file('config/server_region.txt')), ('South America', 'sa'))
        self.assertIn('Restart now', m.labels())   # (the next start plays there)
        m.key('ESC')
        m.key('ESC')   # (opened again: read from the file)
        self.assertEqual(m.row('Server region')['value'], 'South America')

    def test_the_file_as_it_is_read(self):
        for text, value in (('NA-East\n', 'North America East'), ('# mine\neu\n', 'Europe'), ('moon\n', 'Auto (North America East, 31 ms)'), ('auto\n', 'Auto (North America East, 31 ms)')):
            m = self.online(files={'config/server_region.txt': text, 'config/server_region_auto.txt': 'na-east 31 1700000000\n'})
            self.assertEqual(m.row('Server region')['value'], value, text)

    def test_auto_not_measured_yet(self):
        m = self.online(files={'config/keep.txt': ''})   # (the folder, no pick kept: asked in the background, shown when known)
        self.assertIn(m.row('Server region')['value'], ('Auto', 'Auto (Europe, 24 ms)'))
        self.assertTrue(until(lambda: (m.file('config/server_region_auto.txt') or '').startswith('eu 24 '), 5))   # (kept for the next start)

    def test_only_with_the_official_lobby(self):
        for server, shown in (('auto', True), ('auto friends', True), ('eu.lobby.opensmashultimate.com:39421 friends', True),
                              ('na.lobby.opensmashultimate.com:39421', True), ('off', False), ('lan', False), ('10.0.0.2:39420', False)):
            m = self.online(server)
            self.assertEqual('Server region' in m.labels(), shown, server)

    def test_an_install_with_its_own_official_server(self):
        m = self.online(files={'config/server_region.txt': 'na-east\n'}, SSBU_OFFICIAL_LOBBY='lobby.example:39421')
        r = m.row('Server region')
        self.assertEqual((r['value'], r['kind']), ('lobby.example:39421', 0))   # (said, not a choice)
        self.assertIn('no regions', r['help'])
        m = self.online(files={'config/official_lobby.txt': 'lobby.example:39421\n'})
        self.assertEqual(m.row('Server region')['value'], 'lobby.example:39421')


class Version2(MenuTest):
    """Netplay version 2, the default: the page says what version 3 would have, and sends nothing."""
    def test_needs_version_3(self):
        lobby = self.lobby()
        m = self.menu(lobby.address)
        self.assertEqual(m.net(), (2, 2, 1))
        m.open_lobby()
        rows = m.rows()
        self.assertEqual([(r['label'], r['value']) for r in rows], [('Room browser', 'off: set Netplay version to 3 below'), ('Netplay version', '2')])
        self.assertEqual(rows[0]['help'], "The lobby's room browser and matchmaking are off, because they need Netplay version 3 (being tried out). To "
                                          "turn them on, set Netplay version to 3 (the row below, or on the Online page) and restart the game, or "
                                          "start it with SSBU_NET_PROTOCOL=3.")
        self.assertIn('off: set Netplay version to 3 below', m.draw())
        m.key('ENTER', 3)
        self.assertNotIn(R.ROOMS, lobby.kinds())   # (no ROOMS and no MATCH in version 2)
        self.assertNotIn(R.MATCH, lobby.kinds(0.1))

    def test_lobby_of_version_2(self):
        need_lobby()
        server = Server(make=V2OnlyLobby)
        self.addCleanup(server.stop)
        m = self.menu(f'127.0.0.1:{server.port}', protocol=3)
        self.assertEqual(m.net(), (3, 2, 1))
        m.open_lobby()
        self.assertEqual(m.labels(), ['Lobby', 'Netplay version'])
        self.assertEqual(m.row('Lobby')['value'], 'this lobby speaks version 2 only')


class Rooms(MenuTest):
    """The room browser against a fake lobby."""
    def test_states_and_asking_again(self):
        m, lobby = self.v3()
        seq = lobby.next(R.ROOMS)[8:12]   # (asked as the page showed)
        self.assertEqual(m.row('Rooms')['value'], 'asking the lobby...')
        m.value_until('Rooms', lambda v: v == NO_ANSWER)   # (3 s unanswered)
        m.go_to('Rooms')
        m.key('ENTER')
        again = lobby.next(R.ROOMS)[8:12]
        self.assertNotEqual(again, seq)
        lobby.rooms(again, room(FAKE_IP + 7, 'Bravo'))
        self.assertEqual(m.value_until('Rooms', lambda v: v != 'asking the lobby...'), '1, 1 you can join')
        self.assertEqual(m.row('Bravo')['value'], '2/4 players, open - A: join')
        m.type('1')
        m.type('6')   # (shown again: asked again)
        third = lobby.next(R.ROOMS)[8:12]
        m.key('ESC')
        m.key('ESC')   # (the menu opened again on the page, the last question unanswered: not asked again)
        self.assertNotIn(R.ROOMS, lobby.kinds(0.3))
        lobby.rooms(third, room(FAKE_IP + 7, 'Bravo', players=3))
        self.assertEqual(m.value_until('Bravo', lambda v: v.startswith('3')), '3/4 players, open - A: join')
        m.key('ESC')
        m.key('ESC')   # (answered: asked again)
        lobby.next(R.ROOMS)

    def test_rooms_and_why(self):
        m, lobby = self.v3()
        seq = lobby.next(R.ROOMS)[8:12]
        lobby.rooms(seq, room(FAKE_IP + 1, 'Alpha', flags=1 | 2 | 8, players=1),
                    room(FAKE_IP + 2, 'Bravo'),
                    room(FAKE_IP + 3, 'Golf', players=4, flags=8),
                    room(FAKE_IP + 4, 'Charlie', flags=1, sim=SIM + 1),
                    room(FAKE_IP + 5, 'Delta', flags=1, sim=SIM - 1),
                    room(FAKE_IP + 6, 'Echo', flags=1, build=OTHER_BUILD),
                    room(FAKE_IP + 7, 'Foxtrot', flags=1 | 4, mod_set=mods((b'Alpha', 5))))
        self.assertEqual(m.value_until('Rooms', lambda v: v != 'asking the lobby...'), '7, 2 you can join')
        rows = {r['label']: r for r in m.rows()}
        self.assertEqual([(k, rows[k]['value']) for k in ('Alpha (you)', 'Bravo', 'Golf', 'Charlie', 'Delta', 'Echo', 'Foxtrot')],
                         [('Alpha (you)', '1/4 players, open'), ('Bravo', '2/4 players, open - A: join'), ('Golf', '4/4 players, full or closed'),
                          ('Charlie', "can't join: update your OpenSmash"), ('Delta', "can't join: their OpenSmash is older"),
                          ('Echo', "can't join: another game version"), ('Foxtrot', "can't join: other mods")])
        game = f'Game build {BUILD[:8]} (yours too), OpenSmash simulation version {SIM} (yours too), netplay version 3'
        self.assertEqual(rows['Bravo']['help'], "Bravo's room, 2 of 4 players. A: put it first in Local Wireless > Rooms List, then close this menu "
                                                f"and pick it there. / {game} / Mods: none")   # (the room's game and mods, against yours)
        self.assertIn(f'Game build {OTHER_BUILD[:8]} (yours {BUILD[:8]})', rows['Echo']['help'])
        self.assertIn(f'simulation version {SIM + 1} (yours {SIM})', rows['Charlie']['help'])
        self.assertIn(f'simulation version is {SIM + 1}, yours {SIM}', rows['Charlie']['help'])
        self.assertIn('Yours is the older one: update OpenSmash to join.', rows['Charlie']['help'])
        self.assertIn('Theirs is the older one: the host needs to update.', rows['Delta']['help'])
        self.assertIn(f'build {OTHER_BUILD[:8]}, yours {BUILD[:8]}', rows['Echo']['help'])
        self.assertEqual(rows['Foxtrot']['help'], f"Mods you don't have: Alpha / {game} / Mods: Alpha (you don't have it)")
        for label, said in (('Bravo', "Bravo's room comes first now: close this menu, then Local Wireless > Rooms List"),
                            ('Alpha (you)', 'This is your own room'),
                            ('Golf', "Golf's room is full or closed for now"),
                            ('Charlie', "Can't join Charlie's room: update your OpenSmash")):
            m.go_to(label)
            m.key('ENTER')
            self.assertEqual(m.toast(), said)
        self.assertEqual(m.page()[0], 1)   # (the menu stays open)
        m.go_to('Charlie')   # (its help's second line on a line of its own)
        self.assertTrue(any('needs updating) / Yours is the older one: update OpenSmash to join.' in line for line in m.draw()))

    def test_many_rooms_paged_and_picked(self):
        """More rooms than a page: 30 at a time, More/Earlier rooms; A on one puts it first in the game's Rooms List
        (marked on its row); past 24 the game's list itself pages."""
        m, lobby = self.v3()
        seq = lobby.next(R.ROOMS)[8:12]
        lobby.rooms(seq, *[room(FAKE_IP + 1 + i, 'R%02d' % i) for i in range(40)])
        self.assertEqual(m.value_until('Rooms', lambda v: v != 'asking the lobby...'), '40, 40 you can join')
        labels = m.labels()
        self.assertIn('R29', labels)
        self.assertNotIn('R30', labels)
        self.assertEqual(m.row('More rooms')['value'], '31-40 of 40')
        self.assertEqual(m.row("Game's Rooms List shows")['value'], 'rooms 1-24 of 40 (A: next)')
        m.go_to('More rooms')
        m.key('ENTER')
        labels = m.labels()
        self.assertIn('R30', labels)
        self.assertNotIn('R29', labels)
        self.assertEqual(m.row('Earlier rooms')['value'], '1-30')
        m.go_to('R35')
        m.key('ENTER')
        self.assertEqual(m.toast(), "R35's room comes first now: close this menu, then Local Wireless > Rooms List")
        self.assertEqual(m.row('R35')['value'], '2/4 players, open - picked: first in your Rooms List')
        self.assertEqual(m.row("Game's Rooms List shows")['value'], 'rooms 1-24 of 39 (A: next)')
        m.go_to("Game's Rooms List shows")
        m.key('ENTER')
        self.assertEqual(m.row("Game's Rooms List shows")['value'], 'rooms 25-39 of 39 (A: next)')
        m.key('ENTER')
        self.assertEqual(m.row("Game's Rooms List shows")['value'], 'rooms 1-24 of 39 (A: next)')
        m.go_to('Earlier rooms')
        m.key('ENTER')
        self.assertIn('R00', m.labels())

    def test_cursor_stays_on_its_room(self):
        m, lobby = self.v3()
        lobby.rooms(lobby.next(R.ROOMS)[8:12], room(FAKE_IP + 1, 'Alpha'), room(FAKE_IP + 2, 'Bravo'), room(FAKE_IP + 3, 'Charlie'))
        m.value_until('Rooms', lambda v: v == '3, 3 you can join')
        m.go_to('Rooms')
        m.key('ENTER')
        seq = lobby.next(R.ROOMS)[8:12]
        m.go_to('Charlie')   # (in the list shown until the answer comes)
        lobby.rooms(seq, room(FAKE_IP + 3, 'Charlie'), room(FAKE_IP + 4, 'Delta'), room(FAKE_IP + 1, 'Alpha'), room(FAKE_IP + 2, 'Bravo'))
        m.value_until('Rooms', lambda v: v == '4, 4 you can join')
        self.assertEqual(m.at()['label'], 'Charlie')


class Matchmaking(MenuTest):
    """Find a match against a fake lobby: every state, the cancel, and the messages."""
    def test_states(self):
        m, lobby = self.v3()
        self.assertEqual(m.value_until('Lobby', lambda v: 'players' in v), '4 players, 3 searching')   # (the PONG's counts)
        self.assertEqual(m.at()['label'], 'Find a match')
        self.assertEqual(m.at()['value'], 'not searching')
        m.key('ENTER')
        sid = match_sent(lobby, 1)   # (a search for a room)
        self.assertEqual(m.at()['value'], 'asking the lobby...')
        self.assertEqual(m.labels()[:3], ['Lobby', 'Find a match', 'Stop searching'])
        lobby.send(R.MATCH_STATE, match_state(sid, 1, searching=2, players=5))
        self.assertRegex(m.value_until('Find a match', lambda v: v.startswith('searching')), r'^searching\.\.\. 0:0\d$')
        self.assertEqual(m.row('Lobby')['value'], '5 players, 2 searching')
        m.key('ENTER')
        self.assertEqual(m.toast_when('Searching already'), 'Searching already')
        lobby.send(R.MATCH_STATE, match_state(sid, 2, role=2, peer=FAKE_IP + 9, name=b'Bravo'))
        self.assertEqual(m.value_until('Find a match', lambda v: v.startswith('with')), 'with Bravo: they host')
        self.assertEqual(m.toast_when('Matched with Bravo: they host (their room comes first in Rooms List)'), 'Matched with Bravo: they host (their room comes first in Rooms List)')
        self.assertIn('Leave the match', m.labels())
        lobby.send(R.MATCH_STATE, match_state(sid, 2, role=2, flags=1, peer=FAKE_IP + 9, name=b'Bravo'))
        self.assertEqual(m.value_until('Find a match', lambda v: 'open' in v), 'with Bravo: their room is open')
        self.assertEqual(m.toast_when("Bravo's room is open (Local Wireless > Rooms List)"), "Bravo's room is open (Local Wireless > Rooms List)")
        self.assertIn('close this menu, then Local Wireless > Rooms List', m.row('Find a match')['help'])
        lobby.send(R.MATCH_STATE, match_state(sid, 4, role=2, peer=FAKE_IP + 9, name=b'Bravo'))
        self.assertEqual(m.value_until('Find a match', lambda v: 'left' in v), 'Bravo cancelled or left')
        self.assertEqual(m.toast_when('Matchmaking: Bravo cancelled or left'), 'Matchmaking: Bravo cancelled or left')
        self.assertNotIn('Leave the match', m.labels())
        m.go_to('Find a match')
        m.key('ENTER')   # (again: a new search)
        sid = match_sent(lobby, 1, sid)
        lobby.send(R.MATCH_STATE, match_state(sid, 2, role=1, peer=FAKE_IP + 9, name=b'Bravo'))
        self.assertEqual(m.value_until('Find a match', lambda v: v.startswith('with')), 'with Bravo: you host')
        self.assertEqual(m.toast_when('Matched with Bravo: you host (Local Wireless > Create a Room)'), 'Matched with Bravo: you host (Local Wireless > Create a Room)')
        m.go_to('Leave the match')
        m.key('ENTER')
        self.assertEqual(m.toast_when('You left the match'), 'You left the match')
        self.assertEqual(match_sent(lobby, 0), sid)
        self.assertEqual(m.row('Find a match')['value'], 'not searching')
        self.assertEqual(m.at()['label'], 'Rooms')   # (the row under the one gone)

    def test_ends_said_while_closed(self):
        m, lobby = self.v3()
        m.key('ENTER')
        sid = match_sent(lobby, 1)
        m.key('ESC')
        self.assertEqual(m.page()[0], 0)
        for state, value, said in ((3, 'no opponent found in time', 'Matchmaking: no opponent found in time'),
                                   (5, 'in one room with Bravo', 'Matchmaking: you and Bravo are in one room'),
                                   (6, 'expired: not in one room in time', 'Matchmaking: the match expired (not in one room in time)')):
            lobby.send(R.MATCH_STATE, match_state(sid, 1))
            lobby.send(R.MATCH_STATE, match_state(sid, state, role=1, peer=FAKE_IP + 9, name=b'Bravo'))
            self.assertTrue(until(lambda: m.frames(0.05) or m.toast() == said), said)   # (the menu closed: its frames go on)
            m.key('ESC')
            self.assertEqual(m.value_until('Find a match', lambda v: v != 'not searching'), value)
            m.go_to('Find a match')
            m.key('ENTER')   # (searching again)
            sid = match_sent(lobby, 1, sid)
            m.key('ESC')

    def test_stop_searching(self):
        m, lobby = self.v3()
        m.key('ENTER')
        sid = match_sent(lobby, 1)
        m.go_to('Stop searching')
        m.key('ENTER')
        self.assertEqual(m.toast_when('Search stopped'), 'Search stopped')
        self.assertEqual(match_sent(lobby, 0), sid)
        self.assertEqual(m.labels()[:3], ['Lobby', 'Find a match', 'Rooms'])


@unittest.skipUnless(HAVE_LOBBY, NO_LOBBY)
class RealLobby(MenuTest):
    """Menus against the real lobby."""
    def setUp(self):
        super().setUp()
        self.server = Server(search_for=30.0, match_for=30.0, listed_for=60.0)
        self.relay = f'127.0.0.1:{self.server.port}'

    def tearDown(self):
        super().tearDown()
        self.server.stop()

    def test_two_menus_matched(self):
        a = self.menu(self.relay, protocol=3, name='Alpha')
        b = self.menu(self.relay, protocol=3, name='Bravo')
        self.assertEqual((a.net(), b.net()), ((3, 3, 1), (3, 3, 1)))
        a.open_lobby()
        b.open_lobby()
        a.key('ENTER')
        a.value_until('Find a match', lambda v: v.startswith('searching'))
        b.key('ENTER')
        self.assertEqual(a.value_until('Find a match', lambda v: v.startswith('with')), 'with Bravo: you host')   # (Alpha waited longer)
        self.assertEqual(b.value_until('Find a match', lambda v: v.startswith('with')), 'with Alpha: they host')
        self.assertTrue(until(lambda: a.toast() == 'Matched with Bravo: you host (Local Wireless > Create a Room)'))
        b.go_to('Leave the match')
        b.key('ENTER')
        self.assertEqual(a.value_until('Find a match', lambda v: 'left' in v), 'Bravo cancelled or left')
        self.assertEqual(b.row('Find a match')['value'], 'not searching')

    def test_rooms_listed_with_why(self):
        hosts = {}
        for name, kw in (('Same', {}), ('Newer', dict(sim=SIM + 1)), ('Modded', dict(mod_set=mods((b'Alpha', 1)))),
                         ('Older', dict(build=OTHER_BUILD))):
            p = V3Player(self.server, room='menurooms', name=name, sim=kw.pop('sim', SIM), **kw)
            self.fakes.append(p)
            p.join()
            p.advertise(bytes(16 - len(name)) + name.encode())
            hosts[name] = p
        self.assertTrue(until(lambda: len(self.server.lobby.listings) == 4))
        m = self.menu(self.relay, protocol=3, room='menurooms')
        m.net()
        m.open_lobby()
        self.assertEqual(m.value_until('Rooms', lambda v: v.startswith('4')), '4, 1 you can join')
        rows = m.rows()
        got = {r['label']: r['value'] for r in rows if r['id'] >= 60}
        self.assertEqual([r['label'] for r in rows if r['id'] >= 60][0], 'Same')   # (the rooms of this game's key first)
        self.assertEqual(got, {'Same': '1/8 players, open - A: join', 'Newer': "can't join: update your OpenSmash", 'Modded': "can't join: other mods",
                               'Older': "can't join: another game version"})


class Lan(MenuTest):
    """LAN discovery (net.h): Online > Online mode > LAN (online_server.txt "lan"), and the
    Lobby page's row of the rooms heard on this network, or of the host's own room announced there.
    The beacons go to 127.0.0.1 only (the host's relay on loopback; SSBU_NET_LAN_TEST=1 for the finder),
    on a free port."""
    def test_rooms_on_this_network(self):
        lan_port = free_udp_port()
        host = self.menu(None, room='lanroom', name='Hosty', SSBU_NET_HOST=1, SSBU_NET_PORT=free_udp_port(), SSBU_NET_BIND='127.0.0.1',
                         SSBU_NET_LAN_PORT=lan_port)
        self.assertEqual(host.net(), (2, 2, 0))
        host.open_lobby()
        self.assertEqual(host.row('On this network')['value'], 'announced')
        guest = self.menu(room=None, name='Guest', args=['--online'], files={'online_server.txt': 'lan\n', 'online_name.txt': 'Guest\n'},
                          SSBU_NET_LAN_TEST=1, SSBU_NET_LAN_PORT=lan_port)
        self.assertEqual(guest.net(8), (2, 2, 0))
        guest.open_lobby()
        self.assertEqual(guest.row('Lobby')['value'], 'in a room on this network')
        self.assertEqual(guest.value_until('Rooms on this network', lambda v: v == '1'), '1')
        guest.go_to('Rooms on this network')
        guest.key('ENTER')
        self.assertEqual(guest.toast(), 'In a room on this network: Local Wireless > Rooms List')
        guest.type('3')
        self.assertEqual(guest.row('Online mode')['value'], 'LAN')
        self.assertEqual(guest.row('Netplay version')['note'], 'this network: 2')
        self.assertIn('room lanroom', guest.row('Now')['value'])

    def test_looking(self):
        guest = self.menu('lan', SSBU_NET_LAN_TEST=1, SSBU_NET_LAN_PORT=free_udp_port())
        guest.ask('net 0')   # (started)
        guest.open_lobby()
        self.assertEqual(guest.value_until('Lobby', lambda v: v == 'no room on this network yet'), 'no room on this network yet')
        self.assertEqual(guest.row('Rooms on this network')['value'], '0')

    def test_mode_saved(self):
        m = self.menu()
        m.key('ESC')
        m.type('3')
        m.go_to('Online mode')
        for _ in range(5):
            if m.row('Online mode')['value'] == 'LAN':
                break
            m.key('RIGHT')
        self.assertEqual(m.file('online_server.txt'), 'lan')
        self.assertNotIn('Lobby code', m.labels())


if __name__ == '__main__':
    unittest.main()
