using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSmash.Core;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>
/// The Mods page: the mods of mods\ and what goes with them (the look: the user's mock, a big title with Browse mods at
/// its right, tabs across under it).
///   Installed  the installed mods: on/off (or, with a preset chosen, in that preset or not), a costume pack's color, a
///              mod's parts, remove; its "…" menu adds a folder, checks for conflicts and updates, shares the list;
///   Plugins    the community plugins OpenSmash pins and the ones added by hand: download, add, rebuild;
///   Presets    the sets of mods the Play page's Modded mode plays (config\launch_presets.json);
///   Browse     (the button at the top) GameBanana, in the system's web view: the page the other launchers show.
/// Every change goes through tools\os_mods.py (Services/ModsService.cs), one at a time, shown with the other background
/// work; the list is os_mods.py status's, read again after each change.
/// </summary>
internal sealed partial class ModsViewModel : PageViewModel
{
    public ModsService? Service { get; }
    public string PageTitle => UiText.T("Mods");
    public string BrowseText => UiText.T("Browse mods");
    public string BackText => UiText.T("My mods");

    public ObservableCollection<SettingsTabViewModel> Tabs { get; } = new();
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Body))] private SettingsTabViewModel? _selectedTab;
    /// <summary>GameBanana is shown in place of the tabs.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Body), nameof(ShowsTabs), nameof(HeaderTitle))] private bool _isBrowsing;

    /// <summary>The big title: MODS, or BROWSE MODS while GameBanana shows.</summary>
    public string HeaderTitle => UiText.T(IsBrowsing ? "Browse mods" : "Mods").ToUpperInvariant();
    public PanelViewModel? Body => IsBrowsing ? Browse : SelectedTab?.Panel;
    public bool ShowsTabs => !IsBrowsing && HasProject;
    public bool HasProject => Service?.Project != null;
    public string NoProjectText => UiText.T("Mods need an OpenSmash install: this folder has no tools\\os_mods.py.");

    public MyModsViewModel? Mine { get; }
    public BrowseModsViewModel? Browse { get; }
    public PluginsViewModel? Plugins { get; }
    public PresetsViewModel? Presets { get; }
    public ShareModsViewModel? Share { get; }
    readonly SettingsTabViewModel? _mineTab, _pluginsTab;

    /// <summary>The last list (os_mods.py status's, or mods.json's until it answers).</summary>
    public ModStatus? Status { get; private set; }
    /// <summary>The list changed (on the UI thread).</summary>
    public event Action? StatusChanged;
    /// <summary>Mods were found in mods\ that no launcher put there (the top bar's dot).</summary>
    public event Action<bool>? NewModsChanged;

    [ObservableProperty] private bool _isLoading;
    /// <summary>The mods were read once since the launcher started (Installed shows a spinner until then).</summary>
    [ObservableProperty] private bool _hasRead;
    /// <summary>Installed's list is scrolled down: the big title folds away for more rows, Browse mods moves onto the
    /// tabs' line (MyModsView sets it).</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsCompactBrowse))] private bool _isCompact;
    public bool ShowsCompactBrowse => IsCompact && ShowsTabs;
    [ObservableProperty] private bool _isBusy;

    bool _shown;

    public ModsViewModel(ModsService? service)
    {
        Service = service;
        if (service?.Project == null) return;
        Mine = new MyModsViewModel(this);
        Browse = new BrowseModsViewModel(this);
        Plugins = new PluginsViewModel(this);
        Presets = new PresetsViewModel(this);
        Share = new ShareModsViewModel(this);
        _mineTab = new SettingsTabViewModel("Installed", Mine);
        _pluginsTab = new SettingsTabViewModel("Plugins", Plugins);
        Tabs.Add(_mineTab);
        Tabs.Add(_pluginsTab);
        Tabs.Add(new SettingsTabViewModel("Presets", Presets));
        SelectedTab = _mineTab;
        service.Changed += () => Dispatcher.UIThread.Post(() => IsBusy = service.Busy);
        Status = service.Cached();
        Counted();
    }

    partial void OnSelectedTabChanged(SettingsTabViewModel? oldValue, SettingsTabViewModel? newValue)
    {
        IsCompact = false;
        if (IsBrowsing) return;
        oldValue?.Panel?.OnHidden();
        if (_shown) newValue?.Panel?.OnShown();
    }

    partial void OnIsBrowsingChanged(bool value)
    {
        IsCompact = false;
        OnPropertyChanged(nameof(ShowsCompactBrowse));
        if (!_shown) return;
        if (value) { SelectedTab?.Panel?.OnHidden(); Browse?.OnShown(); }
        else { Browse?.OnHidden(); SelectedTab?.Panel?.OnShown(); }
    }

    [RelayCommand] void OpenBrowse() => IsBrowsing = true;
    [RelayCommand] void CloseBrowse() => IsBrowsing = false;

    /// <summary>A tab by its name (Installed, Plugins, Presets), or Browse.</summary>
    public void ShowTab(string id)
    {
        if (id == "Browse") { IsBrowsing = true; return; }
        IsBrowsing = false;
        if (Tabs.FirstOrDefault(t => t.Id == id) is { } tab) SelectedTab = tab;
    }

    public override void OnShown()
    {
        _shown = true;
        Body?.OnShown();
        _ = RefreshAsync();
    }

    public override void OnHidden()
    {
        _shown = false;
        Body?.OnHidden();
    }

    public override void OnWindowActivated()
    {
        // (the mods folder may have been changed in Explorer meanwhile)
        if (_shown && Service is { Busy: false }) _ = RefreshAsync();
    }

    /// <summary>The list read again (os_mods.py status); the newest answer wins.</summary>
    public async Task RefreshAsync()
    {
        if (Service == null) return;
        IsLoading = true;
        try
        {
            var status = await Service.StatusAsync();
            // (a new answer is shown; the same answer as before is not made into rows again, except the first time:
            // the list waits for the first read, so it is made then, from the answer or, if there is none, the saved list)
            var show = status != null && !(Service.Unchanged && Status is { Full: true }) ? status
                     : !HasRead ? status ?? Status : null;
            if (show != null)
            {
                // (the pictures read away from the window's thread first: making the rows then waits on nothing)
                if (Mine != null) await Mine.ReadPicturesAsync(show);
                SetStatus(show);
            }
            else if (Service.LastError.Length > 0) AppLog.Write("mods: status: " + Service.LastError);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            AppLog.Write("mods: status: " + e.Message);
        }
        finally { IsLoading = false; HasRead = true; }
        ScanNewMods();
    }

    /// <summary>Why the list could not be read, for the page ("" when it was).</summary>
    public string StatusError => Service?.LastError ?? "";

    public void SetStatus(ModStatus status)
    {
        Status = status;
        Counted();
        StatusChanged?.Invoke();
        OnPropertyChanged(nameof(StatusError));
    }

    void Counted()
    {
        if (_mineTab != null)
        {
            int n = Status?.Mods.Count(m => m.Name != ModsService.CodePatches && !Status.HdrFolders.Contains(m.Name)) ?? 0;
            _mineTab.Count = n > 0 ? n.ToString() : "";
        }
        if (_pluginsTab != null) _pluginsTab.HasDot = Status is { } s && (s.NeedsBuild.Length > 0 || s.NeedsRefresh.Length > 0);
    }

    /// <summary>The installed mods, folder → on (without the code patches' switch and HDR's folders).</summary>
    public Dictionary<string, bool> Installed() =>
        Status?.Mods.Where(m => m.Name != ModsService.CodePatches && !Status.HdrFolders.Contains(m.Name))
            .GroupBy(m => m.Name).ToDictionary(g => g.Key, g => g.First().Enabled, StringComparer.Ordinal)
        ?? new Dictionary<string, bool>(StringComparer.Ordinal);

    // ---------------------------------------------------------------- changes

    /// <summary>A change through the mod manager, shown with the background work: its LOG lines are its progress. Asks
    /// nothing; says why when it cannot run now or did not work. The list is read again after it (refresh). Null when it
    /// did not run or failed. installs: it may add folders to mods\ (they are known afterwards).</summary>
    public async Task<JsonElement?> ChangeAsync(string title, string[] args, bool refresh = true, string script = "os_mods.py",
        Action<string>? log = null, bool installs = false)
    {
        if (Service == null) return null;
        if (Service.WhyNot() is { Length: > 0 } why) { await Dialogs.Instance.TellAsync("Not now", UiText.T(why)); return null; }
        var job = Jobs.Instance.Start(UiText.T(title));
        try
        {
            var result = await Service.RunAsync(args, line =>
            {
                job.Report(line, Percent(line));
                log?.Invoke(line);
            }, script);
            job.Finish();
            return result;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            job.Fail(e.Message);
            await Dialogs.Instance.TellAsync(title, e.Message);
            return null;
        }
        finally
        {
            // (what it installed is known before the list is read again, so it is not taken for a mod copied in by hand)
            if (installs) RememberAll();
            if (refresh) _ = RefreshAsync();
        }
    }

    /// <summary>How far a LOG line says the work is ("percent 40", "Building plugins 40%"); null when it does not say.</summary>
    public static double? Percent(string line)
    {
        var m = Regex.Match(line, @"^percent (\d+)$|(\d+)\s*%");
        if (!m.Success) return null;
        string n = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
        return double.TryParse(n, out double p) ? Math.Clamp(p, 0, 100) : null;
    }

    // ---------------------------------------------------------------- mods copied into mods\ by hand

    /// <summary>Folders of mods\ no launcher put there, found since the last look (My mods offers to turn them on).</summary>
    public IReadOnlyList<string> NewMods { get; private set; } = [];

    public void ScanNewMods()
    {
        if (Service?.Project is not { } p) return;
        string[] found;
        try { found = new ModChanges(p).Scan(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { AppLog.Write("mods: scan: " + e.Message); return; }
        var hdr = Status?.HdrFolders ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // (as the release launcher: a folder mods.json had at start came through a launcher, a GameBanana install
        // most often, so it is not new. ModChanges counts mods.json only until known_mods.txt exists.)
        var indexed = Service.IndexedAtStart;
        var shown = found.Where(n => !hdr.Contains(n) && !indexed.Contains(n) && !n.EndsWith(".hdr-old", StringComparison.OrdinalIgnoreCase)).ToList();
        // (HDR's folders, put there by its install on the Play page, and the ones above are known from now on)
        if (shown.Count < found.Length) Remember(found.Except(shown));
        NewMods = shown;
        Mine?.NewModsFound();
        NewModsChanged?.Invoke(shown.Count > 0);
    }

    /// <summary>These folders of mods\ are known: they are not new any more.</summary>
    public void Remember(IEnumerable<string> names)
    {
        if (Service?.Project is not { } p) return;
        try { new ModChanges(p).Remember(names); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { AppLog.Write("mods: remember: " + e.Message); }
    }

    /// <summary>Every folder of mods\ now is known (after an install, a list or a folder added here).</summary>
    public void RememberAll()
    {
        if (Service == null || !Directory.Exists(Service.ModsFolder)) return;
        try { Remember(Directory.GetDirectories(Service.ModsFolder).Select(Path.GetFileName).OfType<string>()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { AppLog.Write("mods: remember: " + e.Message); }
    }

    public void NewModsHandled()
    {
        NewMods = [];
        Mine?.NewModsFound();
        NewModsChanged?.Invoke(false);
    }

    /// <summary>Escape on the page: a panel used it, else Browse goes back to the list.</summary>
    public bool Escape()
    {
        if (Body?.Escape() == true) return true;
        if (!IsBrowsing) return false;
        IsBrowsing = false;
        return true;
    }
}
