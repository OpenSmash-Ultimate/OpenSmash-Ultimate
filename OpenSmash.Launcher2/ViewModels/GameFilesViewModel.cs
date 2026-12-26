using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSmash.Core;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>One of the folders the game is built from (game files, keys, firmware), with its Change button.</summary>
internal sealed partial class GameFolderViewModel(GameFilesViewModel owner, string key, string label, string help) : ObservableObject
{
    public string Key { get; } = key;
    public string Label { get; } = UiText.T(label);
    public string Help { get; } = UiText.T(help);
    public string ChangeText => UiText.T("Change…");
    [ObservableProperty] private string _path = "";
    [ObservableProperty] private string _state = "";
    [ObservableProperty] private bool _isBad;
    public string Shown => Path.Length > 0 ? Path : UiText.T("Not chosen");
    partial void OnPathChanged(string value) => OnPropertyChanged(nameof(Shown));

    [RelayCommand] Task Change() => owner.ChangeFolder(this);
}

/// <summary>
/// Settings > Manage install > Game files, what the game is built from, after the install:
/// - DLC: the add-on content the game turns on (dump\modules\aoc.cfg), and adding more from the player's own dump without
///   setting the game up again (tools\nca.py aoc-cfg --merge, as the Windows launcher's DLC tab; nothing is copied).
/// - The folders (dump\build_folders.txt: game files, keys, firmware), Check files (tools\gamefiles.py --json) and Rebuild
///   (the setup again with those folders, as OpenSmash.Avalonia's "Add DLC or change game files" setup screen; the build
///   reads the game folder's DLC again and keeps the list's).
/// </summary>
internal sealed partial class GameFilesViewModel : PanelViewModel
{
    readonly string _root;
    DateTime _aocStamp = DateTime.MinValue;

    public override string Title => UiText.T("Game files");
    public string DlcHeading => UiText.T("DLC");
    public string FoldersHeading => UiText.T("Folders the game is built from");
    public string AddFilesText => UiText.T("Add DLC files…");
    public string AddFolderText => UiText.T("Add a folder…");
    public string CheckText => UiText.T("Check files");
    public string RebuildText => UiText.T("Rebuild the game");
    public string RebuildHelp => UiText.T("Sets the game up again from these folders: new game files, a new update, DLC put in the game folder. Your settings, mods and saves stay. Takes as long as the first build.");

    public IReadOnlyList<GameFolderViewModel> Folders { get; }

    [ObservableProperty] private string _dlcCount = "";
    [ObservableProperty] private string _dlcText = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _statusBad;
    [ObservableProperty] private bool _busy;

    bool Installed => Directory.Exists(System.IO.Path.Combine(_root, "dump", "modules"));
    public bool CanAddDlc => !Busy && Installed && Tools.Project(_root) != null;
    public bool CanCheck => !Busy && Tools.Project(_root) != null && FoldersReady();
    public bool CanRebuild => CanCheck;

    public GameFilesViewModel(string root)
    {
        _root = root;
        Folders =
        [
            new(this, "game", "Game files", "The game, its 13.0.5 update and DLC. A yuzu or Ryujinx folder works too."),
            new(this, "keys", "Keys", "The folder with prod.keys and title.keys."),
            new(this, "firmware", "Firmware", "Optional: open-source fonts are used without it."),
        ];
    }

    partial void OnBusyChanged(bool value) => Enable();

    void Enable()
    {
        OnPropertyChanged(nameof(CanAddDlc));
        OnPropertyChanged(nameof(CanCheck));
        OnPropertyChanged(nameof(CanRebuild));
    }

    public override void OnShown() => Load(true);
    public override void OnWindowActivated() => Load(false);

    void Load(bool folders)
    {
        ReadDlc();
        if (folders && !Busy) ReadFolders();
        Enable();
    }

    // ---------------------------------------------------------------- DLC

    void ReadDlc()
    {
        string file = DlcList.File(_root);
        DateTime stamp = File.Exists(file) ? File.GetLastWriteTimeUtc(file) : DateTime.MinValue;
        if (stamp == _aocStamp && DlcCount.Length > 0) return;
        _aocStamp = stamp;
        var list = DlcList.Read(file);
        DlcCount = list.Count switch
        {
            0 => UiText.T("No DLC on"),
            1 => UiText.T("1 DLC package on"),
            _ => string.Format(UiText.T("{0} DLC packages on"), list.Count),
        };
        DlcText = !Installed ? UiText.T("Install the game first: DLC is added to an installed game.")
            : list.Count == 0
                ? UiText.T("Add the DLC you dumped from your Switch (.nsp, .nsz or .xci files, or an installed-content folder). Nothing is copied; the fighters, stages and music are already in the 13.0.5 update.")
                : string.Format(UiText.T("Turned on: DLC {0}."), DlcList.Ranges(list.Select(e => e.Index))) + " " + UiText.T("To add more, pick your other DLC files. The ones already on stay on.");
    }

    [RelayCommand]
    async Task AddDlcFiles()
    {
        var files = await Pickers.FilesAsync("Your DLC files", "DLC files", DlcList.Extensions.Select(e => "*" + e).ToArray());
        if (files.Count > 0) await AddDlc(files, System.IO.Path.GetDirectoryName(files[0]));
    }

    [RelayCommand]
    async Task AddDlcFolder()
    {
        string? folder = await Pickers.FolderAsync("The folder with your DLC files (.nsp, .xci, .nsz) or an emulator's installed content (registered)");
        if (folder != null) await AddDlc([folder], folder);
    }

    async Task AddDlc(IReadOnlyList<string> picked, string? near)
    {
        if (Tools.Project(_root) is not { } p || Busy) return;
        if (!Installed) { SetStatus(UiText.T("Install the game first: DLC is added to an installed game."), true); return; }
        // the keys: the install's, else beside what was picked, else asked for
        string? keys = DlcList.SavedKeys(_root) ?? (DlcList.HasKeys(near) ? near : null);
        if (keys == null)
        {
            keys = await Pickers.FolderAsync("The folder with your prod.keys (and title.keys), as at the install");
            if (keys == null) return;
            if (!DlcList.HasKeys(keys)) { SetStatus(string.Format(UiText.T("There is no prod.keys in {0}."), keys), true); return; }
        }
        Busy = true;
        SetStatus(UiText.T("Reading the DLC…"), false);
        var output = new StringBuilder();
        try
        {
            var command = Tools.Python(p, "nca.py", ["aoc-cfg", .. picked, "--keys", keys, "--out", DlcList.File(_root), "--app", DlcList.App, "--merge"]);
            var (exit, last) = await Task.Run(() => Tools.RunAsync(p, command, "dlc_add.log", line => { lock (output) output.AppendLine(line); }));
            var result = DlcList.Result(output.ToString());
            if (exit != 0 || result == null) SetStatus(UiText.T("Could not read the DLC:") + "\n" + Tools.Tail(last), true);
            else if (result.Value.Found == 0) SetStatus(UiText.T("These files hold no DLC of Super Smash Bros. Ultimate. Nothing was changed."), false);
            else
            {
                try { File.Delete(System.IO.Path.Combine(_root, "dump", "modules", "aoc.none")); } catch (IOException) { }
                SetStatus(result.Value.New == 0
                    ? string.Format(UiText.T("Found {0} DLC packages: all of them were already on."), result.Value.Found)
                    : string.Format(UiText.T("Turned on {0} more DLC packages ({1} found). Start the game again if it is open."), result.Value.New, result.Value.Found), false);
            }
        }
        catch (Exception error) { SetStatus(UiText.T("Could not read the DLC:") + "\n" + error.Message, true); }
        finally { Busy = false; _aocStamp = DateTime.MinValue; ReadDlc(); }
    }

    // ---------------------------------------------------------------- the folders

    string FoldersFile => System.IO.Path.Combine(_root, "dump", "build_folders.txt");

    void ReadFolders()
    {
        var saved = new Dictionary<string, string>();
        try
        {
            if (File.Exists(FoldersFile))
                foreach (string line in File.ReadAllLines(FoldersFile))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0) saved[line[..eq].Trim()] = Environment.ExpandEnvironmentVariables(line[(eq + 1)..].Trim());
                }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        foreach (var folder in Folders) folder.Path = saved.GetValueOrDefault(folder.Key, "");
        Validate();
    }

    void Validate()
    {
        foreach (var folder in Folders)
        {
            bool exists = folder.Path.Length > 0 && Directory.Exists(folder.Path);
            (folder.State, folder.IsBad) = folder.Key switch
            {
                "game" => exists ? ("", false) : (UiText.T(folder.Path.Length == 0 ? "Choose the folder with your own dumped game." : "Folder not found."), true),
                "keys" => DlcList.HasKeys(folder.Path) ? (UiText.T("prod.keys found."), false) : (UiText.T("prod.keys was not found in this folder."), true),
                _ => folder.Path.Length == 0 ? ("", false) : exists ? ("", false) : (UiText.T("Folder not found."), true),
            };
        }
        Enable();
    }

    bool FoldersReady() => Folders.All(f => !f.IsBad);

    internal async Task ChangeFolder(GameFolderViewModel folder)
    {
        string? picked = await Pickers.FolderAsync(folder.Label, folder.Path);
        if (picked == null) return;
        folder.Path = picked;
        Validate();
        SetStatus(UiText.T("Check files, then Rebuild the game to use it."), false);
    }

    [RelayCommand]
    async Task Check()
    {
        if (Tools.Project(_root) is not { } p || Busy || !FoldersReady()) return;
        Busy = true;
        SetStatus(UiText.T("Checking the game files…"), false);
        var output = new StringBuilder();
        try
        {
            string game = Folders[0].Path, keys = Folders[1].Path;
            await Task.Run(() => Tools.RunAsync(p, Tools.Python(p, "gamefiles.py", game, "--keys", keys, "--json"), "gamefiles.log",
                line => { lock (output) output.AppendLine(line); }));
            using var doc = FirstJson(output.ToString());
            var json = doc.RootElement;
            var lines = json.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.Array
                ? summary.EnumerateArray().Select(l => l.GetString() ?? "").ToList() : [];
            string? problem = json.TryGetProperty("problem", out var pr) && pr.ValueKind == JsonValueKind.String ? pr.GetString() : null;
            bool ok = problem == null && json.TryGetProperty("program", out var prog) && prog.ValueKind == JsonValueKind.Object;
            int dlc = json.TryGetProperty("contents", out var contents) && contents.ValueKind == JsonValueKind.Array
                ? contents.EnumerateArray().Where(c => Str(c, "kind") == "dlc" && Str(c, "app").Equals(DlcList.App, StringComparison.OrdinalIgnoreCase))
                    .Select(c => Str(c, "title_id")).Distinct().Count() : 0;
            if (dlc > 0) lines.Add(string.Format(UiText.T("{0} DLC packages in this folder."), dlc));
            SetStatus((ok ? UiText.T("Files ready.") : UiText.T("Check your game files:") + " " + problem) + "\n" + string.Join("\n", lines), !ok);
        }
        catch (JsonException) { SetStatus(UiText.T("The check did not finish: see build\\logs\\gamefiles.log."), true); }
        catch (Exception error) { SetStatus(error.Message, true); }
        finally { Busy = false; }
    }

    // (the tool's JSON, with any line it wrote to stderr before or after it left out)
    static JsonDocument FirstJson(string text)
    {
        int at = text.IndexOf('{');
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(at >= 0 ? text[at..] : text), new JsonReaderOptions { AllowTrailingCommas = true });
        return JsonDocument.ParseValue(ref reader);
    }

    static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    [RelayCommand]
    async Task Rebuild()
    {
        if (Tools.Project(_root) is not { } p || Busy || !FoldersReady()) return;
        if (Tools.GameRunning(_root)) { SetStatus(UiText.T("Close the game first."), true); return; }
        if (!await Dialogs.Instance.ConfirmAsync("Rebuild the game?", RebuildHelp, "Rebuild")) return;
        string name = "";
        try { name = File.ReadAllText(ProjectFolder.ConfigFile(_root, "online_name.txt")).Trim(); } catch (IOException) { }
        string game = Folders[0].Path, keys = Folders[1].Path, firmware = Folders[2].Path;
        Command command;
        if (p.Platform == DesktopPlatform.Windows)
        {
            var args = new List<string> { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", p.Installer, "-NoWizard", "-Game", game, "-Keys", keys, "-NoUpdate" };
            if (name.Length > 0) args.AddRange(["-OnlineName", name]);
            if (firmware.Length == 0) args.Add("-NoFirmware"); else args.AddRange(["-Firmware", firmware]);
            command = new Command("powershell.exe", args, p.Root);
        }
        else
        {
            var args = new List<string> { p.PathIn("tools", p.Platform == DesktopPlatform.MacOS ? "mac" : "linux", "install.sh"), "--yes", "--game", game, "--keys", keys, "--no-update" };
            if (name.Length > 0) args.AddRange(["--online-name", name]);
            if (p.Platform == DesktopPlatform.MacOS) args.Add("--no-wizard");
            if (firmware.Length == 0) args.Add("--no-firmware"); else args.AddRange(["--firmware", firmware]);
            command = new Command("/bin/bash", args, p.Root);
        }
        Busy = true;
        using var cancel = new CancellationTokenSource();
        var job = Jobs.Instance.Start(UiText.T("Rebuilding the game"), cancel: cancel.Cancel);
        job.Report(UiText.T("Starting the setup"));
        SetStatus(UiText.T("Rebuilding: see the card at the bottom right. The log is build\\logs\\installer_window.log."), false);
        try
        {
            var (exit, last) = await Task.Run(() => Tools.RunAsync(p, command, "installer_window.log", line => Progress(job, line), cancel.Token,
                Commands.GuiEnvironment(p)));
            if (exit == 0) { job.Finish(UiText.T("The game is rebuilt.")); SetStatus(UiText.T("The game is rebuilt."), false); }
            else
            {
                job.Fail(UiText.T("The rebuild stopped. Completed work is kept."));
                string output = string.Join("\n", last);
                string report = SetupReports.Failed("build", "launcher2 Game files > Rebuild", "exit " + exit + ": " + SetupReports.ErrorLine(output), exit, output);
                SetStatus(UiText.T("The rebuild stopped. Completed work is kept.") + "\n" + Tools.Tail(last) + (report.Length > 0 ? "\n" + UiText.T(report) : ""), true);
            }
        }
        catch (OperationCanceledException) { job.Finish(UiText.T("Stopped. Completed work is kept.")); SetStatus("", false); }
        catch (Exception error) { job.Fail(error.Message); SetStatus(error.Message, true); }
        finally { Busy = false; Load(true); }
    }

    // The setup's progress lines: "LOG percent 42", "[7/9] ... 42%".
    internal static void Progress(Job job, string line)
    {
        var percent = System.Text.RegularExpressions.Regex.Match(line, @"(?:LOG percent\s+|\]\s*|\s—\s)(\d{1,3})\s*%?");
        string text = line.Trim();
        if (text.StartsWith("LOG ", StringComparison.Ordinal)) text = "";
        if (percent.Success && double.TryParse(percent.Groups[1].Value, out double pc) && pc <= 100) job.Report(text.Length > 0 ? Trim(text) : job.Detail, pc);
        else if (text.Length > 0 && !text.StartsWith("__OPENSMASH", StringComparison.Ordinal)) job.Report(Trim(text), job.IsIndeterminate ? null : job.Percent);
    }

    static string Trim(string text) => text.Length > 110 ? text[..107] + "…" : text;

    void SetStatus(string text, bool bad)
    {
        Status = text;
        StatusBad = bad;
    }
}
