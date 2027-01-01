"""Drive two copies of the real Python menu against PostgreSQL on a laptop.

python check_flow.py <path to check.mjs with @electric-sql/pglite installed>
The simulated account service provides the signed-in subject. No network.
"""
from pathlib import Path
import json
import subprocess
import sys

ROOT = Path(__file__).resolve().parent
import ssu_friends as social

TAG = "4242424242424242"
HOST = ("na-east", 2, "p1-0123456789abcdef", TAG, 0, 1)
GUEST = (*HOST[:3], "", 0, 0)


class Player:
    def __init__(self, db, user):
        self.db = db
        self.user = user
        self.keys = []
        self.popups = []
        self.selections = []
        self.warnings = []
        self.enabled = False
        self.room = GUEST
        self.client = social.Client(self, self.send, self.remember)

    def account_post(self, path, key, access, text):
        assert path == "/rest/v1/rpc/ssu_friends_v1"
        assert key == "fixture" and access == "fixture"
        body = json.loads(text)
        self.db.stdin.write(json.dumps([self.user,body["op"],body["payload"]])+"\n")
        self.db.stdin.flush()
        line = self.db.stdout.readline()
        assert line, "database stopped"
        return 200, line.encode()

    def send(self, op, payload):
        return social.request(self, "fixture", "fixture", op, payload)

    def remember(self, on):
        self.enabled = on

    def friend_info(self):
        return self.room

    def friend_notify(self, invitations, requests):
        self.popups.append((invitations, requests))

    def friend_find(self, tag, select):
        assert tag == TAG
        self.selections.append(select)
        return 1

    def choose(self, title, rows, hint, index, timeout):
        if not rows:
            return (0,0)
        if rows == ["Back"]:
            assert self.keys.pop(0) in hint, hint
            return (social.SELECT,0)
        action = self.keys.pop(0)
        assert any(s.startswith(action) for s in rows), (action,rows)
        return (social.SELECT, next(i for i,s in enumerate(rows) if s.startswith(action)))

    def mod_view(self, kind, term, page, *args):
        if kind == social.ABOUT:
            assert term == "warnings"
            self.warnings.append(args[-3][0][1])
            return (0,0,"")
        assert kind==social.KEYBOARD and page==-1
        return (social.DONE,0,self.keys.pop(0))

    def play(self, *keys, invites_only=False):
        self.keys = list(keys)
        result = self.client.show(invites_only=invites_only)
        assert not self.keys, self.keys
        return result


def exercise(db):
    host, guest = Player(db,0), Player(db,1)
    for p in (host, guest):
        p.play("Enable SSU Friends","Back")
        assert p.enabled
    host.play("Add friend","SAM#AA01","Sam#AA01","Send friend request","Friend request sent","Back")
    guest.client.pulse(True)
    assert guest.popups == [(0,1)]
    guest.play("Requests","Ada#AA00","Accept request","Back")
    host.room = HOST
    host.play("Friends","Sam#AA01","Invite to room","Invitation sent","Back")
    guest.room = (*GUEST[:4],1,0)
    guest.client.pulse(True)
    assert guest.popups[-1] == (1,0)
    guest.room = GUEST
    assert guest.play("Decline",invites_only=True) == "declined"
    assert guest.popups[-1] == (0,0)
    assert guest.send("list",{})["people"][0]["invite"] is None
    assert not host.send("list",{})["people"][0]["sent"]
    host.play("Friends","Sam#AA01","Invite to room","Invitation sent","Back")
    guest.client.pulse(True)
    assert guest.popups[-1] == (1,0)
    guest.room = (*GUEST[:2], "p1-4444444444444444", *GUEST[3:])
    guest.play("Accept", invites_only=True)
    assert not guest.selections and guest.warnings == ["Game or mod mismatch"]
    assert guest.send("list",{})["people"][0]["invite"] is not None
    guest.room = GUEST
    assert guest.play("Accept", invites_only=True) == "selected"
    assert guest.popups[-1] == (0,0)
    assert not host.send("list",{})["people"][0]["sent"]
    guest.play("No pending", invites_only=True)
    assert guest.selections == [False, True]
    assert guest.send("list",{})["people"][0]["invite"] is None
    guest.play("Friends","Ada#AA00","Block player","Block player","Back")
    assert host.send("list",{})["people"] == []
    print("PASS two players, opt-in, exact name, request, notifications, decline, resend, mismatch warning, accept, both inboxes cleared, room selection, block")


if __name__ == "__main__":
    script = sys.argv[1] if len(sys.argv) > 1 else ROOT/"check.mjs"
    with subprocess.Popen(["node",str(script),str(ROOT/"001_friends.sql"),"--pipe"],
                          stdin=subprocess.PIPE,stdout=subprocess.PIPE,text=True) as proc:
        try:
            assert proc.stdout.readline().strip()=="READY"
            exercise(proc)
        finally:
            proc.stdin.close()
            proc.wait(timeout=10)
    assert not proc.returncode
