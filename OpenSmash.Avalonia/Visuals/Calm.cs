// Less motion, for players who asked their system for it (it makes some people sick): pages change at once, nothing floats, breathes,
// blinks or runs past, and the panels stand still. Sounds, colours, bars that fill and the turning ring of work under way stay.
// Windows: Settings > Accessibility > Visual effects > Animation effects. macOS: Accessibility > Display > Reduce motion. Linux: GNOME's
// Reduce animation, KDE's animation speed at its fastest. OPENSMASH_MOTION=less or full goes before all of them.
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Threading;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    bool _calm;
    internal bool Calm { get => _calm; set { if (_calm == value) return; _calm = value; InvalidateVisual(); } }

    /// <summary>asked again each time the window is come back to: that is when it can have changed</summary>
    internal void FollowSystemMotion()
    {
        // (Linux starts a program to ask: beside the window. The others answer at once, before the opening moves)
        if (OperatingSystem.IsLinux()) Task.Run(() => { bool less = SystemMotion.Less(); Dispatcher.UIThread.Post(() => Calm = less); });
        else Calm = SystemMotion.Less();
    }

    // What came in, opened or moved over just now has long been there.
    void HoldStill()
    {
        if (!_calm) return;
        double then = Now - 2; _lead = 0;
        Past(ref _viewAt); Past(ref _settingsPageAt); Past(ref _playOpenAt); Past(ref _newsAt); Past(ref _newsCameAt); Past(ref _newsOpenAt);
        Past(ref _modGapAt); Past(ref _modShowAt); Past(ref _presetGoneAt); Past(ref _presetOutAt); Past(ref _sideAt);
        void Past(ref double at) { if (at > then) at = then; }
    }
}

static class SystemMotion
{
    /// <summary>true if the player has asked the system for less motion; false where that can't be told</summary>
    internal static bool Less()
    {
        switch (Environment.GetEnvironmentVariable("OPENSMASH_MOTION")) { case "less": return true; case "full": return false; }
        try
        {
            if (OperatingSystem.IsWindows()) return SystemParametersInfoW(0x1042, 0, out int animated, 0) && animated == 0;   // (SPI_GETCLIENTAREAANIMATION)
            if (OperatingSystem.IsMacOS()) return Says(Send(objc_getClass("NSWorkspace"), sel_registerName("sharedWorkspace")), sel_registerName("accessibilityDisplayShouldReduceMotion")) != 0;
            if (OperatingSystem.IsLinux()) return Plasma() ?? Gnome();
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        return false;
    }

    static bool Desktop(string name) => (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "").Contains(name, StringComparison.OrdinalIgnoreCase);

    static bool? Plasma()
    {
        if (!Desktop("KDE")) return null;
        string home = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } set ? set : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"), file = Path.Combine(home, "kdeglobals");
        return File.Exists(file) && PlasmaStill(File.ReadLines(file));
    }
    internal static bool PlasmaStill(IEnumerable<string> lines)
    {
        string part = "";
        foreach (string line in lines.Select(l => l.Trim()))
            if (line.StartsWith('[')) part = line;
            else if (part == "[KDE]" && line.StartsWith("AnimationDurationFactor=")) return double.TryParse(line[(line.IndexOf('=') + 1)..], System.Globalization.CultureInfo.InvariantCulture, out double much) && much == 0;
        return false;
    }

    static bool Gnome()
    {
        using var ask = Process.Start(new ProcessStartInfo("gsettings", "get org.gnome.desktop.interface enable-animations") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false });
        if (ask == null) return false;
        if (!ask.WaitForExit(2000)) { ask.Kill(); return false; }
        return ask.StandardOutput.ReadToEnd().Trim() == "false";
    }

    [DllImport("user32", SetLastError = true)] static extern bool SystemParametersInfoW(uint action, uint size, out int value, uint change);
    const string ObjC = "/usr/lib/libobjc.dylib";
    [DllImport(ObjC)] static extern nint objc_getClass(string name);
    [DllImport(ObjC)] static extern nint sel_registerName(string name);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern nint Send(nint to, nint what);
    [DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern byte Says(nint to, nint what);
}
