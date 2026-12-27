using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace OpenSmash.Core;

/// <summary>"Check files" in the setup: tools/gamefiles.py looks at the player's folders and answers in JSON. Before the first build
/// Linux and macOS have no Python with the packages it needs: the one the installer would make (deps/venv) is made here already, and
/// the installer goes on with it.</summary>
public static class GameFileCheck
{
    /// <summary>The answer, or null when the check itself did not run; <paramref name="log"/> then holds why. <paramref name="preparing"/>: Python is being set up first, or that is over.</summary>
    public static async Task<JsonDocument?> Run(Project p, string game, string keys, StringBuilder log, CancellationToken cancellation, Action<bool>? preparing = null)
    {
        try
        {
            if (p.Platform != DesktopPlatform.Windows) try { await PreparePython(p, log, cancellation, preparing); } finally { preparing?.Invoke(false); }   // (Windows: EnsureToolsPython)
            var output = new StringBuilder();
            await ProcessRunner.Run(new Command(p.Python, [p.PathIn("tools", "gamefiles.py"), game, "--keys", keys, "--json"], p.Root), line => output.AppendLine(line), cancellation);
            log.Append(output);
            return Answer(output.ToString());
        }
        catch (Win32Exception error) { log.AppendLine(error.Message); return null; }   // (no Python here at all)
    }

    // Its lines can have a warning of Python's before or after them.
    public static JsonDocument? Answer(string output)
    {
        string[] lines = output.Split('\n', StringSplitOptions.TrimEntries); int first = Array.FindIndex(lines, l => l.StartsWith('{')), last = Array.FindLastIndex(lines, l => l.EndsWith('}'));
        if (first < 0 || last < first) return null;
        try { return JsonDocument.Parse(string.Join('\n', lines[first..(last + 1)])); }
        catch (JsonException) { return null; }
    }

    static async Task PreparePython(Project p, StringBuilder log, CancellationToken cancellation, Action<bool>? preparing)
    {
        Task<int> Do(string program, params string[] arguments) => ProcessRunner.Run(new Command(program, arguments, p.Root), line => log.AppendLine(line), cancellation);
        if (await Do(p.Python, "-c", "import Cryptodome") == 0) { log.Clear(); return; }
        preparing?.Invoke(true);
        string folder = p.PathIn("deps", "venv"), own = Path.Combine(folder, "bin", "python");
        if (!File.Exists(own))
        {
            bool made = false;
            try { made = await Do("python3", "-m", "venv", folder) == 0; }
            finally { if (!made && Directory.Exists(folder)) Clear(folder); }   // (half of one would stop the installer, which looks only for its program)
            if (!made) return;
        }
        await Do(own, "-m", "pip", "install", "--disable-pip-version-check", "--quiet", "-r", p.PathIn("requirements.txt"));
    }

    static void Clear(string folder)
    {
        try { Directory.Delete(folder, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Trace.WriteLine(error); }
    }
}
