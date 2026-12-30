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
    room text check(room ~ '^[ENS][2-9][0-9A-HJKMNP-TV-Z]{3}-[0-9A-HJKMNP-TV-Z]{5}$'),
    invitee uuid references auth.users on delete cascade,
    check(invitee is null or room is not null)
);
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
    if op in ('request','accept','remove','block','unblock','invite') then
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
        if op = 'block' then
            insert into blocks values(me,other) on conflict do nothing;
        end if;
    elsif op = 'unblock' then
        delete from blocks where owner = me and peer = other;
    elsif op = 'offline' then
        delete from presence where owner = me and (lobby is null or room = lobby);
    elsif op in ('online','host','invite') then
        if op <> 'online' and lobby is null then raise exception 'Room missing'; end if;
        if op = 'invite' and not exists(select from links where accepted and
            (sender,recipient) in ((me,other),(other,me))) then raise exception 'Friend required'; end if;
        insert into presence values(me,now()+interval '90 seconds',case when op <> 'online' then lobby end,other)
            on conflict(owner) do update set expires = excluded.expires, room = excluded.room, invitee = excluded.invitee;
    elsif op is distinct from 'list' then raise exception 'Unknown action';
    end if;
    with contacts as (
        select case when sender=me then recipient else sender end id,
               case when accepted then 'friend' when sender=me then 'sent' else 'received' end kind
        from links where sender=me or recipient=me
        union all select peer,'blocked' from blocks where owner=me
    )
    select coalesce(jsonb_agg(jsonb_build_object(
        'name',p.username || '#' || lpad(p.tag::text,4,'0'), 'kind',c.kind,
        'online',s.owner is not null,
        'code',case when s.invitee is null or s.invitee=me then s.room end,
        'invited',coalesce(s.invitee=me,false)) order by p.username,p.tag),'[]'::jsonb)
    into result from contacts c join public.profiles p on p.id=c.id
        left join presence s on s.owner=c.id and c.kind='friend' and s.expires>now();
    return result;
end $$;
revoke all on function public.os_friends(text,text,text) from public, anon;
grant execute on function public.os_friends(text,text,text) to authenticated;
commit;
