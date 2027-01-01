"""SSU Friends. UI actions run on the PS5 service worker, never in a frame."""
import _thread
import json
import re

ENDPOINT = "/rest/v1/rpc/ssu_friends_v1"
REGIONS = {"eu": "Europe", "na-east": "NA East", "sa": "South America"}
SELECT, DONE, KEYBOARD, ABOUT = 0x4000, 8, 4, 9
MESSAGES = {
    "profile": "Finish setting up the OpenSmash profile first.",
    "unavailable": "That player or request is no longer available.",
    "slow": "Too many actions. Wait a minute and try again.",
    "invalid": "That selection is unavailable. Refresh SSU Friends.",
    "limit": "The friends, requests or blocked players list is full.",
    "incoming": "This player already sent a request. Open Requests to accept it.",
    "friends": "This player is already a friend.",
    "friend_required": "Only accepted friends can exchange invitations.",
    "offline": "That friend is offline.",
    "host": "Create a room in Local Wireless on the official public lobby first.",
    "expired": "This invitation expired or was withdrawn.",
    "closed": "The room closed or the host went offline.",
    "region": "Select the host's server region in Settings > Online and reopen SSU.",
    "protocol": "Choose the same netplay version in Settings > Online and reopen SSU.",
    "compat": "Check the game version, SSU build and active mods with the host.",
}
FAILED = "SSU Friends is unavailable. Regular online play can continue."


class Problem(Exception):
    """Only messages written by SSU are shown or passed up to the UI."""


class Expired(Problem):
    """A single retry through the existing account renewal is allowed."""


class Mismatch(Problem):
    """Open the regular red mod warning page before selecting a room."""


def request(native, key, access, op, payload):
    if not access:
        raise Problem("Sign in to OpenSmash again.")
    try:
        code, raw = native.account_post(ENDPOINT, key, access, json.dumps({"op": op, "payload": payload}))
        if code == 401:
            raise Expired("OpenSmash could not verify the account. Sign in again.")
        if code == 403:
            raise Problem("OpenSmash could not verify the account. Sign in again.")
        if code == 404:
            raise Problem("This OpenSmash account server does not offer SSU Friends yet. Online play is still available.")
        if code == 429:
            raise Problem(MESSAGES["slow"])
        if code != 200 or len(raw) > 128 * 1024:
            raise Problem(FAILED)
        data = json.loads(raw)
        if not isinstance(data, dict):
            raise Problem(FAILED)
        if data.get("error") == "compat":
            raise Mismatch(MESSAGES["compat"])
        if "error" in data:
            raise Problem(MESSAGES.get(data["error"], FAILED))
        return data
    except (ValueError, TypeError, OSError, RuntimeError, RecursionError):
        raise Problem(FAILED) from None


def name(row):
    return " ".join("".join(c for c in row["name"] if c.isprintable()).split())[:45] or "Player"


class Client:
    def __init__(self, native, send, remember):
        self.native = native
        self.send = send
        self.remember = remember
        self.pending = set()
        self.requests = 0
        self.inbox_lock = _thread.allocate_lock()
        self.running = True
        self.visible = True

    def call(self, op, **payload):
        if not self.running:
            raise Problem("Sign in again to use SSU Friends.")
        result = self.send(op, payload)
        if not self.running:
            raise Problem("OpenSmash account disconnected.")
        return result

    def choose(self, title, choices, hint="Select / Back", index=0):
        press, pos = self.native.choose(title, choices, hint, index, 0)
        return pos if press == SELECT and 0 <= pos < len(choices) else -1

    def notice(self, message):
        self.choose("SSU Friends", ["Back"], message)

    def wait(self, message):
        self.native.choose("SSU Friends", [], message, 0, 0)

    def lobby(self):
        region, protocol, compat, tag, busy, inside = self.native.friend_info()
        if busy:
            return {"activity": "busy"}, None
        if region not in REGIONS or protocol not in (2, 3) or not re.fullmatch(r"p1-[0-9a-f]{16}", compat):
            return {"activity": "available"}, None
        fields = dict(region=region, protocol=protocol, compat=compat)
        if tag:
            return {"activity": "hosting", "room": dict(fields, room=tag)}, None
        return {"activity": "available"}, None if inside else fields

    def pulse(self, background=False):
        # Serialize heartbeat snapshots with invite decisions. A delayed reply
        # must never re-announce an invitation the player already dismissed.
        if not self.running or not self.inbox_lock.acquire(not background):
            return
        try:
            presence, _ = self.lobby()
            status = self.call("heartbeat", **presence)
            if status.get("enabled") is False:
                self.running = False
                self.remember(False)
                self.native.friend_notify(0, 0)
                return
            self.visible = status["visible"]
            pending = set(status["pending"])
            requests = status["requests"]
            if self.visible and background and (pending - self.pending or requests > self.requests):
                self.native.friend_notify(int(bool(pending - self.pending)), int(requests > self.requests))
            elif not self.visible or (self.pending and not pending) or (self.requests and not requests and not pending):
                self.native.friend_notify(0, 0)
            self.pending, self.requests = pending, requests
        finally:
            self.inbox_lock.release()

    def resolve(self, op, body):
        with self.inbox_lock:
            result = self.call(op, **body)
            if not (result.get("ok") if op == "decline" else result.get("destination")):
                raise Problem(MESSAGES["expired"])
            self.pending.discard(body["invite"])
            self.native.friend_notify(0, 0)
            return result

    def pick(self, title, rows, render):
        start = 0
        if not rows:
            self.notice("No entries here yet.")
            return None
        while True:
            items = rows[start:start + 12]
            labels = [render(p) for p in items]
            if start + len(items) < len(rows):
                labels.append("Next page")
            if start:
                labels.append("Previous page")
            pos = self.choose(title, labels + ["Back"])
            if pos < 0 or pos >= len(labels):
                return None
            if pos < len(items):
                return items[pos]
            start += 12 if labels[pos] == "Next page" else -12

    def search(self):
        action, _, term = self.native.mod_view(KEYBOARD, "", -1, 1, 10, [], [], "")
        if action != DONE or not term.strip():
            return
        self.wait("Finding OpenSmash players")
        matches = self.call("search", name=term.strip())["people"]
        if not matches:
            self.notice("No match. Enter the exact OpenSmash name. The other player must also enable SSU Friends.")
            return
        p = self.pick("Add friend", matches, name)
        if p and self.choose(name(p), ["Send friend request", "Back"]) == 0:
            self.call("request", peer=p["ref"])
            self.notice("Friend request sent.")

    def join(self, row):
        invite = row["invite"]
        region, protocol = invite["region"], invite["protocol"]
        dest = "%s   /   Netplay %d" % (REGIONS[region], protocol)
        action = self.choose(name(row), ["Accept", "Decline", "Back"], dest)
        body = dict(peer=row["ref"], invite=invite["ref"])
        if action == 1:
            self.resolve("decline", body)
            return "declined"
        if action != 0:
            return
        _, local = self.lobby()
        if not local:
            raise Problem("Leave the current match or room and connect to the official public lobby first.")
        if local["region"] != region or local["protocol"] != protocol:
            raise Problem("This room uses %s. Match these settings in Online and reopen SSU." % dest)
        self.wait("Checking the room, game version and active mods")
        target = self.call("check", **body, **local)["destination"]
        tag = target.get("room")
        if not isinstance(tag, str) or not re.fullmatch("[0-9a-f]{16}", tag) or target != dict(local, room=tag):
            raise Problem(FAILED)
        # Check the actual public room before consuming the invite. No direct connection.
        errors = {-2: "The lobby did not reply. Try again.", -3: "This room is full or closed.",
                  -1: "Leave the match or current room before joining."}
        found = self.native.friend_find(tag, False)
        if found != 1:
            raise Problem(errors.get(found, "The room is not listed. Check that the host is still in the lobby."))
        try:
            if self.resolve("join", dict(body, **local)).get("destination") != target:
                raise Problem(MESSAGES["closed"])
        except Exception:
            # Discard just the proposed room, leaving any previous target intact.
            self.native.friend_find("", 2)
            raise
        found = self.native.friend_find(tag, True)
        if found != 1:
            raise Problem(errors.get(found, MESSAGES["closed"]))
        return "selected"

    def open_invites(self, inbox):
        if not inbox:
            self.notice("No pending game invites.")
            return
        row = inbox[0] if len(inbox) == 1 else self.pick("Invites", inbox,
            lambda x: name(x) + "    " + REGIONS[x["invite"]["region"]])
        if not row:
            return
        try:
            return self.join(row)
        except Mismatch:
            self.native.mod_view(ABOUT, "warnings", 1, 1, 0,
                [(0, "Game or mod mismatch", "", "", 0)],
                ["The game version or active mods differ from the host's setup.",
                 "Check the game update, enabled mods and mod versions in Settings > Mods.",
                 "The invite stays available until it expires. No mods were changed."],
                "SSU Friends    /    " + name(row))
        except Problem as exc:
            self.notice(str(exc))

    def person(self, p):
        state = p["state"]
        options = {
            "received": [("Accept request", "accept"), ("Decline request", "remove")],
            "sent": [("Cancel request", "remove")],
            "blocked": [("Unblock player", "unblock")],
            "friend": [("Withdraw invitation", "withdraw") if p["sent"] else ("Invite to room", "invite"),
                       ("Remove friend", "remove")],
        }[state]
        if state != "blocked":
            options.append(("Block player", "block"))
        index = self.choose(name(p), [v[0] for v in options] + ["Back"])
        if not 0 <= index < len(options):
            return
        title, op = options[index]
        if op in ("block", "remove", "unblock") and self.choose(title + "?", ["Cancel", title], name(p)) != 1:
            return
        if op == "invite":
            if not self.visible:
                raise Problem("Turn off Appear offline to invite friends.")
            if self.lobby()[0]["activity"] != "hosting":
                raise Problem(MESSAGES["host"])
            self.pulse()
        self.call(op, peer=p["ref"])
        if op == "invite":
            self.notice("Invitation sent. It expires in five minutes.")

    def directory(self, first=None):
        """Collect bounded replies on the service worker. Sort once for the menu."""
        data = self.call("list") if first is None else first
        if not data.get("enabled"):
            return data
        page = data
        people = list(data["people"])
        cursor = ""
        # At most 500 relationships and 200 blocks. Allow one more page
        # for a list changing while it is being read. Never loop on bad replies.
        for _ in range(7):
            after = page.get("next")
            if not after:
                break
            if not isinstance(after, str) or after <= cursor or len(after) > 36:
                raise Problem(FAILED)
            cursor = after
            page = self.call("list", after=after)
            if not page.get("enabled"):
                return page
            people.extend(page["people"])
        if page.get("next") or len(people) > 800:
            raise Problem(FAILED)
        people.sort(key=lambda p: (name(p).casefold(), p["ref"]))
        return dict(data, people=people, next=None)

    def show(self, invites_only=False):
        try:
            self.wait("Checking the OpenSmash account")
            data = self.call("list")
            if not data.get("enabled"):
                if self.choose("Enable SSU Friends?", ["Enable SSU Friends", "Cancel"],
                               "Allow exact name searches. Only accepted friends can see availability and send invites.") != 0:
                    return
                data = self.call("enable")
            self.remember(True)
            self.pulse()
            index = 0
            while self.running:
                data = self.directory(data)
                if not data.get("enabled"):
                    break
                people = data["people"]
                friends = [p for p in people if p["state"] == "friend"]
                inbox = [p for p in friends if p.get("invite")]
                requests = [p for p in people if p["state"] in ("sent", "received")]
                blocked = [p for p in people if p["state"] == "blocked"]
                self.visible = data["visible"]
                title_name = name(data)
                data = None  # refresh after an action
                if invites_only:
                    result = self.open_invites(inbox)
                    if result == "declined" and len(inbox) > 1:
                        continue
                    return result

                lines = ["Friends    %d online / %d" % (sum(p["status"] != "offline" for p in friends), len(friends)),
                         "Add friend", "Requests    %d" % len(requests), "Invites    %d" % len(inbox),
                         "Appear offline    " + ("Off" if self.visible else "On"), "Blocked players",
                         "Refresh", "Disable SSU Friends", "Back"]
                index = self.choose("SSU Friends    " + title_name, lines, index=index)
                if index < 0 or index == 8:
                    return
                try:
                    if index == 1:
                        self.search()
                    elif index == 3:
                        result = self.open_invites(inbox)
                        if result == "selected":
                            return result
                    elif index == 4:
                        self.call("visibility", visible=not self.visible)
                        self.pulse()
                    elif index == 6:
                        self.pulse()
                    elif index == 7:
                        if self.choose("Disable SSU Friends?", ["Cancel", "Disable and remove friends"],
                                       "Removes the friends list, requests, blocks and invitations for this account.") == 1:
                            self.call("disable")
                            self.running = False
                            self.native.friend_notify(0, 0)
                            self.remember(False)
                            return
                    else:
                        title, rows = {0: ("Friends", friends), 2: ("Requests", requests), 5: ("Blocked", blocked)}[index]
                        def display(x):
                            state = x["status"] if index == 0 else x["state"]
                            return name(x) + "    " + state.capitalize()
                        p = self.pick(title, rows, display)
                        if p:
                            self.person(p)
                except Problem as exc:
                    self.notice(str(exc))
        except Problem as exc:
            self.notice(str(exc))
        except (OSError, ValueError, KeyError, TypeError, IndexError, RuntimeError):
            self.notice(FAILED)
