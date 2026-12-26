using System.Reflection;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;
using SkiaSharp;

// The launcher has one look (Visuals/Look.cs).
static class LookChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); Console.WriteLine("PASS " + message); }
    static SKColor LogoPixel(ClassicSurface surface, int x, int y)
    {
        var logo = typeof(ClassicSurface).GetField("_logo", BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(surface)!;
        var bitmap = (SKBitmap)logo.GetType().GetProperty("Native")!.GetValue(logo)!;
        return bitmap.GetPixel(x,y);
    }

    public static void Run(string temporary)
    {
        string root = Path.Combine(temporary, "look-checks");
        Directory.CreateDirectory(Path.Combine(root,"tools"));
        Directory.CreateDirectory(Path.Combine(root,"runtime"));
        File.WriteAllText(Path.Combine(root,"tools","os_mods.py"), "");
        var project = new Project(root, Project.CurrentPlatform);
        string ini = project.ConfigFile("launcher.ini"), before = "[other]\nkeep = yes\n[theme]\ntheme_accent = #BD93F9\ntheme_background = #282A36\ntheme_text = #F8F8F2\npreset = builtin%3ADracula\n";
        File.WriteAllText(ini, before);
        var window = new MainWindow([],root,enableBackgroundActions:false);
        window.Show();
        var surface = window.Surface;
        surface.Navigate("settings");
        var settings = (Array)typeof(ClassicSurface).GetField("_settings",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(surface)!;
        Check(!settings.Cast<object>().Any(s => ((string)s.GetType().GetField("Key")!.GetValue(s)!).StartsWith("theme")), "Settings has no Theme row");
        var colors = (ArtworkTheme)typeof(ClassicSurface).GetField("ArtworkTheme",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(surface)!; var own = new ArtworkTheme();
        Check(colors.Bg == own.Bg && colors.Text == own.Text && File.ReadAllText(ini) == before, "colors saved by an earlier version are not used and stay in the file");
        var (cross, mark) = (new SKColor(255,204,40), new SKColor(255,255,255));
        Check(LogoPixel(surface,170,100)==cross && LogoPixel(surface,300,100)==mark, "the logo is white with a yellow cross");
        Check(LogoPixel(surface,0,0).Alpha==0, "the logo preserves transparency");
        for (int i = 0; i < 100 && window.Icon == null; i++) { Thread.Sleep(20); Avalonia.Threading.Dispatcher.UIThread.RunJobs(); }   // (made beside the window's thread)
        Check(window.Icon != null, "the window has its icon");
        byte[] bytes = (byte[])typeof(ClassicSurface).GetMethod("MakeWindowIcon",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(surface,null)!;
        using (var reader = new BinaryReader(new MemoryStream(bytes)))
        {
            Check(reader.ReadUInt16()==0 && reader.ReadUInt16()==1 && reader.ReadUInt16()==6, "Windows icon contains six resolutions");
            reader.BaseStream.Position=6+5*16+8;
            int length=reader.ReadInt32(), offset=reader.ReadInt32();
            using var bitmap = SKBitmap.Decode(bytes.AsSpan(offset,length).ToArray());
            Check(bitmap.Width==256 && bitmap.GetPixel(85,50)==cross, "Windows icon pixels use the logo's yellow");
        }
        string script = (string)typeof(ClassicSurface).GetMethod("ColorScript",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(surface,null)!;
        Check(script.Contains("--accent") && script.Contains($"#{own.Bg.R:X2}{own.Bg.G:X2}{own.Bg.B:X2}"), "marketplace receives the launcher's colors");
        window.Close();
    }
}
