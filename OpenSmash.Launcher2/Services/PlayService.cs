using System.Text.Json;
using System.Text.RegularExpressions;
using OpenSmash.Core;
using OpenSmash.Core.Arena;

namespace OpenSmash.Launcher2.Services;

/// <summary>What a Play button starts.</summary>
internal enum PlayMode { Vanilla, Modded, Hdr }

/// <summary>A start: the mode, the Modded preset (null: the default one), and a private room (Host, or Join by code).</summary>
internal sealed record PlayStart(PlayMode Mode, string? Preset = null, bool Private = false, bool Host = false, string Code = "");

internal enum HdrPhase { NotInstalled, Incomplete, UpdateAvailable, Ready, Working }

/// <summary>The HDR card: what is installed, what OpenSmash pins (tools\hdr_pin.json), and the download size to get there.</summary>
internal sealed record HdrInfo(HdrPhase Phase, string? Installed, string? Pinned, long DownloadBytes);

/// <summary>
/// Everything that starts the game, the way the Windows launcher (OpenSmash.Launcher's StartPlayCore and LaunchGameNow)
/// does it, step by step:
///   1. the game is not running, nor SSBU Arena's; the game is built, and its rebuild after an update finished;
///   2. HDR's ARCropolis workspace made active for an HDR start (os_mods.py hdr-only on, then hdr-ready / build), and the
///      one from before put back for any other start (hdr-only off);
///   3. Modded: the chosen preset's mods switched on (os_mods.py switch); plugins that are not built asked about;
///      Vanilla: os_mods.py vanilla; Modded: os_mods.py apply when something changed;
///   4. tools\online_files.py; the account's lobby ticket (AccountLink); the private room's variables;
///   5. build\ssbu.exe dump\modules --status 30 --online, its output in build\play.log (the last one kept as play.prev.log),
///      watched until its window opens and until it ends (GameLaunch, linked from OpenSmash.Avalonia);
///   6. after it: a message when it stopped as it started or crashed, and the crash / performance reports.
/// Questions and errors go through Dialogs; what it is doing goes to the step callback.
/// </summary>
internal sealed class PlayService
{
    public string Root { get; }
    public Project? Project { get; }
    public AccountLink Account { get; }
    public ArenaLink? Arena { get; }

    /// <summary>A start is being prepared (Play buttons off).</summary>
    public bool Busy { get; private set; }
    /// <summary>The game started here runs.</summary>
    public bool Playing { get; private set; }
    /// <summary>HDR is being installed, updated or removed.</summary>
    public bool HdrBusy => _hdrJob != null;

    /// <summary>Busy, Playing, HDR or the mods changed (any thread).</summary>
    public event Action? Changed;
    /// <summary>The game's window opened (any thread): the launcher steps aside.</summary>
    public event Action? GameShown;
    /// <summary>The game ended (any thread).</summary>
    public event Action? GameEnded;

    /// <summary>The Mods page is changing the mods (os_mods.py runs): no start meanwhile.</summary>
    public Func<bool>? ModsBusy { get; set; }

    /// <summary>The Mods page changed the mods: the Play page counts them again.</summary>
    public void ModsChanged() => Changed?.Invoke();

    const string CodePatches = ":code_patches";   // (tools/os_mods.py CODE)

    public PlayService(string root, AccountLink account, ArenaLink? arena)
    {
        Root = root;
        Project = Tools.Project(root);
        Account = account;
        Arena = arena;
    }

    string PathIn(params string[] parts) => Path.Combine([Root, .. parts]);

    // ---------------------------------------------------------------- what the page shows

    public bool Built => Project != null && File.Exists(Project.GameExecutable);

    /// <summary>version.txt's first line (the game's version: "13.0.5"), or "".</summary>
    public string GameVersion()
    {
        try
        {
            foreach (string raw in File.ReadLines(PathIn("version.txt")))
            {
                string line = raw.Trim();
                if (line.Length > 0 && line[0] is not (';' or '#')) return line;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return "";
    }

    /// <summary>Settings > Online is the Yuzu room: Vanilla and Modded join it (the room's own start, tools\yuzu_client.ps1).</summary>
    public bool RoomMode => OperatingSystem.IsWindows() && OnlineSettings.RoomModeSaved(PathIn("config", "launcher.ini"));

    /// <summary>The mods switched on, and all the mods (mods\mods.json, without HDR's own folders).</summary>
    public (int On, int All) ModCounts()
    {
        var mods = ModsJson();
        return (mods.Count(m => m.Value), mods.Count);
    }

    Dictionary<string, bool> ModsJson()
    {
        var mods = new Dictionary<string, bool>(StringComparer.Ordinal);
        try
        {
            string path = PathIn("mods", "mods.json");
            if (!File.Exists(path)) return mods;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("mods", out var list)
                && list.ValueKind == JsonValueKind.Object)
                foreach (var mod in list.EnumerateObject())
                {
                    if (HdrFolders.Contains(mod.Name, StringComparer.OrdinalIgnoreCase)) continue;
                    mods[mod.Name] = mod.Value.ValueKind == JsonValueKind.Object && mod.Value.TryGetProperty("enabled", out var on)
                                     && on.ValueKind == JsonValueKind.True;
                }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return mods;
    }

    public LaunchPresets Presets() => LaunchPresets.Load(Root);

    /// <summary>The preset Modded plays: the one picked last on the Play page, else the default, else All my mods.</summary>
    public string ModdedPreset()
    {
        var presets = Presets();
        if (presets.Last is { } last && (last == LaunchPresets.AllId || presets.Find(last) != null)) return last;
        return presets.Find(presets.Default) != null ? presets.Default : LaunchPresets.AllId;
    }

    /// <summary>The game started here, or another copy of this folder's, or SSBU Arena's, runs: why not to start ("" when not).</summary>
    public string NotNow()
    {
        if (Playing || Tools.GameRunning(Root)) return "The game is running already. Close it first.";
        if (Arena?.Handoff?.State is { } arena && (arena.GameRunning || arena.Kind == ArenaStateKind.Playing))
            return "Close SSBU Arena's game first.";
        return "";
    }

    // ---------------------------------------------------------------- the start

    /// <summary>Prepares and starts the game; returns once its window opened (or it did not start). The game's end comes
    /// later: GameEnded.</summary>
    public async Task<bool> PlayAsync(PlayStart start, Action<string> step)
    {
        if (Busy || HdrBusy) return false;
        if (ModsBusy?.Invoke() == true) { await Tell("Not now", "The mods are being changed. Play when that is done."); return false; }
        Busy = true;
        Changed?.Invoke();
        try { return await PrepareAndStartAsync(start, step); }
        catch (Exception error)
        {
            AppLog.Write("play: " + error);
            string advice = SmartAppControl.Blocked(error) ? "\n\n" + UiText.T(SmartAppControl.Advice) : "";
            await Tell("The game could not start", error.Message + advice);
            return false;
        }
        finally
        {
            Busy = false;
            step("");
            Changed?.Invoke();
        }
    }

    async Task<bool> PrepareAndStartAsync(PlayStart start, Action<string> step)
    {
        if (Project is not { } p)
        {
            await Tell("The game cannot start here", "This folder has no runtime or tools\\os_mods.py: it is not a whole OpenSmash install.");
            return false;
        }
        if (NotNow() is { Length: > 0 } busy) { await Tell("Not now", UiText.T(busy)); return false; }
        if (File.Exists(PathIn("config", "update-game-build.pending")))
        {
            await Tell("The update did not finish",
                "The game's rebuild after the last update did not finish, so the game is out of date. Open Settings > Update and update again.");
            return false;
        }
        if (!Built) { await Tell("The game is not built yet", "Run the installer first (Settings > Update > Repair)."); return false; }
        await StaleCheckAsync();

        // HDR's workspace for an HDR start; the one from before for every other one (nothing of HDR leaks into them)
        bool hdr = start.Mode == PlayMode.Hdr;
        if (hdr)
        {
            if (!await HdrReadyToStartAsync(step)) return false;
            step(UiText.T("Preparing HDR"));
            await OsMods(p, "hdr-only", "on");
            if (!await HdrPluginsReadyAsync(p, step)) return false;
        }
        else await LeaveHdrAsync(p, step);

        if (!hdr)
        {
            bool switched = false;
            if (start.Mode == PlayMode.Modded)
            {
                var result = await PresetPrepareAsync(p, start.Preset ?? ModdedPreset(), step);
                if (result == null) return false;
                switched = result.Value;
            }
            if (!await PluginsReadyAsync(p, start.Mode == PlayMode.Vanilla, step)) return false;
            if (start.Mode == PlayMode.Vanilla)
            {
                step(UiText.T("Turning the mods off for this game"));
                await OsMods(p, "vanilla");
            }
            else if (switched || ModCounts().On > 0)
            {
                step(UiText.T("Applying the mods"));
                await OsMods(p, "apply");
                try { File.Delete(PathIn("dump", "mods", "apply_pending")); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }

        step(UiText.T("Starting the game"));
        if (File.Exists(p.PathIn("tools", "online_files.py")))
            await Tools.RunAsync(p, Tools.Python(p, "online_files.py", Path.GetDirectoryName(p.GameExecutable)!), "online_files.log");
        var pass = await Account.PassForGameAsync();
        var environment = new Dictionary<string, string> { [VersionInfo.EnvName] = InstallVersion.Text(Root) };   // (the game's Esc menu shows it)
        if (pass != null) environment["SSBU_ONLINE_TICKET_FILE"] = pass.File;
        if (start.Private) foreach (var (key, value) in PrivatePlay.Environment(start.Host, start.Code)) environment[key] = value;
        // (HDR's queue, hdr1/2/3, is a netplay version 2 one, whatever the settings say: a version 3 game met nobody there)
        else if (hdr) environment["SSBU_NET_PROTOCOL"] = "2";
        return await StartGameAsync(p, environment, pass, step);
    }

    async Task<bool> StartGameAsync(Project p, Dictionary<string, string> environment, OnlinePass? pass, Action<string> step)
    {
        string log = PathIn("build", "play.log");
        // (the last game's log kept as play.prev.log: a player who starts again before sending it still has it)
        try { if (File.Exists(log) && new FileInfo(log).Length > 0) File.Copy(log, PathIn("build", "play.prev.log"), true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        // (variables a shell or the Yuzu room left in the launcher's own environment, which the game would inherit:
        // Commands.ClearedGameVariables does the others)
        foreach (string key in new[] { "SSBU_YUZU_PASSWORD", "SSBU_YUZU_TOKEN", "SSBU_DISPLAY", "SSBU_NET_PROTOCOL" })
            Environment.SetEnvironmentVariable(key, null);

        var command = Commands.Play(p, online: true) with { Environment = environment };
        var opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        DateTime started = DateTime.UtcNow;
        AppLog.Write("play: " + command.Executable + " " + string.Join(" ", command.Arguments)
                     + (environment.ContainsKey(PrivatePlay.Variable) ? " (private room)" : ""));
        Playing = true;
        Changed?.Invoke();
        var game = Task.Run(() => GameLaunch.Monitor(command, log, () =>
        {
            opened.TrySetResult(true);
            GameShown?.Invoke();
        }));
        _ = WatchAsync(game, opened, log, pass, started);
        // (the start ends when the window opened, or the game stopped first)
        return await Task.WhenAny(opened.Task, game) == opened.Task;
    }

    async Task WatchAsync(Task<int> game, TaskCompletionSource<bool> opened, string log, OnlinePass? pass, DateTime started)
    {
        int? exit = null;
        string? failure = null;
        try { exit = await game; }
        catch (Exception error) { failure = error.Message; AppLog.Write("play: " + error.Message); }
        pass?.Dispose();
        bool shown = opened.Task.IsCompleted;
        opened.TrySetResult(false);
        Playing = false;
        AppLog.Write("play: the game ended" + (exit is int code ? $" (exit {code}, 0x{unchecked((uint)code):X8})" : ""));
        Changed?.Invoke();
        GameEnded?.Invoke();

        if (failure != null || !shown)
        {
            string why = failure ?? LogTail(log);
            if (SmartAppControl.BlockedExit(exit)) why = UiText.T(SmartAppControl.Advice);
            if (why.Length == 0) why = UiText.T("It closed before its window opened.");
            // (a game that could not use its game library, or ended before its first log line: a game_start_error report)
            if (StaleGame.StartFailure(Root, log, exit) is { } start && SetupReports.Send(start) is { Length: > 0 } report) why += "\n\n" + UiText.T(report);
            await OnUi(() => Tell("The game stopped as it was starting", why));
        }
        else if (exit is int crash && unchecked((uint)crash) >= 0xC0000000)
            await OnUi(() => Tell("The game crashed", GameExitReport.Describe(crash, log)));
        await Account.AfterGameAsync(started, exit);
    }

    bool _staleSaid;

    // A game not rebuilt after an update (or a launcher not updated with its game): said once a run, and reported
    // (stale_game); the start goes on, as in the Windows launcher (LauncherForm.CheckStaleGame).
    async Task StaleCheckAsync()
    {
        if (_staleSaid) return;
        StaleGame.Finding? found;
        try { found = StaleGame.Check(Root, null); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        if (found == null) return;
        _staleSaid = true;
        AppLog.Write("stale game: " + found.Detail);
        string report = SetupReports.Send(StaleGame.Failure(Root, found));
        await Tell("The game is out of date", UiText.T(found.Message) + (report.Length > 0 ? "\n\n" + UiText.T(report) : ""));
    }

    static Task OnUi(Func<Task> work) => Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(work);

    static string LogTail(string log)
    {
        try
        {
            using var input = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            input.Seek(Math.Max(0, input.Length - 8192), SeekOrigin.Begin);
            using var reader = new StreamReader(input);
            var lines = reader.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0).TakeLast(6);
            return string.Join("\n", lines);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    // ---------------------------------------------------------------- mods: presets and plugins

    /// <summary>mods.json switched to the preset's set: null when not to start, else whether anything was switched.</summary>
    async Task<bool?> PresetPrepareAsync(Project p, string id, Action<string> step)
    {
        var presets = Presets();
        var installed = ModsJson();
        LaunchPreset? want;
        string name;
        if (id == LaunchPresets.AllId || presets.Find(id) == null)
        {
            id = LaunchPresets.AllId;
            want = presets.Base;   // (null: the Mods page's own set is on: nothing to switch)
            name = UiText.T("All my mods");
        }
        else
        {
            want = presets.Find(id);
            name = want.Name;
        }
        bool? codeSetting = CodePatchesSetting();
        var change = want == null ? new PresetSwitch() : LaunchPresets.Diff(want, installed, codeSetting);
        if (id != LaunchPresets.AllId && change.Missing.Count > 0)
        {
            await Tell("Mods are missing",
                string.Format(UiText.T("\"{0}\" has mods that are no longer installed:"), name) + "\n\n" + string.Join("\n", change.Missing.Take(12))
                + (change.Missing.Count > 12 ? "\n…" : "") + "\n\n" + UiText.T("Install them again, or take them out of the preset."));
            return null;
        }
        if (id != LaunchPresets.AllId && presets.Base == null)   // (the Mods page's own set, kept for All my mods)
            presets.Base = new LaunchPreset
            {
                Mods = installed.Where(kv => kv.Value).Select(kv => kv.Key).OrderBy(n => n, StringComparer.Ordinal).ToList(),
                CodePatches = codeSetting,
            };
        if (change.Changes)
        {
            step(string.Format(UiText.T("Switching to {0}"), name));
            if (change.TurnOff.Count > 0) await OsMods(p, ["switch", .. change.TurnOff, "off"]);
            if (change.TurnOn.Count > 0) await OsMods(p, ["switch", .. change.TurnOn, "on"]);
            if (change.CodePatches is bool on) await OsMods(p, "switch", CodePatches, on ? "on" : "off");
        }
        if (id == LaunchPresets.AllId) { presets.Base = null; presets.Applied = null; }
        else presets.Applied = id;
        presets.Last = id;
        if (!presets.Save(Root) && presets.Foreign) AppLog.Write("presets: config\\launch_presets.json is not one this launcher reads: left as it is");
        Changed?.Invoke();
        return change.Changes;
    }

    bool? CodePatchesSetting()
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(PathIn("mods", "mods.json")));
            return doc.RootElement.TryGetProperty("code_patches", out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? v.GetBoolean() : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>The plugins the start needs are built (os_mods.py status), or the player chose to build them now or to
    /// play without them. False: cancelled, or the build failed.</summary>
    async Task<bool> PluginsReadyAsync(Project p, bool vanilla, Action<string> step)
    {
        step(UiText.T("Checking the plugins"));
        var (exit, last) = await Tools.RunAsync(p, Tools.Python(p, "os_mods.py", "status"), "os_mods.log");
        string json = last.LastOrDefault(l => l.TrimStart().StartsWith('{')) ?? "";
        if (exit != 0 || json.Length == 0) return true;   // (the check did not run: the game says what it can)
        string build = "", refresh = "";
        var waiting = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string Text(string key) => root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            build = vanilla ? (root.TryGetProperty("needs_build_vanilla", out _) ? Text("needs_build_vanilla") : Text("needs_build")) : Text("needs_build");
            refresh = vanilla ? "" : Text("needs_refresh");
            if (!vanilla && root.TryGetProperty("mods", out var mods) && mods.ValueKind == JsonValueKind.Array)
                foreach (var m in mods.EnumerateArray())
                    if (m.TryGetProperty("enabled", out var on) && on.ValueKind == JsonValueKind.True
                        && m.TryGetProperty("code", out var c) && c.GetString() == "waiting")
                        waiting.Add(m.TryGetProperty("title", out var t) && t.GetString() is { Length: > 0 } title ? title
                            : m.GetProperty("name").GetString() ?? "");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException) { return true; }
        bool full = build.Length > 0;
        if (!full && refresh.Length == 0 && waiting.Count == 0) return true;
        string names = waiting.Count == 0 ? "" : "\n\n" + string.Join("\n", waiting.Distinct().Take(8));
        string why = full
            ? UiText.T("Plugins the game loads are not built for this version yet. Until they are, matches use the vanilla fighters.") + names
            : UiText.T("Mods have new plugin files. Refresh rebuilds just their plugins, not the game.") + names;
        int choice = await Dialogs.Instance.ChooseAsync(full ? "Update the plugins?" : "Refresh the plugins?", why,
            full ? "Update and play" : "Refresh and play", "Play anyway");
        if (choice == 0) return false;
        if (choice == 2) return true;
        var job = Jobs.Instance.Start(UiText.T(full ? "Updating the plugins" : "Refreshing the plugins"));
        try
        {
            await OsMods(p, [full ? "build" : "refresh"], line =>
            {
                if (!line.StartsWith("LOG ")) return;
                string text = line[4..].Trim();
                var percent = Regex.Match(text, @"(\d+)%");
                job.Report(text, percent.Success ? double.Parse(percent.Groups[1].Value) : null);
                step(text);
            });
            job.Finish();
            return true;
        }
        catch (Exception error)
        {
            job.Fail(error.Message);
            return false;
        }
    }

    // ---------------------------------------------------------------- HDR

    static readonly string[] HdrFolders = ["hdr", "hdr-assets", "hdr-stages", "hdr-motion", ".hdr-shares"];
    Job? _hdrJob;
    CancellationTokenSource? _hdrCancel;

    public HdrInfo Hdr()
    {
        var pin = HdrPin();
        string? have = HdrInstalled();
        if (_hdrJob != null) return new HdrInfo(HdrPhase.Working, have, pin?.Version, 0);
        HdrPhase phase;
        if (File.Exists(PathIn("dump", "hdr", "replace.json")) || (have == null && File.Exists(PathIn("dump", "hdr", "installed.json"))))
            phase = HdrPhase.Incomplete;
        else if (have == null) phase = HdrPhase.NotInstalled;
        else if (pin != null && !HdrIsPinned(have, pin.Value.Sha)) phase = HdrPhase.UpdateAvailable;
        else phase = HdrPhase.Ready;
        long bytes = 0;
        if (pin is { } p && phase != HdrPhase.Ready)
            bytes = have != null && p.DeltaFrom != null && SameVersion(have, p.DeltaFrom) ? p.DeltaSize : p.Size;
        return new HdrInfo(phase, HdrShown(have), pin?.Version, bytes);
    }

    /// <summary>The Quickplay line of the HDR card ("Quickplay: HDR queue (EU, code hdr2)").</summary>
    public string HdrQueueLine() => HdrQueue.CardLine(Root);

    (string Version, long Size, string? Sha, string? DeltaFrom, long DeltaSize)? HdrPin()
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(PathIn("tools", "hdr_pin.json")));
            var root = doc.RootElement;
            string version = root.GetProperty("version").GetString() ?? "";
            var package = root.GetProperty("package");
            long size = package.GetProperty("size").GetInt64();
            string? sha = package.TryGetProperty("sha256", out var s) ? s.GetString() : null;
            string? from = null;
            long deltaSize = 0;
            if (root.TryGetProperty("deltas", out var deltas) && deltas.ValueKind == JsonValueKind.Array)
                foreach (var d in deltas.EnumerateArray())
                {
                    from = d.TryGetProperty("from", out var f) ? f.GetString() : null;
                    deltaSize = d.TryGetProperty("size", out var n) && n.TryGetInt64(out long b) ? b : 0;
                    break;
                }
            return version.Length == 0 ? null : (version, size, sha, from, deltaSize);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        { return null; }
    }

    /// <summary>dump\hdr\installed.json's version, with HDR's three mods folders there; null when HDR is not installed.</summary>
    string? HdrInstalled()
    {
        try
        {
            string file = PathIn("dump", "hdr", "installed.json");
            if (!File.Exists(file)) return null;
            foreach (string m in HdrFolders.Take(3)) if (!Directory.Exists(PathIn("mods", m))) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            return doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    bool HdrIsPinned(string have, string? sha)
    {
        var pin = HdrPin();
        if (pin == null || !SameVersion(have, pin.Value.Version)) return false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(PathIn("dump", "hdr", "installed.json")));
            if (doc.RootElement.TryGetProperty("pin", out var p) && p.ValueKind == JsonValueKind.String && sha != null)
                return string.Equals(p.GetString(), sha, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return true;
    }

    /// <summary>HDR's own label (mods\hdr\ui\hdr_version.txt: "v0.50.12-beta", what the game's title shows) when it is the
    /// installed release's number, else installed.json's.</summary>
    string? HdrShown(string? installed)
    {
        if (installed == null) return null;
        try
        {
            string file = PathIn("mods", "hdr", "ui", "hdr_version.txt");
            if (File.Exists(file))
            {
                string label = (File.ReadLines(file).FirstOrDefault() ?? "").Trim().TrimStart('\uFEFF');
                if (label.Length is > 0 and <= 32 && SameVersion(label, installed)) return label;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return installed;
    }

    static bool SameVersion(string a, string b)
    {
        static string Key(string v) => string.Join(".", Regex.Matches(v ?? "", @"\d+").Take(4).Select(m => int.Parse(m.Value)));
        string ka = Key(a);
        return ka.Length > 0 && ka == Key(b);
    }

    bool HdrOnlyNow()
    {
        try
        {
            string path = PathIn("mods", "mods.json");
            if (!File.Exists(path)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("hdr_only", out var only)
                   && only.ValueKind == JsonValueKind.Object;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    /// <summary>Something of HDR's that a start without HDR must not have: its netplay version, HDR switched on among the
    /// mods, or HDR's folders in the list the game mounts.</summary>
    bool HdrLeftovers()
    {
        try
        {
            if (File.Exists(PathIn("dump", "hdr", "protocol.json"))) return true;
            if (HdrInstalled() == null) return false;
            string mods = PathIn("mods", "mods.json");
            if (File.Exists(mods))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(mods));
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("hdr_in_play", out var p)
                    && p.ValueKind == JsonValueKind.True) return true;
            }
            string listed = PathIn("dump", "skyline", "mods.txt");
            if (File.Exists(listed))
                foreach (string line in File.ReadLines(listed))
                    if (HdrFolders.Contains(line.Trim().Split('/')[0], StringComparer.OrdinalIgnoreCase)) return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return false;
    }

    /// <summary>The normal workspace back (ARCropolis' from before HDR's). Nothing to do, the usual case, costs a few small
    /// file reads. Ranked calls it too, before SSBU Arena starts.</summary>
    public async Task LeaveHdrAsync(Action<string>? step = null)
    {
        if (Project is { } p && !HdrBusy) await LeaveHdrAsync(p, step ?? (_ => { }));
    }

    async Task LeaveHdrAsync(Project p, Action<string> step)
    {
        if (!HdrOnlyNow() && !HdrQueue.Set(Root) && !HdrLeftovers()) return;
        step(UiText.T("Leaving HDR"));
        await OsMods(p, "hdr-only", "off");
    }

    /// <summary>HDR installed at the pinned version before an HDR start (installed now when it is not; an update asked about).</summary>
    async Task<bool> HdrReadyToStartAsync(Action<string> step)
    {
        var hdr = Hdr();
        if (hdr.Phase is HdrPhase.NotInstalled or HdrPhase.Incomplete)
        {
            if (!await Dialogs.Instance.ConfirmAsync("Install HDR?",
                    string.Format(UiText.T("HDR (HewDraw Remix) is not installed yet. It is downloaded from HDR's own releases ({0})."), Size(hdr.DownloadBytes)),
                    "Install")) return false;
            Busy = false;
            await InstallHdrAsync();
            Busy = true;
            return Hdr().Phase == HdrPhase.Ready;
        }
        if (hdr.Phase == HdrPhase.UpdateAvailable)
        {
            int choice = await Dialogs.Instance.ChooseAsync("Update HDR first?",
                string.Format(UiText.T("OpenSmash now plays HDR {0}; you have {1}. Players online need the same version."), hdr.Pinned, hdr.Installed)
                + " (" + Size(hdr.DownloadBytes) + ")", "Update", "Play this version");
            if (choice == 0) return false;
            if (choice == 1)
            {
                Busy = false;
                await InstallHdrAsync();
                Busy = true;
                return Hdr().Phase == HdrPhase.Ready;
            }
        }
        step(UiText.T("Preparing HDR"));
        return true;
    }

    /// <summary>HDR's plugins checked (os_mods.py hdr-ready) and built when they are not ready: HDR on plugins from before
    /// an update shows every stage crossed out.</summary>
    async Task<bool> HdrPluginsReadyAsync(Project p, Action<string> step)
    {
        step(UiText.T("Checking HDR's plugins"));
        var (exit, last) = await Tools.RunAsync(p, Tools.Python(p, "os_mods.py", "hdr-ready"), "os_mods.log");
        string line = last.LastOrDefault(l => l.StartsWith("RESULT ")) ?? "";
        if (exit != 0 || line.Length == 0) return true;
        string reason;
        try
        {
            using var doc = JsonDocument.Parse(line["RESULT ".Length..]);
            var r = doc.RootElement;
            if (!(r.TryGetProperty("ready", out var ready) && ready.ValueKind == JsonValueKind.False)) return true;
            reason = r.TryGetProperty("reason", out var why) && why.ValueKind == JsonValueKind.String ? why.GetString() ?? "" : "";
        }
        catch (JsonException) { return true; }
        AppLog.Write("HDR: its plugins are not ready (" + reason + "): building them before the start");
        var job = Jobs.Instance.Start(UiText.T("Updating HDR's plugins"));
        try
        {
            await OsMods(p, ["build"], text => Percent(text, job, step));
            job.Finish();
            return true;
        }
        catch (Exception error)
        {
            job.Fail(error.Message);
            await Tell("HDR was not started", UiText.T("HDR's plugins could not be updated (HDR would show every stage crossed out or stop at once).")
                + "\n\n" + reason + "\n\n" + error.Message);
            return false;
        }
    }

    static void Percent(string line, Job job, Action<string>? step)
    {
        var match = Regex.Match(line, @"^LOG percent (\d+)");
        if (!match.Success) match = Regex.Match(line, @"^LOG .*?(\d+)%");
        if (match.Success) job.Report(line.StartsWith("LOG percent") ? job.Detail : line[4..].Trim(), int.Parse(match.Groups[1].Value));
        else if (line.StartsWith("LOG ")) job.Report(line[4..].Trim());
        if (line.StartsWith("LOG ") && !line.StartsWith("LOG percent")) step?.Invoke(line[4..].Trim());
    }

    /// <summary>HDR installed or brought to the pinned version (os_mods.py hdr-download / hdr-update, then its plugins
    /// built: os_mods.py build), as a job with its progress. A stopped download carries on next time.</summary>
    public async Task InstallHdrAsync()
    {
        if (Project is not { } p || HdrBusy || Busy) return;
        if (NotNow() is { Length: > 0 } busy) { await Tell("Not now", UiText.T(busy)); return; }
        var before = Hdr();
        if (before.Phase == HdrPhase.Ready) return;
        if (before.Phase == HdrPhase.Incomplete && File.Exists(PathIn("dump", "hdr", "replace.json")))
        {   // (a replace that was stopped: tools/hdr.py puts it right with no download)
            await Tools.RunAsync(p, Tools.Python(p, "hdr.py", "status"), "hdr.log");
            if (Hdr().Phase == HdrPhase.Ready) { Changed?.Invoke(); return; }
        }
        bool update = before.Installed != null && before.Phase != HdrPhase.Incomplete;
        _hdrCancel = new CancellationTokenSource();
        var job = _hdrJob = Jobs.Instance.Start(UiText.T(update ? "Updating HDR" : "Installing HDR"), () => _hdrCancel?.Cancel());
        Changed?.Invoke();
        try
        {
            job.Report(UiText.T("Downloading"), 0);
            await OsMods(p, [update ? "hdr-update" : "hdr-download"], line =>
            {
                var m = Regex.Match(line, @"^LOG percent (\d+)");
                if (m.Success) job.Report(UiText.T("Downloading"), int.Parse(m.Groups[1].Value) * 0.6);
            }, _hdrCancel.Token);
            if (HdrInstalled() == null) throw new InvalidOperationException(UiText.T("HDR is not there after the install."));
            job.Report(UiText.T("Building HDR's plugins"), 60);
            try
            {
                await OsMods(p, ["build"], line =>
                {
                    var m = Regex.Match(line, @"^LOG .*?(\d+)%");
                    if (m.Success) job.Report(line[4..].Trim(), 60 + int.Parse(m.Groups[1].Value) * 0.4);
                }, _hdrCancel.Token);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {   // (HDR is installed: the plugin check before its first start builds them again)
                AppLog.Write("HDR: the plugin build after the install stopped: " + error.Message);
            }
            job.Finish(string.Format(UiText.T("HDR {0} is ready."), HdrShown(HdrInstalled())));
        }
        catch (OperationCanceledException) { job.Finish(UiText.T("Stopped. The download carries on from here next time.")); }
        catch (Exception error) { job.Fail(error.Message); }
        finally
        {
            _hdrJob = null;
            _hdrCancel = null;
            Changed?.Invoke();
        }
    }

    /// <summary>HDR removed (tools\hdr.py remove: its mods, its stage plugins, its workspace), then an apply.</summary>
    public async Task UninstallHdrAsync()
    {
        if (Project is not { } p || HdrBusy || Busy) return;
        if (NotNow() is { Length: > 0 } busy) { await Tell("Not now", UiText.T(busy)); return; }
        if (!await Dialogs.Instance.ConfirmAsync("Remove HDR?",
                UiText.T("HDR's mods, its stage plugins and its workspace are removed; your other mods stay. It can be installed again from here."),
                "Remove", danger: true)) return;
        var job = _hdrJob = Jobs.Instance.Start(UiText.T("Removing HDR"));
        Changed?.Invoke();
        try
        {
            var (exit, last) = await Tools.RunAsync(p, Tools.Python(p, "hdr.py", "remove"), "hdr.log");
            if (exit != 0)
                throw new InvalidOperationException(last.LastOrDefault(l => l.StartsWith("error: ")) ?? Tools.Tail(last));
            await OsMods(p, "apply");
            job.Finish(UiText.T("HDR was removed."));
        }
        catch (Exception error) { job.Fail(error.Message); }
        finally
        {
            _hdrJob = null;
            Changed?.Invoke();
        }
    }

    public static string Size(long bytes) => bytes <= 0 ? "" : bytes >= 1L << 30
        ? (bytes / (double)(1L << 30)).ToString("0.0") + " GB"
        : (bytes / (double)(1L << 20)).ToString("0") + " MB";

    // ---------------------------------------------------------------- tools\os_mods.py

    Task OsMods(Project p, params string[] args) => OsMods(p, args, null);

    /// <summary>tools\os_mods.py with its arguments; its RESULT line must say ok, else its error is thrown.</summary>
    async Task OsMods(Project p, string[] args, Action<string>? line, CancellationToken cancel = default)
    {
        var (exit, last) = await Tools.RunAsync(p, Tools.Python(p, "os_mods.py", args), "os_mods.log", line, cancel);
        cancel.ThrowIfCancellationRequested();
        string result = last.LastOrDefault(l => l.StartsWith("RESULT ")) ?? "";
        if (result.Length > 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(result["RESULT ".Length..]);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (exit == 0 && root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True) return;
                    if (root.TryGetProperty("error", out var error) && error.GetString() is { Length: > 0 } why)
                        throw new InvalidOperationException(why);
                }
            }
            catch (JsonException) { }
        }
        throw new InvalidOperationException(string.Format(UiText.T("The mod manager did not finish ({0}, exit {1})."), args[0], exit)
                                            + (last.Count > 0 ? "\n" + Tools.Tail(last, 6) : ""));
    }

    static Task Tell(string title, string message) => Dialogs.Instance.TellAsync(title, UiText.T(message));
}
