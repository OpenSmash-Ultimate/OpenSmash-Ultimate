// Installer progress parsing for the shared launcher.
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Globalization;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
        void ResetSteps()
        {
            _steps.Clear(); _stepSeen.Clear();
            _overallProgress = 0;
            _jsonSeen = false; _fallbackN = 0; _stepNames = null; _lists.Clear(); _outer = null;
            _errMsg = _errShown = _errHint = _errAction = _doneMsg = "";
            _doneOk = null;
        }

        void UpdateOverallProgress()
        {
            double total = 0, done = 0, inner = -1;
            if (_outer != null && _steps.Count > 0) inner = _steps.Sum(step => step.Est * Fraction(step)) / _steps.Sum(step => step.Est);
            foreach (var step in _outer ?? _steps)
            {
                total += step.Est;
                done += step.Est * (inner >= 0 && step.State == "run" ? inner : Fraction(step));
            }
            // Linux shader preparation runs separately after the backend finishes (the Mac's is part of its build).
            if (Project?.Platform is not (OpenSmash.Core.DesktopPlatform.Windows or OpenSmash.Core.DesktopPlatform.MacOS)
                && !(_outer ?? _steps).Any(step => step.Id == "shaders")) total += ShaderSeconds;
            if (total > 0) _overallProgress = Math.Max(_overallProgress, Math.Min(.99, done / total));
        }

        // One step can print several bars, one after the other, each from 0 to 100 %: Linux and the Mac write the C, then compile it (Windows
        // has one bar for both); the shaders are translated, then the graphics driver makes its pipelines; on Windows the plugins are
        // tried in the game after the link, and on the Mac the shaders are a part of the build too, its longest. The first bar at its end stood for the whole step, and the page stayed at 90 % through nearly
        // all the compiling. So each has its part of the step, about as long as it takes.
        const double ShaderSeconds = 400, LinksPlugins = .8, TranslatesShaders = .08;
        bool OnWindows => Project?.Platform == OpenSmash.Core.DesktopPlatform.Windows;
        bool OnMac => Project?.Platform == OpenSmash.Core.DesktopPlatform.MacOS;
        double WritesC => OnMac ? .08 : .2;     // (up to here the C is written,)
        double CompilesC => OnMac ? .2 : 1;     // (and up to here it is compiled)
        static bool IsBuild(Step step) => step.Title.Contains("build the game", StringComparison.OrdinalIgnoreCase);
        static bool IsShaders(Step step) => step.Title.Contains("shader", StringComparison.OrdinalIgnoreCase);
        void Reached(Step step, double from, double to, double part) => step.Share = Math.Max(step.Share, from + (to - from) * Math.Clamp(part, 0, 1));
        void ReachedByBar(Step step, double part)
        {
            if (IsShaders(step)) Reached(step, 0, TranslatesShaders, part);
            else if (!IsBuild(step)) Reached(step, 0, 1, part);
            else if (OnWindows) Reached(step, 0, LinksPlugins, part);
            else if (step.Compiles) Reached(step, WritesC, CompilesC, part);
            else Reached(step, 0, WritesC, part);
        }

        static double Fraction(Step step) => step.State is "done" or "skip" or "dry" ? 1
            : step.Share >= 0 ? step.Share : step.Total > 0 ? Math.Clamp(step.Done / step.Total, 0, 1) : 0;

        // The scripts number their steps ("[4/9] Copy the game's program (dump\exefs)") and never list them first, so the names of
        // the steps to come are read from the scripts themselves. The installer's list has "Build the game" in it, and that
        // build (tools/build_game.py) numbers steps of its own: they take the page meanwhile, as a part of the installer's step.
        string[]? _stepNames;
        readonly Dictionary<string, List<Step>> _lists = [];
        List<Step>? _outer;

        string[]? NamesIn(string script, int n, int i, string title)
        {
            string file = Project?.PathIn("tools", script) ?? ""; if (!File.Exists(file)) return null;
            var names = new string[n]; string text; try { text = File.ReadAllText(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
            foreach (Match m in Regex.Matches(text, @"(?<q>['""])(?:\\n)?\[(?<k>\d+)/(?<n>\d+)\] (?<t>.+?)\k<q>|step_header\((?<k>\d+), ""(?<t>[^""]+)""\)"))
                if ((!m.Groups["n"].Success || m.Groups["n"].Value == n.ToString(CultureInfo.InvariantCulture)) && int.Parse(m.Groups["k"].Value, CultureInfo.InvariantCulture) is int k && k >= 1 && k <= n)
                    names[k - 1] ??= ShortTitle(m.Groups["t"].Value);
            return names[i - 1] == title && names.All(name => name != null) ? names : null;
        }

        void StepList(int n, int i, string title)
        {
            if (_steps.Count > 0 && _fallbackN == n && (_stepNames == null || _stepNames[i - 1] == title)) return;
            string installer = Project?.Platform switch { OpenSmash.Core.DesktopPlatform.Windows => "install_opensmash.ps1", OpenSmash.Core.DesktopPlatform.MacOS => "mac/install_mac.py", _ => "linux/install_linux.py" };
            string from = installer; var names = NamesIn(installer, n, i, title);
            if (names == null) { from = "build_game.py"; names = NamesIn(from, n, i, title); }
            if (names == null && _steps.Count > 0 && _fallbackN == n) return;   // (the same list, a step named another way)
            bool inside = from != installer && _lists.TryGetValue(installer, out _outer) && _outer.Any(step => step.State == "run"); if (!inside) _outer = null;
            _fallbackN = n; _stepNames = names; _steps.Clear();
            if (names != null && _lists.TryGetValue(from, out var before)) { _steps.AddRange(before); return; }
            for (int k = 1; k <= n; k++) AddStep("s" + k, names?[k - 1] ?? OpenSmash.Launcher.UiLocale.Format("Step {0}", k), names != null ? EstFor(names[k - 1]) : 30);
            // (Linux prepares them after the build, and the steps say so from the start: SetupMenu.cs SetupShaders)
            if (from == installer && names != null && !OnWindows && !OnMac && !_jobDry && ShaderGate() != null) AddStep("shaders", "Prepare the shaders", ShaderSeconds);
            if (names != null) _lists[from] = [.. _steps];
        }

        Step AddStep(string id, string title, double est)
        {
            var s = new Step { Id = id, Title = title, Est = est > 0 ? est : 10 };
            _steps.Add(s);
            return s;
        }

        /// <summary>the setup's own last step, a quarter of a minute: the first save (Core/FirstSave.cs)</summary>
        public void SaveStep()
        {
            if (_outer != null) { var all = _outer.ToList(); _outer = null; _steps.Clear(); _steps.AddRange(all); }
            foreach (var one in _steps.Where(one => one.State == "run")) SetStepState(one, "done", null, "");
            SetStepState(AddStep("save", "Making your save file", 15), "run", null, ""); UpdateOverallProgress();
        }

        void SetStepState(Step s, string state, double? secs, string msg)
        {
            if (s.State != state) InvalidateVisual();   // (a step that begins or ends is worth a look: the page moves again)
            s.State = state;
            if (state == "run" && s.T0 == null) s.T0 = OpenSmash.Core.SteadyClock.UtcNow;
            if (secs is double v && v > 0) s.Secs = v;
            else if ((state is "done" or "fail" or "stop") && s.T0 != null && s.Secs <= 0) s.Secs = (OpenSmash.Core.SteadyClock.UtcNow - s.T0.Value).TotalSeconds;
            if (msg != "") s.Msg = msg;
            if (state == "done" && s.Total > 0) s.Done = s.Total;
        }

        void HandleEvent(JsonElement e)
        {
            _jsonSeen = true;
            switch (Str(e, "ev"))
            {
                case "plan":
                    _steps.Clear();
                    if (e.TryGetProperty("steps", out var list) && list.ValueKind == JsonValueKind.Array)
                        foreach (var p in list.EnumerateArray())
                        {
                            string id = Str(p, "id");
                            if (id == "") id = "s" + _steps.Count;
                            string title = Str(p, "title");
                            AddStep(id, title != "" ? title : id, Num(p, "est_s") ?? 0);
                        }
                    break;
                case "step":
                {
                    string id = Str(e, "id");
                    var s = GetStep(id) ?? AddStep(id, id, 10);
                    string m = Str(e, "msg");
                    double? secs = Num(e, "secs");
                    switch (Str(e, "state"))
                    {
                        case "start": SetStepState(s, "run", null, m); break;
                        case "done": SetStepState(s, "done", secs, m); break;
                        case "skip": SetStepState(s, "skip", secs, m); break;
                        case "dry": SetStepState(s, "dry", null, m); break;
                        case "fail":
                            SetStepState(s, "fail", secs, m);
                            if (m != "") Log($"[{s.Id}] FAILED: {m}");
                            break;
                    }
                    break;
                }
                case "progress":
                {
                    var s = GetStep(Str(e, "id"));
                    if (s == null) break;
                    if (Num(e, "done") is double d) s.Done = d;
                    if (Num(e, "total") is double t) s.Total = t;
                    s.EstP = Bool(e, "est") == true;
                    if (s.State == "wait") SetStepState(s, "run", null, "");
                    if (Str(e, "msg") != "") s.Msg = Str(e, "msg");
                    break;
                }
                case "done":
                    _doneOk = Bool(e, "ok");
                    _doneMsg = Str(e, "msg");
                    if (_doneMsg != "") Log(_doneMsg);
                    break;
                case "error":
                    _errMsg = Str(e, "msg") != "" ? Str(e, "msg") : "The installation stopped.";
                    _errHint = Str(e, "hint");
                    _errAction = Str(e, "action");
                    Log("ERROR: " + _errMsg);
                    if (_errHint != "") Log("  hint: " + _errHint);
                    break;
            }
        }

        static string ShortTitle(string title)
        {
            int p = title.IndexOf(" (", StringComparison.Ordinal);
            return p > 2 ? title[..p] : title;
        }

        // The build says its own time left, and a first setup makes the shaders after it: about as long on 12 processors with a fast
        // graphics card (271 s) as on 4 with a slow one (276 s). Made once already: seconds, not counted. (The Mac makes them in the build.)
        const double FirstShaders = 275;
        bool _firstShaders;
        double ShadersToCome(Step now) => _firstShaders && !OnMac && IsBuild(now) ? FirstShaders : 0;

        static double EstFor(string title)
        {
            string t = title.ToLowerInvariant();
            // (0.6.4's seconds in a first install, on a slow PC and on a fast one much the same parts of the whole)
            if (t.Contains("build the game")) return 450;
            if (t.Contains("shader")) return ShaderSeconds;
            if (t.Contains("compiler") || t.Contains("python") || t.Contains("packages") || t.Contains("vkd3d")) return 40;
            if (t.Contains("copy the game")) return 25;
            return 5;
        }

        static bool TryCount(string s, out double n)
        {
            s = s.Replace(",", "").Replace(" ", "");
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out n);
        }

        bool ParseSetupLine(string line)
        {
            var m = Regex.Match(line, @"^\[(\d+)/(\d+)\]\s+(.+)$");
            if (!m.Success) return false;
            int i = int.Parse(m.Groups[1].Value), n = int.Parse(m.Groups[2].Value);
            string title = m.Groups[3].Value.Trim();
            if (n < 1 || n > 40 || i < 1 || i > n || title == "") return false;
            StepList(n, i, ShortTitle(title));
            for (int k = 0; k < i - 1; k++)
                if (_steps[k].State is "wait" or "run") SetStepState(_steps[k], "done", null, "");
            var s = _steps[i - 1];
            s.Title = ShortTitle(title);
            s.Est = EstFor(title);
            s.Done = 0; s.Total = 0; s.Share = -1; s.Left = null; s.Compiles = false;
            _genModules.Clear();
            _genTotal = 0;
            if (s.State != "run") SetStepState(s, "run", null, "");
            _errMsg = "";   // (an error that a step got over is not what stops a later one)
            for (int k = i; k < _steps.Count; k++)
                if (_steps[k].State == "run") _steps[k].State = "wait";
            var tail = Regex.Match(title, @":\s*ok\b|would run|skipped", RegexOptions.IgnoreCase);
            if (tail.Success)
            {
                if (title.Contains("would run", StringComparison.OrdinalIgnoreCase)) SetStepState(s, "dry", null, "");
                else if (title.Contains("skipped", StringComparison.OrdinalIgnoreCase)) SetStepState(s, "skip", null, "done earlier");
                else SetStepState(s, "done", null, "");
            }
            return true;
        }

        void NoteGen(Step run, double atLeast)
        {
            if (_genTotal <= 0) return;
            run.Done = Math.Max(atLeast, _genModules.Count);
            run.Total = _genTotal;
            run.Msg = "writing the C code";
        }

        void ApplyMeasure(string line)
        {
            var run = _steps.LastOrDefault(s => s.State == "run");
            if (run == null) return;
            if (IsBuild(run) && Regex.IsMatch(line, @"^compiling it for (Linux|macOS)|\((compiling|linking)\b")) run.Compiles = true;
            var own = Regex.Match(line, @"\[[#\-]+\]\s+(\d+)\s*%\s+(.*)$");
            if (own.Success)
            {
                ReachedByBar(run, int.Parse(own.Groups[1].Value, CultureInfo.InvariantCulture) / 100.0);
                var time = Regex.Match(own.Groups[2].Value, @"^about (?:(\d+) h )?(\d+) min left");
                run.Left = time.Success ? (int.TryParse(time.Groups[1].Value, out int hours) ? hours * 3600 : 0) + int.Parse(time.Groups[2].Value, CultureInfo.InvariantCulture) * 60
                    : own.Groups[2].Value.StartsWith("under a minute left", StringComparison.Ordinal) ? 30 : null;
                if (IsBuild(run) && !OnWindows && !run.Compiles) run.Left = null;   // (only until the C is written)
            }
            var tried = Regex.Match(line, @"^testing the plugins in the game\D+(\d+)\s*%");
            if (tried.Success && IsBuild(run)) { Reached(run, LinksPlugins, 1, int.Parse(tried.Groups[1].Value, CultureInfo.InvariantCulture) / 100.0); run.Left = null; return; }
            var made = Regex.Match(line, @"^(?<n>[\d,]+)\s+of\s+(?<of>[\d,]+)\s+pipelines\b|\bshaders: (?<n>\d+) of (?<of>\d+)");   // (the second: the Mac's)
            if (made.Success && TryCount(made.Groups["n"].Value, out double pd) && TryCount(made.Groups["of"].Value, out double pt) && pt > 0)
            {
                run.Done = pd; run.Total = pt; run.Msg = "compiling shaders";
                if (IsShaders(run)) Reached(run, TranslatesShaders, 1, pd / pt); else if (IsBuild(run) && OnMac) { Reached(run, CompilesC, 1, pd / pt); run.Left = null; }
                return;
            }
            // (the Mac's compile has no bar: "game: 512/664 compiled, 325s")
            var objects = Regex.Match(line, @"^game: (\d+)/(\d+) compiled\b");
            if (objects.Success && IsBuild(run) && !OnWindows && double.Parse(objects.Groups[2].Value, CultureInfo.InvariantCulture) is > 0 and var all)
            {
                run.Compiles = true; if (OnMac) ReachedByBar(run, double.Parse(objects.Groups[1].Value, CultureInfo.InvariantCulture) / all);
                return;
            }
            var writing = Regex.Match(line, @"writing the C code:\s*([^,]+),\s*([\d,]+)\s+of\s+([\d,]+)\s+modules", RegexOptions.IgnoreCase);
            if (writing.Success && TryCount(writing.Groups[2].Value, out double idx) && TryCount(writing.Groups[3].Value, out double modules) && modules > 0)
            {
                _genTotal = (int)modules;
                _genModules.Add(writing.Groups[1].Value.Trim());
                NoteGen(run, idx);
                return;
            }
            var summary = Regex.Match(line, @"^([A-Za-z0-9_]+):\s+\d+\s+files,\s+[\d,.]+\s+MB of C\b");
            if (summary.Success)
            {
                _genModules.Add(summary.Groups[1].Value);
                NoteGen(run, _genModules.Count);
                return;
            }
            var reading = Regex.Match(line, @"(listing|reading) shader files:\s*([\d,]+)\s+of\s+([\d,]+)", RegexOptions.IgnoreCase);
            if (reading.Success && TryCount(reading.Groups[2].Value, out double rd) && TryCount(reading.Groups[3].Value, out double rt) && rt > 0)
            {
                run.Done = rd; run.Total = rt; run.Msg = reading.Groups[1].Value.ToLowerInvariant() + " shader files";
                return;
            }
            var shaders = Regex.Match(line, @"([\d,]+)\s+of\s+([\d,]+)\s+shaders", RegexOptions.IgnoreCase);
            if (shaders.Success && TryCount(shaders.Groups[1].Value, out double sd) && TryCount(shaders.Groups[2].Value, out double stotal) && stotal > 0)
            {
                run.Done = sd; run.Total = stotal; run.Msg = "compiling shaders";
                return;
            }
            var blocks = Regex.Match(line, @"([\d,]+)\s+of\s+([\d,]+)\s+blocks", RegexOptions.IgnoreCase);
            if (blocks.Success && TryCount(blocks.Groups[1].Value, out double d) && TryCount(blocks.Groups[2].Value, out double t) && t > 0)
            {
                run.Done = d; run.Total = t; run.Msg = "verified";
                return;
            }
            var files = Regex.Match(line, @"compiling [^:]+:\s*([\d,]+)\s+of\s+([\d,]+)\s+files", RegexOptions.IgnoreCase);
            if (files.Success && TryCount(files.Groups[1].Value, out double fd) && TryCount(files.Groups[2].Value, out double ft) && ft > 0)
            {
                run.Done = fd; run.Total = ft; run.Msg = "compiling";
                return;
            }
            // (a part being fetched: "DXVK 3.1.1: 5 of 18 MB", and "18.0 MB in 1s" once it is there)
            var parts = Regex.Match(line, @": (\d+) of (\d+) MB$");
            if (parts.Success && double.Parse(parts.Groups[2].Value, CultureInfo.InvariantCulture) is > 0 and var mb)
            {
                run.Done = double.Parse(parts.Groups[1].Value, CultureInfo.InvariantCulture); run.Total = mb; run.Msg = "MB";
                return;
            }
            if (run.Msg == "MB") { run.Done = run.Total = 0; run.Msg = ""; }
            var bar = Regex.Match(line, @"\[[#\-]+\]\s+(\d+)\s*%");
            if (bar.Success && int.TryParse(bar.Groups[1].Value, out int pct) && !line.Contains("writing the C code", StringComparison.OrdinalIgnoreCase))
            {
                run.Done = pct; run.Total = 100;
                if (line.Contains("linking", StringComparison.OrdinalIgnoreCase)) run.Msg = "linking";
                else if (line.Contains("compiling", StringComparison.OrdinalIgnoreCase)) run.Msg = "compiling";
            }
        }

        static string FmtDur(double secs)
        {
            var t = TimeSpan.FromSeconds(Math.Round(Math.Max(0, secs)));
            return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{(int)t.TotalMinutes}:{t.Seconds:00}";
        }

        static string FmtLeft(double secs)
        {
            if (secs < 60) return OpenSmash.Launcher.UiLocale.Text("less than a minute left");
            if (secs < 5400) return OpenSmash.Launcher.UiLocale.Format("about {0} min left", (int)Math.Round(secs / 60));
            double h = Math.Floor(secs / 3600);
            int m = (int)Math.Round((secs - h * 3600) / 60);
            if (m >= 60) { h += 1; m = 0; }
            return OpenSmash.Launcher.UiLocale.Format("about {0} h {1} min left", (int)h, m);
        }
}
