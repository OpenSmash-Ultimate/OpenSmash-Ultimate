// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Threading;
using OpenSmash.Core;
namespace OpenSmash;

// Play stays shut until every shader is prepared, as in the Windows launcher (OpenSmash.Launcher/LauncherForm.ShaderGate.cs; the
// rule and its states: OpenSmash.Core/ShaderGate.cs; tools/shader_aot.py --state answers, tools/shader_aot.py prepares). Asked when
// a project is opened, after an install, an update or a build, after the game, and once more before each start.
// OPENSMASH_SHADERS_AUTO=0 (tests, developers): nothing is prepared unasked, and Play is open.
public sealed partial class MainWindow
{
    CancellationTokenSource? _shaderCancel;
    ShaderGate? _gate;
    string _gateRoot="";
    Task? _gateAsk;
    int _gateLater;           // (seconds until it is asked again; 0: not waited for)
    bool _gateBusy;
    DispatcherTimer? _gateTimer;
    static bool ShadersByHand=>Environment.GetEnvironmentVariable("OPENSMASH_SHADERS_AUTO")=="0";

    /// <summary>the gate of the open project, or null where there is none: no built game, or prepared by hand</summary>
    ShaderGate? Shaders()
    {
        if(_project?.IsBuilt!=true||ShadersByHand)return null;
        if(_gate==null||_gateRoot!=_project.Root){_shaderCancel?.Cancel();_gate=new ShaderGate(_project.Root);_gateRoot=_project.Root;_gateLater=0;}
        return _gate;
    }

    /// <summary>from the window's opening on: once a second, nothing to do while Play is open</summary>
    void WatchShaders()
    {
        if(_gateTimer!=null)return;
        Surface.ShaderGate=Shaders;
        _gateTimer=new DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};
        _gateTimer.Tick+=(_,_)=>GateTick();_gateTimer.Start();
    }

    void GateTick()
    {
        if(_closed){_gateTimer?.Stop();return;}
        if(Shaders() is not { } gate||Surface.IsInstalling)return;
        bool busy=Surface.OperationRunning||Surface.ModsRunning||Surface.GameRunning,over=_gateBusy&&!busy;_gateBusy=busy;
        if(over&&gate.Now==ShaderGate.Phase.Ready){_=AskShaders();return;}   // (an update or a build may have brought new ones, a game may have changed the renderer)
        if(_gateLater>0){if(--_gateLater==0)_=AskShaders();return;}
        if(_gateAsk is {IsCompleted:false})return;
        if(gate.Now==ShaderGate.Phase.Asking){_=AskShaders();return;}
        if(gate.Now!=ShaderGate.Phase.Preparing)return;
        var next=gate.Look(_shaderCancel!=null,DateTime.UtcNow);
        if(next==ShaderGate.Next.Nothing)Surface.ShowShaderProgress();else GateDo(next);
    }

    Task AskShaders()
    {
        if(_closed||Shaders() is not { } gate||_shaderCancel!=null)return Task.CompletedTask;
        if(_gateAsk is {IsCompleted:false})return _gateAsk;
        return _gateAsk=Ask();
        async Task Ask()
        {
            _gateLater=0;
            var state=await ShaderAnswer(_project!);
            if(!_closed&&gate==_gate&&_shaderCancel==null)GateDo(gate.Answered(state,DateTime.UtcNow));
        }
    }

    static async Task<ShaderState?> ShaderAnswer(Project p)
    {
        try
        {
            using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(60));var lines=new List<string>();
            await Task.Run(()=>ProcessRunner.Run(new Command(p.Python,[p.PathIn("tools","shader_aot.py"),"--state"],p.Root),line=>{lock(lines)lines.Add(line);},limit.Token));
            lock(lines)return ShaderState.FromOutput(string.Join("\n",lines));
        }
        catch(Exception e)when(e is OperationCanceledException or InvalidOperationException or IOException or System.ComponentModel.Win32Exception){return null;}
    }

    void GateDo(ShaderGate.Next next)
    {
        switch(next)
        {
            case ShaderGate.Next.Ask:_=AskShaders();break;
            case ShaderGate.Next.Start when Surface.IsInstalling||Surface.OperationRunning||Surface.ModsRunning||Surface.GameRunning:_gateLater=ShaderGate.LaterSeconds;break;   // (a build holds the program: after it)
            case ShaderGate.Next.Start:_=CompileShaders("high");break;   // (the player waits for it)
            case ShaderGate.Next.Later:_gateLater=ShaderGate.LaterSeconds;break;
        }
        Surface.ShowShaderProgress();
    }

    async Task CompileShaders(string priority)
    {
        if(_shaderCancel!=null||_closed)return;
        if(_project?.IsBuilt!=true){Surface.Alert("BUILD THE GAME FIRST","Finish installing the game before compiling shaders.");return;}
        var p=RequireProject();var gate=Shaders()??new ShaderGate(p.Root);using var cancel=new CancellationTokenSource();_shaderCancel=cancel;int? exit;
        try{exit=await ProcessRunner.Run(new Command(p.Python,[p.PathIn("tools","shader_aot.py"),"--priority",priority],p.Root),_=>{},cancel.Token,logPath:p.PathIn("build","logs","shader_window.log"));}
        catch(OperationCanceledException){exit=ShaderGate.Stopped;}
        catch(Exception e)when(e is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception){exit=null;}
        finally{_shaderCancel=null;}
        if(cancel.IsCancellationRequested)exit=ShaderGate.Stopped;   // (this launcher stopped it: no failure)
        if(_closed||gate!=_gate)return;
        GateDo(gate.Ended(exit));
        if(gate.Now!=ShaderGate.Phase.Failed)return;
        Updater.Log(p.Root,"the preparation of the shaders failed: "+gate.Code+(gate.Why==""?"":", "+gate.Why));
        if(!gate.Open&&IsVisible&&!Surface.HasPrompt)ShowShaderFailure();
    }

    void RetryShaders(){if(Shaders() is { } gate)GateDo(gate.Retry());}

    void ShowShaderFailure()
    {
        if(Shaders() is not {Now:ShaderGate.Phase.Failed} gate)return;
        Surface.ShowShaderFailure(gate,RetryShaders,()=>
        {
            if(gate.PlayAnyway())Updater.Log(_gateRoot,"PLAY ANYWAY chosen, shaders not all prepared: "+gate.Code);
            Surface.InvalidateVisual();
        });
    }

    /// <summary>asked once more before a start (a new driver, card or renderer since the last answer): false, and Play is shut again</summary>
    async Task<bool> ShadersLetPlay()
    {
        if(!_backgroundActions||Shaders() is not { } gate||OpenSmash.Core.ShaderGate.Off)return true;
        if(!gate.Open)return false;
        await AskShaders();
        return gate.Open;
    }

    /// <summary>the game's environment for this start, with PLAY ANYWAY told: without it the game waits before its own menu</summary>
    IReadOnlyDictionary<string,string>? WithShaderWord(IReadOnlyDictionary<string,string>? env)
    {
        if(_gate?.ForTheGame() is not { } told)return env;
        var all=env==null?new Dictionary<string,string>():new Dictionary<string,string>(env);
        all[ShaderGate.AnywayVariable]=told.Anyway;all[ShaderGate.WhyVariable]=told.Why;
        return all;
    }
}
