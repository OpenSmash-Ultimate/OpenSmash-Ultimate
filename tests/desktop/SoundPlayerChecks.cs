using System.Diagnostics;
using OpenSmash.Visuals;

// The programs that play the menus' sounds on macOS and Linux (Visuals/SoundPlayers.cs), with players that never end by themselves: this
// program again. On every system. All other checks here are silent (MenuSounds.Heard).
static class SoundPlayerChecks
{
    public const string Stuck = "--stuck-player", Leaves = "--leaves-a-player";
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL " + what); Console.WriteLine("PASS " + what); }
    static ProcessStartInfo Again(string how) => new(Environment.ProcessPath!, [how]) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
    static bool Over(int id) { try { using var p = Process.GetProcessById(id); return p.HasExited; } catch (ArgumentException) { return true; } }
    static bool Within(double seconds, Func<bool> so) { var t = Stopwatch.StartNew(); while (!so()) { if (t.Elapsed.TotalSeconds > seconds) return false; Thread.Sleep(20); } return true; }
    // (in a process of its own: one stuck player, its number said, and the end as the launcher's)
    public static void LeavesOne()
    {
        var before = Process.GetProcessesByName(Process.GetCurrentProcess().ProcessName).Select(p => p.Id).ToHashSet();
        new SoundPlayers(4).Start(Again(Stuck), TimeSpan.FromSeconds(50));
        Console.WriteLine(string.Join(" ", Process.GetProcessesByName(Process.GetCurrentProcess().ProcessName).Select(p => p.Id).Where(id => !before.Contains(id))));
    }
    public static void Run()
    {
        var players = new SoundPlayers(4); var t = Stopwatch.StartNew(); int started = 0;
        Parallel.For(0, 40, _ => { if (players.Start(Again(Stuck), TimeSpan.FromSeconds(3))) Interlocked.Increment(ref started); });
        Check(started == 4 && players.Count == 4, $"40 sounds at once with a stuck sound system: 4 players ({started})");
        double all = t.Elapsed.TotalSeconds; Check(Within(10, () => players.Count == 0) && t.Elapsed.TotalSeconds > 2.9, $"each is ended when its time is over (started in {all:0.0} s, gone after {t.Elapsed.TotalSeconds:0.0} s)");
        Check(players.Start(Again(Stuck), TimeSpan.FromSeconds(30)) && players.Count == 1, "and then there is room again");
        players.Close(); Check(players.Count == 0 && !players.Start(Again(Stuck), TimeSpan.FromSeconds(30)), "closed: none left, and none starts");
        using var launcher = Process.Start(Again(Leaves))!; string said = launcher.StandardOutput.ReadToEnd(); launcher.WaitForExit(20000);
        int[] left = [.. said.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(int.Parse)];
        Check(left.Length > 0 && Within(5, () => left.All(Over)), $"a player still on when the launcher ends goes with it ({left.Length})");
    }
}
