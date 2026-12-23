using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;
using OpenSmash.Launcher2.Controls;
using OpenSmash.Launcher2.ViewModels;

namespace OpenSmash.Launcher2.Views;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        using (var icon = typeof(MainWindow).Assembly.GetManifestResourceStream("opensmash.ico"))
            if (icon != null) Icon = new WindowIcon(icon);
        if (OperatingSystem.IsWindows()) UseOwnTitleBar();
        TitleBar.PointerPressed += TitleBar_PointerPressed;
        // (back in front after the game or an editor changed the settings files: show what they say now)
        Activated += (_, _) => (DataContext as MainWindowViewModel)?.WindowActivated();
        // (Escape answers a question shown over the window with no)
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && Services.Dialogs.Instance.Current is { } dialog) { dialog.CancelCommand.Execute(null); e.Handled = true; }
        };
        // (a change to SSBU Arena is sent half a second after the last one: closing sends it first)
        bool sent = false;
        Closing += async (_, e) =>
        {
            if (sent || (DataContext as MainWindowViewModel)?.Settings.Arena is not { HasPending: true } arena) return;
            e.Cancel = true;
            await arena.FlushAsync();
            sent = true;
            Close();
        };
        // (the game's window opened: the launcher steps aside, minimized, and comes back when the game ends)
        WindowState before = WindowState.Normal;
        bool aside = false;
        DataContextChanged += (_, _) =>
        {
            if (DataContext is not MainWindowViewModel model) return;
            model.Play.StepAside += () =>
            {
                if (aside) return;
                aside = true;
                before = WindowState == WindowState.Minimized ? WindowState.Normal : WindowState;
                WindowState = WindowState.Minimized;
            };
            model.Play.ComeBack += () =>
            {
                if (aside && WindowState == WindowState.Minimized) WindowState = before;
                aside = false;
                Activate();
            };
        };
        // (a controller page open at the end lets go of the pads)
        Closed += (_, _) => (DataContext as MainWindowViewModel)?.CurrentPage?.OnHidden();
    }

    // Windows: the window keeps its native frame (resizing at the edges, snap layouts, the shadow) but draws its own title
    // bar, as OpenSmash.Avalonia's WindowsChrome.cs does. Elsewhere the system's title bar stays.
    void UseOwnTitleBar()
    {
        WindowDecorations = WindowDecorations.Full;
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = 0;
        WindowDecorationsTheme = new ControlTheme(typeof(WindowDrawnDecorations))
        {
            Setters =
            {
                new Setter(WindowDrawnDecorations.TemplateProperty, new EmptyChromeTemplate()),
                new Setter(WindowDrawnDecorations.DefaultTitleBarHeightProperty, 0d),
                new Setter(WindowDrawnDecorations.DefaultFrameThicknessProperty, new Thickness(0)),
                new Setter(WindowDrawnDecorations.DefaultShadowThicknessProperty, new Thickness(0)),
            },
        };
    }

    sealed class EmptyChromeTemplate : IWindowDrawnDecorationsTemplate
    {
        public TemplateResult<WindowDrawnDecorationsContent> Build() =>
            new(new WindowDrawnDecorationsContent { Overlay = new Panel { Height = 0, IsHitTestVisible = false } }, new NameScope());
        object? ITemplate.Build() => Build().Result;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty || change.Property == OffScreenMarginProperty)
        {
            // (maximized, Windows puts the frame's edge off the screen: keep the page inside it)
            Root.Margin = WindowState == WindowState.Maximized ? OffScreenMargin : default;
            MaximizeIcon.Data = WindowState == WindowState.Maximized ? Icons.Restore : Icons.Maximize;
        }
    }

    void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!OperatingSystem.IsWindows() || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        // (a press on a page name or a button is theirs)
        if (e.Source is Visual source && (source.FindAncestorOfType<Button>(includeSelf: true) != null
                                          || source.FindAncestorOfType<ListBoxItem>(includeSelf: true) != null)) return;
        if (e.ClickCount == 2) ToggleMaximize();
        else BeginMoveDrag(e);
    }

    void ToggleMaximize() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    void Minimize_Click(object? sender, RoutedEventArgs e)
    {
        // (SC_MINIMIZE through the window's own message keeps Windows' minimize animation, as WindowsChrome.cs does)
        if (OperatingSystem.IsWindows() && TryGetPlatformHandle() is { HandleDescriptor: "HWND" } handle
            && PostMessage(handle.Handle, 0x0112, new IntPtr(0xF020), IntPtr.Zero)) return;
        WindowState = WindowState.Minimized;
    }

    void Maximize_Click(object? sender, RoutedEventArgs e) => ToggleMaximize();

    void Close_Click(object? sender, RoutedEventArgs e) => Close();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
