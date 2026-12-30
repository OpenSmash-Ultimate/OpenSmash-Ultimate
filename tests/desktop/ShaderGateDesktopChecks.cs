using System.Reflection;
using Avalonia.Headless;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// Play shut until every shader is prepared (MainWindow.ShaderGate.cs, Visuals/ShaderProgress.cs), with a tools/shader_aot.py that only
// keeps dump/shadercache/prepared.json: the bar, the cards, a failure with TRY AGAIN, a second with PLAY ANYWAY.
static class ShaderGateDesktopChecks
{
    const string Tool="""
        import json,pathlib,sys,time
        root=pathlib.Path('.');cache=root/'dump'/'shadercache';cache.mkdir(parents=True,exist_ok=True);file=cache/'prepared.json'
        def put(**k):
            text=json.dumps(k).ljust(1024);new=cache/'prepared.new';new.write_text(text)
            try:new.replace(file)
            except OSError:file.write_text(text)   # (the launcher is reading it: as tools/shader_ready.py save)
        now=json.loads(file.read_text()) if file.exists() else {'state':'needed'}
        if '--state' in sys.argv:
            with (root/'shader-asks.txt').open('a') as f:f.write('x')
            print('a warning first');print(json.dumps(now));sys.exit(0)
        with (root/'shader-runs.txt').open('a') as f:f.write(' '.join(sys.argv[1:])+'\n')
        if (root/'shader-full').exists():sys.exit(10)   # (nothing can be written)
        if (root/'shader-fail').exists():
            put(state='failed',code='disk_full',why='No space left on device',tries=now.get('tries',0)+1);sys.exit(10)
        put(state='running',done=42,total=100,left_s=130,what='pipelines')
        while not (root/'shader-release').exists():time.sleep(.05)
        put(state='ready',done=100,total=100);sys.exit(0)
        """;

    // one that knows two renderers: Direct3D 11's shaders take "hours" (until shader-release), the other's are made at once
    const string ByRenderer="""
        import json,pathlib,sys,time
        root=pathlib.Path('.');cache=root/'dump'/'shadercache';file=cache/'prepared.json'
        ini=[p for p in (root/'config'/'display.ini',root/'display.ini') if p.exists()]
        draws='direct3d11' if ini and 'renderer = direct3d11' in ini[0].read_text(encoding='utf-8') else 'vulkan'
        def put(**k):
            text=json.dumps(dict(k,draws=draws)).ljust(1024);new=cache/'prepared.new';new.write_text(text)
            try:new.replace(file)
            except OSError:file.write_text(text)   # (the launcher is reading it: as tools/shader_ready.py save)
        now=json.loads(file.read_text()) if file.exists() else {}
        if '--state' in sys.argv:
            print(json.dumps(now if now.get('draws')==draws and now['state']=='ready' else {'state':'needed'}));sys.exit(0)
        with (root/'shader-runs.txt').open('a') as f:f.write(draws+'\n')
        put(state='running',done=1,total=100,left_s=9000,what='direct3d11')
        while draws=='direct3d11' and not (root/'shader-release').exists():time.sleep(.05)
        put(state='ready',done=100,total=100);sys.exit(0)
        """;

    public static void Run(MainWindow window,Project project,Action<bool,string> check,Action<string> capture)
    {
        void Is(bool good,string what)=>check(good,"shaders before Play: "+what);
        var surface=window.Surface;const BindingFlags Own=BindingFlags.Instance|BindingFlags.NonPublic;
        object? Field(object of,string name)=>of.GetType().GetField(name,Own)!.GetValue(of);
        object? Call(string method,params object?[] with)=>typeof(MainWindow).GetMethod(method,Own)!.Invoke(window,with);
        ShaderGate Gate()=>(ShaderGate)Call("Shaders")!;
        // (read while a stand-in may be adding its line: without the sharing its own open failed at times, and it ended there)
        static string[] Lines(string path){using var f=new StreamReader(new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete));return f.ReadToEnd().Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries);}
        void Until(Func<bool> good,string what)
        {
            var end=DateTime.UtcNow.AddSeconds(20);
            while(!good()){Call("GateTick");Dispatcher.UIThread.RunJobs();if(DateTime.UtcNow>end)throw new TimeoutException("shaders before Play: "+what);Thread.Sleep(20);}
        }
        string tool=project.PathIn("tools","shader_aot.py"),file=project.PathIn("dump","shadercache","prepared.json"),runs=project.PathIn("shader-runs.txt"),
               release=project.PathIn("shader-release"),fail=project.PathIn("shader-fail"),full=project.PathIn("shader-full");
        bool Starts()   // (what every start of the game asks, --play before the first answer too)
        {
            var may=(Task<bool>)Call("ShadersLetPlay")!;Until(()=>may.IsCompleted,"the question before a start is answered");return may.Result;
        }
        void NewGate()=>typeof(MainWindow).GetField("_gate",Own)!.SetValue(window,null);
        var background=typeof(MainWindow).GetField("_backgroundActions",Own)!;object backgroundWas=background.GetValue(window)!;
        string? toolBefore=File.Exists(tool)?File.ReadAllText(tool):null,auto=Environment.GetEnvironmentVariable("OPENSMASH_SHADERS_AUTO");
        string view=surface.CurrentView,mode=surface.LaunchMode;double? clock=surface.FrozenTime;var asked=new List<string>();Action<string> note=id=>{if(id is "play" or "shaders:why"||id.StartsWith("room:"))asked.Add(id);};   // (the page asks for more: SSBU Arena's state)
        Environment.SetEnvironmentVariable("OPENSMASH_SHADERS_AUTO",null);
        surface.ActionRequested+=note;
        try
        {
            File.WriteAllText(tool,Tool);
            Call("WatchShaders");
            Is(!Gate().Open,"shut before the first answer");
            Until(()=>Gate().Fraction>.4f,"the preparation started and its bar moves");
            Is(File.ReadAllText(runs).Trim()=="--priority high","started once, by itself, with every core");
            Is((bool)Field(surface,"_shaderUi")!&&Math.Abs((float)Field(surface,"_shaderFrac")!-.42f)<.001f&&((string)Field(surface,"_shaderEta")!).Contains('3'),"the bar has the part done and the time left");
            surface.FrozenTime=10;surface.Navigate("play");surface.FrozenTime=19;capture("launcher-play-preparing");
            string language=UiLocale.Preference;
            foreach(string code in new[]{"de","fr","ja"}){UiLocale.Select(code);surface.ShowShaderProgress();capture("launcher-play-preparing-"+code);}
            UiLocale.Select(language);
            foreach(string card in new[]{"play:vanilla","play:mods","hdr:play","play:room:host"})surface.Activate(card);
            Is(asked.Count==0,"no card starts the game meanwhile");
            File.WriteAllText(release,"");
            Until(()=>Gate().Open,"done: Play opens");
            Is(!(bool)Field(surface,"_shaderUi")!&&Lines(runs).Length==1,"the bar goes, and nothing is prepared twice");
            surface.Activate("play:mods");Is(asked.SequenceEqual(["play"]),"the card starts the game");asked.Clear();

            // a new driver: needed again, and the disk is full
            File.Delete(file);File.WriteAllText(fail,"");
            Call("AskShaders");Until(()=>Gate().Now==ShaderGate.Phase.Failed,"a failure is seen");
            surface.CancelChangePrompt();if(surface.HasPrompt)surface.Activate("modal:no");
            surface.Activate("play:vanilla");Is(!Gate().Open&&asked.SequenceEqual(["shaders:why"]),"a card says why instead");asked.Clear();
            surface.Navigate("play");capture("launcher-play-shaders-failed");Is((string)Field(surface,"_helpShown")! =="The shaders could not be prepared.","the Play page says it before a panel is opened");
            Call("ShowShaderFailure");capture("launcher-shaders-failed");
            surface.Activate("modal:mid");Is(!Gate().Open&&Call("WithShaderWord",[null])==null,"no PLAY ANYWAY after the first failure");
            Call("ShowShaderFailure");surface.Activate("modal:yes");
            Until(()=>Gate().CanPlayAnyway,"TRY AGAIN runs it again, and it fails once more");
            if(surface.HasPrompt)surface.Activate("modal:no");
            Call("ShowShaderFailure");capture("launcher-shaders-failed-twice");
            surface.Activate("modal:no");
            UiLocale.Select("de");capture("launcher-play-shaders-failed-de");Call("ShowShaderFailure");capture("launcher-shaders-failed-twice-de");surface.Activate("modal:no");
            UiLocale.Select("fr");capture("launcher-play-shaders-failed-fr");UiLocale.Select(language);Call("ShowShaderFailure");
            surface.Activate("modal:mid");
            Is(Gate().Open&&Call("WithShaderWord",[null]) is IReadOnlyDictionary<string,string> told&&told[ShaderGate.AnywayVariable]=="1"&&told[ShaderGate.WhyVariable]=="disk_full","PLAY ANYWAY after the second: open, and the game is told");
            File.Delete(fail);Call("RetryShaders");Until(()=>Gate().Now==ShaderGate.Phase.Ready,"space again: TRY AGAIN finishes it");

            // the mods changed, however short it took: asked again; "Check mods" and a start's own apply ask nothing, and PLAY ANYWAY stays
            string mods=project.PathIn("tools","os_mods.py"),asks=project.PathIn("shader-asks.txt");string? modsBefore=File.Exists(mods)?File.ReadAllText(mods):null;
            int Asks()=>(int)new FileInfo(asks).Length;
            void Quiet(){var end=DateTime.UtcNow.AddSeconds(.6);Until(()=>DateTime.UtcNow>end,"a moment passes");}
            void Mods(string method,params object?[] with){var one=(Task)Call(method,with)!;while(!one.IsCompleted){Dispatcher.UIThread.RunJobs();Thread.Sleep(5);}one.GetAwaiter().GetResult();}
            File.WriteAllText(mods,"import sys\nprint('RESULT {\"ok\": true, \"conflicts\": [], \"updates\": [], \"names\": []}')\nprint('{}')\n");
            try
            {
                Quiet();int n=Asks();
                Mods("ModCommand","switch",new[]{"a mod","on"},false,null);Until(()=>Asks()==n+1&&Gate().Open,"a short change is asked about");Quiet();Is(Asks()==n+1,"once");
                Mods("ModCommand","apply",null,false,null);Mods("CheckMods");surface.Activate("check_prompt:close");Quiet();Is(Asks()==n+1,"a start's own apply and a check of the mods ask nothing");
                File.Delete(file);File.WriteAllText(fail,"");Call("AskShaders");Until(()=>Gate().Now==ShaderGate.Phase.Failed,"it fails");if(surface.HasPrompt)surface.Activate("modal:no");
                Call("RetryShaders");Until(()=>Gate().CanPlayAnyway,"twice");if(surface.HasPrompt)surface.Activate("modal:no");
                Is(Gate().PlayAnyway(),"PLAY ANYWAY");n=Asks();
                Mods("CheckMods");surface.Activate("check_prompt:close");Quiet();Is(Gate().Open&&Asks()==n,"Check mods keeps PLAY ANYWAY");
                File.Delete(fail);Mods("ModCommand","switch",new[]{"a mod","on"},false,null);Until(()=>Gate().Now==ShaderGate.Phase.Ready,"a change ends it: prepared, and ready");Is(Asks()>n,"after it was asked");
            }
            finally{if(modsBefore!=null)File.WriteAllText(mods,modsBefore);else File.Delete(mods);if(File.Exists(asks))File.Delete(asks);}

            // Direct3D 11 (Linux: DXVK) takes hours: asked before, and going back ends it and opens Play
            string display=project.ConfigFile("display.ini"),drawsWith=surface.GetSetting("renderer");string? displayWas=File.Exists(display)?File.ReadAllText(display):null;
            bool Set(string value)=>OpenSmash.Core.IniFile.Value(display,null,"renderer",last:true)==value;
            string[] Ran()=>Lines(runs);
            void Chooses(string value){surface.ChangeSetting("renderer",value);}
            File.Delete(release);File.WriteAllText(tool,ByRenderer);File.Delete(runs);Chooses("auto");NewGate();
            Until(()=>Gate().Open,"Auto's shaders are made");Is(!surface.HasPrompt&&Ran().SequenceEqual(["vulkan"]),"Auto asks nothing");
            Chooses("direct3d11");Is(surface.HasPrompt&&Set("auto")&&surface.GetSetting("renderer")=="auto","Direct3D 11 is asked about before anything is changed");
            capture("launcher-renderer-hours");
            surface.Activate("modal:no");UiLocale.Select("de");Chooses("direct3d11");capture("launcher-renderer-hours-de");UiLocale.Select(language);
            surface.Activate("modal:no");Quiet2();Is(Set("auto")&&Gate().Open&&Ran().Length==1,"Cancel: nothing is changed, Play is open");
            Chooses("direct3d11");surface.Activate("modal:yes");Is(Set("direct3d11")&&!surface.HasPrompt,"Change: it is set");
            Until(()=>!Gate().Open&&Ran().Length==2&&Gate().LeftS>=9000,"its preparation runs, for hours, Play shut");
            Quiet2();Is(!surface.HasPrompt,"and what was asked is not said again");
            Chooses("auto");Is(Set("auto")&&!surface.HasPrompt,"back to Auto without a question");
            Until(()=>Gate().Open,"Play is open again");Is(Field(window,"_shaderCancel")==null&&Ran().SequenceEqual(["vulkan","direct3d11","vulkan"]),"the long preparation was ended ("+string.Join(" ",Ran())+")");
            void Game(string value){foreach(string key in new[]{"renderer","renderer_menu"})OpenSmash.Core.IniFile.Set(display,null,key,value,every:true);Call("AskShaders");}   // (as the game's menu writes it; asked after every game)
            Game("direct3d11");Until(()=>surface.HasPrompt&&!Gate().Open,"chosen in the game's menu: said, with the way back");capture("launcher-renderer-changed");
            surface.Activate("modal:yes");Is(Set("auto"),"Back to Auto");Until(()=>Gate().Open,"and Play is open again");
            Game("direct3d11");Until(()=>surface.HasPrompt,"once more");surface.Activate("modal:no");Quiet2();Is(Set("direct3d11")&&!Gate().Open&&!surface.HasPrompt,"OK: it goes on");
            File.WriteAllText(release,"");Until(()=>Gate().Open,"to its end, and Play opens");
            Chooses("auto");Until(()=>Gate().Open&&Ran()[^1]=="vulkan","Auto again");

            // a first install: the shaders come after the build, and only with the last of them is it "Ready!"
            File.Delete(file);File.Delete(release);File.WriteAllText(tool,Tool);if(File.Exists(runs))File.Delete(runs);NewGate();surface.FrozenTime=30;
            var heard=new List<MenuSound>();MenuSounds.Heard=heard.Add;surface.WipeWhenFrozen=true;var gateOf=surface.ShaderGate;
            DateTime Time(string name)=>(DateTime)Field(surface,name)!;
            string Row()=>((System.Collections.IList)Field(surface,"_steps")!).Cast<object>().Select(step=>step.GetType().GetField("Title")!.GetValue(step)+":"+step.GetType().GetField("State")!.GetValue(step)).Last();
            void Built(){surface.BeginInstall();surface.ReceiveInstallLine("[1/2] Check this PC");surface.ReceiveInstallLine("[2/2] Build the game");surface.EndInstall(0);Gate().Built();Call("AskShaders");}
            try
            {
                Built();Is(surface.SetupWaits&&surface.Progress<1&&!heard.Contains(MenuSound.Land),"the build has ended, the setup has not");
                Until(()=>Gate().Fraction>.4f&&Row()=="Prepare the shaders:run","the shaders are its last step");double part=surface.Progress;var ended=Time("_jobEnd");
                Is(surface.SetupWaits&&!Gate().Open&&part is >.5 and <1&&!heard.Contains(MenuSound.Land),"they have their part of the percentage, and it is not ready ("+part+")");capture("setup-shaders");
                surface.FrozenTime=31;File.WriteAllText(release,"");Until(()=>!surface.SetupWaits,"the last one ends it");
                Is(Gate().Open&&surface.Progress==1&&Row()=="Prepare the shaders:done"&&heard.Count(one=>one==MenuSound.Land)==1&&Time("_jobEnd")>ended,"Ready with Play open, and their time is in it");surface.FrozenTime=36;capture("setup-ready");
                if(OperatingSystem.IsWindows()){surface.ReceiveInstallLine("glslang could not be set up: Vulkan will have no shader translator");surface.FrozenTime=38;capture("setup-no-vulkan");}
                File.Delete(file);File.WriteAllText(fail,"");Built();Until(()=>Gate().Now==ShaderGate.Phase.Failed,"a failure after the build");if(surface.HasPrompt)surface.Activate("modal:no");
                Is(surface.SetupWaits&&Row()=="Prepare the shaders:fail","is not ready either");surface.FrozenTime=40;capture("setup-shaders-failed");
                Call("RetryShaders");Until(()=>Gate().CanPlayAnyway,"nor after the second");if(surface.HasPrompt)surface.Activate("modal:no");Call("ShowShaderFailure");surface.Activate("modal:mid");Is(!surface.SetupWaits&&Gate().Open,"Play anyway: over, as Play is open");
                File.Delete(fail);Built();Until(()=>Gate().Now==ShaderGate.Phase.Ready&&!surface.SetupWaits,"and with every shader there it is ready at once");
                surface.ShaderGate=()=>null;surface.BeginInstall();surface.EndInstall(0);Is(!surface.SetupWaits&&surface.Progress==1,"prepared by hand: ready with the build, as before");
            }
            finally{MenuSounds.Heard=_=>{};surface.WipeWhenFrozen=false;surface.ShaderGate=gateOf;surface.Activate("act:continue");}
            void Quiet2(){var end=DateTime.UtcNow.AddSeconds(1);Until(()=>DateTime.UtcNow>end,"a moment passes");}
            Chooses(drawsWith=="direct3d11"?"auto":drawsWith);if(displayWas!=null)File.WriteAllText(display,displayWas);
            if(File.Exists(file))File.Delete(file);File.WriteAllText(tool,Tool);

            // a build while they are prepared, as an update that begins by itself at the launcher's start: the preparation's process is gone
            // before the build runs, nothing is said to have failed, and it goes on after it
            string beat=project.PathIn("shader-beat"),saw=project.PathIn("build-saw.txt"),builder=project.PathIn("tools","made_up_build.py"),modTool=project.PathIn("tools","os_mods.py");
            Task Tools(string command)=>(Task)typeof(MainWindow).GetMethod("Python",Own,[typeof(string),typeof(string[]),typeof(Action<string>),typeof(CancellationToken)])!.Invoke(window,["os_mods.py",new[]{command},null,CancellationToken.None])!;
            string? modToolWas=File.Exists(modTool)?File.ReadAllText(modTool):null;
            const string Looks="import pathlib,sys,time\nbeat=pathlib.Path('shader-beat');a=beat.read_text() if beat.exists() else '';time.sleep(.6)\nwith open('build-saw.txt','a') as f:f.write(('running' if (beat.read_text() if beat.exists() else '')!=a else 'gone')+'\\n')\nprint('RESULT {\"ok\": true, \"mods\": []}')\n";
            string own=project.PathIn("build","ssbu_new.exe");   // (what stands for the game's program: it waits for a word that never comes)
            File.WriteAllText(tool,Tool.Replace("put(state='running'","own=root/'build'/'ssbu_new.exe';import subprocess;game=subprocess.Popen([str(own)],stdin=subprocess.PIPE,stdout=subprocess.DEVNULL) if own.exists() else None;put(state='running'")
                .Replace("time.sleep(.05)","((root/'shader-beat').write_text(str(time.time())),time.sleep(.05))").Replace("left_s=130","left_s=130,at=time.time()")
                .Replace("print(json.dumps(now))","print(json.dumps({'state':'needed'} if now.get('state')=='running' and time.time()-(root/'shader-beat').stat().st_mtime>.4 else now))"));   // (as the real one: a run that was ended is no run)
            File.WriteAllText(builder,Looks);File.WriteAllText(modTool,Looks);
            try
            {
                foreach(var (way,build,ends) in new (string,Func<Task>,bool)[]
                {
                    ("an update's build",()=>(Task)Call("RunUpdateStep",new Command(project.Python,[builder],project.Root),"made_up_build.log",CancellationToken.None,null)!,true),
                    ("the plugins' build",()=>Tools("build"),true),
                    ("a plugin's refresh",()=>Tools("refresh"),true),
                    ("HDR's build",()=>(Task)Call("HdrTool","os_mods.py",new[]{"build"},CancellationToken.None,0,0)!,true),
                    ("the look for an open game, before an update",async()=>{await (Task<bool>)Call("GameElsewhere")!;await ProcessRunner.Run(new Command(project.Python,[builder],project.Root),_=>{},CancellationToken.None);},true),
                    ("a look at the mods",()=>Tools("status"),false),
                })
                {
                    File.Delete(release);if(File.Exists(file))File.Delete(file);if(File.Exists(saw))File.Delete(saw);if(File.Exists(runs))File.Delete(runs);
                    NewGate();Until(()=>Gate().Fraction>.4f&&File.Exists(beat),"the shaders are prepared");
                    surface.OperationRunning=true;var task=build();Until(()=>task.IsCompleted,way+" ends");task.GetAwaiter().GetResult();
                    bool gone=File.ReadAllText(saw).Trim()=="gone";
                    Is(gone==ends&&Ran().Length==1,way+(ends?": the preparation is gone before it runs, and does not come back meanwhile":" leaves it running"));
                    Is(Gate().Now!=ShaderGate.Phase.Failed&&!surface.HasPrompt,"nothing is said to have failed");
                    surface.SetOperationLabel("Rebuilding the game");surface.ShowShaderProgress();surface.InvalidateVisual();using(window.CaptureRenderedFrame()){}
                    string bar=(((string Detail,float,string)?)Field(surface,"_job"))?.Detail??"",reader=(string)typeof(OpenSmash.Visuals.ClassicSurface).GetMethod("PageWords",Own)!.Invoke(surface,null)!;
                    Is(bar==(ends?"Rebuilding the game":"Preparing shaders")&&reader.Contains(bar),"the bar and a screen reader name what runs ("+bar+"; "+reader+")");
                    surface.OperationRunning=false;if(gone)Until(()=>Ran().Length==2&&Gate().Fraction>.4f,"it goes on after "+way);
                    File.WriteAllText(release,"");Until(()=>Gate().Open,"to its end, and Play opens");
                }
                if(OperatingSystem.IsWindows())
                {   // (it runs the game's own program: an update that begins by itself, and one that is pressed, do not take it for an open game; one that is open is seen)
                    Directory.CreateDirectory(Path.GetDirectoryName(own)!);File.Copy(Path.Combine(Environment.SystemDirectory,"cmd.exe"),own,true);
                    bool Beside(string method,params object?[] with){var task=(Task<bool>)Call(method,with)!;Until(()=>task.IsCompleted,method);return task.Result;}
                    File.Delete(release);File.Delete(file);File.Delete(runs);NewGate();Until(()=>Gate().Fraction>.4f&&CompleteSave.GameRunning(project.Root),"its program runs");
                    surface.OperationRunning=true;
                    Is(!Beside("GameBeside",project),"an update that begins by itself begins beside the preparation");
                    Is(!Beside("GameElsewhere")&&!surface.HasPrompt&&!CompleteSave.GameRunning(project.Root),"a pressed one too: its program is gone, no game to close is asked for");
                    if(surface.HasPrompt)surface.Activate("modal:no");
                    Thread.Sleep(500);   // (the made-up tool takes a run that wrote just now for one that runs)
                    surface.OperationRunning=false;File.WriteAllText(release,"");Until(()=>Gate().Open,"and it goes on to its end");
                    var game=System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(own){RedirectStandardInput=true,RedirectStandardOutput=true,UseShellExecute=false,CreateNoWindow=true})!;
                    try{Until(()=>CompleteSave.GameRunning(project.Root),"a game is open");Is(Beside("GameBeside",project)&&Beside("GameElsewhere")&&surface.HasPrompt,"an open game still keeps an update from beginning");surface.Activate("modal:no");}
                    finally{game.Kill();game.WaitForExit();game.Dispose();}
                    for(int i=0;i<50&&File.Exists(own);i++)try{File.Delete(own);}catch(Exception e)when(e is IOException or UnauthorizedAccessException){Thread.Sleep(100);}
                }
                // and none begins beside a build: asked for by hand, or a question answered when one has begun meanwhile
                int ran=Ran().Length;surface.OperationRunning=true;
                foreach(string way in new[]{"RebuildShaders","CompileShaders"})
                {
                    var task=(Task)(way=="CompileShaders"?Call(way,"medium"):Call(way))!;Until(()=>task.IsCompleted,way+" ends");
                    Is(surface.HasPrompt&&File.Exists(file)&&Ran().Length==ran,way+" beside a build: said, nothing deleted or begun");surface.Activate("modal:no");
                }
                surface.OperationRunning=false;
            }
            finally{surface.OperationRunning=false;File.Delete(builder);if(modToolWas!=null)File.WriteAllText(modTool,modToolWas);else File.Delete(modTool);if(File.Exists(file))File.Delete(file);File.WriteAllText(tool,Tool);}

            if(OperatingSystem.IsWindows()&&project.Platform==DesktopPlatform.Windows)
            {   // (what a slow disk's build left to be stored: after the shaders, once, ended before a build, and taken up again after it)
                string later=project.PathIn("build","compact_later.txt"),store=project.PathIn("tools","compact.py"),stored=project.PathIn("stored.txt");string? storeWas=File.Exists(store)?File.ReadAllText(store):null;
                File.WriteAllText(store,"import sys,time,os\nopen('stored.txt','a').write(' '.join(sys.argv[1:])+'\\n')\nwhile not os.path.exists('store-end'):time.sleep(.05)\nos.remove('build/compact_later.txt')\n");
                int Stores()=>File.Exists(stored)?Lines(stored).Length:0;
                try
                {
                    File.Delete(release);NewGate();Until(()=>Gate().Fraction>.4f,"the shaders are prepared");File.WriteAllText(later,"");Quiet2();Is(Stores()==0,"nothing is stored meanwhile");
                    File.WriteAllText(release,"");Until(()=>Stores()==1,"with them ready the rest is stored compressed");Is(File.ReadAllText(stored).Trim()=="--setting --later","the careful way");
                    var end=(Task)Call("EndStoring")!;while(!end.IsCompleted){Dispatcher.UIThread.RunJobs();Thread.Sleep(5);}Is(Field(window,"_store")==null&&File.Exists(later),"a build ends it");
                    File.WriteAllText(project.PathIn("store-end"),"");Until(()=>Stores()==2&&!File.Exists(later),"and it goes on after it");Quiet2();Is(Stores()==2,"to its end, once");
                }
                finally{foreach(string f in new[]{later,stored,project.PathIn("store-end")})for(int i=0;File.Exists(f);i++)try{File.Delete(f);}catch(IOException)when(i<100){Thread.Sleep(20);}   // (the stand-in may still be writing its line)
                    if(storeWas!=null)File.WriteAllText(store,storeWas);else File.Delete(store);if(File.Exists(file))File.Delete(file);}
            }

            {   // (the 14 GB copy an older set-up made, OpenSmash.Core CopyCleanup.cs: after the shaders, once, ended before a start and gone on with, said when it is gone, left alone with the switch off)
                string modules=project.PathIn("dump","modules"),copy=Path.Combine(modules,"base-01006a800016e000.nca"),free=project.PathIn("tools",CopyCleanup.Tool),ran=project.PathIn("free-runs.txt"),end=project.PathIn("free-end"),
                       state=project.PathIn("dump",CopyCleanup.StateFile),toldFile=project.PathIn("dump",CopyCleanup.ToldFile),save=project.PathIn("config","save_disk.txt");
                string? freeWas=File.Exists(free)?File.ReadAllText(free):null,saveWas=File.Exists(save)?File.ReadAllText(save):null;bool had=Directory.Exists(modules);
                File.WriteAllText(free,"""
                    import os,time
                    open('free-runs.txt','a').write('run\n')
                    while not os.path.exists('free-end'):time.sleep(.05)
                    said=open('free-end').read()
                    if 'done' in said:os.remove('dump/modules/base-01006a800016e000.nca')
                    open('dump/free_copy.json','w').write(said)
                    print('looking');print(said)
                    """);
                int Runs()=>File.Exists(ran)?Lines(ran).Length:0;
                bool Said(string part){surface.ReadSaveRow();typeof(ClassicSurface).GetMethod("LookAtSaveRow",Own)!.Invoke(surface,null);return ((string)Field(surface,"_saveText")!).StartsWith(UiLocale.Text(part));}
                bool Here()=>Field(window,"_free")!=null;
                void Free(string what,bool good)=>check(good,"the old copy of the game's data: "+what);
                void Ends(Task task){while(!task.IsCompleted){Dispatcher.UIThread.RunJobs();Thread.Sleep(5);}task.GetAwaiter().GetResult();}
                try
                {
                    Directory.CreateDirectory(modules);DiskSpace.SetSaving(project.Root,true);typeof(ClassicSurface).GetField("_saveDisk",Own)!.SetValue(surface,null);
                    File.Delete(release);if(File.Exists(file))File.Delete(file);NewGate();Until(()=>Gate().Fraction>.4f,"the shaders are prepared");File.WriteAllText(copy,"x");typeof(MainWindow).GetField("_freeTried",Own)!.SetValue(window,false);Quiet2();Free("nothing begins while shaders are prepared",Runs()==0);
                    File.WriteAllText(release,"");Until(()=>Runs()==1,"with them ready it is looked at");Free("the row says that it goes by itself",Said(CopyCleanup.Waits));
                    Ends((Task)Call("GameSourceReady",project)!);Free("a start of the game ends it first",!Here()&&File.Exists(copy));
                    Until(()=>Runs()==2,"and it goes on after it");Ends((Task)Call("EndStoring")!);Free("so does a build",!Here()&&File.Exists(copy));
                    Until(()=>Runs()==3,"and it goes on after that");
                    surface.Activate("storage:save_disk");Until(()=>!Here(),"the switch turned off ends it");Quiet2();Free("off: the copy is left alone, and the row says what on does",Runs()==3&&File.Exists(copy)&&Said(CopyCleanup.TurnOn));
                    capture("launcher-settings-storage-copy-off");
                    surface.Activate("storage:save_disk");Until(()=>Runs()==4,"turned on it begins");
                    File.WriteAllText(end,"{\"state\": \"kept\", \"why\": \"arena_old\", \"detail\": \"\"}");Until(()=>!Here(),"it answers");Quiet2();
                    Free("a copy that stays: the reason in the row, no message, not asked again",Runs()==4&&!surface.HasPrompt&&Said(CopyCleanup.Stays)&&((string)Field(surface,"_saveText")!).EndsWith(UiLocale.Text(CopyCleanup.Reasons["arena_old"])));
                    foreach(string code in new[]{"en","de","ja"}){string was=UiLocale.Preference;UiLocale.Select(code);surface.ReadSaveRow();capture("launcher-settings-storage-copy-stays-"+code);UiLocale.Select(was);}
                    File.WriteAllText(end,"{\"state\": \"done\", \"freed\": 14490000000, \"file\": \"C:/Games/Game.xci\"}");typeof(MainWindow).GetField("_freeTried",Own)!.SetValue(window,false);
                    Until(()=>surface.HasPrompt,"gone: it is said");object box=typeof(ClassicSurface).GetProperty("_modal",Own)!.GetValue(surface)!;string Of(string name)=>(box.GetType().GetProperty(name)?.GetValue(box)??box.GetType().GetField(name)?.GetValue(box)) as string??"";string body=Of("Body");
                    Free("how much, and the file that must stay: "+body,Of("Title")==CopyCleanup.DoneTitle&&body.Contains("14"+System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator+"5 GB")&&body.EndsWith("C:/Games/Game.xci"));
                    capture("launcher-copy-freed");surface.Activate("modal:yes");if(surface.HasPrompt)surface.Activate("modal:no");Quiet2();typeof(MainWindow).GetField("_freeSaid",Own)!.SetValue(window,false);Quiet2();
                    Free("once, and nothing is started any more",!surface.HasPrompt&&Runs()==5&&!File.Exists(copy)&&!Said(CopyCleanup.Waits));
                }
                finally
                {
                    File.WriteAllText(end,"{}");Ends((Task)Call("EndStoring")!);
                    foreach(string f in new[]{copy,ran,end,state,toldFile})for(int i=0;File.Exists(f);i++)try{File.Delete(f);}catch(IOException)when(i<100){Thread.Sleep(20);}
                    if(freeWas!=null)File.WriteAllText(free,freeWas);else File.Delete(free);if(saveWas!=null)File.WriteAllText(save,saveWas);else File.Delete(save);
                    typeof(ClassicSurface).GetField("_saveDisk",Own)!.SetValue(surface,null);surface.ReadSaveRow();if(!had)Directory.Delete(modules);if(File.Exists(file))File.Delete(file);
                }
            }

            background.SetValue(window,true);
            File.WriteAllText(file,"{\"state\":\"ready\"}");NewGate();Is(Gate().Now==ShaderGate.Phase.Asking&&Starts(),"started at once, before the first answer: waited for, and all is ready");
            // a disk so full that not even the failure can be written
            NewGate();File.Delete(file);File.WriteAllText(full,"");
            Is(!Starts(),"needed: no start");
            Until(()=>Gate().Now==ShaderGate.Phase.Failed,"it fails");if(surface.HasPrompt)surface.Activate("modal:no");
            Call("RetryShaders");Until(()=>Gate().CanPlayAnyway,"twice");if(surface.HasPrompt)surface.Activate("modal:no");
            int before=Lines(runs).Length;
            Is(Gate().PlayAnyway()&&Starts()&&Starts()&&Gate().Open&&Lines(runs).Length==before,"PLAY ANYWAY starts the game, again and again, though nothing could be written");
            Is(Call("WithShaderWord",[null]) is IReadOnlyDictionary<string,string> word&&word[ShaderGate.AnywayVariable]=="nostart","and the game takes the launcher's word");
            // a folder older than the launcher
            NewGate();File.WriteAllText(tool,"import sys;sys.exit(2)");
            Is(Starts()&&Gate().Open&&Lines(runs).Length==before,"an older OpenSmash's tool: Play is open, nothing is started");
        }
        finally
        {
            background.SetValue(window,backgroundWas);NewGate();
            surface.ActionRequested-=note;surface.ShaderGate=()=>null;surface.ShowShaderProgress();
            (Field(window,"_gateTimer") as DispatcherTimer)?.Stop();
            foreach(string f in new[]{file,runs,release,fail,full})if(File.Exists(f))File.Delete(f);
            if(toolBefore!=null)File.WriteAllText(tool,toolBefore);else File.Delete(tool);
            Environment.SetEnvironmentVariable("OPENSMASH_SHADERS_AUTO",auto);
            surface.SetLaunchMode(mode);surface.FrozenTime=10;surface.Navigate(view);surface.FrozenTime=clock;
        }
    }
}
