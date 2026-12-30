using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;

namespace OpenSmash.Visuals;

/// <summary>Browse mods' web view. As the launcher's window comes to the front again, the web view passes the keyboard on to the
/// system's browser, and that can say no (0x80070718 "Not enough quota", "Class not registered"). The package passes over two
/// such answers only, and this one comes out in the window's own procedure, where nobody can catch it: the launcher closed.
/// Now the page stays as it is, and takes the keyboard again with the next click on it.</summary>
sealed class BrowseView : NativeWebView
{
    protected override Type StyleKeyOverride => typeof(NativeWebView);

    internal Action? PassingFocus;   // (tests/desktop: what the system's browser answers)

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        try { base.OnGotFocus(e); PassingFocus?.Invoke(); }
        catch (Exception error) when (error is COMException or ArgumentException or InvalidOperationException or InvalidCastException)
        {
            System.Diagnostics.Trace.WriteLine(error);
        }
    }
}
