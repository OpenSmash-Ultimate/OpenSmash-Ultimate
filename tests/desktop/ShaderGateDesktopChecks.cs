using System.Reflection;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;

// Play shut until every shader is prepared (MainWindow.ShaderGate.cs, Visuals/ShaderProgress.cs), with a tools/shader_aot.py that only
// keeps dump/shadercache/prepared.json: the bar, the cards, a failure with TRY AGAIN, a second with PLAY ANYWAY.
static class ShaderGateDesktopChecks
{
    const string Tool="""
        import json,pathlib,sys,time
        root=pathlib.Path('.');cache=root/'dump'/'shadercache';cache.mkdir(parents=True,exist_ok=True);file=cache/'prepared.json'
        def put(**k):
            new=cache/'prepared.new';new.write_text(json.dumps(k).ljust(1024));new.replace(file)
        now=json.loads(file.read_text()) if file.exists() else {'state':'needed'}
        if '--state' in sys.argv:
            print('a warning first');print(json.dumps(now));sys.exit(0)
        with (root/'shader-runs.txt').open('a') as f:f.write(' '.join(sys.argv[1:])+'\n')
        if (root/'shader-fail').exists():
            put(state='failed',code='disk_full',why='No space left on device',tries=now.get('tries',0)+1);sys.exit(10)
        put(state='running',done=42,total=100,left_s=130,what='pipelines')
        while not (root/'shader-release').exists():time.sleep(.05)
        put(state='ready',done=100,total=100);sys.exit(0)
        """;

    public static void Run(MainWindow window,Project project,Action<bool,string> check,Action<string> capture)
    {
        void Is(bool good,string what)=>check(good,"shaders before Play: "+what);
        var surface=window.Surface;const BindingFlags Own=BindingFlags.Instance|BindingFlags.NonPublic;
        object? Field(object of,string name)=>of.GetType().GetField(name,Own)!.GetValue(of);
        object? Call(string method,params object?[] with)=>typeof(MainWindow).GetMethod(method,Own)!.Invoke(window,with);
        ShaderGate Gate()=>(ShaderGate)Call("Shaders")!;
        void Until(Func<bool> good,string what)
        {
            var end=DateTime.UtcNow.AddSeconds(20);
            while(!good()){Call("GateTick");Dispatcher.UIThread.RunJobs();if(DateTime.UtcNow>end)throw new TimeoutException("shaders before Play: "+what);Thread.Sleep(20);}
        }
        string tool=project.PathIn("tools","shader_aot.py"),file=project.PathIn("dump","shadercache","prepared.json"),runs=project.PathIn("shader-runs.txt"),
               release=project.PathIn("shader-release"),fail=project.PathIn("shader-fail");
        string? toolBefore=File.Exists(tool)?File.ReadAllText(tool):null,auto=Environment.GetEnvironmentVariable("OPENSMASH_SHADERS_AUTO");
        string view=surface.CurrentView,mode=surface.LaunchMode;double? clock=surface.FrozenTime;var asked=new List<string>();Action<string> note=asked.Add;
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
            foreach(string card in new[]{"play:vanilla","play:mods","play:hostjoin"})surface.Activate(card);
            Is(asked.Count==0,"no card starts the game meanwhile");
            File.WriteAllText(release,"");
            Until(()=>Gate().Open,"done: Play opens");
            Is(!(bool)Field(surface,"_shaderUi")!&&File.ReadAllLines(runs).Length==1,"the bar goes, and nothing is prepared twice");
            surface.Activate("play:mods");Is(asked.SequenceEqual(["play"]),"the card starts the game");asked.Clear();

            // a new driver: needed again, and the disk is full
            File.Delete(file);File.WriteAllText(fail,"");
            Call("AskShaders");Until(()=>Gate().Now==ShaderGate.Phase.Failed,"a failure is seen");
            surface.CancelChangePrompt();if(surface.HasPrompt)surface.Activate("modal:no");
            surface.Activate("play:vanilla");Is(!Gate().Open&&asked.SequenceEqual(["shaders:why"]),"a card says why instead");asked.Clear();
            capture("launcher-play-shaders-failed");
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
        }
        finally
        {
            surface.ActionRequested-=note;surface.ShaderGate=()=>null;surface.ShowShaderProgress();
            (Field(window,"_gateTimer") as DispatcherTimer)?.Stop();
            foreach(string f in new[]{file,runs,release,fail})if(File.Exists(f))File.Delete(f);
            if(toolBefore!=null)File.WriteAllText(tool,toolBefore);else File.Delete(tool);
            Environment.SetEnvironmentVariable("OPENSMASH_SHADERS_AUTO",auto);
            surface.SetLaunchMode(mode);surface.FrozenTime=10;surface.Navigate(view);surface.FrozenTime=clock;
        }
    }
}
