using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;

namespace OpenSmash.Launcher2.Views;

public sealed partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        // The page itself takes focus when a text row lets go of it, so the row's binding writes.
        Focusable = true;
    }

    // Enter in a text row writes it (the field's binding updates when it loses focus); Escape leaves it as it was.
    void TextBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape) || sender is not TextBox box) return;
        if (e.Key == Key.Escape)
            BindingOperations.GetBindingExpressionBase(box, TextBox.TextProperty)?.UpdateTarget();
        Focus();
        e.Handled = true;
    }
}
