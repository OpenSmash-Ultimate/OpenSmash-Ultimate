using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenSmash.Core;
using OpenSmash.Visuals;
namespace OpenSmash;
public sealed partial class MainWindow
{
    bool _updateBusy;   // (an update, a build, or a check that the player sees)
    bool _checkQuiet;   // (a check that nobody asked for is out: nothing the player does waits for it)
    int _checkRun;      // (the check whose answer counts)
    string _updateStatus="";
    bool _updateUnbuilt;   // (what the last check found is only a game to build: the sources are the release's already)
    bool _updateHere;      // (and GitHub did not say so itself: it is built from what is here, and nothing is asked for)
    bool _askedBefore;     // (the opening asked once and had no answer: this time is its last)
    string? _releaseCommit;   // (v0.5.7: the release's commit the last check found, for the update step: OPENSMASH_UPDATE_COMMIT)
    // (tests: a stand-in, by the variables of OpenSmash.Core Releases.cs)
    static string GitHubBase(string variable,string real,string under="")=>(Environment.GetEnvironmentVariable(variable) is {Length:>0} other?other.TrimEnd('/'):real)+under+"/OpenSmash-Ultimate/OpenSmash-Ultimate";
    static string UpdateApi=>GitHubBase("OPENSMASH_GITHUB_API","https://api.github.com","/repos");
    // (one lost request ended an update, q2368: one more try after a moment where no answer came at all or GitHub's own server failed;
    // not at a no of GitHub's - 404, or 403 and 429, where the release's own file is asked)
    async Task<string> GitHubText(string path,string accept="application/vnd.github+json")
    {
        try{return await GitHubOnce(path,accept);}
        catch(Exception error) when(error is IOException||error is HttpRequestException&&Internet.Passing(error)&&!Internet.NoWay(error)){await Task.Delay(1500);}   // (no connection at all is said at once)
        return await GitHubOnce(path,accept);
    }
    async Task<string> GitHubOnce(string path,string accept)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,UpdateApi+path);
        request.Headers.UserAgent.ParseAdd("OpenSmash-Launcher/1.0");request.Headers.Accept.ParseAdd(accept);
        using var response=await Http.SendAsync(request);response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }
    /// <summary>(Windows) tools/install_opensmash.ps1 of a commit</summary>
    static Task<byte[]> InstallerOf(string commit)=>Http.GetByteArrayAsync(GitHubBase("OPENSMASH_GITHUB_RAW","https://raw.githubusercontent.com")+"/"+commit+"/tools/install_opensmash.ps1");
    async Task<JsonDocument> GitHub(string path)
    {
        var answer=JsonDocument.Parse(await GitHubText(path));
        if(answer.RootElement.ValueKind==JsonValueKind.Object)return answer;
        using(answer)throw new JsonException("not an answer of GitHub's: "+answer.RootElement.ValueKind);
    }
    /// <summary>a commit to show, "" for anything else that stood in its place</summary>
    static string Commit(string text)=>Regex.IsMatch(text,@"^[0-9a-fA-F]{40}$")?text:"";
    /// <summary>what the player reads of a step that stopped: the cause in plain words where it is known, else the step's last line that
    /// names an error. The rest of its output, a download's every percent and a program's trace, is in the log (and in the report)</summary>
    internal static string StepSays(string message,Exception? error=null)
    {
        if(error is UpdateStepStopped{FromOutside:true} ended)return OpenSmash.Launcher.UiLocale.Text("Another program ended the build, perhaps an antivirus. Try again.")
            +(ended.At.Length>0?"\n\n"+OpenSmash.Launcher.UiLocale.Format("It stopped here: {0}",ended.At.Length>160?ended.At[..160]:ended.At):"");
        if(error is UpdateStepStopped{Cause.Length:>0} stopped)message+="\n"+stopped.Cause;   // (the last line is the setup's own closing words, which say "the message above")
        string[] lines=message.Replace("\r","").Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        if(lines.Length>0&&lines[0].EndsWith("(exit -1).",StringComparison.Ordinal))return OpenSmash.Launcher.UiLocale.Text("Another program ended the build, perhaps an antivirus. Try again.");
        if(OpenSmash.Core.Antivirus.Mentions(message))return OpenSmash.Launcher.UiLocale.Format(OpenSmash.Core.Antivirus.Advice,OpenSmash.Launcher.UiLocale.Text(OpenSmash.Core.Antivirus.File(lines)));
        if(OpenSmash.Core.SmartAppControl.Mentions(message))return OpenSmash.Launcher.UiLocale.Format(OpenSmash.Core.SmartAppControl.FileAdvice,OpenSmash.Launcher.UiLocale.Text(OpenSmash.Core.SmartAppControl.File(lines)));
        if(lines.Length<3)return message;
        if(ClassicSurface.DriveFull(message))return PlainLine(message);
        string said=LastError(lines);if(said.Length==0)return lines[0]+"\n"+string.Join("\n",lines[^2..]);
        string plain=PlainLine(said);
        return plain!=said?plain:lines[0]+"\n"+said;
    }
    // (not what Linux' loader says of Steam's overlay, "ERROR: ld.so: object ... from LD_PRELOAD cannot be preloaded ...: ignored.", once
    // for every program an update starts: it changes nothing, and hid what had stopped the update)
    internal static string LastError(string[] lines)=>lines.Skip(1).LastOrDefault(l=>!l.Contains("ld.so: object")&&Regex.IsMatch(l,@"\b(\w*error|failed|fatal|cannot|could not|denied|in use)\b",RegexOptions.IgnoreCase))??"";
    /// <summary>what the player reads of a check that failed; the log has the rest</summary>
    internal static string UpdateSays(Exception error)=>(error is InvalidOperationException?error.InnerException:error) switch
    {
        var date when PcDate.Wrong(date)=>PcDate.Advice,
        null=>error.Message,   // (said by this launcher: a copy that names no commit)
        HttpRequestException{StatusCode:null} or OperationCanceledException=>"Check your internet connection, then try again.",
        HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException=>"GitHub did not answer. Try again in a few minutes.",
        var other=>other.Message,
    };
    /// <summary>GitHub's API has answered this address too many times in this hour</summary>
    static bool AtItsLimit(HttpRequestException error)=>error.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests;
    /// <summary>the release of a tag by its own file, without the API; null where it cannot be had, or names another version than its tag</summary>
    static async Task<Release?> ReleaseNamed(string updateRef)
    {
        string tag=Uri.UnescapeDataString(updateRef);using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try{return await Releases.ByTagAsync(tag,limit.Token) is {} release&&tag.TrimStart('v','V')==release.Version?.ToString()?release:null;}
        catch(Exception error) when(error is HttpRequestException or OperationCanceledException or IOException or JsonException or FormatException){return null;}
    }
    /// <param name="quiet">asked again by itself (MainWindow.Connection.cs): only an answer is shown, and no update begins with it</param>
    async Task CheckUpdates(bool atBoot=false,bool quiet=false)
    {
        if(_closed)return;
        // (Check for updates, pressed while a quiet one runs, did nothing that could be seen: the one that runs is shown from here on)
        if(_updateBusy)return;
        if(!quiet){_updateBusy=true;_updateStatus="checking";Surface.SetUpdateResult("checking","");}
        if(_checkQuiet&&!atBoot){_checkQuiet=quiet;return;}   // (the start's own asks anew: the one that runs begins no update)
        _checkQuiet=quiet;int run=++_checkRun;
        bool failed=false,unbuilt=false,here=false;var asked=_project;
        string local="",head="",message="";int behind=0;
        string status="";string? release=null;Release? missed=null,away=null;   // (what was found before stands until the answer is here: Update may be pressed meanwhile)
        try
        {
            local=await LocalSourceCommit();
            if(!Regex.IsMatch(local,@"^[0-9a-fA-F]{40}$"))throw new InvalidOperationException("This copy does not name its source commit. Updates cannot be checked.");
            string updateRef=await UpdateRef();
            // (0.6.5: 403, too many questions from one address in an hour, and the new launcher left the game's files at the version before. A
            // release's own file names its commit too, and comes from the downloads' address, which has no such limit)
            Release? named=null;bool byRelease=!updateRef.Equals("main",StringComparison.OrdinalIgnoreCase);
            try{head=(await GitHubText("/commits/"+updateRef,"application/vnd.github.sha")).Trim();}   // (the name alone: the commit with its files is a hundred times that)
            catch(HttpRequestException limit) when(byRelease&&AtItsLimit(limit)){named=await ReleaseNamed(updateRef);if(named==null)throw;head=named.Commit;}
            if(!Regex.IsMatch(head,@"^[0-9a-fA-F]{40}$"))throw new JsonException("no commit: "+head[..Math.Min(80,head.Length)]);
            var p=RequireProject();
            bool gitCheckout=Directory.Exists(p.PathIn(".git"))||File.Exists(p.PathIn(".git"));
            if(!gitCheckout&&!updateRef.Equals("main",StringComparison.OrdinalIgnoreCase))release=head.ToLowerInvariant();
            if(local.Equals(head,StringComparison.OrdinalIgnoreCase))
            {
                // (the sources are the release's, the game built from older ones: an update whose build was skipped or failed.
                // Update, and Play's retry, build it: as the Windows launcher's check, OpenSmash.Core BuildCommit.cs. The marker of an
                // update that was stopped says it on every system, the program its commit only on Windows)
                if(await LeftUnbuilt(p,local))
                {
                    if(run!=_checkRun)return;   // (it is being built)
                    UpdateState.Mark(UpdateState.GameMarker(p),local);
                    unbuilt=true;status="available";behind=1;message=NotRebuilt;
                }
                else if(release!=null&&await NewerLauncher(p) is {} newer){status="available";behind=1;message=OpenSmash.Launcher.UiLocale.Format("OpenSmash {0} is ready to install.",newer.Tag??"v"+newer.Version);if(p.Platform!=DesktopPlatform.Windows)missed=newer;}
                else if(release!=null&&await GameWithoutLauncher(p) is {} whole)   // (never on Windows: UpdateLauncher.cs)
                {
                    if(LauncherHere(p)){status="uptodate";message=LauncherWaits;}
                    else if(OwnLauncher(p)&&whole.Launcher.ContainsKey(Releases.Platform)){status="available";behind=1;missed=whole;message=LauncherOlder(whole);}   // (after a start that was refused: by the button)
                    else{status="uptodate";away=whole;message=LauncherElsewhere(whole);}
                }
                else{status="uptodate";message="OpenSmash is up to date.";}
            }
            else
            {
                string line;
                try
                {
                    if(named!=null)throw new HttpRequestException(null,null,System.Net.HttpStatusCode.TooManyRequests);   // (not asked once more)
                    using var comparison=await GitHub("/compare/"+local+"..."+head+"?per_page=1&page=2");   // (which is newer, and by how much. The changed files, megabytes, come with the first page only)
                    line=comparison.RootElement.GetProperty("status").Text();
                    behind=comparison.RootElement.TryGetProperty("ahead_by",out var count)&&count.ValueKind==JsonValueKind.Number&&count.TryGetInt32(out int many)?many:0;
                }
                catch(HttpRequestException limit) when(byRelease&&!gitCheckout&&AtItsLimit(limit))
                {
                    named??=await ReleaseNamed(updateRef);if(named==null||!named.Commit.Equals(head,StringComparison.OrdinalIgnoreCase))throw;
                    line=UnixLauncher.OlderThanFolder(p.Root,named.Version)?"behind":"ahead";behind=1;   // (by the versions, as it cannot be asked)
                    if(!_checkQuiet)Updater.Log(p.Root,"update check: GitHub's API is at its limit; "+Uri.UnescapeDataString(updateRef)+" by its own file: "+head);
                }
                (status,message,behind)=UpdateDecision(updateRef,line,behind,gitCheckout,(UpdateChannel(p)!="testing"||Updater.IsPreRelease(Updater.Current))&&NewerThanTag(updateRef));   // (testing goes by the commit, a pre-release's launcher never back: Updater.NewerThanRelease)
            }
        }
        catch(Exception error)
        {
            if(run!=_checkRun)return;
            failed=true;message=UpdateSays(error);status="error";
            _updateUnknown=Internet.Passing(error is InvalidOperationException{InnerException:{} inner}?inner:error);
            if(!_checkQuiet&&_project!=null)Updater.Log(_project.Root,"update check: "+error.Message);
            // (0.6.4: 403, too many questions from one address, and a copy whose update had been stopped halfway stayed so. Its sources are
            // all here, and the build's own downloads come from another address of GitHub's. A quiet check begins and says nothing)
            if(!_checkQuiet&&(_askedBefore||!atBoot||!_updateUnknown)&&_project is {} left&&left==asked&&await LeftUnbuilt(left,local))
            {
                if(run!=_checkRun)return;
                try{UpdateState.Mark(UpdateState.GameMarker(left),local);}catch(Exception e) when(e is IOException or UnauthorizedAccessException){return;}   // (what is said: GitHub did not answer)
                failed=false;here=unbuilt=true;status="available";behind=1;head=local;message=NotRebuilt;
                if(UpdateChannel(left)!="main")release=local.ToLowerInvariant();
            }
        }
        finally
        {
            if(run==_checkRun)
            {
                bool unseen=_checkQuiet&&failed;   // (the page still offers the update that was found before)
                if(!_checkQuiet)_updateBusy=false;
                _checkQuiet=false;if(!failed&&!here)_updateUnknown=false;
                if(!unseen){_updateStatus=status;_updateUnbuilt=unbuilt;_updateHere=here;_releaseCommit=release;_missedLauncher=missed;_launcherAway=away;if(!_closed)Surface.SetUpdateResult(status,message,Commit(local),Commit(head),behind);}
            }
        }
        if(run!=_checkRun)return;
        // (0.6.0) the forced update, as the Windows launcher's start screen and SSBU Arena's: a release copy updates at once at
        // its start, with no "Remind later" / "Don't show this again" popup (the game's update runs on the operation bar, PLAY
        // waits for it). Failed: the alert says why and the copy plays as it was (Settings > Update, or the next start, tries
        // again); GitHub not answering: it plays as it is. The main channel, a git checkout, OPENSMASH_UPDATE=off or OPENSMASH_FORCED_UPDATE=0: the
        // update is in Settings > Update.
        if(!atBoot||!Begins())return;
        // (a message on screen never leaves it out: one that only tells stays where it is; what the player has to answer, or is doing, is
        // waited for. Only a slow GitHub finds any: nothing asks by itself before its answer, ExternalChanges.cs)
        while(!_closed&&_project==asked&&!Surface.GameRunning&&(Surface.AnswerOwed||Surface.OperationRunning||_checkingChanges))await Task.Delay(50);
        // (Play, pressed before GitHub answered, waited for it and gives way. One that began, for GitHub took longer than that, goes on, and the update waits in Settings > Update)
        if(!Begins()||Surface.GameRunning||Surface.IsInstalling||_playPreflight||_startStop!=null||Surface.StartingGame&&_playQueued==""
            ||_project is not {} mine||mine!=asked||await GameBeside(mine)||_closed||_playPreflight)return;   // (a game that another launcher or the script started: Windows' installer asks it to close)
        if(_playQueued!=""){_playQueued="";Surface.StartingGame=false;}
        if(_updateUnbuilt)UpdateState.BegunByItself(mine,local);
        _updateBegins=true;
        try{Surface.ShaderFailureOver();await OwnModsHome();await ApplyUpdate();}   // (they are prepared again after it; the player's own mods are what it builds the game with)
        finally{_updateBegins=false;}
        bool Begins()=>!_closed&&(ForcedUpdateAtBoot(_updateStatus,_releaseCommit!=null)&&!(_updateUnbuilt&&_project is {} here&&!UpdateState.GoesOnByItself(here,local))||AfterSwap&&_updateStatus=="available"&&_releaseCommit!=null&&!Updater.Off)   // (or the player asked for it, before the launcher was replaced)
            &&!(AfterSwap&&_missedLauncher!=null);   // (not Windows: the new launcher was refused and this one put back. Not again and again)
    }
    const string NotRebuilt="The game was not rebuilt after the last update. Press Update to build it.";
    /// <summary>p's sources are a release's or a ZIP's of the commit local, and its game was built from older ones: an update that ended before
    /// its build did (the marker; on Windows the program says its commit too)</summary>
    static async Task<bool> LeftUnbuilt(Project p,string local)=>Commit(local).Length>0&&!Directory.Exists(p.PathIn(".git"))&&!File.Exists(p.PathIn(".git"))
        &&(File.Exists(UpdateState.GameMarker(p))||await Task.Run(()=>BuildCommit.Behind(p.Root,local.ToLowerInvariant())));
    Action? _sayUpdated;   // ("OpenSmash updated": it waits for the shaders, which an update may bring anew. They keep Play shut)
    void SayUpdated(Project p,Action say)
    {
        if(_gateTimer==null||Shaders()==null||ShaderGate.Off){say();return;}
        _gateBuild=true;_sayUpdated=()=>{if(_project==p)say();};   // (_gateBuild: what this update brought is asked about first)
    }
    /// <summary>(0.6.0) the boot check's answer starts the update by itself: an update available for a release copy, not switched off</summary>
    public static bool ForcedUpdateAtBoot(string status,bool releaseCopy)=>status=="available"&&releaseCopy&&!Updater.Off&&(Environment.GetEnvironmentVariable("OPENSMASH_FORCED_UPDATE")??"").Trim()!="0";
    /// <summary>known before GitHub is asked: whether an update that it names would begin by itself at this start</summary>
    bool UpdateMayBeRequired()
    {
        var p=RequireProject();
        return ForcedUpdateAtBoot("available",!Directory.Exists(p.PathIn(".git"))&&!File.Exists(p.PathIn(".git"))&&UpdateChannel(p)!="main");
    }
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
        if(status=="ahead")return ("available",OpenSmash.Launcher.UiLocale.Text("A newer OpenSmash is ready to install."),ahead);
        if(status=="identical")return ("uptodate","OpenSmash is up to date.",0);
        if(release&&status is "behind" or "diverged")return ("available",OpenSmash.Launcher.UiLocale.Format("OpenSmash {0} is ready to install.",Uri.UnescapeDataString(updateRef)),1);
        if(status=="behind")return ("uptodate","This copy is newer than GitHub's main branch.",0);
        return ("error","This copy comes from a different branch. Update it with git.",0);
    }
    /// <summary>(0.6.0) this launcher is newer than the release tag updateRef ("v0.5.9"); main or no version: false</summary>
    public static bool NewerThanTag(string updateRef)=>SemVer.TryParse(Uri.UnescapeDataString(updateRef).TrimStart('v','V'),out var tag)&&Updater.Current>tag;
    // Update channel (issue #329, as tools/install_opensmash.ps1): the newest versioned release by default; main commit
    // by commit is opt-in for testers (OPENSMASH_UPDATE_CHANNEL=main, or "main" in tools/update_channel.txt). No release yet: main.
    // config/update_channel.txt too ("testing", "main"), as the Windows launcher: a tester stays a tester here.
    internal static string UpdateChannel(Project p)
    {
        string channel=(Environment.GetEnvironmentVariable("OPENSMASH_UPDATE_CHANNEL")??"").Trim(),file=p.PathIn("tools","update_channel.txt"),own=p.PathIn("config","update_channel.txt");
        if(channel.Length==0&&File.Exists(file))channel=File.ReadAllText(file).Trim();
        if(channel.Equals("main",StringComparison.OrdinalIgnoreCase))return "main";
        // (0.6.4) "testing", or "prerelease" for a pre-release's launcher (Updater.Channel): a stable release is older than it
        return File.Exists(own)&&File.ReadAllText(own).Trim().Equals("main",StringComparison.OrdinalIgnoreCase)?"main":Updater.Channel(p.Root);
    }
    async Task<string> UpdateRef()
    {
        var p=RequireProject();string channel=UpdateChannel(p);
        if(channel=="main")return "main";
        _staleRelease=LatestRelease(p);
        // (0.6.4) the testing channel, or a pre-release's launcher: the releases it may have, as the old Windows launcher. GitHub
        // not answering: said (never compared with the stable release instead, which is older than this copy)
        if(channel!="stable")
        {
            using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(45));
            try{var found=await Releases.LatestAsync(channel,limit.Token);if(found?.Tag is {Length:>0})return Uri.EscapeDataString(found.Tag);}
            catch(Exception error) when(error is HttpRequestException or OperationCanceledException){throw new InvalidOperationException("Could not check for updates: GitHub did not say which release is the latest ("+error.Message+").",error);}
        }
        string problem="its answer names no release";Exception? cause=new JsonException(problem);
        try{using var release=await GitHub("/releases/latest");string tag=release.RootElement.TryGetProperty("tag_name",out var name)?name.Text().Trim():"";if(tag.Length>0)return Uri.EscapeDataString(tag);}
        catch(HttpRequestException error) when(error.StatusCode==System.Net.HttpStatusCode.NotFound){return "main";}   // (no release yet)
        catch(Exception error) when(error is HttpRequestException or JsonException or TaskCanceledException){problem=error.Message;cause=error;}
        // GitHub's API not answering (no network, its hourly limit) is not main, which a release copy must never be compared
        // with (Discord "Can't update", 2026-11-18): github.com's releases/latest page, whose redirect names the tag; else unknown.
        try
        {
            using var request=new HttpRequestMessage(HttpMethod.Head,GitHubBase("OPENSMASH_GITHUB_WEB","https://github.com")+"/releases/latest");
            request.Headers.UserAgent.ParseAdd("OpenSmash-Launcher/1.0");
            using var response=await Http.SendAsync(request);
            string path=response.IsSuccessStatusCode?response.RequestMessage?.RequestUri?.AbsolutePath??"":"";
            int at=path.IndexOf("/releases/tag/",StringComparison.OrdinalIgnoreCase);
            if(at>=0&&path.Length>at+14)return Uri.EscapeDataString(Uri.UnescapeDataString(path[(at+14)..]).Trim('/'));
            if(path.TrimEnd('/').EndsWith("/releases",StringComparison.OrdinalIgnoreCase))return "main";   // (no release: the list)
        }
        catch(Exception error) when(error is HttpRequestException or TaskCanceledException){}
        throw new InvalidOperationException("Could not check for updates: GitHub did not say which release is the latest ("+problem+").",cause);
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
    /// <summary>an update or a build begins: what a quiet check still brings is about files that are being replaced</summary>
    void BeginUpdateWork(){_updateBusy=true;_checkQuiet=false;_checkRun++;}
    async Task ApplyUpdate()
    {
        if(_closed||_updateBusy||Surface.OperationRunning||Surface.GameRunning||ArenaHoldsUpdate())return;
        if(_missedLauncher is {} launcher){await TakeMissedLauncher(RequireProject(),launcher);return;}   // (not on Windows: UpdateLauncher.cs)
        if(await GameElsewhere()||_closed||_updateBusy||Surface.OperationRunning||Surface.GameRunning||_playPreflight||Surface.IsInstalling)return;   // (Maintenance.cs. Play or a set-up, begun in that moment, goes on)
        if(_project is {IsBuilt:true} built&&!await GameSourceReady(built))return;   // (the update builds the game, which reads its data from that file: asked for first)
        if(_closed||_updateBusy||Surface.OperationRunning||Surface.GameRunning||_playPreflight||Surface.IsInstalling)return;
        BeginUpdateWork();_sayUpdated=null;Surface.SetWorkStep("Updating OpenSmash");Surface.OperationRunning=true;Surface.SetUpdateResult("updating","Updating OpenSmash...");
        string failure="";bool restart=false,launcherReplaced=false;
        Exception? failureError=null;string stage="sources";   // (v0.5.5: the report's error and the step it stopped in)
        var p=RequireProject();
        string launcherBefore=LauncherStamp();
        bool successor=false;   // (another launcher took this one's place and is starting: UpdateLauncher.cs)
        BetaStart(p,"update");   // (a pre-release's own data: MainWindow.BetaData.cs)
        int updateJobId=BeginTrackedJob("update","Updating OpenSmash",p.PathIn("build","logs","source_update.log"),step:"Updating OpenSmash");
        _activeUpdateJobId=updateJobId;_userStoppedBuild=false;
        using(WorksAlone())   // (WindowsChrome.cs; right before the try: it is held for all of it)
        try
        {
            if(_updateHere)await EnsureToolsPython();   // (nothing is asked of GitHub: as Play finishes it)
            else
            {
                if(_releaseCommit!=null&&await ReplaceLauncher(p)){successor=true;return;}
                string before=await LocalSourceCommit(),fingerprint=UpdateState.LauncherFingerprint(p);
                if(!Regex.IsMatch(before,@"^[0-9a-fA-F]{40}$"))throw new InvalidOperationException("This copy does not identify its source version.");
                Command command=p.Platform==DesktopPlatform.Windows
                    ?new("powershell.exe",["-NoProfile","-ExecutionPolicy","Bypass","-File",p.Installer,"-UpdateOnly"],p.Root)
                    :new("/bin/bash",[p.PathIn("tools",p.Platform==DesktopPlatform.MacOS?"mac":"linux","install.sh"),"--update-only","--yes"],p.Root);
                // (v0.5.7) the release the check found, as the Windows launcher hands it to its installer (s_updateCommit): the
                // sources go to that commit whether this copy is behind or ahead of it
                if(_releaseCommit!=null)command=command with {Environment=new Dictionary<string,string>{["OPENSMASH_UPDATE_COMMIT"]=_releaseCommit}};
                if(p.Platform==DesktopPlatform.Windows)
                    await OldInstaller.Refresh(p,()=>InstallerOf(_releaseCommit??"main"));
                if(_releaseCommit!=null&&OldInstaller.SourcesFirst(p,_releaseCommit) is {} first)await RunUpdateStep(first,"sources_first.log");   // (Linux)
                await RunUpdateStep(command,"source_update.log");
                ProjectLayout.Normalize(p.Root);
                string after=await LocalSourceCommit();
                // (0.6.5: that step asks GitHub's API before it downloads, and at the API's limit it leaves the files as they were)
                if(_releaseCommit!=null&&after.Equals(before,StringComparison.OrdinalIgnoreCase)&&OldInstaller.Straight(p,_releaseCommit) is {} straight)
                {
                    await RunUpdateStep(straight,"sources_first.log");await RunUpdateStep(command,"source_update.log");
                    ProjectLayout.Normalize(p.Root);after=await LocalSourceCommit();
                }
                // (Linux, macOS: a step that GitHub refuses says so in its log, ends well and leaves the files as they were. "OpenSmash updated" came after it)
                if(_releaseCommit!=null&&after.Equals(before,StringComparison.OrdinalIgnoreCase)&&!after.Equals(_releaseCommit,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("GitHub did not answer. Try again in a few minutes.");
                if(!before.Equals(after,StringComparison.OrdinalIgnoreCase))UpdateState.Mark(UpdateState.GameMarker(p),after);
                // (v0.5.0: off Windows the update step itself puts the new launcher in place - tools/launcher_fetch.py, built
                // with the SDK or the newest release's - so it is not built a second time; it is used from the next start)
                if(p.Platform==DesktopPlatform.Windows&&_releaseCommit==null&&fingerprint!=UpdateState.LauncherFingerprint(p)&&CanBuildSharedLauncher()&&await DotnetSdkAvailable())UpdateState.Mark(UpdateState.LauncherMarker(p),after);
                launcherReplaced=LauncherStamp()!=launcherBefore;   // (Windows: only when this program is the folder's OpenSmash.exe)
                Surface.SetWorkStep("Updating Python packages");stage="python packages";ProgressStep(updateJobId,"Updating Python packages");
                if(p.Platform==DesktopPlatform.Windows)await EnsureToolsPython(force:true);
                else await RunUpdateStep(Commands.PythonSetup(p),"python_setup.log");
            }
            stage="rebuild";await RebuildUpdatedGame();stage="online files";
            await EnsureOnlineFiles();   // #394: OnlineFiles.cs
            restart=File.Exists(UpdateState.LauncherMarker(p))&&await DotnetSdkAvailable();
            if(!restart&&!_updateHere&&_releaseCommit==null&&InstallsLauncher(p)&&!Updater.DevCopy(p.Root))successor=await TakeMainLauncher(p);
        }
        catch(Exception error){failure=error.Message;failureError=error;}
        finally
        {
            if(_activeUpdateJobId==updateJobId)_activeUpdateJobId=null;
            bool stopped=failureError is OperationCanceledException and not TaskCanceledException;
            EndTrackedJob(updateJobId,successor||failure.Length==0?ProgressStatus.Done:stopped?ProgressStatus.Stopped:ProgressStatus.Failed,failure.Length==0||stopped?"":StepSays(failure,failureError),recordUnseen:!stopped&&failure.Length>0);
            _updateBusy=false;Surface.OperationRunning=false;Surface.InvalidateVisual();if(successor)Close();
        }
        if(!successor)UpdateOver(p,UpdateWrong(failureError),stage);
        if(_closed||successor)return;
        if(failure.Length>0)
        {
            if(_userStoppedBuild&&failureError is OperationCanceledException){_userStoppedBuild=false;return;}
            string line=failureError!=null&&failureError is not OperationCanceledException?ReportUpdateStop(p,failureError,stage):"";   // (v0.5.5: MainWindow.SetupReports.cs)
            failure=StepSays(failure,failureError);
            Surface.SetUpdateResult("error","Update did not finish: "+failure);
            Surface.Alert("Update did not finish",failure+"\n\n"+OpenSmash.Launcher.UiLocale.Text("Nothing that finished is lost. Update again to go on. Until then this version may be too old to play online.")+(line.Length>0?"\n\n"+line:""));
            return;
        }
        if(restart){try{ScheduleLauncherBuildAndRestart();return;}catch(Exception error){Surface.Alert("The launcher was not updated",error.Message);return;}}
        if(LeavesToFolder(p)){Close();return;}
        await CheckUpdates();
        if(!_closed&&_missedLauncher is {} missing)Surface.Alert("The launcher was not updated",LauncherOlder(missing));
        else if(!_closed&&_launcherAway is {} outside)SayUpdated(p,()=>SayWithPage("OpenSmash updated",OpenSmash.Launcher.UiLocale.Text("Your game files, settings and save were kept.")+"\n\n"+LauncherElsewhere(outside),LauncherPage(outside)));
        else if(!_closed)SayUpdated(p,()=>Surface.Alert("OpenSmash updated",launcherReplaced
            ?"Your game files, settings and save were kept. Close the launcher and open it again to use the new one."
            :"Your game files, settings and save were kept."));
    }
}
