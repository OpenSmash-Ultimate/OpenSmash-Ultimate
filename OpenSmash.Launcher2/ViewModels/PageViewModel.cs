using CommunityToolkit.Mvvm.ComponentModel;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>
/// A page of the top bar (Play, Mods, News, Settings). A page is two files with matching names:
/// ViewModels/FooViewModel.cs (a PageViewModel: what the page shows and does) and Views/FooView.axaml (how it looks).
/// ViewLocator.cs pairs them by name, so a new page needs no registration beyond its entry in MainWindowViewModel.Nav.
/// </summary>
internal abstract class PageViewModel : ObservableObject
{
    /// <summary>The page was chosen in the top bar (also at start for the first page): a good time to refresh what it shows.</summary>
    public virtual void OnShown() { }

    /// <summary>The window came back to the front while this page is shown (the game or an editor may have changed files).</summary>
    public virtual void OnWindowActivated() { }
}
