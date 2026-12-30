// SPDX-License-Identifier: GPL-3.0-or-later
// Play stays shut until every shader is prepared: after an install, an update, and a change of the graphics card or its driver.
// Whether that is so is asked in one place, `python tools/shader_aot.py --state`: one line of JSON, the object the preparation
// keeps in dump/shadercache/prepared.json, compared with this PC as it is now. The launchers have no rule of their own for it.
//   state  needed | running | ready | failed | none (none: nothing can be prepared on this system)
//   done, total  work, not files; left_s  seconds, or null while it is not known; what  one line; at  when it was written
//   code   none | disk_full | driver | program | no_vulkan | other; why  one line; tries  failures in a row
// This class holds what both launchers do with it. It starts nothing itself: Answered and Ended say what to do next.
// A preparation that fails, or a question nobody answers, never shuts Play for good: the cause is shown with TRY AGAIN.
// OPENSMASH_SHADER_GATE=0: Play is open while the shaders are prepared, as 0.6.3.
#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace OpenSmash.Core
{
    public sealed record ShaderState(string State, double Done, double Total, double? LeftS, string What, string Code, string Why, int Tries, double At)
    {
        public static ShaderState? Parse(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var o = doc.RootElement;
                if (o.ValueKind != JsonValueKind.Object) return null;
                string Text(string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
                double? Number(string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) && double.IsFinite(d) ? d : null;
                string state = Text("state");
                if (state is not ("needed" or "running" or "ready" or "failed" or "none")) return null;
                return new ShaderState(state, Number("done") ?? 0, Number("total") ?? 0, Number("left_s"), Text("what"), Text("code"), Text("why"),
                                       (int)Math.Clamp(Number("tries") ?? 0, 0, 1000), Number("at") ?? 0);
            }
            catch (JsonException) { return null; }
        }

        /// <summary>what `shader_aot.py --state` printed: its last line that is one (Python's warnings may stand before it)</summary>
        public static ShaderState? FromOutput(string? output)
        {
            var lines = (output ?? "").Split('\n');
            for (int i = lines.Length - 1; i >= 0; i--)
                if (Parse(lines[i].Trim()) is { } s) return s;
            return null;
        }

        /// <summary>prepared.json as it is now, or null (not there, or just being replaced)</summary>
        public static ShaderState? Read(string root)
        {
            try
            {
                using var f = new FileStream(Path.Combine(root, "dump", "shadercache", "prepared.json"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var r = new StreamReader(f);
                return Parse(r.ReadToEnd());
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }
    }

    public sealed class ShaderGate
    {
        public enum Phase { Asking, Preparing, Ready, Failed }
        /// <summary>Start: run the preparation. Watch: another one runs (an installer's window, the game): Look at it, ask again
        /// when it says so. Later: ask again in LaterSeconds. Stop: the launcher's own run hangs, end it and say Ended(Hung).
        /// Nothing: Play is open, or the player's TRY AGAIN is waited for.</summary>
        public enum Next { Nothing, Ask, Start, Watch, Later, Stop }
        public const int Stopped = 20, Hung = -20;   // (Stopped: shader_aot.py's exit code when it was closed; while a game runs it waits)
        /// <summary>5 s, and 60 s after a second run in a row that stopped by itself (one waits for a game to end, it does not stop)</summary>
        public int LaterSeconds { get; private set; } = 5;
        const double Silent = 30;     // (seconds: a run that writes every second and said nothing for so long is asked about)
        const double Lifeless = 120;  // (seconds without any sign of life, prepared.json's `at` neither. A pass that hangs in the driver is the tool's to end, after the same 2 minutes)
        const double Stuck = 600;     // (seconds in which it only says that it lives: nothing done, no other word. The last net: Play must not stay shut for ever)
        const int SameAnswers = 4;    // ("running" so often in a row with nothing new in it: it is not believed any more)

        /// <summary>after two failures in a row PLAY ANYWAY stands beside TRY AGAIN: a match's loading screen makes what is missing</summary>
        public static bool AnywayOffered = true;
        public static bool Off => (Environment.GetEnvironmentVariable("OPENSMASH_SHADER_GATE") ?? "").Trim() == "0";

        readonly string _root;
        int _fails;       // (in a row, counted here too: a full disk cannot take the file's own count)
        bool _anyway, _finished, _first = true;
        ShaderState? _seen;
        DateTime _seenAt;
        (string, double, double, string) _moved;   // (what has changed when work was done; `at` and left_s change by themselves)
        DateTime? _movedAt, _lifeAt, _looked;
        int _same, _stops;
        bool _wrote;      // (this run has changed prepared.json)
        string _hang = "";
        bool _more;       // (Built during a run: it ends without the new shaders, which is no failure)
        const int MostStops = 5;
        bool _replaced;   // (a "running" that says nothing new was started over, once)

        public ShaderGate(string root) { _root = root; }

        public Phase Now { get; private set; } = Phase.Asking;
        public bool Open => Now == Phase.Ready || _anyway || Off;
        public bool CanPlayAnyway => AnywayOffered && Now == Phase.Failed && _fails >= 2;
        public string Code { get; private set; } = "";
        public string Why { get; private set; } = "";
        /// <summary>0..1, or -1 while it is not known</summary>
        public float Fraction { get; private set; } = -1;
        public double? LeftS { get; private set; }
        public string What { get; private set; } = "";

        /// <summary>tools/shader_aot.py of an older OpenSmash has no --state (a launcher newer than its folder): there is nothing
        /// to ask, and Play is open as it was with it. True also when the file cannot be read: asking then says why.</summary>
        public static bool ToolAnswers(string root)
        {
            try { return File.ReadAllText(Path.Combine(root, "tools", "shader_aot.py")).Contains("--state", StringComparison.Ordinal); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
        }
        public static readonly ShaderState OlderTool = new("none", 0, 0, null, "", "none", "", 0, 0);

        /// <summary>the answer to --state (null: none came, or none that can be read)</summary>
        public Next Answered(ShaderState? s, DateTime nowUtc)
        {
            bool finished = _finished, first = _first;
            _finished = _first = false;
            if (s?.State != "running") _same = 0;
            if (Anyway && (s?.State is null or "needed" or "failed")) return Next.Nothing;   // (PLAY ANYWAY holds: only a preparation that runs, or a finished one, ends it)
            switch (s?.State)
            {
                case "ready": case "none":
                    Now = Phase.Ready; _fails = 0; _anyway = _replaced = false;
                    return Next.Nothing;
                case "running":
                    _same = Now == Phase.Preparing && s == _seen ? _same + 1 : 0;
                    Now = Phase.Preparing; Show(s); _seen = s; _seenAt = nowUtc; _anyway = false;
                    if (_same < SameAnswers || _replaced) return Next.Watch;   // (_replaced: Look gives up on it after Stuck)
                    _replaced = true; _same = 0; Fresh();
                    return Next.Start;
                case "failed" when first:   // (an earlier start's failure: every start of a launcher tries once by itself)
                    Failed(s.Code, s.Why, Math.Max(s.Tries, 1));
                    return Retry();
                case "needed" when !finished:
                    Now = Phase.Preparing; Show(s); _anyway = false; Fresh();
                    return Next.Start;
                case "needed":   // (it ended well and still not all is there: starting it again would go on for ever)
                    return Failed("other", "", _fails + 1);
                case "failed":
                    return Failed(s.Code, s.Why, Math.Max(s.Tries, Math.Max(_fails, 1)));
                case null when Now == Phase.Ready:   // (it was ready, and now the question itself failed: no reason to shut Play)
                    return Next.Nothing;
                default:
                    return Failed("program", "", _fails + 1);
            }
        }

        Next Failed(string code, string why, int fails)
        {
            Now = Phase.Failed; Code = code; Why = why; _fails = fails; Fraction = -1; LeftS = null; Fresh();
            return Next.Nothing;
        }

        /// <summary>another run begins: the silence of the one before is not its own</summary>
        void Fresh() { _movedAt = _lifeAt = null; _wrote = _more = false; _seen = ShaderState.Read(_root); }   // (_seen: what is written there from now on is the new run's)

        void Show(ShaderState s)
        {
            Fraction = s.Total > 0 ? (float)Math.Clamp(s.Done / s.Total, 0, 1) : -1;
            LeftS = s.LeftS is >= 0 ? s.LeftS : null;
            What = s.What;
        }

        /// <summary>once a second while Preparing. ours: the launcher's own run, whose end it is told of</summary>
        public Next Look(bool ours, DateTime nowUtc)
        {
            if (Now != Phase.Preparing) return Next.Nothing;
            if (_looked is { } last && (nowUtc - last).TotalSeconds is > 15 or < 0)   // (the PC slept, or its clock was set: no silence of the run's)
            {
                var gap = nowUtc - _looked.Value;
                _seenAt += gap; _movedAt += gap; _lifeAt += gap;
            }
            _looked = nowUtc;
            var s = ShaderState.Read(_root);
            if (s != null && s != _seen) { _seen = s; _seenAt = nowUtc; _wrote = true; _lifeAt = nowUtc; if (s.State == "running") Show(s); }
            _lifeAt ??= nowUtc;
            var work = s == null ? _moved : (s.State, s.Done, s.Total, s.What);
            if (_movedAt == null || work != _moved) { _moved = work; _movedAt = nowUtc; }
            _hang = (nowUtc - _lifeAt.Value).TotalSeconds > Lifeless && (ours || _replaced) ? _wrote ? "no sign of life for 2 minutes" : "prepared.json was not written for 2 minutes"   // (another window's: started over once first, SameAnswers)
                  : (nowUtc - _movedAt.Value).TotalSeconds > Stuck ? "no progress for 10 minutes" + (What == "" ? "" : ", at: " + What) : "";   // (where it stood still: the one player who told of it could not say)
            if (_hang != "") return ours ? Next.Stop : Failed("other", _hang, _fails + 1);
            if (ours) return Next.Nothing;
            bool over = s != null && s.State != "running", silent = (nowUtc - _seenAt).TotalSeconds > Silent;
            if (silent) _seenAt = nowUtc;
            return over || silent ? Next.Ask : Next.Nothing;
        }

        /// <summary>the launcher's own run ended with this code (null: it could not be started; Hung: after Stop). byUs: the
        /// launcher stopped it itself, for a build say</summary>
        public Next Ended(int? exit, bool byUs = false)
        {
            bool more = _more;
            Fresh();
            _stops = exit == Stopped && !byUs ? _stops + 1 : 0;
            LaterSeconds = _stops > 1 ? 60 : 5;
            if (exit == Stopped) return _stops < MostStops ? Next.Later   // (closed from outside, say: no failure, the next run carries on)
                                      : Failed("other", $"it was stopped {MostStops} times in a row", _fails + 1);
            if (exit == Hung) return Failed("other", _hang, _fails + 1);
            if (exit == 0) { _finished = !more; return Next.Ask; }
            string code = exit switch { 10 => "disk_full", 11 => "driver", 12 or null => "program", 13 => "no_vulkan", _ => "other" };
            var s = ShaderState.Read(_root);
            Failed(code, s?.State == "failed" ? s.Why : "", Math.Max(_fails + 1, s?.State == "failed" ? s.Tries : 0));
            return Next.Nothing;
        }

        /// <summary>TRY AGAIN: the count stays, so that PLAY ANYWAY comes with the second failure; shut while it runs, also after PLAY ANYWAY</summary>
        public Next Retry()
        {
            if (Now != Phase.Failed) return Next.Nothing;
            Now = Phase.Preparing; Fraction = -1; LeftS = null; What = ""; _anyway = false; _stops = 0; Fresh();
            return Next.Start;
        }

        /// <summary>PLAY ANYWAY, after two real failures in a row and never while this launcher's preparation runs: open until TRY AGAIN,
        /// a build or an update (Built), or the launcher's end; its next start tries by itself. One that another window starts
        /// meanwhile is not looked for: it waits for the game's end by itself</summary>
        public bool PlayAnyway() => _anyway = CanPlayAnyway;

        /// <summary>the game was built or updated, or its mods changed: what is needed now is asked and prepared as at the start (a
        /// failure of before is tried once more by itself), PLAY ANYWAY or not</summary>
        public void Built() { _anyway = false; _more = Now == Phase.Preparing; if (!_more) _first = true; }

        /// <summary>a tool of tools/ (its path, then its arguments) that may leave other mods behind, whose shaders are then asked about
        /// again (Built). Not one that only looks, nor what a start does with the mods already chosen. An unknown one counts</summary>
        public static bool ChangesMods(string script, string command) => Path.GetFileName(script.Replace('\\', '/')) switch
        {
            "os_mods.py" => command is not ("status" or "conflicts" or "updates" or "export-list" or "hdr-check" or "hdr-ready" or "apply" or "vanilla" or "hdr-only"),
            "hdr.py" or "std_plugins.py" => true,
            _ => false,
        };

        public bool Anyway => _anyway && Now == Phase.Failed;

        /// <summary>what the game is told after PLAY ANYWAY, for this one start (never the user's or the system's variables): without
        /// it, it waits before its own menu. "1": the failures stand in prepared.json, where the game looks for itself. "nostart":
        /// they don't (the disk was full, Python blocked), so the game takes the launcher's word and logs the reason. Null: nothing to tell.</summary>
        public (string Anyway, string Why)? ForTheGame()
        {
            if (!Anyway) return null;
            bool written = ShaderState.Read(_root) is { State: "failed", Tries: >= 2 };
            return (written ? "1" : "nostart", Code);
        }
        public const string AnywayVariable = "OPENSMASH_SHADERS_ANYWAY", WhyVariable = "OPENSMASH_SHADERS_WHY";

        /// <summary>the launcher's text (a message id of locales/*.json, and its numbers)</summary>
        public (string Text, object[] Args) Left() => LeftS switch
        {
            null => ("", Array.Empty<object>()),
            < 60 => ("less than a minute left", Array.Empty<object>()),
            < 3570 and var t => ("about {0} min left", new object[] { (int)Math.Ceiling(t / 60) }),
            var t => ("about {0} h {1} min left", new object[] { (int)(Math.Round(t.Value / 60) / 60), (int)Math.Round(t.Value / 60) % 60 }),
        };

        public string Percent => Fraction < 0 ? "" : ((int)Math.Floor(Fraction * 100)).ToString(CultureInfo.InvariantCulture) + " %";

        /// <summary>what the player reads when it failed (message ids of locales/*.json); Why, in English, stands under it</summary>
        public string Cause => Code switch
        {
            "disk_full" => "The disk is full. Free some space, then press Try again. What is done is kept.",
            "driver" => "The graphics driver stopped while it prepared the shaders. Update the driver or restart the PC, then press Try again.",
            "program" => "The preparation could not start: a file of OpenSmash is missing or blocked. Press Try again, or run the update again.",
            "no_vulkan" => "No graphics card with Vulkan was found. Update the graphics driver, then press Try again.",
            _ => "The preparation of the shaders stopped. Press Try again: it goes on where it stopped.",
        };
    }
}
