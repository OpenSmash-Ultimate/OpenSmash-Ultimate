-- Install alongside the account service's public.profiles(id, username, tag).
-- Only authenticated RPCs can access the graph. Keep contact data out of profiles.
begin;
create schema if not exists opensmash_social;
revoke all on schema opensmash_social from public, anon, authenticated;

create table if not exists opensmash_social.links (
    sender uuid references auth.users on delete cascade not null,
    recipient uuid references auth.users on delete cascade not null,
    accepted boolean not null default false,
    check (sender <> recipient)
);
create unique index if not exists one_link on opensmash_social.links
    (least(sender,recipient), greatest(sender,recipient));
create index if not exists by_recipient on opensmash_social.links(recipient);
create index if not exists by_sender on opensmash_social.links(sender);

create table if not exists opensmash_social.blocks (
    owner uuid references auth.users on delete cascade,
    peer uuid references auth.users on delete cascade,
    primary key(owner,peer), check(owner <> peer)
);

create table if not exists opensmash_social.presence (
    owner uuid primary key references auth.users on delete cascade,
    expires timestamptz not null,
    in_game boolean not null default false,
    room text check(room ~ '^[ENS][2-9][0-9A-HJKMNP-TV-Z]{3}-[0-9A-HJKMNP-TV-Z]{5}$'),
    invitee uuid references auth.users on delete cascade,
    check(invitee is null or room is not null)
);
alter table opensmash_social.presence add column if not exists in_game boolean not null default false;

create table if not exists opensmash_social.pairings (
    requester uuid references auth.users on delete cascade not null,
    recipient uuid references auth.users on delete cascade not null,
    host uuid references auth.users on delete cascade not null,
    guest uuid references auth.users on delete cascade not null,
    kind text not null check (kind in ('invite', 'join_request')),
    status text not null check (status in ('pending', 'accepted')),
    room text not null check (room ~ '^[ENS][2-9][0-9A-HJKMNP-TV-Z]{3}-[0-9A-HJKMNP-TV-Z]{5}$'),
    expires timestamptz not null,
    check (requester <> recipient),
    check (host <> guest),
    check ((host = requester and guest = recipient) or (host = recipient and guest = requester))
);
create unique index if not exists one_pairing on opensmash_social.pairings
    (least(requester,recipient), greatest(requester,recipient));
create index if not exists pairings_recipient on opensmash_social.pairings(recipient);
create index if not exists pairings_requester on opensmash_social.pairings(requester);

revoke all on all tables in schema opensmash_social from public, anon, authenticated;

create or replace function public.os_friends(op text, target text default null, lobby text default null)
returns jsonb language plpgsql security definer set search_path = pg_catalog, opensmash_social
as $$
declare
    me uuid := auth.uid();
    other uuid;
    result jsonb;
begin
    if me is null then raise exception 'Sign in first'; end if;
    delete from pairings where expires <= now();
    if op in ('request','accept','remove','block','unblock','invite','ask_join','accept_pair','decline_pair','keep_pair') then
        -- Match an exact public display name, never email or a partial query.
        select id into strict other from public.profiles
        where username || '#' || lpad(tag::text,4,'0') = target;
        if me = other then raise exception 'Choose another player'; end if;
        perform pg_advisory_xact_lock(hashtextextended(least(me,other)::text || greatest(me,other)::text, 0));
    end if;

    if op = 'request' then
        if not exists(select from blocks where (owner,peer) in ((me,other),(other,me))) then
            insert into links(sender,recipient) values(me,other) on conflict do nothing;
        end if;
    elsif op = 'accept' then
        update links set accepted = true where recipient = me and sender = other;
    elsif op in ('remove','block') then
        delete from links where (sender,recipient) in ((me,other),(other,me));
        delete from presence where (owner,invitee) in ((me,other),(other,me));
        delete from pairings where (requester,recipient) in ((me,other),(other,me));
        if op = 'block' then
            insert into blocks values(me,other) on conflict do nothing;
        end if;
    elsif op = 'unblock' then
        delete from blocks where owner = me and peer = other;
    elsif op = 'offline' then
        delete from presence where owner = me and (lobby is null or room = lobby);
    elsif op = 'online' then
        insert into presence(owner, expires, in_game, room, invitee)
            values(me, now() + interval '90 seconds', false, null, null)
            on conflict(owner) do update set expires = excluded.expires, in_game = false, room = null, invitee = null;
    elsif op = 'in_game' then
        insert into presence(owner, expires, in_game, room, invitee)
            values(me, now() + interval '90 seconds', true, lobby, null)
            on conflict(owner) do update set expires = excluded.expires, in_game = true, room = excluded.room, invitee = null;
    elsif op = 'host' then
        if lobby is null then raise exception 'Room missing'; end if;
        insert into presence(owner, expires, in_game, room, invitee)
            values(me, now() + interval '90 seconds', coalesce((select in_game from presence where owner = me and expires > now()), false), lobby, null)
            on conflict(owner) do update set expires = excluded.expires, room = excluded.room, invitee = null;
    elsif op in ('invite','ask_join') then
        if lobby is null then raise exception 'Room missing'; end if;
        if not exists(select from links where accepted and (sender,recipient) in ((me,other),(other,me))) then
            raise exception 'Friend required';
        end if;
        delete from pairings where (requester,recipient) in ((me,other),(other,me));
        insert into pairings(requester, recipient, host, guest, kind, status, room, expires)
            values(me, other, me, other, case when op = 'invite' then 'invite' else 'join_request' end,
                   'pending', lobby, now() + interval '10 minutes');
        insert into presence(owner, expires, in_game, room, invitee)
            values(me, now() + interval '90 seconds',
                   coalesce((select in_game from presence where owner = me and expires > now()), false),
                   (select room from presence where owner = me and expires > now()),
                   null)
            on conflict(owner) do update set expires = excluded.expires;
    elsif op = 'accept_pair' then
        if not exists(select from links where accepted and (sender,recipient) in ((me,other),(other,me))) then
            raise exception 'Friend required';
        end if;
        update pairings
           set status = 'accepted',
               host = case when kind = 'join_request' and lobby is not null then me else requester end,
               guest = case when kind = 'join_request' and lobby is not null then other else recipient end,
               room = coalesce(case when kind = 'join_request' then lobby end, room),
               expires = now() + interval '10 minutes'
         where recipient = me and requester = other and status = 'pending' and expires > now();
        if not found then raise exception 'Request expired'; end if;
    elsif op = 'decline_pair' then
        delete from pairings where (requester,recipient) in ((me,other),(other,me));
    elsif op = 'keep_pair' then
        update pairings set expires = now() + interval '10 minutes'
         where (requester,recipient) in ((me,other),(other,me)) and expires > now();
    elsif op is distinct from 'list' then
        raise exception 'Unknown action';
    end if;

    with contacts as (
        select case when sender=me then recipient else sender end id,
               case when accepted then 'friend' when sender=me then 'sent' else 'received' end kind
        from links where sender=me or recipient=me
        union all select peer,'blocked' from blocks where owner=me
    )
    select coalesce(jsonb_agg(jsonb_build_object(
        'name', p.username || '#' || lpad(p.tag::text,4,'0'),
        'kind', c.kind,
        'online', s.owner is not null,
        'in_game', coalesce(s.in_game, false),
        'code', coalesce(
            case when pr.status = 'accepted' or (pr.kind = 'invite' and pr.recipient = me) then pr.room end,
            case when s.invitee is null or s.invitee = me then s.room end
        ),
        'invited', coalesce((pr.kind = 'invite' and pr.recipient = me and pr.status = 'pending') or s.invitee = me, false),
        'pair_kind', pr.kind,
        'pair_status', pr.status,
        'pair_incoming', coalesce(pr.recipient = me, false),
        'pair_host', coalesce(pr.host = me, false),
        'pair_room', pr.room
    ) order by p.username, p.tag), '[]'::jsonb)
    into result
    from contacts c
    join public.profiles p on p.id = c.id
    left join presence s on s.owner = c.id and c.kind = 'friend' and s.expires > now()
    left join pairings pr on c.kind = 'friend' and pr.expires > now()
         and ((pr.requester = me and pr.recipient = c.id) or (pr.requester = c.id and pr.recipient = me));
    return result;
end $$;
revoke all on function public.os_friends(text,text,text) from public, anon;
grant execute on function public.os_friends(text,text,text) to authenticated;
commit;
