// SPDX-License-Identifier: GPL-3.0-or-later
// Under RecompLauncher (RECOMPLAUNCHER=1 and RECOMPLAUNCHER_DATA) the launchers write only in the game's folder: per-user
// files in {data}, caches and temporary files in {data}/cache (OpenSmash.Core RecompLauncherData.cs). Without it, as before.
using System;
using System.Collections.Generic;
using System.IO;
using OpenSmash.Core;

static class RecompLauncherChecks
{
    public static void Run(Action<bool, string> check)
    {
        string data = Path.Combine(Path.GetTempPath(), "os-core-recompdata-" + Guid.NewGuid().ToString("N"));
        Func<string, string> Env(params string[] pairs)
        {
            var d = new Dictionary<string, string>();
            for (int i = 0; i + 1 < pairs.Length; i += 2) d[pairs[i]] = pairs[i + 1];
            return n => d.TryGetValue(n, out string v) ? v : null;
        }
        string local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenSmash");

        var outside = Env();
        check(RecompLauncherData.Folder(outside) == null && RecompLauncherData.CacheFolder(outside) == null, "recomplauncher: no {data} without the launcher");
        check(RecompLauncherData.SettingsFolder(outside) == local && RecompLauncherData.CacheRoot(outside) == local, "recomplauncher: without it, %LOCALAPPDATA%\\OpenSmash as before");
        check(RecompLauncherData.Folder(Env("RECOMPLAUNCHER_DATA", data)) == null, "recomplauncher: RECOMPLAUNCHER_DATA alone changes nothing");
        check(RecompLauncherData.Folder(Env("RECOMPLAUNCHER", "1")) == null && RecompLauncherData.Folder(Env("RECOMPLAUNCHER", "1", "RECOMPLAUNCHER_DATA", " ")) == null,
              "recomplauncher: RECOMPLAUNCHER=1 without a data folder changes nothing");

        var under = Env("RECOMPLAUNCHER", "1", "RECOMPLAUNCHER_DATA", data);
        check(RecompLauncherData.Folder(under) == Path.GetFullPath(data), "recomplauncher: {data} is RECOMPLAUNCHER_DATA");
        check(RecompLauncherData.CacheFolder(under) == Path.Combine(Path.GetFullPath(data), "cache"), "recomplauncher: caches in {data}/cache");
        check(RecompLauncherData.SettingsFolder(under) == Path.GetFullPath(data), "recomplauncher: per-user files in {data}");
        check(RecompLauncherData.CacheRoot(under) == Path.Combine(Path.GetFullPath(data), "cache"), "recomplauncher: the icon cache's root in {data}/cache");
        var both = Env("RECOMPLAUNCHER", "1", "RECOMPLAUNCHER_DATA", data, "OPENSMASH_SETTINGS_DIR", "elsewhere");
        check(RecompLauncherData.SettingsFolder(both) == "elsewhere" && RecompLauncherData.CacheRoot(both) == "elsewhere", "recomplauncher: OPENSMASH_SETTINGS_DIR still wins");

        // the process's own: the setup reports' file, the fighter icons and temp follow the variables
        string[] names = { "RECOMPLAUNCHER", "RECOMPLAUNCHER_DATA", "OPENSMASH_SETTINGS_DIR", Fighters.CacheVariable, "TEMP", "TMP", "TMPDIR" };
        var was = new Dictionary<string, string>();
        foreach (string n in names) was[n] = Environment.GetEnvironmentVariable(n);
        try
        {
            foreach (string n in names) Environment.SetEnvironmentVariable(n, null);
            foreach (string n in new[] { "TEMP", "TMP", "TMPDIR" }) Environment.SetEnvironmentVariable(n, was[n]);
            check(RecompLauncherData.UseOwnTemp() == null && Environment.GetEnvironmentVariable("TEMP") == was["TEMP"], "recomplauncher: temp untouched without it");
            check(SetupReport.SentFile() == Path.Combine(local, "setup_reports_sent.txt"), "recomplauncher: setup reports' file where it was without it");
            Environment.SetEnvironmentVariable("RECOMPLAUNCHER", "1");
            Environment.SetEnvironmentVariable("RECOMPLAUNCHER_DATA", data);
            string full = Path.GetFullPath(data);
            check(SetupReport.SentFile() == Path.Combine(full, "setup_reports_sent.txt"), "recomplauncher: setup reports' file in {data}");
            check(Fighters.IconCacheDir() == Path.Combine(full, "cache", "fighter-icons"), "recomplauncher: fighter icons in {data}/cache");
            string temp = RecompLauncherData.UseOwnTemp();
            check(temp == Path.Combine(full, "cache", "temp") && Directory.Exists(temp), "recomplauncher: its temp folder made in {data}/cache");
            check(Environment.GetEnvironmentVariable("TEMP") == temp && Environment.GetEnvironmentVariable("TMP") == temp && Environment.GetEnvironmentVariable("TMPDIR") == temp,
                  "recomplauncher: TEMP, TMP and TMPDIR for what the launcher starts");
            check(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) == temp, "recomplauncher: Path.GetTempPath follows");
        }
        finally
        {
            foreach (string n in names) Environment.SetEnvironmentVariable(n, was[n]);
            try { Directory.Delete(data, true); } catch { }
        }
    }
}
