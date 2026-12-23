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

    /// <summary>Another page was chosen (or the window closes): stop what only matters while the page is seen (the
    /// controller pages let go of the pads here, so the game finds them free).</summary>
    public virtual void OnHidden() { }
}

/// <summary>A whole panel of the Settings page instead of a list of rows: a Manage install tab (Update, Game files,
/// Storage, SSBU Arena) or a screen opened from a row (Button layout, Calibrate sticks). Same pairing by name as a page:
/// ViewModels/FooViewModel.cs goes with Views/FooView.axaml.</summary>
internal abstract class PanelViewModel : PageViewModel
{
    /// <summary>The panel's heading (a tab's panel: the tab's name).</summary>
    public abstract string Title { get; }

    /// <summary>Escape on the panel: true when the panel used it (a capture cancelled); false goes back.</summary>
    public virtual bool Escape() => false;
}
