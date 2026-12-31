// Native web-engine smoke test. No project/game is opened and no mod is installed.
// A restrictive CSP keeps the original page offline during this test.
// Once in every language: the page of the longest ones is more than Windows' web view takes at once (Visuals/Marketplace.cs).
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using OpenSmash.Visuals;
using System.Reflection;
using System.Text.Json;

static class Program
{
    [STAThread]
    static int Main(string[] args) => AppBuilder.Configure<BrowserTestApp>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
}

public sealed class BrowserTestApp : Application
{
    bool _done;
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
        {
            const string Offline = "<head><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:; font-src data:\">";
            var languages = new Queue<string>(["en", "de", "es", "fr", "ja", "ko", "zh-CN"]);
            var window = new Window { Title = "OpenSmash browser verification", Width = 900, Height = 600, ShowActivated = false };
            lifetime.MainWindow = window;
            void Finish(int exit, string message)
            {
                if (_done) return;
                _done = true; Console.WriteLine(message); lifetime.Shutdown(exit);
            }
            void Next()
            {
                if (!languages.TryDequeue(out string? language)) { Finish(0, "PASS native browser, every language."); return; }
                OpenSmash.Launcher.UiLocale.Select(language);
                var view = new NativeWebView { Background = Avalonia.Media.Brushes.Black };
                var (page, later) = ((string, string))typeof(ClassicSurface).GetMethod("MarketplacePage", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, ["", OperatingSystem.IsWindows() && !Environment.GetCommandLineArgs().Contains("--whole")])!;
                view.WebMessageReceived += async (_, e) =>
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(e.Body ?? "{}");
                        if (doc.RootElement.GetProperty("type").GetString() != "ready" || _done || window.Content != view) return;
                        await view.InvokeScript("window.__osm.setInstalled(['123']); window.__osm.setInventory({plugins:['libparam_config'], mods:['fixture'], loaders:{skyline:true,arcropolis:false}});");
                        string? actual = await view.InvokeScript("JSON.stringify({transport:bridge.available,installed:state.installed.has('123')})");
                        using var value = JsonDocument.Parse(actual ?? "null");
                        var root = value.RootElement;
                        if (root.ValueKind == JsonValueKind.String)
                        {
                            using var nested = JsonDocument.Parse(root.GetString()!); root = nested.RootElement.Clone();
                        }
                        if (!root.GetProperty("transport").GetBoolean() || !root.GetProperty("installed").GetBoolean()) throw new Exception("Bridge state did not round trip.");
                        string fonts = "";   // (--whole: the page as 0.6.6 sent it)
                        for (int i = 0; i < 40 && !fonts.Contains("true"); i++) { fonts = await view.InvokeScript("String([...document.styleSheets].some(s=>[...s.cssRules].some(r=>r.type===5)))") ?? ""; if (!fonts.Contains("true")) await Task.Delay(50); }
                        if (!fonts.Contains("true")) throw new Exception("The page has no fonts.");
                        Console.WriteLine($"PASS native browser, {language}: loads the page ({page.Length:N0} letters{(later == "" ? "" : ", its fonts after it")}), receives ready, and round-trips installed state.");
                        Next();
                    }
                    catch (Exception error) { Finish(1, $"FAIL native browser, {language}: " + error); }
                };
                view.NavigationCompleted += (_, e) => { if (!e.IsSuccess) Finish(1, $"FAIL native browser navigation, {language}."); else if (later != "") _ = view.InvokeScript(later); };
                window.Content = view;
                view.NavigateToString(page.Replace("<head>", Offline));
            }
            Dispatcher.UIThread.UnhandledException += (_, e) => { e.Handled = true; Finish(1, "FAIL native browser: " + e.Exception); };
            window.Opened += async (_, _) =>
            {
                Next();
                await Task.Delay(TimeSpan.FromSeconds(90));
                if (!_done) Finish(1, "FAIL native browser did not send ready for every language within 90 seconds.");
            };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
