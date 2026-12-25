// SPDX-License-Identifier: GPL-3.0-or-later
// The settings files' writer both launchers share (OpenSmash.Core IniFile.cs) on made-up files: edits made as the game's
// settings menu makes them (runtime/hle_settings.c settings_ini_set; tests/test_launcher_ini.py holds the same rules for
// tools/launcher.ps1): a value's comment and the other lines kept, CRLF kept, a new key after its section's last line,
// nothing written when the value is already there, no .tmp file left.
using System;
using System.IO;
using System.Text;
using OpenSmash.Core;

static class IniFileChecks
{
    public static void Run(Action<bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "os-ini-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            string display = Path.Combine(root, "display.ini");
            File.WriteAllText(display, "; display.ini\n\n; window = windowed | borderless | fullscreen\nwindow = windowed\npacing = clock   ; the clock\n");
            IniFile.Set(display, "", "pacing", "vrr");
            IniFile.Set(display, "", "window", "borderless");
            IniFile.Set(display, "", "overlay", "0");
            check(File.ReadAllText(display) == "; display.ini\n\n; window = windowed | borderless | fullscreen\nwindow = borderless\npacing = vrr   ; the clock\noverlay = 0\n",
                  "ini: values changed in place, comments kept, a new key added at the end");
            check(IniFile.Value(display, "", "pacing") == "vrr" && IniFile.Value(display, "", "missing") == null, "ini: a value read without its comment; a missing key is null");
            check(!File.Exists(display + ".tmp"), "ini: no .tmp file left after a save");

            DateTime written = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(display, written);
            IniFile.Set(display, "", "pacing", "vrr");
            check(File.GetLastWriteTimeUtc(display) == written, "ini: the same value again writes nothing (the file's date stays)");

            string crlf = Path.Combine(root, "crlf.ini");
            File.WriteAllBytes(crlf, Encoding.UTF8.GetBytes("window = windowed\r\npacing = clock\r\n"));
            IniFile.Set(crlf, "", "pacing", "display");
            check(File.ReadAllText(crlf) == "window = windowed\r\npacing = display\r\n", "ini: CRLF line ends kept");

            string pads = Path.Combine(root, "controllers.ini");
            File.WriteAllText(pads, "[general]\nkeyboard_player = 1\n\n[device default]\nlayout = positional\n; R = righttrigger\n");
            IniFile.Set(pads, "general", "background", "0");
            IniFile.Set(pads, "device default", "deadzone", "10");
            IniFile.Set(pads, "players", "2", "abc");
            check(File.ReadAllText(pads) == "[general]\nkeyboard_player = 1\nbackground = 0\n\n[device default]\nlayout = positional\n; R = righttrigger\ndeadzone = 10\n\n[players]\n2 = abc\n",
                  "ini: a new key after its section's last line; a new section at the end after a blank line");
            check(IniFile.Value(pads, "GENERAL", "Background") == "0" && IniFile.Value(pads, "", "background") == null, "ini: sections and keys match without case; a sectioned key is not a top-level one");

            string server = Path.Combine(root, "sub", "online_server.txt");
            IniFile.SetFirstLine(server, "auto");
            check(File.ReadAllText(server).TrimEnd() == "auto" && IniFile.FirstLine(server) == "auto", "first line: a missing file and folder made");
            File.WriteAllText(server, "# The online lobby\n# host:port\n\nsmash.example:39421 friends\n");
            IniFile.SetFirstLine(server, "lan");
            check(File.ReadAllText(server) == "# The online lobby\n# host:port\n\nlan\n", "first line: replaced, its comments kept");
            IniFile.SetFirstLine(server, "");
            check(File.ReadAllText(server) == "# The online lobby\n# host:port\n\n" && IniFile.FirstLine(server) == "", "first line: an empty value removes it");

            string twice = Path.Combine(root, "twice.ini"), both = "[display]\nwindow = windowed ; first\nvolume = 20\n[more]\nWindow = fullscreen\n";
            File.WriteAllText(twice, both);
            check(IniFile.Value(twice, null, "window") == "windowed" && IniFile.Value(twice, null, "window", last: true) == "fullscreen" && IniFile.Value(twice, "", "window") == null,
                  "ini: anywhere in the file, the first or the last of a key that is there twice");
            IniFile.Set(twice, null, "window", "borderless", every: true); IniFile.Set(twice, null, "overlay", "0", every: true);
            check(File.ReadAllText(twice) == "[display]\nwindow = borderless ; first\nvolume = 20\n[more]\nWindow = borderless\noverlay = 0\n", "ini: each line of a key that is there twice changed, a new key at the end");

            string ansi = Path.Combine(root, "ansi.ini");
            File.WriteAllBytes(ansi, Encoding.Latin1.GetBytes("; größer\nwindow = windowed\nname = José\n"));
            IniFile.Set(ansi, "", "window", "fullscreen");
            check(Encoding.Latin1.GetString(File.ReadAllBytes(ansi)) == "; größer\nwindow = fullscreen\nname = José\n" && IniFile.Value(ansi, "", "name") == "José", "ini: a file that is not UTF-8 keeps its accents");
            IniFile.Set(ansi, "", "name", "ピカ");
            check(File.ReadAllText(ansi) == "; größer\nwindow = fullscreen\nname = ピカ\n", "ini: and becomes UTF-8 for letters it has no byte for");

            string wall = Path.Combine(root, "wall.ini"); Directory.CreateDirectory(wall); bool failed = false;
            try { IniFile.Set(wall, "", "a", "1"); } catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { failed = true; }
            check(failed && !File.Exists(wall + ".tmp"), "ini: a save that fails says so and leaves no .tmp file");
            Directory.CreateDirectory(display + ".tmp"); var free = System.Threading.Tasks.Task.Run(() => { System.Threading.Thread.Sleep(40); Directory.Delete(display + ".tmp"); });
            IniFile.Set(display, "", "pacing", "clock"); free.Wait();
            check(IniFile.Value(display, "", "pacing") == "clock", "ini: a file held for a moment is written all the same");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
