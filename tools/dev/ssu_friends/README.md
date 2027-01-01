# Shared OpenSmash friends and room invites

A player on PC adds a friend on SmashStation Ultimate (SSU) for PS5 once. Either player can host next time. An invite appears during a match without interrupting play. Opening **Invites → Accept** takes the guest to the host’s room after compatibility checks. No room code, Discord account link or second friends list is required for this flow.

**Review status** · The local prototype delivers live invitations and joins rooms through the OpenSmash v0.6.8 test lobby. The browser represents both platforms with synthetic accounts. The production service, PC launcher and PS5 build are unchanged. See [the service and client proposal](SERVICE.md) for integration steps, open decisions and rollout.

## Try both sides

Use an unprivileged Linux account, Python 3.12, PostgreSQL 16 with `initdb` and `pg_ctl`, and an OpenSmash v0.6.8 checkout containing this directory. The demo uses the checkout’s [account fixture](../fake_accounts.py) and [test lobby](../../../ssbu-recomp/tools/net/test_ssbu_lobby.py). No game files, external database or credentials are needed. Dependencies below are for development only.

From the repository root on a system with the PostgreSQL tools installed, run the following commands. The PATH line covers the Debian and Ubuntu package layout.

```sh
python3 -m venv /tmp/opensmash-friends-env
. /tmp/opensmash-friends-env/bin/activate
python -m pip install 'psycopg[binary]==3.3.11'
export PATH="/usr/lib/postgresql/16/bin:$PATH"
python tools/dev/ssu_friends/demo.py
```

Open the local URL printed by the terminal. Both example players have opted in. The labels identify the intended PC and PS5 roles. Both use the same portable client logic in this demo.

1. In **Ada**, send a friend request to **Sam#AA01**. In **Sam**, accept it.
2. In **Sam**, choose **Simulate match**. In **Ada**, choose **Invite to room**. Leave both panels alone. A notification should appear for Sam without refreshing the page. Decline it. Both panels should clear.
3. End the test match and send another invite. Enable **Simulate mod mismatch** for Sam. **Accept invite** should show a warning and keep the invitation. Choose **Match host mods** and accept again. Both panels should report two players in the room. Sam should see confirmation of relay traffic.
4. Leave the room. Choose **Host instead** as Sam. Send an invite back to Ada and accept it. The friendship survives the role change.
5. Try **Withdraw invite**, **Replace room**, **Appear offline** and **Block**. An invitation for a previous room must never connect to the replacement room. Unblocking permits a new friend request.

Press Ctrl+C in the terminal to close the listeners and remove the temporary test database. Closing the browser alone leaves the demo running. A checkout elsewhere can be supplied as a positional argument to `demo.py`.

## Reproduce the checks

Run in the same Python environment. The first two commands use a temporary PostgreSQL service. The optional Node.js commands use an in-memory database and a simulated room.

```sh
cd tools/dev/ssu_friends
python demo.py --check
python check_scale.py
npm install --no-save --no-package-lock --ignore-scripts @electric-sql/pglite@0.6.4
node check.mjs 001_friends.sql
python check_flow.py
python check_eight.py
```

| Check | Observed result |
| --- | --- |
| [Two interactive clients](demo.html) | Chrome exercised both panels, background alerts, decline and retry, room replacement, blocking, leaving and rejoining. The single-column view fit a 390-pixel viewport. |
| [Live account and lobby checks](demo.py) | Independent local sign-ins, session renewal, rejection of a session from another fixture, exact account lookup, friend acceptance, hidden presence, automatic notification while busy, mod warning, retry, join, reverse hosting and cleanup. Only one competing accept or decline succeeded. |
| [Eight stations](check_eight.py) through the live adapter | One host and seven guests accepted into one room after seven concurrent invitation decisions. The ninth player could not enter. A guest left and rejoined. Every station received the same roster and relay test messages. |
| [PostgreSQL scale check](check_scale.py) | Lists of 300 and 500 friends. The 501st relationship was rejected. 100 distinct senders invited one recipient concurrently. All 100 appeared over nine menu pages with one notification. Duplicate delivery and simultaneous accepts were checked. This is a database and menu test. |
| [Database contract](check.mjs) and [two-player menu](check_flow.py) | Opt-in, exact names and tags, blocking, visibility, region and protocol mismatches, invite expiry, replay, decline and cleanup. |

## What runs

- [live_accounts.py](live_accounts.py) extends the upstream local sign-in fixture. Each fixture has its own sign-in state and session. All use the same disposable PostgreSQL database and the [proposed SQL function](001_friends.sql). A background task per client checks for invitations even when the browser is idle.
- [ssu_friends.py](ssu_friends.py) implements the portable menu, list paging, compatibility checks and invitation decisions. [demo.py](demo.py) provides the review interface. A user can see both sides in one browser.
- [live_room.py](live_room.py) starts the upstream UDP lobby on loopback. The upstream test stations list the room, check host and room identity, exchange join and accept messages, and confirm bidirectional delivery. Those stations simulate the game clients. The game itself never runs.
- The demo uses synthetic compatibility values and an accelerated 500 ms inbox check. Production sign-in, game-specific mod classification, controller input, native notifications, cross-platform gameplay and server capacity still require separate verification. The SQL is a review migration for a disposable project only.

The prototype was tested under Linux in WSL with Python 3.12, PostgreSQL 16 and psycopg 3.3.11. The optional tests used Node.js 24 and PGlite 0.6.4. The browser check used Chrome on Windows. Codex wrote the prototype, tests and documentation. Grok assisted with review of identity, room changes and race conditions. The local sign-in and lobby fixtures come from OpenSmash v0.6.8.
