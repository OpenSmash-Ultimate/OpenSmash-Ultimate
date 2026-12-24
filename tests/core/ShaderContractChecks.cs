using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using OpenSmash.Core;

// The two halves of "Play stays shut until every shader is prepared" held against each other: prepared.json and the --state answer as
// tools/shader_ready.py really writes them, read by ShaderGate.cs. No shader is made. Left out without a Python on this PC.
static class ShaderContractChecks
{
    const string Tool = """
        import json, os, sys, time
        sys.path.insert(0, sys.argv[1])
        import shader_ready as R
        cache, what, parts = sys.argv[2], sys.argv[3], {"cards": "a card", "driver": sys.argv[4]}
        if what == "state":
            print("a warning of something"); print(json.dumps(R.answer(cache, parts))); sys.exit(0)
        run = R.Run(cache, parts)
        run.expect("files", 100); run.progress("files", 40, new=40 if what != "lost" else 0); run.write(True)
        if what in ("killed", "lost"): os._exit(1)
        if what == "waits": print("on", flush=True); time.sleep(60)
        sys.exit(run.stopped() if what == "stopped" else run.end(*(("disk_full", "No space left on device") if what == "full" else ())))
        """;

    public static void Run(Action<bool, string> check)
    {
        void Is(bool good, string what) => check(good, "shader gate with the real tool: " + what);
        string at = AppContext.BaseDirectory;
        while (at != null && !File.Exists(Path.Combine(at, "tools", "shader_ready.py"))) at = Path.GetDirectoryName(at);
        if (at == null) { check(false, "tools/shader_ready.py is in the repository"); return; }
        string root = Path.Combine(Path.GetTempPath(), "os-core-contract-" + Guid.NewGuid().ToString("N")), cache = Path.Combine(root, "dump", "shadercache");
        Directory.CreateDirectory(cache);
        string script = Path.Combine(root, "stand_in.py"), was = Environment.GetEnvironmentVariable("OPENSMASH_SHADER_GATE");
        File.WriteAllText(script, Tool);
        Process Start(string what, string driver = "1")
        {
            var psi = new ProcessStartInfo(OperatingSystem.IsWindows() ? "python" : "python3") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            foreach (string a in new[] { "-B", script, Path.Combine(at, "tools"), cache, what, driver }) psi.ArgumentList.Add(a);
            return Process.Start(psi);
        }
        int Run(string what) { using var p = Start(what); p.StandardOutput.ReadToEnd(); p.WaitForExit(); return p.ExitCode; }
        ShaderState State(string driver = "1") { using var p = Start("state", driver); return ShaderState.FromOutput(p.StandardOutput.ReadToEnd()); }
        try
        {
            Environment.SetEnvironmentVariable("OPENSMASH_SHADER_GATE", null);
            try { using var p = Start("state"); p.StandardOutput.ReadToEnd(); p.WaitForExit(); if (p.ExitCode != 0) { Console.WriteLine("(no Python that works: the real tool is not checked)"); return; } }
            catch (System.ComponentModel.Win32Exception) { Console.WriteLine("(no Python: the real tool is not checked)"); return; }
            var t = DateTime.UtcNow;
            Is(ShaderGate.ToolAnswers(at), "the real tool knows --state");

            var g = new ShaderGate(root);
            Is(State() is { State: "needed" } && g.Answered(State(), t) == ShaderGate.Next.Start && !g.Open, "nothing prepared: started, shut");
            Is(Run("killed") != 0 && ShaderState.Read(root) is { State: "running", Done: 40, Total: 100 }, "killed in the middle: the file still says running");
            Is(State() is { State: "needed" }, "and the answer is needed");
            Is(g.Answered(State(), t) == ShaderGate.Next.Start, "so the launcher's next start goes on with it");
            Is(g.Ended(Run("stopped")) == ShaderGate.Next.Later && g.LaterSeconds == 60 && State() is { State: "needed", Tries: 0 }, "closed: no failure");
            Is(g.Ended(Run("full")) == ShaderGate.Next.Nothing && g.Code == "disk_full" && g.Why == "No space left on device" && !g.CanPlayAnyway, "a full disk: its words");
            Is(g.Retry() == ShaderGate.Next.Start && g.Ended(Run("full")) == ShaderGate.Next.Nothing && g.PlayAnyway() && g.ForTheGame() is { Anyway: "1", Why: "disk_full" }, "twice: PLAY ANYWAY, and the file has both");
            Is(g.Answered(State(), t) == ShaderGate.Next.Nothing && g.Open, "asked before the start: still open");
            Is(new ShaderGate(root).Answered(State(), t) == ShaderGate.Next.Start, "the next start of the launcher tries again");
            Is(State("2") is { State: "needed", Tries: 0 }, "a new driver: needed, the old failures forgotten");
            g = new ShaderGate(root);
            Is(g.Ended(Run("ready")) == ShaderGate.Next.Ask && g.Answered(State(), t) == ShaderGate.Next.Nothing && g.Open, "done: open");
            Is(g.Answered(State("2"), t) == ShaderGate.Next.Start && !g.Open, "another driver after it: shut");

            using (var other = Start("waits"))
            {
                other.StandardOutput.ReadLine();
                g = new ShaderGate(root);
                Is(g.Answered(State(), t) == ShaderGate.Next.Watch && !g.Open && g.Percent == "40 %", "another window's run: watched, its bar shown");
                other.Kill(); other.WaitForExit();
                Is(g.Answered(State(), t) == ShaderGate.Next.Start, "it dies: this launcher goes on with it");
            }
            File.Delete(Path.Combine(cache, "prepared.json"));
            for (int i = 0; i < 3; i++) Run("lost");
            g = new ShaderGate(root);
            var three = State();
            Is(three is { State: "failed", Code: "other", Tries: >= 1 } && g.Answered(three, t) == ShaderGate.Next.Start, "ended without a word three times: a failure, tried once more by itself");
            Run("lost"); Is(g.Ended(1) == ShaderGate.Next.Nothing && g.CanPlayAnyway, "and then PLAY ANYWAY is there");
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENSMASH_SHADER_GATE", was);
            for (int i = 0; i < 20 && Directory.Exists(root); i++) try { Directory.Delete(root, true); } catch (IOException) { Thread.Sleep(100); }
        }
    }
}
