using System.Diagnostics;
using System.Drawing;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using OpenSmash.Core;
using SkiaSharp;

namespace OpenSmash.Visuals;

public sealed partial class ClassicSurface : Control
{
    readonly ArtworkTheme ArtworkTheme = new();
    public Project? Project { get; private set; }
    public event Action<string>? ActionRequested;
    public event Action<PointerPressedEventArgs>? DragRequested;
    public event Action<WindowEdge,PointerPressedEventArgs>? ResizeRequested;
    public event Action<string>? InputRequested;
    public bool IsInstaller { get; private set; } = true;
    public bool IsInstalling => _running;
    public bool GameRunning { get; set; }
    bool _startingGame;
    double _startingAt;
    public bool StartingGame
    {
        get=>_startingGame;
        set{if(value&&!_startingGame)StartBegins();_startingGame=value;_loadOn=value||GameRunning||ModsRunning;_loadLabel=value?"Starting the game":OperationRunning?_operationLabel:GameRunning?"Game running":"Mod manager open";InvalidateVisual();}
    }
    public bool ModsRunning { get; set; }
    public bool OperationRunning { get => _operationRunning; set { _operationRunning = value; if (!value) _workSince = null; } }
    bool _operationRunning;
    public string GameFolder => _gamePath;
    public string KeysFolder => _keysPath;
    public string FirmwareFolder => _fwPath;
    /// <summary>the name for a player who is not signed in: the one chosen before, else a neutral one. It is never asked for: signed in, the
    /// account's name is used everywhere (MainWindow.Account.cs), and this one is there again after signing out</summary>
    public string Username => OpenSmash.Core.OnlineInput.Name(_ownName) is { Length: > 0 } own ? own : _neutralName ??= "Player" + Random.Shared.Next(1000, 10000);
    string _ownName = ""; string? _neutralName;
    /// <summary>the signed-in account's name, else ""</summary>
    string AccountName => Community.SignedIn ? OpenSmash.Core.OnlineInput.Name(Community.Me?.Username ?? "") : "";
    public bool Shortcuts => _optShortcuts;
    public bool Firewall => _optFirewall;
    public bool Updates => _optUpdates;
    public bool AcceptLicense => _optLicense;
    /// <summary>how many compilers at once, as the player set it; 0: Auto, the setup chooses by this computer</summary>
    public int Jobs => _jobs;
    public string LaunchMode => HdrLaunch?"mods":PrivatePlay!=null?(PrivatePlayMods?"mods":"vanilla"):_launchMode;
    /// <summary>this start's private room (OpenSmash.Core.PrivatePlay.Environment), the saved settings kept: without mods
    /// (the VANILLA card's PRIVATE ROOM) or with the enabled ones (MODDED's)</summary>
    internal Dictionary<string,string>? PrivatePlay;
    internal bool PrivatePlayMods=true;
    public string CurrentView => IsInstaller ? "installer:"+_view : _view;
    public double Progress => _succeeded && !_jobDry && !SetupWaits ? 1 : _overallProgress;
    double _overallProgress;
    double? _frozenTime;
    public double? FrozenTime // deterministic artwork verification; null in normal use
    {
        get=>_frozenTime;
        set {_frozenTime=value;if(value.HasValue){_lastTick=value.Value;_pendingDt=0;}}
    }

    readonly Stopwatch _clock = Stopwatch.StartNew();
    bool _animating;
    WindowFrame? _frame;
    double _pixelScale=1;
    Bitmap? _logo;
    float _s=1, _alpha=1;
    double Now => FrozenTime ?? _clock.Elapsed.TotalSeconds;
    double _shownAt=0, _viewAt=0, _lastTick, _pendingDt;
    string _view="setup", _hover="", _pressed="", _launchMode="mods";
    bool _built, _keys;
    int _sel;
    // (what the menus dim: not while the game starts, when the page is on its way out anyway)
    bool Taken => Busy && !StartingGame;
    bool Busy => GameRunning || ModsRunning || OperationRunning || _setupModding || _running;
    // The room left and right of a page, in 1/720 of the height; less in a window narrower than the launcher's own 16:9.
    float Gutter=>Math.Clamp(96-(1000-ClientSize.Width/_s)*.18f,28,96);
    const float HeaderH=64, StatusH=48, ContentTop=164;
    readonly List<ModInfo> _mods=[];
    readonly Dictionary<(int,int),Font> _fontCache=new();
    readonly Dictionary<(string,int),GraphicsPath> _pathCache=new();
    readonly List<(string Id, RectangleF R)> _hits=[];
    readonly Dictionary<string,string> _tips=new();
    readonly Dictionary<string,float> _hov=new();
    readonly HashSet<string> _hovOn=[];
    // Active job strip fields are shared with the original status-strip drawing.
    bool _loadOn;
    string _loadLabel="";
    string _operationLabel="Working";
    public void SetOperationLabel(string label){_operationLabel=label;_loadLabel=label;_loadProgress=-1;InvalidateVisual();}
    float _loadProgress=-1;
    /// <summary>how far the running job is, and at what: the strip along the window's bottom shows both</summary>
    public void SetOperationProgress(string label,float done){_operationLabel=label;_loadLabel=label;_loadProgress=done;InvalidateVisual();}

    /// <summary>a step of an update or a rebuild, which take minutes: how far it is (-1: it does not say) and the time gone by since the
    /// first one are shown with it, so that a slow folder's does not look stuck</summary>
    public void SetWorkStep(string label,float done=-1)
    {
        if(label=="")label=_operationLabel;
        _workSince??=Now;if(label!=_operationLabel||_loadProgress>=0)_workStepAt=Now;
        SetOperationProgress(label,done);
    }
    double? _workSince;double _workStepAt;   // (since when: the whole of it, and a step that names no share)
    string WorkClock=>_workSince is { } since?FmtDur(Now-since):"";
    /// <summary>beside the share, or in its place where there is none</summary>
    string WorkSays=>_workSince==null?"":(_loadProgress<0&&Now-_workStepAt>=10?OpenSmash.Launcher.UiLocale.Text("Still working")+"   ":"")+OpenSmash.Launcher.UiLocale.Format("Elapsed {0}",WorkClock);

    string _gamePath="",_keysPath="",_fwPath="";
    string _gameStatus="Not chosen",_keysStatus="Not chosen",_fwStatus="Optional: open-source fonts will be used";
    bool? _gameOk,_keysOk,_fwOk=true;
    bool _optShortcuts=true,_optFirewall=true,_optUpdates=true,_optLicense=true;
    int _jobs;   // (0: Auto. A number of the launcher's own, two less than the processors, left half of a 4 core PC idle)
    sealed class Step
    {
        public string Id="",Title="",State="wait",Msg="";
        public double Est=10,Secs,Done,Total,Share=-1; // Share: how far the build's own bar says the step is (0 to 1, -1 without one)
        public double? Left;                           // and the seconds it says are left
        public bool EstP;
        public bool Compiles;                          // (off Windows the C is written first, with a bar of its own: InstallerProgress.cs)
        public DateTime? T0;
    }
    readonly List<Step> _steps=[];
    readonly List<string> _log=[];
    readonly HashSet<string> _genModules=new(StringComparer.OrdinalIgnoreCase);
    int _genTotal,_fallbackN,_logScroll;
    bool _jsonSeen,_running,_succeeded,_failedBefore,_jobDry=false;
    string _jobKind="install",_errMsg="",_errHint="",_errAction="",_doneMsg="";
    bool? _doneOk;
    DateTime _jobStart,_jobEnd;
    string _status="Looking for your game files…";
    bool Installed => Project?.IsBuilt==true;
    sealed class Prompt
    {
        public string Title="",Body="",Small="",Yes="OK",Mid="",Also="",No="";
        public bool Loses=>Yes is "Delete" or "Remove" or "Remove everything" or "Uninstall";   // (something is gone after it)
        public bool Asks=>OnYes!=null||OnMid!=null||OnAlso!=null||OnNo!=null;   // (an answer does something; else it only tells)
        public bool BackIsYes;   // (back closes it as OK does; its other answer does something)
        public bool Main;   // (starts on its yellow answer: nothing can be lost with it)
        public List<FoundFile>? Files;   // (FileCheck.cs)
        public Action? OnYes,OnMid,OnAlso,OnNo;
        public Prompt? Under;   // (a question that still waits for its answer: back once this one is turned down)
        public bool Waits;   // (something goes on only with an answer: MainWindow.GameSource.cs)
        public bool Holds(Prompt other){for(var p=this;p!=null;p=p.Under)if(p==other)return true;return false;}
    }
    Prompt? _modalShown;
    /// <summary>the question or message on screen. One that Waits and is replaced (by another message) or closed (another page)
    /// without an answer is answered with its No: else Play would wait for it for good. Not one that is kept under the new one.</summary>
    Prompt? _modal
    {
        get=>_modalShown;
        set { var old=_modalShown;_modalShown=value;for(var p=old;p!=null;p=p.Under)if(p.Waits&&value?.Holds(p)!=true){p.Waits=false;p.OnNo?.Invoke();} }
    }

    public ClassicSurface()
    {
        Focusable=true;
        SizeChanged+=(_,_)=>UpdateNativeControls();
        _settingEdit.FontFamily=new Avalonia.Media.FontFamily("avares://OpenSmash.Avalonia/Assets/MPLUS1p-ExtraBold.ttf#M PLUS 1p ExtraBold");   // (as the row shows it when it is not being typed)
        ClipToBounds=true;
        
        TakeTapsOnText();ApplyLook();LettersEarly();InitializeDetails();   // (ApplyLook: Look.cs)
        // One step per compositor frame: a 15 ms timer beats against a 60 Hz display and moves the field unevenly.
        AttachedToVisualTree+=(_,_)=>{if(!_animating){_animating=true;_resting=false;NextFrame();}};
        foreach(var input in new Avalonia.Interactivity.RoutedEvent[]{KeyDownEvent,KeyUpEvent,PointerWheelChangedEvent,PointerReleasedEvent})
            AddHandler(input,(EventHandler<Avalonia.Interactivity.RoutedEventArgs>)((_,_)=>InvalidateVisual()),Avalonia.Interactivity.RoutingStrategies.Bubble,true);   // (whatever a key or the wheel changed is seen at once)
        DetachedFromVisualTree+=(_,_)=>{_animating=false;_rest?.Stop();_marketplaceRest?.Stop();};   // (Pace.cs, Marketplace.cs)
    }

    void Tick()
    {
        UpdateNativeControls();
        _loadOn=StartingGame||OperationRunning||GameRunning||ModsRunning;_loadLabel=StartingGame?"Starting the game":OperationRunning?_operationLabel:GameRunning?"Game running":"Mod manager open";
        double now=Now;
        _pendingDt+=Math.Max(0,now-_lastTick);_lastTick=now;
        if(TopLevel.GetTopLevel(this) is Window window)
        if(window.WindowState==WindowState.Minimized||!IsEffectivelyVisible||GameRunning&&!StartingGame&&!window.IsActive){_pendingDt=0;if(Now-_wokenAt>2){if(_scenes.Count>0)DropPictures();else GiveBack(_wokenAt);}return;}   // (nobody looks: PlayScenes.cs)
        float dt=(float)Math.Min(.1,_pendingDt);_pendingDt=0;
        foreach(string key in _hov.Keys.ToArray())
        {bool on=_hovOn.Contains(key);float value=_hov[key];value=on?Math.Min(1,value+dt/.1f):Math.Max(0,value-dt/.18f);if(value==0&&!on)_hov.Remove(key);else _hov[key]=value;}
        // Frozen artwork never animates; a self-scheduled frame slower than the tick (GDI+) would starve headless capture.
        RunOn();SideFollowPointer();   // (Touch.cs, SettingsColumn.cs)
        FollowPadPage();if(FrozenTime==null){PollPads();base.InvalidateVisual();LetGoOfUnseen();}   // (Memory.cs)
    }
    // What a file or a folder says, and something else while it can't be read (another program holds it, or it is somebody else's):
    // that is no reason for a page, or the launcher, not to open.
    static T Reading<T>(Func<T> read,T otherwise)
    {
        try{return read();}catch(Exception error) when(error is IOException or UnauthorizedAccessException){return otherwise;}
    }
    // The list the last status check returned, so rows show at once; the check that follows replaces it.
    public string SavedModsFile(Project project)=>project.PathIn("build","work","launcher_mods.json");
    void ShowSavedMods(Project project)
    {
        var hdr=new OpenSmash.Core.HdrInstall(project.Root);
        var folders=Reading<List<string>>(()=>Directory.Exists(project.PathIn("mods"))?Directory.GetDirectories(project.PathIn("mods")).Select(path=>Path.GetFileName(path)).Where(IsMod).ToList():[],[]);
        bool IsMod(string name)=>!name.StartsWith('.')&&!hdr.OwnsFolder(name);   // (as tools/mods.py lists them)
        try
        {
            string saved=SavedModsFile(project);
            if(File.Exists(saved))
            {
                string json=File.ReadAllText(saved);
                using(var doc=JsonDocument.Parse(json))
                {
                    var names=doc.RootElement.GetProperty("mods").EnumerateArray().Select(m=>m.GetProperty("name").GetString()??"").Where(n=>!n.StartsWith(':')&&!hdr.OwnsFolder(n));
                    if(names.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(folders)){SetMods(json);return;}
                }
            }
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException){}
        _mods.Clear();
        _mods.AddRange(folders.Select(name=>new ModInfo{Name=name,Title=name}));
        BuildModLines();
    }
    public void StartEntrance(){StartEntranceClock();_entering=true;UpdateNativeControls();}
    // (the first frame makes the page's pictures, which takes longest: what moves starts after it, so that none of it is missed)
    bool _entering;
    /// <summary>done once the first page is there and has stopped coming in: what has to be asked for over the network would hold up the one
    /// and make the other jerk</summary>
    public void OnceOpen(Action work)=>_onceOpen+=work;
    Action? _onceOpen;
    void AfterOpening(){if(_onceOpen!=null)DispatcherTimer.RunOnce(FinishOpening,TimeSpan.FromSeconds(_lead+.35));}
    /// <summary>that work now, for a game that starts at once</summary>
    public void FinishOpening(){var work=_onceOpen;_onceOpen=null;work?.Invoke();}
    void StartEntranceClock(){_shownAt=_lastTick=Now;_lead=_calm?0:IsInstaller?SetupLead:_view!="play"||Bounds.Width<Bounds.Height*1050/720?0:LeadTime;_viewAt=_shownAt+_lead;_pendingDt=0;_leaving?.Dispose();_leaving=null;}   // (Feel.cs)
    bool _unconfirmed;   // (OpenSmash.Core UnconfirmedFiles: said under the rows of the game files' page)
    /// <summary>after an install: the files the game reads in place, once (OpenSmash.Core/GameSource.cs)</summary>
    public void SayKeep()
    {
        if(_modal==null&&Project!=null&&OpenSmash.Core.GameSource.KeepNow(Project.Root,OpenSmash.Launcher.UiLocale.Text) is {Length:>0} keep)Alert("Keep your game files",keep);
    }
    /// <summary>after an install: game files an update left unconfirmed, told once</summary>
    public void SayUnconfirmed()
    {
        _unconfirmed=OpenSmash.Core.UnconfirmedFiles.Count(Project?.Root)>0;
        if(_modal==null&&OpenSmash.Core.UnconfirmedFiles.SayNow(Project?.Root))Alert("Some game files are not confirmed",OpenSmash.Launcher.UiLocale.Text(OpenSmash.Core.UnconfirmedFiles.Text));
    }
    public void SetProject(Project? project,bool forceInstaller=false)
    {
        bool changed=Project?.Root!=project?.Root,wasBuilt=_built;
        if(changed)_changedSettings.Clear();   // (what was not written yet was the other project's)
        _fileAnswers=null;_saveDisk=null;   // (Storage's Save disk space: read again from this project)
        Project=project; _built=project?.IsBuilt==true; _unconfirmed=OpenSmash.Core.UnconfirmedFiles.Count(project?.Root)>0;
        if(changed || forceInstaller) { IsInstaller=forceInstaller || !_built; _view=IsInstaller?"setup":"play"; _viewAt=Now; LoadFolders(); }
        else if(IsInstaller && _view=="setup" && _built && !forceInstaller) { IsInstaller=false; _view="play"; _viewAt=Now; if(!RankedShown)PickLastPlayed(); }
        if(project!=null)
        {
            if(changed)Launcher.UiLocale.Initialize(project.Root);
            string launch=project.PathIn("build","launch_mode.txt");
            if(changed && File.Exists(launch)) {string last=Reading(()=>File.ReadAllText(launch).Trim(),"");_launchMode=last=="vanilla"?"vanilla":"mods";_lastHdr=last=="hdr";_launched=true;}
            ShowSavedMods(project);PresetsReload();
            if(changed||!wasBuilt&&_built)LoadSettings();
            if(changed&&!IsInstaller)PickLastPlayed();   // (PlayArtwork.cs)
        }
        UpdateNativeControls();InvalidateVisual();
    }
    public void Navigate(string view)
    {
        bool pads=view is "remap" or "sticks";if(pads)view="settings";   // (the controller screen is Settings > Controls: ControllerArtwork.cs)
        CommitEdit();
        if(view=="rooms")EnsureRooms();if(_view=="rooms"&&view!="rooms")PullRoomFields();   // (the room page's fields back into Settings > Online's rows: RoomsArtwork.cs)
        LeaveRemap(); // (ControllerArtwork.cs)
        if(_view=="play"&&view!="play"&&!IsInstaller)_playWas=_playOpen!=""?"play:open:"+PanelOf(_playOpen):PlayChoices.ElementAtOrDefault(_sel)??"";   // (coming back starts where one left)
        if(_view=="mods"&&view!="mods")_modWas=_modBar==""&&_sel>=ModActionCount&&_modLines.ElementAtOrDefault(_sel-ModActionCount) is{Names.Length:>0} left?left.Names[0]:"";
        if(view!="mods")ModsFilterOff();
        HomeLeft(view);PresetsEnter(view);   // (ModsMenu.cs, PresetsArtwork.cs)
        _playOpen=_playFrom="";_roomAsking=null;ForgetPlayWay(view);   // (Play opens on its panels: PlayArtwork.cs)
        _openDropdownKey=null;   // (a list left open on one page kept the keys of the next)
        if(view=="setup")SetupFrom(_view);if(_view!=view)_sel=0;   // (a row picked on one page is not a row on the next: a Settings row index left on Mods counted as a picked mod)
        ReplayLeave(view);   // (ReplayArtwork.cs)
        if(view=="play"&&_view!="play"&&Array.IndexOf(PlayChoices,_playWas) is >0 and var panel)_sel=panel;
        else if(view=="play"&&_view!="play"&&_playWas==""&&!RankedShown)PickLastPlayed();   // (not on a card that has nothing to play here yet)
        if(view==ModsHome&&_view!=view)_sel=Math.Max(0,Array.FindIndex(ModsHomeMenu().Items,i=>i.Id==_homeWas));
        KeepPage(view);   // (PageWipe.cs)
        if(_view=="profile"&&view!="profile")Community.Error="";   // (what went wrong has been read)
        if(view=="settings"){_sideColumn=_view is not ("rooms" or "setup");if(_sideColumn)_settingsOpen=SettingsSide;(_settingsPageAt,_optId)=(-10,"");}   // (its tiles; a page under one of its pages goes back to that page: SettingsMenu.cs)
        bool enteringSettings=view=="settings"&&_view!="settings";string leaving=_view;
        if(view=="setup") { bool opened=!IsInstaller&&Project?.IsBuilt==true;IsInstaller=true; _view="setup"; if(opened){(_gamePath,_keysPath,_fwPath)=("","","");LoadFolders();}else CheckFolders(); }   // (opened from the finished install: the files in use, not some that were chosen and left)
        else { IsInstaller=false; _view=view; if(view==ModsHome)MarketplaceAhead(); }   // (Marketplace.cs: Browse mods starts unseen)
        _viewAt=Now;_lead=0;if(_keys)_hover="";   // (PadMenu.cs)
        if(view=="settings")LoadSettings();
        if(enteringSettings)_sel=SectionStart(_settingsTab);   // (the tab's first row, as the Windows launcher's: not the home menu's index - Settings is its third)
        if(enteringSettings&&_settingsOpen&&Array.FindIndex(GetVisibleSettings(),r=>r.Key==(leaving switch{"rooms"=>"online_mode","setup"=>_setupRow,_=>leaving})) is >=0 and var row)_sel=row;   // (back on the row that opened the page)
        if(pads)OpenPads();FollowPadPage();   // (ControllerArtwork.cs)
        if(view is "mods" or ModsHome)ActionRequested?.Invoke("mods:refresh");
        if(view=="profile"){ActionRequested?.Invoke("community:profile");ReplaysLook();}   // (MainWindow.Discord.cs asks for the player's mastery and the ranked board)
        if(view=="news")NewsEnter();   // (NewsArtwork.cs)
        _fighterPickOpen=false;
        _modal=null; TellLate(); InvalidateVisual();
        UpdateNativeControls();
    }
    public string FolderOf(string kind)=>kind switch{"game"=>_gamePath,"keys"=>_keysPath,_=>_fwPath};
    public void SetFolder(string kind,string path)
    {
        if(path!="")path=ChosenFolders.Meant(kind,path);
        if(kind!="firmware"){_verdict=null;_lookedAt=default;}if(kind=="game")_gameFound=false;   // (chosen again: its files may be others by now)
        switch(kind) { case "game":_gamePath=path;break;case "keys":_keysPath=path;break;case "firmware":_fwPath=path;break; }
        CheckFolders();
    }
    /// <summary>where the emulators' folders are looked for (the checks look in a folder of their own: a real one would fill in the files)</summary>
    internal static (string Data,string Home) EmulatorsIn=(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    void LoadFolders()
    {
        if(Project==null) return;
        var saved=ChosenFolders.Remembered(Project); bool without=saved.TryGetValue("firmware",out string? firmware)&&firmware=="";   // (the player went without: not the emulator's again)
        _gamePath=saved.GetValueOrDefault("game",_gamePath);_keysPath=saved.GetValueOrDefault("keys",_keysPath);_fwPath=saved.GetValueOrDefault("firmware",_fwPath);
        var (app,home)=EmulatorsIn;
        var bases=new[]{app,Path.Combine(home,".local","share"),Path.Combine(home,"Library","Application Support")};
        foreach(string basePath in bases) foreach(string name in new[]{"yuzu","eden","sudachi","citron","suyu","Ryujinx"})
        {
            string dir=Path.Combine(basePath,name);
            foreach(string key in new[]{Path.Combine(dir,"keys"),Path.Combine(dir,"system")}) if(_keysPath==""&&File.Exists(Path.Combine(key,"prod.keys")))_keysPath=key;
            foreach(string game in new[]{Path.Combine(dir,"nand","user","Contents","registered"),Path.Combine(dir,"bis","user","Contents","registered")}) if(_gamePath==""&&!_noGameIn.Contains(game)&&ChosenFolders.Game(game)==ChosenFolders.Look.Fine)(_gamePath,_gameFound)=(game,true);
            foreach(string fw in new[]{Path.Combine(dir,"nand","system","Contents","registered"),Path.Combine(dir,"bis","system","Contents","registered")}) if(_fwPath==""&&!without&&ChosenFolders.Firmware(fw)==ChosenFolders.Look.Fine)_fwPath=fw;
        }
        if(_keysPath==""&&File.Exists(Path.Combine(home,".switch","prod.keys")))_keysPath=Path.Combine(home,".switch");
        string online=Project.ConfigFile("online_name.txt"); if(File.Exists(online))_ownName=Reading(()=>File.ReadAllText(online).Trim(),_ownName);
        if(_ownName==""&&saved.TryGetValue("name",out string? called))_ownName=called;
        CheckFolders();
    }
    public bool CheckFolders()
    {
        // (what is in them is looked at only where setup shows it: ChosenFolders.cs)
        var game=ChosenFolders.Look.Missing;var fw=game;var keys=ChosenFolders.Keys(_keysPath);
        if(_gamePath!="")game=IsInstaller?ChosenFolders.Game(_gamePath):Directory.Exists(_gamePath)?ChosenFolders.Look.Fine:game;
        if(_fwPath!="")fw=IsInstaller?ChosenFolders.Firmware(_fwPath):Directory.Exists(_fwPath)?ChosenFolders.Look.Fine:fw;
        _gameOk=game==ChosenFolders.Look.Fine;_keysOk=keys==ChosenFolders.Look.Fine;_fwOk=_fwPath==""||fw==ChosenFolders.Look.Fine;
        static string Wrong(ChosenFolders.Look look,string none)=>look switch{ChosenFolders.Look.Missing=>"Folder not found",ChosenFolders.Look.Closed=>"This folder can't be opened.",ChosenFolders.Look.Empty=>"The files in this folder are empty",_=>none};
        _gameStatus=_gamePath==""?"Choose the folder containing your own dumped game":_gameOk==true?"Folder found":Wrong(game,"No game files in this folder");
        if(_gamePath==""&&_noGameIn.Count>0)_gameStatus="Your emulator's folder does not have the game itself: choose yours";
        else if(IsInstaller&&_gameOk==true&&VerdictHere is {} v)(_gameOk,_gameStatus)=(v.Ok,v.Told);
        else if(_gameOk==true&&CheckingFiles)_gameStatus=BuildWaits?"The build starts after this check\u2026":PreparingCheck?"Getting ready to check your game files\u2026":"Checking your game files\u2026";
        _keysStatus=_keysPath==""?"Choose the folder with your prod.keys":_keysOk==true?"prod.keys found":keys==ChosenFolders.Look.Empty?"prod.keys is empty":"prod.keys was not found in this folder";
        _fwStatus=_fwPath==""?"Optional: open-source fonts will be used":_fwOk==true?"Firmware folder chosen":Wrong(fw,"No firmware files in this folder");
        _status=Installed?"Check the folders, then Rebuild. Steps already done are skipped.":"Choose your files, type your name, then build the game.";
        if(IsInstaller&&_gameOk==true&&_keysOk==true&&VerdictHere==null&&_lookedAt!=(_gamePath,_keysPath)){_lookedAt=(_gamePath,_keysPath);FilesChosen?.Invoke();}   // (FileCheck.cs)
        InvalidateVisual();return _gameOk==true&&_keysOk==true&&_fwOk==true;
    }
    void UpdateNativeControls()
    {
        SetupMoved();   // (SetupMenu.cs)
        UpdateMarketplace();SetupTitle();
        
        if(IsInstaller||_view!="settings"||HasPrompt)_settingEdit.IsVisible=false;
        UpdateRoomControls();   // rooms: RoomsArtwork.cs
        UpdateFriendsBox();   // (FriendsArtwork.cs)
        UpdatePresetControls();   // PresetsArtwork.cs
        float s=(float)(Bounds.Height>0?PageScale(Bounds.Width,Bounds.Height):1);
        
    }
    protected override Avalonia.Size MeasureOverride(Avalonia.Size available) { _settingEdit.Measure(available);_marketplace?.Measure(available);return new(double.IsInfinity(available.Width)?1280:available.Width,double.IsInfinity(available.Height)?720:available.Height); }
    // One unit: 1/720 of the height. Setup's rows need their width, so a narrow window draws them smaller.
    double PageScale(double width,double height)=>IsInstaller?Math.Min(height/720,width/1000):height/720;
    protected override Avalonia.Size ArrangeOverride(Avalonia.Size final)
    {
        _settingEdit.Arrange(_settingRect);ArrangeMarketplace(final);ArrangeRooms();ArrangePresets();ArrangeFriendsBox();return final;
    }

    public override void Render(Avalonia.Media.DrawingContext context)
    {
        base.Render(context);Painted++;FrameLog.Note?.Invoke("paint");StopAskEnds();   // (StopQuestion.cs)
        _pixelScale=TopLevel.GetTopLevel(this)?.RenderScaling??1;
        int W=Math.Max(1,(int)Math.Round(Bounds.Width*_pixelScale)),H=Math.Max(1,(int)Math.Round(Bounds.Height*_pixelScale));
        _s=(float)PageScale(W,H);_built=Project?.IsBuilt==true;
        if(_frame==null||_frame.PixelSize.Width!=W||_frame.PixelSize.Height!=H) { _frame?.Dispose();_frame=new WindowFrame(new PixelSize(W,H)); }
        if(!_frame.Paint(context,new Rect(0,0,Bounds.Width,Bounds.Height),_pixelScale,g=>PadFile.InOneFrame(()=>PaintWindow(g,W,H)),FrozenTime==null&&_animating))return;   // (WindowFrame.cs)
        StartTimes.Mark("painted");if(!WindowFrame.OnCard)StartTimes.Drawn();
        FrameLog.Note?.Invoke("painted");StartMotions();ReaderLooks();   // (SettingsMotion.cs, Readers.cs)
        if(_entering){_entering=false;StartEntranceClock();if(_lead>0)Sound(MenuSound.Land);AfterOpening();}
    }
    void PaintWindow(Graphics g,int W,int H)
    {
        g.GridFit=IsInstaller;_screen=g;HoldStill();   // (Calm.cs)
        ArtworkTheme.Accent=PageColor();WarmSettings(g,W,H);_help="";_corner=null;StartPainted="";var whole=g.Save();ClipToComing(g,W,H);PaintBackdrop(g,W,H);   // (ClipToComing: PageWipe.cs)
        _hits.Clear();_cant.Clear();_tips.Clear();_hovOn.Clear();_drawing=0;
        if(IsInstaller)
        {
            PaintInstaller(g,W,H);   // (InstallerArtwork.cs)
        }
        else
        {
            PaintDetails(g,W,H);
            g.Restore(whole);PaintWipe(g,W,H);   // (PageWipe.cs)
            ReplayAway(g,StatusH,()=>PaintHelpBar(g,W,H));PaintSettingsCorner(g,W,H);PaintStatus(g,W,H);PaintStarting(g,W,H);using(OnBlack())PaintHeader(g,W,H);   // (PaintStarting: GameStart.cs; ReplayAway: ReplayControls.cs)
        }
        PaintQuestions(g,W,H);   // (Questions.cs)
        PaintFolders(g,W,H);PaintBoard(g,W,H);PaintSetupOpening(g,W,H);KeepFocus();   // (PadBoard.cs, PadMenu.cs)
        SelectionSound();   // (MenuSounds.cs)
        ButtonsSeen();   // (SettingsMenu.cs)
    }
    // The window has no system frame, so its outer few pixels act as the resize border.
    WindowEdge? EdgeAt(Avalonia.Point p)
    {
        if(TopLevel.GetTopLevel(this) is not Window{CanResize:true,WindowState:WindowState.Normal})return null;
        const double m=6;bool l=p.X<m,r=p.X>Bounds.Width-m,t=p.Y<m,b=p.Y>Bounds.Height-m;
        return t&&l?WindowEdge.NorthWest:t&&r?WindowEdge.NorthEast:b&&l?WindowEdge.SouthWest:b&&r?WindowEdge.SouthEast:
               l?WindowEdge.West:r?WindowEdge.East:t?WindowEdge.North:b?WindowEdge.South:null;
    }
    static StandardCursorType EdgeCursor(WindowEdge edge)=>edge switch
    {
        WindowEdge.NorthWest=>StandardCursorType.TopLeftCorner,WindowEdge.NorthEast=>StandardCursorType.TopRightCorner,
        WindowEdge.SouthWest=>StandardCursorType.BottomLeftCorner,WindowEdge.SouthEast=>StandardCursorType.BottomRightCorner,
        WindowEdge.West or WindowEdge.East=>StandardCursorType.SizeWestEast,_=>StandardCursorType.SizeNorthSouth
    };
    string HitAt(Avalonia.Point p)=>_hits.LastOrDefault(h=>h.R.Contains((float)(p.X*_pixelScale),(float)(p.Y*_pixelScale))).Id??"";

    (Avalonia.Point Here,PixelPoint OnScreen)? _pointerWas;
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if(e.Pointer.Type==PointerType.Touch||e.Pointer==_finger){base.OnPointerMoved(e);FingerMove(e);return;}   // (Touch.cs)
        // (Windows tells of moves that nobody made: they neither wake the page nor take the highlight from the keys)
        var p=e.GetPosition(this);var onScreen=TopLevel.GetTopLevel(this)==null?default:this.PointToScreen(p);
        if(_pressed==""&&_pointerWas is { } was&&(was.Here==p||_keys&&was.OnScreen==onScreen))return;
        // (nor one that rests where the launcher shows itself again after a game: BehindGame.cs)
        if(_mouseRests){_mouseRests=false;if(_pressed==""){_pointerWas=(p,onScreen);return;}}
        // (nor one that still lies where it was when the launcher was started)
        if(_mouseStarts is { } start){if(_pressed==""&&Math.Abs(start.X-onScreen.X)<=1&&Math.Abs(start.Y-onScreen.Y)<=1)return;_mouseStarts=null;}
        // (nor does a mouse nudged on its table by a player who holds a controller: the signs in the help bar would flicker away and come back)
        if(_pressed==""&&_used==UsedLast.Pad&&_pointerWas is { } rest&&Math.Abs(p.X-rest.Here.X)<4&&Math.Abs(p.Y-rest.Here.Y)<4)return;
        _pointerWas=(p,onScreen);_inputAt=Now;base.OnPointerMoved(e);_keys=false;_used=UsedLast.Mouse;
        _hover=HitAt(p);_pointerAt=new((float)(p.X*_pixelScale),(float)(p.Y*_pixelScale));if(_view is "play" or ModsHome&&!IsInstaller&&!HasPrompt)PlayPointed(_hover);   // (PlayArtwork.cs)
        var edge=_pressed==""?EdgeAt(p):null;if(edge!=null)_hover="";
        var shape=edge is { } e2?EdgeCursor(e2):_hover is "" or "log" or "replay:field"||_hover.StartsWith("step:")||!HasPrompt&&_cant.ContainsKey(_hover)?StandardCursorType.Arrow:StandardCursorType.Hand;
        if(shape!=_cursorShape){Cursor=new Cursor(shape);_cursorShape=shape;}   // (a new one only when it changes, not for every move)
        if(_pressed is "modscroll" or "setscroll")ScrollDetailsTo((float)(p.Y*_pixelScale));
        if(_pressed.StartsWith("vol:"))DragLevel((float)(p.X*_pixelScale));
        DragStickSlider(_pressed,(float)(p.X*_pixelScale)); // (a stick's sliders: StickArtwork.cs)
        ReplayDrag();   // (ReplayArtwork.cs)
        if(_hover.Contains(":opt:")&&int.TryParse(_hover.Split(':').Last(),out int option))_dropdownHoverIndex=option;
        SideFollowPointer();InvalidateVisual();
    }
    protected override void OnPointerExited(PointerEventArgs e) { if(_finger!=null){base.OnPointerExited(e);return;}_hover="";_pointerAt=null;_pointerWas=null;base.OnPointerExited(e);InvalidateVisual(); }
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);var pointer=e.GetCurrentPoint(this).Properties;
        if(pointer.PointerUpdateKind==PointerUpdateKind.XButton1Pressed){MouseBack();e.Handled=true;return;}
        if(!pointer.IsLeftButtonPressed)return;
        if(ByFinger(e)){FingerDown(e);e.Handled=true;return;}   // (Touch.cs)
        var p=e.GetPosition(this);
        if(_modal==null&&EdgeAt(p) is { } edge){ResizeRequested?.Invoke(edge,e);return;}
        if(SkipOpening()){e.Handled=true;return;}   // (InstallerArtwork.cs)
        _pressed=HitAt(p);if(_pressed!="")_editRow=null;   // (SettingsEdit.cs)
        if(_pressed is "modscroll" or "setscroll")ScrollDetailsTo((float)(p.Y*_pixelScale));
        if(_pressed.StartsWith("vol:"))DragLevel((float)(p.X*_pixelScale));
        DragStickSlider(_pressed,(float)(p.X*_pixelScale)); // (a stick's sliders: StickArtwork.cs)
        ReplayDrag(true);   // (ReplayArtwork.cs)
        if(_pressed==""&&_modal==null){if(e.ClickCount==2&&p.Y*_pixelScale<HeaderH*_s)ActionRequested?.Invoke("max");else DragRequested?.Invoke(e);}else { Focus();e.Pointer.Capture(this); }
        InvalidateVisual();
    }
    // The mouse's back button is Escape everywhere. Focus first: a text box would keep the key to itself.
    void MouseBack()
    {
        var used=_used;Focus();
        RaiseEvent(new KeyEventArgs{RoutedEvent=KeyDownEvent,Source=this,Key=Key.Escape});
        _used=used;InvalidateVisual();   // (the hints stay the mouse's)
    }
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if(ByFinger(e)){base.OnPointerReleased(e);FingerUp(e.Pointer,e.GetPosition(this));return;}   // (Touch.cs)
        base.OnPointerReleased(e);var p=e.GetPosition(this);string hit=HitAt(p);
        string pressed=_pressed;_pressed="";e.Pointer.Capture(null);DropSliders();if(hit!=""&&hit==pressed&&!JustChanged(hit)&&!AnsweredSo(hit))Activate(hit);   // (JustChanged: PlayArtwork.cs)
        InvalidateVisual();
    }
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e){base.OnPointerCaptureLost(e);DropSliders();if(e.Pointer==_finger)FingerLost();}
    StandardCursorType? _cursorShape;
    // A trackpad (macOS, Linux) sends a stroke as many small parts of a wheel's step. What moves by whole rows or points collects them:
    // each alone would round to nothing, or be taken for a whole step.
    double _wheelRest,_wheelRestAt=-9;
    double WheelWhole(double by,double part=1)
    {
        if(Now-_wheelRestAt>.4||by*_wheelRest<0)_wheelRest=0;
        _wheelRestAt=Now;_wheelRest+=by;double whole=Math.Truncate(_wheelRest/part+Math.Sign(by)*1e-6)*part;_wheelRest-=whole;return whole;
    }
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if(_folders!=null||_openDropdownKey!=null&&_modal==null||_view=="profile"&&_fighterPickOpen){if(WheelWhole(e.Delta.Y) is var rows&&rows!=0&&(FolderWheel(rows)||ScrollSettingsDropdown(rows)||FighterWheel(rows)))InvalidateVisual();e.Handled=true;return;}
        if(PresetPicking&&_modal==null&&_board==null){if(WheelWhole(e.Delta.Y) is var picks&&picks!=0)PickWheel(picks);e.Handled=true;return;}   // (PresetPicker.cs)
        if(HasPrompt){e.Handled=true;return;}   // (the page under a question box stays where it is)
        if(IsInstaller)_logScroll=Math.Max(0,_logScroll+(int)Math.Round(WheelWhole(e.Delta.Y,1/3d)*3));
        else if(_view=="settings")_settingsScroll=Math.Clamp(_settingsScroll-(float)e.Delta.Y*40*_s,0,_settingsMaxScroll);
        else if(_view=="news")NewsWheel(e.Delta.Y);   // (NewsArtwork.cs)
        else if(_view=="mods")_modScroll=Math.Clamp(_modScroll-(int)Math.Round(WheelWhole(e.Delta.Y,1/40d)*40),0,_modMaxScroll);
        else if(_view=="profile")ReplaysWheel(WheelWhole(e.Delta.Y));   // (ReplaysArtwork.cs)
        else if(_view=="presets")PresetsWheel(WheelWhole(e.Delta.Y),e.GetPosition(this).X);   // (PresetsArtwork.cs)
        else if(_view==DownloadsPage)DownloadsWheel(WheelWhole(e.Delta.Y));   // (DownloadsArtwork.cs)
        else if(FriendsPage)FriendsScrollBy(-(float)e.Delta.Y*46);
        InvalidateVisual();base.OnPointerWheelChanged(e);
    }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if(LargeKey(e)){e.Handled=true;return;}   // (PcKeys.cs)
        if(SkipOpening()){e.Handled=true;return;}   // (InstallerArtwork.cs)
        if(SpaceKey(e)){e.Handled=true;return;}   // (PcKeys.cs)
        _inputAt=Now;if(e.Key==Key.Escape&&_board==null&&_folders==null)BackSound();   // (MenuSounds.cs)
        base.OnKeyDown(e);if(!_padKey&&e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Enter or Key.Escape or Key.PageUp or Key.PageDown or Key.Delete or Key.Home or Key.End or Key.Space or Key.Back or (>= Key.A and <= Key.Z) or (>= Key.D0 and <= Key.D9))_used=UsedLast.Keys;
        if(_board!=null){if(e.Key!=Key.Space||_padKey){BoardKeyDown(e.Key);e.Handled=e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Enter or Key.Escape or Key.Back;}return;}   // (PadBoard.cs)
        if(_folders!=null){FolderKeyDown(e.Key);e.Handled=true;return;}   // (FolderBoard.cs)
        if(_settingEdit.IsFocused)return;   // (a Settings text box keeps its arrows: they bubbled up and moved the rows or the tab under it)
        if(_pluginPrompt||_newModsPrompt||_rebuildPrompt||_shaderPrompt||_updatePrompt)
        {
            if(HandleFocusKey(e.Key)){}   // (PadMenu.cs)
            else if(e.Key==Key.Escape&&!_newModsPrompt)FinishChangeChoice("cancel");
            else if(e.Key==Key.Escape)Refuse(Key.Right);   // (this one has to be answered)
            else if(e.Key==Key.Enter&&_newModsPrompt)FinishChangeChoice("enable");
            else if(e.Key==Key.Enter&&_rebuildPrompt)FinishChangeChoice("refresh");
            else if(e.Key==Key.Enter&&_updatePrompt)FinishChangeChoice("update");
            else if(e.Key==Key.Enter)ShowFocus();
            e.Handled=true;return;
        }
        if(PresetPicking){PickKey(e.Key);InvalidateVisual();e.Handled=true;return;}   // (PresetPicker.cs)
        if(_presetAsk!=""){if((_padKey||!_presetName!.IsFocused)&&!HandleFocusKey(e.Key))PresetAskKey(e.Key);InvalidateVisual();e.Handled=_padKey||!_presetName!.IsFocused;return;}   // (a key typed into the name box stays unhandled: marked handled here, a real keyboard's letters never became text)
        if(StartingGame&&!HasPrompt){if(e.Key==Key.Escape)Activate("play:stop");e.Handled=true;return;}   // (GameStart.cs)
        if(IsInstaller&&_modal==null&&HandleSetupKey(e.Key)){e.Handled=true;InvalidateVisual();return;}   // (SetupMenu.cs)
        if(_sharePrompt||_checkModsPrompt){if(e.Key==Key.Escape)_sharePrompt=_checkModsPrompt=false;else if(!HandleFocusKey(e.Key)&&e.Key==Key.Enter)ShowFocus();InvalidateVisual();e.Handled=true;return;}
        if(OnPadPage&&_modal==null&&HandleRemapKey(e.Key)){e.Handled=true;InvalidateVisual();return;} // (ControllerArtwork.cs)
        if(!IsInstaller&&_view=="settings"&&_modal==null&&HandleSettingsKey(e.Key)){e.Handled=true;InvalidateVisual();return;}
        if(!IsInstaller&&_view=="rooms"&&_modal==null&&HandleRoomsKey(e.Key)){e.Handled=true;InvalidateVisual();return;}   // (RoomsArtwork.cs)
        if(_view=="rooms"&&e.Key==Key.Escape&&_modal==null){Navigate("settings");e.Handled=true;return;}   // rooms: back to Settings, where Online mode's Yuzu room is
        if(_view=="friends_blocked"&&e.Key==Key.Escape&&_modal==null){Activate("nav:back");e.Handled=true;return;}   // (FriendsArtwork.cs)
        if(e.Key==Key.Escape&&_modal==null&&!IsInstaller&&_view=="mods"&&ModsSearchOff()){e.Handled=true;return;}   // (Escape empties the Mods search first)
        if(!IsInstaller&&_view=="mods_browser"&&!HasPrompt&&MarketplaceKey(e.Key)){e.Handled=true;return;}   // (Marketplace.cs)
        if(_view=="profile"&&_modal==null&&FighterPickKey(e.Key)){e.Handled=true;InvalidateVisual();return;}
        if(ReplayKey(e.Key)){e.Handled=true;InvalidateVisual();return;}   // (ReplayArtwork.cs)
        if(e.Key==Key.Escape&&PresetsStepOut()){e.Handled=true;return;}   // (PresetsArtwork.cs)
        if(e.Key==Key.Escape&&_modal==null&&!IsInstaller&&_view=="news"&&!HasPrompt&&NewsBack()){e.Handled=true;return;}   // (Escape leaves the opened post first)
        if(e.Key==Key.Escape) { if(_modal!=null){var dismissed=_modal;if(!dismissed.BackIsYes)dismissed.Waits=false;_modal=dismissed.Under;if(!dismissed.BackIsYes)dismissed.OnNo?.Invoke();TellLate();}else if(!IsInstaller&&_view=="play"&&_playOpen!=""&&!HasPrompt)HandlePlayKey(e.Key);else if(!IsInstaller&&_view!="play")GoBack();InvalidateVisual();e.Handled=true;return; }   // (one Escape, one page up)
        if(_modal!=null){if(HandleFocusKey(e.Key))InvalidateVisual();else if(e.Key==Key.Enter){if(_modal is{No:"",Mid:""})Activate("modal:yes");else ShowFocus();}e.Handled=true;return;}   // (one that only tells something: Enter closes it)
        if(EndKey(e.Key)){e.Handled=true;InvalidateVisual();return;}   // (PcKeys.cs)
        if(FindKey(e)){e.Handled=true;InvalidateVisual();return;}   // (PcKeys.cs)
        if(!IsInstaller&&_view is "mods" or "setup_modding"&&!HasPrompt&&HandleModsKey(e.Key)){e.Handled=true;InvalidateVisual();return;}
        if(!IsInstaller&&_view=="presets"&&!HasPrompt&&HandlePresetsKey(e.Key)){e.Handled=true;InvalidateVisual();return;}   // (PresetsArtwork.cs)
        if(!IsInstaller&&_view==DownloadsPage&&!HasPrompt&&HandleDownloadsKey(e.Key)){e.Handled=true;InvalidateVisual();return;}   // (DownloadsArtwork.cs)
        if(CodeOpen&&!HasPrompt&&(e.Key==Key.V&&(e.KeyModifiers&(KeyModifiers.Control|KeyModifiers.Meta))!=0||e.Key==Key.Insert&&e.KeyModifiers==KeyModifiers.Shift)){RoomPaste();e.Handled=true;return;}   // (PlayRoom.cs)
        if(!IsInstaller&&_view is "play" or ModsHome&&!HasPrompt&&HandlePlayKey(e.Key)){e.Handled=true;InvalidateVisual();return;}   // (PlayArtwork.cs)
        if(!IsInstaller&&FriendsPage&&!HasPrompt&&HandleFriendsKey(e.Key)){e.Handled=true;InvalidateVisual();return;}   // (FriendsArtwork.cs)
        if(!IsInstaller&&_view=="news"&&!HasPrompt&&HandleNewsKey(e.Key)){e.Handled=true;InvalidateVisual();return;}   // (NewsArtwork.cs)
        if(!IsInstaller&&!HasPrompt&&!StartingGame&&StepTopBar(e.Key)){e.Handled=true;InvalidateVisual();}   // (Feel.cs)
    }
    public void Activate(string id)
    {
        if(_board!=null&&id is not ("close" or "min" or "max")){Choose(id,ActivateBoard);return;}   // (PadBoard.cs)
        if(_folders!=null&&id is not ("close" or "min" or "max")){ActivateFolder(id);return;}   // (FolderBoard.cs)
        if(StartingGame&&!HasPrompt&&id is not ("close" or "min" or "max" or "play:stop"))return;   // (what a start asks is answered)
        if(!HasPrompt&&_cant.ContainsKey(id)&&id!="act:install"){Refuse(Key.Right);return;}   // (CantUse.cs)
        Fired(id);Choose(id,CarryOut);   // (Feel.cs, MenuSounds.cs)
    }
    void CarryOut(string id)
    {
        if(_modal==null&&ActivateSetup(id)){UpdateNativeControls();InvalidateVisual();return;}   // (SetupMenu.cs)
        if(_modal==null&&ActivateChangePrompt(id))return;
        if(_modal==null&&ActivateModDialog(id))return;
        if(OnPadPage&&_modal==null&&ActivateRemap(id)) { InvalidateVisual();return; } // (ControllerArtwork.cs)
        if(_modal==null&&ActivateRooms(id)) { UpdateNativeControls();InvalidateVisual();return; }   // rooms: RoomsArtwork.cs
        if(_modal==null&&ActivateFriends(id)) { UpdateNativeControls();InvalidateVisual();return; }   // (FriendsArtwork.cs)
        if(_modal==null&&ActivatePresets(id)) { UpdateNativeControls();InvalidateVisual();return; }   // (PresetsArtwork.cs)
        if(_modal==null&&ActivateDownloads(id)) { InvalidateVisual();return; }   // (DownloadsArtwork.cs)
        if(ActivateDetails(id)) { InvalidateVisual();return; }
        if(id.StartsWith("modal:")) { var prompt=_modal;if(prompt!=null)prompt.Waits=false;_modal=id=="modal:no"?prompt?.Under:null;switch(id){case "modal:yes":prompt?.OnYes?.Invoke();break;case "modal:mid":prompt?.OnMid?.Invoke();break;case "modal:also":prompt?.OnAlso?.Invoke();break;case "modal:no":prompt?.OnNo?.Invoke();break;}TellLate(); }
        else if(id.StartsWith("opt:")) { switch(id){case "opt:shortcuts":_optShortcuts=!_optShortcuts;break;case "opt:firewall":_optFirewall=!_optFirewall;break;case "opt:updates":_optUpdates=!_optUpdates;break;case "opt:license":_optLicense=!_optLicense;break;} }
        else if(id=="jobs:-")_jobs=Math.Max(0,_jobs-1);
        else if(id=="jobs:+")_jobs=Math.Min(64,_jobs+1);
        else if(ActivatePlayHit(id)) { }   // (PlayArtwork.cs)
        else if(ActivateNews(id)||ActivateProfile(id)||ActivateReplay(id)) { }   // (NewsArtwork.cs, ProfileArtwork.cs, ReplayArtwork.cs)
        else if(id=="nav:back"&&BackToPlay()){}   // (PlayReturn.cs)
        else if(id=="nav:back"&&_view=="settings"&&_settingsOpen)CloseSettingsPage();
        else if(id=="nav:back"&&_view=="settings")OpenPlayPage();
        else if(id=="nav:back")Navigate(ParentView);
        else if(id=="nav:mods"){_playWay=null;Navigate(ModsHome);}
        else if(id=="hub:mods")Navigate("mods");   // (ModsMenu.cs)
        else if(id is "nav:news" or "nav:settings" or "nav:profile"){_playWay=null;Navigate(id[4..]);}
        else if(id is "nav:play" or "brand")OpenPlayPage();
        else if(id=="act:back")Navigate("setup");
        else if(id=="act:continue") { if(Installed){OpenPlayPage();ActionRequested?.Invoke("project:ready");}else ActionRequested?.Invoke("close"); }
        else ActionRequested?.Invoke(id);
        UpdateNativeControls();InvalidateVisual();
    }
    /// <summary>opens a folder or a page from an answer or a button that nothing watches. Where the system opens nothing (no program
    /// for folders, or the drive is gone) the player is told what it was, to open it by hand.</summary>
    internal void OpenOrSay(string what)
    {
        try{Commands.OpenPath(what);}
        catch(Exception error) when(error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException){Alert("Could not open this",what);}
    }
    /// <summary>a question that is still open is answered first (TellLate in Questions.cs)</summary>
    public void Alert(string title,string message) { var told=new Prompt{Title=title,Body=message};if(_modal is{Asks:true}||_modal?.Title==OpenSmash.Core.VulkanPart.Title)_toldLate.Enqueue(told);else _modal=told;UpdateNativeControls();InvalidateVisual(); }
    /// <param name="act">what the yellow answer does, in a word: nobody has to read the question to know it</param>
    /// <param name="main">a controller starts on it, as nothing is lost with it</param>
    public void Confirm(string title,string message,Action yes,string act="Yes",string keep="Cancel",bool main=false) { _modal=new Prompt{Title=title,Body=message,Yes=act,No=keep,Main=main,OnYes=yes,Under=_modal is{Mid:not ""}or{Waits:true}?_modal:_modal?.Under};UpdateNativeControls();InvalidateVisual(); }
    /// <param name="waits">something goes on only with an answer: closed without one, it is the No</param>
    public void Choose(string title,string message,string yes,string no,Action onYes,Action onNo,bool waits=false) { _modal=new Prompt{Title=title,Body=message,Yes=yes,No=no,OnYes=onYes,OnNo=onNo,Waits=waits};UpdateNativeControls();InvalidateVisual(); }
    public void BeginInstall()
    {
        ResetSteps();_vulkan=new();_firstShaders=!_jobDry&&Project is{} here&&!File.Exists(here.PathIn("dump","shadercache","prepared.json"));_running=true;_succeeded=_stopping=_halted=_noContainer=_logTab=SetupWaits=false;_jobStart=SteadyClock.UtcNow;_view="build";IsInstaller=true;_log.Clear();_logAt++;_status="Working… this takes about 10 minutes on a PC with 6 cores, longer on a slower one.";UpdateNativeControls();InvalidateVisual();
    }
    OpenSmash.Core.VulkanPart _vulkan=new();
    /// <summary>after a build that worked: without its Vulkan part, told once and nothing asked; after what is being said already</summary>
    public void SayNoVulkan(OpenSmash.Core.VulkanPart? of=null) { if((of??_vulkan).Missing)TellAfter(OpenSmash.Core.VulkanPart.Title,OpenSmash.Core.VulkanPart.Words); }
    public void ReceiveInstallLine(string line)
    {
        if(line.Trim()==ShaderQuestion.Asked) { AskShaders();return; }
        if(AskContainer(line))return;   // (ContainerPrompt.cs)
        if(Project is { } built&&_vulkan.Line(built,line))InvalidateVisual();   // (said on the page: SetupProgressArtwork.cs)
        if(line.StartsWith("##ssbu ")) { try {using var doc=JsonDocument.Parse(line[7..]);HandleEvent(doc.RootElement);}catch(JsonException){Log(line);} }
        else { Log(line);if(!_jsonSeen&&!ParseSetupLine(line.Trim()))ApplyMeasure(line.Trim());if(line.Trim().StartsWith("ERROR")||line.StartsWith("FAILED"))_errMsg=line;_status=WithoutBar(line); }
        UpdateOverallProgress();
        SetupTold();   // (SetupMenu.cs)
    }
    // The shaders' question: it comes after the build, when nobody may be there. Low by itself after a minute (OpenSmash.Core/ShaderQuestion.cs).
    ShaderQuestion? _shaderAsk;Prompt? _shaderModal;Avalonia.Threading.DispatcherTimer? _shaderTimer;
    static string ShaderWait(int left)=>OpenSmash.Launcher.UiLocale.Interpolate($"Without an answer it is Low in {left} s.");
    void AskShaders()
    {
        _shaderAsk=new ShaderQuestion(DateTime.UtcNow);
        _shaderModal=new Prompt{Title="Shader compile",Body="Pick how hard this PC works on the shaders. Low keeps it usable. High finishes sooner but slows the PC until it's done.",Small=ShaderWait(ShaderQuestion.Seconds),Yes="High",Mid="Medium",No="Low",OnYes=()=>AnswerShaders("high"),OnMid=()=>AnswerShaders("medium"),OnNo=()=>AnswerShaders("low")};
        if(_modal is{No:not ""})_modal.Under=_shaderModal;else _modal=_shaderModal;   // (not over "Stop the build?")
        _shaderTimer?.Stop();_shaderTimer=new(){Interval=TimeSpan.FromMilliseconds(500)};_shaderTimer.Tick+=(_,_)=>TickShaderQuestion(DateTime.UtcNow);_shaderTimer.Start();
        InvalidateVisual();
    }
    void AnswerShaders(string? answer)   // (null: the setup is over, nobody waits for it any more)
    {
        _shaderTimer?.Stop();_shaderTimer=null;
        if(_shaderAsk==null)return;   // (once)
        _shaderAsk=null;var asked=_shaderModal!;_shaderModal=null;
        if(_modal==asked)_modal=asked.Under;else if(_modal?.Under==asked)_modal.Under=asked.Under;
        if(answer!=null)InputRequested?.Invoke(answer);
        TellLate();UpdateNativeControls();InvalidateVisual();
    }
    internal void TickShaderQuestion(DateTime now)
    {
        if(_shaderAsk==null)return;
        int left=_shaderAsk.Left(now);
        if(left==0){Log("No answer about the shaders: Low.");AnswerShaders(ShaderQuestion.Unanswered);return;}
        _modal??=_shaderModal;   // (another page was opened, and the player goes on)
        string wait=ShaderWait(left);if(_shaderModal!.Small!=wait){_shaderModal.Small=wait;InvalidateVisual();}
    }
    bool _stopping,_halted;   // (the player's own stop: under way, and done. It is not an error)
    /// <summary>(0.6.5, two PCs) PowerShell's exit code when the script it is to run is not there: an antivirus took it away a moment before</summary>
    const int ScriptGone=unchecked((int)0xFFFD0000);
    /// <summary>the player stops the build: said at once, as ending its programs can take a moment</summary>
    public void StoppingInstall() { if(!_running||_stopping)return;_stopping=true;UpdateNativeControls();InvalidateVisual(); }
    public void EndInstall(int exit)
    {
        AnswerShaders(null);ContainerOver();_modal=null;_toldLate.Clear();_running=false;_jobEnd=SteadyClock.UtcNow;_setupEndAt=Now;_succeeded=exit==0&&_doneOk!=false&&Installed;_failedBefore=!_succeeded;_halted=!_succeeded&&exit==130;_stopping=false;_shadersStopped=false;SetupWaits=_succeeded&&_jobKind=="install"&&!_jobDry&&ShaderGate()!=null;if(!SetupWaits)Sound(_succeeded?MenuSound.Land:_halted?MenuSound.Back:MenuSound.Bump);   // (MenuSounds.cs; SetupWaits: SetupMenu.cs)
        foreach(var step in _steps.Where(s=>s.State=="run"))SetStepState(step,_succeeded?"done":_halted?"stop":"fail",null,"");
        _errShown=_succeeded||_halted?"":SetupTrouble();   // (SetupProgressArtwork.cs)
        if(_halted){_errHint="";if(!_noContainer)_errMsg="";}else if(!_succeeded&&_errMsg=="")_errMsg=exit==ScriptGone?OpenSmash.Core.Antivirus.Advice.Replace("{0}","tools\\install_opensmash.ps1"):exit!=0?$"Setup stopped (exit {exit}). See the log, fix the problem, then resume.":Unfinished();
        _status=_succeeded?"The game is built. Press Continue to open the launcher.":_errMsg;InvalidateVisual();
    }
    // the build prints its bar again and again ("[####----]  40%  about 25 min left  (...)"): the log keeps the newest, and the footer has only the words, as the page has a bar
    static readonly System.Text.RegularExpressions.Regex ConsoleBar=new(@"^\s*\[[#-]{8,}\]\s*\d+%\s*");   // (not Compiled: that costs every start more than it saves in a build)
    static string WithoutBar(string line)
    {
        string words=ConsoleBar.Replace(line,"");
        return words.Length>0&&words!=line?char.ToUpperInvariant(words[0])+words[1..]:line;
    }
    void Log(string text) { _logAt++;if(_log.Count>0&&ConsoleBar.IsMatch(text)&&ConsoleBar.IsMatch(_log[^1]))_log.RemoveAt(_log.Count-1);_log.Add(text);if(_log.Count>3000)_log.RemoveRange(0,500); }
    Step? GetStep(string id)=>_steps.FirstOrDefault(s=>s.Id==id);
    static string Str(JsonElement e,string name)=>e.ValueKind==JsonValueKind.Object&&e.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
    static double? Num(JsonElement e,string name)=>e.ValueKind==JsonValueKind.Object&&e.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetDouble(out double n)?n:null;
    static bool? Bool(JsonElement e,string name)=>e.ValueKind==JsonValueKind.Object&&e.TryGetProperty(name,out var v)&&v.ValueKind is JsonValueKind.True or JsonValueKind.False?v.GetBoolean():null;
    static float Clamp01(float v)=>Math.Clamp(v,0,1);
    // (in a very narrow window the least a thing needs can be more than it may have: then it is what it may have. Math.Clamp ends the launcher there)
    static float Within(float v,float least,float most)=>Math.Min(Math.Max(v,least),most);
    // (a sixth of the times given: a page is there by the time the band has passed over it, PageWipe.cs)
    float Up(float t,float delay,float dur=.8f)=>ArtworkTheme.Ease(Clamp01((t*6-delay)/dur));
    Color A(Color c)=>ArtworkTheme.Fade(c,_alpha);
    static Color White(int alpha)=>Color.FromArgb(Math.Clamp(alpha,0,255),255,255,255);
    // (with the keys or a pad the choice moves at once, as the game's; a pointer's fades)
    float Hov(string id,bool on) {if(on)_hovOn.Add(id);if(_keys){if(on)return _hov[id]=1;_hov.Remove(id);return 0;}if(!_hov.TryGetValue(id,out float value)){if(!on)return 0;_hov[id]=0;return 0;}return value;}
    float Press(string id)=>_pressed==id?1:0;
    Font FB(float px,bool bold=false)=>Fnt(bold?2:1,px);
    Font FH(float px)=>Fnt(6,px);
    Font FM(float px,bool bold=false)=>Fnt(bold?4:3,px);
    void AddHit(string id,float x,float y,float w,float h)=>_hits.Add((id,new(x,y,w,h)));
    void Hit(string id,float x,float y,float w,float h)=>AddHit(id,x,y,w,h);
    /// <summary>where Back and Esc go from a page</summary>
    string ParentView=>_view switch{"mods" or "mods_browser" or "setup_modding" or "presets" or DownloadsPage=>ModsHome,"rooms"=>"settings","friends_blocked"=>"friends","replay"=>"profile",_=>"play"};
}
