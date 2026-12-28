using System.Reflection;
using Avalonia.Headless;
using Avalonia.Input;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;

// One sound for each press, the right one, at the moment of the press, and no jumps on the way (Visuals/MenuSounds.cs, NewsArtwork.cs, PlayArtwork.cs).
static class MenuFeelChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL " + what); Console.WriteLine("PASS " + what); }

    public static void Run(string temporary)
    {
        string root = Path.Combine(temporary, "menu-feel-checks");
        foreach (string d in new[] { "tools", "runtime", "build" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "stand-in");
        var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 1280, Height = 720 };
        window.Show();
        var s = window.Surface; var heard = new List<MenuSound>();
        s.FrozenTime = 50; s.WipeWhenFrozen = true; MenuSounds.Heard = heard.Add;
        object? Get(string field) => typeof(ClassicSurface).GetField(field, Any)!.GetValue(s);
        void Frame(double later = 1 / 60.0) { s.FrozenTime += later; s.InvalidateVisual(); using (window.CaptureRenderedFrame()) { } }
        void Settle() { for (int i = 0; i < 4; i++) Frame(.5); }
        // what is heard from a press until everything stands still again
        void Heard(string what, Action press, params MenuSound[] want)
        {
            Settle(); heard.Clear(); press(); for (int i = 0; i < 8; i++) Frame(); Settle();
            Check(heard.SequenceEqual(want), $"{what}: {(want.Length == 0 ? "nothing" : string.Join(", ", want))} is heard" + (heard.SequenceEqual(want) ? "" : " (" + string.Join(", ", heard) + ")"));
        }
        void Press(Key key) => s.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = s });
        byte[] Look()
        {
            using var spots = ((WindowFrame)Get("_frame")!).Pixels.Lock();
            var all = new byte[spots.RowBytes * spots.Size.Height]; System.Runtime.InteropServices.Marshal.Copy(spots.Address, all, 0, all.Length); return all;
        }
        static double Apart(byte[] a, byte[] b) { long n = 0; for (int i = 0; i < a.Length; i += 4) n += Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]); return n / (a.Length * .75); }
        double[] Steps(Action press, int frames)
        {
            Settle(); var before = Look(); press(); var steps = new double[frames];
            for (int i = 0; i < frames; i++) { Frame(); var now = Look(); steps[i] = Apart(before, now); before = now; }
            return steps;
        }
        // a setting's row: chosen, held, changed, kept or put back
        void Settings()
        {
            var all = (Setting[])Get("_settings")!; var tabs = (Array)Get("_settingsTabs")!; var open = typeof(ClassicSurface).GetMethods(Any).First(m => m.Name == "OpenSettingsPage" && m.GetParameters().Length == 1);
            Setting[] Shown() => (Setting[])typeof(ClassicSurface).GetMethod("GetVisibleSettings", Any)!.Invoke(s, null)!;
            void To(string key)
            {
                int row = Array.FindIndex(Shown(), r => r.Key == key), tab = Enumerable.Range(0, tabs.Length).First(t => ((string[])(tabs.GetValue(t)!.GetType().GetProperty("SettingKeys")?.GetValue(tabs.GetValue(t)) ?? tabs.GetValue(t)!.GetType().GetField("SettingKeys")!.GetValue(tabs.GetValue(t)))!).Contains(key));
                open.Invoke(s, [tab]); Settle(); Press(Key.Right); Settle(); typeof(ClassicSurface).GetField("_sel", Any)!.SetValue(s, Array.FindIndex(Shown(), r => r.Key == key)); Settle();
            }
            string Value(string key) => s.GetSetting(key);
            To("volume"); s.ChangeSetting("volume", "50");
            Heard("a level taken hold of", () => Press(Key.Enter), MenuSound.Edit);
            Heard("a level one step on", () => Press(Key.Left), MenuSound.Step);
            Check(Math.Abs(MenuSounds.HeardAt - .5) < .001, "as loud as the volume is set");
            Heard("a level put back", () => Press(Key.Escape), MenuSound.Back); Check(Value("volume") == "50", "the old volume is back");
            Press(Key.Enter); Settle(); Heard("a level kept as it was", () => Press(Key.Escape), MenuSound.Back);
            Press(Key.Enter); Press(Key.Right); Settle(); Heard("a level kept", () => Press(Key.Enter), MenuSound.Choose); Check(Value("volume") == "55", "the new volume is kept");
            s.ChangeSetting("volume", "100");
            string two = all.First(r => r.Values.Length == 2 && r.Labels is ["On", "Off"] && r.Key != "menu_sounds" && !r.Text && r.Action == null && Shown().Contains(r)).Key;
            To(two); bool on = Value(two) == all.First(r => r.Key == two).Values[0];
            void Turn(bool to) { Press(Key.Enter); Press(to ? Key.Right : Key.Left); Settle(); }
            Turn(!on); Check(Value(two) == all.First(r => r.Key == two).Values[on ? 0 : 1], "held, nothing is changed yet"); Heard($"{two} turned", () => Press(Key.Enter), on ? MenuSound.Off : MenuSound.On); Turn(on);
            Heard($"{two} turned back", () => Press(Key.Enter), on ? MenuSound.On : MenuSound.Off);
            Heard($"{two} turned with the mouse", () => s.Activate("set:" + Array.FindIndex(all, r => r.Key == two)), on ? MenuSound.Off : MenuSound.On); s.Activate("set:" + Array.FindIndex(all, r => r.Key == two)); Settle();
        }
        // held down, a direction or a value is no rattle
        void Held()
        {
            var at = new List<(double At, double Loud)>(); MenuSounds.Heard = _ => at.Add((s.FrozenTime!.Value, MenuSounds.HeardAt));
            void Hold(double every, int times, MenuSound sound) { s.FrozenTime += 2; at.Clear(); for (int i = 0; i < times; i++) { s.Sound(sound); s.FrozenTime += every; } }
            foreach (var (what, every) in new[] { ("a controller", .08), ("a keyboard", .033) })
            {
                Hold(every, (int)(2 / every), MenuSound.Move); var gaps = at.Zip(at.Skip(1), (a, b) => b.At - a.At).ToArray();
                Check(at.Count is >= 10 and <= 16 && gaps.Min() >= .13 && at[0].Loud == 1 && at[^1].Loud is >= .49 and <= .51 && at.Zip(at.Skip(1), (a, b) => b.Loud <= a.Loud).All(b => b), $"two seconds of a direction held on {what} are {at.Count} sounds, softer down to a half");
            }
            Hold(.15, 10, MenuSound.Move); Check(at.Count == 10 && at.All(a => a.Loud == 1), "pressed by hand, each step is heard in full");
            Hold(.08, 20, MenuSound.Step); Check(at.Count <= 11, "a value held goes the same way");
            Hold(.08, 5, MenuSound.Choose); Check(at.Count == 5 && at.All(a => a.Loud == 1), "choices are all heard");
            MenuSounds.Heard = heard.Add;
        }
        // boxes that ask, what is lost by an answer, and letters
        void Boxes()
        {
            s.Navigate("presets"); Settle();
            Heard("New preset asks for a name", () => s.Activate("ps:new"), MenuSound.Question);
            Heard("a preset made", () => s.Activate("ps:ask:save"), MenuSound.Choose);
            Heard("a preset used", () => s.Activate("ps:use:opt:1"), MenuSound.On); Heard("and no longer", () => s.Activate("ps:use:opt:0"), MenuSound.Off);
            Heard("Delete asks first", () => s.Activate("ps:delete"), MenuSound.Question);
            Heard("deleted", () => s.Activate("modal:yes"), MenuSound.Delete);
            Heard("a box that comes by itself", () => s.Alert("Something", "To be told."), MenuSound.Question);
            Heard("closed", () => s.Activate("modal:yes"), MenuSound.Choose);
            var type = typeof(ClassicSurface).GetMethod("OpenBoard", Any)!; var board = type.GetParameters().Select(p => p.HasDefaultValue ? p.DefaultValue : null).ToArray(); (board[0], board[1], board[2], board[3], board[4]) = ("Search", "", 2, false, (Action<string>)(_ => { }));
            type.Invoke(s, board); Settle();
            Heard("a letter", () => s.Activate("key:a"), MenuSound.Type); Heard("a second one", () => s.Activate("key:b"), MenuSound.Type); Heard("one too many", () => s.Activate("key:c"), MenuSound.Bump);
            Heard("a letter taken away", () => s.Activate("key:delete"), MenuSound.Erase); s.Activate("key:delete"); Heard("none left", () => s.Activate("key:delete"), MenuSound.Edge);
            Heard("capital letters", () => s.Activate("key:shift"), MenuSound.Choose); Heard("the keyboard closed", () => s.Activate("key:cancel"), MenuSound.Back);
            type.Invoke(s, board); Heard("the keyboard's Done with Enter", () => Press(Key.Enter), MenuSound.Choose); type.Invoke(s, board); Heard("the keyboard left with Escape", () => Press(Key.Escape), MenuSound.Back);
        }
        try
        {
            s.Navigate("play");
            Heard("the page that is open already", () => s.Activate("nav:play"));
            Heard("another page", () => s.Activate("nav:mods"), MenuSound.Page);
            s.Confirm("A question", "With two answers.", () => { });
            Heard("beside a question's answers", () => Press(Key.PageUp));
            Heard("the first arrow, which shows what is selected", () => Press(Key.Up), MenuSound.Move);
            Heard("no answer above", () => Press(Key.Up), MenuSound.Edge);
            Heard("no answer above, again", () => { for (int i = 0; i < 5; i++) { Press(Key.Up); Frame(.3); } });
            Heard("to the other answer and its end", () => { foreach (var key in new[] { Key.Right, Key.Left, Key.Up }) { Press(key); Frame(); Frame(.3); } }, MenuSound.Move, MenuSound.Move, MenuSound.Edge);
            Heard("a question left with Escape", () => Press(Key.Escape), MenuSound.Back);
            s.Confirm("A question", "With two answers.", () => { });
            Heard("No", () => s.Activate("modal:no"), MenuSound.Back);
            s.Confirm("A question", "With two answers.", () => { });
            Heard("Yes", () => s.Activate("modal:yes"), MenuSound.Choose);
            Heard("Join without a whole code", () => typeof(ClassicSurface).GetMethod("RoomGo", Any)!.Invoke(s, null), MenuSound.Bump);

            s.Navigate("settings"); Settle(); var tabs = (Array)Get("_settingsTabs")!; var open = typeof(ClassicSurface).GetMethods(Any).First(m => m.Name == "OpenSettingsPage" && m.GetParameters().Length == 1);
            Check(tabs.Length > 7, "Settings has its pages of buttons");
            foreach (int page in new[] { 5, 6, 7 })   // Update, DLC, Storage
            {
                open.Invoke(s, [page]); Settle(); Press(Key.Right); Settle();   // (from the categories to the page)
                Heard("Settings page " + page + ", back to the categories", () => Press(Key.Left), MenuSound.Move);
                Heard("Settings page " + page + ", its first button", () => Press(Key.Right), MenuSound.Move);
            }

            Settings(); Held(); Boxes();

            s.Navigate("settings"); open.Invoke(s, [6]); Settle(); Press(Key.Right); Settle(); var lit = Look(); Frame(3); var later = Look();
            Check(Apart(lit, later) < 1, "a chosen button does not light up again when the page is painted after a rest");

            s.SetNews(Enumerable.Range(0, 3).Select(i => new Notice { Id = "feel-" + i, Title = "Post " + i, Text = "Some text." }).ToList());
            s.Navigate("news"); Settle();
            Heard("a post opened with Enter", () => Press(Key.Enter), MenuSound.Choose);
            Heard("a post left with Escape", () => Press(Key.Escape), MenuSound.Back);
            s.Activate("news:0"); Settle(); var way = Steps(() => Press(Key.Escape), 30);
            Check(way.Skip(12).Max() < 1.5 && way.Take(6).All(d => d > .5), "a closing post moves at once and comes to rest without a jump (" + string.Join(" ", way.Select(d => d.ToString("0.0"))) + ")");

            s.Navigate("play"); Settle(); s.OpenPlayMenu("mods"); Settle(); int black = 0;
            Settle(); s.Activate("nav:play"); for (int i = 0; i < 30; i++) { Frame(); var look = Look(); long sum = 0; for (int k = 0; k < look.Length; k += 4) sum += look[k] + look[k + 1] + look[k + 2]; if (sum / (look.Length * .75) < 40) black++; }
            Settle(); Check((string)Get("_playOpen")! == "" && black == 0, "Play pressed in one of its menus flies back out, without a black frame");
            Check(Steps(() => s.Activate("nav:play"), 20).Max() < 6, "Play pressed on Play leaves the panels where they are");
        }
        finally { MenuSounds.Heard = _ => { }; window.Close(); }
    }
}
