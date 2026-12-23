using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using OpenSmash.Core;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>
/// Mods > Browse mods: GameBanana in the system's web view (Views/BrowseModsView.axaml.cs makes it), Launcher2's own page
/// (Assets/BrowseMods.html: the other launchers' MarketplaceHtml.html in this launcher's look, with the same messages).
/// The page asks through messages and this answers them as OpenSmash.Avalonia/MarketplaceBridge.cs does:
///   ready             it is loaded: it is told what is installed (window.__osm.setInstalled, setInventory);
///   install / remove  a GameBanana mod (os_mods.py install &lt;id&gt; [file], remove-id &lt;id&gt;), its progress told back
///                     (window.__osm.status);
///   install_component / install_plugin   a plugin a mod needs, from OpenSmash's pinned list (std_plugins.py fetch);
///   open_external     a link, in the browser (http and https only);
///   escape            back to Installed.
/// Ids and file ids must be numbers, links https to github.com: the page is GameBanana's content, so nothing it sends
/// is run as it is.
/// </summary>
internal sealed partial class BrowseModsViewModel : PanelViewModel
{
    readonly ModsViewModel page;

    public BrowseModsViewModel(ModsViewModel page)
    {
        this.page = page;
        // (a theme chosen while the page is open: its colors go to it at once)
        ThemeService.Applied += () => { if (IsReady) _ = RunScript(ThemeScript()); };
    }

    public override string Title => UiText.T("Browse mods");
    public string PoweredBy => UiText.T("Powered by GameBanana");

    /// <summary>Runs a script in the page (set by the view once its web view is made).</summary>
    public Func<string, Task>? Script { get; set; }

    /// <summary>Why the web view could not show the page ("" while it can).</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasError))] private string _error = "";
    public bool HasError => Error.Length > 0;
    [ObservableProperty] private bool _isReady;
    /// <summary>The page is being shown (the view makes the web view the first time).</summary>
    [ObservableProperty] private bool _isShown;

    public override void OnShown() => IsShown = true;
    public override void OnHidden() => IsShown = false;

    public override bool Escape()
    {
        page.CloseBrowseCommand.Execute(null);
        return true;
    }

    // ---------------------------------------------------------------- the page

    /// <summary>The page, ready for the web view: the launcher's fonts and colors in it. (Its messages come through
    /// Avalonia's invokeCSharpAction.)</summary>
    public string Html()
    {
        using var stream = typeof(BrowseModsViewModel).Assembly.GetManifestResourceStream("BrowseMods.html")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd()
            .Replace("/*@osm-fonts*/", Fonts.Value)
            .Replace("</head>", "<script>document.addEventListener('DOMContentLoaded',()=>{" + ThemeScript() + "});</script></head>");
    }

    // The page is loaded from a string, so it cannot reach avares:// assets: the launcher's fonts go in as data URIs.
    static readonly Lazy<string> Fonts = new(() =>
    {
        var css = new System.Text.StringBuilder();
        foreach (var (family, file, weight) in new[] { ("Anton", "Anton-Regular.ttf", 400), ("Inter", "Inter-Regular.ttf", 400), ("Inter", "Inter-Bold.ttf", 700) })
        {
            try
            {
                using var source = Avalonia.Platform.AssetLoader.Open(new Uri("avares://OpenSmash.Launcher2/Assets/Fonts/" + file));
                using var bytes = new MemoryStream();
                source.CopyTo(bytes);
                css.Append("@font-face{font-family:\"").Append(family).Append("\";font-weight:").Append(weight)
                   .Append(";src:url(data:font/ttf;base64,").Append(Convert.ToBase64String(bytes.ToArray())).Append(") format(\"truetype\");}");
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or FileNotFoundException) { AppLog.Write("browse: font: " + e.Message); }
        }
        return css.ToString();
    });

    /// <summary>The launcher's theme colors (Services/ThemeService.cs, the chosen theme) as the page's CSS variables
    /// (window.__osm.setTheme), and whether the theme is a light one.</summary>
    public static string ThemeScript()
    {
        string Css(string key, string fallback)
        {
            if (Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var value))
            {
                var color = value switch { ISolidColorBrush b => b.Color, Color c => c, _ => (Color?)null };
                if (color is { } k)
                    return k.A == 255 ? $"#{k.R:x2}{k.G:x2}{k.B:x2}"
                                      : FormattableString.Invariant($"rgba({k.R},{k.G},{k.B},{k.A / 255.0:0.###})");
            }
            return fallback;
        }
        var colors = new Dictionary<string, string>
        {
            ["--bg"] = Css("BackgroundBrush", "#0b0b0f"), ["--surface"] = Css("SurfaceBrush", "#15151b"),
            ["--raised"] = Css("SurfaceRaisedBrush", "#1d1d25"), ["--hover"] = Css("SurfaceHoverBrush", "#25252e"),
            ["--text"] = Css("TextBrush", "#f4f4f6"), ["--muted"] = Css("TextMutedBrush", "#a0a0ab"), ["--dim"] = Css("TextDimBrush", "#70707a"),
            ["--line"] = Css("LineBrush", "rgba(255,255,255,.11)"), ["--line-strong"] = Css("LineStrongBrush", "rgba(255,255,255,.24)"),
            ["--accent"] = Css("AccentBrush", "#ff3b30"), ["--accent-hover"] = Css("AccentHoverBrush", "#ff5a50"),
            ["--accent-soft"] = Css("AccentSoftBrush", "rgba(255,59,48,.18)"), ["--accent-fg"] = Css("AccentForegroundBrush", "#ffffff"),
            ["--good"] = Css("GoodBrush", "#4ade80"), ["--warn"] = Css("WarnBrush", "#fbbf24"), ["--bad"] = Css("BadBrush", "#f87171"),
        };
        bool light = Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Light;
        return "window.__osm && window.__osm.setTheme(" + JsonSerializer.Serialize(colors) + "," + (light ? "true" : "false") + ");";
    }

    // ---------------------------------------------------------------- its messages

    public async Task MessageAsync(string message)
    {
        try
        {
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;
            string Get(string key) => root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            string type = Get("type"), id = Get("modId"), name = Get("name");
            switch (type)
            {
                case "ready":
                    IsReady = true;
                    await RunScript(ThemeScript());
                    await PushStateAsync();
                    return;
                case "escape": page.CloseBrowseCommand.Execute(null); return;
                case "detail": return;
                case "open_external": OpenLink(Get("url")); return;
            }
            if (type is not ("install" or "remove" or "install_component" or "install_plugin")) return;

            string[] args;
            string script = "os_mods.py";
            if (type is "install" or "remove")
            {
                if (!Regex.IsMatch(id, @"^\d{1,12}$")) return;
                string file = Get("fileId");
                if (file.Length > 0 && !Regex.IsMatch(file, @"^\d{1,12}$")) return;
                args = type == "remove" ? ["remove-id", id] : file.Length > 0 ? ["install", id, file] : ["install", id];
            }
            else
            {
                string component = Get("component");
                id = type == "install_component" ? "component:" + component : "plugin:" + name;
                string plugin = component == "arcropolis" ? "libarcropolis.nro" : "";
                if (component == "skyline")
                {
                    await StatusAsync(id, "done", UiText.T("Skyline is part of the game itself here."), 100);
                    await PushStateAsync();
                    return;
                }
                if (type == "install_plugin")
                {
                    if (!Uri.TryCreate(Get("url"), UriKind.Absolute, out var uri) || uri.Scheme != "https"
                        || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) return;
                    string repo = string.Join('/', uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Take(2)).ToLowerInvariant();
                    plugin = repo switch
                    {
                        "hdr-development/smashline" => "libsmashline_plugin.nro",
                        "ultimate-research/nro-hook-plugin" => "libnro_hook.nro",
                        "raytwo/arcropolis" => "libarcropolis.nro",
                        "csharpm7/lib_paramconfig" => "native",
                        _ => "",
                    };
                    if (plugin == "native") { await StatusAsync(id, "done", UiText.T("ParamConfig is part of the game itself here."), 100); return; }
                }
                if (plugin.Length == 0) { await StatusAsync(id, "error", UiText.T("This plugin is not in OpenSmash's list of plugins."), 0); return; }
                script = "std_plugins.py";
                args = ["fetch", "--tree", page.Service!.Root, plugin];
            }
            await RunAsync(type, id, name, args, script);
        }
        catch (JsonException) { /* a message that is not JSON is dropped: the page must not close the launcher */ }
    }

    async Task RunAsync(string type, string id, string name, string[] args, string script)
    {
        if (page.Service is not { } service) return;
        if (service.WhyNot() is { Length: > 0 } why) { await StatusAsync(id, "error", UiText.T(why), 0); return; }
        bool remove = type == "remove";
        var job = Jobs.Instance.Start(string.Format(UiText.T(remove ? "Removing {0}" : "Installing {0}"), name));
        try
        {
            await StatusAsync(id, "downloading", string.Format(UiText.T(remove ? "Removing {0}" : "Installing {0}"), name), 0);
            var result = await service.RunAsync(args, line =>
            {
                var percent = Regex.Match(line, @"^percent (\d+)$");
                int progress = percent.Success ? Math.Clamp(int.Parse(percent.Groups[1].Value), 0, 100) : 92;
                job.Report(percent.Success ? string.Format(UiText.T("Installing {0}"), name) : line, percent.Success ? progress : null);
                Dispatcher.UIThread.Post(() => _ = StatusAsync(id, progress < 85 ? "downloading" : "installing",
                    percent.Success ? string.Format(UiText.T("Installing {0}"), name) : line, progress));
            }, script);
            if (type == "install")
                page.Remember(ModsService.Names(result, "names"));
            job.Finish();
            await page.RefreshAsync();
            await PushStateAsync();
            await StatusAsync(id, "done", string.Format(UiText.T(remove ? "{0} removed." : "{0} installed."), name), 100);
        }
        catch (InvalidOperationException e)
        {
            job.Fail(e.Message);
            await StatusAsync(id, "error", e.Message, 0);
        }
    }

    static void OpenLink(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") Tools.Open(uri.AbsoluteUri);
    }

    /// <summary>What is installed, told to the page: GameBanana ids (its Install buttons say Installed), the plugins and
    /// mod folders (a mod's requirements say what is missing).</summary>
    public async Task PushStateAsync()
    {
        if (page.Service is not { } service || !IsReady) return;
        var ids = page.Status?.Mods.Select(m => m.Gamebanana).Where(g => g.Length > 0).Distinct().ToArray() ?? [];
        string[] files = [];
        try
        {
            if (Directory.Exists(service.PluginsFolder))
                files = Directory.GetFiles(service.PluginsFolder, "*.nro").Select(Path.GetFileNameWithoutExtension).OfType<string>().ToArray();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        var plugins = files.Append("libparam_config").Distinct().ToArray();
        bool built = service.Project is { } p && File.Exists(p.GameExecutable);
        var inventory = new
        {
            moddingReady = plugins.Contains("libarcropolis"), plugins,
            mods = page.Status?.Mods.Select(m => m.Name).ToArray() ?? [],
            loaders = new { skyline = built, arcropolis = plugins.Contains("libarcropolis") },
        };
        await RunScript($"window.__osm && (window.__osm.setInstalled({JsonSerializer.Serialize(ids)}), window.__osm.setInventory({JsonSerializer.Serialize(inventory)}));");
    }

    Task StatusAsync(string modId, string state, string message, double percent) =>
        RunScript($"window.__osm && window.__osm.status({JsonSerializer.Serialize(new { modId, state, message, percent })});");

    async Task RunScript(string script)
    {
        if (Script == null) return;
        if (!Dispatcher.UIThread.CheckAccess()) { await Dispatcher.UIThread.InvokeAsync(() => RunScript(script)); return; }
        try { await Script(script); }
        catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException) { AppLog.Write("browse: script: " + e.Message); }
    }
}
