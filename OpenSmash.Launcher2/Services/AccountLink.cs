using OpenSmash.Core;

namespace OpenSmash.Launcher2.Services;

/// <summary>
/// The player's OpenSmash account (OpenSmash.Core's Account: the same accounts service and the same config\session.dat as
/// the other launchers, so a player signed in there is signed in here). It gives the game its lobby ticket (OnlinePass) and
/// SSBU Arena its own (ArenaAccount), and sends a crash report after a game when the player has them on.
/// </summary>
internal sealed class AccountLink
{
    readonly string _root;
    CancellationTokenSource? _signIn;

    public Account? Account { get; }
    public bool Available => Account?.Service.Configured == true;
    public bool SignedIn => Account?.SignedIn == true;
    public bool Busy { get; private set; }
    /// <summary>Why the last sign-in or resume did not work ("" when it did).</summary>
    public string Problem { get; private set; } = "";
    public string Name => SignedIn ? Account!.Me.Display : "";

    /// <summary>Signed in or out, or a sign-in started or stopped.</summary>
    public event Action? Changed;

    public AccountLink(string root)
    {
        _root = root;
        try { Account = new Account(root) { OpenBrowser = Tools.Open }; }
        catch (Exception error) { AppLog.Write("accounts: " + error.Message); }
    }

    /// <summary>This PC's last session, resumed (the launcher's start).</summary>
    public async Task ResumeAsync()
    {
        if (!Available) return;
        string error = "";
        await Account!.ResumeAsync(e => error = e);
        Problem = error == "" ? "" : "Offline: " + error;
        Changed?.Invoke();
    }

    /// <summary>The sign-in page in the browser; this waits for its answer (up to ten minutes, or CancelSignIn).</summary>
    public async Task SignInAsync()
    {
        if (!Available || Busy) return;
        Busy = true;
        Problem = "";
        _signIn = new CancellationTokenSource();
        Changed?.Invoke();
        try { await Account!.SignInWithBrowserAsync(_signIn.Token); }
        catch (OperationCanceledException) { Problem = "Sign-in cancelled."; }
        catch (AccountException e) { Problem = e.Message; }
        catch (Exception e) { Problem = "The sign-in did not work: " + e.Message; AppLog.Write("sign-in: " + e); }
        finally
        {
            Busy = false;
            _signIn = null;
            Changed?.Invoke();
        }
    }

    public void CancelSignIn() => _signIn?.Cancel();

    public async Task SignOutAsync()
    {
        if (Account == null) return;
        await Account.SignOutAsync();
        new OnlinePass(Account, _root).Remove();
        Changed?.Invoke();
    }

    /// <summary>Before the game starts: a fresh ticket in the file the game reads, kept fresh until the pass is disposed
    /// (null: not signed in, or no ticket now; the game then plays without the official lobbies' account).</summary>
    public async Task<OnlinePass?> PassForGameAsync()
    {
        if (!Available) return null;
        var pass = new OnlinePass(Account!, _root) { Log = AppLog.Write };
        if (!SignedIn) { pass.Remove(); return null; }
        if (!await pass.WriteAsync()) return null;
        pass.KeepFresh();
        return pass;
    }

    /// <summary>After a game: its crash report (or one made from its exit code) and its performance summary, sent when
    /// the player is signed in and has them on (Settings > Privacy).</summary>
    public async Task AfterGameAsync(DateTime startedUtc, int? exit)
    {
        if (Account == null) return;
        try
        {
            bool on = !Says(Path.Combine(_root, "config", "crash_reports.txt"), "off");
            var crash = CrashReport.SendIfAnyAsync(Account, _root, startedUtc, on, BuildCommit.Reported(_root), AppLog.Write, exit);
            var perf = PerfReport.SendIfAnyAsync(Account, _root, startedUtc, Updater.InstalledCommit(_root), AppLog.Write);
            await Task.WhenAll(crash, perf);
        }
        catch (Exception error) { AppLog.Write("after the game: " + error.Message); }
    }

    static bool Says(string file, string word)
    {
        try { return File.Exists(file) && File.ReadAllText(file).Trim().Equals(word, StringComparison.OrdinalIgnoreCase); }
        catch (IOException) { return false; }
    }
}
