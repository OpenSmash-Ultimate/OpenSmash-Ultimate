using System.Diagnostics;
using OpenSmash.Core;

namespace OpenSmash.Launcher2.Services;

/// <summary>
/// The launcher's log: the same file as the other launchers' (build\launcher_update.log in the OpenSmash folder, OpenSmash.Core
/// Updater.Log; trimmed past 256 KB), each line marked "launcher2:". Trace.WriteLine goes there too (SSBU Arena's hand-off
/// logs that way), and so does any error nothing else caught (App.axaml.cs).
/// </summary>
internal static class AppLog
{
    static string? _root;

    /// <summary>From here on, write to this OpenSmash folder's log (until then lines only go to the debugger).</summary>
    public static void Start(string root)
    {
        if (_root == null) Trace.Listeners.Add(new Forward());
        _root = root;
        Write("started, " + typeof(AppLog).Assembly.GetName().Version);
    }

    public static void Write(string line)
    {
        if (_root != null) Updater.Log(_root, "launcher2: " + line);
    }

    sealed class Forward : TraceListener
    {
        public override void Write(string? message) { }
        public override void WriteLine(string? message) { if (message != null && _root != null) Updater.Log(_root, "launcher2: " + message); }
    }
}
