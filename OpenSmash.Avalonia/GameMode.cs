namespace OpenSmash;

/// <summary>Steam's Gaming Mode on a handheld (gamescope): one window at a time fills the screen, there is no desktop round it to size a
/// window or to show the system's file window beside it. gamescope says so itself to what runs in it (the names tools/weblauncher
/// goes by too; not Steam's own SteamGamepadUI, which Big Picture on a desktop has as well).</summary>
static class GameMode
{
    internal static bool On = OperatingSystem.IsLinux() && Says(Environment.GetEnvironmentVariable);
    internal static bool Says(Func<string, string?> variable) => !string.IsNullOrEmpty(variable("GAMESCOPE_WAYLAND_DISPLAY")) || string.Equals(variable("XDG_CURRENT_DESKTOP"), "gamescope", StringComparison.OrdinalIgnoreCase);
}
