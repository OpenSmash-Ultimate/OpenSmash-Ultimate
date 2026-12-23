using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

namespace OpenSmash.Launcher2.Controls;

/// <summary>A line icon: a path drawn in a 24 x 24 box with a round 1.8 stroke, scaled to the control's size and drawn in
/// the inherited Foreground (so it follows the text color of the button or row it sits in).</summary>
public sealed class Icon : Control
{
    public static readonly StyledProperty<Geometry?> DataProperty = AvaloniaProperty.Register<Icon, Geometry?>(nameof(Data));
    public static readonly StyledProperty<IBrush?> ForegroundProperty = TemplatedControl.ForegroundProperty.AddOwner<Icon>();
    public static readonly StyledProperty<double> StrokeThicknessProperty = AvaloniaProperty.Register<Icon, double>(nameof(StrokeThickness), 1.8);

    static Icon() => AffectsRender<Icon>(DataProperty, ForegroundProperty, StrokeThicknessProperty);

    public Icon() { Width = 20; Height = 20; }

    public Geometry? Data { get => GetValue(DataProperty); set => SetValue(DataProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public double StrokeThickness { get => GetValue(StrokeThicknessProperty); set => SetValue(StrokeThicknessProperty, value); }

    public override void Render(DrawingContext context)
    {
        if (Data == null || Foreground == null) return;
        double scale = Math.Min(Bounds.Width, Bounds.Height) / 24;
        var pen = new Pen(Foreground, StrokeThickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        double dx = (Bounds.Width - 24 * scale) / 2, dy = (Bounds.Height - 24 * scale) / 2;
        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(dx, dy)))
            context.DrawGeometry(null, pen, Data);
    }
}

/// <summary>The icons the launcher draws (24 x 24, stroke only). Use from XAML: Data="{x:Static c:Icons.Monitor}".</summary>
public static class Icons
{
    static Geometry P(string data) => Geometry.Parse(data);

    public static readonly Geometry Sliders = P("M4 21v-7 M4 10V3 M12 21v-9 M12 8V3 M20 21v-5 M20 12V3 M1 14h6 M9 8h6 M17 16h6");
    public static readonly Geometry Monitor = P("M4 4h16a1 1 0 0 1 1 1v10a1 1 0 0 1-1 1H4a1 1 0 0 1-1-1V5a1 1 0 0 1 1-1z M8 20h8 M12 16v4");
    public static readonly Geometry Gamepad = P("M6 11h4 M8 9v4 M15 12h.01 M18 10h.01 M17.32 5H6.68a4 4 0 0 0-3.98 3.59l-.6 5.4A3 3 0 0 0 5.08 17.3l.94-.94A2 2 0 0 1 7.44 16h9.12a2 2 0 0 1 1.41.59l.94.94a3 3 0 0 0 2.98-3.31l-.6-5.4A4 4 0 0 0 17.32 5z");
    public static readonly Geometry Wifi = P("M5 12.55a11 11 0 0 1 14.08 0 M1.42 9a16 16 0 0 1 21.16 0 M8.53 16.11a6 6 0 0 1 6.95 0 M12 20h.01");
    public static readonly Geometry Shield = P("M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z");
    public static readonly Geometry Trophy = P("M8 21h8 M12 17v4 M7 4h10v5a5 5 0 0 1-10 0z M17 5h3v2a3 3 0 0 1-3 3 M7 5H4v2a3 3 0 0 0 3 3");
    public static readonly Geometry Layers = P("M12 2l10 5-10 5L2 7z M2 17l10 5 10-5 M2 12l10 5 10-5");
    public static readonly Geometry Zap = P("M13 2L3 14h9l-1 8 10-12h-9z");
    public static readonly Geometry Play = P("M7 4l13 8-13 8z");
    public static readonly Geometry Gear = P("M12 15a3 3 0 1 0 0-6 3 3 0 0 0 0 6z M19.4 15a1.65 1.65 0 0 0 .33 1.82l.06.06a2 2 0 1 1-2.83 2.83l-.06-.06a1.65 1.65 0 0 0-1.82-.33 1.65 1.65 0 0 0-1 1.51V21a2 2 0 1 1-4 0v-.09A1.65 1.65 0 0 0 9 19.4a1.65 1.65 0 0 0-1.82.33l-.06.06a2 2 0 1 1-2.83-2.83l.06-.06A1.65 1.65 0 0 0 4.68 15a1.65 1.65 0 0 0-1.51-1H3a2 2 0 1 1 0-4h.09A1.65 1.65 0 0 0 4.6 9a1.65 1.65 0 0 0-.33-1.82l-.06-.06a2 2 0 1 1 2.83-2.83l.06.06A1.65 1.65 0 0 0 9 4.68a1.65 1.65 0 0 0 1-1.51V3a2 2 0 1 1 4 0v.09a1.65 1.65 0 0 0 1 1.51 1.65 1.65 0 0 0 1.82-.33l.06-.06a2 2 0 1 1 2.83 2.83l-.06.06A1.65 1.65 0 0 0 19.4 9a1.65 1.65 0 0 0 1.51 1H21a2 2 0 1 1 0 4h-.09a1.65 1.65 0 0 0-1.51 1z");
    public static readonly Geometry Signal = P("M4 20v-3 M9 20v-7 M14 20v-11 M19 20V5");
    public static readonly Geometry Minimize = P("M5 12h14");
    public static readonly Geometry Maximize = P("M5 5h14v14H5z");
    public static readonly Geometry Restore = P("M8 8h11v11H8z M5 16V5h11");
    public static readonly Geometry Close = P("M6 6l12 12 M18 6L6 18");
    public static readonly Geometry Info = P("M12 22a10 10 0 1 0 0-20 10 10 0 0 0 0 20z M12 16v-4 M12 8h.01");
    public static readonly Geometry Download = P("M12 3v12 M7 10l5 5 5-5 M5 21h14");
    public static readonly Geometry Drive = P("M22 12H2 M5.45 5.11L2 12v6a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2v-6l-3.45-6.89A2 2 0 0 0 16.76 4H7.24a2 2 0 0 0-1.79 1.11z M6 16h.01 M10 16h.01");
    public static readonly Geometry Wrench = P("M14.7 6.3a1 1 0 0 0 0 1.4l1.6 1.6a1 1 0 0 0 1.4 0l3.77-3.77a6 6 0 0 1-7.94 7.94l-6.91 6.91a2.12 2.12 0 0 1-3-3l6.91-6.91a6 6 0 0 1 7.94-7.94l-3.76 3.76z");
    public static readonly Geometry ChevronDown = P("M6 9l6 6 6-6");
    public static readonly Geometry ArrowLeft = P("M19 12H5 M12 19l-7-7 7-7");
    public static readonly Geometry Folder = P("M3 7a2 2 0 0 1 2-2h4l2 2h8a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z");
    public static readonly Geometry External = P("M15 3h6v6 M10 14L21 3 M18 13v6a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h6");
    public static readonly Geometry Users = P("M16 21v-2a4 4 0 0 0-4-4H6a4 4 0 0 0-4 4v2 M5 7a4 4 0 1 0 8 0a4 4 0 1 0-8 0 M22 21v-2a4 4 0 0 0-3-3.87 M16 3.13a4 4 0 0 1 0 7.75");
    public static readonly Geometry Search = P("M11 19a8 8 0 1 0 0-16 8 8 0 0 0 0 16z M21 21l-4.35-4.35");
    public static readonly Geometry Plus = P("M12 5v14 M5 12h14");
    public static readonly Geometry Trash = P("M3 6h18 M8 6V4h8v2 M19 6l-1 14H6L5 6 M10 11v6 M14 11v6");
    public static readonly Geometry Globe = P("M12 22a10 10 0 1 0 0-20 10 10 0 0 0 0 20z M2 12h20 M12 2a15.3 15.3 0 0 1 4 10 15.3 15.3 0 0 1-4 10 15.3 15.3 0 0 1-4-10 15.3 15.3 0 0 1 4-10z");
    public static readonly Geometry Puzzle = P("M19.44 13.23a2.5 2.5 0 1 0 0-2.46V7a1 1 0 0 0-1-1h-3.77a2.5 2.5 0 1 0-2.46 0H8.44a1 1 0 0 0-1 1v3.77a2.5 2.5 0 1 0 0 2.46V17a1 1 0 0 0 1 1h3.77a2.5 2.5 0 1 1 2.46 0h3.77a1 1 0 0 0 1-1z");
    public static readonly Geometry Star = P("M12 2l3.09 6.26L22 9.27l-5 4.87 1.18 6.88L12 17.77l-6.18 3.25L7 14.14 2 9.27l6.91-1.01z");
    public static readonly Geometry Share = P("M18 8a3 3 0 1 0 0-6 3 3 0 0 0 0 6z M6 15a3 3 0 1 0 0-6 3 3 0 0 0 0 6z M18 22a3 3 0 1 0 0-6 3 3 0 0 0 0 6z M8.59 13.51l6.83 3.98 M15.41 6.51l-6.82 3.98");
    public static readonly Geometry Refresh = P("M23 4v6h-6 M1 20v-6h6 M3.51 9a9 9 0 0 1 14.85-3.36L23 10 M1 14l4.64 4.36A9 9 0 0 0 20.49 15");
    public static readonly Geometry Check = P("M20 6L9 17l-5-5");
    public static readonly Geometry Speaker = P("M11 5L6 9H2v6h4l5 4V5z M15.54 8.46a5 5 0 0 1 0 7.07 M19.07 4.93a10 10 0 0 1 0 14.14");
    public static readonly Geometry Palette = P("M12 22a10 10 0 1 1 10-10c0 2.5-2 3.5-4 3.5h-2a2 2 0 0 0-1.5 3.3A2 2 0 0 1 12 22z M7.5 10.5h.01 M10.5 7h.01 M15 7.5h.01 M17 11h.01");
    public static readonly Geometry Sparkle = P("M12 3l1.9 5.8L20 11l-6.1 2.2L12 19l-1.9-5.8L4 11l6.1-2.2z");
    public static readonly Geometry Music = P("M9 18V5l12-2v13 M6 21a3 3 0 1 0 0-6 3 3 0 0 0 0 6z M18 19a3 3 0 1 0 0-6 3 3 0 0 0 0 6z");
    public static readonly Geometry Warning = P("M10.29 3.86L1.82 18a2 2 0 0 0 1.71 3h16.94a2 2 0 0 0 1.71-3L13.71 3.86a2 2 0 0 0-3.42 0z M12 9v4 M12 17h.01");
    public static readonly Geometry More = P("M5 12h.01 M12 12h.01 M19 12h.01");
    public static readonly Geometry User = P("M20 21v-2a4 4 0 0 0-4-4H8a4 4 0 0 0-4 4v2 M12 11a4 4 0 1 0 0-8 4 4 0 0 0 0 8z");

    /// <summary>The icon of a Settings tab (SettingsLayout.Tabs) or a Mods tab.</summary>
    public static Geometry ForTab(string tab) => tab switch
    {
        "General" => Gear,
        "Graphics" => Monitor,
        "Audio" => Speaker,
        "Controls" => Gamepad,
        "Online" => Wifi,
        "Advanced" => Wrench,
        "Update" => Download,
        "Game files" => Folder,
        "Storage" => Drive,
        "SSBU Arena" => Trophy,
        "Installed" => Layers,
        "Browse" => Globe,
        "Plugins" => Puzzle,
        "Presets" => Star,
        "Share" => Share,
        _ => Gear,
    };
}
