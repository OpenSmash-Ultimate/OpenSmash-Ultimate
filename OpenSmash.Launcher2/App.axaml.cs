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
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var model = CreateViewModel(Program.Options.Project, Program.Options.Arena);
            desktop.MainWindow = new MainWindow { DataContext = model };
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
        if (root != null)
        {
            try { service = new SettingsService(root, arenaLink ?? ArenaLink.Create(root, arena)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { System.Diagnostics.Trace.WriteLine(error); }
        }
        return new MainWindowViewModel(service);
    }
}
