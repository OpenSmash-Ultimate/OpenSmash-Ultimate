using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSmash.Launcher;
using OpenSmash.Launcher2.Controls;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>An entry of the Settings side nav: a tab, or the heading over a group of them.</summary>
internal abstract class SideNavEntry : ObservableObject { }

/// <summary>A heading in the side nav ("Manage install"); it cannot be chosen.</summary>
internal sealed partial class SideNavHeading(string english) : SideNavEntry
{
    public string English { get; } = english;
    [ObservableProperty] private string _title = UiText.T(english).ToUpperInvariant();
}

/// <summary>A tab: SettingCatalog's rows for it, or (Panel set) a panel of its own (Update, Storage...). Top is a panel
/// shown over the tab's rows (Controls: the connected controllers and their buttons).</summary>
internal sealed partial class SettingsTabViewModel(string id, PanelViewModel? panel = null, PanelViewModel? top = null) : SideNavEntry
{
    public PanelViewModel? Top { get; } = top;
    public string Id { get; } = id;
    public Geometry Icon { get; } = Icons.ForTab(id);
    public PanelViewModel? Panel { get; } = panel;
    [ObservableProperty] private string _title = UiText.T(id);
    /// <summary>Something waits here (Update: a newer release).</summary>
    [ObservableProperty] private bool _hasDot;
    /// <summary>A number beside the name (Mods > My mods: how many are installed); "" for none.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasCount))] private string _count = "";
    public bool HasCount => Count.Length > 0;
}

/// <summary>Rows under one heading of a tab (SettingCatalog.Headings: a tab whose rows are all in one section has none).
/// A heading folds its rows away and back (remembered while the launcher runs).</summary>
internal sealed partial class SettingsSectionViewModel(string heading, IReadOnlyList<SettingRowViewModel> rows, bool expanded,
    Action<bool> remember) : ObservableObject
{
    public string Heading { get; } = heading.ToUpperInvariant();
    public bool HasHeading => Heading.Length > 0;
    public IReadOnlyList<SettingRowViewModel> Rows { get; } = rows;
    [ObservableProperty] private bool _isExpanded = expanded || heading.Length == 0;
    /// <summary>Folded: how many rows are inside ("3 settings").</summary>
    public string CountText { get; } = string.Format(UiText.T(rows.Count == 1 ? "{0} setting" : "{0} settings"), rows.Count);
    partial void OnIsExpandedChanged(bool value) => remember(value);
    [RelayCommand] void Toggle() => IsExpanded = !IsExpanded;
}

internal enum NoticeKind { None, Info, Error }

/// <summary>Settings: the tabs of SettingCatalog down the left, the chosen tab's rows on the right. Every change is
/// written at once (SettingsService); a change the files cannot take yet (a private lobby without its code) says why.</summary>
internal sealed partial class SettingsViewModel : PageViewModel
{
    readonly SettingsService? _service;
    readonly Dictionary<string, SettingRowViewModel> _rows = new();
    readonly Dictionary<string, SwitchGroupRowViewModel> _groups = new();
    // (tab + heading -> unfolded, as the player left it this run)
    readonly Dictionary<string, bool> _expanded = new();

    /// <summary>Every tab: the everyday ones (rows), then Manage install's (panels).</summary>
    public ObservableCollection<SettingsTabViewModel> Tabs { get; } = new();
    /// <summary>The side nav: the tabs, with the headings between groups.</summary>
    public ObservableCollection<SideNavEntry> Nav { get; } = new();
    public ObservableCollection<SettingsSectionViewModel> Sections { get; } = new();

    [ObservableProperty] private SettingsTabViewModel? _selectedTab;
    [ObservableProperty] private SideNavEntry? _selectedEntry;
    /// <summary>A screen opened from a row (Button layout, Calibrate sticks), over the tab until Back.</summary>
    [ObservableProperty] private PanelViewModel? _screen;
    [ObservableProperty] private string _backText = "";
    [ObservableProperty] private string _notice = "";
    [ObservableProperty] private NoticeKind _noticeKind;
    [ObservableProperty] private string _pageTitle = "";
    [ObservableProperty] private string _resetText = "";

    public bool HasProject => _service != null;
    /// <summary>Manage install > Update (null without an OpenSmash folder).</summary>
    public UpdateViewModel? Update { get; }
    public SettingsTabViewModel? UpdateTab { get; }

    /// <summary>The launcher's start, a few seconds in: the update check, and the shaders prepared in the background when
    /// they are not done (low priority; shader_aot.py pauses while the game runs and goes on where it stopped), as the
    /// Windows launcher does at its start (OPENSMASH_SHADERS_AUTO=0: not by itself).</summary>
    public async Task StartBackgroundWorkAsync()
    {
        if (_service == null) return;
        if (Shaders is { } shaders && Environment.GetEnvironmentVariable("OPENSMASH_SHADERS_AUTO") != "0")
        {
            shaders.Refresh();
            if (shaders.Available && !shaders.Done && !shaders.Running && !Tools.GameRunning(_service.Root)) shaders.Start();
        }
        if (Update != null) await Update.CheckAtStartAsync();
    }
    public ArenaLink? Arena => _service?.Arena;
    public string ProjectPath => _service?.Root ?? "";
    public string AppliesText => UiText.T("Every change is saved at once, and applies the next time the game starts.");
    public string NoProjectText => UiText.T("No OpenSmash folder was found. Start the launcher with --project followed by your OpenSmash folder.");
    public bool HasNotice => NoticeKind != NoticeKind.None;

    /// <summary>Shader preparation (the Preload shaders row); null without an OpenSmash folder.</summary>
    public ShaderService? Shaders { get; }

    /// <summary>What the right side shows: a screen, a tab's panel, or (null) the tab's rows.</summary>
    public PanelViewModel? Body => Screen ?? SelectedTab?.Panel;
    public bool ShowsRows => Body == null;
    /// <summary>The panel over the tab's rows (Controls' controllers), when the rows are what is shown.</summary>
    public PanelViewModel? Top => Body == null ? SelectedTab?.Top : null;
    public bool HasTop => Top != null;
    // (the panel that is on screen now: it reads the pads only while it is)
    PanelViewModel? Active => Body ?? Top;
    public bool HasBack => Screen != null;
    public string BodyTitle => Screen?.Title ?? SelectedTab?.Title ?? "";
    public bool NoticeIsError => NoticeKind == NoticeKind.Error;

    readonly OnlineSummaryViewModel? _online;

    public SettingsViewModel(SettingsService? service, OnlineStatus? online = null)
    {
        _service = service;
        // (Online: where the game plays now, over the rows; Back to Public is the Online mode row's own change)
        if (service != null && online != null) _online = new OnlineSummaryViewModel(online, () => Change("lobby", "auto"));
        // (the everyday tabs, then Advanced: rows few players need, Services/AdvancedRows.cs)
        foreach (string tab in SettingsLayout.Tabs.Append(AdvancedRows.Tab))
            Tabs.Add(new SettingsTabViewModel(tab, null, tab switch
            {
                "Controls" when service != null => new ControllerViewModel(service.Root),
                "Online" => _online,
                _ => null,
            }));
        foreach (var tab in Tabs) Nav.Add(tab);
        if (service != null)
        {
            Shaders = new ShaderService(service.Root, () => service.Value("renderer"));
            Shaders.Changed += RefreshRows;
            // Manage install: what the install itself needs now and then, apart from the everyday tabs.
            Nav.Add(new SideNavHeading("Manage install"));
            foreach (var tab in new[]
            {
                (UpdateTab = new SettingsTabViewModel("Update", Update = new UpdateViewModel(service.Root, Shaders))),
                new SettingsTabViewModel("Game files", new GameFilesViewModel(service.Root)),
                new SettingsTabViewModel("Storage", new StorageViewModel(service.Root)),
            }.Concat(service.Arena is { Handoff: not null } arena ? [new SettingsTabViewModel("SSBU Arena", new ArenaViewModel(arena))] : []))
            {
                Tabs.Add(tab);
                Nav.Add(tab);
            }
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
        SelectedEntry = value;
        Screen = null;
        BuildSections();
        BodyChanged();
    }

    // (a heading cannot be chosen: the tab stays as it was)
    partial void OnSelectedEntryChanged(SideNavEntry? value)
    {
        if (value is SettingsTabViewModel tab) SelectedTab = tab;
        else Avalonia.Threading.Dispatcher.UIThread.Post(() => SelectedEntry = SelectedTab);
    }

    partial void OnScreenChanged(PanelViewModel? value) => BodyChanged();

    PanelViewModel? _shownBody;
    bool _visible;

    // The right side changed: the panel that went is told so (the controller pages let go of the pads), the new one
    // is told it is shown.
    void BodyChanged()
    {
        OnPropertyChanged(nameof(Body));
        OnPropertyChanged(nameof(ShowsRows));
        OnPropertyChanged(nameof(Top));
        OnPropertyChanged(nameof(HasTop));
        OnPropertyChanged(nameof(HasBack));
        OnPropertyChanged(nameof(BodyTitle));
        BackText = SelectedTab?.Title ?? "";
        if (ReferenceEquals(_shownBody, Active)) return;
        _shownBody?.OnHidden();
        _shownBody = Active;
        if (_visible) _shownBody?.OnShown();
    }

    [RelayCommand]
    void Back() => Screen = null;

    /// <summary>Escape on the page: a screen's own use first (a capture cancelled), else back to the tab.</summary>
    public bool Escape()
    {
        if (Screen == null) return Top?.Escape() == true;   // (a button waiting for its press is let go)
        if (!Screen.Escape()) Screen = null;
        return true;
    }

    /// <summary>Opens a tab by its name (the Game tab's "Add DLC or change game files" opens Game files).</summary>
    public void ShowTab(string id)
    {
        if (Tabs.FirstOrDefault(t => t.Id == id) is { } tab) SelectedTab = tab;
    }

    void Retranslate()
    {
        PageTitle = UiText.T("Settings").ToUpperInvariant();
        ResetText = UiText.T("Reset defaults");
        foreach (var tab in Tabs) tab.Title = UiText.T(tab.Id);
        foreach (var heading in Nav.OfType<SideNavHeading>()) heading.Title = UiText.T(heading.English).ToUpperInvariant();
        OnPropertyChanged(nameof(BodyTitle));
        BackText = SelectedTab?.Title ?? "";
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
        var specs = ShownSpecs(SelectedTab.Id);
        _shownKeys = specs.Select(s => s.Key).ToArray();
        bool several = specs.Select(s => s.Section).Distinct().Count() > 1;
        Sections.Clear();
        _groups.Clear();
        string tab = SelectedTab.Id;
        foreach (var run in Runs(specs))
        {
            string section = run[0].Section, id = tab + "/" + section;
            bool open = _expanded.TryGetValue(id, out bool was) ? was : OpenAtFirst(tab, section);
            Sections.Add(new SettingsSectionViewModel(several ? UiText.T(section) : "", Grouped(run), open, v => _expanded[id] = v));
        }
    }

    // The rows a tab lists now: a row that does nothing with the others as they are (Wide view at 16:9, Motion between
    // frames at 60 FPS) is left out rather than shown greyed.
    SettingSpec[] ShownSpecs(string tab) => _service!.Rows
        .Where(r => r.Tab == tab && _service.Listed(r.Key) && !(r.Key is "view" or "motion" && !_service.Enabled(r.Key))).ToArray();

    // Unfolded at first: the everyday headings; folded: Advanced's, and ranked's own files.
    static bool OpenAtFirst(string tab, string section) => tab != AdvancedRows.Tab && section != "Ranked game files";

    // A heading's rows, with the switches that belong together as one row of toggles (Services/RowGroups.cs).
    List<SettingRowViewModel> Grouped(List<SettingSpec> run)
    {
        var rows = new List<SettingRowViewModel>();
        var done = new HashSet<string>();
        foreach (var spec in run)
        {
            if (RowGroups.Of(spec.Key) is not { } g) { rows.Add(_rows[spec.Key]); continue; }
            if (!done.Add(g.Key)) continue;
            var toggles = g.Members.Where(m => run.Any(r => r.Key == m.Key) && _rows[m.Key] is SwitchRowViewModel)
                .Select(m => new GroupToggleViewModel((SwitchRowViewModel)_rows[m.Key], m.Short)).ToList();
            if (toggles.Count < 2) { rows.AddRange(toggles.Select(t => (SettingRowViewModel)t.Row)); continue; }
            var group = new SwitchGroupRowViewModel(this, RowGroups.Spec(g, spec), toggles);
            group.Refresh(_service!);
            _groups[g.Key] = group;
            rows.Add(group);
        }
        return rows;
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
        foreach (var group in _groups.Values) group.Refresh(_service);
        _online?.Refresh();
        var keys = SelectedTab == null ? [] : ShownSpecs(SelectedTab.Id).Select(r => r.Key).ToArray();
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
        switch (key)
        {
            case "game_files": ShowTab("Game files"); return;
            case "preload_shaders":
                if (Shaders!.Running) Shaders.Stop();
                else Shaders.Start();
                RefreshRows();
                return;
        }
        Show(_service.Run(key));
    }

    /// <summary>A button row's text when it says what it would do now (Preload shaders: compile, or stop).</summary>
    internal string? ButtonText(string key) => key == "preload_shaders" && Shaders != null
        ? Shaders.Running ? "Stop" : Shaders.Done ? "Compile again" : "Compile shaders"
        : null;

    /// <summary>A row's state line under its help (Preload shaders: ready, or not yet).</summary>
    internal string? Status(string key) => key == "preload_shaders" ? Shaders?.StatusText : null;

    /// <summary>Whether a row's control can be used (the rows whose screens are here, or not yet).</summary>
    internal bool Usable(string key) => key switch
    {
        "preload_shaders" => Shaders?.Available == true,
        _ => true,
    };

    [RelayCommand]
    void ResetDefaults()
    {
        if (_service == null || SelectedTab == null) return;
        var result = _service.Reset(SelectedTab.Id);
        ThemeService.Apply(_service.CurrentTheme);
        RefreshRows();
        Show(result.State == ChangeState.Saved ? new ChangeResult(ChangeState.Pending, "This tab is back to its defaults.") : result);
    }

    public override void OnShown()
    {
        _visible = true;
        Active?.OnShown();
        Shaders?.Refresh();
        ReloadIfChanged();
    }

    public override void OnHidden()
    {
        _visible = false;
        Active?.OnHidden();
    }

    public override void OnWindowActivated()
    {
        Active?.OnWindowActivated();
        Shaders?.Refresh();
        ReloadIfChanged();
    }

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
