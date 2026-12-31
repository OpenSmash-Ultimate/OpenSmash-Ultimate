"""Rollback netplay's netcode and link (runtime/hle_rb_net.c, runtime/hle_rb_link.c; SSBU_RB, docs/TECHNICAL.md)
through tools/dev/rbnettest.c and tools/dev/rblinktest.c, with no game. rbnettest: two to four made-up
peers run a toy fight over a link that drops, delays and reorders messages, each rolling back on its
wrong guesses; it passes when every peer's confirmed states agree frame by frame and equal a run with
every pad known - with input delays 0, 2 and 4, a peer that runs slower for a while, three and four
players through the host, a player leaving a 3- or 4-player match - and it must fail with rollbacks
turned off (the test can fail). rblinktest (Windows: the link is winsock's): the link on this PC's
loopback, listening on 127.0.0.1 only (SSBU_RB_BIND) so that no firewall asks - a waiting game found,
a game following the other to another port, strangers dropped, the host with several players.
Built with clang-cl on Windows (as tests/test_kernel_waits.py builds waittest.c), rbnettest with clang
elsewhere; skipped without one. Both from Piaka11's WindowSmash PR #103 (GPL-3.0).
The wire format itself is pinned against the exact bytes in WireFormatTests (tools/dev/rbwiretest.c).
R7, the link through the netplay relay (runtime/hle_rb_relay.c, SSBU_RB_NET=relay) through
tools/dev/rbrelaytest.c (Windows): two of them, each the game's netplay client (runtime/net_relay.c)
with the rollback link on it, trade real HELLO and PADS messages on loopback - in a private room
(one hosting its relay), in the lobby (the lobby server: tests/netproto.py) in one Local Wireless room, straight once
punched and through the lobby with direct packets blocked (SSBU_NET_TEST_BLOCK), and in the lobby
with no room shared (version 3's RB messages); players numbered by the room's order, by hand, or by
the host."""
from pathlib import Path
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
import unittest

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
sys.path.insert(0, str(ROOT / 'tests'))
import cc  # noqa: E402

if os.name == 'nt':
    HAVE_CLANG = os.path.exists(cc.CLANG) or shutil.which(cc.CLANG) is not None
else:
    HAVE_CLANG = shutil.which('clang') is not None


def build(folder, name, sources, libs=()):
    srcs = [str(ROOT / s) for s in sources]
    if os.name == 'nt':
        exe = os.path.join(folder, name + '.exe')
        cmd = [cc.CLANG, '/nologo', '/O2', *cc.LINK_FLAGS, *cc.BASE_CFLAGS, *srcs, '/Fe' + exe, '/Fo' + folder + os.sep,
               '/link', *cc.LINK_OPTIONS, *libs]
    else:
        exe = os.path.join(folder, name)
        cmd = ['clang', '-O2', '-w', *srcs, '-o', exe]
    r = subprocess.run(cmd, cwd=ROOT, capture_output=True, text=True)
    if r.returncode:
        raise AssertionError(f'{name} did not build:\n' + r.stdout + r.stderr)
    return exe


@unittest.skipUnless(HAVE_CLANG, 'needs clang-cl on Windows (deps\\llvm, or Visual Studio\'s C++ Clang tools), or clang')
class NetcodeTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.dir = tempfile.mkdtemp(prefix='rbnettest ')
        cls.exe = build(cls.dir, 'rbnettest', ['tools/dev/rbnettest.c', 'runtime/hle_rb_net.c'])

    @classmethod
    def tearDownClass(cls):
        shutil.rmtree(cls.dir, ignore_errors=True)

    def run_test(self, *args):
        return subprocess.run([self.exe, *map(str, args)], capture_output=True, text=True, timeout=300)

    def passes(self, *args):
        r = self.run_test(*args)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertRegex(r.stdout, r'frames compared with the run with all pads known: PASS\n')
        return r

    def test_two_players_each_delay(self):
        for delay in (0, 2, 4):
            with self.subTest(delay=delay):
                self.passes(delay)

    def test_a_slow_peer(self):
        """The frame advantage holds the other back while one runs slower for a while."""
        self.assertIn('(B slow)', self.passes(2, 'slow').stdout)
        self.passes(2, 'slow', 3)

    def test_a_peer_that_cannot_keep_60(self):
        """A peer at 30 to 55 frames a second: the faster game takes its pace instead of running to RBN_MAX_BACK frames ahead."""
        exe = build(self.dir, 'rbpacetest', ['tools/dev/rbpacetest.c', 'runtime/hle_rb_net.c'])
        for slow in (33.3, 25, 22, 18):
            for way in (30, 80):
                with self.subTest(slow=slow, way=way):
                    out = subprocess.run([exe, str(slow), str(way)], capture_output=True, text=True, timeout=60).stdout
                    m = re.search(r': ([\d.]+) frames past .* waited (\d+) ms .* slowed ([\d.]+) ms a frame; after it: ([\d.]+) ms', out)
                    self.assertTrue(m, out)
                    self.assertLess(float(m[1]), 4, out)
                    self.assertLess(int(m[2]), 200, out)
                    self.assertLess(float(m[4]), 0.5, out)   # (the peer back at 60: so is this game)
        out = subprocess.run([exe, '0', '30', 'hitch'], capture_output=True, text=True, timeout=60).stdout
        self.assertLess(float(re.search(r'most slowed ([\d.]+)', out)[1]), 4.1, out)

    def test_three_and_four_players(self):
        for players in (3, 4):
            for delay in (0, 2, 4):
                with self.subTest(players=players, delay=delay):
                    self.assertIn(f'{players} players', self.passes(delay, '-', players).stdout)

    def test_a_player_leaves(self):
        """The host cuts the last player off, and the players left stay the same."""
        for players in (3, 4):
            for delay in (0, 2, 4):
                with self.subTest(players=players, delay=delay):
                    self.assertIn('the last one leaves', self.passes(delay, 'leave', players).stdout)

    def test_without_rollbacks_it_fails(self):
        """The test can fail: with the wrong guesses kept, the peers go apart."""
        for args in ((2, 'norollback'), (2, 'norollback', 3)):
            with self.subTest(args=args):
                r = self.run_test(*args)
                self.assertNotEqual(r.returncode, 0, r.stdout + r.stderr)


GONE_BEFORE_FIRST_PAD = r"""
#include <stdio.h>
#include <string.h>
#include "hle_rb_net.h"
/* A player gone before its first pad (its game never started the fight): the cutoff is 0. It was taken
 * as 1, and frame 1's pad, which never comes, was waited for without end (a freeze report: the joiner at logic
 * frame 7, "player 1 is gone ... after logic frame 1" over and over). Prints what the game may do then. */
int main(void) {
    static const RbnPad none;
    RbnPad mine = none;
    mine.buttons = 1;
    rbn_reset(2, 1, 0);                        /* this game is player 2; player 1 (the host) never sends a pad */
    for (uint32_t f = 1; f <= 7; f++) rbn_local(f, mine);
    printf("before: can run 9 %d, known %d\n", rbn_can_run(9), rbn_gone_known(0));
    rbn_gone(0, 1, 7);                         /* (what the old code did: cut after 1) */
    printf("cut after 1: can run 9 %d, known %d\n", rbn_can_run(9), rbn_gone_known(0));
    rbn_gone(0, 0, 7);                         /* cut at 0 */
    int guessed = 1;
    RbnPad p1 = rbn_get(0, 1, &guessed);
    printf("cut at 0: can run 9 %d, known %d, after %u, pad 1 none %d guessed %d\n", rbn_can_run(9), rbn_gone_known(0),
           rbn_gone_after(0), rbn_same(&p1, &none), guessed);
    RbnPad late = none;
    late.buttons = 2;
    rbn_remote(0, 1, late);                    /* a pad that comes after all: none stays (every game alike) */
    p1 = rbn_get(0, 1, &guessed);
    printf("late pad: none %d, confirmed %u\n", rbn_same(&p1, &none), rbn_confirmed());
    rbn_reset(2, 1, 0);
    printf("next match: known %d, after %u\n", rbn_gone_known(0), rbn_gone_after(0));
    return 0;
}
"""


@unittest.skipUnless(HAVE_CLANG, 'needs clang-cl on Windows (deps\\llvm, or Visual Studio\'s C++ Clang tools), or clang')
class GoneBeforeFirstPadTests(unittest.TestCase):
    def test_a_player_gone_before_its_first_pad_is_not_waited_for(self):
        folder = tempfile.mkdtemp(prefix='rbn gone ')
        try:
            src = os.path.join(folder, 'gone.c')
            with open(src, 'w', encoding='utf-8') as f:
                f.write(GONE_BEFORE_FIRST_PAD)
            if os.name == 'nt':
                exe = os.path.join(folder, 'gone.exe')
                cmd = [cc.CLANG, '/nologo', '/O2', *cc.LINK_FLAGS, *cc.BASE_CFLAGS, '/I', str(ROOT / 'runtime'), src,
                       str(ROOT / 'runtime/hle_rb_net.c'), '/Fe' + exe, '/Fo' + folder + os.sep, '/link', *cc.LINK_OPTIONS]
            else:
                exe = os.path.join(folder, 'gone')
                cmd = ['clang', '-O2', '-w', '-I', str(ROOT / 'runtime'), src, str(ROOT / 'runtime/hle_rb_net.c'), '-o', exe]
            r = subprocess.run(cmd, cwd=ROOT, capture_output=True, text=True)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            out = subprocess.run([exe], capture_output=True, text=True, timeout=60).stdout.splitlines()
            self.assertEqual(out, ["before: can run 9 0, known 0",
                                   "cut after 1: can run 9 0, known 0",   # (frame 1's pad never comes: waited for)
                                   "cut at 0: can run 9 1, known 1, after 1, pad 1 none 1 guessed 0",
                                   "late pad: none 1, confirmed 7",
                                   "next match: known 0, after 0"])
        finally:
            shutil.rmtree(folder, ignore_errors=True)


@unittest.skipUnless(HAVE_CLANG, 'needs clang-cl on Windows (deps\\llvm, or Visual Studio\'s C++ Clang tools), or clang')
class WireFormatTests(unittest.TestCase):
    """The wire format itself (tools/dev/rbwiretest.c): sizes and field offsets, the exact little-endian
    bytes of every message, and the round trips through them - whatever this PC's long is (Windows
    x86-64's 4 bytes, the Linux port's 8), and no game."""
    @classmethod
    def setUpClass(cls):
        cls.dir = tempfile.mkdtemp(prefix='rbwiretest ')
        cls.exe = build(cls.dir, 'rbwiretest', ['tools/dev/rbwiretest.c', 'runtime/hle_rb_net.c'])

    @classmethod
    def tearDownClass(cls):
        shutil.rmtree(cls.dir, ignore_errors=True)

    def test_the_wire(self):
        r = subprocess.run([self.exe], capture_output=True, text=True, timeout=60)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        self.assertIn('wire test: PASS', r.stdout)


@unittest.skipUnless(os.name == 'nt' and HAVE_CLANG, 'the link is winsock\'s: Windows, with clang-cl')
class LinkTests(unittest.TestCase):
    def test_loopback(self):
        with tempfile.TemporaryDirectory(prefix='rblinktest ') as folder:
            exe = build(folder, 'rblinktest', ['tools/dev/rblinktest.c', 'runtime/hle_rb_link.c'],
                        ['ws2_32.lib', 'ole32.lib', 'oleaut32.lib'])
            env = {**os.environ, 'SSBU_RB_BIND': '127.0.0.1'}
            env.pop('SSBU_RB_UPNP', None)   # (the router left alone)
            r = subprocess.run([exe], capture_output=True, text=True, timeout=120, env=env)
            self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
            self.assertIn('link test: PASS', r.stdout)
            self.assertIn('UPnP off', r.stderr)


@unittest.skipUnless(os.name == 'nt' and HAVE_CLANG, 'the rollback build is Windows\'s: Windows, with clang-cl')
class RelayLinkTests(unittest.TestCase):
    """Two games' rollback links through the netplay relay (rbrelaytest: net_relay.c + hle_rb_relay.c)."""
    @classmethod
    def setUpClass(cls):
        cls.dir = tempfile.mkdtemp(prefix='rbrelaytest ')
        srcs = [str(ROOT / s) for s in ('tools/dev/rbrelaytest.c', 'runtime/hle_rb_relay.c', 'runtime/hle_rb_link.c', 'runtime/hle_rb_net.c')]
        cls.exe = os.path.join(cls.dir, 'rbrelaytest.exe')
        cmd = [cc.CLANG, '/nologo', '/O1', *cc.LINK_FLAGS, *cc.CFLAGS, *srcs, '/Fe' + cls.exe, '/Fo' + cls.dir + os.sep, '/link', *cc.LINK_OPTIONS]
        r = subprocess.run(cmd, cwd=ROOT, capture_output=True, text=True)
        if r.returncode:
            raise AssertionError('rbrelaytest did not build:\n' + r.stdout + r.stderr)

    @classmethod
    def tearDownClass(cls):
        shutil.rmtree(cls.dir, ignore_errors=True)

    def setUp(self):
        self.games = []

    def tearDown(self):
        for g in self.games:
            g.close()

    def game(self, relay, **kw):
        from test_net_client_v3 import Game
        g = Game(self.exe, relay, **kw)
        self.games.append(g)
        return g

    def both(self, a, b, line, wait):
        """The same command to both at once (each waits for the other); their answers."""
        a.send(line)
        b.send(line)
        return a.answer(wait + 10), b.answer(wait + 10)

    def logs(self, *games):
        return ''.join(f'--- {g.name}:\n' + ''.join(g.log) for g in games)

    def stats(self, g):
        keys = ('out_data', 'out_lobby', 'in_direct', 'in_relayed', 'in_lobby', 'sent', 'received', 'dropped')
        return dict(zip(keys, map(int, g.ask('stats').split()[1:])))

    def play(self, a, b, who_a, who_b, players=2, numbers=None):
        """Open both links, number them (the room's order), shake hands: the hello answers."""
        for g, who in ((a, who_a), (b, who_b)):
            self.assertEqual(g.ask(f'open {who} {players}'), 'open 1', self.logs(g))
        if numbers is not None:
            got = self.both(a, b, 'number 10', 10)
            self.assertEqual(got, tuple(f'number {n}' for n in numbers), self.logs(a, b))
        got = self.both(a, b, 'hello 20', 20)
        self.assertTrue(all(x.startswith('hello OK') for x in got), (got, self.logs(a, b)))
        return got

    def pads(self, a, b, frames=3000):
        """PADS of frames 1..frames both ways, each pad checked, every one acknowledged."""
        got = self.both(a, b, f'pads {frames} 30', 30)
        for x in got:
            self.assertTrue(x.startswith(f'pads OK {frames} 0 '), (got, self.logs(a, b)))

    def lobby_room(self, server, host, guest):
        """host makes a Local Wireless room, guest joins it (as test_net_client_v3's direct test)."""
        import secrets
        import netproto as R
        from netproto import info_of, until
        session = secrets.token_bytes(16)
        host.ldn(R.BROADCASTS[0], R.LM_ADVERTISE, info_of(session, host.ip))
        self.assertTrue(until(lambda: session in server.lobby.listings))
        guest.ldn(host.ip, R.LM_JOIN, session + b'Guest'.ljust(32, b'\0') + b'\0\0')
        host.ldn(R.BROADCASTS[0], R.LM_ADVERTISE, info_of(session, host.ip, [guest.ip]))
        host.ldn(guest.ip, R.LM_ACCEPT, info_of(session, host.ip, [guest.ip]))
        self.assertTrue(until(lambda: guest.ip in server.lobby.listings[session].nodes))

    def lobby_pair(self, **more):
        from netproto import need_lobby
        need_lobby()
        from test_ssbu_relay import Server
        server = Server()
        self.addCleanup(server.stop)
        relay = f'127.0.0.1:{server.port}'
        host = self.game(relay, protocol=3, room='rbroom', name='Host', **more)
        host.join()
        guest = self.game(relay, protocol=3, room='rbroom', name='Guest', **more)
        guest.join()
        self.assertLess(host.ip, guest.ip)   # (the lobby hands addresses out in turn)
        return server, host, guest

    def test_another_message_version(self):
        """A room that lets every OpenSmash in: a game whose HERE names another message version is not waited for, and
        which side is older is known; once it names this game's (updated), it is heard as any other."""
        from test_net_client_v3 import free_udp_port, until
        port = free_udp_port()
        host = self.game(None, name='Host', SSBU_NET_HOST=1, SSBU_NET_PORT=port, SSBU_NET_BIND='127.0.0.1')
        host.join()
        guest = self.game(f'127.0.0.1:{port}', name='Guest')
        guest.join()
        self.assertEqual(host.ask(f'online 0 {guest.ip}'), 'online 1 0', self.logs(host))
        self.assertEqual(guest.ask(f'online 1 {host.ip}'), 'online 1 1', self.logs(guest))

        def heard(g, other, want):
            self.assertTrue(until(lambda: g.ask(f'heard {other.ip}') == want, 5), (want, g.ask(f'heard {other.ip}'), self.logs(host, guest)))
        for g, other, version in ((host, guest, 15), (guest, host, 14), (host, guest, 15)):
            self.assertEqual(g.ask(f'here {other.ip} {version}'), 'ok')
        heard(guest, host, 'heard 0 15')
        heard(host, guest, 'heard 0 14')
        before = self.stats(host)['in_relayed']
        self.assertEqual(guest.ask(f'greet {host.ip} 14'), 'ok')   # (its HELLO too: 0.6.3 says it every 16 ms)
        self.assertTrue(until(lambda: self.stats(host)['in_relayed'] > before, 5), self.logs(host, guest))
        heard(host, guest, 'heard 0 14')
        self.assertEqual(guest.ask(f'here {host.ip} 15'), 'ok')
        heard(host, guest, 'heard 1 0')

    def test_private_room(self):
        """A private room's relay in the host's game: numbered by the room's order (the host's game first),
        every message through the relay (a private room has no direct paths)."""
        from test_net_client_v3 import free_udp_port
        port = free_udp_port()
        host = self.game(None, name='Host', SSBU_NET_HOST=1, SSBU_NET_PORT=port, SSBU_NET_BIND='127.0.0.1')
        host.join()
        guest = self.game(f'127.0.0.1:{port}', name='Guest')
        self.assertEqual(guest.join()[4], 2)   # (two members)
        self.assertEqual(self.play(host, guest, 'auto', 'auto', numbers=(0, 1)), ('hello OK 0', 'hello OK 1'))
        self.pads(host, guest)
        for g in (host, guest):
            st = self.stats(g)
            self.assertGreater(st['in_relayed'], 40, st)
            self.assertEqual((st['in_direct'], st['in_lobby'], st['out_lobby']), (0, 0, 0), st)
            self.assertIn("[rb] link: the room's players by address: 10.13.0.2, 10.13.0.3", ''.join(g.log))

    def test_online_match_numbers(self):
        """SSBU_RB_NET=online: the link opens with no number; an Online match's set-up numbers it (player 1 the
        gathering's owner) with the other game's address, then the handshake and the pads go as in a room, and
        the match's end forgets the number."""
        from test_net_client_v3 import free_udp_port
        port = free_udp_port()
        host = self.game(None, name='Host', SSBU_NET_HOST=1, SSBU_NET_PORT=port, SSBU_NET_BIND='127.0.0.1')
        host.join()
        guest = self.game(f'127.0.0.1:{port}', name='Guest')
        guest.join()
        self.assertEqual(host.ask(f'online 0 {guest.ip}'), 'online 1 0', self.logs(host))
        self.assertEqual(guest.ask(f'online 1 {host.ip}'), 'online 1 1', self.logs(guest))
        got = self.both(host, guest, 'hello 20', 20)
        self.assertEqual(got, ('hello OK 0', 'hello OK 1'), self.logs(host, guest))
        self.pads(host, guest)
        self.assertIn("[rb] link: an Online match's players: this game, ", ''.join(host.log))
        self.assertEqual(host.ask('offline'), 'offline -1')

    def test_match_said(self):
        """What a game says of the match it sets up reaches the other one at once, is no message of the match itself, and
        a game of another version is not listened to."""
        from test_net_client_v3 import free_udp_port
        port = free_udp_port()
        host = self.game(None, name='Host', SSBU_NET_HOST=1, SSBU_NET_PORT=port, SSBU_NET_BIND='127.0.0.1')
        host.join()
        guest = self.game(f'127.0.0.1:{port}', name='Guest')
        guest.join()
        self.assertEqual(host.ask(f'online 0 {guest.ip}'), 'online 1 0', self.logs(host))
        self.assertEqual(guest.ask(f'online 1 {host.ip}'), 'online 1 1', self.logs(guest))
        self.assertEqual(guest.ask(f'said {host.ip}'), 'said 0')
        def said(want):
            for _ in range(50):
                got = guest.ask(f'said {host.ip}')
                if got == want: break
                time.sleep(0.05)
            self.assertEqual(got, want, self.logs(host, guest))
        guest.ask(f'match {host.ip} 16 0 0 2 1 3000000000')   # (this game's own version is 16 from here on)
        self.assertEqual(host.ask(f'match {guest.ip} 16 0 0 2 0 3000000000'), 'ok')
        said('said 1 0 0 2 0 3000000000')
        self.assertEqual(guest.ask(f'heard {host.ip}'), 'heard 1 0')
        self.assertEqual(host.ask(f'match {guest.ip} 16 1 1 3 0 7'), 'ok')
        said('said 1 1 1 3 0 7')
        self.assertEqual(host.ask(f'match {guest.ip} 15 0 0 2 0 9'), 'ok')
        time.sleep(0.3)
        said('said 1 1 1 3 0 7')
        self.assertEqual(guest.ask(f'heard {host.ip}'), 'heard 1 15')
        self.assertEqual(self.both(host, guest, 'hello 20', 20), ('hello OK 0', 'hello OK 1'), self.logs(host, guest))

    def test_recent_peers(self):
        """The players the game's sockets sent to lately (Pia's in an Online match): most recent first, the lobby's
        own addresses (10.13.0.1, Pia's second NAT check server 10.13.255.254, the broadcast) and this game left out."""
        from test_net_client_v3 import free_udp_port
        port = free_udp_port()
        g = self.game(None, name='Host', SSBU_NET_HOST=1, SSBU_NET_PORT=port, SSBU_NET_BIND='127.0.0.1')
        g.join()
        for ip in (0x0A0D0001, 0x0A0DFFFE, 0x0A0DFFFF, 0x0A0D0005, 0x0A0D0007, g.ip, 0x0A0D0005, 0xC0A80001):
            self.assertEqual(g.ask(f'note {ip}'), 'ok')
        self.assertEqual(g.ask('recent 30000'), f'recent 2 {0x0A0D0005} {0x0A0D0007}')

    def test_lobby_room_direct(self):
        """In one Local Wireless room of the lobby: numbered by address; the messages through the lobby
        introduce the two games, which then send straight to each other."""
        server, host, guest = self.lobby_pair()
        self.lobby_room(server, host, guest)
        self.play(host, guest, 'auto', 'auto', numbers=(0, 1))
        for g in (host, guest):
            self.assertEqual(g.peers(8, 1)[0], 1, self.logs(host, guest))   # (punched through)
        self.pads(host, guest)
        for g in (host, guest):
            st = self.stats(g)
            self.assertGreater(st['in_direct'], 40, st)
            self.assertLess(st['in_lobby'] + st['out_lobby'], 20, st)   # (a room's player: no RB, but the hellos before the host is known)

    def test_lobby_room_blocked(self):
        """The same with every direct packet dropped (as a router that lets nothing through): all of it
        through the lobby, delivered all the same."""
        server, host, guest = self.lobby_pair(SSBU_NET_TEST_BLOCK=0, SSBU_NET_TEST_NAT=1)
        self.lobby_room(server, host, guest)
        self.play(host, guest, 'auto', 'auto', numbers=(0, 1))
        self.pads(host, guest)
        for g in (host, guest):
            st = self.stats(g)
            self.assertEqual(g.peers()[0], 0)
            self.assertGreater(st['in_relayed'], 40, st)
            self.assertEqual(st['in_direct'], 0, st)
            self.assertLess(st['in_lobby'] + st['out_lobby'], 20, st)

    def test_lobby_code_no_room(self):
        """Players of one lobby code (version 3) in no room together: the host by hand, the joiner numbered
        by the host; the messages go as the lobby's RB."""
        server, host, guest = self.lobby_pair()
        self.assertEqual(self.play(host, guest, '0', '-1'), ('hello OK 0', 'hello OK 1'))
        self.pads(host, guest)
        for g in (host, guest):
            st = self.stats(g)
            self.assertGreater(st['in_lobby'], 40, st)
            self.assertGreater(st['out_lobby'], 40, st)
            self.assertEqual((st['in_direct'], st['in_relayed']), (0, 0), st)
        self.assertGreater(server.lobby.counts['rollback relayed'], 80)


if __name__ == '__main__':
    unittest.main()
