// Native 60 FPS benchmark runner, auto-fallback loop, and public-online pre-queue gates for both
// OpenSmash (Vanilla / Modded / HDR sharing config/display.ini) and SSBU Arena (Ranked via --action benchmark).
using System.Globalization;
using OpenSmash.Core;
using OpenSmash.Core.Arena;
using OpenSmash.Core.Bench;
using OpenSmash.Launcher;

namespace OpenSmash;

public sealed partial class MainWindow
{
    bool _playOfflineOnce;
    bool _benchRunning;
    internal static bool AsksForBenchmark = true;   // (tests: stand-in games start unasked)

    IReadOnlyDictionary<string, string>? WithBenchOffline(IReadOnlyDictionary<string, string>? env)
    {
        if (!_playOfflineOnce) return env;
        var all = env != null ? new Dictionary<string, string>(env) : new Dictionary<string, string>();
        all["SSBU_NET_RELAY"] = "off";
        return all;
    }

    /// <summary>pre-queue gate for OpenSmash official public servers (Vanilla / Modded / HDR).
    /// Returns true to proceed with launch (online if benchmark passed, or offline if user chose Play Offline).</summary>
    async Task<bool> OpenSmashBenchGate(Project p)
    {
        _playOfflineOnce = false;
        if (!AsksForBenchmark || !IsVisible || !OpenSmashBenchFallback.GateEnabled) return true;
        string scale = Surface.GetSetting("render_scale");
        string renderer = Surface.GetSetting("renderer");
        var check = OpenSmashBenchFallback.EvaluateGate(OpenSmashBenchFallback.LoadPass(p.Root), scale, renderer, OpenSmashBenchFallback.InstalledGpus());
        if (check.Ok) return true;

        bool wasStarting = Surface.StartingGame;
        Surface.StartingGame = false;
        Surface.InvalidateVisual();
        string answer = await Surface.RoomWarn(
            "60 FPS Benchmark Required",
            check.Reason + "\n\nPublic online play requires a steady 60 FPS. The game will open and automatically walk through the menus to run a short test match (your controller and keyboard input are disabled until it closes). If your PC falls short, OpenSmash will automatically test lighter settings and let you apply them.",
            "Run Benchmark",
            "Play Offline",
            "Private friend rooms and offline modes do not require a benchmark.",
            main: true);
        if (answer == "no" || _closed) return false;
        if (answer == "alt")
        {
            _playOfflineOnce = true;
            Surface.StartingGame = wasStarting;
            Surface.InvalidateVisual();
            return true;
        }

        // User chose Run Benchmark
        bool passedAndReady = await RunOpenSmashBenchmark(p, fromGate: true);
        if (!passedAndReady || _closed) return false;
        Surface.StartingGame = wasStarting;
        Surface.InvalidateVisual();
        return true;
    }

    /// <summary>runs the OpenSmash 60 FPS benchmark with automatic fallback (render_scale 1.0 -> 0.5 -> 0.25 -> alternate renderer)
    /// without modifying display.ini until the player confirms Apply. Returns true if the PC now satisfies the gate.</summary>
    async Task<bool> RunOpenSmashBenchmark(Project p, bool fromGate = false)
    {
        if (_benchRunning || Surface.GameRunning || Surface.RoomGameRunning || Surface.IsInstalling || Surface.OperationRunning)
        {
            if (!fromGate) Surface.Alert("60 FPS Benchmark", "Close the game or wait for the current operation to finish first.");
            return false;
        }
        if (GameMissing(p)) return false;
        if (!await Task.Run(() => ExeSupportsBenchmark(p.GameExecutable)))
        {
            Surface.Alert("60 FPS Benchmark", "This build of the game does not include the 60 FPS benchmark yet. Rebuild or update the game first.");
            return false;
        }

        _benchRunning = true;
        Surface.SetOperationLabel("60 FPS Benchmark");
        Surface.SetWorkStep("Preparing benchmark");
        Surface.OperationRunning = true;
        Surface.InvalidateVisual();

        string curScale = Surface.GetSetting("render_scale");
        string curRenderer = Surface.GetSetting("renderer");
        var plan = OpenSmashBenchFallback.RetryEnabled
            ? OpenSmashBenchFallback.Plan(curScale, curRenderer, includeAlternateRenderer: p.Platform != DesktopPlatform.MacOS)
            : new List<OpenSmashBenchOverride> { new OpenSmashBenchOverride() };

        string benchDir = p.PathIn("build", "benchmark");
        Directory.CreateDirectory(benchDir);
        string resultFile = Path.Combine(benchDir, "result.json");
        string logFile = Path.Combine(benchDir, "benchmark.log");

        var attempts = new List<string>();
        OpenSmashBenchOverride? passedOverride = null;
        OpenSmashBenchMetrics? finalMetrics = null;
        OpenSmashBenchVerdict? finalVerdict = null;
        bool cancelled = false;

        try
        {
            using var cts = new CancellationTokenSource();
            for (int i = 0; i < plan.Count; i++)
            {
                if (_closed || cts.IsCancellationRequested) { cancelled = true; break; }
                var ov = plan[i];
                try { File.Delete(resultFile); File.Delete(resultFile + ".tmp"); } catch { }

                string stepLabel = i == 0
                    ? "Running automated 60 FPS benchmark (menus controlled automatically, input disabled)..."
                    : $"Retrying with {ov.Label} (attempt {i + 1}/{plan.Count}, automated)...";
                Surface.SetWorkStep(stepLabel);
                Surface.InvalidateVisual();

                var env = new Dictionary<string, string>
                {
                    ["SSBU_BENCH"] = "mario,fox",
                    ["SSBU_BENCH_SECONDS"] = "60",
                    ["SSBU_BENCH_OUT"] = resultFile,
                    ["SSBU_BENCH_FAIL_FAST"] = "1",
                    ["SSBU_DEBUG_MATCH"] = "p1=mario,p2=fox,stage=poke_stadium2,form=normal,hazards=off,items=off,stock=9,time=10",
                    ["SSBU_FRAME_RATE"] = "60",
                    ["SSBU_NET_RELAY"] = "off",
                    ["SSBU_AUDIO_MUTE"] = "1",
                    ["SSBU_BENCH_GATE"] = "0",
                };
                if (ov.RenderScale.HasValue)
                    env["SSBU_RENDER_SCALE"] = ov.RenderScale.Value.ToString("0.##", CultureInfo.InvariantCulture);
                if (!string.IsNullOrEmpty(ov.Renderer))
                    env["SSBU_RENDERER"] = ov.Renderer;

                using var attemptTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, attemptTimeout.Token);
                try
                {
                    await GameLaunch.Monitor(
                        Commands.Play(p, false) with { Environment = env },
                        logFile,
                        () => { },
                        nativeLog: p.Platform == DesktopPlatform.MacOS ? p.PathIn("build", "play.log") : null,
                        linked.Token);
                }
                catch (OperationCanceledException)
                {
                    if (cts.IsCancellationRequested) { cancelled = true; break; }
                }
                catch (Exception ex)
                {
                    attempts.Add($"Attempt {i + 1} ({ov.Label}): failed to start ({ex.Message})");
                    finalVerdict = new OpenSmashBenchVerdict { Eligible = false, Reason = ex.Message };
                    break;
                }

                OpenSmashBenchMetrics? m = File.Exists(resultFile)
                    ? OpenSmashBenchFallback.ParseResultJson(File.ReadAllText(resultFile))
                    : null;
                var v = m == null
                    ? new OpenSmashBenchVerdict { Eligible = false, Reason = "game exited without benchmark results" }
                    : OpenSmashBenchFallback.Evaluate(m.FpsAvg, m.LatePct, m.FailFast, m.Error);

                finalMetrics = m;
                finalVerdict = v;
                string fpsTxt = m != null && !double.IsNaN(m.FpsAvg) ? m.FpsAvg.ToString("0.0", CultureInfo.InvariantCulture) + " FPS" : "–";
                string lateTxt = m != null && !double.IsNaN(m.LatePct) ? m.LatePct.ToString("0.0", CultureInfo.InvariantCulture) + "% late" : "–";
                attempts.Add($"Attempt {i + 1} ({ov.Label}): {fpsTxt}, {lateTxt} — {(v.Eligible ? "passed" : v.Reason)}");

                if (m == null || !string.IsNullOrEmpty(m.Error))
                {
                    // Game exited without result.json or hit a non-performance error (MENUS/FREEZE-*): do not burn through fallback attempts.
                    break;
                }
                if (v.Eligible)
                {
                    passedOverride = ov;
                    string? activeGpu = null;
                    try
                    {
                        if (File.Exists(logFile))
                            activeGpu = OpenSmashBenchFallback.ParseActiveGpu(File.ReadAllText(logFile));
                    }
                    catch { }
                    if (string.IsNullOrEmpty(activeGpu))
                        activeGpu = OpenSmashBenchFallback.InstalledGpus().FirstOrDefault() ?? "";
                    string effScaleStr = ov.RenderScale.HasValue
                        ? ov.RenderScale.Value.ToString("0.##", CultureInfo.InvariantCulture)
                        : curScale;
                    double effScale = OpenSmashBenchFallback.ParseScale(effScaleStr, out bool effAuto);
                    string effRenderer = !string.IsNullOrEmpty(ov.Renderer)
                        ? ov.Renderer
                        : OpenSmashBenchFallback.NormalizeRenderer(curRenderer);
                    OpenSmashBenchFallback.SavePass(p.Root, new OpenSmashBenchPassRecord
                    {
                        Format = 1,
                        Eligible = true,
                        RenderScale = effScale,
                        RenderScaleAuto = effAuto,
                        Renderer = effRenderer,
                        Gpu = activeGpu,
                        FpsAvg = m?.FpsAvg ?? 60.0,
                        LatePct = m?.LatePct ?? 0.0,
                        When = DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                    });
                    break;
                }
                if (i == 0) OpenSmashBenchFallback.ClearPass(p.Root);
            }
        }
        finally
        {
            _benchRunning = false;
            Surface.OperationRunning = false;
            Surface.InvalidateVisual();
        }

        if (cancelled || _closed) return false;

        string history = attempts.Count > 0 ? "\n\n" + string.Join("\n", attempts) : "";
        if (finalVerdict?.Eligible == true && passedOverride != null)
        {
            string fpsLine = finalMetrics != null && !double.IsNaN(finalMetrics.FpsAvg)
                ? $"{finalMetrics.FpsAvg:0.0} FPS avg ({finalMetrics.LatePct:0.0}% late frames)"
                : "60 FPS";
            if (!passedOverride.IsFallback)
            {
                if (!fromGate) Surface.Alert("60 FPS Benchmark Passed", $"Your current settings passed at {fpsLine}.{history}");
                return true;
            }
            string applyAnswer = await Surface.RoomWarn(
                "60 FPS Settings Found",
                $"Your current settings fell short, so OpenSmash automatically tested {passedOverride.Label} and passed ({fpsLine}). Your display.ini has not been changed yet.{history}",
                fromGate ? "Apply & Play Online" : "Apply Settings",
                "Keep Current Settings",
                "You can change Render scale and Renderer anytime in Settings > Display & Graphics.",
                main: true);
            if (applyAnswer == "yes")
            {
                if (passedOverride.RenderScale.HasValue)
                    Surface.ChangeSetting("render_scale", passedOverride.RenderScale.Value.ToString("0.##", CultureInfo.InvariantCulture));
                if (!string.IsNullOrEmpty(passedOverride.Renderer))
                    Surface.ChangeSetting("renderer", passedOverride.Renderer);
                return true;
            }
            return false;
        }

        if (finalMetrics == null || !string.IsNullOrEmpty(finalMetrics.Error))
        {
            string why = !string.IsNullOrEmpty(finalMetrics?.Error)
                ? finalMetrics!.Error
                : (finalVerdict?.Reason ?? "the benchmark did not finish");
            Surface.Alert(
                "60 FPS Benchmark Stopped",
                $"The benchmark stopped before the match could be measured ({why}). Your display.ini was not changed.{history}");
            return false;
        }

        Surface.Alert(
            "60 FPS Benchmark Did Not Pass",
            $"This PC did not hold 60 FPS even with lighter temporary settings. Your display.ini was not changed. You can still play offline or in private friend rooms.{history}");
        return false;
    }

    /// <summary>runs SSBU Arena's --action benchmark natively inside OpenSmash's window (no WPF popup),
    /// offering one-click Apply via --settings-set if a lighter fallback passed.</summary>
    async Task ArenaBenchmark(bool thenPlay)
    {
        if (_arena == null) return;
        ArenaState? end = null;
        await ArenaRun(async () => end = await _arena.RunActionAsync("benchmark"));
        if (_closed || end == null || end.Cancelled || end.Kind == ArenaStateKind.Error) return;

        var res = end.LastBenchmark;
        if (res == null) return;

        string history = res.Attempts is { Length: > 0 } ? "\n\n" + string.Join("\n", res.Attempts) : "";
        if (res.Eligible)
        {
            string fpsLine = res.FpsAvg.HasValue
                ? $"{res.FpsAvg.Value:0.0} FPS avg ({(res.LatePct ?? 0):0.0}% late frames)"
                : "60 FPS";
            if (!res.FallbackUsed)
            {
                if (thenPlay) { await ArenaPlay(offline: false); return; }
                Surface.Alert("Ranked 60 FPS Benchmark Passed", $"Your current Ranked settings passed at {fpsLine}.{history}");
                return;
            }

            string label = string.IsNullOrWhiteSpace(res.AppliedLabel) ? "lighter settings" : res.AppliedLabel;
            string applyAnswer = await Surface.RoomWarn(
                "Ranked 60 FPS Settings Found",
                $"Your current Ranked settings fell short, so SSBU Arena automatically tested {label} and passed ({fpsLine}). Your Ranked settings have not been changed yet.{history}",
                thenPlay ? "Apply & Play Ranked" : "Apply Settings",
                "Keep Current Settings",
                "Applies to SSBU Arena (Ranked) only.",
                main: true);
            if (applyAnswer == "yes")
            {
                var changes = new Dictionary<string, object>();
                if (!string.IsNullOrEmpty(res.AppliedScale)) changes["resolution_scale"] = res.AppliedScale;
                if (res.AppliedBlackBg) changes["stage_bg"] = "black";
                if (changes.Count > 0)
                {
                    bool appliedOk;
                    await _arenaTurn.WaitAsync();
                    try
                    {
                        var setRes = await _arena.SetSettingsAsync(changes);
                        appliedOk = setRes.Ok;
                        if (setRes.Ok) _arenaRead = null;   // re-read Arena rows so Settings > SSBU Arena reflects Applied values
                        else Surface.Alert("SSBU Arena", "Could not apply settings: " + setRes.Message);
                    }
                    finally { _arenaTurn.Release(); }
                    if (!appliedOk) return;
                    await ArenaLook(force: true);
                    _ = ArenaReadRows();
                }
                if (thenPlay && !_closed) await ArenaPlay(offline: false);
            }
            return;
        }

        Surface.Alert(
            "Ranked 60 FPS Benchmark Did Not Pass",
            $"SSBU Arena retried automatically with lighter temporary settings, but this PC still fell short of 60 FPS. Your Ranked settings were not changed.{history}");
    }

    static bool ExeSupportsBenchmark(string exePath)
    {
        try
        {
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return false;
            byte[] needle = System.Text.Encoding.ASCII.GetBytes("SSBU_BENCH_OUT");
            const int chunkSize = 64 * 1024;
            byte[] buf = new byte[chunkSize + needle.Length];
            int carry = 0;
            using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            while (true)
            {
                int read = fs.Read(buf, carry, chunkSize);
                if (read <= 0) return false;
                int total = carry + read;
                if (buf.AsSpan(0, total).IndexOf(needle) >= 0) return true;
                carry = Math.Min(needle.Length - 1, total);
                if (carry > 0) Buffer.BlockCopy(buf, total - carry, buf, 0, carry);
            }
        }
        catch { return false; }
    }
}
