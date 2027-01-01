"""Loopback only. Extend OpenSmash's local sign-in fixture with the Friends RPC."""
from base64 import urlsafe_b64encode
from contextlib import contextmanager, ExitStack
from hashlib import sha256
from http.client import HTTPConnection
from http.server import ThreadingHTTPServer
import importlib.util
import json
import secrets
import threading
from types import SimpleNamespace
from urllib.parse import parse_qs, urlencode, urlsplit

import psycopg

import ssu_friends as social
from check_eight import ClientPad, USERS
from check_scale import account, connect, disposable, post, seed

LOCAL = "127.0.0.1"
KEY = "local-fixture"
TOKEN = "/auth/v1/token?grant_type="
LOGOUT = "/auth/v1/logout"


def service(fixture, folder, index, room):
    # Upstream has one user per instance. Keep separate sessions and one common DB.
    spec = importlib.util.spec_from_file_location("fake_accounts", fixture)
    sdk = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(sdk)
    sdk.opts = SimpleNamespace(uid=account(index), name=USERS[index].split("#")[0],
                               log=None, no_mastery=True, secret_file=None, discord=None)
    sdk.log = lambda *args: None
    auth_lock = threading.Lock()

    class Account(sdk.H):
        def do_GET(self):
            if urlsplit(self.path).path != "/auth/v1/authorize":
                return self.send(404, {})
            with auth_lock:
                super().do_GET()

        def do_POST(self):
            try:
                size = int(self.headers.get("Content-Length", "0"))
            except ValueError:
                return self.send(400, {})
            if not 0 <= size <= 4096:
                return self.send(413, {})
            if self.headers.get("apikey") != KEY:
                return self.send(401, {})
            path = urlsplit(self.path).path
            with auth_lock:
                if path == "/auth/v1/token":
                    return super().do_POST()
                if not self.headers.get("Authorization", "").startswith("Bearer ") or not self.bearer_ok():
                    return self.send(401, {})
                if path == LOGOUT:
                    sdk.state["access"].clear()
                    sdk.state["refresh"].clear()
                    return self.send(204, b"")
            if path != social.ENDPOINT:
                return self.send(404, {})
            try:
                body = json.loads(self.rfile.read(size))
                if (not isinstance(body, dict) or set(body) != {"op", "payload"}
                        or not isinstance(body["op"], str) or not isinstance(body["payload"], dict)):
                    return self.send(400, {})
            except (ValueError, RecursionError):
                return self.send(400, {})
            op, fields = body["op"], body["payload"]
            # Only the known local lobby host may announce this particular room.
            # Test adapters without an authority are limited to the load checks.
            if op == "heartbeat" and fields.get("activity") == "hosting" and hasattr(room, "owns"):
                if not room.owns(index, fields.get("room")):
                    return self.send(200, {"error": "host"})
            # No client field selects the actor. Each request has a fresh connection.
            with psycopg.connect(host=folder, port=5432, user="friends_api", dbname="postgres",
                                 autocommit=True, connect_timeout=5) as db:
                result = post(db, index, op, fields)
            self.send(200, result)

    return Account


@contextmanager
def listener(handler):
    with ThreadingHTTPServer((LOCAL, 0), handler) as httpd:
        task = threading.Thread(target=httpd.serve_forever, args=(0.05,), daemon=True)
        task.start()
        try:
            yield httpd.server_port
        finally:
            httpd.shutdown()
            task.join()


def exchange(port, path, data=None, access=""):
    conn = HTTPConnection(LOCAL, port, timeout=8)
    headers = {"apikey": KEY, "Content-Type": "application/json"}
    if access:
        headers["Authorization"] = "Bearer " + access
    try:
        conn.request("GET" if data is None else "POST", path, data, headers)
        reply = conn.getresponse()
        return reply.status, reply.read(), reply.getheader("Location")
    finally:
        conn.close()


def sign_in(port, user):
    # Run the upstream fixture's local PKCE round trip. No provider is contacted.
    verifier = secrets.token_urlsafe(48)
    challenge = urlsafe_b64encode(sha256(verifier.encode()).digest()).rstrip(b"=").decode()
    callback = f"http://{LOCAL}:{port}/callback"
    params = urlencode(dict(provider="discord", redirect_to=callback, code_challenge=challenge,
                            code_challenge_method="S256"))
    status, _, location = exchange(port, "/auth/v1/authorize?" + params)
    if status != 302 or not location.startswith(callback + "?"):
        raise RuntimeError("Local sign-in failed.")
    code = parse_qs(urlsplit(location).query)["code"][0]
    body = json.dumps(dict(auth_code=code, code_verifier=verifier))
    return token(port, user, "pkce", body)


def token(port, user, kind, body):
    status, raw, _ = exchange(port, TOKEN + kind, body)
    if status != 200:
        raise RuntimeError("The test account session is unavailable.")
    session = json.loads(raw)
    if session["user"]["id"] != account(user):
        raise RuntimeError("Unexpected fixture identity.")
    return session["access_token"], session["refresh_token"]


class HttpPad(ClientPad):
    def __init__(self, ports, user, room, lock):
        super().__init__(None, user, room, lock)
        self.port = ports[user]
        self.access, self.renewal = sign_in(self.port, user)
        self.arrival = threading.Event()
        self.new_request = threading.Event()
        self.renewals = 0

    def account_post(self, path, key, access, text):
        return exchange(self.port, path, text, access)[:2]

    def send(self, op, payload):
        try:
            return social.request(self, KEY, self.access, op, payload)
        except social.Expired:
            body = json.dumps({"refresh_token": self.renewal})
            self.access, self.renewal = token(self.port, self.user, "refresh_token", body)
            self.renewals += 1
            return social.request(self, KEY, self.access, op, payload)

    def friend_notify(self, invitations, requests):
        super().friend_notify(invitations, requests)
        if invitations:
            self.arrival.set()
        if requests:
            self.new_request.set()

    def logout(self):
        self.client.running = False
        exchange(self.port, LOGOUT, "{}", self.access)
        self.access = self.renewal = ""


@contextmanager
def accounts(root, count, room):
    fixture = root / "tools/dev/fake_accounts.py"
    if not fixture.is_file():
        raise FileNotFoundError("Pass the OpenSmash v0.6.8 checkout as the first argument.")
    with disposable() as folder, ExitStack() as stack:
        with connect(folder) as db:
            seed(db)
            db.execute("reset role")
            db.execute("create role friends_api login; grant authenticated to friends_api")
            for i in range(count):
                name, tag = USERS[i].split("#")
                db.execute("update public.profiles set username=%s,tag=%s where id=%s",
                           (name, tag, account(i)))
        yield [stack.enter_context(listener(service(fixture, folder, i, room))) for i in range(count)]
