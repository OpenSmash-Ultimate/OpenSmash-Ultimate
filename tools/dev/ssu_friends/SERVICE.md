# Proposal for one OpenSmash friends list across PC and PS5

**Decision requested** · Can the OpenSmash account service own a shared friends list and invitation inbox for both the PC client and SmashStation Ultimate (SSU) on PS5? A single account should keep the same relationships when switching platforms. Either platform should be able to host and invite the other without exchanging room codes.

The [runnable prototype](README.md) demonstrates live delivery and room entry locally. The [SQL migration](001_friends.sql) proposes the account data model and operations. Merging the sample adds a development tool. It makes no changes to deployed services or shipping clients.

## Player experience

| Action | Expected behavior on PC and PS5 |
| --- | --- |
| Sign in and opt in | Use the existing OpenSmash account. Enable Friends once. Existing online play stays available if Friends is disabled or unavailable. |
| Find a player | Search by exact display name or name and tag. Show the tag to distinguish matching names. Only visible, opted-in accounts appear. Renaming a profile keeps existing friendships. |
| Manage relationships | Send, accept, decline or cancel a request. Remove, block and unblock players. Blocking removes requests, the friendship and both directions of invitations. Unblocking permits a new request. Disabling Friends requires confirmation and removes the social data. |
| See availability | Accepted friends see Available, Hosting, In a match or Offline. Appear offline hides presence and stops invitations. Stale sessions go offline automatically. |
| Invite | A friend hosting an eligible room selects a friend and chooses **Invite to room**. Multiple guests can be invited. A sent invite can be withdrawn. Sending again while pending must not create duplicate popups. |
| Receive | A small notification appears over menus or gameplay. No match is interrupted and no input is captured. An inbox lists the sender, destination and compatibility information. One alert can cover a burst of invitations. |
| Accept | In SSU, open **Settings → Online → Invites** and choose **Accept**. On PC, open the equivalent inbox in the launcher or in-game panel. Recheck the invitation, room and game settings. On success, enter the exact room directly and clear the invitation for both sides. |
| Resolve problems | A busy guest can finish the current match first. A region, netplay, version or gameplay-mod mismatch explains the problem and keeps the invite for retry until expiry. No mods are changed automatically. A full or closed room must never redirect to a different room. |
| Decline or expire | Clear the selected invite for both players. Keep unrelated invites. Invalidate old invitations when a host leaves, changes room or stops renewing presence. |

The first destination is an advertised Local Wireless room in an official regional lobby. Local Wireless here is OpenSmash’s room mode. The test uses a loopback lobby and synthetic players. The proposal keeps existing code-based entry available. Private rooms and Battle Arenas need their own destination checks.

## Changes for the account service

1. **Keep sign-in at the existing account boundary.** Resolve the caller from the verified OpenSmash session. The sample expects an authenticated PostgreSQL subject from `auth.uid()`, an account UUID in `auth.users` and a profile with `id`, `username` and `tag`. Confirm those mappings in staging. Expose only public profile labels and opaque references to other players. No platform ID, address, raw account UUID, credential or Discord token belongs in the social payload.
2. **Choose one schema.** The sample stores opt-in and presence in `members`, each unordered friendship or pending request in `pairs`, directional blocks in `blocks` and one live invitation per sender and recipient in `invitations`. If another Friends migration is selected, adapt this contract to the same tables. Avoid running separate PC and PS5 directories.
3. **Expose a versioned authenticated operation.** The reference uses `POST /rest/v1/rpc/ssu_friends_v1` with a JSON object containing `op` and `payload`. The name is provisional. Stable opaque references replace display names after lookup. The caller supplies no acting account. Table access is revoked from the clients. Review grants and database ownership against the actual deployment before enabling the endpoint.
4. **Handle presence per signed-in device.** The prototype keeps a single presence record per account. A production deployment should lease presence per active client and aggregate it for the account. A logout on one device should not erase a second device’s presence. A single successful response to an invite must clear all devices. Resolve conflicting host sessions explicitly.
5. **Deliver changes.** The review clients poll a bounded inbox in a background task every 500 ms for visibility during a demo. The suggested initial game interval is about eight seconds with jitter, bounded retries and backoff. Keep network work off the rendering thread. An authenticated push channel can wake the same inbox check. Reconcile on reconnect, resume, sign-out and account change. Expired entries need scheduled cleanup even after both players disconnect.

| Operation in the sample | Contract |
| --- | --- |
| `enable`, `disable`, `visibility` | Opt in, delete social data, or set `visible`. |
| `search`, `list` | Exact `name` search or a page of relationships with opaque `after` cursor. List entries include status and incoming and outgoing invitation state. |
| `request`, `accept`, `remove` | Send, accept or remove a relationship with `peer`. Removing a pending request cancels or declines it. |
| `block`, `unblock` | Set or remove a directional block on `peer`. |
| `heartbeat`, `offline` | Refresh availability and return pending invitation references and request count, or end presence. A hosting heartbeat includes the room descriptor. |
| `invite`, `withdraw` | Invite a confirmed friend to the current room or revoke the outgoing invite. |
| `check`, `join`, `decline` | Match the sender reference and opaque invitation. Check compares region, protocol and compatibility without consuming the invite. Join repeats validation and consumes it once. Decline removes only that invitation. |

Prototype limits are 500 friendships and pending requests combined, 200 blocks, 100 rows per reply, 12 entries per menu page and 20 combined searches, requests or invites per minute per sender. Presence lasts 90 seconds. Invitations expire after five minutes. These are review defaults. The 100-invite burst uses 100 distinct senders. Production limits need traffic measurements.

## Changes for regional lobbies

- **Bind the sender to the room.** Record which authenticated host opened each room. The demo knows which fixture owns each station and checks the listed owner and the complete session before entry. The SQL alone accepts a host-reported descriptor. Replace that trust with a service-to-service lookup of the current host, destination type, room instance, region, netplay version and compatibility. Reject stale or unowned rooms. Never accept a client-supplied connection address.
- **Use the game’s compatibility decision.** The sample compares synthetic compatibility strings. For production, use the same version and gameplay-mod comparison that OpenSmash uses at match entry, including the cosmetic exclusions in [v0.6.8](https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate/releases/tag/v0.6.8). Report known differences through the normal mod warning. Preserve the invitation on a mismatch.
- **Confirm admission.** The demo checks the listing, consumes the invitation and performs the UDP join. A disconnect between those operations can consume an invite before admission. For deployment, reserve an available seat against the exact room instance and recipient. Finalize the invitation on the lobby’s admission acknowledgment. Release the reservation after a timeout or failed join. Allow an idempotent retry only for the same recipient and room. Test simultaneous accept and decline, two guests competing for one seat, host replacement and lost acknowledgments.
- **Keep room rules authoritative.** Eight seats are tested for Local Wireless. Use the destination’s actual capacity, access policy and current state for every join. A friend invitation does not grant access to unrelated rooms or override matchmaking rules.

## Changes for the clients

**OpenSmash on PC** · Add the shared directory and inbox to the signed-in launcher and in-game UI. Forward notifications to the active game, keep one active consumer per account and avoid duplicate alerts during launcher handoff. If gameplay is active, save the invite for later. Otherwise transition through normal room entry and return the actual lobby result.

**SSU on PS5** · Connect the same operations to the OpenSmash session. Use a short on-screen notification and the controller-driven Friends and Invites menus. Preserve both controller confirmation layouts. The SSU development client currently filters the room list and requires a final selection. Direct entry still needs a console-side transition and admission acknowledgment. Only the local review adapter enters automatically today.

**Both** · Preserve existing sign-in, public browsing, manual room entry and cross-play. If the service is missing, leave those paths working. Treat an empty inbox differently from a failed refresh. Clear transient data at sign-out and stop background work on disable. Keep reports limited to outcome categories and timings.

## Existing work and rollout

Coordinate with [#881](https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate/pull/881), [#882](https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate/pull/882), [#883](https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate/pull/883), [#908](https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate/pull/908) and [#909](https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate/pull/909). In particular, #909 proposes `os_friends` and private-room pairing. The sample RPC is a different interface. One option is to reuse the proposed links, blocks, presence and pairings, add a versioned Local Wireless destination and expose the shared operations to SSU. The two implementations have not been tested against each other.

1. Select the canonical account API and destination types. Run the SQL and compatibility tests in an isolated staging project. Verify grants, host ownership, expiry, cleanup and old-client behavior.
2. Enable the lobby admission flow and both clients behind a capability check. Test PC to PS5 and PS5 to PC, same-platform sessions, multiple devices, suspend and resume, controller navigation, real mod combinations and a mixed eight-player room.
3. Roll out the service and lobby support first. Enable updated clients gradually. Track aggregate delivery time, accepted joins, mismatches and expired invites. Keep all account and network identifiers out of shared logs.
4. Disable the feature capability if problems arise. Keep normal online play and the existing room browser available. Preserve accepted friendships during a rollback. Publish release notes only after the production behavior is verified.
