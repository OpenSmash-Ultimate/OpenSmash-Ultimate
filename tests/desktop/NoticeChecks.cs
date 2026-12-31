using Avalonia.Headless;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Launcher;

// What a pre-release says once about the data it sends: in every language, and with Windows' event log named on Windows only.
// (a folder: its pictures)
static class NoticeChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); Console.WriteLine("PASS " + message); }
    public static void Run(string root, string? pictures)
    {
        string language = UiLocale.Preference; string? on = Environment.GetEnvironmentVariable(BetaReport.Variable); var (version, folder) = (BetaReport.TestVersion, BetaReport.TestFolder);
        var window = new MainWindow([], root, enableBackgroundActions: false) { Width = 960, Height = 540 }; window.Show(); var s = window.Surface; s.FrozenTime = 10;
        try
        {
            SemVer.TryParse("0.6.4-rc.1", out BetaReport.TestVersion); BetaReport.TestFolder = Path.Combine(root, "tester"); Environment.SetEnvironmentVariable(BetaReport.Variable, "1");
            foreach (string l in new[] { "en", "de", "es", "fr", "ja", "ko", "zh-CN" })
                foreach (bool windows in new[] { true, false })
                {
                    UiLocale.Select(l); string text = BetaReport.Notice(MainWindow.LaterOff, UiLocale.Text, windows);
                    Check(text.Contains("Windows") == windows && text.Contains(BetaReport.TesterCode()) && (l == "en") == text.Contains("test version") && text.Contains("telemetry.txt") && !text.Contains("{0}"), $"test version's message: {l}, {(windows ? "Windows" : "macOS and Linux")}");
                    if (pictures == null) continue;
                    s.Choose(UiLocale.Text("Test version"), text, "OK", UiLocale.Text("Turn off"), () => { }, () => { }); s.FrozenTime += 5; s.InvalidateVisual(); Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    Directory.CreateDirectory(pictures); using (var frame = window.CaptureRenderedFrame()) frame!.Save(Path.Combine(pictures, $"{l}-{(windows ? "win" : "posix")}.png"));
                }
        }
        finally { UiLocale.Select(language); (BetaReport.TestVersion, BetaReport.TestFolder) = (version, folder); Environment.SetEnvironmentVariable(BetaReport.Variable, on); window.Close(); }
    }
}
