using OpenSmash.Core;
namespace OpenSmash;
// Windows: this launcher is the install's OpenSmash.exe, and it is replaced as OpenSmash.exe always was. A release's new
// launcher comes first; it is started with --updated and goes on with the game's files. A program whose file was replaced
// can fail on a part it has not loaded yet, so it closes right after, and the installer is told to leave the file alone.
public sealed partial class MainWindow
{
    static bool InstallsLauncher(Project p)=>Commands.IsInstallsLauncher(p,Environment.ProcessPath);
    /// <summary>started by the launcher it replaced: the update that was begun goes on, and no launcher is taken a second time</summary>
    static bool AfterSwap=>Program.Arguments.Contains("--updated",StringComparer.OrdinalIgnoreCase);

    /// <summary>the launcher of before (OpenSmash.exe.old) goes only now that this one has shown its first page: one that cannot open its
    /// window on this PC leaves it beside it</summary>
    void DropOldLauncher(){if(OperatingSystem.IsWindows()&&!_updateBusy)Updater.CleanUp();}

    /// <summary>the release whose launcher is newer than this one, or null (this is not the install's own, a git checkout, main)</summary>
    async Task<Release?> NewerLauncher(Project p)
    {
        if(!_backgroundActions||AfterSwap||!InstallsLauncher(p)||Updater.DevCopy(p.Root)||UpdateChannel(p)=="main")return null;
        return await LatestRelease(p) is {} release&&Updater.LauncherOutdated(release)?release:null;
    }
    /// <summary>true: the release's launcher is in place and starting, and this one must close</summary>
    async Task<bool> ReplaceLauncher(Project p)
    {
        if(await NewerLauncher(p) is not {} release)return false;
        try
        {
            await Updater.ReplaceLauncherAsync(release);
            Updater.Log(p.Root,"launcher replaced by "+release.Version);
            StartReplaced(p);
            return true;
        }
        catch(Exception error)
        {   // (the game's update goes on with this one; the next check offers the launcher again)
            Updater.Log(p.Root,"launcher not replaced: "+error.Message);
            ReportUpdateStop(p,error,"launcher");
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
    static void StartReplaced(Project p)
    {
        try{Updater.StartUpdated();}
        catch(Exception blocked)
        {   // (Smart App Control refuses a program it does not know: the one that Windows lets run is put back)
            Updater.Log(p.Root,"the new launcher did not start ("+blocked.Message+"); old one "+(Updater.RestoreOld()?"put back":"NOT put back"));
            throw;
        }
    }
}
