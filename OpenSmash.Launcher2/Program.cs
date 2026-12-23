using Avalonia;

namespace OpenSmash.Launcher2;

internal static class Program
{
    internal static LaunchOptions Options { get; private set; } = new();

    [STAThread]
    public static void Main(string[] args)
    {
        Options = LaunchOptions.Parse(args);
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // (also used by the previewer and by tests/launcher2_screens, which swaps the platform for the headless one)
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}

/// <summary>The command line: --project &lt;folder&gt; picks the OpenSmash folder whose settings are shown; --arena
/// &lt;install_path.txt&gt; picks the SSBU Arena install (default: the one SSBU Arena itself remembers), --arena off leaves it out.</summary>
internal sealed class LaunchOptions
{
    public string? Project { get; init; }
    public string? Arena { get; init; }

    public static LaunchOptions Parse(string[] args)
    {
        string? After(string flag)
        {
            int at = Array.IndexOf(args, flag);
            return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
        }
        return new LaunchOptions { Project = After("--project"), Arena = After("--arena") };
    }
}
