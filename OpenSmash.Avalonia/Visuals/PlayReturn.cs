// Back from a page that one of Play's menus opened: to that menu, on the choice that led there. The page's own steps back (out of a
// search, out of a preset's mods) come first, and going elsewhere by the top bar forgets the way.
using Avalonia.Input;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    sealed record PlayWay(string Menu, string Choice, string View, int Tab);
    PlayWay? _playWay;

    void OpenFromPlay(string menu, string choice, string view, Action open)
    {
        open();
        _playWay = new(menu, choice, view, _settingsTab);
    }
    // A page and those under it: while one of them is shown the way back is kept.
    static string PartOf(string view) => view switch { ModsHome or "presets" or "mods_browser" or "setup_modding" or DownloadsPage => "mods", "rooms" => "settings", "replay" => "profile", _ => view };
    string SectionOf(string view) => view == ProgressPage ? PartOf(_progressParent) : PartOf(view);
    void ForgetPlayWay(string view) { if (_playWay != null && SectionOf(view) != SectionOf(_playWay.View)) _playWay = null; }

    // Where back leads now. In Settings only from the category that was opened, or from the list of categories.
    bool LeadsToPlay => _playWay is { } way && !IsInstaller && !HasPrompt && way.View == _view && (_view != "settings" || InColumn || !_settingsOpen || way.Tab == _settingsTab);
    bool BackToPlay()
    {
        if (!LeadsToPlay) return false;
        var way = _playWay!;
        Navigate("play");
        if (RankedShown) ActionRequested?.Invoke("arena:look");   // (its settings may have moved or removed it: MainWindow.Arena.cs)
        if (MenuOf(way.Menu, PlayMenus()) != null)
        {   // (straight to the menu, without the flight)
            OpenPlayMenu(way.Menu); _playOpenAt = Now - FlyIn; _keys = true;
            _sel = Math.Max(0, Array.IndexOf(PlayChoices, way.Choice));
        }
        InvalidateVisual();
        return true;
    }
    void GoBack()
    {
        if (BackToPlay()) return;
        bool restorePlay = _view == ProgressPage && _progressParent == "play" && _progressPlayOpen != "";
        Navigate(ParentView);
        if (restorePlay) RestoreProgressPlayMenu();
    }
}
