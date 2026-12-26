using System.Drawing;
using System.Text.Json;

namespace OpenSmash.Visuals;

public sealed partial class ClassicSurface
{
    // The emblem, white with a red cross as the project has it: here the cross is yellow, as the main buttons.
    void ColorLogo()
    {
        using var stream = Avalonia.Platform.AssetLoader.Open(new Uri("avares://OpenSmash.Avalonia/Assets/emblem-white.png"));
        using var file = SkiaSharp.SKCodec.Create(stream);
        var colored = SkiaSharp.SKBitmap.Decode(file, new SkiaSharp.SKImageInfo(file.Info.Width, file.Info.Height, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul));
        // (in place: Pixels copies them out and in again one by one, which every start waited for. Mixing two colours is the same with the coverage multiplied in)
        var pixels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(colored.GetPixelSpan());
        for (int i = 0; i < pixels.Length; i++)
        {
            SkiaSharp.SKColor pixel = pixels[i];
            // Separate the original white mark from its red cross, keeping edge coverage.
            int white = Math.Min(pixel.Red, Math.Min(pixel.Green, pixel.Blue));
            int red = pixel.Red - white;
            byte Channel(byte cross) => (byte)(white + (red * cross + 127) / 255);
            pixels[i] = (uint)new SkiaSharp.SKColor(Channel(255), Channel(204), Channel(40), pixel.Alpha);
        }
        _logo = new Bitmap(colored);
    }

    // The launcher has one look: the colours are in ArtworkTheme (Theme.cs), each page's own in PageColor (SmashLook.cs).
    // (colours that an earlier version saved in launcher.ini [theme] are left alone and not used)
    void ApplyLook()
    {
        ColorLogo();
        // (the page draws the boxes to write in: SettingsTabStrip.cs, Bare)
        _settingEdit.Foreground = _settingEdit.CaretBrush = _username.Foreground = _username.CaretBrush = Avalonia.Media.Brush.Parse(Hex(OptInk));
        _settingEdit.SelectionBrush = _username.SelectionBrush = Avalonia.Media.Brush.Parse(Hex(PillYellow));
        _settingEdit.PlaceholderForeground = Avalonia.Media.Brush.Parse(Hex(Color.FromArgb(255, 94, 102, 109)));
        Bare(_settingEdit); Bare(_username);
    }

    static string Hex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    string ColorScript()
    {
        var colors = new Dictionary<string,string>
        {
            ["--bg"] = Hex(ArtworkTheme.Bg), ["--bg-2"] = Hex(ArtworkTheme.Bg2), ["--bg-3"] = Hex(ArtworkTheme.Bg3),
            ["--text"] = Hex(ArtworkTheme.Text), ["--muted"] = Hex(ArtworkTheme.Muted), ["--dim"] = Hex(ArtworkTheme.Dim),
            ["--accent"] = Hex(ArtworkTheme.Accent), ["--accent2"] = Hex(ArtworkTheme.Accent2), ["--on-accent"] = Hex(ArtworkTheme.OnAccent),
            ["--ok"] = Hex(ArtworkTheme.Ready), ["--bad"] = Hex(ArtworkTheme.Bad), ["--amber"] = Hex(ArtworkTheme.Warn)
        };
        return "Object.entries(" + JsonSerializer.Serialize(colors) + ").forEach(([key,value])=>document.documentElement.style.setProperty(key,value));";
    }
}
