"""Exercise seven simultaneous invitations and an overflow guest.

The default room is a model. The SSU native test supplies a separate room
implementation to run the same menu flow with actual Local Wireless code.
"""
from concurrent.futures import ThreadPoolExecutor
from threading import Barrier, Lock
from check_flow import Player, ROOT, GUEST, HOST
import subprocess
import sys

USERS = ("Ada#AA00","Sam#AA01","Rae#AA02","Sam#AA03","Tess#0007",
         "Max#12345","Nia#AA06","Bo#AA07","Kai#AA08")


class RoomModel:
    def __init__(self):
        self.members = {0}
        self.ready = set()
        self.lock = Lock()

    def info(self, i):
        if i == 0 and len(self.members) < 8:
            return HOST
        return (*GUEST[:5], int(i in self.members))

    def find(self, i, tag, select):
        with self.lock:
            if not tag:
                self.ready.discard(i)
                return 0
            assert tag == HOST[3] and i and i not in self.members
            if len(self.members) >= 8:
                return -3
            if select:
                assert i in self.ready
                self.ready.remove(i)
            else:
                self.ready.add(i)
            return 1

    def connect(self, group):
        with self.lock:
            assert len(self.members) + len(group) <= 8
            self.members.update(group)

    def roster(self, expected):
        assert self.members == set(expected)

    def leave(self, i):
        self.members.remove(i)

    def exchanges(self, round_number):
        # The standalone example has no network or game engine.
        pass


class ClientPad(Player):
    def __init__(self, db, user, room, db_lock):
        super().__init__(db, user)
        self.transport = room
        self.db_lock = db_lock
        self.mismatch = self.busy = False

    def account_post(self, *args):
        # A single PGlite connection owns the synthetic authenticated subject.
        # Calls from concurrent menus must each get the corresponding reply.
        with self.db_lock:
            return super().account_post(*args)

    def friend_info(self):
        fields = list(self.transport.info(self.user))
        if self.mismatch:
            fields[2] = "p1-9999999999999999"
        if self.busy:
            fields[4] = 1
        return tuple(fields)

    def friend_find(self, tag, select):
        self.selections.append(select)
        return self.transport.find(self.user,tag,select)

    def pending(self):
        return self.send("list", {})["people"][0]["invite"]

    def accept(self):
        return self.play("Accept", invites_only=True)


def exercise(db, transport, make_pad=ClientPad):
    lock = Lock()
    party = [make_pad(db,i,transport,lock) for i in range(9)]
    host, guests, spare = party[0], party[1:8], party[8]
    for p in party:
        p.play("Enable SSU Friends","Back")
        assert p.enabled
    for p in party[1:]:
        p.play("Add friend", USERS[0], USERS[0], "Send friend request", "Friend request sent", "Back")
        host.play("Requests",USERS[p.user],"Accept request","Back")
    assert len(host.send("list",{})["people"]) == 8

    def invite(p):
        host.play("Friends",USERS[p.user],"Invite to room","Invitation sent","Back")
        p.client.pulse(True)
        assert p.popups[-1] == (1,0)
        seen = len(p.popups)
        p.client.pulse(True)
        assert len(p.popups) == seen

    guests[1].busy = True
    for p in guests:
        invite(p)
    pending = [p.pending()["ref"] for p in guests]
    assert len(set(pending)) == 7
    assert sum(p["sent"] for p in host.send("list",{})["people"]) == 7
    guests[1].busy = False
    assert guests[0].play("Decline",invites_only=True) == "declined"
    assert not guests[0].pending()
    assert pending[1:] == [p.pending()["ref"] for p in guests[1:]]
    invite(guests[0])
    assert guests[0].pending()["ref"] not in pending

    # Hold a separate invitation until after all eight slots have filled.
    invite(spare)
    last = guests[-1]
    last.mismatch = True
    assert last.accept() is None and last.warnings == ["Game or mod mismatch"]
    assert last.pending()["ref"] == pending[-1] and not last.selections
    last.mismatch = False
    gate = Barrier(7,timeout=10)
    def accept(p):
        gate.wait()
        assert p.accept() == "selected"
        assert p.selections == [False, True] and p.popups[-1] == (0,0)
    with ThreadPoolExecutor(max_workers=7) as pool:
        list(pool.map(accept, guests))

    assert all(not p.pending() for p in guests)
    assert [p["name"] for p in host.send("list",{})["people"] if p["sent"]] == [USERS[8]]
    transport.connect(range(1,8))
    transport.roster(range(8))
    previous = spare.pending()
    spare.play("Accept","full or closed",invites_only=True)
    assert spare.selections == [False] and spare.pending() == previous
    transport.roster(range(8))
    host.client.pulse(True)
    spare.client.pulse(True)
    assert not spare.pending() and spare.popups[-1] == (0,0)
    assert not any(p["sent"] for p in host.send("list",{})["people"])
    transport.exchanges(1)
    transport.leave(3)
    transport.roster([0,1,2,4,5,6,7])
    invite(party[3])
    assert party[3].accept() == "selected"
    transport.connect([3])
    transport.roster(range(8))
    transport.exchanges(2)
    assert all(not p.pending() for p in party[1:])
    print("PASS eight simulated players, seven concurrent accepts, decline/resend, mismatch/retry, full room, overflow blocked, leave/rejoin, invites cleared")


def run(command, transport):
    with subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True) as db:
        try:
            assert db.stdout.readline().strip() == "READY"
            exercise(db,transport)
        finally:
            db.stdin.close()
            db.wait(timeout=10)
    assert db.returncode == 0


if __name__ == "__main__":
    script = sys.argv[1] if len(sys.argv)>1 else ROOT/"check.mjs"
    run(["node",str(script),str(ROOT/"001_friends.sql"),"--pipe"],RoomModel())
