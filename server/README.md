# Friends backend migration

`friends.sql` adds the `opensmash_social` schema and `public.os_friends(op, target, lobby)` RPC to the OpenSmash Supabase account database alongside `public.profiles(id, username, tag)`.

- Friend requests, friendships, blocks, online/in-game presence, open friend rooms, and pre-launch Host/Guest room pairings (invites and join requests) are stored in `opensmash_social` with direct table access revoked from `public`, `anon`, and `authenticated`.
- Only regional official lobby codes (`[ENS][2-9]...`) are accepted; direct IP room codes are rejected at the database constraint level.
- Presence expires automatically after 90 seconds; room pairings expire after 10 minutes unless renewed.

Run `node server/test_friends.mjs` against `@electric-sql/pglite` to verify the schema and RPCs locally.
