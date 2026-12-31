using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Core.Arena;
using OpenSmash.Visuals;
using SkiaSharp;

// By hand, with the models SSBU Arena's tool made from one's own game (they are never part of the tests):
//   --replay-match <file.ssbv> <fighter> <fighter> <stage>     a made-up match between any two fighters, for that tool
//   --replay-models <install> <file.ssbv> <folder for pictures>  what the viewer paints of it, and how long that takes
//   --replay-page <install> <file.ssbv> <folder for pictures>    the launcher's own page with it, as a player sees it
//   --replay-poses <install> <file.ssbv> <file.csv>              where every bone of every fighter is in every frame: "frame,slot,bone,x,y"
static class ReplayModelChecks
{
    public static void Match(string[] a) => Console.WriteLine(ReplaySample.Write(a[0], new() { Name = "One", Fighter = a[1] }, new() { Name = "Two", Fighter = a[2] }, new DateTime(2026, 3, 14, 20, 0, 0), most: 1500, stage: a[3]) + " frames");

    public static void Page(string[] a)
    {
        AppBuilder.Configure<App>().WithInterFont().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
        const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public; string root = Directory.CreateTempSubdirectory("opensmash-page-").FullName; Directory.CreateDirectory(a[2]);
        foreach (string d in new[] { "tools", "runtime", "build", "mods" }) Directory.CreateDirectory(Path.Combine(root, d)); File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "stand-in");
        var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 1440, Height = 810 }; window.Show(); var s = window.Surface; s.FrozenTime = 50; s.ArenaSupported = true; s.Arena.State = ReplayPageChecks.State(a[0]); s.ReplayLog = Console.WriteLine;
        void Wait(Task work, string of) { var t = Stopwatch.StartNew(); while (!work.IsCompleted && t.Elapsed.TotalMinutes < 5) { Thread.Sleep(10); Dispatcher.UIThread.RunJobs(); } Dispatcher.UIThread.RunJobs(); Console.WriteLine($"{of}: {t.ElapsedMilliseconds} ms{(work.IsCompleted ? "" : ", NOT DONE")}"); }
        typeof(ClassicSurface).GetMethod("ReplayOpen", any)!.Invoke(s, [ReplayFile.Read(a[1])]); Wait(s.ReplayWork, "match"); Wait(s.ReplayModelWork, "models");
        var frames = ((ReplayFile)typeof(ClassicSurface).GetField("_replay", any)!.GetValue(s)!).Frames.Count; typeof(ClassicSurface).GetField("_replayPlays", any)!.SetValue(s, false);
        for (int i = 0; i < 12; i++)
        {
            typeof(ClassicSurface).GetField("_replayPos", any)!.SetValue(s, (double)(frames * i / 12)); if (i == 8) s.Activate("replay:boxes");
            for (int j = 0; j < 20; j++) { s.FrozenTime += 1; s.InvalidateVisual(); using (window.CaptureRenderedFrame()) { } Thread.Sleep(5); Dispatcher.UIThread.RunJobs(); }
            s.InvalidateVisual(); using var f = window.CaptureRenderedFrame(); f!.Save(Path.Combine(a[2], $"page{i}.png"));
        }
        window.Close(); Directory.Delete(root, true);
    }

    public static void Poses(string[] a)
    {
        var (models, why) = Task.Run(() => ReplayModels.Load(a[0], Path.GetDirectoryName(Path.GetFullPath(a[2]))!, a[1], () => Console.WriteLine("made by the tool"), default)).Result; Console.WriteLine(why ?? "read"); if (models == null) return;
        var r = ReplayFile.Read(a[1]); using var to = new StreamWriter(a[2]); to.WriteLine("frame,slot,bone,x,y");
        foreach (var (actor, body) in models.Fighters.Select((m, i) => (m, (Func<ReplayFrame, ReplayBody?>)(f => f.Main[i]))).Concat(models.Others.Select(o => ((ReplayActor?)o.Value, (Func<ReplayFrame, ReplayBody?>)(f => f.Others?.FirstOrDefault(b => b.Body.Slot == o.Key).Body)))))
        {
            if (actor == null) continue; var poses = new ReplayPoses(actor, r, body, f => models.Throwers(f, Array.IndexOf(models.Fighters, actor))); var skin = new System.Numerics.Matrix4x4[actor.Model.Parent.Length];
            foreach (var f in r.Frames)
                if (body(f) is { } b && poses.Pose(f.At, skin, out float facing, out float swing))
                    for (int i = 0; i < skin.Length; i++)
                    {
                        // (a bone's own place at rest, moved like what hangs on it)
                        System.Numerics.Matrix4x4.Invert(actor.Model.Inverse[i], out var rest); var p = (rest * skin[i]).Translation * actor.Scale;
                        to.WriteLine(FormattableString.Invariant($"{f.At},{b.Slot},{actor.Model.Names?[i] ?? i.ToString()},{(p.Z * MathF.Cos(swing) + p.X * MathF.Sin(swing)) * facing + b.X:0.###},{p.Y + b.Y:0.###}"));
                    }
        }
    }

    public static void Paint(string[] a)
    {
        var (models, why) = Task.Run(() => ReplayModels.Load(a[0], Path.GetDirectoryName(Path.GetFullPath(a[2]))!, a[1], () => Console.WriteLine("made by the tool"), default)).Result; Console.WriteLine(why ?? "read"); if (models == null) return;
        var t = Stopwatch.StartNew(); var r = ReplayFile.Read(a[1]); using var scene = new ReplayScene(models, r); Console.WriteLine($"pictures {t.ElapsedMilliseconds} ms");
        foreach (var (name, m) in models.Fighters.Select((f, i) => ("fighter " + i, f?.Model)).Append(("stage", models.Stage?.Model))) if (m != null) Console.WriteLine($"{name}: {m.Meshes.Count} meshes, {m.Meshes.Sum(q => q.Points.Length)} points, {m.Meshes.Sum(q => q.Index.Length) / 3} triangles, {m.Textures} pictures, {m.Parent.Length} bones");
        Directory.CreateDirectory(a[2]); int w = 1440, h = 640; var ink = new uint[w * h]; TimeSpan painted = default; int n = r.Frames.Count;
        for (int i = 0; i < 8; i++) Save(Path.Combine(a[2], $"whole{i}.png"), r.Frames[n * i / 8], 6, 0, 24);
        // (close to each fighter in turn)
        for (int i = 0; i < 12; i++) { var fr = r.Frames[n * i / 12]; if (fr.Of(i % 2) is { } b) Save(Path.Combine(a[2], $"near{i}.png"), fr, 24, b.X, b.Y + 8); if (!scene.Shown(i % 2)) Console.WriteLine($"near{i}: no motion, a plain figure"); }
        foreach (var (ww, hh) in new[] { (1440, 640), (1920, 853) })
        {
            painted = default; t.Restart(); var each = new List<double>(); double was = 0; using var on = SKSurface.Create(new SKImageInfo(ww, hh)); for (int i = 0; i < Math.Min(600, n); i++) { Draw(on.Canvas, r.Frames[i], ww, hh, ww / 240f, ww / 2f, hh * .7f); each.Add(t.Elapsed.TotalMilliseconds - was); was = t.Elapsed.TotalMilliseconds; }
            each.Sort(); Console.WriteLine($"{ww}x{hh}: {each.Average():0.0} ms a frame, one in twenty over {each[each.Count * 19 / 20]:0.0} ms, {Environment.ProcessorCount} cores; {painted.TotalMilliseconds / each.Count:0.0} ms of it the fighters and items");
        }
        // (as PaintReplayScene does)
        void Draw(SKCanvas canvas, ReplayFrame fr, int ww, int hh, float k, float left, float top)
        {
            canvas.Clear(new SKColor(0xfff6dde4));
            foreach (var (sheet, moved) in scene.Stage(r, fr)) sheet.Draw(canvas, moved, k, left, top, null);
            long began = Stopwatch.GetTimestamp(); var part = scene.Paint(r, fr, ref ink, ww, hh, k, left, top); painted += Stopwatch.GetElapsedTime(began); if (part.W == 0) return;
            using var on = SKImage.FromPixelCopy(new SKImageInfo(part.W, part.H, SKColorType.Bgra8888, SKAlphaType.Premul), MemoryMarshal.AsBytes(ink.AsSpan(0, part.W * part.H))); canvas.DrawImage(on, part.X, part.Y);
        }
        void Save(string file, ReplayFrame fr, float k, float x, float y)
        {
            using var picture = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul)); using (var canvas = new SKCanvas(picture)) Draw(canvas, fr, w, h, k, w / 2f - x * k, h / 2f + y * k);
            using var to = File.Create(file); picture.Encode(to, SKEncodedImageFormat.Png, 90);
        }
    }
}
