using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSmash.Core;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>
/// Settings > Manage install > Update: whether the newest OpenSmash release (on this install's channel) is the one these
/// sources are, and the update of the game: the sources to the release (tools\install_opensmash.ps1 -UpdateOnly, or
/// install.sh --update-only), the Python packages, then the game rebuilt (-BuildAfterUpdate), as the Windows launcher's
/// Update does. Unlike it, this launcher replaces no launcher program (OPENSMASH_LAUNCHER_REBUILDS=1 keeps OpenSmash.exe
/// as it is): the current launcher updates itself at its next start.
///
/// A git checkout is never changed (Updater.DevCopy): it is updated with git.
/// </summary>
internal sealed partial class UpdateViewModel(string root, ShaderService? shaders) : PanelViewModel
{
    Release? _release;
    DateTime _checkedAt = DateTime.MinValue;

    public override string Title => UiText.T("Update");
    public string CheckText => UiText.T("Check for update");
    public string UpdateText => UiText.T("Update");
    public string NoteText => UiText.T("Your game files, settings, mods and saves are kept. The game is rebuilt after the update (a few minutes, or longer when the release says so). Play waits for it.");

    [ObservableProperty] private string _heading = "";
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private string _versions = "";
    [ObservableProperty] private bool _available;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _isBad;

    public bool IsDevCopy => Updater.DevCopy(root);
    public bool CanCheck => !Busy && !IsDevCopy;
    public bool CanUpdate => !Busy && Available;
    partial void OnBusyChanged(bool value) { OnPropertyChanged(nameof(CanCheck)); OnPropertyChanged(nameof(CanUpdate)); }
    partial void OnAvailableChanged(bool value) { OnPropertyChanged(nameof(CanUpdate)); AvailabilityChanged?.Invoke(); }

    /// <summary>A newer release was found, or the update was done (the dots on Settings and on Update follow).</summary>
    public event Action? AvailabilityChanged;

    /// <summary>The launcher's start: one look at GitHub, as the Windows launcher looks at its start (a git checkout: none).</summary>
    public Task CheckAtStartAsync() => CanCheck ? Check() : Task.CompletedTask;

    public override void OnShown()
    {
        Versions = VersionLine();
        if (Heading.Length == 0) Idle();
        // (at most one look at GitHub every ten minutes by itself; Check for update looks at once)
        if (!Busy && !Updater.DevCopy(root) && DateTime.UtcNow - _checkedAt > TimeSpan.FromMinutes(10)) _ = Check();
    }

    void Idle()
    {
        if (Updater.DevCopy(root))
        {
            Heading = UiText.T("A git checkout");
            Message = UiText.T("This folder is a git checkout: the launcher does not update it. Update it with git (git pull), then rebuild the game.");
            return;
        }
        Heading = UiText.T("Not checked yet");
        Message = UiText.T("Check GitHub for a newer version of OpenSmash.");
    }

    // "RECOMP 0.6.1 · GAME 13.0.5" and this copy's commit; the launcher part is the release launcher's, not this one's
    string VersionLine()
    {
        var parts = new List<string>();
        string source = VersionInfo.Source(root), game = VersionInfo.Game(root);
        if (source.Length > 0) parts.Add("RECOMP " + source);
        if (game.Length > 0) parts.Add("GAME " + game);
        string commit = LocalCommit();
        if (commit.Length >= 7) parts.Add(UiText.T("THIS COPY").ToUpperInvariant() + " " + commit[..7]);
        if (_release?.Commit is { Length: >= 7 } latest) parts.Add("GITHUB " + latest[..7]);
        return string.Join("   ·   ", parts);
    }

    string LocalCommit()
    {
        if (Updater.InstalledCommit(root) is { } installed) return installed;
        if (!Directory.Exists(Path.Combine(root, ".git"))) return "";
        try
        {
            using var git = Process.Start(new ProcessStartInfo("git", "rev-parse HEAD") { WorkingDirectory = root, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
            string text = git?.StandardOutput.ReadToEnd().Trim() ?? "";
            git?.WaitForExit(3000);
            return text.Length == 40 ? text : "";
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { return ""; }
    }

    /// <summary>The installed OpenSmash launcher's version (OpenSmash.exe): the release this copy is at, for "never back to
    /// an older version" (Updater.NewerThanRelease). This launcher's own version says nothing about the install.</summary>
    SemVer InstalledVersion()
    {
        try
        {
            string exe = Path.Combine(root, "OpenSmash.exe");
            if (File.Exists(exe) && SemVer.TryParse(FileVersionInfo.GetVersionInfo(exe).ProductVersion?.Split('+')[0], out var v)) return v;
        }
        catch (Exception error) when (error is IOException or ArgumentException) { }
        return new SemVer();
    }

    [RelayCommand]
    async Task Check()
    {
        if (Busy || Updater.DevCopy(root)) return;
        Busy = true;
        IsBad = false;
        Heading = UiText.T("Checking GitHub…");
        Message = "";
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            _release = await Releases.LatestAsync(Updater.Channel(root), timeout.Token);
            _checkedAt = DateTime.UtcNow;
            if (_release == null)
            {
                Available = false;
                Heading = UiText.T("Could not check");
                Message = Releases.LastCheckError is { Length: > 0 } why ? why : UiText.T("No OpenSmash release on this channel yet: nothing to update.");
                IsBad = Releases.LastCheckError is { Length: > 0 };
            }
            else
            {
                var current = InstalledVersion();
                Available = Updater.GameOutdated(_release, root, current);
                Heading = Available ? string.Format(UiText.T("OpenSmash {0} is available"), _release.Version) : UiText.T("Up to date");
                Message = Available
                    ? File.Exists(Updater.PendingMarker(root)) ? UiText.T("The game's rebuild after the last update did not finish: Update finishes it.") : UiText.T("A newer version of OpenSmash is on GitHub.")
                    : Updater.NewerThanRelease(_release, root, current) ? string.Format(UiText.T("You have a newer build than the latest release (OpenSmash {0})."), _release.Version)
                    : string.Format(UiText.T("OpenSmash {0} is up to date."), _release.Version);
            }
            Updater.Log(root, "launcher2: update check: " + (_release == null ? "no release" : _release.Tag + " " + (Available ? "available" : "up to date")));
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException or System.Text.Json.JsonException)
        {
            Heading = UiText.T("Could not check");
            Message = error.Message;
            IsBad = true;
        }
        finally
        {
            Busy = false;
            Versions = VersionLine();
        }
    }

    [RelayCommand]
    async Task Update()
    {
        if (Busy || _release == null || Tools.Project(root) is not { } p) return;
        if (Tools.GameRunning(root)) { Heading = UiText.T("Close the game first"); Message = UiText.T("The game cannot be updated while it runs."); IsBad = true; return; }
        if (!await Dialogs.Instance.ConfirmAsync(string.Format(UiText.T("Update to OpenSmash {0}?"), _release.Version), NoteText, "Update")) return;
        shaders?.Stop();   // (its compile holds the game's program: the rebuild could not replace it)
        Busy = true;
        IsBad = false;
        Heading = UiText.T("Updating OpenSmash…");
        Message = UiText.T("See the card at the bottom right.");
        var job = Jobs.Instance.Start(string.Format(UiText.T("Updating OpenSmash to {0}"), _release.Version));
        string stage = "sources";
        var environment = new Dictionary<string, string>
        {
            ["OPENSMASH_UPDATE_COMMIT"] = _release.Commit,
            ["OPENSMASH_RELEASE_TAG"] = _release.Tag,
            ["OPENSMASH_LAUNCHER_REBUILDS"] = "1",   // (the setup leaves OpenSmash.exe as it is: no launcher program is swapped)
            ["PYTHONIOENCODING"] = ":replace",
        };
        try
        {
            string before = Updater.InstalledCommit(root) ?? "";
            job.Report(UiText.T("Getting the new sources"));
            await Step(p, Setup(p, "-UpdateOnly", "--update-only"), "source_update.log", environment, job);

            stage = "python packages";
            job.Report(UiText.T("Updating the Python packages"));
            await Step(p, p.Platform == DesktopPlatform.Windows ? Setup(p, "-PythonOnly", "") : Commands.PythonSetup(p), "python_setup.log", environment, job);

            string after = Updater.InstalledCommit(root) ?? "";
            if (!before.Equals(after, StringComparison.OrdinalIgnoreCase) || File.Exists(Updater.PendingMarker(root)))
            {
                stage = "rebuild";
                Directory.CreateDirectory(Path.GetDirectoryName(Updater.PendingMarker(root))!);
                File.WriteAllText(Updater.PendingMarker(root), after + "\n");   // (until the rebuild ends well: the next Play finishes it)
                job.Report(UiText.T("Rebuilding the game"), 0);
                await Step(p, Setup(p, "-BuildAfterUpdate", "--no-update"), "update_game_build.log", environment, job, rebuild: true);
                File.Delete(Updater.PendingMarker(root));
            }
            Updater.Log(root, "launcher2: updated to " + _release.Tag);
            job.Finish(UiText.T("OpenSmash is updated."));
            Heading = UiText.T("Up to date");
            Message = UiText.T("OpenSmash is updated: your game files, settings and saves were kept. The current launcher updates itself at its next start.");
            Available = false;
        }
        catch (Exception error)
        {
            Updater.Log(root, "launcher2: update stopped in " + stage + ": " + error.Message);
            job.Fail(UiText.T("The update did not finish. Completed work is kept."));
            Heading = UiText.T("The update did not finish");
            string report = SetupReports.Failed(stage == "rebuild" ? "rebuild" : "update", "launcher2 update to " + _release.Tag + ", " + stage, error.Message, ex: error);
            Message = error.Message + "\n\n" + UiText.T("Completed work is kept: Update goes on from there. Logs: build\\logs\\source_update.log, update_game_build.log, install.log.")
                      + (report.Length > 0 ? "\n\n" + UiText.T(report) : "");
            IsBad = true;
        }
        finally
        {
            Busy = false;
            Versions = VersionLine();
        }
    }

    // The setup in one of its modes: Windows install_opensmash.ps1 -<mode>, else tools/<os>/install.sh with the same step.
    static Command Setup(Project p, string windowsMode, string unixMode)
    {
        if (p.Platform == DesktopPlatform.Windows)
            return new Command("powershell.exe", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", p.Installer, windowsMode], p.Root);
        var args = new List<string> { p.PathIn("tools", p.Platform == DesktopPlatform.MacOS ? "mac" : "linux", "install.sh"), "--yes" };
        if (unixMode.Length > 0) args.Add(unixMode);
        if (unixMode == "--no-update" && p.Platform == DesktopPlatform.MacOS) args.Add("--no-wizard");
        return new Command("/bin/bash", args, p.Root);
    }

    static async Task Step(Project p, Command command, string log, Dictionary<string, string> environment, Job job, bool rebuild = false)
    {
        var all = new Dictionary<string, string>(environment);
        foreach (var (k, v) in Commands.GuiEnvironment(p)) all[k] = v;
        string? needs = null;
        var (exit, last) = await Task.Run(() => Tools.RunAsync(p, command, log, line =>
        {
            var need = System.Text.RegularExpressions.Regex.Match(line, @"^\s*__OPENSMASH_NEED_FOLDER__ (game|keys)$");
            if (need.Success) needs = need.Groups[1].Value;
            if (rebuild) GameFilesViewModel.Progress(job, line);
        }, environment: all));
        if (needs != null)
            throw new InvalidOperationException(string.Format(UiText.T("The rebuild needs your {0} folder again: choose it in Settings > Game files, then Rebuild the game."),
                UiText.T(needs == "game" ? "game files" : "keys")));
        if (exit != 0) throw new InvalidOperationException(string.Format(UiText.T("A step stopped (exit {0})."), exit) + "\n" + Tools.Tail(last));
    }
}
