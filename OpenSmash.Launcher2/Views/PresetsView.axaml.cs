using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace OpenSmash.Launcher2.Views;

public sealed partial class PresetsView : UserControl
{
    public PresetsView()
    {
        InitializeComponent();
        Focusable = true;   // (the field lets go of the focus to the page)
    }

    // A preset's name is written when its field lets go (Enter, or another control); Escape puts the old name back.
    void Name_LostFocus(object? sender, RoutedEventArgs e) => ((sender as Control)?.DataContext as ViewModels.PresetRowViewModel)?.Rename();

    void Name_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape) || sender is not TextBox box || box.DataContext is not ViewModels.PresetRowViewModel row) return;
        if (e.Key == Key.Escape) row.Name = row.Preset.Name;
        row.Rename();
        Focus();
        e.Handled = true;
    }
}
