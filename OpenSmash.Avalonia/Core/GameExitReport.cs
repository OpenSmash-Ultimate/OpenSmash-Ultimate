namespace OpenSmash.Core;

public static class GameExitReport
{
    /// <summary>Whether the player is told: not after a normal close (0), nor when the terminal or the session closed, on
    /// Ctrl+C or when the game was asked to end (macOS and Linux: 128 + SIGHUP, SIGINT, SIGTERM). A SIGKILL is told, not
    /// as a crash: it is also how the system ends a program when memory runs out.</summary>
    public static bool Unexpected(int exitCode) => Unexpected(exitCode, OperatingSystem.IsWindows());
    public static bool Unexpected(int exitCode, bool windows) => exitCode != 0 && (windows || exitCode is not (129 or 130 or 143));

    public static string Describe(int exitCode, string logPath) => Describe(exitCode, logPath, OperatingSystem.IsWindows(), OperatingSystem.IsMacOS());
    public static string Describe(int exitCode, string logPath, bool windows, bool mac)
    {
        string reason = unchecked((uint)exitCode) switch
        {
            // (the game's own: runtime/host.c rt_fatal, on_fault)
            3 => "The game stopped itself.",
            5 or 6 => "The game crashed.",
            137 when !windows => "The game was ended from outside: by you, or by the system because memory ran out.",
            _ when !windows && ExitCodeReport.Abnormal(exitCode, false, mac) => "The game crashed: " + ExitCodeReport.Describe(exitCode, false, mac) + ".",
            0xC0000005 => "Windows reported an access violation (invalid memory access).",
            0xC000001D => "Windows reported an illegal CPU instruction.",
            0xC00000FD => "Windows reported a stack overflow.",
            0xC0000409 => "Windows reported a fail-fast termination.",
            _ => "The game did not report a specific cause."
        };
        try
        {
            using var input = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            input.Seek(Math.Max(0, input.Length - 16384), SeekOrigin.Begin);
            using var reader = new StreamReader(input);
            var lines = reader.ReadToEnd().Split('\n');
            string? error = lines.LastOrDefault(line => line.StartsWith("*** ", StringComparison.Ordinal)) ?? lines.LastOrDefault(line =>
                line.Contains("fatal", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("exception", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("[error]", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(error)) reason += " Last error logged: " + error.Trim()[..Math.Min(error.Trim().Length, 240)];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return $"{reason} Exit code: {exitCode} (0x{unchecked((uint)exitCode):X8}). Open the logs for more details.";
    }
}
