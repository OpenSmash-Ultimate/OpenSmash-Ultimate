using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using OpenSmash;
using OpenSmash.Core;

if (args.Contains("--native-window-check") || args.Contains("--native-taskbar-check")) { NativeWindowChecks.Run(args.Contains("--native-taskbar-check")); return; }

if (args.Contains("--process-fixture"))
{
    Console.WriteLine("stdout fixture");
    Console.Error.WriteLine("stderr fixture");
    Console.WriteLine(args[^1]);
    Environment.ExitCode = 7;
    return;
}
if(args.Contains("--input-fixture"))
{
    Console.WriteLine("PROMPT");Console.WriteLine(Console.ReadLine());Console.WriteLine(Environment.GetEnvironmentVariable("SSBU_GUI_INSTALL"));return;
}
if(args.Contains("--wait-fixture")){await Task.Delay(TimeSpan.FromSeconds(30));return;}
if(args.Length==3&&args[0]=="--game-launch-fixture")
{
    Console.WriteLine(args[2]);Console.WriteLine("RENDERER="+(Environment.GetEnvironmentVariable("SSBU_RENDERER")??"cleared"));Console.Error.WriteLine("[gfx] window ready (synthetic fixture)");
    var deadline=DateTime.UtcNow.AddSeconds(30);
    while(!File.Exists(args[1]+".release")&&DateTime.UtcNow<deadline)await Task.Delay(30);
    Console.WriteLine("after launcher handoff");File.WriteAllText(args[1],"survived");return;
}
if(args.Contains("--game-crash-fixture"))
{
    Console.WriteLine("[gfx] window ready");
    var deadline=DateTime.UtcNow.AddSeconds(30);
    while(!File.Exists(args[^1])&&DateTime.UtcNow<deadline)await Task.Delay(30);
    Console.Error.WriteLine("[error] synthetic renderer failure");Environment.ExitCode=23;return;
}
if(args.Contains("--ticket-fixture")){Console.Error.WriteLine("[gfx] window ready (synthetic fixture)");Console.WriteLine("TICKET_FILE="+Environment.GetEnvironmentVariable("SSBU_ONLINE_TICKET_FILE"));return;}
if(args.Contains("--game-fail-fixture")){Console.Error.WriteLine("synthetic startup failure");Environment.ExitCode=9;return;}

if(args.Length==1&&args[0]=="--source-info"){Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(BootstrapSource.Bundled()));return;}

if(args.Length==3&&args[0]=="--bootstrap-live")
{
    using var http=new System.Net.Http.HttpClient{Timeout=TimeSpan.FromMinutes(30)};
    var clock=System.Diagnostics.Stopwatch.StartNew();string phase="";
    var result=await new ProjectBootstrap(http).Install(args[1],BootstrapSource.Bundled(),new LauncherDeployment(Path.GetFullPath(args[2]),Project.CurrentPlatform),p=>
    {if(p.Phase!=phase||clock.ElapsedMilliseconds>1000){Console.WriteLine($"{p.Phase}: {p.Done} / {p.Total}");phase=p.Phase;clock.Restart();}},CancellationToken.None);
    Console.WriteLine("PASS live project download/extraction: "+result.ProjectFolder);
    Console.WriteLine("Installed launcher: "+result.Launcher);return;
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
    Console.WriteLine("PASS " + message);
}

string root = Path.Combine(Path.GetTempPath(), "OpenSmash desktop test ' & space " + Guid.NewGuid().ToString("N"));
// (v0.5.5) a setup error report made by a check is written beside the test's folders, never sent (SetupReportChecks.cs)
Environment.SetEnvironmentVariable(SetupReport.TestVariable,Path.Combine(root,"setup_report_test.json"));
Directory.CreateDirectory(Path.Combine(root, "runtime"));
Directory.CreateDirectory(Path.Combine(root, "tools"));
File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
try
{
    foreach (var platform in Enum.GetValues<DesktopPlatform>())
    {
        var p = new Project(root, platform);
        Check(!p.IsBuilt, $"{platform}: absent game is not reported ready");
        var play = Commands.Play(p, true);
        var offline = Commands.Play(p, false);
        Check(play.WorkingDirectory == root, $"{platform}: launches from project root");
        Check(play.Arguments.SequenceEqual(play.StartInfo().ArgumentList), $"{platform}: arguments preserve spaces and shell characters");
        Check(!play.Arguments.SequenceEqual(offline.Arguments), $"{platform}: offline has a distinct command");
        Check(Commands.Mods(p).Arguments.Contains(root), $"{platform}: mod manager uses selected tree");
        Directory.CreateDirectory(Path.GetDirectoryName(p.GameExecutable)!);
        File.WriteAllText(p.GameExecutable, "synthetic test fixture");
        Check(p.IsBuilt, $"{platform}: detects correct platform build");
        File.Delete(p.GameExecutable);
    }
    ChangeChecks.Tracker(root);
    // (v0.5.7) a copy on main after the release (an older installer took main) is offered the release, as on Windows;
    // main's channel and a git checkout keep "newer than main" up to date (stale_game 00183F10, 02-03/12)
    Check(MainWindow.UpdateDecision("v0.5.6","behind",0,false)==("available","OpenSmash v0.5.6 is available: this copy is not the release's sources.",1),"update: a copy ahead of the release is offered the release");
    Check(MainWindow.UpdateDecision("v0.5.6","diverged",3,false).State=="available","update: a copy on another line than the release is offered the release");
    Check(MainWindow.UpdateDecision("v0.5.6","ahead",4,false)==("available","A newer version is on GitHub: 4 new commit(s).",4),"update: a newer release, as before");
    Check(MainWindow.UpdateDecision("v0.5.6","identical",0,false).State=="uptodate","update: the release's own tree");
    Check(MainWindow.UpdateDecision("v0.5.6","behind",0,false,newer:true).State=="uptodate","update: a launcher newer than the release is never taken back to it");
    Check(MainWindow.UpdateDecision("main","behind",0,false).State=="uptodate","update: the main channel ahead of main: up to date, as before");
    Check(MainWindow.UpdateDecision("v0.5.6","behind",0,true).State=="uptodate","update: a git checkout ahead of the release is left alone");
    Check(MainWindow.UpdateDecision("main","diverged",2,false).State=="error","update: main's channel on another branch: error, as before");
    var project = new Project(root, Project.CurrentPlatform);
    Check(Project.AtLauncherLocation(root)==root,"launcher uses the project beside its executable");
    string empty=Path.Combine(root,"empty-launcher-folder");Directory.CreateDirectory(empty);
    Check(Project.AtLauncherLocation(empty)==null,"an empty folder inside another project does not inherit its parent project");
    string appBinary=Path.Combine(root,"OpenSmash.app","Contents","MacOS");Directory.CreateDirectory(appBinary);
    Check(Project.AtLauncherLocation(appBinary)==root,"macOS app resolves only the folder containing its bundle");
    Check(project.ConfigFile("display.ini") == Path.Combine(root, "display.ini"), "unmigrated configuration stays at root");
    Directory.CreateDirectory(Path.Combine(root, "config"));
    File.WriteAllText(Path.Combine(root, "config", "version.ini"), "1");
    Check(project.ConfigFile("display.ini") == Path.Combine(root, "config", "display.ini"), "migrated settings use config directory");
    Check(project.ConfigFile("online_server.txt") == Path.Combine(root, "online_server.txt"), "lobby fallback preserved during migration");
    File.WriteAllText(Path.Combine(root, "config", "online_server.txt"), "off");
    Check(project.ConfigFile("online_server.txt") == Path.Combine(root, "config", "online_server.txt"), "migrated lobby takes precedence");
    var lines = new List<string>();
    string marker = "argument with ' quotes & spaces";
    int exit = await ProcessRunner.Run(new Command("dotnet",
        [typeof(App).Assembly.Location.Replace("OpenSmash.Avalonia.dll", "OpenSmash.Tests.dll"), "--process-fixture", marker], root),
        lines.Add, CancellationToken.None, logPath: Path.Combine(root, "process.log"));
    Check(exit == 7, "process runner propagates nonzero exit code");
    Check(lines.Contains(marker) && lines.Contains("stderr fixture") && lines.Contains("stdout fixture"), "process runner drains both output streams and preserves arguments");
    Check(File.ReadAllText(Path.Combine(root, "process.log")).Contains(marker), "captured output is persisted to game log");
    string fixture=typeof(App).Assembly.Location.Replace("OpenSmash.Avalonia.dll","OpenSmash.Tests.dll");
    lines.Clear();
    int inputExit=await ProcessRunner.Run(new Command("dotnet",[fixture,"--input-fixture"],root),lines.Add,CancellationToken.None,
        inputReady:writer=>writer.WriteLine("high"),environment:new Dictionary<string,string>{{"SSBU_GUI_INSTALL","1"}});
    Check(inputExit==0&&lines.Contains("high")&&lines.Contains("1"),"installer input stays open and GUI environment reaches child processes");
    using(var cancel=new CancellationTokenSource(TimeSpan.FromMilliseconds(150)))
    {
        bool stopped=false;try{await ProcessRunner.Run(new Command("dotnet",[fixture,"--wait-fixture"],root),_=>{},cancel.Token);}catch(OperationCanceledException){stopped=true;}
        Check(stopped,"Stop cancels an installer process without waiting for completion");
    }
    foreach(var platform in Enum.GetValues<DesktopPlatform>())
    {
        var p=new Project(root,platform);var install=Commands.Install(p,new Commands.InstallOptions("game with ' & spaces","keys","","Player",2,Updates:false));
        Check(install.Arguments.Contains("game with ' & spaces")&&install.Arguments.Contains(platform==DesktopPlatform.Windows?"-NoWizard":"--yes"),$"{platform}: installer receives literal folder arguments without another wizard");
        bool Told(bool shortcuts)=>Commands.Install(p,new Commands.InstallOptions("game","keys","","Player",2,Shortcuts:shortcuts)).Arguments.Contains("--no-launcher");
        Check(!Told(true)&&Told(false)==(platform==DesktopPlatform.MacOS),$"{platform}: the Mac's setup is told when no shortcut is wanted");
    }

    Check(BootstrapSource.Bundled().Revision.Length>=40,"launcher contains valid embedded project download information");
    await BootstrapChecks.Run(root,Check);
    string gameMarker=Path.Combine(root,"game-survived.txt"),gameLog=Path.Combine(root,"game %PATH% & log.txt");
    string ReadGameLog(){using var input=new FileStream(gameLog,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);using var reader=new StreamReader(input);return reader.ReadToEnd();}
    string literal="literal %PATH% & quotes \" and trailing slash\\";
    string? oldRenderer=Environment.GetEnvironmentVariable("SSBU_RENDERER");
    try{Environment.SetEnvironmentVariable("SSBU_RENDERER","direct3d11");await GameLaunch.StartAndWait(new Command("dotnet",[fixture,"--game-launch-fixture",gameMarker,literal],root),Project.CurrentPlatform,gameLog);}
    finally{Environment.SetEnvironmentVariable("SSBU_RENDERER",oldRenderer);}
    Check(ReadGameLog().Contains("RENDERER=cleared"),"game launch clears inherited renderer overrides so the saved renderer is used");
    Check(!File.Exists(gameMarker)&&ReadGameLog().Contains(literal),"game handoff waits for readiness and preserves literal Windows arguments");
    File.WriteAllText(gameMarker+".release","");
    for(int attempt=0;attempt<100&&!File.Exists(gameMarker);attempt++)await Task.Delay(50);
    Check(File.Exists(gameMarker)&&ReadGameLog().Contains("after launcher handoff"),"game and file logging survive disposal of the launcher's process handles");
    bool failedBeforeWindow=false;
    try{await GameLaunch.StartAndWait(new Command("dotnet",[fixture,"--game-fail-fixture"],root),Project.CurrentPlatform,Path.Combine(root,"failed-game.log"));}
    catch(InvalidOperationException error){failedBeforeWindow=error.Message.Contains("exit 9");}
    Check(failedBeforeWindow,"startup failure is reported instead of closing the launcher");

    int readyCount=0;
    string crashLog=Path.Combine(root,"crash-game.log");
    string crashRelease=Path.Combine(root,"release-crash");
    int crashExit=await GameLaunch.Monitor(new Command("dotnet",[fixture,"--game-crash-fixture",crashRelease],root),crashLog,()=>{readyCount++;File.WriteAllText(crashRelease,"");});
    Check(readyCount==1&&crashExit==23,"game monitor waits beyond readiness and captures abnormal exit exactly once");
    Check(GameExitReport.Describe(crashExit,crashLog).Contains("synthetic renderer failure"),"crash report includes the actual logged error");
    Check(GameExitReport.Describe(unchecked((int)0xC0000005),Path.Combine(root,"missing.log")).Contains("access violation"),"Windows crash reason is available even without a log");
    Check(GameExitReport.Describe(23,Path.Combine(root,"missing.log")).Contains("did not report a specific cause"),"unknown crash reasons are not invented");
    foreach(int code in new[]{0,129,130,143})Check(!GameExitReport.Unexpected(code,windows:false),$"macOS and Linux: exit {code} (a normal close, or an end that was asked for) is not told as a crash");
    foreach(int code in new[]{1,3,5,6,134,137,139})Check(GameExitReport.Unexpected(code,windows:false),$"macOS and Linux: exit {code} is told to the player");
    Check(!GameExitReport.Unexpected(0,windows:true)&&GameExitReport.Unexpected(unchecked((int)0xC0000005),windows:true)&&GameExitReport.Unexpected(130,windows:true),"Windows: every exit but 0 is told, as before");
    string noLog=Path.Combine(root,"missing.log");
    Check(GameExitReport.Describe(139,noLog,windows:false,mac:false).Contains("crashed: exit code 139 (signal 11 SIGSEGV)")&&GameExitReport.Describe(5,noLog,windows:false,mac:false).StartsWith("The game crashed."),"a crash on Linux is named");
    Check(GameExitReport.Describe(137,noLog,windows:false,mac:false).Contains("memory ran out")&&!GameExitReport.Describe(137,noLog,windows:false,mac:false).Contains("crashed"),"a game ended by the system is not called a crash");
    string stoppedLog=Path.Combine(root,"stopped-game.log");File.WriteAllText(stoppedLog,"[gfx] window ready\n*** stopped during plugin hdr_launcher: it gave up\nregisters\nan exception of no use\n");
    Check(GameExitReport.Describe(3,stoppedLog,windows:false,mac:false).Contains("plugin hdr_launcher: it gave up"),"the game's own reason comes first");
    string normalMarker=Path.Combine(root,"normal-game-marker");
    int normalExit=await GameLaunch.Monitor(new Command("dotnet",[fixture,"--game-launch-fixture",normalMarker,"normal"],root),Path.Combine(root,"normal-game.log"),()=>File.WriteAllText(normalMarker+".release",""));
    Check(normalExit==0,"normal game exit is distinguished from a crash");
    int earlyReady=0;
    int earlyExit=await GameLaunch.Monitor(new Command("dotnet",[fixture,"--game-fail-fixture"],root),Path.Combine(root,"early-game.log"),()=>earlyReady++);
    Check(earlyExit==9&&earlyReady==0,"startup crashes retain their exit code without hiding the launcher");

    AppBuilder.Configure<App>().WithInterFont().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions {
        UseHeadlessDrawing = false }).SetupWithoutStarting();
    File.WriteAllText(project.ConfigFile("display.ini"),"renderer = auto\nwindow = windowed\nwidth = 1280\nheight = 720\npacing = clock\n");
    var window = new MainWindow(["--project", root], root,enableBackgroundActions:false);
    window.Show(); window.Width=1440;window.Height=810;
    var surface=window.Surface;surface.FrozenTime=5;
    var restoreAfterGame=typeof(MainWindow).GetMethod("RestoreAfterGame",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
    surface.GameRunning=true;window.Hide();
    restoreAfterGame.Invoke(window,[normalExit,crashLog,root]);
    Check(window.IsVisible&&window.WindowState==WindowState.Normal&&!surface.GameRunning&&!surface.StartingGame,"normal game exit restores the hidden launcher instead of closing it");
    Check(!surface.HasPrompt,"normal close such as Alt+F4 does not show a false crash warning");
    surface.GameRunning=true;window.Hide();
    restoreAfterGame.Invoke(window,[crashExit,crashLog,root]);
    Check(window.IsVisible&&surface.HasPrompt&&!surface.GameRunning,"abnormal game exit restores the launcher with a crash popup");
    surface.Activate("modal:no");
    bool openedCrashLogs=false;
    surface.ShowGameFailure("Synthetic crash",()=>openedCrashLogs=true);
    Check(surface.HasPrompt,"unexpected game exit opens a popup");
    surface.Activate("modal:no");
    Check(!surface.HasPrompt&&!openedCrashLogs,"Close dismisses the crash popup without opening logs");
    surface.ShowGameFailure("Synthetic crash",()=>openedCrashLogs=true);
    surface.Activate("modal:yes");
    Check(!surface.HasPrompt&&openedCrashLogs,"Open logs opens logs and dismisses the crash popup");
    Check(window.WindowDecorations==(OperatingSystem.IsWindows()?WindowDecorations.Full:WindowDecorations.None),"Windows uses native shell decorations while other platforms keep borderless mode");
    if(OperatingSystem.IsWindows())
    {
        Check(window.ExtendClientAreaToDecorationsHint&&window.ExtendClientAreaTitleBarHeightHint==0,"custom header uses the supported extended client area");
        var decoration=window.WindowDecorationsTheme?.Setters.OfType<Avalonia.Styling.Setter>().Single(setter=>setter.Property==Avalonia.Controls.Chrome.WindowDrawnDecorations.TemplateProperty).Value as Avalonia.Controls.Chrome.IWindowDrawnDecorationsTemplate;
        Check(decoration?.Build().Result.Overlay is Panel { IsHitTestVisible:false, Height:0 } overlay&&overlay.Children.Count==0,"custom chrome supplies an explicit empty caption template instead of falling back to standard buttons");
    }
    typeof(MainWindow).GetMethod("MinimizeWindow",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.Invoke(window,null);
    Check(window.WindowState==WindowState.Minimized,"non-native platforms retain the normal minimize fallback");
    window.WindowState=WindowState.Normal;
    Check(surface.IsInstaller && surface.CurrentView=="installer:setup", "unbuilt projects open the original installer screen");
    string? screenshot = Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT");
    void Capture(string name)
    {
        surface.InvalidateVisual();
        using var frame=window.CaptureRenderedFrame();
        Check(frame!=null&&frame.PixelSize.Width==1440, "renders original artwork: "+name);
        if(screenshot!=null){Directory.CreateDirectory(Path.GetDirectoryName(screenshot)!);frame!.Save(Path.Combine(Path.GetDirectoryName(screenshot)!,name+".png"));}
        using(var png=new MemoryStream()){frame!.Save(png);ReferenceImages.Compare(name,png.ToArray());}
    }
    Capture("installer-setup");
    ContainerChecks.Run(project);
    if(screenshot!=null)
    {
        surface.BeginInstall();surface.ReceiveInstallLine("CONTAINER? distrobox");surface.InvalidateVisual();
        using(var frame=window.CaptureRenderedFrame())frame!.Save(Path.Combine(Path.GetDirectoryName(screenshot)!,"installer-container.png"));
        surface.Activate("modal:no");surface.EndInstall(130);surface.InvalidateVisual();
        using(var frame=window.CaptureRenderedFrame())frame!.Save(Path.Combine(Path.GetDirectoryName(screenshot)!,"installer-container-no.png"));
    }
    {   // (stopped at the player's files: what is wrong, and the way back to the folders)
        surface.BeginInstall();
        surface.ReceiveInstallLine("[6/8] Your game files");
        surface.ReceiveInstallLine("ERROR: The game folder cannot be used. Problem: there is the game's update here, but not the game itself (its .nsp or .xci, or its program .nca): OpenSmash needs both in one folder. Copy the game's .nsp or .xci into this folder.");
        surface.EndInstall(1);
        Check(surface.StoppedAtFiles&&surface.InstallFailureInfo().Error.Contains("not the game itself"),"setup stopped at the game files: said, and known as that");
        Capture("installer-stopped-files");
        surface.Activate("act:back");
        Check(surface.CurrentView!="installer:build"&&!surface.IsInstalling,"setup stopped at the game files: the button leads to the folders: "+surface.CurrentView);
        surface.BeginInstall();
        surface.ReceiveInstallLine("[5/8] Python");surface.ReceiveInstallLine("ERROR: x");surface.EndInstall(1);
        Check(!surface.StoppedAtFiles,"setup stopped elsewhere: Resume stays first");
    }
    surface.BeginInstall();
    string[] titles=["Check the tools","Install the Python packages","Your folders","Copy the game's program","The fonts: your firmware's","Connect your game data","Turn on your DLC","Take out the fighters","Build the game"];
    for(int n=0;n<titles.Length;n++)surface.ReceiveInstallLine($"[{n+1}/9] {titles[n]}");
    surface.ReceiveInstallLine("[-------------------------]  2% estimating the time left (writing the C code: synthetic_module, 54 of 101 modules)");
    Check(surface.CurrentView=="installer:build"&&surface.Progress>0 && surface.Progress<1,"installer progress uses real module counts and original step parser");
    Capture("installer-build");
    surface.BeginInstall();
    surface.ReceiveInstallLine("##ssbu {\"ev\":\"plan\",\"steps\":[{\"id\":\"build\",\"title\":\"Build the game\",\"est_s\":100}]}");
    surface.ReceiveInstallLine("##ssbu {\"ev\":\"step\",\"id\":\"build\",\"state\":\"start\"}");
    surface.ReceiveInstallLine("##ssbu {\"ev\":\"progress\",\"id\":\"build\",\"done\":5,\"total\":10}");
    Check(surface.Progress>0 && surface.Progress<=.5,"installer consumes structured progress events as well as plain output");
    double previousProgress = surface.Progress;
    surface.ReceiveInstallLine("##ssbu {\"ev\":\"progress\",\"id\":\"build\",\"done\":0,\"total\":100}");
    Check(surface.Progress==previousProgress,"nested operations do not reset overall progress");
    surface.ReceiveInstallLine("##ssbu {\"ev\":\"step\",\"id\":\"build\",\"state\":\"done\"}");
    Check(surface.Progress>=previousProgress && surface.Progress<1,"100 percent waits for game-ready completion");
    {   // (the shaders' question: a minute, then Low, once; and none left when the setup ends)
        var answers=new List<string>();Action<string> note=answers.Add;surface.InputRequested+=note;
        surface.ReceiveInstallLine("SHADER_PRIORITY?");
        surface.TickShaderQuestion(DateTime.UtcNow.AddSeconds(30));
        Check(surface.HasPrompt&&answers.Count==0,"the shaders' question waits half a minute");
        Capture("installer-shaders");
        surface.TickShaderQuestion(DateTime.UtcNow.AddSeconds(61));surface.TickShaderQuestion(DateTime.UtcNow.AddSeconds(62));
        Check(!surface.HasPrompt&&answers.SequenceEqual(["low"]),"the shaders' question: Low by itself after a minute, once");
        surface.ReceiveInstallLine("SHADER_PRIORITY?");surface.EndInstall(1);surface.TickShaderQuestion(DateTime.UtcNow.AddSeconds(61));
        Check(!surface.HasPrompt&&answers.Count==1,"the shaders' question goes when the setup ends");
        surface.InputRequested-=note;
    }
    Check(surface.IsInstaller,"failed installation stays in installer for resume");
    Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!);File.WriteAllText(project.GameExecutable,"synthetic fixture");
    surface.Navigate("setup");surface.SetProject(project);
    Check(!surface.IsInstaller&&surface.CurrentView=="home","built projects open the regular launcher");
    surface.FrozenTime=10;
    Capture("launcher-home");
    foreach(string mode in new[]{"mods","vanilla"})
    {
        surface.InvalidateVisual();
        using(var frame=window.CaptureRenderedFrame()){}
        var hits=(List<(string Id,System.Drawing.RectangleF R)>)typeof(OpenSmash.Visuals.ClassicSurface)
            .GetField("_hits",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!;
        var minimize=hits.Single(hit=>hit.Id=="min").R;
        Check(hits.Where(hit=>hit.Id.StartsWith("nav:")).All(hit=>hit.R.Right<minimize.Left),
            mode+": header navigation leaves the minimize button clear");
    }
    // PLAY opens the Play page and starts nothing; the cards start the game.
    string? asked=null;surface.ActionRequested+=Asked;void Asked(string id){if(id is "play" or "hostjoin" or "community:arena")asked=id;}
    surface.Activate("nav:play");
    Check(surface.CurrentView=="play"&&asked==null,"PLAY opens the Play page without starting the game");
    surface.FrozenTime=14;Capture("launcher-play");
    surface.Activate("play:vanilla");Check(asked=="play"&&surface.LaunchMode=="vanilla"&&File.ReadAllText(project.PathIn("build","launch_mode.txt")).Trim()=="vanilla","Play vanilla starts without mods and is remembered");
    asked=null;surface.Activate("play:mods");Check(asked=="play"&&surface.LaunchMode=="mods","Play modded starts with mods");
    asked=null;surface.Activate("play:hostjoin");Check(asked=="hostjoin","Host / Join card");
    asked=null;surface.ArenaSupported=false;surface.Activate("play:arena");Check(asked==null,"SSBU Arena is not opened on a system without it");
    surface.Navigate("play");surface.FrozenTime=19;Capture("launcher-play-no-arena");
    surface.ArenaSupported=true;surface.Activate("play:arena");Check(asked=="community:arena","SSBU Arena card hands over");
    surface.ArenaSupported=OperatingSystem.IsWindows();surface.ActionRequested-=Asked;
    surface.FrozenTime=10;surface.Activate("nav:back");Check(surface.CurrentView=="home","BACK leaves the Play page");
    surface.GameRunning=true;surface.StartingGame=true;Capture("launcher-starting");
    Check(surface.StartingGame,"Play exposes the Starting game state while readiness is pending");
    surface.GameRunning=false;surface.StartingGame=false;
    surface.Navigate("settings");surface.FrozenTime=15;
    surface.ChangeSetting("volume","45");surface.ChangeSetting("window","borderless");
    Check(surface.GetSetting("volume")=="45"&&File.ReadAllText(project.ConfigFile("display.ini")).Contains("volume = 45"),"original settings controls persist game configuration");
    Capture("launcher-settings");
    ShaderGateDesktopChecks.Run(window,project,Check,Capture);
    foreach(var (tab,name) in new[]{(1,"graphics"),(2,"audio"),(3,"online"),(4,"controllers"),(5,"update"),(6,"storage"),(7,"advanced"),(8,"developer")})
    {
        if(tab==6)surface.SetStorageResult("Synthetic storage fixture: game files stay on this computer.");
        surface.Activate("tab:"+tab);Capture("launcher-settings-"+name);
        if(tab==6)StorageChecks.Run(window,project,Check,Capture);
    }
    surface.Activate("tab:0");surface.Activate("set:0");surface.FrozenTime=16;
    var hover=(Dictionary<string,float>)surface.GetType().GetField("_hov",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!;hover["set:0"]=1;hover["set:0:dd"]=1;
    Capture("launcher-settings-dropdown");surface.Activate("set:0");
    Check(OpenSmash.Visuals.ClassicSurface.MarketplaceHtml().Contains("invokeCSharpAction(JSON.stringify(value))"),"original marketplace page uses the portable host transport");
    surface.SetMods("{\"mods\":[{\"name\":\"example\",\"gamebanana\":\"123\",\"enabled\":false}]}");
    Check(surface.InstalledModIds.Contains("123"),"marketplace recognizes installed mods even when switched off");
    string savedMods=surface.SavedModsFile(project),savedA=Path.Combine(root,"mods","Saved A"),savedB=Path.Combine(root,"mods","Saved B");
    string[] Rows(){var rows=new List<string>();for(int i=0;surface.ModNames(i).Length>0;i++)rows.AddRange(surface.ModNames(i));return rows.Order().ToArray();}
    Directory.CreateDirectory(savedA);Directory.CreateDirectory(Path.GetDirectoryName(savedMods)!);
    File.WriteAllText(savedMods,"{\"mods\":[{\"name\":\"Saved A\",\"gamebanana\":\"77\"},{\"name\":\":code_patches\"}]}");
    surface.SetProject(project);
    Check(surface.InstalledModIds.Contains("77")&&Rows().Contains("Saved A"),"mods list shows the last status at once, before Python answers");
    Directory.CreateDirectory(savedB);surface.SetProject(project);
    Check(!surface.InstalledModIds.Contains("77")&&Rows().SequenceEqual(new[]{"Saved A","Saved B"}),"a saved list that no longer matches the folders falls back to their names, with rows");
    Directory.Delete(savedA);Directory.Delete(savedB);File.Delete(savedMods);

    surface.FrozenTime=15;surface.Navigate("mods");surface.SetMods("{\"mods\":[]}");surface.FrozenTime=20;
    Capture("launcher-mods");
    surface.ShowSharePrompt();surface.FrozenTime=21;Capture("launcher-share");surface.Activate("share_prompt:cancel");
    surface.ShowModCheck("No file is changed by two turned-on mods.\n\nEvery GameBanana mod is up to date.",[]);surface.FrozenTime=22;Capture("launcher-check");surface.Activate("check_prompt:close");surface.FrozenTime=20;

    surface.Navigate("home");surface.FrozenTime=30;
    var prompt=surface.ShowNewMods(["Synthetic mod"]);surface.FrozenTime=31;Capture("launcher-new-mod");
    surface.Activate("nav:play");Check(!prompt.IsCompleted,"new-mod prompt blocks background actions");
    surface.Activate("newmods:build");Check(prompt.Result=="enable","original new-mod button enables the discovered mod");
    prompt=surface.ShowPluginPrompt(true,"Synthetic moveset has a new plugin file. Refreshing rebuilds its DLL. The game program stays as it is.");surface.FrozenTime=32;Capture("launcher-plugin-refresh");surface.Activate("plugin_prompt:build");Check(prompt.Result=="refresh","refresh prompt routes to DLL-only rebuild");
    prompt=surface.ShowPluginPrompt(false,"Synthetic plugin was added. The game has to be updated once so that plugin can run.");surface.FrozenTime=33;Capture("launcher-plugin-update");surface.Activate("plugin_prompt:build");Check(prompt.Result=="build","update prompt routes to game relink");
    prompt=surface.ShowRebuildPrompt();surface.FrozenTime=34;Capture("launcher-rebuild");surface.Activate("rebuild_prompt:refresh");Check(prompt.Result=="refresh","manual rebuild retains original refresh/update choice");
    prompt=surface.ShowShaderPrompt();surface.FrozenTime=35;Capture("launcher-shader-prompt");surface.Activate("shader_prompt:later");Check(prompt.Result=="later","unfinished shaders can be postponed");
    Check(surface.UpdatePromptEnabled,"update notifications default to enabled with no preference file");
    surface.SetUpdateResult("available","Synthetic update available.");prompt=surface.ShowUpdatePrompt();surface.FrozenTime=36;Capture("launcher-update-prompt");surface.Activate("update_prompt:dont");surface.Activate("update_prompt:later");Check(prompt.Result=="later"&&!surface.UpdatePromptEnabled,"original update opt-out persists in project configuration");
    var importChoice=surface.ChooseModImport();surface.Activate("modal:mid");Check(importChoice.Result=="link","Add mod preserves symbolic-link option");
    surface.Navigate("home");surface.PluginBuildActivity(true,"Compiling plugin 42%, about 3 min left");surface.FrozenTime=37;Capture("launcher-plugin-progress");surface.PluginBuildActivity(false);


    surface.FrozenTime=20;surface.Navigate("mods_browser");surface.FrozenTime=25;Capture("launcher-marketplace-heading");surface.Activate("nav:back");
    Check(surface.CurrentView=="mods","marketplace Back returns to the installed mods screen");
    surface.FrozenTime=20;surface.Navigate("setup_modding");surface.FrozenTime=25;Capture("launcher-plugins");
    surface.Navigate("home");surface.FrozenTime=30;surface.InvalidateVisual();using(var frame=window.CaptureRenderedFrame()){}
    // Avalonia reads DrawImage's source rect in pixels; a DPI-scaled frame was cropped and magnified on a 175% monitor.
    var frameDpi=((Avalonia.Media.Imaging.WriteableBitmap)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_frame",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!).Dpi;
    Check(frameDpi==new Vector(96,96),"the launcher frame is drawn 1:1 at every monitor scaling");
    window.MouseDown(new Avalonia.Point(1142,36),Avalonia.Input.MouseButton.Left);
    window.MouseUp(new Avalonia.Point(1142,36),Avalonia.Input.MouseButton.Left);
    Check(surface.CurrentView=="settings","original header hit targets navigate through real pointer events");
    {
        var settingRows=(Array)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_settings",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!;
        int gameRow=-1;for(int i=0;i<settingRows.Length;i++)if((string?)settingRows.GetValue(i)!.GetType().GetField("Key")!.GetValue(settingRows.GetValue(i))=="game_files")gameRow=i;
        string? requested=null;void Seen(string id)=>requested=id;surface.ActionRequested+=Seen;
        surface.Navigate("settings");surface.Activate($"set:{gameRow}");surface.ActionRequested-=Seen;
        Check(gameRow>=0&&requested=="settings:game","Settings offers adding DLC to a built game");
        surface.Navigate("setup");
        Check(surface.IsInstaller&&surface.CurrentView=="installer:setup","adding DLC reopens setup for a built game");
        {   // game files an update left unconfirmed: told once after the install, and under the buttons of this page
            string list=project.PathIn("dump","modules","romfs.unverified.txt");
            void Shot(string name){surface.InvalidateVisual();using var frame=window.CaptureRenderedFrame();if(screenshot!=null)frame!.Save(Path.Combine(Path.GetDirectoryName(screenshot)!,name+".png"));}
            bool Noted()=>(bool)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_unconfirmed",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!;
            surface.SayUnconfirmed();Check(!surface.HasPrompt&&!Noted(),"no word about unconfirmed game files when all are confirmed");
            Directory.CreateDirectory(Path.GetDirectoryName(list)!);File.WriteAllText(list,"613780 0x257650000\n");
            surface.SayUnconfirmed();Check(surface.HasPrompt&&Noted(),"unconfirmed game files are told after the install");
            Shot("unconfirmed-told");
            surface.Activate("modal:yes");surface.SayUnconfirmed();Check(!surface.HasPrompt&&Noted(),"told once, and the game files' page goes on saying it");
            Shot("unconfirmed-page");OpenSmash.Launcher.UiLocale.Select("de");Shot("unconfirmed-page-de");OpenSmash.Launcher.UiLocale.Select("en");
            File.Delete(list);surface.SayUnconfirmed();Check(!surface.HasPrompt&&!Noted(),"and no longer once they are confirmed");
        }
        surface.Activate("act:home");
        Check(!surface.IsInstaller&&surface.CurrentView=="home","setup opened from Settings has a way back to the launcher");
    }
    surface.SetProject(project,forceInstaller:true);
    Check(surface.IsInstaller,"explicit installer mode still opens setup for built projects");
    window.Close();
    var firstRun=new MainWindow(["--first-run"],root,enableBackgroundActions:false);
    firstRun.Show();firstRun.Width=1440;firstRun.Height=810;var onboarding=firstRun.Surface;onboarding.FrozenTime=5;
    Check(onboarding.IsFirstRun,"a standalone first run opens location selection before the installer");
    string sampleParent=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Games");
    onboarding.SetBootstrapParent(sampleParent);
    Check(onboarding.BootstrapTarget==Path.Combine(sampleParent,"OpenSmash"),"first-run location always shows the OpenSmash child folder");
    using(var frame=firstRun.CaptureRenderedFrame()){Check(frame!=null,"renders the styled first-run location screen");if(screenshot!=null)frame!.Save(Path.Combine(Path.GetDirectoryName(screenshot)!,"bootstrap-choose.png"));}
    onboarding.StartBootstrap();onboarding.BootstrapProgress(new BootstrapProgress("download",25,100));
    using(var frame=firstRun.CaptureRenderedFrame()){Check(frame!=null,"renders first-run download progress");if(screenshot!=null)frame!.Save(Path.Combine(Path.GetDirectoryName(screenshot)!,"bootstrap-download.png"));}
    onboarding.FinishBootstrap("Synthetic connection failure. Retry the download.");
    using(var frame=firstRun.CaptureRenderedFrame()){Check(frame!=null,"renders retryable first-run errors");if(screenshot!=null)frame!.Save(Path.Combine(Path.GetDirectoryName(screenshot)!,"bootstrap-error.png"));}
    firstRun.Close();
    var moved=new MainWindow([],empty,enableBackgroundActions:false);
    Check(moved.Surface.IsFirstRun,"moving the launcher to an empty folder shows download setup, regardless of working directory or remembered projects");moved.Close();
    var local=new MainWindow([],root,enableBackgroundActions:false);
    Check(local.Surface.CurrentView=="home","placing the launcher beside a built game shows the regular launcher");local.Close();
    string fresh=Path.Combine(root,"new-project");Directory.CreateDirectory(Path.Combine(fresh,"runtime"));Directory.CreateDirectory(Path.Combine(fresh,"tools"));File.WriteAllText(Path.Combine(fresh,"tools","os_mods.py"),"");
    var unbuilt=new MainWindow([],fresh,enableBackgroundActions:false);
    Check(unbuilt.Surface.CurrentView=="installer:setup","placing the launcher beside an unbuilt project shows the installer");unbuilt.Close();
    ChangeChecks.Controller(root);
    UpstreamChecks.Run(root);
    ThemeChecks.Run(root);
    ThemePresetChecks.Run(root);
    ThemePersistenceChecks.Run(root);
    SettingsChecks.Run(root);
    RemapChecks.Run(root);
    CommunityChecks.TestLabel(root,screenshot==null?null:Path.GetDirectoryName(screenshot));
    CommunityChecks.Run(root);
    CommunityChecks.Render(root,screenshot==null?null:Path.GetDirectoryName(screenshot));
    AccountChecks.Run(root,fixture);
    AccountChecks.Region(root);
    RoomsChecks.Run(root);
    SetupReportChecks.Run(root);   // (v0.5.5)
    Console.WriteLine("All desktop launcher checks passed.");
}
finally
{
    // Release any owned startup fixture before removing its unique test folder.
    if(Directory.Exists(root)){File.WriteAllText(Path.Combine(root,"game-survived.txt.release"),"");await Task.Delay(150).ConfigureAwait(false);}
    // root is a freshly-created, unique temp directory owned only by this test.
    // (a check that failed can leave a program holding a file in it: an error thrown here would take the place of that check's own)
    for(int tries=0;Directory.Exists(root);tries++)
        try{Directory.Delete(root, recursive: true);}
        catch(Exception error) when(error is IOException or UnauthorizedAccessException)
        {
            if(tries==20){Console.WriteLine("(the test folder could not be removed: "+error.Message+")");break;}
            Thread.Sleep(250);
        }
}
