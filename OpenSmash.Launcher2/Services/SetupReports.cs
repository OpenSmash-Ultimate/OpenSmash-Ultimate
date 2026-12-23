using System.Text;
using System.Text.RegularExpressions;
using OpenSmash.Core;

namespace OpenSmash.Launcher2.Services;

/// <summary>
/// The setup error reports (Settings > Privacy > Send setup error reports), as the Windows launcher sends them
/// (OpenSmash.Launcher/SetupReports.cs and LauncherForm.SetupReports.cs, on OpenSmash.Core's SetupReport): an update or
/// a rebuild that stopped, a game not rebuilt after an update (checked at Play), a game that could not start, and this
/// launcher's own crashes (written to build\launcher_crash.log). Each sends in the background; its error code is said
/// with the message the player gets. Nothing goes out when the setting, the crash reports' setting or
/// OPENSMASH_SETUP_REPORTS=0 says no.
/// </summary>
internal static class SetupReports
{
    /// <summary>The install's folder, once known (App sets it).</summary>
    public static volatile string? Root;

    static void Log(string s) => AppLog.Write("setup report: " + s);

    /// <summary>The line said at once: the error code and that it is on its way, or that reports are off ("" with
    /// OPENSMASH_SETUP_REPORTS=0).</summary>
    public static string FirstMessage(SetupFailure f)
    {
        if (!SetupReport.SwitchOn()) return "";
        string code = SetupReport.Code(f.Kind, f.Error, f.Root);
        return SetupReport.Enabled(f.Root) ? "Error code " + code + " — sending it to the developers…" : new SetupReportResult { Code = code, Off = true }.Message;
    }

    /// <summary>Sends f in the background; returns the line to add to the player's message ("" when none). Never throws.</summary>
    public static string Send(SetupFailure f)
    {
        try
        {
            if (!SetupReport.SwitchOn()) return "";
            f.Root ??= Root;
            string first = FirstMessage(f);
            _ = Task.Run(async () =>
            {
                try { Log((await SetupReport.SendAsync(f, Log)).Message); }
                catch (Exception e) { Log(e.Message); }
            });
            return first;
        }
        catch (Exception e) { Log(e.Message); return ""; }
    }

    /// <summary>A flow's failure (update, rebuild, build): a report of its kind, with the step's most telling line.</summary>
    public static string Failed(string flow, string where, string error, int? exitCode = null, string? output = null, Exception? ex = null)
    {
        if (output is { Length: > 0 } && ErrorLine(output) is { Length: > 0 } said && !error.Contains(said, StringComparison.Ordinal)) error += " — " + said;
        return Send(new SetupFailure
        {
            Kind = SetupReport.KindFor(flow, null, flow == "update" ? ErrorLine(output ?? "") + " " + error : null),
            Where = where, Error = error, ExitCode = exitCode, Output = output, Detail = ex?.ToString(),
        });
    }

    /// <summary>The most telling line of a step's output: its last error line, else its last line (the installer's closing
    /// lines that only point above give way to the error before them). The Windows launcher's LauncherForm.ErrorLine.</summary>
    public static string ErrorLine(string output)
    {
        var lines = (output ?? "").Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("##ssbu ", StringComparison.Ordinal)).ToList();
        static bool Telling(string l) => Regex.IsMatch(l, @"\b(error|failed|fatal|cannot|could not|stopped|denied|in use)\b", RegexOptions.IgnoreCase)
                                         && !Regex.IsMatch(l, @"^(LOG percent|\[\d+/\d+\])");
        static bool PointsAbove(string line) =>
            Regex.IsMatch(line, @"the message above says why|\(see above\)\.? If the PC ran out of memory|^(\+ FullyQualifiedErrorId : )?The game build failed \(\d+\)\.?$|^PS>|^>> |^\+ ",
                          RegexOptions.IgnoreCase);
        return lines.LastOrDefault(l => Telling(l) && !PointsAbove(l)) ?? lines.LastOrDefault(Telling) ?? lines.LastOrDefault() ?? "";
    }

    // ---------------------------------------------------------------- the launcher's own crashes

    static int s_inside, s_fatal;

    static string CrashLog => Root is { } root ? Path.Combine(root, "build", "launcher_crash.log") : Path.Combine(AppContext.BaseDirectory, "launcher_crash.log");

    /// <summary>An error nobody caught (a background thread, a task nobody waited for): written to launcher_crash.log and
    /// sent as launcher_crash. A cancelled wait or no connection is written only.</summary>
    public static void InstallCrashHandlers()
    {
        if (!SetupReport.SwitchOn()) return;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (Interlocked.Exchange(ref s_fatal, 1) == 1) return;
            var ex = e.ExceptionObject as Exception ?? new Exception(Convert.ToString(e.ExceptionObject));
            Write(ex, "background thread" + (e.IsTerminating ? ", the launcher closes" : ""));
            try { Task.Run(() => SetupReport.SendAsync(Failure(ex, "background thread"), Log)).Wait(8000); }
            catch { }
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            try { e.SetObserved(); } catch { }
            var ex = e.Exception?.InnerExceptions.Count == 1 ? e.Exception.InnerExceptions[0] : e.Exception;
            if (ex != null) Handle(ex, "background task");
        };
    }

    /// <summary>An error on the window's thread that Avalonia handed over (App): written and sent; the launcher goes on.</summary>
    public static void Handle(Exception ex, string thread)
    {
        if (Interlocked.Exchange(ref s_inside, 1) == 1) return;
        try
        {
            var b = ex.GetBaseException();
            if (b is OperationCanceledException or HttpRequestException or System.Net.Sockets.SocketException or ObjectDisposedException)
            {
                Write(ex, thread + ", expected (cancelled or no connection): not reported");
                return;
            }
            Write(ex, thread);
            Send(Failure(ex, thread));
        }
        catch { }
        finally { Interlocked.Exchange(ref s_inside, 0); }
    }

    static SetupFailure Failure(Exception ex, string thread) => new()
    {
        Kind = "launcher_crash", Root = Root, Where = "launcher2, " + thread,
        Error = SetupReport.Describe(ex.GetBaseException()), Detail = ex.ToString(), Logs = [CrashLog],
    };

    // (appended; kept under 512 KB: the older half goes)
    static void Write(Exception ex, string thread)
    {
        try
        {
            string path = CrashLog;
            var sb = new StringBuilder();
            sb.Append("=== ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append("  launcher2 ").Append(VersionInfo.Launcher)
              .Append("  ").Append(thread).Append("\r\n").Append(ex).Append("\r\n\r\n");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path) && new FileInfo(path).Length > 512 << 10)
            {
                string old = File.ReadAllText(path);
                File.WriteAllText(path, old[(old.Length / 2)..]);
            }
            File.AppendAllText(path, sb.ToString());
            Log("launcher error (" + thread + "): " + SetupReport.FirstLine(ex.Message) + ", see launcher_crash.log");
        }
        catch { }
    }
}
