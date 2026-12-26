using System.Reflection;
using Avalonia.Headless;
using Avalonia.Input;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;

// The four arrows (a controller's stick and D-pad press them too, PadMenu.cs) on every tile of Play and its menus: each goes
// to something that lies on that side, every tile is reached, and the way back leads back.
static class MoveChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
    static void Check(bool ok, string message) { if (!ok) throw new Exception("FAIL " + message); Console.WriteLine("PASS " + message); }

    public static void Run(string temporary)
    {
        string root = Path.Combine(temporary, "move-checks");
        foreach (string d in new[] { "tools", "runtime", "build", "mods" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "stand-in");
        var window = new MainWindow([], root, enableBackgroundActions: false); window.Show();
        var s = window.Surface; s.FrozenTime = 50; bool say = Environment.GetEnvironmentVariable("OPENSMASH_TEST_MOVES") == "1";   // (prints where every arrow leads)
        object? Get(string field) => typeof(ClassicSurface).GetField(field, Any)!.GetValue(s);
        void Set(string field, object value) => typeof(ClassicSurface).GetField(field, Any)!.SetValue(s, value);
        string[] Choices() => (string[])typeof(ClassicSurface).GetProperty("MenuChoices", Any)!.GetValue(s)!;
        List<(string Id, (float X, float Y)[] At)> Spots() => (List<(string, (float, float)[])>)Get("_playSpots")!;
        void Frame() { for (int i = 0; i < 2; i++) { s.FrozenTime += 5; s.InvalidateVisual(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); using (window.CaptureRenderedFrame()) { } } }
        void Press(Key key) => s.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = s });
        string At() => Choices()[(int)Get("_sel")!];
        string To(string from, Key key) { Set("_lastMove", default((string, string, Key))); Set("_sel", Array.IndexOf(Choices(), from)); Press(key); return At(); }

        Key[] ways = [Key.Left, Key.Right, Key.Up, Key.Down];
        foreach (bool all in new[] { true, false })
        foreach (var (w, h) in new[] { (1280, 720), (1920, 1080), (960, 540), (700, 900) })
        {
            (window.Width, window.Height) = (w, h); s.HdrSupported = s.ArenaSupported = all;
            foreach (string menu in new[] { "", "vanilla", "mods", "hdr", "arena", "vanilla/room", "mods_home" })
            {
                if (!all && menu is "hdr" or "arena") continue;
                if (menu == "mods_home") s.Navigate(menu); else { s.Navigate("play"); typeof(ClassicSurface).GetMethod("OpenPlayMenu", Any)!.Invoke(s, [menu]); } Frame();
                string where = $"{(menu == "" ? "Play" : menu)} at {w} x {h}{(all ? "" : ", two panels")}";
                var spots = Spots().ToList(); var ids = Choices(); if (spots.Count == 0) continue;   // (nothing to choose but Back)
                var wrong = new List<string>();
                var reached = new HashSet<string> { ids[0] }; var next = new Queue<string>(reached);
                (float L, float T, float R, float B) Box(string id) { var p = spots.First(q => q.Id == id).At; return (p.Min(q => q.X), p.Min(q => q.Y), p.Max(q => q.X), p.Max(q => q.Y)); }
                foreach (string id in ids) foreach (var key in ways)
                {
                    string to = To(id, key); if (say) Console.WriteLine($"  {where}: {id} {key} -> {(to == id ? "-" : to)}");
                    var a = Box(id); var b = Box(to);
                    bool level = Math.Min(a.B, b.B) - Math.Max(a.T, b.T) > .1f * Math.Min(a.B - a.T, b.B - b.T), above = Math.Min(a.R, b.R) - Math.Max(a.L, b.L) > .1f * Math.Min(a.R - a.L, b.R - b.L);
                    bool that = key switch { Key.Left => level && b.L < a.L && b.R < a.R, Key.Right => level && b.L > a.L && b.R > a.R, Key.Up => above && b.T < a.T && b.B < a.B, _ => above && b.T > a.T && b.B > a.B };
                    if (to != id && !that) wrong.Add($"{id} {key} -> {to}");
                    if (to == id) continue;
                    Press(key switch { Key.Left => Key.Right, Key.Right => Key.Left, Key.Up => Key.Down, _ => Key.Up }); if (At() != id) wrong.Add($"{id} {key} and back -> {At()}");
                }
                while (next.TryDequeue(out string? id)) foreach (var key in ways) if (To(id, key) is var to && reached.Add(to)) next.Enqueue(to);
                foreach (string id in ids.Except(reached)) wrong.Add(id + " is never reached");
                Check(wrong.Count == 0, $"arrows, {where}: {(wrong.Count == 0 ? "each goes to its side, and back" : string.Join("; ", wrong))}");
            }
        }
        // every number of tiles a menu can have (what Ranked and HDR offer changes with their state)
        (window.Width, window.Height) = (1280, 720); s.Navigate("play"); Frame();
        var neighbour = typeof(ClassicSurface).GetMethod("Neighbour", Any)!; Set("_lastMove", default((string, string, Key)));
        foreach (string menu in new[] { "vanilla", "mods", "mods_home", "hdr", "arena" }) foreach (bool says in menu == "arena" ? new[] { false, true } : [false]) foreach (bool job in menu == "arena" ? new[] { false, true } : [false])
        {
            Set("_rankedSays", says); Set("_rankedJob", job);
            var look = typeof(ClassicSurface).GetMethod("LookOf", Any)!.Invoke(s, [menu])!; var tiles = (Func<int, List<(float X, float Y)[]>>)look.GetType().GetProperty("Tiles")!.GetValue(look)!;
            foreach (int n in menu switch { "vanilla" => new[] { 3 }, "mods" => [5], "mods_home" => [6], "arena" when job => [2, 3], _ => [1, 2, 3, 4, 5] })
            {
                var at = tiles(n).Take(n).Select((t, i) => (Id: "" + i, At: t)).ToList(); var wrong = new List<string>(); var reached = new HashSet<string> { "0" }; var next = new Queue<string>(reached);
                while (next.TryDequeue(out string? id)) foreach (var key in ways) if (neighbour.Invoke(s, [at, id, key]) is string to && reached.Add(to)) next.Enqueue(to);
                foreach (var (id, _) in at) foreach (var key in new[] { Key.Left, Key.Right }) if (neighbour.Invoke(s, [at, id, key]) is string to && neighbour.Invoke(s, [at, to, key == Key.Left ? Key.Right : Key.Left]) == null) wrong.Add($"{id} {key} -> {to}, not back");
                Check(reached.Count == at.Count && wrong.Count == 0, $"arrows, {menu} with {n} tiles{(says ? ", a line" : "")}{(job ? ", a job" : "")}: all reached{(wrong.Count > 0 ? " " + string.Join("; ", wrong) : "")} {string.Join(",", reached)}");
            }
        }
        Set("_rankedSays", false); Set("_rankedJob", false);

        // the other pages
        s.SetNews(Enumerable.Range(0, 5).Select(i => new Notice { Id = "n" + i, Title = "Post " + i, Text = "Text" }).ToList());
        s.Navigate("news"); Frame(); int News() => (int)Get("_newsSel")!;
        for (int i = 0; i < 5; i++) { Set("_newsSel", i); var was = Hits(s); foreach (var key in ways) { Set("_newsSel", i); Press(key); Beside(was, "news:" + i, "news:" + News(), key, "news"); } }
        Console.WriteLine("PASS arrows, news: each goes to its side");
        s.Navigate("setup_modding"); Frame(); Walk(window, () => ((string[])typeof(ClassicSurface).GetProperty("PluginActionIds", Any)!.GetValue(s)!)[(int)Get("_sel")!], "plugins");
        window.Close();

        // the way a thumb lies on a pad: Right held and Up touched stays Right
        string Way(string was, int x, int y, params string[] held) => ClassicSurface.PadWay(new HashSet<string>(held), x, y, was);
        Check(Way("Right", 0, 0, "dpright", "dpup") == "Right" && Way("Right", 0, 0, "dpup") == "Up" && Way("", 0, 0, "dpright", "dpup") == "" && Way("", 0, 0, "dpright") == "Right", "pad: the D-pad's first way stays while it is held");
        Check(Way("Right", 22000, -24000) == "Right" && Way("Right", 9000, -30000) == "Up" && Way("", 30000, -9000) == "Right" && Way("Right", 14000, 0) == "Right" && Way("", 14000, 0) == "" && Way("Up", 0, 30000) == "Down", "pad: a stick held a little askew keeps its way");
    }

    static List<(string Id, System.Drawing.RectangleF R)> Hits(ClassicSurface s) => ((List<(string, System.Drawing.RectangleF)>)typeof(ClassicSurface).GetField("_hits", Any)!.GetValue(s)!).ToList();
    static void Beside(List<(string Id, System.Drawing.RectangleF R)> hits, string from, string to, Key key, string page)
    {
        if (from == to || !hits.Exists(h => h.Id == from) || !hits.Exists(h => h.Id == to)) return;   // (one out of sight: a list scrolled)
        var a = hits.Last(h => h.Id == from).R; var b = hits.Last(h => h.Id == to).R;
        float dx = b.X + b.Width / 2 - a.X - a.Width / 2, dy = b.Y + b.Height / 2 - a.Y - a.Height / 2; bool level = b.Bottom > a.Top && b.Top < a.Bottom;
        bool that = key switch { Key.Left => b.Left < a.Left && (level || b.X + b.Width / 2 <= a.Left + 2), Key.Right => b.Right > a.Right && (level || b.X + b.Width / 2 >= a.Right - 2), Key.Up => dy < 0 && b.Bottom <= a.Top + 4, _ => dy > 0 && b.Top >= a.Bottom - 4 };
        if (!that) throw new Exception($"FAIL arrows, {page}: {key} from {from} {a} goes to {to} {b}");
        if (!level && key is Key.Left or Key.Right && Environment.GetEnvironmentVariable("OPENSMASH_TEST_MOVES") == "1") Console.WriteLine($"  {page}: {key} from {from} is aside: {to}");
    }
    // Arrows at random over a page (the same in every run), each judged by where things lie.
    public static void Walk(MainWindow window, Func<string> chosen, string page, int steps = 120)
    {
        var s = window.Surface; var random = new Random(3); var seen = new HashSet<string>();
        void Frame() { s.FrozenTime += 2; s.InvalidateVisual(); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); using (window.CaptureRenderedFrame()) { } }
        for (int i = 0; i < steps; i++)
        {
            Frame(); var hits = Hits(s); string from = chosen(), view = s.CurrentView; var key = new[] { Key.Left, Key.Right, Key.Up, Key.Down }[random.Next(4)];
            s.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = s });
            seen.Add(chosen()); Beside(hits, from, chosen(), key, page);
        }
        Check(seen.Count > 1, $"arrows, {page}: each goes to its side ({seen.Count} places)");
    }
}
