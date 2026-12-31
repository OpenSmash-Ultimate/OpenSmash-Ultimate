using OpenSmash.Core;
using OpenSmash.Launcher;
namespace OpenSmash;
// Windows: this launcher is the install's OpenSmash.exe, and it is replaced as OpenSmash.exe always was. A release's new
// launcher comes first; it is started with --updated and goes on with the game's files. A program whose file was replaced
// can fail on a part it has not loaded yet, so it closes right after, and the installer is told to leave the file alone.
// Linux and macOS do the same since 0.6.4, each with its own kind of program: OpenSmash.Core/UnixLauncher.cs.
public sealed partial class MainWindow
{
    static bool InstallsLauncher(Project p)=>Commands.IsInstallsLauncher(p,Environment.ProcessPath);
    /// <summary>started by the launcher it replaced: the update that was begun goes on, and no launcher is taken a second time</summary>
    static bool AfterSwap=>Program.Arguments.Contains("--updated",StringComparer.OrdinalIgnoreCase);

    /// <summary>the launcher of before (OpenSmash.exe.old) goes only now that this one has shown its first page: one that cannot open its
    /// window on this PC leaves it beside it</summary>
    void DropOldLauncher()
    {
        if(Surface.OperationRunning&&!AfterSwap)return;   // (an update may be putting the one of before there just now. The launcher that came in its place takes none, and the opening's check, out by now, is no reason to keep it)
        if(_project is {} p&&p.Platform!=DesktopPlatform.Windows){if(OwnLauncher(p))_=Task.Run(()=>UnixLauncher.DropOld(p.Root));}
        else if(OperatingSystem.IsWindows())Updater.CleanUp();
    }

    /// <summary>the release whose launcher is newer than this one, or null (this is not the install's own, a git checkout, main)</summary>
    async Task<Release?> NewerLauncher(Project p)
    {
        if(!_backgroundActions||AfterSwap||!OwnLauncher(p)||Updater.DevCopy(p.Root)||UpdateChannel(p)=="main"||LauncherHere(p))return null;
        return await LatestRelease(p) is {} release&&Updater.LauncherOutdated(release)&&(p.Platform==DesktopPlatform.Windows||!UnixLauncher.OlderThanFolder(p.Root,release.Version))?release:null;
    }
    /// <summary>true: the release's launcher is in place and starting, and this one must close</summary>
    async Task<bool> ReplaceLauncher(Project p)
    {
        return await NewerLauncher(p) is {} release&&await TakeLauncher(p,release);
    }
    async Task<bool> TakeLauncher(Project p,Release release)
    {
        _launcherTrouble="";
        try
        {
            if(p.Platform==DesktopPlatform.Windows)await Updater.ReplaceLauncherAsync(release);else await UnixLauncher.TakeAsync(release,p.Root,Mac(p));
            Updater.Log(p.Root,"launcher replaced by "+release.Version);
            StartReplaced(p);
            return true;
        }
        catch(Exception error)
        {   // (the game's update goes on with this one; the next check offers the launcher again)
            Updater.Log(p.Root,"launcher not replaced: "+error.Message);
            ReportUpdateStop(p,error,"launcher");
            _launcherTrouble=DownloadTrouble(error);
            return false;
        }
    }
    /// <summary>a copy that follows main, without the .NET SDK: main's own launcher, by the installer, as the update's last step</summary>
    async Task<bool> TakeMainLauncher(Project p)
    {
        string before=LauncherStamp();
        try
        {
            await RunUpdateStep(new("powershell.exe",["-NoProfile","-ExecutionPolicy","Bypass","-File",p.Installer,"-LauncherOnly"],p.Root),"launcher_update_step.log");
            if(LauncherStamp()==before)return false;
            StartReplaced(p);
            return true;
        }
        catch(Exception error){Updater.Log(p.Root,"launcher not replaced: "+error.Message);return false;}
    }
    // Linux and macOS: the same, with the archive that a release has for them (OpenSmash.Core/UnixLauncher.cs). When only the launcher is the old
    // one (its download failed, or an older launcher's update did not bring it) it is taken alone, by itself at the start or by Update.
    readonly string _launcherAtStart=OperatingSystem.IsWindows()?"":LauncherStamp();
    internal static string? OwnProgram=Environment.ProcessPath;   // (tests: another one)
    Release? _missedLauncher;   // (found by the last check; always null on Windows)
    Release? _launcherAway;   // (as that one, for a launcher that is not in the folder and so stays the old one)
    string _launcherTrouble="";   // (why it was not replaced)
    const string LauncherWaits="Your game files, settings and save were kept. Close the launcher and open it again to use the new one.";
    static bool Mac(Project p)=>p.Platform==DesktopPlatform.MacOS;
    /// <summary>this launcher is the one in p's folder, and is replaced there. One in another place (Applications, a package) is not</summary>
    static bool OwnLauncher(Project p)=>p.Platform==DesktopPlatform.Windows?InstallsLauncher(p):UnixLauncher.IsOwn(p.Root,Mac(p),OwnProgram);
    /// <summary>(not Windows) a release's launcher that is p's own takes the next one itself: the update's and the build's steps leave it alone, as
    /// Windows' installer does (tools/launcher_fetch.py)</summary>
    static bool TakesItself(Project p)=>p.Platform!=DesktopPlatform.Windows&&Updater.Current is{} v&&(v.Major|v.Minor|v.Patch)!=0&&!Updater.Off&&!Updater.DevCopy(p.Root)&&UpdateChannel(p)!="main"&&OwnLauncher(p);
    static string LauncherOlder(Release r)=>UiLocale.Format("This launcher ({0}) is older than the game ({1}). Press Update to get the new launcher.",Updater.Current,r.Version);
    /// <summary>(Windows) what Play says of a launcher that is older than the game: one outside the game's folder is not replaced from here, and
    /// one that came in the middle of an update takes no second one before it is opened again</summary>
    static string LauncherOlderHere(Project p,Release r)=>!InstallsLauncher(p)
        ?UiLocale.Format("This launcher ({0}) is older than the game ({1}), and it is not the one in the game's folder. Open OpenSmash.exe in the game's folder instead.",Updater.Current,r.Version)
        :AfterSwap?UiLocale.Format("This launcher ({0}) is older than the game ({1}). Close it and open it again: it then gets the new one.",Updater.Current,r.Version):LauncherOlder(r);
    /// <summary>(Windows) after an update that a launcher outside the game's folder ran: the folder's own, new now, goes on (OpenSmash.Core/LauncherCopy.cs)</summary>
    bool LeavesToFolder(Project p)
    {
        if(p.Platform!=DesktopPlatform.Windows||!_backgroundActions||InstallsLauncher(p)||LauncherCopy.NewerIn(p.Root,Updater.Current) is not {} newer)return false;
        try{WindowsStart.StartOther(newer,["--project",p.Root]);return true;}
        catch(Exception error){Updater.Log(p.Root,"the newer launcher in the game's folder did not start: "+error.Message);return false;}
    }
    static string LauncherPage(Release r)=>r.Page is{Length:>0} page?page:"https://github.com/"+Releases.Repo+"/releases";
    static string LauncherElsewhere(Release r)=>UiLocale.Format("This launcher ({0}) is older than the game ({1}) and can't replace itself where it is. Get the new one from its page.",Updater.Current,r.Version);
    /// <summary>said, with the page of the release a button away (an address does not fit in the box)</summary>
    void SayWithPage(string title,string body,string page)=>Surface.Confirm(title,body,()=>Surface.OpenOrSay(page),"Open in browser","Close");
    /// <summary>(not Windows) the release whose game is in this folder while this launcher is an older one, as Play says it; or null</summary>
    async Task<Release?> GameWithoutLauncher(Project p)
    {
        if(p.Platform==DesktopPlatform.Windows||!_backgroundActions||Updater.DevCopy(p.Root)||UpdateChannel(p)=="main")return null;
        return await(_staleRelease??=LatestRelease(p)) is {} r&&StaleGame.Check(Updater.Current,r.Version,r.Commit,Updater.InstalledCommit(p.Root),null) is {Reason:"launcher_older"}?r:null;
    }
    /// <summary>(not Windows) the folder has another launcher already, and only this one is still the old one (the setup, run in a terminal meanwhile)</summary>
    bool LauncherHere(Project p)=>p.Platform!=DesktopPlatform.Windows&&_launcherAtStart.Length>0&&OwnLauncher(p)&&LauncherStamp() is {Length:>0} now&&now!=_launcherAtStart;
    /// <summary>(not Windows) only the launcher is missing: it is taken, and nothing of the game is touched</summary>
    async Task TakeMissedLauncher(Project p,Release release)
    {
        BeginUpdateWork();Surface.SetWorkStep("Updating OpenSmash");Surface.OperationRunning=true;Surface.SetUpdateResult("updating","Updating OpenSmash...");
        bool taken=false;
        using(WorksAlone())
        try{taken=await TakeLauncher(p,release);}
        finally{_updateBusy=false;Surface.OperationRunning=false;Surface.InvalidateVisual();if(taken)Close();}
        if(taken||_closed)return;
        await CheckUpdates();
        if(!_closed)SayWithPage("The launcher was not updated",UiLocale.Text(_launcherTrouble)+"\n\n"+UiLocale.Text("The game can be played as it is. The launcher tries again the next time it is opened, or get it from its page."),LauncherPage(release));
    }
    static void StartReplaced(Project p)
    {
        if(p.Platform!=DesktopPlatform.Windows)
        {
            try{UnixLauncher.Start(p.Root,Mac(p));}
            catch(Exception refused){Updater.Log(p.Root,"the new launcher did not start ("+refused.Message+"); old one "+(UnixLauncher.RestoreOld(p.Root,Mac(p))?"put back":"NOT put back"));throw;}
            return;
        }
        try{Updater.StartUpdated();}
        catch(Exception blocked)
        {   // (Smart App Control refuses a program it does not know: the one that Windows lets run is put back)
            Updater.Log(p.Root,"the new launcher did not start ("+blocked.Message+"); old one "+(Updater.RestoreOld()?"put back":"NOT put back"));
            throw;
        }
    }
}
