// What the setup's check found in the folder with the game files (tools/gamefiles.py --json): the game, its update and its DLC as a list
// with marks, and in words only what is wrong and what to do about it. The check runs by itself once a folder is there
// (MainWindow.FileCheck.cs) and its answer stays on the page; "Check files" shows all of it.
using System.Drawing;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    /// <param name="Ok">there and right, not needed there (null), or what stops the build</param>
    sealed record FoundFile(string Label, string Value, string File, bool? Ok);
    const string NeededUpdate = "13.0.5";

    /// <summary>what the check said of these two folders; of any others it says nothing</summary>
    sealed record Verdict(string Game, string Keys, bool Ok, List<FoundFile> Found, string Problem, string Told, bool Shut);
    Verdict? _verdict; (string Game, string Keys) _lookedAt;
    Verdict? VerdictHere => _verdict is { } v && v.Game == _gamePath && v.Keys == _keysPath ? v : null;
    /// <summary>a folder with game files and one with keys are there, and not looked into yet (the window looks: LookAtFiles)</summary>
    public Action? FilesChosen;
    // (an emulator's folder that setup found by itself, and the ones that have no game in them: not proposed again)
    bool _gameFound; readonly HashSet<string> _noGameIn = [];

    /// <summary>the check that ran by itself: its answer goes into the rows, without a box</summary>
    public void KnowFiles(JsonElement result)
    {
        Judge(result);
        if (_gameFound && VerdictHere is { Ok: false, Shut: false } v && !v.Found.Any(f => f is { Label: "Game", Ok: true })) { _noGameIn.Add(_gamePath); _gamePath = ""; _gameFound = false; }
        CheckFolders(); UpdateNativeControls();
    }

    /// <summary>the check found something missing in the folder that is chosen</summary>
    public bool FilesWrong => IsInstaller && VerdictHere is { Ok: false };
    /// <summary>the check could not run this time: what an earlier one said may be over</summary>
    public void ForgetFiles() => _verdict = null;
    public void SayFilesWrong() => SetupNeeds(true);

    void Judge(JsonElement result)
    {
        string problem = Str(result, "problem"); bool ok = result.TryGetProperty("program", out var program) && program.ValueKind == JsonValueKind.Object;
        var found = FoundFiles(Summary(result), ok);
        int Many(string list) => result.TryGetProperty(list, out var all) && all.ValueKind == JsonValueKind.Array ? all.GetArrayLength() : 0;
        bool shut = !ok && Many("contents") == 0 && Many("unread") > 0;   // (not one of the files there could be opened: nothing is known of the folder)
        FoundFile? Row(string label) => found.FirstOrDefault(f => f.Label == label);
        string update = Row("Update")?.Value ?? "", told = "These files can't be used yet"; if (update == "Included") update = NeededUpdate; bool numbered = update != "" && char.IsAsciiDigit(update[0]);
        if (ok) told = !numbered ? "Game files checked and ready" : Row("DLC") is { } dlc ? UiFormat("Game and update {0} found, {1} DLC", update, dlc.Value) : UiFormat("Game and update {0} found, no DLC", update);
        else if (found.Count == 0) told = Summary(result).Any(l => l.StartsWith("None of them is")) ? "The files here are of other games"
            : Many("contents") > 0 ? "The game itself is missing here" : "No game files in this folder";   // (parts of it that are no program: an emulator's folder)
        else if (Row("Game") is { Ok: false }) told = numbered ? UiFormat("Update {0} found, but the game itself is missing", update) : "The game itself is missing here";
        else if (Row("Update") is { Ok: false }) told = numbered ? UiFormat("Update {0} found, but {1} is needed", update, NeededUpdate) : UiFormat("Game found, but the update {0} is missing", NeededUpdate);
        // (something it needs was not found, and there are files that could not be opened: which of them, and why, the check cannot tell)
        if (!ok && Many("unread") > 0)
            if (shut) told = "Unreadable files: damaged, or old keys";
            else if (Row("Game") is not { Ok: true }) told = "Game: missing, damaged, or old keys";
            else if (Row("Update") is { Ok: false }) told = UiFormat("Update {0}: missing, damaged, or old keys", NeededUpdate);
        _verdict = new(_gamePath, _keysPath, ok, found, problem, told, shut);
    }
    static string UiFormat(string text, params object?[] with) => OpenSmash.Launcher.UiLocale.Format(text, with);
    static List<string> Summary(JsonElement result) => result.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.Array ? summary.EnumerateArray().Select(v => v.GetString() ?? "").ToList() : [];

    public void ShowFileCheck(JsonElement result)
    {
        Judge(result); CheckFolders(); var (ok, found, problem) = (_verdict!.Ok, _verdict.Found, _verdict.Problem); var lines = Summary(result);
        if (!ok) _setupSel = "pick:game";
        // (what could not be read is said only when it may be the reason)
        string words = ok && _unconfirmed ? OpenSmash.Core.UnconfirmedFiles.Text : ok ? "Everything the build needs is here." : problem != "" ? char.ToUpperInvariant(problem[0]) + problem[1..] : "No supported game program found";
        string unread = ok ? "" : lines.FirstOrDefault(l => l.Contains("could not be read") || l.Contains("title.keys"))?.Trim('(', ')') ?? "";
        _modal = new Prompt { Title = ok ? "Files ready" : "Check your game files", Body = words, Small = unread, Files = found };
        UpdateNativeControls(); InvalidateVisual();
    }

    // The scan's lines for a person, taken apart: "the game's update: 13.0.5 - <part> in <file> (<how it is kept>)".
    static List<FoundFile> FoundFiles(List<string> lines, bool ok)
    {
        (string Version, string File)? One(string what) => lines.Select(l => Regex.Match(l, "^" + Regex.Escape(what) + @": (.+?) - (.+?)(?: \([^()]*\))?$")).Where(m => m.Success)
            .Select(m => ((string, string)?)(m.Groups[1].Value, m.Groups[2].Value.Split(" in ")[^1])).OrderByDescending(f => f!.Value.Item1 == NeededUpdate).FirstOrDefault();
        var game = One("the game (base)"); var update = One("the game's update"); var dlc = lines.Select(l => Regex.Match(l, @"^DLC: (\d+)")).FirstOrDefault(m => m.Success);
        if (game == null && update == null && dlc == null) return [];
        var rows = new List<FoundFile> { game is { } g ? new("Game", g.Version, g.File, true) : new("Game", ok ? "Included" : "Missing", "", ok) };
        if (update is { } u) rows.Add(new("Update", u.Version, u.File, ok || u.Version == NeededUpdate));
        else if (game?.Version == NeededUpdate || ok) rows.Add(new("Update", "Included", "", true));
        else rows.Add(new("Update", "Missing", "", false));
        if (dlc != null) rows.Add(new("DLC", dlc.Groups[1].Value, "", true));
        return rows;
    }

    const float FoundRow = 46;
    void PaintFoundFiles(Graphics g, List<FoundFile> files, float x, float y, float w)
    {
        float s = _s, h = FoundRow * s, z = 22 * s; y += 14 * s;
        foreach (var f in files)
        {
            Color mark = f.Ok == true ? SetupGreen : SetupRed, line = ArtworkTheme.Fade(OptInk, .22f);
            using (var pen = new Pen(A(line), Math.Max(1, 1.2f * s))) g.DrawLine(pen, x, y + h, x + w, y + h);
            DrawMarkIn(g, f.Ok == true ? "check" : "opt:warn", x, y + (h - z) / 2, z, A(mark));
            float px = 19 * s, vw = NameWidth(f.Value, px), left = x + z + 14 * s, name = NameWidth(f.Label, px);
            PaintName(g, f.Label, left + name / 2, y + h / 2, px, OptInk, 0, Color.Transparent);
            PaintName(g, f.Value, x + w - vw / 2, y + h / 2, px, f.Ok == true ? OptInk : SetupRed, 0, Color.Transparent);
            float from = left + Math.Max(name, 84 * s) + 18 * s, room = x + w - vw - 20 * s - from; var small = FB(15 * s);
            if (f.File != "" && room > 60 * s) ArtworkTheme.Label(g, FolderPath(g, f.File, small, room), small, A(Color.FromArgb(255, 96, 106, 116)), from, y, h);
            y += h;
        }
    }
}
