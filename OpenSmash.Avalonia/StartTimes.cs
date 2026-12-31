// OPENSMASH_START_TIMES=<file>: how long each part of a start took, for measuring on a PC of its own (docs/AVALONIA-LAUNCHER.md).
// One line is added for each start, in milliseconds since the program was started: what .NET itself needs is in the first number.
using System.Diagnostics;
using System.Text;
namespace OpenSmash;

static class StartTimes
{
    static readonly string? File = Environment.GetEnvironmentVariable("OPENSMASH_START_TIMES") is { Length: > 0 } file ? file : null;
    static readonly DateTime Began = File == null ? default : Process.GetCurrentProcess().StartTime;
    static readonly StringBuilder Line = new();
    static readonly HashSet<string> Seen = [];
    static volatile bool _done, _drawn;

    /// <summary>the first time something is reached; from any thread</summary>
    public static void Mark(string what)
    {
        if (File == null || _done) return;
        lock (Line) if (!_done && Seen.Add(what)) Line.Append(what).Append(' ').Append((int)(DateTime.Now - Began).TotalMilliseconds).Append("  ");
    }
    /// <summary>the page was handed to the screen; "answers" is when a key would be handled after it, and then the line is written</summary>
    public static void Drawn()
    {
        if (File == null || _drawn) return;
        _drawn = true; Mark("drawn");
        Avalonia.Threading.Dispatcher.UIThread.Post(Done, Avalonia.Threading.DispatcherPriority.Input);
    }
    static void Done()
    {
        Mark("answers");
        lock (Line)
        {
            if (_done) return;
            _done = true;
            using var own = Process.GetCurrentProcess();
            Line.Append("processor ").Append((int)own.TotalProcessorTime.TotalMilliseconds).Append(Environment.NewLine);
        }
        try { System.IO.File.AppendAllText(File, Line.ToString()); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
