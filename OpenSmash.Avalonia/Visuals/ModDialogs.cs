using OpenSmash.Core;
using OpenSmash.Launcher;

namespace OpenSmash.Visuals;

public sealed partial class ClassicSurface
{
    bool _sharePrompt, _checkModsPrompt;
    string _checkModsText = "";
    List<(string gb, string file, string title)> _checkModsUpdates = [];
    public IReadOnlyList<(string name, string file, string title)> ModUpdates => _checkModsUpdates;
    public void ShowSharePrompt() { _sharePrompt = true; InvalidateVisual(); }
    static string Lines(List<string> all, int most = 5) => string.Join("\n", all.Take(most)) + (all.Count > most ? "\n" + UiLocale.Format("... and {0} more", all.Count - most) : "");
    /// <summary>Files that were not added ("name: why", a line for each): every reason once, with its files under it.</summary>
    public static string NotAddedText(string why)
    {
        var lines = why.Split('\n').Select(line => line.LastIndexOf(": ") is var at and > 0 ? (File: line[..at], Why: line[(at + 2)..]) : (File: "", Why: line)).ToList();
        if (lines.Count == 1 || lines.Any(line => line.File == "")) return why;
        return string.Join("\n\n", lines.GroupBy(line => line.Why).Select(same => same.Key + "\n" + Lines(same.Select(line => line.File).ToList())));
    }
    /// <summary>What Check found, by the mods' names: whose files are replaced by whose, and what has a newer file (null: GameBanana did not say).</summary>
    public string ModCheckText(IEnumerable<(string[] Mods, string Wins)> shared, string[]? newer)
    {
        string Title(string name) => ModByName(name)?.Title ?? name;
        var pairs = shared.SelectMany(file => file.Mods.Where(m => m != file.Wins).Select(m => (file.Wins, Loses: m)))
            .GroupBy(pair => pair).OrderByDescending(pair => pair.Count())
            .Select(pair => UiLocale.Format(pair.Count() is 1 ? "{0} replaces 1 file of {1}." : "{0} replaces {2} files of {1}.", Title(pair.Key.Wins), Title(pair.Key.Loses), pair.Count())).ToList();
        return (pairs.Count == 0 ? UiLocale.Text("No two mods that are on change the same file.")
                : Lines(pairs) + "\n" + UiLocale.Text("If something looks wrong in the game, turn one of them off.")) + "\n\n"
            + (newer == null ? UiLocale.Text("GameBanana did not answer, so updates were not checked.")
                : newer.Length == 0 ? UiLocale.Text("Every GameBanana mod is up to date.")
                : UiLocale.Text("Newer on GameBanana:") + "\n" + Lines(newer.ToList()));
    }

    public void ShowModCheck(string text, List<(string name, string file, string title)> updates)
    { _checkModsText = text; _checkModsUpdates = updates; _checkModsPrompt = true; InvalidateVisual(); }

    /// <param name="turnOff">turns off the mod the crash happened in; null: none was named, or it is off</param>
    /// <param name="off">what that answer says</param>
    /// <param name="again">the same start can be tried again</param>
    public void ShowGameFailure(GameEnd end, Action openLogs, Action? turnOff = null, bool again = false, string off = "Turn off the mod")
    {
        string start = HdrLaunch ? "hdr:play" : "play";
        var told = new Prompt { Title = end.Title, Body = end.Body, Small = end.Small, No = "Close" };
        if (turnOff != null) (told.Yes, told.OnYes, told.Mid, told.OnMid) = (off, turnOff, "Open logs", openLogs);
        else if (again) (told.Yes, told.OnYes, told.Mid, told.OnMid) = ("Play again", () => ActionRequested?.Invoke(start), "Open logs", openLogs);
        else (told.Yes, told.OnYes) = ("Open logs", openLogs);
        // (the launcher can be in front of its game, NewsPageRequest, with a question open there: what waits for the answer would wait for good)
        if (_modal is { Asks: true }) _toldLate.Enqueue(told); else _modal = told;
        UpdateNativeControls(); InvalidateVisual();
    }

    bool ActivateModDialog(string id)
    {
        if (!_sharePrompt && !_checkModsPrompt) return false;
        switch (id)
        {
            case "share_prompt:cancel": _sharePrompt = false; break;
            case "share_prompt:copy": _sharePrompt = false; ActionRequested?.Invoke("mods:copycode"); break;
            case "share_prompt:paste": _sharePrompt = false; ActionRequested?.Invoke("mods:pastecode"); break;
            case "share_prompt:share": _sharePrompt = false; ActionRequested?.Invoke("mods:export"); break;
            case "share_prompt:install": _sharePrompt = false; ActionRequested?.Invoke("mods:import"); break;
            case "check_prompt:close": _checkModsPrompt = false; break;
            case "check_prompt:install": _checkModsPrompt = false; ActionRequested?.Invoke("mods:update"); break;
        }
        InvalidateVisual(); return true;
    }
}
