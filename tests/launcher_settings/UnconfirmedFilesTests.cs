// Game files an update left unconfirmed (OpenSmash.Core UnconfirmedFiles): the setup window says it once after an install that
// worked, and under the buttons of its page for as long as it is so. A made-up tools\install_opensmash.ps1 stands in for the
// installer. LAUNCHER_TEST_PLAY_SHOTS=<folder>: pictures of both.
using System.Reflection;
using OpenSmash.Core;
using OpenSmash.Launcher;

static partial class Tests
{
    static void UnconfirmedFilesChecks(string repo)
    {
        Directory.CreateDirectory(Path.Combine(repo, "tools"));
        string stub = Path.Combine(repo, "tools", "install_opensmash.ps1"), list = Path.Combine(repo, "dump", "modules", "romfs.unverified.txt");
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(InstallerForm);
        // (one install: the stub leaves this list, or none, and ends with that code) the title of the message shown, "" none
        string Install(string text, int code, string? shot)
        {
            File.WriteAllText(stub, "New-Item -ItemType Directory -Force \"$PSScriptRoot\\..\\dump\\modules\" | Out-Null\r\n"
                + (text == "" ? "" : "Set-Content -Path \"$PSScriptRoot\\..\\dump\\modules\\romfs.unverified.txt\" -Value '" + text + "'\r\n") + "exit " + code + "\r\n");
            using var form = new InstallerForm(repo, repo);
            _ = form.Handle;
            type.GetMethod("RunJob", flags)!.Invoke(form, new object[] { "install", false, "powershell.exe",
                new List<string> { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", stub } });
            var tick = type.GetMethod("OnTick", flags)!;
            var until = DateTime.UtcNow.AddSeconds(60);
            while ((bool)type.GetField("_running", flags)!.GetValue(form)! && DateTime.UtcNow < until) { tick.Invoke(form, null); Application.DoEvents(); Thread.Sleep(20); }
            object? modal = type.GetField("_modal", flags)!.GetValue(form);
            string title = modal == null ? "" : (string)modal.GetType().GetField("Title")!.GetValue(modal)!;
            string? folder = Environment.GetEnvironmentVariable("LAUNCHER_TEST_PLAY_SHOTS");
            if (shot != null && !string.IsNullOrEmpty(folder))
            {
                Directory.CreateDirectory(folder);
                form.ClientSize = new System.Drawing.Size(1280, 720);
                void Shot(string name)
                {
                    form.Invalidate();
                    using var bmp = new System.Drawing.Bitmap(1280, 720);
                    form.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, 1280, 720));
                    bmp.Save(Path.Combine(folder, name + ".png"));
                }
                Shot(shot + "-told");
                type.GetField("_modal", flags)!.SetValue(form, null);
                type.GetField("_view", flags)!.SetValue(form, "setup");
                Shot(shot + "-page");
            }
            return title;
        }
        const string two = "613780 0x257650000`n9 0x24000";
        string? reports = Environment.GetEnvironmentVariable("OPENSMASH_SETUP_REPORTS");
        Environment.SetEnvironmentVariable("OPENSMASH_SETUP_REPORTS", "0");   // (the stop below is not one to report)
        try
        {
            Check(Install("", 0, null) == "", "unconfirmed files: nothing said when all are confirmed");
            Check(Install(two, 3, null) != UnconfirmedFiles.Title, "unconfirmed files: not said over an install that stopped");
            Check(Install(two, 0, "installer-unconfirmed") == UnconfirmedFiles.Title, "unconfirmed files: said after the install");
            Check(Install(two, 0, null) == "", "unconfirmed files: said once");
            using var form = new InstallerForm(repo, repo);
            Check((bool)type.GetField("_unconfirmed", flags)!.GetValue(form)!, "unconfirmed files: on the page the next time too");
            File.Delete(list);
            using var after = new InstallerForm(repo, repo);
            Check(!(bool)type.GetField("_unconfirmed", flags)!.GetValue(after)!, "unconfirmed files: gone from the page once confirmed");
        }
        finally { Environment.SetEnvironmentVariable("OPENSMASH_SETUP_REPORTS", reports); }
    }
}
