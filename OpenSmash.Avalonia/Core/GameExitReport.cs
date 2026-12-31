namespace OpenSmash.Core;

/// <summary>What the player is told when a game ends: nothing after a normal end or one they made themselves, else what
/// happened in a sentence, and under it the exit code and the last thing the log says went wrong.</summary>
public sealed record GameEnd(string Title, string Body, string Small);

public static class GameExitReport
{
    /// <param name="opened">its window was there: it stopped while it was played, not while it started</param>
    public static GameEnd? Describe(int exitCode, string logPath, bool opened) => Describe(exitCode, logPath, opened, OperatingSystem.IsWindows());

    public static GameEnd? Describe(int exitCode, string logPath, bool opened, bool windows)
    {
        if (exitCode == 0 && opened || EndedFromOutside(exitCode, opened, windows)) return null;
        string title = opened ? "The game stopped" : "The game didn't start";
        uint code = unchecked((uint)exitCode);
        if (windows && SmartAppControl.BlockedExit(exitCode)) return new(title, SmartAppControl.Advice, "");
        string[] log = End(logPath);
        string? why = Reason(log);
        string body = !windows && exitCode == 137 ? "The system closed the game. That can happen when the PC runs out of memory."
            : why ?? (ExitCodeReport.Abnormal(exitCode, windows, OperatingSystem.IsMacOS()) ? "The game crashed." : opened ? "Something went wrong in the game." : "It closed before its window opened.");
        // (a start script's own words, such as which libraries to install: tools/linux/bundle/scripts/common.sh)
        if (!opened && why == null && !windows && exitCode == 1 && log.Length > 0) body = string.Join("\n", log.TakeLast(4).Select(Short));
        string small = exitCode == 0 ? "" : Launcher.UiLocale.Format("Exit code {0}", windows && code > 0xFFFF ? "0x" + code.ToString("X8") : exitCode.ToString());
        if (!windows && ExitCodeReport.Abnormal(exitCode, false, OperatingSystem.IsMacOS()) && exitCode > 128) { string named = ExitCodeReport.Describe(exitCode, false, OperatingSystem.IsMacOS()); small += named[named.IndexOf(" (", StringComparison.Ordinal)..]; }   // (which signal ended it)
        string? last = why != null ? null : log.LastOrDefault(l => l.StartsWith("*** ", StringComparison.Ordinal)) ?? log.LastOrDefault(l => l.Contains("fatal", StringComparison.OrdinalIgnoreCase)
            || l.Contains("exception", StringComparison.OrdinalIgnoreCase) || l.Contains("[error]", StringComparison.OrdinalIgnoreCase));
        if (last != null) small += (small == "" ? "" : "\n") + Short(last);
        return new(title, body, small);
    }

    /// <summary>ended by the player, not by a fault: Task Manager (1), TerminateProcess(-1), Ctrl+C, a debugger; elsewhere Ctrl+C,
    /// kill and a closed terminal (ExitCodeReport.Abnormal has the same ones). 1 before the window is a start that failed.</summary>
    static bool EndedFromOutside(int exitCode, bool opened, bool windows) => windows
        ? opened && exitCode == 1 || unchecked((uint)exitCode) is 0xFFFFFFFF or 0xC000013A or 0x40010004
        : exitCode is 129 or 130 or 143;

    // The game's own words when it gave up by itself: "*** stopped during <what>: <why>" (runtime/host.c rt_fatal), or the
    // reasons it has for not starting, which stand on lines of their own.
    static string? Reason(string[] log)
    {
        string? line = log.LastOrDefault(l => l.StartsWith("*** stopped during", StringComparison.Ordinal));
        if (line != null) { int at = line.IndexOf(": ", StringComparison.Ordinal); if (at > 0) line = line.StartsWith("*** stopped during plugin ", StringComparison.Ordinal) ? line["*** stopped during ".Length..] : line[(at + 2)..]; }   // (which plugin: the player can turn it off)
        else line = log.LastOrDefault(l => l.Contains("cannot use the game library", StringComparison.OrdinalIgnoreCase))?.Replace("[boot] ", "");
        if (string.IsNullOrWhiteSpace(line)) return null;
        line = Short(char.ToUpperInvariant(line[0]) + line[1..]);
        return line.EndsWith('.') || line.EndsWith(')') || line.EndsWith('…') ? line : line + ".";
    }

    static string Short(string line) => line.Length <= 240 ? line : line[..239] + "…";

    static string[] End(string logPath)
    {
        try
        {
            using var input = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            input.Seek(Math.Max(0, input.Length - 65536), SeekOrigin.Begin);
            using var reader = new StreamReader(input);
            return reader.ReadToEnd().Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }
}
