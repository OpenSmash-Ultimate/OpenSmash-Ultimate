// SPDX-License-Identifier: GPL-3.0-or-later
// A pre-release's own data in the shared launcher (OpenSmash.Core BetaReport.cs: a stable version does nothing of it): the message at its
// first start with its own way to turn it off (this launcher has no rows for those settings), an install, an update, a game.
using OpenSmash.Core;

namespace OpenSmash;

public sealed partial class MainWindow
{
    BetaInstall? _beta;

    /// <summary>told once; told before: what waits is sent. After the opening's look for an update, and after another message on screen.</summary>
    void BetaAtStart()
    {
        if (!_backgroundActions || _project == null || !BetaReport.Active) return;
        string root = _project.Root;
        try
        {
            string? text = BetaReport.Notice("Press Turn off to send nothing. Later: write off in telemetry.txt, crash_reports.txt and setup_reports.txt in the config folder.");
            if (text == null) { _ = Task.Run(() => BetaReport.AtStartAsync(root, s => Updater.Log(root, s))); return; }
            _ = BetaAsk(root, text);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Updater.Log(root, "test data: " + e.Message); }
    }

    async Task BetaAsk(string root, string text)
    {
        while (!_closed && (_openingHolds || _updateFirst || Surface.HasPrompt || Surface.OperationRunning)) await Task.Delay(100);
        if (_closed || _project?.Root != root || Surface.StartingGame || Surface.GameRunning) return;   // (the next start)
        Surface.Choose("Test version", text, "OK", "Turn off", BetaReport.SetTold, () => { BetaReport.TurnOff(root); BetaReport.SetTold(); });
    }

    void BetaStart(Project p, string flow) => _beta = _backgroundActions ? BetaInstall.Start(p.Root, flow, FirstLineOf(p.PathIn("version.txt"))) : null;

    void BetaOver(Project p, bool ok, int? exit, string error, string step, params string[] logs)
    {
        var b = _beta;
        _beta = null;
        if (b != null)
        {
            s_betaKept = b.Kept;
            _ = b.FinishAsync(ok, exit, error, step, logs.Prepend(p.PathIn("install.log")), Updater.InstalledCommit(p.Root), new[] { _account?.Me?.Username }, s => Updater.Log(p.Root, s));
        }
    }

    static Task s_betaKept = Task.CompletedTask;
    /// <summary>(Program, the window is gone) an install or update that was stopped by closing the launcher: its data was collected in the
    /// background, and the program ended before it was in the queue</summary>
    internal static void KeepBetaData()
    {
        try { s_betaKept.Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
    }

    static string? FirstLineOf(string file)
    {
        try { return File.Exists(file) ? File.ReadLines(file).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && l[0] is not (';' or '#')) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}
