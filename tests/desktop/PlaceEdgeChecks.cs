// The launcher on a PC of another region, in a folder with an unusual name, and with a clock that is set back while it is open.
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia.Headless;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;
using OpenSmash.Visuals;
using SkiaSharp;

static class PlaceEdgeChecks
{
    const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
    static void Check(bool ok, string what) { if (!ok) throw new Exception(what); Console.WriteLine("PASS " + what); }

    public static void Run(string temporary)
    {
        var (own, standard, clock, language) = (CultureInfo.CurrentCulture, CultureInfo.DefaultThreadCurrentCulture, SteadyClock.Pc, UiLocale.Preference);
        try { UiLocale.Select("en"); Regions(temporary, own); Folders(temporary); Clock(temporary); }
        finally { UiLocale.Select(language); CultureInfo.CurrentCulture = own; Region.Settle(); CultureInfo.CurrentCulture = own; CultureInfo.DefaultThreadCurrentCulture = standard; SteadyClock.Pc = clock; }
    }

    static void Regions(string temporary, CultureInfo own)
    {
        using var file = Avalonia.Platform.AssetLoader.Open(new Uri("avares://OpenSmash.Avalonia/Assets/MPLUS1p-Medium.ttf")); using var letters = SKTypeface.FromStream(file);
        string log = Path.Combine(temporary, "game.log"); File.WriteAllText(log, "*** stopped during boot: illegal instruction\n");
        string today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        foreach (var (name, number, amount) in new[] { ("en-US", "1,234,567", "1,234.5"), ("de-DE", "1.234.567", "1.234,5"), ("fr-FR", "1\u00a0234\u00a0567", "1\u00a0234,5"), ("tr-TR", "1.234.567", "1.234,5"),
            ("ar-SA", "1,234,567", "1,234.5"), ("fa-IR", "1,234,567", "1,234.5"), ("ja-JP", "1,234,567", "1,234.5"), ("th-TH", "1,234,567", "1,234.5"), ("sv-SE", "1\u00a0234\u00a0567", "1\u00a0234,5") })
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name); Region.Settle();   // (as Program.Main begins)
            Check(Region.Own.Name == name && UiLocale.Number(1234567) == number && UiLocale.Number(1234.5, 1) == amount && letters.ContainsGlyphs(number + amount), $"region {name}: numbers are shown as the region writes them, with letters the font has");
            string there = Path.Combine(temporary, "region-" + name); Directory.CreateDirectory(there);
            Task.Run(() => Updater.Log(there, "on another thread")).Wait(); Updater.Log(there, "here");
            Check(File.ReadAllLines(Path.Combine(there, "build", "launcher_update.log")) is { Length: 2 } said && said.All(l => l.StartsWith(today, StringComparison.Ordinal)), $"region {name}: a log has the year of the common calendar");
            string ini = Path.Combine(there, "display.ini"); IniFile.Set(ini, "", "sharpness", $"{0.5}"); IniFile.Set(ini, "", "offset", $"{-3}");
            Check(File.ReadAllText(ini).Replace("\r", "") == "sharpness = 0.5\noffset = -3\n" && int.TryParse(IniFile.Value(ini, "", "offset"), out int back) && back == -3, $"region {name}: a setting is written as the game reads it");
            Check(GameExitReport.Describe(3, log, true, false)!.Body == "Illegal instruction." && Regex.IsMatch("INSTALLING", "installing", RegexOptions.IgnoreCase) && "a\r\nb.c".IndexOf(".") == 4 && "a\r\nb.c".IndexOf("\n") == 2, $"region {name}: words are the same words");
            // (a user name in a report is taken out in any case of its letters; the Windows launcher does not settle its region)
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
            Check(CrashReport.Clean("at c:\\games\\iris\\x", "C:\\Games\\IRIS") == "at <install>\\x", $"region {name}: a crash report never keeps the player's folder");
        }
        CultureInfo.CurrentCulture = own;
    }

    // (what a file name may hold on Linux; on Windows without the signs it refuses)
    static string Odd => OperatingSystem.IsWindows() ? "ü 日本語 😀 #1 100%41 & 'x' $HOME; [a]" : "ü 日本語 😀 #1 100%41 & 'x' $HOME; [a] \"q\" `w` back\\s ";

    static void Folders(string temporary)
    {
        string root = Path.Combine(temporary, Odd); Directory.CreateDirectory(Path.Combine(root, "runtime")); Directory.CreateDirectory(Path.Combine(root, "tools")); File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        var window = new MainWindow(["--project", root], temporary, enableBackgroundActions: false); window.Show();
        Check(window.Surface.Project?.Root == root && !window.Surface.HasPrompt, "folder: an install with an unusual name opens"); window.Close();
        string drive = Path.GetPathRoot(temporary)!, place = Path.Combine(temporary, "games' place");
        Check(ProjectBootstrap.IsWork(Path.Combine(drive, ".OpenSmash-download-1"), ProjectBootstrap.Destination(drive)), "folder: a download straight onto a drive is cleared away after it");
        Check(ProjectBootstrap.IsWork(Path.Combine(place, ".OpenSmash-download-1"), ProjectBootstrap.Destination(place)) && !ProjectBootstrap.IsWork(Path.Combine(place, "x", ".OpenSmash-download-1"), ProjectBootstrap.Destination(place)) && !ProjectBootstrap.IsWork(root, ProjectBootstrap.Destination(temporary)), "folder: and nothing but the download is");
        if (!OperatingSystem.IsLinux()) return;
        // (a stand-in for the desktop's own opener says what it was given)
        string bin = Path.Combine(temporary, "bin"), said = Path.Combine(temporary, "opened.txt"), path = Environment.GetEnvironmentVariable("PATH")!; Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, "xdg-open"), "#!/bin/sh\nto=\"${0%/bin/*}/opened\"; printf '%s|' \"$@\" > \"$to.new\"; mv \"$to.new\" \"$to.txt\"\n"); File.SetUnixFileMode(Path.Combine(bin, "xdg-open"), (UnixFileMode)0b111_101_101);
        try
        {
            Environment.SetEnvironmentVariable("PATH", bin + ":" + path); Commands.OpenPath(root);
            for (int i = 0; i < 100 && !File.Exists(said); i++) Thread.Sleep(50);
            Check(File.ReadAllText(said) == root + "|", "folder: it is opened under its own name");
        }
        finally { Environment.SetEnvironmentVariable("PATH", path); }
        File.WriteAllText(Path.Combine(root, "tools", "play.sh"), "pwd; printf '%s\\n' \"$0\" \"$1\"\n"); string log = Path.Combine(root, "play.log");
        int exit = Task.Run(() => GameLaunch.Monitor(new Command("/bin/bash", [Path.Combine(root, "tools", "play.sh"), root], root), log, () => { })).Result;
        Check(exit == 0 && File.ReadAllText(log) is var wrote && wrote.EndsWith($"{root}\n{Path.Combine(root, "tools", "play.sh")}\n{root}\n", StringComparison.Ordinal), "folder: the game starts in it, with its log there");
    }

    static void Clock(string temporary)
    {
        DateTime pc = DateTime.UtcNow; SteadyClock.Pc = () => pc;
        DateTime asked = SteadyClock.UtcNow; pc -= TimeSpan.FromHours(5); SteadyClock.UtcNow.ToString(); pc += TimeSpan.FromMinutes(6);
        Check(CommunityPoll.Due(asked, SteadyClock.UtcNow, TimeSpan.FromMinutes(5)) && !CommunityPoll.Due(asked, SteadyClock.UtcNow, TimeSpan.FromMinutes(7)), "clock: set back by five hours, what is asked for every five minutes still is");
        pc += TimeSpan.FromHours(8); Check(CommunityPoll.Due(asked, SteadyClock.UtcNow, TimeSpan.FromHours(8)), "clock: and hours asleep are hours gone by");

        string root = Path.Combine(temporary, "clock"); Directory.CreateDirectory(Path.Combine(root, "runtime")); Directory.CreateDirectory(Path.Combine(root, "tools")); File.WriteAllText(Path.Combine(root, "tools", "os_mods.py"), "");
        var window = new MainWindow(["--project", root], root, enableBackgroundActions: false); window.Show(); var s = window.Surface; s.FrozenTime = 5;
        DateTime Of(string field) => (DateTime)typeof(ClassicSurface).GetField(field, Any)!.GetValue(s)!;
        s.BeginInstall(); s.ReceiveInstallLine("[1/2] Check the tools");
        pc += TimeSpan.FromMinutes(10); s.InvalidateVisual(); using (window.CaptureRenderedFrame()) { }
        pc -= TimeSpan.FromHours(1); s.InvalidateVisual(); using (window.CaptureRenderedFrame()) { }
        pc += TimeSpan.FromMinutes(5); s.ReceiveInstallLine("[2/2] Build the game"); s.EndInstall(1);
        Check(Of("_jobEnd") - Of("_jobStart") == TimeSpan.FromMinutes(15), "clock: set back during a build, it still took the time it took");
        window.Close();

        const long now = 1_800_000_000, hour = 3600; string Pass(long issued, long life = 4 * hour) => $"id|name|{issued + life}|{issued}.mac";
        Check(OnlinePass.HalfLeft(Pass(now), now, true) == 2 * hour && OnlinePass.HalfLeft(Pass(now - 2 * hour), now, true) == hour && OnlinePass.HalfLeft(Pass(now), now, false) == 2 * hour, "clock: a right one renews the online pass at half of what is left");
        Check(OnlinePass.HalfLeft(Pass(now - 24 * hour), now, true) == 2 * hour, "clock: a day ahead, a pass that just came is not asked for again every minute");
        Check(OnlinePass.HalfLeft(Pass(now + 24 * hour), now, true) == 2 * hour, "clock: a day behind, it is renewed before it is over");
        Check(OnlinePass.HalfLeft(Pass(now - 24 * hour), now, false) == 0 && OnlinePass.HalfLeft("none", now, true) == 0 && OnlinePass.HalfLeft(null, now, true) == 0, "clock: an old pass is over, whoever's clock is right");

        string kept = Path.Combine(temporary, "page"); Directory.CreateDirectory(kept); string request = Path.Combine(kept, NewsExport.PageRequestFile);
        File.WriteAllText(request, "ranked"); File.SetLastWriteTimeUtc(request, DateTime.UtcNow.AddHours(5));
        Check(NewsExport.TakePageRequest(kept, DateTime.UtcNow) == null && !File.Exists(request), "clock: a page asked for by the game under another clock is not opened later");
    }
}
