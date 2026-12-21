using OpenSmash;
using OpenSmash.Visuals;

// Colors an earlier version saved (picked by hand, or a named preset) keep showing until the player picks a palette.
static class ThemePersistenceChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); Console.WriteLine("PASS " + message); }
    static void CreateProject(string root)
    {
        Directory.CreateDirectory(Path.Combine(root,"runtime"));
        Directory.CreateDirectory(Path.Combine(root,"tools"));
        Directory.CreateDirectory(Path.Combine(root,"config"));
        File.WriteAllText(Path.Combine(root,"tools","os_mods.py"),"");
        File.WriteAllText(Path.Combine(root,"config","version.ini"),"version = 1");
    }
    static string[] Options(ClassicSurface surface)
    {
        var settings = (Array)typeof(ClassicSurface).GetField("_settings",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(surface)!;
        var row = settings.Cast<object>().Single(s => (string)s.GetType().GetField("Key")!.GetValue(s)! == "theme_preset");
        return (string[])row.GetType().GetField("Values")!.GetValue(row)!;
    }

    public static void Run(string temporary)
    {
        string root=Path.Combine(temporary,"theme-earlier-colors"); CreateProject(root);
        string config=Path.Combine(root,"config","launcher.ini");
        File.WriteAllText(config,"[other]\nkeep = yes\n[theme]\ntheme_accent = #123456\ntheme_background = #112233\ntheme_text = #EEEEDD\npreset = saved%3AMy%20colors\n");
        var window=new MainWindow([],root,enableBackgroundActions:false);
        var surface=window.Surface;
        Check(surface.GetSetting("theme_accent")=="#123456"&&surface.GetSetting("theme_background")=="#112233"&&surface.GetSetting("theme_text")=="#EEEEDD","colors saved by an earlier version stay in use");
        Check(surface.GetSetting("theme_preset")=="custom"&&Options(surface).Last()=="custom","the Theme list names earlier colors as their own last entry");
        surface.ChangeSetting("theme_preset","builtin:Gruvbox");
        Check(surface.GetSetting("theme_accent")=="#FABD2F"&&!Options(surface).Contains("custom"),"choosing a palette replaces earlier colors and drops their entry");
        Check(File.ReadAllText(config).Contains("keep = yes")&&File.ReadAllText(config).Contains("preset = builtin%3AGruvbox"),"the choice is written with unrelated settings kept");
        window.Close();

        string matching=Path.Combine(temporary,"theme-saved-matches-builtin"); CreateProject(matching);
        File.WriteAllText(Path.Combine(matching,"config","launcher.ini"),"[theme]\ntheme_accent = #88C0D0\ntheme_background = #2E3440\ntheme_text = #ECEFF4\npreset = saved%3AMy%20Nord\n");
        var same=new MainWindow([],matching,enableBackgroundActions:false);
        Check(same.Surface.GetSetting("theme_preset")=="builtin:Nord"&&!Options(same.Surface).Contains("custom"),"earlier colors equal to a palette are shown as that palette");
        same.Close();
    }
}
