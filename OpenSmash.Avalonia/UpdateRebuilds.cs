using System.Diagnostics;
using OpenSmash.Core;
namespace OpenSmash;
public sealed partial class MainWindow
{
    async Task RunUpdateStep(Command command,string log,CancellationToken stop=default)
    {
        var lines=new List<string>();int exit=await ProcessRunner.Run(command,line=>{if(lines.Count==20)lines.RemoveAt(0);lines.Add(line);},stop,logPath:RequireProject().PathIn("build","logs",log),environment:await WithReleaseTag(RequireProject(),Commands.GuiEnvironment(RequireProject())));
        if(exit!=0)throw new InvalidOperationException("Update step stopped (exit "+exit+").\n"+string.Join("\n",lines));
    }
    /// <summary>(Windows) with the release's tag when p's sources are a release's: tools/install_opensmash.ps1 then builds the
    /// game as a library of its own and takes the release's prebuilt runtime, as OpenSmash.exe's installs have it. Without it
    /// an update here would rebuild such an install the other way.</summary>
    async Task<IReadOnlyDictionary<string,string>> WithReleaseTag(Project p,IReadOnlyDictionary<string,string> environment)
    {
        if(p.Platform!=DesktopPlatform.Windows||!_backgroundActions)return environment;
        try
        {
            if(await Updater.InstalledReleaseAsync(p.Root) is not {} release)return environment;
            Updater.WriteLobby(release,p.Root);
            return new Dictionary<string,string>(environment){["OPENSMASH_RELEASE_TAG"]=release.Tag};
        }
        catch(Exception error){Updater.Log(p.Root,"the release's tag is not known: "+error.Message);return environment;}
    }
    bool CanBuildSharedLauncher()=>File.Exists(RequireProject().PathIn("OpenSmash.Avalonia","OpenSmash.csproj"))&&File.Exists(RequireProject().PathIn("tools","build_avalonia.py"));
    async Task<bool> DotnetSdkAvailable()
    {
        try{var lines=new List<string>();return await ProcessRunner.Run(new Command("dotnet",["--list-sdks"],RequireProject().Root),lines.Add,CancellationToken.None)==0&&lines.Any(l=>l.Length>0&&char.IsDigit(l[0]));}
        catch(System.ComponentModel.Win32Exception){return false;}
    }
    async Task RebuildUpdatedGame()
    {
        var p=RequireProject();string marker=UpdateState.GameMarker(p);if(!File.Exists(marker))return;
        Surface.SetOperationLabel("Rebuilding the game");
        Command command=p.Platform==DesktopPlatform.Windows
            ?new("powershell.exe",["-NoProfile","-ExecutionPolicy","Bypass","-File",p.Installer,"-BuildAfterUpdate"],p.Root)
            :new("/bin/bash",new[]{p.PathIn("tools",p.Platform==DesktopPlatform.MacOS?"mac":"linux","install.sh"),"--yes","--no-update"}.Concat(p.Platform==DesktopPlatform.MacOS?new[]{"--no-wizard"}:Array.Empty<string>()).ToArray(),p.Root);
        try{await RunUpdateStep(command,"update_game_build.log",BuildStoppable());}finally{BuildStoppableDone();}
        File.Delete(marker);
    }
    async Task<bool> FinishPendingGameUpdate()
    {
        if(!File.Exists(UpdateState.GameMarker(RequireProject())))return true;
        Surface.OperationRunning=true;
        try{await InTheOpen(async()=>{await EnsureToolsPython();await RebuildUpdatedGame();});return true;}
        finally{Surface.OperationRunning=false;Surface.InvalidateVisual();}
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
