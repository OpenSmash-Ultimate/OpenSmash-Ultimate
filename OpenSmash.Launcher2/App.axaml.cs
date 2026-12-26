using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using OpenSmash.Launcher2.Services;
using OpenSmash.Launcher2.ViewModels;
using OpenSmash.Launcher2.Views;

namespace OpenSmash.Launcher2;

public sealed partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // (an error nothing else caught: written to the log and shown as a failed job, and the launcher goes on)
        Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            AppLog.Write("error: " + e.Exception);
            SetupReports.Handle(e.Exception, "window thread");   // (build\launcher_crash.log, and a launcher_crash report)
            Jobs.Instance.Start("Something went wrong").Fail(e.Exception.Message);
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => AppLog.Write("fatal: " + e.ExceptionObject);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            SetupReports.InstallCrashHandlers();
            var model = CreateViewModel(Program.Options.Project, Program.Options.Arena);
            desktop.MainWindow = new MainWindow { DataContext = model };
            // (the account of this PC's last session, as the other launchers left it in config\session.dat)
            _ = model.ResumeAccountAsync();
            // (a few seconds in: the update check, and the shaders when they are not prepared yet)
            _ = model.StartBackgroundWorkAsync();
            // (SSBU Arena's rows come in once SSBU-Arena.exe has answered: a second or so)
            _ = model.Settings.Arena?.LoadAsync();
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>The window's view model for an OpenSmash folder (--project, else found as ProjectFolder.Find says).</summary>
    internal static MainWindowViewModel CreateViewModel(string? project, string? arena = null, ArenaLink? arenaLink = null)
    {
        string? root = ProjectFolder.Find(project);
        SettingsService? service = null;
        PlayService? play = null;
        if (root != null)
        {
            AppLog.Start(root);
            SetupReports.Root = root;
            var link = arenaLink ?? ArenaLink.Create(root, arena);
            try { service = new SettingsService(root, link); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { System.Diagnostics.Trace.WriteLine(error); }
            play = new PlayService(root, new AccountLink(root), link);
        }
        return new MainWindowViewModel(service, play);
    }
}
