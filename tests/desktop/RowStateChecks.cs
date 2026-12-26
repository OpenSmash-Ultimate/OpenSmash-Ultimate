using System.Drawing;
using Avalonia.Headless;
using Avalonia.Input;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// Rows of Settings that depend on another one: grey while they do nothing, passed over by the arrows, their value kept, and the
// help bar says why while the mouse is on them. Everything is looked at before the first fault is reported (--row-states runs only this).
static class RowStateChecks
{
    static readonly List<string> Failed = [];
    static void Check(bool ok, string message, string found = "") { Console.WriteLine((ok ? "PASS " : "FAIL ") + message + (ok || found == "" ? "" : "   (" + found + ")")); if (!ok) Failed.Add(message); }

    static bool On(OptionEdgeChecks.Place p, string key) => (bool)p.Call("SettingOn", p.Row(key))!;
    static string[] Listed(OptionEdgeChecks.Place p) => ((Array)p.Call("GetVisibleSettings")!).Cast<object>().Select(r => (string)r.GetType().GetField("Key")!.GetValue(r)!).ToArray();
    static string Selected(OptionEdgeChecks.Place p) => Listed(p).ElementAtOrDefault((int)p.Get("_sel")) ?? "";
    // The mouse on a row's name, and what the help bar says then.
    static string Point(OptionEdgeChecks.Place p, string key)
    {
        var at = ((List<(string Key, RectangleF Name, RectangleF Control)>)p.Get("_settingRowRects")).FirstOrDefault(r => r.Key == key).Name;
        if (at.IsEmpty) return "not on the page";
        double scale = (double)p.Get("_pixelScale");
        p.Window.MouseMove(new(640, 700), RawInputModifiers.None);   // (one that is there already would not move)
        p.Window.MouseMove(new((at.X + at.Width / 2) / scale, (at.Y + at.Height / 2) / scale), RawInputModifiers.None); p.Frame(); p.Frame();
        return (string)p.Get("_help");
    }
    static void Click(OptionEdgeChecks.Place p, string key, bool control = true)
    {
        var row = ((List<(string Key, RectangleF Name, RectangleF Control)>)p.Get("_settingRowRects")).First(r => r.Key == key); var at = control ? row.Control : row.Name; double scale = (double)p.Get("_pixelScale");
        var to = new Avalonia.Point((at.X + at.Width * .75) / scale, (at.Y + at.Height / 2) / scale);
        p.Window.MouseMove(to, RawInputModifiers.None); p.Window.MouseDown(to, MouseButton.Left, RawInputModifiers.None); p.Window.MouseUp(to, MouseButton.Left, RawInputModifiers.None); p.Frame();
    }
    // Every row the arrows stop at on the open page, from the categories in and once round.
    static string[] Stops(OptionEdgeChecks.Place p, string tab)
    {
        p.Tab(tab); p.S.Focus(); if (!p.S.InColumn) p.Press(PhysicalKey.ArrowLeft);
        p.Press(PhysicalKey.ArrowRight); for (int i = 0; i < 14; i++) p.Press(PhysicalKey.ArrowUp); var seen = new List<string>();
        for (int i = 0; i < 14; i++) { if (!seen.Contains(Selected(p))) seen.Add(Selected(p)); p.Press(PhysicalKey.ArrowDown); }
        return [.. seen];
    }
    // The row is grey: no stop for the arrows, a click changes nothing, the reason is told, and in every language.
    static void Grey(OptionEdgeChecks.Place p, string tab, string key, string why)
    {
        var stops = Stops(p, tab); p.Tab(tab == "Game" ? "Online" : "Game"); ((System.Collections.IDictionary)p.Get("_rowLast")).Clear(); p.Tab(tab);   // (from its top: the row the arrows ended on may have it out of view)
        string was = p[key]; string said = Point(p, key); Click(p, key);
        Check(!On(p, key) && Listed(p).Contains(key) && !stops.Contains(key), $"{key}: grey, and the arrows pass over it", string.Join(" ", stops));
        Check(p[key] == was && p.Get("_openDropdownKey") == null, $"{key}: a click on it does nothing");
        Check(said == why && why != "", $"{key}: the help bar says why", said);
        foreach (string language in UiLocale.Codes.Where(c => c is not ("en" or "auto")))
        { UiLocale.Select(language); if (UiLocale.Text(why) == why) Check(false, $"{key}: its reason in {language}"); }
        UiLocale.Select("en");
    }

    public static void Run(string temporary)
    {
        Environment.SetEnvironmentVariable("SSBU_UI_LANGUAGE", null); Failed.Clear();
        foreach (var part in new Action<string>[] { Reasons, WindowSize, Fighters, Reports, Aspect, Fps, Region, Systems, Last })
            try { part(temporary); } catch (Exception e) { Check(false, part.Method.Name + " ended early", (e.InnerException ?? e).ToString()); }
        UiLocale.Select("en");
        if (Failed.Count > 0) throw new Exception($"FAIL {Failed.Count} of the rows that depend on another one:\n" + string.Join("\n", Failed));
    }

    // The rows that were grey before: now they say why.
    static void Reasons(string temporary)
    {
        using var p = new OptionEdgeChecks.Place(temporary, "why"); p.S.ChangeSetting("lobby", "offline");
        p.Tab("Online"); Point(p, "net_ping"); p.Shot("offline");
        foreach (string key in new[] { "name", "net_ping", "online_delay" }) Grey(p, "Online", key, "Not used offline.");
        p.S.GameRunning = true; p.Tab("Game"); Check(Point(p, "game_files") == "Close the game first.", "game_files: grey while the game runs, and says so", Point(p, "game_files")); p.S.GameRunning = false;
        p.Tab("Online"); Point(p, "net_ping"); p.Press(PhysicalKey.ArrowUp); Check((string)p.Get("_help") != "Not used offline.", "the words go with the mouse: not while the keys are used", (string)p.Get("_help"));
        p.S.ChangeSetting("lobby", "auto"); p.Tab("Online"); Check(On(p, "net_ping") && Point(p, "net_ping") != "Not used offline.", "online again: none of it");
    }

    static void WindowSize(string temporary)
    {
        using var p = new OptionEdgeChecks.Place(temporary, "size", ("display.ini", "window = borderless\nwidth = 1600\nheight = 900\n"));
        p.Tab("Display & Graphics"); Point(p, "window_size"); p.Shot("window-size");
        Grey(p, "Display & Graphics", "window_size", "Only in windowed mode.");
        p.S.ChangeSetting("window", "fullscreen"); Check(!On(p, "window_size"), "window_size: grey in fullscreen too");
        p.S.ChangeSetting("window", "windowed"); Check(On(p, "window_size") && p["window_size"] == "1600x900" && Stops(p, "Display & Graphics").Contains("window_size"), "window_size: windowed, it is there again with its value");
        p.Outside("display.ini", "window = Banana\n"); p.S.ReloadSettingsIfChanged(); Check(On(p, "window_size"), "window_size: a mode the game does not know is windowed to it");
        p.Outside("display.ini", ""); p.S.ReloadSettingsIfChanged(); Check(On(p, "window_size") == (SettingDefaults.Of("window") == "windowed"), "window_size: with no mode in the file, by the game's default");
    }

    static void Fighters(string temporary)
    {
        using var p = new OptionEdgeChecks.Place(temporary, "fighters", ("unlock_fighters.txt", "off\n"));
        p.Tab("Game"); Point(p, "unlock_fighters"); p.Shot("fighters");
        Grey(p, "Game", "unlock_fighters", "Complete save already unlocks them.");
        p.S.ChangeSetting("complete_save", "off"); Check(On(p, "unlock_fighters") && p["unlock_fighters"] == "off" && Stops(p, "Game").Contains("unlock_fighters"), "unlock_fighters: without Complete save it is there again with its value");
        p.S.ChangeSetting("complete_save", "on"); Check(!On(p, "unlock_fighters") && p.Text("unlock_fighters.txt") == "off\n", "unlock_fighters: its file is not touched");
    }

    static void Reports(string temporary)
    {
        using var p = new OptionEdgeChecks.Place(temporary, "reports", ("crash_reports.txt", "off\n"));
        Check(!SetupReport.Enabled(p.Root) && SetupReport.SettingOn(p.Root), "setup_reports: with crash reports off none are sent, whatever it says itself");
        p.Tab("Privacy"); Point(p, "setup_reports"); p.Shot("reports");
        Grey(p, "Privacy", "setup_reports", "Only with crash reports on.");
        Check(p.Text("setup_reports.txt") == "", "setup_reports: its file is not made");
        p.S.ChangeSetting("reports", "on"); Check(On(p, "setup_reports") && p["setup_reports"] == "on" && SetupReport.Enabled(p.Root) && Stops(p, "Privacy").Contains("setup_reports"), "setup_reports: with crash reports on it is there again with its value");
        p.Tab("Privacy"); string said = Point(p, "reports"); p.Shot("reports-signed-out"); Check(said == "Only sent while you are signed in.", "reports: signed out, the help bar says that none are sent", said);
        p.S.Community.AccountMode = true; p.S.Community.Me = new Profile { Username = "synthetic" }; said = Point(p, "reports"); Check(said == "", "reports: signed in, nothing needs saying", said);
    }

    // The game holds online matches at 16:9 unless its experimental switch is on (runtime/gpu_display.c display_aspect_take).
    static void Aspect(string temporary)
    {
        using var p = new OptionEdgeChecks.Place(temporary, "aspect", ("display.ini", "aspect = 21:9\n"));
        if (!Listed(p).Contains("aspect")) return;   // (macOS)
        p.Tab("Display & Graphics"); string said = Point(p, "aspect"); p.Shot("aspect"); Check(said == "Online matches are always 16:9.", "aspect: the help bar says that online matches are 16:9", said);
        foreach (string language in UiLocale.Codes.Where(c => c is not ("en" or "auto"))) { UiLocale.Select(language); if (UiLocale.Text(said) == said) Check(false, "aspect: its help line in " + language); }
        UiLocale.Select("en"); p.Outside("display.ini", "aspect = 21:9\nexperimental_ultrawide_online = 1\n"); p.S.ReloadSettingsIfChanged();
        said = Point(p, "aspect"); Check(said == "", "aspect: not where the game's Ultrawide online is on", said);
    }

    // How much of the frame rate is shown: off for a new player, an older file's own value kept.
    static void Fps(string temporary)
    {
        using var p = new OptionEdgeChecks.Place(temporary, "fps"); p.Tab("Display & Graphics"); p.Shot("fps-off");
        Check(p["overlay"] == "1" && p.Shown("overlay") == "FPS" && p.Text("display.ini") == "", "overlay: the frame rate for a new player, and nothing is written", p.Shown("overlay"));
        Check(p.Values("overlay").SequenceEqual(["0", "1", "2"]) && p.Labels("overlay").SequenceEqual(["Off", "FPS", "Details"]), "overlay: Off, FPS and Details", string.Join(" ", p.Labels("overlay")));
        p.Outside("display.ini", "overlay = 1\n"); p.S.ReloadSettingsIfChanged(); p.Tab("Display & Graphics"); p.S.Navigate("play"); p.S.ValidateSettingsForPlay();
        Check(p.Shown("overlay") == "FPS" && p.Text("display.ini") == "overlay = 1\n", "overlay: on in an older file is FPS, and stays there", p.Shown("overlay"));
        p.S.Navigate("settings"); p.Tab("Display & Graphics"); p.S.Focus(); p.Press(PhysicalKey.ArrowRight); for (int i = 0; i < 14 && Selected(p) != "overlay"; i++) p.Press(PhysicalKey.ArrowDown);
        p.Press(PhysicalKey.Enter); p.Press(PhysicalKey.ArrowRight); Check(p.Text("display.ini") == "overlay = 1\n", "overlay: nothing is written while it is held"); p.Shot("fps-held"); p.Press(PhysicalKey.Enter);
        Check(p.Text("display.ini") == "overlay = 2\n" && p.Shown("overlay") == "Details", "overlay: confirm, right, confirm is Details", p.Text("display.ini")); p.Shot("fps-details");
        foreach (string language in UiLocale.Codes.Where(c => c is not ("en" or "auto"))) { UiLocale.Select(language); p.Frame(); p.Shot("fps-details-" + language); if (UiLocale.Text("Details") == "Details" && language != "de") Check(false, "overlay: Details in " + language); }
        UiLocale.Select("en");
    }

    // Closest is the state with no region chosen: the one measured, named beside it once it is known.
    static void Region(string temporary)
    {
        using var p = new OptionEdgeChecks.Place(temporary, "region"); p.Tab("Online"); int measured = 0; p.S.RegionChangedRequested += () => measured++;
        Check(p.Values("region")[0] == "auto" && p.Labels("region")[0] == "Closest" && p["region"] == "auto" && p.Shown("region") == "Closest" && p.Text("server_region.txt") == "", "region: with none chosen the row is on Closest, its first choice", p.Shown("region"));
        p.Outside("server_region_auto.txt", "na-east 24 1700000000\n"); p.S.RegionMeasured(); p.Frame(); Check(p.Shown("region") == "Closest (North America East)", "region: measured, its name is beside it", p.Shown("region")); p.Shot("region-closest");
        foreach (string language in UiLocale.Codes.Where(c => c is not ("en" or "auto"))) { UiLocale.Select(language); p.Frame(); p.Shot("region-closest-" + language); Check(UiLocale.Text("Closest") != "Closest" && p.Shown("region") == UiLocale.Format("Closest ({0})", UiLocale.Text("North America East")) && p.Shown("region") != "Closest (North America East)", "region: Closest in " + language, p.Shown("region")); }
        UiLocale.Select("en");
        p.S.ChangeSetting("region", "sa"); Check(p.Shown("region") == "South America" && ServerRegion.Current(p.Root).Id == "sa" && p.S.ArenaSharedValues()["region"] == "sa", "region: one that is picked is played on", p.Shown("region"));
        p.OpenRow("region"); p.Shot("region-list"); p.Press(PhysicalKey.Escape); measured = 0;
        p.S.ChangeSetting("region", "auto"); Check(p.Text("server_region.txt").Trim() == "auto" && ServerRegion.Current(p.Root).Id == "na-east" && measured == 1 && p.Shown("region") == "Closest (North America East)", "region: Closest goes back to the measured one, and it is measured again", p.Text("server_region.txt") + p.Shown("region"));
        Check(p.S.ArenaSharedValues()["region"] == "na-east", "region: SSBU Arena is told the measured one, as before", p.S.ArenaSharedValues()["region"]);
        p.Open(); Check(p["region"] == "auto", "region: Closest is there after a restart", p["region"]);
    }

    // The graphics rows the game of each system uses (runtime/gpu_menu.c lists the same).
    static void Systems(string temporary)
    {
        var here = ClassicSurface.RowsOf; string file = "gpu = warp\nrenderer = direct3d11\nvolume = 40\n";
        try
        {
            foreach (var system in Enum.GetValues<DesktopPlatform>())
            {
                ClassicSurface.RowsOf = system; bool windows = system == DesktopPlatform.Windows;
                using var p = new OptionEdgeChecks.Place(temporary, "on-" + system, ("display.ini", file)); var rows = Listed(p);
                Check(rows.Contains("gpu") == windows && rows.Contains("renderer") == (system != DesktopPlatform.MacOS), $"{system}: Graphics card {(windows ? "listed" : "not listed")}, Renderer {(system != DesktopPlatform.MacOS ? "listed" : "not listed")}", string.Join(" ", rows));
                if (windows) Check(p.Values("renderer").SequenceEqual(["auto", "direct3d11", "vulkan"]) && p.Labels("renderer").Length == p.Values("renderer").Length && p.Shown("renderer") == "Direct3D 11", $"{system}: Renderer's choices", string.Join(" ", p.Values("renderer")) + ", " + p.Shown("renderer"));
                p.Tab("Display & Graphics"); p.Shot("graphics-" + system.ToString().ToLowerInvariant()); var stops = Stops(p, "Display & Graphics"); p.S.Navigate("play"); p.S.ValidateSettingsForPlay();
                Check(p.Text("display.ini") == file && stops.Contains("pacing") && stops.Contains("overlay"), $"{system}: what is not listed stays in the file");
                p.S.ChangeSetting("volume", "50"); Check(p.Text("display.ini") == file.Replace("40", "50"), $"{system}: also when another row is changed", p.Text("display.ini"));
                if (windows) { p.S.ChangeSetting("renderer", "vulkan"); Check(p.Shown("renderer") == "Vulkan" && p.Text("display.ini").Contains("renderer = vulkan"), $"{system}: Vulkan is written"); }
            }
        }
        finally { ClassicSurface.RowsOf = here; }
    }

    // A category comes back on the row used last in it.
    static void Last(string temporary)
    {
        using var p = new OptionEdgeChecks.Place(temporary, "last"); p.Tab("Display & Graphics"); p.S.Focus();
        void Into(string tab) { p.S.Navigate("settings"); p.Tab(tab); p.S.Focus(); p.Press(PhysicalKey.ArrowRight); }
        void DownTo(string key) { for (int i = 0; i < 14 && Selected(p) != key; i++) p.Press(PhysicalKey.ArrowDown); }
        bool Seen(string key) => ((List<(string Key, RectangleF Name, RectangleF Control)>)p.Get("_settingRowRects")).FirstOrDefault(r => r.Key == key).Name is var at && at.Bottom > 0 && at.Bottom < 672 * (double)p.Get("_pixelScale");
        p.Press(PhysicalKey.ArrowRight); Check(Selected(p) == "window", "last row: a category opened for the first time starts at the top", Selected(p));
        DownTo("hide_cursor"); p.Press(PhysicalKey.ArrowLeft); p.Tab("Game"); p.Press(PhysicalKey.ArrowRight); DownTo("volume"); p.Press(PhysicalKey.ArrowLeft);
        Into("Display & Graphics"); p.Frame(); p.Shot("last-row"); Check(Selected(p) == "hide_cursor" && Seen("hide_cursor"), "last row: another category and back, it is there again and in view", Selected(p));
        p.S.Navigate("play"); Into("Game"); Check(Selected(p) == "volume", "last row: also after another page", Selected(p));
        Into("Display & Graphics"); for (int i = 0; i < 14 && Selected(p) != "window_size"; i++) p.Press(PhysicalKey.ArrowUp); p.Press(PhysicalKey.ArrowLeft); p.S.ChangeSetting("window", "borderless"); p.Press(PhysicalKey.ArrowRight);
        Check(Selected(p) == "window", "last row: grey by now, the nearest one", Selected(p));
        p.S.ChangeSetting("window", "windowed"); DownTo("window_size"); p.S.ChangeSetting("window", "borderless"); p.Frame(); Check(Selected(p) == "window", "last row: grey while it is chosen, the nearest one too", Selected(p));
        p.S.ChangeSetting("lobby", "private"); Into("Online"); DownTo("code"); p.Press(PhysicalKey.ArrowLeft); p.S.ChangeSetting("lobby", "offline"); p.Press(PhysicalKey.ArrowRight); Check(Selected(p) == "lobby", "last row: gone by now, the nearest one", Selected(p));
        Into("Controls"); string first = p.S.RemapFocus; p.Press(PhysicalKey.ArrowRight); p.Press(PhysicalKey.ArrowRight); string on = p.S.RemapFocus; p.Press(PhysicalKey.Escape); p.S.Navigate("play"); Into("Controls");
        Check(on != first && p.S.RemapFocus == on, "last row: Controls comes back on its button", first + ", " + on + ", " + p.S.RemapFocus);
        string ini = p.Text("launcher.ini"); p.Open(); p.Tab("Game"); p.S.Focus(); p.Press(PhysicalKey.ArrowRight); Check(Selected(p) == "game_files" && !ini.Contains("volume"), "last row: a new start begins at the top, nothing is written down", Selected(p));
    }
}
