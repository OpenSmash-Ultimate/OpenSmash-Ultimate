using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;
using Place = OptionEdgeChecks.Place;

// Playing with others with unusual input and networks: room codes as chats and keyboards write them, server addresses as people type
// them, names longer than the game keeps, a lobby that answers late, a room hosted twice in a row. Everything is looked at before the
// first fault is reported (--odd-rooms runs only this).
static class OddRoomChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static readonly List<string> Failed = [];
    static void Check(bool ok, string message, string found = "") { Console.WriteLine((ok ? "PASS " : "FAIL ") + "odd rooms: " + message + (ok || found == "" ? "" : "   (" + found + ")")); if (!ok) Failed.Add(message); }

    public static void Run(string temporary)
    {
        Environment.SetEnvironmentVariable("SSBU_UI_LANGUAGE", null); Failed.Clear();
        foreach (var part in new Action<string>[] { Codes, CodePage, Servers, WhatPlaySays, Names, LateLobby, YuzuMode, Hosting, Travelled })
            try { part(temporary); } catch (Exception e) { Check(false, part.Method.Name + " ended early", (e.InnerException ?? e).ToString()); }
        UiLocale.Select("en");
        if (Failed.Count > 0) throw new Exception($"FAIL {Failed.Count} of the odd rooms:\n" + string.Join("\n", Failed));
    }

    const string Good = "3Z000-03F43";

    // ---- a code in what was copied
    static void Codes(string temporary)
    {
        foreach (var (what, text) in new[]
        {
            ("lower case", "3z000-03f43"), ("spaces around it", "  3Z000-03F43 \t"), ("a line end after it", "3Z000-03F43\r\n"), ("O for 0", "3ZOOO-O3F43"), ("an invite", "join me: 3Z000-03F43!"),
            ("a link", "https://example.com/join/3Z000-03F43?x=1"), ("quotes", "\u201C3Z000-03F43\u201D"), ("an emoji beside it", "\U0001F3AE3Z000-03F43\U0001F525"), ("Japanese around it", "コードは3Z000-03F43です"),
            ("full-width letters and digits", "３Ｚ０００－０３Ｆ４３"), ("full-width in a sentence", "部屋コード：３Ｚ０００－０３Ｆ４３ です"), ("full-width digits, a Latin dash", "３Z０００-０３F４３"), ("a minus sign", "3Z000\u221203F43"),
            ("a Japanese long mark for the dash", "3Z000\u30FC03F43"), ("spaces around the dash", "code 3Z000 - 03F43 ok"), ("a line that broke after the dash", "code: 3Z000-\n03F43"), ("half an emoji before it", "\uD83C 3Z000-03F43"),
            ("the game's own file", "Give your friends this room code to join: 3Z000-03F43 (or the address 127.0.1.1:7299)\nFriends on the same network can also use the room code 60N00-7G9KW.\nRoom: smash\n"),
        })
            { string? found; try { found = PrivatePlay.FindCode(text); } catch (Exception e) { found = e.GetType().Name; } Check(found == Good, "a code is found: " + what, found ?? "none"); }
        foreach (var (what, text) in new[] { ("nine letters", "3Z000-03F4"), ("eleven letters", "3Z000-03F431"), ("a U in it", "3U000-03F43"), ("a sentence", "see you at eight, bring the dock"), ("two numbers", "from 10000 to 20000"), ("Cyrillic look-alikes", "3Z000-03\u041543"), ("nothing", ""), ("only an emoji", "\U0001F3AE") })
            Check(PrivatePlay.FindCode(text) == null, "no code is made up: " + what, PrivatePlay.FindCode(text) ?? "");
    }

    static void CodePage(string temporary)
    {
        using var p = new Place(temporary, "code page", ("launcher.ini", "[opensmash]\njoin_code = " + Good + "\n"));
        string Typed() => (string)p.Get("_roomTyped"); int Sel() => (int)p.Get("_sel");
        void Open() { p.S.Navigate("play"); p.S.OpenRoomMenu("vanilla"); p.Frame(); p.S.Activate("play:room:join"); p.Frame(); }
        Open(); Check(p.S.RoomCode == Good && Sel() == 2, "the code of weeks ago is there, on Join", p.S.RoomCode + ", " + Sel());
        p.Window.KeyTextInput("6"); p.Frame(); Check(Typed() == "6", "the first letter of a new one takes its place", Typed());
        p.Press(PhysicalKey.Delete); p.Window.KeyTextInput("３ｚ０００－０３ｆ４３"); p.Frame(); Check(p.S.RoomCode == Good, "a Japanese keyboard's full-width letters are typed as the plain ones", p.S.RoomCode);
        p.Press(PhysicalKey.Delete); p.Window.KeyTextInput("3Z\U0001F3AE0\u041500"); p.Frame(); Check(Typed() == "3Z000", "an emoji or a letter of another alphabet is passed over", Typed());
        p.Press(PhysicalKey.Delete);
        void Paste(string text) { TopLevel.GetTopLevel(p.S)!.Clipboard!.SetTextAsync(text).GetAwaiter().GetResult(); p.Window.KeyPressQwerty(PhysicalKey.V, RawInputModifiers.Control); for (int i = 0; i < 5; i++) { Dispatcher.UIThread.RunJobs(); p.Frame(); } }
        Paste("部屋コード：３Ｚ０００－０３Ｆ４３ です"); Check(p.S.RoomCode == Good && Sel() == 2, "Ctrl+V of a Japanese message", p.S.RoomCode);
        Paste("no code here"); Check(p.S.RoomCode == Good, "a paste with no code leaves the one that is there", p.S.RoomCode); p.Shot("code-paste-none");
    }

    // ---- a server of one's own, as people type it
    static void Servers(string temporary)
    {
        using var p = new Place(temporary, "servers"); p.S.ChangeSetting("lobby", "custom");
        string Line() => p.Text("online_server.txt").Trim();
        foreach (var (typed, line) in new[]
        {
            ("my.host:39420", "my.host:39420"), ("My.Host:39420", "My.Host:39420"), (" my.host:39420 ", "my.host:39420"), ("http://my.host:39420", "my.host:39420"), ("HTTPS://my.host:39420/", "my.host:39420"),
            ("my.host:39420/lobby?x=1", "my.host:39420"), ("my.host : 39420", "my.host:39420"), ("192.168.1.20", "192.168.1.20:39420"), ("http://my.host/", "my.host:39420"), ("localhost", "localhost:39420"), ("localhost:5000", "localhost:5000"),
            ("１９２.１６８.１.２０：３９４２０", "192.168.1.20:39420"), ("3z000-03f43", "3Z000-03F43"), ("join me: 3Z000-03F43!", "3Z000-03F43"), ("３Ｚ０００－０３Ｆ４３", "3Z000-03F43"),
        })
        {
            p.S.ChangeSetting("server", "before.host:1"); p.S.ChangeSetting("server", typed);
            Check(Line() == line && p["server"] == line, "server typed as \"" + typed + "\"", Line() + ", shown " + p["server"]);
        }
        foreach (string typed in new[] { "my.host:0", "my.host:65536", "my.host:70000", "my.host:-1", "my.host:port", "[::1]:39420", "::1", "fe80::1%eth0", "my host", "my_friend's pc:39420 now", ":39420", "http://", "" })
        {
            p.S.ChangeSetting("server", "before.host:1"); p.S.ChangeSetting("server", typed);
            Check(Line() == "before.host:1" && p["server"] == typed.Trim(), "no server: \"" + typed + "\" is shown as typed, and the game's file keeps the last good one", Line() + ", shown " + p["server"]);
            Check(!p.S.ValidateSettingsForPlay() && p.S.HasPrompt, "and Play says so instead of starting: \"" + typed + "\""); if (typed == "my.host:70000") p.Shot("server-70000"); p.S.Activate("modal:yes"); p.Frame();
        }
        p.S.ChangeSetting("server", "https://eu.lobby.opensmashultimate.com:39421/"); Check(Line() == "auto", "the official lobby typed as one's own is the official lobby", Line());
        // (a file written by hand, which the launcher asks for the player's records)
        foreach (string hand in new[] { "my.host:70000", "http://my.host:39420", "[::1", "my.host:port" })
        {
            p.Outside("online_server.txt", hand + "\n"); File.WriteAllText(Path.Combine(p.Root, "netplay_id.txt"), "0123456789abcdef 0123456789abcdef\n");
            using var soon = new CancellationTokenSource(300); string end = "";
            try { DiscordAccount.Records(p.Root, soon.Token).Wait(9000); } catch (Exception e) { end = (e.InnerException ?? e).GetType().Name; }
            Check(end == "", "a server no address can be made of does not end the look for the player's records: " + hand, end);
        }
    }

    static void WhatPlaySays(string temporary)
    {
        using var p = new Place(temporary, "play says", ("online_server.txt", "off\n"));
        string Line() => p.Text("online_server.txt").Trim();
        p.S.ChangeSetting("lobby", "custom"); Check(Line() == "off" && !p.S.ValidateSettingsForPlay() && p.S.HasPrompt, "Your own server without an address: Play asks for one", Line()); p.Shot("server-empty"); p.S.Activate("modal:yes"); p.Frame();
        p.S.ChangeSetting("lobby", "private"); Check(Line() == "off" && !p.S.ValidateSettingsForPlay() && p.S.HasPrompt, "Private lobby without a code: Play asks for one", Line()); p.S.Activate("modal:yes"); p.Frame();
        p.S.ChangeSetting("code", " our\u3000lobby\t7 "); Check(Line().EndsWith(":39421 ourlobby7") && p["code"] == "ourlobby7", "a lobby code loses every kind of space: the game's line is cut at one", Line());
        p.S.Navigate("news"); p.S.Navigate("settings"); Check(p["lobby"] == "private" && Line().StartsWith("eu."), "a choice made is there after another page", p["lobby"]);
        // (one still without its address or code, too: it went back to the last mode with the page, and Play went there)
        p.S.ChangeSetting("lobby", "offline"); p.S.ChangeSetting("lobby", "custom"); p.S.Navigate("news"); p.S.Navigate("settings"); Check(p["lobby"] == "custom" && Line() == "off", "Your own server without its address is still chosen after another page", p["lobby"] + ", " + Line());
        // (from Play: OK leads to the row, back to the menu; Escape stays)
        p.S.ChangeSetting("lobby", "custom"); p.S.Navigate("play"); p.S.Activate("play:open:vanilla"); p.Frame();
        p.S.ValidateSettingsForPlay(); p.Frame(); p.Press(PhysicalKey.Escape); Check(!p.S.HasPrompt && p.S.CurrentView == "play" && (string)p.Get("_playOpen") == "vanilla", "Escape on the question stays in Play", p.S.CurrentView);
        p.S.ValidateSettingsForPlay(); p.Frame(); p.Press(PhysicalKey.Enter); p.Frame(); string row = ((Array)p.Call("GetVisibleSettings")!).GetValue((int)p.Get("_sel")) is { } at0 ? (string)at0.GetType().GetField("Key")!.GetValue(at0)! : "";
        Check(p.S.CurrentView == "settings" && row == "server" && !p.S.HasPrompt, "OK leads to Server address", p.S.CurrentView + ", " + row); p.Shot("server-row");
        p.Press(PhysicalKey.Enter); Check(p.Box.IsVisible, "where Enter opens the text box"); p.Press(PhysicalKey.Escape); p.Call("GoBack"); p.Frame(); Check(p.S.CurrentView == "play" && (string)p.Get("_playOpen") == "vanilla", "and back leads to Vanilla's menu", p.S.CurrentView + " " + p.Get("_playOpen"));
        // (Direct connections is off on the official servers because the launcher writes it: by way of Offline it stayed so, and a LAN room was not announced)
        string Direct(params string[] modes) { foreach (string mode in modes) { p.S.ChangeSetting("lobby", mode); p.S.Navigate("play"); p.S.Navigate("settings"); } return p.Text("online_direct.txt").Trim(); }
        Check(Direct("auto", "lan") == "on" && Direct("auto", "offline", "lan") == "on", "from the official servers to LAN, by way of Offline too: Direct connections is on", p.Text("online_direct.txt").Trim());
        p.S.ChangeSetting("direct", "off"); Check(Direct("offline", "lan") == "off", "an Off of the player's own stays through Offline", p.Text("online_direct.txt").Trim());
        // (lines written by hand: what the game can use is played, http:// is taken off)
        foreach (var (hand, line) in new[] { ("my.host", "my.host:39420"), ("http://my.host:39420", "my.host:39420"), ("my.host:39420 abc", "my.host:39420 abc"), ("3z000-03f43", "3Z000-03F43") })
        {
            p.Outside("online_server.txt", hand + "\n"); p.Open(); Check(p.S.ValidateSettingsForPlay() && Line() == line && !p.S.HasPrompt, "a server written by hand plays: " + hand, Line()); if (p.S.HasPrompt) { p.S.Activate("modal:yes"); p.Frame(); }
        }
        foreach (var (at, mode) in new[] { ("off", "offline"), ("lan", "lan") })
        {   // (Host and Join win over the Online mode, and leave it as it is: runtime/net_relay.c private_target)
            p.S.ChangeSetting("lobby", mode); p.S.PrivatePlay = PrivatePlay.Environment(true, ""); Check(p.S.ValidateSettingsForPlay() && Line() == at && !p.S.HasPrompt, "a room with Online mode " + mode + ": nothing in the way, the mode kept", Line()); p.S.PrivatePlay = null;
        }
        // (a region that is no longer there, and one measured by nothing)
        Directory.CreateDirectory(p.Config); File.WriteAllText(p.At("server_region.txt"), "asia\n"); File.WriteAllText(p.At("server_region_auto.txt"), "asia 20 1\n"); p.S.ChangeSetting("lobby", "auto"); p.Open();
        Check(p["region"] == "auto" && p.Text("server_region.txt") == "asia\n", "a region that is gone shows as Closest, which the game goes by then", p["region"]);
        p.S.ChangeSetting("online_delay", "25"); Check(p.Text("online_delay.txt").Trim() == "25", "an input delay of 25"); p.Tab("Online"); p.Shot("online-rows");
        p.S.ChangeSetting("max_ping", "75"); Check(p.Text("online_max_ping.txt").Trim() == "75" && p.Shown("max_ping") == "75 ms", "a max ping of 75", p.Shown("max_ping"));
        p.S.ChangeSetting("max_ping", "off"); Check(p.Text("online_max_ping.txt").Trim() == "off" && p.Shown("max_ping") == "Off", "max ping off", p.Shown("max_ping"));
        p.S.ChangeSetting("online_delay", "0"); Check(p.Text("online_delay.txt").Trim() == "0" && p.Shown("online_delay") == "0 frames", "an input delay of 0", p.Shown("online_delay"));
    }

    // ---- names: the game keeps 32 bytes (net_relay.c NAME_LEN), a Japanese letter is three, an emoji four
    static void Names(string temporary)
    {
        using var p = new Place(temporary, "names");
        string Name() => p.Text("online_name.txt").TrimEnd('\n', '\r');
        foreach (var (typed, name) in new[]
        {
            ("A", "A"), ("   ", ""), ("Player One", "Player One"), (new string('x', 32), new string('x', 32)), ("さくらんぼうさくらんぼう", "さくらんぼうさくらん"), ("\U0001F3AE\U0001F3AE\U0001F3AE\U0001F3AE\U0001F3AE\U0001F3AE\U0001F3AE\U0001F3AE\U0001F3AE", string.Concat(Enumerable.Repeat("\U0001F3AE", 8))),
            ("\u05E9\u05DC\u05D5\u05DD", "\u05E9\u05DC\u05D5\u05DD"), ("two\twords", "two words"), ("Zoe\u0308Zoe\u0308Zoe\u0308Zoe\u0308Zoe\u0308Zoe\u0308Zoe\u0308", "Zoe\u0308Zoe\u0308Zoe\u0308Zoe\u0308Zoe\u0308Zoe\u0308Zo"),
        })
        {
            p.S.ChangeSetting("name", "Before"); p.S.ChangeSetting("name", typed);
            Check(Name() == name && p["name"] == name, "a name of " + System.Text.Encoding.UTF8.GetByteCount(typed) + " bytes is kept as far as the game keeps it, whole letters only", Name());
        }
        p.S.ChangeSetting("lobby", "private"); p.S.ChangeSetting("code", "さくらんぼうさくらんぼう"); Check(p.Text("online_server.txt").Trim().EndsWith(" さくらんぼうさくらん"), "and a lobby code too", p.Text("online_server.txt").Trim());
    }

    // ---- a lobby farther away than one question waits: its late answers are not quick ones to the next question
    static void LateLobby(string temporary)
    {
        using var lobby = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)); int port = ((IPEndPoint)lobby.Client.LocalEndPoint!).Port, late = 0; using var over = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var got = await lobby.ReceiveAsync(over.Token); int wait = late;
                    _ = Task.Run(async () => { await Task.Delay(wait); var no = new byte[12]; got.Buffer.AsSpan(0, 12).CopyTo(no); no[3] = 3; try { await lobby.SendAsync(no, 12, got.RemoteEndPoint); } catch (Exception) { } });
                }
            }
            catch (Exception) { }
        });
        var region = (ServerRegion)Activator.CreateInstance(typeof(ServerRegion), BindingFlags.Instance | BindingFlags.NonPublic, null, ["far", "Far", "127.0.0.1:" + port], null)!;
        late = 40; var near = ServerRegion.Ask(region, 3); Check(near.Length == 3 && near.All(ms => ms >= 35), "a lobby 40 ms away: three times of 40", string.Join(", ", near));
        late = 420; var far = ServerRegion.Ask(region, 3); Check(far.All(ms => ms >= 400), "a lobby 420 ms away is never taken for a near one", string.Join(", ", far));
        over.Cancel();
        Check(ServerRegion.Pick([-1, -1, -1]) == null && ServerRegion.Pick([-1, -1, 300])!.Id == "sa", "no answer from any region is no pick, one late answer is that region");
    }

    // ---- a room while Online mode is Yuzu room (the choice is Windows')
    static void YuzuMode(string temporary)
    {
        ClassicSurface.RoomsHere = true;
        try
        {
            using var p = new Place(temporary, "yuzu", ("launcher.ini", "[opensmash]\nonline_mode = yuzu\n")); File.WriteAllText(p.At("yuzu_client.json"), "{}"); Whole(p.Root);
            Check(p.S.RoomMode, "Online mode is Yuzu room"); p.S.Navigate("play"); p.S.PrivatePlay = PrivatePlay.Environment(true, "");
            var play = (Task)typeof(MainWindow).GetMethod("Play", Any)!.Invoke(p.Window, [])!;
            Check(!p.S.HasPrompt && p.S.CurrentView == "play" && p.S.StartingGame, "Host starts OpenSmash's own room, not the Yuzu one", p.S.CurrentView + (p.S.HasPrompt ? ", asked" : ""));
            typeof(MainWindow).GetMethod("StopStart", Any)!.Invoke(p.Window, []); Until(() => play.IsCompleted, "the start stops"); p.S.PrivatePlay = null;
        }
        finally { ClassicSurface.RoomsHere = null; }
    }

    static void Whole(string root)
    {
        var p = new Project(root, Project.CurrentPlatform);
        foreach (string folder in new[] { "dump/modules", "tools/linux", "build" }) Directory.CreateDirectory(Path.Combine(root, folder));
        File.WriteAllText(Path.Combine(root, "data.arc"), ""); File.WriteAllText(Path.Combine(root, "dump", "modules", "romfs.cfg"), Path.Combine(root, "data.arc") + "\n0\n");
        File.WriteAllText(p.GameExecutable, "stand-in"); File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), StartChecks.Mods);
        File.WriteAllText(Path.Combine(root, "status.json"), "{\"mods\":[],\"needs_build\":\"\",\"needs_refresh\":\"\",\"needs_build_vanilla\":\"\"}");
        // (the game: says what it was started with, and writes its room's address a moment later, as runtime/net_relay.c does)
        File.WriteAllText(Path.Combine(root, "tools", "linux", "play.sh"), """
        cd "$(dirname "$0")/../.."
        echo "${SSBU_PRIVATE_PLAY:-none}" >> asked
        [ -f netplay_address.txt ] && echo old >> asked
        echo "[gfx] window ready (stand-in)"; sleep .5
        [ -f address ] && cp address netplay_address.txt
        while [ -f held ]; do sleep .1; done; exit 0
        """);
    }

    static void Until(Func<bool> done, string what)
    {
        var end = DateTime.UtcNow.AddSeconds(30);
        while (!done()) { Dispatcher.UIThread.RunJobs(); if (DateTime.UtcNow > end) throw new TimeoutException(what); Thread.Sleep(5); }
    }

    // ---- a room hosted: its code is where the page says, never the one of the last time, and the next Play knows nothing of it
    static void Hosting(string temporary)
    {
        if (!OperatingSystem.IsLinux()) { Console.WriteLine("note: hosting itself is checked on Linux"); return; }
        using var p = new Place(temporary, "hosting", ("online_server.txt", "off\n")); Whole(p.Root); string In(string file) => Path.Combine(p.Root, file);
        var clipboard = TopLevel.GetTopLevel(p.S)!.Clipboard!; string Copied() { var read = clipboard.TryGetTextAsync(); Until(() => read.IsCompleted, "the clipboard"); return read.Result ?? ""; }
        clipboard.SetTextAsync("something of mine").GetAwaiter().GetResult();
        File.WriteAllText(In("netplay_address.txt"), "Give your friends this room code to join: 60N00-7G9KW (or the address 193.80.7.129:39420)\n");   // (of the last time)
        File.WriteAllText(In("address"), "Give your friends this room code to join: " + Good + " (or the address 127.0.1.1:7299)\nRoom: smash\n"); File.WriteAllText(In("held"), "");
        var starts = new List<Task>(); p.S.ActionRequested += id => { if (id == "room:host") starts.Add((Task)typeof(MainWindow).GetMethod("StartRoom", Any)!.Invoke(p.Window, [true])!); };
        p.S.Navigate("play"); p.S.OpenRoomMenu("vanilla"); p.Frame(); p.Shot("host-page");
        p.S.Activate("play:room:host"); p.S.Activate("play:room:host");
        Until(() => File.Exists(In("asked")), "the game starts"); p.S.Activate("play:room:host");
        Until(() => File.Exists(In("netplay_address.txt")) && File.ReadAllText(In("netplay_address.txt")).Contains(Good), "the game's file");
        for (var end = DateTime.UtcNow.AddSeconds(4); DateTime.UtcNow < end && Copied() != Good; Thread.Sleep(20)) Dispatcher.UIThread.RunJobs();
        Check(Copied() == Good, "the room's code is copied, as the game does it on Windows", Copied());
        File.Delete(In("held")); Until(() => starts.All(t => t.IsCompleted), "the game ends");
        string asked = File.ReadAllText(In("asked")); Check(asked == "host\n", "Host pressed twice is one game, and the last room's code is gone before it starts", asked.Replace("\n", " "));
        Check(p.Text("online_server.txt").Trim() == "off" && p.S.PrivatePlay == null, "nothing of the room is left in the settings", p.Text("online_server.txt"));
        if (p.S.HasPrompt) { p.S.Activate("modal:yes"); p.Frame(); }
        clipboard.SetTextAsync("something of mine").GetAwaiter().GetResult(); File.Delete(In("asked"));
        var play = (Task)typeof(MainWindow).GetMethod("Play", Any)!.Invoke(p.Window, [])!; Until(() => play.IsCompleted, "a plain Play");
        Check(File.Exists(In("asked")) && File.ReadAllText(In("asked")).StartsWith("none\n") && Copied() == "something of mine", "the next plain Play is in no room, and copies nothing", (File.Exists(In("asked")) ? File.ReadAllText(In("asked")).Replace("\n", " ") : "not started") + Copied());
    }

    // ---- a launcher left open on a laptop that is somewhere else now
    static void Travelled(string temporary)
    {
        using var p = new Place(temporary, "travelled", ("server_region_auto.txt", "eu 20 1\n")); var asker = ServerRegion.Asker; string? was = Environment.GetEnvironmentVariable("SSBU_OFFICIAL_LOBBY");
        try
        {
            Environment.SetEnvironmentVariable("SSBU_OFFICIAL_LOBBY", null); int asked = 0;
            ServerRegion.Asker = (region, _) => { Interlocked.Increment(ref asked); return region.Id == "na-east" ? [15] : region.Id == "eu" ? [110] : []; };
            typeof(MainWindow).GetField("_communityRoot", Any)!.SetValue(p.Window, p.Root);
            void Seen() { var seen = (Task)typeof(MainWindow).GetMethod("SeenAgain", Any)!.Invoke(p.Window, [])!; Until(() => seen.IsCompleted, "what is asked again"); }
            Seen(); Check(p.Text("server_region_auto.txt").StartsWith("na-east 15 "), "a launcher seen again after an hour looks for the closest region again", p.Text("server_region_auto.txt").Trim());
            ServerRegion.Asker = (_, _) => []; Seen(); Check(p.Text("server_region_auto.txt").StartsWith("na-east 15 "), "and keeps the last one when none answers", p.Text("server_region_auto.txt").Trim());
            asked = 0; ServerRegion.SetSetting(p.Root, "sa"); Seen(); Check(asked == 0 && ServerRegion.Current(p.Root).Id == "sa", "a region the player chose is kept, and nothing is asked");
        }
        finally { ServerRegion.Asker = asker; Environment.SetEnvironmentVariable("SSBU_OFFICIAL_LOBBY", was); }
    }
}
