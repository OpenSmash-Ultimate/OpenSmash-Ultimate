using OpenSmash.Core;
namespace OpenSmash;
public sealed partial class MainWindow
{
    const string BugReportUrl="https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate/issues/new?template=bug_report.yml";
    internal static string BugReport(string version)=>BugReportUrl+(version.Length>0?"&version="+Uri.EscapeDataString(version):"");
    // Settings > Update > Report a problem: the folder with the game's log (on Windows with play.log selected) and the
    // project's bug form in the browser, the version filled in. As the Windows launcher's.
    void ReportProblem()
    {
        var p=RequireProject();string folder=p.PathIn("build"),log=Path.Combine(folder,"play.log");
        try
        {
            if(p.Platform==DesktopPlatform.Windows&&File.Exists(log))System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe"){Arguments="/select,\""+log+"\""})?.Dispose();
            else if(Directory.Exists(folder))Commands.OpenPath(folder);
        }
        catch(Exception error) when(error is System.ComponentModel.Win32Exception or InvalidOperationException){}   // (the form is the part that counts)
        Commands.OpenPath(BugReport(VersionInfo.Launcher));
    }

    // Settings > Update > BUILD GAME + LAUNCHER (main's update:build). The game is built in place
    // (Windows: tools/rebuild-all.ps1 -GameOnly; elsewhere tools/build_game.py), then the launcher is rebuilt and
    // restarted by the same helper an update uses, when the .NET SDK is installed.
    /// <summary>the same for an update that would begin by itself: nothing is said. The preparation of the shaders is no game, the update ends it</summary>
    async Task<bool> GameBeside(Project p)=>_shaderCancel==null&&await Task.Run(()=>CompleteSave.GameRunning(p.Root));
    /// <summary>a game that another launcher or the script started, or that was open before this launcher, has the files: said, true</summary>
    async Task<bool> GameElsewhere()
    {
        string root=RequireProject().Root;bool ours=_shaderCancel!=null;
        await EndShaders();   // (it runs the game's own program, and would be taken for a game that is open)
        bool open=await Task.Run(()=>CompleteSave.GameRunning(root));
        for(int i=0;open&&ours&&i<50;i++){await Task.Delay(100);open=await Task.Run(()=>CompleteSave.GameRunning(root));}   // (just ended, it may take a moment to leave)
        if(!open)return false;
        if(!_closed)Surface.Alert("Close the game","Close the game, then try again.");
        return true;
    }

    // Settings > Storage > Move to another drive. It takes minutes, in which nothing may read or build those files: the page and the bar
    // at the bottom say so, Play waits, and the launcher stays open.
    async Task MoveStorage(string target)
    {
        if(Surface.GameRunning||Surface.RoomGameRunning){Surface.Alert("Close the game","Close the game, then try again.");return;}
        if(_updateBusy||Surface.OperationRunning||Surface.IsInstalling||_shaderCancel!=null){Surface.Alert("Not done yet","Wait until this is done, then try again.");return;}
        if(await GameElsewhere()||_updateBusy||Surface.OperationRunning||_shaderCancel!=null||_closed)return;
        Surface.SetOperationLabel("Moving game files");Surface.OperationRunning=true;Surface.MovingStorage(target);string where="",failure="";
        var p=RequireProject();string moveLog=p.PathIn("build","logs","storage_move.log");
        int trackedId=BeginTrackedJob("storage","Moving game files",moveLog,step:"Moving game files");
        using(WorksAlone())   // (WindowsChrome.cs)
        try{where=await Python("data_location.py",["--move",target],line=>ProgressLine(trackedId,line),logPath:moveLog);}
        catch(Exception error){failure=error.Message;try{where=await Python("data_location.py");}catch(Exception){where="";}}   // (the page says where they are now; read again when it says nothing)
        finally{EndTrackedJob(trackedId,failure.Length==0?ProgressStatus.Done:ProgressStatus.Failed,failure);Surface.OperationRunning=false;Surface.SetStorageResult(where);}
        if(failure.Length>0&&!_closed)Surface.Alert("Move stopped",failure);
    }

    // (asked first: it keeps the PC busy for long, and nothing here stops it)
    void AskRebuildAll()
    {
        if(Surface.GameRunning||Surface.RoomGameRunning){Surface.Alert("Close the game","Close the game before building again.");return;}
        if(_updateBusy||Surface.OperationRunning||Surface.IsInstalling)return;
        Surface.Confirm("Rebuild OpenSmash?","This takes about 10 minutes on a PC with 6 cores, longer on a slower one. You can't play until it's done.",()=>_=RebuildAll(),"Rebuild");
    }
    async Task RebuildAll()
    {
        if(Surface.GameRunning||Surface.RoomGameRunning){Surface.Alert("Close the game","Close the game before building again.");return;}
        if(_updateBusy||Surface.OperationRunning||Surface.IsInstalling)return;
        if(await GameElsewhere()||_updateBusy||Surface.OperationRunning||_closed)return;
        var p=RequireProject();
        string script=p.PathIn("tools",p.Platform==DesktopPlatform.Windows?"rebuild-all.ps1":"build_game.py");
        if(!File.Exists(script)){Surface.Alert("Something went wrong",OpenSmash.Launcher.UiLocale.Format("This file is missing: {0}",script));return;}
        BeginUpdateWork();Surface.SetWorkStep("Building the game");Surface.OperationRunning=true;Surface.InvalidateVisual();
        string failure="";bool launcher=false;var vulkan=new VulkanPart();
        int buildJobId=BeginTrackedJob("build","Building the game",p.PathIn("build","logs","rebuild_all.log"),step:"Building the game");
        _activeUpdateJobId=buildJobId;
        using(WorksAlone())   // (WindowsChrome.cs)
        try
        {
            await EnsureToolsPython();
            Command command=p.Platform==DesktopPlatform.Windows
                ?new("powershell.exe",["-NoLogo","-NoProfile","-ExecutionPolicy","Bypass","-File",script,"-GameOnly"],p.Root)
                :new(p.Python,["-u",script],p.Root);
            await RunUpdateStep(command,"rebuild_all.log",said:line=>vulkan.Line(p,line));
            launcher=CanBuildSharedLauncher()&&await DotnetSdkAvailable();
        }
        catch(Exception error){failure=error.Message;}
        finally{if(_activeUpdateJobId==buildJobId)_activeUpdateJobId=null;EndTrackedJob(buildJobId,failure.Length==0?ProgressStatus.Done:ProgressStatus.Failed,failure);_updateBusy=false;Surface.OperationRunning=false;Surface.InvalidateVisual();}
        if(_closed)return;
        if(failure.Length>0){Surface.Alert("Build did not finish",StepSays(failure)+"\n\nThe log is build/logs/rebuild_all.log.");return;}
        if(launcher){try{ScheduleLauncherBuildAndRestart();}catch(Exception error){Surface.Alert("The launcher was not updated",error.Message);}return;}
        Surface.SetProject(p);
        Surface.Alert("Game built","The game was rebuilt. The launcher stays as it is: a rebuild is for the game only.");
        Surface.SayNoVulkan(vulkan);
    }
}
