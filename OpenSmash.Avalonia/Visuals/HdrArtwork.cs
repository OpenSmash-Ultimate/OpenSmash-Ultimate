// The Play page's HDR panel and its menu (HewDraw Remix, as the Windows launcher's; on Windows only so far, elsewhere the
// panel only says so: PlayArtwork.cs, NotHere): install, update, repair, play, a private
// room, uninstall. Its state is OpenSmash.Core/HdrInstall.cs's; MainWindow.Hdr.cs does the work.
using System.Drawing;
using System.Globalization;
using OpenSmash.Core;
using OpenSmash.Launcher;

namespace OpenSmash.Visuals;

public sealed partial class ClassicSurface
{
    internal bool HdrSupported = OperatingSystem.IsWindows();   // (tried on Windows only)
    internal bool HdrMenuOpen => _view == "play" && _playOpen == "hdr";
    HdrInstall? _hdrFiles;
    internal HdrInstall? HdrFiles => Project == null ? null : _hdrFiles?.Root == Project.Root ? _hdrFiles : _hdrFiles = new HdrInstall(Project.Root);

    // The job going on (MainWindow.Hdr.cs): its name, its percent (-1: unknown), and the state it started from.
    internal string HdrJob = "";
    internal int HdrPercent = -1;
    internal bool HdrStopping;
    HdrInfo? _hdrJobBase;
    /// <summary>why the last install or update failed; null: it didn't</summary>
    internal string? HdrError;
    /// <summary>this start is HDR's: its own mods alone, whatever the launch mode is</summary>
    internal bool HdrLaunch;

    internal HdrInfo HdrStatus()
    {
        if (HdrFiles is not { } files) return new(HdrPhase.NotInstalled, null, null, 0, 0, null);
        if (HdrJob != "") return new(HdrPhase.Installing, _hdrJobBase?.InstalledVersion, files.PinnedVersion, _hdrJobBase?.DownloadBytes ?? 0, HdrPercent, null);
        return files.Look(HdrError);
    }

    internal void HdrJobStart(string label, bool counted)
    {
        _hdrJobBase = HdrStatus();
        HdrJob = label; HdrPercent = counted ? 0 : -1; HdrStopping = false;
        OperationRunning = true;
        SetOperationLabel(label);
        if (counted) _loadProgress = 0;
    }

    internal void HdrJobPercent(int percent)
    {
        if (HdrJob == "" || percent <= HdrPercent) return;   // (never back: the build's steps each count from 0 again)
        HdrPercent = percent; _loadProgress = percent / 100f;
        InvalidateVisual();
    }

    internal void HdrJobEnd()
    {
        HdrJob = ""; HdrPercent = -1; HdrStopping = false;
        OperationRunning = false; _loadProgress = -1;
        HdrFiles?.Forget();
        InvalidateVisual();
    }

    bool ActivateHdr(string id)
    {
        if (!id.StartsWith("hdr:")) return false;
        if (!HdrSupported) return true;
        if (id == "hdr:cancel")
        {   // (StopQuestion.cs)
            if (HdrCanStop) AskStop(HdrJob != "Installing HDR", "HDR isn't ready yet. What it already downloaded is kept for next time.", () => HdrCanStop, () => ActionRequested?.Invoke(id));
        }
        else if (id is "hdr:about" or "hdr:details" || !Busy) ActionRequested?.Invoke(id);
        return true;
    }

    static string SizeText(long bytes) => bytes < 1L << 30 ? UiLocale.Format("{0} MB", (bytes / 1048576.0).ToString("N0", Numbers)) : UiLocale.Format("{0} GB", (bytes / 1073741824.0).ToString("N1", Numbers));
    static CultureInfo? _numbers; static string _numbersOf = "";
    static CultureInfo Numbers => _numbersOf == UiLocale.Language ? _numbers! : _numbers = UiLocale.Shown(CultureInfo.GetCultureInfo(_numbersOf = UiLocale.Language));   // (1.3 GB, 1,3 GB: as the language writes it, not as the PC does)

    /// <summary>what the player can do about a failed install, for the reasons that tools/hdr.py and Python give; "" for any other (Details has it as it was said)</summary>
    internal static string HdrAdvice(string error)
    {
        bool Says(params string[] words) => words.Any(w => error.Contains(w, StringComparison.OrdinalIgnoreCase));
        if (Says("disk space", "No space left", "WinError 112")) return "There is not enough free space on the disk.";
        if (OpenSmash.Core.PcDate.Wrong(error)) return OpenSmash.Core.PcDate.Advice;
        if (Says("GitHub said")) return "GitHub did not answer. Try again in a few minutes.";
        if (Says("didn't download", "urlopen", "getaddrinfo", "timed out", "ConnectionReset")) return "Check your internet connection, then try again.";
        if (Says("update OpenSmash", "not the layout OpenSmash knows")) return "Update OpenSmash, then try again.";
        if (Says("WinError 32", "WinError 5]", "PermissionError", "Permission denied")) return "A file is in use. Close the game, then try again.";
        return "";
    }
    internal static string HdrFailedTitle(bool update) => update ? "HDR did not update." : "HDR did not install.";
    static string VersionText(string? version) => string.IsNullOrEmpty(version) ? "" : "v" + version.TrimStart('v', 'V');

    // Which Quickplay HDR plays on: HDR's own lobby code, the player's, or none (tools/hdr_queue.py).
    static string HdrQueueText(string root)
    {
        var (kind, code, region) = HdrQueue.State(root);
        return kind switch
        {
            HdrQueue.Kind.Queue => UiLocale.Format("Quickplay: HDR queue ({0}, code {1})", HdrQueue.LabelOf(region), code),
            HdrQueue.Kind.Own => UiLocale.Format("Quickplay: your private code {0}", code),
            HdrQueue.Kind.Off => UiLocale.Text("Quickplay: HDR queue off"),
            _ => UiLocale.Text("Quickplay: needs the official lobby"),
        };
    }
    string _hdrQueueText = "", _hdrQueueLanguage = "";
    DateTime _hdrQueueAt;

    PlayMenu HdrMenu()
    {
        var hdr = HdrStatus();
        bool live = !Taken;
        string version = VersionText(HdrFiles?.ShownVersion(hdr.InstalledVersion) ?? hdr.PinnedVersion);   // (as the game's title shows it)
        string line = version == "" ? "HewDraw Remix" : "HewDraw Remix  \u00B7  " + version, detail = "";
        int percent = -1;
        PlayItem about = new("hdr:about", "What is HDR?", "Read about HDR on its website."), skip = new("hdr:skip", "Play without updating", "Start the version you have.", On: live);
        PlayItem Install(string label, string help) => new("hdr:install", label, help, true, live);
        PlayItem[] items = [];
        switch (hdr.Phase)
        {
            case HdrPhase.NotInstalled:
                items = [Install("Install", hdr.DownloadBytes > 0 ? UiLocale.Format("Download and install HDR ({0}).", SizeText(hdr.DownloadBytes)) : "Download and install HDR."), about];
                if (hdr.DownloadBytes > 0) detail = UiLocale.Format("{0} download", SizeText(hdr.DownloadBytes));
                break;
            case HdrPhase.Installing:
                percent = HdrPercent;
                if (percent < 0) { items = [new("", HdrJob, "", true)]; break; }   // (removing it: a moment, and nothing to stop)
                line = HdrStopping ? "Stopping" : HdrJob;
                // (the two halves of an install, MainWindow.Hdr.cs; the plugins' own job has only the second)
                if (!HdrStopping && HdrJob is "Installing HDR" or "Updating HDR") detail = percent < 60 ? "Downloading" : "Getting its plugins ready";
                items = [new("", percent + "%", "", true), new("hdr:cancel", "Cancel", "Stop. You can go on later.", On: !HdrStopping)];
                break;
            case HdrPhase.Ready:
                items = [new("hdr:play", "Play", "Start the game with HDR.", true, live), new("hdr:room", "Private room", "Play with friends by sharing a room code.", On: live),
                    new("hdr:uninstall", "Uninstall", "Remove HDR. Your other mods stay.", On: live)];
                if (_hdrQueueLanguage != UiLocale.Language || (SteadyClock.UtcNow - _hdrQueueAt).TotalSeconds >= 2)
                    (_hdrQueueText, _hdrQueueLanguage, _hdrQueueAt) = (HdrQueueText(Project!.Root), UiLocale.Language, SteadyClock.UtcNow);
                detail = _hdrQueueText;
                break;
            case HdrPhase.UpdateAvailable:
                items = [new("hdr:play", "Update & play", "Get the new version, then start the game.", true, live), skip, new("hdr:room", "Private room", "Get the new version, then play with friends.", On: live)];
                line = UiLocale.Format("{0} is out ({1})", VersionText(hdr.PinnedVersion), SizeText(hdr.DownloadBytes));
                break;
            case HdrPhase.Incomplete:
                items = [Install("Repair", "Finish installing HDR."), about];
                line = "The last install didn't finish.";
                break;
            case HdrPhase.Error:
                items = [Install("Retry", "Try to install HDR again.") with { Icon = "retry" }, .. hdr.InstalledVersion != null ? new[] { skip } : [], new("hdr:details", "Details", "See what went wrong.")];
                line = HdrFailedTitle(hdr.InstalledVersion != null); detail = HdrAdvice(hdr.Error ?? "");
                break;
        }
        return new("hdr", "HDR", "Play HewDraw Remix, a faster Ultimate.", line, items, detail, percent);
    }
}
