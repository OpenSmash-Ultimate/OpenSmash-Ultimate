using System.Text;
using System.Text.RegularExpressions;
namespace OpenSmash.Core;

/// <summary>(Windows) an install whose tools/install_opensmash.ps1 is too old to bring it up to date by itself: one from before
/// OpenSmash-Ultimate has no -UpdateOnly (#418), 0.5.7's unpacks past Windows' 260 characters, 0.5.9's stops at an antivirus. It
/// is replaced first, by the one of the commit the update goes to, as the earlier Windows launcher did (LauncherForm.cs).</summary>
public static class OldInstaller
{
    /// <summary>the $InstallerRevision an update needs; raised with it when a fix has to count from the very next update</summary>
    public const int MinRevision = 2;

    public static bool TakesUpdateOnly(string text) => Regex.IsMatch(text, @"\[switch\]\s*\$UpdateOnly\b", RegexOptions.IgnoreCase);
    public static int Revision(string text) =>
        Regex.Match(text, @"^\s*\$InstallerRevision\s*=\s*(\d+)", RegexOptions.Multiline | RegexOptions.IgnoreCase) is { Success: true } m && int.TryParse(m.Groups[1].Value, out int n) ? n : 0;
    public static bool Outdated(string text) => !TakesUpdateOnly(text) || !Regex.IsMatch(text, @"function\s+Expand-ZipShort\b", RegexOptions.IgnoreCase) || Revision(text) < MinRevision;

    /// <summary>fetch: the installer of the commit that the update goes to. It is looked at before it takes the old one's place.
    /// Not to be had: the old one stays where it can still do an update, else this throws. One that is gone (an antivirus; PowerShell's
    /// "exit -196608" was all that was said) is fetched too: the update then gets the other files that are missing.</summary>
    public static async Task Refresh(Project project, Func<Task<byte[]>> fetch)
    {
        string script = project.Installer;
        if (Directory.Exists(project.PathIn(".git")) || File.Exists(project.PathIn(".git"))) return;
        bool gone = !File.Exists(script);
        string text = gone ? "" : await File.ReadAllTextAsync(script);
        if (!gone && !Outdated(text)) return;
        try
        {
            byte[] body = await fetch();
            string now = Encoding.UTF8.GetString(body);
            if (!TakesUpdateOnly(now) || !now.Contains("$RepoName = 'OpenSmash-Ultimate'")) throw new InvalidOperationException("The installer GitHub sent is not the one expected; nothing was changed.");
            Directory.CreateDirectory(Path.GetDirectoryName(script)!);
            await File.WriteAllBytesAsync(script + ".new", body);
            File.Move(script + ".new", script, true);
            Updater.Log(project.Root, gone ? "update: the installer was missing and was downloaded again" : "update: the older installer (revision " + Revision(text) + ") was replaced first");
        }
        catch (Exception error) when (TakesUpdateOnly(text)) { Updater.Log(project.Root, "update: the old installer kept (" + error.Message + ")"); }
    }

    /// <summary>whether tools/linux/install_linux.py (the Mac's update step too) reads OPENSMASH_UPDATE_COMMIT (0.5.6 on)</summary>
    public static bool TakesCommit(string text) => text.Contains("OPENSMASH_UPDATE_COMMIT", StringComparison.Ordinal);

    /// <summary>(macOS) whether this folder's set-up knows --no-launcher (0.6.4 on). An older one stops at once at a word it does not know;
    /// without it, it makes its shortcut.</summary>
    public static bool TakesNoLauncher(Project project) => MacSetupKnows(project, "--no-launcher");
    /// <summary>(macOS) the same for --keep-launcher (0.6.4's final version on)</summary>
    public static bool TakesKeepLauncher(Project project) => MacSetupKnows(project, "--keep-launcher");
    static bool MacSetupKnows(Project project, string option)
    {
        string script = project.PathIn("tools", "mac", "install_mac.py");
        return !File.Exists(script) || File.ReadAllText(script).Contains(option, StringComparison.Ordinal);
    }

    /// <summary>whether the set-up of this folder can be brought to a commit. Linux: always, SourcesFirst does it for an older installer.
    /// macOS: from 0.5.6 on; an older folder's set-up is as before. Windows: its installer is told by Updater.ForInstallerAsync.</summary>
    public static bool GoesToCommit(Project project)
    {
        string script = project.PathIn("tools", "linux", "install_linux.py");
        return project.Platform == DesktopPlatform.Linux || project.Platform == DesktopPlatform.MacOS && File.Exists(script) && TakesCommit(File.ReadAllText(script));
    }

    /// <summary>(Linux) whether the folder's set-up is older than the build kit (0.6.4-rc.5). On a system that comes as an image (SteamOS,
    /// Bazzite) its tools/linux/container.sh decides about a container before anything is brought up to date, and 0.6.3's stops there,
    /// under a launcher, for want of a terminal: a folder of 0.6.3 whose game was never built could not be set up any more. By the
    /// installer, which an update writes last.</summary>
    public static bool BeforeKit(Project project)
    {
        string script = project.PathIn("tools", "linux", "install_linux.py");
        return project.Platform == DesktopPlatform.Linux && File.Exists(script) && !File.ReadAllText(script).Contains("--check-kit", StringComparison.Ordinal);
    }

    /// <summary>(Linux) what brings the folder to commit before its own installer runs, when that one is too old to be told which, or,
    /// for a set-up, BeforeKit (Layout/linux/sources.sh); null where there is nothing to do.</summary>
    public static Command? SourcesFirst(Project project, string commit, bool setup = false)
    {
        string script = project.PathIn("tools", "linux", "install_linux.py");
        if (project.Platform != DesktopPlatform.Linux || !File.Exists(script) || TakesCommit(File.ReadAllText(script)) && !(setup && BeforeKit(project))) return null;
        return Straight(project, commit);
    }

    /// <summary>(Linux, macOS) the files of commit downloaded and put in place by the folder's own update code, without a question to GitHub's
    /// API first (Layout/linux/sources.sh); null where there is nothing to do: Windows' installer asks none that it needs.</summary>
    public static Command? Straight(Project project, string commit)
    {
        if (project.Platform == DesktopPlatform.Windows || !File.Exists(project.PathIn("tools", "linux", "install_linux.py"))
            || Directory.Exists(project.PathIn(".git")) || File.Exists(project.PathIn(".git"))
            || Updater.InstalledCommit(project.Root) is not { } have || have == commit) return null;
        using var text = new StreamReader(typeof(OldInstaller).Assembly.GetManifestResourceStream("layout.linux.sources.sh")!);
        return new("/bin/bash", ["-c", text.ReadToEnd(), "opensmash", commit], project.Root);
    }
}
