// The order of the Mods page's list: as installed, by name, by kind, or the ones with a plugin first. Kept in launcher.ini
// ([mods] sort).
#nullable disable
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    static readonly string[] ModSortKeys = ["date_installed", "name", "type", "plugin_built_in"],
        ModSortNames = ["Sort: installed", "Sort: name", "Sort: type", "Sort: plugins first"], ModSortKinds = ["moves", "skins", "stages", "audio", "ui", "effects"];
    int _modSort = -1; string _modSortOf = "";
    int ModSort
    {
        get
        {
            if (Project == null) return 0;
            if (_modSort >= 0 && _modSortOf == Project.Root) return _modSort;
            _modSortOf = Project.Root; _modSort = 0;
            try { _modSort = Math.Max(0, Array.IndexOf(ModSortKeys, (IniValue(Project.ConfigFile("launcher.ini"), "mods", "sort") ?? "").Trim().ToLowerInvariant())); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            return _modSort;
        }
    }
    string ModSortWords => ModSortNames[ModSort];
    void ModSortNext()
    {
        if (Project == null) return;
        _modSort = (ModSort + 1) % ModSortKeys.Length;
        try { SetIni(Project.ConfigFile("launcher.ini"), "mods", "sort", ModSortKeys[_modSort]); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }   // (then for this time only)
        BuildModLines(); _modScroll = 0; InvalidateVisual();
    }
    // (a pack's parts go where its first part does; what is equal keeps the order it was installed in; ARCropolis' code patches stay first)
    IEnumerable<ModInfo> ModsInOrder()
    {
        if (ModSort == 0) return _mods;
        var patches = _mods.Where(m => m.Name.StartsWith(':')); var rest = _mods.Where(m => !m.Name.StartsWith(':'));
        static int Kind(ModInfo m) { int at = Array.IndexOf(ModSortKinds, KindOf(m)); return at < 0 ? ModSortKinds.Length : at; }
        return patches.Concat(ModSort switch
        {
            1 => rest.OrderBy(m => string.IsNullOrEmpty(m.GroupTitle) ? string.IsNullOrEmpty(m.Title) ? m.Name : m.Title : m.GroupTitle, StringComparer.CurrentCultureIgnoreCase),
            2 => rest.OrderBy(Kind),
            _ => rest.OrderBy(m => m.Plugin || !string.IsNullOrEmpty(m.Code) ? 0 : 1),
        });
    }
}
