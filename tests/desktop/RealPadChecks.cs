using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;
using static RealWindowChecks;

// --real-pad: the launcher in a real window on Windows with a controller that Windows itself sees, read through the game's SDL3.
// The controller is a virtual one of the ViGEm driver, pressed by Python's vgamepad: an Xbox 360 controller where Windows has the
// driver for it (Windows 10 and 11, not Server), else a PlayStation 4 one. Needs those two and OPENSMASH_TEST_SDL (an SDL3.dll);
// .github/workflows/avalonia-launcher.yml sets them up. A few minutes; the PC should not be used meanwhile.
[SupportedOSPlatform("windows6.1")]
static class RealPadChecks
{
    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    // One line in, the same line out once it is done. Sticks: -1 to 1, down and right are positive, as SDL has them.
    const string Presser = """
import sys,time,vgamepad as v
X=v.XUSB_BUTTON;S=v.DS4_BUTTONS;D=v.DS4_DPAD_DIRECTIONS
try:
 g=v.VX360Gamepad();xbox=True
except Exception as e:
 sys.stderr.write(repr(e));g=v.VDS4Gamepad();xbox=False
names='a b x y lb rb ls rs start back'.split()
if xbox: keys=dict(zip(names,[X.XUSB_GAMEPAD_A,X.XUSB_GAMEPAD_B,X.XUSB_GAMEPAD_X,X.XUSB_GAMEPAD_Y,X.XUSB_GAMEPAD_LEFT_SHOULDER,X.XUSB_GAMEPAD_RIGHT_SHOULDER,X.XUSB_GAMEPAD_LEFT_THUMB,X.XUSB_GAMEPAD_RIGHT_THUMB,X.XUSB_GAMEPAD_START,X.XUSB_GAMEPAD_BACK]),up=X.XUSB_GAMEPAD_DPAD_UP,down=X.XUSB_GAMEPAD_DPAD_DOWN,left=X.XUSB_GAMEPAD_DPAD_LEFT,right=X.XUSB_GAMEPAD_DPAD_RIGHT)
else: keys=dict(zip(names,[S.DS4_BUTTON_CROSS,S.DS4_BUTTON_CIRCLE,S.DS4_BUTTON_SQUARE,S.DS4_BUTTON_TRIANGLE,S.DS4_BUTTON_SHOULDER_LEFT,S.DS4_BUTTON_SHOULDER_RIGHT,S.DS4_BUTTON_THUMB_LEFT,S.DS4_BUTTON_THUMB_RIGHT,S.DS4_BUTTON_OPTIONS,S.DS4_BUTTON_SHARE]))
ways=dict(up=D.DS4_BUTTON_DPAD_NORTH,down=D.DS4_BUTTON_DPAD_SOUTH,left=D.DS4_BUTTON_DPAD_WEST,right=D.DS4_BUTTON_DPAD_EAST)
def hold(k,on):
 if k=='lt': g.left_trigger_float(1.0 if on else 0.0)
 elif k=='rt': g.right_trigger_float(1.0 if on else 0.0)
 elif not xbox and k in ways: g.directional_pad(ways[k] if on else D.DS4_BUTTON_DPAD_NONE)
 elif on: g.press_button(keys[k])
 else: g.release_button(keys[k])
 g.update()
print('xbox' if xbox else 'ps4',flush=True)
for line in sys.stdin:
 c=line.split()
 if c[0]=='tap': hold(c[1],True);time.sleep(.11);hold(c[1],False)
 elif c[0]=='down': hold(c[1],True)
 elif c[0]=='up': hold(c[1],False)
 else:
  x,y=float(c[1]),float(c[2]);y=-y if xbox else y
  (g.left_joystick_float if c[0]=='left' else g.right_joystick_float)(x,y);g.update()
 print(line.strip(),flush=True)
""";

    public static void Run() => RealWindowChecks.Run(Measure);
    [DllImport("user32.dll")] static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr window, int how);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr window, char[] name, int length);
    static string InFront() { var name = new char[200]; IntPtr w = GetForegroundWindow(); int n = GetClassNameW(w, name, name.Length); GetWindowThreadProcessId(w, out uint process); try { return $"{new string(name, 0, n)} of {Process.GetProcessById((int)process).ProcessName}"; } catch (ArgumentException) { return $"{w}"; } }
    // (which windows of the stand-in game this program can see, and which one .NET calls its main one: Core/GameLaunch.cs HasWindow)
    static void Windows()
    {
        foreach (var process in Process.GetProcessesByName("ssbu")) using (process)
            {
                Console.WriteLine($"   process {process.Id}, main window {process.MainWindowHandle}");
                EnumWindows((w, _) => { GetWindowThreadProcessId(w, out uint of); if (of == process.Id) { var name = new char[200]; int n = GetClassNameW(w, name, name.Length); Console.WriteLine($"      {w} {new string(name, 0, n)}, visible {IsWindowVisible(w)}, owner {GetWindow(w, 4)}"); } return true; }, IntPtr.Zero);
            }
    }
    delegate bool EachWindow(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumWindows(EachWindow each, IntPtr data);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr window, uint which);
    static void Check(bool ok, string what) => RealWindowChecks.Check(ok, what);   // (Program.cs has one too)

    static void Measure()
    {
        string root = Path.Combine(Path.GetTempPath(), "OpenSmash pad ' & é " + Guid.NewGuid().ToString("N")[..8]); string In(string file) => Path.Combine(root, file.Replace('/', '\\'));
        foreach (string d in new[] { "tools/modmanager", "runtime", "build", "config", "dump/modules", "skyline/plugins", "mods" }) Directory.CreateDirectory(In(d));
        string? repo = AppContext.BaseDirectory; while (repo != null && !File.Exists(Path.Combine(repo, "tools", "os_mods.py"))) repo = Path.GetDirectoryName(repo);
        if (repo == null || Environment.GetEnvironmentVariable("OPENSMASH_TEST_SDL") is not { Length: > 0 } sdl) { Console.WriteLine("SKIP real pad: not in the repository, or no OPENSMASH_TEST_SDL"); return; }
        foreach (string part in new[] { "tools", "tools/modmanager" }) foreach (string f in Directory.GetFiles(Path.Combine(repo, part), "*.py")) File.Copy(f, Path.Combine(In(part), Path.GetFileName(f)), true);
        File.WriteAllText(In("config/version.ini"), "1"); File.WriteAllText(In("tools/pad.py"), Presser); File.WriteAllText(In("game"), "window"); File.WriteAllText(In("data.arc"), ""); File.WriteAllText(In("dump/modules/romfs.cfg"), In("data.arc") + "\n0\n");
        // (made-up mods: a folder each, with a file of a kind the tools take)
        foreach (int i in Enumerable.Range(1, 24)) { string mod = In($"mods/Mod {i:00}/ui/message"); Directory.CreateDirectory(mod); File.WriteAllText(Path.Combine(mod, $"made_up_{i}.msbt"), "made up"); }
        WindowsStandIn.Make(In("build/ssbu.exe")); File.Copy(sdl, In("build/SDL3.dll"));

        OpenSmash.Program.Builder().SetupWithoutStarting();
        var window = new MainWindow([], root, enableBackgroundActions: false); var s = window.Surface; using var stop = new CancellationTokenSource(); Task doing = Task.CompletedTask;
        s.ActionRequested += id => doing = (Task)typeof(MainWindow).GetMethod("Action", Any)!.Invoke(window, [id])!;
        object? Get(string field) => typeof(ClassicSurface).GetField(field, Any)!.GetValue(s);
        object? Of(string property) => typeof(ClassicSurface).GetProperty(property, Any)!.GetValue(s);
        object? Call(string method, params object?[] with) => typeof(ClassicSurface).GetMethod(method, Any)!.Invoke(s, with);
        static object? Its(object of, string name) => of.GetType().GetField(name, Any) is { } f ? f.GetValue(of) : of.GetType().GetProperty(name, Any)!.GetValue(of);
        object[] All(string field) => [.. ((Array)Get(field)!).Cast<object>()];
        string Tab() => (string)Its(All("_settingsTabs")[(int)Get("_settingsTab")!], "Name")!;
        string Ini(string file) => File.Exists(In("config/" + file)) ? File.ReadAllText(In("config/" + file)) : "";
        List<(string Id, System.Drawing.RectangleF R)> Hits() => [.. (List<(string, System.Drawing.RectangleF)>)Get("_hits")!];
        List<PadDevice> Pads() => [.. (IReadOnlyList<PadDevice>)Get("_menuList")!];
        LaunchPresets Presets() => (LaunchPresets)Get("_presets")!;
        // (what stands over the page: "" nothing)
        string Asked() => Get("_modalShown") is { } box ? (string)Its(box, "Title")! : s.HasPrompt ? "another box" : "";
        string Row(string id) => id.StartsWith("set:") ? "set:" + Its(All("_settings")[int.Parse(id.Split(':')[1])], "Key") : id;
        // what the confirm button would press
        string On()
        {
            string hover = (string)Get("_hover")!; int sel = (int)Get("_sel")!; if (s.HasPrompt || s.BoardText != null) return hover;
            switch (s.CurrentView)
            {
                case "play" or "mods_home": var choices = (string[])Of("MenuChoices")!; return choices[Math.Clamp(sel, 0, choices.Length - 1)];
                case "news": return "news:" + Get("_newsSel");
                case "profile": return (string)Get("_profSel")!;
                case "presets": return (string)Get("_presetFocus")! is { Length: > 0 } f ? f : "ps:sel:" + Get("_presetEdit");
                case "mods":
                    if ((string)Get("_modBar")! is { Length: > 0 } bar) return bar;
                    var tiles = (string[])typeof(ClassicSurface).GetField("ModActionIds", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!; return sel < tiles.Length ? tiles[sel] : "modtoggle:" + (sel - tiles.Length);
                case "settings":
                    if (s.InColumn) return "tab:" + Tab(); if (s.OnPadPage) return s.RemapFocus;
                    var rows = (Array)Call("GetVisibleSettings")!; return sel < rows.Length ? "set:" + Its(rows.GetValue(sel)!, "Key") : "";
                default: return hover;
            }
        }
        async Task<bool> Until(Func<bool> done, double seconds) { var c = Stopwatch.StartNew(); while (!done()) { if (c.Elapsed.TotalSeconds > seconds) return false; await Task.Delay(20); } return true; }
        async Task Part(string name, Func<Task> part)
        {
            var c = Stopwatch.StartNew(); Console.WriteLine("-- " + name); try { await part(); } catch (Exception e) { Check(false, $"{name}: {e}"); Picture("stopped"); if (s.BoardText != null) s.Activate("key:cancel"); if (s.HasPrompt) s.Activate("modal:no"); }
            Console.WriteLine($"   ({c.Elapsed.TotalSeconds:0.0} s)");
        }

        IntPtr hwnd = IntPtr.Zero;
        // the front, whatever Windows shows when the machine starts: Esc closes its Start menu, any other window is put down
        // (Windows lets the program with the last input come to the front: Esc, or a key that does nothing)
        async Task ToFront()
        {
            window.Activate(); await Task.Delay(400);
            for (int i = 0; i < 12 && GetForegroundWindow() != hwnd; i++)
            {
                Console.WriteLine("   in front: " + InFront());
                if (i > 5) { foreach (uint up in new uint[] { 0, 2 }) { keybd_event(0x5B, 0, up, UIntPtr.Zero); if (up == 0) { keybd_event(0x44, 0, 0, UIntPtr.Zero); keybd_event(0x44, 0, 2, UIntPtr.Zero); } } }   // (Windows and D: the desktop)
                else if (InFront().Contains("SearchHost") || InFront().Contains("StartMenu")) { keybd_event(0x1B, 0, 0, UIntPtr.Zero); keybd_event(0x1B, 0, 2, UIntPtr.Zero); } else { ShowWindowAsync(GetForegroundWindow(), 6); keybd_event(0x88, 0, 2, UIntPtr.Zero); }
                await Task.Delay(500); window.Activate(); await Task.Delay(400);
            }
        }

        // ---- the controller ----
        Process? pad = null; string kind = "";
        async Task<bool> Plug()
        {
            pad = Process.Start(new ProcessStartInfo("python", [In("tools/pad.py")]) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
            kind = await pad.StandardOutput.ReadLineAsync() ?? ""; if (kind == "") Console.WriteLine("   " + await pad.StandardError.ReadToEndAsync()); return kind != "";
        }
        void Unplug() { pad!.Kill(); pad.WaitForExit(); pad.Dispose(); pad = null; }
        async Task Send(string line, int wait = 0) { await pad!.StandardInput.WriteLineAsync(line); await pad.StandardInput.FlushAsync(); if (await pad.StandardOutput.ReadLineAsync() == null) throw new IOException("the controller is gone"); await Task.Delay(wait); }
        async Task Press(params string[] buttons) { foreach (string b in buttons) await Send("tap " + b, 270); }
        // to that place with the D-pad: the way it lies in first, else the shortest known way to a press not tried yet
        async Task Go(string to)
        {
            var leads = new Dictionary<(string, string), string>(); string[] ways = ["down", "right", "up", "left"]; string first = On();
            for (int i = 0; i < 90; i++)
            {
                string on = On(); if (on == to) return;
                var hits = Hits(); var me = hits.LastOrDefault(h => Row(h.Id) == on).R; var there = hits.LastOrDefault(h => Row(h.Id) == to).R;
                float dx = there.X + there.Width / 2 - me.X - me.Width / 2, dy = there.Y + there.Height / 2 - me.Y - me.Height / 2;
                string[] order = on.StartsWith("modtoggle:") && to.StartsWith("modtoggle:") ? [int.Parse(on[10..]) > int.Parse(to[10..]) ? "up" : "down"] : on.StartsWith("set:") ? ["down", "up"] : there.Width == 0 ? ways : [.. ways.OrderByDescending(d => d switch { "right" => dx, "left" => -dx, "down" => dy, _ => -dy })];
                if (on.StartsWith("sticks:") || s.RemapFocus.EndsWith("STICK")) order = [.. order.OrderBy(d => d == "left")];   // (out of the sticks and to the categories)
                string? way = null; var from = new Queue<(string At, string First)>(order.Select(d => (on, d))); var been = new HashSet<string> { on };
                while (way == null && from.TryDequeue(out var q))
                    foreach (string d in q.At == on ? [q.First] : order)
                        if (!leads.TryGetValue((q.At, d), out var next)) { way = q.At == on ? d : q.First; break; }
                        else if (been.Add(next)) from.Enqueue((next, q.At == on ? d : q.First));
                if (way == null) break;
                await Press(way); leads[(on, way)] = On(); if (s.CurrentView == "settings" && s.InColumn && !on.StartsWith("tab:")) await Press("right");   // (Left at the edge leads to the categories)
            }
            throw new Exception($"{to} is not reached from {first}: it ends on {On()} ({s.CurrentView}, {Asked()}; {string.Join(", ", leads.Select(l => $"{l.Key.Item1} {l.Key.Item2} {l.Value}"))})");
        }
        async Task Do(string id) { await Go(id); await Press("a"); }
        bool Ready() => doing.IsCompleted && !s.OperationRunning;
        // (the first time on Mods: the plugins that mods need are not there)
        async Task Questions() { await Until(Ready, 20); for (int i = 0; i < 3 && s.HasPrompt; i++) { Console.WriteLine($"   asks: {Asked()} ({On()})"); await Press("b"); await Until(Ready, 20); } }
        // (inside Controls the shoulders only light up on the drawing: out of it first)
        async Task Page(string view) { string[] order = ["play", "mods", "news", "settings", "profile"]; for (int i = 0; i < 4 && s.OnPadPage && !s.InColumn; i++) await Press("b"); for (int i = 0; i < 8 && s.CurrentView != view; i++) { if (view == "mods" && s.CurrentView == "mods_home") { await Do("hub:mods"); await Task.Delay(500); continue; } await Press(Array.IndexOf(order, s.CurrentView is "mods_home" or "presets" ? "mods" : s.CurrentView) < Array.IndexOf(order, view) ? "rb" : "lb"); await Task.Delay(500); if (s.CurrentView == "mods_home") await Questions(); } if (s.CurrentView != view) throw new Exception($"{view} is not reached: {s.CurrentView}"); }
        async Task Category(string tab) { await Page("settings"); for (int i = 0; i < 4 && !s.InColumn; i++) await Press("b"); for (int i = 0; i < 12 && Tab() != tab; i++) await Press("down"); if (Tab() != tab) throw new Exception(tab + " is not reached"); await Press("right"); await Task.Delay(300); }
        async Task Type(string text) { foreach (char c in text) if (c == ' ') await Press("y"); else await Do("key:" + c); }

        async Task Settings()
        {
            await Category("Game"); await Go("set:volume"); string file = Ini("display.ini"), was = s.GetSetting("volume");
            await Press("right"); Check(On() == "set:volume" && s.GetSetting("volume") == was, "settings: Right alone changes nothing");
            await Press("a"); Check((string?)Get("_editRow") == "volume", "settings: A holds the volume"); await Press("left", "left"); Picture("volume-held");
            Check((string)Get("_editValue")! != was && s.GetSetting("volume") == was && Ini("display.ini") == file, $"settings: held, it shows {Get("_editValue")} and nothing is written yet");
            await Press("lb", "rt", "y", "down"); Check(s.CurrentView == "settings" && (string?)Get("_editRow") == "volume", "settings: held, no other button leads away");
            await Press("b"); Check(Get("_editRow") == null && s.GetSetting("volume") == was && !s.InColumn && Ini("display.ini") == file, "settings: B puts it back and stays on the row");
            await Press("a", "left", "a"); Check(int.Parse(s.GetSetting("volume")) == int.Parse(was) - 5 && Ini("display.ini").Contains("volume = " + s.GetSetting("volume")), $"settings: A keeps it: {was} is {s.GetSetting("volume")}, also in display.ini");
            await Press("a"); await Send("left 1 0", 900); await Send("left 0 0", 300); Check((string)Get("_editValue")! == "100", $"settings: the stick held to the right runs to the end ({Get("_editValue")})"); await Press("a");
            await Press("left"); Check(s.InColumn && Tab() == "Game", "settings: Left goes back to the categories"); await Press("right");
            foreach (string key in new[] { "menu_sounds", "complete_save" }) { await Go("set:" + key); string on = s.GetSetting(key); string to = on == "on" ? "left" : "right"; await Press("a", to); Check(s.GetSetting(key) == on, $"settings: A holds {key}"); await Press("a"); string off = s.GetSetting(key); if (s.HasPrompt) { Console.WriteLine($"   {key} asks: {Asked()}"); await Press("b"); continue; } await Press("a", to == "left" ? "right" : "left", "a"); Check(off != on && s.GetSetting(key) == on && On() == "set:" + key, $"settings: A turns {key} ({on}, {off}) and back"); }
            await Category("Display & Graphics"); await Go("set:pacing"); string pace = s.GetSetting("pacing"); await Press("a"); Picture("list-open"); Check((string?)Get("_openDropdownKey") == "pacing", "settings: A opens a list");
            await Press("down", "b"); Check(Get("_openDropdownKey") == null && s.GetSetting("pacing") == pace && !s.InColumn, "settings: B closes it, nothing changed");
            await Press("a", pace == "clock" ? "down" : "up", "a"); Check(s.GetSetting("pacing") != pace && Ini("display.ini").Contains("pacing = " + s.GetSetting("pacing")), $"settings: A picks from it ({pace}, {s.GetSetting("pacing")})");
            var seen = new List<string>(); for (int i = 0; i < 9; i++) { await Press("rt"); seen.Add(Tab()); } for (int i = 0; i < 9; i++) await Press("lt"); Check(seen.Contains("Controls") && seen[^1] == "Storage" && Tab() == "Game", "settings: RT and LT go through the categories: " + string.Join(", ", seen.Distinct()));
        }
        async Task Controls()
        {
            string Bound() => Ini("controllers.ini"); await Category("Controls"); await Until(() => s.RemapFocus != "", 3); Picture("controls"); Check(s.Remap?.Selected?.Type == (kind == "xbox" ? "xbox360" : "ps4"), $"controls: shows the {kind} controller ({s.Remap?.Selected})");
            await Do("remap:set:X"); Check(s.Remap!.Capturing == "X", "controls: A on a button waits for one"); Picture("controls-waiting"); await Press("b"); Check(s.Remap!.Capturing == null && s.OnPadPage && !s.InColumn && Bound().Contains("X = east"), "controls: B is the answer, not the way back");
            await Press("y"); Check(!Bound().Contains("X = east") && s.RemapFocus == "remap:set:X" && !s.HasPrompt, "controls: the upper button resets it");
            await Press("a", "rt"); Check(Bound().Contains("X = righttrigger") && s.OnPadPage, "controls: a trigger is an answer too");
            await Go("sticks:open"); await Press("a"); Check(s.RemapFocus == "sticks:dz:0", $"controls: A opens the sticks, on the dead zone ({s.RemapFocus})"); Picture("sticks-open");
            await Go("sticks:dz:0"); int dz = s.Sticks!.Deadzone[0]; await Press("a", "right", "right"); Check(s.Sticks.Deadzone[0] == dz + 2, "controls: a dead zone is moved"); await Press("b"); Check(s.Sticks.Deadzone[0] == dz && s.RemapFocus == "sticks:dz:0", "controls: B puts it back");
            await Press("a", "right", "a"); Check(s.Sticks.Deadzone[0] == dz + 1, "controls: A keeps it");
            // a calibration: let go, then rolled round, 90 % of the way
            await Do("sticks:calibrate:0"); Check(s.Sticks.Measuring, "controls: A starts a calibration"); await Task.Delay(1900);
            for (int turn = 0; turn < 2; turn++) for (int i = 0; i <= 48 && s.Sticks.Measuring; i++) { double at = i * Math.PI / 24; await Send(FormattableString.Invariant($"left {.9 * Math.Sin(at):0.000} {-.9 * Math.Cos(at):0.000}"), 12); if (turn == 0 && i == 24) Picture("calibrating"); }
            await Send("left 0 0", 900); Picture("calibrated"); Console.WriteLine($"   after it: {s.RemapFocus}, measuring {s.Sticks?.Measuring}, says \"{s.Sticks?.Status}\", range {s.Sticks?.Range[0]}");
            Check(s.OnPadPage && !s.InColumn && s.Sticks?.Measuring == false && s.Sticks.Range[0] is > 80 and < 92, $"controls: rolled round, the stick is measured ({s.Sticks?.Range[0]} %) and the page stays");
            if (On() != "sticks:open") await Press("b"); Check(s.RemapFocus == "sticks:open", $"controls: B closes the sticks ({On()})");
            await Press("start"); Check(s.HasPrompt && On() == "modal:no", "controls: Start asks before all is reset"); Picture("reset-all"); await Press("b"); Check(!s.HasPrompt && Bound().Contains("X = righttrigger"), "controls: B keeps everything");
            await Press("start"); await Press("right", "a"); Check(!s.HasPrompt && s.OnPadPage && !Bound().Contains("X = righttrigger") && s.Sticks!.Range[0] == 100 && s.Sticks.Deadzone[0] == 0, "controls: Reset puts buttons and sticks back");
            await Press("b"); Check(s.InColumn && Tab() == "Controls", "controls: B goes back to the categories");
        }
        async Task Mods()
        {
            int Folders() => Directory.GetDirectories(In("mods")).Count(d => Path.GetFileName(d).StartsWith("Mod "));
            await Page("mods"); Check(await Until(() => ((System.Collections.ICollection)Get("_modLines")!).Count == 25, 20), $"mods: the 24 made-up ones and the code patches are listed ({((System.Collections.ICollection)Get("_modLines")!).Count})");
            await Go("modtoggle:0"); await Press("down"); string kept = On(); Picture("mods"); await Press("y"); Check(Asked() == "Remove mod?" && On() == "modal:no", $"mods: the upper button asks first ({Asked()}, {On()})"); Picture("mods-remove");
            await Press("a"); Check(!s.HasPrompt && Folders() == 24 && On() == kept, "mods: A on Cancel keeps the mod, and the same row"); await Press("y", "b"); Check(!s.HasPrompt && Folders() == 24 && s.CurrentView == "mods", "mods: so does B");
            await Press("y", "right"); Check(On() == "modal:yes", "mods: Right goes to Remove"); await Press("a"); Check(await Until(() => Folders() == 23 && Ready(), 20), $"mods: Remove removes its folder ({Folders()} left)"); await Task.Delay(600); Picture("mods-removed");
            Check(!Directory.Exists(In("mods/Mod 02")) && s.CurrentView == "mods" && !s.HasPrompt && On().StartsWith("modtoggle:"), $"mods: the chosen one and no other, and the list stays ({On()}, {Asked()})");
            // the long list, the search, and what was chosen
            await Go("modtoggle:0"); await Press("rt"); string far = On(); await Send("right 0 1", 200); await Send("right 0 0", 300); string farther = On(); int Line(string id) => int.TryParse(id.Split(':')[^1], out int n) ? n : -1;
            Check(Line(far) > 1 && Line(farther) > Line(far), $"mods: RT, then the right stick jump down the list ({far}, {farther})"); await Task.Delay(300); Check(Hits().Any(h => h.Id == farther), "mods: what is chosen is in sight");
            await Press("rb"); await Task.Delay(700); Check(s.CurrentView == "news", "pages: RB goes to News"); await Press("lb"); await Task.Delay(400); await Until(Ready, 20); await Task.Delay(500); Check(!s.HasPrompt, "mods: a question answered with Later is not asked again on the next visit"); if (s.HasPrompt) await Press("b"); Check(s.CurrentView == "mods_home" && On() == "hub:mods", $"pages: LB comes back to the Mods menu ({On()})"); await Press("a"); await Task.Delay(600); Check(s.CurrentView == "mods" && On() == farther, $"pages: Your mods opens on the same mod ({On()})");
            await Send("right 0 -1", 1500); await Send("right 0 0", 300); Check(On().StartsWith("act:") || Line(On()) == 0, $"mods: the right stick held up runs back to the top ({On()})");
            await Press("x"); Check(s.BoardText != null, "search: the left button opens the keyboard"); await Type("mod 17"); Picture("search"); await Press("start"); await Task.Delay(300);
            Check((string)Get("_modFind")! == "mod 17" && ((System.Collections.ICollection)Get("_modLines")!).Count == 1, $"search: finds one mod (\"{Get("_modFind")}\")"); await Press("b"); Check((string)Get("_modFind")! == "" && s.CurrentView == "mods", "search: B clears it first");
        }
        async Task PresetPages()
        {
            if (s.CurrentView == "mods") { await Press("b"); await Task.Delay(600); } await Do("act:presets"); await Task.Delay(600); int had = Presets().Presets.Count; foreach (int i in new[] { 1, 2 }) { await Do("ps:new"); await Do("ps:ask:save"); await Task.Delay(300); }
            Check(Presets().Presets.Count == had + 2, "presets: two are made"); for (int i = 0; i < 6 && !On().StartsWith("ps:sel:"); i++) await Press("left"); string chosen = On(); Picture("presets"); await Press("y"); Check(s.HasPrompt && On() == "modal:no", "presets: the upper button asks first"); Picture("presets-delete");
            await Press("b"); Check(!s.HasPrompt && Presets().Presets.Count == had + 2 && s.CurrentView == "presets", "presets: B keeps it"); await Press("y", "right", "a"); await Task.Delay(300);
            Check(Presets().Presets.Count == had + 1 && !Presets().Presets.Any(p => "ps:sel:" + p.Id == chosen), "presets: Delete deletes that one"); await Press("b"); await Task.Delay(600); Check(s.CurrentView == "mods_home" && On() == "act:presets", $"presets: B goes back to its button ({On()})");
        }
        async Task Plugging()
        {
            await Category("Game"); await Go("set:volume"); string was = s.GetSetting("volume"); await Press("a", "left"); string shown = (string)Get("_editValue")!; Unplug(); Check(await Until(() => Pads().Count == 0, 6), "unplugged in the middle of a setting: noticed"); Picture("unplugged");
            Check((string?)Get("_editRow") == "volume" && s.GetSetting("volume") == was, "unplugged: nothing is written"); await Plug(); Check(await Until(() => Pads().Count == 1, 8), "plugged in again: noticed"); await Task.Delay(400);
            await Press("left"); Check((string?)Get("_editRow") == "volume" && (string)Get("_editValue")! != shown, $"plugged in again: goes on where it was ({shown}, {Get("_editValue")})"); await Press("b"); Check(s.GetSetting("volume") == was && Get("_editRow") == null, "plugged in again: B still puts the old value back");
            await Category("Controls"); await Until(() => s.RemapFocus != "", 3); await Do("remap:set:Y"); Unplug(); await Until(() => Pads().Count == 0, 6); var waits = Stopwatch.StartNew(); bool ended = await Until(() => s.Remap?.Capturing == null, 3); Picture("unplugged-waiting"); Check(ended, $"unplugged while Controls waits for a button: it stops waiting (after {waits.Elapsed.TotalSeconds:0.0} s; {s.Remap?.Capturing}, {s.Remap?.Pads.Count} there)");
            await Plug(); await Until(() => Pads().Count == 1, 8); await Task.Delay(900); Picture("plugged-controls"); await Press("down"); string on = On(); await Press("up"); Check(s.OnPadPage && on != "" && On() != "" && s.Remap?.Selected != null, $"plugged in again: Controls can be used ({on}, {On()}, {s.Remap?.Selected})"); await Press("b"); if (!s.InColumn) await Press("b"); Check(s.InColumn, "plugged in again: B goes back");
            await Press("right"); await Do("sticks:open"); await Do("sticks:calibrate:0"); Check(s.Sticks?.Measuring == true, "a calibration starts"); Unplug(); await Until(() => Pads().Count == 0, 6); await Task.Delay(1200); Check(s.Sticks?.Measuring != true, "unplugged while a stick is measured: it stops");
            await Plug(); await Until(() => Pads().Count == 1, 8); await Task.Delay(900); for (int i = 0; i < 3 && !s.InColumn; i++) await Press("b"); Check(s.InColumn, "plugged in again: B leads out of the sticks");
            // another program's window in front, and the launcher asking for the front meanwhile
            await Page("play"); string here = On(); string way = "down"; await Press(way); if (On() == here) { way = "right"; await Press(way); } await Press(way == "down" ? "up" : "left"); here = On(); File.Delete(In("window"));
            using (var other = Process.Start(new ProcessStartInfo(In("build/ssbu.exe")) { UseShellExecute = false, CreateNoWindow = true })!)
            {
                Check(await Until(() => File.Exists(In("window")) && GetForegroundWindow() != hwnd, 10), "behind another window: it is"); window.Activate(); await Task.Delay(500); bool behind = GetForegroundWindow() != hwnd;
                await Press(way, "a"); if (behind) Check(On() == here && s.CurrentView == "play" && (string)Get("_playOpen")! == "", $"behind another window: the controller moves nothing here ({here}, {On()}; the window counts itself active: {window.IsActive})"); else Console.WriteLine("SKIP behind another window: Windows gave the front back at once");
                await other.WaitForExitAsync();
            }
            await ToFront(); await Task.Delay(600); await Press(way); Check(On() != here, $"in front again: it does ({here}, {On()}, {GetForegroundWindow() == hwnd})");
            // the D-pad held while the cable is pulled: nothing runs on
            await Page("mods"); await Go("modtoggle:0"); await Send("down down", 600); Unplug(); await Until(() => Pads().Count == 0, 6); string at = On(); await Task.Delay(700); Check(On() == at, $"unplugged with the D-pad held: it stops ({at}, {On()})"); await Plug(); await Until(() => Pads().Count == 1, 8); await Task.Delay(400);
        }
        async Task Game()
        {   // (a tool that finds nothing to do before the start: the real one wants the game's own files)
            File.WriteAllText(In("game"), "window 8000"); File.WriteAllText(In("tools/os_mods.py"), StartChecks.Mods); File.WriteAllText(In("status.json"), "{\"mods\":[],\"needs_build\":\"\",\"needs_refresh\":\"\",\"needs_build_vanilla\":\"\"}");
            await Page("play"); string panel = "play:open:vanilla"; await Do(panel); await Task.Delay(500); string first = On(); Picture("play-menu"); File.Delete(In("window")); await Press("a");
            var since = Stopwatch.StartNew(); string Now() => $"{since.Elapsed.TotalSeconds:0.0} s: starting {s.StartingGame}, running {s.GameRunning}, its window {File.Exists(In("window"))}, asked {Asked()}";
            for (int i = 0; i < 3 && !await Until(() => !IsWindowVisible(hwnd), 5); i++) { Console.WriteLine("   " + Now()); Picture($"starting-{i}"); Windows(); }
            Console.WriteLine("   " + Now()); Check(await Until(() => !IsWindowVisible(hwnd), 20), $"game: A on {first} starts it, and the launcher is out of the way"); Check(await Until(() => File.Exists(In("window")), 10), "game: its window is there");
            await Press("down", "b", "rb"); await Send("down a"); Check(await Until(() => IsWindowVisible(hwnd), 20), "game: the launcher is back after it"); await doing; await Task.Delay(1300); Picture("after-game"); Check(GetForegroundWindow() == hwnd, $"game: the launcher is in front after it ({InFront()})");
            Check(s.CurrentView == "play" && !s.HasPrompt && !s.StartingGame && On() == first, $"game: what was pressed in it moved nothing here, nor the A still held, nor the mouse that rests there ({s.CurrentView}, {On()}, {Asked()})");
            await Send("up a", 300); Check(await Until(() => Pads().Count == 1, 6), "game: the controller is read again"); await Press("b"); Check(On() == panel, $"game: and works: B goes back to the panel ({On()})");
            await Press("start"); Check(s.HasPrompt && On() == "modal:yes", "play: Start asks before it closes the launcher, and starts on Close"); await Press("b"); Check(!s.HasPrompt && IsWindowVisible(hwnd), "play: B stays");
            // the player goes to another window while the game runs: the launcher comes back without taking the front from it
            await ToFront(); await Do(panel); await Task.Delay(500); File.Delete(In("window")); await Press("a"); Check(await Until(() => !IsWindowVisible(hwnd) && File.Exists(In("window")), 20), "game again: it runs"); await Task.Delay(700); File.WriteAllText(In("game"), "window 16000"); File.Delete(In("window"));
            using var other = Process.Start(new ProcessStartInfo(In("build/ssbu.exe")) { UseShellExecute = false, CreateNoWindow = true })!; await Until(() => File.Exists(In("window")), 8); await Task.Delay(300); GetWindowThreadProcessId(GetForegroundWindow(), out uint now); bool went = now == other.Id;
            await Until(() => IsWindowVisible(hwnd), 20); await doing; await Task.Delay(1000); GetWindowThreadProcessId(GetForegroundWindow(), out now); if (went) Check(now == other.Id, $"game: the window the player went to stays in front ({InFront()})"); else Console.WriteLine($"SKIP game: Windows did not let another window to the front ({InFront()})");
            await other.WaitForExitAsync(); File.WriteAllText(In("game"), "window");
        }

        async void Walk()
        {
            try
            {
                await Task.Delay(2500); hwnd = window.TryGetPlatformHandle()!.Handle; await ToFront(); Check(GetForegroundWindow() == hwnd, $"the window is in front ({InFront()})"); if (GetForegroundWindow() != hwnd) Picture("not-in-front");
                if (!await Plug()) { Console.WriteLine("SKIP real pad: no virtual controller here (the ViGEm driver, and vgamepad for Python)"); return; }
                s.Navigate("play"); var c = Stopwatch.StartNew(); Check(await Until(() => Pads().Count == 1, 12), $"controller: noticed after {c.Elapsed.TotalSeconds:0.0} s"); if (Pads().Count == 0) return; await Task.Delay(500);
                string name = PadNames.Of(Pads()[0], Pads()); Console.WriteLine($"   {Pads()[0]}, called \"{name}\""); Check(!name.Contains('#'), $"controller: called by its own name (\"{name}\")");
                string first = On(); bool across = Hits().Where(h => h.Id.StartsWith("play:open:")).Select(h => (int)h.R.Y).Distinct().Count() < 4; string on = across ? "right" : "down", back = across ? "left" : "up"; await Press(back, back); await Press(on); string right = On(); await Press(back); string left = On(); await Send(across ? "left 1 0" : "left 0 1", 120); await Send("left 0 0", 300); Check(left != right && On() == right, $"controller: the D-pad and the stick move ({left}, {right})"); Picture("play");
                await Part("settings", Settings); await Part("controls", Controls); await Part("mods", Mods); await Part("presets", PresetPages); await Part("unplugged and plugged in", Plugging); await Part("the game", Game);
            }
            catch (Exception error) { Check(false, error.ToString()); }
            finally { if (pad != null) Unplug(); window.Close(); await Task.Delay(400); stop.Cancel(); }
        }
        Dispatcher.UIThread.UnhandledException += (_, e) => { e.Handled = true; if (LauncherCrash.Expected(e.Exception)) Console.WriteLine("   expected: " + e.Exception.Message); else Check(false, "unhandled: " + e.Exception); };
        try { window.Show(); Walk(); Dispatcher.UIThread.MainLoop(stop.Token); }
        finally { for (int i = 0; i < 20; i++) try { Directory.Delete(root, true); break; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(200); } }   // (its copy of SDL stays loaded)
    }
}
