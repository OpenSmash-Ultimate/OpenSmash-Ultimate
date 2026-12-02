"""The private server (tools/private_server.py): joins, the password, carrying data, introductions."""
import io
import os
import struct
import sys
import unittest
from unittest import mock

sys.path.insert(0, os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "tools"))
import private_server as ps

A, B = ("203.0.113.1", 5000), ("203.0.113.2", 6000)


def join(nonce=1, password=b"smash", name=b"Ann", build=b"b1", sim=7, mods=b"\0", version=2):
    return (b"SN" + bytes((version, ps.JOIN)) + struct.pack(">Q32s32s40s", nonce, password, name, build) +
            b"WS" + struct.pack(">I", sim) + mods + b"CV\0\1")


def answer(s, at, now=0):
    """the PING that brings the WELCOME's cookie back"""
    m = s.pending.get(at)
    if m:
        s.packet(ps.header(ps.PING) + struct.pack(">8sQQH", m.nonce, 0, m.cookie, 0), at, now)


def enter(s, packet, at, now=0):
    s.packet(packet, at, now)
    answer(s, at, now)


class PrivateServerTest(unittest.TestCase):
    def server(self, **options):
        self.sent = []
        return ps.Server(lambda data, at: self.sent.append((data, at)), log=lambda text: None, **options)

    def got(self, at, kind):
        return [d for d, to in self.sent if to == at and d[3] == kind]

    def test_room_code_matches_the_games(self):
        # (runtime/room_code.h: 6 bytes in Crockford base32)
        self.assertEqual(ps.room_code("0.0.0.0", 1), "00000-00001")
        self.assertEqual(ps.room_code("255.255.255.255", 65535), "7ZZZZ-ZZZZZ")

    def test_join_gets_an_address_and_data_is_carried(self):
        s = self.server()
        enter(s, join(1), A)
        s.packet(join(2, name=b"Bob"), B, 0)
        welcome = self.got(B, ps.WELCOME)[0]
        ip, _, flags = struct.unpack_from(">IQB", welcome, 12)
        self.assertEqual((ip, flags, welcome[25]), (ps.GATEWAY + 2, 0, 1))   # (itself only, until it answers)
        answer(s, B)
        data = ps.header(ps.DATA) + struct.pack(">IIHH", ps.GATEWAY + 1, ps.BROADCAST, 1, 1) + b"hi"
        s.packet(data, A, 1)
        self.assertEqual(self.got(B, ps.DATA), [data])
        self.assertEqual(self.got(A, ps.DATA), [])
        forged = ps.header(ps.DATA) + struct.pack(">IIHH", ps.GATEWAY + 2, ps.BROADCAST, 1, 1) + b"no"
        s.packet(forged, A, 1)
        self.assertEqual(len(self.got(B, ps.DATA)), 1)

    def test_no_password_takes_any_room_name(self):
        s = self.server()
        enter(s, join(1, password=b"smash"), A)
        enter(s, join(2, password=b"other"), B)
        self.assertEqual(len(s.members), 2)

    def test_password(self):
        s = self.server(password="kong 7")
        for wrong in (b"smash", b"kong", b"kong 77", b""):
            s.packet(join(1, password=wrong), A, 0)
        self.assertEqual(len(s.members), 0)
        self.assertIn(b"password", self.got(A, ps.REJECT)[0])
        self.assertNotIn(b"WD", self.got(A, ps.REJECT)[0])
        enter(s, join(1, password=b"kong 7"), A)
        self.assertEqual(len(s.members), 1)

    def test_refusals_stop_being_answered(self):
        s = self.server(password="x")
        for i in range(200):
            s.packet(join(i), A, 0)
        self.assertEqual(len(self.sent), ps.REFUSALS_PER_MINUTE)

    def test_another_netplay_version_is_answered(self):
        # (the launcher's Join asks with version 0 whether anyone answers)
        s = self.server(password="x")
        s.packet(join(1, version=0), A, 0)
        self.assertEqual(self.sent[0][0][:4], ps.header(ps.REJECT))

    def test_the_first_game_is_the_rooms(self):
        s = self.server()
        enter(s, join(1), A)
        for other, reason in ((join(2, build=b"b2"), 3), (join(2, sim=8), 6), (join(2, mods=b"\1abcd\1x"), 6)):
            s.packet(other, B, 0)
            self.assertEqual(self.got(B, ps.REJECT)[-1][12], reason)
        s.packet(ps.header(ps.LEAVE) + struct.pack(">Q", 1), A, 0)
        enter(s, join(2, build=b"b2"), B)
        self.assertEqual(len(s.members), 1)

    def test_eight_players_and_the_quiet_ones_go(self):
        s = self.server()
        for i in range(9):
            enter(s, join(i), ("203.0.113.9", 1000 + i))
        self.assertEqual(len(s.members), 8)
        s.sweep(ps.TIMEOUT + 1)
        self.assertEqual(len(s.members), 0)

    def test_an_unanswered_join_is_not_in_the_room(self):
        s = self.server()
        enter(s, join(1), A)
        for i in range(100):   # (made-up senders: they never see their cookie)
            s.packet(join(10 + i, build=b"b1"), ("198.51.100.1", 1000 + i), 0)
        self.assertEqual((len(s.members), len(s.pending)), (1, ps.PENDING_MOST))
        before = len(self.sent)
        data = ps.header(ps.DATA) + struct.pack(">IIHH", ps.GATEWAY + 1, ps.BROADCAST, 1, 1) + b"hi"
        s.packet(data, A, 0)
        self.assertEqual(len(self.sent), before)
        s.packet(join(2), B, 0)
        s.packet(ps.header(ps.PING) + struct.pack(">QQQH", 2, 0, 0, 0), B, 0)   # (a guessed cookie)
        self.assertNotIn(B, s.members)
        s.sweep(ps.PENDING_TIMEOUT + 1)
        self.assertEqual(len(s.pending), 0)

    def ping(self, s, at, direct, now, have=0):
        m = s.members.get(at) or s.pending[at]
        s.packet(ps.header(ps.PING) + struct.pack(">QQQHIIHBB", 1, 5, m.cookie, 0, have, 0xC0A80002, 4000, direct, 0), at, now)

    def entry(self, at):
        p = self.got(at, ps.PEERS)[-1]
        self.assertEqual(p[16], 1)
        return ps.PEER.unpack_from(p, 17)

    def test_introductions_only_when_both_allow(self):
        s = self.server(direct=True)
        enter(s, join(1), A)
        enter(s, join(2), B)
        self.assertEqual(self.got(B, ps.WELCOME)[0][24], ps.W_INTRODUCES)
        self.ping(s, A, 1, 1)
        self.ping(s, B, 0, 2)
        _, _, flags, ip, port, _, _, secret = self.entry(A)
        self.assertEqual((flags, ip, port, secret), (2, 0, 0, 0))   # (B turned them off: no address of either)
        self.assertEqual(self.entry(B)[3], 0)
        self.ping(s, B, 1, 3)
        a, b = self.entry(A), self.entry(B)
        self.assertEqual((a[2], a[4], b[4]), (1, B[1], A[1]))
        self.assertEqual(a[7], b[7])
        self.assertNotEqual(a[7], 0)

    def test_off_by_default_introduces_nobody(self):
        s = self.server()
        enter(s, join(1), A)
        enter(s, join(2), B)
        self.ping(s, A, 1, 1)
        s.sweep(2)
        self.assertEqual(self.got(A, ps.PEERS), [])

    def test_a_wrong_cookie_learns_nothing(self):
        s = self.server(direct=True)
        enter(s, join(1), A)
        s.packet(ps.header(ps.PING) + struct.pack(">QQQHIIHBB", 1, 5, 0, 0, 0, 0, 0, 1, 0), A, 1)
        self.assertEqual(self.got(A, ps.PEERS), [])

    def test_bcast_skips_the_ones_reached_directly(self):
        s = self.server(direct=True)
        c = ("203.0.113.3", 7000)
        for nonce, at in ((1, A), (2, B), (3, c)):
            enter(s, join(nonce), at)
        body = struct.pack(">IIHH", ps.GATEWAY + 1, ps.BROADCAST, 1, 1) + b"hi"
        s.packet(ps.header(ps.BCAST) + struct.pack(">BI", 1, ps.GATEWAY + 2) + body, A, 1)
        self.assertEqual(self.got(B, ps.DATA), [])
        self.assertEqual(self.got(c, ps.DATA), [ps.header(ps.DATA) + body])

    def test_settings_round_trip(self):
        import tempfile
        with tempfile.TemporaryDirectory() as d:
            path = os.path.join(d, "s.ini")
            self.assertEqual(ps.load_settings(path), {"password": "", "direct": False, "port": ps.DEFAULT_PORT})
            wanted = {"password": ' 100% "kong" ', "direct": True, "port": 40000}
            ps.save_settings(path, wanted)
            self.assertEqual(ps.load_settings(path), wanted)

    def test_router_answers_are_read_without_an_xml_parser(self):
        description = (b'<?xml version="1.0"?><root xmlns="urn:schemas-upnp-org:device-1-0"><serviceList>'
                       b'<service><serviceType>urn:schemas-upnp-org:service:Layer3Forwarding:1</serviceType>'
                       b'<controlURL>/ctl/L3F</controlURL></service>'
                       b'<service> <serviceType>urn:schemas-upnp-org:service:WANIPConnection:1</serviceType> '
                       b'<controlURL>/ctl/IP?a=1&amp;b=2</controlURL> </service></serviceList></root>')
        answer = (b'<s:Envelope><s:Body><u:GetExternalIPAddressResponse>'
                  b'<NewExternalIPAddress>203.0.113.9</NewExternalIPAddress>'
                  b'</u:GetExternalIPAddressResponse></s:Body></s:Envelope>')
        with mock.patch.object(ps.urllib.request, "urlopen", lambda *a, **k: io.BytesIO(description)):
            router = ps.Router.describe("http://192.0.2.1:5000/root.xml")
        self.assertEqual((router.control, router.service),
                         ("http://192.0.2.1:5000/ctl/IP?a=1&b=2", "urn:schemas-upnp-org:service:WANIPConnection:1"))
        with mock.patch.object(ps.urllib.request, "urlopen", lambda *a, **k: io.BytesIO(answer)):
            self.assertEqual(router.address(), "203.0.113.9")
        with mock.patch.object(ps.urllib.request, "urlopen", lambda *a, **k: io.BytesIO(b"<html/>")):
            self.assertIsNone(router.address())
            self.assertIsNone(ps.Router.describe("http://192.0.2.1:5000/root.xml"))

    def test_the_address_is_found_later_and_followed(self):
        answers = [None, "203.0.113.9", "203.0.113.9", "203.0.113.10"]
        opening = mock.Mock()
        opening.make.side_effect = lambda local: answers.pop(0)
        with mock.patch.object(ps, "local_address", lambda: "192.168.1.2"):
            known = ("192.168.1.2", 39420)
            self.assertIsNone(ps.look_again(known, 39420, opening, False))   # (the network is not up yet)
            found = ps.look_again(known, 39420, opening, False)
            self.assertEqual(found[:2], ("203.0.113.9", 39420))
            self.assertIsNone(ps.look_again(found[:2], 39420, opening, False))
            self.assertEqual(ps.look_again(found[:2], 39420, opening, False)[:2], ("203.0.113.10", 39420))
        self.assertEqual(opening.make.call_count, 4)   # (made again every time: a restarted router forgot it)


if __name__ == "__main__":
    unittest.main()
