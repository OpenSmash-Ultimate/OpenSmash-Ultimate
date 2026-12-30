# Launcher friends service

The launcher calls the authenticated **os_friends** RPC on its existing account server. A service maintainer must review and apply [friends.sql](friends.sql) before enabling real accounts. The migration expects Supabase auth users with UUID IDs and public profiles with the same ID, username and numeric tag. No account credentials belong in this checkout.

To test locally, install `@electric-sql/pglite@0.6.4` in a temporary directory, copy [test_friends.mjs](test_friends.mjs) there and run it with Node from the repository root. The test creates three synthetic accounts in an in-memory PostgreSQL database.

Friends can request, accept, remove and block one another by exact display name. The list starts offline. Selecting Go online refreshes a 90-second presence lease while the list is open. Hosting from this list publishes a regional lobby code to all accepted friends or to the selected invitee while the launcher monitors the game. A lost connection lets the lease expire. Ordinary Host and Join never publish codes here.

Visibility controls who receives the code. The relay still admits anyone holding a valid code. Enforcing membership after a code has been forwarded needs relay-side support. The launcher does not publish direct-IP host codes. A host can be choosing rules when a guest sees the invitation.
