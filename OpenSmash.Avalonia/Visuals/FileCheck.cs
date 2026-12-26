// What "Check files" found in the folder with the game files (tools/gamefiles.py --json): the game, its update and its DLC as a list
// with marks, and in words only what is wrong and what to do about it.
using System.Drawing;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    /// <param name="Ok">there and right, not needed there (null), or what stops the build</param>
    sealed record FoundFile(string Label, string Value, string File, bool? Ok);
    const string NeededUpdate = "13.0.5";

    public void ShowFileCheck(JsonElement result)
    {
        string problem = Str(result, "problem"); bool ok = result.TryGetProperty("program", out var program) && program.ValueKind == JsonValueKind.Object;
        var lines = result.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.Array ? summary.EnumerateArray().Select(v => v.GetString() ?? "").ToList() : [];
        var found = FoundFiles(lines, ok);
        _gameOk = ok;
        _gameStatus = ok ? "Game files checked and ready" : found.Count == 0 ? "No game files in this folder" : found.Any(f => f is { Label: "Game", Ok: false }) ? "The game itself is missing here"
            : found.Any(f => f is { Label: "Update", Ok: false }) ? "Needs the update 13.0.5" : "These files can't be used yet";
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
