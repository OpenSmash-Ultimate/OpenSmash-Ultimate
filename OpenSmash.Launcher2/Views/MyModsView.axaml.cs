using Avalonia.Controls;
using OpenSmash.Launcher2.ViewModels;

namespace OpenSmash.Launcher2.Views;

public sealed partial class MyModsView : UserControl
{
    public MyModsView()
    {
        InitializeComponent();
        // (the list's ScrollViewer is in its template: its ScrollChanged bubbles up to here)
        ModList.AddHandler(ScrollViewer.ScrollChangedEvent, List_ScrollChanged);
    }

    /// <summary>Scrolled down a list longer than the room it has: the page's big title folds away (ModsViewModel.IsCompact);
    /// back at the top, it comes back. (Folding only when the list is long enough that it stays scrolled once the room
    /// grows, so the title does not fold and unfold in turn.)</summary>
    void List_ScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (e.Source is not ScrollViewer list || DataContext is not MyModsViewModel mine) return;
        double room = list.Extent.Height - list.Viewport.Height;
        if (!mine.Page.IsCompact && list.Offset.Y > 24 && room > 240) mine.Page.IsCompact = true;
        else if (mine.Page.IsCompact && list.Offset.Y < 1) mine.Page.IsCompact = false;
    }
}
