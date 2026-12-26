using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using OpenSmash.Launcher;

namespace OpenSmash;

// macOS: the bar at the top of the screen. Hide, Quit and their keys come from Avalonia, which without a menu of the program's own puts
// "About Avalonia" above them. Settings (Command+,) stands there, and the window has its Minimize (Command+M) and Close (Command+W).
static class MacMenu
{
    static Action? _settings;
    static NativeMenuItem Item(string text, Key key, Action act)
    {
        var item = new NativeMenuItem { Gesture = new KeyGesture(key, KeyModifiers.Meta) }; item.Click += (_, _) => act();
        Named(item, text); return item;
    }
    // (in the player's language, also when they choose another)
    static void Named(NativeMenuItem item, string text) { item.Header = UiLocale.Text(text); UiLocale.Changed += () => item.Header = UiLocale.Text(text); }

    /// <summary>from App.Initialize: right after it Avalonia hands the menu over, and one that is set later is not looked at</summary>
    public static void ForApp(Application app)
    {
        if (OperatingSystem.IsMacOS()) NativeMenu.SetMenu(app, [Item("Settings", Key.OemComma, () => _settings?.Invoke())]);
    }

    public static void ForWindow(Window window, Action settings, Action minimize)
    {
        if (!OperatingSystem.IsMacOS()) return;
        _settings = settings;
        var menu = new NativeMenuItem { Menu = [Item("Minimize", Key.M, minimize), Item("Close", Key.W, window.Close)] };
        Named(menu, "Window"); NativeMenu.SetMenu(window, [menu]);
    }
}
