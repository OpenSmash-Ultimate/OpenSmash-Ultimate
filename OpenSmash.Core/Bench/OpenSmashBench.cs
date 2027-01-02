// SPDX-License-Identifier: GPL-3.0-or-later
// OpenSmash 60 FPS benchmark fallback planner, result evaluation, and pass stamp (config/benchmark_pass.json).
// Covers Vanilla, Modded, and HDR together (all share config/display.ini).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenSmash.Core.Bench
{
    public sealed class OpenSmashBenchOverride
    {
        public double? RenderScale;          // null: keep display.ini as-is; else SSBU_RENDER_SCALE
        public string Renderer;              // null: keep display.ini as-is; else SSBU_RENDERER ("direct3d11" | "vulkan")
        public bool IsFallback => RenderScale.HasValue || !string.IsNullOrEmpty(Renderer);
        public string Label => OpenSmashBenchFallback.DescribeOverride(this);
    }

    public sealed class OpenSmashBenchVerdict
    {
        public bool Eligible;
        public bool FailFast;
        public string Reason;
    }

    public sealed class OpenSmashBenchPassRecord
    {
        public int Format = 1;
        public bool Eligible;
        public double RenderScale = 1.0;
        public bool RenderScaleAuto;
        public string Renderer = "auto";
        public string Gpu = "";
        public double FpsAvg;
        public double LatePct;
        public string When = "";
    }

    public sealed class OpenSmashBenchGateCheck
    {
        public bool Ok;
        public string Code;                  // null when Ok; else "no_pass" | "scale_raised" | "renderer_changed" | "gpu_changed"
        public string Reason;
    }

    public sealed class OpenSmashBenchMetrics
    {
        public bool Ok;
        public bool FailFast;
        public string Error;
        public string Renderer;
        public double RenderScale = 1.0;
        public bool RenderScaleAuto;
        public int Frames;
        public double Seconds;
        public double FpsAvg = double.NaN;
        public double FpsLow1 = double.NaN;
        public double FtAvg = double.NaN;
        public double FtP99 = double.NaN;
        public double FtMax = double.NaN;
        public double LatePct = double.NaN;
        public long Stutters;
    }

    public static class OpenSmashBenchFallback
    {
        public const double MinMatchFps = 59.0;
        public const double MaxMatchLatePct = 2.0;
        public static readonly double[] FallbackScales = { 1.0, 0.5, 0.25 };

        /// <summary>SSBU_BENCH_GATE=0 disables the pre-online benchmark gate (for developer testing)</summary>
        public static bool GateEnabled => Environment.GetEnvironmentVariable("SSBU_BENCH_GATE") != "0";

        /// <summary>SSBU_BENCH_RETRY=0 disables automatic fallback retries (single baseline run only)</summary>
        public static bool RetryEnabled => Environment.GetEnvironmentVariable("SSBU_BENCH_RETRY") != "0";

        public static double ParseScale(string raw, out bool isAuto)
        {
            isAuto = false;
            if (string.IsNullOrWhiteSpace(raw)) return 1.0;
            string t = raw.Trim();
            if (t.Equals("auto", StringComparison.OrdinalIgnoreCase)) { isAuto = true; return 1.0; }
            if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || double.IsNaN(v) || double.IsInfinity(v) || v <= 0)
                return 1.0;
            if (v < 0.25) return 0.25;
            if (v > 4.0) return 4.0;
            return v;
        }

        public static string NormalizeRenderer(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "auto";
            string t = raw.Trim().ToLowerInvariant();
            if (t == "direct3d11" || t == "d3d11" || t == "dxvk") return "direct3d11";
            if (t == "vulkan") return "vulkan";
            return "auto";
        }

        /// <summary>returns the alternate renderer to try if the current renderer fails to hold 60 FPS</summary>
        public static string AlternateRenderer(string currentRendererRaw)
        {
            string cur = NormalizeRenderer(currentRendererRaw);
            // On Windows/Linux, "auto" defaults to Vulkan on AMD/NVIDIA/Intel cards, so Direct3D 11 is the alternate.
            if (cur == "direct3d11") return "vulkan";
            return "direct3d11";
        }

        public static OpenSmashBenchVerdict Evaluate(double fpsAvg, double latePct, bool failFast = false, string error = null)
        {
            if (!string.IsNullOrWhiteSpace(error))
                return new OpenSmashBenchVerdict { Eligible = false, FailFast = failFast, Reason = error };
            if (failFast)
            {
                var parts = new List<string>();
                if (!double.IsNaN(fpsAvg))
                    parts.Add("stopped early at " + fpsAvg.ToString("0.0", CultureInfo.InvariantCulture) + " FPS (need " + MinMatchFps.ToString("0", CultureInfo.InvariantCulture) + "+)");
                else
                    parts.Add("stopped early (could not hold 60 FPS)");
                if (!double.IsNaN(latePct) && latePct >= MaxMatchLatePct)
                    parts.Add(latePct.ToString("0.0", CultureInfo.InvariantCulture) + "% late frames");
                return new OpenSmashBenchVerdict { Eligible = false, FailFast = true, Reason = string.Join("; ", parts) };
            }
            if (double.IsNaN(fpsAvg) || double.IsNaN(latePct))
                return new OpenSmashBenchVerdict { Eligible = false, Reason = "match was not measured" };

            var reasons = new List<string>();
            if (fpsAvg < MinMatchFps)
                reasons.Add("averaged " + fpsAvg.ToString("0.0", CultureInfo.InvariantCulture) + " FPS (need " + MinMatchFps.ToString("0", CultureInfo.InvariantCulture) + "+)");
            if (latePct >= MaxMatchLatePct)
                reasons.Add(latePct.ToString("0.0", CultureInfo.InvariantCulture) + "% late frames (need < " + MaxMatchLatePct.ToString("0", CultureInfo.InvariantCulture) + "%)");
            return new OpenSmashBenchVerdict
            {
                Eligible = reasons.Count == 0,
                Reason = reasons.Count == 0 ? null : string.Join("; ", reasons),
            };
        }

        /// <summary>builds the ordered fallback ladder for OpenSmash (display.ini):
        ///   0. current settings
        ///   1..k. step down render_scale on current renderer (1.0 if auto/>1x -> 0.5 -> 0.25)
        ///   k+1..n. alternate renderer (D3D11 &lt;-&gt; Vulkan) at min(current, 1.0) -> 0.5 -> 0.25</summary>
        public static List<OpenSmashBenchOverride> Plan(string currentScaleRaw, string currentRendererRaw, bool includeAlternateRenderer = true)
        {
            double curScale = ParseScale(currentScaleRaw, out bool isAuto);
            string alt = includeAlternateRenderer ? AlternateRenderer(currentRendererRaw) : null;
            var plan = new List<OpenSmashBenchOverride> { new OpenSmashBenchOverride() };

            // Step 1: lower render_scale on current renderer
            foreach (double target in FallbackScales)
            {
                bool lighter = target == 1.0
                    ? (isAuto || curScale > 1.001)
                    : (isAuto || curScale > target + 0.001);
                if (!lighter) continue;
                plan.Add(new OpenSmashBenchOverride { RenderScale = target, Renderer = null });
            }

            // Step 2: try alternate renderer (at current capped <= 1.0, then 0.5, then 0.25)
            if (!string.IsNullOrEmpty(alt))
            {
                double startScale = isAuto ? 1.0 : Math.Min(curScale, 1.0);
                var altScales = new List<double>();
                if (startScale > 0.501) altScales.Add(startScale >= 0.999 ? 1.0 : startScale);
                if (startScale > 0.251) altScales.Add(0.5);
                altScales.Add(0.25);
                double prev = double.MaxValue;
                foreach (double s in altScales)
                {
                    if (s >= prev - 0.001) continue;
                    prev = s;
                    double? scaleOv = (!isAuto && Math.Abs(s - curScale) < 0.001) ? null : (double?)s;
                    plan.Add(new OpenSmashBenchOverride { RenderScale = scaleOv, Renderer = alt });
                }
            }

            return plan;
        }

        public static string DescribeRenderer(string r) => NormalizeRenderer(r) switch
        {
            "direct3d11" => "Direct3D 11",
            "vulkan" => "Vulkan",
            _ => "Auto",
        };

        public static string DescribeOverride(OpenSmashBenchOverride ov)
        {
            if (ov == null || !ov.IsFallback) return "current settings";
            var parts = new List<string>();
            if (ov.RenderScale.HasValue)
                parts.Add(ov.RenderScale.Value.ToString("0.##", CultureInfo.InvariantCulture) + "x render scale");
            if (!string.IsNullOrEmpty(ov.Renderer))
                parts.Add(DescribeRenderer(ov.Renderer));
            return string.Join(" + ", parts);
        }

        public static OpenSmashBenchGateCheck EvaluateGate(
            OpenSmashBenchPassRecord pass, string currentScaleRaw, string currentRendererRaw, IEnumerable<string> presentGpus = null)
        {
            if (pass == null || !pass.Eligible)
                return new OpenSmashBenchGateCheck
                {
                    Ok = false,
                    Code = "no_pass",
                    Reason = "Public online play requires a passing 60 FPS benchmark on this PC.",
                };

            double curScale = ParseScale(currentScaleRaw, out bool curAuto);
            double passScale = ParseScale(pass.RenderScale.ToString("0.###", CultureInfo.InvariantCulture), out _);
            if (curAuto)
            {
                if (!pass.RenderScaleAuto)
                    return new OpenSmashBenchGateCheck
                    {
                        Ok = false,
                        Code = "scale_raised",
                        Reason = "Render scale (Auto) can exceed what passed the benchmark ("
                                 + passScale.ToString("0.##", CultureInfo.InvariantCulture) + "x). Pick a fixed scale or re-run the benchmark.",
                    };
            }
            else if (curScale > passScale + 0.001)
            {
                return new OpenSmashBenchGateCheck
                {
                    Ok = false,
                    Code = "scale_raised",
                    Reason = "Render scale (" + curScale.ToString("0.##", CultureInfo.InvariantCulture) + "x) is higher than what passed the benchmark ("
                             + passScale.ToString("0.##", CultureInfo.InvariantCulture) + "x). Lower it back or re-run the benchmark.",
                };
            }

            string passRen = NormalizeRenderer(pass.Renderer);
            string curRen = NormalizeRenderer(currentRendererRaw);
            if (passRen != "auto" && curRen != passRen)
                return new OpenSmashBenchGateCheck
                {
                    Ok = false,
                    Code = "renderer_changed",
                    Reason = "Renderer (" + DescribeRenderer(curRen) + ") changed since the benchmark passed on "
                             + DescribeRenderer(passRen) + ". Switch back or re-run the benchmark.",
                };

            if (!string.IsNullOrWhiteSpace(pass.Gpu) && pass.Gpu.Trim() != "?" && presentGpus != null)
            {
                var list = presentGpus.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim()).ToList();
                if (list.Count > 0 && !GpuMatchesAny(pass.Gpu.Trim(), list))
                    return new OpenSmashBenchGateCheck
                    {
                        Ok = false,
                        Code = "gpu_changed",
                        Reason = "Your graphics hardware changed since the last benchmark (" + pass.Gpu.Trim() + "). Re-run the benchmark.",
                    };
            }

            return new OpenSmashBenchGateCheck { Ok = true };
        }

        public static bool GpuMatchesAny(string passGpu, IEnumerable<string> adapters)
        {
            if (string.IsNullOrWhiteSpace(passGpu) || adapters == null) return true;
            string p = passGpu.Trim();
            foreach (var a in adapters)
            {
                if (string.IsNullOrWhiteSpace(a)) continue;
                string t = a.Trim();
                if (t.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0 || p.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        /// <summary>parses the actual active rendering GPU name from benchmark.log ([gfx]/[vulkan] drawing with ...).</summary>
        public static string ParseActiveGpu(string logText)
        {
            if (string.IsNullOrEmpty(logText)) return null;
            var matches = Regex.Matches(logText, @"\[(?:gfx|vulkan)\]\s+drawing with (.+?)\s+\((?:vendor|Vulkan)\b");
            if (matches.Count > 0)
            {
                string name = matches[matches.Count - 1].Groups[1].Value.Trim();
                if (!string.IsNullOrEmpty(name)) return name;
            }
            return null;
        }

        public static List<string> InstalledGpus()
        {
            var res = new List<string>();
            if (!OperatingSystem.IsWindows()) return res;
            try
            {
                using var cls = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
                if (cls == null) return res;
                foreach (var sub in cls.GetSubKeyNames())
                {
                    if (sub.Length != 4 || !sub.All(char.IsDigit)) continue;
                    try
                    {
                        using var k = cls.OpenSubKey(sub);
                        string desc = k?.GetValue("DriverDesc")?.ToString();
                        if (!string.IsNullOrWhiteSpace(desc)) res.Add(desc.Trim());
                    }
                    catch { }
                }
            }
            catch { }
            return res;
        }

        public static string PassPath(string projectRoot) => Path.Combine(projectRoot, "config", "benchmark_pass.json");

        /// <summary>flat JSON line readable by both C# and runtime/perf_bench.c</summary>
        public static string SerializePass(OpenSmashBenchPassRecord r)
        {
            if (r == null) return "{}";
            using var ms = new MemoryStream();
            using (var jw = new Utf8JsonWriter(ms))
            {
                jw.WriteStartObject();
                jw.WriteNumber("format", r.Format);
                jw.WriteBoolean("eligible", r.Eligible);
                jw.WriteNumber("render_scale", Math.Round(r.RenderScale, 3));
                jw.WriteBoolean("render_scale_auto", r.RenderScaleAuto);
                jw.WriteString("renderer", NormalizeRenderer(r.Renderer));
                jw.WriteString("gpu", r.Gpu ?? "");
                jw.WriteNumber("fps_avg", double.IsNaN(r.FpsAvg) ? 0 : Math.Round(r.FpsAvg, 2));
                jw.WriteNumber("late_pct", double.IsNaN(r.LatePct) ? 0 : Math.Round(r.LatePct, 2));
                jw.WriteString("when", r.When ?? "");
                jw.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        public static OpenSmashBenchPassRecord DeserializePass(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var r = doc.RootElement;
                if (r.ValueKind != JsonValueKind.Object) return null;
                var rec = new OpenSmashBenchPassRecord();
                if (r.TryGetProperty("format", out var fv) && fv.TryGetInt32(out int fi)) rec.Format = fi;
                if (r.TryGetProperty("eligible", out var ev) && ev.ValueKind is JsonValueKind.True or JsonValueKind.False) rec.Eligible = ev.GetBoolean();
                if (r.TryGetProperty("render_scale", out var sv) && sv.TryGetDouble(out double sd)) rec.RenderScale = sd;
                if (r.TryGetProperty("render_scale_auto", out var av) && av.ValueKind is JsonValueKind.True or JsonValueKind.False) rec.RenderScaleAuto = av.GetBoolean();
                if (r.TryGetProperty("renderer", out var rv) && rv.ValueKind == JsonValueKind.String) rec.Renderer = NormalizeRenderer(rv.GetString());
                if (r.TryGetProperty("gpu", out var gv) && gv.ValueKind == JsonValueKind.String) rec.Gpu = gv.GetString() ?? "";
                if (r.TryGetProperty("fps_avg", out var fpsv) && fpsv.TryGetDouble(out double fpsd)) rec.FpsAvg = fpsd;
                if (r.TryGetProperty("late_pct", out var lv) && lv.TryGetDouble(out double ld)) rec.LatePct = ld;
                if (r.TryGetProperty("when", out var wv) && wv.ValueKind == JsonValueKind.String) rec.When = wv.GetString() ?? "";
                return rec;
            }
            catch { return null; }
        }

        public static OpenSmashBenchPassRecord LoadPass(string projectRoot)
        {
            try
            {
                string path = PassPath(projectRoot);
                return File.Exists(path) ? DeserializePass(File.ReadAllText(path, Encoding.UTF8)) : null;
            }
            catch { return null; }
        }

        public static void SavePass(string projectRoot, OpenSmashBenchPassRecord rec)
        {
            if (string.IsNullOrEmpty(projectRoot) || rec == null) return;
            string path = PassPath(projectRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, SerializePass(rec) + "\n", new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }

        public static void ClearPass(string projectRoot)
        {
            try { string p = PassPath(projectRoot); if (File.Exists(p)) File.Delete(p); } catch { }
        }

        public static OpenSmashBenchMetrics ParseResultJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var r = doc.RootElement;
                if (r.ValueKind != JsonValueKind.Object) return null;
                var m = new OpenSmashBenchMetrics();
                if (r.TryGetProperty("ok", out var okv) && okv.ValueKind is JsonValueKind.True or JsonValueKind.False) m.Ok = okv.GetBoolean();
                if (r.TryGetProperty("fail_fast", out var ffv) && ffv.ValueKind is JsonValueKind.True or JsonValueKind.False) m.FailFast = ffv.GetBoolean();
                if (r.TryGetProperty("error", out var ev) && ev.ValueKind == JsonValueKind.String) m.Error = ev.GetString();
                if (r.TryGetProperty("renderer", out var rv) && rv.ValueKind == JsonValueKind.String) m.Renderer = rv.GetString();
                if (r.TryGetProperty("render_scale", out var sv) && sv.TryGetDouble(out double sd)) m.RenderScale = sd;
                if (r.TryGetProperty("render_scale_auto", out var av) && av.ValueKind is JsonValueKind.True or JsonValueKind.False) m.RenderScaleAuto = av.GetBoolean();
                if (r.TryGetProperty("match", out var mv) && mv.ValueKind == JsonValueKind.Object)
                {
                    if (mv.TryGetProperty("frames", out var x) && x.TryGetInt32(out int xi)) m.Frames = xi;
                    if (mv.TryGetProperty("seconds", out x) && x.TryGetDouble(out double xd)) m.Seconds = xd;
                    if (mv.TryGetProperty("fps_avg", out x) && x.TryGetDouble(out xd)) m.FpsAvg = xd;
                    if (mv.TryGetProperty("fps_low1", out x) && x.TryGetDouble(out xd)) m.FpsLow1 = xd;
                    if (mv.TryGetProperty("ft_avg", out x) && x.TryGetDouble(out xd)) m.FtAvg = xd;
                    if (mv.TryGetProperty("ft_p99", out x) && x.TryGetDouble(out xd)) m.FtP99 = xd;
                    if (mv.TryGetProperty("ft_max", out x) && x.TryGetDouble(out xd)) m.FtMax = xd;
                    if (mv.TryGetProperty("late_pct", out x) && x.TryGetDouble(out xd)) m.LatePct = xd;
                    if (mv.TryGetProperty("stutters", out x) && x.TryGetInt64(out long xl)) m.Stutters = xl;
                }
                return m;
            }
            catch { return null; }
        }
    }
}
