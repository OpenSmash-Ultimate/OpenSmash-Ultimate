using System.Reflection;
using System.Text.Json;
using Avalonia.Headless;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// Every page with a controller alone: whatever a mouse could press there is reached by the D-pad, and what is chosen is always
// on the page. A simulated pad and made-up mods, posts and players; alone: --pad-tour [a part of a page's name].
static class PadTourChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static readonly PadDevice Pad = new(5, "XInput Controller #1", "xbox360", "0300fa67380700002647000000017801");

    public static void Run(string temporary, string only = "")
    {
        string root = Path.Combine(temporary, "pad-tour");
        foreach (string d in new[] { "tools", "runtime", "build", "mods", "config", "skyline/plugins" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "stand-in");
        var window = new MainWindow([], root, enableBackgroundActions: false); window.Show();
        var s = window.Surface; s.FrozenTime = 50; s.HdrSupported = s.ArenaSupported = true; s.SaveDiskSupported = true;
        var pads = new PadMenuChecks.FakePads(); pads.List.Add(Pad); s.PadSourceFactory = () => pads;
        var wrong = new List<string>(); bool say = Environment.GetEnvironmentVariable("OPENSMASH_TEST_MOVES") == "1";   // (prints where every press leads)

        bool real = false;   // (a task whose work the window does as well)
        object? Get(string field) => typeof(ClassicSurface).GetField(field, Any)!.GetValue(s);
        object? Of(string property) => typeof(ClassicSurface).GetProperty(property, Any)!.GetValue(s);
        void Set(string field, object? value) => typeof(ClassicSurface).GetField(field, Any)!.SetValue(s, value);
        object? Call(string method, params object?[] with) => typeof(ClassicSurface).GetMethod(method, Any)!.Invoke(s, with);
        List<(string Id, System.Drawing.RectangleF R)> Hits() => ((List<(string, System.Drawing.RectangleF)>)Get("_hits")!).ToList();
        void Step(double t = .4) { s.FrozenTime += t; s.InvalidateVisual(); Dispatcher.UIThread.RunJobs(); using (window.CaptureRenderedFrame()) { } s.PollMenuPads(); Dispatcher.UIThread.RunJobs(); }
        void Press(string control)
        {
            s.FrozenTime += .4; pads.Held.Add(control); s.PollMenuPads(); pads.Held.Remove(control); s.PollMenuPads();
            Dispatcher.UIThread.RunJobs(); s.InvalidateVisual(); using (window.CaptureRenderedFrame()) { }
            Dispatcher.UIThread.RunJobs();
        }

        // what the next confirm would press
        string Focus()
        {
            string hover = (string)Get("_hover")!; int sel = (int)Get("_sel")!;
            if (s.HasPrompt) return hover;
            if (s.IsInstaller) return (string)Get("_setupSel")!;
            switch (s.CurrentView)
            {
                case "play" or "mods_home": var choices = (string[])Of("MenuChoices")!; return choices.Length == 0 ? "" : choices[Math.Clamp(sel, 0, choices.Length - 1)];
                case "news": return (bool)Get("_newsOpen")! ? (bool)Get("_newsOk")! ? "news:ok" : "news:open" : "news:" + Get("_newsSel");
                case "profile": return (bool)Get("_fighterPickOpen")! ? "comp:pick:" + (((System.Collections.IList)Call("FighterEntries")!)[(int)Get("_fighterSel")!] ?? "") : (string)Get("_profSel")!;
                case "presets": return (string)Get("_presetFocus")! is { Length: > 0 } f ? f : (string)Get("_presetFramed")!;
                case "mods_downloads": return (string)Get("_dlFocus")!;
                case "progress": return (string)Get("_progFocus")!;
                case "setup_modding": var ids = (string[])Of("PluginActionIds")!; return ids[Math.Clamp(sel, 0, ids.Length - 1)];
                case "mods":
                    if ((string)Get("_modBar")! is { Length: > 0 } bar) return bar;
                    var actions = (string[])typeof(ClassicSurface).GetField("ModActionIds", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                    if (sel < actions.Length) return actions[sel];
                    return (string)Get("_modPart")! switch { "remove" => "modremove:", "folder" => "modfolder:", "pick" => "modpick:dd:", "open" => "modopen:", _ => "modtoggle:" } + (sel - actions.Length);
                case "settings":
                    if (s.InColumn) return "tab:" + Get("_settingsTab");
                    if (s.OnPadPage) return s.RemapFocus;
                    if (((System.Collections.ICollection)Call("FocusItems")!).Count > 0) return hover;
                    var rows = (Array)Call("GetVisibleSettings")!; return sel < rows.Length ? "set:" + Array.IndexOf((Array)Get("_settings")!, rows.GetValue(sel)) : "";
                default: return hover;
            }
        }
        // (the header is walked with the shoulders, the bars and the window's own buttons are the mouse's; a switch is its row)
        bool Mine(string id) => !(id is "min" or "max" or "close" or "brand" or "log" or "prog:log" or "job:strip" or "modscroll" or "setscroll" or "play:back" or "modfind" or "modfind:clear" or "setup:tab:0" or "setup:tab:1" or "news:before" or "news:after" || id.StartsWith("nav:") || id.StartsWith("win:") || id.EndsWith(":block") || id.StartsWith("comp:bar:") || id == "comp:fighter:panel");
        string Row(string id)
        {
            var words = id.Split(':');
            if (words[0] == "set" && words.Length > 2 && !s.HasPrompt) return "set:" + words[1];
            if (words[0] == "vol") return "set:" + Array.FindIndex(((Array)Get("_settings")!).Cast<object>().ToArray(), r => (string)r.GetType().GetField("Key")!.GetValue(r)! == words[1]);
            if (words[0] is "modrow") return "modtoggle:" + (int.Parse(words[1]) - 2);
            return id;
        }

        void Tour(string name, Action open, bool column = false, int steps = 350, int sizes = 3)
        {
            if (!name.Contains(only, StringComparison.OrdinalIgnoreCase)) return;
            foreach (var (w, h) in new[] { (1280, 720), (960, 540), (700, 900) }.Take(sizes))
            {
                (window.Width, window.Height) = (w, h); string at = $"{name} at {w}x{h}";
                Set("_used", Enum.ToObject(typeof(ClassicSurface).GetNestedType("UsedLast", Any)!, 2)); Set("_usedPad", Pad); Set("_keys", true);
                foreach (string prompt in new[] { "_sharePrompt", "_checkModsPrompt", "_pluginPrompt", "_newModsPrompt", "_rebuildPrompt", "_shaderPrompt", "_updatePrompt" }) Set(prompt, false);
                s.Navigate("play"); Step(2); open(); Step(2); Step(2); Step(2);
                string page = s.CurrentView + Get("_playOpen") + Get("_newsOpen") + s.HasPrompt; int tab = (int)Get("_settingsTab")!;
                var want = new HashSet<string>(); var seen = new HashSet<string>(); var lost = new HashSet<string>(); var left = new HashSet<string>();
                string first = Focus(); if (first == "") lost.Add("(nothing chosen at first)");
                var random = new Random(3); var ways = new[] { "dpdown", "dpright", "dpup", "dpleft" }; var leads = new Dictionary<(string, string), string>();
                for (int i = 0; i < steps; i++)
                {
                    string on = Focus(); seen.Add(on); var hits = Hits(); foreach (var hit in hits.Skip(hits.FindLastIndex(hit => hit.Id.EndsWith(":block") || hit.Id == "comp:fighter:panel") + 1)) if (Mine(hit.Id)) want.Add(Row(hit.Id));
                    if (on != "" && !hits.Any(hit => Row(hit.Id) == on)) { Step(); Step(); if (!Hits().Any(hit => Row(hit.Id) == on)) lost.Add(on); }   // (a page scrolls to what was chosen with its next picture)
                    // the shortest known way to a press that was not tried yet
                    string? way = null; var from = new Queue<(string At, string First)>(ways.Select(d => (on, d))); var been = new HashSet<string> { on };
                    while (way == null && from.TryDequeue(out var q))
                        foreach (string d in q.At == on ? [q.First] : ways)
                            if (!leads.TryGetValue((q.At, d), out var to)) { way = q.At == on ? d : q.First; break; }
                            else if (been.Add(to)) from.Enqueue((to, q.At == on ? d : q.First));
                    if (want.IsSubsetOf(seen) && way == null) break;
                    way ??= ways[random.Next(4)];   // (where an arrow leads can depend on where one came from)
                    Press(way);
                    if (!column && s.CurrentView == "settings" && s.InColumn) Press("dpright");
                    if (s.CurrentView + Get("_playOpen") + Get("_newsOpen") + s.HasPrompt != page || !column && (int)Get("_settingsTab")! != tab) { left.Add($"{way} on {on}"); open(); Step(2); }
                    leads[(on, way)] = Focus(); if (say) Console.WriteLine($"    {on} {way} -> {Focus()}");
                }
                want.ExceptWith(seen); if (column) want.RemoveWhere(id => !id.StartsWith("tab:")); else want.RemoveWhere(id => id.StartsWith("tab:") || s.CurrentView == "profile" && (id.StartsWith("comp:") || id.StartsWith("community:")) && !Hits().Any(h => h.Id == id));
                string hints = string.Join(" | ", s.Hints().Select(q => string.Join("/", q.Signs.Select(ClassicSurface.SignName)) + " " + q.What));
                if (want.Count > 0) wrong.Add($"{at}: not reached: {string.Join(", ", want)}");
                if (left.Count > 0) wrong.Add($"{at}: leaves the page: {string.Join(", ", left)}");
                if (lost.Count > 0) wrong.Add($"{at}: chosen but not on the page: {string.Join(", ", lost)}");
                Console.WriteLine($"  {at}: {seen.Count} places from {first}; {hints}");
                if (name.StartsWith("question")) { bool back = s.Hints().Any(q => q.Signs[0].Control == "east"); Press("east"); Step(); if (s.HasPrompt == back) wrong.Add($"{at}: back does not do what the hint says"); }
                if (s.HasPrompt) { if (Get("_modalShown") != null) s.Activate("modal:no"); Set("_board", null); Set("_presetAsk", ""); }
            }
        }

        foreach (string menu in new[] { "", "vanilla", "mods", "hdr", "arena", "vanilla/room", "vanilla/room/code" }) Tour("play " + menu, () => s.OpenPlayMenu(menu));

        var mods = Enumerable.Range(0, 24).Select(i => new { name = "Mod " + i, title = "Mod " + i, enabled = i % 3 != 0, category = "Stages", author = "Ann", group = i is 3 or 4 or 5 ? "pack" : "", group_title = "A pack", part = "Part " + i, gamebanana = i.ToString() }).ToArray();
        string list = JsonSerializer.Serialize(new { mods }), few = JsonSerializer.Serialize(new { mods = mods.Take(2) });
        Tour("mods menu", () => { s.SetMods(list); s.Navigate("mods_home"); });
        Tour("downloads", () => { s.ModQueue.Clear(); s.ModsDone.Clear(); for (int i = 0; i < 9; i++) { s.ModBegins(new("", "", "Mod " + i)); s.ModEnds(i % 3 == 0 ? "Stopped" : "Installed", i % 3 != 0); } s.ModBegins(new("", "", "Mod 9")); for (int i = 10; i < 14; i++) s.ModQueue.Add(new("", "", "Mod " + i)); s.Navigate("mods_downloads"); }); s.ModEnds("Stopped", false); s.ModQueue.Clear(); s.ModsDone.Clear();
        Tour("progress", () => { s.ModQueue.Clear(); s.ModsDone.Clear(); int j1 = s.ProgressJobs.Begin("build", "Build", Path.Combine(root, "b.log"), canCancel: true, step: "Compiling", fraction: .5f); s.ProgressJobs.Line(j1, "step 1"); s.ProgressJobs.Enqueue("mods", "Wait Mod", "Waiting"); int j2 = s.ProgressJobs.Begin("shaders", "Shaders", step: "Done"); s.ProgressJobs.Finish(j2, ProgressStatus.Done); s.Navigate("progress"); }); s.ModQueue.Clear(); s.ModsDone.Clear(); foreach (var a in s.ProgressJobs.Snapshots().Active) s.ProgressJobs.Finish(a.Id, ProgressStatus.Stopped, recordUnseen: false); foreach (var q in s.ProgressJobs.Snapshots().Queued) s.ProgressJobs.RemoveQueued(q.Id);
        Tour("mods none", () => { s.SetMods("{\"mods\":[]}"); s.Navigate("mods"); });
        Tour("mods few", () => { s.SetMods(few); s.Navigate("mods"); });
        Tour("mods many", () => { s.SetMods(list); s.Navigate("mods"); });
        Tour("mods share", () => { s.Navigate("mods"); s.ShowSharePrompt(); });
        Tour("plugins", () => s.Navigate("setup_modding"));
        Tour("plugins log", () => { Set("_setupLog", "one\ntwo\n"); s.Navigate("setup_modding"); });
        Tour("presets none", () => s.Navigate("presets"));
        Tour("presets new", () => { s.Navigate("presets"); s.Activate("ps:new"); });
        Tour("presets three", () => { s.SetMods(list); s.Navigate("presets"); for (int i = ((LaunchPresets)Get("_presets")!).Presets.Count; i < 3; i++) { s.Activate("ps:new"); Step(); ((Avalonia.Controls.TextBox)Get("_presetName")!).Text = "Preset " + i; s.Activate("ps:ask:save"); Step(); foreach (int n in i == 0 ? new int[0] : Enumerable.Range(0, 24)) ((LaunchPresets)Get("_presets")!).Presets[^1].Mods.Add("Mod " + n); } });
        Tour("presets add mods", () => { s.SetMods(list); s.Navigate("presets"); s.Activate("ps:sel:" + ((LaunchPresets)Get("_presets")!).Presets[0].Id); s.Activate("ps:add"); });

        s.SetNews(Enumerable.Range(0, 11).Select(i => new Notice { Id = "n" + i, Title = "Post " + i, Text = string.Concat(Enumerable.Repeat("Some words of this post. ", i == 0 ? 260 : 8)), Button = i < 2 ? "Open" : "", Url = i < 2 ? "https://github.com/" : "" }).ToList());
        Tour("news", () => s.Navigate("news"));
        Tour("news post", () => { s.Navigate("news"); s.Activate("news:0"); });

        var c = s.Community; c.Enabled = c.AccountMode = c.AccountPage = true; c.RankedAsked = c.TopMasteryAsked = c.MasteryAsked = true;
        c.TopMastery = Enumerable.Range(0, 10).Select(i => new MasteryRow { Id = "p" + i, Name = "Player " + i, Points = 9000 - i * 500, Veteran = 1000, Pos = i + 1, MainFighter = "fox" }).ToList();
        Tour("profile out", () => { c.Me = null; s.Navigate("profile"); });
        Tour("profile in", () => { c.Me = new Profile { Username = "Player", Tag = "0007" }; c.Mastery = Mastery.ParseServiceMe("[{\"fighter\":\"gamewatch\",\"points\":8300,\"veteran\":1000,\"total\":12400,\"games\":131,\"wins\":80},{\"fighter\":\"kirby\",\"points\":2100,\"veteran\":0,\"total\":2100,\"games\":37,\"wins\":15}]"); s.Navigate("profile"); });
        Tour("profile fighters", () => { s.Navigate("profile"); s.Activate("comp:tab:mastery"); Step(); if (!(bool)Get("_fighterPickOpen")!) s.Activate("comp:fighter"); });

        var tabs = ((Array)Get("_settingsTabs")!).Cast<object>().Select(t => (string)t.GetType().GetField("Name")!.GetValue(t)!).ToArray();
        Tour("settings column", () => s.Navigate("settings"), column: true);
        foreach (string tab in tabs)
            foreach (string online in tab == "Online" ? new[] { "auto", "private", "host", "yuzu", "off" } : [""])
                Tour($"settings {tab} {online}", () =>
                {
                    s.Navigate("settings"); if (online != "") s.ChangeSetting("lobby", online);
                    s.SetUpdateResult("available", "", "", "", 2); s.SetStorageResult("dump: x"); s.Activate("tab:" + Array.IndexOf(tabs, tab)); Step(); if (s.InColumn) Press("dpright");
                });
        Tour("rooms", () => s.Navigate("rooms"));

        Tour("question", () => s.Confirm("Question", "Words", () => { }));
        Tour("question of four", () => typeof(ClassicSurface).GetMethod("ChooseModImport")!.Invoke(s, []));
        foreach (string box in new[] { "_checkModsPrompt", "_pluginPrompt", "_newModsPrompt", "_rebuildPrompt", "_shaderPrompt", "_updatePrompt" }) Tour("question " + box, () => { Set(box, true); s.InvalidateVisual(); });
        foreach (string box in new[] { "_checkModsPrompt", "_pluginPrompt", "_newModsPrompt", "_rebuildPrompt", "_shaderPrompt", "_updatePrompt" }) Set(box, false);   // (one that has no way back stood before the tasks)
        Tour("keyboard", () => { s.Navigate("mods"); Call("OpenBoard", "Name", "abc", 32, false, (Action<string>)(_ => { }), false); });
        Tour("setup", () => s.Navigate("setup"));

        // ---- whole tasks, each from Play to its end, with nothing but the pad ----
        var asked = new List<string>(); Task doing = Task.CompletedTask;
        s.ActionRequested += id => { asked.Add(id); if (id is not ("close" or "newslink" or "act:open") && real) doing = Task.WhenAll(doing, (Task)typeof(MainWindow).GetMethod("Action", Any)!.Invoke(window, [id])!); };   // (Mods asks twice on the way to the list)
        string Shown() => Get("_modalShown") is { } box ? box.GetType().GetField("Title")!.GetValue(box) + ": " + box.GetType().GetField("Body")!.GetValue(box) : s.CurrentView;
        void Settle(Func<bool> done, string what)
        {
            var end = DateTime.UtcNow.AddSeconds(20);
            while (!done()) { Dispatcher.UIThread.RunJobs(); if (DateTime.UtcNow > end) throw new TimeoutException($"by controller: {what} ({Shown()})"); Thread.Sleep(5); }
            Step(); Step();
        }
        string On() => Get("_folders") != null ? (string)Get("_folders")!.GetType().GetField("Chosen")!.GetValue(Get("_folders"))! : Get("_openDropdownKey") != null && !s.HasPrompt ? "drop:" + Get("_dropdownHoverIndex") : Focus();
        // to that button by the shortest way that is known, trying the way it lies in first
        void Go(string to)
        {
            var leads = new Dictionary<(string, string), string>(); var ways = new[] { "dpdown", "dpright", "dpup", "dpleft" }; string first = On();
            for (int i = 0; i < 120; i++)
            {
                string on = On(); if (on == to) return;
                var hits = Hits(); var me = hits.LastOrDefault(h => Row(h.Id) == on).R; var there = hits.LastOrDefault(h => Row(h.Id) == to).R;
                float dx = there.X + there.Width / 2 - me.X - me.Width / 2, dy = there.Y + there.Height / 2 - me.Y - me.Height / 2;
                string[] order = there.Width == 0 ? ways : [.. ways.OrderByDescending(d => d switch { "dpright" => dx, "dpleft" => -dx, "dpdown" => dy, _ => -dy })];
                if (on.StartsWith("set:") && to.StartsWith("set:")) order = [.. order.Where(d => d is "dpdown" or "dpup")];   // (Left goes to the categories from every row)
                string? way = null; var from = new Queue<(string At, string First)>(order.Select(d => (on, d))); var been = new HashSet<string> { on };
                while (way == null && from.TryDequeue(out var q))
                    foreach (string d in q.At == on ? [q.First] : order)
                        if (!leads.TryGetValue((q.At, d), out var next)) { way = q.At == on ? d : q.First; break; }
                        else if (been.Add(next)) from.Enqueue((next, q.At == on ? d : q.First));
                if (way == null) break;
                Press(way); leads[(on, way)] = On();
            }
            throw new Exception($"by controller: {to} is not reached from {first}, it ends on {On()} ({Shown()})");
        }
        void Snap(string name) { if (Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT") is { } to) { Step(); using var frame = window.CaptureRenderedFrame(); frame!.Save(Path.Combine(Path.GetDirectoryName(to)!, "pad-" + name + ".png")); } }
        void Do(string id) { Go(id); Press("south"); Step(); }
        void Type(string text)
        {
            if (Get("_board") == null) throw new Exception("by controller: no keyboard for " + text);
            foreach (char c in text) if (c == ' ') Press("north"); else Do("key:" + char.ToLowerInvariant(c));
        }
        void Page(string view) { if (view == "mods") { Page("mods_home"); Do("hub:mods"); Say(s.CurrentView == view, "and its first button to the list"); return; } for (int i = 0; i < 12 && s.CurrentView != view; i++) { Press(i < 6 ? "rightshoulder" : "leftshoulder"); Step(); } Say(s.CurrentView == view, "the shoulders lead to " + view); }
        void Say(bool ok, string what) { if (!ok) throw new Exception("FAIL by controller: " + what); Console.WriteLine("PASS by controller: " + what); }
        string HintText() => string.Join(" | ", s.Hints().Select(q => string.Join("/", q.Signs.Select(ClassicSurface.SignName)) + " " + q.What));
        void Tasks(string name, Action run)
        {
            if (!("tasks " + name).Contains(only, StringComparison.OrdinalIgnoreCase)) return;
            (window.Width, window.Height) = (1280, 720); Set("_used", Enum.ToObject(typeof(ClassicSurface).GetNestedType("UsedLast", Any)!, 2)); Set("_usedPad", Pad); Set("_keys", true);
            asked.Clear(); s.Navigate("play"); Step(2); Step(2); run();
        }

        Tasks("quit", () =>
        {
            Say(HintText().Contains("Menu Quit"), "Play says what Start does"); Press("start"); Step();
            Say(s.HasPrompt && Focus() == "modal:yes" && asked.Count == 0, "Start asks first, and begins on Close");
            Press("east"); Step(); Say(!s.HasPrompt && s.CurrentView == "play", "back closes the question");
            Snap("play"); Press("start"); Step(); Snap("quit"); Do("modal:yes"); Say(asked.Contains("close"), "Close closes the launcher");
        });
        Tasks("room", () =>
        {
            Do("play:open:vanilla"); Do("play:vanilla:room"); Do("play:room:join"); Step(); Step();
            Type("3Z00003F43"); Say(On() == "key:done", "a whole room code goes on to Done"); Press("south"); Step(); Do("play:room:go");
            Say(asked.LastOrDefault() == "room:join" && (string)Get("_roomTyped")! == "3Z00003F43", "a room is joined with its code");
            for (int i = 0; i < 6 && (string)Get("_playOpen")! != ""; i++) { Press("east"); Step(); } Say((string)Get("_playOpen")! == "" && s.CurrentView == "play", "back leads out to Play again");
        });
        Tasks("find a mod", () =>
        {
            s.SetMods(list); Page("mods"); Press("west"); Step(); Type("mod 12"); Press("start"); Step();
            Say((string)Get("_modFind")! == "mod 12" && ((System.Collections.ICollection)Get("_modLines")!).Count == 1, "a mod is found by its name");
            Do("modtoggle:0"); Say(asked.LastOrDefault() == "mods:set", "the found mod is switched");
            Say(HintText().Contains("Clear"), "back says that it clears the search"); Press("east"); Step(); Say((string)Get("_modFind")! == "" && s.CurrentView == "mods", "back clears the search first");
        });
        Tasks("presets", () =>
        {
            s.SetMods(list); Page("mods_home"); Do("act:presets"); Say(s.CurrentView == "presets", "Mods leads to the presets"); LaunchPresets All() => (LaunchPresets)Get("_presets")!; int had = All().Presets.Count;
            Do("ps:new"); Do("ps:ask:name"); Snap("preset-name"); Type("ab"); Press("start"); Step(); Do("ps:ask:save");
            Say(Focus() == "ps:add", "a new preset opens on Add mods (" + Focus() + ")"); Press("south"); Step(); Say(HintText().Contains("Select"), "its mods can be ticked"); Press("south"); Press("dpdown"); Press("south"); Snap("preset-add"); Say(HintText().Contains("Add"), "Start adds them"); Press("start"); Step();
            Say(All().Presets[^1].Mods.Count == 2 && Focus() == "ps:add", "two are added (" + string.Join(", ", All().Presets[^1].Mods) + ")"); Press("dpdown"); Say(HintText().Contains("Take out"), "the upper button takes a mod out"); Press("north"); Step(); Say(All().Presets[^1].Mods.Count == 1 && !s.HasPrompt, "at once"); Press("dpleft"); Press("north"); Step(); Say(s.HasPrompt && Focus() == "modal:no", "the upper button asks before it deletes a preset"); Press("east"); Step();
            Snap("presets"); Say(All().Presets.Count == had + 1 && All().Presets.Any(p => p.Name.Equals("ab", StringComparison.OrdinalIgnoreCase)), "a preset is made and named: " + string.Join(", ", All().Presets.Select(p => p.Name)));
        });
        Tasks("fighter", () =>
        {
            s.Community.Me = new Profile { Username = "Player", Tag = "0007" }; Page("profile"); Do("comp:tab:mastery"); Do("comp:fighter"); Snap("fighters");
            Press("west"); Step(); Type("kir"); Press("start"); Step(); Say(((System.Collections.IList)Call("FighterEntries")!).Cast<object?>().Any(f => f as string == "kirby") && ((System.Collections.IList)Call("FighterEntries")!).Count <= 3, "a fighter is found by name");
            for (int i = 0; i < 4 && Focus() != "comp:pick:kirby"; i++) Press("dpdown"); Press("south"); Step(); Say(!(bool)Get("_fighterPickOpen")! && asked.LastOrDefault() == "community:fighter", "the fighter's board is chosen");
        });

        Tasks("jumps", () =>
        {   // (the same buttons on every page: the shoulders from page to page, the triggers inside one)
            Say(!HintText().Contains("LT"), "Play has nothing to jump through"); s.SetMods(list); Page("mods"); Go("modtoggle:0");
            var stops = new List<string>(); for (int i = 0; i < 8 && Focus() != "modtoggle:24"; i++) { Press("righttrigger"); Step(); stops.Add(Focus()); if (!Hits().Any(h => Row(h.Id) == Focus())) throw new Exception("jumped out of sight: " + Focus()); }
            Say(Focus().StartsWith("modtoggle:2") && stops.Count <= 4, "the end of 24 mods in " + stops.Count + " presses: " + string.Join(", ", stops));
            Snap("mods"); string last = Focus(); Press("rightshoulder"); Step(); Press("leftshoulder"); Step(); Step(); Say(s.CurrentView == "mods_home" && Focus() == "hub:mods" && !HintText().Contains("LT"), "the shoulders lead back to the Mods menu, which has nothing to jump through"); Press("south"); Step(); Step(); Say(s.CurrentView == "mods" && Focus() == last && Hits().Any(h => Row(h.Id) == last), "back on Your mods the same mod is chosen, and in sight");
            for (int i = 0; i < 8 && Focus() != "act:add"; i++) { Press("lefttrigger"); Step(); } Say(Focus().StartsWith("act:"), "and up again to the tiles: " + Focus());
            pads.R = (0, 30000); Step(); Say(Focus().StartsWith("modtoggle:"), "the right stick jumps as the triggers do"); pads.R = (0, 0); Step();
            Page("news"); Go("news:0"); Press("righttrigger"); Step(); Say(int.Parse(Focus()[5..]) >= 6, "News: as many posts as the page shows: " + Focus());
            Go("news:1"); Press("south"); Step(); Press("righttrigger"); Step(); Press("east"); Step(); Step(); Say(Focus() == "news:2", "an open post: on to the next one");
            Page("profile"); string board = (string)Get("_profTab")!; Press("righttrigger"); Step(); if ((string)Get("_profTab")! == board) { Press("lefttrigger"); Step(); } Say((string)Get("_profTab")! != board, "Profile: from board to board");
            Page("settings"); int from = (int)Get("_settingsTab")!; Press("righttrigger"); Step(); Say((int)Get("_settingsTab")! != from && s.InColumn, "Settings: from category to category in the column");
            Press("dpright"); Step(); Snap("settings"); from = (int)Get("_settingsTab")!; var been = new HashSet<int>(); for (int i = 0; i < 2 * tabs.Length; i++) { Press("righttrigger"); Step(); been.Add((int)Get("_settingsTab")!); }
            Say(been.Count == ((int[])Call("SideTabs")!).SkipWhile(t => t != from).Count() - 1, "and among the options, to the last one, past Controls: " + string.Join(" ", been));
            s.Activate("tab:0"); Step(); if (s.InColumn) Press("dpright"); Press("rightshoulder"); Step(); Say(s.CurrentView == "profile", "the shoulders leave Settings from its options too");
            Press("rightshoulder"); Step(); Say(s.CurrentView == "profile", "and stop at the last page");
            Page("play"); foreach (string panel in new[] { "play:open:vanilla", "play:open:mods" }) { Go(panel); Press("rightshoulder"); Step(); Press("leftshoulder"); Step(); Step(); Say(Focus() == panel, "Play comes back on " + panel); }
        });
        Tasks("back", () =>
        {   // (where back leads, and that what was chosen before is chosen again)
            foreach (string menu in new[] { "arena", "mods", "hdr", "vanilla" })
            {
                Do("play:open:" + menu); Step(); string open = (string)Get("_playOpen")!; if (open == "") { while (s.HasPrompt) { Press("east"); Step(); } Say(true, menu + " opens no menu now"); continue; }
                Press("east"); Step(); Step(); Say((string)Get("_playOpen")! == "" && Focus() == "play:open:" + menu, $"back from {menu} is on its panel again");
            }
            s.SetMods(few); Page("mods_home");
            foreach (string id in new[] { "hub:mods", "act:browse", "act:setup", "act:presets", "act:share", "act:downloads" }) { Do(id); Step(); if (id == "act:share") s.ShowSharePrompt(); if (id == "act:setup") s.Navigate("setup_modding"); if (id == "act:browse") s.Navigate("mods_browser"); Step(); Press("east"); Step(); Step(); Say(s.CurrentView == "mods_home" && !s.HasPrompt && Focus() == id, $"back from {id} is on its button again"); }
        });
        Tasks("held", () =>
        {   // (the D-pad held down a long list: what is chosen never leaves the page)
            s.SetMods(list); Page("mods"); Go("modtoggle:0"); pads.Held.Add("dpdown"); int most = 0; bool out_ = false;
            for (int i = 0; i < 200; i++)
            {
                s.FrozenTime += .02; s.PollMenuPads(); Dispatcher.UIThread.RunJobs(); s.InvalidateVisual(); using (window.CaptureRenderedFrame()) { }
                string on = Focus(); if (!on.StartsWith("modtoggle:")) continue; most = Math.Max(most, int.Parse(on[10..]));
                if (!Hits().Any(h => Row(h.Id) == on)) { Step(.02); Step(.02); if (!Hits().Any(h => Row(h.Id) == on)) out_ = true; }
            }
            pads.Held.Remove("dpdown"); s.PollMenuPads(); Say(most >= 20 && !out_, $"the D-pad held down runs through the mods, down to row {most}");
        });
        Tasks("news", () =>
        {
            Page("news"); Go("news:3"); Press("south"); Step(); Step(); Say((bool)Get("_newsOpen")!, "a post opens"); Press("east"); Step(); Step();
            Say(!(bool)Get("_newsOpen")! && Focus() == "news:3" && s.CurrentView == "news", "back returns to the same post");
            Do("news:0"); Step(); Do("news:open"); Say(asked.LastOrDefault() == "newslink", "a post's button is pressed"); Press("east"); Step(); Press("east"); Step(); Say(s.CurrentView == "play", "back leads to Play");
        });
        Tasks("account", () =>
        {
            s.Community.Me = null; Page("profile"); Do("community:signin"); Say(asked.LastOrDefault() == "community:signin", "sign in is asked for");
            s.Community.Busy = true; Step(); Step(); Do("community:cancel"); Say(asked.LastOrDefault() == "community:cancel", "a sign in is given up");
            s.Community.Busy = false; s.Community.Me = new Profile { Username = "Player", Tag = "0007" }; Step(); Step(); Do("community:signout"); Say(asked.LastOrDefault() == "community:signout" || s.HasPrompt, "sign out is reached");
            while (s.HasPrompt) { Press("east"); Step(); }
        });
        Tasks("settings", () =>
        {
            string Set1() => ((Array)Call("GetVisibleSettings")!).GetValue((int)Get("_sel")!) is { } r ? (string)r.GetType().GetField("Key")!.GetValue(r)! : "";
            string Value(string key) => (string)Call("GetSetting", key)!; string Id(string key) => "set:" + Array.FindIndex(((Array)Get("_settings")!).Cast<object>().ToArray(), r => (string)r.GetType().GetField("Key")!.GetValue(r)! == key);
            void Category(string tab) { while (!s.InColumn) { Press("east"); Step(); } for (int i = 0; i < 12 && Focus() != "tab:" + Array.IndexOf(tabs, tab); i++) Press(i < 1 ? "dpdown" : Array.IndexOf(tabs, tab) > (int)Get("_settingsTab")! ? "dpdown" : "dpup"); Say(Focus() == "tab:" + Array.IndexOf(tabs, tab), "the category " + tab); Press("dpright"); Step(); }
            Page("settings"); Category("Game");
            Go(Id("volume")); string was = Value("volume"); Press("south"); Press("dpleft"); Press("south"); Say(int.Parse(Value("volume")) == int.Parse(was) - 5 && Set1() == "volume", "a slider moves");
            foreach (var row in ((Array)Get("_settings")!).Cast<object>().ToArray())
            {   // (one of each kind on every page of rows: its first switch, choice and list)
                string key = (string)row.GetType().GetField("Key")!.GetValue(row)!; var values = (string[])row.GetType().GetField("Values")!.GetValue(row)!; if (key is "ui_language" or "volume" || values.Length < 2) continue;
                string? tab = tabs.FirstOrDefault(t => ((Array)Get("_settingsTabs")!).Cast<object>().Any(x => (string)x.GetType().GetField("Name")!.GetValue(x)! == t && ((string[])x.GetType().GetField("SettingKeys")!.GetValue(x)!).Contains(key)));
                if (tab is null or "Controls" || !(bool)Call("SettingVisible", key)!) continue;
                if (s.InColumn || (int)Get("_settingsTab")! != Array.IndexOf(tabs, tab)) Category(tab);
                if (!(bool)Call("SettingOn", row)!) continue;
                Go(Id(key)); string before = Value(key); Press("south"); Step();
                if (Get("_openDropdownKey") != null) { Press(Array.IndexOf(values, before) > 0 ? "dpup" : "dpdown"); Press("south"); Step(); }
                else if (Get("_editRow") != null) { bool offOn = row.GetType().GetField("Labels")!.GetValue(row) is string[] and ["On", "Off"]; Press(Array.IndexOf(values, before) > 0 != offOn ? "dpleft" : "dpright"); Press("south"); Step(); }   // (SettingsEdit.cs; Off is at the left)
                if (s.HasPrompt) { Say(true, key + " asks first"); Press("east"); Step(); continue; }
                Say(Value(key) != before && Set1() == key && !s.InColumn, $"{tab}, {key}: {before} becomes {Value(key)}, and stays chosen"); s.ChangeSetting(key, before); Step();
            }
        });
        Tasks("install pages", () =>
        {
            foreach (var (tab, id) in new[] { ("DLC", "dlc:files"), ("DLC", "dlc:folder"), ("Update", "update:check") })
            {
                s.Navigate("settings"); s.SetUpdateResult("current", "", "", "", 0); s.Activate("tab:" + Array.IndexOf(tabs, tab)); Step(); if (s.InColumn) Press("dpright"); Step();
                Do(id); Say(asked.LastOrDefault() == id, id + " is pressed"); Press("east"); Step(); Say(s.InColumn, tab + ": back returns to the categories");
            }
        });

        // files, chosen in the launcher's own list (FolderBoard.cs), and the project's own tool that adds and removes mods
        string home = Path.Combine(temporary, "pad-home"), downloads = Path.Combine(home, "Downloads"); Directory.CreateDirectory(Path.Combine(downloads, "Inside"));
        void Zip(string name, int minutes)
        {
            string file = Path.Combine(downloads, name + ".zip");
            using (var zip = System.IO.Compression.ZipFile.Open(file, System.IO.Compression.ZipArchiveMode.Create)) using (var w = new StreamWriter(zip.CreateEntry(name + "/ui/message/" + name + ".msbt").Open())) w.Write("made up");
            File.SetLastWriteTimeUtc(file, new DateTime(2026, 1, 1, 0, minutes, 0, DateTimeKind.Utc));
        }
        Zip("First", 1); Zip("Second", 2); Zip("Third", 3); File.WriteAllText(Path.Combine(downloads, "words.txt"), ""); File.WriteAllText(Path.Combine(downloads, "friend.json"), "{}");
        Tasks("files", () =>
        {
            var one = s.ChooseFiles("Install shared mods", [".json"], false, downloads); Step(); Step();
            Say(HintText().StartsWith("A Select") && !HintText().Contains("Menu") && !Hits().Any(h => h.Id == "folder:use"), "one file: confirm on it is the answer");
            Press("south"); Step(); Say(one.IsCompleted && one.Result is [var path] && path.EndsWith("friend.json"), "one file is chosen");
            var none = s.ChooseFiles("Install shared mods", [".json"], false, Path.Combine(downloads, "Inside")); Step(); Step(); Press("start"); Step(); Say(!none.IsCompleted && s.HasPrompt, "Start gives no answer without one");
            for (int i = 0; i < 12 && !none.IsCompleted; i++) { Press("east"); Step(); } Say(none.IsCompleted && none.Result.Length == 0, "back leads up and out without a file");
        });
        string? tools = AppContext.BaseDirectory; while (tools != null && !File.Exists(Path.Combine(tools, "tools", "os_mods.py"))) tools = Path.GetDirectoryName(tools);
        if (!OperatingSystem.IsWindows() && tools != null) Tasks("add and remove mods", () =>
        {   // (elsewhere the home folder is not the test's to choose)
            int packages; try { packages = Task.Run(() => ProcessRunner.Run(new Command("python3", ["-c", "import zstandard, Cryptodome"], root), _ => { }, CancellationToken.None)).GetAwaiter().GetResult(); } catch (Exception) { packages = -1; }
            if (packages != 0) { Console.WriteLine("SKIP by controller: adding and removing mods (the tools' Python packages are not installed)"); return; }
            Directory.CreateDirectory(Path.Combine(root, "tools", "modmanager"));
            foreach (string part in new[] { "tools", "tools/modmanager" }) foreach (string file in Directory.GetFiles(Path.Combine(tools, part), "*.py")) File.Copy(file, Path.Combine(root, part, Path.GetFileName(file)), true);
            string? was = Environment.GetEnvironmentVariable("HOME"); Environment.SetEnvironmentVariable("HOME", home); real = true;
            try
            {
                s.SetMods("{\"mods\":[]}"); Page("mods"); Settle(() => doing.IsCompleted || s.HasPrompt, "the first look at the mods");
                if (Focus().StartsWith("plugin_prompt:")) { Do("plugin_prompt:cancel"); Settle(() => doing.IsCompleted, "the question about plugins"); }   // (this install has none yet)
                Do("act:add"); Settle(() => s.HasPrompt, "the question what to add"); Do("modal:yes"); Settle(() => Get("_folders") != null, "the list of files");
                Say(((string[])[.. ((System.Collections.IEnumerable)Get("_folders")!.GetType().GetField("Rows")!.GetValue(Get("_folders"))!).Cast<object>().Select(r => (string)r.GetType().GetProperty("Name")!.GetValue(r)!)]).SequenceEqual(["Third.zip", "Second.zip", "First.zip", "Inside"]), "the newest download is first, and only what fits is shown");
                Say(!HintText().Contains("Menu"), "nothing to add yet"); Press("south"); Press("dpdown"); Press("south"); Press("south"); Press("dpdown"); Press("south"); Step(); Say(HintText().Contains("Menu Add"), "marked files can be added");
                Snap("add-mods"); Press("start"); Settle(() => doing.IsCompleted, "adding the mods"); string[] there = [.. Directory.GetDirectories(Path.Combine(root, "mods")).Select(d => Path.GetFileName(d)!).Order()];
                Say(there.SequenceEqual(["First", "Third"]), "two of three downloads are added: " + string.Join(", ", there));
                while (s.HasPrompt) { Press("south"); Step(); }
                Say(s.CurrentView == "mods", "it ends on Mods"); Go("modtoggle:0"); Press("north"); Step(); Say(s.HasPrompt && Focus() == "modal:no", "removing asks first"); Do("modal:yes"); Settle(() => doing.IsCompleted && !s.OperationRunning, "removing the mod");
                Settle(() => Directory.GetDirectories(Path.Combine(root, "mods")).Length == 1, "the mod's folder gone"); Say(true, "a mod is removed");
            }
            finally { real = false; Environment.SetEnvironmentVariable("HOME", was); }
        });

        window.Close();
        foreach (string line in wrong) Console.WriteLine("  MISSED " + line);
        if (wrong.Count > 0) throw new Exception($"FAIL by controller: {wrong.Count} things");
        Console.WriteLine("PASS by controller: everything on every page is reached, and what is chosen is on the page");
    }
}
