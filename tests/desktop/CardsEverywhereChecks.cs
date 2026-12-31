using System.Reflection;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;
using Spot = System.Drawing.RectangleF;

// The Play page has the same cards on Windows, macOS and Linux, in the same order, size and colour. Where Ranked or HDR does not
// run yet its card can be chosen and says so, and nothing in it does anything. Alone: --cards.
static class CardsEverywhereChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static readonly PadDevice Pad = new(5, "XInput Controller #1", "xboxone", "0300fa67380700002647000000017801");
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL cards: " + what); Console.WriteLine("PASS cards: " + what); }

    public static void Run(string temporary)
    {
        string language = UiLocale.Language; UiLocale.Select("en");
        string? shots = Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT") is { } to ? Path.GetDirectoryName(to) : null;
        var seen = new Dictionary<string, string>();
        try { Words(); foreach (string system in new[] { "Windows", "macOS", "Linux" }) One(system); } finally { UiLocale.Select(language); }
        Check(seen["macOS"] == seen["Windows"] && seen["Linux"] == seen["Windows"], "the same cards in the same places and colours on all three systems: " + string.Join("  //  ", seen.Select(s => s.Key + " " + s.Value)));

        // no language lacks the words for what a system does not have yet, a launcher that an update did not bring, or the bar during a build
        void Words()
        {
            string[] texts = ["This launcher ({0}) is older than the game ({1}) and can't replace itself where it is. Get the new one from its page.", "The game can be played as it is. The launcher tries again the next time it is opened, or get it from its page.", "{0} is not on {1} yet. It is coming in a later version.", "Not available yet", "This launcher ({0}) is older than the game ({1}). Press Update to get the new launcher.",
                "Your game files, settings and save were kept. Close the launcher and open it again to use the new one.", "The launcher was not updated", "OpenSmash updated", "Updating OpenSmash", "Updating OpenSmash...", "Rebuilding the game", "Building the game", "Preparing shaders"];
            var files = typeof(UiLocale).Assembly.GetManifestResourceNames().Where(n => n.StartsWith("Locales.") && n.EndsWith(".json") && n != "Locales.en.json").ToArray(); var lacks = new List<string>();
            foreach (string file in files)
            {
                using var stream = typeof(UiLocale).Assembly.GetManifestResourceStream(file)!; using var doc = System.Text.Json.JsonDocument.Parse(stream); var words = doc.RootElement.GetProperty("messages");
                foreach (string text in texts)
                    if (!words.TryGetProperty(text, out var said) || said.GetString() is not { Length: > 0 } own || own == text || new[] { "{0}", "{1}", "{2}" }.Any(p => text.Contains(p) != own.Contains(p))) lacks.Add(file[8..^5] + ": " + text);
            }
            Check(files.Length >= 6 && lacks.Count == 0, $"{files.Length} languages have all {texts.Length} texts, each with its places for the names {string.Join("; ", lacks)}");
        }

        void One(string system)
        {
            string root = Path.Combine(temporary, "cards-" + system);
            foreach (string d in new[] { "tools", "runtime", "build", "mods", "config" }) Directory.CreateDirectory(Path.Combine(root, d));
            File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
            string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "stand-in");
            var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 1280, Height = 720 }; window.Show();
            var s = window.Surface; s.FrozenTime = 50; s.SystemName = system; s.HdrSupported = s.ArenaSupported = system == "Windows"; s.Community.AccountMode = s.Community.Enabled = true; s.Community.RankedAsked = s.Community.TopMasteryAsked = true;
            var pads = new PadMenuChecks.FakePads(); pads.List.Add(Pad); s.PadSourceFactory = () => pads; var asked = new List<string>(); s.ActionRequested += asked.Add;
            object? Get(string field) => typeof(ClassicSurface).GetField(field, Any)!.GetValue(s);
            void Set(string field, object? value) => typeof(ClassicSurface).GetField(field, Any)!.SetValue(s, value);
            void Step(double t = 1) { for (int i = 0; i < 2; i++) { s.FrozenTime += t; s.InvalidateVisual(); Dispatcher.UIThread.RunJobs(); using (window.CaptureRenderedFrame()) { } s.PollMenuPads(); Dispatcher.UIThread.RunJobs(); } }
            void Shot(string name) { if (shots == null) return; using var f = window.CaptureRenderedFrame(); f!.Save(Path.Combine(shots, $"cards-{system}-{name}.png")); }
            List<(string Id, Spot R)> Hits() => ((List<(string, Spot)>)Get("_hits")!).ToList();
            string At() { var choices = (string[])typeof(ClassicSurface).GetProperty("PlayChoices", Any)!.GetValue(s)!; return choices[Math.Clamp((int)Get("_sel")!, 0, choices.Length - 1)]; }
            string Open() => (string)Get("_playOpen")!;
            void Key(PhysicalKey key) { window.KeyPressQwerty(key, RawInputModifiers.None); window.KeyReleaseQwerty(key, RawInputModifiers.None); Step(); }
            void Button(string control) { s.FrozenTime += .4; pads.Held.Add(control); s.PollMenuPads(); pads.Held.Clear(); s.PollMenuPads(); Dispatcher.UIThread.RunJobs(); Step(); }
            void Click(Avalonia.Point p) { window.MouseMove(p); window.MouseDown(p, MouseButton.Left); window.MouseUp(p, MouseButton.Left); Step(); }
            void Home() { Set("_playWas", ""); s.Navigate("news"); Set("_playWas", ""); s.Navigate("play"); Step(); asked.Clear(); }
            string[] Files() => [.. Directory.GetFiles(root, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith("launcher.ini")).Select(f => Path.GetRelativePath(root, f) + " " + new FileInfo(f).Length).Order()];
            try
            {
                Home(); if (system != "Windows") Check(At() == "play:open:vanilla", $"{system}: Play opens on Vanilla, which can be played, not on a card that cannot");
                Shot("play"); var there = new List<string>();
                foreach (var (w, h) in new[] { (1280, 720), (1920, 1080), (700, 900) })
                {
                    (window.Width, window.Height) = (w, h); Step(); var cards = ((List<(string Id, (float X, float Y)[] At)>)Get("_playSpots")!).ToList();
                    there.Add($"{w}x{h} " + string.Join(" ", cards.Select(c => c.Id[10..] + string.Concat(c.At.Select(p => $"({p.X:0},{p.Y:0})")) + ((System.Drawing.Color)typeof(ClassicSurface).GetMethod("PanelColor", Any)!.Invoke(s, [c.Id[10..]])!).ToArgb().ToString("x"))));
                    if (w == 1280) Check(cards.Select(c => c.Id).SequenceEqual(["play:open:arena", "play:open:mods", "play:open:hdr", "play:open:vanilla"]), $"{system}: Ranked, Modded, HDR and Vanilla are there: " + string.Join(" ", cards.Select(c => c.Id)));
                }
                s.Navigate("profile"); Step(); there.Add("Profile: " + string.Join(" ", Hits().Select(h => h.Id).Where(i => i.StartsWith("comp:tab:")).Distinct()));
                seen[system] = string.Join(" | ", there); (window.Width, window.Height) = (1280, 720); Step();
                if (system == "Windows") return;

                s.Activate("comp:tab:replays"); Step(); Shot("replays"); string[] before = Files(); string mode = s.LaunchMode;
                foreach (var (card, name) in new[] { ("arena", "Ranked"), ("hdr", "HDR") })
                {
                    string says = $"{name} is not on {system} yet. It is coming in a later version.", panel = "play:open:" + card;
                    void Nothing(string how) => Check(asked.Count == 0 && !s.HasPrompt && !s.OperationRunning && s.CurrentView == "play" && s.LaunchMode == mode && Files().SequenceEqual(before), $"{system}: {name} {how} asks for nothing and changes no file{string.Concat(asked.Select(a => " " + a))}");
                    void Says(string how) { var said = (string)typeof(ClassicSurface).GetMethod("NotHereYet", Any)!.Invoke(s, [name])!; Check(Open() == card && said == says && Hits().All(h => h.Id == "play:back" || !h.Id.StartsWith("play:") && !h.Id.StartsWith("hdr:") && !h.Id.StartsWith("arena:")), $"{system}: {name}'s card opens {how}, says \"{said}\" and offers only the way back"); }

                    Home(); Key(card == "arena" ? PhysicalKey.ArrowUp : PhysicalKey.ArrowLeft); if (At() != panel) Key(PhysicalKey.ArrowLeft); Check(At() == panel, $"{system}: the arrows reach {name} ({At()})"); Shot(card + "-chosen");
                    Key(PhysicalKey.Enter); Says("with Enter"); Shot(card); Key(PhysicalKey.Enter); Key(PhysicalKey.Enter); Nothing("by keyboard"); Key(PhysicalKey.Escape); Check(Open() == "" && At() == panel, $"{system}: Esc goes back to the cards");

                    Home(); Set("_usedPad", Pad); Button(card == "arena" ? "dpup" : "dpleft"); if (At() != panel) Button("dpleft"); Button("south"); Says("with a controller"); foreach (string b in new[] { "south", "north", "west", "start" }) { Button(b); if (Get("_board") != null) Button("east"); }
                    Nothing("by controller"); if (Open() != "") Button("east"); Check(Open() == "", $"{system}: B goes back to the cards");

                    Home(); var r = Hits().Where(h => h.Id == panel).ElementAt(5).R; double z = window.RenderScaling; Click(new((r.X + r.Width / 2) / z, (r.Y + r.Height / 2) / z)); Says("with the mouse");
                    foreach (var (x, y) in new[] { (640, 360), (900, 250), (900, 450), (400, 300) }) Click(new(x, y)); Nothing("by mouse");
                    foreach (string id in new[] { "play:arena", "arena:install", "arena:play", "arena:look", "play:arena:settings", "hdr:install", "hdr:play", "hdr:skip", "hdr:room", "hdr:uninstall" }) s.Activate(id); Step(); Nothing("asked by any name");
                    s.Navigate("news"); s.Navigate("play"); s.Activate("nav:play"); Step(); Nothing("left and come back to");
                }
                if (shots != null) foreach (string code in new[] { "de", "es", "fr", "ja", "ko", "zh-CN" }) { UiLocale.Select(code); foreach (string card in new[] { "arena", "hdr" }) { s.Navigate("play"); s.OpenPlayMenu(card); Step(); Shot(card + "-" + code); } UiLocale.Select("en"); s.OpenPlayMenu(""); Step(); }
                var project = s.Project; s.SetProject(null); Set("_playWas", ""); s.SetProject(project); Step(); Check(At() == "play:open:vanilla", $"{system}: the next start is not on a card that cannot be played ({At()})");
                s.OpenPlayMenu("vanilla"); Step(); asked.Clear(); s.Activate("play:vanilla"); Check(asked.SequenceEqual(["play"]) && s.LaunchMode == "vanilla", $"{system}: Vanilla plays as before");
            }
            finally { window.Close(); }
        }
    }
}
