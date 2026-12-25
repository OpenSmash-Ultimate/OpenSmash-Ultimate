// While the game has the PC. The launcher's window is hidden then, and a hidden window is never drawn: what the graphics card held for
// it stayed there, the web view of Browse mods kept its own processes, and controllers were still looked for four times a second. All
// of that goes before the game needs it, and is made again when the launcher comes back.
using System.Runtime.InteropServices;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    /// <summary>just before the window hides: the card gives back every picture. Only a drawn frame can do that, so the starting screen is
    /// drawn once more without them, and stays in the window for the way back</summary>
    internal async Task LetGoOfCard()
    {
        if (!WindowFrame.OnCard || !_animating || FrozenTime != null) return;
        // (two frames: what the one before showed is only free once the next one is there)
        for (int i = 0; i < 2; i++)
        {
            var drawn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); Action done = () => drawn.TrySetResult();
            CardPictures.Resting = done; CardPictures.Settle(-1, _ => false);
            base.InvalidateVisual(); await Task.WhenAny(drawn.Task, Task.Delay(250));
            if (CardPictures.Resting != done) return;   // (back already)
        }
    }

    /// <summary>the window is hidden: nothing is painted, no controller is read, and memory goes back to the system</summary>
    internal void RestBehindGame()
    {
        _menuTimer?.Stop(); DropMenuPads(); CloseMarketplace(); DropPictures();   // (Marketplace.cs)
        if (FrozenTime != null) return;
        Task.Run(() =>
        {
            try
            {
                if (OperatingSystem.IsLinux()) malloc_trim(0);
                // (what the launcher needs again comes back by itself, page by page)
                else if (OperatingSystem.IsWindows()) SetProcessWorkingSetSize(-1, -1, -1);
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        });
    }
    [DllImport("kernel32.dll", ExactSpelling = true)] static extern bool SetProcessWorkingSetSize(nint process, nint least, nint most);   // (-1: this process)

    bool _mouseRests;   // (a window that hides forgets where the mouse was, and is told of it as of a move when it shows again)

    // Where the mouse lay when the launcher was started. Its window opens under it and is told of it as of a move, and Play then began on
    // the panel that lay there instead of the one played last. (Windows only: elsewhere where it is isn't known before it moves.)
    Avalonia.PixelPoint? _mouseStarts = OperatingSystem.IsWindows() && GetCursorPos(out var at) ? new(at.X, at.Y) : null;
    [StructLayout(LayoutKind.Sequential)] struct MousePlace { public int X, Y; }
    [DllImport("user32.dll", ExactSpelling = true)] static extern bool GetCursorPos(out MousePlace at);

    /// <summary>just before the window shows again</summary>
    internal void BackInSight()
    {
        CardPictures.Resting = null;
        _mouseRests = _keys || _used == UsedLast.Pad;
        if (_menuTimer is { IsEnabled: false } timer) { timer.Interval = TimeSpan.FromMilliseconds(16); timer.Start(); }
        if (_view == "mods_browser") EnsureMarketplace();
    }
}
