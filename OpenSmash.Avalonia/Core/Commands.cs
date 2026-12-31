using System.Diagnostics;

namespace OpenSmash.Core;

public sealed record Command(string Executable, IReadOnlyList<string> Arguments, string WorkingDirectory)
{
    /// <summary>(v0.5.0) variables for this command alone, over the launcher's own (the game's lobby ticket file:
    /// SSBU_ONLINE_TICKET_FILE). The game's start keeps them: GameLaunch starts from StartInfo().</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }

    public ProcessStartInfo StartInfo(bool capture = false)
    {
        // (Linux: OpenSmash set up in a container, and this launcher started outside it: its Python, the build and the
        // game go on in the container, tools/linux/container.sh, which starts them as they are when it is inside)
        string container = Path.Combine(WorkingDirectory, "tools", "linux", "container.sh");
        bool wrap = OperatingSystem.IsLinux() && File.Exists(Path.Combine(WorkingDirectory, "build", "container.txt")) && File.Exists(container)
            && !File.Exists("/run/.containerenv");
        var info = new ProcessStartInfo(wrap ? "/bin/bash" : Executable) { WorkingDirectory = WorkingDirectory,
            UseShellExecute = false, CreateNoWindow = capture,
            RedirectStandardOutput = capture, RedirectStandardError = capture,
            RedirectStandardInput = capture };
        // (the tools write UTF-8, PYTHONIOENCODING below; without this a program with windows on Windows reads the PC's old code page)
        if (capture) info.StandardOutputEncoding = info.StandardErrorEncoding = System.Text.Encoding.UTF8;
        if (wrap) foreach (string argument in new[] { container, WorkingDirectory, Executable }) info.ArgumentList.Add(argument);
        foreach (string argument in Arguments) info.ArgumentList.Add(argument);
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        info.Environment["PYTHONUNBUFFERED"] = "1";
        info.Environment[OpenSmash.Core.VersionInfo.EnvName] = OpenSmash.Core.VersionInfo.Launcher;   // (the game's Esc menu shows it)
        if (Environment != null) foreach (var entry in Environment) info.Environment[entry.Key] = entry.Value;
        return info;
    }
}

public static class Commands
{
    public static Command PythonSetup(Project p)
    {
        string module = p.Platform == DesktopPlatform.MacOS ? "install_mac" : "install_linux";
        string code = "import sys; from types import SimpleNamespace; sys.path[:0] = ['tools/mac', 'tools/linux']; "
            + "import " + module + " as installer; installer.step_python(SimpleNamespace(no_update=False, dry_run=False))";
        return new(p.Python, ["-c", code], p.Root);
    }

    /// <param name="Jobs">how many files to compile at a time, when the player set a number; 0: Auto. On Linux and the Mac none is passed then
    /// and the setup chooses by this computer's memory and processors (tools/build_game.py jobs_for_pc), as when it is started from a
    /// terminal; on Windows AutoJobs</param>
    public sealed record InstallOptions(string Game,string Keys,string Firmware,string Name,int Jobs,
        bool Shortcuts=true,bool Firewall=true,bool Shaders=true,bool Updates=true,bool AcceptLicense=true);

    /// <summary>Auto on Windows: two processors are left to the player, but for a PC with few (4 processors: 403 s of compiling with 2 at a time, 259 with 4). A build takes as long as with all of them (12 threads: 9 min 28 s),
    /// and the PC stays usable and needs less memory. Never more than 24 (the setup starts as many programs to write the C) or than the memory
    /// holds (tools/build_game.py jobs_for_pc), and 0, none is
    /// passed, on a PC with less than 8 GB: the setup compiles one file at a time there.</summary>
    public static int AutoJobs(int processors,double gb)=>Math.Round(gb)<8?0:Math.Max(1,Math.Min(Math.Min(24,Math.Max(processors-2,Math.Min(4,processors))),(int)((gb*1024-3072)/600)));

    public static Command Install(Project p,InstallOptions options)
    {
        if(p.Platform==DesktopPlatform.Windows)
        {
            var args=new List<string>{"-NoProfile","-ExecutionPolicy","Bypass","-File",p.Installer,
                "-NoWizard","-Game",options.Game,"-Keys",options.Keys,"-OnlineName",options.Name};
            int jobs=options.Jobs>0?options.Jobs:AutoJobs(Environment.ProcessorCount,GC.GetGCMemoryInfo().TotalAvailableMemoryBytes/1073741824.0);
            if(jobs>0)args.AddRange(["-Jobs",jobs.ToString()]);
            if(options.Firmware=="")args.Add("-NoFirmware");else args.AddRange(["-Firmware",options.Firmware]);
            if(options.Shortcuts)args.Add("-Shortcut");if(options.Firewall)args.Add("-Firewall");if(options.Shaders)args.Add("-Shaders");
            if(!options.Updates)args.Add("-NoUpdate");if(options.AcceptLicense)args.Add("-AcceptLicense");
            return new("powershell.exe",args,p.Root);
        }
        var unix=new List<string>{p.Platform==DesktopPlatform.MacOS?p.PathIn("tools","mac","install.sh"):p.PathIn("tools","linux","install.sh"),
            "--yes","--game",options.Game,"--keys",options.Keys,"--online-name",options.Name};
        if(options.Jobs>0)unix.AddRange(["--jobs",options.Jobs.ToString()]);
        if(p.Platform==DesktopPlatform.MacOS){unix.Add("--no-wizard");if(!options.Shortcuts&&OldInstaller.TakesNoLauncher(p))unix.Add("--no-launcher");}
        if(options.Firmware=="")unix.Add("--no-firmware");else unix.AddRange(["--firmware",options.Firmware]);
        if(!options.Updates)unix.Add("--no-update");
        return new("/bin/bash",unix,p.Root);
    }
    /// <summary>(Linux and macOS) the game built again after an update, with the folders and answers of before. --keep-launcher: Play SSBU
    /// in the Applications folder and on the Desktop is made anew only where it still is; the update brought it back to players who had said
    /// no to it, or had thrown it away</summary>
    public static Command BuildAfterUpdate(Project p,IEnumerable<string>? folders=null)
    {
        var args=new List<string>{p.PathIn("tools",p.Platform==DesktopPlatform.MacOS?"mac":"linux","install.sh"),"--yes","--no-update"};
        if(p.Platform==DesktopPlatform.MacOS){args.Add("--no-wizard");if(OldInstaller.TakesKeepLauncher(p))args.Add("--keep-launcher");}
        if(folders!=null)args.AddRange(folders);   // (one the update stopped for want of: --game or --keys)
        return new("/bin/bash",args,p.Root);
    }
    /// <summary>(Windows) this program is the install's own OpenSmash.exe</summary>
    public static bool IsInstallsLauncher(Project p,string? program)=>p.Platform==DesktopPlatform.Windows&&program!=null
        &&Path.GetFullPath(program).Equals(Path.GetFullPath(p.PathIn("OpenSmash.exe")),StringComparison.OrdinalIgnoreCase);
    public static IReadOnlyDictionary<string,string> GuiEnvironment(Project p,bool shortcuts=false,bool firewall=false,bool shadersNext=false)
    {
        var values=new Dictionary<string,string>{{"SSBU_GUI_INSTALL","1"},{"SSBU_GUI_SHORTCUTS",shortcuts?"1":"0"},{"SSBU_GUI_FIREWALL",firewall?"1":"0"}};
        if(IsInstallsLauncher(p,Environment.ProcessPath))values["OPENSMASH_LAUNCHER_REBUILDS"]="1";   // (the installer leaves OpenSmash.exe to it while it runs: UpdateLauncher.cs)
        string askpass=p.PathIn("tools","linux","askpass.sh");
        if(p.Platform==DesktopPlatform.Linux&&shadersNext)values["SSBU_SHADERS_EARLY"]="1";   // (build_linux.py early_shaders: begun beside the compile)
        if(p.Platform==DesktopPlatform.Linux)values["SSBU_CONTAINER_GUI"]="1";   // (container.sh asks with a "CONTAINER?" line: ContainerQuestion.cs)
        if(p.Platform==DesktopPlatform.Linux&&File.Exists(askpass))values["SUDO_ASKPASS"]=askpass;
        return values;
    }
    public static readonly string[] ClearedGameVariables = ["SSBU_NET_BACKEND", "SSBU_DATA_ROOT", "SSBU_INPUT", "SSBU_RENDERER",
        "SSBU_NET_HOST", "SSBU_NET_RELAY", "SSBU_NET_BIND", "SSBU_NET_ROOM", "SSBU_NET_NAME", "SSBU_NET_DIRECT", "SSBU_NET_PORT", "SSBU_PRIVATE_PLAY"];

    public static Command Play(Project project, bool online) => project.Platform switch
    {
        DesktopPlatform.Windows => new(project.GameExecutable,
            online ? ["dump/modules", "--status", "30", "--online"] : ["dump/modules", "--status", "30"], project.Root),
        DesktopPlatform.MacOS => new("/bin/bash", [project.PathIn("tools", "mac", "launch.sh"), "--gui", online ? "play" : "offline"], project.Root),
        _ => new("/bin/bash", [online ? project.PathIn("tools","linux","play.sh") : project.PathIn("launchers", "play-ssbu-offline.sh")], project.Root)
    };

    public static Command Mods(Project p) => new(p.Python,
        [p.PathIn("tools", "modmanager", "server.py"), "--tree", p.Root], p.Root);

    public static void OpenPath(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
}
