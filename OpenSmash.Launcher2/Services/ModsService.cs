using System.Text.Json;
using OpenSmash.Core;

namespace OpenSmash.Launcher2.Services;

/// <summary>A mod of mods\ as tools\os_mods.py status lists it (tools/mods.py's mods.json, with what the scan found).</summary>
internal sealed class ModEntry
{
    public string Name = "", Title = "", Author = "", Category = "", About = "", Online = "", Code = "";
    public string Group = "", Part = "", GroupTitle = "", Variant = "", Thumb = "", GroupThumb = "", Gamebanana = "";
    /// <summary>Its picture on GameBanana (mods.json "image", kept by a GameBanana install): ModArt downloads it.</summary>
    public string Image = "";
    public bool Enabled, Pick, NewSlots, Plugin;
    public int Files, Added, Merged, Skipped, KeptShared;

    /// <summary>The name to show: its title, else its folder.</summary>
    public string Shown => Title.Length > 0 ? Title : Name;
}

/// <summary>A plugin of skyline\plugins: one of the community plugins OpenSmash pins (tools/std_plugins.py), or one
/// dropped there by hand (Source "custom"). Status: "runs" (loaded by the game), "native" (the game does it itself).</summary>
internal sealed record PluginEntry(string Name, string Version, bool Fetched, string Status, string Source);

/// <summary>What tools\os_mods.py status said (or, before it answered, what mods\mods.json says).</summary>
internal sealed class ModStatus
{
    public List<ModEntry> Mods { get; } = new();
    public List<PluginEntry> Plugins { get; } = new();
    /// <summary>Why the game's plugins must be built before mods run ("" when they need not).</summary>
    public string NeedsBuild = "";
    /// <summary>Why mods' replaced plugin files must be refreshed ("" when they need not).</summary>
    public string NeedsRefresh = "";
    /// <summary>HDR's own folders: HDR is a mode of the Play page, not a mod of this list.</summary>
    public HashSet<string> HdrFolders { get; } = new(StringComparer.OrdinalIgnoreCase) { "hdr", "hdr-assets", "hdr-stages", "hdr-motion" };
    /// <summary>From os_mods.py status itself (false: only mods.json was read, so no warnings, plugins or pictures yet).</summary>
    public bool Full;

    static string S(JsonElement e, string key) => e.TryGetProperty(key, out var v)
        ? v.ValueKind switch { JsonValueKind.String => v.GetString() ?? "", JsonValueKind.Number => v.GetRawText(), _ => "" } : "";
    static int I(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.TryGetInt32(out int n) ? n : 0;
    static bool B(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>os_mods.py status's JSON; null when it is not (an error, or not that object).</summary>
    public static ModStatus? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("mods", out var mods) || mods.ValueKind != JsonValueKind.Array)
                return null;
            var status = new ModStatus { Full = true, NeedsBuild = S(root, "needs_build"), NeedsRefresh = S(root, "needs_refresh") };
            if (root.TryGetProperty("hdr", out var hdr) && hdr.ValueKind == JsonValueKind.Object
                && hdr.TryGetProperty("mods", out var hdrMods) && hdrMods.ValueKind == JsonValueKind.Array)
                foreach (var m in hdrMods.EnumerateArray())
                    if (m.GetString() is { Length: > 0 } name) status.HdrFolders.Add(name);
            foreach (var m in mods.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object) continue;
                status.Mods.Add(new ModEntry
                {
                    Name = S(m, "name"), Title = S(m, "title"), Enabled = B(m, "enabled"), Files = I(m, "files"),
                    Author = S(m, "author"), Category = S(m, "category"), About = S(m, "about"), Online = S(m, "online"),
                    Code = S(m, "code"), Group = S(m, "group"), Part = S(m, "part"), GroupTitle = S(m, "group_title"),
                    Variant = S(m, "variant"), Pick = B(m, "pick"), NewSlots = B(m, "new_slots"), Thumb = S(m, "thumb"),
                    GroupThumb = S(m, "group_thumb"), Gamebanana = S(m, "gamebanana"), Image = S(m, "image"),
                    Plugin = m.TryGetProperty("plugins", out var pl) && pl.ValueKind == JsonValueKind.Array && pl.GetArrayLength() > 0
                             || S(m, "code").Length > 0,
                    Added = I(m, "added"), Merged = I(m, "merged"), Skipped = I(m, "skipped"), KeptShared = I(m, "kept_shared"),
                });
            }
            if (root.TryGetProperty("plugins", out var plugins) && plugins.ValueKind == JsonValueKind.Array)
                foreach (var p in plugins.EnumerateArray())
                    status.Plugins.Add(new PluginEntry(S(p, "name"), S(p, "version"), B(p, "fetched"), S(p, "status"), S(p, "source")));
            return status;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>mods\mods.json alone (its order, switches and GameBanana details), for the list before status answers.</summary>
    public static ModStatus? FromIndex(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (!root.TryGetProperty("mods", out var mods) || mods.ValueKind != JsonValueKind.Object) return null;
            var order = new List<string>();
            if (root.TryGetProperty("order", out var ord) && ord.ValueKind == JsonValueKind.Array)
                foreach (var n in ord.EnumerateArray())
                    if (n.GetString() is { Length: > 0 } name && !order.Contains(name)) order.Add(name);
            foreach (var prop in mods.EnumerateObject())
                if (!order.Contains(prop.Name)) order.Add(prop.Name);
            var status = new ModStatus();
            foreach (string name in order)
            {
                if (!mods.TryGetProperty(name, out var m) || m.ValueKind != JsonValueKind.Object) continue;
                status.Mods.Add(new ModEntry
                {
                    Name = name, Title = S(m, "title"), Author = S(m, "author"), Category = S(m, "category"), Gamebanana = S(m, "gamebanana"),
                    Image = S(m, "image"),
                    Enabled = !m.TryGetProperty("enabled", out var on) || on.ValueKind != JsonValueKind.False,
                });
            }
            return status;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}

/// <summary>
/// The Mods page's link to tools\os_mods.py, the mod manager every launcher drives (its header lists the commands):
/// status prints one JSON object; the others print "LOG ..." lines and end with a "RESULT {...}" line. The status of the last
/// answer is kept in build\work\modstatus.json, as the Windows launcher keeps it, so the list shows at once next time
/// (status reads every mod, which takes seconds with many).
/// </summary>
internal sealed class ModsService(string root, PlayService? play)
{
    public const string CodePatches = ":code_patches";   // (tools/os_mods.py CODE: ARCropolis' code patches' switch)

    public string Root { get; } = root;
    public Project? Project { get; } = Tools.Project(root);
    public PlayService? Play { get; } = play;

    public string ModsFolder => Path.Combine(Root, "mods");
    public string PluginsFolder => Path.Combine(Root, "skyline", "plugins");
    string Index => Path.Combine(ModsFolder, "mods.json");

    /// <summary>The folders mods.json had when the launcher started: put there by a launcher (a GameBanana install, Add,
    /// a shared list), so not new. Read before any status run, which also lists folders copied in by hand.</summary>
    public IReadOnlySet<string> IndexedAtStart { get; } = IndexKeys(Path.Combine(root, "mods", "mods.json"));

    static HashSet<string> IndexKeys(string path)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(path)) return keys;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("mods", out var mods)
                && mods.ValueKind == JsonValueKind.Object)
                foreach (var p in mods.EnumerateObject()) keys.Add(p.Name);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return keys;
    }
    string Cache => Path.Combine(Root, "build", "work", "modstatus.json");

    /// <summary>A command of the mod manager runs (one at a time).</summary>
    public bool Busy { get; private set; }
    /// <summary>Busy changed, or the mods did (any thread).</summary>
    public event Action? Changed;
    /// <summary>The last status that did not answer: why ("" when it did).</summary>
    public string LastError { get; private set; } = "";

    int _generation;
    string? _lastJson;
    /// <summary>The last StatusAsync answered what the one before it did (or the saved one, the first time).</summary>
    public bool Unchanged { get; private set; }

    /// <summary>The list to show at once: the saved status when mods.json has not changed since, else mods.json's.</summary>
    public ModStatus? Cached()
    {
        try
        {
            if (File.Exists(Cache) && (!File.Exists(Index) || File.GetLastWriteTimeUtc(Cache) >= File.GetLastWriteTimeUtc(Index))
                && File.ReadAllText(Cache) is var text && ModStatus.Parse(text) is { } saved)
            {
                _lastJson = text;
                return saved;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return ModStatus.FromIndex(Index);
    }

    /// <summary>os_mods.py status. Null when it did not answer (LastError says why) or a newer status was asked for
    /// meanwhile (only the newest answer is shown, so a slow one does not undo a later switch).</summary>
    public async Task<ModStatus?> StatusAsync()
    {
        if (Project is not { } p) { LastError = UiText.T("This folder has no mod manager (tools\\os_mods.py)."); return null; }
        int generation = Interlocked.Increment(ref _generation);
        var (exit, last) = await Tools.RunAsync(p, Tools.Python(p, "os_mods.py", "status"), "os_mods.log");
        if (generation != _generation) return null;
        string json = last.LastOrDefault(l => l.TrimStart().StartsWith('{')) ?? "";
        var status = exit == 0 ? ModStatus.Parse(json) : null;
        if (status == null)
        {
            string error = "";
            try { using var doc = JsonDocument.Parse(json); error = doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() ?? "" : ""; }
            catch (JsonException) { }
            LastError = error.Length > 0 ? error : string.Format(UiText.T("The mod manager did not answer (exit {0})."), exit)
                        + (last.Count > 0 ? "\n" + Tools.Tail(last) : "");
            return null;
        }
        LastError = "";
        // (the same answer as last time: the page keeps its rows, not made again for nothing)
        Unchanged = json == _lastJson;
        _lastJson = json;
        if (Unchanged) return status;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Cache)!);
            File.WriteAllText(Cache, json);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return status;
    }

    /// <summary>Why the mods cannot be changed now ("" when they can): the game runs, a start or HDR is being prepared, or
    /// another change runs.</summary>
    public string WhyNot()
    {
        if (Project == null) return "This folder has no mod manager (tools\\os_mods.py).";
        if (Busy) return "Another change to the mods is running. Wait for it to finish.";
        if (Play is { } play)
        {
            if (play.Busy || play.HdrBusy) return "The game is being prepared. Wait for it to finish.";
            if (play.NotNow() is { Length: > 0 } why) return why;
        }
        else if (Tools.GameRunning(Root)) return "The game is running already. Close it first.";
        return "";
    }

    /// <summary>A command of the mod manager (tools\os_mods.py, or another tools\*.py that answers the same way). Its LOG
    /// lines go to log; its RESULT comes back when it says ok, else its error is thrown (InvalidOperationException).</summary>
    public async Task<JsonElement> RunAsync(string[] args, Action<string>? log = null, string script = "os_mods.py")
    {
        if (Project is not { } p) throw new InvalidOperationException(UiText.T("This folder has no mod manager (tools\\os_mods.py)."));
        _lastJson = null;   // (a change: the next status is shown, whatever it says)
        SetBusy(true);
        try
        {
            var (exit, last) = await Tools.RunAsync(p, Tools.Python(p, script, args), "os_mods.log", line =>
            {
                if (line.StartsWith("LOG ")) log?.Invoke(line[4..].Trim());
            });
            string result = last.LastOrDefault(l => l.StartsWith("RESULT ")) ?? "";
            if (result.Length > 0)
            {
                try
                {
                    using var doc = JsonDocument.Parse(result["RESULT ".Length..]);
                    var r = doc.RootElement;
                    if (r.ValueKind == JsonValueKind.Object)
                    {
                        if (exit == 0 && r.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True) return r.Clone();
                        if (r.TryGetProperty("error", out var error) && error.GetString() is { Length: > 0 } why)
                            throw new InvalidOperationException(why);
                    }
                }
                catch (JsonException) { }
            }
            throw new InvalidOperationException(string.Format(UiText.T("The mod manager did not finish ({0}, exit {1})."), args[0], exit)
                                                + (last.Count > 0 ? "\n" + Tools.Tail(last, 6) : ""));
        }
        finally
        {
            SetBusy(false);
            Play?.ModsChanged();
        }
    }

    void SetBusy(bool busy)
    {
        Busy = busy;
        Changed?.Invoke();
    }

    /// <summary>A RESULT's list of names (install, already, missing...); empty when it has none.</summary>
    public static string[] Names(JsonElement result, string key) =>
        result.ValueKind == JsonValueKind.Object && result.TryGetProperty(key, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : x.GetRawText()).ToArray()
            : [];

    public static string Text(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : ""
            : "";
}
