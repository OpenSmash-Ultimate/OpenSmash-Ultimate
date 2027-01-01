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
using OpenSmash.Visuals;

// The private room's menu (Visuals/PlayRoom.cs, MainWindow.HostJoin.cs), by mouse and by keys, up to the start of the game.
static class PlayRoomChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL " + what); Console.WriteLine("PASS " + what); }

    // (runtime/room_code.h: the address and the port as ten digits of five bits)
    static string Code(int port)
    {
        ulong v = 127UL << 40 | 1UL << 16 | (uint)port; string code = "";
        for (int i = 9; i >= 0; i--) code += "0123456789ABCDEFGHJKMNPQRSTVWXYZ"[(int)(v >> (5 * i) & 31)];
        return code[..5] + "-" + code[5..];
    }

    public static void Run(string root, string? screenshotDir)
    {
        string home = Path.Combine(root, "playroom");
        foreach (string folder in new[] { "runtime", "tools", "mods", "config" }) Directory.CreateDirectory(Path.Combine(home, folder));
        File.WriteAllText(Path.Combine(home, "tools", "os_mods.py"), "");
        var project = new Project(home, Project.CurrentPlatform);
        Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!); File.WriteAllText(project.GameExecutable, "synthetic fixture");
        // (and the game's data, which a start looks for first: Core/GameFiles.cs)
        Directory.CreateDirectory(Path.Combine(home, "dump", "modules")); File.WriteAllText(Path.Combine(home, "data.arc"), ""); File.WriteAllText(Path.Combine(home, "dump", "modules", "romfs.cfg"), Path.Combine(home, "data.arc") + "\n0\n");
        string language = OpenSmash.Launcher.UiLocale.Language;
        var window = new MainWindow([], home, enableBackgroundActions: false);
        window.Show(); window.Width = 1280; window.Height = 720;
        var surface = window.Surface; surface.FrozenTime = 10; surface.HdrSupported = true;
        T Get<T>(string field) => (T)typeof(ClassicSurface).GetField(field, Any)!.GetValue(surface)!;
        var hits = Get<List<(string Id, System.Drawing.RectangleF R)>>("_hits");
        void Frame(string? name = null)
        {
            for (int i = 0; i < 2; i++) { Dispatcher.UIThread.RunJobs(); surface.FrozenTime += 5; surface.InvalidateVisual(); window.CaptureRenderedFrame()?.Dispose(); }
            using var frame = window.CaptureRenderedFrame();
            if (screenshotDir != null && name != null) frame!.Save(Path.Combine(screenshotDir, name + ".png"));
        }
        void Until(Func<bool> done, string what)
        {
            var end = DateTime.UtcNow.AddSeconds(20);
            while (!done()) { Dispatcher.UIThread.RunJobs(); if (DateTime.UtcNow > end) throw new TimeoutException(what); Thread.Sleep(5); }
            Frame();
        }
        void Key(PhysicalKey key) { window.KeyPressQwerty(key, RawInputModifiers.None); window.KeyReleaseQwerty(key, RawInputModifiers.None); Frame(); }
        void Click(string id)
        {
            var r = hits.Last(h => h.Id == id).R; var at = new Avalonia.Point(r.X + r.Width / 2, r.Y + r.Height / 2);
            window.MouseMove(at); window.MouseDown(at, MouseButton.Left); window.MouseUp(at, MouseButton.Left); Frame();
        }
        string Menu() => Get<string>("_playOpen"); string Typed() => Get<string>("_roomTyped"); int Sel() => Get<int>("_sel");
        bool Asking() => Get<object?>("_roomAsking") != null;
        object? Question() => Get<object?>("_modalShown");
        string? asked = null; Task started = Task.CompletedTask;
        surface.ActionRequested += id => { if (id.StartsWith("room:")) { asked = id; started = (Task)typeof(MainWindow).GetMethod("StartRoom", Any)!.Invoke(window, [id == "room:host", null])!; } };

        // down from Vanilla's menu, and back up again
        Frame(); surface.Activate("play:open:vanilla"); Frame(); surface.Activate("play:vanilla:room"); Frame("room");
        Check(Menu() == "vanilla/room" && hits.Exists(h => h.Id == "play:room:host") && hits.Exists(h => h.Id == "play:room:join"), "private room: a menu of its own, Host and Join");
        Key(PhysicalKey.ArrowDown); Frame("room-join"); Key(PhysicalKey.Enter); Frame("room-code");
        Check(Menu() == "vanilla/room/code" && Typed() == "", "private room: Join leads to the code");
        string Says() => Get<string>("_roomSays");
        Click("play:room:code"); Check(Says() == "" && Sel() == 0, "private room: a click on the empty code only chooses it");
        Key(PhysicalKey.ArrowRight); Key(PhysicalKey.ArrowUp); Key(PhysicalKey.Enter);
        Check(Says() != "" && !Get<bool>("_roomWrong") && asked == null, "private room: Enter without a code asks for one"); Frame("room-code-empty");
        window.KeyTextInput("ab-1"); Frame("room-code-part");
        Check(Typed() == "AB1" && !Get<bool>("_roomWrong"), "private room: what is typed lands in its places");
        Key(PhysicalKey.Backspace);
        Check(Typed() == "AB" && Menu() == "vanilla/room/code", "private room: Backspace takes the last letter away");
        surface.Activate("play:room:go"); Frame("room-code-short"); Check(Says() != "" && asked == null, "private room: Join with a part of a code says how long one is");
        window.KeyTextInput("OIL"); Frame(); Check(Typed() == "AB011" && Says() == "", "private room: O is 0, and I and L are 1, as the game reads them");
        window.KeyTextInput("U2345"); Frame("room-code-wrong"); Check(Get<bool>("_roomWrong") && Sel() == 0 && Says() != "", "private room: letters that no code has are said at once");
        Key(PhysicalKey.Delete); Check(Typed() == "" && !Get<bool>("_roomWrong") && Says() == "", "private room: Delete empties it");
        void Paste(string text) { TopLevel.GetTopLevel(surface)!.Clipboard!.SetTextAsync(text).GetAwaiter().GetResult(); surface.Activate("play:room:paste"); Dispatcher.UIThread.RunJobs(); Frame(); }
        Paste("see you at eight, bring the dock"); Check(Typed() == "" && Says() != "", "private room: a paste without a code says so"); Frame("room-code-paste");
        Paste("I'm hosting! code: 3z000-03f43 hurry up"); Check(surface.RoomCode == "3Z000-03F43" && Sel() == 2 && Says() == "", "private room: the code is taken out of a chat message");
        Key(PhysicalKey.Delete);
        Key(PhysicalKey.Escape);
        Check(Menu() == "vanilla/room" && Sel() == 1, "private room: Escape goes up to Join");
        Key(PhysicalKey.Escape);
        Check(Menu() == "vanilla" && ((string[])typeof(ClassicSurface).GetProperty("PlayChoices", Any)!.GetValue(surface)!)[Sel()] == "play:vanilla:room", "private room: and then to the choice it came from");
        Key(PhysicalKey.Escape); Check(Menu() == "", "private room: and then to Play");

        // a host that does not answer: a question, and Back leads to the code again
        using var host = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        string code = Code(((IPEndPoint)host.Client.LocalEndPoint!).Port);
        Check(OnlineSettings.IsRoomCode(code), "private room: the made-up code is one");
        surface.Activate("play:open:mods"); Frame(); surface.Activate("play:mods:room"); Frame("room-mods"); Click("play:room:join");
        window.KeyTextInput(code.ToLowerInvariant()); Frame("room-code-full");
        Check(surface.RoomCode == code && Sel() == 2, "private room: a full code moves on to Join");
        window.KeyTextInput("Z"); Frame(); Check(surface.RoomCode == code, "private room: an eleventh letter changes nothing");
        Key(PhysicalKey.Enter);
        Check(asked == "room:join" && Asking() && !hits.Exists(h => h.Id == "play:room:go") && hits.Exists(h => h.Id == "play:room:stop"), "private room: nothing can be pressed twice while the host is asked, only Cancel"); Frame("room-code-asking");
        Until(() => Question() != null, "the host's silence"); Frame("room-code-silent");
        Check(MainWindow.JoinedCode(project) == "", "private room: a code that led nowhere is not kept");
        Click("modal:yes"); Check(Asking() && Question() == null && hits.Exists(h => h.Id == "play:room:stop"), "private room: Try again asks the host again");
        Until(() => Question() != null, "the host's silence again");
        Click("modal:no"); Until(() => !Asking(), "the code again");
        Check(Menu() == "mods/room/code" && surface.RoomCode == code && surface.PrivatePlay == null, "private room: Back leads to the code, still there");
        window.KeyTextInput("7"); Frame(); Check(Typed() == "7", "private room: a new code can be typed right over one that led nowhere");
        Key(PhysicalKey.Delete); window.KeyTextInput(code); Frame();
        Key(PhysicalKey.Escape); Click("play:room:join");
        Check(surface.RoomCode == code && Sel() == 2, "private room: the last code is there the next time");
        Key(PhysicalKey.Enter); Check(Asking(), "private room: asked again"); Key(PhysicalKey.Escape);
        Check(!Asking() && Menu() == "mods/room/code" && surface.RoomCode == code && Sel() == 2, "private room: Escape stops asking, the code still there");
        Until(() => started.IsCompleted, "the host's silence, not waited for");
        Check(Question() == null && surface.PrivatePlay == null && !surface.GameRunning, "private room: and nothing starts or asks afterwards");
        Key(PhysicalKey.Enter); Check(Asking(), "private room: and again"); Click("play:room:stop"); Check(!Asking() && Menu() == "mods/room/code", "private room: Cancel by mouse");
        Until(() => started.IsCompleted, "the host's silence, cancelled");
        Key(PhysicalKey.Enter); surface.Navigate("news"); Frame(); Check(!Asking(), "private room: another page stops it too"); Until(() => started.IsCompleted, "the host's silence, left for another page");
        Check(Question() == null && surface.PrivatePlay == null && !surface.GameRunning, "private room: and nothing starts there");
        surface.Navigate("play"); surface.OpenRoomMenu("mods"); Frame(); Click("play:room:join"); window.KeyTextInput("7"); Frame();
        Check(Typed() == "7", "private room: typing over an earlier code begins a new one");

        // a host that answers: the game's own start comes next
        Key(PhysicalKey.Delete); window.KeyTextInput(code); Frame();
        // (Windows says at the next receive that an earlier question's port is gone: no reason to stop answering)
        var answering = Task.Run(async () => { while (true) { UdpReceiveResult got; try { got = await host.ReceiveAsync(); } catch (SocketException) { continue; } if (got.Buffer.Length > 3 && got.Buffer[3] == 1) await host.SendAsync(new byte[] { (byte)'S', (byte)'N', 0, 2 }, 4, got.RemoteEndPoint); } });
        Key(PhysicalKey.Enter); Until(() => started.IsCompleted, "the start after the host's answer");
        Check(IniFile.Value(project.ConfigFile("launcher.ini"), "opensmash", "join_code") == code && !Asking(), "private room: a host that answers is joined, and its code kept");
        if (surface.HasPrompt) Key(PhysicalKey.Escape);
        surface.Navigate("play"); surface.OpenRoomMenu("mods"); Frame();
        Click("play:back"); Check(Menu() == "mods", "private room: Back by mouse");
        surface.OpenRoomMenu("hdr"); Frame("room-hdr"); Check(Menu() == "hdr/room" && surface.RoomPanel == "hdr", "private room: HDR's own");
        window.Close();
    }
}
