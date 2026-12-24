// The RANKED card of the Play page and Settings > SSBU Arena (OpenSmash.Launcher/LauncherForm.Arena*.cs), without SSBU-Arena.exe:
// the states are made with OpenSmash.Core.Arena's own builders from the recorded lines of tests/core/arena. Checked: every exit
// code has its sentence and its button; the tab is there only while SSBU Arena is installed (after Controllers), drawn from the
// recorded schema without the three shared rows; the sliders' lists stay short; the six catalogs translate what the card says.
// LAUNCHER_TEST_ARENA_SHOTS=<folder>: one picture per state of the card and of the tab (1280x720), for a review;
// LAUNCHER_TEST_ARENA_SHOTS_LANGS=de,fr: the card's again in those languages. LAUNCHER_TEST_PLAY_SHOTS=<folder>: the PLAY page.
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using OpenSmash.Core;
using OpenSmash.Core.Arena;
using OpenSmash.Launcher;

static partial class Tests
{
    static readonly BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

    static string ArenaRecordings()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            string p = Path.Combine(d.FullName, "tests", "core", "arena");
            if (Directory.Exists(p)) return p;
        }
        throw new DirectoryNotFoundException("tests/core/arena");
    }

    static ArenaLine Line(string json) => ArenaLine.Parse(json)!;

    static void SetProp(object o, string name, object? v) => o.GetType().GetProperty(name, Any)!.SetValue(o, v);

    /// <summary>the card's states, by name, as the hand-off makes them</summary>
    static List<(string Name, ArenaState State)> ArenaStates(string rec)
    {
        string status = File.ReadLines(Path.Combine(rec, "status_v2.jsonl")).First(l => l.Contains("\"status\""));
        var latest = new ArenaRelease { Tag = "v0.2.81", Version = SemVer.Parse("0.2.81") };
        var ready = ArenaCard.FromInstall(Line(status), SemVer.Parse("0.2.80"), @"D:\Games\SSBU Arena\SSBU-Arena.exe", null);
        var list = new List<(string, ArenaState)>();
        list.Add(("checking", new ArenaState()));
        list.Add(("not-supported", ArenaCard.FromInstall(null, null, null, null, windows: false)));
        var none = ArenaCard.FromInstall(null, null, null, latest);
        SetProp(none, "HintDrive", @"D:\"); SetProp(none, "HintFreeGb", 182.4); SetProp(none, "HintDir", @"D:\Games\SSBU Arena");
        list.Add(("not-installed", none));
        var installing = ArenaCard.Begin(none, "install");
        installing = ArenaCard.Apply(installing, Line("{\"v\":1,\"ev\":\"progress\",\"phase\":\"build\",\"step\":\"compile\",\"title\":\"Compile the game\",\"percent\":47.3,\"eta_s\":1140,\"detail\":\"545/1153\"}"));
        list.Add(("installing", installing));
        list.Add(("incomplete", ArenaCard.FromInstall(Line(status.Replace("\"ready\":true", "\"ready\":false")), SemVer.Parse("0.2.80"), @"D:\Games\SSBU Arena\SSBU-Arena.exe", null)));
        list.Add(("update-available", ArenaCard.FromInstall(Line(status), SemVer.Parse("0.2.80"), @"D:\Games\SSBU Arena\SSBU-Arena.exe", latest)));
        var required = new ArenaRelease { Tag = "v0.2.81", Version = SemVer.Parse("0.2.81"), Required = true };
        list.Add(("update-required", ArenaCard.FromInstall(Line(status), SemVer.Parse("0.2.80"), @"D:\Games\SSBU Arena\SSBU-Arena.exe", required)));
        list.Add(("ready", ready));
        var v1 = ArenaCard.FromInstall(Line(status.Replace("\"protocol\":2,", "").Replace("\"commands\":[", "\"x\":[")), SemVer.Parse("0.2.80"), @"D:\Games\SSBU Arena\SSBU-Arena.exe", null);
        list.Add(("ready-0.2.80", v1));
        var starting = ArenaCard.ApplyPlay(ArenaCard.BeginPlay(ready, "play", true),
            Line("{\"v\":2,\"ev\":\"progress\",\"phase\":\"shaders\",\"title\":\"Compiling the shaders\",\"percent\":63.4,\"eta_s\":260,\"detail\":\"2714 shaders\"}"));
        list.Add(("starting", starting));
        list.Add(("starting-ticket", ArenaCard.ApplyPlay(ArenaCard.BeginPlay(ready, "play", true), Line("{\"v\":2,\"ev\":\"progress\",\"phase\":\"ticket\",\"title\":\"Online pass\"}"))));
        list.Add(("playing", ArenaCard.ApplyPlay(starting, Line("{\"v\":2,\"ev\":\"play\",\"state\":\"game_started\",\"online\":true,\"pid\":4242}"))));
        list.Add(("error-game-files", ArenaCard.ApplyPlay(starting, Line("{\"v\":2,\"ev\":\"error\",\"ok\":false,\"code\":51,\"error\":\"game_files\",\"msg\":\"2 game files are missing or changed\",\"action\":\"repair-files\",\"problems\":[\"build\\\\romfs\\\\a.arc\",\"build\\\\ssbu.dll\"]}"))));
        list.Add(("error-arena-menu", ArenaCard.ApplyPlay(starting, Line("{\"v\":2,\"ev\":\"error\",\"ok\":false,\"code\":53,\"error\":\"arena_menu\",\"msg\":\"The Arena menu files are missing\",\"action\":\"repair-files\"}"))));
        list.Add(("error-opensmash-data", ArenaCard.ApplyPlay(starting, Line("{\"v\":2,\"ev\":\"error\",\"ok\":false,\"code\":15,\"error\":\"opensmash_data_damaged\",\"msg\":\"OpenSmash's data.arc is not the one of its game update (13.0.5)\",\"action\":\"opensmash_files\"}"))));
        list.Add(("error-disk-space", ArenaCard.Apply(installing, Line("{\"v\":1,\"ev\":\"error\",\"ok\":false,\"code\":13,\"error\":\"disk_space\",\"msg\":\"Not enough free space on D:\",\"need_gb\":9,\"free_gb\":3.2,\"drive\":\"D:\\\\\"}"))));
        list.Add(("error-download", ArenaCard.Failed(ArenaCard.Begin(none, "install"), ArenaCodes.DownloadFailed, "GitHub did not answer (HTTP 503)")));
        var signIn = ArenaCard.Failed(ArenaCard.BeginPlay(ready, "play", true), ArenaCodes.NoPass, "Sign in to OpenSmash to play SSBU Arena online (or play offline)");
        SetProp(signIn, "Offer", ArenaOffer.SignIn); SetProp(signIn, "Progress", null);
        list.Add(("error-sign-in", signIn));
        return list;
    }

    static ArenaSettings RecordedSettings(string rec) =>
        ArenaSettings.Parse(File.ReadLines(Path.Combine(rec, "settings.jsonl")).First(l => l.Contains("\"groups\"")))!;

    static void ArenaUi(string root)
    {
        Directory.CreateDirectory(root);
        string rec = ArenaRecordings();
        using var form = new LauncherForm(root, root, Path.Combine(root, "build"), preview: true);
        var type = typeof(LauncherForm);
        object? Get(string f) => type.GetField(f, Any)!.GetValue(form);
        void Set(string f, object? v) => type.GetField(f, Any)!.SetValue(form, v);
        object? Call(string m, params object?[] a) => type.GetMethod(m, Any)!.Invoke(form, a);
        string[] TabNames() => ((Array)Get("_settingsTabs")!).Cast<object>().Select(t => (string)t.GetType().GetField("Name")!.GetValue(t)!).ToArray();
        string[] ArenaKeys() { var t = ((Array)Get("_settingsTabs")!).Cast<object>().First(x => (string)x.GetType().GetField("Name")!.GetValue(x)! == "SSBU Arena"); return (string[])t.GetType().GetField("SettingKeys")!.GetValue(t)!; }
        object Row(string key) => ((Array)Get("_settings")!).Cast<object>().First(s => (string)s.GetType().GetField("Key")!.GetValue(s)! == key);
        string[] Values(string key) { var r = Row(key); return (string[])r.GetType().GetField("Values")!.GetValue(r)!; }

        // (an ArenaHandoff that finds no install: nothing of this PC's SSBU Arena is asked)
        Set("_arena", new ArenaHandoff(root, new ArenaOptions { InstallPathFile = Path.Combine(root, "no_install_path.txt"), CacheDir = Path.Combine(root, "arena_cache"), Windows = true }));
        var states = ArenaStates(rec);
        ArenaState S(string n) => states.First(x => x.Name == n).State;
        void Show(ArenaState s) { Set("_arenaState", s); Call("ArenaRowsBuild"); }

        // every exit code: a sentence of its own (internal_error's is the fallback) and, as an error of a PLAY, a button
        foreach (int code in ArenaCodes.All)
        {
            string name = ArenaCodes.Name(code);
            string text = (string)Call("ArenaErrorText", name)!;
            Check(code == ArenaCodes.Internal || code == ArenaCodes.Ok || text != (string)Call("ArenaErrorText", "internal_error")!, $"code {code} {name}: its own sentence");
            if (code is ArenaCodes.Ok or ArenaCodes.NotSupported) continue;   // (60 is the Windows only state: no button)
            var err = ArenaCard.Failed(ArenaCard.BeginPlay(S("ready"), "play", true), code, "x");
            var buttons = ((System.Collections.IList)Call("ArenaButtons", err)!).Cast<object>().Select(b => (string)b.GetType().GetField("Item1")!.GetValue(b)!).ToList();
            var offer = ArenaCodes.Offer(code);
            Check(buttons.Contains("arena:details") && (offer is ArenaOffer.None or ArenaOffer.Hide || buttons.Count >= 2), $"code {code} {name}: buttons {string.Join(" ", buttons)}");
        }
        // the states' buttons
        string[] Ids(string state) => ((System.Collections.IList)Call("ArenaButtons", S(state))!).Cast<object>().Select(b => (string)b.GetType().GetField("Item1")!.GetValue(b)!).ToArray();
        Check(Ids("not-installed").SequenceEqual(new[] { "arena:install" }), "not installed: INSTALL");
        Check(Ids("installing").SequenceEqual(new[] { "arena:cancel" }) && Ids("starting").SequenceEqual(new[] { "arena:cancel" }), "installing, starting: CANCEL");
        Check(Ids("update-available").SequenceEqual(new[] { "arena:update", "arena:play" }), "update available: UPDATE, PLAY");
        Check(Ids("update-required").SequenceEqual(new[] { "arena:update" }), "update needed: UPDATE only");
        Check(Ids("ready").SequenceEqual(new[] { "arena:play", "arena:offline" }), "ready: PLAY, PLAY OFFLINE");
        Check(!Ids("ready-0.2.80").Contains("arena:offline"), "0.2.80 (protocol 1, no offline play): no PLAY OFFLINE");
        Check(Ids("playing").Length == 0 && Ids("not-supported").Length == 0, "running, Windows only: no button");
        Check(Ids("error-game-files").Take(1).SequenceEqual(new[] { "arena:fix" }) && Ids("error-game-files").Contains("arena:logs"), "51: REPAIR, SEND LOGS");
        Check(Ids("error-arena-menu").Contains("arena:origmenu"), "53: PLAY WITH THE ORIGINAL MENU");
        string rm = LauncherForm.ArenaRemovalText("These folders go:", new[] { @"D:\Games\SSBU Arena" }, new[] { @"D:\Games\SSBU Arena\build\saves" },
            Enumerable.Range(1, 12).Select(i => @"D:\Games\SSBU Arena\other" + i).ToArray());
        Check(rm.Contains(@"D:\Games\SSBU Arena") && rm.Contains("Kept:") && rm.Contains(@"build\saves") && rm.Contains("not SSBU Arena's files")
              && rm.Contains("other10") && !rm.Contains("other11") && rm.Contains("2 more") && LauncherForm.ArenaRemovalText(null, null, null, null) == "",
            "remove: the folders that go, are kept and are left, at most 10 a list");
        Check(Ids("error-opensmash-data").Take(2).SequenceEqual(new[] { "arena:verify", "arena:retry" }) && Ids("error-opensmash-data").Contains("arena:details"),
            "15 (opensmash_files): VERIFY GAME FILES, RETRY, DETAILS");
        Check(((string)Call("ArenaErrorText", S("error-opensmash-data").ErrorName)!).StartsWith("OpenSmash's game data is damaged"), "15: its own sentence");
        Check(Ids("error-sign-in").Take(2).SequenceEqual(new[] { "arena:signin", "arena:offline" }), "online without an account: SIGN IN, PLAY OFFLINE");
        // OpenSmash's game running: SSBU Arena's PLAY off
        Set("_waitingForGame", true);
        var off = ((System.Collections.IList)Call("ArenaButtons", S("ready"))!).Cast<object>().ToList();
        Check(off.All(b => !(bool)b.GetType().GetField("Item4")!.GetValue(b)!), "OpenSmash's game running: PLAY and PLAY OFFLINE off");
        Set("_waitingForGame", false);

        // the tab: only while installed or installing, after Controllers
        Show(S("not-installed"));
        Check(!TabNames().Contains("SSBU Arena"), "not installed: no SSBU Arena tab");
        Show(S("installing"));
        Check(TabNames().Contains("SSBU Arena") && ArenaKeys().Contains("arena:_cancel"), "installing: the tab, with Cancel");
        Show(S("ready"));
        var names = TabNames();
        Check(Array.IndexOf(names, "SSBU Arena") == Array.IndexOf(names, "Controllers") + 1, "the tab after Controllers: " + string.Join(", ", names));
        Set("_arenaSettings", RecordedSettings(rec));
        Call("ArenaRowsBuild");
        var keys = ArenaKeys();
        Check(keys.Length == 1 + 34 + 1, $"rows: about + 34 of the schema (38 less the 3 shared, less the input delay) + remove: {keys.Length}");
        Check(!keys.Contains("arena:region") && !keys.Contains("arena:ping") && !keys.Contains("arena:crash_reports"), "the shared rows are not in the tab");
        Check(!keys.Contains("arena:input_delay"), "the input delay is not in the tab (0.6.0: Auto only)");
        Check(Values("arena:volume").Length <= 22 && Values("arena:volume").Contains("100") && Values("arena:rumble_strength").Length <= 22, "sliders: short lists with the value");
        Check(Values("arena:fps").SequenceEqual(new[] { "on", "off" }), "a bool: On / Off");
        var iv = (Dictionary<string, string>)Get("_iniValues")!;
        Check(!iv.ContainsKey("arena:input_delay") && iv["arena:volume"] == "100" && iv["arena:fps"] == "off" && iv["arena:complete_save"] == "on", "values from the schema");
        Check((bool)Call("ArenaButtonRow", Row("arena:repair_files"))! && (bool)Call("ArenaButtonRow", Row("arena:controls"))! && !(bool)Call("ArenaButtonRow", Row("arena:window"))!, "actions and pages are buttons, choices lists");
        Check(((string)Call("SettingHelp", Row("arena:volume"))!).StartsWith("AUDIO"), "a row's help says its group");
        Check(((string)Call("SettingHelp", ((Array)Get("_settings")!).Cast<object>().First(s => (string)s.GetType().GetField("Key")!.GetValue(s)! == "net_ping"))!).StartsWith("ALSO SSBU ARENA"), "Online's ping row: also SSBU Arena");
        Show(S("not-installed"));
        Check(!TabNames().Contains("SSBU Arena") && !((Array)Get("_settings")!).Cast<object>().Any(s => ((string)s.GetType().GetField("Key")!.GetValue(s)!).StartsWith("arena:_cancel")), "removed: the tab goes");

        // the catalogs: what the card says, in the six languages
        var english = new List<string>();
        foreach (int code in ArenaCodes.All) english.Add((string)Call("ArenaErrorText", ArenaCodes.Name(code))!);
        foreach (string p in new[] { "download", "tools", "check", "install", "build", "finish", "relink", "shaders", "ticket", "launch", "launcher", "sign_in", "uninstall", "" })
        { english.Add((string)Call("ArenaPhaseText", p, true)!); english.Add((string)Call("ArenaPhaseText", p, false)!); }
        foreach (var (_, st) in states)
        {
            var (t, l, m) = ((string, string, string))Call("ArenaTexts", st)!;
            english.AddRange(new[] { t, l, m });
            english.AddRange(((System.Collections.IList)Call("ArenaButtons", st)!).Cast<object>().Select(b => (string)b.GetType().GetField("Item2")!.GetValue(b)!));
        }
        foreach (var g in RecordedSettings(rec).Groups)
        {
            english.Add(g.Title);
            foreach (var r in g.Items) { english.Add(r.Label); english.AddRange(r.Choices.Select(c => c.Label)); }
        }
        english.Add("Not enough free space: SSBU Arena needs {0} GB free on {1}.");   // (the disk_space state's line, said with its numbers)
        english = english.Where(x => !string.IsNullOrEmpty(x) && x.Any(char.IsLetter) && !x.Contains(":\\")).Distinct().ToList();
        // (each catalog has every message: one the same in a language - "Online" - counts; names and sizes are left out)
        string locales = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(rec)!)!, "..", "locales");
        foreach (string file in Directory.GetFiles(locales, "*.json").Where(f => Path.GetFileName(f) != "en.json"))
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
            var have = doc.RootElement.GetProperty("messages").EnumerateObject().Select(o => o.Name).ToHashSet();
            var missing = english.Where(x => !have.Contains(x) && x is not ("SSBU Arena" or "RANKED 1V1")
                && !System.Text.RegularExpressions.Regex.IsMatch(x, @"^\d+x\d+$")).ToList();
            Check(missing.Count == 0, $"{Path.GetFileName(file)}: the card and the tab translated" + (missing.Count > 0 ? $" ({missing.Count} missing): " + string.Join(" | ", missing.Take(10)) : ""));
        }

        PlayPageFits(form, states, Environment.GetEnvironmentVariable("LAUNCHER_TEST_PLAY_SHOTS"));
        string? shots = Environment.GetEnvironmentVariable("LAUNCHER_TEST_ARENA_SHOTS");
        if (!string.IsNullOrEmpty(shots)) ArenaShots(form, shots, states, rec);
    }

    /// <summary>the PLAY page (0.6.0, layout C: RANKED on the left, VANILLA / MODDED / HDR on the right) above the status bar,
    /// without scrolling, at the default 1280x720 and at the smallest window (854x480), with SSBU Arena's panel and without it
    /// (OPENSMASH_ARENA_CARD=0: VANILLA takes the panel); every control reached with the arrows (keys and pad); the MODDED
    /// card's preset list. LAUNCHER_TEST_PLAY_SHOTS=<folder>: its pictures (PlayShots, PresetTests.cs).</summary>
    static void PlayPageFits(LauncherForm form, List<(string Name, ArenaState State)> states, string? outDir)
    {
        var type = typeof(LauncherForm);
        void Set(string f, object? v) => type.GetField(f, Any)!.SetValue(form, v);
        object? Get(string f) => type.GetField(f, Any)!.GetValue(form);
        var oldSize = form.ClientSize; var oldLoc = form.Location; var oldStart = form.StartPosition;
        string? oldCard = Environment.GetEnvironmentVariable("OPENSMASH_ARENA_CARD"), oldAuto = Environment.GetEnvironmentVariable("OPENSMASH_SHADERS_AUTO");
        Environment.SetEnvironmentVariable("OPENSMASH_SHADERS_AUTO", "0");   // (Play open: no shaders to wait for here)
        Set("_built", true);
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(-20000, -20000);
        form.Show(); Application.DoEvents();
        if (outDir != null) Directory.CreateDirectory(outDir);
        (string Id, RectangleF R)[] Paint(int w, int h, string? save) => PlayPaint(form, w, h, save == null || outDir == null ? null : Path.Combine(outDir, save));
        void Show(string name) { Set("_arenaState", states.First(x => x.Name == name).State); Set("_arenaNote", ""); Set("_keys", false); Set("_playFocus", ""); }
        try
        {
            foreach (var (w, h) in new[] { (1280, 720), (854, 480) })
            {
                float status = h - 40f * h / 720, header = 64f * h / 720;
                Environment.SetEnvironmentVariable("OPENSMASH_ARENA_CARD", null);
                foreach (string st in new[] { "ready", "not-installed", "installing", "update-available", "error-game-files", "error-sign-in", "playing" })
                {
                    Show(st);
                    var r = Paint(w, h, null).Where(x => x.Id.StartsWith("play:") || x.Id.StartsWith("arena:") || x.Id.StartsWith("hdr:")).ToArray();
                    Check(r.All(x => x.R.Top >= header - 0.5f && x.R.Bottom <= status + 0.5f && x.R.Left >= 0 && x.R.Right <= w + 0.5f), $"play page {w}x{h}, {st}: every control between the header and the status bar");
                    // (while SSBU Arena's game runs the PLAY buttons are off: the two games never run together)
                    var want = st == "playing" ? new[] { "play:preset", "play:hdr:about" } : new[] { "play:vanilla", "play:mods", "play:preset", "hdr:install" };
                    Check(want.All(id => r.Any(x => x.Id == id)), $"play page {w}x{h}, {st}: VANILLA, MODDED (and its preset box), HDR ({string.Join(" ", want.Where(id => r.All(x => x.Id != id)))})");
                    bool arenaButton = ((System.Collections.IList)type.GetMethod("ArenaButtons", Any)!.Invoke(form, new object[] { states.First(x => x.Name == st).State })!).Count > 0;
                    Check(!arenaButton || r.Any(x => x.Id.StartsWith("arena:")), $"play page {w}x{h}, {st}: RANKED's buttons");
                    for (int i = 0; i < r.Length; i++)
                        for (int j = i + 1; j < r.Length; j++)
                            Check(!r[i].R.IntersectsWith(r[j].R) || r[i].Id == r[j].Id, $"play page {w}x{h}, {st}: {r[i].Id} and {r[j].Id} apart");
                    // every control reached with the arrows from the first one
                    var focus = ((List<(string Id, RectangleF R)>)Get("_playFocusables")!).ToList();
                    var seen = new HashSet<string> { focus[0].Id };
                    var todo = new Queue<string>(seen);
                    var step = type.GetMethod("FocusStep", Any)!;
                    while (todo.Count > 0)
                    {
                        string at = todo.Dequeue();
                        foreach (var k in new[] { Keys.Left, Keys.Right, Keys.Up, Keys.Down })
                        {
                            string next = (string)step.Invoke(null, new object[] { focus, at, k })!;
                            if (seen.Add(next)) todo.Enqueue(next);
                        }
                    }
                    Check(seen.Count == focus.Count, $"play page {w}x{h}, {st}: the arrows reach all {focus.Count} controls ({string.Join(" ", focus.Select(f => f.Id).Except(seen))})");
                }
                // the shaders are being prepared, then failed (LauncherForm.ShaderGate.cs)
                Show("ready");
                var gate = new ShaderGate(Path.Combine(Path.GetTempPath(), "no shaders here"));
                Set("_gate", gate);
                Environment.SetEnvironmentVariable("OPENSMASH_SHADERS_AUTO", null);
                gate.Answered(new ShaderState("needed", 0, 0, null, "", "", "", 0, 0), DateTime.UtcNow);
                var shut = Paint(w, h, $"shaders-preparing-{w}.png");
                Check(!gate.Open && !shut.Any(x => x.Id is "play:vanilla" or "play:mods" or "play:vanilla:room" or "play:mods:room" or "shaders:retry"), $"play page {w}x{h}: nothing starts the game while the shaders are prepared");
                gate.Ended(10); gate.Retry(); gate.Ended(10);
                shut = Paint(w, h, $"shaders-failed-{w}.png");
                Check(!gate.Open && shut.Any(x => x.Id == "shaders:retry") && shut.Any(x => x.Id == "shaders:why") && !shut.Any(x => x.Id is "play:vanilla" or "play:mods"), $"play page {w}x{h}: a failed preparation has TRY AGAIN and its reason");
                Check(shut.All(x => x.R.Left >= 0 && x.R.Right <= w + 0.5f && x.R.Bottom <= h + 0.5f), $"play page {w}x{h}: and all of it is on the page");
                Environment.SetEnvironmentVariable("OPENSMASH_SHADERS_AUTO", "0");
                Set("_gate", null);
                Environment.SetEnvironmentVariable("OPENSMASH_ARENA_CARD", "0");
                Show("ready");
                var two = Paint(w, h, null).Where(x => x.Id.StartsWith("play:") || x.Id.StartsWith("arena:") || x.Id.StartsWith("hdr:")).ToArray();
                Check(two.Any(x => x.Id == "play:vanilla") && two.Any(x => x.Id == "play:mods") && !two.Any(x => x.Id.StartsWith("arena:")) && two.All(x => x.R.Bottom <= status + 0.5f),
                    $"play page {w}x{h} without SSBU Arena: VANILLA in the panel, MODDED and HDR, above the status bar");
            }
            Environment.SetEnvironmentVariable("OPENSMASH_ARENA_CARD", null);
            PresetUi(form, states, outDir);   // (PresetTests.cs: the list, the keys in it, the editor; the pictures)
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENSMASH_ARENA_CARD", oldCard);
            Environment.SetEnvironmentVariable("OPENSMASH_SHADERS_AUTO", oldAuto);
            form.Hide();
            form.ClientSize = oldSize; form.StartPosition = oldStart; form.Location = oldLoc;
        }
    }

    /// <summary>the page drawn at w x h (and saved to `save`): its hit areas</summary>
    static (string Id, RectangleF R)[] PlayPaint(LauncherForm form, int w, int h, string? save, string view = "play")
    {
        var type = typeof(LauncherForm);
        void Set(string f, object? v) => type.GetField(f, Any)!.SetValue(form, v);
        if (form.ClientSize != new Size(w, h)) { form.ClientSize = new Size(w, h); Application.DoEvents(); }
        Set("_view", view);
        Set("_paintedView", view);
        Set("_viewAt", -10d);
        Set("_shownAt", 0d);
        Set("_heroAt", -10d);
        using (var warm = new Bitmap(w, h)) form.DrawToBitmap(warm, new Rectangle(0, 0, w, h));
        Thread.Sleep(save != null ? 250 : 20); Application.DoEvents();
        using var bmp = new Bitmap(w, h);
        form.DrawToBitmap(bmp, new Rectangle(0, 0, w, h));
        if (save != null) bmp.Save(save);
        var hits = (System.Collections.IList)type.GetField("_hits", Any)!.GetValue(form)!;
        var list = new List<(string, RectangleF)>();
        foreach (var o in hits)
        {
            var t = o.GetType();
            list.Add(((string)t.GetField("Id")!.GetValue(o)!, new RectangleF((float)t.GetField("X")!.GetValue(o)!, (float)t.GetField("Y")!.GetValue(o)!, (float)t.GetField("W")!.GetValue(o)!, (float)t.GetField("H")!.GetValue(o)!)));
        }
        return list.ToArray();
    }

    static void ArenaShots(LauncherForm form, string outDir, List<(string Name, ArenaState State)> states, string rec)
    {
        Directory.CreateDirectory(outDir);
        var type = typeof(LauncherForm);
        void Set(string f, object? v) => type.GetField(f, Any)!.SetValue(form, v);
        object? Call(string m, params object?[] a) => type.GetMethod(m, Any)!.Invoke(form, a);
        Set("_built", true);
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(-20000, -20000);
        form.ClientSize = new Size(1280, 720);
        form.Show(); Application.DoEvents();
        void Shot(string name, string view)
        {
            Set("_view", view);
            type.GetField("_paintedView", Any)!.SetValue(form, view);
            type.GetField("_viewAt", Any)!.SetValue(form, -10d);
            type.GetField("_shownAt", Any)!.SetValue(form, 0d);
            type.GetField("_heroAt", Any)!.SetValue(form, -10d);
            using var warm = new Bitmap(1280, 720); form.DrawToBitmap(warm, new Rectangle(0, 0, 1280, 720));
            Thread.Sleep(300); Application.DoEvents();
            using var bmp = new Bitmap(1280, 720); form.DrawToBitmap(bmp, new Rectangle(0, 0, 1280, 720));
            bmp.Save(Path.Combine(outDir, name));
        }
        void Show(ArenaState s) { Set("_arenaState", s); Call("ArenaRowsBuild"); }
        foreach (var (name, st) in states)
        {
            Set("_arenaNote", "");
            Show(st);
            Set("_sel", 3); Set("_keys", true);
            Shot("card-" + name + ".png", "play");
        }
        // a result under the buttons: after a repair
        Show(states.First(x => x.Name == "ready").State);
        Set("_arenaNote", "Nothing to do: everything is in order.");
        Shot("card-ready-after-repair.png", "play");
        Set("_arenaNote", "");

        // Settings > SSBU Arena
        Call("ReadSettings");
        int Tab(string n) => Array.FindIndex(((Array)type.GetField("_settingsTabs", Any)!.GetValue(form)!).Cast<object>().Select(t => (string)t.GetType().GetField("Name")!.GetValue(t)!).ToArray(), x => x == n);
        Set("_arenaSettings", RecordedSettings(rec));
        Call("ArenaRowsBuild");
        Set("_settingsTab", Tab("SSBU Arena")); Set("_settingsScroll", 0f); Set("_sel", 0); Set("_keys", false);
        Set("_arenaSettingsNote", "Saved. It applies the next time SSBU Arena starts.");
        Shot("settings-arena-1-online-video.png", "settings");
        Set("_arenaSettingsNote", "");
        float max = 0;
        for (int page = 2; page <= 5; page++)
        {
            Set("_settingsScroll", (float)((page - 1) * 7 * 74));   // (seven rows a page at 720p)
            Shot($"settings-arena-{page}.png", "settings");
            max = (float)type.GetField("_settingsMaxScroll", Any)!.GetValue(form)!;
            if ((page - 1) * 7 * 74 >= max) break;
        }
        // a list open (the window's)
        Set("_settingsScroll", 0f);
        Set("_openDropdownKey", "arena:window"); Set("_ddFirst", -1); Set("_dropdownHoverIndex", 1);
        Shot("settings-arena-window-list.png", "settings");
        Set("_openDropdownKey", null);
        // 0.2.80: only its own settings window
        Show(states.First(x => x.Name == "ready-0.2.80").State);
        Set("_arenaSettings", new ArenaSettings { NeedsUpdate = true, Version = "0.2.80" });
        Call("ArenaRowsBuild");
        Set("_settingsTab", Tab("SSBU Arena"));
        Shot("settings-arena-0.2.80.png", "settings");
        // installing: the progress and Cancel
        Show(states.First(x => x.Name == "installing").State);
        Set("_arenaSettings", null); Set("_arenaSettingsFailed", true);
        Set("_settingsTab", Tab("SSBU Arena"));
        Shot("settings-arena-installing.png", "settings");
        // Online: the three shared rows marked
        Show(states.First(x => x.Name == "ready").State);
        Set("_arenaSettings", RecordedSettings(rec)); Set("_arenaSettingsFailed", false);
        Call("ArenaRowsBuild");
        Set("_settingsTab", Tab("Online")); Set("_settingsScroll", 0f);
        Shot("settings-online-shared.png", "settings");
        // LAUNCHER_TEST_ARENA_SHOTS_LANGS=de,fr: the card's states again in those languages (the longest texts)
        string before = UiLocale.Preference;
        foreach (string lang in (Environment.GetEnvironmentVariable("LAUNCHER_TEST_ARENA_SHOTS_LANGS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            UiLocale.Select(lang);
            foreach (var (name, st) in states)
            {
                Set("_arenaNote", "");
                Show(st);
                Set("_sel", 3); Set("_keys", true);
                Shot(lang + "-card-" + name + ".png", "play");
            }
            Show(states.First(x => x.Name == "ready").State);
            Set("_arenaSettings", RecordedSettings(rec)); Call("ArenaRowsBuild");
            Set("_settingsTab", Tab("SSBU Arena")); Set("_settingsScroll", 0f); Set("_sel", 0); Set("_keys", false);
            Shot(lang + "-settings-arena-1.png", "settings");
        }
        UiLocale.Select(before);
        form.Hide();
    }
}
