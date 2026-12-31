// The player's update file read in place: said before an install and after it (InstallerForm), and Settings > Storage's row with
// MAKE MY OWN COPY (LauncherForm.GameSource.cs). A made-up tools\install_opensmash.ps1 stands in for the installer.
using System.Reflection;
using OpenSmash.Core;
using OpenSmash.Launcher;

static partial class Tests
{
    static void OwnCopyInstallerChecks(string repo)
    {
        Directory.CreateDirectory(Path.Combine(repo, "tools"));
        File.WriteAllText(Path.Combine(repo, "tools", "install_opensmash.ps1"), "exit 0\r\n");
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(InstallerForm);
        using var form = new InstallerForm(repo, repo);
        _ = form.Handle;
        object? Modal() => type.GetField("_modal", flags)!.GetValue(form);
        string Title() => Modal() is { } m ? (string)m.GetType().GetField("Title")!.GetValue(m)! : "";
        void Shot(string name)
        {
            string? folder = Environment.GetEnvironmentVariable("LAUNCHER_TEST_PLAY_SHOTS");
            if (string.IsNullOrEmpty(folder)) return;
            Directory.CreateDirectory(folder);
            form.ClientSize = new System.Drawing.Size(1280, 720);
            form.Invalidate();
            using var bmp = new System.Drawing.Bitmap(1280, 720);
            form.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, 1280, 720));
            bmp.Save(Path.Combine(folder, name + ".png"));
        }
        // (the page's own checks of the folders are not what is looked at here: the question itself)
        string source = File.ReadAllText(Path.Combine(Root(), "OpenSmash.Launcher", "InstallerForm.cs"));
        int asked = source.IndexOf("GameSource.WillKeep(_repo)"), runs = source.IndexOf("RunJob(\"install\", dry, \"powershell.exe\"");
        Check(asked > 0 && runs > asked, "own copy: the player is told to keep the files before the install runs");
        type.GetMethod("Confirm", flags)!.Invoke(form, new object?[] { GameSource.KeepTitle, UiLocale.Text(GameSource.KeepBefore), "INSTALL", (Action)(() => { }), null });
        Shot("installer-keep-before");
        type.GetField("_modal", flags)!.SetValue(form, null);
        OwnCopyChecks.MakeInstall(repo, Path.Combine(repo, "games"));
        for (int i = 0; i < 2; i++)
        {
            type.GetMethod("RunJob", flags)!.Invoke(form, new object[] { "install", false, "powershell.exe",
                new List<string> { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(repo, "tools", "install_opensmash.ps1") } });
            var until = DateTime.UtcNow.AddSeconds(60);
            while ((bool)type.GetField("_running", flags)!.GetValue(form)! && DateTime.UtcNow < until) { type.GetMethod("OnTick", flags)!.Invoke(form, null); Application.DoEvents(); Thread.Sleep(20); }
            Check(Title() == (i == 0 ? GameSource.KeepTitle : ""), "own copy: after the install the files are named, once: " + Title());
            if (i == 0) Shot("installer-keep-after");
            type.GetField("_modal", flags)!.SetValue(form, null);
        }
    }

    static string Root()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "OpenSmash.Launcher", "InstallerForm.cs"))) return d.FullName;
        throw new DirectoryNotFoundException("the source tree");
    }

    static void OwnCopyRowChecks(object form, string repo, Action<string, string> shot)
    {
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(LauncherForm);
        List<(string Id, System.Drawing.RectangleF R)> Hits(string name)
        {
            type.GetField("_saveReadAt", flags)!.SetValue(form, double.NegativeInfinity);
            shot(name, "settings");
            return ((System.Collections.IList)type.GetField("_hits", flags)!.GetValue(form)!).Cast<object>().Select(h =>
            {
                var ht = h.GetType();
                float F(string n) => (float)(ht.GetField(n)?.GetValue(h) ?? ht.GetProperty(n)!.GetValue(h)!);
                return ((string)(ht.GetField("Id")?.GetValue(h) ?? ht.GetProperty("Id")!.GetValue(h)!), new System.Drawing.RectangleF(F("X"), F("Y"), F("W"), F("H")));
            }).Where(h => h.Item1.StartsWith("storage:")).ToList();
        }
        string modules = Path.Combine(repo, "dump", "modules");
        if (File.Exists(Path.Combine(modules, "romfs.cfg"))) throw new InvalidOperationException("the test's tree has data already");
        Check(!Hits("settings-storage-again.png").Any(h => h.Id == "storage:own_copy"), "own copy: no row while no update file is read");
        OwnCopyChecks.MakeInstall(repo, Path.Combine(repo, "games of the own copy test"));
        string language = UiLocale.Preference;
        foreach (string code in new[] { "en", "de", "fr", "ja" })
        {
            UiLocale.Select(code);
            var hits = Hits("settings-own-copy-" + code + ".png");
            Check(hits.Any(h => h.Id == "storage:own_copy"), "own copy: the row and its button, " + code);
            for (int i = 0; i < hits.Count; i++)
                for (int j = i + 1; j < hits.Count; j++)
                    Check(!hits[i].R.IntersectsWith(hits[j].R), $"own copy, {code}: {hits[i].Id} and {hits[j].Id} do not overlap");
        }
        UiLocale.Select(language);
        foreach (string n in new[] { "romfs.cfg", "romfs.crypt", "romfs_inplace_00000001.layers" }) File.Delete(Path.Combine(modules, n));
    }
}
