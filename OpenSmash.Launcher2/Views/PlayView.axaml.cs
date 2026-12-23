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

    // (the server picker: the pings again when it opens, if they're old; a choice closes it)
    void Servers_Opened(object? sender, System.EventArgs e)
    {
        if (DataContext is ViewModels.PlayViewModel model) model.ServersOpened();
    }

    // (closed after the click: a Button runs its Command after its Click handlers, and a list closed in one runs none)
    void PresetChoice_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() => PresetPicker.Flyout?.Hide());

    void ServerChoice_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() => ServerPicker.Flyout?.Hide());
}
