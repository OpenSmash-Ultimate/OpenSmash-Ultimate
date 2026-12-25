// Each category of Settings comes back on the row that was used last in it, until the launcher closes; nothing is written down.
// A row that is gone or grey by then: the nearest one.
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    readonly Dictionary<string, (string Key, int At)> _rowLast = [];   // (by the category's name; the place counts for a row that is gone)
    bool _rowReveal;                                                   // (the next frame scrolls to the chosen row)

    void RowUsed(Setting[] visible, int start)
    {
        if (!_warming && !InColumn && _sel >= start && _sel < visible.Length) _rowLast[_settingsTabs[_settingsTab].Name] = (visible[_sel].Key, _sel - start);
    }
    int RowLast(int tab)
    {
        var visible = GetVisibleSettings(); int start = SectionStart(tab), count = _settingsTabs[tab].SettingKeys.Count(SettingVisible);
        if (!_rowLast.TryGetValue(_settingsTabs[tab].Name, out var last)) return RowNear(visible, start, count, start);
        int at = Array.FindIndex(visible, r => r.Key == last.Key);
        return RowNear(visible, start, count, at >= 0 ? at : start + last.At);
    }
    // The row itself, or the nearest that is not grey; of two, the one above, which is what a grey row depends on.
    int RowNear(Setting[] visible, int start, int count, int at) =>
        Enumerable.Range(start, count).Where(i => SettingOn(visible[i])).OrderBy(i => Math.Abs(i - at)).DefaultIfEmpty(start).First();
}
