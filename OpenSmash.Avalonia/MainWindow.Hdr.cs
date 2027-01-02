using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using OpenSmash.Core;
using OpenSmash.Launcher;

namespace OpenSmash;

// The Play page's HDR menu (as OpenSmash.Launcher/LauncherForm.Hdr.cs). HDR (HewDraw Remix) changes every fighter, so it runs
// alone, in an ARCropolis workspace of its own (tools/hdr.py set_only). An HDR start makes that workspace the active one;
// every other start puts the one from before back first, so nothing of HDR leaks into it. The version is the one OpenSmash
// pins (tools/hdr_pin.json), downloaded from HDR's own GitHub page and checked by tools/hdr.py.
public sealed partial class MainWindow
{
    const string HdrPage = "https://github.com/HDR-Development/HewDraw-Remix";
    CancellationTokenSource? _hdrCancel;
    bool _closeAfterHdr, _hdrPluginsChecked;
    int? _activeHdrJobId;

    async Task HdrAction(string id)
    {
        switch (id)
        {
            case "hdr:about": Commands.OpenPath(HdrPage); break;
            case "hdr:details": Surface.Alert(Visuals.ClassicSurface.HdrFailedTitle(Surface.HdrStatus().InstalledVersion != null).TrimEnd('.'), UiLocale.Message(Surface.HdrError ?? "")); break;
            case "hdr:install": await HdrInstallOrUpdate(); break;
            case "hdr:cancel": HdrStop(); break;
            case "hdr:play": await HdrPlay(skipUpdate: false); break;
            case "hdr:skip": await HdrPlay(skipUpdate: true); break;
            case "hdr:room":
                Surface.SetLaunchMode("hdr");
                if (await HdrReadyToStart(skipUpdate: false)) { if (Surface.HdrMenuOpen) Surface.OpenRoomMenu("hdr"); }   // (both need the same HDR: the pinned one)
                break;
            case "hdr:uninstall":
                Surface.Confirm("Uninstall HDR?", "This removes HewDraw Remix from this PC. Your other mods stay.", () => _ = HdrUninstall(), "Uninstall");
                break;
        }
    }

    bool HdrCanWork => _project != null && !Surface.GameRunning && !Surface.IsInstalling && !Surface.ModsRunning && !Surface.OperationRunning;

    // ---- install, update, uninstall ----

    /// <summary>HDR installed at the pinned version, or brought to it, and its plugins built into the game, so the first
    /// Play starts at once. False: stopped, or failed with the reason on the card. The download goes on from where it
    /// stopped the next time.</summary>
    async Task<bool> HdrInstallOrUpdate()
    {
        if (!HdrCanWork) return false;
        var p = RequireProject();
        var files = Surface.HdrFiles!;
        Surface.HdrError = null;
        var before = Surface.HdrStatus();
        if (before.Phase == HdrPhase.Ready) return true;
        bool update = before.InstalledVersion != null && before.Phase != HdrPhase.Incomplete;
        await HdrJobOutcome(update ? "Updating HDR" : "Installing HDR", async cancel =>
        {
            bool stopped = false;
            try
            {
                if (before.Phase == HdrPhase.Incomplete && File.Exists(files.JournalPath))
                {   // (a replace that was stopped: tools/hdr.py puts it right with no download - the HDR from before, or the
                    // new one finished; only what is still missing after it is downloaded)
                    try { await HdrTool("hdr.py", ["status"], cancel); }
                    catch (InvalidOperationException e) { Updater.Log(p.Root, "HDR: repair of a stopped replace: " + e.Message); }
                    files.Forget();
                    var now = files.Look(null);
                    if (now.Phase == HdrPhase.Ready) return (ProgressStatus.Done, "");
                    update = now.InstalledVersion != null && now.Phase != HdrPhase.Incomplete;
                }
                // the download and unpacking are the bar's first 60%, HDR's plugins built into the game the rest
                await HdrTool("os_mods.py", [update ? "hdr-update" : "hdr-download"], cancel, 0, 60);
                if (!files.Installed) throw new InvalidOperationException(UiLocale.Text("HDR isn't there after the install."));
                Surface.HdrJobPercent(60);
                try { await HdrTool("os_mods.py", ["build"], cancel, 60, 100); }
                catch (InvalidOperationException e)
                {   // (HDR is installed: a build that stopped is asked for again before HDR starts, HdrBeforePlay)
                    Updater.Log(p.Root, "HDR: the plugin build after the install stopped: " + e.Message);
                }
            }
            catch (OperationCanceledException) { stopped = true; Updater.Log(p.Root, "HDR: " + (update ? "update" : "install") + " cancelled"); }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                Surface.HdrError = e.Message;
                Updater.Log(p.Root, "HDR: " + (update ? "update" : "install") + " failed: " + e.Message);
            }
            return stopped ? (ProgressStatus.Stopped, "") : Surface.HdrError is { Length: > 0 } err ? (ProgressStatus.Failed, err) : (ProgressStatus.Done, "");
        });
        await HdrModsChanged();
        return Surface.HdrStatus().Phase == HdrPhase.Ready;
    }

    /// <summary>HDR's mods, stage plugins and workspace removed, and the standard plugins it replaced put back (tools/hdr.py
    /// remove). Then an apply, so the plugins' list and ARCropolis' folders are the ones without it.</summary>
    async Task HdrUninstall()
    {
        if (!HdrCanWork) return;
        string failed = "";
        await HdrJobOutcome("Removing HDR", async _ =>
        {
            try
            {
                await HdrTool("hdr.py", ["remove"], CancellationToken.None);
                await HdrTool("os_mods.py", ["apply"], CancellationToken.None);
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { failed = e.Message; }
            return failed != "" ? (ProgressStatus.Failed, failed) : (ProgressStatus.Done, "");
        }, counted: false);
        await HdrModsChanged();
        if (failed != "" && !_closed) Surface.Alert("Could not uninstall HDR", failed);
    }

    // The mods list and what the plugins need, read again after an HDR job. The job's own result stands if that fails.
    async Task HdrModsChanged()
    {
        if (_closed) return;
        try { await RefreshMods(); }
        catch (Exception e) when (e is InvalidOperationException or IOException or JsonException or System.ComponentModel.Win32Exception)
        { Updater.Log(RequireProject().Root, "HDR: the mods list wasn't read again: " + e.Message); }
    }

    // One job at a time, as for the other mod work: everything that would change the mods or start the game waits for it.
    // counted: it shows a percent and can be cancelled.
    Task HdrJob(string label, Func<CancellationToken, Task> work, bool counted = true)
        => HdrJobOutcome(label, async cancel => { await work(cancel); return (ProgressStatus.Done, ""); }, counted);

    async Task<bool> HdrJobOutcome(string label, Func<CancellationToken, Task<(ProgressStatus Status, string Error)>> work, bool counted = true)
    {
        _modMutationVersion++;
        var cancel = new CancellationTokenSource();
        if (counted) _hdrCancel = cancel;
        Surface.HdrJobStart(label, counted);
        string? logPath = _project?.PathIn("build", "logs", "hdr.log");
        int trackedId = BeginTrackedJob("hdr", label, logPath, counted ? HdrStop : null, label, counted ? 0 : -1);
        _activeHdrJobId = trackedId;
        using var alone = counted ? WorksAlone() : null;   // (WindowsChrome.cs)
        ProgressStatus status = ProgressStatus.Failed; string err = "";
        try { (status, err) = await work(cancel.Token); return status == ProgressStatus.Done; }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { status = ProgressStatus.Stopped; throw; }
        catch (Exception error) { err = error.Message; throw; }
        finally
        {
            if (_activeHdrJobId == trackedId) _activeHdrJobId = null;
            EndTrackedJob(trackedId, status, status == ProgressStatus.Failed ? err : "", recordUnseen: status == ProgressStatus.Failed);
            _hdrCancel = null;
            Surface.HdrJobEnd();
            if (_closeAfterHdr) Close();
        }
    }

    /// <summary>The running install or update stopped. While tools/hdr.py swaps HDR's folders (its journal is there) it is let
    /// finish, a few seconds of renames.</summary>
    void HdrStop()
    {
        if (_hdrCancel is not { } cancel || Surface.HdrStopping) return;
        Surface.HdrStopping = true;
        Surface.InvalidateVisual();
        string journal = Surface.HdrFiles!.JournalPath;
        _ = Task.Run(async () =>
        {
            for (int i = 0; i < 1200 && File.Exists(journal); i++) await Task.Delay(250);
            cancel.Cancel();
        });
    }

    /// <summary>A python tool run to its end, its percent shown in the job's from..to; the tool's own reason when it fails.</summary>
    async Task<string> HdrTool(string script, string[] args, CancellationToken cancel, int from = 0, int to = 0)
    {
        var p = RequireProject();
        cancel.ThrowIfCancellationRequested();
        if (BuildsGame(script, args.FirstOrDefault() ?? "")) await EndShaders();
        if (ShaderGate.ChangesMods(script, args.FirstOrDefault() ?? "")) await EndStoring();
        var output = new StringBuilder();
        var trackedId = _activeHdrJobId;
        string? logPath = p.PathIn("build", "logs", "hdr.log");
        int exit = await ProcessRunner.Run(new Command(p.Python, [p.PathIn("tools", script), .. args], p.Root), line =>
        {
            ProgressLine(trackedId, line);
            output.AppendLine(line);
            if (to > from && HdrInstall.Percent(line) is { } n) Dispatcher.UIThread.Post(() => { int pct = from + (to - from) * n / 100; Surface.HdrJobPercent(pct); ProgressStep(trackedId, null, pct / 100f); });
        }, cancel, logPath: logPath);
        string text = output.ToString();
        if (HdrFailure(script, exit, text) is { } why) throw new InvalidOperationException(why);
        return text;
    }

    /// <summary>why a tool failed, or null: os_mods.py ends with a RESULT line, hdr.py with "error: ..." and its exit code</summary>
    internal static string? HdrFailure(string script, int exit, string output)
    {
        var lines = output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
        string why = "";
        if (script == "os_mods.py")
        {
            string result = lines.LastOrDefault(l => l.StartsWith("RESULT ")) ?? "";
            try
            {
                if (result != "")
                {
                    using var doc = JsonDocument.Parse(result["RESULT ".Length..]);
                    if (exit == 0 && doc.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True) return null;
                    if (doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String) why = error.GetString() ?? "";
                }
            }
            catch (JsonException) { }
        }
        else
        {
            if (exit == 0) return null;
            why = (lines.LastOrDefault(l => l.StartsWith("error: ")) ?? "").Replace("error: ", "");
        }
        return why != "" ? why : lines.Length > 0 ? string.Join("\n", lines.TakeLast(6)) : $"{script} failed (exit {exit}).";
    }

    // ---- play ----

    async Task HdrPlay(bool skipUpdate)
    {
        Surface.SetLaunchMode("hdr");
        if (HdrCanWork && !Surface.HasPrompt && GameMissing(RequireProject())) return;   // (MainWindow.Play.cs)
        if (!await HdrReadyToStart(skipUpdate)) return;
        Surface.HdrLaunch = true;
        try { await Play(); }
        finally { Surface.HdrLaunch = false; Surface.InvalidateVisual(); }
    }

    // HDR there, at the pinned version (skipUpdate: or an older one).
    async Task<bool> HdrReadyToStart(bool skipUpdate)
    {
        if (!HdrCanWork || !RequireProject().IsBuilt || Surface.RoomGameRunning) return false;
        var now = Surface.HdrStatus();
        bool usable = now.InstalledVersion != null && now.Phase is HdrPhase.Ready or HdrPhase.UpdateAvailable or HdrPhase.Error;
        if (now.Phase != HdrPhase.Ready && !(usable && skipUpdate) && !await HdrInstallOrUpdate()) return false;
        Surface.HdrError = null;
        return !_closed && Surface.HdrFiles!.Installed;
    }

    /// <summary>Before every start, and before the check of the plugins, which reads what is on: HDR's workspace made active
    /// and its plugins ready, or, for a start that isn't HDR's, the workspace from before put back. False: don't start.</summary>
    async Task<bool> HdrBeforePlay()
    {
        _hdrPluginsChecked = false;
        if (!Surface.HdrLaunch) return await HdrLeave();
        try { await HdrStep("Preparing HDR", "hdr-only", "on"); }
        catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            Surface.Alert("HDR couldn't start", e.Message);
            return false;
        }
        return await HdrPluginsReady();
    }

    /// <summary>The workspace from before HDR's made active again (os_mods.py hdr-only off). Any start of the game that isn't
    /// HDR's calls it; with nothing of HDR on, the usual case, it only reads a few small files. False: it could not.</summary>
    async Task<bool> HdrLeave()
    {
        if (!Surface.HdrSupported || Surface.HdrFiles is not { MustLeave: true }) return true;
        try { await HdrStep("Leaving HDR", "hdr-only", "off"); return true; }
        catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            Surface.Alert("HDR couldn't be turned off", e.Message);
            return false;
        }
    }

    async Task<string> HdrStep(string label, params string[] args)
    {
        if (Surface.OperationRunning) throw new InvalidOperationException("Wait for the current mod operation to finish.");
        Surface.SetOperationLabel(label);
        Surface.OperationRunning = true;
        try { return await HdrTool("os_mods.py", args, CancellationToken.None); }
        finally { Surface.OperationRunning = false; Surface.InvalidateVisual(); }
    }

    // HDR's plugins built for this game, or built now. Not a prompt with a Play anyway: HDR on plugins from before an update
    // shows every stage crossed out and goes back to the menu (LauncherForm.Hdr.cs HdrPluginsReadyAsync).
    async Task<bool> HdrPluginsReady()
    {
        string why;
        try
        {
            string said = await HdrStep("Checking HDR's plugins", "hdr-ready");
            if (HdrInstall.ReadOff(said) is { Length: > 0 } off)   // (turned off by the player: turned on only with a yes, and for HDR alone)
            {
                bool yes = false;
                await InTheOpen(async () => yes = await AskSource(HdrInstall.OffTitle, UiLocale.Format(HdrInstall.OffText, string.Join(", ", off)), HdrInstall.OffYes, "Cancel"));
                if (!yes || _closed) return false;
                await HdrStep("Checking HDR's plugins", "hdr-turn-on");
                said = await HdrStep("Checking HDR's plugins", "hdr-ready");
            }
            var (known, ready, reason) = HdrInstall.ReadReady(0, said);
            if (!known) return true;   // (the usual plugin prompt still asks)
            if (ready) return _hdrPluginsChecked = true;
            why = reason;
        }
        catch (InvalidOperationException) { return true; }   // (the check itself did not run)
        string root = RequireProject().Root, failed = "";
        Updater.Log(root, "HDR: its plugins aren't ready (" + why + "): updating them before the start");
        await InTheOpen(() => HdrJobOutcome("Updating HDR's plugins", async cancel =>
        {
            bool stopped = false;
            try { await HdrTool("os_mods.py", ["build"], cancel, 0, 100); _hdrPluginsChecked = true; }
            catch (OperationCanceledException) { stopped = true; }
            catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
            {
                failed = e.Message;
                Updater.Log(root, "HDR: the plugin update before the start failed: " + e.Message);
            }
            return stopped ? (ProgressStatus.Stopped, "") : failed != "" ? (ProgressStatus.Failed, failed) : (ProgressStatus.Done, "");
        }));
        if (failed != "" && !_closed) Surface.Alert("HDR couldn't start", UiLocale.Text("Its plugins couldn't be updated, and it doesn't run on the old ones.") + "\n\n" + why + "\n\n" + failed);
        return _hdrPluginsChecked && !_closed;
    }

    // Netplay version 2 for HDR whatever the settings say: HDR's queue is a version 2 one, and a version 3 game meets nobody
    // there (LauncherForm.cs LaunchGameNow). A private room keeps the version both players have set.
    IReadOnlyDictionary<string, string>? WithHdr(IReadOnlyDictionary<string, string>? environment)
    {
        if (!Surface.HdrLaunch || Surface.PrivatePlay != null) return environment;
        var all = environment == null ? new Dictionary<string, string>() : new Dictionary<string, string>(environment);
        all["SSBU_NET_PROTOCOL"] = "2";
        return all;
    }
}
