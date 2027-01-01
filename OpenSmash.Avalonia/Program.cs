using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Media;
using OpenSmash.Visuals;

namespace OpenSmash;

internal static class Program
{
    internal static string[] Arguments = [];
    [STAThread]
    public static void Main(string[] args)
    {
        Core.Region.Settle();   // (files, addresses and comparisons the same on every PC: OpenSmash.Core Region.cs)
        StartTimes.Mark("main");
        if(OperatingSystem.IsWindows()){Core.Updater.ClearPythonVariables();Core.WindowsPath.Mend();}
        if(args.Contains("--licenses")) { Core.LegalNotices.Open(); return; }
        if(args.Contains("--source-info")) {   // (asked too of a new launcher before it takes the old one's place: OpenSmash.Core/UnixLauncher.cs)
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(Core.BootstrapSource.Bundled())); return; }
        if(OperatingSystem.IsWindows()&&args.Contains(Core.LauncherCopy.Argument)){Core.LauncherCopy.Run(args);return;}   // (no window)
        // (no window) --online-pass --project <folder>: a fresh lobby ticket in <folder>/build/cache/online_pass.txt from
        // the session signed in here, for a game started without this launcher (tools/mac/launch.sh, the web launcher)
        if(args.Contains("--online-pass"))
        {
            int at=Array.IndexOf(args,"--project");
            string root=Path.GetFullPath(at>=0&&at+1<args.Length?args[at+1]:Environment.CurrentDirectory);
            Environment.ExitCode=Core.OnlinePass.WriteForStartAsync(root,Console.WriteLine).GetAwaiter().GetResult();
            return;
        }
        if(OperatingSystem.IsWindows())
        {
            if(WindowsStart.Play(args))return;
            if(WindowsStart.Begin(args) is not {} started)return;
            args=started;
        }
        Arguments = args;
        if (OperatingSystem.IsLinux()) Core.WebViewStart.Prepare();
        LauncherCrash.Install();   // (v0.5.5: the launcher's own crashes written and reported; MainWindow.SetupReports.cs)
        int code = Builder().StartWithClassicDesktopLifetime(args);
        MainWindow.KeepBetaData();
        if (OperatingSystem.IsLinux()) Core.UnixLauncher.GoOn();   // (after an update of the launcher: the new one, in this same process)
        if (OperatingSystem.IsLinux() && Visuals.ClassicSurface.WebViewUsed) AppDomain.CurrentDomain.ProcessExit += (_, _) => EndNow(code);   // (the last of .NET's own steps)
    }
    /// <summary>Linux: WebKitGTK aborts while it is cleared away at the end of a program, and the desktop would report a crash of the
    /// launcher each time Browse mods had been open. By now everything is saved and closed: the program ends without that.</summary>
    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "_exit")] internal static extern void EndNow(int code);
    /// <summary>what Avalonia writes with where nothing else is said: the launcher's own font, so that no second one comes along</summary>
    internal static FontManagerOptions OwnFont=>new(){DefaultFamilyName="avares://OpenSmash.Avalonia/Assets/MPLUS1p-Medium.ttf#M PLUS 1p"};
    /// <summary>the launcher as it runs; tests/desktop --frame-rate measures with the same settings</summary>
    // (room on the graphics card beside the pages' pictures, which have their own: CardPictures.cs. Skia's own 28 MB do not hold the window's
    // layer and a maximized page that is not there yet, and then the page is sent to the card again in every frame)
    internal static AppBuilder Builder()=>AppBuilder.Configure<App>().UsePlatformDetect().With(OwnFont).LogToTrace()
        .With(new SkiaOptions{MaxGpuResourceSizeBytes=96L<<20})
        // (Windows: how the frames get to the screen. Avalonia's first choice, WinUI's composition, showed one at every second refresh of the
        // screen: 82 a second at 165 Hz, a swap chain of the window's own 161 to 165, 2560x1600 on a Radeon 780M. OPENSMASH_PRESENT=winui,
        // direct or redirect chooses another)
        .With(new Win32PlatformOptions{RenderingMode=WindowFrame.ByProcessor?[Win32RenderingMode.Software]:[Win32RenderingMode.AngleEgl,Win32RenderingMode.Software],CompositionMode=[..Environment.GetEnvironmentVariable("OPENSMASH_PRESENT")?.ToLowerInvariant() switch
        {
            "winui"=>[Win32CompositionMode.WinUIComposition],"direct"=>[Win32CompositionMode.DirectComposition],"redirect"=>Array.Empty<Win32CompositionMode>(),
            _=>new[]{Win32CompositionMode.LowLatencyDxgiSwapChain,Win32CompositionMode.WinUIComposition,Win32CompositionMode.DirectComposition}
        },Win32CompositionMode.RedirectionSurface]});
}

public sealed class App : Application
{
    public override void Initialize()
    {
        Name = "OpenSmash Launcher";   // (macOS: Hide in the menu bar says it)
        MacMenu.ForApp(this);
        StartTimes.Mark("avalonia");
        RequestedThemeVariant = ThemeVariant.Dark;
        var theme = new FluentTheme();
        theme.Palettes[ThemeVariant.Dark] = new ColorPaletteResources { Accent = Color.Parse("#FF3B30") };
        Styles.Add(theme);
        StartTimes.Mark("theme");
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow(Program.Arguments);
        base.OnFrameworkInitializationCompleted();
    }
}
