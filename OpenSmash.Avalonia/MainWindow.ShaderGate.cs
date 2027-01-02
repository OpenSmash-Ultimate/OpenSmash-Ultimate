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
    bool _gateBusy,_gateBuild,_gateLooks;   // (_gateBuild: something was built, or the mods changed, since it was asked. _gateLooks: what runs changes no mod)
    bool _gateAnew;           // (another renderer was chosen: asked again as soon as nothing runs)
    string? _drawnBy;         // (the renderer the last answer was for)
    bool _hoursSaid;          // (the game's own menu chose Direct3D 11: said once its preparation has begun)
    bool _shaderInterruptedForBuild, _shaderCancelledForRenderer;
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
        if(_openingHolds){if(Surface.OperationRunning)_gateBuild=true;return;}   // (the launcher just opened: an update comes first, ExternalChanges.cs)
        bool busy=Surface.OperationRunning||Surface.ModsRunning||Surface.GameRunning,over=_gateBusy&&!busy;
        if(!(_gateLooks&&Surface.OperationRunning&&!Surface.ModsRunning&&!Surface.GameRunning))_gateBusy=busy;   // (one that only looks at the mods ends nothing to ask about)
        if(Surface.OperationRunning&&!_gateLooks||Surface.ModsRunning)_gateBuild=true;
        if(_sayUpdated is { } updated)
        {
            if(Surface.GameRunning||gate.Anyway)_sayUpdated=null;   // (the player plays: it is known by then)
            else if(gate.Now==ShaderGate.Phase.Ready&&!busy&&!_gateBuild&&!_gateAnew&&_gateAsk is not {IsCompleted:false}&&!Surface.HasPrompt){_sayUpdated=null;updated();}
        }
        if(_gateAnew&&!busy&&_shaderCancel==null&&_gateAsk is not {IsCompleted:false}){_gateAnew=_gateBuild=false;gate.Built();_=AskShaders();return;}
        if(_hoursSaid&&gate.Now==ShaderGate.Phase.Preparing&&!busy&&IsVisible&&!Surface.HasPrompt){_hoursSaid=false;SayHours();}
        if(_gateBuild&&!busy&&_gateAsk is not {IsCompleted:false}){_gateBuild=false;gate.Built();_=AskShaders();return;}   // (an answer still on its way is from before the change)
        if(over&&gate.Now==ShaderGate.Phase.Ready){_=AskShaders();return;}   // (an update or a build may have brought new ones, a game may have changed the renderer)
        if(_gateLater>0){if(!_gateBuild&&--_gateLater==0)_=AskShaders();return;}   // (while something is built: after it, above)
        if(_gateAsk is {IsCompleted:false})return;
        if(gate.Now==ShaderGate.Phase.Asking){_=AskShaders();return;}
        if(gate.Now!=ShaderGate.Phase.Preparing){if(gate.Now==ShaderGate.Phase.Ready&&!busy){StoreTheRest();FreeTheCopy();}return;}
        var next=gate.Look(_shaderCancel!=null,DateTime.UtcNow);
        if(next==ShaderGate.Next.Nothing){ShadersShown();ShaderFailureSaid(_project!,gate);}else GateDo(next);
    }

    Task AskShaders()
    {
        if(_closed||Shaders() is not { } gate||_shaderCancel!=null)return Task.CompletedTask;
        if(_gateAsk is {IsCompleted:false})return _gateAsk;
        return _gateAsk=Ask();
        async Task Ask()
        {
            _gateLater=0;string draws=RendererSet();
            var state=await ShaderAnswer(_project!);
            if(_closed||gate!=_gate||_shaderCancel!=null||_gateAnew)return;   // (_gateAnew: the answer is for the renderer of before)
            GateDo(gate.Answered(state,DateTime.UtcNow));
            if(gate.Now==ShaderGate.Phase.Ready&&_activeShaderJobId!=null){EndTrackedJob(_activeShaderJobId,ProgressStatus.Done);_activeShaderJobId=null;Surface.ActiveShaderProgressId=null;}
            else if(gate.Now==ShaderGate.Phase.Failed&&_activeShaderJobId!=null){EndTrackedJob(_activeShaderJobId,ProgressStatus.Failed,FormatShaderError(gate));_activeShaderJobId=null;Surface.ActiveShaderProgressId=null;}
            _hoursSaid=draws=="direct3d11"&&_drawnBy is { } before&&before!=draws&&gate.Now==ShaderGate.Phase.Preparing&&!ShaderGate.Off;_drawnBy=draws;
        }
    }

    /// <summary>the renderer in display.ini, which the game's own menu writes too</summary>
    string RendererSet()
    {
        string display=_project!.ConfigFile("display.ini");string? Of(string key)=>IniFile.Value(display,null,key,last:true);
        return OpenSmash.Launcher.SettingDefaults.RendererShown(Of("renderer")??"",Of("renderer_menu"));
    }

    /// <summary>another renderer was chosen in the settings: what is being prepared may be for the one before, for hours, with Play shut.
    /// Ended, and asked what this one needs: nothing, and Play is open again. What was made is kept</summary>
    void ShadersOfAnotherRenderer()
    {
        if(Shaders()==null||RendererSet()==_drawnBy)return;
        _drawnBy=RendererSet();_hoursSaid=false;_gateAnew=true;_shaderCancelledForRenderer=true;_shaderCancel?.Cancel();
    }

    /// <summary>chosen in the game's own menu, where nothing asks: said here, with the way back</summary>
    void SayHours()=>Surface.Confirm("The renderer was changed",OpenSmash.Launcher.UiLocale.Format(Visuals.ClassicSurface.RendererTakesHours,Visuals.ClassicSurface.OwnShadersOf),
        ()=>Surface.ChangeSetting("renderer","auto"),"Back to Auto","OK");

    bool _olderShaderTool;   // (said once in the log)
    async Task<ShaderState?> ShaderAnswer(Project p)
    {
        if(!ShaderGate.ToolAnswers(p.Root))
        {
            if(!_olderShaderTool)Updater.Log(p.Root,"tools/shader_aot.py is an older OpenSmash's: the shaders are not asked about, Play is open");
            _olderShaderTool=true;return ShaderGate.OlderTool;
        }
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
            case ShaderGate.Next.Start when Surface.IsInstalling||Surface.OperationRunning||Surface.ModsRunning||Surface.GameRunning:_gateLater=5;break;   // (a build holds the program: after it)
            case ShaderGate.Next.Start:_=CompileShaders("high");break;   // (the player waits for it)
            case ShaderGate.Next.Later:_gateLater=_gate?.LaterSeconds??5;break;
            case ShaderGate.Next.Stop:ShaderRunHangs();break;
        }
        ShadersShown();
    }
    /// <summary>how far they are, at the bottom and on the setup's page: with the last one done, or stopped, the setup says so, in the taskbar too</summary>
    void ShadersShown(){bool stopped=Surface.ShadersStopped;Surface.ShowShaderProgress();if((Surface.SetupShaders()||Surface.ShadersStopped&&!stopped)&&!_closed)AskForAttention();}

    static string FormatShaderError(ShaderGate gate)
    {
        string cause=OpenSmash.Launcher.UiLocale.Text(gate.Cause);
        return gate.Why==""?cause:cause+"\n"+gate.Why;
    }

    async Task CompileShaders(string priority)
    {
        if(_shaderCancel!=null||_closed||SaidBusy())return;
        if(_project?.IsBuilt!=true){Surface.Alert("Build the game first","Finish installing the game before compiling shaders.");return;}
        var p=RequireProject();var gate=Shaders()??new ShaderGate(p.Root);using var cancel=new CancellationTokenSource();_shaderCancel=cancel;int? exit=null;
        _shaderCancelledByUser=_shaderInterruptedForBuild=_shaderCancelledForRenderer=false;
        string logPath=p.PathIn("build","logs","shader_window.log");
        int jobId=BeginTrackedJob("shaders","Preparing shaders",logPath,StopShadersFromProgress,"Preparing shaders",resumeId:_activeShaderJobId);
        _activeShaderJobId=jobId;Surface.ActiveShaderProgressId=jobId;
        bool jobHandled=false;
        try
        {
            await EndStoring();
            try{exit=await ProcessRunner.Run(new Command(p.Python,[p.PathIn("tools","shader_aot.py"),"--priority",priority],p.Root),line=>ProgressLine(jobId,line),cancel.Token,logPath:logPath);}
            catch(OperationCanceledException){exit=ShaderGate.Stopped;}
            catch(Exception error){ProgressLine(jobId,"ERROR: "+error.Message);exit=null;}   // (whatever kept it from running: said as a failure, never a Play that waits)
            if(_shaderCancel!=cancel)return;   // (it hung and was given up: ShaderRunHangs)
            _shaderCancel=null;bool byUs=cancel.IsCancellationRequested;
            if(byUs)exit=ShaderGate.Stopped;   // (this launcher stopped it: no failure)
            if(_closed||gate!=_gate)return;
            var next=gate.Ended(exit,byUs);
            if(_shaderInterruptedForBuild)
            {
                EndTrackedJob(jobId,ProgressStatus.Stopped,"Paused for build",recordUnseen:false);
                _activeShaderJobId=null;Surface.ActiveShaderProgressId=null;jobHandled=true;
            }
            else if(_shaderCancelledByUser||_shaderCancelledForRenderer)
            {
                EndTrackedJob(jobId,ProgressStatus.Stopped,"Stopped",recordUnseen:false);
                _activeShaderJobId=null;Surface.ActiveShaderProgressId=null;jobHandled=true;
            }
            else if(next==ShaderGate.Next.Later&&gate.Now==ShaderGate.Phase.Preparing)
            {
                ProgressRestart(jobId,"exit "+(exit?.ToString()??"stopped"));
                jobHandled=true;
            }
            else if(gate.Now==ShaderGate.Phase.Failed)
            {
                EndTrackedJob(jobId,ProgressStatus.Failed,FormatShaderError(gate));
                _activeShaderJobId=null;Surface.ActiveShaderProgressId=null;jobHandled=true;
            }
            else if(gate.Now==ShaderGate.Phase.Ready)
            {
                EndTrackedJob(jobId,ProgressStatus.Done);
                _activeShaderJobId=null;Surface.ActiveShaderProgressId=null;jobHandled=true;
            }
            GateDo(next);ShaderFailureSaid(p,gate);
        }
        finally
        {
            if(_shaderCancel==cancel)_shaderCancel=null;
            if(!jobHandled)
            {
                EndTrackedJob(jobId,cancel.IsCancellationRequested?ProgressStatus.Stopped:ProgressStatus.Failed,"",recordUnseen:false);
                if(_activeShaderJobId==jobId){_activeShaderJobId=null;Surface.ActiveShaderProgressId=null;}
            }
        }
    }

    /// <summary>before the game is built: the preparation runs build\ssbu.exe, with no window that could be asked to close, and an update
    /// that began beside it stopped at that ("The game is still open"). No failure: it goes on after the build</summary>
    async Task EndShaders()
    {
        if(_shaderCancel is not { } run||_project is not { } p)return;
        Updater.Log(p.Root,"the preparation of the shaders ended for a build (it goes on after it)");
        _shaderInterruptedForBuild=true;
        await run.CancelAsync();
        for(int i=0;i<200&&_shaderCancel==run;i++)await Task.Delay(50);   // (until its processes are gone; one that hangs in the driver may never be)
    }
    /// <summary>the other way round: no preparation begins beside a build (GateDo waits for its end; by hand it is said)</summary>
    bool SaidBusy()
    {
        if(!Surface.IsInstalling&&!Surface.OperationRunning&&!Surface.ModsRunning)return false;
        Surface.Alert("Not done yet","Wait until this is done, then try again.");return true;
    }
    /// <summary>a plugin tool's command that may link the game</summary>
    static bool BuildsGame(string script,string command)=>script=="os_mods.py"&&command is "build" or "refresh";

    void ShaderFailureSaid(Project p,ShaderGate gate)
    {
        if(gate.Now!=ShaderGate.Phase.Failed)return;
        Updater.Log(p.Root,"the preparation of the shaders failed: "+gate.Code+(gate.Why==""?"":", "+gate.Why));
        if(!gate.Open&&IsVisible&&!Surface.HasPrompt)ShowShaderFailure();
    }

    /// <summary>its run made no progress for a long time (ShaderGate.Look): ended, and said as a failure. Not waited for: one
    /// that hangs inside the driver may not even go when it is ended</summary>
    void ShaderRunHangs()
    {
        var cancel=_shaderCancel;_shaderCancel=null;
        try{cancel?.Cancel();}catch(ObjectDisposedException){}
        if(_project is not { } p||_gate is not { } gate)return;
        var next=gate.Ended(ShaderGate.Hung);
        if(_activeShaderJobId is int jobId)
        {
            EndTrackedJob(jobId,ProgressStatus.Failed,FormatShaderError(gate));
            _activeShaderJobId=null;Surface.ActiveShaderProgressId=null;
        }
        GateDo(next);ShaderFailureSaid(p,gate);
    }

    void RetryShaders(){if(Shaders() is { } gate)GateDo(gate.Retry());}

    void ShowShaderFailure()
    {
        if(Shaders() is not {Now:ShaderGate.Phase.Failed} gate)return;
        Surface.ShowShaderFailure(gate,RetryShaders,()=>
        {
            if(gate.PlayAnyway())Updater.Log(_gateRoot,"PLAY ANYWAY chosen, shaders not all prepared: "+gate.Code);
            ShadersShown();
        });
    }

    // Settings > Storage > Rebuild shaders: this install's compiled shaders deleted (ShaderCache.cs, shared with the Windows
    // launcher), then all prepared again, with Play shut until they are done.
    void AskRebuildShaders()
    {
        if(_shaderCancel!=null){Surface.Alert("Rebuild shaders","The shaders are still being prepared. Try again when they are done.");return;}
        if(Surface.GameRunning||Surface.RoomGameRunning){Surface.Alert("Close the game","Close the game before rebuilding the shaders.");return;}
        if(Surface.OperationRunning||Surface.IsInstalling||_project?.IsBuilt!=true)return;
        Surface.Confirm("Rebuild the shaders?","The shaders are deleted and prepared again. Play opens when they are done.",()=>_=RebuildShaders(),"Rebuild");
    }
    async Task RebuildShaders()
    {
        if(_shaderCancel!=null||Surface.GameRunning||_closed||SaidBusy())return;
        await EndStoring();
        var failed=await Task.Run(()=>OpenSmash.Launcher.ShaderCache.Clear(RequireProject().Root));
        if(_closed)return;
        if(Shaders() is { } gate){gate.Built();_=AskShaders();}else if(failed.Count==0)await CompileShaders("medium");
        if(failed.Count>0)Surface.Alert("Some shaders could not be deleted",OpenSmash.Launcher.UiLocale.Text("Close the game, then try again.")+"\n\n"+string.Join("\n",failed.Take(8)));
    }

    /// <summary>asked once more before a start (a new driver, card or renderer since the last answer): false, and Play is shut again</summary>
    async Task<bool> ShadersLetPlay()
    {
        if(!_backgroundActions||Shaders() is not { } gate||OpenSmash.Core.ShaderGate.Off)return true;
        bool changed=_gateBuild||_gateAnew;   // (mods or the renderer changed just before)
        if(changed){if(_gateAsk is {IsCompleted:false} old)await old;_gateBuild=false;if(_shaderCancel==null)_gateAnew=false;gate.Built();}
        if(gate.Anyway)return true;
        if(!gate.Open&&gate.Now!=OpenSmash.Core.ShaderGate.Phase.Asking&&!(changed&&gate.Now==OpenSmash.Core.ShaderGate.Phase.Failed))return false;   // (Asking: the first answer is waited for, below; --play comes here before it)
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
