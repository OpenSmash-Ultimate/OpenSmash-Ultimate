using System.Reflection;
using Avalonia.Headless;
using Avalonia.Input;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;

// Keys, clicks and the pointer at random over every page, with a frame painted after each: whatever order they come in,
// nothing may end the launcher. The order is the same in every run; OPENSMASH_TEST_SEED and OPENSMASH_TEST_STEPS try others.
static class RandomChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
    static readonly Key[] Keys = [Key.Up, Key.Down, Key.Left, Key.Right, Key.Up, Key.Down, Key.Left, Key.Right, Key.Enter, Key.Enter, Key.Escape, Key.PageUp, Key.PageDown, Key.Tab, Key.Space, Key.Back, Key.Home, Key.End, Key.A];

    public static void Run(string temporary)
    {
        int Given(string name, int usual) => int.TryParse(Environment.GetEnvironmentVariable(name), out int n) ? n : usual;
        int seed = Given("OPENSMASH_TEST_SEED", 1), steps = Given("OPENSMASH_TEST_STEPS", 300);
        string root = Path.Combine(temporary, "random-checks");
        foreach (string d in new[] { "tools", "runtime", "build" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "stand-in");
        var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 960, Height = 540 }; window.Show();
        var s = window.Surface; s.FrozenTime = 50; s.WipeWhenFrozen = true; s.HdrSupported = s.ArenaSupported = true;
        s.SetNews(Enumerable.Range(0, 6).Select(i => new Notice { Id = "n" + i, Title = "Post " + i, Text = "Text" }).ToList());
        s.SetMods("{\"mods\":[" + string.Join(",", Enumerable.Range(0, 9).Select(i => $"{{\"name\":\"m{i}\",\"title\":\"Mod {i}\",\"enabled\":{(i % 2 == 0 ? "true" : "false")}}}")) + "]}");
        var random = new Random(seed); var last = new Queue<string>(); var seen = new HashSet<string>();
        var hits = typeof(ClassicSurface).GetField("_hits", Any)!; var tick = typeof(ClassicSurface).GetMethod("Tick", Any)!; var ticked = typeof(ClassicSurface).GetField("_lastTick", Any)!;
        void Did(string what) { last.Enqueue(s.CurrentView + ": " + what); if (last.Count > 12) last.Dequeue(); }
        void Frame(double later) { s.FrozenTime += later; ticked.SetValue(s, s.FrozenTime!.Value - later); tick.Invoke(s, null); s.InvalidateVisual(); using (window.CaptureRenderedFrame()) { } Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }
        try
        {
            Frame(.1);
            for (int i = 0; i < steps; i++)
            {
                if (s.IsInstaller || i % 40 == 0) s.Navigate(new[] { "play", "mods", "news", "settings", "profile", "presets", "remap", "mods_home" }[i / 40 % 8]);
                seen.Add(s.CurrentView); int what = random.Next(100);
                if (what < 55) { var key = Keys[random.Next(Keys.Length)]; Did(key.ToString()); s.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = s }); }
                else if (what < 90)
                {
                    var spots = ((System.Collections.IEnumerable)hits.GetValue(s)!).Cast<object>().Select(h => (Id: (string)h.GetType().GetField("Item1")!.GetValue(h)!, At: (System.Drawing.RectangleF)h.GetType().GetField("Item2")!.GetValue(h)!)).Where(h => h.Id is not ("close" or "min" or "max")).ToArray();
                    if (spots.Length > 0)
                    {
                        var (id, at) = spots[random.Next(spots.Length)]; var point = new Avalonia.Point(at.X + at.Width / 2, at.Y + at.Height / 2);
                        Did((what < 72 ? "click " : "over ") + id); window.MouseMove(point); if (what < 72) { window.MouseDown(point, MouseButton.Left); Frame(.02); window.MouseUp(point, MouseButton.Left); }
                    }
                }
                else if (what < 94) { Did("wheel"); window.MouseWheel(new(480, 300), new Avalonia.Vector(0, random.Next(-3, 4))); }
                else if (what < 96) { Did("another size"); (window.Width, window.Height) = random.Next(2) == 0 ? (960, 540) : (560, 700); }
                else if (what < 98) { Did("a question"); s.Confirm("Question", "Words.", () => { }); }
                else { Did("work"); if (random.Next(2) == 0) ShaderBar.Show(s, .3f); else ShaderBar.Hide(s); }
                Frame(random.Next(3) switch { 0 => .016, 1 => .05, _ => .5 });
            }
        }
        catch (Exception e) { throw new Exception($"FAIL random input {seed} ended the launcher after: {string.Join(", ", last)}\n{(e as TargetInvocationException)?.InnerException ?? e}"); }
        if (seen.Count < 6) throw new Exception("FAIL random input saw only " + string.Join(", ", seen));
        Console.WriteLine($"PASS {steps} random keys and clicks over {seen.Count} pages do not end the launcher");
        window.Close();
    }
}
