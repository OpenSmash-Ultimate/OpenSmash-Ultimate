// SPDX-License-Identifier: GPL-3.0-or-later
// SSBU Arena's install on this PC (the hand-off contract, section 2) and the setup's command line (3.1):
// - where: %LOCALAPPDATA%\SSBU Arena\install_path.txt (SSBU Arena writes it at every start and at the end of a hand-off setup:
//   ArenaEdition.Find), else the install the last setup started from here ended in (<cache>\install_dir.txt);
// - which version: the file version of SSBU-Arena.exe (0.2.80.0 for 0.2.80). Only an exe of 0.2.80 or later is asked
//   --os-status (an older one answers it with its window): one JSON line, about a second, exit 0 installed / 40 not installed.
// On macOS and Linux (docs/ARENA.md, 10) the install's program is the script SSBU-Arena, which has no file version (--os-status says
// it), and the setup's the release's tools/arena_cli/arena.py, run with OpenSmash's own Python.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSmash.Core.Arena
{
    /// <summary>how the setup is run (SSBU-Arena.exe's options; defaults = SSBU Arena's)</summary>
    public sealed class ArenaSetupOptions
    {
        /// <summary>compiler processes, 1-64; 0 = SSBU Arena decides from the PC's RAM and threads</summary>
        public int Jobs;
        /// <summary>low (below normal: OpenSmash stays playable during the build), idle or normal</summary>
        public string Priority = "low";
        /// <summary>A (the generated C removed after each build, about 3.8 GB less) or none</summary>
        public string Cleanup = "A";
    }

    public static class ArenaInstall
    {
        public const string ExeName = ArenaReleases.ExeName;
        static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(30);

        /// <summary>the install's SSBU-Arena.exe: install_path.txt's, else the one remembered in rememberedFile; null = none</summary>
        public static string Find(string installPathFile, string rememberedFile, bool windows = true)
        {
            string exe = ArenaEdition.Find(installPathFile ?? ArenaEdition.PathFile, windows);
            if (exe != null) return exe;
            try
            {
                if (rememberedFile == null || !File.Exists(rememberedFile)) return null;
                string dir = (File.ReadLines(rememberedFile, Encoding.UTF8).FirstOrDefault() ?? "").Trim();
                if (dir == "" || !Path.IsPathRooted(dir)) return null;
                string e = Path.Combine(dir, windows ? ExeName : ArenaEdition.CliName);
                return File.Exists(e) ? Path.GetFullPath(e) : null;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is NotSupportedException) { return null; }
        }

        /// <summary>the install folder a finished setup ended in, kept for Find (SSBU Arena's install_path.txt says it too)</summary>
        public static void Remember(string rememberedFile, string installDir)
        {
            if (rememberedFile == null || string.IsNullOrEmpty(installDir)) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(rememberedFile));
                File.WriteAllText(rememberedFile, installDir + "\r\n", new UTF8Encoding(false));
            }
            catch { }
        }

        /// <summary>SSBU-Arena.exe's file version (Windows file properties), or null</summary>
        public static SemVer FileVersion(string exe)
        {
            try { return File.Exists(exe) && SemVer.TryParse(FileVersionInfo.GetVersionInfo(exe).FileVersion, out var v) ? v : null; }
            catch { return null; }
        }

        /// <summary>the environment variable that names OpenSmash's own Python (the script SSBU-Arena, and a .py given to StartInfo)</summary>
        public const string PythonVariable = "SSBU_ARENA_PYTHON";

        /// <summary>a ProcessStartInfo for SSBU-Arena.exe with no window, its output read here, the arguments each in its own quotes</summary>
        public static ProcessStartInfo StartInfo(string exe, IEnumerable<string> args, IDictionary<string, string> env = null)
        {
            bool py = exe.EndsWith(".py", StringComparison.Ordinal);
            if (py) args = new[] { "-B", exe }.Concat(args);
            var psi = new ProcessStartInfo(!py ? exe : env != null && env.TryGetValue(PythonVariable, out string p) ? p : "python3")
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(exe)),
                RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (string a in args) psi.ArgumentList.Add(a);
            if (env != null) foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;
            return psi;
        }

        /// <summary>--os-status of exe: its status line (null when it printed none, did not end within 30 s or did not start;
        /// why says it)</summary>
        public static async Task<(ArenaLine Status, string Why)> StatusAsync(string exe, IDictionary<string, string> env = null, CancellationToken cancel = default)
        {
            Process p;
            try { p = Process.Start(StartInfo(exe, new[] { "--os-status" }, env)); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is InvalidOperationException || e is IOException) { return (null, "SSBU-Arena.exe did not start: " + e.Message); }
            using (p)
            {
                var err = p.StandardError.ReadToEndAsync();
                var outp = p.StandardOutput.ReadToEndAsync();
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                cts.CancelAfter(StatusTimeout);
                try { await p.WaitForExitAsync(cts.Token); }
                catch (OperationCanceledException)
                {
                    try { p.Kill(true); } catch { }
                    return (null, "SSBU-Arena.exe --os-status did not answer within " + StatusTimeout.TotalSeconds + " s");
                }
                string text = await outp;
                var line = text.Split('\n').Select(ArenaLine.Parse).LastOrDefault(l => l != null && (l.Ev == "status" || l.Ev == "error"));
                if (line?.Ev == "status") return (line, null);
                return (null, line?.Msg ?? "SSBU-Arena.exe --os-status printed no status (exit code " + p.ExitCode + ")");
            }
        }

        /// <summary>the setup's arguments: --setup-from-opensmash "&lt;OpenSmash folder&gt;" --no-ui --status-file ... (always
        /// --no-ui: never a message box)</summary>
        public static List<string> SetupArgs(string openSmashRoot, string statusFile, string installDir = null, ArenaSetupOptions o = null)
        {
            o ??= new ArenaSetupOptions();
            var a = new List<string> { "--setup-from-opensmash", Path.GetFullPath(openSmashRoot).TrimEnd('\\', '/'), "--no-ui" };
            if (statusFile != null) { a.Add("--status-file"); a.Add(statusFile); }
            if (!string.IsNullOrWhiteSpace(installDir)) { a.Add("--install-dir"); a.Add(Path.GetFullPath(installDir).TrimEnd('\\', '/')); }
            if (o.Jobs >= 1 && o.Jobs <= 64) { a.Add("--jobs"); a.Add(o.Jobs.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
            string pr = (o.Priority ?? "low").Trim().ToLowerInvariant();
            if (pr != "low" && (pr == "idle" || pr == "normal")) { a.Add("--priority"); a.Add(pr); }
            if (string.Equals(o.Cleanup, "none", StringComparison.OrdinalIgnoreCase)) { a.Add("--cleanup"); a.Add("none"); }
            return a;
        }

        /// <summary>the last line of the status file (written whole, then renamed over the old one); null when it cannot be read
        /// or parsed this moment (keep the previous state and read again a moment later)</summary>
        public static ArenaLine ReadStatusFile(string statusFile)
        {
            try
            {
                if (statusFile == null || !File.Exists(statusFile)) return null;
                using var f = new FileStream(statusFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var r = new StreamReader(f, Encoding.UTF8);
                return r.ReadToEnd().Split('\n').Select(ArenaLine.Parse).LastOrDefault(l => l != null);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return null; }
        }
    }
}
