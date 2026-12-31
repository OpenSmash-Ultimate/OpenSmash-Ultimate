using System.Text.RegularExpressions;
using System.Reflection;
using Avalonia.Headless;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Core.Arena;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// The Play page's Ranked card (Visuals/ArenaArtwork.cs, MainWindow.Arena.cs) without SSBU-Arena.exe: its states are made with
// OpenSmash.Core.Arena's own builders from the recorded lines of tests/core/arena, as tests/launcher_settings/ArenaUiTests.cs.
static class ArenaChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    const string Exe = @"D:\Games\SSBU Arena\SSBU-Arena.exe";
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL " + what); Console.WriteLine("PASS " + what); }
    static ArenaLine Line(string json) => ArenaLine.Parse(json)!;
    static void Set(object o, string name, object? v) => o.GetType().GetProperty(name, Any)!.SetValue(o, v);

    static string Recordings()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "tests", "core", "arena"))) return Path.Combine(d.FullName, "tests", "core", "arena");
        throw new DirectoryNotFoundException("tests/core/arena");
    }

    internal static Dictionary<string, ArenaState> States()
    {
        string status = File.ReadLines(Path.Combine(Recordings(), "status_v2.jsonl")).First(l => l.Contains("\"status\""));
        ArenaState Installed(ArenaRelease? latest, string? line = null) => ArenaCard.FromInstall(Line(line ?? status), SemVer.Parse("0.2.80"), Exe, latest);
        ArenaRelease Release(bool required) => new() { Tag = "v0.2.81", Version = SemVer.Parse("0.2.81"), Required = required };
        var none = ArenaCard.FromInstall(null, null, null, Release(false));
        Set(none, "HintDrive", @"D:\"); Set(none, "HintFreeGb", 182.4);
        var full = ArenaCard.FromInstall(null, null, null, Release(false));
        Set(full, "HintDrive", @"D:\"); Set(full, "HintFreeGb", 4.7);
        var installing = ArenaCard.Apply(ArenaCard.Begin(none, "install"), Line("{\"v\":1,\"ev\":\"progress\",\"phase\":\"build\",\"step\":\"compile\",\"title\":\"Compile the game\",\"percent\":47.3,\"eta_s\":1140,\"detail\":\"545/1153\"}"));
        var ready = Installed(null);
        var starting = ArenaCard.ApplyPlay(ArenaCard.BeginPlay(ready, "play", true), Line("{\"v\":2,\"ev\":\"progress\",\"phase\":\"shaders\",\"title\":\"Compiling the shaders\",\"percent\":63.4,\"eta_s\":60}"));
        ArenaState PlayError(string json) => ArenaCard.ApplyPlay(starting, Line(json));
        var signIn = ArenaCard.Failed(ArenaCard.BeginPlay(ready, "play", true), ArenaCodes.NoPass, "Sign in to OpenSmash to play SSBU Arena online (or play offline)");
        Set(signIn, "Offer", ArenaOffer.SignIn); Set(signIn, "Progress", null);
        // the shaders, a step of their own before Play
        ArenaState Shaders(string state, ArenaRelease? latest = null) => Installed(latest, status.Replace("\"ready\":true", "\"ready\":true,\"shaders_state\":\"" + state + "\""));
        var preparing = ArenaCard.Begin(Shaders("needed"), "action:" + ArenaCard.PrepareShaders);
        foreach (string at in new[] { "\"percent\":38.2,\"eta_s\":520", "\"percent\":37.0,\"eta_s\":900", "\"percent\":41.0,\"eta_s\":null" })   // (what a run says may go back: the card does not)
            preparing = ArenaCard.Apply(preparing, Line("{\"v\":2,\"ev\":\"progress\",\"phase\":\"shaders\",\"title\":\"Preparing the shaders\"," + at + "}"));
        var preparingEnd = ArenaCard.Apply(preparing, Line("{\"v\":2,\"ev\":\"progress\",\"phase\":\"shaders\",\"title\":\"Preparing the shaders\",\"percent\":97.4,\"eta_s\":31}"));
        var stopped = Shaders("needed"); Set(stopped, "Cancelled", true);
        return new()
        {
            ["shaders-needed"] = Shaders("needed"),
            ["shaders-running"] = preparing,
            ["shaders-running-end"] = preparingEnd,
            ["shaders-stopped"] = stopped,
            ["shaders-ready"] = Shaders("ready"),
            ["shaders-failed"] = Shaders("failed"),
            ["shaders-needed-update"] = Shaders("needed", Release(false)),
            ["checking"] = new ArenaState(),
            ["not-installed"] = none,
            ["not-installed-full-disk"] = full,
            ["installing"] = installing,
            ["incomplete"] = Installed(null, status.Replace("\"ready\":true", "\"ready\":false")),
            ["update-available"] = Installed(Release(false)),
            ["update-required"] = Installed(Release(true)),
            ["ready"] = ready,
            ["starting"] = starting,
            ["starting-ticket"] = ArenaCard.ApplyPlay(ArenaCard.BeginPlay(ready, "play", true), Line("{\"v\":2,\"ev\":\"progress\",\"phase\":\"ticket\",\"title\":\"Online pass\"}")),
            ["playing"] = ArenaCard.ApplyPlay(starting, Line("{\"v\":2,\"ev\":\"play\",\"state\":\"game_started\",\"online\":true,\"pid\":4242}")),
            ["error-arena-menu"] = PlayError("{\"v\":2,\"ev\":\"error\",\"ok\":false,\"code\":53,\"error\":\"arena_menu\",\"msg\":\"The Arena menu files are missing\",\"action\":\"repair-files\"}"),
            ["error-opensmash-data"] = PlayError("{\"v\":2,\"ev\":\"error\",\"ok\":false,\"code\":15,\"error\":\"opensmash_data_damaged\",\"msg\":\"OpenSmash's data.arc is not the one of its game update (13.0.5)\",\"action\":\"opensmash_files\"}"),
            ["error-disk-space"] = ArenaCard.Apply(installing, Line("{\"v\":1,\"ev\":\"error\",\"ok\":false,\"code\":13,\"error\":\"disk_space\",\"msg\":\"Not enough free space on D:\",\"need_gb\":9,\"free_gb\":3.2,\"drive\":\"D:\\\\\"}")),
            ["error-update"] = ArenaCard.Failed(ArenaCard.Begin(Installed(Release(true)), "update"), ArenaCodes.DownloadFailed, "SSBU Arena could not be downloaded: no connection. Try again later."),
            ["error-sign-in"] = signIn,
            ["blocked-by-windows"] = Blocked(),
        };
        ArenaState Blocked()
        {
            var s = Installed(null); Set(s, "Play", new ArenaPlayInfo { Hint = "smart_app_control" });
            return s;
        }
    }

    // SSBU Arena's own settings as rows of the launcher, from a recorded --settings-get (and the row SSBU Arena 0.2.92 added)
    static void Rows(MainWindow window, ClassicSurface surface, Action<string> now, Action<string> frame, List<(string Id, System.Drawing.RectangleF R)> hits, Func<(string Name, string[] Keys)[]> tabs)
    {
        string recorded = File.ReadLines(Path.Combine(Recordings(), "settings.jsonl")).First(l => l.Contains("\"groups\""));
        ArenaSettings Read(string line) => ArenaSettings.Parse(line)!;
        string newer = recorded.Replace("{\"id\":\"controls\",", "{\"id\":\"gc_switch\",\"label\":\"GameCube controller: 1:1 with the Switch\",\"type\":\"bool\",\"value\":false,\"help\":\"x\",\"applies\":\"next_start\"},{\"id\":\"later\",\"label\":\"Something new\",\"type\":\"bool\",\"value\":true,\"help\":\"Added later.\",\"applies\":\"live\"},{\"id\":\"controls\",");
        string[] Keys() => tabs().First(t => t.Name == "SSBU Arena").Keys;
        UiLocale.Select("en"); window.Width = 1440; window.Height = 810; now("ready");
        surface.ArenaRowsRead(Read(newer));
        Check(Keys().SequenceEqual(["arena_about", "arena:record_ranked", "arena:record_rooms", "arena:record_local", "arena:window", "arena:window_size", "arena:aspect", "arena:fps",
            "arena:volume", "arena:stage_bg", "arena:shader_load", "arena:complete_save", "arena:keyboard", "arena:deadzone", "arena:outer_zone", "arena:trigger_threshold", "arena:rumble", "arena:gc_switch", "arena:later", "arena:repair_files", "arena:delete_shaders", "arena_logs", "arena_remove"]),
            "SSBU Arena's settings are rows here: " + string.Join(" ", Keys()));
        // Files is the last section and has one heading, also when SSBU Arena sends a section this launcher does not know
        string[] Heads(string[] keys) => ((string[])typeof(ClassicSurface).GetMethod("ArenaHeadings", Any)!.Invoke(surface, [keys])!).Where(h => h != "").ToArray();
        Check(Heads(Keys()).SequenceEqual(["Save replays", "Window", "Game", "Controllers", "Files"]), "each heading once, Files the last: " + string.Join(", ", Heads(Keys())));
        surface.ArenaRowsRead(Read(newer.Replace("\"groups\":[", "\"groups\":[{\"id\":\"net\",\"title\":\"Online\",\"items\":[{\"id\":\"later_net\",\"label\":\"Something online\",\"type\":\"bool\",\"value\":true}]},")));
        Check(Heads(Keys()).SequenceEqual(["Save replays", "Window", "Game", "Controllers", "Online", "Files"]) && Keys()[^5..].SequenceEqual(["arena:later_net", "arena:repair_files", "arena:delete_shaders", "arena_logs", "arena_remove"]),
            "a new section comes before Files: " + string.Join(", ", Heads(Keys())) + " / " + string.Join(" ", Keys()[^5..]));
        surface.ArenaRowsRead(Read(newer));
        var sent = new List<string>(); void Sent(string id, object value) => sent.Add(id + "=" + value); surface.ArenaRowChanged += Sent;
        surface.ArenaRowsRead(Read(Regex.Replace(newer, "\\{\"id\":\"later\".*?\\},", "")));   // (the pictures: only what SSBU Arena has today)
        int tab = Array.FindIndex(tabs(), t => t.Name == "SSBU Arena");
        foreach (var (language, w, h) in new[] { ("en", 1920, 1080), ("en", 1440, 810), ("en", 960, 540), ("en", 800, 1000), ("de", 1440, 810), ("ja", 1440, 810) })
        {
            UiLocale.Select(language); window.Width = w; window.Height = h; surface.Activate("tab:" + tab);
            frame($"rows-{language}-{w}x{h}"); frame($"rows-{language}-{w}x{h}");
            var scroll = typeof(ClassicSurface).GetField("_settingsScroll", Any)!;
            scroll.SetValue(surface, (float)typeof(ClassicSurface).GetField("_settingsMaxScroll", Any)!.GetValue(surface)!);
            frame($"rows-{language}-{w}x{h}-end");
            for (int at = 90; language == "en" && at <= 126; at += 6) { scroll.SetValue(surface, at * h / 810f); frame($"rows-{w}x{h}-by-{at}"); }   // (the first heading on its way out)
            scroll.SetValue(surface, 0f);
        }
        UiLocale.Select("en"); window.Width = 1440; window.Height = 810;
        // Vibration: one row, its list has Off and the strengths
        Check(surface.GetSetting("arena:rumble") == "100", "Vibration shows its strength");
        surface.OpenArenaSettings();
        int vibration = Array.FindIndex((Setting[])typeof(ClassicSurface).GetField("_settings", Any)!.GetValue(surface)!, r => r.Key == "arena:rumble");
        var listAt = typeof(ClassicSurface).GetField("_settingsScroll", Any)!; listAt.SetValue(surface, (float)typeof(ClassicSurface).GetField("_settingsMaxScroll", Any)!.GetValue(surface)!);
        frame("vibration-shut"); surface.Activate($"set:{vibration}:dd"); frame("vibration-open"); frame("vibration-open");
        Check(hits.Count(h => h.Id.StartsWith($"set:{vibration}:opt:")) == 5, "a press on Vibration opens its list");
        foreach (var (w, h) in new[] { (960, 540), (800, 1000), (1920, 1080) })
        {
            window.Width = w; window.Height = h; frame("vibration-open"); frame($"vibration-open-{w}x{h}");
            Check(hits.Where(x => x.Id.StartsWith($"set:{vibration}:opt:")).All(x => x.R.Top >= (float)typeof(ClassicSurface).GetField("_settingsViewTop", Any)!.GetValue(surface)! - 5), $"the whole list is under the page's head, {w}x{h}");
        }
        window.Width = 1440; window.Height = 810; frame("vibration-open");
        surface.ChangeSetting("arena:record_local", "false"); surface.ChangeSetting("arena:stage_bg", "black"); surface.ChangeSetting("arena:trigger_threshold", "14"); surface.ChangeSetting("arena:trigger_threshold", "14");
        Check(sent.SequenceEqual(["record_local=False", "stage_bg=black", "trigger_threshold=14"]), "a change is sent once, with its kind of value: " + string.Join(" ", sent));
        Check(surface.GetSetting("arena:trigger_threshold") == "14", "and shows at once");
        sent.Clear(); surface.Activate($"set:{vibration}:opt:1"); Check(sent.SequenceEqual(["rumble_strength=50"]), "a strength is sent: " + string.Join(" ", sent));
        sent.Clear(); surface.ChangeSetting("arena:rumble", "off"); Check(sent.SequenceEqual(["rumble=False"]) && surface.GetSetting("arena:rumble") == "off", "Off is sent as the switch, the strength is kept");
        sent.Clear(); surface.ChangeSetting("arena:rumble", "150"); Check(sent.SequenceEqual(["rumble_strength=150", "rumble=True"]), "a strength after Off turns it on: " + string.Join(" ", sent));
        surface.ArenaRowsRead(Read(newer.Replace("\"value\":100,\"min\":0,\"max\":200", "\"value\":85,\"min\":0,\"max\":200")));
        Check(surface.GetSetting("arena:rumble") == "85", "a strength set in SSBU Arena's window stays"); surface.ArenaRowsRead(Read(newer));
        surface.ChangeSetting("arena:record_local", "false"); surface.ChangeSetting("arena:trigger_threshold", "14"); sent.Clear();
        surface.ReloadSettingsIfChanged(); surface.Navigate("play"); surface.Navigate("settings");
        Check(surface.GetSetting("arena:trigger_threshold") == "14", "the rows keep their values when OpenSmash's files are read again");
        surface.Arena.State.GetType().GetProperty("GameRunning", Any)!.SetValue(surface.Arena.State, true); sent.Clear();
        surface.ChangeSetting("arena:record_local", "true");
        Check(sent.Count == 0 && surface.GetSetting("arena:record_local") == "false", "nothing changes while SSBU Arena's game runs");
        surface.Arena.State.GetType().GetProperty("GameRunning", Any)!.SetValue(surface.Arena.State, false);
        surface.ArenaRowsRead(Read(recorded.Replace("\"id\":\"invert_ly\",\"label\":\"Invert left stick (vertical)\",\"type\":\"bool\",\"value\":false", "\"id\":\"invert_ly\",\"label\":\"Invert left stick (vertical)\",\"type\":\"bool\",\"value\":true")));
        Check(Keys().Contains("arena:invert_ly") && !Keys().Contains("arena:invert_lx"), "a rare setting is listed where it was changed before");
        surface.OpenArenaSettings(); Check(surface.CurrentView == "settings" && !surface.HasPrompt, "an error's Settings button opens this page");
        surface.ArenaRowChanged -= Sent; surface.ArenaRowsRead(null);
        Check(Keys().SequenceEqual(["arena_about", "arena_logs", "arena_remove"]), "no list read: its version and Remove");
    }

    static byte[] Pixels(Avalonia.Media.Imaging.Bitmap frame, System.Drawing.RectangleF at)
    {
        int w = (int)at.Width, h = (int)at.Height; var all = new byte[w * h * 4];
        var hold = System.Runtime.InteropServices.GCHandle.Alloc(all, System.Runtime.InteropServices.GCHandleType.Pinned);
        try { frame.CopyPixels(new Avalonia.PixelRect((int)at.X, (int)at.Y, w, h), hold.AddrOfPinnedObject(), all.Length, w * 4); } finally { hold.Free(); }
        return all;
    }

    public static void Run(string root, string? screenshotDir)
    {
        string? shots = screenshotDir == null ? null : Directory.CreateDirectory(Path.Combine(screenshotDir, "arena")).FullName;
        var window = new MainWindow([], root, enableBackgroundActions: false);
        window.Show(); window.Width = 1440; window.Height = 810;
        var surface = window.Surface; surface.FrozenTime = 10;
        var hits = (List<(string Id, System.Drawing.RectangleF R)>)typeof(ClassicSurface).GetField("_hits", Any)!.GetValue(surface)!;
        string Asked() => typeof(ClassicSurface).GetField("_modalShown", Any)!.GetValue(surface) is { } m ? m.GetType().GetField("Title")!.GetValue(m) + " / " + m.GetType().GetField("Body")!.GetValue(m) : "nothing";
        void Frame(string name)
        {
            surface.FrozenTime += 5; surface.InvalidateVisual();
            using var frame = window.CaptureRenderedFrame();
            if (shots != null) frame!.Save(Path.Combine(shots, name + ".png"));
        }
        string[] Shown() => hits.Select(h => h.Id).Where(id => id == "play:arena" || id.StartsWith("arena:")).Distinct().ToArray();
        var states = States();
        void Show(string name) { surface.OpenPlayMenu("arena"); surface.Arena.State = states[name]; surface.Arena.PlayBusy = name is "playing" or "starting" or "starting-ticket"; }
        var asked = new List<string>(); surface.ActionRequested += asked.Add;

        surface.ArenaSupported = false; surface.Navigate("play"); Frame("off-windows");
        surface.Activate("play:arena");
        Check(Shown().Length == 0 && asked.Count == 0, "the Ranked card offers nothing and does nothing where SSBU Arena does not run");

        surface.ArenaSupported = true; surface.HdrSupported = true;   // (as on Windows, whatever this test runs on)
        surface.Activate("nav:mods"); asked.Clear(); surface.Activate("nav:play");
        Check(asked.SequenceEqual(["arena:look"]), "opening the Play page looks at SSBU Arena's install again: "+string.Join(",",asked));

        // the main button does what the state asks for, the others keep their own id
        void Buttons(string state, params string[] expected)
        {
            Show(state); Frame("wide-" + state); asked.Clear();
            foreach (var id in Shown()) surface.Activate(id);
            if (state == "installing") { Check(asked.Count == 0 && surface.HasPrompt, "Ranked: an install asks before it is stopped"); surface.Activate("modal:yes"); }
            Check(asked.SequenceEqual(expected), $"Ranked, {state}: {string.Join(" ", asked)}");
        }
        surface.Community.AccountMode = false;
        Buttons("checking"); Buttons("playing");
        Buttons("not-installed", "arena:install"); Buttons("not-installed-full-disk", "arena:install", "arena:folder"); Buttons("incomplete", "arena:install");
        Buttons("installing", "arena:cancel"); Buttons("starting", "arena:cancel"); Buttons("starting-ticket", "arena:cancel");
        Buttons("update-available", "arena:update", "arena:play"); Buttons("update-required", "arena:update", "arena:offline");
        Buttons("error-update", "arena:retry", "arena:offline", "arena:logs", "arena:details");
        Buttons("ready", "arena:play", "arena:offline");
        Buttons("shaders-needed", "arena:shaders"); Buttons("shaders-stopped", "arena:shaders"); Buttons("shaders-running", "arena:cancel"); Buttons("shaders-running-end", "arena:cancel");
        Buttons("shaders-ready", "arena:play", "arena:offline"); Buttons("shaders-failed", "arena:play", "arena:offline", "arena:shaders");
        Buttons("shaders-needed-update", "arena:update", "arena:shaders");
        Check(states["shaders-running"].Progress is { Percent: 41.0, EtaSeconds: 520 }, "the shaders' percent does not go back and their time does not rise: " + states["shaders-running"]);
        Buttons("error-sign-in", "arena:signin", "arena:offline", "arena:logs", "arena:details");
        Buttons("error-disk-space", "arena:retry", "arena:details");
        // the two choices that stay in the launcher
        surface.Community.HasApp = true; Show("ready"); Frame("wide-ready-leaderboard");
        Check(hits.Any(h => h.Id == "play:arena:board") && hits.Any(h => h.Id == "play:arena:settings"), "Ranked, ready: the leaderboard and the settings are there too");
        surface.Activate("play:arena:settings"); Check(surface.CurrentView == "settings", "Ranked's Settings opens Settings"); surface.Navigate("play");
        surface.Community.HasApp = false; asked.Clear();
        surface.Community.AccountMode = true;
        Buttons("ready", "arena:signin", "arena:offline"); Buttons("update-available", "arena:update", "arena:signin");
        // signed in without a picture: only the name, the same whatever panel the pointer passes; where it does not fit, the plain disc
        surface.Community.Me = new OpenSmash.Core.Profile { Username = "Player", Tag = "0007" };
        surface.Navigate("play"); if (hits.Any(h => h.Id == "play:back")) surface.Activate("play:back"); Frame("header"); Frame("header"); byte[]? plain = null;
        foreach (string panel in new[] { "play:open:vanilla", "play:open:hdr", "play:open:arena" })
        {
            var at = hits.First(h => h.Id == panel).R; window.MouseMove(new Avalonia.Point(at.X + at.Width / 2, at.Y + at.Height / 2)); Frame("header-" + panel[10..]);
            var chip = hits.First(h => h.Id == "nav:profile").R; using var frame = window.CaptureRenderedFrame();
            var seen = Pixels(frame!, chip); Check(plain == null || plain.AsSpan().SequenceEqual(seen), "the name at the top looks the same with the pointer on " + panel); plain ??= seen;
        }
        // the longest name with six numbers behind it: whole, and beside the pages' names, at every width of the window
        surface.Community.Me = new OpenSmash.Core.Profile { Username = "MWMWMWMWMWMWMWMW", Tag = "123456" };
        foreach (string language in new[] { "en", "de", "fr", "ja" })
        {
            UiLocale.Select(language);
            foreach (int w in new[] { 900, 1040, 1280, 1440, 1920 })
            {
                window.Width = w; window.Height = w * 9 / 16; Frame($"header-long-{language}-{w}"); var name = hits.First(h => h.Id == "nav:profile").R; var last = hits.First(h => h.Id == "nav:settings").R;
                Check(name.X >= last.Right - 16 && name.Right <= w, $"{language}, {w} wide: a name of 16 letters and 6 numbers stays beside Settings and in the window ({last.Right:0} / {name.X:0})");
                if (w >= 1280) Check(name.Width > 120, $"{language}, {w} wide: the whole name is there");
            }
        }
        UiLocale.Select("en"); surface.Community.Me = new OpenSmash.Core.Profile { Username = "Player", Tag = "0007" };
        window.Width = 900; window.Height = 560; Frame("header-narrow"); Check(hits.Any(h => h.Id == "nav:profile" && h.R.Width >= 30), "a narrow window still opens the profile from the top"); window.Width = 1440; window.Height = 810;
        surface.Community.Me = null;
        surface.Community.AccountMode = false;
        surface.GameRunning = true; Buttons("ready"); surface.GameRunning = false;
        Show("ready"); surface.Arena.PlayBusy = true; Frame("wide-window-open"); asked.Clear(); foreach (var id in Shown()) surface.Activate(id);
        Check(asked.Count == 0, "Ranked: no second start while SSBU Arena's window is open");

        // every size of the window: the main button is there and no two buttons overlap, in English and in the longest languages
        foreach (var language in new[] { "en", "de", "fr", "ja" })
        {
            UiLocale.Select(language);
            foreach (var (w, h) in new[] { (1440, 810), (1280, 720), (960, 540), (960, 1040), (800, 1000) })
            {
                window.Width = w; window.Height = h;
                foreach (var name in states.Keys)
                {
                    Show(name); Frame($"{language}-{w}x{h}-{name}");
                    var card = hits.Where(x => x.Id == "play:arena" || x.Id.StartsWith("arena:")).ToArray();
                    bool apart = card.All(a => a.R.Left >= 0 && a.R.Right <= w && a.R.Bottom <= h && card.All(b => a.Id == b.Id || !a.R.IntersectsWith(b.R)));
                    if (!apart || (name is not ("checking" or "playing") && !card.Any(x => x.Id == "play:arena"))) Check(false, $"Ranked buttons, {language} {w}x{h} {name}");
                }
            }
        }
        Check(true, "Ranked buttons fit every window size in English, German, French and Japanese");
        UiLocale.Select("en"); window.Width = 1440; window.Height = 810;

        // the window's side, with a hand-off that finds no install (nothing of this PC's SSBU Arena is asked)
        surface.ActionRequested -= asked.Add;
        var arena = new ArenaHandoff(root, new ArenaOptions { InstallPathFile = Path.Combine(root, "no_install_path.txt"), CacheDir = Path.Combine(root, "arena_cache"), Windows = true });
        window.ArenaAttach(root, arena);
        void Now(string name) => typeof(MainWindow).GetMethod("ArenaShow", Any)!.Invoke(window, [states[name]]);
        Now("ready"); surface.GameRunning = true;
        window.ArenaAction("arena:play").GetAwaiter().GetResult();
        Check(surface.Arena.Note == "Close OpenSmash's game to play SSBU Arena." && !arena.PlayBusy, "SSBU Arena does not start while OpenSmash's game runs");
        surface.GameRunning = false;
        Now("playing");
        Check(!window.IsVisible && surface.Arena.Note == "", "the launcher is hidden while SSBU Arena's game runs");
        Now("ready");
        Check(window.IsVisible, "the launcher comes back when SSBU Arena's game closes");
        Now("starting");
        Check((bool)typeof(MainWindow).GetMethod("ArenaInTheWay", Any)!.Invoke(window, null)! && surface.HasPrompt, "OpenSmash's game does not start while SSBU Arena starts");
        surface.Activate("modal:no");
        Now("installing"); Now("ready");
        Check(surface.Arena.Note == "SSBU Arena is installed.", "the end of an install is said on the card");

        // the shaders follow by themselves, once; stopped by hand they wait for the button
        var lookedFor = typeof(MainWindow).GetField("_arenaFollows", Any)!; var stay = typeof(MainWindow).GetField("_arenaShadersStay", Any)!;
        int runs = 0; void Runs(object? _, ArenaState s) { if (s.Kind == ArenaStateKind.Error) runs++; }   // (no SSBU Arena here: the action begins and ends with an error)
        arena.StateChanged += Runs;
        void Follow(string name, int more, string what)
        {
            runs = 0; typeof(ArenaHandoff).GetField("state", Any)!.SetValue(arena, states[name]); Now(name); window.ArenaShadersFollow();
            for (var until = DateTime.UtcNow.AddSeconds(more > 0 ? 20 : .3); runs < Math.Max(1, more) && DateTime.UtcNow < until; Thread.Sleep(10)) Dispatcher.UIThread.RunJobs();
            for (var until = DateTime.UtcNow.AddSeconds(5); arena.Busy && DateTime.UtcNow < until; Thread.Sleep(10)) Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs();
            Check(runs == more, $"shaders: {what} ({runs})");
        }
        Follow("shaders-needed", 0, "nothing before the opening's own update had its turn"); lookedFor.SetValue(window, true);
        Follow("shaders-ready", 0, "ready: nothing begins"); Follow("shaders-failed", 0, "failed twice: nothing begins, it can be played");
        surface.GameRunning = true; Follow("shaders-needed", 0, "nothing while OpenSmash's game runs"); surface.GameRunning = false;
        Follow("shaders-needed", 1, "needed: they are prepared by themselves"); Follow("shaders-needed", 0, "after an end without a word they wait for the button");
        stay.SetValue(window, false); lookedFor.SetValue(window, false); arena.StateChanged -= Runs; if (surface.HasPrompt) surface.Activate("modal:yes");

        // the forced update of the opening: begun once by itself; one that cannot be downloaded leaves the game to play offline
        void Is(ArenaState s) => typeof(ArenaHandoff).GetField("state", Any)!.SetValue(arena, s);
        void Opening() => typeof(MainWindow).GetField("_arenaOpened", Any)!.SetValue(window, false);
        bool Ends(Task t) { for (var until = DateTime.UtcNow.AddSeconds(20); !t.IsCompleted && DateTime.UtcNow < until; Thread.Sleep(10)) Dispatcher.UIThread.RunJobs(); Dispatcher.UIThread.RunJobs(); return t.IsCompletedSuccessfully; }
        string?[] set = ["OPENSMASH_UPDATE", "OPENSMASH_FORCED_UPDATE", "OPENSMASH_ARENA_RELEASE_DIR"], were = set.Select(n => Environment.GetEnvironmentVariable(n!)).ToArray();
        try
        {
            Environment.SetEnvironmentVariable(set[0]!, null); Environment.SetEnvironmentVariable(set[1]!, null);
            Environment.SetEnvironmentVariable(set[2]!, Path.Combine(root, "no_release"));   // (never GitHub)
            foreach (var name in new[] { "ready", "not-installed", "incomplete" })
            {
                Opening(); Is(states[name]);
                Check(Ends(window.ArenaForcedUpdate()) && arena.State == states[name], $"opening, {name}: nothing of SSBU Arena begins by itself");
            }
            Is(states["update-required"]); window.ArenaForcedUpdate().GetAwaiter().GetResult();
            Check(arena.State == states["update-required"], "opening: only once for each");
            Opening(); Environment.SetEnvironmentVariable(set[0]!, "off"); window.ArenaForcedUpdate().GetAwaiter().GetResult(); Environment.SetEnvironmentVariable(set[0]!, null);
            Check(arena.State == states["update-required"], "opening: updates switched off, none of SSBU Arena's either");
            Opening(); surface.OperationRunning = true; var waits = window.ArenaForcedUpdate(); Ends(Task.Delay(300));
            Check(!waits.IsCompleted && arena.State == states["update-required"], "opening: SSBU Arena's update waits for OpenSmash's");
            surface.OperationRunning = false;
            Check(Ends(waits) && arena.State is { Kind: ArenaStateKind.Error, ErrorName: "download_failed", Operation: "update", PlaysOffline: true }, $"opening: it begins by itself, and without a connection the installed game stays ({arena.State})");
        }
        finally { for (int i = 0; i < set.Length; i++) Environment.SetEnvironmentVariable(set[i]!, were[i]); surface.OperationRunning = false; Is(states["ready"]); }

        // Settings > SSBU Arena: there only while it is installed or being set up
        var tabs = () => ((Array)typeof(ClassicSurface).GetField("_settingsTabs", Any)!.GetValue(surface)!).Cast<object>()
            .Select(t => (Name: (string)t.GetType().GetField("Name", Any)!.GetValue(t)!, Keys: (string[])t.GetType().GetField("SettingKeys", Any)!.GetValue(t)!)).ToArray();
        void Tab(string state, params string[] rows)
        {
            Now(state);
            var tab = tabs().FirstOrDefault(t => t.Name == "SSBU Arena");
            Check((tab.Keys ?? []).SequenceEqual(rows), $"Settings > SSBU Arena, {state}: {string.Join(" ", rows)}");
        }
        surface.Navigate("settings");
        Tab("not-installed");
        Tab("installing", "arena_progress", "arena_cancel");
        Tab("update-available", "arena_about", "arena_update", "arena_logs", "arena_remove");
        Tab("ready", "arena_about", "arena_logs", "arena_remove");
        Check(tabs()[Array.FindIndex(tabs(), t => t.Name == "SSBU Arena") - 1].Name == "Controls", "Settings > SSBU Arena comes after Controls");
        foreach (var (language, w, h) in new[] { ("en", 1440, 810), ("en", 800, 1000), ("de", 960, 540) })
            foreach (var state in new[] { "update-available", "installing" })
            {
                UiLocale.Select(language); window.Width = w; window.Height = h; Now(state);
                surface.Activate("tab:" + Array.FindIndex(tabs(), t => t.Name == "SSBU Arena"));
                Frame($"settings-{language}-{w}x{h}-{state}"); Frame($"settings-{language}-{w}x{h}-{state}");   // (the second: without the flash of a new selection)
                asked.Clear(); surface.ActionRequested += asked.Add;
                foreach (var id in hits.Select(x => x.Id).Where(id => id.StartsWith("set:") && id.Split(':').Length == 2).ToArray()) surface.Activate(id);
                if (state == "installing") { Check(asked.Count == 0 && surface.HasPrompt, "Settings > SSBU Arena: Stop the setup asks first"); surface.Activate("modal:yes"); }
                surface.ActionRequested -= asked.Add;
                Check(asked.SequenceEqual(state == "installing" ? ["arena:cancel"] : ["arena:update", "arena:logfolder", "arena:remove"]), $"Settings > SSBU Arena, {language} {w}x{h} {state}: {string.Join(" ", asked)}");
                if (surface.HasPrompt) surface.Activate("modal:no");
            }
        Rows(window, surface, Now, Frame, hits, tabs);
        UiLocale.Select("en"); window.Width = 1440; window.Height = 810; surface.Navigate("play"); surface.Navigate("settings"); Frame("settings-tiles"); Frame("settings-tiles");
        Check(hits.Any(x => x.Id == "tab:" + Array.FindIndex(tabs(), t => t.Name == "SSBU Arena")), "Settings has a tile for SSBU Arena");
        Now("not-installed");
        Check(!tabs().Any(t => t.Name == "SSBU Arena"), "removed: its tab goes and Settings stays open");
        Frame("settings-removed");
        UiLocale.Select("en"); window.Width = 1440; window.Height = 810;
        bool? kept = null; string folders = ArenaText.Removal("These folders go:", [@"D:\Games\SSBU Arena"], null, [@"D:\Games\mods"], UiLocale.Text);
        surface.ArenaAskRemove(folders, keep => kept = keep); Frame("settings-remove"); surface.Activate("modal:no");
        Check(kept == null && !surface.HasPrompt, "Remove, Cancel: nothing is removed");
        surface.ArenaAskRemove(folders, keep => kept = keep); surface.Activate("modal:yes");
        Check(kept == true, "Remove, Keep saves: the saves stay");
        kept = null; surface.ArenaAskRemove(folders, keep => kept = keep); surface.Activate("modal:mid"); Frame("settings-remove-everything");
        Check(kept == null && surface.HasPrompt, "Remove everything asks once more");
        string on = Asked(); surface.Activate("modal:yes"); Check(kept == false, $"Remove everything, confirmed (answered: {on}; {kept})");
        // (a message that comes under an open question, as SSBU Arena's answer to something else)
        surface.Navigate("settings"); kept = null; surface.ArenaAskRemove(folders, keep => kept = keep);
        surface.Alert("SSBU Arena", "First"); surface.Alert("SSBU Arena", "Second"); surface.Activate("modal:yes");
        Check(kept == true && Asked().EndsWith("First"), "a message does not take the place of a question: it comes after the answer");
        surface.Activate("modal:yes"); Check(Asked().EndsWith("Second"), "and the next one after it"); surface.Activate("modal:yes"); Check(!surface.HasPrompt, "then nothing is left");
        string answer = Project.ConfigFile(root, "online_rooms_relay.txt"); string? given = File.Exists(answer) ? File.ReadAllText(answer) : null;   // (an earlier check of this folder may have answered)
        File.Delete(answer); var shared = surface.ArenaSharedValues();
        Check(shared.Keys.Order().SequenceEqual(["net_ping", "region", "reports"]), "only region, ping and crash reports are sent to SSBU Arena before the message about rooms is answered: " + string.Join(" ", shared.Keys));
        File.WriteAllText(answer, "off"); Check(surface.ArenaSharedValues().ContainsKey("rooms_relay"), "answered: the choice about rooms is sent to SSBU Arena too");
        if (given == null) File.Delete(answer); else File.WriteAllText(answer, given);
        string? changed = null; surface.ArenaSharedChanged += key => changed = key;
        string ping = surface.GetSetting("net_ping"); surface.ChangeSetting("net_ping", ping == "0" ? "1" : "0");
        Check(changed == "net_ping", "a changed ping is sent to SSBU Arena"); surface.ChangeSetting("net_ping", ping);
        changed = null;
        foreach (var (key, value) in new[] { ("volume", "55"), ("window", "borderless"), ("window_size", "1920x1080"), ("aspect", "auto"), ("overlay", "0"), ("keyboard_player", "2"), ("complete_save", "off"), ("hide_cursor", "0") })
        { string own = surface.GetSetting(key); surface.ChangeSetting(key, value); surface.ChangeSetting(key, own); Check(changed == null, "SSBU Arena's own " + key + " is left alone when OpenSmash's changes"); }
        window.Close();
        surface.ArenaSupported = ArenaEdition.Here;
    }
}
