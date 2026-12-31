using System.Reflection;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;

static class UpstreamChecks
{
    static void Check(bool ok,string message){if(!ok)throw new Exception(message);Console.WriteLine("PASS "+message);}
    static void Finish(Task task){var until=DateTime.UtcNow.AddSeconds(20);while(!task.IsCompleted){Dispatcher.UIThread.RunJobs();if(DateTime.UtcNow>until)throw new TimeoutException();Thread.Sleep(10);}task.GetAwaiter().GetResult();}
    public static void Run(string temporary)
    {
        var fit=typeof(MainWindow).GetMethod("FitToArea",BindingFlags.Static|BindingFlags.NonPublic)!;
        Avalonia.PixelRect Fit(Avalonia.PixelRect w,Avalonia.PixelRect a)=>(Avalonia.PixelRect)fit.Invoke(null,[w,a])!;
        var second=new Avalonia.PixelRect(1920,0,1280,720);
        var grown=Fit(new Avalonia.PixelRect(2000,40,2160,1215),second);
        Check(grown.Width<=1280&&grown.Height<=720&&second.Contains(grown)&&Math.Abs(grown.Width*9-grown.Height*16)<=16,"a window larger than the monitor it moved to is fitted inside it at 16:9");
        var fits=new Avalonia.PixelRect(2000,40,960,540);
        Check(Fit(fits,second)==fits,"a window that fits its monitor keeps its size and place");
        string root=Path.Combine(temporary,"upstream-regressions");Directory.CreateDirectory(Path.Combine(root,"tools"));Directory.CreateDirectory(Path.Combine(root,"runtime"));File.WriteAllText(Path.Combine(root,"tools","os_mods.py"),"");
        var project=new Project(root,Project.CurrentPlatform);Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!);File.WriteAllText(project.GameExecutable,"synthetic fixture");
        File.WriteAllText(project.ConfigFile("display.ini"),"renderer = auto\nwindow = windowed\nvolume = 100\n");
        string defaultsRoot=Path.Combine(temporary,"display-defaults");Directory.CreateDirectory(Path.Combine(defaultsRoot,"tools"));Directory.CreateDirectory(Path.Combine(defaultsRoot,"runtime"));File.WriteAllText(Path.Combine(defaultsRoot,"tools","os_mods.py"),"");
        var defaults=new MainWindow([],defaultsRoot,enableBackgroundActions:false);
        string Game(string key)=>OpenSmash.Launcher.SettingDefaults.Of(key);
        Check(defaults.Surface.GetSetting("window")==Game("window")&&defaults.Surface.GetSetting("window_size")==Game("width")+"x"+Game("height")&&defaults.Surface.GetSetting("pacing")==Game("pacing")&&defaults.Surface.GetSetting("render_scale")==Game("render_scale")&&defaults.Surface.GetSetting("gpu")==Game("gpu"),"fresh launcher shows the game's own display and graphics defaults");
        Check(defaults.Surface.GetSetting("renderer")==OpenSmash.Launcher.SettingDefaults.Renderer(Game("renderer")),"fresh launcher shows the game's renderer default");
        defaults.Close();
        var window=new MainWindow([],root,enableBackgroundActions:false);var surface=window.Surface;
        var settingDefinitions=(Array)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_settings",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(surface)!;
        int shaderIndex=Array.FindIndex(settingDefinitions.Cast<object>().ToArray(),s=>(string)s.GetType().GetField("Key")!.GetValue(s)! == "preload_shaders");
        object shaderSetting=settingDefinitions.GetValue(shaderIndex)!;
        Check(((string[])shaderSetting.GetType().GetField("Values")!.GetValue(shaderSetting)!).Length==0,"Preload all shaders is an action without dropdown values");
        string? shaderAction=null;surface.ActionRequested+=id=>shaderAction=id;
        surface.Activate("set:"+shaderIndex);Check(shaderAction=="settings:shaders","Display shader button requests the installer's shader compilation");
        File.WriteAllText(project.ConfigFile("display.ini"),"renderer = vulkan\nwindow = fullscreen\nvolume = 100\n");
        var definitions=(Array)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_settings",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(surface)!;
        var renderer=definitions.Cast<object>().Single(s=>(string)s.GetType().GetField("Key")!.GetValue(s)! == "renderer");
        string[] labels=(string[])renderer.GetType().GetField("Labels")!.GetValue(renderer)!;
        Check(labels[0]=="Auto","automatic renderer: a short choice (the game picks Vulkan or Direct3D 11 by the card)");
        surface.ChangeSetting("volume","22");surface.ValidateSettingsForPlay();
        string saved=File.ReadAllText(project.ConfigFile("display.ini"));Check(saved.Contains("renderer = vulkan")&&saved.Contains("window = fullscreen")&&saved.Contains("volume = 22"),"settings writes preserve external/game renderer and window changes");
        surface.ChangeSetting("renderer","auto");Check(File.ReadAllText(project.ConfigFile("display.ini")).Contains("renderer = auto"),"explicitly reselecting the cached renderer still saves the user's choice");
        Directory.CreateDirectory(project.PathIn("OpenSmash.Avalonia","bin"));File.WriteAllText(project.PathIn("OpenSmash.Avalonia","source.cs"),"source");string fingerprint=UpdateState.LauncherFingerprint(project);File.WriteAllText(project.PathIn("OpenSmash.Avalonia","bin","generated.dll"),"ignored");Check(UpdateState.LauncherFingerprint(project)==fingerprint,"launcher update fingerprint ignores build outputs");File.AppendAllText(project.PathIn("OpenSmash.Avalonia","source.cs"),"changed");Check(UpdateState.LauncherFingerprint(project)!=fingerprint,"launcher update fingerprint detects source changes");
        if(OperatingSystem.IsWindows())
        {
            File.WriteAllText(project.PathIn("tools","install_opensmash.ps1"),"param([switch]$BuildAfterUpdate)\nif(-not $BuildAfterUpdate -or $env:SSBU_GUI_INSTALL -ne '1'){exit 3}\nif(Test-Path -LiteralPath (Join-Path $PSScriptRoot 'fail')){exit 7}\nexit 0\n");
            var method=typeof(MainWindow).GetMethod("FinishPendingGameUpdate",BindingFlags.Instance|BindingFlags.NonPublic)!;
            UpdateState.Mark(UpdateState.GameMarker(project),"fixture");File.WriteAllText(project.PathIn("tools","fail"),"");bool failed=false;
            try{Finish((Task)method.Invoke(window,null)!);}catch(InvalidOperationException){failed=true;}
            Check(failed&&File.Exists(UpdateState.GameMarker(project)),"failed update rebuild keeps its pending marker for retry");
            File.Delete(project.PathIn("tools","fail"));Finish((Task)method.Invoke(window,null)!);Check(!File.Exists(UpdateState.GameMarker(project)),"successful retry clears pending game update");
            // what the update's build stops for is asked, and it runs again with the answer (MainWindow.UpdateBuild.cs)
            string told=project.PathIn("tools","told.txt");
            File.WriteAllText(project.PathIn("tools","install_opensmash.ps1"),"param([switch]$BuildAfterUpdate,[string]$Keys,[string]$Game,[switch]$AcceptLicense)\nAdd-Content -LiteralPath (Join-Path $PSScriptRoot 'told.txt') \"asks=$env:OPENSMASH_ASKS_LICENSE accepted=$AcceptLicense keys=$Keys\"\nif(-not $AcceptLicense -and $env:OPENSMASH_ASKS_LICENSE -eq '1'){'__OPENSMASH_NEED_LICENSE__';exit 1}\nif(Test-Path -LiteralPath (Join-Path $PSScriptRoot 'fail')){'__OPENSMASH_NEED_FOLDER__ keys';exit 1}\nexit 0\n");
            void Answered(params string[] answers)
            {
                UpdateState.Mark(UpdateState.GameMarker(project),"fixture");File.Delete(told);var task=(Task)method.Invoke(window,null)!;var until=DateTime.UtcNow.AddSeconds(20);
                foreach(string answer in answers){while(!surface.HasPrompt){Dispatcher.UIThread.RunJobs();if(task.IsCompleted||DateTime.UtcNow>until)throw new TimeoutException("no question");Thread.Sleep(10);}surface.Activate(answer);}
                Finish(task);
            }
            string Told()=>string.Join(" | ",File.ReadAllLines(told));
            Answered("modal:yes");Check(Told()=="asks=1 accepted=False keys= | asks=0 accepted=True keys="&&!File.Exists(UpdateState.GameMarker(project)),"an update's newer compiler: the license terms are asked, and the build runs again with the yes ("+Told()+")");
            Answered("modal:no");Check(Told()=="asks=1 accepted=False keys= | asks=0 accepted=False keys=","with a no it is built without them, and nothing is asked twice ("+Told()+")");
            File.WriteAllText(project.PathIn("tools","fail"),"");bool gaveUp=false;try{Answered("modal:no","modal:no");}catch(OperationCanceledException stop){gaveUp=stop.Message=="The game cannot be built without the folder with your keys.";}
            Check(gaveUp&&File.Exists(UpdateState.GameMarker(project)),"a keys folder that is gone is asked for; without one the update stops and stays pending");
            Check(MainWindow.BuildNeeds("  __OPENSMASH_NEED_FOLDER__ game")=="game"&&MainWindow.BuildNeeds("the folder is gone")==null,"only the build's own line asks");
            File.Delete(project.PathIn("tools","fail"));
            // (0.6.5) a game that is open is asked for before the build, not found by it after minutes of compiling. A program of Windows' plays the game
            Directory.CreateDirectory(project.PathIn("build"));string stands=project.PathIn("build","ssbu.exe");File.Copy(Path.Combine(Environment.SystemDirectory,"PING.EXE"),stands,true);
            System.Diagnostics.Process Open()=>System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(stands,"-n 60 127.0.0.1"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true})!;
            using(var game=Open())
            {
                bool waits=false;try{Answered("modal:no");}catch(OperationCanceledException){waits=true;}
                Check(waits&&!File.Exists(told)&&File.Exists(UpdateState.GameMarker(project)),"the game is open and stays open: nothing is built, and the update stays pending");
                UpdateState.Mark(UpdateState.GameMarker(project),"fixture");var task=(Task)method.Invoke(window,null)!;var until=DateTime.UtcNow.AddSeconds(20);
                while(!surface.HasPrompt&&DateTime.UtcNow<until){Dispatcher.UIThread.RunJobs();Thread.Sleep(10);}
                Check(surface.HasPrompt&&!File.Exists(told),"the game is open: it is asked to be closed before anything is built");
                game.Kill();game.WaitForExit();surface.Activate("modal:yes");
                while(!surface.HasPrompt&&DateTime.UtcNow<until){Dispatcher.UIThread.RunJobs();Thread.Sleep(10);}surface.Activate("modal:yes");Finish(task);
                Check(Told().StartsWith("asks=1")&&!File.Exists(UpdateState.GameMarker(project)),"closed, the build goes on ("+Told()+")");
            }
            File.Delete(stands);File.Delete(told);File.Delete(UpdateState.GameMarker(project));
        }
        var windowsProject=new Project(root,DesktopPlatform.Windows);
        string configured=project.PathIn("configured-python.exe"),own=project.PathIn("deps","venv","Scripts","python.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(own)!);File.WriteAllText(configured,"fixture");File.WriteAllText(own,"fixture");Directory.CreateDirectory(project.PathIn("build"));File.WriteAllText(project.PathIn("build","python_path.txt"),configured);
        Check(windowsProject.Python==configured,"an unfinished venv does not displace configured tools Python");
        File.WriteAllText(project.PathIn("deps","venv",".opensmash-ready"),"");Check(windowsProject.Python==own,"ready project-owned Python takes precedence over old configured Python");
        window.Close();
        string fresh=Path.Combine(root,"fresh-install");Directory.CreateDirectory(Path.Combine(fresh,"tools"));Directory.CreateDirectory(Path.Combine(fresh,"runtime"));File.WriteAllText(Path.Combine(fresh,"tools","os_mods.py"),"");
        var first=new MainWindow([],fresh,enableBackgroundActions:false);var installed=new Project(fresh,Project.CurrentPlatform);
        File.WriteAllText(installed.ConfigFile("online_name.txt"),"Setup player");Directory.CreateDirectory(Path.GetDirectoryName(installed.GameExecutable)!);File.WriteAllText(installed.GameExecutable,"fixture");first.Surface.SetProject(installed);
        Check(first.Surface.GetSetting("name")=="Setup player","finishing setup reloads the new game settings before opening the launcher");first.Close();
    }
}
