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
const code="E2ABC-12345"
await call(1,"request",2)
assert.equal((await call(1,"accept",2))[0].kind,"sent")
await call(1,"host",null,code)
assert.equal((await call(2,"list"))[0].code,null)
assert.equal((await call(2,"accept",1))[0].code,code)
await call(3,"request",1)
await call(1,"accept",3)
await call(1,"invite",2,code)
assert.equal((await call(2,"list"))[0].invited,true)
assert.equal((await call(3,"list"))[0].code,null)
await call(2,"block",1)
await call(1,"request",2)
assert.equal((await call(2,"list"))[0].kind,"blocked")
await call(2,"unblock",1)
assert.equal((await call(2,"list")).length,0)
await assert.rejects(call(1,"host",null,"12345-12345"))
await assert.rejects(db.query("select * from opensmash_social.presence"))
await db.exec("reset role; update opensmash_social.presence set expires=now()-interval '1 second'")
assert.equal((await call(3,"list"))[0].online,false)
await db.exec("set role anon")
await assert.rejects(db.query("select os_friends('list')"))
await db.close()
console.log("Friends database checks passed")
