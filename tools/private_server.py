#!/usr/bin/env python3
"""A private server: an always-on room for friends, on any computer with Python 3.8+ (no game needed).

It does what a hosting game's relay does (runtime/net_relay.c, relay_packet: netplay protocol 2), for one room:
  - friends paste its room code under Host / Join > Join; one of them creates a Local Wireless room in the game,
    the others pick it from Rooms List;
  - a password, when set: games must give it (it is the game's room name) or are refused. It is not encrypted;
  - direct connections, off unless turned on here: it introduces the players to each other (PEERS) and their games
    send straight to each other where their routers allow. They then see each other's internet addresses; a player
    with Direct connections off in the game is introduced to nobody.

Run it with no arguments: the first start asks for the settings (saved in private_server.ini beside this file) and
shows the room code. --no-menu: no questions and no typed commands (a service, a computer with no screen).
The room code contains the server's internet address.
"""
import argparse
import atexit
import configparser
import hmac
import os
import re
import secrets
import signal
import socket
import struct
import sys
import threading
import time
import urllib.request
from urllib.parse import urljoin

PROTOCOL = 2
JOIN, WELCOME, REJECT, PING, PONG, DATA, MEMBERS, LEAVE = range(1, 9)
PEERS, BCAST = 12, 13
W_INTRODUCES = 2
NAME_LEN, BUILD_LEN = 32, 40
JOIN_SIZE = 4 + 8 + 2 * NAME_LEN + BUILD_LEN
PING_EXT_SIZE = 4 + 8 + 8 + 8 + 2 + 4 + 4 + 2 + 1 + 1
MODS_MAX, MOD_NAME = 32, 31
ROOM_MEMBERS = 8
TIMEOUT = 10.0
PEERS_GAP = 0.25
REFUSALS_PER_MINUTE = 60       # refusals sent to one address before it is ignored for the rest of the minute
PENDING_TIMEOUT = 5.0          # a JOIN whose WELCOME was not answered is forgotten
PENDING_MOST = 32
LEASE = 3600                   # seconds of the router's port mapping
CHECK = 300                    # how often the mapping is made again and the address looked at
RETRY = 15                     # the same while there is no internet address yet
GATEWAY, BROADCAST = 0x0A0D0001, 0x0A0DFFFF
DEFAULT_PORT = 39420
PEER = struct.Struct(">I32sBIHIHQ")
CODE_DIGITS = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"


def header(kind):
    return b"SN" + bytes((PROTOCOL, kind))


def room_code(ip, port):
    """runtime/room_code.h's room_code_of"""
    value = int.from_bytes(socket.inet_aton(ip), "big") << 16 | port
    text = "".join(CODE_DIGITS[value >> shift & 31] for shift in range(45, -1, -5))
    return text[:5] + "-" + text[5:]


def password_ok(text):
    """what the launchers accept (OpenSmash.Core.PrivatePlay.PasswordOk)"""
    return len(text) <= NAME_LEN and all(" " <= c <= "~" for c in text)


def c_string(raw):
    return raw.split(b"\0", 1)[0]


def printable(raw):
    return "".join(c if c.isprintable() else "?" for c in c_string(raw).decode("utf-8", "replace"))


def mod_set_size(block):
    """the length of the mod set at the start of block, or -1 when it is not one"""
    if not block or block[0] > MODS_MAX:
        return -1
    end = 1
    for _ in range(block[0]):
        if end + 5 > len(block) or block[end + 4] > MOD_NAME or end + 5 + block[end + 4] > len(block):
            return -1
        end += 5 + block[end + 4]
    return end


def mod_hashes(block):
    found, at = [], 1
    for _ in range(block[0]):
        found.append(block[at:at + 4])
        at += 5 + block[at + 4]
    return sorted(found)


def join_tail(p):
    """a JOIN's 'W' 'S', simulation version and mod set: (sim, mods), or None"""
    if len(p) < JOIN_SIZE + 7 or p[JOIN_SIZE:JOIN_SIZE + 2] != b"WS":
        return None
    rest = p[JOIN_SIZE + 6:]
    size = mod_set_size(rest)
    if size <= 0:
        return None
    return struct.unpack_from(">I", p, JOIN_SIZE + 2)[0], rest[:size]


class Member:
    def __init__(self, at, nonce, ip, name, now):
        self.at, self.nonce, self.ip, self.name, self.seen = at, nonce, ip, name, now
        self.cookie = secrets.randbits(64)
        self.game = None                       # its (build, sim and mods or None)
        self.ext = False                       # its PINGs say it can connect directly (and it echoed the cookie)
        self.direct = False                    # ...and its player allows it
        self.lan, self.mapped = (0, 0), 0      # its address on its own network; the port its router maps to it
        self.have = 0                          # the version of the last PEERS it got
        self.version, self.sent, self.sent_at = 0, None, 0.0


class Server:
    """The room. send(bytes, address) sends; every method runs with the lock held by the caller.
    A JOIN only makes a pending player: it is in the room once a PING brings back the cookie of its WELCOME, which
    proves the address is its own (nothing of the room is sent to a made-up one)."""

    def __init__(self, send, password="", direct=False, log=print):
        self.send, self.password, self.direct, self.log = send, password, direct, log
        self.members = {}                      # address -> Member, in the room
        self.pending = {}                      # address -> Member, WELCOME not answered yet
        self.game = None                       # the first member's (build, sim, mods): the others are held to it
        self.secrets = {}                      # frozenset of two nonces -> the pair's secret
        self.refused = {}                      # host -> (minute, count)

    def clear(self):
        """every player is forgotten: their games notice within 10 s and join again (new settings apply)"""
        self.members.clear()
        self.pending.clear()
        self.secrets.clear()
        self.game = None

    def drop(self, at, why="left"):
        gone = self.members.pop(at, None)
        if gone is None:
            return
        self.log(f"{gone.name} {why} ({len(self.members)} in the room)")
        self.secrets = {pair: s for pair, s in self.secrets.items() if gone.nonce not in pair}
        if not self.members:
            self.game = None
        self.tell_members()

    def member_list(self):
        return bytes((len(self.members),)) + b"".join(
            struct.pack(">I32s", m.ip, m.name.encode()[:NAME_LEN]) for m in self.members.values())

    def tell_members(self):
        packet = header(MEMBERS) + self.member_list()
        for m in self.members.values():
            self.send(packet, m.at)

    def sweep(self, now):
        for at, m in list(self.pending.items()):
            if now - m.seen > PENDING_TIMEOUT:
                del self.pending[at]
        for at, m in list(self.members.items()):
            if now - m.seen > TIMEOUT:
                self.drop(at, "went quiet")
        if self.direct:
            for m in list(self.members.values()):
                self.sync(m, now)

    def reject(self, at, nonce, reason, why, now, detail=b""):
        """refusals are limited by address: they answer packets whose sender is not proven"""
        minute = int(now // 60)
        seen, count = self.refused.get(at[0], (minute, 0))
        count = count + 1 if seen == minute else 1
        if len(self.refused) > 4096:
            self.refused.clear()
        self.refused[at[0]] = (minute, count)
        if count > REFUSALS_PER_MINUTE:
            return
        if count == 1:
            self.log(f"refused a game: {why}")
        self.send(header(REJECT) + nonce + bytes((reason,)) + why.encode()[:63].ljust(64, b"\0") + detail, at)

    def packet(self, p, at, now):
        if len(p) < 4 or p[:2] != b"SN":
            return
        if p[2] != PROTOCOL:   # (only to a whole JOIN: no small packet gets a bigger answer)
            if p[3] == JOIN and len(p) >= 4 + 8 + 2 * NAME_LEN:
                self.reject(at, p[4:12], 2, f"different netplay version (relay {PROTOCOL}, you {p[2]})", now)
            return
        kind, m = p[3], self.members.get(at)
        if kind == JOIN:
            self.join(p, at, now)
        elif kind == PING:
            if len(p) < 28:
                return
            if m is None:
                m = self.pending.get(at)
                if m is None or struct.unpack_from(">Q", p, 20)[0] != m.cookie or not self.admit(m, now):
                    return
            m.seen = now
            self.send(header(PONG) + p[12:20] + struct.pack(">HHB", len(self.members), 0, 0), at)
            if self.direct:
                self.ping_extra(m, p, now)
        elif m is None:
            return
        elif kind == LEAVE:
            self.drop(at)
        elif kind == DATA:
            if len(p) < 16:
                return
            m.seen = now
            src, dst = struct.unpack_from(">II", p, 4)
            if src != m.ip:   # (only from its own address)
                return
            for other in self.members.values():
                if other is not m and dst in (other.ip, BROADCAST, 0xFFFFFFFF):
                    self.send(p, other.at)
        elif kind == BCAST and self.direct:   # (a broadcast some players got directly: the rest get it from here)
            if len(p) < 5 or len(p) < 5 + 4 * p[4] + 12:
                return
            m.seen = now
            skip = struct.unpack_from(">%dI" % p[4], p, 5)
            body = p[5 + 4 * p[4]:]
            if struct.unpack_from(">I", body)[0] != m.ip:
                return
            for other in self.members.values():
                if other is not m and other.ip not in skip:
                    self.send(header(DATA) + body, other.at)

    def refusal(self, game):
        """why a game cannot join the room as it is now: (reason, words), or None"""
        if len(self.members) >= ROOM_MEMBERS:
            return 1, "the room is full (8 players)"
        if not self.game:
            return None
        (first_build, first), (build, tail) = self.game, game
        if build != first_build:
            return 3, "this room has another game version"
        if first and tail and tail[0] != first[0]:
            return 6, "this room has another OpenSmash version"
        if first and tail and mod_hashes(tail[1]) != mod_hashes(first[1]):
            return 6, "this room runs other mods"
        return None

    def refuse(self, at, nonce, why, now):
        reason, words = why
        detail = b""
        if self.game and len(self.members) < ROOM_MEMBERS:   # (the room's game, for the refused one to compare)
            build, first = self.game
            detail = b"WD" + build + struct.pack(">IB", first[0] if first else 0, 1 if first else 0) + (first[1] if first else b"")
        self.reject(at, nonce, reason, words, now, detail)

    def admit(self, m, now):
        """a pending player has answered: into the room, unless it changed meanwhile"""
        del self.pending[m.at]
        why = self.refusal(m.game)
        if why:
            self.refuse(m.at, m.nonce, why, now)
            return False
        if not self.members:
            self.game = m.game
        self.members[m.at] = m
        self.log(f"{m.name} joined ({len(self.members)} in the room)")
        self.tell_members()
        return True

    def welcome(self, m):
        flags = W_INTRODUCES if self.direct else 0
        own = bytes((1,)) + struct.pack(">I32s", m.ip, m.name.encode()[:NAME_LEN])
        names = self.member_list() if m.at in self.members else own
        self.send(header(WELCOME) + m.nonce + struct.pack(">IQB", m.ip, m.cookie, flags) + names, m.at)

    def join(self, p, at, now):
        if len(p) < JOIN_SIZE:
            return
        nonce = p[4:12]
        given = c_string(p[12:12 + NAME_LEN])
        name = printable(p[12 + NAME_LEN:12 + 2 * NAME_LEN])
        build = p[12 + 2 * NAME_LEN:JOIN_SIZE]
        if self.password and not hmac.compare_digest(given, self.password.encode()):
            self.reject(at, nonce, 1, "wrong or missing password", now)
            return
        m = self.members.get(at)
        if m is not None and m.nonce != nonce:   # (a new game from the same place)
            self.drop(at, "restarted")
            m = None
        if m is None:   # (a member coming back from a new place: it proves it again)
            for old_at, old in list(self.members.items()):
                if old.nonce == nonce:
                    self.drop(old_at, "changed address")
                    break
            m = self.pending.get(at)
            if m is not None and m.nonce != nonce:
                m = None
        if m is None:
            game = (build, join_tail(p))
            why = self.refusal(game)
            if why:
                self.refuse(at, nonce, why, now)
                return
            while len(self.pending) >= PENDING_MOST:
                del self.pending[next(iter(self.pending))]
            used = {other.ip for other in list(self.members.values()) + list(self.pending.values())}
            ip = next(a for a in range(GATEWAY + 1, GATEWAY + 2 + ROOM_MEMBERS + PENDING_MOST) if a not in used)
            self.pending[at] = m = Member(at, nonce, ip, name, now)
            m.game = game
        m.seen = now
        self.welcome(m)

    # ---- direct connections ------------------------------------------------------------
    def ping_extra(self, m, p, now):
        if len(p) < PING_EXT_SIZE or struct.unpack_from(">Q", p, 20)[0] != m.cookie:   # (the address is real)
            return
        have, lan_ip, lan_port, flags, _ = struct.unpack_from(">IIHBB", p, 30)
        mapped = struct.unpack_from(">H", p, PING_EXT_SIZE + 2)[0] if p[PING_EXT_SIZE:PING_EXT_SIZE + 2] == b"NP" and len(p) >= PING_EXT_SIZE + 4 else 0
        changed = (not m.ext, m.direct, m.lan, m.mapped) != (False, bool(flags & 1), (lan_ip, lan_port), mapped)
        m.ext, m.direct, m.lan, m.mapped, m.have = True, bool(flags & 1), (lan_ip, lan_port), mapped, have
        if changed:
            for other in self.members.values():
                self.sync(other, now)
        else:
            self.sync(m, now)

    def peers_of(self, m):
        entries = []
        for other in sorted(self.members.values(), key=lambda o: o.ip):
            if other is m:
                continue
            secret, public, lan = 0, (0, 0), (0, 0)
            if m.ext and m.direct and other.ext and other.direct:
                pair = frozenset((m.nonce, other.nonce))
                secret = self.secrets.get(pair) or self.secrets.setdefault(pair, secrets.randbits(64) | 1)
                public = (int.from_bytes(socket.inet_aton(other.at[0]), "big"), other.at[1])
                if other.at[0] == m.at[0]:   # (behind the same router: its address there too)
                    if all(other.lan) and other.lan != public:
                        lan = other.lan
                else:   # (behind another: its mapped or own port, where a mapping or a port-keeping router lets it in)
                    own = other.mapped or other.lan[1]
                    if own and own != other.at[1]:
                        lan = (0, own)
            flags = 1 if secret else (0 if other.direct else 2) if other.ext else 4
            entries.append(PEER.pack(other.ip, other.name.encode()[:NAME_LEN], flags, *public, *lan, secret))
        return entries

    def sync(self, m, now):
        """m is sent the room's other players when they changed, or its game did not get them"""
        if not m.ext or now - m.sent_at < PEERS_GAP:
            return
        entries = self.peers_of(m)
        body = b"".join(entries)
        if body == m.sent and m.have == m.version:
            return
        if body == m.sent and now - m.sent_at < 1.0:
            return
        if body != m.sent:
            m.version, m.sent = (m.version + 1) & 0xFFFFFFFF or 1, body
        m.sent_at = now
        self.send(header(PEERS) + struct.pack(">QIB", m.cookie, m.version, len(entries)) + body, m.at)


# ---- the server's own address: the router (UPnP), else STUN -----------------------------
def local_address():
    """the address this computer goes out on (no packet is sent)"""
    try:
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
            s.connect(("8.8.8.8", 53))
            return s.getsockname()[0]
    except OSError:
        return None


def reachable(ip):
    """an internet address: not private and not carrier-grade NAT"""
    try:
        a, b = socket.inet_aton(ip)[:2]
    except (OSError, TypeError):
        return False
    return not (a in (0, 10, 127) or (a == 172 and b & 0xF0 == 16) or (a == 192 and b == 168) or
                (a == 100 and b & 0xC0 == 64) or (a == 169 and b == 254))


def xml_value(text, tag):
    """the text of the first <tag> (any namespace prefix), or "". By pattern, not an XML parser: some systems' Python
    comes without one (OpenWrt's)"""
    found = re.search(rf"<(?:[\w.-]+:)?{tag}(?:\s[^<>]*)?>([^<]*)<", text)
    return found.group(1).strip().replace("&amp;", "&") if found else ""


class Router:
    """UPnP: the router's WAN connection service, found by SSDP, asked by SOAP."""

    def __init__(self, control, service):
        self.control, self.service = control, service

    @staticmethod
    def find(wait=2.0):
        ask = ("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 1\r\n"
               "ST: urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\n\r\n").encode()
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
            local = local_address()
            if local:
                s.setsockopt(socket.IPPROTO_IP, socket.IP_MULTICAST_IF, socket.inet_aton(local))
            s.settimeout(wait)
            s.sendto(ask, ("239.255.255.250", 1900))
            end = time.monotonic() + wait
            while time.monotonic() < end:
                reply, _ = s.recvfrom(4096)
                for line in reply.decode("latin-1").splitlines():
                    key, _, value = line.partition(":")
                    if key.strip().lower() == "location" and value.strip().lower().startswith("http://"):
                        try:
                            found = Router.describe(value.strip())
                        except Exception:   # (another device's answer: wait for the router's)
                            continue
                        if found:
                            return found
        return None

    @staticmethod
    def describe(location):
        text = urllib.request.urlopen(location, timeout=3).read(1 << 20).decode("utf-8", "replace")
        for service in re.split(r"</(?:[\w.-]+:)?service\s*>", text):
            kind, url = xml_value(service, "serviceType"), xml_value(service, "controlURL")
            if ("WANIPConnection" in kind or "WANPPPConnection" in kind) and url:
                control = urljoin(location, url)
                if control.lower().startswith("http://"):
                    return Router(control, kind)
        return None

    def call(self, action, **args):
        inside = "".join(f"<{k}>{v}</{k}>" for k, v in args.items())
        body = ('<?xml version="1.0"?><s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/" '
                's:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/"><s:Body>'
                f'<u:{action} xmlns:u="{self.service}">{inside}</u:{action}></s:Body></s:Envelope>').encode()
        request = urllib.request.Request(self.control, body, {"Content-Type": 'text/xml; charset="utf-8"',
                                                              "SOAPAction": f'"{self.service}#{action}"'})
        return urllib.request.urlopen(request, timeout=3).read(1 << 20).decode("utf-8", "replace")

    def open(self, port, local, lease):
        self.call("AddPortMapping", NewRemoteHost="", NewExternalPort=port, NewProtocol="UDP", NewInternalPort=port,
                  NewInternalClient=local, NewEnabled=1, NewPortMappingDescription="SSBU private server",
                  NewLeaseDuration=lease)

    def keep_open(self, port, local):
        """a mapping that ends by itself if this program is killed (made again while it runs); a router that makes
        only permanent ones gets one of those"""
        try:
            self.open(port, local, LEASE)
        except Exception:
            self.open(port, local, 0)

    def close(self, port):
        self.call("DeletePortMapping", NewRemoteHost="", NewExternalPort=port, NewProtocol="UDP")

    def address(self):
        return xml_value(self.call("GetExternalIPAddress"), "NewExternalIPAddress") or None


def stun(sock, server=("stun.l.google.com", 19302), tries=3):
    """(ip, port) the router shows for this socket (RFC 5389 Binding), or None"""
    request_id = secrets.token_bytes(12)
    request = struct.pack(">HHI", 1, 0, 0x2112A442) + request_id
    sock.settimeout(1.0)
    for _ in range(tries):
        try:
            sock.sendto(request, server)
            p, _ = sock.recvfrom(2048)
        except OSError:
            continue
        if len(p) < 20 or p[:2] != b"\x01\x01" or p[8:20] != request_id:
            continue
        at = 20
        while at + 4 <= len(p):
            kind, size = struct.unpack_from(">HH", p, at)
            if kind in (0x0020, 0x0001) and size >= 8 and at + 12 <= len(p) and p[at + 5] == 1:
                port, ip = struct.unpack_from(">HI", p, at + 6)
                if kind == 0x0020:
                    port, ip = port ^ 0x2112, ip ^ 0x2112A442
                return socket.inet_ntoa(ip.to_bytes(4, "big")), port
            at += 4 + (size + 3 & ~3)
    return None


def on_window_closed(close):
    """Windows ends a program whose window is closed without running atexit: close() there too"""
    if os.name != "nt":
        return
    import ctypes
    from ctypes import wintypes

    @ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.DWORD)
    def handler(event):
        if event in (2, 5, 6):   # (the window closed, signing out, shutting down)
            close()
        return False
    on_window_closed.handlers.append(handler)   # (kept alive: Windows holds only its address)
    ctypes.windll.kernel32.SetConsoleCtrlHandler(handler, True)


on_window_closed.handlers = []


class Opening:
    """the port on the router: made again as often as asked, since a router forgets it when restarted"""

    def __init__(self, port):
        self.port, self.router, self.closed = port, None, False

    def make(self, local):
        """the address the router has on the internet, or None. The router is looked for afresh each time"""
        router = Router.find()
        if not router or self.closed:
            return None
        router.keep_open(self.port, local)
        self.router = router
        if self.closed:   # (the program is ending: take it down again)
            self.close()
        return router.address()

    def close(self):
        self.closed = True
        if self.router:
            try:
                self.router.close(self.port)
            except Exception:
                pass


def public_endpoint(sock, port, opening, use_stun):
    """(ip, port, note): what the room code says, and what the owner should know about it. opening is None to leave
    the router alone"""
    local = local_address()
    if opening and local:
        try:
            outside = opening.make(local)
            if reachable(outside):
                return outside, port, f"The router opened UDP port {port} (UPnP)."
        except Exception:   # (a router's answers are anybody's guess: the rest still works)
            pass
    forward = f"If friends cannot connect, forward UDP port {port} to this computer in the router, or use a virtual network (VPN)."
    if use_stun:
        try:
            seen = stun(sock)
        except OSError:
            seen = None
        if seen and reachable(seen[0]):
            return seen[0], seen[1], "The router did not open the port by itself. " + forward
    return (local or "127.0.0.1"), port, "This code works on this network only: no internet address was found. " + forward


def look_again(known, port, opening, use_stun):
    """public_endpoint while the server runs, on a socket of its own: (ip, port, note), or None to keep what is known"""
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
        ip, outside, note = public_endpoint(s, port, opening, use_stun)
    if not reachable(ip):
        return None
    if not note.startswith("The router opened"):
        outside = known[1] if ip == known[0] else port   # (this socket's port says nothing about the server's)
    return None if (ip, outside) == known else (ip, outside, note)


# ---- settings and the text menu -----------------------------------------------------------
def load_settings(path):
    ini = configparser.ConfigParser(interpolation=None)
    ini.read(path, encoding="utf-8")
    section = ini["server"] if ini.has_section("server") else {}
    password = section.get("password", "")
    if len(password) >= 2 and password[0] == password[-1] == '"':   # (kept in quotes: its spaces count)
        password = password[1:-1]
    return {"password": password, "direct": section.get("direct", "off").lower() == "on",
            "port": int(section.get("port", str(DEFAULT_PORT)))}


def save_settings(path, settings):
    ini = configparser.ConfigParser(interpolation=None)
    ini["server"] = {"password": f'"{settings["password"]}"', "direct": "on" if settings["direct"] else "off",
                     "port": str(settings["port"])}
    with open(path, "w", encoding="utf-8") as f:
        ini.write(f)


def ask_password():
    while True:
        password = input("Password friends must type to join (Enter for none): ")
        if password_ok(password):
            if not password:
                print("No password: anyone who has the room code can join.")
            return password
        print("Up to 32 letters, digits and symbols, no accents or emoji.")


def ask_direct():
    print("Direct connections let players' games talk to each other without going through this server.")
    print("Players then see each other's internet addresses. Each player can refuse in their game.")
    return input("Turn direct connections on? (y/N): ").strip().lower().startswith("y")


HELP = """Type a command and press Enter:
  code      show the room code again
  players   who is in the room
  password  change the password (players reconnect)
  direct    turn direct connections on or off (players reconnect)
  quit      stop the server"""


def menu(server, settings, path, lock, show, stop):
    print(HELP)
    while not stop.is_set():
        try:
            command = input("> ").strip().lower()
            if command == "code":
                show()
            elif command == "players":
                with lock:
                    names = [m.name for m in server.members.values()]
                print(", ".join(names) if names else "Nobody is in the room.")
            elif command in ("password", "direct"):
                if command == "password":
                    settings["password"] = ask_password()
                else:
                    settings["direct"] = ask_direct()
                save_settings(path, settings)
                with lock:
                    server.password, server.direct = settings["password"], settings["direct"]
                    server.clear()
                print("Saved. Players in the room reconnect in about 10 seconds.")
            elif command == "quit":
                stop.set()
            elif command:
                print(HELP)
        except (EOFError, KeyboardInterrupt):
            stop.set()


def serve(sock, server, lock, stop):
    sock.settimeout(0.1)
    swept = 0.0
    while not stop.is_set():
        try:
            p, at = sock.recvfrom(65536)
        except socket.timeout:
            p = None
        except OSError:   # (Windows: a player's closed port comes back as an error)
            p = None
        now = time.monotonic()
        with lock:
            if p:
                server.packet(p, at, now)
            if now - swept >= 0.25:
                swept = now
                server.sweep(now)


def main(argv=None):
    here = os.path.dirname(os.path.abspath(__file__))
    options = argparse.ArgumentParser(description="A private server for friends: an always-on room.")
    options.add_argument("--config", default=os.path.join(here, "private_server.ini"), help="the settings file")
    options.add_argument("--port", type=int, help=f"UDP port (default {DEFAULT_PORT})")
    options.add_argument("--bind", default="0.0.0.0", help="the address to listen on")
    options.add_argument("--no-menu", action="store_true", help="no questions, no typed commands")
    options.add_argument("--no-upnp", action="store_true", help="leave the router alone")
    options.add_argument("--no-stun", action="store_true", help="do not ask a public STUN server for this address")
    o = options.parse_args(argv)
    interactive = not o.no_menu and sys.stdin is not None and sys.stdin.isatty()

    for stopped in ("SIGTERM", "SIGHUP"):   # (a service stopped, a terminal closed: leave as on quit)
        if hasattr(signal, stopped):
            signal.signal(getattr(signal, stopped), lambda *_: sys.exit(0))

    first = not os.path.exists(o.config)
    settings = load_settings(o.config)
    if not password_ok(settings["password"]):
        sys.exit("The password in the settings file is too long or has accents or emoji.")
    if first and interactive:
        settings["password"] = ask_password()
        settings["direct"] = ask_direct()
        save_settings(o.config, settings)
    port = o.port or settings["port"]

    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        sock.bind((o.bind, port))
    except OSError as error:
        sys.exit(f"Cannot use UDP port {port} (is a server or a hosting game already running?): {error}")
    for option in (socket.SO_RCVBUF, socket.SO_SNDBUF):
        sock.setsockopt(socket.SOL_SOCKET, option, 1 << 20)

    def send(data, at):
        try:
            sock.sendto(data, at)
        except OSError:
            pass

    def log(text):
        print(f"{time.strftime('%H:%M:%S')} {text}", flush=True)

    print("Looking for this computer's address...", flush=True)
    loopback = o.bind.startswith("127.")
    opening = None if o.no_upnp or loopback else Opening(port)
    if opening:
        atexit.register(opening.close)
        on_window_closed(opening.close)
    use_stun = not o.no_stun and not loopback
    ip, outside, note = public_endpoint(sock, port, opening, use_stun)
    if loopback:
        ip, outside, note = o.bind, port, "Listening on this computer only."

    def show():
        print(f"\n  Room code: {room_code(ip, outside)}\n")
        print(note)
        print("The code contains this computer's internet address: share it only with people you trust.")
        print("A home internet address can change, and the code with it.")
        print(f"Password: {'set' if settings['password'] else 'NONE - anyone with the code can join'}. "
              f"Direct connections: {'ON' if settings['direct'] else 'off'}.\n", flush=True)

    show()
    server = Server(send, settings["password"], settings["direct"], log)
    lock, stop = threading.Lock(), threading.Event()
    if interactive:
        threading.Thread(target=menu, args=(server, settings, o.config, lock, show, stop), daemon=True).start()
    else:
        atexit.register(lambda: print("Server stopped.", flush=True))

    def watch():
        nonlocal ip, outside, note
        while not stop.wait(CHECK if reachable(ip) else RETRY):
            try:
                found = look_again((ip, outside), port, opening, use_stun)
            except Exception as error:
                log(f"Looking at the address again failed: {error}")
                continue
            if found:
                ip, outside, note = found
                log("The address changed: friends need the new room code.")
                show()
    if (opening or use_stun) and not loopback:
        threading.Thread(target=watch, daemon=True).start()
    try:
        serve(sock, server, lock, stop)
    except KeyboardInterrupt:
        pass
    finally:
        sock.close()


if __name__ == "__main__":
    main()
