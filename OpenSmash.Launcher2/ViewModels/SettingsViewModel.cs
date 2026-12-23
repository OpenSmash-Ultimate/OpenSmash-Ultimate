using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSmash.Launcher;
using OpenSmash.Launcher2.Controls;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

internal sealed partial class SettingsTabViewModel(string id) : ObservableObject
{
    public string Id { get; } = id;
    public Geometry Icon { get; } = Icons.ForTab(id);
    [ObservableProperty] private string _title = UiText.T(id);
}

/// <summary>Rows under one heading of a tab (SettingCatalog.Headings: a tab whose rows are all in one section has none).</summary>
internal sealed class SettingsSectionViewModel(string heading, IReadOnlyList<SettingRowViewModel> rows)
{
    public string Heading { get; } = heading;
    public bool HasHeading => Heading.Length > 0;
    public IReadOnlyList<SettingRowViewModel> Rows { get; } = rows;
}

internal enum NoticeKind { None, Info, Error }

/// <summary>Settings: the tabs of SettingCatalog down the left, the chosen tab's rows on the right. Every change is
/// written at once (SettingsService); a change the files cannot take yet (a private lobby without its code) says why.</summary>
internal sealed partial class SettingsViewModel : PageViewModel
{
    readonly SettingsService? _service;
    readonly Dictionary<string, SettingRowViewModel> _rows = new();

    public ObservableCollection<SettingsTabViewModel> Tabs { get; } = new();
    public ObservableCollection<SettingsSectionViewModel> Sections { get; } = new();

    [ObservableProperty] private SettingsTabViewModel? _selectedTab;
    [ObservableProperty] private string _notice = "";
    [ObservableProperty] private NoticeKind _noticeKind;
    [ObservableProperty] private string _pageTitle = "";
    [ObservableProperty] private string _resetText = "";

    public bool HasProject => _service != null;
    public ArenaLink? Arena => _service?.Arena;
    public string ProjectPath => _service?.Root ?? "";
    public string NoProjectText => UiText.T("No OpenSmash folder was found. Start the launcher with --project followed by your OpenSmash folder.");
    public bool HasNotice => NoticeKind != NoticeKind.None;
    public bool NoticeIsError => NoticeKind == NoticeKind.Error;

    public SettingsViewModel(SettingsService? service)
    {
        _service = service;
        foreach (string tab in SettingCatalog.Tabs) Tabs.Add(new SettingsTabViewModel(tab));
        if (service != null)
        {
            foreach (var spec in service.Rows) _rows[spec.Key] = SettingRowViewModel.Create(this, spec);
            foreach (var row in _rows.Values) row.Refresh(service);
            ThemeService.Apply(service.CurrentTheme);
            service.RowsChanged += SyncRows;
            service.Notice += Show;
        }
        Retranslate();
        SelectedTab = Tabs.FirstOrDefault();
        UiText.Changed += Retranslate;
    }

    partial void OnNoticeKindChanged(NoticeKind value)
    {
        OnPropertyChanged(nameof(HasNotice));
        OnPropertyChanged(nameof(NoticeIsError));
    }

    partial void OnSelectedTabChanged(SettingsTabViewModel? value)
    {
        ClearNotice();
        BuildSections();
    }

    void Retranslate()
    {
        PageTitle = UiText.T("Settings").ToUpperInvariant();
        ResetText = UiText.T("Reset defaults");
        foreach (var tab in Tabs) tab.Title = UiText.T(tab.Id);
        foreach (var row in _rows.Values) row.Retranslate();
        if (_service != null) foreach (var row in _rows.Values) row.Refresh(_service);
        BuildSections();
        OnPropertyChanged(nameof(NoProjectText));
    }

    string[] _shownKeys = [];

    // SSBU Arena's rows were read (again): a row model for each new row, the old ones dropped.
    void SyncRows()
    {
        if (_service == null) return;
        var keys = _service.Rows.Select(r => r.Key).ToHashSet();
        foreach (var gone in _rows.Keys.Where(k => !keys.Contains(k)).ToList()) _rows.Remove(gone);
        foreach (var spec in _service.Rows)
            // (a row whose kind or choices SSBU Arena changed is made again)
            if (!_rows.TryGetValue(spec.Key, out var row) || !ReferenceEquals(row.Spec, spec))
                _rows[spec.Key] = SettingRowViewModel.Create(this, spec);
        _shownKeys = [];
        RefreshRows();
    }

    // The chosen tab's rows that are listed now, under their headings (a tab whose rows are all under one heading shows
    // none, as SettingCatalog.Headings does).
    void BuildSections()
    {
        if (_service == null || SelectedTab == null) { Sections.Clear(); _shownKeys = []; return; }
        var specs = _service.Rows.Where(r => r.Tab == SelectedTab.Id && _service.Listed(r.Key)).ToArray();
        _shownKeys = specs.Select(s => s.Key).ToArray();
        bool several = specs.Select(s => s.Section).Distinct().Count() > 1;
        Sections.Clear();
        foreach (var run in Runs(specs))
            Sections.Add(new SettingsSectionViewModel(several ? UiText.T(run[0].Section) : "", run.Select(s => _rows[s.Key]).ToList()));
    }

    // (rows next to each other under the same heading)
    static IEnumerable<List<SettingSpec>> Runs(IEnumerable<SettingSpec> specs)
    {
        List<SettingSpec>? run = null;
        foreach (var spec in specs)
        {
            if (run != null && run[0].Section != spec.Section) { yield return run; run = null; }
            (run ??= new()).Add(spec);
        }
        if (run != null) yield return run;
    }

    void RefreshRows()
    {
        if (_service == null) return;
        foreach (var row in _rows.Values) row.Refresh(_service);
        var keys = SelectedTab == null ? [] : _service.Rows.Where(r => r.Tab == SelectedTab.Id && _service.Listed(r.Key)).Select(r => r.Key).ToArray();
        if (!keys.SequenceEqual(_shownKeys)) BuildSections();   // (a lobby choice shows or hides rows)
    }

    internal void Change(string key, string value)
    {
        if (_service == null) return;
        Show(_service.Change(key, value));
        if (key == "theme_preset") ThemeService.Apply(_service.CurrentTheme);
        RefreshRows();
    }

    internal void Run(string key)
    {
        if (_service == null) return;
        Show(_service.Run(key));
    }

    [RelayCommand]
    void ResetDefaults()
    {
        if (_service == null || SelectedTab == null) return;
        var result = _service.Reset(SelectedTab.Id);
        ThemeService.Apply(_service.CurrentTheme);
        RefreshRows();
        Show(result.State == ChangeState.Saved ? new ChangeResult(ChangeState.Pending, "This tab is back to its defaults.") : result);
    }

    public override void OnShown() => ReloadIfChanged();
    public override void OnWindowActivated() => ReloadIfChanged();

    /// <summary>What the game's menu, an editor or SSBU Arena's own window changed meanwhile is shown.</summary>
    public void ReloadIfChanged()
    {
        _service?.Arena?.ReloadIfStale();
        if (_service == null || !_service.ReloadIfChanged()) return;
        ThemeService.Apply(_service.CurrentTheme);
        RefreshRows();
    }

    void Show(ChangeResult result)
    {
        switch (result.State)
        {
            case ChangeState.Saved: ClearNotice(); break;
            case ChangeState.Pending: Notice = UiText.T(result.Message ?? ""); NoticeKind = NoticeKind.Info; break;
            default:
                Notice = result.State == ChangeState.Failed ? UiText.T("Could not save: ") + result.Message : UiText.T(result.Message ?? "");
                NoticeKind = NoticeKind.Error;
                break;
        }
    }

    void ClearNotice() { Notice = ""; NoticeKind = NoticeKind.None; }
}
