"""SSU Friends load checks with synthetic identities and a fresh local PostgreSQL.
Run unprivileged on Linux with psycopg 3 and initdb/pg_ctl in PATH.
No TCP listener, production connection, accounts or game installation required.
"""
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
import json
import os
from pathlib import Path
from subprocess import run, DEVNULL
import tempfile
from threading import Barrier
from time import monotonic
from uuid import UUID

import psycopg
from psycopg.types.json import Jsonb
from check_flow import GUEST, Player, ROOT


@contextmanager
def disposable():
    if os.geteuid() == 0:
        raise RuntimeError("Use an ordinary unprivileged account.")
    with tempfile.TemporaryDirectory(prefix="friends-", dir="/tmp") as folder:
        data = Path(folder)/"data"
        run(["initdb","-D",data,"-U","fixture","--encoding=UTF8","--no-locale",
             "--auth-local=trust","--auth-host=reject","--no-sync"],check=True,stdout=DEVNULL)
        opts = (f"-k {folder} -c listen_addresses='' -c max_connections=120 "
                "-c shared_buffers=32MB -c jit=off -c fsync=off -c statement_timeout=15000")
        run(["pg_ctl","-D",data,"-l",Path(folder)/"server.log","-o",opts,"-w","start"],
            check=True,stdout=DEVNULL)
        try:
            yield folder
        finally:
            run(["pg_ctl","-D",data,"-m","fast","-w","stop"],check=True,stdout=DEVNULL)


def account(i):
    return str(UUID(int=1000+i))


def profile(i):
    return f"Guest{i:03}#AA00"


def connect(addr):
    return psycopg.connect(host=addr,port=5432,user="fixture",dbname="postgres",
                           autocommit=True,connect_timeout=10)


def seed(db):
    db.execute("""create role anon; create role authenticated;
       create schema auth; create table auth.users(id uuid primary key);
       create table public.profiles(id uuid primary key,username text,tag text);
       create function auth.uid() returns uuid language sql stable as $$
       select nullif(current_setting('test.uid',true),'')::uuid $$""")
    with db.cursor() as cur:
        cur.executemany("insert into auth.users values (%s)",[(account(i),) for i in range(502)])
        cur.executemany("insert into public.profiles values (%s,%s,'AA00')",
                        [(account(i),f"Guest{i:03}") for i in range(502)])
    db.execute((ROOT/"001_friends.sql").read_text("utf-8"))
    db.execute("set role authenticated")


def post(db, i, op, body):
    db.execute("select set_config('test.uid',%s,false)",(account(i),))
    return db.execute("select public.ssu_friends_v1(%s,%s)::text",
                      (op,Jsonb(body))).fetchone()[0].encode()


class Screen(Player):
    def __init__(self, db):
        super().__init__(db,0)
        self.lengths = []
        self.pages = []
        self.expect_tag = ""
        self.room = GUEST

    def account_post(self, path, key, access, text):
        obj = json.loads(text)
        data = post(self.db,0,obj["op"],obj["payload"])
        assert len(data) <= 128*1024
        if obj["op"] == "list":
            self.lengths.append(len(data))
        return 200,data

    def friend_find(self, tag, select):
        assert tag == self.expect_tag
        self.selections.append(select)
        return 1

    def choose(self, title, rows, *args):
        if title in ("Friends","Invites"):
            names = [row.split()[0] for row in rows if row.startswith("Guest")]
            assert len(names) <= 12
            self.pages.extend(names)
        return super().choose(title, rows, *args)


def burst(addr, work):
    barrier = Barrier(len(work),timeout=20)
    def act(params):
        with connect(addr) as con:
            con.execute("set role authenticated")
            barrier.wait()
            start = monotonic()
            result = json.loads(post(con,*params))
            return start,monotonic(),result
    with ThreadPoolExecutor(max_workers=len(work)) as pool:
        out = list(pool.map(act,work))
    elapsed = max(t[1] for t in out) - min(t[0] for t in out)
    return [t[2] for t in out],elapsed


def exercise(addr,db):
    def api(i,op,**body):
        return json.loads(post(db,i,op,body))

    def incoming(i):
        who = api(i,"search",name=profile(0))["people"][0]
        return who["ref"]

    def establish(start,end):
        for i in range(start,end+1):
            assert api(i,"enable")["enabled"]
            target = incoming(i)
            assert api(i,"request",peer=target)["ok"]
            # Read the peer reference as the receiving account would, from the list.
            if i == start:
                assert api(i,"list")["people"][0]["state"] == "sent"
        page = ui.client.directory()
        for row in page["people"]:
            if row["state"] == "received":
                assert api(0,"accept",peer=row["ref"])["ok"]
        previous = len(ui.lengths)
        rows = ui.client.directory()["people"]
        assert len(ui.lengths)-previous == (end+99)//100
        assert [p["name"] for p in rows] == [profile(i) for i in range(1,end+1)]
        assert all(p["state"] == "friend" for p in rows)
        ui.pages.clear()
        ui.play("Friends", *(["Next page"]*((end-1)//12)), "Back", "Back")
        assert ui.pages == [r["name"] for r in rows]
        print(f"PASS {end} friends, {(end+99)//100} database pages, {(end+11)//12} menu pages, all names reachable",flush=True)

    ui = Screen(db)
    ui.play("Enable SSU Friends","Back")
    establish(1,300)
    assert api(0,"list",after="invalid") == {"error":"invalid"}
    assert api(0,"heartbeat",activity="available")["pending"] == []
    target = incoming(1)
    for i in range(1,101):
        place = dict(region="na-east",protocol=2,compat=GUEST[2],room=f"{i:016x}")
        assert api(i,"heartbeat",activity="hosting",room=place)["enabled"]
    jobs = [(i,"invite",{"peer":target}) for i in range(1,101)]
    replies,secs = burst(addr,jobs)
    assert len(replies) == 100 and all(r == {"ok":True} for r in replies)
    ui.client.pulse(True)
    ui.client.pulse(True)
    assert ui.popups == [(1,0)] and len(ui.client.pending) == 100
    before = set(ui.client.pending)
    inbox = [p for p in ui.client.directory()["people"] if p["invite"]]
    assert len(inbox) == 100 and before == {p["invite"]["ref"] for p in inbox}
    assert all(api(i,"list")["people"][0]["sent"] for i in range(1,101))
    ui.pages.clear()
    ui.play(*(["Next page"]*8),"Back",invites_only=True)
    assert ui.pages == [profile(i) for i in range(1,101)]
    print(f"PASS 100 distinct concurrent senders to one inbox, {secs:.3f} s local burst, 100 unique invites over 9 pages, one notification",flush=True)
    assert api(1,"invite",peer=target)["ok"]
    ui.client.pulse(True)
    assert ui.client.pending == before and ui.popups == [(1,0)]
    ui.play(*(["Next page"]*8),profile(100),"Decline","Back",invites_only=True)
    ui.client.pulse(True)
    assert ui.client.pending == before - {inbox[99]["invite"]["ref"]}
    assert not api(100,"list")["people"][0]["sent"]
    ui.expect_tag = f"{1:016x}"
    assert ui.play(profile(1),"Accept",invites_only=True) == "selected"
    assert ui.selections == [False,True]
    ui.client.pulse(True)
    assert ui.client.pending == {p["invite"]["ref"] for p in inbox[1:99]}
    assert not api(1,"list")["people"][0]["sent"]
    item = inbox[1]
    choices = {"peer":item["ref"],"invite":item["invite"]["ref"],
               "region":"na-east","protocol":2,"compat":GUEST[2]}
    simultaneous,_ = burst(addr,[(0,"join",choices)]*2)
    assert sum("destination" in p for p in simultaneous) == 1
    assert {"error":"expired"} in simultaneous
    remaining = inbox[2:99]
    jobs = [(0,"decline",dict(peer=p["ref"],invite=p["invite"]["ref"])) for p in remaining]
    cleared,_ = burst(addr,jobs)
    assert all(p == {"ok":True} for p in cleared)
    ui.client.pulse(True)
    assert not ui.client.pending and ui.popups[-1] == (0,0)
    assert all(not api(i,"list")["people"][0]["sent"] for i in range(1,101))
    print("PASS retry deduplicated, decline and accept removed only selected invites, simultaneous double accept consumed once, all 100 cleared",flush=True)
    establish(301,500)
    assert api(501,"enable")["enabled"]
    assert api(501,"request",peer=target) == {"error":"limit"}
    assert len(ui.client.directory()["people"]) == 500
    print(f"PASS 501st relationship rejected safely, largest list response {max(ui.lengths)} bytes within 128 KiB",flush=True)


if __name__ == "__main__":
    with disposable() as addr, connect(addr) as db:
        seed(db)
        exercise(addr,db)
