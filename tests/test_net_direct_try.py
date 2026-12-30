"""A direct path that does not open must never cost the room (runtime/net_relay.c, "rescue"): two games' netplay clients
(tools/dev/netv3test.c) and a small lobby in here on 127.0.0.1, which introduces them to each other at an address where nobody
answers and, in the case that was seen between two home computers, hears one of them no more after the try. And what the
system does not send is said (send_failed). Made-up data only, no lobby server needed; about half a minute."""
import os
import shutil
import socket
import struct
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from test_net_client_v3 import ClientTest, HAVE_CLANG, build  # noqa: E402

JOIN, WELCOME, PING, PONG, DATA, PEERS = 1, 2, 4, 5, 6, 12


class TryLobby(threading.Thread):
    """Places, PONGs, two players' traffic and their introduction at the address `told`; mute(): the first player's connection of
    now is heard no more."""
    def __init__(self, told):
        super().__init__(daemon=True)
        self.s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.s.bind(('127.0.0.1', 0))
        self.s.settimeout(0.05)
        self.address = '127.0.0.1:%d' % self.s.getsockname()[1]
        self.told, self.players, self.muted, self.introduced, self.on = told, [], set(), None, True

    def mute(self):
        self.muted.add(self.players[0]['at'])

    def run(self):
        while self.on:
            try:
                p, at = self.s.recvfrom(65536)
            except OSError:
                continue
            if len(p) < 12 or p[:2] != b'SN' or at in self.muted:
                continue
            head, kind = p[:3], p[3]
            if kind == JOIN:
                c = next((c for c in self.players if c['nonce'] == p[4:12]), None)
                if c is None:
                    c = dict(nonce=p[4:12], ip=0x0A0D0002 + len(self.players), cookie=os.urandom(8), direct=0, joins=0)
                    self.players.append(c)
                c['joins'] += c.get('at') != at
                c['at'] = at
                self.s.sendto(head + bytes([WELCOME]) + c['nonce'] + struct.pack('>I', c['ip']) + c['cookie'] + b'\3\0', at)
                continue
            c = next((c for c in self.players if c['at'] == at), None)
            if c is None:
                continue
            other = next((o for o in self.players if o is not c), c)   # (alone: itself)
            if kind == PING:
                self.s.sendto(head + bytes([PONG]) + p[12:20] + struct.pack('>HHB', len(self.players), 1, 1), at)
                c['direct'] = p[40] & 1 if len(p) > 40 else 0
                if other is not c:
                    both = c['direct'] and other['direct']
                    if both and self.introduced is None:
                        self.introduced = time.monotonic()
                    c['version'] = c.get('version', 0) + 1
                    self.s.sendto(head + bytes([PEERS]) + c['cookie'] + struct.pack('>IB', c['version'], 1) + struct.pack('>I', other['ip']) + b'Other'.ljust(32, b'\0')
                                  + bytes([1 if both else 2]) + socket.inet_aton(self.told[0]) + struct.pack('>HIH', self.told[1], 0, 0) + b'a secret', at)
            elif kind == DATA and other is not c:
                self.s.sendto(p, other['at'])

    def close(self):
        self.on = False
        self.join()
        self.s.close()


@unittest.skipUnless(HAVE_CLANG, "needs clang on x86-64 Linux or an Apple silicon Mac, or clang-cl on Windows (deps\\llvm)")
class DirectTry(ClientTest):
    @classmethod
    def setUpClass(cls):   # (a netv3test of its own, as test_net_nat.py)
        cls.folder = tempfile.mkdtemp(prefix='netdirecttry ')
        cls.exe = build(cls.folder)

    @classmethod
    def tearDownClass(cls):
        shutil.rmtree(cls.folder, ignore_errors=True)

    def room(self, told=None, **env):
        """Two players introduced to each other at `told` (none: a port of this PC where nobody is)."""
        if told is None:
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
                s.bind(('127.0.0.1', 0))
                told = s.getsockname()
        lobby = TryLobby(told)
        lobby.start()
        self.fakes.append(lobby)
        first, second = (self.game(lobby.address, protocol=2, name=n, **env) for n in ('First', 'Second'))
        first.join()
        second.join()
        return lobby, first, second

    def talk(self, a, b, secs, stop=None):
        """a sends b a datagram every 50 ms: the longest time b heard nothing of it, to the end of the talk."""
        end = time.monotonic() + secs
        last, longest = time.monotonic(), 0.0
        while time.monotonic() < end:
            a.datagram(b.ip, b'still here')
            time.sleep(0.05)
            if b.received():
                last = time.monotonic()
                if stop and stop():
                    break
            longest = max(longest, time.monotonic() - last)
        return longest

    def said(self, game, words):
        return any(words in line for line in game.log)

    def test_a_closed_door_leaves_the_room_alone(self):
        """Nobody answers at the address told: through the lobby, before, during and after the try."""
        lobby, first, second = self.room()
        self.assertLess(self.talk(first, second, 8), 1.0, ''.join(first.log))
        self.assertIsNotNone(lobby.introduced)
        for g in (first, second):
            self.assertTrue(self.said(g, 'no direct path to'), ''.join(g.log))
            self.assertFalse(self.said(g, 'a new connection'), ''.join(g.log))
        self.assertEqual([c['joins'] for c in lobby.players], [1, 1])

    def test_the_lobby_hears_it_no_more(self):
        """After the try nothing of the first player reaches the lobby: back in time on a new connection, the same player."""
        lobby, first, second = self.room()
        self.talk(first, second, 6)
        ip = first.ip
        lobby.mute()
        longest = self.talk(first, second, 8, lambda: lobby.players[0]['joins'] > 1)
        self.assertLess(longest, 4.5, ''.join(first.log))
        self.assertTrue(self.said(first, 'a new connection'), ''.join(first.log))
        self.assertTrue(self.said(first, 'hears this game again'), ''.join(first.log))
        self.assertEqual((first.joined(first.ask('join 1'))[1], len(lobby.players)), (ip, 2))
        self.assertLess(self.talk(first, second, 1.5), 1.0, ''.join(first.log))
        self.assertLess(self.talk(second, first, 1.5), 1.0, ''.join(first.log))
        self.assertEqual((lobby.players[0]['joins'], lobby.players[0]['direct']), (2, 0))   # (once, and no more direct paths)

    def test_as_before_it_was_lost(self):
        """The same with SSBU_NET_RESCUE=0: the room's host lets it go after 6 s."""
        lobby, first, second = self.room(SSBU_NET_RESCUE=0)
        self.talk(first, second, 6)
        lobby.mute()
        self.assertGreater(self.talk(first, second, 7), 6.0, ''.join(first.log))
        self.assertEqual(lobby.players[0]['joins'], 1)

    def test_what_the_system_does_not_send_is_said(self):
        """An address the system refuses (everybody's, never asked for): said once, with the reason and no address; the room goes on."""
        lobby, first, second = self.room(('255.255.255.255', 9))
        self.assertLess(self.talk(first, second, 3), 1.0, ''.join(first.log))
        lines = [line for line in first.log if 'the system did not send' in line]
        self.assertEqual(len(lines), 1, ''.join(first.log))
        self.assertRegex(lines[0], r'to another player: error \d+')
        self.assertNotIn('255', lines[0])

    def test_unsaid_when_asked(self):
        lobby, first, second = self.room(('255.255.255.255', 9), SSBU_NET_SEND_ERRORS=0)
        self.talk(first, second, 3)
        self.assertFalse(self.said(first, 'the system did not send'), ''.join(first.log))


if __name__ == '__main__':
    unittest.main()
