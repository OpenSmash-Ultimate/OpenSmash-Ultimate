using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenSmash.Core;
namespace OpenSmash;
public sealed partial class MainWindow
{
    bool _updateBusy;
    string _updateStatus="";
    const string UpdateApi="https://api.github.com/repos/OpenSmash-Ultimate/OpenSmash-Ultimate";
    async Task<JsonDocument> GitHub(string path)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,UpdateApi+path);
        request.Headers.UserAgent.ParseAdd("OpenSmash-Launcher/1.0");
        using var response=await Http.SendAsync(request);response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }
    async Task CheckUpdates(bool atBoot=false)
    {
        // (RECOMPLAUNCHER=1: RecompLauncher installs and switches OpenSmash's versions; GitHub is not asked)
        if(Updater.ByRecompLauncher()){if(!_closed)Surface.SetUpdateResult("recomplauncher",Updater.RecompLauncherLine);return;}
        if(_closed||_updateBusy)return;
        _updateBusy=true;_updateStatus="checking";Surface.SetUpdateResult("checking","");
        string local="",head="",message="";int behind=0;
        try
        {
            local=await LocalSourceCommit();
            if(!Regex.IsMatch(local,@"^[0-9a-fA-F]{40}$"))throw new InvalidOperationException("This copy does not name its source commit. Updates cannot be checked.");
            using var latest=await GitHub("/commits/"+await UpdateRef());head=latest.RootElement.GetProperty("sha").GetString()??"";
            if(local.Equals(head,StringComparison.OrdinalIgnoreCase)){_updateStatus="uptodate";message="OpenSmash is up to date.";}
            else
            {
                using var comparison=await GitHub("/compare/"+local+"..."+head);
                string status=comparison.RootElement.GetProperty("status").GetString()??"";
                behind=comparison.RootElement.TryGetProperty("ahead_by",out var count)?count.GetInt32():0;
                _updateStatus=status=="ahead"?"available":status is "identical" or "behind"?"uptodate":"error";
                message=status switch {"ahead"=>$"A newer version is on GitHub: {behind} new commit(s).","behind"=>"This copy is newer than GitHub's main branch.","identical"=>"OpenSmash is up to date.",_=>"This copy comes from a different branch. Update it with git."};
            }
        }
        catch(Exception error){_updateStatus="error";message=error.Message;}
        finally{_updateBusy=false;if(!_closed)Surface.SetUpdateResult(_updateStatus,message,local,head,behind);}
        if(atBoot&&!_closed&&_updateStatus=="available"&&Surface.UpdatePromptEnabled&&!Surface.HasPrompt&&!Surface.GameRunning&&!Surface.OperationRunning)
        {
            string choice=await Surface.ShowUpdatePrompt();
            if(choice=="update"&&!_closed)await ApplyUpdate();
        }
    }
    // Update channel (issue #329, as tools/install_opensmash.ps1): the newest versioned release by default; main commit
    // by commit is opt-in for testers (OPENSMASH_UPDATE_CHANNEL=main, or "main" in tools/update_channel.txt). No release yet: main.
    async Task<string> UpdateRef()
    {
        string channel=Environment.GetEnvironmentVariable("OPENSMASH_UPDATE_CHANNEL")??"",file=RequireProject().PathIn("tools","update_channel.txt");
        if(channel.Length==0&&File.Exists(file))channel=File.ReadAllText(file).Trim();
        if(channel.Equals("main",StringComparison.OrdinalIgnoreCase))return "main";
        string problem="its answer names no release";
        try{using var release=await GitHub("/releases/latest");string tag=release.RootElement.TryGetProperty("tag_name",out var name)?name.GetString()?.Trim()??"":"";if(tag.Length>0)return Uri.EscapeDataString(tag);}
        catch(HttpRequestException error) when(error.StatusCode==System.Net.HttpStatusCode.NotFound){return "main";}   // (no release yet)
        catch(Exception error) when(error is HttpRequestException or JsonException or TaskCanceledException){problem=error.Message;}
        // GitHub's API not answering (no network, its hourly limit) is not main, which a release copy must never be compared
        // with (Discord "Can't update", 2026-11-18): github.com's releases/latest page, whose redirect names the tag; else unknown.
        try
        {
            using var request=new HttpRequestMessage(HttpMethod.Head,"https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate/releases/latest");
            request.Headers.UserAgent.ParseAdd("OpenSmash-Launcher/1.0");
            using var response=await Http.SendAsync(request);
            string path=response.IsSuccessStatusCode?response.RequestMessage?.RequestUri?.AbsolutePath??"":"";
            int at=path.IndexOf("/releases/tag/",StringComparison.OrdinalIgnoreCase);
            if(at>=0&&path.Length>at+14)return Uri.EscapeDataString(Uri.UnescapeDataString(path[(at+14)..]).Trim('/'));
            if(path.TrimEnd('/').EndsWith("/releases",StringComparison.OrdinalIgnoreCase))return "main";   // (no release: the list)
        }
        catch(Exception error) when(error is HttpRequestException or TaskCanceledException){}
        throw new InvalidOperationException("Could not check for updates: GitHub did not say which release is the latest ("+problem+").");
    }
    async Task<string> LocalSourceCommit()
    {
        var p=RequireProject();string source=p.PathIn("tools","source_version.txt");
        string local=File.Exists(source)?File.ReadAllText(source).Split(' ')[0].Trim():"";
        if(Directory.Exists(p.PathIn(".git"))||File.Exists(p.PathIn(".git")))
        {var lines=new List<string>();if(await ProcessRunner.Run(new Command("git",["rev-parse","HEAD"],p.Root),lines.Add,CancellationToken.None)==0)local=lines.FirstOrDefault()??local;}
        return local;
    }
    /// <summary>this launcher's program file as it is on disk now (size and time): the update step may replace it</summary>
    static string LauncherStamp()
    {
        try{string? path=Environment.ProcessPath;if(path==null)return "";var f=new FileInfo(path);return f.Exists?f.Length+" "+f.LastWriteTimeUtc.Ticks:"";}
        catch(Exception error) when(error is IOException or UnauthorizedAccessException){return "";}
    }
    async Task ApplyUpdate()
    {
        if(_closed||_updateBusy||Updater.ByRecompLauncher()||Surface.OperationRunning||Surface.GameRunning)return;
        _updateBusy=true;Surface.SetOperationLabel("UPDATING OPENSMASH");Surface.OperationRunning=true;Surface.SetUpdateResult("updating","Updating OpenSmash...");
        string failure="";bool restart=false,launcherReplaced=false;
        Exception? failureError=null;string stage="sources";   // (v0.5.5: the report's error and the step it stopped in)
        var p=RequireProject();
        string launcherBefore=LauncherStamp();
        try
        {
            string before=await LocalSourceCommit(),fingerprint=UpdateState.LauncherFingerprint(p);
            if(!Regex.IsMatch(before,@"^[0-9a-fA-F]{40}$"))throw new InvalidOperationException("This copy does not identify its source version.");
            Command command=p.Platform==DesktopPlatform.Windows
                ?new("powershell.exe",["-NoProfile","-ExecutionPolicy","Bypass","-File",p.Installer,"-UpdateOnly"],p.Root)
                :new("/bin/bash",[p.PathIn("tools",p.Platform==DesktopPlatform.MacOS?"mac":"linux","install.sh"),"--update-only","--yes"],p.Root);
            await RunUpdateStep(command,"source_update.log");
            ProjectLayout.Normalize(p.Root);
            string after=await LocalSourceCommit();
            if(!before.Equals(after,StringComparison.OrdinalIgnoreCase))UpdateState.Mark(UpdateState.GameMarker(p),after);
            // (v0.5.0: off Windows the update step itself puts the new launcher in place - tools/launcher_fetch.py, built
            // with the SDK or the newest release's - so it is not built a second time; it is used from the next start)
            if(p.Platform==DesktopPlatform.Windows&&fingerprint!=UpdateState.LauncherFingerprint(p)&&CanBuildSharedLauncher())UpdateState.Mark(UpdateState.LauncherMarker(p),after);
            launcherReplaced=p.Platform!=DesktopPlatform.Windows&&LauncherStamp()!=launcherBefore;
            Surface.SetOperationLabel("UPDATING PYTHON PACKAGES");stage="python packages";
            if(p.Platform==DesktopPlatform.Windows)await EnsureToolsPython(force:true);
            else await RunUpdateStep(Commands.PythonSetup(p),"python_setup.log");
            stage="rebuild";await RebuildUpdatedGame();stage="online files";
            await EnsureOnlineFiles();   // #394: OnlineFiles.cs
            restart=File.Exists(UpdateState.LauncherMarker(p))&&await DotnetSdkAvailable();
        }
        catch(Exception error){failure=error.Message;failureError=error;}
        finally{_updateBusy=false;Surface.OperationRunning=false;Surface.InvalidateVisual();}
        if(_closed)return;
        if(failure.Length>0)
        {
            string line=failureError!=null?ReportUpdateStop(p,failureError,stage):"";   // (v0.5.5: MainWindow.SetupReports.cs)
            Surface.SetUpdateResult("error","Update did not finish: "+failure);
            Surface.Alert("UPDATE DID NOT FINISH",failure+"\n\nCompleted work is kept. Pending rebuilds will be retried."+(line.Length>0?"\n\n"+line:""));
            return;
        }
        if(restart){try{ScheduleLauncherBuildAndRestart();return;}catch(Exception error){Surface.Alert("LAUNCHER UPDATE PENDING",error.Message);return;}}
        await CheckUpdates();
        if(!_closed)Surface.Alert("OPENSMASH UPDATED",launcherReplaced
            ?"Your game files, settings and save were kept. The game rebuild completed. The launcher was updated too: close it and open it again to use the new one."
            :"Your game files, settings and save were kept. The game rebuild completed. If launcher sources changed, install its new release asset or rebuild it with the .NET SDK.");
    }
}
