using System.Reflection;
using System.Text.Json;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;

// What someone who comes back every evening is spared: the launcher remembers it, or a key does what it does in other programs.
// Alone: --comfort. Nothing is started but a stand-in that is no program.
static class ComfortChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL comfort: " + what); Console.WriteLine("PASS comfort: " + what); }

    public static void Run(string temporary)
    {
        string root = Path.Combine(temporary, "comfort");
        foreach (string d in new[] { "tools", "runtime", "build", "mods", "config", "dump/modules" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        File.WriteAllText(Path.Combine(root, "data.arc"), ""); File.WriteAllText(Path.Combine(root, "dump", "modules", "romfs.cfg"), Path.Combine(root, "data.arc") + "\n0\n");
        var project = new Project(root, Project.CurrentPlatform); string ini = project.ConfigFile("launcher.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!); File.WriteAllText(project.GameExecutable, "stand-in");
        string mode = Path.Combine(root, "build", "launch_mode.txt"); File.WriteAllText(mode, "vanilla\n");
        var window = new MainWindow([], root, enableBackgroundActions: false); window.Show(); (window.Width, window.Height) = (1280, 720);
        var s = window.Surface; s.FrozenTime = 50; s.HdrSupported = s.ArenaSupported = true;
        object? Get(string field) => typeof(ClassicSurface).GetField(field, Any)!.GetValue(s);
        void Set(string field, object? value) => typeof(ClassicSurface).GetField(field, Any)!.SetValue(s, value);
        void Step() { s.FrozenTime += 1; s.InvalidateVisual(); Dispatcher.UIThread.RunJobs(); using (window.CaptureRenderedFrame()) { } Dispatcher.UIThread.RunJobs(); }
        void Key(PhysicalKey key, RawInputModifiers with = 0) { window.KeyPressQwerty(key, with); window.KeyReleaseQwerty(key, with); Step(); }
        string On() { var choices = (string[])typeof(ClassicSurface).GetProperty("PlayChoices", Any)!.GetValue(s)!; return choices[Math.Clamp((int)Get("_sel")!, 0, choices.Length - 1)]; }
        var asked = new List<string>(); s.ActionRequested += asked.Add;

        // ---- a private room: its menu starts on Host, whichever was played last ----
        void Again() { s.Navigate("play"); s.SetProject(null); s.SetProject(project); Step(); }
        string Room(string panel) { s.Navigate("play"); s.OpenPlayMenu(panel); s.OpenRoomMenu(panel); Step(); return On(); }
        void Start(bool host)
        {   // (as far as the game, which is no program here: the box that says so is closed)
            var going = (Task)typeof(MainWindow).GetMethod("StartRoom", Any)!.Invoke(window, [host, null])!; var end = DateTime.UtcNow.AddSeconds(40);
            while (!going.IsCompleted) { Step(); if (s.HasPrompt) s.Activate(Get("_modalShown")!.GetType().GetField("Mid")!.GetValue(Get("_modalShown")) is "Join anyway" ? "modal:mid" : "modal:no"); if (DateTime.UtcNow > end) throw new TimeoutException("the room's start"); Thread.Sleep(5); }
            for (int i = 0; i < 5 && s.HasPrompt; i++) { Key(PhysicalKey.Escape); }
        }
        bool asks = MainWindow.AsksForController; MainWindow.AsksForController = false;
        try
        {
            Again(); Check(On() == "play:open:vanilla" && Room("mods") == "play:room:host", "no room was played yet: the launcher opens on the way played last, a room's menu on Host");
            File.WriteAllText(ini, "[opensmash]\nupnp_warn = off\n"); Room("mods"); s.Activate("play:room:join"); Set("_roomTyped", "3Z00003F43"); Step(); Start(host: false);
            Check(Room("mods") == "play:room:host" && Room("vanilla") == "play:room:host", "after one was joined a room's menu still starts on Host");
            s.OpenPlayMenu("mods/room/code"); s.OpenPlayMenu("mods/room"); Check(On() == "play:room:join", "back from the code is on Join");
            Again(); Check(On() == "play:open:vanilla", "and the launcher opens on the way that was started last without a room");
            Check(!File.ReadAllText(ini).Contains("room_last"), "nothing is written down about it");
        }
        finally { MainWindow.AsksForController = asks; }

        // ---- F11 and Alt+Enter: the window as large as the screen, and back ----
        s.Navigate("play"); s.OpenPlayMenu("vanilla"); Step(); asked.Clear();
        Key(PhysicalKey.Enter, RawInputModifiers.Alt); Check(asked.SequenceEqual(["max"]), "Alt+Enter on Play makes the window large and does not start the game");
        Key(PhysicalKey.F11); Check(asked.SequenceEqual(["max", "max"]), "F11 too");
        asked.Clear(); for (int i = 0; i < 5; i++) window.KeyPressQwerty(PhysicalKey.F11, 0); Check(asked.SequenceEqual(["max"]), "held down it does so once"); window.KeyReleaseQwerty(PhysicalKey.F11, 0);
        Key(PhysicalKey.F11); Check(asked.Count == 2, "and again after it was let go"); asked.Clear(); Key(PhysicalKey.Enter); Check(asked.SequenceEqual(["play"]), "Enter alone still plays");
        s.Navigate("mods"); s.Alert("Title", "Words"); Step(); asked.Clear(); Key(PhysicalKey.F11); Check(asked.SequenceEqual(["max"]) && s.HasPrompt, "over a box it leaves the box open"); Key(PhysicalKey.Escape);
        window.KeyPressQwerty(PhysicalKey.F11, 0); s.FrozenTime += 3; asked.Clear(); window.KeyPressQwerty(PhysicalKey.F11, 0); window.KeyReleaseQwerty(PhysicalKey.F11, 0); Check(asked.SequenceEqual(["max"]), "one that was let go over another window is not taken for held");

        // ---- Ctrl+F: the search of Mods ----
        void Mods() { s.SetMods(JsonSerializer.Serialize(new { mods = Enumerable.Range(0, 40).Select(i => new { name = "Mod " + i, title = "Mod " + i, enabled = i % 3 != 0, category = "Stages", author = "Ann" }) })); s.Navigate("news"); s.Navigate("mods"); Step(); }
        Mods(); Key(PhysicalKey.F, RawInputModifiers.Control); Check((bool)Get("_modFindOn")! && (string)Get("_modFind")! == "", "Ctrl+F in Mods goes into the search");
        window.KeyTextInput("39"); Step(); Check((string)Get("_modFind")! == "39" && ((System.Collections.ICollection)Get("_modLines")!).Count == 1, "what is typed is searched"); Key(PhysicalKey.Escape); Check(!(bool)Get("_modFindOn")! && s.CurrentView == "mods", "Esc leaves the search first");
        s.Navigate("settings"); Step(); Key(PhysicalKey.F, RawInputModifiers.Control); Check(s.CurrentView == "settings" && !(bool)Get("_modFindOn")!, "elsewhere it does nothing");

        // ---- Home and End: the ends of the long lists ----
        Mods(); int first = 2; Set("_modBar", ""); Set("_sel", first + 3); Step();   // (the two tiles over the list come first)
        Key(PhysicalKey.End); Check((int)Get("_sel")! == first + 39 && (int)Get("_modScroll")! > 0, "End in Mods is the last mod, in view");
        Key(PhysicalKey.Home); Check((int)Get("_sel")! == first && (int)Get("_modScroll")! == 0, "Home the first"); asked.Clear(); Key(PhysicalKey.Enter); Check(asked.SequenceEqual(["mods:set"]), "Enter goes on from there");
        s.SetNews(Enumerable.Range(0, 11).Select(i => new Notice { Id = "n" + i, Title = "Post " + i, Text = "Some words." }).ToList()); s.Navigate("news"); Step();
        Key(PhysicalKey.End); Check((int)Get("_newsSel")! == 10, "End in News is the last post"); Key(PhysicalKey.Home); Check((int)Get("_newsSel")! == 0, "Home the first");
        var made = LaunchPresets.Load(root); foreach (string name in new[] { "A", "B", "C" }) made.Add(name, [.. Enumerable.Range(0, 30).Select(i => "Mod " + i)], null);
        made.Save(root); s.Navigate("presets"); Step(); var presets = (LaunchPresets)Get("_presets")!; Key(PhysicalKey.End); Check((string)Get("_presetEdit")! == presets.Presets[^1].Id, "End in Presets is the last preset"); Key(PhysicalKey.Home); Check((string)Get("_presetEdit")! == presets.Presets[0].Id, "Home the first");
        Set("_presetFocus", "ps:mod:0"); Step(); Key(PhysicalKey.End); Check((string)Get("_presetFocus")! == "ps:mod:29" && (int)Get("_presetModFirst")! > 0, "and in a preset's mods the last of them, in view"); Key(PhysicalKey.Home); Check((string)Get("_presetFocus")! == "ps:mod:0", "and the first");
        s.SetMods("{\"mods\":[]}"); s.Navigate("mods"); Step(); Key(PhysicalKey.End); Key(PhysicalKey.Home); Check(s.CurrentView == "mods", "without a mod they do nothing");

        // ---- work that is left alone for a while keeps the PC awake, as the first build does (Linux: a stand-in for systemd-inhibit says when it is asked) ----
        if (OperatingSystem.IsLinux())
        {
            string bin = Directory.CreateDirectory(Path.Combine(root, "bin")).FullName, note = Path.Combine(root, "awake"), seen = Path.Combine(root, "seen"), stand = Path.Combine(bin, "systemd-inhibit"), path = Environment.GetEnvironmentVariable("PATH")!;
            string shNote = note.Replace("'", "'\\''"), pySeen = seen.Replace("\\", "\\\\").Replace("'", "\\'");   // (the whole run's folder has an apostrophe in its name)
            File.WriteAllText(stand, $"#!/bin/sh\necho $$ > '{shNote}'\nexec sleep 300\n"); File.SetUnixFileMode(stand, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            foreach (string tool in new[] { "data_location.py", "build_game.py" }) File.WriteAllText(Path.Combine(root, "tools", tool), $"import os,time\nfor i in range(1200):\n    if os.path.exists('{pySeen}'): break\n    time.sleep(.05)\n");   // (each job goes on until it was seen that the PC is kept awake, not for a time)
            bool Awake() => File.Exists(note) && File.ReadAllText(note).Trim() is { Length: > 0 } id && Directory.Exists("/proc/" + id);
            void Job(string what, bool holds, Func<Task> start)
            {
                File.Delete(note); File.Delete(seen); var job = start(); bool held = false; var end = DateTime.UtcNow.AddSeconds(120);
                while (!job.IsCompleted) { Dispatcher.UIThread.RunJobs(); if (!held && Awake()) { held = true; File.WriteAllText(seen, ""); } if (DateTime.UtcNow > end) throw new TimeoutException(what); Thread.Sleep(5); }
                for (int i = 0; i < 3000 && Awake(); i++) Thread.Sleep(10);
                Check(held == holds && !Awake(), $"{what}: the PC {(holds ? "stays awake until it is over" : "may sleep")}"); Set("_modalShown", null); Step();
            }
            Task Call(string method, params object?[] with) => (Task)typeof(MainWindow).GetMethod(method, Any)!.Invoke(window, with)!;
            Environment.SetEnvironmentVariable("PATH", bin + ":" + path);
            try
            {
                Job("HDR's install", true, () => Call("HdrJob", "Installing HDR", (Func<CancellationToken, Task>)(async _ => { for (int i = 0; i < 6000 && !File.Exists(seen); i++) await Task.Delay(10); }), true));
                Job("switching HDR off, a moment's work", false, () => Call("HdrJob", "Uninstalling HDR", (Func<CancellationToken, Task>)(_ => Task.Delay(300)), false));
                Job("moving the game's files", true, () => Call("MoveStorage", Path.Combine(root, "elsewhere")));
                Job("rebuilding the game", true, () => Call("RebuildAll"));
            }
            finally { Environment.SetEnvironmentVariable("PATH", path); }
        }
        window.Close();
    }
}
