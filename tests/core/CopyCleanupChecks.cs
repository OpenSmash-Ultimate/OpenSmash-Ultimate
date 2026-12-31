// The 14 GB copy of the game's data an older set-up made (OpenSmash.Core CopyCleanup.cs): when the tool is started, and what is said
// before, after, and when the copy stays. The tool itself: tests/test_free_copy.py.
using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using OpenSmash.Core;

static class CopyCleanupChecks
{
    public static void Run(string top, Action<bool, string> check)
    {
        void Is(bool good, string what) => check(good, "the old copy: " + what);
        string root = Path.Combine(top, "old_copy"), modules = Path.Combine(root, "dump", "modules"), state = Path.Combine(root, "dump", CopyCleanup.StateFile);
        string copy = Path.Combine(modules, "base-01006a800016e000.nca");
        string T(string s) => "<" + s + ">";
        foreach (string d in new[] { modules, Path.Combine(root, "config"), Path.Combine(root, "tools") }) Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(root, "tools", CopyCleanup.Tool), "");
        DiskSpace.SetSaving(root, true);
        Is(!CopyCleanup.Wanted(root) && CopyCleanup.About(root, T) == "" && CopyCleanup.TellNow(root, T) == "", "an install without one: nothing is started or said");
        File.WriteAllText(Path.Combine(modules, "my-own.nca"), "x");
        Is(!CopyCleanup.Wanted(root), "nor for a file that is not OpenSmash's");
        File.WriteAllText(copy + ".partial", "x");
        Is(CopyCleanup.Wanted(root) && CopyCleanup.About(root, T) == "", "one cut short is taken away too, with nothing to say");
        File.Delete(copy + ".partial"); File.WriteAllText(copy, "x");
        Is(CopyCleanup.Wanted(root) && CopyCleanup.About(root, T) == T(CopyCleanup.Waits), "with a copy the tool is started, and the row says so");
        DiskSpace.SetSaving(root, false);
        Is(!CopyCleanup.Wanted(root) && CopyCleanup.About(root, T) == T(CopyCleanup.TurnOn), "Save disk space off: never started; the row says what turning it on does");
        DiskSpace.SetSaving(root, true);
        Environment.SetEnvironmentVariable("OPENSMASH_FREE_COPY", "0");
        Is(!CopyCleanup.Wanted(root) && CopyCleanup.About(root, T) == "", "its off switch");
        Environment.SetEnvironmentVariable("OPENSMASH_FREE_COPY", null);
        foreach (var (why, text) in CopyCleanup.Reasons)
        {
            File.WriteAllText(state, "{\"state\": \"kept\", \"why\": \"" + why + "\", \"detail\": \"D:/g\\u00e4mes\"}");
            Is(CopyCleanup.About(root, T) == T(CopyCleanup.Stays) + " " + T(text).Replace("{0}", "D:/g\u00e4mes"), "why it stays: " + why);
        }
        foreach (string odd in new[] { "", "[]", "{", "{\"state\": 1}", "{\"state\": \"kept\", \"why\": \"a later version's\"}", "{\"state\": \"kept\", \"freed\": \"x\"}" })
        {
            File.WriteAllText(state, odd);
            Is(CopyCleanup.About(root, T) == T(CopyCleanup.Waits) && CopyCleanup.TellNow(root, T) == "", "an odd answer says nothing wrong: " + odd);
        }
        File.Delete(copy); File.WriteAllText(state, "{\"state\": \"deleting\"}");
        Is(CopyCleanup.Wanted(root), "one ended while it deleted is finished");
        string done = "{\"state\": \"done\", \"freed\": 14490000000, \"file\": \"C:/Games/Game.xci\"}";
        File.WriteAllText(state, done);
        string now = CopyCleanup.TellNow(root, T);
        Is(now.Contains(T(CopyCleanup.Done).Replace("{0:0.0}", 14.5.ToString("0.0"))) && now.EndsWith("\nC:/Games/Game.xci"), "gone: how much, and the file that must stay: " + now);
        Is(CopyCleanup.TellNow(root, T) == "" && !CopyCleanup.Wanted(root), "once, and no run again");
        File.WriteAllText(state, done.Replace(", \"file\": \"C:/Games/Game.xci\"", ""));
        Is(CopyCleanup.TellNow(root, T) == T(CopyCleanup.DoneAlone).Replace("{0:0.0}", 14.5.ToString("0.0")), "without a file only how much");
        // the tool's words and the launcher's are the same
        string tool = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "tools", CopyCleanup.Tool);
        for (string at = AppContext.BaseDirectory; at != null && !File.Exists(tool); at = Path.GetDirectoryName(at)) tool = Path.Combine(at, "tools", CopyCleanup.Tool);
        string source = File.ReadAllText(tool);
        var words = Regex.Matches(source, @"\b(?:Keep|Kept)\(\s*""(\w+)""").Select(m => m.Groups[1].Value).Distinct().ToArray();
        Is(words.Length > 5 && words.All(CopyCleanup.Reasons.ContainsKey), "every reason of the tool has a sentence: " + string.Join(" ", words.Where(w => !CopyCleanup.Reasons.ContainsKey(w))) + " (" + words.Length + ")");
    }
}
