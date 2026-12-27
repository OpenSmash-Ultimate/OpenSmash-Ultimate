#!/usr/bin/env python3
"""A stand-in for the friends server of docs/FRIENDS.md on 127.0.0.1 (tests of the launcher's and the game's friends list;
never a real service: made-up players, everything in memory, nothing leaves this PC).

Usage: python tools/dev/fake_friends.py [--port 54322] [--next 30] [--secret-file <lobby ticket secret>] [--empty]

The launcher and the game are pointed at it with SSBU_FRIENDS_URL=http://127.0.0.1:<port>. What it answers:
  POST /friends/sync       {state, arena, region, rev}  -> the whole list, or {"rev", "same", "next"} when nothing changed
  POST /friends/<action>   {to}                  -> the whole list (add, accept, decline, remove, block, unblock)
  POST /friends/invite     {to, arena, region}   -> the whole list; the friend has the invite for two minutes
  POST /friends/answer-yes, answer-no   {to: the invite's id}   -> the whole list
Tickets (the header X-OpenSmash-Ticket) it takes, everything else is a 401:
  "<uid>|<name>|<expiry>.<hmac>"  the lobby ticket tools/dev/fake_accounts.py gives (the signature and the expiry are
                                  checked, --secret-file as there); the player is <name>#1234, as in its profile
  "test-<id>"                     one of the made-up players below, for tests that need no accounts service
A new player starts with made-up friends, a request and a blocked player; --empty: with none."""
import argparse
import hashlib
import hmac
import json
import re
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

SECRET = b"test-secret-not-a-real-one"   # (fake_accounts.py's without --secret-file)
STATES = ("launcher", "menus", "arena", "match", "busy")
PEOPLE = {"kestrel": "Kestrel#0412", "mossy": "Mossy#2210", "juno": "Juno#7731", "tobin": "Tobin#0093", "wren": "Wren#5150",
          "pike": "Pike#8080", "sable": "Sable#1999", "oriel": "Oriel#3302"}
INVITE_S = 120
ARENA_ID = re.compile("[0-9A-Z]{5}")
ONLINE = {"kestrel": ("arena", "eu"), "mossy": ("match", "na-east"), "juno": ("launcher", "")}   # (always, without a client)


class Refused(Exception):
    """a request the server does not do: the line the player reads"""


def arena_id(body):
    arena = str(body.get("arena") or "")
    return arena if ARENA_ID.fullmatch(arena) else ""


class World:
    """the players, what is between them, and who was heard when"""

    def __init__(self, next_s=30, clock=time.time):
        self.next, self.clock, self.lock = next_s, clock, threading.RLock()
        self.name, self.friends, self.requests, self.blocked = {}, {}, {}, {}   # by id; requests: who asked this player
        self.seen, self.always = {}, {}   # id -> {"launcher" or "game": (state, region, when)}; id -> (state, region)
        self.notes, self.last, self.notes_given = {}, {}, 0
        self.arenas, self.invites, self.invites_given = {}, [], 0   # id -> the arena's ID; {id, from, to, arena, region, until}

    def add(self, pid, name):
        self.name[pid] = name
        self.friends[pid], self.requests[pid], self.blocked[pid] = set(), set(), set()

    def link(self, a, b):
        self.requests[a].discard(b); self.requests[b].discard(a)
        self.friends[a].add(b); self.friends[b].add(a)

    def part(self, a, b):
        self.friends[a].discard(b); self.friends[b].discard(a)
        self.invites = [v for v in self.invites if {v["from"], v["to"]} != {a, b}]

    def note(self, pid, text):
        self.notes_given += 1
        self.notes[pid] = (self.notes_given, text)

    def short(self, pid):
        return self.name[pid].split("#")[0]

    def where(self, pid):
        if pid in self.always: return self.always[pid]
        heard = self.seen.get(pid, {})
        for kind in ("game", "launcher"):   # (both open: the game's counts)
            if kind in heard and self.clock() - heard[kind][2] < 2.5 * self.next: return heard[kind][:2]
        return "offline", ""

    def people(self, ids, where=False):
        rows = []
        for pid in sorted(ids, key=lambda p: self.name[p].lower()):
            row = {"id": pid, "name": self.name[pid]}
            if where:
                row["state"], row["region"] = self.where(pid)
                if row["state"] in ("arena", "match") and self.arenas.get(pid): row["arena"] = self.arenas[pid]
            rows.append(row)
        return rows

    def answer(self, me, rev=None):
        note_id, note = self.notes.get(me, (0, ""))
        out = {"me": self.name[me], "friends": self.people(self.friends[me], True), "requests": self.people(self.requests[me]),
               "sent": self.people(p for p in self.name if me in self.requests[p]), "blocked": self.people(self.blocked[me]),
               "note": note, "note_id": note_id}
        now = self.clock()
        self.invites = [v for v in self.invites if v["until"] > now]
        mine = [v for v in self.invites if v["to"] == me]
        out["invites"] = [v["id"] for v in mine]   # (their seconds run on without a change of the list)
        n, before = self.last.get(me, (0, None))
        if out != before: n += 1; self.last[me] = (n, out)
        if rev == str(n): return {"rev": str(n), "same": True, "next": self.next}
        out = dict(out, rev=str(n), next=self.next)
        out["invites"] = [{"id": v["id"], "from": v["from"], "name": self.name[v["from"]], "arena": v["arena"],
                           "region": v["region"], "left": int(v["until"] - now)} for v in mine]
        return out

    def sync(self, me, body):
        state = body.get("state") if body.get("state") in STATES else "busy"
        kind = "launcher" if state == "launcher" else "game"
        self.seen.setdefault(me, {})[kind] = (state, str(body.get("region") or "")[:60], self.clock())
        if kind == "game": self.arenas[me] = arena_id(body)
        return self.answer(me, str(body.get("rev") or ""))

    def act(self, me, what, to, body=None):
        if what == "add":
            other = next((p for p, n in self.name.items() if n.lower() == to.strip().lower()), None)
            if other is None or me in self.blocked[other]: raise Refused("No player has that name")
            if other == me: raise Refused("That is your own name")
            if other in self.friends[me]: raise Refused("You are friends already")
            if other in self.blocked[me]: raise Refused("You blocked that player: unblock them first")
            if other in self.requests[me]:
                self.link(me, other)
                self.note(me, self.short(other) + " is now your friend"); self.note(other, self.short(me) + " is now your friend")
            else:
                self.requests[other].add(me)
                self.note(me, "Request sent to " + self.short(other))
        elif what in ("answer-yes", "answer-no"):
            invite = next((v for v in self.invites if v["id"] == to and v["to"] == me and v["until"] > self.clock()), None)
            if not invite: raise Refused("That invite is over")
            self.invites.remove(invite)
            self.note(invite["from"], self.short(me) + (" is on the way" if what == "answer-yes" else " declined"))
        elif what not in ("invite", "accept", "decline", "remove", "block", "unblock"): raise Refused("Unknown request")
        elif to not in self.name or to == me: raise Refused("No such player")
        elif what == "invite":
            if to not in self.friends[me]: raise Refused("Only friends can be invited")
            if not arena_id(body or {}): raise Refused("You are not in an arena")
            self.invites = [v for v in self.invites if (v["from"], v["to"]) != (me, to)]   # (a new one takes the old one's place)
            self.invites_given += 1
            self.invites.append({"id": "i%d" % self.invites_given, "from": me, "to": to, "arena": arena_id(body),
                                 "region": str(body.get("region") or "")[:60], "until": self.clock() + INVITE_S})
        elif what == "accept":
            if to not in self.requests[me]: raise Refused("That request is over")
            self.link(me, to)
            self.note(to, self.short(me) + " is now your friend")
        elif what == "decline": self.requests[me].discard(to)
        elif what == "remove": self.part(me, to)
        elif what == "block":   # (the other is told nothing)
            self.part(me, to)
            self.requests[me].discard(to); self.requests[to].discard(me)
            self.blocked[me].add(to)
        elif what == "unblock": self.blocked[me].discard(to)
        return self.answer(me)

    def fill(self, me):
        """the made-up players around a new one"""
        for pid in ("kestrel", "mossy", "juno", "tobin", "wren"): self.link(me, pid)
        self.requests[me].add("pike"); self.requests["oriel"].add(me); self.blocked[me].add("sable")


def made_up(next_s=30, clock=time.time):
    world = World(next_s, clock)
    for pid, name in PEOPLE.items(): world.add(pid, name)
    world.always.update(ONLINE)
    world.arenas["kestrel"] = "7QX2M"   # (no such arena: joining it finds nothing)
    return world


def player(world, ticket, secret=SECRET, empty=False):
    """the player a ticket is for, None when it is not genuine or over"""
    if ticket.startswith("test-"): return ticket[5:] if ticket[5:] in world.name else None
    body, _, mac = ticket.rpartition(".")
    part = body.split("|")
    if len(part) < 3 or not part[2].isdigit() or not hmac.compare_digest(mac.encode(), hmac.new(secret, body.encode(), hashlib.sha256).hexdigest().encode()): return None
    if int(part[2]) <= world.clock(): return None
    if part[0] not in world.name:
        world.add(part[0], part[1] + "#1234")
        if not empty and "kestrel" in world.name: world.fill(part[0])
    return part[0]


def handler(world, secret=SECRET, empty=False, log=None):
    class H(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def log_message(self, *a): pass

        def do_POST(self):
            n = int(self.headers.get("Content-Length") or 0)
            if n > 65536: self.close_connection = True; return self.send(413, {"error": "Too long"})
            raw = self.rfile.read(n)
            with world.lock:
                me = player(world, self.headers.get("X-OpenSmash-Ticket", ""), secret, empty)
                if me is None: return self.send(401, {"error": "Sign in again"})
                try:
                    body = json.loads(raw or b"{}")
                    if not isinstance(body, dict) or not self.path.startswith("/friends/"): raise ValueError
                    what, to = self.path[len("/friends/"):], str(body.get("to") or "")
                    if log and what != "sync": log("%s: %s %s" % (world.name[me], what, world.name.get(to, to)))
                    self.send(200, world.sync(me, body) if what == "sync" else world.act(me, what, to, body))
                except Refused as e: self.send(409, {"error": str(e)})
                except ValueError: self.send(400, {"error": "Bad request"})

        def send(self, code, body):
            data = json.dumps(body).encode()
            self.send_response(code)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)
    return H


def serve(world, port=0, **options):
    """for tests: the server in a thread; its port is server_address[1], shutdown() and server_close() end it"""
    srv = ThreadingHTTPServer(("127.0.0.1", port), handler(world, **options))
    srv.daemon_threads = True
    threading.Thread(target=srv.serve_forever, daemon=True).start()
    return srv


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, default=54322)
    ap.add_argument("--next", type=int, default=30, help="seconds until a client should ask again")
    ap.add_argument("--secret-file")
    ap.add_argument("--empty", action="store_true", help="a new player has no friends, requests or blocks")
    opts = ap.parse_args()
    secret = SECRET
    if opts.secret_file:
        with open(opts.secret_file, "rb") as f: secret = f.read().strip()

    def log(text): print(time.strftime("%H:%M:%S ") + text, flush=True)
    srv = ThreadingHTTPServer(("127.0.0.1", opts.port), handler(made_up(opts.next), secret, opts.empty, log))
    log("fake friends server on http://127.0.0.1:%d (test only)" % opts.port)
    try: srv.serve_forever()
    except KeyboardInterrupt: pass


if __name__ == "__main__":
    sys.exit(main())
