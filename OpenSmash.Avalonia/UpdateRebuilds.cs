using System.Diagnostics;
using OpenSmash.Core;
namespace OpenSmash;
/// <summary>a step of an update or a rebuild that ended with another exit code than 0, and why as far as its output says</summary>
sealed class UpdateStepStopped(int exit,string lastStep,IReadOnlyList<string> lines):InvalidOperationException("Update step stopped (exit "+exit+").\n"+string.Join("\n",lines))
{
    /// <summary>the error itself, where the output named one before the setup's closing words, which are the same for every stop (OpenSmash.Core/StepError.cs)</summary>
    public string Cause{get;init;}="";
    /// <summary>what a program gives that ends another one, as an antivirus does: the setup's own script says "ERROR: ..." and ends with 1</summary>
    public bool FromOutside=>exit==-1||OperatingSystem.IsWindows()&&(exit==Session||exit==1&&Cause.Length==0&&MainWindow.LastError(Message.Split('\n')).Length==0);
    /// <summary>(0.6.4: 26 % of a rebuild, exit 1 and not a word) the setup's script never ends with 1 in silence: Task Manager and taskkill
    /// give a program 1, and Windows this one as the player signs out or shuts down</summary>
    const int Session=0x40010004;
    /// <summary>true when Why is made here, as the output names no error</summary>
    public bool Silent=>FromOutside||Cause.Length==0&&MainWindow.LastError(Message.Split('\n')).Length==0;
    /// <summary>one line for the reports, whose code is made of the first line: the error, else the exit code and the step it was in
    /// (0.6.4-rc.5: two rebuilds ended with -1, and an old line of the output stood there as the error)</summary>
    public string Why=>!Silent?(Cause.Length>0?Cause:MainWindow.LastError(Message.Split('\n'))):(FromOutside?"ended from outside (exit "+exit+")":"exit "+exit)+", no error text; last step: "+(lastStep.Length>0?lastStep:"none");
    /// <summary>the last line it wrote: where in that step it was</summary>
    public string At=>(lines.LastOrDefault(l=>l.Trim().Length>0)??"").Trim();
}
public sealed partial class MainWindow
{
    async Task RunUpdateStep(Command command,string log,CancellationToken stop=default,Action<string>? said=null)
    {
        await EndShaders();await EndStoring();   // (MainWindow.ShaderGate.cs, MainWindow.UpdateBuild.cs)
        var p=RequireProject();string fullLog=p.PathIn("build","logs",log);
        bool ownsJob=_activeUpdateJobId==null;
        int jobId=ownsJob?BeginTrackedJob("build",log.Contains("launcher")?"Updating OpenSmash":"Building the game",fullLog,stop.CanBeCanceled?StopBuildFromProgress:null,"Building the game"):_activeUpdateJobId!.Value;
        if(!ownsJob)ProgressLogPath(jobId,fullLog);
        var lines=new List<string>();int exit;string step="";var far=new UpdateProgress();var cause=new StepError();
        // (Linux: the rebuild may ask about the container, ContainerPrompt.cs)
        bool asks=p.Platform==DesktopPlatform.Linux;
        void Line(string line)
        {
            ProgressLine(jobId,line);
            if(asks&&line.StartsWith("CONTAINER? ",StringComparison.Ordinal)){Avalonia.Threading.Dispatcher.UIThread.Post(()=>Surface.AskContainer(line));return;}
            said?.Invoke(line);_beta?.Line(line);cause.Line(line);if(System.Text.RegularExpressions.Regex.Match(line,@"^\[\d{1,2}/\d{1,2}\] (.{1,70})") is{Success:true} at)step=at.Groups[1].Value.Trim();if(far.Line(line))Shown(far.Label,far.Share);if(lines.Count==20)lines.RemoveAt(0);lines.Add(line);
        }
        // (at the window's bottom: the step, how far it is and for how long the update has gone on, ClassicSurface.WorkSays)
        void Shown(string label,float share)=>Avalonia.Threading.Dispatcher.UIThread.Post(()=>{if(Surface.OperationRunning&&!stop.IsCancellationRequested&&!_closingAnyway){Surface.SetWorkStep(label,share);ProgressStep(jobId,label,share);}});
        bool ended=false,stopped=false;string err="";
        try
        {
            var environment=await WithReleaseTag(p,Commands.GuiEnvironment(p));
            if(TakesItself(p))environment=new Dictionary<string,string>(environment){["OPENSMASH_LAUNCHER_REBUILDS"]="1"};   // (never on Windows, where GuiEnvironment says it: UpdateLauncher.cs)
            exit=await ProcessRunner.Run(command,Line,stop,logPath:fullLog,
                inputReady:asks?writer=>_installerInput=writer:null,environment:environment);
        }
        // (the launcher closes as soon as the build has ended, before ApplyUpdate gets to its own end)
        catch(OperationCanceledException) when(stop.IsCancellationRequested){stopped=true;if(_beta!=null)_beta.StoppedBy=StopSaid();UpdateOver(p,"stopped","rebuild");throw;}
        catch(Exception error){err=error.Message;throw;}
        finally
        {
            if(asks){_installerInput=null;Surface.ContainerOver();}
            if(ownsJob&&!ended){EndTrackedJob(jobId,stopped?ProgressStatus.Stopped:ProgressStatus.Failed,stopped?"Stopped":err,recordUnseen:!stopped);ended=true;}
        }
        if(asks&&exit==130&&_beta!=null)_beta.StoppedBy="the build ended with 130: the container was refused";
        if(asks&&exit==130){if(ownsJob&&!ended){EndTrackedJob(jobId,ProgressStatus.Stopped,"Cancelled",recordUnseen:false);ended=true;}throw new OperationCanceledException("Nothing was made. OpenSmash needs the container to be built on this system; the next rebuild asks again.");}
        if(exit!=0){var ex=new UpdateStepStopped(exit,step,lines){Cause=cause.Said};if(ownsJob&&!ended){EndTrackedJob(jobId,ProgressStatus.Failed,ex.Why);ended=true;}throw ex;}
        if(ownsJob&&!ended){EndTrackedJob(jobId,ProgressStatus.Done);ended=true;}
    }
    void UpdateOver(Project p,string wrong,string stage)=>BetaOver(p,wrong.Length==0,null,wrong,wrong.Length>0?stage:"",p.PathIn("build","logs","source_update.log"),p.PathIn("build","logs","update_game_build.log"));
    /// <summary>an update's error as the test data takes it: "stopped" by the player (a TaskCanceledException is a download that took too long)</summary>
    internal static string UpdateWrong(Exception? error)=>error switch
    {
        null=>"",OperationCanceledException and not TaskCanceledException=>"stopped",UpdateStepStopped step=>step.Why+"\nstopped at: "+step.At+"\n"+step.Message,_=>error.Message
    };
    /// <summary>(Windows) with the release's tag when p's sources are a release's (Updater.ForInstallerAsync):
    /// tools/install_opensmash.ps1 then builds the game as a library of its own and takes the release's prebuilt runtime. Without
    /// it an update here would rebuild such an install the other way.</summary>
    async Task<IReadOnlyDictionary<string,string>> WithReleaseTag(Project p,IReadOnlyDictionary<string,string> environment,bool firstBuild=false)
    {
        if(p.Platform!=DesktopPlatform.Windows||!_backgroundActions)return environment;
        try
        {
            var all=new Dictionary<string,string>(environment);
            foreach(var (name,value) in await Updater.ForInstallerAsync(p.Root,firstBuild))all[name]=value;
            return all;
        }
        catch(Exception error){Updater.Log(p.Root,"the release's tag is not known: "+error.Message);return environment;}
    }
    /// <summary>(Linux and macOS) the commit this launcher's folder is brought to first: Updater.OwnSourcesAsync. Null too for a player who
    /// switched the update off, and on the main channel. (Linux) also a final version's launcher, for a folder from before the build kit.</summary>
    async Task<string?> OwnSources(Project p,bool updates)=>
        _backgroundActions&&updates&&OldInstaller.GoesToCommit(p)&&UpdateChannel(p)!="main"?await Updater.OwnSourcesAsync(p.Root)??(OldInstaller.BeforeKit(p)?await Updater.NewestSourcesAsync(p.Root):null):null;
    bool CanBuildSharedLauncher()=>File.Exists(RequireProject().PathIn("OpenSmash.Avalonia","OpenSmash.csproj"))&&File.Exists(RequireProject().PathIn("tools","build_avalonia.py"));
    async Task<bool> DotnetSdkAvailable()
    {
        try{var lines=new List<string>();return await ProcessRunner.Run(new Command("dotnet",["--list-sdks"],RequireProject().Root),lines.Add,CancellationToken.None)==0&&lines.Any(l=>l.Length>0&&char.IsDigit(l[0]));}
        catch(System.ComponentModel.Win32Exception){return false;}
    }
    async Task RebuildUpdatedGame()
    {
        var p=RequireProject();string marker=UpdateState.GameMarker(p);if(!File.Exists(marker))return;
        Surface.SetWorkStep("Rebuilding the game");
        // (an error of the build's own: no opening begins it again by itself, UpdateState. Stopped by the player, or ended from outside: it goes on)
        try{await Build();}catch(UpdateStepStopped error) when(!error.FromOutside){if(!_updateHere)UpdateState.BuildFailed(p,await LocalSourceCommit());throw;}   // (without a connection, or with a GitHub that refuses, it may have lacked a download only: the next opening tries again, a few times)
        UpdateState.Built(p);
        async Task Build()
        {
            await GameClosed(p);
            if(p.Platform==DesktopPlatform.Windows&&!File.Exists(p.Installer)&&await LocalSourceCommit() is {Length:40} here)await OldInstaller.Refresh(p,()=>InstallerOf(here));
            await BuildAfterUpdate(p);   // (MainWindow.UpdateBuild.cs)
        }
    }
    /// <summary>before an update's build: a game that is open has the files it writes, and the build stopped at them after it had compiled everything
    /// (0.6.5). Asked until it is closed; with a no the update waits, as one that was stopped.</summary>
    async Task GameClosed(Project p)
    {
        await EndShaders();   // (it runs the game's own program)
        while(!_closed&&!_closeAfterBuild)
        {
            bool open=true;
            for(int i=0;open&&i<30;i++){open=await Task.Run(()=>CompleteSave.GameRunning(p.Root));if(open)await Task.Delay(100);}   // (just closed, it may take a moment to leave)
            if(!open)return;
            if(!await AskSource("Close the game","Close the game, then try again.","Try again","Cancel"))throw new OperationCanceledException("The game is open.");
        }
    }
    async Task<bool> FinishPendingGameUpdate()
    {
        if(!File.Exists(UpdateState.GameMarker(RequireProject())))return true;
        Surface.OperationRunning=true;
        try{await InTheOpen(async()=>{await EnsureToolsPython();await RebuildUpdatedGame();});return true;}
        finally{Surface.OperationRunning=false;Surface.InvalidateVisual();}
    }
    /// <summary>"Update the game" and "Update plugins". An update that was stopped while it built the game is finished as Play finishes
    /// it: os_mods.py's build knows nothing of the rest of an update, and left it pending. Then the plugins, if one still waits.</summary>
    async Task BuildGameOrPlugins()
    {
        if(File.Exists(UpdateState.GameMarker(RequireProject()))&&!Surface.OperationRunning&&!Surface.ModsRunning)
        {
            using(WorksAlone())
            try{await FinishPendingGameUpdate();}
            catch(Exception error){if(!_closed)Surface.Alert("Update did not finish",StepSays(error.Message,error));return;}
            if(_closed)return;
            await RefreshMods();
            if(_closed||Surface.PluginBuildReason.Length==0&&Surface.WaitingPlugins.Length==0)return;
        }
        await ModCommand("build");
    }
    bool TryResumePendingLauncherBuild()
    {
        var p=RequireProject();if(!File.Exists(UpdateState.LauncherMarker(p))||File.Exists(UpdateState.GameMarker(p))||!CanBuildSharedLauncher())return false;
        Surface.Confirm("Finish launcher update?","The launcher update did not finish last time. Rebuild and restart it now? The .NET SDK is required.",async()=>
        {try{if(!await DotnetSdkAvailable())throw new InvalidOperationException("Install the .NET SDK or download the new launcher release.");ScheduleLauncherBuildAndRestart();}catch(Exception error){Surface.Alert("The launcher was not updated",error.Message);}},"Rebuild","Later");
        return true;
    }
    void ScheduleLauncherBuildAndRestart()
    {
        var p=RequireProject();if(!CanBuildSharedLauncher())throw new InvalidOperationException("The shared launcher sources are missing. Download the current launcher release.");
        UpdateState.Mark(UpdateState.LauncherMarker(p),DateTime.UtcNow.ToString("O"));
        Command command=p.Platform==DesktopPlatform.Windows
            ?new("powershell.exe",["-NoProfile","-ExecutionPolicy","Bypass","-File",p.PathIn("tools","rebuild_launcher_after_update.ps1"),"-WaitForProcessId",Environment.ProcessId.ToString(),"-Repo",p.Root,"-LauncherPath",p.PathIn("OpenSmash.exe"),"-PendingMarker",UpdateState.LauncherMarker(p)],p.Root)
            :new(p.Python,[p.PathIn("tools","rebuild_avalonia_after_update.py"),"--pid",Environment.ProcessId.ToString(),"--root",p.Root],p.Root);
        var info=command.StartInfo();info.CreateNoWindow=true;
        using var process=Process.Start(info)??throw new InvalidOperationException("Could not start the launcher rebuild helper.");Close();
    }
}
