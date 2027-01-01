"""Local room adapter using the v0.6.8 lobby process and upstream test stations."""
from contextlib import contextmanager
import secrets
import struct
import subprocess
import sys
from threading import Event, RLock, Thread
import time

from check_eight import USERS
from check_flow import GUEST
from live_accounts import LOCAL


class Room:
    def __init__(self, test, stations):
        self.net, self.protocol = test, test.L
        self.players = stations
        self.lock = RLock()
        self.owner = 0
        self.members = {self.owner}
        self.ready = {}
        self.error = None
        self.rehost()

    def rehost(self, owner=None):
        with self.lock:
            if self.members != {self.owner}:
                raise RuntimeError("Leave the room first.")
            if owner is not None and owner != self.owner:
                p, prev = self.protocol, self.players[self.owner]
                prev.ldn(p.BROADCASTS[0], p.M_GONE, self.session)
                prev.ping()
                self.owner = owner
                self.members = {owner}
            self.session = secrets.token_bytes(16)
            self.tag = secrets.token_hex(8)
            self.ready.clear()
            self.advertise()
            self.players[self.owner].ping()

    def info(self, i):
        with self.lock:
            if self.error:
                raise RuntimeError("Local lobby stopped.") from self.error
            tag = self.tag if i == self.owner and len(self.members) < 8 else ""
            return (*GUEST[:3], tag, 0, int(i in self.members))

    def owns(self, i, dest):
        # Local mapping between authenticated fixture, advertised host and session.
        with self.lock:
            return (i == self.owner and dest == dict(region=GUEST[0], protocol=GUEST[1],
                    compat=GUEST[2], room=self.tag) and self.listed(1 if i == 0 else 0) == 1)

    def network(self, members):
        p = self.protocol
        data = bytearray(self.net.network_info(self.players[self.owner].ip, self.session))
        data[p.NI_NODE_COUNT] = len(members)
        for n, i in enumerate([self.owner] + sorted(members - {self.owner})):
            pos = p.NI_NODES + n * p.NODE_LEN
            struct.pack_into("<I", data, pos, self.players[i].ip)
            data[pos + 11] = 1
            data[pos + 12:pos + 44] = USERS[i].encode().ljust(32, b"\0")
        return bytes(data)

    def advertise(self):
        p = self.protocol
        self.players[self.owner].ldn(p.BROADCASTS[0], p.M_ADVERTISE, self.network(self.members))

    def maintain(self, stop):
        try:
            while not stop.wait(1.0):
                with self.lock:
                    self.advertise()
                    for station in self.players:
                        station.ping()
                        station.got.clear()
        except Exception as exc:
            self.error = exc

    def listed(self, i):
        # Match both the expected host and its current room, never the display name.
        p, guest = self.protocol, self.players[i]
        seq = secrets.token_bytes(4)
        guest.tx(p.LIST, struct.pack(">Q", guest.cookie) + seq)
        end = guest.rx(p.LIST_END)
        if end[:4] != seq:
            return -2
        for _ in range(end[4]):
            row = guest.rx(p.LISTING)
            data = row[8:]
            if (row[:4] == seq and struct.unpack_from(">I", row, 4)[0] == self.players[self.owner].ip
                    and data[p.NI_SESSION:p.NI_SESSION + 16] == self.session):
                return 1 if data[p.NI_NODE_COUNT] < data[p.NI_NODE_MAX] else -3
        return -3

    def find(self, i, tag, select):
        with self.lock:
            if not tag or tag != self.tag or i == self.owner or i in self.members:
                self.ready.pop(i, None)
                return 0
            found = self.listed(i)
            if found != 1:
                self.ready.pop(i, None)
                return found
            if select and self.ready.get(i) != (tag, False):
                return 0
            self.ready[i] = (tag, select)
            return 1

    def connect(self, group):
        with self.lock:
            p, host = self.protocol, self.players[self.owner]
            for i in group:
                if self.ready.pop(i, None) != (self.tag, True) or self.listed(i) != 1:
                    raise RuntimeError("The selected room is no longer available.")
                guest = self.players[i]
                guest.ldn(host.ip, p.M_JOIN, self.session + USERS[i].encode().ljust(32, b"\0") + b"\0\0")
                request = host.rx(p.DATA)
                if (request[13] != p.M_JOIN or request[16:32] != self.session
                        or struct.unpack_from(">I", request)[0] != guest.ip):
                    raise RuntimeError("Room request did not match the selected guest.")
                roster = self.network(self.members | {i})
                host.ldn(guest.ip, p.M_ACCEPT, roster)
                reply = guest.rx(p.DATA)
                if reply[13] != p.M_ACCEPT or reply[16:] != roster:
                    raise RuntimeError("Room confirmation did not match.")
                self.members.add(i)
                self.advertise()
                for j in sorted(self.members - {self.owner}):
                    update = self.players[j].rx(p.DATA)
                    if update[13] != p.M_ADVERTISE or update[16:] != roster:
                        raise RuntimeError("Room roster did not match.")
            self.exchanges(0)

    def roster(self, expected):
        assert self.members == set(expected)

    def leave(self, i):
        with self.lock:
            if i == self.owner or i not in self.members:
                return
            p, host = self.protocol, self.players[self.owner]
            self.players[i].ldn(host.ip, p.M_LEAVE, self.session)
            assert host.rx(p.DATA)[13] == p.M_LEAVE
            self.members.remove(i)
            self.advertise()
            for j in self.members - {self.owner}:
                assert self.players[j].rx(p.DATA)[13] == p.M_ADVERTISE
            host.ping()

    def exchanges(self, round_number):
        # Verify relay delivery in both directions before reporting a join.
        with self.lock:
            p = self.protocol
            for i in sorted(self.members):
                station = self.players[i]
                marker = secrets.token_bytes(12)
                station.tx(p.DATA, struct.pack(">IIHH", station.ip, p.BROADCASTS[0],
                                               49152, 49152) + marker)
                for j in sorted(self.members - {i}):
                    if not self.players[j].rx(p.DATA).endswith(marker):
                        raise RuntimeError("Unexpected relay response.")


@contextmanager
def lobby(root, count):
    src = root / "ssbu-recomp/tools/net"
    sys.path.insert(0, str(src))
    import test_ssbu_lobby as test
    port = test.free_port()
    command = [sys.executable, "-I", str(src / "ssbu_lobby.py"), "--bind", LOCAL,
               "--port", str(port), "--nat-port", "0", "--stats", "0"]
    stations = []
    with subprocess.Popen(command, stdout=subprocess.DEVNULL) as proc:
        try:
            time.sleep(0.25)
            if proc.poll() is not None:
                raise RuntimeError("Could not start the local lobby.")
            for i in range(count):
                station = test.Fake((LOCAL, port), USERS[i], build=GUEST[2].encode())
                stations.append(station)
                station.join()
            room, stop = Room(test, stations), Event()
            worker = Thread(target=room.maintain, args=(stop,), daemon=True)
            worker.start()
            try:
                yield room
            finally:
                stop.set()
                worker.join()
        finally:
            for station in stations:
                station.s.close()
            proc.terminate()
