using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Styling;

namespace OpenSmash;

public sealed partial class MainWindow
{
    void InitializeWindowsChrome()
    {
        if (!OperatingSystem.IsWindows()) return;
        Win32Properties.AddWndProcHookCallback(this, RestoreBeforeActivation);
        // Keep Windows' shell state handling, but draw our own header over the extended client area.
        WindowDecorations = WindowDecorations.Full;
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = 0;
        WindowDecorationsTheme = new ControlTheme(typeof(WindowDrawnDecorations))
        {
            Setters =
            {
                new Setter(WindowDrawnDecorations.TemplateProperty, new EmptyChromeTemplate()),
                new Setter(WindowDrawnDecorations.DefaultTitleBarHeightProperty, 0d),
                new Setter(WindowDrawnDecorations.DefaultFrameThicknessProperty, new Thickness(0)),
                new Setter(WindowDrawnDecorations.DefaultShadowThicknessProperty, new Thickness(0))
            }
        };
    }

    sealed class EmptyChromeTemplate : IWindowDrawnDecorationsTemplate
    {
        public Avalonia.Controls.Templates.TemplateResult<WindowDrawnDecorationsContent> Build() =>
            new(new WindowDrawnDecorationsContent { Overlay = new Panel { Height = 0, IsHitTestVisible = false } }, new NameScope());
        object? ITemplate.Build() => Build().Result;
    }

    IntPtr RestoreBeforeActivation(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Restore before Avalonia moves focus into a window Windows still considers iconic.
        if (message == 0x0006 && (wParam.ToInt64() & 0xFFFF) != 0 && IsIconic(hwnd) && IsWindowEnabled(hwnd))
            ShowWindow(hwnd, 9);
        return IntPtr.Zero;
    }

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool IsWindowEnabled(IntPtr hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool ShowWindow(IntPtr hwnd, int command);

    /// <summary>work that took a while has ended and the window is not in front: its button in the taskbar lights up (Windows)</summary>
    void AskForAttention()
    {
        if (!OperatingSystem.IsWindows() || IsActive || TryGetPlatformHandle() is not { HandleDescriptor: "HWND" } handle) return;
        var flash = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = handle.Handle, Flags = 2 | 12, Count = 3 };   // (FLASHW_TRAY | FLASHW_TIMERNOFG: until it is in front)
        FlashWindowEx(ref flash);
    }
    /// <summary>held by work that a player starts and leaves alone for a while (an update with its build, HDR's download, the game's files
    /// moved): the PC does not go to sleep under it, and its end is told as a build's is, unless it was over in a moment</summary>
    LongWork WorksAlone() => new(this);
    sealed class LongWork(MainWindow window) : IDisposable
    {
        readonly OpenSmash.Core.KeepAwake _awake = new(); readonly long _since = Environment.TickCount64;
        public void Dispose() { _awake.Dispose(); if (!window._closed && Environment.TickCount64 - _since > 30_000) window.AskForAttention(); }
    }
    [StructLayout(LayoutKind.Sequential)] struct FlashInfo { public uint Size; public IntPtr Window; public uint Flags, Count, Timeout; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] static extern bool FlashWindowEx(ref FlashInfo info);

    void MinimizeWindow()
    {
        if (OperatingSystem.IsWindows() && TryGetPlatformHandle() is { HandleDescriptor: "HWND" } handle
            && PostMessage(handle.Handle, 0x0112, new IntPtr(0xF020), IntPtr.Zero)) return;
        WindowState = WindowState.Minimized;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
