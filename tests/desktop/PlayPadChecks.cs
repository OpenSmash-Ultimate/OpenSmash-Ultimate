using System.Reflection;
using System.Text.Json;
using Avalonia.Headless;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Core.Arena;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// Play and what it opens with a controller alone: how many presses the usual things take, what is picked first, and that back leads
// where one came from. A simulated pad; nothing is started. Alone: --play-pad (OPENSMASH_TEST_SCREENSHOT: a picture of each end).
static class PlayPadChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static readonly PadDevice Pad = new(5, "XInput Controller #1", "xbox360", "0300fa67380700002647000000017801");

    public static void Run(string temporary)
    {
        string root = Path.Combine(temporary, "play-pad");
        foreach (string d in new[] { "tools", "runtime", "build", "mods", "config", "dump/hdr", "skyline/plugins" }) Directory.CreateDirectory(Path.Combine(root, d));
        File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        File.WriteAllText(Path.Combine(root, "tools", "hdr_pin.json"), "{\"version\": \"v0.50.12\", \"package\": {\"size\": 1000, \"sha256\": \"AA\"}, \"deltas\": []}");
        File.WriteAllText(Path.Combine(root, "build", "launch_mode.txt"), "vanilla\n");
        string game = new Project(root, Project.CurrentPlatform).GameExecutable; Directory.CreateDirectory(Path.GetDirectoryName(game)!); File.WriteAllText(game, "stand-in");
        var window = new MainWindow([], root, enableBackgroundActions: false); window.Show(); (window.Width, window.Height) = (1280, 720);
        var s = window.Surface; s.FrozenTime = 50; s.HdrSupported = s.ArenaSupported = true;
        var pads = new PadMenuChecks.FakePads(); pads.List.Add(Pad); s.PadSourceFactory = () => pads;
        object? Get(string field) => typeof(ClassicSurface).GetField(field, Any)!.GetValue(s);
        void Set(string field, object? value) => typeof(ClassicSurface).GetField(field, Any)!.SetValue(s, value);
        object? Of(string property) => typeof(ClassicSurface).GetProperty(property, Any)!.GetValue(s);
        LaunchPresets All() => (LaunchPresets)Get("_presets")!;
        void Step(double t = 1) { s.FrozenTime += t; s.InvalidateVisual(); Dispatcher.UIThread.RunJobs(); using (window.CaptureRenderedFrame()) { } s.PollMenuPads(); Dispatcher.UIThread.RunJobs(); }
        void Press(string control)
        {
            s.FrozenTime += .4; pads.Held.Add(control); s.PollMenuPads(); pads.Held.Remove(control); s.PollMenuPads(); Dispatcher.UIThread.RunJobs(); Step(); Step();
        }
        // where one is, and what confirm would press
        string At()
        {
            if (Get("_board") != null || s.HasPrompt) return (string)Get("_hover")!;
            if (s.CurrentView == "play") { var choices = (string[])Of("PlayChoices")!; return choices[Math.Clamp((int)Get("_sel")!, 0, choices.Length - 1)]; }
            if (s.CurrentView == "presets") return (string)Get("_presetFocus")! is { Length: > 0 } f ? f : (string)Get("_presetFramed")!;
            return s.CurrentView + (s.CurrentView == "settings" && s.InColumn ? ":list" : "");
        }
        string Hint(string sign) => s.Hints().FirstOrDefault(h => h.Signs.Any(q => ClassicSurface.SignName(q) == sign))?.What ?? "";
        var asked = new List<string>(); s.ActionRequested += asked.Add;
        void Say(bool ok, string what) { if (!ok) throw new Exception($"FAIL Play by controller: {what} (on {At()} of {s.CurrentView}, asked for {string.Join(", ", asked)})"); Console.WriteLine("PASS Play by controller: " + what); }
        string? shots = Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT") is { } to ? Path.GetDirectoryName(to) : null; int shot = 0;
        void Home() { Set("_usedPad", Pad); Set("_used", Enum.ToObject(typeof(ClassicSurface).GetNestedType("UsedLast", Any)!, 2)); Set("_keys", true); s.Navigate("news"); Set("_playWas", ""); s.Navigate("play"); Step(); Step(); asked.Clear(); }
        // presses from Play's panels (or from where one is), as U D L R, A B X Y, S = start, l r = shoulders; where they end
        void Go(string presses, string end, string what, bool home = true)
        {
            if (home) Home();
            foreach (char c in presses) Press(c switch { 'U' => "dpup", 'D' => "dpdown", 'L' => "dpleft", 'R' => "dpright", 'A' => "south", 'B' => "east", 'X' => "west", 'Y' => "north", 'S' => "start", 'l' => "leftshoulder", _ => "rightshoulder" });
            if (shots != null) { Step(); using var f = window.CaptureRenderedFrame(); f!.Save(Path.Combine(shots, $"play-pad-{shot++:00}-{presses}.png")); }
            Say(At() == end, $"{what}: {presses.Length} presses");
        }

        // ---- a start ----
        void Again() { var project = s.Project; s.SetProject(null); s.SetProject(project); Step(); Step(); }
        Again(); Say(At() == "play:open:vanilla", "the launcher opens on the way that was played last");
        string ranked = Path.Combine(root, "build", "work", "start_seconds_ranked.txt"), last = Path.Combine(root, "build", "launch_mode.txt"); Directory.CreateDirectory(Path.GetDirectoryName(ranked)!); File.WriteAllText(ranked, "9");
        File.SetLastWriteTimeUtc(last, DateTime.UtcNow.AddHours(-1)); Again(); Say(At() == "play:open:arena", "on Ranked, if that was it"); File.SetLastWriteTimeUtc(ranked, DateTime.UtcNow.AddHours(-2)); Again();
        Go("AA", "play:vanilla", "the way played last is started again", home: false); Say(asked.Contains("play"), "the game is asked for");
        Go("RDAA", "play:vanilla", "Vanilla from the large panel"); Say(asked.Contains("play"), "the game is asked for");

        foreach (var (way, end) in new[] { ("", "play:open:arena"), ("R", "play:open:mods"), ("D", "play:open:hdr"), ("DR", "play:open:vanilla"), ("DRADAD", "play:room:join") }) Go(way, end, "the way to " + end);
        // ---- pages opened from a menu lead back to it ----
        var mods = Enumerable.Range(0, 14).Select(i => new { name = "Mod " + i, title = "Mod " + i, enabled = i % 3 != 0, category = "Stages", author = "Ann" }).ToArray();
        s.SetMods(JsonSerializer.Serialize(new { mods }));
        Go("DRADRA", "settings", "Controls from Vanilla"); Go("B", "play:vanilla:pad", "back from Controls is on its tile", home: false);
        Go("DRADRA", "settings", "Controls again"); Press("dpleft"); for (int i = 0; i < 6 && At() == "settings"; i++) Press("dpleft");
        if (At() == "settings:list") Go("B", "play:vanilla:pad", "from the categories too", home: false);
        s.Arena.State = ArenaChecks.States()["ready"]; s.Community.HasApp = true;
        Home(); s.OpenPlayMenu("arena"); Step(); s.Activate("play:arena:board"); Step(); Say(s.CurrentView == "profile", "Ranked's Leaderboard opens"); Go("B", "play:arena:board", "back from the leaderboard", home: false);
        Home(); s.OpenPlayMenu("arena"); Step(); s.Activate("play:arena:settings"); Step(); Say(s.CurrentView == "settings", "Ranked's Settings open"); Go("B", "play:arena:settings", "back from Ranked's settings", home: false);

        // ---- presets ----
        Home(); s.Navigate("mods_home"); Step(); s.Activate("act:presets"); Step(); Step(); Say(At() == "ps:new", "Presets from the Mods menu (" + At() + ")"); Go("A", "ps:ask:save", "a new preset starts on its main answer", home: false);
        Go("UA", "key:q", "its name is typed on the screen", home: false); Press("south"); Go("S", "ps:ask:save", "and Done goes on to the main answer", home: false); Press("south");
        Say(All().Presets is [{ Name: "q", Mods.Count: 0 }] && At() == "ps:add", "a new preset has no mods, and Add mods is next"); string first = "ps:sel:" + All().Presets[0].Id;
        Go("AADADAS", "ps:add", "three mods are ticked, and Start adds them", home: false); Say(All().Presets[0].Mods.Count == 3, "they are in the preset");
        Go("B", first, "back is on the preset in the list", home: false); Go("D", first, "Down at the end of the list stays there", home: false);
        Go("A", "ps:use", "into it", home: false); Go("DDY", "ps:mod:0", "one is taken out", home: false); Say(All().Presets[0].Mods.Count == 2 && !s.HasPrompt, "at once");
        Go("B", first, "back is on the preset in the list again", home: false); Say(Hint("Y") == "Delete" && Hint("Menu") == "Play", "the help bar says what the upper button and Start do");
        Go("B", "mods_home", "and again on the Mods menu", home: false);
        asked.Clear(); Go("AS", first, "Start plays the chosen preset", home: false); Say(asked.Contains("play") && All().Default == All().Presets[0].Id && s.LaunchMode == "mods", "it is the one Modded plays from now on");
        asked.Clear(); Go("U", "ps:new", "Up is the bar for a new one", home: false); Go("S", "ps:new", "where Start does nothing", home: false); Say(asked.Count == 0 && Hint("Menu") == "", "and is not shown");
        All().Presets[0].Mods.Add("gone"); Press("dpdown"); Go("S", "modal:yes", "a preset that lacks a mod says so, and offers to open it", home: false); Say(asked.Count == 0, "and is not started"); Press("east");
        All().Presets[0].Mods.Remove("gone");
        Go("RAA", "play:mods", "the preset played last"); Say(asked.Contains("play"), "the game is asked for");

        // ---- a private room ----
        Go("DRADADDA", "play:room:friends", "opening the friends list"); Say(asked.Contains("room:friends"), "friends requested");
        // Verify themed in-app Friends page and Back returning to Private Room
        s.OpenFriendsPage("mods", "Cesar#0001");
        s.SetFriendsState(
        [
            new FriendEntry("Alex#1042", "friend", true, true, "N4K2M-9P3QT", true, "invite", "pending", true, false, "N4K2M-9P3QT"),
            new FriendEntry("Daniel#7721", "friend", true, false, "E2ABC-DEFGN", false, "invite", "accepted", false, true, "E2ABC-DEFGN"),
            new FriendEntry("Carlos#3310", "friend", true, true, null, false, null, null, false, false, null),
            new FriendEntry("Miguel#5504", "friend", true, false, null, false, null, null, false, false, null),
            new FriendEntry("Sofia#8890", "received", false, false, null, false, null, null, false, false, null),
            new FriendEntry("Mateo#4120", "friend", false, false, null, false, null, null, false, false, null),
        ], "Paired with Daniel#7721 as Host. Start when ready!", false, false, true, true,
        new FriendPairState(true, "E2ABC-DEFGN", "Daniel#7721", false, "invite", false));
        Step(); Step();
        Say(s.CurrentView == "friends", "themed friends page opens");
        if (Environment.GetEnvironmentVariable("SSBU_TEST_PICTURES") is { Length: > 0 } friendsPicDir)
        {
            Directory.CreateDirectory(friendsPicDir);
            using var ff = window.CaptureRenderedFrame();
            ff?.Save(Path.Combine(friendsPicDir, "friends-themed.png"));
        }
        Go("B", "play:room:friends", "back from themed friends returns to Private Room", home: false);
        Go("DRADAA", "play:room:host", "hosting a room"); Say(asked.Contains("room:host"), "the room is asked for");
        Go("DRADADA", "key:0", "joining starts on the keyboard for the code"); Say(Hint("B") == "Cancel", "with nothing typed back leaves it");
        Go("AB", "key:0", "back takes a letter away", home: false); Go("B", "play:room:code", "and leaves the empty keyboard", home: false); Go("B", "play:room:join", "then the page", home: false); Go("BB", "play:open:vanilla", "and so on to the panels", home: false);
        Go("DRADADA", "key:0", "the keyboard again"); foreach (char c in "3Z00003F43") s.Activate("key:" + char.ToLowerInvariant(c)); Step(); Say(At() == "key:done", "a whole code goes on to Done");
        Go("AA", "play:room:go", "Done, then Join", home: false); Say(asked.Contains("room:join"), "the room is joined");
        var warned = s.RoomWarn("The host does not answer", "Words", "Try again", "Join anyway", main: true); Step(); Step(); Say(At() == "modal:yes", "a host that does not answer: the box starts on Try again"); Press("east"); Say(warned.Result == "no", "back answers it");
        // (SSBU_TEST_PICTURES=<folder>: what the player sees)
        void Picture(string name) { if (Environment.GetEnvironmentVariable("SSBU_TEST_PICTURES") is { Length: > 0 } to) { Step(3); using var f = window.CaptureRenderedFrame(); f?.Save(Path.Combine(to, name + ".png")); } }
        foreach (bool behind in new[] { true, false })
        {
            var router = s.RouterWarn(behind); Step(); Step(); Picture(behind ? "router-behind" : "router-refuses");
            Say(At() == "modal:yes", "a router that keeps friends out: the box starts on Host online"); Press("south"); Say(router.Result == "yes", "and confirm takes it");
            router = s.RouterWarn(behind); Step(); s.Activate("modal:also"); Say(router.Result == "also", "hosting all the same is there too");
        }
        if (Environment.GetEnvironmentVariable("SSBU_TEST_PICTURES") is { Length: > 0 })
            foreach (string tongue in new[] { "de", "fr", "ja" })
            {
                Environment.SetEnvironmentVariable("SSBU_UI_LANGUAGE", tongue); OpenSmash.Launcher.UiLocale.Select(tongue);
                _ = s.RouterWarn(true); Step(); Picture("behind-" + tongue); s.Activate("modal:no"); Environment.SetEnvironmentVariable("SSBU_UI_LANGUAGE", null); OpenSmash.Launcher.UiLocale.Select("en");
            }
        Home();
        // (a friend types the code of a room in the lobby where a room code goes)
        Set("_roomTyped", ""); asked.Clear(); Go("DRADADA", "key:0", "the keyboard for a lobby room's code"); foreach (char c in "E2ABCDEFGN") s.Activate("key:" + char.ToLowerInvariant(c)); Step(); Say(At() == "key:done", "a lobby room's code is a whole code");
        Go("AA", "play:room:go", "Done, then Join", home: false); Say(asked.Contains("room:join") && s.RoomCode == "E2ABC-DEFGN", "and it is joined");

        // ---- confirm twice: starts the game, and neither ends nor begins a download ----
        void Quick(string control) { pads.Held.Add(control); s.PollMenuPads(); pads.Held.Remove(control); s.PollMenuPads(); Dispatcher.UIThread.RunJobs(); Step(.12); }
        void Twice(string menu) { Home(); s.OpenPlayMenu(menu); Step(); Set("_sel", 0); if (menu != "") { s.OpenPlayMenu(""); Step(); asked.Clear(); } Quick("south"); Quick("south"); }
        s.HdrJobStart("Installing HDR", true); s.HdrJobPercent(20);
        Go("RDLAA", "modal:no", "confirm twice under HDR's install asks"); Go("A", "hdr:cancel", "a third time keeps installing", home: false); Say(asked.Count == 0 && !s.HasPrompt, "it still installs");
        Go("A", "modal:no", "Cancel asks first", home: false); Go("RA", "hdr:cancel", "and Stop stops it", home: false); Say(asked.SequenceEqual(["hdr:cancel"]), "HDR's install is stopped");
        asked.Clear(); Press("south"); Say(s.HasPrompt, "asked again"); s.HdrJobEnd(); Step(.05); Say(!s.HasPrompt, "the install ended under the question: it goes"); Quick("south"); Say(asked.Count == 0, "and a press meant for it does nothing");
        s.HdrJobStart("Installing HDR", true); Step(); Home(); s.OpenPlayMenu("hdr"); Step(); Press("south"); s.HdrStopping = true; Press("dpright"); Quick("south"); Say(!asked.Contains("hdr:cancel"), "one that stops already is not stopped again"); s.HdrJobEnd(); Step();
        s.Arena.State = ArenaChecks.States()["installing"]; Twice("arena"); Quick("south"); Say(!asked.Contains("arena:cancel"), "SSBU Arena's install is not stopped by confirm pressed three times");
        if (s.HasPrompt) Press("east"); Go("A", "modal:no", "its Cancel asks too", home: false); Go("RA", "play:arena", "and Stop stops it", home: false); Say(asked.Contains("arena:cancel"), "SSBU Arena's install is stopped");
        s.Arena.State = ArenaChecks.States()["not-installed"]; Twice("arena"); Say(!asked.Contains("arena:install") && At() == "play:arena", "confirm twice on Ranked opens its menu and installs nothing"); Press("south"); Say(asked.Contains("arena:install"), "a press later Install does");
        Twice("hdr"); Say(!asked.Contains("hdr:install") && At() == "hdr:install", "nor on HDR"); Press("south"); Say(asked.Contains("hdr:install"), "there too a press later");
        s.Arena.State = ArenaChecks.States()["ready"]; Twice("vanilla"); Say(asked.Contains("play"), "on Vanilla it plays");

        // ---- what was played last is gone ----
        void Last(string mode) { File.WriteAllText(last, mode + "\n"); File.SetLastWriteTimeUtc(last, DateTime.UtcNow); s.OpenPlayMenu(""); Again(); }
        Last("hdr"); Say(At() == "play:open:mods", "HDR was played last and is not there any more: Modded");
        Directory.CreateDirectory(Path.Combine(root, "mods", "hdr", "ui")); foreach (string m in new[] { "hdr-assets", "hdr-stages" }) Directory.CreateDirectory(Path.Combine(root, "mods", m));
        File.WriteAllText(Path.Combine(root, "mods", "hdr", "ui", "hdr_version.txt"), "v0.50.12-beta\n"); File.WriteAllText(Path.Combine(root, "dump", "hdr", "installed.json"), "{\"version\": \"v0.50.12\", \"pin\": \"aa\"}");
        s.HdrFiles?.Forget(); Last("hdr"); Say(At() == "play:open:hdr", "HDR is there: HDR"); s.HdrSupported = false; Again(); Say(At() == "play:open:mods", "HDR is not offered on this PC: Modded"); s.HdrSupported = true;
        Last("something else\0"); Say(At() == "play:open:mods", "a name nobody knows: Modded");
        File.SetLastWriteTimeUtc(ranked, DateTime.UtcNow.AddHours(1)); Again(); Say(At() == "play:open:arena", "Ranked was played last");
        s.Arena.State = ArenaChecks.States()["not-installed"]; Again(); Say(At() == "play:open:mods", "SSBU Arena was removed since: Modded"); s.Arena.State = ArenaChecks.States()["ready"]; File.Delete(ranked);
        Say(All().Default != null && All().Playing != LaunchPresets.AllId, "a preset is what Modded plays"); Home(); s.Navigate("mods_home"); Step(); s.Activate("act:presets"); Step(); Step(); Say(At() == "ps:sel:" + All().Default, "Presets starts on it (" + At() + ")"); Go("YRA", "ps:new", "it is deleted", home: false); Say(All() is { Default: null, Presets.Count: 0, Playing: LaunchPresets.AllId }, "Modded plays all mods again");
        asked.Clear(); Go("S", "ps:new", "Start has nothing to play", home: false); Say(asked.Count == 0, "and starts nothing"); Go("RAA", "play:mods", "Modded without it"); Say(asked.Contains("play"), "the game is asked for");
        Last("vanilla");

        // ---- something under way ----
        s.Arena.State = new(); Go("AAA", "play:back", "while SSBU Arena is looked for, confirm does not leave the menu"); Say((string)Get("_playOpen")! == "arena" && Hint("A") == "" && Hint("B") == "Back", "and only Back is shown");
        window.Close();
    }
}
