using System.Reflection;
using OpenSmash;
using OpenSmash.Core;
using OpenSmash.Visuals;
using SkiaSharp;

static class ThemePresetChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); Console.WriteLine("PASS " + message); }
    static object Row(ClassicSurface surface, string key, out int index)
    {
        var settings = (Array)typeof(ClassicSurface).GetField("_settings",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(surface)!;
        index = Array.FindIndex(settings.Cast<object>().ToArray(),setting => (string)setting.GetType().GetField("Key")!.GetValue(setting)! == key);
        return index < 0 ? null! : settings.GetValue(index)!;
    }
    static string[] Options(ClassicSurface surface) => (string[])Row(surface,"theme_preset",out _).GetType().GetField("Values")!.GetValue(Row(surface,"theme_preset",out _))!;

    public static void Run(string temporary)
    {
        string root = Path.Combine(temporary, "preset-checks");
        Directory.CreateDirectory(Path.Combine(root,"tools"));
        Directory.CreateDirectory(Path.Combine(root,"runtime"));
        File.WriteAllText(Path.Combine(root,"tools","os_mods.py"), "");
        var builtIns = ThemePresets.BuiltIns();
        Check(builtIns.Length >= 3 && builtIns.All(p => p.IsValid) && builtIns[0].Name == "OpenSmash", "the built-in palettes are valid and OpenSmash comes first");
        File.WriteAllText(Path.Combine(root,"launcher.ini"),"[other]\nkeep = yes\n");
        var window = new MainWindow([],root,enableBackgroundActions:false);
        window.Show();
        var surface = window.Surface;
        var icon = window.Icon;
        foreach (string gone in new[] { "theme_accent", "theme_background", "theme_text", "theme_save", "theme_reset" })
        { Row(surface,gone,out int at); Check(at < 0, gone + " is no longer a row of Settings > Theme"); }
        var options = Options(surface);
        Check(options.SequenceEqual(builtIns.Select(p => "builtin:" + p.Name)), "the Theme list holds exactly the built-in palettes");
        Row(surface,"theme_preset",out int presetIndex);
        surface.Activate("set:" + presetIndex + ":opt:" + Array.IndexOf(options,"builtin:Nord"));
        Check(surface.GetSetting("theme_accent")=="#88C0D0" && surface.GetSetting("theme_background")=="#2E3440" && surface.GetSetting("theme_text")=="#ECEFF4", "choosing a palette updates all three colors");
        Check(surface.GetSetting("theme_preset")=="builtin:Nord", "the Theme list tracks the selected palette");
        Check(window.Icon != null && !ReferenceEquals(window.Icon,icon), "running window icon updates with the palette");
        byte[] bytes = (byte[])typeof(ClassicSurface).GetMethod("MakeThemeIcon",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(surface,null)!;
        using (var reader = new BinaryReader(new MemoryStream(bytes)))
        {
            Check(reader.ReadUInt16()==0 && reader.ReadUInt16()==1 && reader.ReadUInt16()==6, "Windows icon contains six resolutions");
            reader.BaseStream.Position=6+5*16+8;
            int length=reader.ReadInt32(), offset=reader.ReadInt32();
            using var bitmap = SKBitmap.Decode(bytes.AsSpan(offset,length).ToArray());
            Check(bitmap.Width==256 && bitmap.GetPixel(85,50)==new SKColor(0x88,0xC0,0xD0), "Windows icon pixels use the themed logo accent");
        }
        string config = Path.Combine(root,"launcher.ini");
        Check(File.ReadAllText(config).Contains("keep = yes") && File.Exists(config+".theme-backup"), "applying a palette preserves unrelated settings and backs up the previous config");
        surface.ChangeSetting("theme_preset","builtin:Dracula");
        var reopened = new MainWindow([],root,enableBackgroundActions:false);
        reopened.Show();
        Check(reopened.Surface.GetSetting("theme_preset")=="builtin:Dracula" && reopened.Icon != null, "palette and window icon restore on reopening");
        reopened.Close(); window.Close();
    }
}
