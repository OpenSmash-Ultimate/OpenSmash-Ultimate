using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSmash.Core.Arena;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>
/// Settings > Manage install > SSBU Arena: the install of SSBU Arena itself, as the Windows launcher's Arena card has it
/// (LauncherForm.Arena.cs): install (built from this OpenSmash's files, in the background), update, cancel (it goes on
/// where it stopped next time), remove (what goes is listed first, the saves kept unless asked), and SSBU Arena's own
/// settings window. All of it through the hand-off ArenaLink already holds (OpenSmash.Core ArenaHandoff); its settings
/// rows are on the everyday tabs, tagged SSBU Arena.
/// </summary>
internal sealed partial class ArenaViewModel : PanelViewModel
{
    readonly ArenaLink _link;
    readonly ArenaHandoff _handoff;
    DateTime _lookedAt = DateTime.MinValue;
    ArenaState _state;

    public override string Title => "SSBU Arena";

    [ObservableProperty] private string _heading = "";
    [ObservableProperty] private string _line = "";
    [ObservableProperty] private string _more = "";
    [ObservableProperty] private string _versionText = "";
    [ObservableProperty] private string _installDir = "";
    [ObservableProperty] private string _note = "";
    [ObservableProperty] private string _details = "";
    [ObservableProperty] private bool _isWorking;
    [ObservableProperty] private bool _isIndeterminate;
    [ObservableProperty] private double _percent;
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private bool _isError;

    [ObservableProperty] private string _mainText = "";
    [ObservableProperty] private bool _hasMain;
    [ObservableProperty] private bool _canCancel;
    [ObservableProperty] private bool _canRemove;
    [ObservableProperty] private bool _canOpenSettings;
    [ObservableProperty] private bool _canChooseFolder;
    [ObservableProperty] private bool _hasDetails;
    [ObservableProperty] private bool _showDetails;

    public string CancelText => UiText.T("Cancel");
    public string RemoveText => UiText.T("Remove SSBU Arena…");
    public string OpenSettingsText => UiText.T("Open SSBU Arena's settings");
    public string ChooseFolderText => UiText.T("Choose a folder…");
    public string DetailsText => UiText.T("Details");
    public string AboutText => UiText.T("SSBU Arena is the ranked 1v1 game, built from your OpenSmash files. Its settings are on the everyday tabs here: one setting for both games, and the few only ranked has tagged Ranked.");

    public ArenaViewModel(ArenaLink link)
    {
        _link = link;
        _handoff = link.Handoff!;
        _state = _handoff.State;
        _handoff.StateChanged += (_, s) => Dispatcher.UIThread.Post(() => Show(s));
        Show(_state);
    }

    public override void OnShown()
    {
        // (at most one look every half minute, never during a setup: --os-status and the release on GitHub, once an hour)
        if (_handoff.Busy || DateTime.UtcNow - _lookedAt < TimeSpan.FromSeconds(30)) return;
        _lookedAt = DateTime.UtcNow;
        _ = Run(() => _handoff.RefreshAsync());
    }

    async Task Run(Func<Task<ArenaState>> work, bool reloadRows = false)
    {
        try
        {
            var end = await work();
            Show(end);
            if (reloadRows) await _link.LoadAsync();   // (installed, updated or removed: its rows on the tabs follow)
        }
        catch (Exception error)
        {
            AppLog.Write("arena: " + error);
            Note = error.Message;
            IsError = true;
        }
    }

    void Show(ArenaState s)
    {
        _state = s;
        (Heading, Line, More) = Texts(s);
        IsError = s.Kind == ArenaStateKind.Error;
        VersionText = s.Version == null ? "" : s.Kind == ArenaStateKind.UpdateAvailable && s.LatestVersion != null ? $"v{s.Version}  →  v{s.LatestVersion}" : $"v{s.Version}";
        InstallDir = s.InstallDir ?? "";
        IsWorking = s.Kind == ArenaStateKind.Installing;
        if (IsWorking && s.Progress is { } p)
        {
            IsIndeterminate = p.Indeterminate;
            Percent = p.Percent;
            string eta = p.EtaSeconds is double e ? "  ·  " + (e < 90 ? UiText.T("less than 2 min left") : string.Format(UiText.T("about {0} min left"), Math.Round(e / 60))) : "";
            ProgressText = UiText.T(PhaseText(p.Phase)) + (p.Indeterminate ? "" : $"  {p.Percent:0} %") + eta + (p.Detail is { Length: > 0 } d ? "\n" + d : "");
        }
        if (!IsWorking && ResultNote(s.Operation, s.Result) is { Length: > 0 } note && !s.Cancelled) Note = UiText.T(note);
        if (s.Kind == ArenaStateKind.NotInstalled && s.HintDrive != null && s.HintFreeGb is double free)
            More = (More.Length > 0 ? More + "\n" : "") + string.Format(UiText.T("Needs {0} GB free on {1} ({2} GB free)."), ArenaState.NeedGbNew, s.HintDrive, Math.Round(free));

        (MainText, HasMain) = s.Kind switch
        {
            ArenaStateKind.NotInstalled => (UiText.T("Install"), true),
            ArenaStateKind.Incomplete => (UiText.T("Resume install"), true),
            ArenaStateKind.UpdateAvailable => (UiText.T("Update"), true),
            ArenaStateKind.Error when s.Offer is ArenaOffer.Retry or ArenaOffer.RetryLater or ArenaOffer.CloseArena or ArenaOffer.CloseGame
                or ArenaOffer.FinishOpenSmashSetup or ArenaOffer.RepairOpenSmashFiles or ArenaOffer.FreeSpace or ArenaOffer.Install
                && s.Operation is "install" or "update" or "uninstall" or null => (UiText.T("Retry"), true),
            ArenaStateKind.Ready => (UiText.T("Check for update"), true),
            _ => ("", false),
        };
        CanCancel = IsWorking && s.Operation is "install" or "update";
        CanRemove = s.Installed && !IsWorking;
        CanOpenSettings = s.Installed && !IsWorking && s.Kind != ArenaStateKind.Error;
        CanChooseFolder = s.Kind == ArenaStateKind.Error && s.Offer == ArenaOffer.OtherFolder;
        Details = s.Kind == ArenaStateKind.Error ? DetailLines(s) : "";
        HasDetails = Details.Length > 0;
    }

    [RelayCommand]
    async Task Main()
    {
        Note = "";
        var s = _state;
        switch (s.Kind)
        {
            case ArenaStateKind.NotInstalled or ArenaStateKind.Incomplete:
                await Run(() => _handoff.InstallAsync(), reloadRows: true); break;
            case ArenaStateKind.UpdateAvailable:
                if (Tools.GameRunning(_handoff.Root) || s.GameRunning) { Note = UiText.T("Close SSBU Arena's game first."); IsError = true; return; }
                await Run(() => _handoff.UpdateAsync(), reloadRows: true); break;
            case ArenaStateKind.Ready:
                _lookedAt = DateTime.UtcNow;
                await Run(() => _handoff.RefreshAsync(checkRelease: true, forceRelease: true));
                if (_state.Kind == ArenaStateKind.Ready) Note = UiText.T("SSBU Arena is up to date.");
                break;
            case ArenaStateKind.Error when s.Operation == "uninstall":
                await Remove(); break;
            case ArenaStateKind.Error when s.Operation == "update":
                await Run(() => _handoff.UpdateAsync(), reloadRows: true); break;
            case ArenaStateKind.Error:
                await Run(() => _handoff.InstallAsync(), reloadRows: true); break;
        }
    }

    [RelayCommand]
    async Task ChooseFolder()
    {
        string? dir = await Pickers.FolderAsync("Where SSBU Arena is installed (about 4 GB)");
        if (dir != null) await Run(() => _handoff.InstallAsync(dir), reloadRows: true);
    }

    [RelayCommand]
    void Cancel() => _handoff.Cancel();

    [RelayCommand]
    void ToggleDetails() => ShowDetails = !ShowDetails;

    [RelayCommand]
    async Task OpenSettings()
    {
        Note = "";
        var result = await _handoff.OpenPageAsync("settings");
        if (result.ErrorCode is int code)
        {
            Note = code == ArenaCodes.Busy ? UiText.T("Close SSBU Arena's window first.") : result.Message ?? "";
            IsError = true;
        }
        await _link.LoadAsync();   // (its window writes its settings as it closes)
    }

    /// <summary>What would go is listed first (a dry run), then asked: the saves and replays are kept unless the box is
    /// cleared (and that is asked once more). OpenSmash is never touched.</summary>
    [RelayCommand]
    async Task Remove()
    {
        Note = "";
        if (!_state.Has("uninstall")) { Note = UiText.T("Update SSBU Arena to remove it from here, or remove its folder."); IsError = true; return; }
        var dry = await _handoff.UninstallAsync(keepSaves: true, dryRun: true);
        Show(dry);
        if (dry.Result != "dry_run") return;
        var removed = dry.Removed ?? [];
        if (removed.Length == 0) { Note = UiText.T("SSBU Arena found nothing of its own to remove here."); return; }
        string message = UiText.T("These folders go:") + "\n" + List(removed)
            + (dry.Left is { Length: > 0 } left ? "\n\n" + UiText.T("Left as they are (not SSBU Arena's files):") + "\n" + List(left) : "")
            + "\n\n" + UiText.T("OpenSmash, its files and its saves stay as they are.");
        var (yes, keep) = await Dialogs.Instance.ConfirmWithCheckAsync("Remove SSBU Arena?", message, "Remove", "Keep my SSBU Arena saves and replays", true, danger: true);
        if (!yes) { Show(await _handoff.RefreshAsync(checkRelease: false)); return; }
        if (!keep && !await Dialogs.Instance.ConfirmAsync("Remove the saves too?",
                UiText.T("Your SSBU Arena saves and replays are removed too. This cannot be undone. Remove them?"), "Remove them", danger: true))
        { Show(await _handoff.RefreshAsync(checkRelease: false)); return; }
        await Run(() => _handoff.UninstallAsync(keepSaves: keep), reloadRows: true);
        if (_state.Result == "removed" && ((_state.Kept?.Length ?? 0) + (_state.Left?.Length ?? 0)) > 0)
            Note = UiText.T("SSBU Arena was removed. Some folders stay where they were:") + "\n" + List([.. _state.Kept ?? [], .. _state.Left ?? []]);
    }

    static string List(string[] items) =>
        string.Join("\n", items.Take(10).Select(i => "  " + i)) + (items.Length > 10 ? "\n  " + string.Format(UiText.T("... and {0} more"), items.Length - 10) : "");

    internal static string DetailLines(ArenaState s)
    {
        var lines = new List<string>();
        if (s.Message is { Length: > 0 } m) lines.Add(ArenaHandoff.WithFullLogPaths(m, s.InstallDir));
        if (s.ErrorCode is int code) lines.Add(string.Format(UiText.T("Code {0} ({1})"), code, s.ErrorName));
        if (s.ErrorStep is { Length: > 0 } step) lines.Add(UiText.T("Step: ") + step);
        if (s.Problems is { Length: > 0 } files) lines.Add(UiText.T("Files:") + "\n" + List(files));
        if (s.Version != null) lines.Add("SSBU Arena " + s.Version + (s.InstallDir != null ? " - " + s.InstallDir : ""));
        return string.Join("\n", lines);
    }

    // ---------------------------------------------------------------- the card's sentences (LauncherForm.Arena.cs)

    static (string Title, string Line, string More) Texts(ArenaState s)
    {
        string T(string text) => UiText.T(text);
        switch (s.Kind)
        {
            case ArenaStateKind.Checking: return (T("SSBU Arena"), T("Looking for SSBU Arena on this PC…"), "");
            case ArenaStateKind.NotSupported: return (T("SSBU Arena"), T("SSBU Arena runs on Windows only."), "");
            case ArenaStateKind.NotInstalled:
                return (T("Not installed"), T("Official 1v1 ranked. It runs on SSBU Arena, built from your OpenSmash files: about 4 GB, 20-40 minutes in the background."),
                    T("Same account as OpenSmash. You can keep playing while it installs."));
            case ArenaStateKind.Incomplete:
                return (T("Install not finished"), s.Cancelled ? T("The install was cancelled. It goes on where it stopped.") : T("The install of SSBU Arena did not finish. It goes on where it stopped."), "");
            case ArenaStateKind.Installing:
                return (s.Operation switch
                {
                    "update" => T("Updating SSBU Arena"),
                    "uninstall" => T("Removing SSBU Arena"),
                    { } op when op.StartsWith("action:") => T("SSBU Arena is working"),
                    _ => T("Installing SSBU Arena"),
                }, "", s.Operation is "install" or "update" ? T("You can keep playing OpenSmash meanwhile. Cancel: it goes on where it stopped next time.") : "");
            case ArenaStateKind.UpdateAvailable:
                return (s.UpdateRequired ? T("Update needed") : T("Update available"),
                    s.UpdateRequired ? T("This version can no longer play online. Update it to play ranked.") : T("A new version of SSBU Arena: a few minutes."), "");
            case ArenaStateKind.Ready or ArenaStateKind.Starting or ArenaStateKind.Playing:
                return (T("Installed"), s.Kind == ArenaStateKind.Playing ? T("SSBU Arena's game is running.") : T("Up to date. Ranked is on SSBU Arena's menu."), "");
            case ArenaStateKind.Error:
                string title = s.Operation switch
                {
                    "install" => T("Install stopped"),
                    "update" => T("Update stopped"),
                    "uninstall" => T("Not removed"),
                    { } op when op.StartsWith("action:") => T("Not done"),
                    _ => "SSBU Arena",
                };
                string line = s.ErrorName == "disk_space" && s.NeedGb is double need && s.Drive != null
                    ? string.Format(T("Not enough free space: SSBU Arena needs {0} GB free on {1}."), Math.Ceiling(need), s.Drive)
                    : T(ErrorText(s.ErrorName));
                return (title, line, "");
        }
        return ("SSBU Arena", "", "");
    }

    static string PhaseText(string? phase) => phase switch
    {
        "download" => "Downloading SSBU Arena",
        "tools" => "Getting the build tools",
        "check" => "Checking your OpenSmash files",
        "install" => "Installing",
        "build" => "Compiling the game",
        "finish" => "Finishing",
        "relink" => "Linking OpenSmash's game files",
        "shaders" => "Preparing the shaders",
        "uninstall" => "Removing SSBU Arena",
        _ => "Preparing",
    };

    internal static string ErrorText(string? name) => name switch
    {
        "bad_arguments" => "OpenSmash asked SSBU Arena something it does not know. Update OpenSmash.",
        "busy" => "SSBU Arena is open or busy. Close its window, then retry.",
        "game_running" => "SSBU Arena's game is running. Close it, then retry.",
        "opensmash_not_found" => "SSBU Arena did not find a finished OpenSmash install. Finish OpenSmash's setup first.",
        "game_files_invalid" => "Some of OpenSmash's game files are missing or changed. Verify them, then retry.",
        "opensmash_data_damaged" => "OpenSmash's game data is damaged, so SSBU Arena cannot use it. Verify OpenSmash's game files (or dump the game again), then retry.",
        "game_version_unsupported" => "SSBU Arena does not support this game version yet.",
        "disk_space" => "There is not enough free space on the disk.",
        "install_dir_invalid" => "SSBU Arena cannot be installed in that folder. Choose another one.",
        "download_failed" => "GitHub did not answer. Try again in a few minutes.",
        "tools_failed" => "The build tools could not be prepared. Retry: it goes on where it stopped.",
        "install_failed" => "The install stopped. Retry: it goes on where it stopped.",
        "build_failed" => "Compiling the game failed. Retry: it goes on where it stopped.",
        "not_installed" => "SSBU Arena is not installed.",
        "not_supported" => "SSBU Arena runs on Windows only (not under Wine, Proton or CrossOver).",
        "online_settings" => "Ranked's online settings need a look before it can play online.",
        "game_files" => "Some of Ranked's game files are missing or changed. Repair them, then play.",
        "codecs" => "Ranked's video codecs are missing. Install them, then play.",
        "arena_menu" => "Ranked's own menu did not load. Repair it, or play with the game's original menu.",
        "game_code" => "Ranked's game code is out of date or damaged. Rebuild it, then play.",
        "shared_data" => "Ranked lost its link to OpenSmash's game files. Link them again.",
        "no_pass" => "Ranked could not get an online pass from your account. Try again.",
        "launch_failed" => "Ranked's game did not start. Try again, or send the logs.",
        _ => "Something went wrong in SSBU Arena. Retry, or send the logs.",
    };

    static string ResultNote(string? operation, string? result) => (operation, result) switch
    {
        ("install", _) when result != null => "SSBU Arena is installed.",
        ("update", "up_to_date") => "SSBU Arena is up to date.",
        ("update", { }) => "SSBU Arena is updated.",
        ("uninstall", "dry_run") => "",
        ("uninstall", { }) => "SSBU Arena was removed.",
        _ => "",
    };
}
