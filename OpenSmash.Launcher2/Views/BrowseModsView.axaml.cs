using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using OpenSmash.Launcher2.ViewModels;

namespace OpenSmash.Launcher2.Views;

/// <summary>
/// GameBanana in the system's web view (Avalonia.Controls.WebView: WebView2 on Windows, WebKit elsewhere), made the first
/// time Browse mods is shown and kept (this view is kept with its page). As OpenSmash.Avalonia/Visuals/Marketplace.cs
/// makes it: the page is loaded from a string, a link it follows opens in the browser instead, and what it posts goes to
/// the view model.
/// </summary>
public sealed partial class BrowseModsView : UserControl
{
    NativeWebView? _view;

    public BrowseModsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is BrowseModsViewModel model)
                model.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(BrowseModsViewModel.IsShown) && model.IsShown) Make(model); };
        };
        AttachedToVisualTree += (_, _) => { if (DataContext is BrowseModsViewModel { IsShown: true } model) Make(model); };
    }

    void Make(BrowseModsViewModel model)
    {
        if (_view != null || model.HasError || Environment.GetEnvironmentVariable("OPENSMASH_WEBVIEW") == "0") return;
        try
        {
            WebViewAdapterType[] candidates = OperatingSystem.IsWindows() ? [WebViewAdapterType.WebView2]
                : OperatingSystem.IsMacOS() ? [WebViewAdapterType.WkWebView]
                : [WebViewAdapterType.WpeWebKit, WebViewAdapterType.WebKitGtk];
            var available = candidates.Select(WebViewAdapterInfo.GetAdapterInfo).ToArray();
            if (!available.Any(info => info.IsInstalled))
                throw new InvalidOperationException(string.Join(" ", available.Select(info => info.UnavailableReason)));
            var view = new NativeWebView
            {
                Background = Avalonia.Media.Brushes.Transparent,
                AdapterPreference = available.Where(info => info.IsInstalled).Select(info => info.Type).ToArray(),
            };
            view.NavigationStarted += (_, e) =>
            {
                if (e.Request is not { } uri || uri.Scheme is "about" or "data") return;
                e.Cancel = true;
                _ = model.MessageAsync(JsonSerializer.Serialize(new { type = "open_external", url = uri.AbsoluteUri }));
            };
            view.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                _ = model.MessageAsync(JsonSerializer.Serialize(new { type = "open_external", url = e.Request?.AbsoluteUri }));
            };
            view.WebMessageReceived += (_, e) => { if (e.Body is { } body) Dispatcher.UIThread.Post(() => _ = model.MessageAsync(body)); };
            view.NavigationCompleted += (_, e) => { if (!e.IsSuccess) Failed(model, "The system web view could not load the mod browser."); };
            model.Script = async script => await view.InvokeScript(script);
            view.NavigateToString(model.Html());
            Host.Children.Add(view);
            _view = view;
            _ = WatchStartAsync(model);
        }
        catch (Exception error) when (error is InvalidOperationException or PlatformNotSupportedException or NotSupportedException
                                          or System.Runtime.InteropServices.COMException or DllNotFoundException)
        {
            Failed(model, error.Message);
        }
    }

    static async Task WatchStartAsync(BrowseModsViewModel model)
    {
        await Task.Delay(TimeSpan.FromSeconds(20));
        if (!model.IsReady) Failed(model, "The system web view did not start.");
    }

    static void Failed(BrowseModsViewModel model, string why)
    {
        Services.AppLog.Write("browse: " + why);
        model.Error = Services.UiText.T("The mod browser could not open:") + " " + why + "\n\n" + Services.UiText.T(
            OperatingSystem.IsLinux() ? "Install GTK 3, WebKitGTK 4.1 and libsoup 3, then start OpenSmash again."
            : OperatingSystem.IsWindows() ? "Install the Microsoft Edge WebView2 Runtime, then start OpenSmash again."
            : "Start OpenSmash again, and check the system's WebKit.");
    }
}
