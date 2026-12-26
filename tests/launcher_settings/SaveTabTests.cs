// (0.6.0) Settings > Save: "Complete save" and "Unlock all fighters" (OpenSmash.Core CompleteSave.cs), both on by default,
// each its own file (config\complete_save.txt, config\unlock_fighters.txt), written when changed and read back.
using System.Reflection;
using OpenSmash.Launcher;

static partial class Tests
{
    static void SaveTabChecks(string repo)
    {
        Directory.CreateDirectory(repo);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var (form, call, values) = Open(repo);
        using (form)
        {
            call("ReadSettings");
            Check(values["complete_save"] == "on" && values["unlock_fighters"] == "on", "save tab: complete save and unlock all fighters on by default");
            var tabs = (System.Collections.IEnumerable)typeof(LauncherForm).GetField("_settingsTabs", flags)!.GetValue(form)!;
            var save = tabs.Cast<object>().First(t => (string)t.GetType().GetField("Name")!.GetValue(t)! == "Game");   // (the Save tab's rows, on Game since the five tabs)
            var keys = (string[])save.GetType().GetField("SettingKeys")!.GetValue(save)!;
            Check(keys.Contains("complete_save") && Array.IndexOf(keys, "unlock_fighters") == Array.IndexOf(keys, "complete_save") + 1, "save rows: on the Game tab, Complete save, then Unlock all fighters");
            values["complete_save"] = "off";
            var changed = (HashSet<string>)typeof(LauncherForm).GetField("_changed", flags)!.GetValue(form)!;
            changed.Add("complete_save");
            call("PersistSettings");
            Check(!OpenSmash.Core.CompleteSave.SettingOn(repo) && OpenSmash.Core.CompleteSave.UnlockSettingOn(repo)
                  && !File.Exists(Path.Combine(repo, "config", OpenSmash.Core.CompleteSave.UnlockSettingFile)),
                  "save tab: complete save off written, unlock all fighters left on (independent)");
            values["unlock_fighters"] = "off";
            changed.Add("unlock_fighters");
            call("PersistSettings");
            Check(File.ReadAllText(Path.Combine(repo, "config", "unlock_fighters.txt")).Trim() == "off" && !OpenSmash.Core.CompleteSave.UnlockSettingOn(repo),
                  "save tab: unlock all fighters off written to config\\unlock_fighters.txt");
        }
        var (form2, call2, values2) = Open(repo);
        using (form2)
        {
            call2("ReadSettings");
            Check(values2["complete_save"] == "off" && values2["unlock_fighters"] == "off", "save tab: both read back");
        }
        File.Delete(Path.Combine(repo, "config", "complete_save.txt"));
        File.Delete(Path.Combine(repo, "config", "unlock_fighters.txt"));
    }
}
