using System.Net.Http;
using OpenSmash.Core;
using OpenSmash.Launcher;

namespace OpenSmash;

// (v0.5.0) The player's account on Windows, Linux and macOS: the accounts service shared with SSBU Arena
// (OpenSmash.Core.Account, the same code as the WinForms launcher's LauncherForm.Account.cs). Sign-in in the player's
// browser: the accounts site, or Discord straight from Supabase with PKCE, back to a loopback address of this launcher.
// The session stays on this computer for this user only (Account.cs: DPAPI on Windows; elsewhere config/session.dat
// made 0600 before anything is written to it, readable by this user alone). At Play a lobby ticket goes to
// build/cache/online_pass.txt (OnlinePass: 0600 off Windows too) and SSBU_ONLINE_TICKET_FILE names it to the game, which
// reads it again while it runs; the launcher renews it at half its life until the game exits. The official lobbies let in
// only a game that sends one. The ticket is also written as soon as the player is signed in (sign-in, or the session
// resumed when the launcher opens) and kept fresh while the launcher is open, for a game started without it (macOS's
// Play SSBU app and .command files, the web launcher, which also ask `--online-pass` for one: Program.cs). The
// account's GSP, place and leaderboard choice are asked of the official lobbies with the ticket as the proof (OpenSmash.Core.LobbyBoard), as the WinForms launcher does. With no service in the build (a build
// without OpenSmash.Core/account_service.json values) the older Discord sign-in (MainWindow.Discord.cs) stays.
public sealed partial class MainWindow
{
    Account? _account;
    string? _accountRoot;
    OnlinePass? _pass;
    OnlinePass? _standingPass;   // (the ticket written at sign-in and kept fresh while the launcher is open)
    Task? _accountResume;

    bool AccountMode => _account != null && _account.Service.Configured;
    internal Account? AccountForTests => _account;

    /// <summary>the account of the project in root (made again when the project changes); resumed in the background
    /// only (headless tests never reach a real service)</summary>
    internal void AccountInit(string root)
    {
        if (_accountRoot == root && _account != null) return;
        _accountRoot = root;
        _standingPass?.Dispose(); _standingPass = null;
        try { _account = new Account(root) { OpenBrowser = Commands.OpenPath }; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException) { _account = null; }
        if (_account is { } mine) mine.SessionEnded = () => Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (mine == _account && !_closed && mine.Ended && Surface.Community.SignedIn) { Updater.Log(root, "account: the accounts server ended the session"); _ = AccountGone(root); } });
        var c = Surface.Community;
        c.AccountMode = AccountMode; c.DateWrong = () => _account?.DateWrong == true;
        c.AccountPage = _account?.Service.AccountPage != null;
        c.Me = null; c.BoardId = null; c.Mastery = null; c.MasteryAsked = false; c.Resuming = c.Unreachable = false;
        Surface.FriendsInit(_account, root);   // (Visuals/FriendsArtwork.cs)
        if (AccountMode && _backgroundActions) _ = AccountTakeUp(root);
    }

    /// <summary>the session kept from last time taken up again; without an answer it stays kept, and is tried again when the
    /// player asks and by itself (MainWindow.Discord.cs ProfileHeal). `quiet`: the page doesn't show that it is tried</summary>
    internal Task AccountTakeUp(string root, bool quiet = false)
    {
        var c = Surface.Community;
        if (_account is not { } account || c.SignedIn || c.Busy) return Task.CompletedTask;
        if (!quiet && account.HasSession) { c.Resuming = true; Surface.InvalidateVisual(); }
        if (_accountResume is { IsCompleted: false } going && _resumed == account) return going;   // (asked already: one answer does)
        _resumed = account;
        return _accountResume = AccountResume(root, account, quiet);
    }
    Account? _resumed;   // (the one _accountResume is about)

    async Task AccountResume(string root, Account account, bool quiet)
    {
        var c = Surface.Community; string err = "";
        await account.ResumeAsync(e => err = e);
        if (root != _accountRoot || account != _account) return;
        c.Resuming = false;
        if (c.Busy || c.SignedIn) return;   // (signed in through the browser meanwhile)
        c.Me = account.SignedIn ? account.Me : null;
        // (an account without a name says so itself, and signing in is what helps; anything else is the connection or the server)
        bool says = err.StartsWith("This account", StringComparison.Ordinal);
        c.Unreachable = err != "" && !says;
        if (says) c.Error = err;
        if (err != "" && !quiet) Updater.Log(root, "account: " + err);
        Surface.InvalidateVisual();
        if (!c.SignedIn) return;
        async Task Rest() { await AccountStandingPass(root); if (_profileSeen) await AccountLoadGsp(root); }   // (one after the other: the same ticket does for both. The points are Profile's: asked for once it is opened)
        _ = Rest();   // (not awaited: Play waits for the session only, never for the lobbies' answers)
    }

    /// <summary>what the player reads of a sign-in that failed; the log has all of it</summary>
    internal static string SignInSays(Exception e) =>
        e is not AccountException ? "The sign-in didn't work. Try again."
        : e.Message.StartsWith(Account.Failed, StringComparison.Ordinal) ? "The sign-in didn't work. Try again."   // (what the browser brought back, in English and not for players: its tab says it too)
        : PcDate.Wrong(e) ? PcDate.Advice
        : e.Message.StartsWith(Account.Unreachable, StringComparison.Ordinal) || e.Message.StartsWith("The accounts server answered", StringComparison.Ordinal) ? "Can't reach the accounts server. Check your internet connection."
        : e.Message;

    /// <summary>a lobby ticket now (from the service; else the one written last while still fresh); null: none</summary>
    async Task<string?> AccountTicket(string root)
    {
        if (_account == null || !_account.SignedIn) return null;
        try { return await _account.LobbyTicketAsync(); }
        catch (AccountException e) { Updater.Log(root, "leaderboard: no lobby ticket now: " + e.Message); return LobbyBoard.StoredTicket(root); }
    }

    /// <summary>the accounts server ended the session while the launcher was open (signed out everywhere, the account deleted): the card
    /// went on showing the player, with no ticket for the lobbies and no numbers, until the next start signed them out</summary>
    internal void AccountLook()
    {
        if (_account is not { Ended: true } || _communityRoot is not { } root || !Surface.Community.SignedIn) return;
        Updater.Log(root, "account: the accounts server ended the session");
        AccountGone(root);
    }

    Task AccountGone(string root)
    {
        var c = Surface.Community;
        var signedOut = _account!.SignOutAsync();   // (this PC forgets the session at once, whatever the connection is like)
        _standingPass?.Dispose(); _standingPass = null;
        new OnlinePass(_account, root).Remove();
        c.Me = null; c.BoardId = null; c.Rank = 0; c.FighterRanks = new(); c.Records = new(); c.Error = ""; c.Shown = true;
        c.Mastery = null; c.MasteryAsked = false; c.RankedMine = null; _ownPace.Old(); c.Matches = null; c.MyRank = null; c.MatchesAsked = false; _matchesPace.Old();
        Surface.InvalidateVisual();
        return signedOut;
    }

    /// <summary>the account's GSP, places, row and shown choice from the official lobbies, by the ticket</summary>
    async Task AccountLoadGsp(string root)
    {
        if (!AccountMode || _account == null || !_account.SignedIn) return;
        var c = Surface.Community; var player = c.Me;
        _accountLoadedAt = SteadyClock.UtcNow;
        _ = MatchesRefresh(); _ = RankedMineRefresh();   // (signed in while the page is open)
        string? ticket = await AccountTicket(root);
        var lobbies = OfficialLobby.All(root);
        // (mastery: the accounts service, the source, with the account's place; /mastery/me of the lobbies summed only when
        // it fails. Asked together; OPENSMASH_MASTERY_UI=0 asks nothing)
        // (each is shown as it comes: a lobby that takes its 8 seconds held the points back too)
        bool Still() => root == _accountRoot && ReferenceEquals(c.Me, player);   // (signed out meanwhile: nobody's)
        async Task Points(Account account)
        {
            var m = await Mastery.MineAsync(account, Http, lobbies, ticket ?? "", CancellationToken.None);
            if (!Still()) return;
            c.Mastery = m ?? c.Mastery;   // (a lobby down for a while: the last answer kept)
            c.MasteryAsked = true;
            Surface.InvalidateVisual();
        }
        var points = Mastery.UiOn ? Points(_account) : Task.CompletedTask;
        var me = string.IsNullOrEmpty(ticket) ? null : await LobbyBoard.MeAsync(Http, lobbies, ticket, CancellationToken.None);
        if (me == null || !Still()) { await points; return; }
        c.Records = me.Fighters.Where(f => f.Gsp > 0).Select(f => new FighterGsp { Fighter = f.Fighter, Gsp = f.Gsp, Rank = f.Rank }).ToList();
        c.Rank = me.Rank;
        c.FighterRanks = me.Fighters.Where(f => f.Rank > 0).ToDictionary(f => f.Fighter, f => f.Rank);
        c.BoardId = me.Id == "" ? null : me.Id;
        c.Shown = me.Shown;
        Surface.InvalidateVisual();
        _ = CommunityRefresh();   // (their own row in the top 10, by the row id the lobby gave)
        await points;
    }

    DateTime _accountLoadedAt = DateTime.MinValue;   // (AccountLoadGsp last asked)
    bool _shownBusy;
    internal async Task AccountAction(string id, string root)
    {
        var c = Surface.Community;
        switch (id)
        {
            case "community:signin" when !c.Busy && _account != null:
                c.Busy = true; c.Error = ""; c.Unreachable = false;
                _discordCancel = new CancellationTokenSource();
                Surface.InvalidateVisual();
                try
                {
                    await _account.SignInWithBrowserAsync(_discordCancel.Token);
                    c.Me = _account.SignedIn ? _account.Me : null;
                    await AccountStandingPass(root);
                }
                catch (OperationCanceledException) { }   // (the player stopped it: nothing went wrong)
                catch (AccountException e) { c.Error = SignInSays(e); Updater.Log(root, "sign-in: " + e.Message); }
                catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or HttpRequestException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    c.Error = SignInSays(e); Updater.Log(root, "sign-in: " + e);
                }
                finally { c.Busy = false; _discordCancel?.Dispose(); _discordCancel = null; }
                if (!c.SignedIn && _account.SignedIn) c.Me = _account.Me;   // (the session kept from last time was taken up meanwhile)
                Surface.InvalidateVisual();
                await AccountLoadGsp(root);
                break;
            case "community:shown" when _account != null && _account.SignedIn:
                bool was = c.Shown;
                c.Shown = !was; c.Error = "";
                Surface.InvalidateVisual();
                if (_shownBusy) break;   // (pressed again before the lobby answered: the one below sends the last choice)
                _shownBusy = true;
                try
                {
                    int took; bool sent;
                    do
                    {
                        sent = c.Shown;
                        string? ticket = await AccountTicket(root);
                        took = ticket == null ? 0 : await LobbyBoard.SetShownAsync(Http, OfficialLobby.All(root), ticket, sent, CancellationToken.None);
                        if (took > 0) was = sent;
                    }
                    while (c.SignedIn && sent != c.Shown);
                    if (!c.SignedIn) break;   // (signed out meanwhile)
                    if (took == 0 && c.Shown != was) { c.Shown = was; c.Error = "The lobby did not answer: try again."; }
                    else if (took > 0) _ = CommunityRefresh();
                }
                finally { _shownBusy = false; }
                break;
            case "community:retry:account":
                await AccountTakeUp(root);
                break;
            case "community:manage":
                if (_account?.Service.AccountPage is { } page) Commands.OpenPath(page);
                break;
            case "community:signout" when _account != null:
                await AccountGone(root);
                _ = CommunityRefresh();
                break;
        }
        Surface.InvalidateVisual();
    }

    /// <summary>before the game starts: a fresh ticket in the file the game reads, and the variable naming it (null: not
    /// signed in - the game then says "sign in in the launcher" and stays off the official lobbies)</summary>
    internal async Task<IReadOnlyDictionary<string, string>?> AccountPassForGame(string root)
    {
        if (_accountResume != null) { try { await _accountResume; } catch (Exception e) when (e is AccountException or HttpRequestException) { } }
        if (!AccountMode || _account == null) return null;
        _pass?.Dispose();
        _pass = new OnlinePass(_account, root) { Log = s => Updater.Log(root, s) };
        await _pass.WriteAsync();
        return AccountPassLater(root);
    }

    /// <summary>the ticket's file for a game that may start before the ticket has come: the last one is in it while it is good, the
    /// next one goes there</summary>
    IReadOnlyDictionary<string, string>? AccountPassLater(string root) => !AccountMode || _account is not { } a || !a.SignedIn && !a.HasSession ? null
        : WithAccountName(a, new() { ["SSBU_ONLINE_TICKET_FILE"] = new OnlinePass(a, root).File });

    /// <summary>signed in, the game's online name is the account's, in every kind of room; config/online_name.txt keeps the player's own
    /// for when nobody is signed in</summary>
    internal static Dictionary<string, string> WithAccountName(Account account, Dictionary<string, string> environment)
    {
        if (OnlineInput.Name(account.Me?.Username ?? "") is { Length: > 0 } name) environment["SSBU_NET_NAME"] = name;
        return environment;
    }

    /// <summary>the game has just been set up and nobody is signed in: said once, and nothing waits for the answer</summary>
    void OfferSignIn()
    {
        if (!AccountMode || _account is not { SignedIn: false, HasSession: false } || Surface.Community is { SignedIn: true } or { Busy: true }) return;
        Surface.AskAfter("Sign in to OpenSmash?", "With an account you play online and Ranked under your own name, and your points are kept. You can also do it later, under Profile.", "Sign in", "Not now", () => _ = SignInOffered());
    }
    async Task SignInOffered()
    {
        var c = Surface.Community;
        await CommunityAction("community:signin");
        if (_closed) return;
        if (c.SignedIn) Surface.TellAfter("Signed in", UiLocale.Format("You are signed in as {0}.", c.Me!.Username));
        else if (c.Error != "") Surface.TellAfter("Sign in", c.Error);
    }

    /// <summary>signed in: the ticket written now and kept fresh while the launcher is open, so a game started without the
    /// launcher has one too (before this, only Play here wrote it: a player signed in here and starting Play SSBU had
    /// none, "the relay refused: sign in to OpenSmash (the launcher)")</summary>
    internal async Task AccountStandingPass(string root)
    {
        _standingPass?.Dispose(); _standingPass = null;
        if (!AccountMode || _account == null || !_account.SignedIn || root != _accountRoot) return;
        var pass = new OnlinePass(_account, root) { Log = s => Updater.Log(root, s) };
        _standingPass = pass;
        await pass.WriteAsync();
        if (_standingPass == pass) pass.KeepFresh();   // (without a ticket too: it is asked for again)
    }

    /// <summary>the game's window opened: the ticket kept fresh while it runs</summary>
    void AccountGameStarted()
    {
        if (_pass != null && _account is { SignedIn: true }) _pass.KeepFresh();   // (not signed in yet: AccountStandingPass, once it is)
    }

    /// <summary>(v0.5.5) after the game: the report it wrote (reports/crash_*.txt, freeze_*, rollback_*), or one made from its
    /// exit code when it crashed without writing one (OpenSmash.Core ExitCodeReport), sent as the WinForms launcher sends
    /// them: signed in only, config/crash_reports.txt "off" stops it, the same size caps and scrubbing. This launcher sent
    /// none before: OPENSMASH_EXIT_REPORT=0 keeps it so.</summary>
    internal async Task<bool> AccountCrashReport(string root, DateTime started, int exit, string log, int? pid = null)
    {
        if (_backgroundActions && BetaReport.Active)
        {   // (a pre-release: everything of the session in the test data's own place, signed in or not)
            await BetaReport.AfterGameAsync(root, started, exit, Updater.InstalledCommit(root), new[] { _account?.Me?.Username }, s => Updater.Log(root, s), log, pid: pid);
            return false;
        }
        // (the session's performance summary: aggregates only, signed in only, from Windows only as ever; config/telemetry.txt "off" stops it)
        var perf = OperatingSystem.IsWindows() && _account != null && AccountMode ? PerfReport.SendIfAnyAsync(_account, root, started, Updater.InstalledCommit(root), s => Updater.Log(root, s)) : Task.FromResult(false);
        try { return await SendCrashReport(root, started, exit, log, pid); } finally { await perf; }
    }

    async Task<bool> SendCrashReport(string root, DateTime started, int exit, string log, int? pid)
    {
        if (!ExitCodeReport.On(Environment.GetEnvironmentVariable(ExitCodeReport.Variable)) || _account == null || !AccountMode) return false;
        try { return await CrashReport.SendIfAnyAsync(_account, root, started, CrashReportsOn(root), BuildCommit.Reported(root), s => Updater.Log(root, s), exit, log, pid); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or HttpRequestException or AccountException) { Updater.Log(root, "crash report not sent: " + e.Message); return false; }
    }

    /// <summary>old reports go, once a start and off the window's thread (OpenSmash.Core CrashReport.Tidy)</summary>
    internal Task TidyReports()
    {
        if (_reportsTidied || _project?.Root is not { } root) return Task.CompletedTask;
        _reportsTidied = true;
        return Task.Run(() => CrashReport.Tidy(root, DateTime.UtcNow, s => Updater.Log(root, s)));
    }
    bool _reportsTidied;

    /// <summary>Settings > Privacy > crash reports: on unless config/crash_reports.txt says off</summary>
    static bool CrashReportsOn(string root)
    {
        try { string f = Path.Combine(root, "config", "crash_reports.txt"); return !(File.Exists(f) && File.ReadAllText(f).Trim().StartsWith("off", StringComparison.OrdinalIgnoreCase)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>the game exited: no more renewal; the GSP it earned read again</summary>
    internal void AccountGameEnded(string root)
    {
        _pass?.Dispose(); _pass = null;
        _accountLoadedAt = DateTime.MinValue;   // (Profile asks when it is opened next)
        if (AccountMode && _backgroundActions && Surface.CurrentView == "profile") _ = AccountLoadGsp(root);
    }
}
