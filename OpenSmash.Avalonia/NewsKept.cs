using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenSmash.Core;

namespace OpenSmash;

// The last News this launcher got (build/cache/news): the notices file, its posts' pictures, and the mark (ETag) each came with.
// A start shows them at once, with or without a connection, and asks GitHub only whether there is something newer.
sealed class NewsKept
{
    /// <summary>how long a picture is taken as it is: one that is changed under its old name is seen after that</summary>
    static readonly TimeSpan PictureAge = TimeSpan.FromDays(1);

    readonly string _folder, _source;
    readonly Dictionary<string, (string Mark, DateTime At)> _pictures = [];
    public string Json { get; private set; } = "";
    public string Mark { get; private set; } = "";

    NewsKept(string folder, string source) => (_folder, _source) = (folder, source);

    string FileOf(string image) => Path.Combine(_folder, Path.GetFileName(image));
    string List => Path.Combine(_folder, "posts.json");
    string Marks => Path.Combine(_folder, "marks.json");

    /// <param name="folder">null: nothing is kept (no project yet)</param>
    public static NewsKept Open(string? folder, string source)
    {
        var kept = new NewsKept(folder ?? "", source);
        if (kept._folder == "") return kept;
        try
        {
            if (!File.Exists(kept.List) || !File.Exists(kept.Marks)) return kept;
            using var d = JsonDocument.Parse(File.ReadAllBytes(kept.Marks)); var r = d.RootElement;
            string json = File.ReadAllText(kept.List);
            if (r.GetProperty("source").GetString() != source || !Notices.IsFile(json)) return kept;   // (another repository's)
            foreach (var p in r.GetProperty("pictures").EnumerateObject())
                kept._pictures[p.Name] = (p.Value.GetProperty("mark").GetString() ?? "", p.Value.GetProperty("at").GetDateTime());
            (kept.Json, kept.Mark) = (json, r.GetProperty("mark").GetString() ?? "");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { kept._pictures.Clear(); }
        return kept;
    }

    public byte[]? Picture(string image)
    {
        if (_folder == "") return null;
        try { return File.Exists(FileOf(image)) && File.ReadAllBytes(FileOf(image)) is var png && Notices.PngFits(png) ? png : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
    public bool Fresh(string image) => _pictures.TryGetValue(image, out var p) && DateTime.UtcNow - p.At is var age && age >= TimeSpan.Zero && age < PictureAge;
    public string MarkOf(string image) => _pictures.TryGetValue(image, out var p) ? p.Mark : "";

    public void Keep(byte[] json, string mark)
    {
        (Json, Mark) = (Encoding.UTF8.GetString(json), mark);
        Write(List, json); WriteMarks();
    }

    /// <param name="png">null: it is still the one that is kept</param>
    public void KeepPicture(string image, byte[]? png, string mark)
    {
        if (png != null && !Write(FileOf(image), png)) return;
        _pictures[image] = (mark, DateTime.UtcNow); WriteMarks();
    }

    void WriteMarks() => Write(Marks, Encoding.UTF8.GetBytes(new JsonObject
    {
        ["source"] = _source, ["mark"] = Mark,
        ["pictures"] = new JsonObject(_pictures.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)new JsonObject { ["mark"] = p.Value.Mark, ["at"] = p.Value.At }))),
    }.ToJsonString()));

    // (beside its place, then moved there: a launcher that is closed meanwhile leaves no half file)
    bool Write(string file, byte[] bytes)
    {
        if (_folder == "") return false;
        try
        {
            Directory.CreateDirectory(_folder); string half = file + "." + Environment.ProcessId;
            File.WriteAllBytes(half, bytes); File.Move(half, file, true); return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }   // (it is asked for at the next start)
    }
}
