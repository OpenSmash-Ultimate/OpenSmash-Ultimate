using System.Drawing;
using OpenSmash.Core;

namespace OpenSmash.Visuals;

public sealed partial class ClassicSurface
{
    string _bootstrapParent = "", _bootstrapPhase = "download", _bootstrapError = "";
    long _bootstrapDone, _bootstrapTotal = -1;
    bool _bootstrapBusy;
    public bool IsFirstRun => _view == "bootstrap";
    public string BootstrapParent => _bootstrapParent;
    public string BootstrapTarget { get; private set; } = "";

    public void ShowFirstRun(string parent)
    {
        Project = null; IsInstaller = true; _view = "bootstrap"; OpenSmash.Launcher.UiLocale.Select("auto");   // (no settings yet: the system's language)
        SetBootstrapParent(parent); UpdateNativeControls(); InvalidateVisual();
    }
    public void SetBootstrapParent(string parent)
    {
        _bootstrapParent = Path.GetFullPath(parent); _bootstrapError = _bootstrapNote = ""; BootstrapTarget = ProjectBootstrap.Destination(_bootstrapParent); LookAtPlace();
        _status = "Choose where OpenSmash will live, then download and continue.";
        InvalidateVisual();
    }
    // What is in the folder already, looked up beside the window as the room on its drive is.
    enum FolderState { Free, Here, Taken, Refused }   // (nothing in the way, an OpenSmash to go on with, other files, or Windows lets nobody write there)
    FolderState _bootstrapPlace; string _bootstrapNote = "";
    /// <summary>OpenSmash is in the chosen folder already: it is opened, nothing is downloaded</summary>
    public bool BootstrapHere => _bootstrapPlace == FolderState.Here;
    /// <summary>Windows refuses the chosen folder (Program Files): the one OpenSmash offers in its place, "" when there is none</summary>
    public string BootstrapOther { get; private set; } = "";
    internal string[]? OtherPlacesForTest;
    internal Func<string, string?>? RefusedForTest;   // (a folder -> why it cannot be written to)
    public void LookAtPlace()
    {
        string at = BootstrapTarget, parent = _bootstrapParent, other = ""; _bootstrapPlace = FolderState.Free; double need = BuildSpace(null, true, parent);
        FolderState Look()
        {
            try { return OpenSmash.Core.Project.IsProject(at) ? FolderState.Here : File.Exists(at) || Directory.Exists(at) && Directory.EnumerateFileSystemEntries(at).Any() ? FolderState.Taken : Refused() ? FolderState.Refused : FolderState.Free; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return FolderState.Free; }   // (the download says what is wrong with it)
        }
        // (said here, before anything is downloaded, with a folder that works)
        bool Refused()
        {
            if (RefusedForTest is { } test ? test(at) == null : !OperatingSystem.IsWindows() || OpenSmash.Core.InstallFiles.CannotWrite(at) == null) return false;
            long? Free(string place) { try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(place))!).AvailableFreeSpace; } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; } }
            other = OpenSmash.Core.InstallFiles.OtherPlace(parent, need, Free, OtherPlacesForTest) ?? ""; return true;
        }
        void Seen(FolderState state) { if (at == BootstrapTarget && _bootstrapPlace != state) { _bootstrapPlace = state; BootstrapOther = other; if (state == FolderState.Refused && other != "") _setupSel = "bootstrap:other"; InvalidateVisual(); } }
        if (FrozenTime != null) Seen(Look()); else Task.Run(() => { var state = Look(); Avalonia.Threading.Dispatcher.UIThread.Post(() => Seen(state)); });
    }

    // The room on the drive of a folder in GB, looked up beside the window (a sleeping drive takes seconds) and again every few seconds.
    (string At, double When, double? Free) _space = ("", -100, null);
    internal Func<string, double?>? SpaceForTest;
    double? FreeSpace(string at)
    {
        if (SpaceForTest != null) return SpaceForTest(at);
        if (_space.At != at || Math.Abs(Now - _space.When) > 5)
        {
            _space = (at, Now, _space.At == at ? _space.Free : null);
            Task.Run(() =>
            {
                double? free = null;
                try
                {
                    string? there = Path.GetFullPath(at); while (there != null && !Directory.Exists(there)) there = Path.GetDirectoryName(there);
                    if (there != null) free = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(there)! : there).AvailableFreeSpace / 1073741824.0;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }   // (a network folder: not known)
                Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (_space.At != at) return; bool other = _space.Free is not { } was || free is not { } now || Math.Floor(was) != Math.Floor(now); _space = (at, _space.When, free); if (other) SetupTold(); });
            });
        }
        return _space.Free;
    }
    /// <summary>what a new build asks for, in GB: the installers' own figures (OpenSmash.Core DiskSpace.cs, tools/mac/install_mac.py, tools/linux/install_linux.py)</summary>
    static int BuildSpace(OpenSmash.Core.Project? project, bool saving = true, string? at = null)
    {
        var system = project?.Platform ?? OpenSmash.Core.Project.CurrentPlatform; string place = project?.Root ?? at ?? "";
        if (system == OpenSmash.Core.DesktopPlatform.MacOS) return saving ? 8 : 40;
        if (system == OpenSmash.Core.DesktopPlatform.Linux) return saving ? 14 : 30;
        if (!saving) return (int)OpenSmash.Core.DiskSpace.CopyNeedGb;
        if (_needs.At != place || Environment.TickCount64 - _needs.When > 5000)   // (the drive's kind and Windows' settings: not looked up for every frame)
            _needs = (place, Environment.TickCount64, (int)OpenSmash.Core.DiskSpace.SetupNeedGb(place == "" || OpenSmash.Core.DiskSpace.Compresses(place), place != "" && OpenSmash.Core.DiskSpace.SlowCompiler(place)));
        return _needs.Gb;
    }
    static (string? At, long When, int Gb) _needs;
    // A drive that is slow with the shaders' many files: said where the folder is chosen and while they are prepared. The player can go on.
    internal Func<string, string>? SlowDriveForTest;
    (string Drive, string Kind) _slowDrive = ("?", "");
    string SlowDrive(string at)
    {
        if (SlowDriveForTest != null) return SlowDriveForTest(at);
        string drive = Path.GetPathRoot(at) ?? "";
        if (_slowDrive.Drive != drive) _slowDrive = (drive, OpenSmash.Core.DiskSpace.SlowForMany(at));
        return _slowDrive.Kind;
    }
    string SlowDriveNote(string kind) => OpenSmash.Launcher.UiLocale.Format("This drive is {0}. The shaders take about 5 times longer on it than on an NTFS drive.", kind);
    /// <summary>a new build does not fit on the drive: its script would stop at its first step. Once some of it is there, only the script knows how much is still needed.</summary>
    bool ShortOfSpace => !Installed && Project != null && !Directory.Exists(Project.PathIn("dump")) && !Directory.Exists(Project.PathIn("build", "gen")) && FreeSpace(Project.Root) is { } free && free < BuildSpace(Project, SaveDiskOn);
    /// <summary>a build was started here before, perhaps by a launcher that has been closed since, and has not ended</summary>
    bool BuildBegun => !Installed && Project != null && File.Exists(Project.PathIn("build", "logs", "installer_window.log"));
    /// <summary>asks what to do about a drive without room for the build; false when there is enough</summary>
    public bool AskForSpace()
    {
        if (!ShortOfSpace) return false;
        double free = Math.Floor(FreeSpace(Project!.Root)!.Value); string words = OpenSmash.Launcher.UiLocale.Format("The build needs about {0} GB and this drive has {1} GB free.", BuildSpace(Project, SaveDiskOn), free);
        if (!SaveDiskOn && SaveDiskSupported && free >= BuildSpace(Project, true) && BuildSpace(Project, true) < BuildSpace(Project, false))
            Confirm("Not enough room", words + " " + OpenSmash.Launcher.UiLocale.Text("Save disk space makes it fit, as long as your game files stay where they are."), () => { ToggleSaveDisk(); Activate("act:install"); }, "Save space", "Go back");
        else Alert("Not enough room", words + " " + OpenSmash.Launcher.UiLocale.Text("Free some space, or move the OpenSmash folder to a drive with more."));
        return true;
    }

    public void StartBootstrap()
    {
        _bootstrapBusy = true; _bootstrapCancelling = false; _bootstrapError = _bootstrapNote = ""; _bootstrapPhase = "download";
        _bootstrapDone = 0; _bootstrapTotal = -1; _status = "Getting the project from GitHub...";
        InvalidateVisual();
    }
    public void BootstrapProgress(BootstrapProgress progress)
    {
        _bootstrapPhase = progress.Phase; _bootstrapDone = progress.Done; _bootstrapTotal = progress.Total;
        if (!_bootstrapCancelling) _status = progress.Phase switch { "extract" => "Unpacking the project...", "verify" => "Checking the download...", "launcher" => "Putting the launcher in your OpenSmash folder...", "complete" => "Ready. Opening setup...", _ => "Downloading from GitHub..." };
        SetupTold();   // (SetupMenu.cs)
    }
    bool _bootstrapCancelling;
    /// <summary>the player cancels the download: said at once, as clearing away what was unpacked takes a moment</summary>
    public void CancellingBootstrap() { if (!_bootstrapBusy) return; _bootstrapCancelling = true; _status = "Clearing away what was downloaded..."; InvalidateVisual(); }
    /// <param name="note">said in the help line: the player's own cancelling is not an error</param>
    public void FinishBootstrap(string error = "", string note = "")
    {
        if (_bootstrapBusy) _modal = null;   // ("Stop the download?" has nothing left to stop)
        _bootstrapBusy = _bootstrapCancelling = false; _bootstrapError = error; _bootstrapNote = note; LookAtPlace();
        _status = error.Length > 0 ? "Download stopped. You can retry or choose another location." : "Ready to continue.";
        InvalidateVisual();
    }

    string RefusedText => BootstrapOther == "" ? OpenSmash.Launcher.UiLocale.Text("OpenSmash can't write to this folder. Choose another one.")
        : OpenSmash.Launcher.UiLocale.Format("Windows does not let OpenSmash write to this folder. It can go here instead: {0}", Path.Combine(BootstrapOther, "OpenSmash"));

    void PaintBootstrap(Graphics g, int W, int H)
    {
        float s = _s; var (down, foot) = SetupSpan(H); var (x, w) = SetupColumn(W);
        if (_bootstrapBusy) { PaintDownload(g, W, x, w, down, foot); return; }
        PaintSetupHead(g, W, "Choose a folder", null, [], 0);
        w = Math.Min(w, 900 * s); x = (W - w) / 2;
        bool failed = _bootstrapError.Length > 0; float y = 168 * s + down, by = foot - 100 * s;
        var st = PushIn(g, 0);
        if (failed)
        {
            y = PaintSetupStop(g, x, y, w, by - 60 * s - 68 * s - y, _bootstrapError, "") + 32 * s;
            PaintPathRow(g, "", "folder", "Folder", BootstrapTarget, "OpenSmash is kept here", null, "OpenSmash makes its own folder in the one you choose.", x, y, w, 68 * s, "bootstrap:browse");
        }
        else
        {
            double? free = FreeSpace(_bootstrapParent); bool here = BootstrapHere, taken = _bootstrapPlace == FolderState.Taken, refused = _bootstrapPlace == FolderState.Refused, tight = !here && !taken && !refused && free < BuildSpace(null, true, _bootstrapParent);
            float end = PaintInstallCard(g, x, y, w, "folder", "Install location", free is { } gb ? [("Folder", BootstrapTarget), ("Free space", OpenSmash.Launcher.UiLocale.Format("{0} GB", OpenSmash.Launcher.UiLocale.Number(Math.Floor(gb))))] : [("Folder", BootstrapTarget)],
                here ? "OpenSmash is in this folder already. Open it and go on from there." : taken ? "There is a folder called OpenSmash with other files in it here. Choose another place." : refused ? RefusedText : tight ? OpenSmash.Launcher.UiLocale.Format("The game needs about {0} GB while it is built. Choose a folder on a drive with more room.", BuildSpace(null, true, _bootstrapParent)) : SlowDrive(_bootstrapParent) is { Length: > 0 } slow ? SlowDriveNote(slow) : "OpenSmash and the game you build are kept here. Next, you choose your own game files.", bad: tight ? "Free space" : taken || refused ? "Folder" : "");
            PopFade(g, st); st = PushIn(g, 1); PaintNeeds(g, x, end, w, by - end);
        }
        PopFade(g, st); st = PushIn(g, 2);
        float bx = x + 4 * s; if (!failed) bx = SetupButton(g, "bootstrap:browse", "Change folder", "folder", bx, by, "OpenSmash makes its own folder in the one you choose.");
        SetupButton(g, "project:choose", "Use existing copy", "check", bx, by, "Choose the folder of an OpenSmash you already have.");
        PopFade(g, st);
        if (_bootstrapPlace == FolderState.Refused && BootstrapOther != "")
        {
            _corner = ("bootstrap:other", "Use that folder", "folder", true);
            if (Sel("bootstrap:other")) _help = OpenSmash.Launcher.UiLocale.Format("OpenSmash goes into {0}.", Path.Combine(BootstrapOther, "OpenSmash"));
            return;
        }
        _corner = ("bootstrap:download", BootstrapHere ? "Open" : failed ? "Retry" : "Download", BootstrapHere ? "folder" : failed ? "retry" : "get", true);
        if (Sel("bootstrap:download")) _help = OpenSmash.Launcher.UiLocale.Text(_bootstrapNote != "" ? _bootstrapNote : _bootstrapPlace is FolderState.Taken or FolderState.Refused ? "Choose another folder first." : BootstrapHere ? "Opens the OpenSmash in this folder." : "Downloads OpenSmash from GitHub into this folder.");
    }

    static readonly (string Mark, string Name, string Text)[] HaveReady =
    [
        ("opt:card", "Game files", "Your own dump, 13.0.5"), ("opt:key", "Keys", "prod.keys from your console"), ("opt:watch", "Time", "About 10 min or more"),
    ];

    // What the next steps ask for, said before anything is downloaded. Flat on the page: nothing here is pressed.
    void PaintNeeds(Graphics g, float x, float top, float w, float room)
    {
        float s = _s, disc = 48 * s, off = disc + 14 * s, name = 21 * s, text = 16.5f * s; if (room < disc + 40 * s) return;
        float Wide((string Mark, string Name, string Text) n) => Math.Max(NameWidth(n.Name, name), ArtworkTheme.TextWidth(g, n.Text, FB(text)) + 2 * s);
        float words = HaveReady.Sum(Wide), fit = Math.Min(1, (w - 8 * s - 3 * off - 2 * 26 * s) / words);
        if (fit < 1) { name *= fit; text *= fit; words = HaveReady.Sum(Wide); }
        float gap = Math.Min(70 * s, (w - 8 * s - 3 * off - words) / 2), y = top + (room - disc) / 2 + 4 * s, at = x + 4 * s;
        foreach (var n in HaveReady)
        {
            using (var b = new SolidBrush(A(OptSlate))) g.FillEllipse(b, at, y, disc, disc);
            DrawMarkIn(g, n.Mark, at + disc / 2 - 13 * s, y + disc / 2 - 13 * s, 26 * s, A(Color.White));
            PaintName(g, n.Name, at + off + NameWidth(n.Name, name) / 2, y + 12 * s, name, OptInk, 0, Color.Transparent);
            ArtworkTheme.Label(g, n.Text, FB(text), A(ArtworkTheme.Muted), at + off - 1 * s, y + 25 * s, 24 * s);
            at += off + Wide(n) + gap;
        }
    }

    double DownloadPart => _bootstrapTotal > 0 ? Math.Clamp(_bootstrapDone / (double)_bootstrapTotal, 0, 1) : 0;
    double DownloadShare => _bootstrapPhase switch { "extract" => .8 + .18 * DownloadPart, "launcher" or "complete" => .99, "verify" => .8, _ => .8 * DownloadPart };
    void PaintDownload(Graphics g, int W, float x, float w, float down, float foot)
    {
        float s = _s, top = 158 * s + down, by = foot - 84 * s;
        PaintSetupHead(g, W, "Getting OpenSmash", null, [], 0);
        double fraction = DownloadPart, shown = DownloadShare;
        bool unknown = _bootstrapPhase == "download" && _bootstrapTotal <= 0;
        int at = _bootstrapPhase switch { "download" => 0, "verify" => 1, "extract" => 2, _ => 3 };
        string amount = at == 0 ? Megabytes(_bootstrapTotal > 0 ? $"{OpenSmash.Launcher.UiLocale.Number(_bootstrapDone / 1048576d, 1)} / {OpenSmash.Launcher.UiLocale.Number(_bootstrapTotal / 1048576d, 1)}" : $"{OpenSmash.Launcher.UiLocale.Number(_bootstrapDone / 1048576d, 1)}") : at == 2 && _bootstrapTotal > 0 ? $"{OpenSmash.Launcher.UiLocale.Number(_bootstrapDone)} / {OpenSmash.Launcher.UiLocale.Number(_bootstrapTotal)}" : "";
        var steps = new[] { "Download", "Check the download", "Unpack", "Open setup" }.Select((name, i) => new SetupStep(name, i < at ? "done" : i == at ? "run" : "wait", i == at ? amount : "", i == at && _bootstrapTotal > 0 ? (float)fraction : -1)).ToList();
        PaintSetupWork(g, x, top, w, by - 30 * s - top, unknown ? -1 : (float)shown, null, unknown ? Megabytes($"{OpenSmash.Launcher.UiLocale.Number(_bootstrapDone / 1048576d, 1)}") : $"{shown * 100:0}%", "", "", false, (rx, rw, room) =>
        {
            float high = Math.Min(room, 4 * 66 * s); PaintSetupSteps(g, steps, rx, top + Math.Clamp((room - high) * .4f, 0, 60 * s), rw, high, 66);
        });
        var st = PushIn(g, 5); SetupStopButton(g, "bootstrap:cancel", _bootstrapCancelling ? "Cancelling\u2026" : "Cancel", _bootstrapCancelling, x + 4 * s, by, "Stops the download."); PopFade(g, st);
        _help = OpenSmash.Launcher.UiLocale.Text(_status);
    }

    static string Megabytes(string amount) => OpenSmash.Launcher.UiLocale.Format("{0} MB", amount);
}
