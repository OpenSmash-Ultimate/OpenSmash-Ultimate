using System;
using System.IO;
using OpenSmash.Core;

// Play is shut until every shader is prepared (ShaderGate.cs): the answer of tools/shader_aot.py --state read, what the
// launchers do next, and that no failure shuts Play for good. The preparation itself is not run here.
static class ShaderGateChecks
{
    static string Json(string state, double done = 0, double total = 0, string left = "null", string code = "none", int tries = 0, string what = "", string why = "") =>
        "{\"state\": \"" + state + "\", \"key\": \"k\", \"done\": " + done + ", \"total\": " + total + ", \"left_s\": " + left + ", \"what\": \"" + what
        + "\", \"why\": \"" + why + "\", \"code\": \"" + code + "\", \"tries\": " + tries + ", \"at\": 1}";

    public static void Run(Action<bool, string> check)
    {
        void Is(bool good, string what) => check(good, "shader gate: " + what);
        string root = Path.Combine(Path.GetTempPath(), "os-core-gate-" + Guid.NewGuid().ToString("N"));
        string cache = Path.Combine(root, "dump", "shadercache"), file = Path.Combine(cache, "prepared.json");
        Directory.CreateDirectory(cache);
        string was = Environment.GetEnvironmentVariable("OPENSMASH_SHADER_GATE");
        bool offered = ShaderGate.AnywayOffered;
        try
        {
            Environment.SetEnvironmentVariable("OPENSMASH_SHADER_GATE", null);
            var t = new DateTime(2026, 12, 24, 18, 0, 0, DateTimeKind.Utc);

            // the answer
            var s = ShaderState.FromOutput("a warning of Python's\n" + Json("running", 30, 120, "150.5", what: "pipelines") + "\r\n\n");
            Is(s is { State: "running", Done: 30, Total: 120, LeftS: 150.5, What: "pipelines", Code: "none", Tries: 0 }, "the last line of the answer is read, after a warning");
            Is(ShaderState.Parse(Json("running")).LeftS == null, "no time left while it is not known");
            foreach (string bad in new[] { null, "", "Traceback", "{", "[]", "{}", "{\"state\": 1}", "{\"state\": \"half\"}", Json("ready")[..20] })
                Is(ShaderState.Parse(bad) == null, "not an answer: " + (bad ?? "nothing"));
            Is(ShaderState.Read(root) == null, "no file: nothing read");

            // an install: shut from the first moment, open only when all is there
            var g = new ShaderGate(root);
            Is(!g.Open && g.Now == ShaderGate.Phase.Asking, "shut before the first answer");
            Is(g.Answered(ShaderState.Parse(Json("needed", 0, 0)), t) == ShaderGate.Next.Start && !g.Open && g.Now == ShaderGate.Phase.Preparing, "needed: the preparation is started, Play is shut");
            File.WriteAllText(file, Json("running", 30, 120, "150", what: "pipelines"));
            Is(g.Look(true, t) == ShaderGate.Next.Nothing && g.Fraction == 0.25f && g.Percent == "25 %" && g.What == "pipelines" && !g.Open, "its progress is shown");
            Is(g.Left() is { Text: "about {0} min left", Args: [3] }, "about 3 min left");
            File.WriteAllText(file, "{\"state\": \"runn");
            Is(g.Look(true, t) == ShaderGate.Next.Nothing && g.Percent == "25 %", "half a file changes nothing");
            Is(g.Ended(0) == ShaderGate.Next.Ask && !g.Open, "ended well: asked again, not believed");
            Is(g.Answered(ShaderState.Parse(Json("ready", 120, 120)), t) == ShaderGate.Next.Nothing && g.Open, "ready: open");
            // a new driver or an update later
            Is(g.Answered(ShaderState.Parse(Json("needed")), t) == ShaderGate.Next.Start && !g.Open, "needed again (a new driver, an update): shut again");

            // it says it ended well and not all is there: no endless loop
            Is(g.Ended(0) == ShaderGate.Next.Ask && g.Answered(ShaderState.Parse(Json("needed")), t) == ShaderGate.Next.Nothing && g.Now == ShaderGate.Phase.Failed, "ended well, still needed: a failure, not started for ever");
            Is(g.Retry() == ShaderGate.Next.Start && g.Now == ShaderGate.Phase.Preparing, "TRY AGAIN starts it");
            Is(g.Ended(ShaderGate.Stopped) == ShaderGate.Next.Later && g.Now == ShaderGate.Phase.Preparing && !g.Open, "stopped by a game: later, no failure");

            // failures: never shut for good
            g = new ShaderGate(root);
            g.Answered(ShaderState.Parse(Json("needed")), t);
            File.WriteAllText(file, Json("failed", 5, 10, code: "disk_full", tries: 1, why: "No space left on device"));
            Is(g.Ended(10) == ShaderGate.Next.Nothing && g.Now == ShaderGate.Phase.Failed && g.Code == "disk_full" && g.Why == "No space left on device" && !g.Open, "a full disk is said");
            Is(g.Cause.Contains("disk is full") && g.Cause.Contains("TRY AGAIN"), "in plain words, with what to do");
            Is(!g.CanPlayAnyway && !g.PlayAnyway() && !g.Open, "the first failure: TRY AGAIN alone");
            File.Delete(file);   // (the full disk took the file too)
            Is(g.Retry() == ShaderGate.Next.Start && g.Ended(10) == ShaderGate.Next.Nothing && g.CanPlayAnyway, "the second in a row, counted without the file: PLAY ANYWAY is there");
            ShaderGate.AnywayOffered = false;
            Is(!g.CanPlayAnyway && !g.PlayAnyway() && !g.Open && g.Retry() == ShaderGate.Next.Start, "left out by one switch: TRY AGAIN stays");
            ShaderGate.AnywayOffered = true;
            g.Ended(11);
            Is(g.Code == "driver" && !g.Anyway && g.PlayAnyway() && g.Open && g.Anyway, "PLAY ANYWAY opens it, and the game is told");
            Is(g.Answered(ShaderState.Parse(Json("failed", code: "driver", tries: 3)), t) == ShaderGate.Next.Nothing && g.Open && g.Anyway, "and it stays open when asked again before the start");
            // what the game is told: 1 when the file has the failures, nostart when it has not
            Is(g.ForTheGame() is { Anyway: "nostart", Why: "driver" }, "no file: the game takes the launcher's word");
            File.WriteAllText(file, Json("needed", tries: 0));
            Is(g.ForTheGame() is { Anyway: "nostart" }, "stopped half way yesterday, blocked today: too");
            File.WriteAllText(file, Json("failed", code: "driver", tries: 3).PadRight(1024) + "\n");
            Is(ShaderState.Read(root) is { State: "failed", Tries: 3 }, "the file is filled up with spaces to 1 KB: read");
            Is(g.ForTheGame() is { Anyway: "1", Why: "driver" }, "in the file: the game looks for itself");
            File.Delete(file);
            Is(g.Retry() == ShaderGate.Next.Start && !g.Open && !g.Anyway && !g.PlayAnyway() && !g.Open && g.ForTheGame() == null, "TRY AGAIN after it: shut while the preparation runs, PLAY ANYWAY never skips a running one");
            // the next start of the launcher tries by itself, once
            g = new ShaderGate(root);
            Is(g.Answered(ShaderState.Parse(Json("failed", code: "driver", tries: 2)), t) == ShaderGate.Next.Start && !g.Open && !g.CanPlayAnyway, "a new start tries an old failure again");
            Is(g.Ended(11) == ShaderGate.Next.Nothing && g.CanPlayAnyway, "it fails once more: PLAY ANYWAY is there at once");
            Is(g.Answered(ShaderState.Parse(Json("failed", code: "driver", tries: 3)), t) == ShaderGate.Next.Nothing && g.Now == ShaderGate.Phase.Failed, "and it is not tried for ever");
            g = new ShaderGate(root);
            g.Answered(ShaderState.Parse(Json("failed", tries: 1)), t);
            Is(g.Ended(ShaderGate.Stopped) == ShaderGate.Next.Later && !g.CanPlayAnyway && !g.Open, "stopped in the middle is no second failure");
            Is(g.Answered(ShaderState.Parse(Json("ready")), t) == ShaderGate.Next.Nothing && g.Open && !g.CanPlayAnyway, "ready clears the failures");
            Is(new ShaderGate(root).Ended(null) == ShaderGate.Next.Nothing, "a program that cannot be started is a failure");
            g = new ShaderGate(root);
            Is(g.Answered(null, t) == ShaderGate.Next.Nothing && g.Now == ShaderGate.Phase.Failed && g.Code == "program", "no answer at all: said, not waited for");
            foreach (var (exit, code) in new[] { (10, "disk_full"), (11, "driver"), (12, "program"), (13, "no_vulkan"), (1, "other"), (-1073741819, "other") })
            {
                g = new ShaderGate(root); g.Answered(ShaderState.Parse(Json("needed")), t); g.Ended(exit);
                Is(g.Code == code && g.Cause.Contains("TRY AGAIN"), "exit " + exit + " is " + code);
            }

            // another one's run (an installer's window): watched, asked about when it is over or says nothing any more
            g = new ShaderGate(root);
            File.WriteAllText(file, Json("running", 1, 10, "20"));
            Is(g.Answered(ShaderState.Read(root), t) == ShaderGate.Next.Watch && !g.Open, "another run is on: watched");
            Is(g.Look(false, t.AddSeconds(29)) == ShaderGate.Next.Nothing && g.Look(false, t.AddSeconds(31)) == ShaderGate.Next.Ask, "silent for 30 s: asked about");
            Is(g.Look(false, t.AddSeconds(32)) == ShaderGate.Next.Nothing, "once, not at every look");
            File.WriteAllText(file, Json("ready", 10, 10));
            Is(g.Look(false, t.AddSeconds(33)) == ShaderGate.Next.Ask && !g.Open, "over: asked, still shut until the answer");

            Is(new ShaderGate(root).Answered(ShaderState.Parse(Json("none")), t) == ShaderGate.Next.Nothing, "a system with nothing to prepare is open");

            // the time left in words
            string Left(string seconds)
            {
                var one = new ShaderGate(root); one.Answered(ShaderState.Parse(Json("running", 1, 10, seconds)), t);
                var (text, args) = one.Left(); return string.Format(text, args);
            }
            Is(Left("null") == "" && Left("-3") == "" && Left("0") == "less than a minute left" && Left("59") == "less than a minute left" && Left("60") == "about 1 min left"
               && Left("61") == "about 2 min left" && Left("3569") == "about 60 min left" && Left("3600") == "about 1 h 0 min left" && Left("5400") == "about 1 h 30 min left", "the time left in words");
            Is(new ShaderGate(root).Percent == "", "no number while nothing is known");

            Environment.SetEnvironmentVariable("OPENSMASH_SHADER_GATE", "0");
            Is(new ShaderGate(root).Open, "the way back: OPENSMASH_SHADER_GATE=0");
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENSMASH_SHADER_GATE", was);
            ShaderGate.AnywayOffered = offered;
            Directory.Delete(root, true);
        }
    }
}
