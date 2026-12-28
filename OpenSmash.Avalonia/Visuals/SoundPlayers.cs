// macOS and Linux: the programs that play the menus' sounds (afplay, pw-play ...), one for each sound (MenuSounds.cs). When the system's
// sound is stuck they never end by themselves, and hundreds of them kept it from the game too. So only a few run at once, each has a
// time to be over by, and none outlives the launcher.
using System.Diagnostics;
namespace OpenSmash.Visuals;

sealed class SoundPlayers
{
    readonly object _lock = new(); readonly List<Process> _on = []; readonly int _most; bool _closed;
    internal SoundPlayers(int most) { _most = most; AppDomain.CurrentDomain.ProcessExit += (_, _) => Close(); }
    internal int Count { get { lock (_lock) { Tidy(); return _on.Count; } } }
    /// <summary>starts one and ends it after `within` if it still runs then; false: as many as may run are running, or the launcher closes</summary>
    internal bool Start(ProcessStartInfo how, TimeSpan within)
    {
        Process one;
        lock (_lock)   // (looked at, started and written down in one go: Close, from another thread, misses none)
        {
            Tidy();
            if (_closed || _on.Count >= _most || Process.Start(how) is not { } started) return false;
            _on.Add(one = started);
        }
        _ = Task.Delay(within).ContinueWith(_ => { lock (_lock) if (_on.Remove(one)) End(one); }, TaskScheduler.Default);
        return true;
    }
    /// <summary>ends all of them, and none starts from here on</summary>
    internal void Close() { lock (_lock) { _closed = true; foreach (var one in _on) End(one); _on.Clear(); } }
    // those that are over
    void Tidy() => _on.RemoveAll(one => { if (!one.HasExited) return false; one.Dispose(); return true; });
    static void End(Process one)
    {
        try { if (!one.HasExited) one.Kill(); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        one.Dispose();
    }
}
