using System.Reflection;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Core.Arena;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// Profile's Replays tab and the page a recorded match is played on, with made-up matches (tests/core/ReplaySample.cs): by
// mouse, keys and controller, at every size.
static class ReplayPageChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    static void Check(bool ok, string message) { if (!ok) throw new Exception("FAIL " + message); Console.WriteLine("PASS " + message); }
    static readonly PadDevice Pad = new(5, "XInput Controller #1", "xbox360", "0300fa67380700002647000000017801");
    static readonly DateTime Day = new(2026, 3, 14);

    /// <summary>an SSBU Arena install with nothing in it but recorded matches</summary>
    internal static string Install(string folder, int matches = 18)
    {
        string replays = Path.Combine(folder, "build", "saves", "replays"); Directory.CreateDirectory(replays);
        string[] names = ["Harbor", "Nine Lives", "okaeri", "A very long player name", "Juniper", "Tycho", "mossy", "Quill", "Vex"], fighters = ["wolf", "pickel", "samus", "kirby", "peach", "roy", "yoshi", "link", "jack"], stages = ["battle_field", "end", "poke_stadium2", "animal_village", "kalos_pokemon_league", "yoshi_story"];
        ReplaySample.Side Me(int i) => new() { Name = "Player", Fighter = i % 4 == 3 ? "fox" : "gamewatch" };
        for (int i = 0; i < matches; i++)
        {
            var when = Day.AddDays(-new[] { 0, 0, 0, 0, 1, 1, 1, 2, 2, 9, 9, 9, 40, 40, 40, 40, 90, 400 }[i % 18]).AddHours(21).AddMinutes(-9 * i); string path = Path.Combine(replays, $"m{i:00}.ssbv");
            if (i == 5) ReplaySample.Write(path, Me(i), new() { Type = 1, Fighter = "link" }, when, seed: 50 + i, most: i == 0 ? 9000 : 300, kind: 0, winner: 0, stage: stages[i % 6]);
            else if (i == 6) ReplaySample.Write(path, new() { Name = "Left", Fighter = "fox" }, new() { Name = "Right", Fighter = "wolf" }, when, seed: 50 + i, most: 300, kind: 0, winner: 1, stage: stages[i % 6]);
            else ReplaySample.Write(path, i % 2 == 0 ? Me(i) : Other(i), i % 2 == 0 ? Other(i) : Me(i), when, seed: 4 + i, most: i == 0 ? 9000 : 300, me: i % 2, winner: i == 0 ? null : i % 3 == 0 ? 1 : 0, stage: stages[i % 6]);
        }
        File.WriteAllText(Path.Combine(replays, "notes.ssbv"), "not a replay");
        return folder;
        ReplaySample.Side Other(int i) => new() { Name = names[i % 9], Fighter = fighters[i % 9] };
    }
    internal static ArenaState State(string? install)
    {
        var s = new ArenaState(); typeof(ArenaState).GetProperty("InstallDir", Any)!.SetValue(s, install);
        typeof(ArenaState).GetProperty("Kind", Any)!.SetValue(s, install == null ? ArenaStateKind.NotInstalled : ArenaStateKind.Ready); return s;
    }

    public static void Run(string temporary, string? pictures)
    {
        string root = Path.Combine(temporary, "replay-checks"), install = Install(Path.Combine(root, "arena"));
        foreach (string d in new[] { "tools", "runtime", "build", "mods" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "stand-in");
        var window = new MainWindow([], root, enableBackgroundActions: false); window.Show();
        var s = window.Surface; s.FrozenTime = 50; s.ArenaSupported = true; s.Community.AccountMode = s.Community.Enabled = true; s.Community.RankedAsked = s.Community.TopMasteryAsked = true; s.Community.IconBytes = ProfileChecks.StandIn;
        var before = ClassicSurface.Today; ClassicSurface.Today = () => Day; var pads = new PadMenuChecks.FakePads(); pads.List.Add(Pad); s.PadSourceFactory = () => pads;
        object? Get(string field) => typeof(ClassicSurface).GetField(field, Any)!.GetValue(s);
        void Set(string field, object? value) => typeof(ClassicSurface).GetField(field, Any)!.SetValue(s, value);
        List<(string Id, System.Drawing.RectangleF R)> Hits() => ((List<(string, System.Drawing.RectangleF)>)Get("_hits")!).ToList();
        string At() => (string)Get("_profSel")!; double Pos() => (double)Get("_replayPos")!; bool Plays() => (bool)Get("_replayPlays")!;
        void Read() { for (int i = 0; i < 400 && !s.ReplayWork.IsCompleted; i++) { Thread.Sleep(10); Dispatcher.UIThread.RunJobs(); } Dispatcher.UIThread.RunJobs(); if (!s.ReplayWork.IsCompleted) throw new Exception("FAIL a replay is still being read after 4 s"); s.ReplayWork.GetAwaiter().GetResult(); }
        void Models() { for (int i = 0; i < 1000 && !s.ReplayModelWork.IsCompleted; i++) { Thread.Sleep(10); Dispatcher.UIThread.RunJobs(); } Dispatcher.UIThread.RunJobs(); if (!s.ReplayModelWork.IsCompleted) throw new Exception("FAIL the models are still being read after 10 s"); s.ReplayModelWork.GetAwaiter().GetResult(); }
        void Draw(double after) { s.FrozenTime += after; s.InvalidateVisual(); Dispatcher.UIThread.RunJobs(); using (window.CaptureRenderedFrame()) { } }
        void Frame(string? name) { Draw(5); s.FrozenTime += 1; s.InvalidateVisual(); using var f = window.CaptureRenderedFrame(); if (pictures != null && name != null) f!.Save(Path.Combine(pictures, name + ".png")); }
        void Press(Key key) { s.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, Source = s }); Draw(.02); }
        void Button(string control) { s.FrozenTime += .4; s.PollMenuPads(); pads.Held.Add(control); s.PollMenuPads(); pads.Held.Remove(control); s.PollMenuPads(); Dispatcher.UIThread.RunJobs(); Draw(.02); }
        void Click(string id) { var r = Hits().Last(h => h.Id == id).R; double z = window.RenderScaling; var p = new Avalonia.Point((r.X + r.Width / 2) / z, (r.Y + r.Height / 2) / z); window.MouseMove(p); Draw(.02); window.MouseDown(p, MouseButton.Left); window.MouseUp(p, MouseButton.Left); Draw(.02); }
        void Tab() { s.Navigate("profile"); Draw(1); s.Activate("comp:tab:replays"); Read(); Draw(1); }
        void Fits(string what, int w, int h)
        {
            var there = Hits().Where(x => x.Id.StartsWith("comp:") || x.Id.StartsWith("replay:") && x.Id is not ("replay:field" or "replay:bar" or "replay:stats:block")).ToList();
            var bad = there.Where(a => a.R.Left < 0 || a.R.Right > w + 1 || a.R.Bottom > h || there.Any(b => a.Id != b.Id && a.R.IntersectsWith(b.R))).Select(a => a.Id).ToList();
            Check(there.Count > 3 && bad.Count == 0, $"replays, {what}: everything to press is in the window and clear of the rest at {w}x{h} {string.Join(", ", bad)}");
        }

        // (as on Windows, on every system: where the game can play them there is one line more in the list)
        bool gameHere = ClassicSurface.ReplayGameHere; ClassicSurface.ReplayGameHere = true;
        try
        {
            // what the tab says when there is nothing to list
            (window.Width, window.Height) = (1280, 720);
            s.Navigate("profile"); s.Activate("comp:tab:replays"); Frame("replays-checking"); Check(Hits().Any(h => h.Id == "comp:tab:replays"), "replays: a tab of Profile");
            s.Arena.State = State(null); Tab(); Frame("replays-no-arena");
            string empty = Path.Combine(root, "empty"); Directory.CreateDirectory(Path.Combine(empty, "build", "config")); s.Arena.State = State(empty); Tab(); Frame("replays-none");
            File.WriteAllText(Path.Combine(empty, "build", "config", "launcher.ini"), "replay_matchmaking = off\nreplay_ldn = off\nreplay_local = off\n"); Tab(); Frame("replays-off"); Check(!(bool)Get("_replaysRecorded")!, "replays: recording that is switched off is said");
            s.ArenaSupported = false; s.Navigate("profile"); Draw(1); Check(!Hits().Any(h => h.Id == "comp:tab:replays"), "replays: no tab where SSBU Arena cannot be"); s.ArenaSupported = true;

            s.Arena.State = State(install);
            foreach (var (w, h) in new[] { (1440, 810), (1280, 720), (960, 540), (960, 1040), (800, 1000) })
            {
                (window.Width, window.Height) = (w, h); Set("_replayShow", "all"); Tab(); Frame($"replays-list-{w}x{h}"); Fits("the list", w, h);
                // keys: down through the whole list, the row always in view, and back up to the choices and the tabs
                Press(Key.Down); Check(At() == "comp:rshow:all", $"replays: Down from the tab goes to the choices at {w}x{h} ({At()})"); Press(Key.Down); Check(At() == "comp:rmode", $"replays: then to the line of replay mode at {w}x{h} ({At()})"); var seen = new List<string>();
                for (int i = 0; i < 18; i++) { Press(Key.Down); seen.Add(At()); if (!Hits().Any(x => x.Id == At())) throw new Exception($"FAIL replays: {At()} is selected and not in view at {w}x{h}"); }
                Check(seen.SequenceEqual(Enumerable.Range(0, 18).Select(i => "comp:replay:" + i)), $"replays: the arrows go through every match, always in view, at {w}x{h}"); Frame($"replays-end-{w}x{h}");
                Press(Key.Down); Check(At() == "comp:replay:17", "replays: Down stops at the last match");
                for (int i = 0; i < 17; i++) Press(Key.Up); Check(At() == "comp:replay:0" && (int)Get("_replayFirst")! == 0, "replays: and back up, with the first day's heading"); Press(Key.Up); Press(Key.Up); Press(Key.Up); Check(At() == "comp:tab:replays", "replays: up to the tab");

                // the page of a match
                Press(Key.Down); Press(Key.Down); Press(Key.Down); Press(Key.Enter); Read(); Models(); Draw(.5); Check(s.CurrentView == "replay" && Plays(), $"replays: Enter plays a match at {w}x{h}");
                Set("_replayPos", 700.0); Press(Key.Enter); Check(!Plays(), "replays: Enter pauses it"); Frame($"replay-{w}x{h}"); Fits("a match", w, h);
                Press(Key.S); Frame($"replay-stats-{w}x{h}"); Check(Hits().Any(x => x.Id == "replay:stats:block") && Hits().All(x => x.R.Bottom <= h + 1), $"replays: the numbers fit at {w}x{h}"); Press(Key.Escape); Check(s.CurrentView == "replay" && !Hits().Any(x => x.Id == "replay:stats:block"), "replays: Esc closes the numbers first");
                Press(Key.Escape); Read(); Draw(1); Check(s.CurrentView == "profile" && At() == "comp:replay:0", $"replays: Esc goes back to its row {s.CurrentView} {At()} {Get("_replayAt")} {Get("_boardTab")} {Get("_hover")}"); Check(Get("_replay") == null, "replays: nothing of the match is kept");
            }
            (window.Width, window.Height) = (1280, 720);

            // the models take the figures' place as soon as they are there, at every size
            string match = Path.Combine(install, "build", "saves", "replays", "m00.ssbv"); ModelSample.Make(Path.Combine(install, "build"), match); var said = new List<string>(); s.ReplayLog = said.Add;
            foreach (var (w, h) in new[] { (1440, 810), (1280, 720), (960, 540), (960, 1040), (800, 1000) })
            {
                (window.Width, window.Height) = (w, h); Tab(); s.Activate("comp:replay:0"); Read(); Models(); Set("_replayPos", 700.0); Set("_replayPlays", false); Frame($"replay-models-{w}x{h}");
                Check(!(bool)Get("_replayBoxes")!, "replays: with models the hitboxes are off at first");
                Check(Get("_replayScene") is ReplayScene { StageShown: true } on && on.Shown(0) && on.Shown(1), $"replays: both fighters and the stage have their models at {w}x{h} {string.Join(" ", said)}"); Fits("a match with models", w, h);
            }
            (window.Width, window.Height) = (1280, 720); Draw(1); var seenIn = (ReplayFile)Get("_replay")!; int thrown = seenIn.Frames.FindIndex(f => f.Objects.Length > 0); Set("_replayPos", (double)thrown); Frame("replay-models-item"); Check(((ReplayScene)Get("_replayScene")!).ObjectShown(seenIn.Frames[thrown].Objects[0].Id), "replays: an item with a model shows it");
            if (pictures != null) { var ko = ((ReplayStats)Get("_replayStats")!).Knockouts[0].At; Set("_replayPos", (double)ko + 8); Frame("replay-models-ko"); s.Activate("replay:boxes"); Set("_replayPos", 300.0); Frame("replay-models-plain"); s.Activate("replay:boxes"); }
            var left = Held(); s.Navigate("profile"); Read(); Draw(1); Draw(1); for (int i = 0; i < 5; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); Dispatcher.UIThread.RunJobs(); }
            Check(!left.Match.IsAlive && !left.Scene.IsAlive, $"replays: a match that was left gives its memory back {left.Match.IsAlive} {left.Scene.IsAlive}");
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)] (WeakReference Match, WeakReference Scene) Held() { Tab(); s.Activate("comp:replay:0"); Read(); Models(); Draw(1); return (new(((ReplayFile)Get("_replay")!).Frames), new(Get("_replayScene"))); }
            foreach (string f in Directory.GetFiles(Path.Combine(install, "build", "replay_assets", "red_m5"))) File.WriteAllBytes(f, []); s.Navigate("profile"); Read(); Check(Get("_replayScene") == null, "replays: nothing of the models is kept"); Tab(); s.Activate("comp:replay:0"); Read(); Models(); Set("_replayPos", 700.0); Set("_replayPlays", false); Frame("replay-models-one");
            Check(!((ReplayScene)Get("_replayScene")!).Shown(0) && ((ReplayScene)Get("_replayScene")!).Shown(1), "replays: a motion without an animation is the plain figure");
            File.WriteAllBytes(Path.Combine(install, "build", "replay_assets", "blue_c00_v5", "model.rvm"), [1, 2, 3]); File.WriteAllBytes(Path.Combine(install, "build", "replay_assets", "red_c00_v5", "model.rvm"), []); File.Delete(Path.Combine(install, "build", "replay_assets", "stage3_battlefield", "model.rvm")); Tab(); s.Activate("comp:replay:0"); Read(); Models(); Frame(null); Set("_replayAskedBoxes", null); s.Navigate("profile"); Read(); Tab(); s.Activate("comp:replay:0"); Read(); Models(); Draw(1); Check((bool)Get("_replayBoxes")!, "replays: without models the hitboxes are there at first"); Check(s.CurrentView == "replay" && Get("_replayScene") == null && said.Count > 0, "replays: damaged models are left out and written down, the match plays with figures"); Directory.Delete(Path.Combine(install, "build", "replay_assets"), true); Tab();

            // wins and losses
            Tab(); int all = ((List<ReplayFile>)Get("_replayList")!).Count; Check(all == 18, "replays: every match is listed, a file that is none is not");
            s.Activate("comp:rshow:won"); Draw(1); int won = ((List<ReplayFile>)Get("_replayList")!).Count; s.Activate("comp:rshow:lost"); Draw(1); int lost = ((List<ReplayFile>)Get("_replayList")!).Count; Frame("replays-lost");
            Check(won > 0 && lost > 0 && won + lost == all - 1, $"replays: wins and losses ({won}, {lost}), and one match of two others is neither"); s.Activate("comp:rshow:all"); Draw(1);

            // a match on time: nobody is out from the beginning, and the knockouts are counted
            string onTime = Path.Combine(root, "time.ssbv"); ReplaySample.Write(onTime, new() { Name = "Player" }, new() { Type = 1, Fighter = "link" }, Day, seed: 3, kind: 0, timed: true); typeof(ClassicSurface).GetMethod("ReplayOpen", Any)!.Invoke(s, [ReplayFile.Read(onTime)]); Read(); Set("_replayPlays", false); Draw(1);
            var told = (((float, int Stocks)[][])Get("_replayTold")!); var first = ((ReplayStats)Get("_replayStats")!).Knockouts[0]; Check(told[0][0].Stocks == -1 && told[first.Player][first.At].Stocks == 0 && told[first.Player][first.At - 1].Stocks == -1, "replays: on time a player is out only until they are back");
            Set("_replayPos", (double)first.At + 6); Frame("replay-on-time"); s.Navigate("profile"); Read(); Tab();

            // the time goes on as the clock does, at every speed
            while (At() != "comp:replay:0") { string was = At(); Press(Key.Down); if (At() == was) break; } Press(Key.Enter); Read(); Models(); Draw(.1); double from = Pos();
            for (int i = 0; i < 10; i++) Draw(.1); Check(Math.Abs(Pos() - from - 60) < 1.5, $"replays: a second of the match in a second ({Pos() - from:0.0} frames)");
            Press(Key.Up); from = Pos(); for (int i = 0; i < 10; i++) Draw(.1); Check(Math.Abs(Pos() - from - 120) < 2.5, "replays: Up plays it twice as fast"); Press(Key.Down); Press(Key.Down); from = Pos(); for (int i = 0; i < 10; i++) Draw(.1); Check(Math.Abs(Pos() - from - 30) < 1.5, "replays: Down plays it slower"); Press(Key.Up);
            Press(Key.Space); from = Math.Floor(Pos()); Press(Key.Right); Press(Key.Right); Check(!Plays() && Pos() == from + 2, "replays: paused, Right is one frame"); Press(Key.Left); Check(Pos() == from + 1, "replays: and Left one back");
            var kos = ((ReplayStats)Get("_replayStats")!).Knockouts; Check(kos.Count > 2, "replays: the made-up match has knockouts");
            Set("_replayPos", 0.0); Press(Key.PageDown); Check(Pos() == Math.Max(0, kos[0].At - 90), $"replays: Page Down goes to the next knockout ({Pos()}; {string.Join(" ", kos.Select(k => k.At))})"); Press(Key.PageDown); Check(Pos() == kos[1].At - 90, "replays: and the one after"); Press(Key.PageUp); Check(Pos() == Math.Max(0, kos[0].At - 90), "replays: Page Up to the one before");
            {
                // (what they are doing stands over their plate, only with the hitboxes)
                var every = ((ReplayFile)Get("_replay")!).Frames; int hits = every.FindIndex(f => f.Main[0] is { Hits.Length: > 0 }); object was = Get("_replayPos")!; Set("_replayPlays", false); Set("_replayPos", (double)hits); Frame("replay-move");
                byte[] with = Bytes(); s.Activate("replay:boxes"); Frame("replay-move-off"); byte[] without = Bytes(); s.Activate("replay:boxes"); Check(hits > 0 && !with.AsSpan().SequenceEqual(without), "replays: the move is named beside the hitboxes"); Set("_replayPos", was);
                byte[] Bytes() { using var f = window.CaptureRenderedFrame(); using var to = new MemoryStream(); f!.Save(to); return to.ToArray(); }
            }
            if (pictures != null) { Set("_replayPos", (double)kos[0].At + 12); Frame("replay-ko"); for (int f = 0, n = 0; f < 9000 && n < 3; f++) { var fr = ((ReplayFile)Get("_replay")!).Frames; if (f >= fr.Count) break; if (fr[f].Main.Any(b => b?.Hits.Length > 0) || fr[f].Objects.Length > 0 && f % 200 == 0) { Set("_replayPos", (double)f + 1); Frame("replay-hit" + n++); f += 130; } } }
            Set("_replayPos", 1e6); Draw(.1); Set("_replayPlays", true); Draw(.1); Draw(.1); Check(!Plays() && Pos() == ((ReplayFile)Get("_replay")!).Frames.Count - 1, "replays: it stops at the end"); Frame("replay-over"); Press(Key.Enter); Check(Plays() && Pos() < 10, "replays: and starts again from there");

            // (the longest words: every control still in its place)
            // (another window in front: a match that plays goes on, a paused one costs next to nothing)
            double Pace() => (double)typeof(ClassicSurface).GetMethod("Pace", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(s, null)!;
            object impl = typeof(Avalonia.Controls.TopLevel).GetProperty("PlatformImpl", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(window)!; void Front(bool on) => ((Action?)impl.GetType().GetInterfaces().Select(i => i.GetProperty(on ? "Activated" : "Deactivated")).First(q => q != null)!.GetValue(impl))?.Invoke();
            Front(false); Set("_wokenAt", -99.0); Set("_replayPlays", true); double plays = Pace(); Set("_replayPlays", false); double rests = Pace(); bool behind = !window.IsActive; Front(true);
            Check(behind && plays is > 0 and < .04 && rests >= .25, $"replays: a match goes on behind another window, and rests there while paused ({behind}, {plays:0.000}, {rests:0.00})");
            Set("_replayPlays", false); foreach (string language in new[] { "de", "ja" })
            {
                UiLocale.Select(language); foreach (var (w, h) in new[] { (1280, 720), (800, 1000) }) { (window.Width, window.Height) = (w, h); Frame($"replay-{language}-{w}x{h}"); Fits("a match in " + language, w, h); }
            }
            UiLocale.Select("en"); (window.Width, window.Height) = (1280, 720); Draw(1);

            // nobody touches anything while it plays: only the match is left, until somebody does
            bool Bars() => Hits().Any(x => x.Id == "replay:line"); bool Header() => Hits().Any(x => x.Id == "nav:play");
            Press(Key.Enter); Set("_replaySpeed", 0); Draw(1); Check(Plays() && Bars(), "replays: the controls stay a moment after a key"); Draw(2); Frame("replay-alone"); Check(Plays() && !Bars() && Header() && Hits().Any(x => x.Id == "replay:field"), "replays: then only the header stays with the match");
            window.MouseMove(new(500, 300)); Draw(.02); Check(Bars(), "replays: moving the mouse brings the controls back"); Draw(3); Check(!Bars(), "replays: and they go again"); Press(Key.H); Check(Bars(), "replays: a key does as well"); Press(Key.H); Draw(3);
            window.MouseDown(new(500, 300), MouseButton.Left); window.MouseUp(new(500, 300), MouseButton.Left); Draw(3); Check(!Plays() && Bars(), "replays: a click on the match pauses it, and then they stay"); Press(Key.Enter); Set("_replaySpeed", 2); Draw(.1);

            // the mouse
            Click("replay:play"); Check(!Plays(), "replays: the button pauses"); Set("_replayBoxes", false); Click("replay:boxes"); Check((bool)Get("_replayBoxes")!, "replays: hitboxes on"); Frame("replay-boxes"); Click("replay:boxes"); Check(!(bool)Get("_replayBoxes")!, "replays: and off"); Click("replay:faster"); Click("replay:faster"); Click("replay:faster"); Check((int)Get("_replaySpeed")! == 4, "replays: faster, up to its end"); Click("replay:speed"); Check((int)Get("_replaySpeed")! == 2, "replays: a click on the speed is back to normal"); Click("replay:slower"); Check((int)Get("_replaySpeed")! == 1, "replays: and slower"); Set("_replaySpeed", 2);
            Set("_replayPos", 700.0); Click("replay:on"); Check(Pos() == 701, "replays: paused, the button goes on one frame"); Frame("replay-tip"); Click("replay:back"); Click("replay:back"); Check(Pos() == 699, "replays: and back"); Click("replay:play"); from = Pos(); Click("replay:on"); Check(Pos() - from is > 119 and < 140, $"replays: while it plays, two seconds ({Pos() - from})"); Click("replay:play");
            { var r = Hits().Last(x => x.Id == "replay:on").R; double z = window.RenderScaling; var p = new Avalonia.Point((r.X + 9) / z, (r.Y + 9) / z); Set("_replayPos", 100.0); window.MouseMove(p); window.MouseDown(p, MouseButton.Left); for (int i = 0; i < 20; i++) Draw(.1); double after = Pos(); window.MouseUp(p, MouseButton.Left); Draw(.02); Check(after is > 108 and < 135 && Pos() == after, $"replays: held, it goes on frame by frame ({after}, {Pos()})"); }
            Press(Key.End); Check(Pos() == ((ReplayFile)Get("_replay")!).Frames.Count - 1, "replays: End"); Press(Key.Home); Check(Pos() == 0, "replays: Home"); Press(Key.Space); Set("_replayPos", 50.0); Press(Key.OemPeriod); Check(!Plays() && Pos() is >= 51 and < 54 && Pos() % 1 == 0, $"replays: a full stop pauses and goes on a frame ({Pos()})");
            { var l = Hits().Last(x => x.Id == "replay:line").R; var bar = (System.Drawing.RectangleF)Get("_replayLine")!; double z = window.RenderScaling; int all2 = ((ReplayFile)Get("_replay")!).Frames.Count - 1; var p = new Avalonia.Point((bar.X + bar.Width * kos[1].At / all2 + 2) / z, (l.Y + l.Height / 2) / z); window.MouseMove(p); Draw(.02); Frame("replay-tip-ko"); window.MouseDown(p, MouseButton.Left); window.MouseMove(new(p.X + 1, p.Y)); window.MouseUp(new(p.X + 1, p.Y), MouseButton.Left); Draw(.02); Check(Pos() == kos[1].At - 90, "replays: a click on a knockout shows how it came"); }
            Click("replay:line"); int frames = ((ReplayFile)Get("_replay")!).Frames.Count; Check(Math.Abs(Pos() - (frames - 1) / 2.0) < frames * .01, "replays: a click on the line goes there");
            var line = Hits().Last(x => x.Id == "replay:line").R; double zoom = window.RenderScaling; window.MouseDown(new((line.X + 5) / zoom, (line.Y + 8) / zoom), MouseButton.Left); window.MouseMove(new((line.Right + 40) / zoom, (line.Y - 90) / zoom)); Draw(.02); Check(Pos() == frames - 1, "replays: the line can be dragged, past its end too"); window.MouseUp(new((line.Right + 40) / zoom, (line.Y - 90) / zoom), MouseButton.Left);
            Click("nav:back"); Read(); Draw(1); Check(s.CurrentView == "profile", "replays: Back goes to the list");

            // a controller: its upper button deletes in the list (it asks first) and shows the hitboxes in a match
            Button("dpdown"); while (At() != "comp:replay:0") Button("dpup"); int lines = ((List<ReplayFile>)Get("_replayList")!).Count; for (int i = 1; i < lines; i++) Button("dpdown"); Check(At() == "comp:replay:" + (lines - 1), "replays, controller: Down to the last match"); Button("dpdown"); Check(At() == "comp:replay:0", "replays, controller: and pressed again round to the first"); Button("south"); Read(); Draw(.2); Check(s.CurrentView == "replay", "replays, controller: A opens a match"); Button("south"); Check(!Plays(), "replays, controller: A pauses"); Frame("replay-pad");
            Button("north"); Check((bool)Get("_replayBoxes")!, "replays, controller: the upper button shows the hitboxes"); Button("north"); Button("start"); Check((bool)Get("_replayNumbers")!, "replays, controller: Start shows the numbers"); Button("start"); double here = Pos(); Button("righttrigger"); Check(Pos() > here, "replays, controller: a trigger goes to the next knockout"); here = Pos(); Button("lefttrigger"); Check(Pos() < here, "replays, controller: and back");
            // the help bar names every control of the viewer, and in the narrowest windows the main ones
            string Signs() => string.Join(" | ", s.Hints().Select(h => string.Join("/", h.Signs.Select(ClassicSurface.SignName)) + " " + h.What));
            Check(Signs() == "A Play | B Back | Y Hitboxes | Menu Stats | D-pad Frame by frame | D-pad Speed | LT/RT Knockout", $"replays, controller: every button is named ({Signs()})");
            foreach (var (w, h) in new[] { (1280, 720), (700, 900), (640, 360) }) { (window.Width, window.Height) = (w, h); Frame(w == 1280 ? null : "replay-pad-" + w); var (shown, end, room) = s.HintsPainted; Check(end <= room + .5f && shown.Select(q => q.What).Intersect(["Play", "Hitboxes"]).Count() == 2 && (w != 1280 || shown.Length == 7), $"replays: the buttons fit at {w}x{h} ({shown.Length} of 7)"); }
            (window.Width, window.Height) = (1280, 720); Press(Key.H); Press(Key.H); Check(Signs() == "Space Play | Esc Back | H Hitboxes | G In the game | S Stats | Left arrow/Right arrow Frame by frame | Up arrow/Down arrow Speed | PgUp/PgDn Knockout", $"replays: every key is named ({Signs()})"); Frame("replay-keys");
            // in the game itself: from the match, and from its row
            var asked = new List<string>(); s.ActionRequested += asked.Add; string of = (string)Get("_replayFile")!;
            try
            {
                ClassicSurface.ReplayGameHere = false; Draw(.1); Check(!Hits().Any(x => x.Id == "replay:game"), "replays: no way into the game where it can't hide its start"); ClassicSurface.ReplayGameHere = true;
                foreach (var (w, h) in new[] { (1920, 1080), (1280, 720), (700, 900) }) { (window.Width, window.Height) = (w, h); Frame("replay-game-" + w); Check(Hits().Any(x => x.Id == "replay:game"), $"replays: a button for the game at {w}x{h}"); }
                (window.Width, window.Height) = (1280, 720); if (!Plays()) Press(Key.Enter); Click("replay:game"); Check(asked.SequenceEqual(["replay:game:" + of]) && !Plays(), $"replays: the button asks for the match in the game, and this one pauses ({string.Join(" ", asked)})");
                asked.Clear(); Press(Key.G); Check(asked.SequenceEqual(["replay:game:" + of]), "replays: G does as well"); Press(Key.H); Press(Key.H); Check(Signs().Contains("G In the game"), $"replays: G is named ({Signs()})");
                // replay mode: off until it is turned on, its line in the list says what runs, and both pages have the way out
                var gameAt = Hits().Last(x => x.Id == "replay:game").R; s.ReplayMode = ReplayModes.Ready; Draw(.1); Frame("replay-mode-viewer"); Check(Hits().Any(x => x.Id == "replay:leave"), "replay mode: a match has the way out"); Check(Hits().Last(x => x.Id == "replay:game").R == gameAt, "replay mode: turned on, the button for the game stays where it was"); asked.Clear(); Click("replay:leave"); Check(asked.SequenceEqual(["replay:mode:off"]), "replay mode: and it asks to leave"); s.ReplayMode = ReplayModes.Off; Draw(.1); Check(!Hits().Any(x => x.Id == "replay:leave"), "replay mode: off, a match says nothing of it");
                Button("east"); Read(); Draw(1); asked.Clear(); Button("dpup"); Check(At() == "comp:rmode", $"replay mode, controller: above the first match ({At()})"); Button("south"); Check(asked.SequenceEqual(["replay:mode:on"]), "replay mode, controller: A turns it on");
                foreach (var mode in new[] { ReplayModes.Off, ReplayModes.Starting, ReplayModes.Ready }) { s.ReplayMode = mode; foreach (var (w, h) in new[] { (1280, 720), (700, 900) }) { (window.Width, window.Height) = (w, h); Draw(.6); Frame($"replay-mode-{mode}-{w}"); } }
                (window.Width, window.Height) = (1280, 720); Draw(.6); asked.Clear(); Button("south"); Check(asked.SequenceEqual(["replay:mode:off"]), "replay mode, controller: and A again leaves"); s.ReplayMode = ReplayModes.Off; Button("dpup"); Check(At().StartsWith("comp:rshow:"), "replay mode, controller: Up to the choices"); Button("dpdown"); Button("dpdown"); Check(At() == "comp:replay:0", $"replay mode, controller: and down to the list ({At()})");
                asked.Clear(); Button("start"); Check(asked.SequenceEqual(["replay:game:" + ((List<ReplayFile>)Get("_replayList")!)[0].Path]) && Signs().Contains("Menu In the game"), $"replays, controller: Start on a row plays it in the game ({Signs()})"); Frame("replays-game-pad"); Button("south"); Read(); Draw(1);
            }
            finally { s.ActionRequested -= asked.Add; }
            Button("east"); Read(); Draw(1); Check(s.CurrentView == "profile" && At() == "comp:replay:0", "replays, controller: B goes back to the row"); Frame("replays-pad");
            Button("dpdown"); string gone = ((List<ReplayFile>)Get("_replayList")!)[1].Path; Button("north"); Check(s.HasPrompt && File.Exists(gone), "replays, controller: the upper button asks before it deletes"); Frame("replays-delete"); Button("east"); Check(!s.HasPrompt && File.Exists(gone) && At() == "comp:replay:1", "replays: B keeps it");
            Press(Key.Delete); Check(s.HasPrompt, "replays: Delete asks as well"); s.Activate("modal:yes"); Draw(1); Check(!File.Exists(gone) && ((List<ReplayFile>)Get("_replayList")!).Count == 17 && At() == "comp:replay:1", "replays: deleted, and the next one is selected");
            var row = Hits().Last(x => x.Id == "comp:replay:2").R; window.MouseMove(new((row.X + 200) / zoom, (row.Y + 10) / zoom)); Draw(.1); Check(Hits().Any(x => x.Id == "comp:rdel:2"), "replays: the pointer finds a button to delete"); Frame("replays-hover"); Click("comp:rdel:2"); Check(s.HasPrompt, "replays: which asks too"); s.Activate("modal:no"); Draw(1);

            // a match that comes in while the list is shown, and files that cannot be read
            string replays = Path.Combine(install, "build", "saves", "replays"); ReplaySample.Write(Path.Combine(replays, "new.ssbv"), new() { Name = "Player" }, new() { Name = "Late" }, Day.AddHours(23), most: 200); string held = ((List<ReplayFile>)Get("_replayList")!)[(int)Get("_replayAt")!].Path;
            s.ReplaysLook(); Read(); Draw(1); Check(((List<ReplayFile>)Get("_replayList")!).Count == 18, "replays: a new match is in the list");
            string cut = ((List<ReplayFile>)Get("_replayList")!)[0].Path; File.WriteAllBytes(cut, File.ReadAllBytes(cut)[..900]); s.Activate("comp:replay:0"); Read(); Frame("replay-damaged"); Check(s.CurrentView == "replay" && (string)Get("_replayTrouble")! != "", "replays: a damaged file is said, not a crash"); Press(Key.Enter); Press(Key.Left); Press(Key.Escape); Read(); Check(s.CurrentView == "profile", "replays: and Esc leads on");
            s.Activate("comp:replay:1"); s.Navigate("news"); Read(); Draw(1); Check(s.CurrentView == "news" && Get("_replay") == null, "replays: left while it is read, nothing of it stays");
            s.Navigate("profile"); Read(); Draw(1); s.Activate("comp:replay:1"); Read(); Draw(1); Button("leftshoulder"); Read(); Draw(1); Check(s.CurrentView != "replay", "replays, controller: the shoulder buttons go to another page as everywhere");
        }
        finally { ClassicSurface.ReplayGameHere = gameHere; ClassicSurface.Today = before; window.Close(); }
    }
}
