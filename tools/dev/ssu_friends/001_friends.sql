-- SSU Friends v1, for the OpenSmash account service owner.
-- Run once in a development project first. There are no client credentials here.
begin;
create schema ssu_friends;
revoke all on schema ssu_friends from public, anon, authenticated;

-- Only opt-in players are searchable. An opaque reference survives a rename.
create table ssu_friends.members (
    account uuid primary key references auth.users(id) on delete cascade,
    ref uuid unique not null default gen_random_uuid(),
    visible boolean not null default true,
    last_seen timestamptz,
    activity text check (activity in ('available','busy','hosting')),
    room jsonb,
    window_start timestamptz not null default now(),
    actions int not null default 0
);
create table ssu_friends.pairs (
    a uuid references ssu_friends.members on delete cascade,
    b uuid references ssu_friends.members on delete cascade,
    asked_by uuid,
    primary key(a,b),
    check(a < b and (asked_by is null or asked_by in (a,b)))
);
create table ssu_friends.blocks (
    owner uuid references ssu_friends.members on delete cascade,
    peer uuid references ssu_friends.members on delete cascade,
    primary key(owner,peer),
    check(owner <> peer)
);
create table ssu_friends.invitations (
    sender uuid references ssu_friends.members on delete cascade,
    recipient uuid references ssu_friends.members on delete cascade,
    ref uuid not null unique default gen_random_uuid(),
    destination jsonb not null,
    expires timestamptz not null default (now() + interval '5 minutes'),
    primary key(sender, recipient),
    check(sender <> recipient)
);
create index on ssu_friends.invitations (recipient);
create index on ssu_friends.invitations (expires);
create index on ssu_friends.pairs (b);
alter table ssu_friends.members enable row level security;
alter table ssu_friends.pairs enable row level security;
alter table ssu_friends.blocks enable row level security;
alter table ssu_friends.invitations enable row level security;
revoke all on all tables in schema ssu_friends from public, anon, authenticated;

-- Match OpenSmash's public name format, including older numeric tags.
create function ssu_friends.tag(t text) returns text language sql immutable set search_path = '' as $$
    select case when btrim(t) ~ '^[0-9]{1,3}$' then lpad(btrim(t),4,'0')
                when btrim(t) ~ '^[a-zA-Z0-9]{1,8}$' then upper(btrim(t))
                else '0000' end
$$;
revoke all on function ssu_friends.tag(text) from public, anon, authenticated;

-- The account service authenticates the request. No actor id, display name or
-- lobby credential in the request body can select the caller.
create function ssu_friends.dispatch(op text, payload jsonb) returns jsonb
language plpgsql security definer set search_path = '' as $$
declare
    actor uuid := auth.uid();
    peer_id uuid;
    lo uuid;
    hi uuid;
    rel ssu_friends.pairs%rowtype;
    host ssu_friends.members%rowtype;
    invitation ssu_friends.invitations%rowtype;
    result jsonb;
    dest jsonb;
    label text;
    search_term text;
    kind text;
    permitted boolean;
    after_ref uuid;
begin
    if actor is null then raise insufficient_privilege using message='Sign in required'; end if;
    if op is null or jsonb_typeof(payload) is distinct from 'object'
       or octet_length(payload::text)>1024 then return '{"error":"invalid"}'; end if;
    select p.username::text || '#' || ssu_friends.tag(p.tag::text) into label from public.profiles p where p.id=actor;
    if coalesce(label,'')='' then return '{"error":"profile"}'; end if;
    if op='enable' then
        insert into ssu_friends.members(account) values(actor) on conflict do nothing;
    end if;
    if not exists (select from ssu_friends.members m where m.account=actor) then
        return '{"enabled":false}';
    end if;

    if op='disable' then
        delete from ssu_friends.members where account=actor;
        return '{"enabled":false}';
    end if;
    if op='visibility' then
        if jsonb_typeof(payload->'visible') is distinct from 'boolean' then return '{"error":"invalid"}'; end if;
        update ssu_friends.members set visible=(payload->>'visible')::boolean,
            room=null, last_seen=null where account=actor;
        delete from ssu_friends.invitations where sender=actor;
        return '{"ok":true}';
    end if;

    if op in ('heartbeat','offline') then
        kind := case when op='offline' then 'busy' else payload->>'activity' end;
        if kind is null or kind not in ('busy','available','hosting') then return '{"error":"invalid"}'; end if;
        if kind='hosting' then
            dest := payload->'room';
            -- Only public room selectors. Never accept an address, join URL or private lobby code.
            if jsonb_typeof(dest) is distinct from 'object'
               or coalesce(dest->>'region','') not in ('na-east','eu','sa')
               or coalesce(dest->>'protocol','') not in ('2','3')
               or coalesce(dest->>'compat','') !~ '^p1-[0-9a-f]{16}$'
               or coalesce(dest->>'room','') !~ '^[0-9a-f]{16}$'
               or coalesce(dest->>'room','')='0000000000000000'
            then return '{"error":"invalid"}'; end if;
            dest := jsonb_build_object('region',dest->>'region','protocol',(dest->>'protocol')::int,
                     'compat',dest->>'compat','room',dest->>'room');
        end if;
        update ssu_friends.members set last_seen=case when visible and op<>'offline' then now() end,
            activity=kind, room=case when visible then dest end
            where account=actor returning visible into permitted;
        delete from ssu_friends.invitations where sender=actor and (destination is distinct from dest
            or expires<=now() or not permitted);
        if op='offline' then return '{"ok":true}'; end if;
        return jsonb_build_object('enabled',true,'visible',permitted,
            -- Return the opaque invite references. Counts alone miss replacement invites.
            'pending',(select coalesce(jsonb_agg(i.ref),'[]'::jsonb) from ssu_friends.invitations i
                join ssu_friends.members m on m.account=i.sender
                where i.recipient=actor and i.expires>now() and m.visible
                  and m.last_seen>now()-interval '90 seconds' and m.room=i.destination),
            'requests',(select count(*) from ssu_friends.pairs s where actor in (s.a,s.b) and s.asked_by<>actor));
    end if;

    if op in ('list','enable') then
        -- Page by public reference, independent of presence and name changes.
        -- Bound a single HTTP response even with hundreds of outstanding invites.
        if payload ? 'after' then
            if coalesce(payload->>'after','') !~ '^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$'
            then return '{"error":"invalid"}'; end if;
            after_ref := (payload->>'after')::uuid;
        end if;
        select jsonb_build_object('enabled',true,'name',label,'visible',self.visible,
            'people',coalesce((
                select jsonb_agg(batch.person order by batch.ref) from (
                select m.ref, jsonb_build_object('ref',m.ref,'name',left(p.username::text,45)||'#'||ssu_friends.tag(p.tag::text),
                    'state',relat.state,'status',case when relat.state='friend' and m.visible
                    and m.last_seen>now()-interval '90 seconds' then m.activity else 'offline' end,
                    'sent',exists(select from ssu_friends.invitations sent where sent.sender=actor
                                    and sent.recipient=m.account and sent.expires>now()),
                    'invite',case when i.ref is not null then jsonb_build_object('ref',i.ref,
                          'region',i.destination->>'region','protocol',i.destination->'protocol') end) person
                from (
                    select case when s.a=actor then s.b else s.a end peer,
                      case when s.asked_by is null then 'friend' when s.asked_by=actor then 'sent' else 'received' end state
                      from ssu_friends.pairs s where actor in (s.a,s.b)
                    union all select b.peer,'blocked' from ssu_friends.blocks b where b.owner=actor
                ) relat
                join ssu_friends.members m on m.account=relat.peer
                join public.profiles p on p.id=m.account
                left join ssu_friends.invitations i on i.sender=m.account and i.recipient=actor
                    and i.expires>now() and m.visible and m.last_seen>now()-interval '90 seconds'
                    and i.destination=m.room and relat.state='friend'
                where after_ref is null or m.ref>after_ref
                order by m.ref limit 101
                ) batch
            ),'[]'::jsonb))
        into result from ssu_friends.members self where self.account=actor;
        if jsonb_array_length(result->'people')>100 then
            result := jsonb_build_object('next', result->'people'->99->'ref')
                      || (result #- '{people,100}');
        end if;
        return result;
    end if;

    if op='search' then
        update ssu_friends.members set
            actions=case when window_start<=now()-interval '1 minute' then 1 else actions+1 end,
            window_start=case when window_start<=now()-interval '1 minute' then now() else window_start end
            where account=actor and (actions<20 or window_start<=now()-interval '1 minute');
        if not found then return '{"error":"slow"}'; end if;
        search_term:=lower(trim(payload->>'name'));
        if coalesce(length(search_term),0) not between 1 and 45 then return '{"error":"invalid"}'; end if;
        select coalesce(jsonb_agg(x),'[]'::jsonb) into result from (
            select m.ref, p.username::text||'#'||ssu_friends.tag(p.tag::text) as name
            from public.profiles p join ssu_friends.members m on m.account=p.id
            where p.id<>actor and m.visible and (lower(p.username::text)=search_term
                or lower(p.username::text||'#'||ssu_friends.tag(p.tag::text))=search_term)
              and not exists (select from ssu_friends.blocks b
                where (b.owner=actor and b.peer=p.id) or (b.peer=actor and b.owner=p.id))
            order by p.tag limit 12
        ) x;
        return jsonb_build_object('people',result);
    end if;
    if op not in ('request','accept','remove','block','unblock','invite','withdraw','decline','check','join')
       or coalesce(payload->>'peer','') !~ '^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$'
    then return '{"error":"invalid"}'; end if;
    select m.account into peer_id from ssu_friends.members m where m.ref=(payload->>'peer')::uuid;
    if peer_id is null or actor=peer_id then return '{"error":"unavailable"}'; end if;
    lo:=least(actor,peer_id); hi:=greatest(actor,peer_id);
    -- Consistent lock order for crossed requests, blocks and simultaneous accepts.
    perform 1 from ssu_friends.members where account in (lo,hi) order by account for update;
    if (select count(*) from ssu_friends.members where account in (lo,hi))<>2 then
        return '{"error":"unavailable"}';
    end if;
    if op in ('invite','request') then
        update ssu_friends.members set
            actions=case when window_start<=now()-interval '1 minute' then 1 else actions+1 end,
            window_start=case when window_start<=now()-interval '1 minute' then now() else window_start end
            where account=actor and (actions<20 or window_start<=now()-interval '1 minute');
        if not found then return '{"error":"slow"}'; end if;
    end if;
    if op='unblock' then
        delete from ssu_friends.blocks where owner=actor and peer=peer_id;
        return '{"ok":true}';
    end if;
    if op in ('block','remove') then
        if op='block' then
            if (select count(*) from ssu_friends.blocks where owner=actor)>=200
               and not exists(select from ssu_friends.blocks where owner=actor and peer=peer_id)
            then return '{"error":"limit"}'; end if;
            insert into ssu_friends.blocks values(actor,peer_id) on conflict do nothing;
        end if;
        delete from ssu_friends.pairs where a=lo and b=hi;
        delete from ssu_friends.invitations where sender in (lo,hi) and recipient in (lo,hi);
        return '{"ok":true}';
    end if;
    if exists(select from ssu_friends.blocks where owner in (lo,hi) and peer in (lo,hi))
    then return '{"error":"unavailable"}'; end if;
    select * into rel from ssu_friends.pairs where a=lo and b=hi;
    if op='request' then
        if rel.a is null then
            if not exists(select from ssu_friends.members where account=peer_id and visible)
            then return '{"error":"unavailable"}'; end if;
            if (select count(*) from ssu_friends.pairs where actor in (a,b))>=500
                or (select count(*) from ssu_friends.pairs where peer_id in (a,b))>=500
            then return '{"error":"limit"}'; end if;
            insert into ssu_friends.pairs values(lo,hi,actor);
        elsif rel.asked_by=peer_id then return '{"error":"incoming"}';
        elsif rel.asked_by is null then return '{"error":"friends"}';
        end if;
        return '{"ok":true}';
    end if;
    if op='accept' then
        if rel.asked_by is distinct from peer_id then return '{"error":"unavailable"}'; end if;
        update ssu_friends.pairs set asked_by=null where a=lo and b=hi;
        return '{"ok":true}';
    end if;
    if rel.a is null or rel.asked_by is not null then return '{"error":"friend_required"}'; end if;
    if op='withdraw' then
        delete from ssu_friends.invitations where sender=actor and recipient=peer_id;
        return '{"ok":true}';
    end if;
    if op='invite' then
        select * into host from ssu_friends.members where account=actor and visible
            and last_seen>now()-interval '90 seconds' and activity='hosting' and room is not null;
        if not found then return '{"error":"host"}'; end if;
        if not exists (select from ssu_friends.members where account=peer_id and visible
              and last_seen>now()-interval '90 seconds') then return '{"error":"offline"}'; end if;
        delete from ssu_friends.invitations where sender=actor and expires<=now();
        insert into ssu_friends.invitations(sender,recipient,destination)
            values(actor,peer_id,host.room) on conflict do nothing;
        return '{"ok":true}';
    end if;
    select * into invitation from ssu_friends.invitations i where i.sender=peer_id and i.recipient=actor
        and i.ref::text=payload->>'invite' and expires>now() for update;
    if not found then return '{"error":"expired"}'; end if;
    if op='decline' then
        delete from ssu_friends.invitations where ref=invitation.ref;
        return '{"ok":true}';
    end if;
    dest:=invitation.destination;
    if not exists (select from ssu_friends.members where account=peer_id and visible
         and last_seen>now()-interval '90 seconds' and room=dest)
    then return '{"error":"closed"}'; end if;
    if dest->>'region' is distinct from payload->>'region' then return '{"error":"region"}'; end if;
    if dest->>'protocol' is distinct from payload->>'protocol' then return '{"error":"protocol"}'; end if;
    if dest->>'compat' is distinct from payload->>'compat' then return '{"error":"compat"}'; end if;
    if op='join' then delete from ssu_friends.invitations where ref=invitation.ref; end if;
    return jsonb_build_object('destination',dest);
end;
$$;
revoke all on function ssu_friends.dispatch(text,jsonb) from public, anon;
grant usage on schema ssu_friends to authenticated;
grant execute on function ssu_friends.dispatch(text,jsonb) to authenticated;

create function public.ssu_friends_v1(op text, payload jsonb default '{}'::jsonb)
returns jsonb language sql security invoker set search_path = '' as $$
    select ssu_friends.dispatch(op,payload)
$$;
revoke all on function public.ssu_friends_v1(text,jsonb) from public, anon;
grant execute on function public.ssu_friends_v1(text,jsonb) to authenticated;
commit;
