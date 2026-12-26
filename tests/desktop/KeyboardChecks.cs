using System.Reflection;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

// The keyboard on the Button layout page (Visuals/KeyboardArtwork.cs), and Controls without D-pad moves and Stick taunts.
static class KeyboardChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); Console.WriteLine("PASS " + message); }

    sealed class NoPads : IPadSource
    {
        public string Problem => "";
        public List<PadDevice> List = [];
        public IReadOnlyList<PadDevice> Pads() => List.ToList();
        public ISet<string> Pressed(uint id) => new HashSet<string>();
        public void Dispose() { }
    }

    public static void Run(string root)
    {
        Map(Path.Combine(root, "keyboard"));
        Page(root);
    }

    static void Map(string folder)
    {
        Directory.CreateDirectory(folder); string ini = Path.Combine(folder, "controllers.ini");
        var map = new KeyMap(ini);
        Check(map.Shown("A") == "Z" && map.Shown("X") == "C" && map.Shown("ZR") == "W" && map.Has("WALK") && !map.Has("MODX") && map.Player == "1" && !KeyMap.Buttons.Any(map.Changed), "keyboard: without a file, the game's own keys (hle_pad.c KB_DEFAULT, the standard set), for player 1");
        File.WriteAllText(ini, "[general]\nkeyboard_player = 0\n[keyboard]\nmovement = leverless\n"); map = new KeyMap(ini);
        Check(map.Shown("A") == "U" && map.Shown("X") == "Space" && map.Shown("ZR") == ";" && map.Shown("LSTICK_UP") == "W" && map.Keys("UP").SequenceEqual([38]) && map.Shown("MODX") == "Shift" && map.Keys("MODY").Length == 0 && !map.Has("WALK") && map.Player == "0" && !KeyMap.Buttons.Any(map.Changed), "keyboard: with movement = leverless, that set (hle_pad.c), and nothing is marked as changed");
        map.Begin("B", []); map.Pressed(0xBC); string own = File.ReadAllText(ini); Check(map.Shown("B") == "," && own.Contains("[leverless]") && own.Contains("B = Comma") && map.Changed("B"), "keyboard: a key of that set is written to its section, punctuation by its name");
        File.WriteAllText(ini, own.Replace("[keyboard]", "[keyboard]\nA = G")); map = new KeyMap(ini); Check(map.Shown("A") == "U" && map.Shown("B") == ",", "keyboard: with movement = leverless, [keyboard]'s own keys are not used");
        foreach (string how in new[] { "full", "ssf2", "else" }) { File.WriteAllText(ini, $"[keyboard]\nmovement = {how}\n[leverless]\nA = G\n"); map = new KeyMap(ini); Check(map.Shown("A") == "Z" && map.Shown("ZL") == "Q" && map.Shown("UP") == "" && map.Has("WALK") && !map.Has("MODX"), $"keyboard: movement = {how} has the keys of [keyboard]"); }
        File.WriteAllText(ini, "[keyboard]\nA = G\n"); map = new KeyMap(ini); Check(map.Shown("A") == "G" && map.Shown("B") == "X", "keyboard: a file with keys from before there was a choice keeps that set");
        map.Default("A"); map = new KeyMap(ini); Check(map.Shown("A") == "Z" && File.ReadAllText(ini).Contains("movement = full"), "keyboard: also when its last key goes back to default");
        map.Reset(); Check(new KeyMap(ini).Shown("A") == "Z" && !File.ReadAllText(ini).Contains("movement"), "keyboard: Reset brings the default set");
        File.WriteAllText(ini, "; mine\n[general]\nkeyboard_player = 2\n[keyboard]\nA = G, num5, return\nB = none\nSTICK_L = 0x41\n[device default]\nA = east\n");
        map = new KeyMap(ini);
        Check(map.Player == "2" && map.Keys("A").SequenceEqual([(int)'G', 0x65, 13]) && map.Keys("B").Length == 0 && map.Keys("LSTICK").SequenceEqual([(int)'A']), "keyboard: lists, other names of a key, none, a code and the older name of a stick click are read");
        Check(map.Changed("A") && map.Changed("B") && !map.Changed("X") && map.On('A').SequenceEqual(["LSTICK", "L"]), "keyboard: what was changed, and all a key does");
        map.Begin("X", [13]); map.Pressed(13); Check(map.Capturing == "X", "keyboard: the Enter still held from choosing is not the answer");
        map.LetGo(13); map.Pressed(0x70); Check(map.Capturing == "X" && map.Status.Contains("another"), "keyboard: F1 is the game's own");
        map.Pressed(13); Check(map.Capturing == null && map.Shown("X") == "Enter", "keyboard: Enter pressed anew is");
        string text = File.ReadAllText(ini); Check(text.StartsWith("; mine\n") && text.Contains("X = Enter") && text.Contains("A = east"), "keyboard: the rest of the file stays");
        map.Default("X"); Check(map.Shown("X") == "C" && !File.ReadAllText(ini).Contains("X = Enter"), "keyboard: Default takes the line out");
        map.StepPlayer(-1); map.StepPlayer(-1); Check(map.Player == "0", "keyboard: no player before the first"); map.StepPlayer(-1); Check(map.Player == "8", "keyboard: and round to the last");
        string whole = File.ReadAllText(ini); File.WriteAllText(ini, "[keyboard]\nA = G,\nB =\n"); map = new KeyMap(ini);
        Check(map.Keys("A").SequenceEqual([(int)'G']) && map.Keys("B").Length == 0, "keyboard: a line without a key, or with a comma too many, is read as the game reads it"); File.WriteAllText(ini, whole); map = new KeyMap(ini);
        map.Reset(); Check(!KeyMap.Buttons.Any(map.Changed) && File.ReadAllText(ini).Contains("A = east") && map.Player == "8", "keyboard: Reset leaves the controllers and the player");
    }

    static void Page(string root)
    {
        var project = new Project(root, Project.CurrentPlatform); string ini = project.ConfigFile("controllers.ini"); string? saved = File.Exists(ini) ? File.ReadAllText(ini) : null;
        Directory.CreateDirectory(Path.GetDirectoryName(ini)!); File.WriteAllText(ini, "[general]\nkeyboard_player = 0\n[keyboard]\nmovement = leverless\n[device default]\nA = east\n[device aa]\ndpad_moves = on\n");
        var pads = new NoPads { List = [new PadDevice(1, "Pro Controller", "switchpro", "aa")] };
        bool built = File.Exists(project.GameExecutable); if (!built) { Directory.CreateDirectory(Path.GetDirectoryName(project.GameExecutable)!); File.WriteAllText(project.GameExecutable, "stand-in"); }
        var window = new MainWindow([], root, enableBackgroundActions: false); var s = window.Surface; s.PadSourceFactory = () => pads; s.FrozenTime = 5;
        try
        {
            window.Show(); window.Width = 1280; window.Height = 720; void Step() { s.FrozenTime += .1; s.InvalidateVisual(); using (window.CaptureRenderedFrame()) { } }
            void Down(PhysicalKey k) { window.KeyPressQwerty(k, RawInputModifiers.None); Step(); }
            void Up(PhysicalKey k) { window.KeyReleaseQwerty(k, RawInputModifiers.None); Step(); }
            void Key(PhysicalKey k) { Down(k); Up(k); }
            var held = (HashSet<int>)typeof(ClassicSurface).GetField("_keysHeld", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(s)!;
            void To(string id) { typeof(ClassicSurface).GetField("_remapFocus", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(s, id); Step(); }

            s.Navigate("remap"); Step(); s.Focus();
            Check(!s.OnKeyboard && s.Remap!.Selected != null, "keyboard page: a connected controller comes first");
            // (every button sinks while it is held down, and comes back up)
            byte[] Seen()
            {
                s.InvalidateVisual(); using var f = window.CaptureRenderedFrame()!; var all = new byte[f.PixelSize.Width * f.PixelSize.Height * 4]; var hold = System.Runtime.InteropServices.GCHandle.Alloc(all, System.Runtime.InteropServices.GCHandleType.Pinned);
                try { f.CopyPixels(new PixelRect(f.PixelSize), hold.AddrOfPinnedObject(), all.Length, f.PixelSize.Width * 4); } finally { hold.Free(); }
                return all;
            }
            void Sinks(params string[] ids)
            {
                var pressed = typeof(ClassicSurface).GetField("_pressed", BindingFlags.Instance | BindingFlags.NonPublic)!; var over = typeof(ClassicSurface).GetField("_hover", BindingFlags.Instance | BindingFlags.NonPublic)!;
                foreach (string id in ids)
                {
                    over.SetValue(s, id); for (int i = 0; i < 12; i++) Step(); var up = Seen(); pressed.SetValue(s, id); bool sank = !Seen().SequenceEqual(up); pressed.SetValue(s, "");
                    Check(sank && Seen().SequenceEqual(up), $"{id} sinks while it is held down"); over.SetValue(s, "");
                }
            }
            for (int i = 0; i < 12; i++) Step();
            Sinks("remap:set:X", "remap:set:UP", "remap:pads", "sticks:open", "remap:reset"); s.Activate("sticks:open"); Step(); Sinks("sticks:calibrate:0", "remap:set:LSTICK", "sticks:done"); s.Activate("sticks:done"); Step();
            s.Activate("remap:pads"); Step(); s.Activate("remap:pad:keyboard"); Step();
            Check(s.OnKeyboard, "keyboard page: chosen in the same list");
            Sinks("keys:set:X", "keys:player", "keys:less", "keys:key:85");
            Down(PhysicalKey.G); Check(held.Contains('G'), "keyboard page: a pressed key lights up"); Up(PhysicalKey.G); Check(held.Count == 0, "keyboard page: and goes out");
            Key(PhysicalKey.ArrowDown); To("keys:set:X"); Down(PhysicalKey.Enter); Check(s.Keyboard!.Capturing == "X", "keyboard page: Enter waits for X's key");
            Down(PhysicalKey.Enter); Check(s.Keyboard.Capturing == "X", "keyboard page: Enter held down is not the answer"); Up(PhysicalKey.Enter);
            Key(PhysicalKey.Escape); Check(s.Keyboard.Capturing == null && s.OnPadPage, "keyboard page: Esc only cancels");
            Key(PhysicalKey.Enter); Key(PhysicalKey.G); Check(File.ReadAllText(ini).Contains("[leverless]") && s.Keyboard.Shown("X") == "G", "keyboard page: the next key is X's");
            Key(PhysicalKey.Enter); s.Activate("keys:key:" + (int)'H'); Check(s.Keyboard.Shown("X") == "H", "keyboard page: a key can be clicked on the drawing");
            To("keys:set:X"); Key(PhysicalKey.Delete); Check(s.Keyboard.Shown("X") == "Space" && s.RemapFocus == "keys:set:X", "keyboard page: Delete brings the chosen button's default key back");
            foreach (var (at, k, to) in new[] { ("LSTICK_UP", PhysicalKey.ArrowDown, "LSTICK"), ("LSTICK", PhysicalKey.ArrowDown, "LSTICK_DOWN"), ("LSTICK", PhysicalKey.ArrowLeft, "LSTICK_LEFT"), ("LSTICK_UP", PhysicalKey.ArrowRight, "LSTICK_RIGHT"), ("LSTICK_RIGHT", PhysicalKey.ArrowRight, "LEFT"), ("UP", PhysicalKey.ArrowDown, "DOWN"), ("RSTICK_DOWN", PhysicalKey.ArrowUp, "RSTICK") })
            { To("keys:set:" + at); Key(k); Check(s.RemapFocus == "keys:set:" + to, $"keyboard page: {k} from {at}: {to} ({s.RemapFocus})"); }
            var seen = new HashSet<string>(); var from = new Queue<string>(["keys:set:A"]);
            while (from.TryDequeue(out var f)) foreach (var k in new[] { PhysicalKey.ArrowUp, PhysicalKey.ArrowDown, PhysicalKey.ArrowLeft, PhysicalKey.ArrowRight }) { To(f); Key(k); if (seen.Add(s.RemapFocus)) from.Enqueue(s.RemapFocus); }
            var all = KeyMap.Buttons.Where(s.Keyboard!.Has).Select(b => "keys:set:" + b).Concat(["keys:player", "keys:reset", "settings:pads", "remap:pads"]).Where(id => !seen.Contains(id)).ToList(); Check(all.Count == 0, "keyboard page: the arrows reach every button " + string.Join(", ", all));
            To("keys:set:A"); MoveChecks.Walk(window, () => { if (s.InColumn) Key(PhysicalKey.ArrowRight); return s.RemapFocus; }, "Controls, keyboard");
            File.WriteAllText(ini, File.ReadAllText(ini).Replace("keyboard_player", "; keyboard_player")); s.Activate("keys:less"); s.Activate("keys:player"); Check(File.ReadAllText(ini).Contains("keyboard_player = 1"), "keyboard page: the player is chosen there too");
            To("remap:pads"); Key(PhysicalKey.Enter); Check(s.RemapFocus == "remap:pad:keyboard", "keyboard page: the list opens on the one that is used"); Key(PhysicalKey.ArrowUp); Key(PhysicalKey.Enter); Check(!s.OnKeyboard, "keyboard page: Up and Enter go back to the controller");
            pads.List.Clear(); Key(PhysicalKey.Escape); s.Navigate("remap"); Step(); Check(s.OnKeyboard, "keyboard page: shown at once when no controller is connected");

            // D-pad moves and Stick taunts are not in this launcher: what the game's own menu saved stays, until the controller is reset
            s.Navigate("settings"); Step(); var values = (Dictionary<string, string>)typeof(ClassicSurface).GetField("_iniValues", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(s)!;
            Check(!values.ContainsKey("dpad_moves") && !values.ContainsKey("stick_taunts"), "controls: no D-pad moves and no Stick taunts");
            File.WriteAllText(ini, "[device default]\nstick_taunts = on\nA = east\n[device aa]\ndpad_moves = on\n"); pads.List.Add(new PadDevice(1, "Pro Controller", "switchpro", "aa"));
            s.Navigate("remap"); Step(); s.Activate("sticks:calibrate:0"); s.Sticks!.Cancel(); s.Remap!.Write("X", "south"); Check(File.ReadAllText(ini).Contains("X = south") && File.ReadAllText(ini).Contains("dpad_moves = on") && File.ReadAllText(ini).Contains("stick_taunts = on"), "controls: another change leaves them alone");
            s.Activate("remap:reset"); Check(File.ReadAllText(ini).Contains("stick_taunts"), "controls: Reset all asks first"); s.Activate("modal:yes"); string text = File.ReadAllText(ini); Check(!text.Contains("dpad_moves") && !text.Contains("stick_taunts") && text.Contains("A = east"), "controls: Reset takes them out\n" + text);
            // (controllers always work in the background: no row for it, and an Off from the Windows launcher ends)
            File.AppendAllText(ini, "\n[general]\nbackground = 0\n"); typeof(ClassicSurface).GetMethod("ReadSettings", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(s, null); s.Navigate("remap"); Step();
            var hits = (System.Collections.IEnumerable)typeof(ClassicSurface).GetField("_hits", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(s)!; Check(File.ReadAllText(ini).Contains("background = 1") && !hits.Cast<object>().Any(h => h.ToString()!.Contains("background")), "controls: controllers work in the background, without a setting for it");
            bool was = s.SoundsOn; s.ChangeSetting("menu_sounds", "off"); Check(!s.SoundsOn, "game: Menu sounds switches them off"); s.SoundsOn = was;
        }
        finally { window.Close(); if (saved == null) File.Delete(ini); else File.WriteAllText(ini, saved); if (!built) File.Delete(project.GameExecutable); }
    }
}
