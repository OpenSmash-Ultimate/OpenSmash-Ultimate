using System.Net.Http;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using OpenSmash.Core;
using OpenSmash.Visuals;

namespace OpenSmash;

public sealed partial class MainWindow : Window
{
    public ClassicSurface Surface { get; } = new();
    Project? _project;
    CancellationTokenSource? _installerCancel;
    StreamWriter? _installerInput;
    bool _closeAfterInstall;
    readonly bool _backgroundActions;
    readonly SemaphoreSlim _modStatusGate=new(1,1);
    static readonly HttpClient Http=new(new HttpClientHandler{MaxAutomaticRedirections=8}) {Timeout=TimeSpan.FromSeconds(20)};

    public MainWindow(string[] args,string? launcherDirectory=null,bool enableBackgroundActions=true)
    {
        _backgroundActions=enableBackgroundActions;StartTimes.Mark("surface");
        Title=Updater.WindowTitle("OpenSmash");WindowDecorations=Avalonia.Controls.WindowDecorations.None;CanResize=true;MinWidth=640;MinHeight=360;
        Background=Avalonia.Media.Brush.Parse("#050505");Width=1440;Height=810;
        WindowStartupLocation=WindowStartupLocation.CenterScreen;Content=Surface;
        InitializeWindowsChrome();MacMenu.ForWindow(this,()=>{if(!Surface.IsInstaller&&!Surface.HasPrompt&&!Surface.StartingGame&&!Surface.GameRunning)Surface.Navigate("settings");},MinimizeWindow);
        Surface.ShadersPending=()=>_project?.IsBuilt==true&&(ShadersByHand||Shaders() is {Now:ShaderGate.Phase.Failed});
        Surface.ShadersAtWork=()=>_shaderCancel!=null;
        Surface.RendererChanged+=ShadersOfAnotherRenderer;Surface.SaveDiskChanged=SaveDiskTurned;
        InitializeProgress();
        if(enableBackgroundActions)WatchShaders();   // (MainWindow.ShaderGate.cs)
        if(enableBackgroundActions)Surface.ActionRequested+=async id=>await Action(id);
        Surface.DragRequested+=e=>
        {
            // Windows runs the move loop inside BeginMoveDrag: fit once on release, not while crossing monitors.
            _moving=OperatingSystem.IsWindows();try{BeginMoveDrag(e);}finally{if(_moving){_moving=false;FitToScreen();}}
        };
        Surface.ResizeRequested+=(edge,e)=>{_sizing=edge;if(OperatingSystem.IsMacOS())SizeByHand(edge,e);else BeginResizeDrag(edge,e);};
        ScalingChanged+=(_,_)=>{if(!_moving)Dispatcher.UIThread.Post(FitToScreen);};
        if(OperatingSystem.IsWindows())Win32Properties.AddWndProcHookCallback(this,KeepAspectWhileSizing);
        else if(OperatingSystem.IsMacOS())Resized+=(_,e)=>{if(e.Reason==WindowResizeReason.User)Dispatcher.UIThread.Post(KeepAspect);};
        else KeepAspectAfterSizing();
        if(enableBackgroundActions)Surface.RegionChangedRequested+=()=>_=RegionChanged();   // (MainWindow.Discord.cs)
        if(enableBackgroundActions){Surface.MarketplaceMessage+=async message=>await MarketplaceMessage(message);Surface.MarketplaceEarly=true;}
        Surface.InputRequested+=answer=> {try{_installerInput?.WriteLine(answer);}catch(IOException error){Surface.Alert("Input failed",error.Message);} };
        Closing+=(_,e)=>
        {
            // (the PC shuts down with a game open or starting: the launcher is hidden behind it, and its "no" would hold Windows up without a word to be seen)
            if(e.CloseReason==WindowCloseReason.OSShutdown&&(Surface.GameRunning||Surface.StartingGame)&&!Surface.OperationRunning)return;
            if((_startStop!=null||_arenaStarting)&&Surface.StartingGame&&Surface.StartCanStop){e.Cancel=true;_closeAfterStart=true;StopStart();}   // (nothing of a start is left behind: MainWindow.Play.cs)
            else if(Surface.GameRunning&&!Surface.StartingGame){e.Cancel=true;Surface.Alert("Close the game","Close the game before exiting the launcher.");}
            else if(_bootstrapCancel!=null){e.Cancel=true;Surface.Confirm("Cancel the download?","The project will be left untouched. You can download again later.",()=>{_closeAfterBootstrap=true;CancelDownload();},"Stop","Keep going");}
            else if(Surface.IsInstalling){e.Cancel=true;Surface.Confirm("Stop the build?","Nothing that finished is lost. The next start goes on from where it stopped.",()=>{_closeAfterInstall=true;StopInstall();},"Stop","Keep going");}
            else if(_hdrCancel!=null){e.Cancel=true;Surface.Confirm("Stop and close?","HDR isn't ready yet. What it already downloaded is kept for next time.",()=>{if(_hdrCancel==null){Close();return;}_closeAfterHdr=true;HdrStop();},"Stop","Keep going");}
            else if(_pythonStop is { } python)python.Cancel();
            else if(_closeAfterBuild&&_buildStop==null){}   // (the game's build was stopped: BuildStoppableDone)
            else if(_buildStop!=null){e.Cancel=true;StopAsked(StopAsker(_closeButton,e.CloseReason,e.IsProgrammatic));Surface.Confirm("Stop the build?","Nothing that finished is lost. The next start goes on from where it stopped.",StopBuildAndClose,"Stop","Keep going");}
            else if(Surface.OperationRunning&&_closingAnyway){}   // (the mod's install was stopped and cleared away: below)
            else if(Surface.OperationRunning&&_modStop!=null){e.Cancel=true;Surface.Confirm("Not done yet","Closing now stops this. What is half done is cleared away, and your other mods stay as they are.",()=>_=CloseAnyway(),"Close anyway","Wait");}
            else if(Surface.OperationRunning){e.Cancel=true;Surface.Alert("Not done yet","Wait until this is done, then close the launcher.");}
        };
        Opened+=(_,_)=>
        {
            if(_opened)return;   // (it comes with every Show, so after every game too: only the first one is the launcher's start)
            StartTimes.Mark("opened");
            Surface.StartEntrance();
            _opened=true;
            if(enableBackgroundActions){OpeningBegins();_=AfterStoppedJob();_=GameSoundsStart();Surface.OnceOpen(()=>{if(_closed)return;DropOldLauncher();CommunityStart();if(_project!=null)ArenaInit(_project.Root);_=TidyReports();BetaAtStart();});}
            Surface.Focus();
            OpenAtSize();   // (MainWindow.Size.cs)
        };
        Closed+=(_,_)=>{_closed=true;_modQueueLook?.Stop();DisposeProgress();KeepSize();_=_fileCheckCancel?.CancelAsync();ArenaClosed();CommunityStop();Surface.CancelChangePrompt();_shaderCancel?.Cancel();_store?.Cancel();};
        if(enableBackgroundActions)Activated+=(_,_)=>{if(_opened)_=CheckExternalChanges();};
        if(enableBackgroundActions){Surface.FilesChosen=()=>Dispatcher.UIThread.Post(()=>_=LookAtFiles());Activated+=(_,_)=>LookAgain();}   // (MainWindow.FileCheck.cs)
        if(enableBackgroundActions)Activated+=(_,_)=>_=ArenaLook();   // (installed, updated or started by SSBU Arena itself meanwhile)
        Activated+=(_,_)=>Surface.InvalidateVisual();   // (Pace.cs)
        if(enableBackgroundActions){Surface.FollowSystemMotion();Activated+=(_,_)=>Surface.FollowSystemMotion();}   // (Calm.cs)
        Activated+=(_,_)=>Surface.NewsReadReload();   // (the game's own news may have marked some read)
        Activated+=(_,_)=>Surface.ReloadSettingsIfChanged();   // (the game's Esc menu or an editor changed the settings files: SettingsDefinitions.cs)
        string? root=null;int at=Array.IndexOf(args,"--project");if(at>=0&&at+1<args.Length)root=args[at+1];
        try
        {
            if(args.Contains("--first-run"))root=null;
            else root??=Project.AtLauncherLocation(launcherDirectory??AppContext.BaseDirectory)
                ??(enableBackgroundActions&&!OperatingSystem.IsWindows()?WindowsStart.FindInstall(launcherDirectory??AppContext.BaseDirectory):null);   // (Windows: WindowsStart.cs, before the window)
            if(root!=null)SetProject(root,args.Contains("--installer"));
        }
        catch(Exception error){Surface.Alert("Could not open project",error.Message);}
        StartTimes.Mark("window");
        if(_project==null)
        {
            Surface.ShowFirstRun(DefaultBootstrapParent());
            if(root==null&&!args.Contains("--first-run")&&WindowsStart.GoneInstall() is { } gone)AskGone(gone);
        }
        else if(!_project.IsBuilt&&Core.GameFiles.AwayFolder(_project) is { } away)Surface.Alert("Game files not found",AwayText(away));   // (not an install to begin again: MainWindow.Play.cs)
        if(args.Contains("--play")&&_project?.IsBuilt==true)Opened+=async(_,_)=>{if(!_playAsked){_playAsked=true;await Action("play");}};   // (not again after the game; as the button: the start-up check of the mods is on by now, and Play() alone would leave without a word)
    }

    bool _playAsked;
    bool _moving;
    // A monitor with other scaling keeps the size in DIPs, so the window can grow past that screen.
    void FitToScreen()
    {
        if(_closed||OwnScreen() is not { } screen)return;LeastFor(screen);if(WindowState!=WindowState.Normal)return;
        double scale=RenderScaling;var now=new PixelRect(Position,PixelSize.FromSize(ClientSize,scale));
        var fit=FitToArea(now,screen.WorkingArea);if(fit==now)return;
        _fitted=fit.Width/scale;Width=fit.Width/scale;Height=fit.Height/scale;Position=fit.Position;
    }
    internal static PixelRect FitToArea(PixelRect window,PixelRect area)
    {
        if(window.Width<=area.Width&&window.Height<=area.Height)return window;
        int h=(int)(area.Height*.88),w=(int)(h*16d/9);
        if(w>area.Width*.94){w=(int)(area.Width*.94);h=(int)(w*9d/16);}
        int x=Math.Clamp(window.X+(window.Width-w)/2,area.X,area.Right-w),y=Math.Clamp(window.Y+(window.Height-h)/2,area.Y,area.Bottom-h);
        return new PixelRect(x,y,w,h);
    }
    // Linux: the desktop sizes the window and never says that a player did it, or when they are done. So the shape is put right once a
    // drag on the window's own edge has rested, and only then: a half of the screen, or a tile, that the desktop gave it stays.
    WindowEdge? _sizing;
    void KeepAspectAfterSizing()
    {
        var rest=new DispatcherTimer{Interval=TimeSpan.FromMilliseconds(250)};
        rest.Tick+=(_,_)=>
        {
            rest.Stop();if(_closed||WindowState!=WindowState.Normal)return;
            if(_sizing is WindowEdge.North or WindowEdge.South){double w=Math.Round(ClientSize.Height*16/9);if(Math.Abs(w-ClientSize.Width)>2)Width=Math.Max(w,MinWidth);}
            else if(_sizing!=null)KeepAspect();
        };
        Resized+=(_,_)=>{if(_sizing==null)return;rest.Stop();rest.Start();};
        Closed+=(_,_)=>rest.Stop();
        AddHandler(PointerMovedEvent,(_,e)=>{if(!rest.IsEnabled&&!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)_sizing=null;},Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }
    // macOS: Avalonia's BeginResizeDrag does nothing there. The window follows the pointer itself, in its own shape.
    void SizeByHand(WindowEdge edge,Avalonia.Input.PointerPressedEventArgs press)
    {
        PixelPoint At(Avalonia.Input.PointerEventArgs e)=>Surface.PointToScreen(e.GetPosition(Surface));
        var from=At(press);var (size,place,scale)=(ClientSize,Position,DesktopScaling);var pointer=press.Pointer;pointer.Capture(Surface);
        void Move(object? sender,Avalonia.Input.PointerEventArgs e)
        {
            if(e.Pointer!=pointer)return;
            var to=At(e);var now=Sized(size,edge,(to.X-from.X)/scale,(to.Y-from.Y)/scale,MinWidth);
            (Width,Height)=(now.Width,now.Height);
            // (what is not dragged stays where it is: the right edge while the left one moves, the bottom while the top does)
            int x=edge is WindowEdge.West or WindowEdge.NorthWest or WindowEdge.SouthWest?(int)Math.Round((size.Width-now.Width)*scale):0;
            int y=edge is WindowEdge.North or WindowEdge.NorthWest or WindowEdge.NorthEast?(int)Math.Round((size.Height-now.Height)*scale):0;
            if(x!=0||y!=0||Position!=place)Position=new PixelPoint(place.X+x,place.Y+y);
        }
        void End(object? sender,Avalonia.Input.PointerCaptureLostEventArgs e)
        {
            Surface.RemoveHandler(PointerMovedEvent,(EventHandler<Avalonia.Input.PointerEventArgs>)Move);Surface.PointerCaptureLost-=End;
        }
        Surface.AddHandler(PointerMovedEvent,(EventHandler<Avalonia.Input.PointerEventArgs>)Move,Avalonia.Interactivity.RoutingStrategies.Tunnel);Surface.PointerCaptureLost+=End;
    }
    /// <summary>the size after an edge was dragged by so much, always 16:9; a corner follows the way that makes it larger</summary>
    internal static Avalonia.Size Sized(Avalonia.Size was,WindowEdge edge,double dx,double dy,double least)
    {
        double across=edge is WindowEdge.West or WindowEdge.NorthWest or WindowEdge.SouthWest?-dx:edge is WindowEdge.North or WindowEdge.South?double.NegativeInfinity:dx;
        double down=edge is WindowEdge.North or WindowEdge.NorthWest or WindowEdge.NorthEast?-dy:edge is WindowEdge.West or WindowEdge.East?double.NegativeInfinity:dy;
        double w=Math.Max(least,Math.Round(was.Width+Math.Max(across,down*16/9)));return new Avalonia.Size(w,Math.Round(w*9/16));
    }
    void KeepAspect()
    {
        if(_closed||WindowState!=WindowState.Normal)return;
        double h=Math.Round(ClientSize.Width*9/16);if(Math.Abs(h-ClientSize.Height)>1)Height=h;
    }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct Win32Rect{public int Left,Top,Right,Bottom;}
    [System.Runtime.InteropServices.DllImport("user32.dll")]static extern bool GetWindowRect(IntPtr hwnd,out Win32Rect rect);
    [System.Runtime.InteropServices.DllImport("user32.dll")]static extern bool GetClientRect(IntPtr hwnd,out Win32Rect rect);
    IntPtr KeepAspectWhileSizing(IntPtr hwnd,uint message,IntPtr edge,IntPtr rectPointer,ref bool handled)
    {
        const uint WM_SIZING=0x0214;if(message!=WM_SIZING||!GetWindowRect(hwnd,out var outer)||!GetClientRect(hwnd,out var inner))return IntPtr.Zero;
        var rect=System.Runtime.InteropServices.Marshal.PtrToStructure<Win32Rect>(rectPointer);
        int frameW=outer.Right-outer.Left-inner.Right,frameH=outer.Bottom-outer.Top-inner.Bottom;
        rect=SizeWithAspect(rect,(int)edge,frameW,frameH);
        System.Runtime.InteropServices.Marshal.StructureToPtr(rect,rectPointer,false);handled=true;return new IntPtr(1);
    }
    // WMSZ_ edges: 1 left, 2 right, 3 top, 4 top-left, 5 top-right, 6 bottom, 7 bottom-left, 8 bottom-right.
    static Win32Rect SizeWithAspect(Win32Rect r,int edge,int frameW,int frameH)
    {
        int w=r.Right-r.Left-frameW,h=r.Bottom-r.Top-frameH;
        if(edge is 3 or 6)w=(int)Math.Round(h*16d/9);else h=(int)Math.Round(w*9d/16);
        if(edge is 1 or 4 or 7)r.Left=r.Right-w-frameW;else r.Right=r.Left+w+frameW;
        if(edge is 3 or 4 or 5)r.Top=r.Bottom-h-frameH;else r.Bottom=r.Top+h+frameH;
        return r;
    }

    void SetProject(string root,bool forceInstaller=false)
    {
        _project=new Project(root,Project.CurrentPlatform);ProjectLayout.Normalize(_project.Root);
        LauncherCrash.Root=_project.Root;   // (v0.5.5: where launcher_crash.log goes)
        // (an online_server.txt without a line: the official lobby, the default - OpenSmash.Core.OnlineSettings)
        if(_backgroundActions)OpenSmash.Core.OnlineSettings.EnsureLine(_project.ConfigFile("online_server.txt"));
        Surface.SetProject(_project,forceInstaller);
        if(_opened&&_backgroundActions){_=CheckExternalChanges(atBoot:true);CommunityStart();ArenaInit(_project.Root);BetaAtStart();}   // (CommunityStart: MainWindow.Discord.cs)
    }
    Project RequireProject()=>_project??throw new InvalidOperationException("Choose an OpenSmash project folder first.");
    /// <summary>OpenSmash is on this PC, but not where it was: said before anyone installs it a second time (Bootstrap.cs)</summary>
    void AskGone(string folder)=>Surface.Confirm("OpenSmash can't be found",OpenSmash.Launcher.UiLocale.Format("OpenSmash is installed in {0}, but that folder can't be found now. If it is on another drive, connect it and open OpenSmash again. If you moved it, choose the folder it is in now. You can also install it again from the start.",folder),
        ()=>_=Action("project:choose"),"Choose folder","Install again",main:true);
    async Task ChooseProject()
    {
        if(await PickFolder("Choose OpenSmash project","Use existing copy",file:Path.Combine("config","version.ini"),found:"OpenSmash found") is not { } folder)return;
        if(ChosenFolders.OpenSmash(folder) is { } own){SetProject(own);RememberInstall(own);}else Surface.Alert("No OpenSmash here","Choose the folder that OpenSmash is in.");
    }
    async Task Action(string id)
    {
        try
        {
            if((_checkingChanges||_openingHolds)&&id is "play" or "hdr:play" or "hdr:skip" or "room:host" or "room:join" or "arena:play" or "arena:offline")
            {   // (pressed during the look for an update, or at the mods folder: it goes on after it, and is seen to have been pressed)
                _playQueued=id;if(id=="play"&&!Surface.HasPrompt&&!Surface.OperationRunning)Surface.StartingGame=true;return;
            }
            // (Mods' own look at the folder as it opens: Browse mods and Plugins open meanwhile. It took their press away unseen)
            if((_checkingChanges||_playPreflight)&&!(!_playPreflight&&id is "act:browse" or "act:setup")&&id is not ("close" or "min" or "max" or "arena:cancel" or "hdr:cancel" or "play:stop"))return;
            switch(id)
            {
                case "close":_closeButton=true;try{Close();}finally{_closeButton=false;}break;
                case var community when community.StartsWith("community:"):await CommunityAction(community);break;   // (MainWindow.Discord.cs)
                case var arena when arena.StartsWith("arena:"):await ArenaAction(arena);break;   // (MainWindow.Arena.cs)
                case "min":MinimizeWindow();break;
                case "max":WindowState=WindowState==WindowState.Maximized?WindowState.Normal:WindowState.Maximized;break;
                case "newsagain":if(!_newsAsked)_=NewsRefresh();break;   // (the News page after a failed fetch)
                case "newslink":if(Surface.NewsLink.Length>0)Commands.OpenPath(Surface.NewsLink);break;   // (the News page's button)
                case "project:ready":await CheckExternalChanges(atBoot:true);break;
                case "project:choose":await ChooseProject();break;
                case "bootstrap:browse":await ChooseBootstrapParent();break;
                case "bootstrap:download":await DownloadProject();break;
                case "bootstrap:cancel":
                    if(_bootstrapCancel is{IsCancellationRequested:false})Surface.Confirm("Cancel the download?","The project will be left untouched. You can download again later.",CancelDownload,"Stop","Keep going");break;
                case "play":await Play();break;
                case "play:stop":StopStart();break;   // (MainWindow.Play.cs)
                case "room:host":case "room:join":await StartRoom(host:id=="room:host");break;   // (the private room's menu: MainWindow.HostJoin.cs)
                case "room:playing":PresenceStop();break;   // (the Yuzu room's game shows its own, as Play's does)
                case "room:over":PresenceStart();break;
                case var hdr when hdr.StartsWith("hdr:"):await HdrAction(hdr);break;   // (the Play page's HDR card: MainWindow.Hdr.cs)
                case "settings:shaders":if(ShadersByHand)await CompileShaders("medium");else RetryShaders();break;
                case "settings:game":Surface.Navigate("setup");break;   // the build re-reads the game folder's DLC; finished steps are skipped
                case "shaders:why":ShowShaderFailure();break;
                case "pick:game":case "pick:keys":case "pick:firmware":
                    bool keys=id=="pick:keys";
                    if(await PickFolder(keys?"Choose the folder with your keys":id=="pick:game"?"Choose the folder with your game files":"Choose the folder with your firmware",keys?"Keys":id=="pick:game"?"Game files":"Firmware",Surface.FolderOf(id[5..]),keys?"prod.keys":id=="pick:game"?GameFileNames:"*.nca",keys?"prod.keys found":id=="pick:game"?"Game files found":"Firmware found",keys?KeyPlaces():[]) is { } folder)Surface.SetFolder(id[5..],folder);break;
                case "clear:firmware":Surface.SetFolder("firmware","");break;
                case "act:check" when Surface.IsInstaller:await CheckFiles();break;
                case "act:install":case "act:resume":await Install();break;
                case "act:stop":Surface.Confirm("Stop the build?","Nothing that finished is lost. You can resume from this screen.",StopInstall,"Stop","Keep going");break;
                case "act:logs":
                    string log=RequireProject().PathIn("build","logs");Directory.CreateDirectory(log);Commands.OpenPath(log);break;
                case "mods:refresh":await CheckExternalChanges();break;   // (Mods was opened: a question answered with Later comes again when there is something new, and with Play, not with every visit)
                case "act:refresh":await CheckExternalChanges(force:true);break;
                case "act:open":Commands.OpenPath(RequireProject().PathIn("mods"));break;
                case "act:setup":Surface.Navigate("setup_modding");if(!_checkingChanges)await RefreshMods();break;   // (else the look reads them)
                case "act:browse":Surface.Navigate("mods_browser");Surface.EnsureMarketplace();break;
                case "act:check":await CheckMods();break;
                case "act:share":Surface.ShowSharePrompt();break;
                case "mods:set":await ModCommand(Surface.ModWanted.On?"enable":"disable",Surface.ModWanted.Names);break;   // (a mod's switch: ModsArtwork.cs)
                case "mods:copycode":await CopyModCode();break;
                case "mods:pastecode":await PasteModCode();break;
                case "mods:export":await ShareModList(true);break;
                case "mods:import":await ShareModList(false);break;
                case "mods:stop":StopMod();break;   // (the Downloads page)
                case "mods:update":await UpdateMods();break;   // (ModLists.cs)
                case "act:add":await AddLocalMod();break;
                case "setup_start":case "setup_again":
                    Surface.PluginActivity(true);
                    try{await ModCommand("fetch",id=="setup_again"?["--again"]:[]);Surface.PluginActivity(false);}
                    catch(Exception error)
                    {   // (the page says it in words; elsewhere a box does)
                        string cause=FetchError(error.Message),why=PlainCause(cause);
                        if(why!=cause)Surface.PluginActivity(true,cause);   // (for the log)
                        Surface.PluginActivity(false,why,true);
                        if(Surface.CurrentView!="setup_modding")Surface.Alert("Download stopped",why);
                    }break;
                case "setup_add":await AddPluginFiles();break;
                case "act:remove":
                    string[] names=Surface.SelectedModNames;if(names.Length>0)Surface.Confirm(names.Length==1?"Remove mod?":"Remove mods?",OpenSmash.Launcher.UiLocale.Format("Remove {0} from your mods?",string.Join(", ",names)),async()=>{try{await ModCommand("remove",names);}catch(Exception error){Surface.Alert("Could not remove",error.Message);}},"Remove");break;
                case "act:build":await BuildGameOrPlugins();break;
                case "act:rebuild":
                    string rebuild=await Surface.ShowRebuildPrompt();
                    if(rebuild=="build")await BuildGameOrPlugins();else if(rebuild=="refresh")await ModCommand(rebuild);break;
                case "settings:remap":Surface.Navigate("remap");break;   // the controller page (Visuals/ControllerArtwork.cs)
                case "settings:pads":
                    string pads=RequireProject().ConfigFile("controllers.ini");if(!File.Exists(pads))File.WriteAllText(pads,"[general]\nkeyboard_player = 1\nbackground = 1\n");Commands.OpenPath(pads);break;
                case "update:check":await CheckUpdates();break;
                case "update:apply":await ApplyUpdate();break;
                case "update:build":AskRebuildAll();break;   // Maintenance.cs
                case "update:report":ReportProblem();break;   // Maintenance.cs
                case "storage:shaders":AskRebuildShaders();break;   // MainWindow.ShaderGate.cs
                case "dlc:files":case "dlc:folder":await DlcAdd(folder:id=="dlc:folder");break;   // MainWindow.Dlc.cs
                case "storage:refresh":Surface.SetStorageResult(await Python("data_location.py"));break;
                case "storage:own_copy":await MakeOwnCopy();break;
                case "storage:move":
                    if(await PickFolder("Choose where the game's files go","Move game files") is { } target)Surface.Confirm("Move game files?",OpenSmash.Launcher.UiLocale.Format("Move the game's files to {0}? Close the game first. This can take a while.",target),()=>_=MoveStorage(target),"Move");break;   // Maintenance.cs
                default:
                    if(id.StartsWith("modfolder:"))
                    {   // (deleted by hand since the list was read: opening it would do nothing, or show another folder)
                        string mod=RequireProject().PathIn("mods",id[10..]);
                        if(Directory.Exists(mod))Surface.OpenOrSay(mod);else Surface.Alert("Could not open this",mod);
                    }
                    if(id.StartsWith("modvariant:"))await ModCommand("enable",[id[11..]]);
                    break;
            }
        }
        catch(OperationCanceledException) when(_userStoppedBuild&&!_closeAfterBuild){_userStoppedBuild=false;}
        catch(Exception error){Surface.Alert("Something went wrong",error.Message.Length<300?PlainCause(error.Message):error.Message);}
    }

    bool _blockAsked;
    // Closing every program of a build, or clearing away an unpacked download, takes a moment: not on the window's thread.
    void StopInstall() { if(_installerCancel is not { } cancel)return;Surface.StoppingInstall();_=cancel.CancelAsync(); }
    void CancelDownload() { if(_bootstrapCancel is not { } cancel)return;Surface.CancellingBootstrap();_=cancel.CancelAsync(); }
    async Task Install()
    {
        if(Surface.IsInstalling)return;
        var p=RequireProject();
        if(Surface.CheckingFiles){Surface.BuildWaits=true;await Task.WhenAny(_fileCheck,Task.Delay(15000));Surface.BuildWaits=false;if(_closed||Surface.IsInstalling)return;}   // (its answer is seconds away; Python's first set-up is the build's to do)
        if(Surface.FilesWrong){Surface.SayFilesWrong();return;}
        if(!Surface.CheckFolders()){Surface.Alert("Fix these folders","Choose your game files and keys. The line under each folder says what is missing.");return;}
        if(p.Platform==DesktopPlatform.Windows&&!Surface.AcceptLicense){Surface.Alert("License terms","Accept Microsoft's license terms in Options before installing the compiler, or install the build tools yourself first.");return;}
        if(Surface.AskForSpace())return;
        if(!_blockAsked&&p.Platform==DesktopPlatform.Windows&&SmartAppControl.On(SmartAppControl.State()))
        {   // (it stops the compiler hours into the build)
            Surface.Confirm("Smart App Control is on","It blocks programs it does not know, and with them the build and the game. Turn it off in Windows Security, under App & browser control. Windows may not let you turn it on again without a reset.",()=>{_blockAsked=true;_=Action("act:install");},"Build anyway","Go back");return;
        }
        var options=new Commands.InstallOptions(Surface.GameFolder,Surface.KeysFolder,Surface.FirmwareFolder,Surface.Username,Surface.Jobs,
            Surface.Shortcuts,Surface.Firewall,true,Surface.Updates,Surface.AcceptLicense);
        if(!await KeepSaid(p)||Surface.IsInstalling)return;   // (said before the player could delete a file the game will need)
        Directory.CreateDirectory(p.PathIn("build","logs"));
        _buildBegins=true;try{await EndFileCheck();await EndStoring();await EndShaders();}finally{_buildBegins=false;}if(Surface.IsInstalling)return;   // (no await from here to BeginInstall)
        using var alone=OneSetup.Begin(p);
        if(alone==null){Surface.Alert("OpenSmash is being built already","Another launcher is building it in this folder. Go on there, or close it first.");return;}
        ChosenFolders.Keep(p,options.Game,options.Keys,options.Firmware,options.Name);
        FirstVolume.Write(p);   // (before anything of the setup starts the game, which writes its own 100)
        BetaStart(p,"install");   // (a pre-release's own data: MainWindow.BetaData.cs)
        Surface.BeginInstall();_installerCancel=new CancellationTokenSource();int exit=1;var awake=new KeepAwake();
        try
        {
            var environment=await WithReleaseTag(p,Commands.GuiEnvironment(p,options.Shortcuts,options.Firewall,shadersNext:true),firstBuild:!p.IsBuilt);
            void Line(string line){_beta?.Line(line);Dispatcher.UIThread.Post(()=>Surface.ReceiveInstallLine(line));}
            int ready=0;
            if(await OwnSources(p,options.Updates) is {} commit)
            {
                environment=new Dictionary<string,string>(environment){["OPENSMASH_UPDATE_COMMIT"]=commit};
                if(OldInstaller.SourcesFirst(p,commit,setup:true) is {} first)
                    ready=await ProcessRunner.Run(first,Line,_installerCancel.Token,logPath:p.PathIn("build","logs","sources_first.log"),environment:environment,started:alone.Runs);
            }
            exit=ready!=0?ready:await ProcessRunner.Run(Commands.Install(p,options),Line,_installerCancel.Token,
                logPath:p.PathIn("build","logs","installer_window.log"),inputReady:writer=>_installerInput=writer,
                environment:environment,started:alone.Runs);
            if(exit==0&&FirstSave.Needed(p))
            {   // (everything unlocked from the first start on: Core/FirstSave.cs. The setup has worked, whatever comes of it)
                Surface.SaveStep();
                try{Updater.Log(p.Root,await FirstSave.Make(p,_installerCancel.Token));}catch(OperationCanceledException){}
            }
            // (the shaders after it, with the bar at the bottom and Play shut until they are done: MainWindow.ShaderGate.cs)
        }
        catch(OperationCanceledException){exit=130;Surface.ReceiveInstallLine("Build stopped. Completed work is kept; press Resume to continue.");}
        catch(Exception error){Surface.ReceiveInstallLine("ERROR: "+error.Message);}
        finally{awake.Dispose();_installerInput=null;_installerCancel.Dispose();_installerCancel=null;Surface.EndInstall(exit);
            if(_beta!=null){var (wrong,step)=Surface.InstallFailureInfo();BetaOver(p,exit==0,exit,exit==130?"stopped":wrong,step,p.PathIn("build","logs","installer_window.log"));}
            if(!_closeAfterInstall&&!Surface.SetupWaits)AskForAttention();if(exit!=0&&exit!=130&&!_closeAfterInstall)ReportInstallStop(p,exit);Surface.SetProject(p);_=GameSoundsStart();if(_closeAfterInstall)Close();}
        if(exit==0){Shaders()?.Built();_=AskShaders();}
        if(exit==0&&!_closeAfterInstall)Surface.SayUnconfirmed();   // (after AskShaders: the shaders first, then the message)
        if(exit==0&&!_closeAfterInstall)Surface.SayKeep();
        if(exit==0&&!_closeAfterInstall)Surface.SayNoVulkan();
        if(exit==0&&!_closeAfterInstall)OfferSignIn();   // (MainWindow.Account.cs)
    }
    Task<string> Python(string script,params string[] args)=>Python(script,args,null);
    Task<string> Python(string script,string[] args,Action<string>? observe,CancellationToken cancellation)=>Python(script,args,observe,cancellation,null);
    async Task<string> Python(string script,string[] args,Action<string>? observe,CancellationToken cancellation=default,string? logPath=null)
    {
        var p=RequireProject();var output=new StringBuilder();int exit;
        if(BuildsGame(script,args.FirstOrDefault()??""))await EndShaders();
        if(ShaderGate.ChangesMods(script,args.FirstOrDefault()??"")||script is "data_location.py"&&args.Contains("--move"))await EndStoring();
        try{exit=await ProcessRunner.Run(new Command(p.Python,new[]{p.PathIn("tools",script)}.Concat(args).ToArray(),p.Root),line=>{output.AppendLine(line);observe?.Invoke(line);},cancellation,logPath:logPath);}
        finally{if(ShaderGate.ChangesMods(script,args.FirstOrDefault()??""))_gateBuild=true;}   // (however short it ran: MainWindow.ShaderGate.cs)
        if(exit!=0)throw new InvalidOperationException(output.Length>0?FetchError(output.ToString()):$"{script} failed (exit {exit}).");
        return output.ToString().Trim();
    }
    /// <summary>how long the state of the mods is waited for: it takes a second or two, and nothing in the launcher can be chosen meanwhile</summary>
    internal static TimeSpan ModStatusPatience=TimeSpan.FromSeconds(90);
    async Task RefreshMods()
    {
        if(_project==null)return;
        var project=_project;
        await _modStatusGate.WaitAsync();
        try
        {
            if(project!=_project||_closed)return;
            using var patience=new CancellationTokenSource(ModStatusPatience);string output;
            try{output=await Python("os_mods.py",["status","--no-fetch"],null,patience.Token);}
            catch(OperationCanceledException){throw new InvalidOperationException("The mods tool did not answer. Restart your PC if this happens again.");}
            string json=output.Split('\n').Last(l=>l.TrimStart().StartsWith('{'));
            using var document=JsonDocument.Parse(json);
            if(document.RootElement.TryGetProperty("error",out var error))throw new InvalidOperationException(error.GetString());
            if(project==_project&&!_closed){Surface.SetMods(json);await TellMarketplace(project);}
            try{string saved=Surface.SavedModsFile(project);Directory.CreateDirectory(Path.GetDirectoryName(saved)!);File.WriteAllText(saved,json);}
            catch(Exception saveError) when(saveError is IOException or UnauthorizedAccessException){}   // only a faster first paint is lost
        }
        finally{_modStatusGate.Release();}
    }
    /// <summary>why a tool stopped, without what else it wrote</summary>
    static string FetchError(string output)
    {
        string why=output.Trim();
        string? line=output.Split('\n').LastOrDefault(l=>l.StartsWith("RESULT "));
        if(line!=null)try{using var result=JsonDocument.Parse(line[7..]);if(result.RootElement.TryGetProperty("error",out var error))why=error.GetString()??why;}catch(JsonException){}
        return why;
    }
    // (mods.py names the file first: "Red Suit.zip: The file is damaged ...", a line for each)
    static string PlainCause(string why)=>string.Join("\n",why.Split('\n').Select(PlainLine).Distinct());
    static string PlainLine(string why)
    {
        if(OpenSmash.Launcher.UiLocale.Text(why) is var whole&&whole!=why)return whole;
        int at=why.LastIndexOf(": ",StringComparison.Ordinal);
        if(at>0&&OpenSmash.Launcher.UiLocale.Text(why[(at+2)..]) is var said&&said!=why[(at+2)..])return why[..(at+2)]+said;
        bool Says(params string[] signs)=>signs.Any(sign=>why.Contains(sign,StringComparison.OrdinalIgnoreCase));
        if(ClassicSurface.DriveFull(why))return "The drive is full. Free some space, then try again.";
        if(Says("WinError 32]","WinError 5]","being used by another process"))return "A file is in use. Close the game, then try again.";
        if(PcDate.Wrong(why))return PcDate.Advice;
        return Says("urlopen","timed out","getaddrinfo","Connection","SSL")?"Check your internet connection, then try again.":why;
    }
    // A mod being installed can be stopped by closing the launcher anyway: OpenSmash.Core/StoppedModJob.cs clears away what
    // that leaves, here and, where something was still held, at the next start before the mods are read.
    // The Downloads page stops one the same way, and the launcher stays open.
    CancellationTokenSource? _modStop;bool _closingAnyway,_modStopped;
    // The game being built again, after an update or for its plugins, takes minutes: closing the launcher stops it, asked first. What is
    // waiting to be built stays written down, so the next start asks for it again and goes on.
    CancellationTokenSource? _buildStop;bool _closeAfterBuild;
    CancellationToken BuildStoppable(){_buildCancelledByUser=false;_userStoppedBuild=false;_buildStop=new();StopAskedNoMore();return _buildStop.Token;}
    void StopBuildAndClose(){_closeAfterBuild=true;_stopQuestion.Stop();_stopBuild.Stop();if(_buildStop is not{} stop){Close();return;}Surface.SetOperationLabel("Stopping");_=stop.CancelAsync();}
    void BuildStoppableDone(){if(_buildCancelledByUser&&!_closeAfterBuild)_userStoppedBuild=true;_buildStop?.Dispose();_buildStop=null;_buildCancelledByUser=false;if(_closeAfterBuild&&!_closed)Close();}
    CancellationToken ModStoppable(string name="")
    {
        // (what an earlier one left has to go first: a new note would take it for mods that were there before)
        if(_project==null||!OpenSmash.Core.StoppedModJob.Clean(_project.Root)||!OpenSmash.Core.StoppedModJob.Begin(_project.Root,name:name))return default;
        _modStop=new();Surface.ModCanStop=true;return _modStop.Token;
    }
    void StopMod()
    {
        if(_modStop is not{} stop||_modStopped||_closingAnyway)return;
        _modStopped=Surface.ModStopping=true;Surface.SetOperationLabel("Stopping");_=stop.CancelAsync();
    }
    /// <summary>after the tool was ended: what it left goes, and the list shows what is there. Where a file is still held the note stays, and it is tried again before the next install and at the next start</summary>
    async Task ClearStoppedMod()
    {
        if(_project is not{} project)return;
        for(int i=0;i<5&&!_closingAnyway;i++){if(await Task.Run(()=>OpenSmash.Core.StoppedModJob.Clean(project.Root)))break;await Task.Delay(300);}
        if(_closingAnyway)return;   // (CloseAnyway goes on with it)
        _modStop?.Dispose();_modStop=null;
        try{await RefreshMods();}catch(Exception e) when(e is IOException or InvalidOperationException or JsonException){}
    }
    void ModStoppableDone(){_modStopped=false;if(_modStop==null||_closingAnyway)return;_modStop.Dispose();_modStop=null;if(_project!=null)OpenSmash.Core.StoppedModJob.End(_project.Root);}
    async Task CloseAnyway()
    {
        Surface.ModQueue.Clear();   // (nothing new begins)
        if(_modStop is not{} stop||_project is not{} project){Close();return;}
        _closingAnyway=true;Surface.SetOperationLabel("Stopping");
        try{stop.Cancel();}catch(AggregateException){}
        // (the tool and what it started are ended by now; Windows lets go of their files a moment later)
        for(int i=0;i<5;i++){if(await Task.Run(()=>OpenSmash.Core.StoppedModJob.Clean(project.Root)))break;await Task.Delay(300);}
        Close();
    }
    async Task AfterStoppedJob()
    {
        // (a note that is still there: the launcher was ended while a mod installed. Closed anyway, it cleared up and left none.)
        string? cut=null;
        if(_project is{} project&&OpenSmash.Core.StoppedModJob.Left(project.Root))try{cut=OpenSmash.Core.StoppedModJob.Name(project.Root);await Task.Run(()=>OpenSmash.Core.StoppedModJob.Clean(project.Root));}catch(Exception error) when(error is IOException or UnauthorizedAccessException){Updater.Log(project.Root,"a stopped mod install was not cleared away: "+error.Message);}
        _=Task.Run(()=>OpenSmash.Core.StoppedModJob.ClearOld());
        await CheckExternalChanges(atBoot:true);
        if(cut!=null&&!_closed&&!Surface.HasPrompt)Surface.Alert("Not installed",cut==""?OpenSmash.Launcher.UiLocale.Text("A mod wasn't installed: the launcher closed before it was done. Install it again from Browse mods."):OpenSmash.Launcher.UiLocale.Format("{0} wasn't installed: the launcher closed before it was done. Install it again from Browse mods.",cut));
    }
    /// <summary>a line of os_mods.py while it installs: how far it is and at what, for the strip along the window's bottom</summary>
    void ModProgress(string line,string name,int? trackedId)
    {
        if(System.Text.RegularExpressions.Regex.Match(line,@"^LOG percent (\d+)\s*$") is not{Success:true} said)return;
        int percent=Math.Clamp(int.Parse(said.Groups[1].Value),0,100);
        string step=OpenSmash.Launcher.UiLocale.Format(percent<85?"Downloading {0}":percent<92?"Unpacking {0}":"Adding {0} to the game",name);
        var job=Surface.ModNow;   // (a late line is not for the one that comes next)
        Dispatcher.UIThread.Post(()=>{if(Surface.OperationRunning&&Equals(Surface.ModNow,job)&&!_closingAnyway&&!_modStopped){Surface.SetOperationProgress(step,percent/100f);ProgressStep(trackedId,step,percent/100f);}});
    }
    async Task ModCommand(string command,string[]? names=null,bool refresh=true,string? title=null)
    {
        if(Surface.ModsRunning)throw new InvalidOperationException("Close the mod manager before changing mods here.");
        if(Surface.OperationRunning)throw new InvalidOperationException("Wait for the current mod operation to finish.");
        string opLabel=command switch {"fetch"=>"Downloading plugins","install"=>"Installing mods","add"=>"Adding mod","update"=>"Updating mods","remove"=>"Removing mods","build"=>"Updating plugins","refresh"=>"Refreshing plugins","apply"=>"Preparing mods","vanilla"=>"Preparing vanilla","switch"=>"Switching mods",_=>"Updating mods"};
        Surface.SetOperationLabel(opLabel);
        _modMutationVersion++;
        _gateLooks=!ShaderGate.ChangesMods("os_mods.py",command);   // (a start's own apply)
        Surface.OperationRunning=true;Surface.InvalidateVisual();
        using var alone=!_updateBusy&&command is "enable" or "disable" or "refresh" or "build" or "fetch" or "install" or "add" or "update"?WorksAlone():null;   // (plugins take minutes to build: WindowsChrome.cs. An update has its own around it)
        bool pluginJob=command is "enable" or "disable" or "refresh" or "build";
        if(pluginJob)Surface.PluginBuildActivity(true);
        bool installs=command is "install" or "add" or "update",ok=false,stopped=false;string outcome="";title??=OpenSmash.Launcher.UiLocale.Text("the mod");
        if(installs)Surface.ModBegins(new("","",char.ToUpper(title[0])+title[1..]));   // (the Downloads page shows it too)
        string jobKind=pluginJob||command=="fetch"?"plugins":"mods";
        string jobName=installs?char.ToUpper(title[0])+title[1..]:opLabel;
        string? logPath=_project?.PathIn("build","logs",jobKind=="plugins"?"plugin_build.log":"mods.log");
        var stop=installs?ModStoppable(jobName):command=="build"?BuildStoppable():default;
        Action? cancel=stop.CanBeCanceled?(installs?StopMod:command=="build"?StopBuildFromProgress:null):null;
        int trackedId=BeginTrackedJob(jobKind,jobName,logPath,cancel,opLabel);
        try
        {
        var result=ModResult(await Python("os_mods.py",new[]{command}.Concat(names??[]).ToArray(),line=>{ProgressLine(trackedId,line);if(command is "install" or "update")ModProgress(line,title,trackedId);if(line.StartsWith("LOG "))Dispatcher.UIThread.Post(()=>{string clean=line[4..];if(command=="fetch")Surface.PluginActivity(true,clean);if(pluginJob&&Surface.OperationRunning)Surface.PluginBuildActivity(true,clean);if(!installs&&!pluginJob&&!_closingAnyway&&!stop.IsCancellationRequested)ProgressStep(trackedId,clean);});},stop,logPath:logPath));   // (ModLists.cs)
        if(command=="enable"&&names!=null)new ModChanges(RequireProject()).Remember(names);
        if(command is "install" or "add" or "update"&&result.TryGetProperty("names",out var added))
            new ModChanges(RequireProject()).Remember(added.EnumerateArray().Select(n=>n.GetString()!).Where(n=>n!=null));
        (outcome,ok)=("Installed",true);
        if(refresh)await RefreshMods();
        if(command is "enable" or "install" or "add" or "update")_dismissedPluginState=PluginPromptState();
        }
        catch(Exception) when(installs&&_modStopped&&!ok){stopped=true;outcome="Stopped";await ClearStoppedMod();throw new ModStoppedException();}
        catch(OperationCanceledException) when(command=="build"&&_buildCancelledByUser){stopped=true;outcome="Stopped";if(!_closeAfterBuild)_userStoppedBuild=true;throw;}
        catch(Exception error)
        {
            if(!ok)outcome=PlainCause(FetchError(error.Message));
            if(command is "add" or "install" or "update" or "remove" or "enable" or "disable")   // (part of it may be done: the list shows what is there now)
                try{await RefreshMods();}catch(Exception e) when(e is IOException or InvalidOperationException or JsonException){}
            throw;
        }
        finally{EndTrackedJob(trackedId,ok?ProgressStatus.Done:stopped?ProgressStatus.Stopped:ProgressStatus.Failed,ok||stopped?"":outcome,recordUnseen:!installs);ModStoppableDone();if(installs)Surface.ModEnds(outcome,ok);if(pluginJob)Surface.PluginBuildActivity(false);if(!_closingAnyway)Surface.OperationRunning=false;_gateLooks=false;Surface.InvalidateVisual();if(command=="build")BuildStoppableDone();LookAtModQueue(NextMod);}
    }
    /// <summary>the player stopped it: nothing went wrong</summary>
    sealed class ModStoppedException:Exception;
}
