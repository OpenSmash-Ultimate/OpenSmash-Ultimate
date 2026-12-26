using System.Text.RegularExpressions;
using OpenSmash.Core;

namespace OpenSmash.Launcher2.Services;

/// <summary>
/// Settings > Display &amp; Graphics > Preload shaders: tools\shader_aot.py compiles every shader the game draws with, so
/// menus and the first matches do not stutter while each is made at its first draw. It runs as a job (the card at the
/// bottom right) at low priority, pauses by itself while the game runs and goes on where it stopped next time. Whether it
/// is done is read as OpenSmash.Avalonia's Shaders.cs reads it (dump\shadercache\complete.txt against
/// runtime\gpu_shader_cache.h's versions).
/// </summary>
internal sealed class ShaderService(string root, Func<string> renderer)
{
    CancellationTokenSource? _cancel;
    bool _done;

    /// <summary>The run or the state changed (the row's button and line follow).</summary>
    public event Action? Changed;

    public bool Running => _cancel != null;
    public bool Done => _done;

    /// <summary>There is something to compile with: a built game, and not macOS (Metal makes its own cache there).</summary>
    public bool Available => !OperatingSystem.IsMacOS() && Tools.Project(root) is { IsBuilt: true };

    public string StatusText =>
        OperatingSystem.IsMacOS() ? "Not needed on macOS: the game's Metal cache fills as it plays."
        : Running ? "Compiling: see the card at the bottom right."
        : !Available ? "Install the game first."
        : _done ? "Done: every shader is ready."
        : "Not done yet.";

    /// <summary>Reads again whether the shaders are done (after the game or another launcher ran).</summary>
    public void Refresh()
    {
        bool done = !Running && Compiled() && !WarmPending();
        if (done == _done) return;
        _done = done;
        Changed?.Invoke();
    }

    public void Stop() => _cancel?.Cancel();

    public void Start()
    {
        if (Running || Tools.Project(root) is not { IsBuilt: true } p) return;
        var cancel = new CancellationTokenSource();
        _cancel = cancel;
        Changed?.Invoke();
        var job = Jobs.Instance.Start(UiText.T("Compiling shaders"), cancel: cancel.Cancel);
        job.Report(UiText.T("Listing shader files"), 0);
        _ = Task.Run(async () =>
        {
            try
            {
                bool warmOnly = Compiled() && WarmPending();
                var command = Tools.Python(p, "shader_aot.py", ["--priority", "low", .. warmOnly ? new[] { "--warm-only" } : []]);
                var (exit, last) = await Tools.RunAsync(p, command, "shader_window.log", line => Note(job, line), cancel.Token);
                if (exit == 0) job.Finish(UiText.T("Every shader is ready."));
                else job.Fail(UiText.T("Stopped. The next run goes on from where it was.") + "\n" + Tools.Tail(last, 2));
            }
            catch (OperationCanceledException) { job.Finish(UiText.T("Stopped. The next run goes on from where it was.")); }
            catch (Exception error) { job.Fail(error.Message); }
            finally
            {
                _cancel = null;
                cancel.Dispose();
                Avalonia.Threading.Dispatcher.UIThread.Post(() => { _done = Compiled() && !WarmPending(); Changed?.Invoke(); });
            }
        });
    }

    // shader_aot.py's progress lines: "listing shader files: 1,234 of 5,678", "12,345 of 67,890 shaders, 4 min left".
    static void Note(Job job, string line)
    {
        var files = Regex.Match(line, @"(listing|reading) shader files:\s*([\d,]+)\s+of\s+([\d,]+)", RegexOptions.IgnoreCase);
        if (files.Success && Number(files.Groups[2].Value) is double read && Number(files.Groups[3].Value) is double all && all > 0)
        {
            string phase = files.Groups[1].Value.Equals("listing", StringComparison.OrdinalIgnoreCase) ? "Listing shader files" : "Reading shader files";
            job.Report($"{UiText.T(phase)}  {read:N0} / {all:N0}", read / all * 100);
            return;
        }
        var count = Regex.Match(line, @"([\d,]+)\s+of\s+([\d,]+)\s+shaders(?:,\s*(.+))?$", RegexOptions.IgnoreCase);
        if (count.Success && Number(count.Groups[1].Value) is double done && Number(count.Groups[2].Value) is double total && total > 0)
        {
            string eta = count.Groups[3].Success ? "  ·  " + count.Groups[3].Value.Trim() : "";
            job.Report($"{UiText.T("Compiling shaders")}  {done:N0} / {total:N0}{eta}", done / total * 100);
        }
        else if (line.StartsWith("getting ready", StringComparison.OrdinalIgnoreCase)) job.Report(UiText.T("Translating vertex programs"), 0);
        else if (line.StartsWith("compiling with", StringComparison.OrdinalIgnoreCase)) job.Report(UiText.T("Compiling shaders"), 0);
    }

    static double? Number(string text) => double.TryParse(text.Replace(",", ""), out double n) ? n : null;

    // Linux: the warm pass after the compile (DXVK's and the driver's own code) was cut short.
    bool WarmPending()
    {
        if (!OperatingSystem.IsLinux()) return false;
        string state = Path.Combine(root, "dump", "shadercache", "warm.state");
        try { return ShaderWarm.Pending(File.Exists(state) ? File.ReadAllText(state) : null, File.Exists(Path.Combine(root, "dump", "shadercache", "warm.done"))); }
        catch (IOException) { return false; }
    }

    // As OpenSmash.Avalonia's Shaders.cs ShadersCompiled: this version's marker, and the programs the renderer needs.
    bool Compiled()
    {
        if (OperatingSystem.IsMacOS()) return true;
        string marker = Path.Combine(root, "dump", "shadercache", "complete.txt"), header = Path.Combine(root, "runtime", "gpu_shader_cache.h");
        string source, text;
        try
        {
            if (!File.Exists(marker) || !File.Exists(header)) return false;
            source = File.ReadAllText(header);
            text = File.ReadAllText(marker);
        }
        catch (IOException) { return false; }
        var version = Regex.Match(source, @"#define SHADER_CACHE_VERSION (\d+)");
        if (!version.Success || !Regex.IsMatch(text, @"\bversion " + version.Groups[1].Value + @"\b")) return false;
        int v = int.Parse(version.Groups[1].Value);
        var spv = Regex.Match(source, @"#define SHADER_CACHE_SPV_VERSION \(SHADER_CACHE_VERSION \* 100 \+ (\d+)\)");
        string want = spv.Success ? "\nspirv g" + (v * 100 + int.Parse(spv.Groups[1].Value)) + "." : "\nspirv ";
        string chosen = renderer();
        if (chosen != "direct3d11" && File.Exists(Path.Combine(root, "build", "ssbu_glslang.dll")))
        {
            if (!text.Contains(want)) return false;
            if (chosen == "vulkan" || !OperatingSystem.IsWindows()) return true;
        }
        var dxbc = Regex.Match(source, @"#define SHADER_CACHE_DXBC_VERSION \(SHADER_CACHE_VERSION \* 100 \+ (\d+)\)");
        return !dxbc.Success || Regex.IsMatch(text, @"(?m)^dxbc v" + (v * 100 + int.Parse(dxbc.Groups[1].Value)) + @"\r?$");
    }
}
