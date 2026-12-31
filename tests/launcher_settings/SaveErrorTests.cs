// A settings save that fails is said (it was silent: the change looked kept and was gone at the next start), once until a
// save works again, and a later save that works is not blocked. The failure is made with a folder where display.ini's
// .tmp file would go.
using System.Reflection;
using OpenSmash.Launcher;

static partial class Tests
{
    static void SaveErrorChecks(string repo)
    {
        Directory.CreateDirectory(Path.Combine(repo, "config"));
        File.WriteAllText(Path.Combine(repo, "config", "version.ini"), "version = 1");   // (settings under config\)
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var (form, call, values) = Open(repo);
        using (form)
        {
            call("ReadSettings");
            var shown = new List<string>();
            typeof(LauncherForm).GetField("_showSaveError", flags)!.SetValue(form, (Action<string>)shown.Add);
            var changed = (HashSet<string>)typeof(LauncherForm).GetField("_changed", flags)!.GetValue(form)!;
            string blocker = Path.Combine(repo, "config", "display.ini.tmp");
            Directory.CreateDirectory(blocker);
            values["window"] = "borderless"; changed.Add("window");
            call("PersistSettings");
            Check(shown.Count == 1 && shown[0].Length > 0, "save error: a failed save is said, with the reason");
            values["window"] = "fullscreen";
            call("PersistSettings");
            Check(shown.Count == 1, "save error: said once, not again on the next change while it still fails");
            Directory.Delete(blocker);
            call("PersistSettings");
            Check(shown.Count == 1 && File.ReadAllText(Path.Combine(repo, "config", "display.ini")).Contains("window = fullscreen"), "save error: once the folder is writable the next save works");
            Directory.CreateDirectory(blocker);
            values["window"] = "windowed"; changed.Add("window");   // (the working save cleared what was changed)
            call("PersistSettings");
            Check(shown.Count == 2, "save error: a new failure after a working save is said again");
            Directory.Delete(blocker);
        }
    }
}
