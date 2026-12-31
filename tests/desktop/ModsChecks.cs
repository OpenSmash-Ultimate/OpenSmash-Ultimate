using System.Collections;
using System.Reflection;
using System.Text.Json;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;
using SkiaSharp;

// The Mods page: pictures are read when they are looked at (Visuals/ModPictures.cs), a row at rest is a picture of itself, and a
// list without rows says why. With made-up mods.
static class ModsChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL " + what); Console.WriteLine("PASS " + what); }

    static string Painted(string file, int w, int h, SKColor color)
    {
        using var image = new SKBitmap(w, h); image.Erase(color); using var data = image.Encode(SKEncodedImageFormat.Png, 90);
        File.WriteAllBytes(file, data.ToArray()); return file;
    }

    public static void Run(string temporary, string? pictures)
    {
        string root = Path.Combine(temporary, "mods-checks");
        foreach (string d in new[] { "tools", "runtime", "build", "pictures" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "stand-in");
        string At(string name) => Path.Combine(root, "pictures", name);
        string wide = Painted(At("wide.png"), 1600, 700, SKColors.Teal), tall = Painted(At("tall.png"), 300, 900, SKColors.Orange), broken = At("broken.png"); File.WriteAllText(broken, "not a picture");

        using (var fit = ClassicSurface.FitPicture(wide, 480, 270)!) Check(fit.Width == 480 && fit.Height == 270 && fit.GetPixel(1, 1).Alpha == 255 && fit.GetPixel(478, 268).Alpha == 255, "mods: a wide picture fills its place");
        using (var fit = ClassicSurface.FitPicture(tall, 480, 270)!) Check(fit.GetPixel(5, 135).Alpha == 0 && fit.GetPixel(240, 3).Alpha == 255 && fit.GetPixel(240, 266).Alpha == 255, "mods: a tall one stands whole in the middle");
        Check(ClassicSurface.FitPicture(broken, 480, 270) == null && ClassicSurface.FitPicture(At("none.png"), 480, 270) == null, "mods: a damaged or missing picture is none");
        Check(ClassicSurface.PictureHost("https://images.gamebanana.com/img/ss/mods/a.jpg") && !ClassicSurface.PictureHost("http://images.gamebanana.com/a.jpg")
            && !ClassicSurface.PictureHost("https://gamebanana.com.example.org/a.jpg") && !ClassicSurface.PictureHost("file:///etc/hosts"), "mods: pictures are fetched from GameBanana only");

        var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 1280, Height = 720 };
        window.Show(); var s = window.Surface; s.FrozenTime = 10;
        object? Get(string name) => typeof(ClassicSurface).GetField(name, Any)!.GetValue(s);
        SKBitmap Frame(double later, string? name = null)
        {
            Dispatcher.UIThread.RunJobs(); s.FrozenTime += later; s.InvalidateVisual(); using var frame = window.CaptureRenderedFrame()!;
            if (name != null && pictures != null) frame.Save(Path.Combine(pictures, name + ".png"));
            using var stream = new MemoryStream(); frame.Save(stream); return SKBitmap.Decode(stream.ToArray());
        }
        void Press(Key key) => s.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = s });
        void Search(string text) => s.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = text });
        int Read() => ((IDictionary)Get("_picturesRead")!).Count;
        try
        {
            object Mod(string name, string picture, string group = "") => new { name, title = name, enabled = true, category = "Stages", author = "Ann", group, group_title = group, part = name, picture };
            var mods = Enumerable.Range(0, 40).Select(i => Mod($"Mod {i:00}", i == 1 ? broken : i % 2 == 0 ? wide : tall)).ToList();
            mods.InsertRange(0, [Mod("One", wide, "A pack"), Mod("Two", tall, "A pack")]); mods.Add(Mod(":code_patches", ""));
            s.Navigate("mods"); s.SetMods("{\"mods\":[]}"); Frame(1).Dispose(); using (var none = Frame(1, "mods-none")) Check(!Enumerable.Range(60, 500).Any(x => none.GetPixel(x, 270) is { Red: < 40, Green: < 40, Blue: < 40 }), "mods: without any there is no empty bar over the list");
            s.SetMods(JsonSerializer.Serialize(new { mods }));
            Check(Read() == 0, "mods: no picture is read with the list");
            Frame(1).Dispose();
            bool Shown() { var one = typeof(ClassicSurface).GetMethod("PictureOf", Any)!; var line = ((IList)Get("_modLines")!)[0]; return ((IDictionary)Get("_picturesRead")!).Values.Cast<object>().Any(v => (bool)v.GetType().GetField("Item2")!.GetValue(v)!); }
            for (var until = DateTime.UtcNow.AddSeconds(20); !Shown(); Thread.Sleep(10)) { if (DateTime.UtcNow > until) throw new TimeoutException("the picture was not read"); Dispatcher.UIThread.RunJobs(); }
            Frame(1).Dispose(); using (var page = Frame(1, "mods-picture")) { var at = page.GetPixel(1010, 260); Check(at.Green > 100 && at.Red < 40, "mods: the picked pack shows its picture (" + at + ")"); }
            Check(Read() <= 3, $"mods: only the pictures next to the picked mod are read ({Read()} of 43)");
            var pack = ((IList)Get("_modLines")!)[0]!; string meta = (string)pack.GetType().GetField("Meta")!.GetValue(pack)!;
            Check(meta.Contains("Stages") && meta.Contains("Ann"), "mods: a pack says what its parts have in common (" + meta + ")");
            for (int i = 0; i < 30; i++) { Press(Key.Down); Frame(.05).Dispose(); }
            Check(Read() <= 13, $"mods: the pictures seen longest ago are let go ({Read()} kept)");

            // (the frame, then the picture of the same row: nothing may move or change its color)
            Press(Key.Up); Frame(.01).Dispose(); Frame(.18).Dispose(); using (var painted = Frame(0)) using (var kept = Frame(.3))
            {
                int off = 0; for (int y = 280; y < 640; y++) for (int x = 60; x < 740; x++) { var (a, b) = (painted.GetPixel(x, y), kept.GetPixel(x, y)); if (Math.Abs(a.Red - b.Red) + Math.Abs(a.Green - b.Green) + Math.Abs(a.Blue - b.Blue) > 150) off++; }
                Check(off < 60, $"mods: the picked row looks the same once it is a picture ({off} points differ)");
            }

            // (the folder button: beside the x of the picked mod, and none on a pack, whose parts have their own)
            string asked = ""; void Folder(string id) { if (id.StartsWith("modfolder:")) asked = id; }
            s.ActionRequested += Folder;
            string chosen = s.ModNames((int)Get("_sel")! - 2).Single();
            Press(Key.Left); Press(Key.Left); Frame(1).Dispose(); Frame(1, "mods-folder").Dispose();
            Check((string)Get("_modPart")! == "folder", "mods: the folder button is reached from the switch");
            Press(Key.Enter);
            Check(asked == "modfolder:" + chosen, "mods: ... and asks for that mod's folder (" + asked + ")");
            typeof(MainWindow).GetMethod("Action", Any)!.Invoke(window, [asked]); Check(s.HasPrompt, "mods: a folder that is gone is said, not opened"); Press(Key.Escape); Frame(1).Dispose();
            Press(Key.Right); Press(Key.Right); asked = ""; s.Activate("modfolder:0"); s.Activate("modfolder:" + (((IList)Get("_modLines")!).Count - 1)); s.ActionRequested -= Folder;
            Check(asked == "", "mods: a pack and the code patches have no folder of their own");

            string About() { Frame(1).Dispose(); return (string)Get("_modEmpty")!; }
            Search("zzz"); Check(About().StartsWith("Try another name"), "mods: a search without a match says what to do");
            Press(Key.Escape); Check((string)Get("_modFind")! == "" && s.CurrentView == "mods", "mods: Escape clears the search and stays");
            s.Activate("modshow:off"); Check(About() == "Every mod is on.", "mods: an empty Off list says that every mod is on"); s.Activate("modshow:all");

            Press(Key.Down); s.ChooseModImport(); Frame(1).Dispose(); Frame(.1).Dispose();
            Check((string)Get("_hover")! == "modal:yes", "mods: Add starts on the file, not on Cancel"); s.Activate("modal:no");

            string Plain(string why) => (string)typeof(MainWindow).GetMethod("PlainCause", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [why])!;
            string language = OpenSmash.Launcher.UiLocale.Preference;
            try
            {
                OpenSmash.Launcher.UiLocale.Select("de");
                Check(Plain("a: b.zip: There is no mod for the game in it.\nc.zip: Something else") == "a: b.zip: Darin ist keine Mod für das Spiel.\nc.zip: Something else", "mods: why a file was not added, in the player's language");
                Check(Plain("gamebanana.com: Check your PC's date and time.\nYou can still play. Press Play, then Play anyway.") == "gamebanana.com: Prüfe Datum und Uhrzeit deines PCs.\nDu kannst trotzdem spielen. Drücke auf Spielen, dann auf „Trotzdem spielen“.", "mods: why the plugins did not download and that the game can be played, in the player's language");
            }
            finally { OpenSmash.Launcher.UiLocale.Select(language); }
            Check(ClassicSurface.NotAddedText("a.zip: Broken.\nb.zip: Empty.\nc.zip: Broken.") == "Broken.\na.zip\nc.zip\n\nEmpty.\nb.zip" && ClassicSurface.NotAddedText("a.zip: Broken.") == "a.zip: Broken.",
                "mods: many files that were not added are listed under each reason");
            Check(Plain("urlopen error\nConnection refused") == "Check your internet connection, then try again.", "mods: no internet is said once");

            Check(Plain("[Errno 28] No space left on device: '/mods/a: b'") == "The drive is full. Free some space, then try again." && Plain("[WinError 32] in use: 'x'") == "A file is in use. Close the game, then try again.", "mods: a full drive and a file in use in plain words");

            // (three switches while something else runs, one of them back again: one run for the two that are left)
            var sets = new List<string>(); void Asked(string id) { if (id == "mods:set") { var want = ((string[] Names, bool On))typeof(ClassicSurface).GetProperty("ModWanted", Any)!.GetValue(s)!; sets.Add(want.On + ":" + string.Join(",", want.Names)); } }
            s.ActionRequested += Asked; s.OperationRunning = true;
            int Row(string name) => Enumerable.Range(0, ((IList)Get("_modLines")!).Count).First(i => s.ModNames(i).SequenceEqual([name]));
            foreach (string name in new[] { "Mod 03", "Mod 04", "Mod 05", "Mod 04" }) s.Activate("modtoggle:" + Row(name));
            s.OperationRunning = false;
            for (var until = DateTime.UtcNow.AddSeconds(10); (bool)Get("_modsWorking")! && DateTime.UtcNow < until; Thread.Sleep(5)) Dispatcher.UIThread.RunJobs();
            s.ActionRequested -= Asked;
            Check(sets.SequenceEqual(["False:Mod 03,Mod 05"]), "mods: switches that wait go over together (" + string.Join(" ", sets) + ")");

            // the menu that the Mods tab opens on: five buttons and a strip, each opens its page, and back leads to the button it was opened from
            string[] Places() => [.. ((IEnumerable)Get("_hits")!).Cast<object>().Select(h => (string)h.GetType().GetField("Item1")!.GetValue(h)!).Distinct()];   // (a slanted button has many)
            string Chosen() => ((string[])typeof(ClassicSurface).GetProperty("MenuChoices", Any)!.GetValue(s)!)[(int)Get("_sel")!];
            void Opens(string id) { if (id == "act:browse") s.Navigate("mods_browser"); else if (id == "act:setup") s.Navigate("setup_modding"); else if (id == "act:share") s.ShowSharePrompt(); }   // (MainWindow.cs)
            var ways = new[] { ("hub:mods", "mods"), ("act:browse", "mods_browser"), ("act:presets", "presets"), ("act:setup", "setup_modding"), ("act:share", "mods_home"), ("act:downloads", "mods_downloads") };
            s.ActionRequested += Opens; s.Navigate("play"); s.Activate("nav:mods"); Frame(1).Dispose(); Frame(1, "mods-menu").Dispose();
            Check(s.CurrentView == "mods_home" && ways.All(w => Places().Contains(w.Item1)) && Places().Count(p => p.StartsWith("hub:") || p.StartsWith("act:")) == 6 && !Places().Contains("nav:back"), "mods: the tab opens on a menu of five buttons and the downloads");
            Check(Chosen() == "hub:mods" && (string)Get("_help")! == "41 mods, 41 on.", "mods: it starts on Your mods, and says how many there are (" + Get("_help") + ")");
            foreach (var (id, page) in ways)
            {
                typeof(ClassicSurface).GetField("_sel", Any)!.SetValue(s, Array.FindIndex(ways, w => w.Item1 == id)); Frame(1).Dispose(); Press(Key.Enter); Frame(1).Dispose();
                Check(s.CurrentView == page && s.HasPrompt == (id == "act:share"), $"mods: {id} opens {page}"); if (id == "hub:mods") Check(Places().Count(p => p is "act:add" or "act:check") == 2 && !Places().Any(p => p is "act:browse" or "act:presets" or "act:setup" or "act:share"), "mods: the list has two buttons over it");
                if (page is "mods" or "setup_modding") { s.Activate("nav:back"); Frame(1).Dispose(); Check(s.CurrentView == "mods_home" && Chosen() == id, $"mods: its Back leads to {id}"); s.Activate(id); Frame(1).Dispose(); }
                Press(Key.Escape); Frame(1).Dispose(); Check(s.CurrentView == "mods_home" && !s.HasPrompt && Chosen() == id, $"mods: back from {page} is on {id} again (" + Chosen() + ")");
            }
            s.Activate("nav:news"); Frame(1).Dispose(); s.Activate("nav:mods"); Frame(1).Dispose(); Check(Chosen() == "act:downloads", "mods: the menu remembers its button");
            Press(Key.Escape); Check(s.CurrentView == "play", "mods: back on the menu goes to Play"); s.ActionRequested -= Opens;
            s.SetMods("{\"mods\":[{\"name\":\"a\",\"enabled\":false}]}"); s.Navigate("mods_home"); typeof(ClassicSurface).GetField("_sel", Any)!.SetValue(s, 0); Frame(1).Dispose(); Check((string)Get("_help")! == "1 mod, off.", "mods: one that is off is said");
            s.SetMods("{\"mods\":[]}"); Frame(1).Dispose(); Check((string)Get("_help")! == "No mods yet.", "mods: and none"); s.SetMods(JsonSerializer.Serialize(new { mods }));

            s.PluginActivity(false); s.Navigate("setup_modding");
            string PluginsSay(params bool[] here)
            {
                s.SetMods("{\"mods\":[],\"plugins\":[" + string.Join(",", here.Select((ok, i) => $"{{\"name\":\"lib{i}.nro\",\"version\":\"1\",\"fetched\":{(ok ? "true" : "false")},\"status\":\"runs\"}}")) + "]}");
                Frame(1).Dispose(); return (string)Get("_pluginsSay")!;
            }
            Check(PluginsSay(true, true) == "Community plugins are ready" && PluginsSay(true, false) == "1 plugin is missing" && PluginsSay(false, false) == "2 plugins are missing", "plugins: ready only when none is missing");

            var shared = Enumerable.Range(0, 14).Select(_ => (new[] { "Mod 00", "Mod 01" }, "Mod 01")).Append((new[] { "Mod 02", "Mod 01" }, "Mod 01")).ToList();
            string found = s.ModCheckText(shared, ["Mod 03"]);
            Check(found.StartsWith("Mod 01 replaces 14 files of Mod 00.\nMod 01 replaces 1 file of Mod 02.\nIf something") && found.EndsWith("Newer on GameBanana:\nMod 03"), "mods: Check says which mod replaces another's files");
            Check(s.ModCheckText([], null).EndsWith("GameBanana did not answer, so updates were not checked."), "mods: Check without an answer from GameBanana says so");
            Check(s.ModCheckText([], [.. Enumerable.Range(0, 8).Select(i => "Mod " + i)]).EndsWith("Mod 4\n... and 3 more"), "mods: Check keeps a long list short");
            s.ShowModCheck(found, [("1", "2", "Mod 03")]); Frame(1, "mods-check").Dispose(); s.Activate("check_prompt:close");
        }
        finally { window.Close(); }
    }
}
