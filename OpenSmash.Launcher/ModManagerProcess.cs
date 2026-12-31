using System.Text.Json;

namespace OpenSmash.Launcher
{
    // Shared process rules, kept separate from the window so they can be tested without WebView2.
    static class ModManagerProcess
    {
        public static string FindPython(string repo, string buildDir)
        {
            // The installer's own Python: deps\venv, made from one on the PC with the packages in it, else
            // deps\python on a PC that had none (tools\install_opensmash.ps1, step 3). The venv counts only once
            // its packages are in (the installer then writes .opensmash-ready): an offline pip leaves it empty.
            string own = Path.Combine(repo, "deps", "venv", "Scripts", "python.exe");
            if (File.Exists(own) && File.Exists(Path.Combine(repo, "deps", "venv", ".opensmash-ready"))) return own;
            string bundled = Path.Combine(repo, "deps", "python", "python.exe");
            if (File.Exists(bundled)) return bundled;

            string configured = Path.Combine(buildDir, "python_path.txt");
            if (File.Exists(configured))
            {
                string candidate = File.ReadAllText(configured).Trim().Trim('"');
                if (File.Exists(candidate)) return candidate;
            }

            // A source build may install its packages in .venv instead of system Python.
            string venv = Path.Combine(repo, ".venv", "Scripts", "python.exe");
            if (File.Exists(venv)) return venv;
            // (#173) a Python installed without "Add python.exe to PATH": "python" is then Windows' Store shortcut
            return FindInstalledPython() ?? "python";
        }

        // (#173) The newest python.exe of a standard Python 3.10+ install (per user, then for all users), or null.
        public static string FindInstalledPython()
        {
            var roots = new[] {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python"),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            };
            foreach (string root in roots)
            {
                try
                {
                    if (!Directory.Exists(root)) continue;
                    string best = null; int bestMinor = -1;
                    foreach (string dir in Directory.GetDirectories(root, "Python3*"))
                    {
                        string name = Path.GetFileName(dir);   // Python313, Python314-32 ...
                        string digits = new string(name.Substring(7).TakeWhile(char.IsDigit).ToArray());
                        if (!int.TryParse(digits, out int minor) || minor < 10) continue;
                        string exe = Path.Combine(dir, "python.exe");
                        if (File.Exists(exe) && minor > bestMinor) { best = exe; bestMinor = minor; }
                    }
                    if (best != null) return best;
                }
                catch { }
            }
            return null;
        }

        // The start without a window (--play, Program.cs): out of HDR's workspace first, as HdrLeaveAsync (LauncherForm.Hdr.cs).
        // Nothing runs when HDR wasn't played last. Throws when it could not be left: the game must not start then.
        public static void LeaveHdr(string repo)
        {
            if (!new OpenSmash.Core.HdrInstall(repo).MustLeave) return;
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = FindPython(repo, GameFolder.BuildDir(repo)), WorkingDirectory = repo, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8,
            };
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
            foreach (string arg in new[] { Path.Combine(repo, "tools", "os_mods.py"), "hdr-only", "off" }) psi.ArgumentList.Add(arg);
            using var tool = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("python did not start");
            var errors = tool.StandardError.ReadToEndAsync();
            string output = tool.StandardOutput.ReadToEnd();
            tool.WaitForExit();
            ValidateResult(tool.ExitCode, errors.GetAwaiter().GetResult() + Environment.NewLine + output);
        }

        public static void ValidateResult(int code, string output)
        {
            string[] lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            string result = lines.LastOrDefault(l => l.StartsWith("RESULT ")) ?? "";
            if (result.Length > 0)
            {
                try
                {
                    using var doc = JsonDocument.Parse(result.Substring("RESULT ".Length));
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        if (code == 0 && root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
                            return;
                        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                            && !string.IsNullOrEmpty(error.GetString()))
                            throw new InvalidOperationException(error.GetString());
                    }
                }
                catch (JsonException) { }
            }

            // Import failures happen before Python can emit RESULT; never turn those into success.
            string detail = string.Join(Environment.NewLine, lines.TakeLast(12));
            throw new InvalidOperationException($"The mod manager did not complete (exit {code})."
                + (detail.Length > 0 ? Environment.NewLine + detail : " No result was returned."));
        }
    }
}
