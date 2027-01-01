"""Two interactive clients or the unattended live integration suite."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler
import json
from pathlib import Path
import threading
import time

import ssu_friends as social
from check_eight import exercise, USERS
from check_flow import ROOT
from live_accounts import accounts, exchange, HttpPad, listener, LOCAL
from live_room import lobby


class Demo:
    def __init__(self, ports, room):
        self.room = room
        self.lock = threading.RLock()
        self.players = [HttpPad(ports, i, room, self.lock) for i in range(2)]
        self.stop = threading.Event()
        self.error = None
        for player in self.players:
            player.play("Enable SSU Friends", "Back")
            assert player.enabled

    def poll(self, player):
        # Delivery continues while both menus are idle. Browser reads never trigger a pulse.
        try:
            while not self.stop.wait(0.5):
                player.client.pulse(True)
        except Exception as exc:
            self.error = exc

    def view(self, i):
        player = self.players[i]
        data = player.client.directory()
        peer = next(iter(data["people"]), {})
        invite = peer.get("invite")
        return dict(name=data["name"], other=USERS[1-i], visible=data["visible"],
                    state=peer.get("state", "none"), status=peer.get("status", "offline"),
                    sent=peer.get("sent", False), invite=invite["ref"] if invite else "",
                    busy=player.busy, mismatch=player.mismatch,
                    host=self.room.owner == i, inside=i in self.room.members,
                    alerted=bool(invite and
                    invite["ref"] in player.client.pending), requests=player.client.requests)

    def snapshot(self):
        with self.lock:
            if self.error or self.room.error:
                raise RuntimeError("Background connection failed.")
            return [self.view(i) for i in range(2)]

    def act(self, i, op, ref="", name=""):
        with self.lock:
            p = self.players[i]
            client = p.client
            if op == "request":
                rows = client.call("search", name=name)["people"]
                if len(rows) != 1 or rows[0]["name"] != USERS[1-i]:
                    raise social.Problem("No available player with that name.")
                client.call("request", peer=rows[0]["ref"])
                return "Friend request sent."
            if op == "visibility":
                client.call("visibility", visible=not client.directory()["visible"])
                client.pulse()
                return "Presence updated."
            if op == "rehost" and len(self.room.members) == 1:
                if p.busy or p.mismatch or not client.directory()["visible"]:
                    raise social.Problem("End the test conditions and appear online before hosting.")
                self.room.rehost(i)
                self.players[1-i].client.pulse()
                client.pulse()
                return "Room replaced. Previous invitations were withdrawn."
            if i != self.room.owner:
                if op == "leave":
                    self.room.leave(i)
                    client.pulse()
                    return "Left the room."
                if op in ("busy", "mismatch") and i not in self.room.members:
                    setattr(p, op, not getattr(p, op))
                    client.pulse()
                    return "Test condition changed."
            peer = next(iter(client.directory()["people"]), None)
            if not peer:
                raise social.Problem("That action is no longer available.")
            if op in ("join", "decline"):
                if not peer["invite"] or peer["invite"]["ref"] != ref:
                    raise social.Problem(social.MESSAGES["expired"])
                p.keys = ["Accept" if op == "join" else "Decline"]
                try:
                    result = client.join(peer)
                except social.Mismatch:
                    raise social.Problem("Game or mod mismatch. The invite is still available.") from None
                if result == "selected":
                    self.room.connect([i])
                    return "Joined the host. Relay confirmed in both directions."
                return "Invite declined."
            if op == "invite" and i == self.room.owner:
                if 1-i in self.room.members:
                    raise social.Problem("The guest is already in this room.")
                client.pulse()
            elif op not in ("withdraw", "accept", "block", "unblock", "remove"):
                raise social.Problem("Unknown action.")
            client.call(op, peer=peer["ref"])
            return {"invite": "Invite sent.", "withdraw": "Invite withdrawn.",
                    "accept": "Friend request accepted.", "block": "Player blocked.",
                    "unblock": "Player unblocked.", "remove": "Connection removed."}[op]


@contextmanager
def pair(root):
    with lobby(root, 2) as room, accounts(root, 2, room) as ports:
        demo = Demo(ports, room)
        tasks = [threading.Thread(target=demo.poll, args=(p,), daemon=True) for p in demo.players]
        for task in tasks:
            task.start()
        try:
            yield demo
        finally:
            demo.stop.set()
            for task in tasks:
                task.join()
            for p in demo.players:
                p.logout()


def web(demo):
    page = (ROOT / "demo.html").read_bytes()

    class UI(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def send(self, status, data, kind="application/json"):
            body = data if isinstance(data, bytes) else json.dumps(data).encode()
            self.send_response(status)
            self.send_header("Content-Type", kind)
            self.send_header("Content-Length", str(len(body)))
            self.send_header("Cache-Control", "no-store")
            self.send_header("X-Frame-Options", "DENY")
            self.send_header("Content-Security-Policy",
                             "default-src 'none'; connect-src 'self'; script-src 'unsafe-inline'; "
                             "style-src 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'")
            self.end_headers()
            self.wfile.write(body)

        def do_GET(self):
            if self.headers.get("Host") != f"{LOCAL}:{self.server.server_port}":
                return self.send(403, {})
            if self.path == "/":
                return self.send(200, page, "text/html; charset=utf-8")
            if self.path == "/state":
                try:
                    return self.send(200, demo.snapshot())
                except (social.Problem, OSError, RuntimeError):
                    return self.send(503, {"message": "Local service unavailable."})
            self.send(404, {})

        def do_POST(self):
            host = f"{LOCAL}:{self.server.server_port}"
            if (self.path != "/action" or self.headers.get("Host") != host or
                    self.headers.get("Origin") != "http://" + host or
                    self.headers.get("Content-Type") != "application/json"):
                return self.send(403, {})
            try:
                n = int(self.headers.get("Content-Length", 0))
                if not 1 <= n <= 1024:
                    return self.send(400, {})
                data = json.loads(self.rfile.read(n))
                if not isinstance(data, dict) or data.get("side") not in [0, 1]:
                    return self.send(400, {})
                msg = demo.act(data["side"], data["op"], data.get("ref", ""), data.get("name", ""))
                return self.send(200, {"message": msg})
            except social.Problem as e:
                return self.send(409, {"message": str(e)})
            except (ValueError, KeyError, TypeError):
                return self.send(400, {})
            except (OSError, RuntimeError, AssertionError):
                return self.send(503, {"message": "Room unavailable. Check the local lobby."})

    return UI


def check(root):
    with pair(root) as d:
        host, guest = d.players
        call = d.act

        def expect_warning(warning, *args):
            try:
                call(*args)
            except social.Problem as exc:
                assert warning in str(exc), str(exc)
                return
            raise AssertionError("Expected warning was missing.")

        def invite():
            guest.arrival.clear()
            call(0, "invite")
            assert guest.arrival.wait(6), "No automatic invite notification"
            h, g = d.snapshot()
            assert h["sent"] and g["alerted"] and g["invite"]
            return g["invite"]

        def cleared():
            h, g = d.snapshot()
            assert not h["sent"] and not g["invite"]

        assert exchange(host.port, social.ENDPOINT, "{}")[0] == 401
        assert exchange(guest.port, social.ENDPOINT, "{}", host.access)[0] == 401
        host.access, saved = "expired-fixture", host.renewal
        call(0, "request", name=USERS[1])
        assert host.renewals == 1 and saved != host.renewal
        assert guest.new_request.wait(6)
        call(1, "accept")
        assert d.snapshot()[0]["state"] == "friend"
        try:
            guest.send("heartbeat", host.client.lobby()[0])
        except social.Problem as exc:
            assert str(exc) == social.MESSAGES["host"]
        else:
            raise AssertionError("Only the fixture host can announce the room")
        print("PASS local account sign-in, session renewal, identity isolation, room ownership, request alert")
        call(1, "busy")
        first = invite()
        expect_warning("Leave the current match", 1, "join", first)
        call(1, "decline", first)
        cleared()
        call(1, "busy")
        second = invite()
        assert second != first
        expect_warning("expired", 1, "join", first)
        call(1, "mismatch")
        expect_warning("mismatch", 1, "join", second)
        assert d.snapshot()[1]["invite"] == second and d.room.members == {0}
        call(1, "mismatch")
        assert "Joined" in call(1, "join", second)
        d.room.roster([0, 1])
        cleared()
        expect_warning("expired", 1, "join", second)
        call(1, "leave")
        print("PASS idle delivery in a busy state, decline, resend, mismatch, same-invite retry, automatic UDP join and cleanup")
        call(1, "rehost")
        host.arrival.clear()
        call(1, "invite")
        assert host.arrival.wait(6) and d.snapshot()[0]["alerted"]
        call(0, "join", d.snapshot()[0]["invite"])
        d.room.roster([0, 1])
        call(0, "leave")
        call(0, "rehost")
        print("PASS reverse host and guest roles, one shared friendship and bidirectional invitations")
        old = invite()
        call(0, "rehost")
        cleared()
        expect_warning("expired", 1, "join", old)
        current = invite()
        # Race two operations through distinct HTTP connections, outside the UI lock.
        peer = guest.client.directory()["people"][0]
        body = dict(peer=peer["ref"], invite=current)
        def resolve(op):
            fields = guest.client.lobby()[1] if op == "join" else {}
            return json.loads(exchange(guest.port, social.ENDPOINT, json.dumps(
                dict(op=op, payload=dict(body, **fields))), guest.access)[1])
        with ThreadPoolExecutor(max_workers=2) as pool:
            results = list(pool.map(resolve, ("join", "decline")))
        assert sum("error" not in r for r in results) == 1
        assert sum(r.get("error") == "expired" for r in results) == 1
        cleared()
        invite()
        call(0, "withdraw")
        cleared()
        invite()
        call(1, "block")
        assert d.snapshot()[1]["state"] == "blocked"
        cleared()
        call(1, "unblock")
        call(1, "visibility")
        expect_warning("No available", 0, "request", "", USERS[1])
        call(1, "visibility")
        assert d.error is None and d.room.error is None
        print("PASS rehost invalidation, competing accept/decline, withdrawal, blocking, hidden profile")
    with lobby(root, 9) as room, accounts(root, 9, room) as ports:
        exercise(ports, room, HttpPad)
        print("PASS live account RPC and local v0.6.8 lobby, roster and bidirectional relay verified")


def main():
    if not __debug__:
        raise RuntimeError("Run with Python assertions enabled.")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("checkout", type=Path, nargs="?", default=ROOT.parent.parent.parent)
    parser.add_argument("--check", action="store_true")
    args = parser.parse_args()
    root = args.checkout.resolve()
    if args.check:
        check(root)
        return
    with pair(root) as demo, listener(web(demo)) as port:
        print(f"Open http://{LOCAL}:{port}/ in a local browser. Ctrl+C stops the demo.", flush=True)
        try:
            while True:
                time.sleep(1)
        except KeyboardInterrupt:
            pass


if __name__ == "__main__":
    main()
