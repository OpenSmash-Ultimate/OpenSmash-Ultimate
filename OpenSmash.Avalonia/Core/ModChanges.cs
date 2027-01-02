using System.Text.Json;

namespace OpenSmash.Core;

// Project-local acknowledgement: status scans may add folders to mods.json, so that
// index cannot acknowledge an external addition after the first scan.
public sealed class ModChanges(Project project)
{
    string KnownFile => project.PathIn("build", "work", "known_mods.txt");
    public string[] Scan()
    {
        string folder=project.PathIn("mods");
        if(!Directory.Exists(folder))return [];
        var hdr=new HdrInstall(project.Root);   // (HDR's folders are its own, never turned on as mods: tools/os_mods.py refuses it)
        var present=Directory.GetDirectories(folder).Select(Path.GetFileName).OfType<string>()
            .Where(n=>!n.StartsWith('.')&&!hdr.OwnsFolder(n)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var known=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if(File.Exists(KnownFile))known.UnionWith(File.ReadAllLines(KnownFile).Select(n=>n.Trim()).Where(n=>n.Length>0));
        else
        {
            string index=Path.Combine(folder,"mods.json");
            if(File.Exists(index))
            {
                using var doc=JsonDocument.Parse(File.ReadAllText(index));
                if(doc.RootElement.TryGetProperty("mods",out var mods)&&mods.ValueKind==JsonValueKind.Object)
                    known.UnionWith(mods.EnumerateObject().Select(p=>p.Name));
            }
            else known.UnionWith(present); // Existing projects without an index establish a baseline.
        }
        known.IntersectWith(present);
        Save(known);
        return present.Except(known,StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }
    /// <summary>a .zip, .7z or .rar put in the mods folder</summary>
    public bool DownloadsInside()
    {
        string folder=project.PathIn("mods");
        return Directory.Exists(folder)&&Directory.EnumerateFiles(folder).Any(f=>!Path.GetFileName(f).StartsWith('.')&&Path.GetExtension(f).ToLowerInvariant() is ".zip" or ".7z" or ".rar");
    }
    public void Remember(IEnumerable<string> names)
    {
        var known=File.Exists(KnownFile)?File.ReadAllLines(KnownFile).ToHashSet(StringComparer.OrdinalIgnoreCase):new(StringComparer.OrdinalIgnoreCase);
        string[] all=names.ToArray();
        JoinPreset(all.Where(n=>!known.Contains(n)).ToArray());
        known.UnionWith(all);Save(known);
    }
    /// <summary>A mod that just came joins the preset Play starts with: it would be turned off again before it was seen once.</summary>
    void JoinPreset(string[] fresh)
    {
        if(fresh.Length==0)return;
        var presets=LaunchPresets.Load(project.Root);
        if(presets.Find(presets.Default) is not { } preset)return;
        var on=TurnedOn();   // (one of a pack's choices, put in turned off, stays out)
        var join=fresh.Where(n=>on.Contains(n)&&!preset.Mods.Contains(n)).ToArray();
        if(join.Length==0)return;
        preset.Mods.AddRange(join);presets.Save(project.Root);
    }
    HashSet<string> TurnedOn()
    {
        var on=new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var doc=JsonDocument.Parse(File.ReadAllText(project.PathIn("mods","mods.json")));
            if(doc.RootElement.TryGetProperty("mods",out var mods)&&mods.ValueKind==JsonValueKind.Object)
                foreach(var mod in mods.EnumerateObject())
                    if(mod.Value.ValueKind==JsonValueKind.Object&&mod.Value.TryGetProperty("enabled",out var enabled)&&enabled.ValueKind==JsonValueKind.True)on.Add(mod.Name);
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or JsonException){}
        return on;
    }
    void Save(IEnumerable<string> names)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(KnownFile)!);
        string temporary=KnownFile+".tmp";
        File.WriteAllLines(temporary,names.Order(StringComparer.OrdinalIgnoreCase));File.Move(temporary,KnownFile,true);
    }
    public bool HasPlugin(string name)
    {
        string folder=project.PathIn("mods",name);
        return Directory.Exists(folder)&&Directory.EnumerateFiles(folder,"*",SearchOption.AllDirectories)
            .Any(f=>Path.GetExtension(f).Equals(".nro",StringComparison.OrdinalIgnoreCase)&&
                !Path.GetRelativePath(folder,f).Replace('\\','/').StartsWith("prebuilt/",StringComparison.OrdinalIgnoreCase));
    }
}
