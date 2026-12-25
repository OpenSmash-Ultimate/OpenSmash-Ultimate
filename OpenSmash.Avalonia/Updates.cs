using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenSmash.Core;
namespace OpenSmash;
public sealed partial class MainWindow
{
    bool _updateBusy;
    string _updateStatus="";
    string? _releaseCommit;   // (v0.5.7: the release's commit the last check found, for the update step: OPENSMASH_UPDATE_COMMIT)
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
        if(_closed||_updateBusy)return;
        _updateBusy=true;_updateStatus="checking";Surface.SetUpdateResult("checking","");
        string local="",head="",message="";int behind=0;
        _releaseCommit=null;
        try
        {
            local=await LocalSourceCommit();
            if(!Regex.IsMatch(local,@"^[0-9a-fA-F]{40}$"))throw new InvalidOperationException("This copy does not name its source commit. Updates cannot be checked.");
            string updateRef=await UpdateRef();
            using var latest=await GitHub("/commits/"+updateRef);head=latest.RootElement.GetProperty("sha").GetString()??"";
            var p=RequireProject();
            bool gitCheckout=Directory.Exists(p.PathIn(".git"))||File.Exists(p.PathIn(".git"));
            if(!gitCheckout&&!updateRef.Equals("main",StringComparison.OrdinalIgnoreCase)&&Regex.IsMatch(head,@"^[0-9a-fA-F]{40}$"))_releaseCommit=head.ToLowerInvariant();
            if(local.Equals(head,StringComparison.OrdinalIgnoreCase)){_updateStatus="uptodate";message="OpenSmash is up to date.";}
            else
            {
                using var comparison=await GitHub("/compare/"+local+"..."+head);
                string status=comparison.RootElement.GetProperty("status").GetString()??"";
                behind=comparison.RootElement.TryGetProperty("ahead_by",out var count)?count.GetInt32():0;
                (_updateStatus,message,behind)=UpdateDecision(updateRef,status,behind,gitCheckout,NewerThanTag(updateRef));
            }
        }
        catch(Exception error){_updateStatus="error";message=error.Message;}
        finally{_updateBusy=false;if(!_closed)Surface.SetUpdateResult(_updateStatus,message,local,head,behind);}
        // (0.6.0) the forced update, as the Windows launcher's start screen and SSBU Arena's: a release copy updates at once at
        // its start, with no "Remind later" / "Don't show this again" popup (the game's update runs on the operation bar, PLAY
        // waits for it). Failed: the alert says why and the copy plays as it was (Settings > Update, or the next start, tries
        // again); GitHub not answering: it plays as it is. The main channel, a git checkout or OPENSMASH_FORCED_UPDATE=0: the
        // update is in Settings > Update.
        if(atBoot&&!_closed&&ForcedUpdateAtBoot(_updateStatus,_releaseCommit!=null,Environment.GetEnvironmentVariable("OPENSMASH_FORCED_UPDATE"))&&!Surface.GameRunning&&!Surface.OperationRunning)
            await ApplyUpdate();
    }
    /// <summary>(0.6.0) the boot check's answer starts the update by itself: an update available for a release copy, the switch on</summary>
    public static bool ForcedUpdateAtBoot(string status,bool releaseCopy,string? variable)=>status=="available"&&releaseCopy&&(variable??"").Trim()!="0";
    /// <summary>(v0.5.7) what a check says, from GitHub's comparison of this copy with the update's ref (status, ahead_by).
    /// On a release (updateRef a tag, not a git checkout) a copy that is not the release's commit - newer than it or from
    /// another line - is "available", as the Windows launcher's release mode says (Updater.GameOutdated), and the update
    /// step (tools/linux/install_linux.py update_ref, since 0.5.6) puts the release's sources in place. Before, such a copy
    /// was "up to date" with no UPDATE button, while Play said the game was stale and to press Update: Linux and macOS
    /// copies that an older installer had brought to main (bf59179, after 0.5.6) were stuck there (stale_game 00183F10,
    /// 8 PCs, 02-03/12). main, or a git checkout: as before.</summary>
    /// (0.6.0) newer: this launcher's version is above the release's tag - a build not released yet, or a release taken
    /// back: never updated back to it (OpenSmash.Core Updater.NewerThanRelease, as the Windows launcher).
    public static (string State,string Message,int Behind) UpdateDecision(string updateRef,string status,int ahead,bool gitCheckout,bool newer=false)
    {
        bool release=!gitCheckout&&!updateRef.Equals("main",StringComparison.OrdinalIgnoreCase);
        if(release&&newer&&status is "behind" or "diverged")return ("uptodate","You have a newer build than the latest release.",0);
        if(status=="ahead")return ("available",$"A newer version is on GitHub: {ahead} new commit(s).",ahead);
        if(status=="identical")return ("uptodate","OpenSmash is up to date.",0);
        if(release&&status is "behind" or "diverged")return ("available",$"OpenSmash {Uri.UnescapeDataString(updateRef)} is available: this copy is not the release's sources.",1);
        if(status=="behind")return ("uptodate","This copy is newer than GitHub's main branch.",0);
        return ("error","This copy comes from a different branch. Update it with git.",0);
    }
    /// <summary>(0.6.0) this launcher is newer than the release tag updateRef ("v0.5.9"); main or no version: false</summary>
    public static bool NewerThanTag(string updateRef)=>SemVer.TryParse(Uri.UnescapeDataString(updateRef).TrimStart('v','V'),out var tag)&&Updater.Current>tag;
    // Update channel (issue #329, as tools/install_opensmash.ps1): the newest versioned release by default; main commit
    // by commit is opt-in for testers (OPENSMASH_UPDATE_CHANNEL=main, or "main" in tools/update_channel.txt). No release yet: main.
    async Task<string> UpdateRef()
    {
        string channel=Environment.GetEnvironmentVariable("OPENSMASH_UPDATE_CHANNEL")??"",file=RequireProject().PathIn("tools","update_channel.txt");
        if(channel.Length==0&&File.Exists(file))channel=File.ReadAllText(file).Trim();
        if(channel.Equals("main",StringComparison.OrdinalIgnoreCase))return "main";
        // (0.6.4) the testing channel, or a pre-release's launcher (Updater.Channel): the releases it may have, as the Windows
        // launcher. GitHub not answering: said (never compared with the stable release instead, which is older than this copy)
        string line=Updater.Channel(RequireProject().Root);
        if(line!="stable")
        {
            using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(45));
            try{var found=await Releases.LatestAsync(line,limit.Token);if(found?.Tag!=null)return Uri.EscapeDataString(found.Tag);}
            catch(Exception error) when(error is HttpRequestException or OperationCanceledException){throw new InvalidOperationException("Could not check for updates: GitHub did not say which release is the latest ("+error.Message+").");}
        }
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
        if(_closed||_updateBusy||Surface.OperationRunning||Surface.GameRunning)return;
        if(_project is {IsBuilt:true} built&&!await GameSourceReady(built))return;   // (the update builds the game, which reads its data from that file: asked for first)
        if(_closed||_updateBusy||Surface.OperationRunning||Surface.GameRunning)return;
        _updateBusy=true;Surface.SetOperationLabel("UPDATING OPENSMASH");Surface.OperationRunning=true;Surface.SetUpdateResult("updating","Updating OpenSmash...");
        string failure="";bool restart=false,launcherReplaced=false;
        Exception? failureError=null;string stage="sources";   // (v0.5.5: the report's error and the step it stopped in)
        var p=RequireProject();
        string launcherBefore=LauncherStamp();
        BetaStart(p,"update");   // (a pre-release's own data: MainWindow.BetaData.cs)
        try
        {
            string before=await LocalSourceCommit(),fingerprint=UpdateState.LauncherFingerprint(p);
            if(!Regex.IsMatch(before,@"^[0-9a-fA-F]{40}$"))throw new InvalidOperationException("This copy does not identify its source version.");
            Command command=p.Platform==DesktopPlatform.Windows
                ?new("powershell.exe",["-NoProfile","-ExecutionPolicy","Bypass","-File",p.Installer,"-UpdateOnly"],p.Root)
                :new("/bin/bash",[p.PathIn("tools",p.Platform==DesktopPlatform.MacOS?"mac":"linux","install.sh"),"--update-only","--yes"],p.Root);
            // (v0.5.7) the release the check found, as the Windows launcher hands it to its installer (s_updateCommit): the
            // sources go to that commit whether this copy is behind or ahead of it
            if(_releaseCommit!=null)command=command with {Environment=new Dictionary<string,string>{["OPENSMASH_UPDATE_COMMIT"]=_releaseCommit}};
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
        BetaOver(p,failure.Length==0,null,failure,failure.Length>0?stage:"",p.PathIn("build","logs","source_update.log"),p.PathIn("build","logs","update_game_build.log"));
        if(_closed)return;
        if(failure.Length>0)
        {
            string line=failureError!=null&&failureError is not OperationCanceledException?ReportUpdateStop(p,failureError,stage):"";   // (v0.5.5: MainWindow.SetupReports.cs)
            Surface.SetUpdateResult("error","Update did not finish: "+failure);
            Surface.Alert("UPDATE DID NOT FINISH",failure+"\n\nCompleted work is kept. Pending rebuilds will be retried. Until the update is done, this version may be too old to play online."+(line.Length>0?"\n\n"+line:""));
            return;
        }
        if(restart){try{ScheduleLauncherBuildAndRestart();return;}catch(Exception error){Surface.Alert("LAUNCHER UPDATE PENDING",error.Message);return;}}
        await CheckUpdates();
        if(!_closed)Surface.Alert("OPENSMASH UPDATED",launcherReplaced
            ?"Your game files, settings and save were kept. The game rebuild completed. The launcher was updated too: close it and open it again to use the new one."
            :"Your game files, settings and save were kept. The game rebuild completed. If launcher sources changed, install its new release asset or rebuild it with the .NET SDK.");
    }
}
