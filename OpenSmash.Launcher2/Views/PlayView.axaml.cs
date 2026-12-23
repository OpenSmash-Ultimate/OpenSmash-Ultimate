using Avalonia.Controls;
using Avalonia.Input;

namespace OpenSmash.Launcher2.Views;

public sealed partial class PlayView : UserControl
{
    public PlayView()
    {
        InitializeComponent();
        // (Escape closes the private room or the Yuzu room panel)
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !e.Handled && DataContext is ViewModels.PlayViewModel model && model.Escape()) e.Handled = true;
        };
    }
}
