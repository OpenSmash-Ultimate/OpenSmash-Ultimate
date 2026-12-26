using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using OpenSmash.Core;

namespace OpenSmash.Launcher2.Services;

/// <summary>
/// Turns a palette (Settings > Theme: an accent, a background and a text color, OpenSmash.Core.ThemePresets) into the
/// app's color resources. Every view uses these by name ({DynamicResource AccentBrush}), so a new palette shows at once.
///
/// The names, for Styles/*.axaml:
///   Accent, AccentHover, AccentPressed, AccentSoft (a tint for selected rows), AccentForeground (text on the accent)
///   Background, Surface, SurfaceRaised, SurfaceHover (cards and fields, a little lighter than the background each)
///   Text, TextMuted (help lines), TextDim (labels that step back)
///   Line (separators), LineStrong (field borders)
///   Good, Warn, Bad (status)
/// Each is a Color ("AccentColor") and a brush ("AccentBrush").
/// </summary>
public static class ThemeService
{
    /// <summary>A palette was put in (the pages that are not Avalonia's, the mod browser, take its colors from here).</summary>
    public static event Action? Applied;

    public static void Apply(ThemePreset preset) => Apply(Color.Parse(preset.Accent), Color.Parse(preset.Background), Color.Parse(preset.Text));

    public static void Apply(Color accent, Color background, Color text)
    {
        var app = Application.Current;
        if (app == null) return;
        bool light = Luminance(background) > 0.5;
        app.RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark;

        // (Fluent's own controls - focus rings, the slider's track - follow the accent too)
        if (app.Styles.OfType<FluentTheme>().FirstOrDefault() is { } fluent)
            foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            {
                if (!fluent.Palettes.TryGetValue(variant, out var palette)) fluent.Palettes[variant] = palette = new ColorPaletteResources();
                palette.Accent = accent;
            }

        var r = app.Resources;
        void Put(string name, Color c)
        {
            r[name + "Color"] = c;
            r[name + "Brush"] = new SolidColorBrush(c);
        }

        Put("Accent", accent);
        foreach (var (name, color) in AccentSet(accent)) Put(name, color);
        Put("Background", background);
        Put("Surface", Mix(background, text, 0.04));
        // (the Play page's board: the surface, a little see-through, the stage behind it showing as through dark glass)
        Put("Glass", WithAlpha(Mix(background, text, 0.04), 0.93));
        Put("SurfaceRaised", Mix(background, text, 0.08));
        Put("SurfaceHover", Mix(background, text, 0.12));
        Put("Text", text);
        Put("TextMuted", Mix(text, background, 0.35));
        Put("TextDim", Mix(text, background, 0.55));
        Put("Line", WithAlpha(text, 0.11));
        Put("LineStrong", WithAlpha(text, 0.24));
        Put("Good", Color.Parse(light ? "#15803D" : "#4ADE80"));
        Put("Warn", Color.Parse(light ? "#B45309" : "#FBBF24"));
        Put("Bad", Color.Parse(light ? "#B91C1C" : "#F87171"));
        // (the shade a page lays over its art so text reads on it: the background's own color, fading out to the right)
        r["PageShadeBrush"] = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops = { new GradientStop(WithAlpha(background, 0.82), 0), new GradientStop(WithAlpha(background, 0.38), 0.45), new GradientStop(WithAlpha(background, 0), 1) },
        };

        // (Fluent's toggle switch and list colors, set to the palette's: the defaults are Windows blue)
        r["ToggleSwitchFillOn"] = r["AccentBrush"];
        r["ToggleSwitchFillOnPointerOver"] = r["AccentHoverBrush"];
        r["ToggleSwitchFillOnPressed"] = r["AccentPressedBrush"];
        r["ToggleSwitchKnobFillOn"] = r["AccentForegroundBrush"];
        r["ToggleSwitchKnobFillOnPointerOver"] = r["AccentForegroundBrush"];
        r["ToggleSwitchKnobFillOnPressed"] = r["AccentForegroundBrush"];
        r["ToggleSwitchFillOff"] = r["SurfaceRaisedBrush"];
        r["ToggleSwitchFillOffPointerOver"] = r["SurfaceHoverBrush"];
        r["ToggleSwitchStrokeOff"] = r["LineStrongBrush"];
        r["ToggleSwitchKnobFillOff"] = r["TextMutedBrush"];
        r["ToggleSwitchKnobFillOffPointerOver"] = r["TextBrush"];
        r["ComboBoxDropDownBackground"] = r["SurfaceRaisedBrush"];
        r["ComboBoxDropDownBorderBrush"] = r["LineBrush"];
        r["ComboBoxItemBackgroundPointerOver"] = r["SurfaceHoverBrush"];
        r["ComboBoxItemBackgroundSelected"] = r["AccentSoftBrush"];
        r["ComboBoxItemBackgroundSelectedPointerOver"] = r["AccentSoftBrush"];
        r["ComboBoxItemForegroundSelected"] = r["TextBrush"];
        r["ComboBoxBackgroundPointerOver"] = r["SurfaceHoverBrush"];
        r["ComboBoxBackgroundPressed"] = r["SurfaceRaisedBrush"];
        r["ComboBoxBorderBrushPointerOver"] = r["TextDimBrush"];
        r["ComboBoxBorderBrushPressed"] = r["AccentBrush"];
        r["TextControlBackgroundPointerOver"] = r["SurfaceHoverBrush"];
        r["TextControlBackgroundFocused"] = r["SurfaceBrush"];
        r["TextControlBorderBrushPointerOver"] = r["TextDimBrush"];
        r["TextControlBorderBrushFocused"] = r["AccentBrush"];
        r["TextControlForegroundFocused"] = r["TextBrush"];
        r["TextControlForegroundPointerOver"] = r["TextBrush"];

        if (ThemedEmblem(accent, text) is { } emblem) r["EmblemImage"] = emblem;
        Applied?.Invoke();
    }

    // The emblem in the palette's colors, as OpenSmash.Avalonia does it (Visuals/LauncherTheme.cs ApplyLogoTheme): the white
    // mark takes the text color and the red cross the accent, keeping the edges' coverage.
    static WriteableBitmap? ThemedEmblem(Color accent, Color text)
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://OpenSmash.Launcher2/Assets/emblem-white.png"));
            var bitmap = WriteableBitmap.Decode(stream);
            using var buffer = bitmap.Lock();
            bool bgra = buffer.Format == PixelFormat.Bgra8888;
            if (!bgra && buffer.Format != PixelFormat.Rgba8888) return bitmap;
            var row = new byte[buffer.RowBytes];
            for (int y = 0; y < buffer.Size.Height; y++)
            {
                IntPtr line = buffer.Address + y * buffer.RowBytes;
                Marshal.Copy(line, row, 0, row.Length);
                for (int x = 0; x < buffer.Size.Width; x++)
                {
                    int i = x * 4;
                    byte red = row[i + (bgra ? 2 : 0)], green = row[i + 1], blue = row[i + (bgra ? 0 : 2)];
                    int white = Math.Min(red, Math.Min(green, blue)), cross = red - white;
                    byte Channel(byte t, byte a) => (byte)((white * t + cross * a + 127) / 255);
                    byte r = Channel(text.R, accent.R), g = Channel(text.G, accent.G), b = Channel(text.B, accent.B);
                    row[i + (bgra ? 2 : 0)] = r; row[i + 1] = g; row[i + (bgra ? 0 : 2)] = b;
                }
                Marshal.Copy(row, 0, line, row.Length);
            }
            return bitmap;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException)
        {
            System.Diagnostics.Trace.WriteLine(error);
            return null;
        }
    }

    /// <summary>The names an accent decides besides "Accent" itself (its hover and pressed shades, its tint, the text on
    /// it). Also the Play page's own, per mode (Views/PlayView.axaml.cs).</summary>
    internal static IEnumerable<(string Name, Color Color)> AccentSet(Color accent)
    {
        yield return ("AccentHover", Mix(accent, Colors.White, 0.12));
        yield return ("AccentPressed", Mix(accent, Colors.Black, 0.15));
        yield return ("AccentSoft", WithAlpha(accent, 0.18));
        yield return ("AccentForeground", ContrastWithWhite(accent) >= 2.4 ? Colors.White : Color.Parse("#0B0B10"));
    }

    internal static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

    static Color WithAlpha(Color c, double alpha) => Color.FromArgb((byte)Math.Round(255 * alpha), c.R, c.G, c.B);

    // (WCAG relative luminance and contrast)
    static double Luminance(Color c)
    {
        static double Channel(byte v) { double s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    static double ContrastWithWhite(Color c) => 1.05 / (Luminance(c) + 0.05);
}
