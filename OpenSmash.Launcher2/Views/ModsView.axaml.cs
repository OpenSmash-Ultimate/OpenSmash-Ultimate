using Avalonia.Controls;
using Avalonia.Input;

namespace OpenSmash.Launcher2.Views;

public sealed partial class ModsView : UserControl
{
    public ModsView()
    {
        InitializeComponent();
        Focusable = true;
        // (Escape: GameBanana back to the list)
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !e.Handled && DataContext is ViewModels.ModsViewModel model && model.Escape()) e.Handled = true;
        };
    }
}
