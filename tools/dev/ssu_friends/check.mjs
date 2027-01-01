// Local development database only. Each test account is a synthetic identity.
import {PGlite} from '@electric-sql/pglite'
import {readFileSync} from 'node:fs'
import {createInterface} from 'node:readline'
import assert from 'node:assert/strict'

const db = new PGlite()
const database = await db.query("select version()")
const actors = ['Ada', 'Sam', 'Rae', 'Sam', 'Tess', 'Max', 'Nia', 'Bo', 'Kai']
const ids = actors.map((_,n)=> '00000000-0000-4000-8000-00000000000'+(n+1))
const [A,B,C,D,E,F] = actors.keys()
const dest = {region:'na-east',protocol:2,compat:'p1-0123456789abcdef',room:'0123456789abcdef'}
const ready = {activity:'available'}
const host = {activity:'hosting',room:dest}
const json = x => JSON.stringify(x)
async function call(actor,op,payload={}) {
    await db.query("select set_config('test.uid', $1, false)",[ids[actor] || ''])
    const q = await db.query('select public.ssu_friends_v1($1, $2::jsonb) as result',[op,json(payload)])
    return q.rows[0].result
}
async function run(){
    await db.exec("create role anon; create role authenticated; create schema auth; create table auth.users(id uuid primary key); create table public.profiles(id uuid primary key,username text,tag text);")
    await db.exec("create function auth.uid() returns uuid language sql stable as $$ select nullif(current_setting('test.uid', true),'')::uuid $$;")
    for (const [i,name] of actors.entries()) {
        await db.query('insert into auth.users values($1)', [ids[i]])
        await db.query('insert into public.profiles values($1,$2,$3)', [ids[i],name,i===E?'7':i===F?'12345':'AA0'+i])
    }
    await db.exec(readFileSync(process.argv[2],'utf8'))
    await db.exec('set role authenticated')
    if(process.argv[3]==='--pipe'){
        console.log('READY')
        for await(const row of createInterface({input:process.stdin})) {
            const [user,op,body] = JSON.parse(row)
            console.log(json(await call(user,op,body)))
        }
        return
    }
    console.log(database.rows[0].version.split('(')[0])
    await assert.rejects(()=>call(-1,'list'),{code:'42501'})
    await assert.rejects(()=>db.query('select * from ssu_friends.members'),{code:'42501'})
    await db.exec('reset role;set role anon')
    await assert.rejects(()=>call(A,'enable'),{code:'42501'})
    await db.exec('reset role;set role authenticated')
    assert.equal((await call(A,'list')).enabled,false)
    assert.equal((await call(A,'enable',{actor:ids[B]})).name,'Ada#AA00')
    const search=async(i,name)=>(await call(i,'search',{name})).people
    const list=async i=>(await call(i,'list')).people
    assert.equal((await search(A,'Sam')).length,0)
    for(const i of [B,C,D,E,F]) await call(i,'enable')
    assert.equal((await search(A,'Tess#0007'))[0].name,'Tess#0007')
    assert.equal((await search(A,'Max#12345'))[0].name,'Max#12345')
    assert.equal((await search(A,'Sa%')).length,0)
    assert.equal((await search(A,'SAM')).length,2)
    const b={peer:(await search(A,'sam#aa01'))[0].ref}
    const a={peer:(await search(B,'ADA'))[0].ref}
    const c={peer:(await search(A,'Rae'))[0].ref}
    assert(!ids.includes(a.peer))
    assert.equal((await call(C,'invite',b)).error,'friend_required')
    assert((await call(A,'request',b)).ok)
    assert((await call(A,'request',b)).ok)
    assert.equal((await call(B,'request',a)).error,'incoming')
    assert.equal((await call(A,'accept',b)).error,'unavailable')
    assert.equal((await list(B))[0].state,'received')
    assert.equal((await call(B,'heartbeat',ready)).requests,1)
    assert((await call(B,'accept',a)).ok)
    assert.equal((await call(A,'invite',b)).error,'host')
    assert.equal((await call(A,'heartbeat',{activity:'hosting',room:{...dest,region:'unknown'}})).error,'invalid')
    await call(A,'heartbeat',host)
    assert.equal((await list(B))[0].status,'hosting')
    assert.equal((await list(C)).length,0)
    await call(A,'invite',b)
    const invite=async()=>({...a, invite:(await list(B))[0].invite.ref})
    let click=await invite()
    assert.equal((await call(C,'join',{...click,...dest})).error,'friend_required')
    assert.equal((await call(B,'join',{...click,...dest,region:'eu'})).error,'region')
    assert.equal((await call(B,'join',{...click,...dest,protocol:3})).error,'protocol')
    assert.equal((await call(B,'join',{...click,...dest,compat:'other'})).error,'compat')
    assert.deepEqual((await call(B,'heartbeat',ready)).pending,[click.invite])
    assert.deepEqual((await call(B,'join',{...click,...dest})).destination,dest)
    assert.equal((await list(B))[0].invite,null)
    assert.equal((await list(A))[0].sent,false)
    assert.deepEqual((await call(B,'heartbeat',ready)).pending,[])
    assert.equal((await call(B,'join',{...click,...dest})).error,'expired')
    await call(A,'invite',b)
    const second=await invite()
    assert.notEqual(second.invite,click.invite)
    assert.equal((await call(B,'decline',click)).error,'expired')
    assert((await call(B,'decline',second)).ok)
    assert.equal((await call(B,'decline',second)).error,'expired')
    assert.deepEqual((await call(B,'heartbeat',ready)).pending,[])
    assert.equal((await list(A))[0].sent,false)
    assert.equal((await list(B))[0].invite,null)
    await call(A,'invite',b)
    await call(A,'withdraw',b)
    assert.equal((await list(B))[0].invite,null)
    await call(A,'invite',b)
    click=await invite()
    await call(A,'heartbeat',ready)
    assert.equal((await call(B,'join',{...click,...dest})).error,'expired')
    await call(A,'heartbeat',host)
    await call(A,'invite',b)
    click=await invite()
    await db.exec("reset role;update ssu_friends.invitations set expires=now()-interval '1 second';update public.profiles set username='Eve' where username='Ada';set role authenticated")
    assert.equal((await call(B,'join',{...click,...dest})).error,'expired')
    assert.equal((await list(B))[0].name,'Eve#AA00')
    await db.exec("reset role;update ssu_friends.members set last_seen=now()-interval '100 seconds';set role authenticated")
    assert.equal((await list(B))[0].status,'offline')
    await call(A,'heartbeat',host)
    await call(B,'heartbeat',ready)
    await call(A,'invite',b)
    await call(A,'visibility',{visible:false})
    assert.equal((await list(B))[0].status,'offline')
    assert.equal((await list(B))[0].invite,null)
    assert.equal((await search(B,'Eve')).length,0)
    await call(A,'visibility',{visible:true})
    assert.equal((await search(B,'Eve')).length,1)
    await call(A,'heartbeat',host)
    await call(A,'invite',b)
    click=await invite()
    await call(B,'block',a)
    assert.equal((await list(A)).length,0)
    assert.equal((await list(B))[0].state,'blocked')
    assert.equal((await search(A,'Sam#AA01')).length,0)
    assert.equal((await call(A,'request',b)).error,'unavailable')
    assert.equal((await call(B,'join',{...click,...dest})).error,'unavailable')
    await call(B,'unblock',a)
    assert.equal((await list(B)).length,0)
    await call(A,'request',c)
    await call(C,'remove',a)
    assert.equal((await list(A)).length,0)
    for(let n=0;n<20;n++) await search(E,'Sam')
    assert.equal((await call(E,'search',{name:'Sam'})).error,'slow')
    await call(A,'disable')
    assert.equal((await call(A,'list')).enabled,false)
    console.log('PASS identity, permissions, opt-in, search, relationships, presence, invites, mismatches, expiry, privacy and rate limits')
}
try {await run()} catch(e){console.error(e.message,e.detail||'',e.where||'',e.position||'',e.stack?.split('\n').filter(l=>l.includes('.mjs:')).slice(-3));process.exitCode=1} finally {await db.close()}
