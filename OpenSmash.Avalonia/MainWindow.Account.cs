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
        var c = Surface.Community;
        c.AccountMode = AccountMode;
        c.AccountPage = _account?.Service.AccountPage != null;
        c.Me = null; c.BoardId = null; c.Mastery = null; c.MasteryAsked = false;
        if (AccountMode && _backgroundActions) _accountResume = AccountResume(root);
    }

    async Task AccountResume(string root)
    {
        if (_account == null) return;
        string err = "";
        await _account.ResumeAsync(e => err = e);
        if (root != _accountRoot) return;
        Surface.Community.Me = _account.SignedIn ? _account.Me : null;
        if (err != "") Surface.Community.Error = "Offline: " + err;
        Surface.InvalidateVisual();
        _ = AccountStandingPass(root);
        _ = AccountLoadGsp(root);   // (not awaited: Play waits for the session only, never for the lobbies' answers)
    }

    /// <summary>a lobby ticket now (from the service; else the one written last while still fresh); null: none</summary>
    async Task<string?> AccountTicket(string root)
    {
        if (_account == null || !_account.SignedIn) return null;
        try { return await _account.LobbyTicketAsync(); }
        catch (AccountException e) { Updater.Log(root, "leaderboard: no lobby ticket now: " + e.Message); return LobbyBoard.StoredTicket(root); }
    }

    /// <summary>the account's GSP, places, row and shown choice from the official lobbies, by the ticket</summary>
    async Task AccountLoadGsp(string root)
    {
        if (!AccountMode || _account == null || !_account.SignedIn) return;
        string? ticket = await AccountTicket(root);
        var lobbies = OfficialLobby.All(root);
        // (mastery: the accounts service, the source, with the account's place; /mastery/me of the lobbies summed only when
        // it fails. Asked together; OPENSMASH_MASTERY_UI=0 asks nothing)
        var mastery = Mastery.UiOn ? Mastery.MineAsync(_account, Http, lobbies, ticket ?? "", CancellationToken.None) : null;
        var me = string.IsNullOrEmpty(ticket) ? null : await LobbyBoard.MeAsync(Http, lobbies, ticket, CancellationToken.None);
        if (mastery != null)
        {
            var m = await mastery;
            if (root != _accountRoot) return;
            Surface.Community.Mastery = m ?? Surface.Community.Mastery;   // (a lobby down for a while: the last answer kept)
            Surface.Community.MasteryAsked = true;
            Surface.InvalidateVisual();
        }
        if (me == null || root != _accountRoot) return;
        var c = Surface.Community;
        c.Records = me.Fighters.Where(f => f.Gsp > 0).Select(f => new FighterGsp { Fighter = f.Fighter, Gsp = f.Gsp, Rank = f.Rank }).ToList();
        c.Rank = me.Rank;
        c.FighterRanks = me.Fighters.Where(f => f.Rank > 0).ToDictionary(f => f.Fighter, f => f.Rank);
        c.BoardId = me.Id == "" ? null : me.Id;
        c.Shown = me.Shown;
        Surface.InvalidateVisual();
        _ = CommunityRefresh();   // (their own row in the top 10, by the row id the lobby gave)
    }

    internal async Task AccountAction(string id, string root)
    {
        var c = Surface.Community;
        switch (id)
        {
            case "community:signin" when !c.Busy && _account != null:
                c.Busy = true; c.Error = "";
                _discordCancel = new CancellationTokenSource();
                Surface.InvalidateVisual();
                try
                {
                    await _account.SignInWithBrowserAsync(_discordCancel.Token);
                    c.Me = _account.SignedIn ? _account.Me : null;
                    await AccountStandingPass(root);
                }
                catch (OperationCanceledException) { c.Error = "Sign-in cancelled."; }
                catch (AccountException e) { c.Error = e.Message; Updater.Log(root, "sign-in: " + e.Message); }
                catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or HttpRequestException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    c.Error = "The sign-in did not work: " + e.Message; Updater.Log(root, "sign-in: " + e);
                }
                finally { c.Busy = false; _discordCancel?.Dispose(); _discordCancel = null; }
                Surface.InvalidateVisual();
                await AccountLoadGsp(root);
                break;
            case "community:shown" when _account != null && _account.SignedIn:
                c.Shown = !c.Shown; c.Error = "";
                Surface.InvalidateVisual();
                string? ticket = await AccountTicket(root);
                int took = ticket == null ? 0 : await LobbyBoard.SetShownAsync(Http, OfficialLobby.All(root), ticket, c.Shown, CancellationToken.None);
                if (took == 0) { c.Shown = !c.Shown; c.Error = "The lobby did not answer: try again."; }
                else _ = CommunityRefresh();
                break;
            case "community:manage":
                if (_account?.Service.AccountPage is { } page) Commands.OpenPath(page);
                break;
            case "community:signout" when _account != null:
                await _account.SignOutAsync();
                _standingPass?.Dispose(); _standingPass = null;
                new OnlinePass(_account, root).Remove();
                c.Me = null; c.BoardId = null; c.Rank = 0; c.FighterRanks = new(); c.Records = new(); c.Open = false; c.Error = ""; c.Shown = true;
                c.Mastery = null; c.MasteryAsked = false;
                _ = CommunityRefresh();
                break;
        }
        Surface.InvalidateVisual();
    }

    /// <summary>before the game starts: a fresh ticket in the file the game reads, and the variable naming it (null: not
    /// signed in or no ticket now - the game then says "sign in in the launcher" and stays off the official lobbies)</summary>
    internal async Task<IReadOnlyDictionary<string, string>?> AccountPassForGame(string root)
    {
        if (_accountResume != null) { try { await _accountResume; } catch (Exception e) when (e is AccountException or HttpRequestException) { } }
        if (!AccountMode || _account == null) return null;
        _pass?.Dispose();
        _pass = new OnlinePass(_account, root) { Log = s => Updater.Log(root, s) };
        if (!_account.SignedIn) { _pass.Remove(); return null; }
        return await _pass.WriteAsync() ? new Dictionary<string, string> { ["SSBU_ONLINE_TICKET_FILE"] = _pass.File } : null;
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
        if (await pass.WriteAsync() && _standingPass == pass) pass.KeepFresh();
    }

    /// <summary>the game's window opened: the ticket kept fresh while it runs</summary>
    void AccountGameStarted()
    {
        if (_pass != null && File.Exists(_pass.File)) _pass.KeepFresh();
    }

    /// <summary>(v0.5.5) after the game: the report it wrote (reports/crash_*.txt, freeze_*, rollback_*), or one made from its
    /// exit code when it crashed without writing one (OpenSmash.Core ExitCodeReport), sent as the WinForms launcher sends
    /// them: signed in only, config/crash_reports.txt "off" stops it, the same size caps and scrubbing. This launcher sent
    /// none before: OPENSMASH_EXIT_REPORT=0 keeps it so.</summary>
    internal async Task<bool> AccountCrashReport(string root, DateTime started, int exit, string log)
    {
        if (_backgroundActions && BetaReport.Active)
        {   // (a pre-release: everything of the session in the test data's own place, signed in or not)
            await BetaReport.AfterGameAsync(root, started, exit, Updater.InstalledCommit(root), new[] { _account?.Me?.Username }, s => Updater.Log(root, s), log);
            return false;
        }
        if (!ExitCodeReport.On(Environment.GetEnvironmentVariable(ExitCodeReport.Variable)) || _account == null || !AccountMode) return false;
        bool on;
        try { string f = Path.Combine(root, "config", "crash_reports.txt"); on = !(File.Exists(f) && File.ReadAllText(f).Trim().StartsWith("off", StringComparison.OrdinalIgnoreCase)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { on = true; }
        try { return await CrashReport.SendIfAnyAsync(_account, root, started, on, Updater.InstalledCommit(root), s => Updater.Log(root, s), exit, log); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or HttpRequestException or AccountException) { Updater.Log(root, "crash report not sent: " + e.Message); return false; }
    }

    /// <summary>the game exited: no more renewal; the GSP it earned read again</summary>
    internal void AccountGameEnded(string root)
    {
        _pass?.Dispose(); _pass = null;
        if (AccountMode && _backgroundActions) _ = AccountLoadGsp(root);
    }
}
