using System.Net.Http;
using Avalonia.Threading;
using OpenSmash.Core;
using OpenSmash.Launcher;

namespace OpenSmash;

// The home page's right column and the Discord account (main's LauncherForm.Community.cs / LauncherForm.Discord.cs):
// sign-in through the browser (DiscordAccount.SignIn, config/discord_token.txt shared with the game), sign out, the
// leaderboard name choice sent to every lobby, the lobby's status every minute while Play or Profile is on screen, its top 10
// for Profile (CommunityFeed), the accounts service's top mastery and COMPETITIVE board at most every 5 minutes, for Profile
// (OpenSmash.Core.CommunityPoll, OPENSMASH_COMMUNITY_POLL_S), and the launcher's own Rich Presence "In the launcher"
// (DiscordPresence, Windows only: the SDK library is fetched there alone), stopped while the game runs. Painted by
// Visuals/CommunityArtwork.cs from Surface.Community.
public sealed partial class MainWindow
{
    DispatcherTimer? _presenceTimer, _serviceTimer;
    DiscordPresence? _presence;
    CancellationTokenSource? _discordCancel;
    bool _communityOn, _communityBusy, _communityNext, _serviceBusy, _shownHooked;
    bool _profileSeen;   // (Profile was opened: what only it shows is not asked for before)
    DateTime _communityAt = DateTime.MinValue;   // (the lobby last asked)
    string? _communityRoot;
    DateTime _serviceAt = DateTime.MinValue;   // (the accounts service last asked)

    void CommunityStart()
    {
        if (_closed) return;
        _communityOn = true;
        var c = Surface.Community;
        c.Enabled = true;
        // (the fighters' stock icons, downloaded once each: OpenSmash.Core.Fighters; the page is drawn again when one is there)
        c.IconBytes ??= key => Fighters.Icon(Http, key, () => Dispatcher.UIThread.Post(() => { c.Icons++; Surface.InvalidateVisual(); }));
        ConnectionWatch();   // (MainWindow.Connection.cs)
        if (_serviceTimer == null)
        {
            _serviceTimer = new DispatcherTimer { Interval = CommunityPoll.Next() };
            _serviceTimer.Tick += (_, _) => { if (ProfileShown) _ = ServiceRefresh(); };   // (hidden or on another page: asked when shown again)
            _serviceTimer.Start();
        }
        if (_healTimer == null)
        {
            _healTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _healTimer.Tick += (_, _) =>
            {
                if (ProfileShown && !Surface.GameRunning && SteadyClock.UtcNow >= _healAt) _ = ProfileHeal();
                RankedAgain();
                if (LobbyShown && SteadyClock.UtcNow - _communityAt >= CommunityFeed.Every) _ = CommunityRefresh();
                AccountLook();   // (MainWindow.Account.cs)
                ConnectionTick();
            };
            _healTimer.Start();
        }
        if (!_shownHooked)
        {
            _shownHooked = true;
            PropertyChanged += (_, e) =>
            {
                if (e.Property == WindowStateProperty || e.Property == IsVisibleProperty) CommunityShownAgain();
            };
        }
        if (_project != null && _project.Root != _communityRoot)
        {
            _communityRoot = _project.Root;
            c.HasApp = DiscordAccount.AppId(_communityRoot) != "";
            c.Account = null; c.Avatar = null; c.Rank = 0; c.Records = new(); c.FighterRanks = new(); c.Error = "";
            if (_backgroundActions && !Surface.IsInstalling && _project is { } here) _ = Task.Run(() => FirstSave.Clean(here));
            AccountInit(_communityRoot);   // (v0.5.0: MainWindow.Account.cs; the account replaces the Discord token)
            c.Shown = AccountMode || DiscordAccount.ShowsName(_communityRoot);   // (a signed-in account is listed by default)
            bool discord = c.HasApp && !AccountMode, region = _backgroundActions;
            PresenceStop();
            // (macOS: one after the other. Started together, their HTTP, UDP and DNS calls on the thread pool's workers
            // crashed the launcher at start on .NET 8 most times (#542, found and tested by volcoice); elsewhere at once)
            if (OperatingSystem.IsMacOS())
            {
                _ = CommunityStartInTurn(_communityRoot, discord, region);
                PresenceStart();
                return;
            }
            if (discord) _ = DiscordRefresh(_communityRoot);
            if (region) _ = RegionMeasure(_communityRoot);
        }
        _ = CommunityRefresh();
        _ = NewsRefresh();   // (MainWindow.News.cs)
        PresenceStart();
    }

    async Task CommunityStartInTurn(string root, bool discord, bool region)
    {
        if (discord) await DiscordRefresh(root);
        if (region) await RegionMeasure(root);
        await CommunityRefresh();
        await NewsRefresh();
    }

    // What did not come for the Profile page is asked for again by itself while the page is open: after 15 seconds, then after
    // twice as long each time, up to 5 minutes. A page opened during a break in the connection stayed empty until then.
    DispatcherTimer? _healTimer;
    DateTime _healAt = DateTime.MinValue;
    int _healTries; bool _healing;
    void HealSoon() { _healTries = 0; _healAt = SteadyClock.UtcNow.AddSeconds(15); }

    /// <summary>something the open Profile page shows has not come</summary>
    internal static bool ProfileLacks(Visuals.CommunityView c) =>
        c.Unreachable || c.RankedAsked && c.RankedFailed || c.TopMasteryAsked && c.TopMastery == null && Mastery.UiOn && Mastery.TopOn
        || c.BoardFighter != null && c.FighterAsked && c.FighterRows == null || c.SignedIn && c.MatchesAsked && c.Matches == null || c.AccountMode && c.SignedIn && c.MasteryAsked && c.Mastery == null;

    async Task ProfileHeal()
    {
        var c = Surface.Community;
        if (_healing) return;
        if (!ProfileLacks(c)) { HealSoon(); return; }
        _healing = true;
        try
        {
            await AccountAgain();
            // (one after the other, not all at once at a service that may be down)
            if (c.TopMasteryAsked && c.TopMastery == null) await ServiceRefresh();
            if (c.BoardFighter != null && c.FighterAsked && c.FighterRows == null) await FighterRefresh();
            if (_communityRoot is { } root && AccountMode && c.SignedIn && c.MasteryAsked && c.Mastery == null) await AccountLoadGsp(root);
        }
        finally { _healing = false; _healAt = SteadyClock.UtcNow.AddSeconds(Math.Min(300, 15 << Math.Min(++_healTries, 5))); }
    }

    // the session that could not be taken up again for want of an answer: once more, without a word on the page
    async Task AccountAgain()
    {
        if (Surface.Community.Unreachable && _communityRoot is { } root) await AccountTakeUp(root, quiet: true);
    }

    // the window is on screen: not minimized, not hidden (while the game runs)
    bool CommunityShown => IsVisible && WindowState != Avalonia.Controls.WindowState.Minimized;

    bool ProfileShown => CommunityShown && Surface.CurrentView == "profile";
    // (a page that shows the lobby's numbers)
    bool LobbyShown => CommunityShown && !Surface.GameRunning && Surface.CurrentView is "play" or "profile";

    // shown again: the accounts service asked at once when its last answer is older than the interval
    void CommunityShownAgain()
    {
        if (!_communityOn || _serviceTimer == null) return;
        if (RankShown) { _ = MatchesRefresh(); _ = RankedMineRefresh(); }   // (a ranked match may have ended meanwhile)
        if (!ProfileShown) return;
        if (CommunityPoll.Due(_serviceAt, SteadyClock.UtcNow, CommunityPoll.Interval)) _ = ServiceRefresh();
    }

    void CommunityStop()
    {
        _communityOn = false;
        _serviceTimer?.Stop(); _serviceTimer = null;
        _healTimer?.Stop(); _healTimer = null;
        _discordCancel?.Cancel();
        PresenceStop();
    }

    async Task CommunityRefresh()
    {
        if (_communityBusy) { _communityNext = true; return; }   // (another region meanwhile, or an account's row: once more after this)
        _communityBusy = true;
        try
        {
            again:
            _communityNext = false; _communityAt = SteadyClock.UtcNow;
            var (status, board, noInternet) = await CommunityFeed.Fetch(Http, CancellationToken.None, _project?.Root, board: Surface.CurrentView == "profile");
            if (_communityNext && !_closed) goto again;
            bool back = Surface.Community.Down && status != null;
            Surface.Community.NoInternet = noInternet;
            var account = Surface.Community.Account;
            // (v0.5.0: an account's row is the id the lobby gave with the ticket; a Discord token's is its account hash)
            string mine = AccountMode ? Surface.Community.BoardId ?? "" : account?.UserId is { Length: > 0 } id ? DiscordAccount.AccountHash(id) : "";
            Surface.Community.Apply(status, board, mine);
            if (back) ConnectionBack();
        }
        finally { _communityBusy = false; }
        Surface.InvalidateVisual();
    }

    // The accounts service's part (OpenSmash.Core.CommunityPoll): the top mastery (its board, the official lobbies'
    // lists only when it fails) and the COMPETITIVE page's board. When Profile is opened, then every 5 minutes while it
    // is shown.
    async Task ServiceRefresh()
    {
        if (_serviceBusy || !_communityOn) return;
        _serviceBusy = true;
        _serviceAt = SteadyClock.UtcNow;
        if (_serviceTimer != null) { _serviceTimer.Stop(); _serviceTimer.Interval = CommunityPoll.Next(); _serviceTimer.Start(); }   // (the next one an interval from now)
        try
        {
            var c0 = Surface.Community;
            // (the top mastery at most every CommunityPoll.BoardInterval: the service keeps that board for an hour)
            var top = Mastery.UiOn && Mastery.TopOn && _project != null && CommunityPoll.BoardDue(_boardAt, SteadyClock.UtcNow, CommunityPoll.BoardInterval)
                ? Mastery.TopAsync(_account, Http, OfficialLobby.All(_project.Root), CancellationToken.None, 10) : null;
            if (top != null)
            {
                var rows = await top;
                if (rows != null) { c0.TopMastery = rows; _boardAt = SteadyClock.UtcNow; }   // (a failed ask: tried again at the next poll)
                c0.TopMasteryAsked = true;
            }
        }
        finally { _serviceBusy = false; }
        Surface.InvalidateVisual();
        if (Surface.CurrentView == "profile") await RankedRefresh();   // (asked again with the rest while shown)
    }

    // The Profile page's Ranked board (Visuals/ProfileArtwork.cs): SSBU Arena's ranked top 10 for the region picked there.
    // It, the player's own row and their last matches are asked for only while a page that shows them is on screen, at most every
    // 5 minutes and once more after a ranked match; after a failure less and less often (AskPace, OpenSmash.Core/CommunityPoll.cs).
    // 0.6.4 asked at every return to the window, on any page, and its players were most of the load of a service that had fallen behind.
    bool _rankedBusy;
    readonly AskPace _boardPace = new(), _ownPace = new(), _matchesPace = new();
    bool RankShown => CommunityShown && !Surface.GameRunning && Surface.CurrentView is "profile" or "play";
    DateTime _boardAt = DateTime.MinValue;   // (the top mastery's last answer, ServiceRefresh)
    /// <summary>what failed, asked for again once its wait is over</summary>
    void RankedAgain()
    {
        if (!RankShown) return;
        var now = SteadyClock.UtcNow;
        if (_boardPace.Again(now) && ProfileShown) _ = RankedRefresh();
        if (_ownPace.Again(now)) _ = RankedMineRefresh();
        if (_matchesPace.Again(now)) _ = MatchesRefresh();
    }

    async Task RankedRefresh(bool pressed = false)
    {
        var c = Surface.Community;
        _ = RankedMineRefresh(pressed); _ = MatchesRefresh();
        if (!ProfileShown || _rankedBusy || RankedKept(c.RankedRegion)) return;
        if (_boardPace.Waiting(SteadyClock.UtcNow, pressed))
        {   // (another region was picked during the wait)
            if (!c.RankedAsked) { c.RankedAsked = true; c.RankedFailed = c.RankedRows == null; Surface.InvalidateVisual(); }
            return;
        }
        if (pressed && c.RankedRows == null) { c.RankedAsked = c.RankedFailed = false; Surface.InvalidateVisual(); }
        _rankedBusy = true;
        try
        {
            while (true)
            {
                int region = c.RankedRegion; _boardPace.Asking("", SteadyClock.UtcNow);
                var rows = await RankedBoard.TopAsync(_account, RankedBoard.Regions[Math.Clamp(region, 0, RankedBoard.Regions.Length - 1)], 10);
                _boardPace.Answered(rows != null, SteadyClock.UtcNow);
                if (rows != null) _rankedKept[region] = (rows, SteadyClock.UtcNow);
                if (region != c.RankedRegion)
                {   // (another region was picked meanwhile: that one is asked for, unless it is known)
                    if (RankedKept(c.RankedRegion)) break;
                    if (rows == null) { c.RankedAsked = true; c.RankedFailed = c.RankedRows == null; break; }   // (that one waits too)
                    continue;
                }
                c.RankedFailed = rows == null;
                if (rows != null) c.RankedRows = rows;
                c.RankedAsked = true;
                break;
            }
        }
        finally { _rankedBusy = false; }
        Surface.InvalidateVisual();
    }

    // The boards already seen come back at once when their region or fighter is picked again; one older than 5 minutes is
    // shown too, and asked for once more behind it.
    readonly Dictionary<int, (List<RankedRow> Rows, DateTime At)> _rankedKept = new();
    readonly Dictionary<string, (List<MasteryRow> Rows, DateTime At)> _fighterKept = new();
    /// <summary>the region's board as it was last seen, shown; true when it is young enough not to be asked for</summary>
    bool RankedKept(int region)
    {
        var c = Surface.Community;
        if (!_rankedKept.TryGetValue(region, out var kept)) return false;
        (c.RankedRows, c.RankedAsked, c.RankedFailed) = (kept.Rows, true, false);
        return CommunityPoll.Fresh(kept.At, SteadyClock.UtcNow, CommunityPoll.Interval);
    }

    // The signed-in player's own ranked row, wherever on the board it is: asked for by name.
    async Task RankedMineRefresh(bool pressed = false)
    {
        var c = Surface.Community;
        if (_account == null || !RankShown || c.Me is not { Username.Length: > 0 } me || !_ownPace.Due(me.Display, SteadyClock.UtcNow, pressed)) return;
        _ownPace.Asking(me.Display, SteadyClock.UtcNow);
        var (answered, row) = await RankedBoard.OwnAsync(_account, me.Username, me.Tag);
        _ownPace.Answered(answered, SteadyClock.UtcNow);
        if (row == null || c.Me?.Display != me.Display) return;   // (no answer: what was known stays)
        c.RankedMine = row;
        Surface.InvalidateVisual();
    }

    // The player's last ranked matches, and how they stand this season.
    async Task MatchesRefresh(bool pressed = false)
    {
        var c = Surface.Community;
        if (_account == null || !AccountMode || !c.SignedIn || c.Me is not { Username.Length: > 0 } me || !Visuals.ClassicSurface.CompetitiveOn || !RankShown || !_matchesPace.Due(me.Display, SteadyClock.UtcNow, pressed)) return;
        if (pressed && c.Matches == null) { c.MatchesAsked = false; Surface.InvalidateVisual(); }
        _matchesPace.Asking(me.Display, SteadyClock.UtcNow);
        var (got, rank) = await RankedBoard.MineAsync(_account);
        _matchesPace.Answered(got != null, SteadyClock.UtcNow);
        if (c.Me?.Display != me.Display) return;
        (c.Matches, c.MyRank, c.MatchesAsked) = (got ?? c.Matches, rank ?? c.MyRank, true);   // (no answer: what was known stays)
        Surface.InvalidateVisual();
    }

    // The mastery board of the fighter picked on the Profile page (the accounts service's; one ask per pick).
    async Task FighterRefresh()
    {
        var c = Surface.Community;
        if (c.BoardFighter is not { } fighter) return;
        if (_account == null) { c.FighterAsked = true; Surface.InvalidateVisual(); return; }   // (nobody to ask)
        if (_fighterKept.TryGetValue(fighter, out var kept))
        {
            (c.FighterRows, c.FighterAsked) = (kept.Rows, true); Surface.InvalidateVisual();
            if (CommunityPoll.Fresh(kept.At, SteadyClock.UtcNow, CommunityPoll.Interval)) return;
        }
        List<MasteryRow>? rows = null;
        try { rows = await Mastery.ServiceBoardAsync(_account, 10, fighter); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        if (rows != null) _fighterKept[fighter] = (rows, SteadyClock.UtcNow);
        if (fighter != c.BoardFighter) return;   // (another was picked meanwhile: its own answer follows)
        c.FighterRows = rows ?? c.FighterRows;
        c.FighterAsked = true;
        Surface.InvalidateVisual();
    }

    async Task DiscordRefresh(string root)
    {
        try
        {
            var t = await DiscordAccount.Current(root, CancellationToken.None);
            if (root != _communityRoot) return;
            Surface.Community.Account = t;
            await DiscordLoadExtras(root);
            // (the name the lobbies show follows the Discord account's: sent again at each start while shown)
            if (t != null && Surface.Community.Shown) await DiscordAccount.SetShown(root, t, true, CancellationToken.None);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException) { }
        Surface.InvalidateVisual();
    }

    async Task DiscordLoadExtras(string root)
    {
        var t = Surface.Community.Account;
        if (t == null) return;
        try { if (DiscordAccount.AvatarUrl(t) is { Length: > 0 } url) Surface.Community.Avatar = await Http.GetByteArrayAsync(url); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { }
        await DiscordLoadGsp(root);
    }

    async Task DiscordLoadGsp(string root)
    {
        var c = Surface.Community;
        try { c.Records = await DiscordAccount.Records(root, CancellationToken.None); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { }
        try { (c.Rank, c.FighterRanks) = await DiscordAccount.Ranks(root, c.Account, CancellationToken.None); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException) { }
        Surface.InvalidateVisual();
    }

    async Task CommunityAction(string id)
    {
        var c = Surface.Community;
        string? root = _communityRoot;
        if (AccountMode && root != null && id is "community:signin" or "community:shown" or "community:manage" or "community:signout" or "community:retry:account")
        {
            await AccountAction(id, root);   // (MainWindow.Account.cs)
            return;
        }
        switch (id)
        {
            case "community:board": Commands.OpenPath(CommunityFeed.SitePage); break;
            case "community:profile":   // (the Profile page was opened)
                _profileSeen = true; HealSoon();
                if (SteadyClock.UtcNow - _communityAt >= CommunityFeed.Every || !c.BoardAsked) _ = CommunityRefresh();
                var board = RankedRefresh();   // (first: it waited for the lobbies' answers, 8 seconds when one is down)
                if (OperatingSystem.IsMacOS()) await board;   // (one after the other there: CommunityStart)
                if (c.Unreachable) await AccountAgain();   // (it loads the rest itself)
                else if (root != null && c.SignedIn && !AccountMode) await DiscordLoadGsp(root);
                // (going back and forth between the pages asks once a minute; what is missing is asked for at each visit)
                else if (root != null && c.SignedIn && (c.Mastery == null && Mastery.UiOn || SteadyClock.UtcNow - _accountLoadedAt > TimeSpan.FromMinutes(1))) await AccountLoadGsp(root);
                if (c.TopMastery == null || CommunityPoll.BoardDue(_boardAt, SteadyClock.UtcNow, CommunityPoll.BoardInterval)) await ServiceRefresh();
                await board;
                break;
            case "community:fighter": await FighterRefresh(); break;   // (a fighter was picked for the mastery board)
            // (a leaderboard that did not come: asked for again)
            case "community:retry:ranked": await RankedRefresh(pressed: true); break;
            case "community:retry:matches": await MatchesRefresh(pressed: true); break;
            case "community:retry:mastery": c.TopMasteryAsked = false; _boardAt = DateTime.MinValue; Surface.InvalidateVisual(); await ServiceRefresh(); break;
            case "community:retry:fighter": c.FighterAsked = false; Surface.InvalidateVisual(); await FighterRefresh(); break;
            case "community:arena-board": Commands.OpenPath(RankedBoard.LeaderboardPage); break;
            case var region when region.StartsWith("community:region:") && int.TryParse(region["community:region:".Length..], out int r) && r >= 0 && r < RankedBoard.Regions.Length:
                if (r != c.RankedRegion) { c.RankedRegion = r; c.RankedRows = null; c.RankedAsked = c.RankedFailed = false; bool known = RankedKept(r); Surface.InvalidateVisual(); if (!known) await RankedRefresh(); }
                break;
            case "community:cancel": _discordCancel?.Cancel(); break;
            case "community:signin" when root != null && !c.Busy:
                c.Busy = true; c.Error = "";
                _discordCancel = new CancellationTokenSource();
                Surface.InvalidateVisual();
                try
                {
                    c.Account = await DiscordAccount.SignIn(root, _discordCancel.Token);
                    await DiscordLoadExtras(root);
                    if (c.Shown) await DiscordAccount.SetShown(root, c.Account, true, CancellationToken.None);
                    _ = CommunityRefresh();   // (their own row in the top 10)
                }
                catch (OperationCanceledException) { }   // (the player stopped it: nothing went wrong)
                catch (Exception e) when (e is InvalidOperationException or HttpRequestException or System.Text.Json.JsonException or KeyNotFoundException or IOException or System.ComponentModel.Win32Exception)
                {
                    c.Error = e.Message;
                }
                finally { c.Busy = false; _discordCancel.Dispose(); _discordCancel = null; }
                break;
            case "community:shown" when root != null:
                c.Shown = !c.Shown;
                Surface.InvalidateVisual();
                try
                {
                    int took = await DiscordAccount.SetShown(root, c.Account, c.Shown, CancellationToken.None);
                    c.Error = took == 0 && DiscordAccount.NsaId(root) == "" ? "Play online once first." : "";
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { c.Error = e.Message; }
                break;
            case "community:signout" when root != null:
                if (c.Shown) _ = DiscordAccount.SetShown(root, c.Account, false, CancellationToken.None);
                c.Shown = false;
                DiscordAccount.SignOut(root);
                c.Account = null; c.Avatar = null; c.Rank = 0; c.FighterRanks = new(); c.Records = new(); c.Error = "";
                break;
        }
        Surface.InvalidateVisual();
    }

    // (v0.5.0) The server region (OpenSmash.Core.ServerRegion, as the WinForms launcher's LauncherForm.Community.cs): with
    // Auto, every region's lobby is asked at each start and the closest is kept in config/server_region_auto.txt, which
    // the game starts from; the players online and the leaderboard are then that region's.
    async Task RegionMeasure(string root)
    {
        if (OfficialLobby.Override(root) != null || ServerRegion.Setting(root) != ServerRegion.Auto) { _regionUnknown = false; return; }   // (chosen meanwhile: nothing is missing)
        string was = OfficialLobby.Current(root);
        try { _regionUnknown = (await ServerRegion.Measure(root)).Region == null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException) { return; }
        if (root != _communityRoot) return;
        Surface.RegionMeasured();
        if (OfficialLobby.Current(root) != was) await CommunityRefresh();   // (the numbers there are the other region's)
    }

    /// <summary>the region was changed in the settings: measured when Auto, and the lobby's numbers asked again</summary>
    internal async Task RegionChanged()
    {
        if (_communityRoot == null || !_backgroundActions) return;
        await RegionMeasure(_communityRoot);
        await CommunityRefresh();
        if (AccountMode && _profileSeen) await AccountLoadGsp(_communityRoot);
    }

    // ---- Rich Presence: the launcher's, until the game starts -------------------------------------------------------
    void PresenceStart()
    {
        if (!_communityOn || _closed || _presence != null || _communityRoot == null) return;
        string app = DiscordAccount.AppId(_communityRoot);
        if (app == "") return;
        try { _presence = DiscordPresence.Start(Project.GameDirectory(_communityRoot), app); }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or System.Runtime.InteropServices.SEHException) { _presence = null; }
        if (_presence == null) return;
        _presence.Show("In the launcher");
        _presenceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _presenceTimer.Tick += (_, _) =>
        {
            try { _presence?.Tick(); }
            catch (System.Runtime.InteropServices.SEHException) { PresenceStop(); }
        };
        _presenceTimer.Start();
    }

    void PresenceStop()
    {
        _presenceTimer?.Stop(); _presenceTimer = null;
        _presence?.Dispose(); _presence = null;
    }
}
