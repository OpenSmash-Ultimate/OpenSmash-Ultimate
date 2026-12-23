using System.Diagnostics;
using OpenSmash.Core;

namespace OpenSmash.Launcher2.Services;

/// <summary>
/// The install's OpenSmash version: the version of its OpenSmash.exe (the release's launcher, which the update replaces).
/// Launcher2 is not that program yet, and a local build of it is 0.0.0-dev, so the strip, Report a problem and the
/// game's Esc menu (OPENSMASH_LAUNCHER_VERSION) show the install's version; without an OpenSmash.exe, this program's.
/// </summary>
internal static class InstallVersion
{
    /// <summary>OpenSmash.exe's version; 0.0.0 when there is none.</summary>
    public static SemVer Installed(string root)
    {
        try
        {
            string exe = Path.Combine(root, "OpenSmash.exe");
            if (File.Exists(exe) && SemVer.TryParse(FileVersionInfo.GetVersionInfo(exe).ProductVersion?.Split('+')[0], out var v)) return v;
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException) { }
        return new SemVer();
    }

    /// <summary>The version to show: OpenSmash.exe's, or this program's when the install has none.</summary>
    public static string Text(string root)
    {
        var v = Installed(root);
        return v.Major == 0 && v.Minor == 0 && v.Patch == 0 ? VersionInfo.Launcher : v.ToString();
    }
}
