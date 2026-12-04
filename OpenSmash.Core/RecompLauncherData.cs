// SPDX-License-Identifier: GPL-3.0-or-later
// RecompLauncher (recomplauncher.json) starts OpenSmash.exe with RECOMPLAUNCHER=1 and RECOMPLAUNCHER_DATA, the game's {data}
// folder, and moves, backs up and uninstalls only {install} and {data} (its docs/DEVELOPERS.md, "Where your game writes").
// Under it, what the launchers keep per user (%LOCALAPPDATA%\OpenSmash, ~/.local/share/OpenSmash) goes in {data}, and their
// caches and temporary files in {data}/cache. Without both variables nothing changes. The game's own files under {install}
// (save, miis, build, dump) stay where they are. Nothing is moved or copied from the old places.
using System;
using System.IO;

namespace OpenSmash.Core
{
    public static class RecompLauncherData
    {
        /// <summary>{data} when RecompLauncher started this program (RECOMPLAUNCHER=1 and RECOMPLAUNCHER_DATA set), else null</summary>
        public static string Folder(Func<string, string> env = null)
        {
            env ??= Environment.GetEnvironmentVariable;
            if (env("RECOMPLAUNCHER")?.Trim() != "1") return null;
            string data = env("RECOMPLAUNCHER_DATA")?.Trim();
            if (string.IsNullOrEmpty(data)) return null;
            try { return Path.GetFullPath(data); } catch { return null; }
        }

        /// <summary>{data}/cache under RecompLauncher (backups and cloud saves leave it out), else null</summary>
        public static string CacheFolder(Func<string, string> env = null) => Folder(env) is { } data ? Path.Combine(data, "cache") : null;

        /// <summary>the per-user OpenSmash folder: OPENSMASH_SETTINGS_DIR when set, {data} under RecompLauncher, else the user's local
        /// application data's OpenSmash folder (null when there is none)</summary>
        public static string SettingsFolder(Func<string, string> env = null)
        {
            env ??= Environment.GetEnvironmentVariable;
            string dir = env("OPENSMASH_SETTINGS_DIR");
            if (!string.IsNullOrEmpty(dir)) return dir;
            return Folder(env) ?? LocalOpenSmash();
        }

        /// <summary>where the launchers' caches go: OPENSMASH_SETTINGS_DIR when set, {data}/cache under RecompLauncher, else the
        /// user's local application data's OpenSmash folder (null when there is none)</summary>
        public static string CacheRoot(Func<string, string> env = null)
        {
            env ??= Environment.GetEnvironmentVariable;
            string dir = env("OPENSMASH_SETTINGS_DIR");
            if (!string.IsNullOrEmpty(dir)) return dir;
            return CacheFolder(env) ?? LocalOpenSmash();
        }

        static string LocalOpenSmash()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrEmpty(local) ? null : Path.Combine(local, "OpenSmash");
        }

        /// <summary>Under RecompLauncher: TEMP, TMP and TMPDIR point to {data}/cache/temp for this program and everything it starts
        /// (Path.GetTempPath follows them). Returns that folder, or null when not under RecompLauncher (nothing changed).</summary>
        public static string UseOwnTemp()
        {
            if (CacheFolder() is not { } cache) return null;
            string temp = Path.Combine(cache, "temp");
            try { Directory.CreateDirectory(temp); } catch { return null; }
            foreach (string name in new[] { "TEMP", "TMP", "TMPDIR" }) Environment.SetEnvironmentVariable(name, temp);
            return temp;
        }
    }
}
