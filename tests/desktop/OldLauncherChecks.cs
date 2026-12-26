using System.Reflection;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// A player's files from the Windows (WinForms) launcher in this one, and back: what it wrote is shown here, a change here is
// written where it reads it, and nothing it keeps is lost on the way.
static class OldLauncherChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); Console.WriteLine("PASS " + message); }

    public static void Run(string temporary)
    {
        string root = Path.Combine(temporary, "old-launcher"), config = Path.Combine(root, "config");
        foreach (string folder in new[] { "runtime", "tools", "config" }) Directory.CreateDirectory(Path.Combine(root, folder));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        string At(string name) => Path.Combine(config, name);
        void Write(string name, string text) => File.WriteAllText(At(name), text);
        string Read(string name) => File.Exists(At(name)) ? File.ReadAllText(At(name)) : "";
        Write("version.ini", "version = 1");
        Write("display.ini", "; my notes\r\nwindow = borderless\r\nwidth = 1920\r\nheight = 1080\r\nrenderer = d3d11\r\nrenderer_menu = vulkan\r\nvolume = 60\r\n");
        Write("controllers.ini", "[general]\nkeyboard_player = 2\nbackground = 0\n");
        // (theme_preset, window_w: only the Windows launcher's own)
        Write("launcher.ini", "[opensmash]\ncode = friends\nserver = 10.0.0.2:39420\njoin_code = 0123456789\nupnp_warn = off\ntheme_preset = violet\nwindow_w = 1200\n");
        Write("online_server.txt", "10.0.0.2:39420\n"); Write("complete_save.txt", "off\n"); Write("telemetry.txt", "off\n"); Write("update_channel.txt", "testing\n");
        var project = new Project(root, Project.CurrentPlatform);
        var window = new MainWindow([], root, enableBackgroundActions: false); var s = window.Surface;
        Check(s.GetSetting("window") == "borderless" && s.GetSetting("window_size") == "1920x1080" && s.GetSetting("volume") == "60" && s.GetSetting("keyboard_player") == "2", "from the old launcher: display and controller settings");
        Check(IniFile.Value(At("controllers.ini"), "general", "background") == "0", "from the old launcher: controllers only while the game is in front stays as saved");
        Check(s.GetSetting("renderer") == "vulkan", "from the old launcher: under its renderer = d3d11 the game's own choice is shown, as the game starts with it");
        Check(s.GetSetting("complete_save") == "off" && s.GetSetting("unlock_fighters") == "on", "from the old launcher: Complete save stays off");
        Check(MainWindow.JoinedCode(project) == "0123456789", "from the old launcher: the room code last joined");
        Check(s.GetSetting("lobby") == "custom" && s.GetSetting("server") == "10.0.0.2:39420", "from the old launcher: a server of one's own");
        Check((bool)typeof(MainWindow).GetMethod("RouterWarningOff", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [project])!, "from the old launcher: Don't warn again");
        Check(MainWindow.UpdateChannel(project) == "testing", "from the old launcher: the update channel");

        // ---- and back ----
        s.ChangeSetting("renderer", "direct3d11"); s.ChangeSetting("unlock_fighters", "off"); s.ChangeSetting("complete_save", "on");
        string display = At("display.ini"), launcher = At("launcher.ini");
        Check(IniFile.Value(display, "", "renderer") == "direct3d11" && IniFile.Value(display, "", "renderer_menu") == "direct3d11" && Read("display.ini").StartsWith("; my notes\r\n"), "back to the old launcher: the renderer in both of its lines, the rest of the file as it was");
        Check(CompleteSave.SettingOn(root) && !CompleteSave.UnlockSettingOn(root), "back to the old launcher: the save's switches");
        Check(Read("telemetry.txt") == "off\n" && IniFile.Value(launcher, "opensmash", "theme_preset") == "violet" && IniFile.Value(launcher, "opensmash", "window_w") == "1200", "back to the old launcher: what only it has is left alone");
        // (changed by the other launcher, or by hand, while this one is open)
        Write("complete_save.txt", "off\n"); File.SetLastWriteTimeUtc(At("complete_save.txt"), DateTime.UtcNow.AddSeconds(5)); s.ReloadSettingsIfChanged();
        Check(s.GetSetting("complete_save") == "off", "Complete save changed elsewhere is seen");
        window.Close();

        // ---- this launcher's earlier files of its own are still read ----
        File.Delete(launcher); Write("join_code.txt", "ABCDEFGHJK\n"); Write("upnp_warn_off.txt", "");
        Check(MainWindow.JoinedCode(project).Trim() == "ABCDEFGHJK", "a room code kept by an earlier version of this launcher");
        Check((bool)typeof(MainWindow).GetMethod("RouterWarningOff", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [project])!, "Don't warn again, chosen in an earlier version of this launcher");

        // ---- the update channel ----
        foreach (var (own, tools, channel) in new[] { ("", "", "stable"), ("main", "", "main"), ("other", "", "stable"), ("testing", "main", "main") })
        {
            Write("update_channel.txt", own); File.WriteAllText(Path.Combine(root, "tools", "update_channel.txt"), tools);
            Check(MainWindow.UpdateChannel(project) == channel, $"update channel: config '{own}', tools '{tools}' is {channel}");
        }

        // ---- the game's log ----
        Directory.CreateDirectory(Path.Combine(root, "build")); string play = Path.Combine(root, "build", "play.log"), previous = Path.Combine(root, "build", "play.prev.log");
        File.WriteAllText(play, "the last game\n");
        string log = MainWindow.GameLog(project);
        Check(File.ReadAllText(previous) == "the last game\n" && Path.GetFileName(log) == (OperatingSystem.IsWindows() ? "play.log" : "opensmash-play.log"), "the last game's log is kept as play.prev.log");
        File.WriteAllText(play, ""); MainWindow.GameLog(project);
        Check(File.ReadAllText(previous) == "the last game\n", "an empty log does not replace it");
        Check(MainWindow.GameLog(new Project(root, DesktopPlatform.Windows)) == Path.Combine(root, "build", "play.log"), "on Windows the game's log is build/play.log, which the game's own menu opens");
        Check(MainWindow.BugReport("0.6.2 test").EndsWith("&version=0.6.2%20test"), "Report a problem fills in the version");

        // ---- Rebuild shaders ----
        string cache = Path.Combine(root, "dump", "shadercache"); Directory.CreateDirectory(cache);
        File.WriteAllText(Path.Combine(cache, "complete.txt"), "version 1"); File.WriteAllText(Path.Combine(cache, "g101_vs_1_2_3.spv"), ""); File.WriteAllText(Path.Combine(cache, "drawn_keys.txt"), "");
        Check(ShaderCache.Clear(root).Count == 0 && Directory.GetFiles(cache).Select(Path.GetFileName).SequenceEqual(["drawn_keys.txt"]), "Rebuild shaders deletes the compiled ones and keeps the list of what the game drew");
    }
}
