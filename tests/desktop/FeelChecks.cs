using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;

// How the menus answer: the keys along the top bar, the nudge where nothing lies, the sounds (Visuals/Feel.cs, MenuSounds.cs),
// the question boxes (Questions.cs) and letters the launcher's font lacks (Faces.cs).
static class FeelChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL " + what); Console.WriteLine("PASS " + what); }

    public static void Run(string temporary)
    {
        string root = Path.Combine(temporary, "feel-checks");
        foreach (string d in new[] { "tools", "runtime", "build" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "stand-in");
        var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 1280, Height = 720 };
        window.Show();
        var s = window.Surface; var heard = new List<MenuSound>();
        s.FrozenTime = 50; s.WipeWhenFrozen = true; MenuSounds.Heard = heard.Add;
        void Frame(double later = .5) { s.FrozenTime += later; s.InvalidateVisual(); using (window.CaptureRenderedFrame()) { } }
        void Press(Key key) { s.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = s }); Frame(.02); }
        object? Get(string field) => typeof(ClassicSurface).GetField(field, Any)!.GetValue(s);
        try
        {
            s.Navigate("play"); Frame(); Frame();
            heard.Clear(); s.StartEntrance(); Frame(.4);   // (a first frame that takes its time)
            Check((double)Get("_shownAt")! == s.FrozenTime && heard.SequenceEqual([MenuSound.Land]), "the opening starts once its first frame is there, so none of it is missed");
            Frame(2); Frame();
            byte[] Page()
            {
                s.InvalidateVisual(); using (window.CaptureRenderedFrame()) { } using var spots = ((WindowFrame)Get("_frame")!).Pixels.Lock();
                var all = new byte[spots.RowBytes * spots.Size.Height]; System.Runtime.InteropServices.Marshal.Copy(spots.Address, all, 0, all.Length); return all;
            }
            var opened = Page(); typeof(ClassicSurface).GetMethod("DropPictures", Any)!.Invoke(s, null);
            Check(opened.SequenceEqual(Page()), "after the opening Play looks as it does when it is drawn anew");

            // in a 4K window the page and an opened menu find room beside each other: made anew on the way back, they stop it for a second
            (window.Width, window.Height) = (3840, 2160); Frame(); Frame();
            (string Key, object Picture)[] Kept()
            {   // (Play's whole pages)
                var all = (System.Collections.IDictionary)Get("_scenes")!;
                return all.Keys.Cast<System.Runtime.CompilerServices.ITuple>().Where(k => (int)k[1]! == 3840)
                    .Select(k => (Key: (string)k[0]!, Kept: (System.Runtime.CompilerServices.ITuple)all[k]!)).Select(k => (k.Key, k.Kept[0]!)).ToArray();
            }
            s.OpenPlayMenu("mods"); for (int i = 0; i < 6; i++) Frame(.12); s.OpenPlayMenu(""); for (int i = 0; i < 4; i++) Frame(.12);
            var first = Kept(); s.OpenPlayMenu("mods"); for (int i = 0; i < 6; i++) Frame(.12); s.OpenPlayMenu(""); for (int i = 0; i < 4; i++) Frame(.12);
            Check(first.Length > 4 && first.All(a => Kept().Any(b => a.Key == b.Key && ReferenceEquals(a.Picture, b.Picture))), "in a 4K window Play and its open menu keep their pictures");
            (window.Width, window.Height) = (1280, 720); Frame(); Frame();
            heard.Clear(); var pages = new List<string>();
            for (int i = 0; i < 4; i++) { Press(Key.PageDown); pages.Add(s.CurrentView); Frame(); }
            Check(pages.SequenceEqual(["mods_home", "news", "settings", "profile"]) && heard.Count(h => h == MenuSound.Page) == 4, "Page Down goes along the top bar, each page with its sound");
            heard.Clear(); Press(Key.PageDown);
            Check(s.CurrentView == "profile" && heard.SequenceEqual([MenuSound.Edge]), "after the last page there is only the nudge");
            for (int i = 0; i < 4; i++) { Press(Key.PageUp); Frame(); }
            Check(s.CurrentView == "play", "Page Up goes back to Play");

            // during a page change only what shows of the new page is painted: no spot of the window may be left out
            int left = 0; const int Unpainted = unchecked((int)0xFFFF00FF); var frame = (WindowFrame)Get("_frame")!; Frame(); Frame();   // (the processor paints into two bitmaps in turn: neither may show what was in it)
            int[] all = new int[frame.PixelSize.Width * frame.PixelSize.Height];
            foreach (string page in new[] { "settings", "play" })
            {
                s.Navigate(page);
                for (int i = 0; i < 14; i++)
                {
                    Array.Fill(all, Unpainted); foreach (var one in frame.Both) using (var spots = one.Lock()) System.Runtime.InteropServices.Marshal.Copy(all, 0, spots.Address, all.Length);
                    Frame(1 / 60.0);
                    using (var spots = frame.Pixels.Lock()) System.Runtime.InteropServices.Marshal.Copy(spots.Address, all, 0, all.Length); left += all.Count(c => c == Unpainted);
                }
                Frame();
            }
            Check(left == 0 && frame.Both.Count() == 2, "a page change paints the whole window in every frame");

            heard.Clear(); Press(Key.Right); string at = (string)Get("_playSel")!; Frame();
            heard.Remove(MenuSound.Move); Press(Key.Right); Frame(.3); Press(Key.Right);
            Check((string)Get("_playSel")! == at && heard.SequenceEqual([MenuSound.Edge]), "an arrow with nothing that way keeps the selection, and its end is heard once");
            Frame(); heard.Clear(); Press(Key.Left);
            Check((string)Get("_playSel")! != at && heard.SequenceEqual([MenuSound.Move]), "an arrow that moves makes the move sound once");

            // the pointer over everything on every page: nothing may ask for a new frame while one is painted
            s.SetNews(Enumerable.Range(0, 4).Select(i => new Notice { Id = "n" + i, Title = "Post " + i, Text = "Text" }).ToList());
            s.SetMods("{\"mods\":[{\"name\":\"a\",\"title\":\"A mod\",\"enabled\":true},{\"name\":\"b\",\"title\":\"Another\",\"enabled\":false}]}");
            int over = 0;
            foreach (string page in new[] { "mods_home", "mods", "presets", "news", "profile", "settings", "remap", "play" })
            {
                s.Navigate(page); Frame(); Frame();
                foreach (var r in ((System.Collections.IEnumerable)Get("_hits")!).Cast<object>().Select(h => (System.Drawing.RectangleF)h.GetType().GetField("Item2")!.GetValue(h)!).ToArray())
                { window.MouseMove(new(r.X + r.Width / 2, r.Y + r.Height / 2)); Frame(.05); over++; }
            }
            Check(over > 40, "the pointer can go over everything on every page");
            window.MouseMove(new(2, 300)); Frame(); Frame();

            // what can be pressed shows that it is: under the pointer, and again while it is held down
            byte[] Seen(string id)
            {
                s.FrozenTime += .01; s.InvalidateVisual(); using var f = window.CaptureRenderedFrame()!; var r = Spot(id); int w = (int)r.Width, h = (int)r.Height; var all = new byte[w * h * 4];
                var hold = System.Runtime.InteropServices.GCHandle.Alloc(all, System.Runtime.InteropServices.GCHandleType.Pinned);
                try { f.CopyPixels(new Avalonia.PixelRect((int)r.X, (int)r.Y, w, h), hold.AddrOfPinnedObject(), all.Length, w * 4); } finally { hold.Free(); }
                return all;
            }
            System.Drawing.RectangleF Spot(string id) => ((System.Collections.IEnumerable)Get("_hits")!).Cast<object>().Where(h => (string)h.GetType().GetField("Item1")!.GetValue(h)! == id).Select(h => (System.Drawing.RectangleF)h.GetType().GetField("Item2")!.GetValue(h)!).First();
            var tick = typeof(ClassicSurface).GetMethod("Tick", Any)!; var last = typeof(ClassicSurface).GetField("_lastTick", Any)!;
            foreach (string id in new[] { "nav:mods", "nav:profile", "close" })
            {
                window.MouseMove(new(2, 300)); Frame(); Frame(); var rest = Seen(id); var at2 = Spot(id); var point = new Avalonia.Point(at2.X + at2.Width / 2, at2.Y + at2.Height / 2);
                window.MouseMove(point); Frame(.05); for (int i = 0; i < 5; i++) { last.SetValue(s, s.FrozenTime!.Value - .1); tick.Invoke(s, null); Frame(.05); }
                var lit = Seen(id); window.MouseDown(point, MouseButton.Left); var held = Seen(id); window.MouseMove(new(2, 300)); window.MouseUp(new(2, 300), MouseButton.Left);
                Check(!lit.SequenceEqual(rest) && !held.SequenceEqual(lit) && s.CurrentView == "play", $"{id} answers to the pointer and to being held down, and letting go elsewhere does nothing");
            }
            Frame(); Frame();

            s.Navigate("mods"); Frame(); Frame();
            foreach (string id in ((System.Collections.IEnumerable)Get("_hits")!).Cast<object>().Select(h => (string)h.GetType().GetField("Item1")!.GetValue(h)!).Where(i => i == "act:open" || i.StartsWith("modrow:") || i.StartsWith("modshow:")).Distinct().Take(3).ToArray())
            {
                var spot = Spot(id); var point = new Avalonia.Point(spot.X + spot.Width / 2, spot.Y + spot.Height / 2);
                window.MouseMove(point); Frame(); Frame(); var lit = Seen(id);
                window.MouseDown(point, MouseButton.Left); var held = Seen(id); window.MouseMove(new(2, 300)); window.MouseUp(new(2, 300), MouseButton.Left);
                Check(!held.SequenceEqual(lit) && s.CurrentView == "mods", $"{id} sinks in while it is held down");
            }
            s.Navigate("mods"); Frame(); Frame(); s.Activate("modfind:clear"); Press(Key.Down); Frame(); heard.Clear();
            Press(Key.Up); Frame(); Press(Key.Down); Frame();
            Check(heard.SequenceEqual([MenuSound.Move, MenuSound.Move]), "each step on the Mods page makes the move sound once");
            s.Navigate("mods_browser"); Frame(); Frame(); heard.Clear();
            Press(Key.Down); s.MarketplaceSound("bump"); s.MarketplaceHelp("Another line."); Frame(.02); Frame(); s.MarketplaceSound("choose");
            Check(heard.SequenceEqual([MenuSound.Bump, MenuSound.Choose]), "what is done in Browse mods makes the same sounds, once each");
            heard.Clear(); s.MarketplaceLeave(); Frame(.02); Frame();
            Check(s.CurrentView == "mods_home" && heard.SequenceEqual([MenuSound.Back]), "leaving Browse mods makes the back sound");

            // work that goes on rises into the help bar; only what got to its end is said to be done, and it goes by itself
            object? Job() => Get("_job");
            s.ShaderActivity(true, ""); Frame(); typeof(ClassicSurface).GetField("_shaderFrac", Any)!.SetValue(s, .4f); Frame(); heard.Clear(); s.ShaderActivity(false, ""); Frame(.01);
            Check(!heard.Contains(MenuSound.Done) && Job() != null, "work that was broken off is not said to be done"); Frame(); Frame(); Check(Job() == null, "it leaves the help bar");
            s.ShaderActivity(true, ""); Frame(); typeof(ClassicSurface).GetField("_shaderFrac", Any)!.SetValue(s, 1f); Frame(); heard.Clear(); s.ShaderActivity(false, ""); Frame(.01); Frame(.5);
            Check(heard.Count(h => h == MenuSound.Done) == 1 && Job() != null, "work that got to its end is said to be done, with one sound"); Frame(2); Frame(); Check(Job() == null, "and leaves the help bar as well");

            s.SoundsOn = false; heard.Clear(); Frame(); Press(Key.Right); Press(Key.PageDown); Frame();
            Check(heard.Count == 0 && File.ReadAllText(Path.Combine(root, "build", "menu_sounds.txt")).Trim() == "off", "menu sounds switched off stay silent and are remembered");
            s.SoundsOn = true;

            // a box springs open from its first frame on, keeps the page from being pressed, and is gone after its answer
            var hits = (System.Collections.IList)Get("_hits")!; bool said = false;
            bool Can(string id) => hits.Cast<object>().Any(h => (string)h.GetType().GetField("Item1")!.GetValue(h)! == id);
            s.Confirm("Delete preset", "Its mods stay installed.", () => said = true); Frame(.01);
            Check(Can("modal:yes") && Can("modal:no") && !Can("nav:mods"), "a question can be answered at once and covers the page");
            Frame(); s.Activate("modal:yes"); Frame(.03);
            Check(said && !Can("modal:yes") && Can("nav:mods"), "an answered question gives the page back while it fades");
            foreach (double width in new[] { 1280.0, 560 })
            {
                window.Width = width; s.ShowSharePrompt(); Frame();
                Check(new[] { "share_prompt:copy", "share_prompt:share", "share_prompt:paste", "share_prompt:install", "share_prompt:cancel" }.All(Can), $"every answer of the largest box is there at a width of {width}");
                s.Activate("share_prompt:cancel"); Frame();
            }
        }
        finally { MenuSounds.Heard = null; window.Close(); }

        // (a system without any Japanese font has none to show)
        if (SkiaSharp.SKFontManager.Default.MatchCharacter('\u3055') != null)
        {
            using var picture = new OpenSmash.Visuals.Bitmap(200, 60); using var g = OpenSmash.Visuals.Graphics.FromImage(picture);
            var theme = new ArtworkTheme(); using var font = theme.Body(24, true);
            theme.DrawText(g, "\u3055\u304f\u3089", font, System.Drawing.Color.White, 0, 0, 200, 60);
// (Windows' Yu Gothic UI sets these letters narrow: 49 points, where others take 72)
            float wide = theme.TextWidth(g, "\u3055\u304f\u3089", font, 0, false); int ink = picture.Native.Pixels.Sum(c => c.Alpha) / 255;
            using var found = SkiaSharp.SKFontManager.Default.MatchCharacter(null, SkiaSharp.SKFontStyle.Bold, ["en"], '\u3055');
            Check(ink > 60 && wide > 40 && found?.ContainsGlyph(0x3055) == true, $"a name in Japanese is drawn in the English launcher ({found?.FamilyName ?? "no font"}: {ink} points of ink, {wide} wide)");
        }
    }
}
