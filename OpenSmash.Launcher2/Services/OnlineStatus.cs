using System.Text.Json;
using OpenSmash.Core;
using OpenSmash.Launcher;

namespace OpenSmash.Launcher2.Services;

/// <summary>
/// Where the game plays online, and how busy it is there: what Settings > Online's card and the Play page say.
///
/// Where (no network): online_server.txt's line read the way the game reads it, with HDR's Quickplay queue told apart
/// from the player's own choice. HDR mode writes "&lt;official lobby&gt; hdrN" there while it is on (tools/hdr_queue.py,
/// its line from before in dump\hdr\queue.json), so that line is HDR's, not a Friends code the player chose.
///
/// How busy (the official servers only, as the Windows launcher asks them): the region's players online from the accounts
/// service (lobby_status, every 5 minutes: OpenSmash.Core.CommunityPoll), the open rooms from the lobby's own
/// /status.json (every minute), and the player's row of SSBU Arena's ranked board when signed in. Asked only while a
/// page that shows them is open (Start / Stop).
/// </summary>
internal sealed class OnlineStatus
{
    readonly string _root;
    readonly AccountLink? _account;
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    CancellationTokenSource? _loop;
    int _users;
    DateTime _countAt = DateTime.MinValue, _pageAt = DateTime.MinValue, _rankedAt = DateTime.MinValue;

    /// <summary>The lobby answered (null: not asked yet, or not the official servers).</summary>
    public int? Players { get; private set; }
    public int? OpenRooms { get; private set; }
    public bool Asked { get; private set; }
    public bool LobbyDown { get; private set; }
    /// <summary>The signed-in player's row of the ranked board (null: not signed in, not placed, or not asked yet).</summary>
    public RankedRow? Ranked { get; private set; }

    /// <summary>New numbers came (any thread).</summary>
    public event Action? Changed;

    public OnlineStatus(string root, AccountLink? account)
    {
        _root = root;
        _account = account;
        if (account != null) account.Changed += () => { Ranked = null; _rankedAt = DateTime.MinValue; Kick(); };
    }

    // ---------------------------------------------------------------- where

    /// <summary>The Online mode in plain words, its connection, the server region, and HDR's queue when it is on.</summary>
    public OnlinePlace Place()
    {
        var (line, hdrCode) = PlayerLine(_root);
        var (lobby, code, server) = SettingDefaults.LobbyFromLine(line);
        if (OperatingSystem.IsWindows() && OnlineSettings.RoomModeSaved(Path.Combine(_root, "config", "launcher.ini"))) lobby = OnlineSettings.YuzuRoom;
        string region = ServerRegion.Shown(_root);
        string regionLabel = ServerRegion.Current(_root)?.Label ?? region;
        var (_, ms) = ServerRegion.AutoPick(_root);
        bool official = OnlineSettings.OfficialServer(lobby);
        bool leftover = hdrCode == null && lobby == "private" && IsHdrCode(code);
        return new OnlinePlace(lobby, code, server, official, regionLabel, region, official ? ms : -1, hdrCode, leftover);
    }

    /// <summary>The Online mode's name, as the Online mode row says it.</summary>
    public static string ModeName(string lobby) => lobby switch
    {
        "auto" => "Public",
        "private" => "Friends only",
        "custom" => "Your own server",
        "host" => "Hosting a room",
        "lan" => "This network (LAN)",
        "offline" => "Offline",
        OnlineSettings.YuzuRoom => "Yuzu room",
        _ => lobby,
    };

    public static bool IsHdrCode(string code) => code is "hdr1" or "hdr2" or "hdr3";

    /// <summary>The region of HDR's queue code (tools/hdr_queue.py: hdr1 NA, hdr2 EU, hdr3 SA).</summary>
    public static string HdrRegion(string code) => code switch { "hdr1" => "NA", "hdr2" => "EU", "hdr3" => "SA", _ => "" };

    /// <summary>Ranked's place: SSBU Arena's servers in this region, and the player's tier, rating and rank when placed.</summary>
    public string RankedText(OnlinePlace place)
    {
        string where = string.Format(UiText.T("Ranked plays on SSBU Arena's servers, in your region ({0}), whatever the Online mode."), place.RegionLabel);
        if (Ranked is not { } r) return where;
        string me = string.Join("  ·  ", new[] { r.Tier, string.Format(UiText.T("{0} rating"), RankedBoard.RatingShown(r)), "#" + r.Rank }.Where(t => t.Length > 0));
        return where + "  " + string.Format(UiText.T("You: {0}"), me);
    }

    /// <summary>online_server.txt's line as the player chose it: while HDR mode has its queue line there, the player's line
    /// from before HDR (and HDR's code; null when HDR's line is not there).</summary>
    public static (string Line, string? HdrCode) PlayerLine(string root)
    {
        string serverFile = ProjectFolder.ConfigFile(root, "online_server.txt");
        string line = File.Exists(serverFile) ? IniFile.FirstLine(serverFile) : "";
        if (string.IsNullOrWhiteSpace(line)) line = OnlineSettings.Official;
        var hdr = HdrLine(root, line);
        return hdr.Active ? (hdr.Before, hdr.Code) : (line, null);
    }

    /// <summary>HDR's queue line is the one in online_server.txt now (dump\hdr\queue.json says it set it): its code, and the
    /// player's line from before HDR.</summary>
    static (bool Active, string Code, string Before) HdrLine(string root, string line)
    {
        try
        {
            string mark = Path.Combine(root, "dump", "hdr", "queue.json");
            if (!File.Exists(mark)) return (false, "", "");
            using var doc = JsonDocument.Parse(File.ReadAllText(mark));
            var mark0 = doc.RootElement;
            if (!mark0.TryGetProperty("set", out var set) || set.GetString() != line.Trim()) return (false, "", "");
            string before = mark0.TryGetProperty("before", out var b) && b.GetString() is { Length: > 0 } text ? text.Trim() : OnlineSettings.Official;
            var words = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            return (true, words.Length > 1 ? words[1] : "", before);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        { return (false, "", ""); }
    }

    // ---------------------------------------------------------------- how busy

    /// <summary>A page that shows the numbers is open: they are asked now (when due) and kept fresh until Stop.</summary>
    public void Start()
    {
        if (Interlocked.Increment(ref _users) > 1) return;
        _loop = new CancellationTokenSource();
        _ = Loop(_loop.Token);
    }

    public void Stop()
    {
        if (Interlocked.Decrement(ref _users) > 0) return;
        _users = 0;
        _loop?.Cancel();
        _loop = null;
    }

    /// <summary>Asked again at the next turn (another region or account).</summary>
    public void Kick()
    {
        _countAt = _pageAt = DateTime.MinValue;
        if (_loop is { } loop) { loop.Cancel(); _loop = new CancellationTokenSource(); _ = Loop(_loop.Token); }
    }

    async Task Loop(CancellationToken cancel)
    {
        try
        {
            while (!cancel.IsCancellationRequested)
            {
                await Ask(cancel);
                await Task.Delay(TimeSpan.FromSeconds(30), cancel);
            }
        }
        catch (OperationCanceledException) { }
    }

    async Task Ask(CancellationToken cancel)
    {
        bool official = Place().Official;
        var now = DateTime.UtcNow;
        bool changed = false;
        var region = ServerRegion.Current(_root);
        if (official && now - _pageAt >= TimeSpan.FromSeconds(60))
        {
            _pageAt = now;
            string? json = await Get(OfficialLobby.Page("/status.json", _root), cancel);
            int? open = null;
            if (json != null)
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    var r = doc.RootElement;
                    if (r.TryGetProperty("open_rooms", out var o) && o.TryGetInt32(out int n)) open = Math.Max(0, n);
                    if (Players == null && r.TryGetProperty("online", out var p) && p.TryGetInt32(out int online)) Players = Math.Max(0, online);
                }
                catch (JsonException) { }
            OpenRooms = open ?? OpenRooms;
            LobbyDown = json == null && _countAt != DateTime.MinValue && Players == null;
            Asked = true;
            changed = true;
        }
        var account = _account?.Account;
        if (official && now - _countAt >= CommunityPoll.Next() && region != null && account is { Service.Configured: true } && OnlineCount.Wanted)
        {
            _countAt = now;
            try
            {
                var count = OnlineCount.Parse(await account.AnonAsync(OnlineCount.Path(region.Id)), DateTimeOffset.UtcNow);
                if (count is { } c) Players = c.Players;
            }
            catch (Exception e) when (e is AccountException or HttpRequestException or TaskCanceledException or InvalidOperationException or IOException) { }
            Asked = true;
            LobbyDown = Players == null && OpenRooms == null;
            changed = true;
        }
        if (account is { SignedIn: true, Service.Configured: true } && now - _rankedAt >= CommunityPoll.Interval)
        {
            _rankedAt = now;
            Ranked = await MyRankedRow(account);
            changed = true;
        }
        if (changed) Changed?.Invoke();
    }

    static async Task<RankedRow?> MyRankedRow(Account account)
    {
        try
        {
            var me = account.Me;
            string body = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["p_region"] = null, ["p_search"] = me.Username, ["p_fighter"] = null, ["p_limit"] = 10, ["p_offset"] = 0,
            });
            var rows = RankedBoard.Parse(await account.AnonRpcAsync(RankedBoard.Rpc, body));
            return rows?.FirstOrDefault(r => string.Equals(r.Username, me.Username, StringComparison.OrdinalIgnoreCase) && r.Tag == me.Tag && r.Placed);
        }
        catch (Exception e) when (e is AccountException or HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException)
        { return null; }
    }

    static async Task<string?> Get(string url, CancellationToken cancel)
    {
        try
        {
            using var response = await Http.GetAsync(url, cancel);
            return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(cancel) : null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException) { return null; }
    }

    /// <summary>"37 players online · 4 open rooms", "Asking the lobby…", "The lobby does not answer", or "" (not the official servers).</summary>
    public string NumbersText(OnlinePlace place, bool brief = false)
    {
        if (!place.Official) return "";
        if (!Asked) return UiText.T("Asking the lobby…");
        if (LobbyDown) return UiText.T("The lobby does not answer right now.");
        var parts = new List<string>();
        if (Players is int p) parts.Add(string.Format(UiText.T(brief ? (p == 1 ? "{0} player" : "{0} players") : p == 1 ? "{0} player online" : "{0} players online"), p));
        if (OpenRooms is int r) parts.Add(string.Format(UiText.T(r == 1 ? "{0} open room" : "{0} open rooms"), r));
        return string.Join("  ·  ", parts);
    }
}

/// <summary>Where the game plays online (OnlineStatus.Place).</summary>
/// <param name="Lobby">The Online mode: auto, private, custom, host, lan, offline, yuzu.</param>
/// <param name="HdrCode">HDR's queue code while HDR mode has it in online_server.txt (hdr1 NA, hdr2 EU, hdr3 SA), else null.</param>
/// <param name="Leftover">online_server.txt has an HDR queue code as if it were the player's Friends code (HDR mode's
/// line kept after the record of the line before it went): Settings offers Back to Public.</param>
internal sealed record OnlinePlace(string Lobby, string Code, string Server, bool Official, string RegionLabel, string RegionShown,
    int Ms, string? HdrCode, bool Leftover)
{
    public string Mode => UiText.T(OnlineStatus.ModeName(Lobby));

    /// <summary>"Public · NA East", "Friends only · code abc", "Your own server · 1.2.3.4:39420", "Offline".</summary>
    public string Short => Lobby switch
    {
        "auto" => Mode + "  ·  " + RegionLabel,
        "private" => Mode + "  ·  " + string.Format(UiText.T("code {0}"), Code) + "  ·  " + RegionLabel,
        "custom" => Mode + "  ·  " + Server + (Code.Length > 0 ? " " + Code : ""),
        "host" => Mode + (Code.Length > 0 ? "  ·  " + Code : ""),
        _ => Mode,
    };

    /// <summary>What it means, and how matches connect, in plain words.</summary>
    public string Meaning => UiText.T(Lobby switch
    {
        "auto" => "Quickplay and rooms with everyone on this server. Matches go through the server; 1-on-1 fights use rollback, and the input delay is automatic.",
        "private" => "The official servers, but only players with the same Friends code see your rooms and meet you in Quickplay. Matches go through the server.",
        "custom" => "A lobby server or a friend's room of your own choosing. Players connect straight to each other when their routers allow it.",
        "host" => "Your game hosts a room (set in the game's own menu). For a single game, Play > Private room is simpler.",
        "lan" => "The game joins a private room hosted on your own network by itself.",
        "offline" => "No online play: local matches only.",
        OnlineSettings.YuzuRoom => "A yuzu-compatible room server: the game connects to it and matches are made in Local Wireless. OpenSmash's rollback and matchmaking are not used there.",
        _ => "",
    });

    public string ServerText => Ms >= 0 ? RegionLabel + "  ·  " + Ms + " ms" : RegionLabel;
}
