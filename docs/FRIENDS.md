# Friends

[← Technical guide](TECHNICAL.md) · [Multiplayer](MULTIPLAYER.md)

A friends list tied to the OpenSmash account: who is online and where, requests and blocking, in the launcher and in the
game, and in the game invites to Battle Arenas: a friend accepts and is in the arena, without the menus. **It needs a service that does not exist yet.** The game and the launcher carry the client; until the project runs a
friends server and names it, everything below is off and nothing is sent.

## What the maintainers have to provide

1. **A friends server** that answers the requests below. `tools/dev/fake_friends.py` is a small one for tests: it keeps
   everything in memory, on this PC only. It shows the behaviour, it is not meant to be deployed.
2. **Checking the lobby ticket.** The client sends the ticket a signed-in player already has (`X-OpenSmash-Ticket`, the one
   of `GET /gsp/me`). The server must verify its signature and expiry, and take the player from it, never from the body. The ticket has the
   name without its number (`#0001`): that comes from the accounts service.
3. **Storage** for friendships, requests and blocks, by account id. Presence can stay in memory.
4. **Battle Arenas found by ID** on the lobby's game server: joining asks what the game's own "Enter Arena ID" asks
   (Matchmake Extension methods 56, then 48).
5. **An address** the clients are told: today only `SSBU_FRIENDS_URL` sets it (below).

## Switches

| Variable | What it does |
|---|---|
| `SSBU_FRIENDS_URL=https://host[:port]` | The friends server, for the game and the launcher. Not set (the default): friends are off, no tab, no requests. Plain `http://` only for `127.0.0.1` and `localhost`, as the ticket is a credential. |
| `SSBU_FRIENDS_KEYS=<seconds>:<key>,...` | Tests: presses keys on the game's friends screen (`UP DOWN LEFT RIGHT A B X Y L R MINUS`), as `SSBU_MENU_KEYS` does in the settings menu. |

## The protocol

Every request is a `POST` with a JSON object, `Content-Type: application/json` and `X-OpenSmash-Ticket: <lobby ticket>`.

### `POST /friends/sync`

```json
{"state": "arena", "arena": "AB2CD", "region": "eu", "rev": "17"}
```

- `state`: where the player is. `launcher` (only the launcher is open), `menus`, `arena`, `match`, or `busy` (in the game,
  anywhere else). When a player has the launcher and the game open, the game's counts.
- `arena`: the ID of the Battle Arena the player is in, or `""`. Friends are told it while the state is `arena` or `match`.
- `region`: the lobby region's id (`runtime/net.h` `NET_REGION_TABLE`), or `""`.
- `rev`: the `rev` of the last list this client has, or `""`.

The answer is the whole list:

```json
{"rev": "18", "next": 30, "me": "Player#0001",
 "friends":  [{"id": "a1", "name": "Ann#0002", "state": "arena", "arena": "AB2CD", "region": "eu"}],
 "requests": [{"id": "b2", "name": "Bo#0003"}],
 "sent":     [{"id": "c3", "name": "Cy#0004"}],
 "blocked":  [],
 "invites":  [{"id": "i7", "from": "a1", "name": "Ann#0002", "arena": "AB2CD", "region": "eu", "left": 90}],
 "note": "Ann is now your friend", "note_id": 5}
```

or, when nothing changed since `rev`, `{"rev": "18", "same": true, "next": 30}`.

- `id`: the account's id as the server likes to write it (at most 39 characters); the client only sends it back.
- `state` of a friend: as above, or `offline`. A state the client does not know is shown as offline.
- `invites`: the ones waiting for this player, each with the seconds it still has (`left`). They alone do not make a list
  "changed" as their seconds run down.
- `next`: seconds until this client should ask again (2 to 300; 30 when left out). **The server sets the load**: 1,000
  players at 30 seconds are about 33 requests a second.
  An invite is seen at the friend's next sync, so a shorter `next` for players whose friends are online makes invites
  quicker.
- `note`: a line for the player about something they sent; shown once for each new `note_id`. The one in the
  first list a client gets is from before, and is not shown.

A client also syncs at once when its `state` changes and when its friends screen is opened, at most once in two seconds.

A player is offline when nothing was heard for two and a half times `next`. No goodbye is sent, so a crash and a lost
connection look the same as leaving.

### `POST /friends/<action>`

`add` (`to`: a name with its number, `Ann#0002`), and with `to` an `id`: `accept`, `decline`, `remove`, `block`, `unblock`.
The answer is the whole list, as above. Adding someone who has already asked makes both friends. A request
that was sent cannot be taken back; it can only be blocked or answered by the other player. Blocking ends a friendship
and drops requests both ways; the blocked player is told nothing (adding them back answers as for a name nobody has).

`invite` (`to`: a friend's id, `arena`, `region`): the friend has the invite for two minutes; a second one to the same friend
takes the first one's place. `answer-yes` and `answer-no` (`to`: the invite's id): the invite is over, and its sender gets a
`note`. Only friends can be invited; ending a friendship ends its invites.

### Refusals

- `401`: the ticket is missing, expired or not genuine. The client says so and keeps asking, ever
  more slowly, up to every 5 minutes, as the launcher may renew the ticket.
- Any other `4xx`: that request only, with `{"error": "a line for the player"}`; the list stays as it is.
- `429`, `5xx` or no answer: the client waits longer each time (doubling to at most 5 minutes, with a random part, so that
  thousands of clients do not come back in the same second).

## Privacy

Friends see a player's name, whether they are online, where in the list of states above, the region, and the ID of the
Battle Arena they are in (so that they can join it). Nobody else sees
anything. The client sends nothing else, and nothing at all while friends are off or nobody is signed in.

## Into an arena without the menus

`runtime/hle_arena.c` (Windows, game 13.0.5) opens and joins Battle Arenas from the main menu: it leaves the menu the way the
menu itself does, and asks the arenas' first screen for the step its own buttons ask for. The loading, the network session
and the error messages are the game's. An arena opened this way has the rules last saved. From anywhere but the main menu
the screen says where to go first, and shows the arena's ID.
