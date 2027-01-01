import {PGlite} from "@electric-sql/pglite"
import {readFileSync} from "node:fs"
import assert from "node:assert/strict"

const db = new PGlite()
await db.exec(`
create role anon;
create role authenticated;
create schema auth;
create table auth.users(id uuid primary key);
create function auth.uid() returns uuid language sql as $$select current_setting('test.uid')::uuid$$;
create table public.profiles(id uuid primary key,username text,tag int);
insert into auth.users select ('00000000-0000-0000-0000-'||lpad(i::text,12,'0'))::uuid from generate_series(1,3) i;
insert into public.profiles select id,'user'||right(id::text,1),123 from auth.users;
`)
await db.exec(readFileSync('server/friends.sql','utf8'))

async function call(who,op,peer=null,lobby=null){
 await db.exec("set role authenticated; set test.uid='00000000-0000-0000-0000-00000000000"+who+"'")
 return (await db.query('select os_friends($1,$2,$3) as data',[op,peer?'user'+peer+'#0123':null,lobby])).rows[0].data
}

const code1 = "E2ABC-12345"
const code2 = "N4DEF-67892"
const code3 = "S3GHJ-45678"

// Friend requests and open hosting
await call(1,"request",2)
assert.equal((await call(1,"accept",2))[0].kind,"sent")
await call(1,"host",null,code1)
assert.equal((await call(2,"list"))[0].code,null)
assert.equal((await call(2,"accept",1))[0].code,code1)
await call(3,"request",1)
await call(1,"accept",3)

// Invite -> Accept pairing: inviter (1) is Host, accepter (2) is Guest, same room code; user 3 sees nothing of the private invite
await call(1,"offline")
await call(1,"invite",2,code2)
let u2 = (await call(2,"list")).find(c => c.name === "user1#0123")
assert.equal(u2.invited, true)
assert.equal(u2.pair_kind, "invite")
assert.equal(u2.pair_status, "pending")
assert.equal(u2.pair_incoming, true)
assert.equal(u2.pair_room, code2)
assert.equal((await call(3,"list")).find(c => c.name === "user1#0123").code, null)

await call(2,"accept_pair",1)
let u1After = (await call(1,"list")).find(c => c.name === "user2#0123")
let u2After = (await call(2,"list")).find(c => c.name === "user1#0123")
assert.equal(u1After.pair_status, "accepted")
assert.equal(u1After.pair_host, true)
assert.equal(u1After.pair_room, code2)
assert.equal(u2After.pair_status, "accepted")
assert.equal(u2After.pair_host, false)
assert.equal(u2After.pair_room, code2)

// Leave / decline pairing
await call(2,"decline_pair",1)
assert.equal((await call(1,"list")).find(c => c.name === "user2#0123").pair_status, null)

// Ask to join when target (2) is in-game (not hosting): if 2 accepts without lobby, requester (1) becomes Host and 2 becomes Guest
await call(2,"in_game")
assert.equal((await call(1,"list")).find(c => c.name === "user2#0123").in_game, true)
await call(1,"ask_join",2,code3)
let u2Req = (await call(2,"list")).find(c => c.name === "user1#0123")
assert.equal(u2Req.pair_kind, "join_request")
assert.equal(u2Req.pair_status, "pending")
assert.equal(u2Req.pair_incoming, true)
await call(2,"accept_pair",1)
let u1Host = (await call(1,"list")).find(c => c.name === "user2#0123")
let u2Guest = (await call(2,"list")).find(c => c.name === "user1#0123")
assert.equal(u1Host.pair_status, "accepted")
assert.equal(u1Host.pair_host, true)
assert.equal(u1Host.pair_room, code3)
assert.equal(u2Guest.pair_status, "accepted")
assert.equal(u2Guest.pair_host, false)
assert.equal(u2Guest.pair_room, code3)

// Ask to join when target (2) is already hosting room code1: accepting with lobby=code1 keeps 2 as Host and 1 as Guest
await call(1,"decline_pair",2)
await call(2,"in_game",null,code1)
await call(1,"ask_join",2,code3)
await call(2,"accept_pair",1,code1)
u1Host = (await call(1,"list")).find(c => c.name === "user2#0123")
u2Guest = (await call(2,"list")).find(c => c.name === "user1#0123")
assert.equal(u1Host.pair_host, false)
assert.equal(u1Host.pair_room, code1)
assert.equal(u2Guest.pair_host, true)
assert.equal(u2Guest.pair_room, code1)

// Blocking clears links and pairings
await call(2,"block",1)
await call(1,"request",2)
assert.equal((await call(2,"list")).find(c => c.name === "user1#0123").kind,"blocked")
await call(2,"unblock",1)
assert.equal((await call(2,"list")).length,0)

// Validation & security
await assert.rejects(call(1,"host",null,"12345-12345"))
await assert.rejects(db.query("select * from opensmash_social.presence"))
await assert.rejects(db.query("select * from opensmash_social.pairings"))
await db.exec("reset role; update opensmash_social.presence set expires=now()-interval '1 second'")
assert.equal((await call(3,"list")).find(c => c.name === "user1#0123").online,false)
await db.exec("set role anon")
await assert.rejects(db.query("select os_friends('list')"))
await db.close()
console.log("Friends database checks passed")
