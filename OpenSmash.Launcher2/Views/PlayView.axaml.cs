using System.ComponentModel;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.Views;

public sealed partial class PlayView : UserControl
{
    // the accent's colors on this page: the chosen mode's (ViewModels/PlayViewModel.cs PlayModeViewModel), over the theme's
    readonly Dictionary<string, SolidColorBrush> _accent = new();
    ViewModels.PlayViewModel? _model;

    public PlayView()
    {
        InitializeComponent();
        // (Escape closes the private room or the Yuzu room panel)
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !e.Handled && DataContext is ViewModels.PlayViewModel model && model.Escape()) e.Handled = true;
        };
        DataContextChanged += (_, _) =>
        {
            if (_model != null) _model.PropertyChanged -= ModelChanged;
            _model = DataContext as ViewModels.PlayViewModel;
            if (_model != null) _model.PropertyChanged += ModelChanged;
            SetAccent();
        };
        ActualThemeVariantChanged += (_, _) => SetAccent();
        // (the fighter keeps clear of the board, from its left edge to the page's right, and stands right of the hero's words)
        BoardPanel.PropertyChanged += (_, e) => { if (e.Property == BoundsProperty || e.Property == IsVisibleProperty) Reserve(); };
        Hero.PropertyChanged += (_, e) => { if (e.Property == BoundsProperty || e.Property == IsVisibleProperty) Reserve(); };
        Stage.PropertyChanged += (_, e) => { if (e.Property == BoundsProperty) Reserve(); };
        // (the theme's own accent, which this page's Accent* take the mode's color in place of: the stage's second color)
        if (Application.Current is { } app)
            Stage.Bind(Controls.FighterStage.SecondProperty, app.GetResourceObservable("AccentColor", v => v is Color c ? c : Colors.Transparent));
    }

    void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModels.PlayViewModel.SelectedMode)) SetAccent();
    }

    void Reserve()
    {
        double reserve = 0;
        if (BoardPanel.IsVisible && BoardPanel.TranslatePoint(default, Stage) is { } at) reserve = Math.Max(0, Stage.Bounds.Width - at.X);
        Stage.Reserve = reserve;
        double words = 0;
        if (Hero.IsVisible && Hero.TranslatePoint(new Point(Hero.Bounds.Width, 0), Stage) is { } end) words = Math.Max(0, end.X);
        Stage.Words = words;
    }

    // Accent, AccentHover, ... as the theme has them (ThemeService.AccentSet), from the mode's color; brushes kept, so a
    // change of mode fades from one color to the next. On a light background, a deeper shade, for the words in it.
    void SetAccent()
    {
        if (_model == null) return;
        var color = _model.SelectedMode.Accent;
        if (ActualThemeVariant == ThemeVariant.Light) color = ThemeService.Mix(color, Colors.Black, 0.22);
        Put("Accent", color);
        foreach (var (name, c) in ThemeService.AccentSet(color)) Put(name, c);
    }

    void Put(string name, Color color)
    {
        Resources[name + "Color"] = color;
        if (_accent.TryGetValue(name, out var brush)) { brush.Color = color; return; }
        brush = new SolidColorBrush(color)
        {
            Transitions = [new ColorTransition { Property = SolidColorBrush.ColorProperty, Duration = TimeSpan.FromMilliseconds(300) }],
        };
        _accent[name] = brush;
        Resources[name + "Brush"] = brush;
    }

    // (the server picker: the pings again when it opens, if they're old; a choice closes it)
    void Servers_Opened(object? sender, System.EventArgs e)
    {
        if (DataContext is ViewModels.PlayViewModel model) model.ServersOpened();
    }

    // (closed after the click: a Button runs its Command after its Click handlers, and a list closed in one runs none)
    void PresetChoice_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() => PresetPicker.Flyout?.Hide());

    void ServerChoice_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() => ServerPicker.Flyout?.Hide());
}
