// SPDX-License-Identifier: GPL-3.0-or-later
// (Windows) A launcher that is not the one in the game's folder: the OpenSmash.exe that was downloaded, still in Downloads or
// on the desktop, and opened from there every time. Until 0.6.3 an update replaced both. From 0.6.4 a launcher only replaces
// itself when it is the folder's own, so the downloaded one stayed old at every release while the game went on ("launcher_older":
// 27 of 35 Windows reports of 31/12). Three things bring it back:
//  - the installer, started by such a launcher, starts the folder's new OpenSmash.exe with --replace-copy <its process>. That one
//    has no window, waits until the other has closed (a program whose file is replaced while it runs can fail on a part it has
//    not loaded yet) and puts itself in its place. Launchers of 0.6.4-0.6.7 come through here too: the installer is the update's;
//  - such a launcher, when it opens, leaves the start to the folder's one if that is newer (OpenSmash.Avalonia/WindowsStart.cs);
//  - and so it does after an update that it ran (UpdateLauncher.cs).
using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace OpenSmash.Core
{
    public static class LauncherCopy
    {
        public const string Argument = "--replace-copy";
        const string Product = "OpenSmash.Avalonia";   // (what every launcher since 0.6.4 says it is; those before replace themselves)

        /// <summary>program is root's own OpenSmash.exe (Commands.IsInstallsLauncher, for a report)</summary>
        public static bool IsOwn(string root, string program)
        {
            try { return program != null && Path.GetFullPath(program).Equals(Path.GetFullPath(Path.Combine(root, "OpenSmash.exe")), StringComparison.OrdinalIgnoreCase); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
        }

        /// <summary>the version of an OpenSmash launcher; null for any other program, and for a developer's build (0.0.0)</summary>
        public static SemVer VersionOf(string exe)
        {
            try
            {
                if (!File.Exists(exe)) return null;
                var info = FileVersionInfo.GetVersionInfo(exe);
                return info.ProductName == Product && info.CompanyName == Product && SemVer.TryParse(info.ProductVersion, out var v) && (v.Major | v.Minor | v.Patch) != 0 ? v : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
        }

        /// <summary>root's OpenSmash.exe when it is newer than me, else null; never in a git checkout</summary>
        public static string NewerIn(string root, SemVer me)
        {
            if (string.IsNullOrEmpty(root) || me == null || (me.Major | me.Minor | me.Patch) == 0 || Updater.Off || Checkout(root)) return null;
            string exe = Path.Combine(root, "OpenSmash.exe");
            return VersionOf(exe) is { } there && there > me ? exe : null;
        }

        /// <summary>whether the folder's launcher (mine) may take copy's place: an OpenSmash launcher, older, that lies in no game folder</summary>
        public static bool Replaceable(string copy, string mine)
        {
            try
            {
                if (string.IsNullOrEmpty(copy) || string.IsNullOrEmpty(mine)) return false;
                copy = Path.GetFullPath(copy); mine = Path.GetFullPath(mine);
                if (copy.Equals(mine, StringComparison.OrdinalIgnoreCase) || !Path.GetExtension(copy).Equals(".exe", StringComparison.OrdinalIgnoreCase)) return false;
                string folder = Path.GetDirectoryName(copy);
                if (Checkout(folder) || File.Exists(Path.Combine(folder, "tools", "os_mods.py"))) return false;   // (another install's own, or this one by another road)
                return VersionOf(copy) is { } old && VersionOf(mine) is { } now && now > old;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
        }

        static bool Checkout(string folder) => Directory.Exists(Path.Combine(folder, ".git")) || File.Exists(Path.Combine(folder, ".git"));

        /// <summary>mine in copy's place, whole or not at all. false: it may not be, it is in use, or its folder cannot be written to;
        /// then nothing changed and nothing is left beside it</summary>
        public static bool Replace(string copy, string mine, int tries = 10)
        {
            if (!Replaceable(copy, mine)) return false;
            string fresh = copy + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".new";
            for (int i = 1; ; i++)
            {
                try
                {
                    using (File.Open(copy, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }   // (it does not run)
                    File.Copy(mine, fresh);
                    File.Move(fresh, copy, true);
                    return true;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    try { File.Delete(fresh); } catch (Exception left) when (left is IOException or UnauthorizedAccessException) { }
                    if (i >= tries) return false;
                }
                Thread.Sleep(500);   // (just closed, or read by an antivirus)
            }
        }

        /// <summary>OpenSmash.exe --replace-copy &lt;process&gt;, started by the installer: waits for that launcher to close, a day at most</summary>
        public static void Run(string[] args)
        {
            try
            {
                int at = Array.IndexOf(args, Argument);
                if (at < 0 || at + 1 >= args.Length || !int.TryParse(args[at + 1], out int id)) return;
                string mine = Updater.ExePath, root = Path.GetDirectoryName(mine), copy;
                using var launcher = Process.GetProcessById(id);
                copy = launcher.MainModule?.FileName;
                if (!Replaceable(copy, mine)) return;
                // (an update asks twice: one waits)
                string name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(copy).ToUpperInvariant()))).Substring(0, 16);
                using var one = new Mutex(true, "Local\\OpenSmashLauncherCopy" + name, out bool first);
                if (!first) return;
                if (!launcher.WaitForExit(24 * 60 * 60 * 1000)) return;
                bool done = Replace(copy, mine);
                Updater.Log(root, done ? "the launcher outside the game's folder is " + VersionOf(mine) + " now" : "the launcher outside the game's folder stays as it was (in use, or its folder cannot be written to)");
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or NotSupportedException) { }   // (it is gone, or not ours to see)
        }
    }
}
