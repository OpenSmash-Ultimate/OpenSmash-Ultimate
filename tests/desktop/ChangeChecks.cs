using System.Reflection;
using System.Text.Json;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;

static class ChangeChecks
{
    static void Check(bool ok,string message){if(!ok)throw new Exception(message);Console.WriteLine("PASS "+message);}
    // (windows by number: 1 the game's, 2 and 3 other programs')
    static void Front()
    {
        var there=new HashSet<IntPtr>{1,2,3};FrontWatch Watch(){there.UnionWith([1,2,3]);return new(there.Contains);}
        var w=Watch();w.Look(1);there.Remove(1);Check(!w.Look(2)&&!w.Look(2),"front: a window that only lay under the game may be covered by the launcher");
        w=Watch();w.Look(1);Check(w.Look(2)&&w.Look(2),"front: a window the player went to during the game is left in front");there.Remove(1);Check(w.Look(2),"front: also once the game is over");
        w=Watch();w.Look(1);w.Look(2);there.Remove(2);Check(!w.Look(1),"front: back in the game after the other window closed");there.Remove(1);Check(!w.Look(3),"front: and the launcher may come to the front after it");
        w=Watch();w.Look(1);there.Remove(1);w.Look(0);Check(!w.Look(2),"front: a moment with no window in front is none the player chose");
    }
    public static void Tracker(string root)
    {
        Front();
        string fixture=Path.Combine(root,"change-tracker");Directory.CreateDirectory(Path.Combine(fixture,"runtime"));Directory.CreateDirectory(Path.Combine(fixture,"tools"));File.WriteAllText(Path.Combine(fixture,"tools","os_mods.py"),"");
        var project=new Project(fixture,Project.CurrentPlatform);var changes=new ModChanges(project);
        string mods=project.PathIn("mods");Directory.CreateDirectory(Path.Combine(mods,"existing"));
        Check(changes.Scan().Length==0,"first scan seeds existing unindexed mods");
        Directory.CreateDirectory(Path.Combine(mods,"new moveset"));Directory.CreateDirectory(Path.Combine(mods,".staging"));
        Check(changes.Scan().SequenceEqual(["new moveset"]),"offline-added mod detected, hidden staging folder ignored");
        File.WriteAllText(Path.Combine(mods,"mods.json"),"{\"mods\":{\"existing\":{},\"new moveset\":{}}}");
        Check(new ModChanges(project).Scan().SequenceEqual(["new moveset"]),"status indexing and restart do not acknowledge an unbuilt mod");
        Directory.CreateDirectory(Path.Combine(mods,"new moveset","prebuilt"));File.WriteAllText(Path.Combine(mods,"new moveset","prebuilt","ignored.nro"),"");
        Check(!changes.HasPlugin("new moveset"),"prebuilt cache is excluded from source-plugin detection");
        File.WriteAllText(Path.Combine(mods,"new moveset","actual.NRO"),"");Check(changes.HasPlugin("new moveset"),"source plugin detection handles uppercase extension");
        changes.Remember(["new moveset"]);Check(new ModChanges(project).Scan().Length==0,"successful operation acknowledgement survives restart");
        Directory.Delete(Path.Combine(mods,"existing"));changes.Scan();Directory.CreateDirectory(Path.Combine(mods,"existing"));
        Check(changes.Scan().SequenceEqual(["existing"]),"removed then externally re-added mod is detected again");
        // a mod that just came joins the preset Play starts with; one the player turned off, and one known before, do not
        var presets=LaunchPresets.Load(project.Root);var mine=new LaunchPreset{Id="mine",Name="Mine"};mine.Mods.Add("existing");presets.Presets.Add(mine);presets.Default=mine.Id;presets.Save(project.Root);
        File.WriteAllText(Path.Combine(mods,"mods.json"),"{\"mods\":{\"existing\":{\"enabled\":true},\"new moveset\":{\"enabled\":true},\"came on\":{\"enabled\":true},\"came off\":{\"enabled\":false}}}");
        changes.Remember(["came on","came off","new moveset"]);
        Check(LaunchPresets.Load(project.Root).Find(mine.Id)!.Mods.SequenceEqual(["existing","came on"]),"a new mod that is on joins the default preset, no other");
        Check(!changes.DownloadsInside(),"no download in the mods folder");
        File.WriteAllText(Path.Combine(mods,".half.zip"),"");File.WriteAllText(Path.Combine(mods,"notes.txt"),"");Check(!changes.DownloadsInside(),"a hidden one or another file is none");
        File.WriteAllText(Path.Combine(mods,"Mod.ZIP"),"");Check(changes.DownloadsInside(),"a download put in the mods folder is seen");
        string first=project.PathIn("first-indexed");Directory.CreateDirectory(Path.Combine(first,"runtime"));Directory.CreateDirectory(Path.Combine(first,"tools"));File.WriteAllText(Path.Combine(first,"tools","os_mods.py"),"");Directory.CreateDirectory(Path.Combine(first,"mods","old"));Directory.CreateDirectory(Path.Combine(first,"mods","dropped"));File.WriteAllText(Path.Combine(first,"mods","mods.json"),"{\"mods\":{\"old\":{}}}");
        Check(new ModChanges(new Project(first,Project.CurrentPlatform)).Scan().SequenceEqual(["dropped"]),"first shared-launcher scan detects additions absent from existing index");
    }
    static Task Invoke(MainWindow window,string method,params object[] arguments)
    {   // (what is not given stays as the method has it)
        var m=typeof(MainWindow).GetMethod(method,BindingFlags.Instance|BindingFlags.NonPublic)!;
        return (Task)m.Invoke(window,[..arguments,..m.GetParameters().Skip(arguments.Length).Select(p=>p.DefaultValue)])!;
    }
    static void PumpUntil(Func<bool> done)
    {
        var deadline=DateTime.UtcNow.AddSeconds(20);
        while(!done()){Dispatcher.UIThread.RunJobs();if(DateTime.UtcNow>deadline)throw new TimeoutException("Change-check UI timed out");Thread.Sleep(10);}
        Dispatcher.UIThread.RunJobs();
    }
    /// <summary>an update stopped while it built the game, and the launcher opened again: "Update the game" finishes that update as Play
    /// does, it does not run the plugins' build (which fetched plugins the player never had, and left the update unfinished)</summary>
    static void StoppedUpdate(MainWindow window,Project p,Action<string,string,string> status)
    {
        var surface=window.Surface;string mark=UpdateState.GameMarker(p),ran=p.PathIn("installer.txt"),calls=p.PathIn("calls.txt");
        const string changed="runtime/audio.h changed since the game was built";
        if(p.Platform==DesktopPlatform.Windows)File.WriteAllText(p.PathIn("tools","install_opensmash.ps1"),"param([switch]$BuildAfterUpdate)\n$r=Split-Path $PSScriptRoot\nAdd-Content -LiteralPath (Join-Path $r 'installer.txt') \"after update: $BuildAfterUpdate\"\nif(Test-Path -LiteralPath (Join-Path $r 'fail')){'ERROR: the made-up compiler stopped';exit 1}\nif(-not(Test-Path -LiteralPath (Join-Path $r 'plugin-left'))){Set-Content -LiteralPath (Join-Path $r 'status.json') '{\"mods\":[]}'}\nexit 0\n");
        else
        {
            string folder=p.PathIn("tools",p.Platform==DesktopPlatform.MacOS?"mac":"linux");Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder,"install.sh"),"cd \"$(dirname \"$0\")/../..\"\necho \"after update: True\" >> installer.txt\n[ -e fail ] && { echo 'ERROR: the made-up compiler stopped'; exit 1; }\n[ -e plugin-left ] || echo '{\"mods\":[]}' > status.json\nexit 0\n");
        }
        string[] Ran()=>File.Exists(ran)?File.ReadAllLines(ran):[];
        void Press(Func<Task> way,string answer){File.WriteAllText(calls,"");File.Delete(ran);var task=way();PumpUntil(()=>surface.HasPrompt||task.IsCompleted);if(answer!="")surface.Activate(answer);Finish(task);}
        Task Opened()=>Invoke(window,"CheckExternalChanges",false,true);
        bool Built()=>File.ReadAllLines(calls).Contains("build");
        UpdateState.Mark(mark,"fixture");status(changed,"","");Press(Opened,"plugin_prompt:build");
        Check(Ran().SequenceEqual(["after update: True"])&&!Built()&&!File.Exists(mark),"a stopped update: \"Update the game\" finishes it, once, and builds no plugins");
        Check(surface.PluginBuildReason==""&&!surface.OperationRunning,"and nothing is left to update");
        UpdateState.Mark(mark,"fixture");status(changed,"","");Press(()=>Invoke(window,"Action","act:build"),"");
        Check(Ran().Length==1&&!Built()&&!File.Exists(mark),"the Mods page's button does the same");
        UpdateState.Mark(mark,"fixture");status(changed,"","");Press(()=>Invoke(window,"Action","act:rebuild"),"rebuild_prompt:update");
        Check(Ran().Length==1&&!Built()&&!File.Exists(mark),"and \"Update plugins\" of the rebuild question");
        File.WriteAllText(p.PathIn("plugin-left"),"");UpdateState.Mark(mark,"fixture");status("the plugin example isn't in the game","","");Press(Opened,"plugin_prompt:build");
        Check(Ran().Length==1&&Built()&&!File.Exists(mark),"a plugin that still waits after the update is built then");
        File.Delete(p.PathIn("plugin-left"));File.WriteAllText(p.PathIn("fail"),"");UpdateState.Mark(mark,"fixture");status(changed,"","");Press(Opened,"plugin_prompt:build");
        Check(Ran().Length==1&&!Built()&&File.Exists(mark)&&surface.HasPrompt&&!surface.OperationRunning,"an update that fails again says so and stays to be finished");
        surface.Activate("modal:yes");Check(!surface.HasPrompt,"(its message closes)");
        File.Delete(p.PathIn("fail"));UpdateState.Mark(mark,"fixture");status(changed,"","");Press(Opened,"plugin_prompt:cancel");
        Check(Ran().Length==0&&!Built()&&File.Exists(mark),"\"Later\" builds nothing, and the update stays to be finished");
        File.Delete(mark);status(changed,"","");Press(Opened,"plugin_prompt:build");
        Check(Ran().Length==0&&Built(),"without a stopped update the button builds as before");
    }
    static void Finish(Task task){PumpUntil(()=>task.IsCompleted);task.GetAwaiter().GetResult();}
    public static void Controller(string root)
    {
        string fixture=Path.Combine(root,"change-controller");Directory.CreateDirectory(Path.Combine(fixture,"runtime"));Directory.CreateDirectory(Path.Combine(fixture,"tools"));
        File.WriteAllText(Path.Combine(fixture,"tools","os_mods.py"),"""
import json,sys,pathlib,time
root=pathlib.Path(__file__).resolve().parent.parent
cmd=sys.argv[1]
with (root/'calls.txt').open('a') as f:f.write(cmd+'\n')
if cmd=='status':
 if (root/'hold-status').exists():
  (root/'status-started').touch()
  while (root/'hold-status').exists():time.sleep(.01)
 print((root/'status.json').read_text())
elif cmd=='enable' and (root/'fail-enable').exists():print('RESULT '+json.dumps({'ok':False,'error':'synthetic failure'}))
else:
 print('RESULT '+json.dumps({'ok':True}))
 if not (root/'retain-status').exists():(root/'status.json').write_text('{"mods":[]}')
""");
        var p=new Project(fixture,Project.CurrentPlatform);Directory.CreateDirectory(Path.GetDirectoryName(p.GameExecutable)!);File.WriteAllText(p.GameExecutable,"fixture");Directory.CreateDirectory(p.PathIn("mods"));File.WriteAllText(p.PathIn("mods","mods.json"),"{\"mods\":{}}");
        var changes=new ModChanges(p);changes.Scan();
        var window=new MainWindow([],fixture,enableBackgroundActions:false);var surface=window.Surface;
        void Status(string build="",string refresh="",string vanilla="")=>File.WriteAllText(p.PathIn("status.json"),JsonSerializer.Serialize(new {mods=Array.Empty<object>(),needs_build=build,needs_refresh=refresh,needs_build_vanilla=vanilla}));
        File.WriteAllText(p.PathIn("retain-status"),"");
        Status(refresh:"newly imported plugin");
        Finish(Invoke(window,"ModCommand","enable",new[]{"imported"},true,null!));
        Status(refresh:"newly imported plugin");
        Finish(Invoke(window,"CheckExternalChanges",false,false));
        Check(!surface.HasPrompt,"launcher import does not immediately show an update warning");
        File.Delete(p.PathIn("retain-status"));
        Status(refresh:"plugin observed while choosing a folder");
        var choosing=Invoke(window,"AddLocalMod");
        Check(surface.HasPrompt&&!choosing.IsCompleted,"local import owns the flow before opening the folder picker");
        Finish(Invoke(window,"CheckExternalChanges",false,true));
        Check(!(bool)typeof(OpenSmash.Visuals.ClassicSurface).GetField("_pluginPrompt",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(surface)!,"folder-picker focus checks cannot open a plugin warning");
        surface.Activate("modal:no");Finish(choosing);
        Check(!(bool)typeof(MainWindow).GetField("_addingLocalMod",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(window)!,"cancelled folder selection releases the import guard");
        File.WriteAllText(p.PathIn("hold-status"),"");
        var racing=Invoke(window,"CheckExternalChanges",false,false);
        PumpUntil(()=>File.Exists(p.PathIn("status-started")));
        File.WriteAllText(p.PathIn("retain-status"),"");
        var importing=Invoke(window,"ModCommand","enable",new[]{"linked-import"},true,null!);
        File.Delete(p.PathIn("hold-status"));
        PumpUntil(()=>racing.IsCompleted||surface.HasPrompt);
        Check(!surface.HasPrompt,"an in-flight pre-import status check cannot show an update prompt");
        Finish(racing);Finish(importing);
        Finish(Invoke(window,"CheckExternalChanges",false,false));
        Check(!surface.HasPrompt,"focus after import completion keeps the imported plugin warning acknowledged");
        File.Delete(p.PathIn("retain-status"));
        Status("the plugin example isn't in the game","DLL also changed");
        var check=Invoke(window,"CheckExternalChanges",false,true);PumpUntil(()=>surface.HasPrompt||check.IsCompleted);
        Check(surface.PluginBuildReason.Length>0&&surface.PluginRefreshReason.Length>0&&surface.HasPrompt,"external check consumes both backend readiness reasons");
        surface.Activate("plugin_prompt:build");Finish(check);
        var calls=File.ReadAllLines(p.PathIn("calls.txt"));Check(calls.Contains("build")&&!calls.Contains("refresh"),"game-link reason takes precedence over DLL refresh");
        StoppedUpdate(window,p,Status);
        Status("the plugin queued isn't in the game");
        check=Invoke(window,"CheckExternalChanges",false,true);
        Finish(Invoke(window,"Action","play"));
        PumpUntil(()=>surface.HasPrompt||check.IsCompleted);surface.Activate("plugin_prompt:cancel");Finish(check);
        Check(!surface.GameRunning&&!surface.HasPrompt,"Play queued during discovery is cancelled with the readiness prompt");
        File.WriteAllText(p.PathIn("calls.txt"),"");Status(refresh:"plugin DLL stale");
        check=Invoke(window,"CheckExternalChanges",false,true);PumpUntil(()=>surface.HasPrompt||check.IsCompleted);surface.Activate("plugin_prompt:build");Finish(check);
        calls=File.ReadAllLines(p.PathIn("calls.txt"));Check(calls.Contains("refresh")&&!calls.Contains("build"),"DLL-only change refreshes plugins without rebuilding game");
        Status(refresh:"plugin DLL stale");check=Invoke(window,"CheckExternalChanges",false,true);PumpUntil(()=>surface.HasPrompt||check.IsCompleted);surface.Activate("plugin_prompt:cancel");Finish(check);
        check=Invoke(window,"CheckExternalChanges",false,false);Finish(check);Check(!surface.HasPrompt,"cancelled prompt is not repeated on every focus event");
        Finish(Invoke(window,"Action","mods:refresh"));Check(!surface.HasPrompt,"nor with every visit to Mods");
        var playCheck=(Task<bool>)typeof(MainWindow).GetMethod("PrepareExternalChanges",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(window,[true,false])!;
        PumpUntil(()=>surface.HasPrompt||playCheck.IsCompleted);Check(surface.HasPrompt,"Play rechecks a dismissed stale-plugin warning");surface.Activate("plugin_prompt:play");Finish(playCheck);Check(playCheck.Result,"Play anyway preserves original bypass choice");
        surface.SetLaunchMode("vanilla");Status("mod plugin needs linking");
        playCheck=(Task<bool>)typeof(MainWindow).GetMethod("PrepareExternalChanges",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(window,[true,false])!;
        Finish(playCheck);Check(playCheck.Result&&!surface.HasPrompt,"vanilla preflight ignores mod-only linking work");
        Status("game changed",vanilla:"runtime newer than game");
        playCheck=(Task<bool>)typeof(MainWindow).GetMethod("PrepareExternalChanges",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(window,[true,false])!;
        PumpUntil(()=>surface.HasPrompt||playCheck.IsCompleted);Check(surface.HasPrompt,"vanilla play still asks to rebuild an updated game");surface.Activate("plugin_prompt:cancel");Finish(playCheck);Check(!playCheck.Result,"cancel prevents starting stale vanilla game");surface.SetLaunchMode("mods");
        Status();Directory.CreateDirectory(p.PathIn("mods","offline-added"));File.WriteAllText(p.PathIn("fail-enable"),"");
        check=Invoke(window,"CheckExternalChanges",false,true);PumpUntil(()=>surface.HasPrompt||check.IsCompleted);Check(surface.HasPrompt,"reopening detects an offline-added mod");surface.Activate("newmods:build");Finish(check);
        Check(changes.Scan().Contains("offline-added"),"failed mod build is not acknowledged");surface.Activate("modal:yes");File.Delete(p.PathIn("fail-enable"));
        check=Invoke(window,"CheckExternalChanges",false,true);PumpUntil(()=>surface.HasPrompt||check.IsCompleted);surface.Activate("newmods:build");Finish(check);
        Check(changes.Scan().Length==0,"retry enables and remembers externally added mod only after success");
        File.Delete(p.PathIn("status-started"));File.WriteAllText(p.PathIn("hold-status"),"");Status(refresh:"plugin seen while --play waits");
        var straight=new MainWindow(["--play"],fixture,enableBackgroundActions:false);bool Waits()=>(string)typeof(MainWindow).GetField("_playQueued",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(straight)! is not "";
        check=Invoke(straight,"CheckExternalChanges",false,true);PumpUntil(()=>File.Exists(p.PathIn("status-started")));
        straight.Show();Dispatcher.UIThread.RunJobs();
        Check(Waits()&&!check.IsCompleted&&!straight.Surface.GameRunning,"--play during the start-up check waits for it, as the button does");
        File.Delete(p.PathIn("hold-status"));PumpUntil(()=>straight.Surface.HasPrompt||check.IsCompleted);straight.Surface.Activate("plugin_prompt:cancel");Finish(check);
        Check(!Waits()&&!straight.Surface.GameRunning,"cancelling that check's prompt cancels --play too");straight.Close();
        Status(refresh:"close while prompting");check=Invoke(window,"CheckExternalChanges",false,true);PumpUntil(()=>surface.HasPrompt||check.IsCompleted);window.Close();Finish(check);Check(!surface.HasPrompt,"closing resolves pending prompt without launching work");
    }
}
