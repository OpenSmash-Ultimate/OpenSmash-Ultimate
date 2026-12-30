// Ported from main's tests/test_launcher_yuzu_ui.cs (the WinForms YuzuRoomPage) for the painted rooms view.
using System.Diagnostics;
using System.Reflection;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Launcher;

static class RoomsChecks
{
    static void Check(bool ok,string message){if(!ok)throw new Exception(message);Console.WriteLine("PASS "+message);}
    static void Until(Func<bool> condition,string message){var until=DateTime.UtcNow.AddSeconds(60);while(!condition()&&DateTime.UtcNow<until){Dispatcher.UIThread.RunJobs();Thread.Sleep(20);}Check(condition(),message);}
    static object[] Rows(OpenSmash.Visuals.ClassicSurface s,string name)=>((Array)typeof(OpenSmash.Visuals.ClassicSurface).GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(s)!).Cast<object>().ToArray();
    static string Key(object row)=>(string)row.GetType().GetField("Key")!.GetValue(row)!;
    static string[] OnlineRows(OpenSmash.Visuals.ClassicSurface s)
    {
        var tab=Rows(s,"_settingsTabs").Single(t=>(string)t.GetType().GetField("Name")!.GetValue(t)! == "Online");
        var visible=((Array)typeof(OpenSmash.Visuals.ClassicSurface).GetMethod("GetVisibleSettings",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(s,null)!).Cast<object>().Select(Key).ToHashSet();
        return ((string[])tab.GetType().GetField("SettingKeys")!.GetValue(tab)!).Where(visible.Contains).ToArray();
    }
    static string IniOf(string ini,string key)=>File.Exists(ini)?File.ReadAllLines(ini).Select(l=>l.Split('=')).Where(p=>p.Length==2&&p[0].Trim()==key).Select(p=>p[1].Trim()).FirstOrDefault()??"":"";

    // (2026-12-20) Online mode's Yuzu room is a choice that stays: like Your own server's Server address, it lists the
    // room's rows under Online mode (its address, nickname, password and format), the netplay rows stay listed but dimmed, launcher.ini
    // remembers it, online_server.txt keeps the game's own line, and the password is never written. Play opens the room
    // page, which connects with the rows.
    static void Rows(string temporary)
    {
        string repo=Path.Combine(temporary,"rooms-rows");
        foreach(string dir in new[]{"tools","runtime","config"})Directory.CreateDirectory(Path.Combine(repo,dir));
        File.WriteAllText(Path.Combine(repo,"tools","os_mods.py"),"");File.WriteAllText(Path.Combine(repo,"config","version.ini"),"version = 1");
        string exe=new OpenSmash.Core.Project(repo,OpenSmash.Core.Project.CurrentPlatform).GameExecutable;   // (built: the launcher, not setup)
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);File.WriteAllText(exe,"synthetic fixture");
        string serverFile=OpenSmash.Core.Project.ConfigFile(repo,"online_server.txt"),directFile=OpenSmash.Core.Project.ConfigFile(repo,"online_direct.txt"),ini=OpenSmash.Core.Project.ConfigFile(repo,"launcher.ini");
        File.WriteAllText(serverFile,"auto\n");File.WriteAllText(directFile,"off\n");
        new YuzuRoomSettings{Server="room.example:24872",Nickname="TestGuest"}.Save(repo);
        var window=new MainWindow([],repo,enableBackgroundActions:false);var s=window.Surface;
        window.Show();window.Width=1440;window.Height=810;s.FrozenTime=5;s.Navigate("settings");s.FrozenTime=15;
        var online=Rows(s,"_settingsTabs").Select(t=>(string)t.GetType().GetField("Name")!.GetValue(t)!).ToList().IndexOf("Online");
        s.Activate("tab:"+online);
        string[] netplay={"region","name","net_ping","online_delay"},room={"room_server","room_nickname","room_password","room_format"};
        if(!OpenSmash.Visuals.ClassicSurface.RoomsSupported)
        {
            Check(!OnlineRows(s).Intersect(room).Any()&&!s.RoomMode,"off Windows: no Yuzu room, no room rows");
            File.WriteAllText(ini,"[opensmash]\nonline_mode = yuzu\n");window.Close();
            window=new MainWindow([],repo,enableBackgroundActions:false);window.Surface.Navigate("settings");
            Check(window.Surface.GetSetting("lobby")=="auto"&&!window.Surface.RoomMode,"off Windows: a launcher.ini that says Yuzu room shows the game's own Online mode");
            window.Close();return;
        }
        Check(OnlineRows(s).SequenceEqual(new[]{"lobby"}.Concat(new[]{"region","rooms_relay"}).Concat(new[]{"name","net_ping","max_ping","online_delay"})),"official servers: no room rows ("+string.Join(", ",OnlineRows(s))+")");
        string serverBefore=File.ReadAllText(serverFile),directBefore=File.ReadAllText(directFile);
        s.ChangeSetting("lobby","yuzu");
        Check(s.CurrentView=="settings"&&s.GetSetting("lobby")=="yuzu"&&s.RoomMode,"Yuzu room picked: it stays chosen, on the Settings page");
        Check(OnlineRows(s).SequenceEqual(new[]{"lobby"}.Concat(room).Concat(new[]{"name","net_ping","online_delay"})),"Yuzu room: its four rows right under Online mode, the rest of the tab still listed ("+string.Join(", ",OnlineRows(s))+")");
        Check(new[]{"name","net_ping","online_delay"}.All(k=>!OpenSmash.Core.OnlineSettings.Shown(k,"yuzu")),"Yuzu room: Your name, Show ping and Input delay dimmed, as for Offline");
        Check(IniOf(ini,"online_mode")=="yuzu","Yuzu room remembered in launcher.ini");
        Check(File.ReadAllText(serverFile)==serverBefore&&File.ReadAllText(directFile)==directBefore,"Yuzu room: online_server.txt and online_direct.txt untouched");
        Check(s.GetSetting("room_server")=="room.example:24872"&&s.GetSetting("room_nickname")=="TestGuest"&&s.GetSetting("room_format")=="eden","the rows show config/yuzu_client.json");
        s.ChangeSetting("room_password","row-secret-1");s.ChangeSetting("room_nickname","RowGuest");s.ChangeSetting("room_format","yuzu");
        var saved=YuzuRoomSettings.Load(repo);
        Check(saved.Nickname=="RowGuest"&&saved.Profile=="yuzu"&&saved.Server=="room.example:24872","Room nickname and Room format written to yuzu_client.json");
        var shown=(string)typeof(OpenSmash.Visuals.ClassicSurface).GetMethod("ShownValue",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(s,new[]{Rows(s,"_settings").Single(r=>Key(r)=="room_password")})!;
        Check(!shown.Contains("row-secret-1")&&shown.Length>0,"Room password shown masked");
        if(Environment.GetEnvironmentVariable("OPENSMASH_TEST_SCREENSHOT") is string shot)
        {
            s.InvalidateVisual();using var frame=window.CaptureRenderedFrame();
            Directory.CreateDirectory(Path.GetDirectoryName(shot)!);frame!.Save(Path.Combine(Path.GetDirectoryName(shot)!,"launcher-settings-online-yuzu.png"));
        }
        s.ChangeSetting("room_server","bad host");
        Check(s.GetSetting("room_server")=="bad host"&&YuzuRoomSettings.Load(repo).Server=="room.example:24872","an invalid room address is kept on the page and not written");
        s.PlayRoom();
        Check(s.HasPrompt&&s.CurrentView=="settings","Play with an invalid room address says what is wrong and stays on Settings");
        s.Activate("modal:yes");
        s.ChangeSetting("room_server","new.example:5000");
        Check(YuzuRoomSettings.Load(repo).Server=="new.example:5000","a valid room address written");
        // (Play: the room page opens with the rows' values, the password too, and starts connecting; the fixture fails)
        File.WriteAllText(Path.Combine(repo,"tools","yuzu_client.ps1"),"Write-Error 'fixture preparation failed'; exit 7");
        s.PlayRoom();
        Check(s.CurrentView=="rooms"&&s.RoomField("server").Text=="new.example:5000"&&s.RoomField("nickname").Text=="RowGuest"&&s.RoomField("password").Text=="row-secret-1"&&s.RoomProfile=="yuzu","Play with Yuzu room opens the room page with the rows' values");
        Until(()=>!s.RoomBusy,"the room connection attempt finishes");
        Check(s.RoomStatus.StartsWith("Could not start"),"the room page shows how the connection went");
        s.RoomField("nickname").Text="PageGuest";
        s.Navigate("settings");
        Check(s.GetSetting("room_nickname")=="PageGuest"&&YuzuRoomSettings.Load(repo).Nickname=="PageGuest"&&s.GetSetting("room_password")=="row-secret-1","back from the room page: its fields are the rows' again");
        window.Close();
        window=new MainWindow([],repo,enableBackgroundActions:false);s=window.Surface;s.Navigate("settings");
        Check(s.GetSetting("lobby")=="yuzu"&&s.RoomMode&&s.GetSetting("room_password")=="","after a restart: still Yuzu room, and the password is gone");
        s.ChangeSetting("lobby","lan");
        Check(s.GetSetting("lobby")=="lan"&&IniOf(ini,"online_mode")==""&&!File.ReadAllText(ini).Contains("online_mode")&&File.ReadAllText(serverFile).Trim()=="lan","another Online mode: launcher.ini forgets Yuzu room, online_server.txt gets the new mode");
        Check(!OnlineRows(s).Intersect(room).Any()&&OnlineRows(s).Contains("name"),"another Online mode: the room rows hidden, the netplay rows back");
        s.ChangeSetting("lobby","yuzu");s.ChangeSetting("lobby","auto");
        Check(File.ReadAllText(serverFile).Trim()=="auto"&&File.ReadAllText(directFile).Trim()=="off"&&!s.RoomMode,"through Yuzu room and back to the official servers: the game's files consistent");
        window.Close();
        var leaked=Directory.GetFiles(repo,"*",SearchOption.AllDirectories).Where(f=>File.ReadAllText(f).Contains("row-secret-1")).Select(f=>Path.GetRelativePath(repo,f)).ToArray();
        Check(leaked.Length==0,"the room password is never written to a file ("+string.Join(", ",leaked)+")");
    }

    public static void Run(string temporary)
    {
        string repo=Path.Combine(temporary,"rooms");Directory.CreateDirectory(Path.Combine(repo,"tools"));Directory.CreateDirectory(Path.Combine(repo,"runtime"));File.WriteAllText(Path.Combine(repo,"tools","os_mods.py"),"");
        var settings=new YuzuRoomSettings{Server="room.example:24872",Nickname="TestGuest"};
        Check(settings.Validate()==null,"valid room settings");
        Check(settings.Validate(new string('密',43))!=null,"room password UTF-8 byte limit");
        Check(settings.Validate("x\0y")!=null,"null room password rejected");
        foreach(string server in new[]{"","bad host","room:0","room:65536","room:abc","-bad\nargument"}){settings.Server=server;Check(settings.Validate()!=null,"invalid room server "+server.Replace('\n',' '));}
        settings.Server="room.example:24872";settings.Save(repo);
        Check(YuzuRoomSettings.Load(repo).Server==settings.Server&&YuzuRoomSettings.Load(repo).Profile=="eden","room settings round trip");
        Check(!File.ReadAllText(YuzuRoomSettings.ConfigPath(repo)).Contains("password",StringComparison.OrdinalIgnoreCase),"room configuration has no password property");
        File.WriteAllText(YuzuRoomSettings.ConfigPath(repo),"{\"server\":\"old.example\",\"nickname\":\"Legacy\"}");
        Check(YuzuRoomSettings.Load(repo).Profile=="eden","old room config defaults to Eden");
        settings.Save(repo);
        Environment.SetEnvironmentVariable("SSBU_YUZU_TOKEN","inherited-token");Environment.SetEnvironmentVariable("SSBU_NET_HOST","1");
        var psi=settings.StartInfo(repo,"secret-for-this-launch");
        Environment.SetEnvironmentVariable("SSBU_YUZU_TOKEN",null);Environment.SetEnvironmentVariable("SSBU_NET_HOST",null);
        Check(!string.Join(" ",psi.ArgumentList).Contains("secret-for-this-launch"),"room password absent from process arguments");
        Check(psi.Environment["SSBU_YUZU_PASSWORD"]=="secret-for-this-launch","room password in child environment only");
        Check(!psi.Environment.ContainsKey("SSBU_YUZU_TOKEN")&&!psi.Environment.ContainsKey("SSBU_NET_HOST"),"inherited room backend and token removed");
        Check(psi.ArgumentList.Contains("-Gui")&&psi.ArgumentList.Contains("-NoPrompt"),"noninteractive structured room launch");
        Check(YuzuRoomLaunch.RoomStatus("[yuzu] tx udp anything")==null,"packet trace is not a connection state");
        Check(YuzuRoomLaunch.RoomStatus("[yuzu] joined room as Guest")!.StartsWith("Connected"),"room admission shown");
        Check(YuzuRoomLaunch.RoomStatus("[yuzu] state: connection lost; retrying")!.Contains("retrying"),"reconnect state replaces connected state");
        Check(YuzuRoomLaunch.RoomStatus("[yuzu] wrong room password")!.Contains("rejected"),"room password rejection shown");
        Directory.CreateDirectory(Path.Combine(repo,"build"));
        File.WriteAllText(Path.Combine(repo,"build","yuzu-client.log"),"[yuzu] wrong room password\n"+new string('x',150000)+"\n[gfx] window closed\n");
        Check(YuzuRoomLaunch.EarlyExitMessage(repo).Contains("password"),"early refusal survives long boot logs");
        File.Delete(Path.Combine(repo,"build","yuzu-client.log"));
        Check(YuzuRoomLaunch.EarlyExitMessage(repo).Contains("Connection log"),"early exit without log has actionable fallback");

        Rows(temporary);
        var window=new MainWindow([],repo,enableBackgroundActions:false);var surface=window.Surface;
        var type=typeof(OpenSmash.Visuals.ClassicSurface);const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        surface.Navigate("settings");
        var tabs=(Array)type.GetField("_settingsTabs",flags)!.GetValue(surface)!;
        Check(!tabs.Cast<object>().Any(t=>(string)t.GetType().GetField("Name")!.GetValue(t)! == "Yuzu rooms"),"no Yuzu rooms tab: the room is an Online mode choice");
        var lobbyRow=((Array)type.GetField("_settings",flags)!.GetValue(surface)!).Cast<object>().First(s=>(string)s.GetType().GetField("Key")!.GetValue(s)! == "lobby");
        bool yuzuChoice=((string[])lobbyRow.GetType().GetField("Values")!.GetValue(lobbyRow)!).Contains("yuzu");
        if(!OpenSmash.Visuals.ClassicSurface.RoomsSupported){Check(!yuzuChoice,"room choice hidden off Windows");window.Close();return;}
        Check(yuzuChoice,"Online mode lists Yuzu room");
        surface.Activate("nav:rooms");
        Check(surface.CurrentView.EndsWith("rooms"),"the room page opens");
        Check(surface.RoomField("password").PasswordChar!=default,"room password masked");
        Check(surface.RoomProfile=="eden"&&surface.RoomField("server").Text=="room.example:24872","saved room settings loaded into the view");
        Check(surface.RoomField("server").IsVisible,"room inputs shown on the rooms view");
        surface.RoomField("server").Text="bad host";surface.Activate("rooms:connect");Dispatcher.UIThread.RunJobs();
        Check(surface.RoomStatus.Contains("Enter a server")&&surface.CurrentView.EndsWith("rooms"),"invalid connect stays on the page");
        surface.RoomField("server").Text="new.example:5000";surface.Activate("rooms:legacy");surface.RoomField("password").Text="not-saved";surface.Activate("rooms:save");
        Check(YuzuRoomSettings.Load(repo).Profile=="yuzu","room view saves the selected profile");
        Check(surface.GetSetting("room_server")=="new.example:5000"&&surface.GetSetting("room_format")=="yuzu"&&surface.GetSetting("room_password")=="not-saved","the page's Save shows in Settings > Online's room rows");
        Check(!File.ReadAllText(YuzuRoomSettings.ConfigPath(repo)).Contains("not-saved"),"room view never saves the password");
        string script=Path.Combine(repo,"tools","yuzu_client.ps1");
        File.WriteAllText(script,"param([switch]$Gui,[switch]$NoPrompt,[switch]$CheckOnly,[string]$Server,[string]$Nickname,[string]$ProxyProfile)\nif ($CheckOnly) { Write-Output 'ready'; exit 0 }\nexit 3\n");
        surface.Activate("rooms:check");
        Until(()=>!surface.RoomBusy,"room setup check completes asynchronously");
        Check(surface.RoomStatus.StartsWith("Setup is ready"),"setup check does not claim a connection");
        File.WriteAllText(script,"Write-Error 'fixture preparation failed'; exit 7");
        surface.Activate("rooms:check");
        Until(()=>!surface.RoomBusy,"failed room preparation releases busy state");
        Check(surface.RoomStatus.StartsWith("Could not start"),"room startup error displayed in the page");
        window.Show();
        using(var frame=window.CaptureRenderedFrame())Check(frame!=null,"renders the rooms view");
        surface.Activate("nav:play");
        Check(!surface.RoomField("server").IsVisible,"room inputs hidden on the home page");
        window.Close();
        var fake=new ProcessStartInfo("powershell.exe"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(string a in new[]{"-NoProfile","-Command","Write-Output 'YUZU_RESULT {\"pid\":"+Environment.ProcessId+"}'"})fake.ArgumentList.Add(a);
        fake.Environment["SSBU_YUZU_PASSWORD"]="secret";
        using Process? handedOff=Task.Run(()=>YuzuRoomLaunch.RunAsync(fake,_=>{})).GetAwaiter().GetResult();
        Check(handedOff?.Id==Environment.ProcessId&&!fake.Environment.ContainsKey("SSBU_YUZU_PASSWORD"),"structured room result parsed and secret released");
    }
}
