using System.Text.Json;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using OpenSmash.Core;
using OpenSmash.Visuals;

namespace OpenSmash;

public sealed partial class MainWindow
{
    sealed record Contact(
        string name,
        string kind,
        bool online,
        bool in_game,
        string? code,
        bool invited,
        string? pair_kind,
        string? pair_status,
        bool pair_incoming,
        bool pair_host,
        string? pair_room);

    sealed record FriendRoom(bool Host, string Code, string? Peer, bool OpenToAll);

    bool _visibleToFriends = true;
    bool _friendsRequestInFlight;
    string? _openFriendsCode;
    FriendEntry[] _lastFriends = [];
    FriendPairState? _activeFriendPair;
    DispatcherTimer? _friendsTimer;
    FriendRoom? _runningFriendRoom;

    static async Task<Contact[]> FriendsRequest(Account account, string op, string? target = null, string? lobby = null)
    {
        var body = JsonSerializer.Serialize(new { op, target, lobby });
        string json = await account.RestAsync("POST", "/rest/v1/rpc/os_friends", body);
        return JsonSerializer.Deserialize<Contact[]>(json) ?? [];
    }

    static FriendEntry ToEntry(Contact c) => new(
        c.name,
        c.kind,
        c.online,
        c.in_game,
        c.code,
        c.invited,
        c.pair_kind,
        c.pair_status,
        c.pair_incoming,
        c.pair_host,
        c.pair_room);

    static FriendPairState? DerivePairState(FriendEntry[] contacts, string? openCode)
    {
        var accepted = contacts.FirstOrDefault(c => c.Kind == "friend" && c.PairStatus == "accepted" && PrivatePlay.IsLobbyRoom(c.PairRoom));
        if (accepted != null)
            return new FriendPairState(accepted.PairHost, accepted.PairRoom!, accepted.Name, Pending: false, accepted.PairKind ?? "invite", OpenToAll: false);

        var outgoing = contacts.FirstOrDefault(c => c.Kind == "friend" && c.PairStatus == "pending" && !c.PairIncoming && PrivatePlay.IsLobbyRoom(c.PairRoom));
        if (outgoing != null)
            return new FriendPairState(outgoing.PairHost, outgoing.PairRoom!, outgoing.Name, Pending: true, outgoing.PairKind ?? "invite", OpenToAll: false);

        if (PrivatePlay.IsLobbyRoom(openCode))
            return new FriendPairState(Host: true, openCode!, Peer: null, Pending: false, Kind: "host", OpenToAll: true);

        return null;
    }

    void EnsureFriendsTimer()
    {
        if (_friendsTimer != null) return;
        _friendsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _friendsTimer.Tick += (_, _) =>
        {
            if (_closed || Surface.CurrentView != "friends" || Surface.GameRunning) { _friendsTimer.Stop(); return; }
            if (!_friendsRequestInFlight && _account is { SignedIn: true })
                _ = RefreshFriends(_visibleToFriends ? "online" : "list", quiet: true);
        };
    }

    async Task OpenFriends()
    {
        if (!await SignedInForLobby()) return;
        if (_account is not { SignedIn: true } account || account.Me == null)
        {
            await Surface.RoomWarn("Friends", "Sign in with an OpenSmash account to use Friends.", "OK");
            return;
        }
        Surface.OpenFriendsPage(Surface.RoomPanel, account.Me.Display);
        EnsureFriendsTimer();
        _friendsTimer!.Start();
        await RefreshFriends(_visibleToFriends ? "online" : "list");
    }

    async Task RefreshFriends(string op, string? target = null, string? lobby = null, bool quiet = false)
    {
        if (_friendsRequestInFlight || _closed) return;
        if (_account is not { SignedIn: true } account) return;
        _friendsRequestInFlight = true;
        if (!quiet)
            Surface.SetFriendsState(_lastFriends, "Updating friends...", false, true, _visibleToFriends, false, _activeFriendPair);
        try
        {
            var raw = await FriendsRequest(account, op, target, lobby);
            if (_closed) return;
            if (op == "offline") { _visibleToFriends = false; _openFriendsCode = null; }
            else if (op == "online") _visibleToFriends = true;
            else if (op == "host" && PrivatePlay.IsLobbyRoom(lobby)) _openFriendsCode = lobby;
            else if (op == "decline_pair" && target == null) _openFriendsCode = null;

            _lastFriends = raw.Select(ToEntry).ToArray();
            _activeFriendPair = DerivePairState(_lastFriends, _openFriendsCode);

            if (op == "request") Surface.ClearFriendsInput();
            string status = _lastFriends.Length == 0
                ? "Add a friend using their full OpenSmash name and four-digit tag."
                : _activeFriendPair is { Pending: false, OpenToAll: false } p
                    ? (p.Host ? $"Paired with {p.Peer} as Host. Start when ready!" : $"Paired with {p.Peer} as Guest. Start anytime — if you launch first, your game will wait for {p.Peer}.")
                    : _activeFriendPair is { Pending: true } w
                        ? $"Waiting for {w.Peer} to accept..."
                        : "Invite a friend to pair before launching, or ask to join them while they play.";
            Surface.SetFriendsState(_lastFriends, status, false, false, _visibleToFriends, true, _activeFriendPair);
        }
        catch (Exception error)
        {
            if (_closed) return;
            string msg = error is AccountException { Status: 404 }
                ? "This account server does not support Friends yet. You can still join by room code."
                : op == "request" ? "Could not find that player. Check the username and four-digit tag."
                : op == "accept_pair" ? "That invite or request has expired."
                : "Could not reach the friends service. Try refreshing.";
            Surface.SetFriendsState(_lastFriends, msg, true, false, _visibleToFriends, false, _activeFriendPair);
        }
        finally { _friendsRequestInFlight = false; }
    }

    async Task FriendsAction(string id)
    {
        if (_account is not { SignedIn: true } account) return;
        var p = RequireProject();
        string NewCode() => PrivatePlay.NewLobbyRoom(ServerRegion.Current(p.Root));

        if (id == "friends:add")
        {
            string who = Surface.FriendsInputText;
            if (string.IsNullOrWhiteSpace(who)) return;
            await RefreshFriends("request", who);
            return;
        }
        if (id == "friends:refresh") { await RefreshFriends(_visibleToFriends ? "online" : "list"); return; }
        if (id == "friends:visibility") { await RefreshFriends(_visibleToFriends ? "offline" : "online"); return; }
        if (id == "friends:host_all")
        {
            string code = NewCode();
            await RefreshFriends("host", null, code);
            return;
        }
        if (id == "friends:copy_code")
        {
            if (_activeFriendPair is { } pair && Clipboard is { } cb)
                try { await cb.SetTextAsync(pair.Code); Surface.SetFriendsState(_lastFriends, $"Copied room code {pair.Code} to clipboard.", false, false, _visibleToFriends, true, _activeFriendPair); } catch (Exception) { }
            return;
        }
        if (id == "friends:cancel_pair")
        {
            if (_activeFriendPair is { OpenToAll: true } open)
            {
                _openFriendsCode = null;
                await RefreshFriends("offline", null, open.Code);
            }
            else if (_activeFriendPair is { Peer: not null } pair)
            {
                await RefreshFriends("decline_pair", pair.Peer);
            }
            return;
        }
        if (id == "friends:start")
        {
            if (_activeFriendPair is not { } pair) return;
            _friendsTimer?.Stop();
            await StartRoom(pair.Host, new FriendRoom(pair.Host, pair.Code, pair.Peer, pair.OpenToAll));
            if (!_closed && Surface.CurrentView == "friends")
            {
                EnsureFriendsTimer();
                _friendsTimer!.Start();
                await RefreshFriends(_visibleToFriends ? "online" : "list", quiet: true);
            }
            return;
        }

        // Row actions with target player name
        static bool SplitTarget(string actionId, string prefix, out string target)
        {
            if (actionId.StartsWith(prefix, StringComparison.Ordinal)) { target = actionId[prefix.Length..]; return target.Length > 0; }
            target = "";
            return false;
        }

        if (SplitTarget(id, "friends:invite:", out string invitee))
        {
            _openFriendsCode = null;
            await RefreshFriends("invite", invitee, NewCode());
            return;
        }
        if (SplitTarget(id, "friends:ask:", out string askTarget))
        {
            _openFriendsCode = null;
            await RefreshFriends("ask_join", askTarget, NewCode());
            return;
        }
        if (SplitTarget(id, "friends:join:", out string joinTarget))
        {
            var match = _lastFriends.FirstOrDefault(f => f.Name == joinTarget && PrivatePlay.IsLobbyRoom(f.Code));
            if (match == null) { await RefreshFriends("list"); return; }
            _friendsTimer?.Stop();
            await StartRoom(false, new FriendRoom(false, match.Code!, match.Name, false));
            return;
        }
        if (SplitTarget(id, "friends:accept_pair:", out string pairFrom))
        {
            _openFriendsCode = null;
            await RefreshFriends("accept_pair", pairFrom);
            return;
        }
        if (SplitTarget(id, "friends:decline_pair:", out string declineFrom))
        {
            await RefreshFriends("decline_pair", declineFrom);
            return;
        }
        if (SplitTarget(id, "friends:accept:", out string reqFrom)) { await RefreshFriends("accept", reqFrom); return; }
        if (SplitTarget(id, "friends:remove:", out string remTarget)) { await RefreshFriends("remove", remTarget); return; }
        if (SplitTarget(id, "friends:block:", out string blkTarget)) { await RefreshFriends("block", blkTarget); return; }
        if (SplitTarget(id, "friends:unblock:", out string unblkTarget)) { await RefreshFriends("unblock", unblkTarget); return; }
    }

    // ---- Background In-Game Friends Bridge ----
    // Runs while the game is open and the user is signed in.
    // Keeps presence marked in-game (plus hosted room code if hosting a lobby room),
    // forwards incoming join requests / invites to runtime/hle_friend_bridge.c via
    // build/cache/friend_request.txt, and processes the player's in-game Yes/No answer.
    static string? HostedLobbyCodeFromEnv(IReadOnlyDictionary<string, string>? env)
    {
        if (env == null || !env.TryGetValue(PrivatePlay.Variable, out string? v) || string.IsNullOrEmpty(v)) return null;
        if (v.StartsWith("host:", StringComparison.OrdinalIgnoreCase) && PrivatePlay.IsLobbyRoom(v[5..])) return v[5..];
        return null;
    }

    static Dictionary<string, string> ReadKvFile(string path)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return map;
        foreach (string line in File.ReadAllLines(path))
        {
            int eq = line.IndexOf('=');
            if (eq > 0) map[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        return map;
    }

    static void WriteKvFileAtomic(string path, params (string Key, string Value)[] pairs)
    {
        string dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        string tmp = path + ".tmp";
        File.WriteAllLines(tmp, pairs.Select(p => $"{p.Key}={p.Value}"));
        File.Move(tmp, path, overwrite: true);
    }

    static void SafeDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    async Task RunInGameFriendsBridge(Project p, Account account, FriendRoom? room, string? hostedLobbyCode, CancellationToken stop)
    {
        string cache = p.PathIn("build", "cache");
        string reqPath = Path.Combine(cache, "friend_request.txt");
        string ansPath = Path.Combine(cache, "friend_answer.txt");
        string goPath = Path.Combine(cache, "friend_go.txt");
        SafeDeleteFile(reqPath);
        SafeDeleteFile(ansPath);
        SafeDeleteFile(goPath);

        int nextId = 0;
        int pendingId = 0;
        string? pendingPeer = null;
        string? pendingKind = null;
        string? pendingRoom = null;
        bool pendingAlreadyHosting = false;
        string? lastOfferedKey = null;
        DateTime lastKeepPair = DateTime.MinValue;

        try
        {
            while (!stop.IsCancellationRequested && account.SignedIn)
            {
                try
                {
                    string? advertisedLobby = room is { Host: true, OpenToAll: true } ? room.Code : null;
                    string? activeHostedLobby = room is { Host: true } ? room.Code : hostedLobbyCode;
                    Contact[] contacts = await FriendsRequest(account, "in_game", null, advertisedLobby);

                    if (room is { Peer: not null } && DateTime.UtcNow - lastKeepPair > TimeSpan.FromMinutes(3))
                    {
                        lastKeepPair = DateTime.UtcNow;
                        try { await FriendsRequest(account, "keep_pair", room.Peer); } catch (Exception) { }
                    }

                    // 1. Check if the player answered a pending in-game popup
                    if (pendingId > 0 && File.Exists(ansPath))
                    {
                        var ans = ReadKvFile(ansPath);
                        if (ans.TryGetValue("id", out string? idStr) && int.TryParse(idStr, out int ansId) && ansId == pendingId)
                        {
                            SafeDeleteFile(ansPath);
                            SafeDeleteFile(reqPath);
                            bool accepted = ans.TryGetValue("answer", out string? a) && a.Equals("yes", StringComparison.OrdinalIgnoreCase);
                            if (accepted && pendingPeer != null)
                            {
                                string? shareLobby = pendingAlreadyHosting ? activeHostedLobby : null;
                                await FriendsRequest(account, "accept_pair", pendingPeer, shareLobby);
                                if (!pendingAlreadyHosting && pendingRoom != null)
                                {
                                    WriteKvFileAtomic(goPath,
                                        ("id", pendingId.ToString()),
                                        ("role", "guest"),
                                        ("room", pendingRoom),
                                        ("host", pendingPeer));
                                }
                            }
                            else if (pendingPeer != null)
                            {
                                try { await FriendsRequest(account, "decline_pair", pendingPeer); } catch (Exception) { }
                            }
                            pendingId = 0;
                            pendingPeer = null;
                            pendingKind = null;
                            pendingRoom = null;
                            pendingAlreadyHosting = false;
                        }
                    }

                    // 2. If no popup is currently awaiting answer, forward the first incoming pending invite/join_request
                    if (pendingId == 0)
                    {
                        var incoming = contacts.FirstOrDefault(c =>
                            c.kind == "friend" &&
                            c.pair_status == "pending" &&
                            c.pair_incoming &&
                            PrivatePlay.IsLobbyRoom(c.pair_room));

                        if (incoming != null)
                        {
                            string key = $"{incoming.name}|{incoming.pair_kind}|{incoming.pair_room}";
                            if (key != lastOfferedKey)
                            {
                                lastOfferedKey = key;
                                pendingId = ++nextId;
                                pendingPeer = incoming.name;
                                pendingKind = incoming.pair_kind ?? "join_request";
                                pendingRoom = incoming.pair_room!;
                                pendingAlreadyHosting = pendingKind == "join_request" && PrivatePlay.IsLobbyRoom(activeHostedLobby);
                                WriteKvFileAtomic(reqPath,
                                    ("id", pendingId.ToString()),
                                    ("kind", pendingKind),
                                    ("from", pendingPeer),
                                    ("room", pendingAlreadyHosting ? activeHostedLobby! : pendingRoom),
                                    ("hosting", pendingAlreadyHosting ? "1" : "0"));
                            }
                        }
                        else
                        {
                            lastOfferedKey = null;
                        }
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception) { /* Friends service unavailable: never disrupt gameplay. */ }

                await Task.Delay(3500, stop);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            SafeDeleteFile(reqPath);
            SafeDeleteFile(ansPath);
            SafeDeleteFile(goPath);
            if (account.SignedIn)
            {
                try
                {
                    await FriendsRequest(account, _visibleToFriends ? "online" : "offline");
                }
                catch (Exception) { }
            }
        }
    }
}
