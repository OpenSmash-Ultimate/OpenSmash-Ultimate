// The Windows launcher asks about the shaders again after every change of the mods, however short it was, and not after a tool
// that only looks (LauncherForm.ShaderGate.cs NoteMods, GateTick; OpenSmash.Core ShaderGate.ChangesMods). Two small tools of
// this test's own stand in for tools\shader_aot.py and tools\os_mods.py.
using System.Reflection;
using OpenSmash.Core;
using OpenSmash.Launcher;

static partial class Tests
{
    static void ShaderGateChecks(string repo)
    {
        string At(string name) => Path.Combine(repo, name);
        Directory.CreateDirectory(At("tools"));
        File.WriteAllText(At("tools/shader_aot.py"), """
            import json,os,sys,time
            if '--state' in sys.argv:
                state=open('state.txt').read()
                with open('asks.txt','a') as f:f.write('x')
                if os.path.exists('slow'):time.sleep(1.5)
                print(json.dumps({'state':state,'done':0,'total':1,'code':'none','why':'','tries':0}));sys.exit(0)
            with open('runs.txt','a') as f:f.write('x')
            sys.exit(12)
            """);
        File.WriteAllText(At("tools/os_mods.py"), "import sys\nprint('RESULT {\"ok\": true, \"conflicts\": [], \"updates\": [], \"names\": []}')\n");
        File.WriteAllText(At("state.txt"), "ready");
        int Asks() => File.Exists(At("asks.txt")) ? (int)new FileInfo(At("asks.txt")).Length : 0;
        int Runs() => File.Exists(At("runs.txt")) ? (int)new FileInfo(At("runs.txt")).Length : 0;
        string? auto = Environment.GetEnvironmentVariable("OPENSMASH_SHADERS_AUTO");
        Environment.SetEnvironmentVariable("OPENSMASH_SHADERS_AUTO", null);
        try
        {
            using var form = new LauncherForm(repo, repo, Path.Combine(repo, "build"), preview: true);
            var type = typeof(LauncherForm);
            void Set(string f, object? v) => type.GetField(f, Any)!.SetValue(form, v);
            object? Get(string f) => type.GetField(f, Any)!.GetValue(form);
            object? Call(string m, params object?[] with) => type.GetMethod(m, Any)!.Invoke(form, with);
            _ = form.Handle;
            Set("_pythonExe", Environment.GetEnvironmentVariable("LAUNCHER_TEST_PYTHON") ?? "python");
            Set("_built", true);
            var gate = new ShaderGate(repo);
            Set("_gate", gate);
            void Ticks(double seconds, Func<bool>? until = null)
            {
                for (var end = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < end && until?.Invoke() != true; Thread.Sleep(20)) { Call("GateTick"); Application.DoEvents(); }
            }
            void Mods(params string[] args)   // (a mod action of the window: over long before the next tick)
            {
                var one = Task.Run(() => Call("OsMods", args, null));
                while (!one.IsCompleted) { Application.DoEvents(); Thread.Sleep(5); }
                one.GetAwaiter().GetResult();
            }
            void Quiet() => Ticks(0.6);

            Ticks(20, () => gate.Open);
            Check(gate.Open && Asks() == 1, "shaders after mods: ready at the start, asked once");
            Quiet();
            Check(Asks() == 1, "shaders after mods: nothing changed, nothing asked");
            Mods("switch", "a mod", "on");
            Ticks(20, () => Asks() == 2 && gate.Open);
            Quiet();
            Check(Asks() == 2, "shaders after mods: a short change between two ticks is asked about, once");
            foreach (string looks in new[] { "status", "conflicts", "updates", "export-list", "apply", "vanilla" }) Mods(looks);
            Quiet();
            Check(Asks() == 2, "shaders after mods: looking at the mods, or a start's own apply, asks nothing");

            // changed while the question was on its way: its answer is from before
            File.WriteAllText(At("slow"), "");
            Call("AskShaders");
            Ticks(10, () => Asks() == 3);
            Mods("install", "1", "2");
            File.WriteAllText(At("state.txt"), "needed");
            File.Delete(At("slow"));
            Ticks(20, () => Asks() >= 4 && gate.Now == ShaderGate.Phase.Failed);
            Check(Asks() == 4 && Runs() == 1, $"shaders after mods: changed while it was asked: asked once more, and prepared ({Asks()} asks, {Runs()} runs)");

            // PLAY ANYWAY, then "Check mods": Play stays open; a real change ends it
            Call("RetryShaders");
            Ticks(20, () => gate.CanPlayAnyway);
            Check(gate.PlayAnyway() && gate.Open, "shaders after mods: two failures, PLAY ANYWAY");
            int asks = Asks(), runs = Runs();
            var check = (Task)Call("CheckMods")!;
            Ticks(20, () => check.IsCompleted);
            Quiet();
            Check(check.IsCompletedSuccessfully && gate.Open && Asks() == asks, "shaders after mods: \"Check mods\" keeps PLAY ANYWAY");
            Mods("switch", "a mod", "on");   // (a preset, on the way to a start)
            var may = (Task<bool>)Call("ShadersLetPlay")!;
            for (var end = DateTime.UtcNow.AddSeconds(20); !may.IsCompleted && DateTime.UtcNow < end; Thread.Sleep(10)) Application.DoEvents();
            Check(may.IsCompleted && !may.Result && Asks() == asks + 1, "shaders after mods: a preset that switches a mod on is asked about before that start");
            Ticks(20, () => Runs() == runs + 1 && gate.Now == ShaderGate.Phase.Failed);
            Check(Runs() == runs + 1 && gate.CanPlayAnyway, "shaders after mods: prepared again; it fails again, and PLAY ANYWAY is there at once");
        }
        finally { Environment.SetEnvironmentVariable("OPENSMASH_SHADERS_AUTO", auto); }
    }
}
