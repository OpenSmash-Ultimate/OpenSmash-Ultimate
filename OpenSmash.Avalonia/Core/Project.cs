namespace OpenSmash.Core;

public enum DesktopPlatform { Windows, MacOS, Linux }

public sealed class Project
{
    public string Root { get; }
    public DesktopPlatform Platform { get; }
    public static DesktopPlatform CurrentPlatform => OperatingSystem.IsWindows() ? DesktopPlatform.Windows
        : OperatingSystem.IsMacOS() ? DesktopPlatform.MacOS : DesktopPlatform.Linux;

    public Project(string root, DesktopPlatform platform)
    {
        Root = Path.GetFullPath(root);
        Platform = platform;
        if (!IsProject(Root)) throw new ArgumentException("Choose the OpenSmash project folder containing tools and runtime.");
    }

    public static bool IsProject(string path) => Directory.Exists(Path.Combine(path, "runtime"))
        && File.Exists(Path.Combine(path, "tools", "os_mods.py"));

    public static string? AtLauncherLocation(string directory)
    {
        var location=new DirectoryInfo(Path.GetFullPath(directory));
        // macOS distributes one .app item: its executable lives two levels inside it, the files of .NET in Contents/Resources/app.
        if(location.Name=="app"&&location.Parent is {Name:"Resources",Parent.Name:"Contents"})location=location.Parent;
        if(location.Name is "MacOS" or "Resources"&&location.Parent?.Name=="Contents"&&location.Parent.Parent is {} app&&app.Name.EndsWith(".app",StringComparison.OrdinalIgnoreCase))
            location=app.Parent!;
        return IsProject(location.FullName)?location.FullName:null;
    }

    public string PathIn(params string[] parts) => Path.Combine(new[] { Root }.Concat(parts).ToArray());
    // The Windows setup; a copy from before the rename has it as install_windowsmash.ps1 (the same installer).
    public string Installer => InstallerIn(Root);
    public static string InstallerIn(string root)
    {
        string now = Path.Combine(root, "tools", "install_opensmash.ps1"), old = Path.Combine(root, "tools", "install_windowsmash.ps1");
        return File.Exists(now) || !File.Exists(old) ? now : old;
    }
    public string GameExecutable => Platform switch
    {
        DesktopPlatform.Windows => PathIn("build", "ssbu.exe"),
        DesktopPlatform.MacOS => File.Exists(PathIn("build-mac", "OpenSmash.app", "Contents", "MacOS", "ssbu")) || !File.Exists(PathIn("build-mac", "WindowSmash.app", "Contents", "MacOS", "ssbu"))
            ? PathIn("build-mac", "OpenSmash.app", "Contents", "MacOS", "ssbu")
            : PathIn("build-mac", "WindowSmash.app", "Contents", "MacOS", "ssbu"),   // (built before the rename, until the next build)
        _ => PathIn("build-linux", "ssbu")
    };
    public bool IsBuilt => File.Exists(GameExecutable) && ChosenFolders.Size(new(GameExecutable)) > 0;   // (0 bytes, as a full disk or a power cut leaves it: no game)

    // Mirrors runtime/config_folder.h, including the lobby file's migration exception.
    public string ConfigFile(string name) => ConfigFile(Root, name);
    public static string ConfigFile(string root, string name)
    {
        if (!ConfigNames.Contains(name)) throw new ArgumentException("Unknown configuration file.");
        string migrated = Path.Combine(root, "config", name);
        return File.Exists(Path.Combine(root, "config", "version.ini"))
            && (name != "online_server.txt" || File.Exists(migrated)) ? migrated : Path.Combine(root, name);
    }
    // The folder of the game program, where the online files (discord.txt, the Discord SDK) are put beside it.
    public static string GameDirectory(string root) => Path.GetDirectoryName(new Project(root, CurrentPlatform).GameExecutable)!;

    public static readonly string[] ConfigNames =
        ["display.ini", "controllers.ini", "online_name.txt", "online_server.txt", "online_direct.txt", "online_rooms_relay.txt", "online_delay.txt", "online_max_ping.txt", "launcher.ini", "join_code.txt", "upnp_warn_off.txt", "notices_seen.txt", "news_read.txt", "no_controller_ok.txt"];

    public string Python
    {
        get
        {
            string ready=PathIn("deps","venv",".opensmash-ready"),own=PathIn("deps","venv","Scripts","python.exe");
            if(Platform==DesktopPlatform.Windows&&File.Exists(ready)&&File.Exists(own))return own;
            string[] candidates = Platform == DesktopPlatform.Windows
                ? [PathIn("deps", "python", "python.exe"), PathIn("deps", "venv", "Scripts", "python.exe"), PathIn(".venv", "Scripts", "python.exe")]
                : [PathIn("deps", "venv", "bin", "python3"), PathIn(".venv", "bin", "python3"), PathIn("deps", "python", "bin", "python3")];
            string configured = PathIn("build", "python_path.txt");
            if (File.Exists(configured)) candidates = candidates.Prepend(File.ReadAllText(configured).Trim().Trim('"')).ToArray();
            return candidates.FirstOrDefault(File.Exists) ?? (Platform == DesktopPlatform.Windows ? "python" : "python3");
        }
    }
}
