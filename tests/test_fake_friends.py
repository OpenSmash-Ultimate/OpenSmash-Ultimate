"""tools/dev/fake_friends.py: the rules of docs/FRIENDS.md, as the launcher's and the game's tests rely on them."""
import hashlib
import hmac
import http.client
import json
import os
import sys
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "tools", "dev"))
import fake_friends as ff  # noqa: E402


class FakeFriends(unittest.TestCase):
    def setUp(self):
        self.now = 1000.0
        self.world = ff.made_up(next_s=2, clock=lambda: self.now)
        self.world.add("ann", "Ann#0002"); self.world.add("bo", "Bo#0003")
        self.srv = ff.serve(self.world)

    def tearDown(self):
        self.srv.shutdown(); self.srv.server_close()

    def post(self, who, what, body=None, ticket=None, raw=None):
        c = http.client.HTTPConnection("127.0.0.1", self.srv.server_address[1], timeout=10)
        try:
            c.request("POST", "/friends/" + what, raw if raw is not None else json.dumps(body or {}),
                      {"Content-Type": "application/json", "X-OpenSmash-Ticket": ticket if ticket is not None else "test-" + who})
            r = c.getresponse()
            return r.status, json.loads(r.read())
        finally: c.close()

    def sync(self, who, state="menus", rev="", region="eu"):
        code, out = self.post(who, "sync", {"state": state, "region": region, "rev": rev})
        self.assertEqual(code, 200)
        return out

    def names(self, rows): return [r["name"] for r in rows]

    def befriend(self):
        self.post("ann", "add", {"to": "Bo#0003"}); self.post("bo", "accept", {"to": "ann"})

    def test_same_until_something_changes(self):
        first = self.sync("ann")
        self.assertEqual((first["me"], first["friends"], first["next"]), ("Ann#0002", [], 2))
        self.assertEqual(self.sync("ann", rev=first["rev"]), {"rev": first["rev"], "same": True, "next": 2})
        self.post("bo", "add", {"to": "Ann#0002"})
        changed = self.sync("ann", rev=first["rev"])
        self.assertNotEqual(changed["rev"], first["rev"])
        self.assertEqual(changed["requests"], [{"id": "bo", "name": "Bo#0003"}])

    def test_request_accept_and_remove(self):
        code, out = self.post("ann", "add", {"to": " bo#0003 "})   # (any case)
        self.assertEqual((code, self.names(out["sent"]), out["note"]), (200, ["Bo#0003"], "Request sent to Bo"))
        self.assertEqual(self.names(self.post("bo", "accept", {"to": "ann"})[1]["friends"]), ["Ann#0002"])
        out = self.sync("ann")
        self.assertEqual((self.names(out["friends"]), out["sent"], out["note"]), (["Bo#0003"], [], "Bo is now your friend"))
        self.assertEqual(self.post("ann", "remove", {"to": "bo"})[1]["friends"], [])
        self.assertEqual(self.sync("bo")["friends"], [])

    def test_adding_each_other_makes_friends(self):
        self.post("ann", "add", {"to": "Bo#0003"})
        out = self.post("bo", "add", {"to": "Ann#0002"})[1]
        self.assertEqual((self.names(out["friends"]), out["requests"], out["sent"]), (["Ann#0002"], [], []))

    def test_decline(self):
        self.post("ann", "add", {"to": "Bo#0003"})
        self.assertEqual(self.post("bo", "decline", {"to": "ann"})[1]["requests"], [])
        self.assertEqual(self.sync("ann")["sent"], [])

    def test_block_is_not_told(self):
        self.befriend()
        out = self.post("ann", "block", {"to": "bo"})[1]
        self.assertEqual((out["friends"], self.names(out["blocked"])), ([], ["Bo#0003"]))
        there = self.sync("bo")
        self.assertEqual((there["friends"], there["blocked"]), ([], []))
        nobody = self.post("bo", "add", {"to": "Nobody#0000"})
        self.assertEqual(nobody[0], 409)
        self.assertEqual(self.post("bo", "add", {"to": "Ann#0002"}), nobody)   # (as for a name nobody has)
        self.assertEqual(self.post("ann", "unblock", {"to": "bo"})[1]["blocked"], [])
        self.assertEqual(self.post("bo", "add", {"to": "Ann#0002"})[0], 200)

    def test_where_a_friend_is(self):
        self.befriend()
        def bo(): return [(f["state"], f["region"]) for f in self.sync("ann")["friends"]]
        self.assertEqual(bo(), [("offline", "")])
        self.sync("bo", "arena")
        self.sync("bo", "launcher", region="")
        self.assertEqual(bo(), [("arena", "eu")])   # (both open: the game's)
        self.now += 4.9
        self.sync("bo", "launcher", region="")
        self.now += 0.2                              # (the game not heard for 2.5 x next)
        self.assertEqual(bo(), [("launcher", "")])
        self.now += 5
        self.assertEqual(bo(), [("offline", "")])
        self.sync("bo", "somewhere new")
        self.assertEqual(bo(), [("busy", "eu")])

    def test_refusals(self):
        for body in ({"to": "Ann#0002"}, {"to": "Nobody#0000"}, {}):
            code, out = self.post("ann", "add", body)
            self.assertEqual(code, 409); self.assertTrue(out["error"])
        self.assertEqual(self.post("ann", "dance", {"to": "bo"})[0], 409)
        self.assertEqual(self.post("ann", "accept", {"to": "bo"})[0], 409)   # (nobody asked)
        self.assertEqual(self.post("ann", "sync", raw="[1]")[0], 400)
        self.assertEqual(self.post("ann", "sync", raw="{")[0], 400)

    def test_tickets(self):
        def ticket(expiry, secret=ff.SECRET):
            body = "u1|Tester|%d" % expiry
            return body + "." + hmac.new(secret, body.encode(), hashlib.sha256).hexdigest()
        for bad in ("", "test-nobody", "x", "u1|Tester|2000.00", ticket(2000, b"another secret"), ticket(999)):
            self.assertEqual(self.post("", "sync", ticket=bad)[0], 401, bad)
        code, out = self.post("", "sync", {"state": "launcher"}, ticket=ticket(2000))
        self.assertEqual((code, out["me"]), (200, "Tester#1234"))
        self.assertEqual((len(out["friends"]), len(out["requests"]), len(out["sent"]), len(out["blocked"])), (5, 1, 1, 1))


    def test_invite_and_answer(self):
        self.befriend()
        self.post("ann", "sync", {"state": "arena", "arena": "AB2CD", "region": "eu"})
        friend = next(f for f in self.sync("bo")["friends"] if f["id"] == "ann")
        self.assertEqual((friend["state"], friend["arena"]), ("arena", "AB2CD"))
        self.assertEqual(self.post("ann", "invite", {"to": "bo", "arena": "AB2CD", "region": "eu"})[0], 200)
        out = self.sync("bo")
        self.assertEqual([(v["from"], v["name"], v["arena"], v["region"], v["left"]) for v in out["invites"]], [("ann", "Ann#0002", "AB2CD", "eu", 120)])
        self.now += 1   # (its seconds alone are no change)
        self.assertTrue(self.sync("bo", rev=out["rev"]).get("same"))
        invite = {"to": out["invites"][0]["id"]}
        self.assertEqual(self.post("ann", "answer-yes", invite)[0], 409)   # (another player's)
        self.assertEqual(self.post("bo", "answer-yes", invite)[1]["invites"], [])
        self.assertEqual(self.sync("ann")["note"], "Bo is on the way")
        self.assertEqual(self.post("bo", "answer-yes", invite)[0], 409)

    def test_invites_replaced_over_and_refused(self):
        self.assertEqual(self.post("ann", "invite", {"to": "bo", "arena": "AB2CD"})[0], 409)   # (no friend)
        self.befriend()
        self.assertEqual(self.post("ann", "invite", {"to": "bo", "arena": ""})[0], 409)        # (in no arena)
        for arena in ("AB2CD", "EF3GH"): self.post("ann", "invite", {"to": "bo", "arena": arena})
        self.assertEqual([v["arena"] for v in self.sync("bo")["invites"]], ["EF3GH"])
        self.now += 121
        self.assertEqual(self.sync("bo")["invites"], [])
        self.post("ann", "invite", {"to": "bo", "arena": "AB2CD"})
        self.assertEqual(self.post("bo", "block", {"to": "ann"})[1]["invites"], [])


if __name__ == "__main__":
    unittest.main()
