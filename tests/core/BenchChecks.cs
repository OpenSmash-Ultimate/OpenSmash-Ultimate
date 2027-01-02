// SPDX-License-Identifier: GPL-3.0-or-later
// Unit tests for OpenSmashBenchFallback (fallback planning, fail-fast evaluation, gate invalidation, JSON I/O)
// and Arena v2 benchmark protocol extensions (BenchmarkRequired = 58, --os-status bench_ok, --action benchmark done).
using System;
using System.IO;
using System.Linq;
using OpenSmash.Core;
using OpenSmash.Core.Arena;
using OpenSmash.Core.Bench;

static class BenchChecks
{
    public static void Run(Action<bool, string> check)
    {
        // ParseScale
        check(OpenSmashBenchFallback.ParseScale("auto", out bool a) == 1.0 && a, "os bench scale: auto");
        check(OpenSmashBenchFallback.ParseScale("0.25", out a) == 0.25 && !a, "os bench scale: 0.25");
        check(OpenSmashBenchFallback.ParseScale("0.1", out a) == 0.25 && !a, "os bench scale: below min clamped to 0.25");
        check(OpenSmashBenchFallback.ParseScale("6.0", out a) == 4.0 && !a, "os bench scale: above max clamped to 4.0");
        check(OpenSmashBenchFallback.ParseScale("1.5", out a) == 1.5 && !a, "os bench scale: 1.5");

        // Evaluate (normal + fail-fast + error)
        var v = OpenSmashBenchFallback.Evaluate(59.9, 0.3);
        check(v.Eligible && v.Reason == null, "os bench eval: 59.9 fps / 0.3% late passes");
        v = OpenSmashBenchFallback.Evaluate(53.2, 1.0);
        check(!v.Eligible && v.Reason.Contains("53.2 FPS"), "os bench eval: low fps fails");
        v = OpenSmashBenchFallback.Evaluate(59.5, 4.1);
        check(!v.Eligible && v.Reason.Contains("4.1% late"), "os bench eval: high late_pct fails");
        v = OpenSmashBenchFallback.Evaluate(41.0, 62.5, failFast: true);
        check(!v.Eligible && v.FailFast && v.Reason.Contains("stopped early") && v.Reason.Contains("41.0 FPS"), "os bench eval: fail-fast reports early stop");
        v = OpenSmashBenchFallback.Evaluate(double.NaN, double.NaN, error: "FREEZE-LOAD: stuck");
        check(!v.Eligible && v.Reason.Contains("FREEZE-LOAD"), "os bench eval: error propagated");

        // Plan: auto + vulkan -> [current, 1.0, 0.5, 0.25, d3d11+1.0, d3d11+0.5, d3d11+0.25]
        var p = OpenSmashBenchFallback.Plan("auto", "vulkan");
        check(p.Count == 7 && !p[0].IsFallback, "os bench plan (auto, vulkan): 7 steps");
        check(p[1].RenderScale == 1.0 && p[1].Renderer == null, "os bench plan: step 1 drops auto to 1.0");
        check(p[2].RenderScale == 0.5 && p[2].Renderer == null, "os bench plan: step 2 drops to 0.5");
        check(p[3].RenderScale == 0.25 && p[3].Renderer == null, "os bench plan: step 3 drops to 0.25");
        check(p[4].Renderer == "direct3d11" && p[4].RenderScale == 1.0, "os bench plan: step 4 switches to D3D11 1.0");
        check(p[5].Renderer == "direct3d11" && p[5].RenderScale == 0.5, "os bench plan: step 5 D3D11 0.5");
        check(p[6].Renderer == "direct3d11" && p[6].RenderScale == 0.25, "os bench plan: step 6 D3D11 0.25");

        // Plan: 1.0 + direct3d11 -> [current, 0.5, 0.25, vulkan, vulkan+0.5, vulkan+0.25]
        p = OpenSmashBenchFallback.Plan("1", "direct3d11");
        check(p.Count == 6 && p[1].RenderScale == 0.5 && p[2].RenderScale == 0.25, "os bench plan (1, d3d11): skips redundant 1.0");
        check(p[3].Renderer == "vulkan" && p[3].RenderScale == null, "os bench plan (1, d3d11): alt renderer starts at current scale (null)");
        check(p[4].Renderer == "vulkan" && p[4].RenderScale == 0.5 && p[5].Renderer == "vulkan" && p[5].RenderScale == 0.25, "os bench plan (1, d3d11): alt renderer 0.5 -> 0.25");

        // Plan: 0.25 + direct3d11 -> [current, vulkan (at 0.25)]
        p = OpenSmashBenchFallback.Plan("0.25", "direct3d11");
        check(p.Count == 2 && p[1].Renderer == "vulkan" && p[1].RenderScale == null, "os bench plan (0.25, d3d11): only tries alternate renderer");

        // Plan without alternate renderer (macOS)
        p = OpenSmashBenchFallback.Plan("1", "vulkan", includeAlternateRenderer: false);
        check(p.Count == 3 && p.All(x => x.Renderer == null), "os bench plan (no alt renderer): scale-only");

        // Gate evaluation
        var g = OpenSmashBenchFallback.EvaluateGate(null, "1", "auto", new[] { "NVIDIA GeForce RTX 4070" });
        check(!g.Ok && g.Code == "no_pass", "os bench gate: missing pass blocks");

        var pass1 = new OpenSmashBenchPassRecord { Eligible = true, RenderScale = 1.0, RenderScaleAuto = false, Renderer = "vulkan", Gpu = "NVIDIA GeForce RTX 4070", FpsAvg = 60.0, LatePct = 0.2 };
        check(OpenSmashBenchFallback.EvaluateGate(pass1, "1", "vulkan", new[] { "NVIDIA GeForce RTX 4070" }).Ok, "os bench gate: exact match passes");
        check(OpenSmashBenchFallback.EvaluateGate(pass1, "0.5", "vulkan", new[] { "NVIDIA GeForce RTX 4070" }).Ok, "os bench gate: lower scale stays valid");
        g = OpenSmashBenchFallback.EvaluateGate(pass1, "auto", "vulkan", new[] { "NVIDIA GeForce RTX 4070" });
        check(!g.Ok && g.Code == "scale_raised", "os bench gate: auto blocked when only fixed 1.0x passed (1440p/4K auto > 1x)");
        var passAuto = new OpenSmashBenchPassRecord { Eligible = true, RenderScale = 1.0, RenderScaleAuto = true, Renderer = "vulkan", Gpu = "NVIDIA GeForce RTX 4070" };
        check(OpenSmashBenchFallback.EvaluateGate(passAuto, "auto", "vulkan", new[] { "NVIDIA GeForce RTX 4070" }).Ok, "os bench gate: auto passes when auto passed");
        check(OpenSmashBenchFallback.EvaluateGate(passAuto, "1", "vulkan", new[] { "NVIDIA GeForce RTX 4070" }).Ok, "os bench gate: fixed 1.0x stays valid when auto passed");
        g = OpenSmashBenchFallback.EvaluateGate(pass1, "1.5", "vulkan", new[] { "NVIDIA GeForce RTX 4070" });
        check(!g.Ok && g.Code == "scale_raised", "os bench gate: raising scale invalidates");
        g = OpenSmashBenchFallback.EvaluateGate(pass1, "1", "direct3d11", new[] { "NVIDIA GeForce RTX 4070" });
        check(!g.Ok && g.Code == "renderer_changed", "os bench gate: changing renderer invalidates");
        g = OpenSmashBenchFallback.EvaluateGate(pass1, "1", "vulkan", new[] { "AMD Radeon RX 7600" });
        check(!g.Ok && g.Code == "gpu_changed", "os bench gate: changing GPU invalidates");

        var passHalf = new OpenSmashBenchPassRecord { Eligible = true, RenderScale = 0.5, RenderScaleAuto = false, Renderer = "direct3d11", Gpu = "Intel Iris Xe" };
        g = OpenSmashBenchFallback.EvaluateGate(passHalf, "auto", "direct3d11", new[] { "Intel Iris Xe" });
        check(!g.Ok && g.Code == "scale_raised", "os bench gate: auto (>=1x) blocked when only 0.5x passed");
        check(OpenSmashBenchFallback.EvaluateGate(passHalf, "0.5", "direct3d11", new[] { "Intel Iris Xe" }).Ok, "os bench gate: 0.5x + d3d11 passes");

        // Flat pass JSON round-trip (readable by runtime/perf_bench.c)
        string tmp = Directory.CreateTempSubdirectory("opensmash-bench-").FullName;
        try
        {
            OpenSmashBenchFallback.SavePass(tmp, passHalf);
            string raw = File.ReadAllText(OpenSmashBenchFallback.PassPath(tmp));
            check(raw.Contains("\"eligible\":true") && raw.Contains("\"render_scale\":0.5") && raw.Contains("\"renderer\":\"direct3d11\""), "os bench pass: flat JSON keys");
            var loaded = OpenSmashBenchFallback.LoadPass(tmp);
            check(loaded != null && loaded.Eligible && loaded.RenderScale == 0.5 && loaded.Renderer == "direct3d11" && loaded.Gpu == "Intel Iris Xe", "os bench pass: file round-trip");
        }
        finally { Directory.Delete(tmp, true); }

        // Parse runtime perf_bench.c result JSON
        var parsed = OpenSmashBenchFallback.ParseResultJson("{\"format\":1,\"ok\":false,\"fail_fast\":true,\"renderer\":\"vulkan\",\"render_scale\":1.0,\"match\":{\"frames\":910,\"seconds\":20.2,\"fps_avg\":45.05,\"fps_low1\":34.1,\"ft_p99\":29.4,\"late_pct\":64.2,\"stutters\":3}}");
        check(parsed != null && !parsed.Ok && parsed.FailFast && parsed.Frames == 910 && Math.Abs(parsed.FpsAvg - 45.05) < 0.01 && Math.Abs(parsed.LatePct - 64.2) < 0.01, "os bench result JSON parse");

        // Active GPU parsing from benchmark.log (handles names containing parentheses like Radeon(TM))
        check(OpenSmashBenchFallback.ParseActiveGpu("[gfx] drawing with NVIDIA GeForce RTX 5060 Ti (vendor 0x10de, driver 32.0.16.2147)") == "NVIDIA GeForce RTX 5060 Ti",
            "os bench gpu: D3D11 drawing with");
        check(OpenSmashBenchFallback.ParseActiveGpu("[vulkan] drawing with AMD Radeon(TM) Graphics (Vulkan 1.3.280, driver AMD)") == "AMD Radeon(TM) Graphics",
            "os bench gpu: Vulkan drawing with (with parens in name)");
        check(OpenSmashBenchFallback.ParseActiveGpu("[vulkan] drawing with First GPU (Vulkan 1.3)\n[gfx] drawing with Second GPU (vendor 0x10de)") == "Second GPU",
            "os bench gpu: picks latest drawing with line");
        check(OpenSmashBenchFallback.ParseActiveGpu("no gpu line here") == null, "os bench gpu: missing returns null");

        // Arena v2 protocol benchmark extensions
        check(ArenaCodes.BenchmarkRequired == 58 && ArenaCodes.Name(ArenaCodes.BenchmarkRequired) == "benchmark_required" && ArenaCodes.OfferFor(58, "benchmark") == ArenaOffer.RunBenchmark,
            "arena v2: BenchmarkRequired code 58 -> RunBenchmark");
        var statusLine = ArenaLine.Parse("{\"v\":1,\"ev\":\"status\",\"installed\":true,\"ready\":true,\"version\":\"0.2.97\",\"protocol\":2,\"commands\":[\"play\",\"action\",\"settings-get\",\"settings-set\"],\"bench_ok\":false,\"bench_code\":\"no_pass\",\"bench_reason\":\"Run the benchmark\"}");
        var st = ArenaCard.FromInstall(statusLine, SemVer.Parse("0.2.97"), @"C:\Arena\SSBU-Arena.exe", null);
        check(st.NeedsBenchmark && st.BenchCode == "no_pass" && st.BenchReason == "Run the benchmark", "arena state: NeedsBenchmark from --os-status");
        var doneLine = ArenaLine.Parse("{\"v\":2,\"ev\":\"done\",\"ok\":true,\"code\":0,\"result\":\"passed_fallback\",\"eligible\":true,\"fallback_used\":true,\"applied_scale\":\"0.5\",\"applied_black_bg\":true,\"applied_label\":\"0.5x resolution scale + black stage backgrounds\",\"fps_avg\":60.0,\"late_pct\":0.1,\"bench_ok\":false,\"attempts\":[\"Attempt 1\",\"Attempt 2\"]}");
        var after = ArenaCard.Apply(ArenaCard.Begin(st, "action:benchmark"), doneLine);
        check(after.LastBenchmark != null && after.LastBenchmark.Eligible && after.LastBenchmark.FallbackUsed && after.LastBenchmark.AppliedScale == "0.5" && after.LastBenchmark.AppliedBlackBg && after.LastBenchmark.Attempts.Length == 2,
            "arena state: LastBenchmark populated from --action benchmark done");
    }
}
