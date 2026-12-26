using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSmash.Launcher2.Controls;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>A page of the top bar: Play, Mods, News, Settings.</summary>
internal sealed partial class NavItemViewModel(string english, PageViewModel page) : ObservableObject
{
    public string English { get; } = english;
    public PageViewModel Page { get; } = page;
    public Geometry Icon { get; } = Controls.Icons.ForPage(english);
    [ObservableProperty] private string _title = UiText.T(english);
    /// <summary>Something waits on the page (Settings: an update).</summary>
    [ObservableProperty] private bool _hasDot;
    /// <summary>The page in the window: null until it is first chosen, then kept (hidden when another is chosen), so a
    /// switch only shows and hides views: taking a page's controls out of the window and back costs 100 ms and more.</summary>
    [ObservableProperty] private PageViewModel? _shownPage;
    [ObservableProperty] private bool _isCurrent;
}

/// <summary>A theme in the top bar's palette: its colors, and whether it is the one in use.</summary>
internal sealed partial class ThemeChoiceViewModel(string id, string name, IBrush background, IBrush accent, Action<string> choose) : ObservableObject
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public IBrush Background { get; } = background;
    public IBrush Accent { get; } = accent;
    [ObservableProperty] private bool _isCurrent;
    [RelayCommand] void Choose() => choose(Id);
}

internal sealed partial class MainWindowViewModel : ObservableObject
{
    public ObservableCollection<NavItemViewModel> Nav { get; } = new();
    public SettingsViewModel Settings { get; }
    public PlayViewModel Play { get; }
    public ModsViewModel Mods { get; }

    [ObservableProperty] private NavItemViewModel? _selectedNav;
    [ObservableProperty] private PageViewModel? _currentPage;

    /// <summary>Background work, shown at the bottom right whichever page is open (Services/Jobs.cs).</summary>
    public Jobs Jobs => Jobs.Instance;

    /// <summary>The question over the window, if one is asked (Services/Dialogs.cs).</summary>
    public Dialogs Dialogs => Dialogs.Instance;

    /// <summary>The window draws its own title bar (minimize, maximize, close) on Windows; elsewhere the system's.</summary>
    public bool CustomChrome { get; } = OperatingSystem.IsWindows();

    readonly AccountLink? _account;

    /// <summary>The OpenSmash account (top bar): its name, or what pressing it does.</summary>
    public string AccountName => _account switch
    {
        { Busy: true } => UiText.T("Signing in… (cancel)"),
        { SignedIn: true } a => a.Name,
        { Available: true } => UiText.T("Sign in"),
        _ => UiText.T("Not signed in"),
    };
    public string AccountInitial => _account is { SignedIn: true } a && a.Name.Length > 0 ? a.Name[..1].ToUpperInvariant() : "?";
    public string AccountTip => _account switch
    {
        { SignedIn: true } => UiText.T("Signed in. Press to sign out."),
        { Available: true } => UiText.T("Sign in to OpenSmash in your browser: online lobbies, Ranked, crash reports."),
        _ => UiText.T("Accounts are not available in this build."),
    };

    /// <summary>The themes, in the top bar's palette button (the launcher's look: not a setting of the game).</summary>
    public ObservableCollection<ThemeChoiceViewModel> Themes { get; } = new();
    public bool HasThemes => Themes.Count > 0;
    public string ThemeTitle => UiText.T("Theme");
    readonly SettingsService? _settings;

    void LoadThemes()
    {
        Themes.Clear();
        if (_settings == null) return;
        var (values, labels) = _settings.Choices("theme_preset");
        for (int i = 0; i < values.Length; i++)
            if (_settings.ThemeFor(values[i]) is { } theme)
                Themes.Add(new ThemeChoiceViewModel(values[i], UiText.T(labels != null && i < labels.Length ? labels[i] : theme.Name),
                    Brush.Parse(theme.Background), Brush.Parse(theme.Accent), ChooseTheme));
        string current = _settings.Value("theme_preset");
        foreach (var t in Themes) t.IsCurrent = t.Id == current;
        OnPropertyChanged(nameof(HasThemes));
    }

    void ChooseTheme(string id)
    {
        Settings.Change("theme_preset", id);
        string current = _settings?.Value("theme_preset") ?? id;
        foreach (var t in Themes) t.IsCurrent = t.Id == current;
    }

    public MainWindowViewModel(SettingsService? service, PlayService? play = null)
    {
        _settings = service;
        _account = play?.Account;
        // (where the game plays online and how busy it is there: Settings > Online's card and the Play page, asked while either shows it)
        string? root = service?.Root ?? play?.Root;
        var online = root != null ? new OnlineStatus(root, _account) : null;
        Settings = new SettingsViewModel(service, online);
        LoadThemes();
        UiText.Changed += LoadThemes;
        Play = new PlayViewModel(play, service, OpenSettings, online);
        if (_account != null) _account.Changed += () => Dispatcher.UIThread.Post(AccountChanged);
        Nav.Add(new NavItemViewModel("Play", Play));
        // (the Mods page changes mods.json through os_mods.py: Play waits for it, and counts the mods again after it)
        Mods = new ModsViewModel(root != null ? new ModsService(root, play) : null);
        if (play != null && Mods.Service is { } mods) play.ModsBusy = () => mods.Busy;
        Play.OpenMods = tab => { Show("Mods"); Mods.ShowTab(tab); };
        var modsNav = new NavItemViewModel("Mods", Mods);
        Mods.NewModsChanged += found => Dispatcher.UIThread.Post(() => modsNav.HasDot = found);
        Nav.Add(modsNav);
        Nav.Add(new NavItemViewModel("News", new PlaceholderViewModel("News", "Release notes and announcements come here.")));
        Nav.Add(new NavItemViewModel("Settings", Settings));
        SelectedNav = Nav[0];
        UiText.Changed += () =>
        {
            foreach (var item in Nav) item.Title = UiText.T(item.English);
            AccountChanged();
        };
    }

    /// <summary>The launcher's start (App): the update check and the shaders, in the background; a newer release puts a dot
    /// on Settings and on its Update tab.</summary>
    public async Task StartBackgroundWorkAsync()
    {
        if (Settings.Update is { } update)
            update.AvailabilityChanged += () => Dispatcher.UIThread.Post(() =>
            {
                Nav.First(n => n.English == "Settings").HasDot = update.Available;
                if (Settings.UpdateTab != null) Settings.UpdateTab.HasDot = update.Available;
            });
        await Task.Delay(TimeSpan.FromSeconds(4));
        // (mods copied into mods\ by hand since the last look: a dot on Mods)
        try { Mods.ScanNewMods(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { AppLog.Write("start: mods: " + error.Message); }
        try { await Settings.StartBackgroundWorkAsync(); }
        catch (Exception error) { AppLog.Write("start: " + error.Message); }
    }

    void AccountChanged()
    {
        OnPropertyChanged(nameof(AccountName));
        OnPropertyChanged(nameof(AccountInitial));
        OnPropertyChanged(nameof(AccountTip));
    }

    /// <summary>The account button: sign in (the browser), cancel a sign-in that waits, or sign out.</summary>
    [RelayCommand]
    async Task Account()
    {
        if (_account == null || !_account.Available) return;
        if (_account.Busy) { _account.CancelSignIn(); return; }
        if (_account.SignedIn)
        {
            if (await Dialogs.ConfirmAsync("Sign out?", string.Format(UiText.T("Signed in as {0}. Online lobbies and Ranked need the account."), _account.Name), "Sign out"))
                await _account.SignOutAsync();
            return;
        }
        await _account.SignInAsync();
        if (!_account.SignedIn && _account.Problem.Length > 0 && _account.Problem != "Sign-in cancelled.")
            await Dialogs.TellAsync("Not signed in", UiText.T(_account.Problem));
    }

    /// <summary>Settings, at a tab (the Play page's "Set up Ranked", "Room settings", "Check game files").</summary>
    void OpenSettings(string tab)
    {
        Show("Settings");
        Settings.ShowTab(tab);
    }

    partial void OnSelectedNavChanged(NavItemViewModel? value)
    {
        if (value == null) return;
        if (CurrentPage != null && CurrentPage != value.Page) CurrentPage.OnHidden();
        foreach (var item in Nav) item.IsCurrent = item == value;
        value.ShownPage ??= value.Page;
        CurrentPage = value.Page;
        value.Page.OnShown();
    }

    public Task ResumeAccountAsync() => _account?.ResumeAsync() ?? Task.CompletedTask;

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
