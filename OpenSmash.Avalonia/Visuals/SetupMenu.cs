// Setup's pages as menus: one thing is chosen at a time, by the pointer, the keys or a controller, and the pages slide in and out as
// those of Settings do. What the pages show is in InstallerArtwork.cs (files and options), SetupProgressArtwork.cs (the build) and
// BootstrapArtwork.cs (the first download).
using System.Drawing;
using Avalonia.Controls;
using Avalonia.Input;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    string _setupSel = "", _setupShown = "", _setupWas = "";
    int _setupTab;             // (files, options)
    bool _logTab;            // (the build page's second tab)
    double _setupEndAt = -9;   // (when the work ended, well or not)
    readonly Dictionary<string, (string State, double At)> _stepSeen = [];   // (each step's state, and since when)
    bool SetupBusy => IsInstaller && (Working || _bootstrapBusy);
    // Seconds between two frames while something is downloaded, built or prepared (Pace.cs). A build needs the processor itself, and
    // the shaders the graphics card too: as soon as the moves after a key or a new step are over the page is drawn once a second, which
    // is as often as the time on it changes, and nothing on it breathes, turns or shines (Life). The first download: four times.
    double SetupPace(double since, bool front) => since < Full ? front ? 0 : 1 / 30.0 : Working || !front ? 1 : .25;
    /// <summary>a download or a build says how far it is: seen with the next frame, but it does not set a resting page moving again</summary>
    void SetupTold() { if (FrozenTime != null || !_resting) base.InvalidateVisual(); }

    // The window's name, which the taskbar shows, says how far the work is.
    bool _titled;
    void SetupTitle()
    {
        bool working = IsInstaller && (Working || _bootstrapBusy); if (!working && !_titled || TopLevel.GetTopLevel(this) is not Window window) return;
        string name = OpenSmash.Core.Updater.WindowTitle("OpenSmash"), title = !working ? name : $"{(int)Math.Round((Working ? Progress : DownloadShare) * 100)}% - {name}"; _titled = working;
        if (window.Title != title) window.Title = title;
    }

    /// <summary>the build has ended well and Play is still shut: whether every shader is there is being asked, or they are being prepared (on
    /// Linux all of them, minutes; ShaderGate.cs). Until then setup is not over: no "Ready!", its clock runs on, and they are its last step</summary>
    public bool SetupWaits { get; private set; }
    bool Working => _running || SetupWaits;
    public bool ShadersStopped => SetupWaits && _shadersStopped;
    bool _shadersStopped;   // (they could not be prepared: the message says why, and Try again goes on here)

    /// <summary>how far they are, once the question has been answered. True when this was the end of the setup: Play is open</summary>
    public bool SetupShaders()
    {
        if (!SetupWaits) return false;
        var gate = ShaderGate(); var step = GetStep("shaders");
        if (gate is not { Open: false })
        {
            if (step != null) { step.Share = 1; SetStepState(step, "done", null, ""); }
            SetupWaits = _shadersStopped = false; _jobEnd = OpenSmash.Core.SteadyClock.UtcNow; _setupEndAt = Now;
            if (IsInstaller && _view == "build") Sound(MenuSound.Land);
            InvalidateVisual(); return true;
        }
        if (step == null)
        {
            if (_outer != null)
            {   // (the installer's own steps are back, all done)
                foreach (var one in _outer.Where(one => one.State == "run")) SetStepState(one, "done", null, "");
                var all = _outer.ToList(); _outer = null; _steps.Clear(); _steps.AddRange(all);
            }
            step = AddStep("shaders", "Prepare the shaders", ShaderSeconds);
        }
        _shadersStopped = gate.Now == OpenSmash.Core.ShaderGate.Phase.Failed;
        SetStepState(step, _shadersStopped ? "fail" : "run", null, "");
        if (gate.Fraction >= 0) Reached(step, 0, 1, gate.Fraction);
        step.Left = _shadersStopped ? null : gate.LeftS;
        UpdateOverallProgress(); SetupTold(); return false;   // (once a second, for minutes: a resting page is not woken)
    }

    // (another tab of the same page: only the rows change, and what stands round them stays where it is)
    bool _setupTabbed; bool SetupTabbed => IsInstaller && _setupTabbed;
    GraphicsState PushRound(Graphics g, int i) { if (!SetupTabbed) return PushIn(g, i); _alpha = 1; return g.Save(); }

    /// <summary>the game files are being read (MainWindow.CheckFiles)</summary>
    public bool CheckingFiles { get => _checkingFiles; set { _checkingFiles = value; if (IsInstaller && !_running) CheckFolders(); InvalidateVisual(); } }
    bool _checkingFiles;
    /// <summary>...and what reads them is still being set up, the first time (PythonPreparation.cs; Linux and macOS: GameFileCheck.cs)</summary>
    public bool PreparingCheck { get => _preparingCheck; set { _preparingCheck = value; if (IsInstaller && !_running) CheckFolders(); } }
    bool _preparingCheck;
    /// <summary>...and Build was pressed meanwhile (MainWindow.Install)</summary>
    public bool BuildWaits { get => _buildWaits; set { _buildWaits = value; if (IsInstaller && !_running) CheckFolders(); } }
    bool _buildWaits;

    string SetupPage => _view == "setup" ? "setup" + _setupTab : _view == "build" ? _logTab ? "log" : "build" : _bootstrapBusy ? "download" : "bootstrap";
    static int SetupPlace(string page) => Array.IndexOf(["bootstrap", "download", "setup0", "setup1", "build", "log"], page);

    // Another page of setup: it slides in, and its first thing to do is chosen. (Before a frame, so that the last one can still be kept.)
    void SetupMoved()
    {
        if (!IsInstaller) { (_setupShown, _setupTab) = ("", 0); return; }
        if (_view != "setup") _setupTab = 0;
        if (_view != "build") _logTab = false;
        string page = SetupPage;
        if (page == _setupShown) return;
        bool first = _setupShown == "", back = !first && SetupPlace(page) < SetupPlace(_setupShown);
        if (Lively && !first) MoveSettings(back ? -1 : 1); else (_settingsPageAt, _settingsWay) = (Lively ? Now : -10, 1);
        _setupTabbed = (_setupShown, page) is ("setup0", "setup1") or ("setup1", "setup0") or ("build", "log") or ("log", "build");
        (_setupWas, _setupShown) = (_setupShown, page); (_logScroll, _optId) = (0, "");
        _setupSel = SetupFirst(page); _hover = "";
    }
    string SetupFirst(string page) => page switch
    {
        "setup0" => _setupWas == "setup1" || _gameOk != true ? "pick:game" : _keysOk != true ? "pick:keys" : _fwOk == false ? "pick:firmware" : Username == "" ? "setup:name" : "act:install",
        "setup1" => "opt:shortcuts",
        "build" => _running ? "act:stop" : _succeeded ? SetupDone : StoppedAtFiles ? "act:back" : "act:resume",
        "log" => "log",
        "download" => "bootstrap:cancel",
        _ => "bootstrap:download",
    };
    string SetupDone => _jobKind == "install" && !_jobDry ? "act:continue" : "act:back";

    // What can be chosen: everything that can be clicked but the tabs, the way back and the window's buttons.
    static bool SetupItem(string id) => id.StartsWith("pick:") || id.StartsWith("clear:") || id.StartsWith("opt:") || id.StartsWith("act:") || id.StartsWith("bootstrap:") || id is "setup:name" or "setup:terms" or "setup:guide" or "project:choose" or "log";
    static string SetupOwner(string id) => id.StartsWith("jobs:") ? "opt:jobs" : id;
    bool Sel(string id) => _setupSel == id && _modal == null;
    /// <summary>the thing under the pointer is the chosen one, and stays it when the pointer moves off</summary>
    void SetupPoint() { if (!_keys && _hover != "" && SetupItem(SetupOwner(_hover)) && !HasPrompt) _setupSel = SetupOwner(_hover); }
    /// <summary>a choice that is gone (a button that is no longer there) goes to the page's first one</summary>
    void SetupKeep()
    {
        if (HasPrompt || _hits.Any(h => h.Id == _setupSel)) return;
        string to = SetupFirst(SetupPage); if (!_hits.Any(h => h.Id == to)) to = _hits.FirstOrDefault(h => SetupItem(h.Id)).Id ?? "";
        if (to != _setupSel) { _setupSel = to; Avalonia.Threading.Dispatcher.UIThread.Post(InvalidateVisual); }
    }

    // (from a page's second tab back leads to its first)
    string SetupBack => _setupTab == 1 && _view == "setup" || _logTab && _view == "build" ? "setup:tab:0" : SetupUp;
    string SetupUp => _view == "setup" ? Installed ? "act:home" : "" : _view == "build" ? _running ? "act:stop" : _jobKind == "bootstrap" ? "" : "act:back" : _bootstrapBusy ? "bootstrap:cancel" : "";
    void SetupTab(int way)
    {
        if (_view == "setup") { int to = _setupTab + way; if (to is < 0 or > 1) Bump(way < 0 ? Key.Left : Key.Right); else SwitchTo(() => _setupTab = to); }
        else if (_view == "build") { if (_logTab == way > 0) Bump(way < 0 ? Key.Left : Key.Right); else SwitchTo(() => _logTab = way > 0); }
        void SwitchTo(Action to) { if (_editRow == "opt:jobs") { _jobs = int.Parse(_editValue); EndEdit(false); } _editRow = null; to(); if (_keys && _backFrom == "") Sound(MenuSound.Page); }   // (a click has had its sound: MenuSounds.cs)
        UpdateNativeControls();
    }

    // Setup was opened from Settings (Game > Change game files): back leads there, not to Play.
    bool _setupFromSettings; string _setupRow = "";   // (and to the row that opened it)
    void SetupFrom(string view)
    {
        if (IsInstaller) return;   // (from the build back to the files: where setup was opened from stays)
        _setupFromSettings = view == "settings"; var rows = _setupFromSettings ? GetVisibleSettings() : [];
        _setupRow = _sel >= 0 && _sel < rows.Length ? rows[_sel].Key : "";
    }
    string SetupParent => _setupFromSettings ? "Settings" : "Play";
    void LeaveSetup() { if (_setupFromSettings) Navigate("settings"); else OpenPlayPage(); }

    // What only the mouse and the keyboard have: a controller clears the firmware with its upper button and reads the log on its tab, and
    // the folder's window is nothing for it (as on Mods: ModsArtwork.cs).
    bool FirmwareToClear => ByPad && IsInstaller && !HasPrompt && !_running && _view == "setup" && _setupTab == 0 && _setupSel == "pick:firmware" && _fwPath != "";
    void AskClearFirmware() => Confirm("Clear the firmware?", "The folder itself is left alone. The game uses open-source fonts instead.", () => SetFolder("firmware", ""), "Clear");

    // The triggers and the right stick on the log: a page of it at a time.
    int _logPage = 1, _logOver;   // (what the log shows, and how many lines are above it: PaintSetupLog)
    void JumpLog(int way)
    {
        _keys = true; _hover = ""; _setupSel = "log"; int was = _logScroll;
        _logScroll = Math.Clamp(was - way * Math.Max(1, _logPage - 2), 0, _logOver); if (_logScroll == was) Bump(way < 0 ? Key.Up : Key.Down);
    }

    bool HandleSetupKey(Key key)
    {
        if (key is not (Key.Up or Key.Down or Key.Left or Key.Right or Key.Enter or Key.Space or Key.Escape or Key.PageUp or Key.PageDown)) return false;
        _keys = true; _hover = "";
        if (_padKey) _setupSel = _setupSel switch { "clear:firmware" => "pick:firmware", "act:logs" => SetupFirst(SetupPage), _ => _setupSel };   // (chosen with the mouse before)
        if (_editRow != null && _setupSel == _editRow)
        {   // (held: SettingsEdit.cs)
            if (IsTwoWay(_editRow)) return HandleTwoWay(key) ?? true;
            if (key is Key.Left or Key.Right) StepJobs(key == Key.Left ? -1 : 1);
            else if (key is Key.Enter or Key.Space or Key.Escape) { if (key == Key.Escape) _jobs = int.Parse(_editValue); EndEdit(key != Key.Escape); }
            else if (key is Key.Up or Key.Down) Bump(key);
            return true;
        }
        _editRow = null;
        if (key == Key.Escape)
        {
            if (SetupBack == "setup:tab:0") SetupTab(-1);
            else if (SetupBack != "") Activate(SetupBack);
            else if (_padKey) AskQuit();
            else if (IsFirstRun) ActionRequested?.Invoke("close");
            else Bump(Key.Left);
            return true;
        }
        if (key is Key.PageUp or Key.PageDown) { SetupTab(key == Key.PageUp ? -1 : 1); return true; }
        if (key is Key.Enter or Key.Space)
        {
            if (_setupSel == "opt:jobs") StartEdit(_setupSel, _jobs.ToString()); else if (IsTwoWay(_setupSel)) StartTwoWay(_setupSel); else if (_setupSel is not ("" or "log")) Activate(_setupSel);
            return true;
        }
        if (_setupSel == "log" && (key == Key.Up || key == Key.Down && _logScroll > 0)) { _logScroll = Math.Max(0, _logScroll + (key == Key.Up ? 3 : -3)); return true; }
        var items = _hits.Where(h => SetupItem(h.Id)).ToList(); int at = items.FindIndex(i => i.Id == _setupSel);
        if (at < 0) { _setupSel = SetupFirst(SetupPage); return true; }
        // (the corner's button hangs lower than the small ones on its left, and is still in one row with them)
        string? to = NextItem(items, at, key); var low = items.Where(i => i.Id != _corner?.Id && i.Id != "log").ToList(); float foot = low.Count == 0 ? 0 : low.Max(i => i.R.Bottom); low.RemoveAll(i => i.R.Bottom < foot - 2);
        if (to == null && key == Key.Left && _setupSel == _corner?.Id && low.Count > 0) to = low.MaxBy(i => i.R.X).Id;
        else if (to == null && key == Key.Right && low.Any(i => i.Id == _setupSel) && items.Any(i => i.Id == _corner?.Id)) to = _corner!.Value.Id;
        if (to != null) _setupSel = to; else Bump(key);
        return true;
    }
    string JobsShown => _jobs > 0 ? _jobs.ToString(System.Globalization.CultureInfo.CurrentCulture) : OpenSmash.Launcher.UiLocale.Text("Auto");
    void StepJobs(int way)
    {
        int to = _jobs + way;
        if (to is < 0 or > 64) { Bump(way < 0 ? Key.Left : Key.Right); return; }
        _jobs = to; Sound(MenuSound.Step);
    }
    bool SetupOption(string id) => id switch { "opt:shortcuts" => _optShortcuts, "opt:firewall" => _optFirewall, "opt:updates" => _optUpdates, "opt:save_disk" => SaveDiskOn, _ => _optLicense };

    // Something the build needs is not there: that row is chosen, says so in red and in the help line, and nudges.
    string _setupNeed = ""; string _setupNeedText = "";
    bool SetupNeeds(bool build)
    {
        CheckFolders();
        (_setupNeed, _setupNeedText) = _gameOk != true ? ("pick:game", VerdictHere is { Ok: false } v ? v.Told : "Choose your game files first.") : _keysOk != true ? ("pick:keys", "Choose the folder with prod.keys first.") : _fwOk == false ? ("pick:firmware", _fwStatus == "Folder not found" ? "This folder is gone. Choose another or clear it." : "Choose another folder or clear it.")
            : build && Username == "" ? ("setup:name", "Type your name first.") : build && Project?.Platform == OpenSmash.Core.DesktopPlatform.Windows && !_optLicense ? ("opt:license", "Building needs Microsoft's license terms accepted.") : ("", "");
        if (_setupNeed == "") return false;
        _view = "setup"; _setupTab = 0; UpdateNativeControls(); (_setupSel, _hover) = (_setupNeed, ""); Refuse(Key.Right); return true;
    }
    bool SetupMissing(string id) => _setupNeed == id && id switch { "pick:game" => _gameOk != true, "pick:keys" => _keysOk != true, "pick:firmware" => _fwOk == false, "setup:name" => Username == "", _ => !_optLicense };

    // Setup's own clicks.
    bool ActivateSetup(string id)
    {
        if (!IsInstaller) return false;
        if (id.StartsWith("setup:tab:")) { SetupTab(id[^1] - '0' - (_view == "setup" ? _setupTab : _logTab ? 1 : 0)); return true; }
        if (id == "nav:back") { if (SetupUp != "") Activate(SetupUp); return true; }   // (the page it names)
        if (id == "act:stop" && _stopping || id == "bootstrap:cancel" && _bootstrapCancelling) return true;   // (asked for already)
        if (id == "act:check" && CheckingFiles) { Refuse(Key.Right); return true; }
        if (id == "act:home") { if (Installed && !_running) LeaveSetup(); return true; }
        if (id == "opt:save_disk") { ToggleSaveDisk(); return true; }
        if (id == "bootstrap:download" && _bootstrapPlace == FolderState.Taken) { _setupSel = "bootstrap:browse"; Refuse(Key.Down); return true; }
        if (id == "act:check") _verdict = null;   // (asked for: looked at anew)
        if (id is "act:install" or "act:check" && _view == "setup" && SetupNeeds(id == "act:install")) return true;
        if (id == "setup:terms") { OpenOrSay("https://go.microsoft.com/fwlink/?LinkId=2327714"); return true; }
        if (id == "setup:guide" && ByPad)
        {   // (a browser is nothing for a controller: the main points here, and the browser only when it is asked for)
            string Line(string what, string text) => UiLocaleText(what) + ": " + UiLocaleText(text);
            _modal = new Prompt { Title = "Guide", Body = string.Join("\n\n", Line("Game files", GameHint), Line("Keys", KeysHint), Line("Firmware", FirmwareHint), Line("Time", BuildHint)), Yes = "OK", No = "Open in browser", Main = true, OnNo = OpenGuide, BackIsYes = true };
            return true;
        }
        if (id == "setup:guide") { OpenGuide(); return true; }
        void OpenGuide() => OpenOrSay("https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate/blob/main/docs/" + (Project?.Platform switch { OpenSmash.Core.DesktopPlatform.MacOS => "MACOS.md", OpenSmash.Core.DesktopPlatform.Linux => "LINUX.md", _ => "INSTALL.md" }));
        if (id != "setup:name") return false;
        if (_used == UsedLast.Pad || _padKey) OpenBoard("Your name", Username, _username.MaxLength, false, text => _username.Text = text.Trim());
        else { _username.Focus(); _username.SelectAll(); }
        return true;
    }
    void InitializeSetup()
    {
        _username.GotFocus += (_, _) => { _setupSel = "setup:name"; InvalidateVisual(); };
        _username.KeyDown += (_, e) =>
        {   // (Enter and the arrows leave the box, on to the next thing)
            if (e.Key is not (Key.Enter or Key.Escape or Key.Up or Key.Down)) return;
            Focus(); e.Handled = true; if (e.Key != Key.Escape) HandleSetupKey(e.Key == Key.Up ? Key.Up : Key.Down); InvalidateVisual();
        };
    }
}
