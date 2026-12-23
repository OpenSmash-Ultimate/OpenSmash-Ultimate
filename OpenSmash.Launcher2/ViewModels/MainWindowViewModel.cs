using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using OpenSmash.Launcher2.Controls;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>A page of the top bar: Play, Mods, News, Settings.</summary>
internal sealed partial class NavItemViewModel(string english, PageViewModel page) : ObservableObject
{
    public string English { get; } = english;
    public PageViewModel Page { get; } = page;
    [ObservableProperty] private string _title = UiText.T(english);
}

internal sealed partial class MainWindowViewModel : ObservableObject
{
    public ObservableCollection<NavItemViewModel> Nav { get; } = new();
    public SettingsViewModel Settings { get; }
    public PlayViewModel Play { get; }

    [ObservableProperty] private NavItemViewModel? _selectedNav;
    [ObservableProperty] private PageViewModel? _currentPage;

    /// <summary>Background work, shown at the bottom right whichever page is open (Services/Jobs.cs).</summary>
    public Jobs Jobs => Jobs.Instance;

    /// <summary>The question over the window, if one is asked (Services/Dialogs.cs).</summary>
    public Dialogs Dialogs => Dialogs.Instance;

    /// <summary>The window draws its own title bar (minimize, maximize, close) on Windows; elsewhere the system's.</summary>
    public bool CustomChrome { get; } = OperatingSystem.IsWindows();

    public string AccountName => UiText.T("Not signed in");
    public string AccountInitial => "?";

    public MainWindowViewModel(SettingsService? service)
    {
        Settings = new SettingsViewModel(service);
        Play = new PlayViewModel();
        Nav.Add(new NavItemViewModel("Play", Play));
        Nav.Add(new NavItemViewModel("Mods", new PlaceholderViewModel("Mods", "Installed mods, plugins and presets come here.")));
        Nav.Add(new NavItemViewModel("News", new PlaceholderViewModel("News", "Release notes and announcements come here.")));
        Nav.Add(new NavItemViewModel("Settings", Settings));
        SelectedNav = Nav[0];
        UiText.Changed += () =>
        {
            foreach (var item in Nav) item.Title = UiText.T(item.English);
            OnPropertyChanged(nameof(AccountName));
        };
    }

    partial void OnSelectedNavChanged(NavItemViewModel? value)
    {
        if (value == null) return;
        if (CurrentPage != null && CurrentPage != value.Page) CurrentPage.OnHidden();
        CurrentPage = value.Page;
        value.Page.OnShown();
    }

    /// <summary>The window came back to the front.</summary>
    public void WindowActivated() => CurrentPage?.OnWindowActivated();

    public void Show(string english)
    {
        if (Nav.FirstOrDefault(n => n.English == english) is { } item) SelectedNav = item;
    }
}

/// <summary>A page that is not built yet.</summary>
internal sealed class PlaceholderViewModel(string title, string message) : PageViewModel
{
    public string Title { get; } = UiText.T(title).ToUpperInvariant();
    public string Message { get; } = UiText.T(message);
}

/// <summary>One of the Play page's modes (Ranked, Vanilla, Modded, HDR).</summary>
internal sealed class PlayModeViewModel(string title, Geometry icon, string heading, string description, string action)
{
    public string Title { get; } = title;
    public Geometry Icon { get; } = icon;
    public string Heading { get; } = heading;
    public string Description { get; } = description;
    public string Action { get; } = action;
}

/// <summary>The Play page, laid out as the mock; launching is not wired up yet.</summary>
internal sealed partial class PlayViewModel : PageViewModel
{
    public IReadOnlyList<PlayModeViewModel> Modes { get; } =
    [
        new("Ranked", Icons.Trophy, "RANKED 1V1", "Launch SSBU Arena and select Ranked to compete.", "Launch Ranked"),
        new("Vanilla", Icons.Gamepad, "VANILLA", "The game as it shipped, online with rollback netcode.", "Play"),
        new("Modded", Icons.Layers, "MODDED", "Your mods and plugins, offline or in a private lobby.", "Play modded"),
        new("HDR", Icons.Zap, "HEWDRAW REMIX", "The competitive overhaul, on HDR's own lobbies.", "Play HDR"),
    ];

    [ObservableProperty] private PlayModeViewModel _selectedMode;

    public string NotWired => "Play is not wired up in the new launcher yet: use the current launcher to start the game.";

    public PlayViewModel() => _selectedMode = Modes[0];
}
