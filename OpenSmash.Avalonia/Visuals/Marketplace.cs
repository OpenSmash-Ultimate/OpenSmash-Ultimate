using System.Drawing;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash.Launcher;

namespace OpenSmash.Visuals;

public sealed partial class ClassicSurface
{
    NativeWebView? _marketplace;
    bool _marketplaceReady;
    public bool MarketplaceIsReady => _marketplaceReady;
    public void MarketplaceLoaded(){_marketplaceReady=true;_marketplaceAct=_marketplaceBack=_marketplaceSigns="";_ = MarketplaceScript(ColorScript());MarketplaceSigns();}
    string _marketplaceError = "", _marketplaceHelp = "";
    /// <summary>the page's own line for the help bar: what is picked in it</summary>
    public void MarketplaceHelp(string text) { _marketplaceHelp = text; InvalidateVisual(); }
    // What a controller's buttons do in it at the moment, as the page says: the upper one ("Install" or "Remove", with the mod that
    // is picked or open) and back, while that clears the search first.
    string _marketplaceAct = "", _marketplaceBack = "";
    public void MarketplacePad(string act, string back)
    {
        (act, back) = (act is "Install" or "Remove" ? act : "", back == "Clear" ? back : "");
        if (_marketplaceAct == act && _marketplaceBack == back) return;
        _marketplaceAct = act; _marketplaceBack = back; InvalidateVisual();
    }
    internal bool MarketplaceOpen => _view == "mods_browser" && _marketplaceReady && _marketplaceError.Length == 0 && !HasPrompt;
    void MarketplacePress(string what) => _ = MarketplaceScript($"window.__osm&&window.__osm.{what}()");
    // The page shows the signs of the controller in use beside its search, its kinds and its order.
    string _marketplaceSigns = "";
    void MarketplaceSigns()
    {
        if (!MarketplaceOpen || _used != UsedLast.Pad || _usedPad is not { } pad) return;
        bool cube = IsGameCube(pad);   // (its two triggers change the page at the top)
        string signs = JsonSerializer.Serialize(new { find = SignSvg(Key.F3), prev = cube ? "" : SignSvg(Key.Home), next = cube ? "" : SignSvg(Key.End), sort = SignSvg(Key.F10) });   // (PadSigns.cs)
        if (signs == _marketplaceSigns) return;
        _marketplaceSigns = signs; _ = MarketplaceScript($"window.__osm&&window.__osm.signs({signs})");
    }
    // The right stick goes to the page as it is held, a few times a second while it does not move: a page that hears nothing stops.
    double _marketplaceStick, _marketplaceStickAt;
    bool MarketplaceStick(PadDevice? pad, int push)
    {
        double to = pad == null || Math.Abs(push) < 7000 ? 0 : Math.Round(Math.Clamp((Math.Abs(push) - 5000) / 26000.0, 0, 1) * Math.Sign(push), 2);
        if (to == 0 ? _marketplaceStick == 0 : Math.Abs(to - _marketplaceStick) < .05 && Now - _marketplaceStickAt < .25) return to != 0;
        if (to != 0) { (_used, _usedPad) = (UsedLast.Pad, pad); MarketplaceSigns(); }
        (_marketplaceStick, _marketplaceStickAt) = (to, Now);
        _ = MarketplaceScript($"window.__osm&&window.__osm.stick({to.ToString(System.Globalization.CultureInfo.InvariantCulture)})");
        return to != 0;
    }
    // The page says what was done on it, and the sounds are the ones of every other page.
    public void MarketplaceSound(string name)
    {
        if (_view != "mods_browser") return;
        Fired("web");   // (so that its new help line does not count as another move: MenuSounds.cs)
        Sound(name switch { "choose" => MenuSound.Choose, "back" => MenuSound.Back, "bump" => MenuSound.Bump, "edge" => MenuSound.Edge, "page" => MenuSound.Page, _ => MenuSound.Move });
    }
    /// <summary>the page's search was confirmed from outside it: a pad gets the keyboard on the screen, the keys go into the page's own box</summary>
    public void MarketplaceType(string text)
    {
        if (_view != "mods_browser" || HasPrompt) return;
        if (_used != UsedLast.Pad) { _marketplace?.Focus(); _ = MarketplaceScript("window.__osm&&window.__osm.type()"); return; }
        OpenBoard("Search", text, 60, false, typed => _ = MarketplaceScript($"window.__osm&&window.__osm.type({JsonSerializer.Serialize(typed.Trim())})"), fresh: true);
        _board!.Offer = FightersFor;
    }
    // The fighters that what is typed could be the beginning of, for the keyboard on the screen: two letters are mostly enough.
    // (GameBanana's names are English, as these are. A later word counts too: "fal" is Captain Falcon.)
    internal static string[] FightersFor(string typed) => typed.Trim() is not { Length: > 0 } t ? [] : OpenSmash.Core.Mastery.FighterKeys.Select(OpenSmash.Core.Mastery.FighterName)
        .Select(n => (Name: n, At: n.StartsWith(t, StringComparison.OrdinalIgnoreCase) ? 0 : n.Contains(" " + t, StringComparison.OrdinalIgnoreCase) ? 1 : 2))
        .Where(f => f.At < 2 && !f.Name.Equals(t, StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.At).Select(f => f.Name).Distinct().Take(4).ToArray();
    public void MarketplaceLeave() { BackSound(); GoBack(); }
    // The keys while the web view has not got the focus, and a controller's: the page moves its own pick.
    bool MarketplaceKey(Key key)
    {
        string name = key switch { Key.Up => "ArrowUp", Key.Down => "ArrowDown", Key.Left => "ArrowLeft", Key.Right => "ArrowRight", Key.Enter => "Enter", Key.Escape => "Escape", _ => "" };
        if (name == "" || !_marketplaceReady || _marketplaceError.Length > 0) return false;
        _ = MarketplaceScript($"window.__osm&&window.__osm.key('{name}',{(_padKey ? "true" : "false")})");
        return true;
    }
    public event Action<string>? MarketplaceMessage;
    public string[] InstalledModIds => _mods.Where(m => !string.IsNullOrEmpty(m.GamebananaId)).Select(m => m.GamebananaId).Distinct().ToArray();
    /// <summary>which of GameBanana's files of each mod are here: the page finds out from them what has a newer one</summary>
    public Dictionary<string, string[]> InstalledModFiles => _mods.Where(m => !string.IsNullOrEmpty(m.GamebananaId) && m.FileId != "").GroupBy(m => m.GamebananaId).ToDictionary(g => g.Key, g => g.Select(m => m.FileId).Distinct().ToArray());
    /// <summary>the folders that came with one file of a mod</summary>
    public string[] ModFoldersOf(string id, string file) => _mods.Where(m => m.GamebananaId == id && m.FileId == file && file != "").Select(m => m.Name).ToArray();
    public string[] InstalledModFolders => _mods.Select(m => m.Name).ToArray();

    // The shipped HTML/CSS is the original page. Only its transport changes on WebKit.
    public static string MarketplaceHtml() => MarketplaceHtml(MarketplaceFonts.Value);
    static string MarketplaceHtml(string fonts)
    {
        using var stream = typeof(ClassicSurface).Assembly.GetManifestResourceStream("MarketplaceHtml.html")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("const wv = window.chrome && window.chrome.webview;",
            "const wv = { postMessage: value => invokeCSharpAction(JSON.stringify(value)) };")
            .Replace("/*@osm-fonts*/", fonts)
            .Replace("<head>", "<head><script>" + Launcher.UiLocale.WebScript + LocaleScript.Value + "</script>");
    }
    // (0.6.7) WebView2 takes a page of at most 1.5 million letters and refuses a longer one (E_INVALIDARG). The fonts and the Japanese
    // texts are more than that together: Browse mods did not open in Japanese on Windows. Such a page goes without its fonts, which
    // follow as a script once it stands. (measured, tests/desktop-native: 1,342,807 taken, 1,573,886 refused)
    internal const int PageLetters = 1_400_000;
    internal static (string Page, string Later) MarketplacePage(string colors, bool windows)
    {
        string With(string fonts) => MarketplaceHtml(fonts).Replace("</head>", "<script>document.addEventListener('DOMContentLoaded',()=>{" + colors + "});</script></head>");
        string page = With(MarketplaceFonts.Value);
        return !windows || page.Length <= PageLetters ? (page, "")
            : (With(""), "document.head.appendChild(Object.assign(document.createElement('style'),{textContent:" + System.Text.Json.JsonSerializer.Serialize(MarketplaceFonts.Value) + "}));0");
    }
    static readonly Lazy<string> LocaleScript = new(() =>
    {
        using var stream = typeof(ClassicSurface).Assembly.GetManifestResourceStream("UiLocale.Web.js")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    // The page is loaded from a string, so it cannot reach avares:// assets: the launcher's own fonts go in as data URIs.
    // Cascadia Mono stays out to keep the page under WebView2's 2 MB NavigateToString limit; the CSS falls back to Consolas.
    static readonly Lazy<string> MarketplaceFonts = new(() =>
    {
        var css = new System.Text.StringBuilder();
        foreach (var (family, file, weight) in new[] { ("Anton", "Anton-Regular.ttf", 400), ("M PLUS 1p", "MPLUS1p-Medium.ttf", 400), ("M PLUS 1p", "MPLUS1p-ExtraBold.ttf", 700), ("M PLUS 1p", "MPLUS1p-Black.ttf", 900) })
        {
            try
            {
                using var source = Avalonia.Platform.AssetLoader.Open(new Uri("avares://OpenSmash.Avalonia/Assets/" + file));
                using var bytes = new MemoryStream();
                source.CopyTo(bytes);
                css.Append("@font-face{font-family:\"").Append(family).Append("\";font-weight:").Append(weight)
                   .Append(";src:url(data:font/ttf;base64,").Append(Convert.ToBase64String(bytes.ToArray())).Append(") format(\"truetype\");}");
            }
            catch (Exception error) { System.Diagnostics.Trace.WriteLine(error); }   // the CSS's system fallbacks take over
        }
        return css.ToString();
    });

    internal static bool WebViewUsed { get; private set; }   // (Program.cs)
    // Browse mods is one press away from the Mods menu, and the system's web view takes a second or more to start and to load
    // the page: so it starts as soon as that menu stands, unseen, and Browse mods is there at the press. It goes again after a
    // minute like one that was left (RestMarketplace). Not on a weak PC (WeakPc.cs), which has no memory to spare for it.
    public bool MarketplaceEarly { get; set; }   // (the launcher itself: not the checks, which have no web view)
    bool _marketplaceAhead;
    DispatcherTimer? _marketplaceSoon;
    void MarketplaceAhead()
    {
        _marketplaceSoon?.Stop();
        if (!MarketplaceEarly || Plain || _marketplace != null || _marketplaceError.Length > 0) return;
        _marketplaceSoon ??= new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(.45) };   // (after the menu has come in)
        _marketplaceSoon.Tick -= Soon; _marketplaceSoon.Tick += Soon; _marketplaceSoon.Start();
        void Soon(object? sender, EventArgs e)
        {
            _marketplaceSoon!.Stop();
            if (_view == ModsHome && !IsInstaller && !GameRunning && !StartingGame && _marketplace == null) EnsureMarketplace(ahead: true);
        }
    }

    public void EnsureMarketplace(bool ahead = false)
    {
        if (_marketplace != null && !ahead && _marketplaceAhead)
        {   // (started ahead: from now on it is waited for, and a controller's signs go to the page that is there)
            _marketplaceAhead = false; UpdateMarketplace(); InvalidateMeasure();
            if (_marketplaceReady) MarketplaceSigns(); else _ = CheckMarketplaceStartup(_marketplace);
            return;
        }
        if (_marketplace != null || _marketplaceError.Length > 0) return;
        if (_marketplaceLeft is { } left)
        {   // (left a moment ago and still starting: the same one goes on)
            _marketplaceLeft = null; _marketplace = left; UpdateMarketplace(); InvalidateMeasure();
            _ = CheckMarketplaceStartup(left);
            return;
        }
        WatchMarketplaceStart();
        try
        {
            Avalonia.Platform.WebViewAdapterType[] candidates = OperatingSystem.IsWindows()
                ? [Avalonia.Platform.WebViewAdapterType.WebView2]
                : OperatingSystem.IsMacOS() ? [Avalonia.Platform.WebViewAdapterType.WkWebView]
                : [Avalonia.Platform.WebViewAdapterType.WpeWebKit, Avalonia.Platform.WebViewAdapterType.WebKitGtk];
            var available = candidates.Select(Avalonia.Platform.WebViewAdapterInfo.GetAdapterInfo).ToArray();
            if (!available.Any(info => info.IsInstalled))
                throw new InvalidOperationException(string.Join(" ", available.Select(info => info.UnavailableReason)));
            var view = new BrowseView
            {
                Background = Avalonia.Media.Brushes.Transparent,
                AdapterPreference = available.Where(info => info.IsInstalled).Select(info => info.Type).ToArray()
            };
            view.NavigationStarted += (_, e) =>
            {
                if (e.Request is not { } uri || uri.Scheme is "about" or "data") return;
                e.Cancel = true;
                MarketplaceMessage?.Invoke(System.Text.Json.JsonSerializer.Serialize(new { type = "open_external", url = uri.AbsoluteUri }));
            };
            view.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                MarketplaceMessage?.Invoke(System.Text.Json.JsonSerializer.Serialize(new { type = "open_external", url = e.Request?.AbsoluteUri }));
            };
            view.WebMessageReceived += (_, e) => { if(_marketplace == view && e.Body is {} body) MarketplaceMessage?.Invoke(body); };
            // (after the web view's own steps for it)
            view.AdapterCreated += (_, _) => Dispatcher.UIThread.Post(() => { if (_marketplaceLeft == view) DropMarketplace(view); });
            var (page, later) = MarketplacePage(ColorScript(), OperatingSystem.IsWindows());
            view.NavigationCompleted += async (_, e) =>
            {
                if (e.IsSuccess && later != "") { string fonts = later; later = ""; try { await view.InvokeScript(fonts); } catch (Exception error) { System.Diagnostics.Trace.WriteLine(error); } return; }
                if (!e.IsSuccess && _marketplace == view) MarketplaceFailed("The system web view could not load the mod browser.");
            };
            // (macOS calls a page without an address http://localhost:12345/, and NavigationStarted turned the launcher's own page away as a link)
            view.NavigateToString(page, OperatingSystem.IsMacOS() ? new Uri("about:blank") : null);
            _marketplace = view; WebViewUsed = true; _marketplaceAhead = ahead;
            LogicalChildren.Add(view);
            VisualChildren.Add(view);
            InvalidateMeasure();
            if (ahead) UpdateMarketplace();   // (unseen, and gone after a minute if Browse mods is not opened)
            else _ = CheckMarketplaceStartup(view);
        }
        catch (Exception error) { MarketplaceFailed(error.Message); }
    }

    // The web view of Windows builds itself for a second or so inside a window that the page gives it, and throws when that window is
    // gone before it is done. So one that is closed while it starts stays, hidden, until it stands, and only then goes.
    NativeWebView? _marketplaceLeft;
    // The web view's own processes end with it. The page is loaded again the next time Browse mods is opened.
    void CloseMarketplace()
    {
        _marketplaceRest?.Stop();
        if (_marketplace is not { } view) return;
        _marketplace = null; _marketplaceReady = false; _marketplaceHelp = ""; _marketplaceAhead = false;
        if (view.TryGetPlatformHandle() != null) { DropMarketplace(view); return; }
        view.IsVisible = false; _marketplaceLeft = view;
        _ = DropLater();
        async Task DropLater() { await Task.Delay(MarketplacePatience); if (_marketplaceLeft == view) DropMarketplace(view); }   // (it never started)
    }
    void DropMarketplace(NativeWebView view)
    {
        if (_marketplaceLeft == view) _marketplaceLeft = null;
        VisualChildren.Remove(view); LogicalChildren.Remove(view); (view as IDisposable)?.Dispose();
    }

    /// <summary>an error of the system's web view while it starts, which it throws at the window's thread and not at who opened it.
    /// The launcher closing in that moment brings it as well: its window goes, and nothing can wait for the web view.</summary>
    internal static bool IsWebViewStart(Exception error) => error is System.Runtime.InteropServices.COMException or ArgumentException && error.StackTrace?.Contains("Avalonia.Controls.NativeWebView") == true;
    bool _marketplaceWatched;
    void WatchMarketplaceStart()
    {
        if (_marketplaceWatched) return;
        _marketplaceWatched = true;
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            if (!IsWebViewStart(e.Exception)) return;
            e.Handled = true; System.Diagnostics.Trace.WriteLine(e.Exception);
            if (_marketplace is { } view && view.TryGetPlatformHandle() == null) MarketplaceFailed("The system web view did not start.");
        };
    }

    static readonly TimeSpan MarketplacePatience = TimeSpan.FromSeconds(15);
    int _marketplaceTries;
    async Task CheckMarketplaceStartup(NativeWebView view)
    {
        int tried = ++_marketplaceTries;   // (left and opened again: counted from the last time)
        await Task.Delay(MarketplacePatience);
        if(!_marketplaceReady&&_marketplace==view&&tried==_marketplaceTries) MarketplaceFailed("The system web view did not start.");
    }

    void MarketplaceFailed(string message)
    {
        _marketplaceError = message + "\n" +
            (OperatingSystem.IsLinux() ? "Install GTK 3, WebKitGTK 4.1 and libsoup 3, then restart OpenSmash." :
             OperatingSystem.IsWindows() ? "Install the Microsoft Edge WebView2 Runtime, then restart OpenSmash." : "Restart OpenSmash and check your system WebKit installation.");
        UpdateMarketplace();
        InvalidateVisual();
    }

    internal Action<string>? MarketplaceTold;   // (tests: what the page would have been told)
    public async Task MarketplaceScript(string script)
    {
        MarketplaceTold?.Invoke(script);
        if (!Dispatcher.UIThread.CheckAccess()) { await Dispatcher.UIThread.InvokeAsync(() => MarketplaceScript(script)); return; }
        if (_marketplace != null) try { await NotForEver(_marketplace.InvokeScript(script), ScriptPatience); } catch (Exception error) { System.Diagnostics.Trace.WriteLine(error); }
    }
    // (0.6.7) A web view that is unseen, or was closed meanwhile, may never answer. The look at the mods waited for it, for ever: Browse
    // mods and Plugins did nothing any more, and every mod that was to be installed was refused.
    static readonly TimeSpan ScriptPatience = TimeSpan.FromSeconds(3);
    internal static async Task NotForEver(Task told, TimeSpan patience)
    {
        if (await Task.WhenAny(told, Task.Delay(patience)) == told) await told;
        else _ = told.ContinueWith(t => System.Diagnostics.Trace.WriteLine(t.Exception), TaskContinuationOptions.OnlyOnFaulted);
    }

    void UpdateMarketplace()
    {
        if (_marketplace != null) _marketplace.IsVisible = !IsInstaller && _view == "mods_browser" && !HasPrompt && _marketplaceError.Length == 0;
        RestMarketplace();
    }

    // The system's web view is a browser of its own beside the launcher (WebView2: four or five processes), and it stayed for as long
    // as the launcher was open once Browse mods had been seen. It is kept for a minute after the page is left, so that the way back
    // from Mods is as quick as before, and then goes as it does behind a game. Not while something it asked for is still running.
    internal static TimeSpan MarketplaceRest = TimeSpan.FromSeconds(60);   // (tests/desktop: shorter)
    DispatcherTimer? _marketplaceRest;
    void RestMarketplace()
    {
        bool left = _marketplace != null && _view != "mods_browser";
        if (!left) { _marketplaceRest?.Stop(); return; }
        if (_marketplaceRest?.IsEnabled == true) return;
        _marketplaceRest ??= new DispatcherTimer(DispatcherPriority.Background);
        _marketplaceRest.Tick -= MarketplaceRested; _marketplaceRest.Tick += MarketplaceRested;
        _marketplaceRest.Interval = MarketplaceRest; _marketplaceRest.Start();
    }
    void MarketplaceRested(object? sender, EventArgs e)
    {
        if (OperationRunning && _marketplace != null && _view != "mods_browser") return;   // (asked again after another minute)
        _marketplaceRest?.Stop();
        if (_view != "mods_browser") CloseMarketplace();
    }

    void ArrangeMarketplace(Avalonia.Size size)
    {
        double s = size.Height / 720;
        // Original PaintModsBrowser rounds in physical pixels before assigning bounds.
        double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        double y = Math.Round(176 * s * scale) / scale;
        _marketplace?.Arrange(new Rect(0, y, Math.Max(1, size.Width), Math.Max(1, size.Height - y - Math.Round(StatusH * s * scale) / scale - 1 / scale)));
    }

    void PaintMarketplace(Graphics g, int W, int H)
    {
        float s = _s, x = Gutter * s;
        PaintSectionHead(g, "Browse mods", sub: true);
        _help = UiLocaleText(_marketplaceError.Length > 0 || _marketplaceHelp == "" ? "Powered by GameBanana" : _marketplaceHelp);
        if (_marketplaceError.Length > 0)
        {   // (the slab that the page itself shows when GameBanana does not answer)
            float y = 206 * s, w = W - 2 * x, h = 112 * s;
            var st = PushModsIn(g, 1);
            RowPlate(g, "mods", x, y, w, h, false);
            Poly(g, PillYellow, (x, y), (x + 18 * s, y), (x + 8 * s, y + h), (x, y + h));
            RowText(g, "Could not open Browse mods", 22 * s, PillInk, x + 36 * s, y + 18 * s, w - 56 * s, 28 * s);
            ArtworkTheme.DrawWrapped(g, OpenSmash.Launcher.UiLocale.Message(_marketplaceError), FB(15 * s), A(PillInk), x + 34 * s, y + 52 * s, w - 60 * s, h - 58 * s);
            PopFade(g, st);
            return;
        }
        // The places of what the page brings, until the web view is there (and while a question hides it): where its own search,
        // kinds and cards will be, with the light that runs over them while they load.
        float u = (H - (176 + StatusH + 1) * s) / 503, top = 176 * s, gap = 18 * u;
        float pad = Math.Clamp(96 - (1000 - W / u) * .18f, 28, 96) * u, wide = W - 2 * pad, run = (float)(Now * 1.1 % 1.6) - .3f;
        void Place(float px, float py, float pw, float ph, Color c) { using var b = new SolidBrush(A(c)); g.FillRectangle(b, px, py, pw, ph); }
        Color edge = Color.FromArgb(255, 160, 210, 228), fill = Color.FromArgb(255, 240, 249, 253), dark = ModOff;
        float sort = 190 * u;
        Place(pad, top + 8 * u, wide - sort - 56 * u, 40 * u, edge); Place(pad + 2 * u, top + 10 * u, wide - sort - 60 * u, 36 * u, fill);
        Place(W - pad - sort, top + 8 * u, sort, 40 * u, edge); Place(W - pad - sort + 2 * u, top + 10 * u, sort - 4 * u, 36 * u, fill);
        Place(pad, top + 58 * u, wide, 38 * u, dark);
        int across = Math.Max(1, (int)((wide + gap) / (210 * u + gap)));
        float cw = (wide - gap * (across - 1)) / across, thumb = cw * 9 / 16, ch = thumb + 84 * u, from = top + 109 * u, end = H - (StatusH + 1) * s - 30 * u;
        var clip = g.Save(); g.SetClip(new RectangleF(0, top + 100 * u, W, end - top - 100 * u), CombineMode.Intersect);
        for (float cy = from; cy < end; cy += ch + gap)
            for (int i = 0; i < across; i++)
            {
                float cx = pad + i * (cw + gap);
                Place(cx - 1.5f * u, cy - 1.5f * u, cw + 3 * u, ch + 3 * u, edge); Place(cx, cy, cw, ch, fill); Place(cx, cy, cw, thumb, dark);
                Place(cx + 16 * u, cy + thumb + 14 * u, cw - 32 * u, 13 * u, edge); Place(cx + 16 * u, cy + thumb + 36 * u, (cw - 32 * u) * .45f, 10 * u, edge);
            }
        float at = pad + wide * run, lean = 60 * u;
        g.SetClip(new RectangleF(pad, from, wide, Math.Max(1, end - from)), CombineMode.Intersect);
        Poly(g, ArtworkTheme.Fade(Color.White, .35f), (at + lean, from), (at + lean + 130 * u, from), (at - lean + 130 * u, end), (at - lean, end));
        g.Restore(clip);
    }
}
