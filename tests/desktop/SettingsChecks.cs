using System.Reflection;
using Avalonia.Headless;
using Avalonia.Input;
using OpenSmash;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// The settings page against the game's own files (ported from the WinForms launcher's test_launcher_settings.cs and
// test_launcher_localization.cs): the game's defaults, its lobby choices, only what was changed here is written.
static class SettingsChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); Console.WriteLine("PASS " + message); }
    static string Root(string temporary, string name, bool migrated)
    {
        string root = Path.Combine(temporary, name);
        Directory.CreateDirectory(Path.Combine(root, "runtime"));
        Directory.CreateDirectory(Path.Combine(root, "tools"));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        if (migrated) { Directory.CreateDirectory(Path.Combine(root, "config")); File.WriteAllText(Path.Combine(root, "config", "version.ini"), "version = 1"); }
        return root;
    }
    static string[] Files(string root) => Directory.GetFiles(root, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(root, f)).Order(StringComparer.Ordinal).ToArray();
    static object[] Settings(ClassicSurface s) => ((Array)typeof(ClassicSurface).GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(s)!).Cast<object>().ToArray();
    static T Field<T>(object o, string name) => (T)o.GetType().GetField(name)!.GetValue(o)!;
    static object Setting(ClassicSurface s, string key) => Settings(s).Single(x => Field<string>(x, "Key") == key);

    public static void Run(string temporary)
    {
        Environment.SetEnvironmentVariable("SSBU_UI_LANGUAGE", null);
        Lobby();
        OnlineRules(temporary);
        FreshFolder(temporary);
        GameChangesKept(temporary);
        ReloadOnFocus(temporary);
        Privacy(temporary);
        CommentsKept(temporary);
        Language(temporary);
        GameMenuSettings(temporary);
        bool side = ClassicSurface.SettingsSide; ClassicSurface.SettingsSide = false;   // (the tiles' keys; the column's: PadMenuChecks.cs)
        try { Keyboard(temporary); NarrowWindows(temporary); } finally { ClassicSurface.SettingsSide = side; }
        ClassicSurface.SettingsSide = true;
        try { NarrowWindows(temporary); } finally { ClassicSurface.SettingsSide = side; }
        OtherSizes(temporary);
        HeadingsLeave(temporary, null);
    }

    // A section's name leaves the list at the top before the band's edge can cut it, on every page that scrolls and at every
    // size (2026-12-24, seen on SSBU Arena's page in a real window: half of "Save replays" stuck out under the band).
    public static void HeadingsLeave(string temporary, string? shots)
    {
        string root = Root(temporary, "settings-headings", true);
        string exe = new OpenSmash.Core.Project(root, OpenSmash.Core.Project.CurrentPlatform).GameExecutable;
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!); File.WriteAllText(exe, "synthetic fixture");
        var window = new MainWindow([], root, enableBackgroundActions: false); window.Show();
        var s = window.Surface; s.FrozenTime = 5;
        FieldInfo Private(string name) => typeof(ClassicSurface).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
        var rowsWere = ClassicSurface.RowsOf; ClassicSurface.RowsOf = OpenSmash.Core.DesktopPlatform.Windows;   // (as in OtherSizes)
        int looked = 0, went = 0;
        foreach (var (w, h) in new[] { (1440, 810), (1280, 720), (960, 540), (800, 1000), (1000, 500) })
        {
            window.Width = w; window.Height = h; s.Navigate("settings"); s.FrozenTime += 10;
            int tabs = ((Array)Private("_settingsTabs").GetValue(s)!).Length;
            for (int t = 0; t < tabs; t++)
            {
                s.Activate("tab:" + t); s.FrozenTime += 10; Private("_settingsScroll").SetValue(s, 0f); Render("");
                var heads = (List<(string Name, float Top, float Seen)>)Private("_headsShown").GetValue(s)!;
                float scale = (float)Private("_s").GetValue(s)!, most = (float)Private("_settingsMaxScroll").GetValue(s)!, first = (w < 900 * scale ? 174 : 160) * scale - 33 * scale;
                for (float at = 0; at < most; at += 5 * scale)
                {
                    var before = heads.Select(x => x.Name).ToArray();
                    Private("_settingsScroll").SetValue(s, at); s.FrozenTime += 5; Render(shots != null && t == 1 && (int)(at / (5 * scale)) % 4 == 0 ? $"heads-{w}x{h}-{(int)at}" : "");
                    if (heads.FirstOrDefault(x => x.Top < first - 8 * scale) is { Name: not null } cut) throw new Exception($"FAIL {cut.Name} is cut by the band at {w}x{h}, scrolled {at}");
                    looked += heads.Count; went += before.Except(heads.Select(x => x.Name)).Count();
                }
            }
        }
        ClassicSurface.RowsOf = rowsWere; window.Close();
        Check(looked > 50 && went >= 5, $"a heading leaves a scrolled page before the band cuts it ({looked} looked at, {went} left)");
        void Render(string name)
        {
            s.InvalidateVisual(); using var f = Avalonia.Headless.HeadlessWindowExtensions.CaptureRenderedFrame(window);
            if (name != "") f!.Save(Path.Combine(shots!, name + ".png"));
        }
    }

    // (2026-12-19) The page at other window sizes (16:9 from 640 × 360 up, drawn from the height): a text box left open
    // while the window is resized follows its field and fits in it, a list scrolled to its end stays there, and a
    // control half under the list's bottom edge cannot be clicked through the status bar.
    static void OtherSizes(string temporary)
    {
        string root = Root(temporary, "settings-sizes", true);
        string exe = new OpenSmash.Core.Project(root, OpenSmash.Core.Project.CurrentPlatform).GameExecutable;   // (built: the launcher, not setup)
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!); File.WriteAllText(exe, "synthetic fixture");
        var window = new MainWindow([], root, enableBackgroundActions: false);
        window.Show(); window.Width = 1440; window.Height = 810;
        var s = window.Surface; s.FrozenTime = 5; s.Navigate("settings"); s.FrozenTime = 15;
        FieldInfo Private(string name) => typeof(ClassicSurface).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
        void Render() { s.InvalidateVisual(); using (Avalonia.Headless.HeadlessWindowExtensions.CaptureRenderedFrame(window)) { } }
        string[] tabs = ((Array)Private("_settingsTabs").GetValue(s)!).Cast<object>().Select(t => Field<string>(t, "Name")).ToArray();
        s.Activate("tab:" + Array.IndexOf(tabs, "Online")); Render();
        s.Activate("set:" + Array.IndexOf(Settings(s), Setting(s, "name"))); Render();
        window.Width = 1024; window.Height = 576; Render(); Render();
        var box = ((Avalonia.Controls.TextBox)Private("_settingEdit").GetValue(s)!).Bounds;
        var field = ((Dictionary<string, System.Drawing.Rectangle>)Private("_editRects").GetValue(s)!)["name"];
        Check(box.X >= field.X && box.Right <= field.Right && box.Y >= field.Y && box.Bottom <= field.Bottom, $"resized while typing a name: the box {box} stays in its field {field}");
        using (var typing = Avalonia.Headless.HeadlessWindowExtensions.CaptureRenderedFrame(window)!)
        {   // (the theme's own dark box over the field hid the letters)
            var pixel = new byte[4]; var hold = System.Runtime.InteropServices.GCHandle.Alloc(pixel, System.Runtime.InteropServices.GCHandleType.Pinned);
            try { typing.CopyPixels(new Avalonia.PixelRect((int)box.Right - 6, (int)box.Center.Y, 1, 1), hold.AddrOfPinnedObject(), 4, 4); } finally { hold.Free(); }
            Check(pixel.Take(3).All(c => c > 200), "the field stays light while a name is typed in it");
        }
        var rowsWere = ClassicSurface.RowsOf; ClassicSurface.RowsOf = OpenSmash.Core.DesktopPlatform.Windows;   // (the longest Graphics page: on macOS it is too short to scroll)
        s.Activate("tab:" + Array.IndexOf(tabs, "Display & Graphics")); Render();
        float max = (float)Private("_settingsMaxScroll").GetValue(s)!;
        Private("_settingsScroll").SetValue(s, max); Render();
        window.Width = 1920; window.Height = 1080; Render();
        Check(max > 0 && Math.Abs((float)Private("_settingsScroll").GetValue(s)! - (float)Private("_settingsMaxScroll").GetValue(s)!) < 1, "a list scrolled to its end stays there when the window grows");
        Private("_settingsScroll").SetValue(s, 0f); Render();
        float top = (float)Private("_settingsViewTop").GetValue(s)!, bottom = top + (float)Private("_settingsViewH").GetValue(s)!;
        var hits = (List<(string Id, System.Drawing.RectangleF R)>)Private("_hits").GetValue(s)!;
        Check(hits.Where(h => h.Id.EndsWith(":dd") || h.Id.StartsWith("vol:")).All(h => h.R.Top >= top - 0.5f && h.R.Bottom <= bottom + 0.5f), "the controls are clickable only inside the list, not over the status bar");
        ClassicSurface.RowsOf = rowsWere; window.Close();
    }

    // (2026-12-19) Windows that are not 16:9 (Windows Snap's halves: 960 × 1040, 1280 × 1440; a tiling window manager): the
    // scale comes from the height, so the rows' names and the cards' buttons had less width than at 16:9. No name runs
    // under its control, and the Update and Storage cards' buttons stay inside their card without overlapping.
    static void NarrowWindows(string temporary)
    {
        string root = Root(temporary, "settings-narrow" + ClassicSurface.SettingsSide, true);
        string exe = new OpenSmash.Core.Project(root, OpenSmash.Core.Project.CurrentPlatform).GameExecutable;
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!); File.WriteAllText(exe, "synthetic fixture");
        var window = new MainWindow([], root, enableBackgroundActions: false);
        window.Show();
        var s = window.Surface; s.FrozenTime = 5; s.Navigate("settings"); s.FrozenTime = 15;
        FieldInfo Private(string name) => typeof(ClassicSurface).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
        void Render() { s.InvalidateVisual(); using (Avalonia.Headless.HeadlessWindowExtensions.CaptureRenderedFrame(window)) { } }
        string[] tabs = ((Array)Private("_settingsTabs").GetValue(s)!).Cast<object>().Select(t => Field<string>(t, "Name")).ToArray();
        var rows = (System.Collections.IList)Private("_settingRowRects").GetValue(s)!;
        var hits = (List<(string Id, System.Drawing.RectangleF R)>)Private("_hits").GetValue(s)!;
        void Shot(string name)   // (by hand: every tab at every size, with OPENSMASH_TEST_SCREENSHOT set)
        {
            if (Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT") is not string shot) return;
            s.InvalidateVisual();
            using var frame = Avalonia.Headless.HeadlessWindowExtensions.CaptureRenderedFrame(window);
            Directory.CreateDirectory(Path.GetDirectoryName(shot)!);
            frame?.Save(Path.Combine(Path.GetDirectoryName(shot)!, name + ".png"));
        }
        // tiles or tabs: each once, inside the window, over the help bar and clear of each other
        void Entries(string what, string[] pages, bool group)
        {
            if (ClassicSurface.SettingsSide) (what, pages, group) = ("column, " + what, tabs, false);   // (every category, on every page)
            var list = hits.Where(hit => hit.Id.StartsWith("tab:") || hit.Id.StartsWith("tabg:")).ToArray();
            Check(list.All(hit => hit.R.Left >= 0 && hit.R.Right <= window.Width && hit.R.Bottom < window.Height * 672 / 720) && list.All(a => list.All(b => a.Id == b.Id || !a.R.IntersectsWith(b.R))), what + ": they are apart and in the window");
            Check(list.Length == pages.Length + (group ? 1 : 0) && pages.All(page => list.Count(hit => hit.Id == "tab:" + Array.IndexOf(tabs, page)) == 1) && list.Count(hit => hit.Id.StartsWith("tabg:")) == (group ? 1 : 0), what + ": " + string.Join(", ", pages) + (group ? " and Manage Install" : ""));
        }
        string[] everyday = tabs.Except(new[] { "Update", "DLC", "Storage" }).ToArray();
        s.SetStorageResult("Synthetic storage fixture: game files stay on this computer.");
        s.SaveDiskSupported = s.ShaderRebuildSupported = true;   // (macOS has neither row; their place is checked on every OS)
        foreach (var (w, h) in new[] { (960, 1040), (1280, 1440), (800, 1000), (1440, 810) })
        {
            window.Width = w; window.Height = h;
            Render();
            float scale = h / 720f, x = (float)typeof(ClassicSurface).GetProperty("Gutter", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(s)! * scale, right = w - x;
            if (ClassicSurface.SettingsSide)   // (the options' side has its own)
            { var side = ((float X, float W, float OptX, float OptW))typeof(ClassicSurface).GetMethod("SideLayout", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(s, [w])!; (x, right) = (side.OptX, side.OptX + side.OptW); }
            s.Navigate("play"); s.Navigate("settings"); s.FrozenTime += 1; Render(); Render();
            Entries($"{w} × {h}: the tiles", everyday, true);
            Shot($"settings-{w}x{h}-tiles");
            foreach (string tab in new[] { "Game", "Display & Graphics", "Online", "Privacy" })
            {
                s.FrozenTime += 1; s.Activate("tab:" + Array.IndexOf(tabs, tab)); s.FrozenTime += 1; Render(); Render();
                var bad = rows.Cast<(string Key, System.Drawing.RectangleF Name, System.Drawing.RectangleF Control)>().Where(r => r.Name.Right > r.Control.Left || r.Name.Height > r.Control.Height + 20 * scale).Select(r => r.Key).ToArray();
                Check(rows.Count > 0 && bad.Length == 0, $"{w} × {h}, {tab}: every row's name is clear of its control ({string.Join(", ", bad)})");
                Entries($"{w} × {h}, {tab}: no tabs", [], false);
                Shot($"settings-{w}x{h}-{tab.Split(' ')[0].ToLowerInvariant()}");
            }
            foreach (var (tab, state, ids) in new[] { ("Update", "", new[] { "update:build", "update:report", "update:check" }), ("Update", "available", new[] { "update:build", "update:check", "update:report", "update:apply" }), ("Storage", "", new[] { "storage:save_disk", "storage:shaders", "storage:move" }) })
            {
                s.SetUpdateResult(state, state == "" ? "" : "A newer OpenSmash is on GitHub.", "0123456789", "abcdef0123", 3);
                s.Activate("tab:" + Array.IndexOf(tabs, tab)); s.FrozenTime += 1; Render(); Render();
                var buttons = ids.Select(id => hits.Single(hit => hit.Id == id).R).ToArray();
                bool inside = ids.Zip(buttons).All(b => b.Second.Left >= x - 0.5f && b.Second.Right <= (b.Second.Bottom > h - 1 ? w : right) + 0.5f);   // (the main action is in the window's corner)
                bool apart = buttons.SelectMany((r, i) => buttons.Skip(i + 1).Select(o => (r, o))).All(p => !p.r.IntersectsWith(p.o));
                Check(inside && apart, $"{(ClassicSurface.SettingsSide ? "column, " : "")}{w} × {h}, {tab}{(state == "" ? "" : " (" + state + ")")}: the buttons stay inside the page's margins, apart");
                Entries($"{w} × {h}, {tab}: the group's tabs", ["Update", "DLC", "Storage"], false);
                Shot($"settings-{w}x{h}-{tab.ToLowerInvariant()}{state}");
            }
            s.SetUpdateResult("", "");
        }
        window.Close();
    }

    static void Lobby()
    {
        string pub = SettingDefaults.PublicLobby;
        foreach (var (line, lobby, back) in new[] { ("auto", "auto", "auto"), ("na", "auto", "auto"), ("eu", "auto", "auto"), (pub + " abc", "private", pub + " abc"),
                     ("10.0.0.2:39420", "custom", "10.0.0.2:39420"), ("lan", "lan", "lan"), ("off", "offline", "off"), ("", "offline", "off") })
        {
            var (l, code, server) = SettingDefaults.LobbyFromLine(line);
            Check(l == lobby && SettingDefaults.LineFromLobby(l, code, server) == back && SettingDefaults.Choices["lobby"].Contains(l), $"lobby line '{line}' reads as {lobby} and writes back '{back}'");
        }
    }

    static void FreshFolder(string temporary)
    {
        string root = Root(temporary, "settings-fresh", false);
        string[] before = Files(root);
        var window = new MainWindow([], root, enableBackgroundActions: false);
        var surface = window.Surface;
        foreach (var row in SettingDefaults.Table.Where(r => r.Key is not ("" or "ui_language" or "background")))
            Check(surface.GetSetting(row.Key) == (row.Key == "renderer" ? SettingDefaults.Renderer(row.Default) : row.Key == "volume" ? "25" : row.Default), $"fresh: {row.Key} shows {(row.Key == "volume" ? "a new install's 25" : "the game's default " + row.Default)}");   // (volume: Core/FirstVolume.cs)
        // (the official lobby is the launchers' default: an unset online_server.txt is written "auto", nothing else)
        Check(surface.GetSetting("lobby") == "auto" && surface.GetSetting("direct") == "off" && surface.GetSetting("code") == "" && surface.GetSetting("name") == "", "fresh: no online file is the official lobby, direct off");
        before = before.Append("online_server.txt").Order(StringComparer.Ordinal).ToArray();
        Check(File.ReadAllText(Path.Combine(root, "online_server.txt")).Trim() == "auto", "fresh: the official lobby's line written");
        Check(Field<string[]>(Setting(surface, "lobby"), "Values").Where(v => v != "yuzu").SequenceEqual(SettingDefaults.Choices["lobby"].Where(v => v != "host")) && Field<string[]>(Setting(surface, "window"), "Values").SequenceEqual(SettingDefaults.Choices["window"]), "lists offer the game menu's choices (Online mode's Yuzu room aside: the launcher's own, never written for the game)");
        Check(surface.ValidateSettingsForPlay() && Files(root).SequenceEqual(before), "fresh: Play writes no file (" + string.Join(", ", Files(root).Except(before)) + ")");
        string? asked = null; surface.ActionRequested += a => asked = a;
        surface.Navigate("remap"); surface.Activate("settings:pads");
        Check(asked == "settings:pads", "Controls' button asks for controllers.ini");
        window.Close();
    }

    static void GameChangesKept(string temporary)
    {
        string root = Root(temporary, "settings-game", true), config = Path.Combine(root, "config");
        File.WriteAllText(Path.Combine(config, "online_server.txt"), "auto\n");
        var window = new MainWindow([], root, enableBackgroundActions: false);
        var surface = window.Surface;
        Check(surface.GetSetting("lobby") == "auto" && surface.GetSetting("renderer") == "auto", "read before the game");
        // (the game's Esc menu changes its files while the launcher waits)
        File.WriteAllText(Path.Combine(config, "display.ini"), "window = borderless\nrenderer = vulkan\n");
        File.WriteAllText(Path.Combine(config, "online_server.txt"), "lan\n");
        File.WriteAllText(Path.Combine(config, "online_direct.txt"), "off\n");
        surface.ValidateSettingsForPlay();
        Check(File.ReadAllText(Path.Combine(config, "display.ini")) == "window = borderless\nrenderer = vulkan\n" && File.ReadAllText(Path.Combine(config, "online_server.txt")) == "lan\n", "the game's display.ini and lobby are kept");
        Check(!File.Exists(Path.Combine(config, "launcher.ini")) && !File.Exists(Path.Combine(root, "display.ini")), "nothing remembered that was not changed here; files stay under config/");
        window.Close();
        window = new MainWindow([], root, enableBackgroundActions: false); surface = window.Surface;
        Check(surface.GetSetting("window") == "borderless" && surface.GetSetting("renderer") == "vulkan" && surface.GetSetting("lobby") == "lan" && surface.GetSetting("direct") == "off", "next start shows the game's choices");
        surface.ChangeSetting("lobby", "auto");
        Check(File.ReadAllText(Path.Combine(config, "online_server.txt")).Trim() == "auto" && File.ReadAllText(Path.Combine(config, "display.ini")) == "window = borderless\nrenderer = vulkan\n", "picking the public lobby writes 'auto' and leaves display.ini alone");
        surface.ChangeSetting("lobby", "custom"); surface.ChangeSetting("server", "10.0.0.2:39420");
        Check(File.ReadAllText(Path.Combine(config, "online_server.txt")).Trim() == "10.0.0.2:39420" && File.ReadAllText(Path.Combine(config, "launcher.ini")).Contains("server = 10.0.0.2:39420"), "own server written; launcher.ini remembers it");
        surface.ChangeSetting("lobby", "private");
        Check(File.ReadAllText(Path.Combine(config, "online_server.txt")).Trim() == "10.0.0.2:39420" && !surface.ValidateSettingsForPlay(), "a private lobby without a code is not written");
        window.Close();
        window = new MainWindow([], root, enableBackgroundActions: false);
        Check(window.Surface.GetSetting("lobby") == "custom" && window.Surface.GetSetting("server") == "10.0.0.2:39420", "online_server.txt, not launcher.ini, is the lobby's truth");
        window.Close();
    }

    // Back in front after the game's Esc menu (or an editor) changed the files, the page shows the new values, as the Windows
    // launcher's does; a change made here and not yet written (a private lobby without its code) stays; unchanged files are
    // not read again.
    static void ReloadOnFocus(string temporary)
    {
        string root = Root(temporary, "settings-refocus", true), config = Path.Combine(root, "config"), display = Path.Combine(config, "display.ini");
        File.WriteAllText(display, "window = windowed\n");
        var window = new MainWindow([], root, enableBackgroundActions: false);
        var s = window.Surface;
        s.ChangeSetting("pacing", "vrr");
        Check(s.GetSetting("window") == "windowed", "refocus: read at the start");
        s.ChangeSetting("lobby", "private");   // (no code yet: kept here, not written)
        File.WriteAllText(display, "window = fullscreen\npacing = vrr\nrenderer = vulkan\n");
        var stamp = DateTime.UtcNow.AddSeconds(5);
        File.SetLastWriteTimeUtc(display, stamp);
        s.ReloadSettingsIfChanged();
        Check(s.GetSetting("window") == "fullscreen" && s.GetSetting("renderer") == "vulkan", "refocus: the game's changes are shown");
        Check(s.GetSetting("lobby") == "private", "refocus: a change not yet written stays");
        File.WriteAllText(display, "window = borderless\n");
        File.SetLastWriteTimeUtc(display, stamp);
        s.ReloadSettingsIfChanged();
        Check(s.GetSetting("window") == "fullscreen", "refocus: a file with the same date is not read again");
        window.Close();
    }

    // Privacy (as the Windows launcher's): crash reports and setup error reports on with no file, each its own file under
    // config/, read back after a restart. Performance stats stay Windows only (this launcher sends none).
    static void Privacy(string temporary)
    {
        string root = Root(temporary, "settings-privacy", true), config = Path.Combine(root, "config");
        var window = new MainWindow([], root, enableBackgroundActions: false);
        var s = window.Surface;
        Check(s.GetSetting("reports") == "on" && s.GetSetting("setup_reports") == "on", "privacy: crash and setup error reports on with no file");
        Check(Settings(s).Any(x => Field<string>(x, "Key") == "reports") && s.GetSetting("telemetry") == "on", "privacy: the reports and performance rows are listed, on with no file");
        s.ChangeSetting("telemetry", "off"); Check(File.ReadAllText(Path.Combine(config, "telemetry.txt")).Trim() == "off" && !OpenSmash.Core.PerfReport.Enabled(root), "privacy: performance stats off written to config/telemetry.txt");
        s.ChangeSetting("reports", "off");
        Check(File.ReadAllText(Path.Combine(config, "crash_reports.txt")).Trim() == "off" && !File.Exists(Path.Combine(config, "setup_reports.txt")), "privacy: crash reports off written to config/crash_reports.txt alone");
        s.ChangeSetting("setup_reports", "off");
        Check(!OpenSmash.Core.SetupReport.SettingOn(root) && !OpenSmash.Core.SetupReport.Enabled(root), "privacy: setup error reports off, so none are sent");
        window.Close();
        window = new MainWindow([], root, enableBackgroundActions: false);
        Check(window.Surface.GetSetting("reports") == "off" && window.Surface.GetSetting("setup_reports") == "off", "privacy: both read back after a restart");
        window.Close();
    }

    // A save edits the line in place (OpenSmash.Core IniFile.cs, the writer the Windows launcher had): the file's comments,
    // a value's comment and its CRLF line ends stay, as the game's own settings menu keeps them.
    static void CommentsKept(string temporary)
    {
        string root = Root(temporary, "settings-comments", true), display = Path.Combine(root, "config", "display.ini");
        File.WriteAllText(display, "; my notes\r\nwindow = windowed   ; the window\r\n");
        var window = new MainWindow([], root, enableBackgroundActions: false);
        window.Surface.ChangeSetting("window", "borderless");
        Check(File.ReadAllText(display) == "; my notes\r\nwindow = borderless   ; the window\r\n" && !File.Exists(display + ".tmp"), "a save keeps the file's comments, the value's comment and CRLF, and leaves no .tmp file");
        window.Close();
    }

    static void Language(string temporary)
    {
        string root = Root(temporary, "settings-language", true), file = Path.Combine(root, "config", "display.ini");
        File.WriteAllText(file, "; retained comment\nlanguage = ja\nwindow = borderless\n");
        var window = new MainWindow([], root, enableBackgroundActions: false);
        var surface = window.Surface;
        Check(UiLocale.Codes.Contains("zh-CN") && Field<string[]>(Setting(surface, "ui_language"), "Values").SequenceEqual(UiLocale.Codes), "language is selectable among the shared catalogs");
        surface.ChangeSetting("ui_language", "zh-CN");
        string saved = File.ReadAllText(file);
        Check(UiLocale.Language == "zh-CN" && UiLocale.Text("Settings") != "Settings", "launcher setting switches the language immediately");
        Check(saved.Contains("ui_language = zh-CN") && saved.Contains("language = ja") && saved.Contains("window = borderless") && saved.Contains("; retained comment"), "UI choice preserves the game language and other values");
        File.WriteAllText(file, saved.Replace("ui_language = zh-CN", "ui_language = en"));
        surface.ValidateSettingsForPlay();
        Check(File.ReadAllText(file).Contains("ui_language = en"), "launcher does not overwrite a newer in-game language choice");
        window.Close();
        HeaderInEveryLanguage(root);
        MessagesInEveryLanguage(root);
        UiLocale.Select("en");
    }

    // The launcher's own messages that carry a number or a path are translated where they are shown (UiLocale.Messages.cs).
    static void MessagesInEveryLanguage(string temporary)
    {
        const string stopped = "Could not start: Update step stopped (exit 9).", path = "Missing internal setup script: C:\\{0}\\setup.py";
        UiLocale.Select("en");
        Check(UiLocale.Message(stopped) == stopped && UiLocale.Message(null) == "", "messages stay as they are in English");
        UiLocale.Select("de");
        Check(UiLocale.Message(stopped) == "Start nicht möglich: Ein Schritt des Updates wurde abgebrochen (Exit 9).", "a message with numbers is translated, and so is the message inside it");
        Check(UiLocale.Message(path).EndsWith("C:\\{0}\\setup.py") && UiLocale.Message(path) != path, "a path in a message stays as it is");
        Check(UiLocale.Message("Not signed in.\nsynthetic words") == "Nicht angemeldet.\nsynthetic words", "a message is translated line by line, and another program's words are left alone");
        const string folder = "There are no game files here (.nsp, .xci, .nsz or .nca). ";
        Check(UiLocale.Message(folder + "Choose the folder with the game's .nsp or .xci and its 13.0.5 update.") == "Hier sind keine Spieldateien (.nsp, .xci, .nsz oder .nca). Wähle den Ordner mit der .nsp oder .xci des Spiels und dem Update 13.0.5.", "two sentences are translated one by one");
        Check(UiLocale.Message(folder + "Synthetic words.") == folder + "Synthetic words.", "a message is never half translated");
        // (every way CrashBlame words it: the plugin and the mod keep their names)
        string game = Path.Combine(temporary, "crash-words"), skyline = Path.Combine(game, "dump", "skyline"), at = " (libx_1+0x10)";
        Directory.CreateDirectory(skyline);
        File.WriteAllText(Path.Combine(skyline, "plugins.json"), """{"a.nro":{"mod":"Synthetic Mod 2.","module":"libx_1"},"b.nro":{"mod":"(standard) Hook","module":"libstd"}}""");
        string[] crashes = [.. new[] { "libx_1", "libstd", "libunknown" }.SelectMany(plugin => new[] { $"in plugin {plugin}{at}", $"in code called from plugin {plugin}{at}, built for game 13.0.4", $"with plugin {plugin} (a known crash with it loaded: main+0x10)" })
            .Select(where => OpenSmash.Core.CrashBlame.HintFor(game, "*** host exception - " + where).Text)];
        crashes = [.. crashes, OpenSmash.Core.CrashBlame.HintFor(game, "*** host exception\nguest backtrace (innermost first):\n  main+0x1\n  libx_1+0x10").Text];
        // (and the mods that add characters through the CSK collection: one, two, more than are named)
        foreach (int count in new[] { 1, 2, 8 })
        {
            string[] names = [.. Enumerable.Range(1, count).Select(i => "chara" + i)];
            File.WriteAllText(Path.Combine(skyline, "plugins.json"), "{" + string.Join(",", names.Select(n => $"\"{n}.nro\":{{\"mod\":\"{n} mod\",\"module\":\"{n}\"}}")) + "}");
            File.WriteAllText(Path.Combine(skyline, "csk.json"), "[" + string.Join(",", names.Select(n => $"{{\"plugin\":\"{n}\"}}")) + "]");
            crashes = [.. crashes, OpenSmash.Core.CrashBlame.HintFor(game, "*** host exception - with plugin the_csk_collection (a known crash with it loaded: main+0x10)").Text];
        }
        Check(crashes.All(c => c != null) && crashes.Distinct().Count() == crashes.Length, "the crash words of the check are all there");
        foreach (string code in UiLocale.Codes.Where(c => c is not ("auto" or "en")))
        {
            UiLocale.Select(code);
            Check(crashes.Select(UiLocale.Message).All(said => !said.Contains("crashed") && !said.Contains("happens again")), code + ": what a crash came from is said in this language");
            Check(UiLocale.MessageTemplates.All(t => UiLocale.Text(t) != t), code + ": every message template has a translation");
        }
    }

    // Long page names in a narrow window: they stay between the emblem and the player's picture.
    static void HeaderInEveryLanguage(string root)
    {
        string? screenshot = Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT");
        var window = new MainWindow([], root, enableBackgroundActions: false);
        window.Show(); window.Width = 800; window.Height = 1000;
        foreach (string code in UiLocale.Codes.Where(c => c != "auto"))
        {
            window.Surface.ChangeSetting("ui_language", code);   // (the page reads the file again: selecting alone is undone)
            foreach (string page in new[] { "nav:play", "nav:mods", "nav:settings" })
            {
                window.Surface.Activate(page); window.Surface.InvalidateVisual(); Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                if (screenshot != null) typeof(OpenSmash.Visuals.ClassicSurface).GetField("_viewAt", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(window.Surface, -10d);   // (the page faded in)
                using var frame = window.CaptureRenderedFrame();
                if (screenshot != null) frame!.Save(Path.Combine(Path.GetDirectoryName(screenshot)!, $"language-{code}-{page[4..]}-800x1000.png"));
            }
            var hits = (List<(string Id, System.Drawing.RectangleF R)>)window.Surface.GetType().GetField("_hits", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window.Surface)!;
            System.Drawing.RectangleF At(string id) => hits.First(h => h.Id == id).R;
            Check(At("nav:play").Left >= At("brand").Right && At("nav:settings").Right <= At("nav:profile").Left + 16, $"{code}: the header's page names stay clear of the emblem and the player at 800x1000");
        }
        window.Close();
    }

    // Every row is shown (the launchers have no Show advanced settings switch; the in-game Display page keeps its own), and
    // the game's own settings the launcher shows too: the game language, the aspect ratio, the online input delay (SettingDefaults.MenuTable).
    static void GameMenuSettings(string temporary)
    {
        string root = Root(temporary, "settings-game-menu", true), config = Path.Combine(root, "config"), display = Path.Combine(config, "display.ini");
        File.WriteAllText(display, "language = IT\nwindow = borderless\n");
        File.WriteAllText(Path.Combine(config, "online_delay.txt"), "40\n");
        var window = new MainWindow([], root, enableBackgroundActions: false);
        var s = window.Surface;
        s.Navigate("settings");
        string[] Visible() => ((Array)typeof(ClassicSurface).GetMethod("GetVisibleSettings", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(s, null)!).Cast<object>().Select(x => Field<string>(x, "Key")).ToArray();
        Check(SettingDefaults.AdvancedKeys.Where(k => k is not ("gpu" or "renderer") || OperatingSystem.IsWindows()).Where(k => k != "aspect" || !OperatingSystem.IsMacOS()).All(Visible().Contains) && !Visible().Contains("show_advanced"), "every row shown, with no Show advanced settings switch");
        Check(s.GetSetting("language") == "it" && s.GetSetting("aspect") == "16:9" && s.GetSetting("online_delay") == "25", "game menu settings read as the game reads them (language case, aspect default, delay capped at 25)");
        Check(File.ReadAllText(display) == "language = IT\nwindow = borderless\n" && File.ReadAllText(Path.Combine(config, "online_delay.txt")) == "40\n", "reading the game menu settings writes nothing");
        s.ChangeSetting("language", "fr-CA"); s.ChangeSetting("aspect", "21:9"); s.ChangeSetting("online_delay", "3");
        string saved = File.ReadAllText(display);
        Check(saved.Contains("language = fr-CA") && saved.Contains("aspect = 21:9") && saved.Contains("window = borderless") && File.ReadAllText(Path.Combine(config, "online_delay.txt")).Trim() == "3", "game language, aspect ratio and input delay written to the game's files");
        s.ChangeSetting("online_delay", "auto");
        Check(File.ReadAllText(Path.Combine(config, "online_delay.txt")).Trim() == "auto", "input delay back to auto");
        window.Close();
        window = new MainWindow([], root, enableBackgroundActions: false); s = window.Surface;
        Check(s.GetSetting("language") == "fr-CA" && s.GetSetting("aspect") == "21:9" && s.GetSetting("online_delay") == "auto", "after a restart: the choices kept");
        window.Close();
    }

    // The Online rows (OpenSmash.Core.OnlineSettings, as main's launcher): the official lobby hides AND resets the lobby code,
    // the server of one's own and Direct connections (off), here and in launcher.ini's remembered copy; a server of one's own
    // shows them again, empty, Direct connections back on; nothing half-typed reaches online_server.txt; the server region
    // is Europe or North America East, saved, read back after a restart and the lobby played on.
    static void OnlineRules(string temporary)
    {
        string root = Root(temporary, "settings-online", true), config = Path.Combine(root, "config");
        string server = Path.Combine(config, "online_server.txt"), direct = Path.Combine(config, "online_direct.txt"), ini = Path.Combine(config, "launcher.ini");
        File.WriteAllText(server, "auto\n");
        File.WriteAllText(direct, "on\n");
        File.WriteAllText(ini, "[opensmash]\ncode = oldcode\nserver = my.host:39420\n");   // (an older launcher's leftovers)
        string IniOf(string key) => File.ReadAllLines(ini).Select(l => l.Split('=')).Where(p => p.Length == 2 && p[0].Trim() == key).Select(p => p[1].Trim()).FirstOrDefault() ?? "";
        var window = new MainWindow([], root, enableBackgroundActions: false);
        var s = window.Surface;
        s.Navigate("settings");
        bool On(string key) => (bool)typeof(ClassicSurface).GetMethod("SettingOn", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(s, new[] { Setting(s, key) })!;
        Check(s.GetSetting("lobby") == "auto" && s.GetSetting("code") == "" && s.GetSetting("server") == "" && s.GetSetting("direct") == "off",
              "official lobby: an old launcher.ini's code and server and an online_direct.txt 'on' are not shown");
        Check(!On("code") && !On("server") && !On("direct") && On("region") && On("name") && On("rooms_relay") && s.GetSetting("rooms_relay") == "on", "official lobby: the name, the server region and Always use the relay (on, not asked yet) are shown");
        Check(Field<string[]>(Setting(s, "region"), "Values").SequenceEqual(new[] { "auto", "eu", "na-east", "sa" }) && Field<string[]>(Setting(s, "region"), "Labels").SequenceEqual(new[] { "Closest", "Europe", "North America East", "South America" }),
              "Server region: Closest, Europe, North America East and South America");
        Check(File.ReadAllText(server) == "auto\n" && File.ReadAllText(direct) == "on\n", "reading writes nothing");
        string relay = Path.Combine(config, "online_rooms_relay.txt");
        s.ChangeSetting("rooms_relay", "on");
        Check(File.ReadAllText(relay).Trim() == "on", "Always use the relay written for the game");
        s.ChangeSetting("lobby", "custom");
        Check(!On("rooms_relay"), "your own server: Direct connections in place of Always use the relay");
        Check(s.GetSetting("code") == "" && s.GetSetting("server") == "" && s.GetSetting("direct") == "on" && On("code") && On("server") && On("direct") && !On("region"),
              "your own server: code, server and direct connections shown again, empty, direct on");
        Check(File.ReadAllText(server) == "auto\n" && IniOf("code") == "" && IniOf("server") == "", "no made-up address written; launcher.ini's stale code and server reset");
        s.ChangeSetting("server", "my.host:39420");
        s.ChangeSetting("code", "abc");
        Check(File.ReadAllText(server).Trim() == "my.host:39420 abc", "your own server with its code written");
        s.ChangeSetting("lobby", "auto");
        Check(s.GetSetting("code") == "" && s.GetSetting("server") == "" && s.GetSetting("direct") == "off" && File.ReadAllText(server).Trim() == "auto"
              && File.ReadAllText(direct).Trim() == "off" && IniOf("code") == "" && IniOf("server") == "", "back to the official lobby: code and server reset everywhere, direct off");
        s.ChangeSetting("region", "na-east");
        Check(OpenSmash.Core.ServerRegion.Setting(root) == "na-east" && OpenSmash.Core.OfficialLobby.Current(root) == "na.lobby.opensmashultimate.com:39421", "North America East picked: saved and played on");
        window.Close();
        var again = new MainWindow([], root, enableBackgroundActions: false);   // (a restart)
        var s2 = again.Surface;
        s2.Navigate("settings");
        Check(s2.GetSetting("lobby") == "auto" && s2.GetSetting("region") == "na-east" && s2.GetSetting("code") == "", "after a restart: the official lobby, North America East, nothing stale");
        Check(s2.GetSetting("rooms_relay") == "on" && File.ReadAllText(relay).Trim() == "on", "Always use the relay stays the player's choice through the other lobbies and a restart");
        s2.ChangeSetting("region", "eu");
        Check(OpenSmash.Core.ServerRegion.Setting(root) == "eu" && OpenSmash.Core.OfficialLobby.Current(root) == OpenSmash.Core.ServerRegion.ById("eu").Lobby, "Europe picked: saved and played on");
        s2.ChangeSetting("lobby", "private");
        Check(File.ReadAllText(server).Trim() == "auto" && !s2.ValidateSettingsForPlay(), "private lobby without its code: not written, Play asks for it");
        s2.ChangeSetting("code", "friends1");
        Check(File.ReadAllText(server).Trim() == SettingDefaults.PublicLobby + " friends1", "private lobby with its code");
        s2.ChangeSetting("lobby", "lan");
        Check(File.ReadAllText(server).Trim() == "lan" && File.ReadAllText(direct).Trim() == "on", "LAN: direct connections back on");
        s2.ChangeSetting("lobby", "auto"); s2.ChangeSetting("lobby", "custom"); s2.ChangeSetting("lobby", "auto");
        Check(File.ReadAllText(server).Trim() == "auto" && s2.GetSetting("code") == "" && s2.GetSetting("server") == "" && File.ReadAllText(direct).Trim() == "off", "back and forth: the official lobby, consistent");
        again.Close();
        // HDR's Quickplay code (tools/hdr_queue.py) stays in the file until a start that isn't HDR's: the page shows the player's own line
        string hdr = OpenSmash.Core.OfficialLobby.Default + " hdr2", mark = Path.Combine(root, "dump", "hdr", "queue.json");
        Directory.CreateDirectory(Path.GetDirectoryName(mark)!);
        foreach (var (before, lobby, code) in new[] { ("auto", "auto", ""), (SettingDefaults.PublicLobby + " friends1", "private", "friends1"), ("lan", "lan", "") })   // (LAN has no code row: the last private one is remembered)
        {
            File.WriteAllText(server, hdr + "\n");
            File.WriteAllText(mark, System.Text.Json.JsonSerializer.Serialize(new { before, set = hdr }));
            var after = new MainWindow([], root, enableBackgroundActions: false);
            after.Surface.Navigate("settings");
            Check(after.Surface.GetSetting("lobby") == lobby && (lobby == "lan" || after.Surface.GetSetting("code") == code) && File.ReadAllText(server).Trim() == hdr, $"after an HDR game: Online mode is the player's own ({before}), the file is left to HDR");
            after.Surface.ChangeSetting("lobby", "offline");
            Check(File.ReadAllText(server).Trim() == "off", $"after an HDR game: another Online mode is written ({before})");
            after.Close();
        }
        File.Delete(mark); File.WriteAllText(server, hdr + "\n");
        var own = new MainWindow([], root, enableBackgroundActions: false);
        own.Surface.Navigate("settings");
        Check(own.Surface.GetSetting("lobby") == "private" && own.Surface.GetSetting("code") == "hdr2", "HDR's code typed by the player is the player's");
        own.Close();
    }
    // The Settings page by the keys (Up / Down rows, Left / Right tabs, Enter, Esc): what each lands on, through the tabs
    // without rows, the dimmed rows, the open lists and the text box.
    static void Keyboard(string temporary)
    {
        string root = Root(temporary, "settings-keys", true);
        var window = new MainWindow([], root, enableBackgroundActions: false);
        try
        {
            window.Show(); window.Width = 1280; window.Height = 720;
            var s = window.Surface; s.FrozenTime = 5; s.SaveDiskSupported = s.ShaderRebuildSupported = true;   // (macOS has neither row; its Storage has one button, which Enter presses)
            var asked = new List<string>(); s.ActionRequested += a => asked.Add(a);
            object? Get(string name) => typeof(ClassicSurface).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(s);
            object[] Visible() => ((Array)typeof(ClassicSurface).GetMethod("GetVisibleSettings", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(s, null)!).Cast<object>().ToArray();
            bool On(object row) => (bool)typeof(ClassicSurface).GetMethod("SettingOn", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(s, new[] { row })!;
            int Start(int tab) => (int)typeof(ClassicSurface).GetMethod("SectionStart", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(s, new object[] { tab })!;
            int Tab(string name) => ((Array)Get("_settingsTabs")!).Cast<object>().Select((t, i) => (t, i)).First(p => Field<string>(p.t, "Name") == name).i;
            int Sel() => (int)Get("_sel")!;
            string SelKey() { var v = Visible(); return Sel() >= 0 && Sel() < v.Length ? Field<string>(v[Sel()], "Key") : ""; }
            void Frame() { s.InvalidateVisual(); using (window.CaptureRenderedFrame()) { } }
            void Press(PhysicalKey key, bool focus = true) { if (focus) s.Focus(); window.KeyPressQwerty(key, RawInputModifiers.None); Frame(); }
            bool DownTo(string key) { for (int i = 0; i < 12 && SelKey() != key; i++) Press(PhysicalKey.ArrowUp); for (int i = 0; i < 12 && SelKey() != key; i++) Press(PhysicalKey.ArrowDown); return SelKey() == key; }

            s.Navigate("play"); Frame();
            Press(PhysicalKey.ArrowRight); Press(PhysicalKey.ArrowRight); s.Activate("nav:settings"); Frame();
            Check(s.CurrentView == "settings" && Sel() == Start(0), "keys: Settings starts on the tab's first row, not where the Play page's selection was");

            // (Settings opens on its tiles, two beside each other: the arrows move over them, Enter opens one, Esc comes back)
            int storage = Tab("Storage");
            Press(PhysicalKey.ArrowRight);
            Check((int)Get("_settingsTab")! == Tab("Display & Graphics") && !(bool)Get("_settingsOpen")!, "keys: Right goes to the tile beside it");
            Press(PhysicalKey.ArrowDown); Press(PhysicalKey.ArrowLeft); Press(PhysicalKey.Enter);
            Check((int)Get("_settingsTab")! == Tab("Controls") && (bool)Get("_settingsOpen")! && Sel() == Start(Tab("Controls")), "keys: Down, Left and Enter open Controls on its first row");
            Press(PhysicalKey.Escape);
            Check(s.CurrentView == "settings" && !(bool)Get("_settingsOpen")! && (int)Get("_settingsTab")! == Tab("Controls"), "keys: Esc goes back to the tiles, on the same one");
            Press(PhysicalKey.Escape);
            Check(s.CurrentView == "play", "keys: Esc on the tiles goes to Play");
            s.Activate("nav:settings"); Frame();

            // (a page without rows keeps no row of the last one: Enter opened its list unseen, Left / Right moved its slider)
            s.Activate("tab:" + storage); Frame();
            Press(PhysicalKey.Enter);
            Check(Get("_openDropdownKey") == null && asked.Count == 0, "keys: Enter on Storage opens no list of the last tab's row");
            s.Activate("tab:0"); Frame();
            Check(DownTo("volume"), "keys: Up / Down reach Volume");
            string volume = s.GetSetting("volume");
            s.Activate("tab:" + storage); Frame();
            Press(PhysicalKey.ArrowLeft);
            Check((int)Get("_settingsTab")! == storage - 1 && s.GetSetting("volume") == volume, "keys: Left on Storage (clicked from Volume) changes the tab, not the volume");

            // (the long tab: each row scrolled into view on the way down and back up)
            int display = Tab("Display & Graphics");
            s.Activate("tab:" + display); Frame();
            int rows = Visible().Count(r => Array.IndexOf(Field<string[]>(((Array)Get("_settingsTabs")!).GetValue(display)!, "SettingKeys"), Field<string>(r, "Key")) >= 0);
            bool shown = true;
            foreach (var key in Enumerable.Repeat(PhysicalKey.ArrowDown, rows).Concat(Enumerable.Repeat(PhysicalKey.ArrowUp, rows)))
            {
                Press(key);
                float top = ((float[])Get("_rowTop")!)[Sel()] - (float)Get("_settingsScroll")!;
                // (a section's first row with the heading over it)
                shown &= top - ((float[])Get("_rowHeadH")!)[Sel()] >= -0.5f && top + (float)Get("_settingsRowH")! <= (float)Get("_settingsViewH")! + 0.5f;
            }
            Check(shown && (float)Get("_settingsMaxScroll")! > 0, "keys: the selected row stays in view down and up Display & Graphics");
            // (the headings: over the first row of Window, Graphics and Interface, never a row of their own - the keys above stepped rows only)
            var heads = ((float[])Get("_rowHeadH")!).Skip(Start(display)).Take(rows).ToArray();
            var headed = Visible().Skip(Start(display)).Take(rows).Where((_, i) => heads[i] > 0).Select(r => SettingCatalog.Get(Field<string>(r, "Key")).Section).ToArray();
            Check(headed.SequenceEqual(new[] { "Window", "Graphics", "Interface" }), "sections: Display & Graphics lists its rows under Window, Graphics and Interface");
            s.Activate("tab:" + Tab("Privacy")); Frame();
            Check(((float[])Get("_rowHeadH")!).Skip(Start(Tab("Privacy"))).Take(2).All(h => h == 0), "sections: a tab with one section (Privacy, here) has no heading");
            s.Activate("tab:" + Tab("Game")); Frame();
            Check(((float[])Get("_rowHeadH")!).Skip(Start(Tab("Game"))).Take(6).Count(h => h > 0) == 2, "sections: Game's save switches stand under a heading of their own");

            // (an open list: the highlight starts on the current choice, Down steps from it, Esc closes it unchanged)
            s.ChangeSetting("lobby", "lan");
            int online = Tab("Online");
            s.Activate("tab:" + online); Frame();
            Check(SelKey() == "lobby", "keys: Online opens on Online mode");
            var lobbyValues = Field<string[]>(Setting(s, "lobby"), "Values");
            Press(PhysicalKey.Enter);
            Check((string?)Get("_openDropdownKey") == "lobby" && (int)Get("_dropdownHoverIndex")! == Array.IndexOf(lobbyValues, "lan"), "keys: Online mode's list opens with the current choice highlighted");
            Press(PhysicalKey.ArrowDown);
            Check((int)Get("_dropdownHoverIndex")! == Array.IndexOf(lobbyValues, "lan") + 1, "keys: Down in the list steps to the next choice, not the first");
            Press(PhysicalKey.Escape);
            Check(Get("_openDropdownKey") == null && s.CurrentView == "settings" && s.GetSetting("lobby") == "lan", "keys: Esc closes the list and keeps the choice");
            if (lobbyValues.Contains("yuzu"))
            {   // (Yuzu room: last; chosen like the others, it lists the room's rows - RoomsChecks.cs)
                Press(PhysicalKey.Enter);
                for (int i = 0; i < lobbyValues.Length; i++) Press(PhysicalKey.ArrowDown);
                Check((int)Get("_dropdownHoverIndex")! == lobbyValues.Length - 1, "keys: Down stops on Yuzu room, the list's last");
                Press(PhysicalKey.Enter);
                Check(s.CurrentView == "settings" && s.GetSetting("lobby") == "yuzu", "keys: Enter on Yuzu room chooses it and stays on Settings");
                s.ChangeSetting("lobby", "lan"); Frame();
            }

            // (Offline: the dimmed rows are passed over and do nothing)
            s.ChangeSetting("lobby", "offline"); Frame();
            Press(PhysicalKey.ArrowUp);
            bool landed = true;
            for (int i = 0; i < 6; i++) { Press(PhysicalKey.ArrowDown); landed &= On(Visible()[Sel()]); }
            Check(landed, "keys: Down while Offline never lands on a dimmed row");
            var dimmed = Visible().Where(r => !On(r)).ToArray();
            foreach (var row in dimmed) { s.Activate("set:" + Array.IndexOf(Settings(s), row)); Frame(); }
            Check(dimmed.Length > 0 && Get("_openDropdownKey") == null && Get("_editingKey") == null && asked.Count == 0, "keys: Enter on a dimmed row opens no list and no text box (" + string.Join(", ", dimmed.Select(r => Field<string>(r, "Key"))) + ")");

            // (the text box keeps its arrows: they moved the row and the tab under it)
            s.ChangeSetting("lobby", "auto"); Frame();
            Check(DownTo("name"), "keys: Up / Down reach Your name");
            Press(PhysicalKey.Enter);
            Check((string?)Get("_editingKey") == "name", "keys: Enter on Your name opens its text box");
            Press(PhysicalKey.ArrowDown, focus: false); Press(PhysicalKey.ArrowLeft, focus: false);
            Check((string?)Get("_editingKey") == "name" && SelKey() == "name" && (int)Get("_settingsTab")! == online, "keys: Down and Left in the text box move neither the row nor the tab");
            Press(PhysicalKey.Escape, focus: false);
            Check(Get("_editingKey") == null && s.CurrentView == "settings", "keys: Esc closes the text box and stays on Settings");
        }
        finally { window.Close(); }
    }
}
