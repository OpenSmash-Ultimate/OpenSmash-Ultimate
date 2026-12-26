using System.Reflection;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;

static class ThemeChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); Console.WriteLine("PASS " + message); }
    static SkiaSharp.SKColor LogoPixel(ClassicSurface surface, int x, int y)
    {
        var logo = typeof(ClassicSurface).GetField("_logo", BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(surface)!;
        var bitmap = (SkiaSharp.SKBitmap)logo.GetType().GetProperty("Native")!.GetValue(logo)!;
        return bitmap.GetPixel(x,y);
    }

    static object WarmSlashCache(ClassicSurface surface)
    {
        var assembly = typeof(ClassicSurface).Assembly;
        var bitmapType = assembly.GetType("OpenSmash.Visuals.Bitmap")!;
        var graphicsType = assembly.GetType("OpenSmash.Visuals.Graphics")!;
        using var bitmap = (IDisposable)Activator.CreateInstance(bitmapType, [320, 180])!;
        using var graphics = (IDisposable)graphicsType.GetMethod("FromImage")!.Invoke(null, [bitmap])!;
        typeof(ClassicSurface).GetMethod("DrawSlashes", BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(surface, [graphics, 320, 180, 5f]);
        return typeof(ClassicSurface).GetField("_slashCache", BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(surface)
            ?? throw new Exception("Settled diagonal artwork did not populate its cache.");
    }

    public static void Run(string temporary)
    {
        string root = Path.Combine(temporary, "theme-checks");
        Directory.CreateDirectory(Path.Combine(root,"tools"));
        Directory.CreateDirectory(Path.Combine(root,"runtime"));
        File.WriteAllText(Path.Combine(root,"tools","os_mods.py"), "");
        var project = new Project(root, Project.CurrentPlatform);
        string ini = project.ConfigFile("launcher.ini");
        File.WriteAllText(ini,"[other]\nkeep = yes\n[theme]\ntheme_accent = invalid\n");
        var window = new MainWindow([],root,enableBackgroundActions:false);
        var surface = window.Surface;
        Check(surface.GetSetting("theme_accent")=="#FF3B30" && surface.GetSetting("theme_preset")=="builtin:OpenSmash", "invalid saved color falls back to the OpenSmash palette");
        var previous = WarmSlashCache(surface);
        surface.ChangeSetting("theme_preset", "builtin:Tokyo Night");
        Check(typeof(ClassicSurface).GetField("_slashCache", BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(surface) == null,
            "a palette choice immediately invalidates cached diagonal artwork");
        Check(!ReferenceEquals(previous, WarmSlashCache(surface)), "a palette choice redraws diagonal artwork without restarting");
        Check(LogoPixel(surface,170,100)==new SkiaSharp.SKColor(0x7A,0xA2,0xF7), "logo cross follows the palette's accent");
        Check(LogoPixel(surface,300,100)==new SkiaSharp.SKColor(0xC0,0xCA,0xF5), "logo mark follows the palette's text color");
        Check(LogoPixel(surface,0,0).Alpha==0, "themed logo preserves transparency");
        Check(File.ReadAllText(ini).Contains("keep = yes"), "theme saves preserve unrelated preferences");
        string saved = File.ReadAllText(ini);
        surface.ChangeSetting("theme_accent","#123456");
        surface.ChangeSetting("theme_preset","builtin:No such palette");
        Check(File.ReadAllText(ini)==saved && surface.GetSetting("theme_accent")=="#7AA2F7", "only a listed palette can change the saved colors");
        var reopened = new MainWindow([],root,enableBackgroundActions:false);
        Check(reopened.Surface.GetSetting("theme_preset")=="builtin:Tokyo Night" && reopened.Surface.GetSetting("theme_background")=="#1A1B26", "theme persists after reopening");
        string script = (string)typeof(ClassicSurface).GetMethod("ThemeScript",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(reopened.Surface,null)!;
        Check(script.Contains("#7AA2F7") && script.Contains("--accent"), "marketplace receives the palette");
        reopened.Surface.ChangeSetting("theme_preset","builtin:OpenSmash");
        Check(reopened.Surface.GetSetting("theme_accent")=="#FF3B30" && reopened.Surface.GetSetting("theme_text")=="#F4F4F2", "the OpenSmash palette restores the original colors");
        Check(surface.GetSetting("theme_accent")=="#7AA2F7", "theme changes do not leak between windows");
        Check(LogoPixel(reopened.Surface,170,100)==new SkiaSharp.SKColor(255,59,48), "logo returns to the default accent");
        reopened.Close(); window.Close();
    }
}
