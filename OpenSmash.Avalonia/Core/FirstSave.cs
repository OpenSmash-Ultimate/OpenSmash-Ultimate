using System.ComponentModel;
using System.Diagnostics;

namespace OpenSmash.Core;

/// <summary>The first start with everything unlocked. The game makes its save at its first start and keeps it in memory, so the
/// complete save (CompleteSave.cs) came with the second one only: the first showed every "joined the battle" after all. So at
/// the end of the setup, once the shaders are there, the game is run once with no window, no sound and nothing online, on a folder of its
/// own (build/first_save), and ended as soon as its save is on the disk; the save is completed; and a second run goes through what the game still
/// announces (the add-on fighters, stages and songs: only the game knows which ones there are, CompleteSave.cs leaves them alone) up to
/// its main menu. Only then the save becomes the player's.
/// Whatever goes wrong leaves the player without a save, as before: the game makes one, and the next start completes it. Never before a
/// start of the game, and never where there is a save. As SSBU Arena's launcher does (tools/launcher/arena/Core.cs MakeSave).
/// SSBU_FIRST_SAVE=0: not at all.</summary>
public static class FirstSave
{
    public const string EnvName = "SSBU_FIRST_SAVE";
    /// <summary>the systems it was seen to work on; the others go on as before</summary>
    static readonly bool Here = OperatingSystem.IsWindows();
    internal static TimeSpan Patience = TimeSpan.FromMinutes(2);

    public static bool Needed(Project p) =>
        (Here || Environment.GetEnvironmentVariable(EnvName) == "1") && Environment.GetEnvironmentVariable(EnvName) != "0" && (CompleteSave.Enabled(p.Root) || CompleteSave.UnlockEnabled(p.Root))
        && !File.Exists(CompleteSave.SaveFile(p.Root)) && !File.Exists(CompleteSave.SaveDir(p.Root) + ".commit")
        && !(p.Platform == DesktopPlatform.Linux && File.Exists(p.PathIn("build", "container.txt")))   // (the game runs in there, out of this launcher's reach)
        && File.Exists(p.GameExecutable) && CompleteSave.MainBuildId(p.Root) == CompleteSave.BuildId1305;

    static string Folder(Project p) => p.PathIn("build", "first_save");
    /// <summary>what a launcher that was ended in the middle of it left behind</summary>
    public static void Clean(Project p)
    {
        try { if (Directory.Exists(Folder(p))) Directory.Delete(Folder(p), true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>the save made and completed; what was done, or why not, for the log. Only a stop by the player is thrown.</summary>
    public static async Task<string> Make(Project p, CancellationToken cancellation)
    {
        string data = Folder(p), log = p.PathIn("build", "first_save.log"); var clock = Stopwatch.StartNew();
        try
        {
            await Task.Run(() => { Clean(p); Directory.CreateDirectory(data); }, cancellation);
            string why = await Run(p, data, log, false, cancellation);
            if (why != "") return "first save: not made, " + why + " (the game makes it at its start, the next one completes it)";
            string done = await Task.Run(() => CompleteSave.CompleteFirst(p.Root, data), cancellation); double made = clock.Elapsed.TotalSeconds;
            // (a save with its announcements left is better than none: the fighters are there, and the game tells the rest itself)
            why = await Run(p, data, log, true, cancellation);
            if (!CompleteSave.Made(data)) return "first save: not made, it was still being written" + (why != "" ? ", " + why : "");
            string said = await Task.Run(() => CompleteSave.TakeFirst(p.Root, data, done), cancellation);
            return $"{said} ({made:0} s); the add-ons' announcements {(why == "" ? "gone through" : "left to the first start: " + why)}, {clock.Elapsed.TotalSeconds:0} s in all";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException) { return "first save: not made, " + e.Message; }
        finally { await Task.Run(() => Clean(p), CancellationToken.None); }
    }

    static async Task<string> Run(Project p, string data, string log, bool toMenu, CancellationToken cancellation)
    {
        var info = new ProcessStartInfo(p.GameExecutable) { WorkingDirectory = p.Root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        info.ArgumentList.Add(p.PathIn("dump", "modules"));
        foreach (string key in info.Environment.Keys.Where(k => k.StartsWith("SSBU_", StringComparison.OrdinalIgnoreCase)).ToArray()) info.Environment.Remove(key);
        foreach (var (key, value) in Hidden(p.Root, data)) info.Environment[key] = value;
        // (A: on, X: skip the rest, until as much is drawn as the main menu draws, about 1,000 calls to an announcement's 90 or 250; as fast as this PC can)
        if (toMenu) (info.Environment["SSBU_SPEED"], info.Environment["SSBU_SEQ"]) = ("0", "@movie 20 @until:900-9000/8:A+X/24 480");
        using var game = Process.Start(info) ?? throw new IOException("the game could not be started");
        using var job = WholeJob.Of(game, endsWithUs: true);   // (Windows: a launcher that is ended takes it along)
        var output = new StreamWriter(log, toMenu) { AutoFlush = true };
        bool menu = false;   // (the main menu was reached: every announcement is over and saved)
        void Line(string? line) { if (line != null && line.StartsWith("[seq]") && line.EndsWith("the sequence has ended")) Volatile.Write(ref menu, true); if (line != null) lock (output) try { output.WriteLine(line); } catch (Exception e) when (e is IOException or ObjectDisposedException) { } }
        game.OutputDataReceived += (_, e) => Line(e.Data); game.ErrorDataReceived += (_, e) => Line(e.Data);
        game.BeginOutputReadLine(); game.BeginErrorReadLine(); game.StandardInput.Close();
        try
        {
            var clock = Stopwatch.StartNew();
            while (!(CompleteSave.Made(data) && (!toMenu || Volatile.Read(ref menu))))
            {
                if (game.HasExited) return $"the game ended first (exit {game.ExitCode}; build/first_save.log)";
                if (clock.Elapsed > Patience) return $"{(toMenu ? "no main menu" : "no save")} after {Patience.TotalSeconds:0} s (build/first_save.log)";
                await Task.Delay(200, cancellation);
            }
            return "";
        }
        finally
        {
            try { game.Kill(entireProcessTree: true); } catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException) { }
            await Task.WhenAny(game.WaitForExitAsync(CancellationToken.None), Task.Delay(10000, CancellationToken.None));
            lock (output) output.Dispose();
        }
    }

    /// <summary>no window, sound, movies, network or message; a data folder of its own</summary>
    internal static Dictionary<string, string> Hidden(string root, string data) => new()
    {
        ["SSBU_HEADLESS"] = "1", ["SSBU_ERROR_DIALOG"] = "0", ["SDL_AUDIO_DRIVER"] = "dummy", ["SSBU_VOLUME"] = "0", ["SSBU_SKIP_MOVIES"] = "1",
        ["SSBU_DATA_ROOT"] = data, ["SSBU_CWD"] = root, ["SSBU_POWER_PROFILE"] = "0", ["SSBU_DISCORD"] = "0", ["SSBU_BETA_DATA"] = "0", ["SSBU_PERF_SESSION"] = "0", ["SSBU_MAKES_SAVE"] = "1",
        ["SSBU_VK_LOAD_ALL"] = "0", ["SSBU_VK_WARM"] = "0", ["SSBU_VK_WARM_BG"] = "0",   // (nothing is drawn that anybody sees: the shaders are not loaded for it)
    };
}
