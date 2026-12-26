using System.Collections.ObjectModel;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSmash.Core;
using OpenSmash.Core.Arena;
using OpenSmash.Launcher;
using OpenSmash.Launcher2.Controls;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>One of the Play page's modes (the tabs over the hero): Ranked, Vanilla, Modded, HDR. Each has a color of its
/// own, the Play page's accent while it is chosen (Views/PlayView.axaml.cs) and its tab's icon's.</summary>
internal sealed partial class PlayModeViewModel(string id, string title, Geometry icon, Color accent) : ObservableObject
{
    public string Id { get; } = id;
    public Geometry Icon { get; } = icon;
    [ObservableProperty] private string _title = UiText.T(title);
    public string English { get; } = title;
    public Color Accent { get; } = accent;
    public IBrush AccentBrush { get; } = new SolidColorBrush(accent);
}

/// <summary>A launch preset in the Play page's preset pill's list.</summary>
internal sealed partial class PresetOptionViewModel(PresetChoice choice, Action<PresetChoice> choose) : ObservableObject
{
    public PresetChoice Choice { get; } = choice;
    public string Name => Choice.Name;
    public string CountText => Choice.CountText;
    [ObservableProperty] private bool _isCurrent;
    [RelayCommand] void Choose() => choose(Choice);
}

/// <summary>A server region in the Play page's picker: Auto (the nearest) or one of the official lobbies, with its ping and
/// signal bars (4: under 60 ms, 3: under 100, 2: under 160, 1: slower, 0: not measured or no answer).</summary>
internal sealed partial class ServerChoiceViewModel(string id, string label, Action<string> choose) : ObservableObject
{
    public string Id { get; } = id;
    public string Label { get; } = label;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(MsText), nameof(DotMs), nameof(Bar1), nameof(Bar2), nameof(Bar3), nameof(Bar4))] private int _ms = -1;
    [ObservableProperty] private bool _isCurrent;
    /// <summary>Auto's line: the region it picks now.</summary>
    [ObservableProperty] private string _note = "";
    public string MsText => Ms >= 0 ? Ms + " ms" : "";
    /// <summary>The picker's button: "· 44 ms" after the region.</summary>
    public string DotMs => Ms >= 0 ? "·  " + MsText : "";
    public int Bars => Ms < 0 ? 0 : Ms < 60 ? 4 : Ms < 100 ? 3 : Ms < 160 ? 2 : 1;
    public bool Bar1 => Bars >= 1;
    public bool Bar2 => Bars >= 2;
    public bool Bar3 => Bars >= 3;
    public bool Bar4 => Bars >= 4;
    [RelayCommand] void Choose() => choose(Id);
}

/// <summary>A launch preset in the Modded picker (All my mods, or one made on the Mods page).</summary>
internal sealed record PresetChoice(string Id, string Name, int Count)
{
    public override string ToString() => Name;
    public string CountText => string.Format(UiText.T(Count == 1 ? "{0} mod" : "{0} mods"), Count);
}

/// <summary>
/// The Play page: a hero for the chosen mode with its Play button, what it needs first (HDR to install, a sign-in for
/// Ranked), a private room (Host or Join by code) for Vanilla, Modded and HDR, and the Yuzu room when Settings > Online
/// says so. The starts themselves are Services/PlayService.cs; Ranked is SSBU Arena's (ArenaLink.Handoff.PlayAsync).
/// </summary>
/// <summary>A small link under the hero's buttons: its action id and its words.</summary>
internal sealed record HeroLink(string Id, string Text);

/// <summary>A fact under the mode's description, as a chip: the mods on, the online mode, Ranked's tier, rating and rank.
/// An icon or a colored dot before the text; muted: a quieter one (a version).</summary>
internal sealed record HeroChip(string Text, Geometry? Icon = null, IBrush? Dot = null, bool Muted = false)
{
    public bool HasIcon => Icon != null;
    public bool HasDot => Dot != null;
}

internal sealed partial class PlayViewModel : PageViewModel
{
    readonly PlayService? _play;
    readonly SettingsService? _settings;
    readonly ArenaHandoff? _arena;
    readonly Action<string> _openSettings;
    readonly OnlineStatus? _online;
    DateTime _arenaLookedAt;
    bool _shown;

    public IReadOnlyList<PlayModeViewModel> Modes { get; }
    [ObservableProperty] private PlayModeViewModel _selectedMode;

    // ---- the hero
    [ObservableProperty] private string _heading = "";
    [ObservableProperty] private string _description = "";
    /// <summary>Facts under the description (the preset's mods, HDR's version and queue, Ranked's state).</summary>
    [ObservableProperty] private string _detail = "";
    [ObservableProperty] private string _primaryText = "";
    [ObservableProperty] private bool _canPrimary;
    [ObservableProperty] private string _secondaryText = "";
    [ObservableProperty] private bool _hasSecondary;
    [ObservableProperty] private bool _hasPrivate;
    [ObservableProperty] private bool _hasManage;
    [ObservableProperty] private string _manageText = "";
    [ObservableProperty] private bool _hasPresets;
    /// <summary>Modded is chosen: the preset list (when there are presets) and "Manage mods" show.</summary>
    [ObservableProperty] private bool _isModded;
    /// <summary>The Mods page, at a tab (set by the window: Modded's "Manage mods").</summary>
    public Action<string>? OpenMods { get; set; }
    public string ManageModsText => UiText.T("Manage mods and presets");
    /// <summary>Small links under the buttons (Ranked: Send logs, Details, Cancel; HDR: What is HDR?).</summary>
    public ObservableCollection<HeroLink> Links { get; } = new();
    public ObservableCollection<HeroChip> Chips { get; } = new();
    public bool HasChips => Chips.Count > 0;
    /// <summary>The options card over the buttons: the server picker, Modded's preset.</summary>
    public bool HasOptions => HasServerPicker || IsModded;
    public string ServerLabel => UiText.T("Server").ToUpperInvariant();
    public string PresetFieldLabel => UiText.T("Preset").ToUpperInvariant();
    public string PresetsTitle => UiText.T("Preset");
    public bool HasLinks => Links.Count > 0;
    /// <summary>What this start does with the player's mods, under the buttons when the description does not say it
    /// (Ranked: SSBU Arena plays the unmodded game files and refuses modded ones, ARENA.md exit 11); "" for none.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasModsNote))] private string _modsNote = "";
    public bool HasModsNote => ModsNote.Length > 0;
    [ObservableProperty] private PresetChoice? _selectedPreset;
    public ObservableCollection<PresetChoice> Presets { get; } = new();
    /// <summary>The preset pill's list (Modded): the presets, the one played marked.</summary>
    public ObservableCollection<PresetOptionViewModel> PresetOptions { get; } = new();

    /// <summary>What a start is doing now ("Applying the mods"); "" when nothing.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsWorking))] private string _working = "";
    public bool IsWorking => Working.Length > 0;
    [ObservableProperty] private double _workingPercent;
    [ObservableProperty] private bool _workingIndeterminate = true;

    // ---- where the start plays online (Change: Settings > Online), and how busy it is there (the strip at the bottom)
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasOnlineLine))] private string _onlineLine = "";
    /// <summary>The server picker (the official servers: Auto or a region, with pings), by the online line.</summary>
    public ObservableCollection<ServerChoiceViewModel> Servers { get; } = new();
    [ObservableProperty] private bool _hasServerPicker;
    /// <summary>The online line's Change (Settings > Online): not by the picker, which changes it there, nor on HDR.</summary>
    [ObservableProperty] private bool _showsChange;
    /// <summary>The picker's button: the region it plays on now, with its ping and bars.</summary>
    [ObservableProperty] private ServerChoiceViewModel? _currentServer;
    public string ServerTitle => UiText.T("Server");
    public string ServerTip => UiText.T("Where you play online: Auto picks the nearest. The bars and times are your ping to each.");
    DateTime _measuredAt = DateTime.MinValue;
    int[]? _measured;
    public bool HasOnlineLine => OnlineLine.Length > 0;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasLive))] private string _liveText = "";
    public bool HasLive => LiveText.Length > 0;

    /// <summary>Ranked's leaderboard, at the right while the Ranked mode is shown.</summary>
    public LeaderboardViewModel? Board { get; }
    public bool ShowsBoard => Board != null && SelectedMode.Id == "ranked" && !IsPrivateOpen && !IsRoomOpen;
    [ObservableProperty] private bool _isLive;
    [ObservableProperty] private string _liveTip = "";
    public string ChangeText => UiText.T("Change");

    // ---- the strip at the bottom
    [ObservableProperty] private string _readyText = "";
    [ObservableProperty] private bool _isReady;
    [ObservableProperty] private string _statusText = "";

    // ---- the private room and the Yuzu room panels
    public PrivateRoomViewModel PrivateRoom { get; }
    public YuzuRoomViewModel? Room { get; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsBoard))] private bool _isPrivateOpen;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsBoard))] private bool _isRoomOpen;

    /// <summary>The game's window opened: the launcher gets out of the way (MainWindow minimizes itself).</summary>
    public event Action? StepAside;
    /// <summary>The game ended: the launcher comes back.</summary>
    public event Action? ComeBack;

    public string PrivateText => UiText.T("Private room");
    public string PresetLabel => UiText.T("Preset");
    public string BackText => UiText.T("Back");
    public string PlayLogText => UiText.T("Play log");
    public string GameFilesText => UiText.T("Check game files");
    public string ReportText => UiText.T("Report a problem");
    public string ReportTip => UiText.T("Opens build\\play.log in its folder and the bug form on GitHub.");
    public string NoProjectText => UiText.T("No OpenSmash folder was found. Start the launcher with --project followed by your OpenSmash folder.");
    public bool HasProject => _play != null;

    public PlayViewModel(PlayService? play, SettingsService? settings, Action<string> openSettings, OnlineStatus? online = null)
    {
        _play = play;
        _online = online;
        if (play != null) Board = new LeaderboardViewModel(play.Account, online);
        if (online != null) online.Changed += () => Dispatcher.UIThread.Post(Refresh);
        _settings = settings;
        _openSettings = openSettings;
        _arena = play?.Arena?.Handoff;
        Modes =
        [
            new("ranked", "Ranked", Icons.TrophySolid, Color.Parse("#FF502E")),
            new("vanilla", "Vanilla", Icons.GamepadSolid, Color.Parse("#FFBD45")),
            new("modded", "Modded", Icons.Puzzle, Color.Parse("#469BFF")),
            new("hdr", "HDR", Icons.Zap, Color.Parse("#46DD99")),
        ];
        // (the mode played last, as every launcher keeps it: build\launch_mode.txt)
        string? lastMode = play != null ? LastMode.Load(play.Root) : null;
        _selectedMode = Modes.FirstOrDefault(m => m.Id == lastMode && (m.Id != "ranked" || play?.Arena?.Handoff != null))
                        ?? Modes[play?.Arena?.Handoff == null ? 1 : 0];
        PrivateRoom = new PrivateRoomViewModel(this, play?.Root);
        if (play != null && OperatingSystem.IsWindows())
        {
            Room = new YuzuRoomViewModel(play, () => _openSettings("Online"));
            Room.Load();
        }
        if (play != null)
        {
            play.Changed += () => Dispatcher.UIThread.Post(Refresh);
            play.GameShown += () => Dispatcher.UIThread.Post(() => StepAside?.Invoke());
            play.GameEnded += () => Dispatcher.UIThread.Post(() => ComeBack?.Invoke());
            play.Account.Changed += () => Dispatcher.UIThread.Post(Refresh);
        }
        if (_arena != null)
        {
            ArenaKind last = default;
            _arena.StateChanged += (_, s) => Dispatcher.UIThread.Post(() =>
            {
                // (SSBU Arena's game opened or ended: the launcher steps aside and comes back as for OpenSmash's)
                var kind = s.Kind == ArenaStateKind.Playing ? ArenaKind.Playing : ArenaKind.Other;
                if (kind != last) { if (kind == ArenaKind.Playing) StepAside?.Invoke(); else if (last == ArenaKind.Playing) ComeBack?.Invoke(); }
                last = kind;
                Refresh();
            });
        }
        UiText.Changed += () =>
        {
            foreach (var mode in Modes) mode.Title = UiText.T(mode.English);
            LoadPresets();
            Refresh();
        };
        LoadPresets();
        Refresh();
    }

    enum ArenaKind { Other, Playing }

    partial void OnSelectedModeChanged(PlayModeViewModel value)
    {
        IsPrivateOpen = false;
        OnPropertyChanged(nameof(ShowsBoard));
        if (_shown && value.Id == "ranked") Board?.OnShown();
        Refresh();
    }

    partial void OnSelectedPresetChanged(PresetChoice? value)
    {
        foreach (var option in PresetOptions) option.IsCurrent = option.Choice == value;
        Refresh();
    }

    public override void OnShown()
    {
        if (!_shown) { _shown = true; _online?.Start(); }
        if (SelectedMode.Id == "ranked") Board?.OnShown();
        Room?.Load();
        LoadPresets();
        Refresh();
        if (_arena != null && !_arena.Busy && DateTime.UtcNow - _arenaLookedAt > TimeSpan.FromSeconds(30))
        {
            _arenaLookedAt = DateTime.UtcNow;
            _ = Look();
        }
    }

    async Task Look()
    {
        try { await _arena!.RefreshAsync(); }
        catch (Exception error) { AppLog.Write("arena: " + error.Message); }
    }

    public override void OnWindowActivated() => Refresh();

    // ---------------------------------------------------------------- the server picker

    void LoadServers(OnlinePlace place)
    {
        string root = _play!.Root;
        if (Servers.Count == 0)
        {
            // (Auto, then each region: the short names the strip uses; Settings' row has the regions only)
            Servers.Add(new ServerChoiceViewModel(ServerRegion.Auto, UiText.T("Auto"), ChooseServer));
            foreach (var region in ServerRegion.All) Servers.Add(new ServerChoiceViewModel(region.Id, UiText.T(region.Label), ChooseServer));
        }
        string current = ServerRegion.Setting(root);
        var (picked, pickedMs) = ServerRegion.AutoPick(root);
        if (_measured != null && ServerRegion.Pick(_measured, picked) is { } now) (picked, pickedMs) = (now, _measured[Array.IndexOf(ServerRegion.All, now)]);
        foreach (var server in Servers)
        {
            server.IsCurrent = server.Id == current;
            if (server.Id != ServerRegion.Auto) continue;
            server.Note = picked != null ? string.Format(UiText.T("Nearest: {0}"), UiText.T(picked.Label)) : UiText.T("The nearest region");
            server.Ms = pickedMs;
        }
        var chosen = Servers.FirstOrDefault(x => x.IsCurrent) ?? Servers[0];
        // (the button: Auto says the region it picks, "Auto (NA East) · 44 ms")
        CurrentServer = chosen.Id == ServerRegion.Auto && picked != null
            ? new ServerChoiceViewModel(chosen.Id, string.Format(UiText.T("Auto ({0})"), UiText.T(picked.Label)), ChooseServer) { Ms = pickedMs }
            : chosen;
        if (DateTime.UtcNow - _measuredAt > TimeSpan.FromMinutes(2)) _ = MeasureServersAsync();
    }

    /// <summary>Each region's ping (the launcher's own measure: OpenSmash.Core ServerRegion, a few UDP asks to each lobby).</summary>
    public async Task MeasureServersAsync()
    {
        _measuredAt = DateTime.UtcNow;
        int[] ms;
        try { ms = await ServerRegion.MeasureAll(); }
        catch (Exception e) { AppLog.Write("play: ping: " + e.Message); return; }
        Dispatcher.UIThread.Post(() =>
        {
            _measured = ms;
            for (int i = 0; i < ServerRegion.All.Length; i++)
                if (Servers.FirstOrDefault(x => x.Id == ServerRegion.All[i].Id) is { } server) server.Ms = ms[i];
            Refresh();
        });
    }

    public void ServersOpened()
    {
        if (DateTime.UtcNow - _measuredAt > TimeSpan.FromSeconds(60)) _ = MeasureServersAsync();
    }

    void ChooseServer(string id)
    {
        if (_settings == null || _play == null) return;
        // (Auto is no choice of Settings' row, which shows the region Auto plays on: the file is written here)
        var result = id == ServerRegion.Auto ? _settings.ChooseAutoRegion() : _settings.Change("region", id);
        if (result.State == ChangeState.Refused) AppLog.Write("play: server: " + result.Message);
        _online?.Kick();
        Refresh();
    }

    public override void OnHidden()
    {
        if (_shown) { _shown = false; _online?.Stop(); }
    }

    [RelayCommand]
    void ChangeOnline() => _openSettings("Online");

    void LoadPresets()
    {
        if (_play == null) return;
        var presets = _play.Presets();
        string keep = SelectedPreset?.Id ?? _play.ModdedPreset();
        Presets.Clear();
        var (on, _) = _play.ModCounts();
        Presets.Add(new PresetChoice(LaunchPresets.AllId, UiText.T("All my mods"), presets.Base?.Mods.Count ?? on));
        foreach (var p in presets.Presets)
            Presets.Add(new PresetChoice(p.Id, p.Name + (presets.Default == p.Id ? "  ★" : ""), p.Mods.Count));
        PresetOptions.Clear();
        foreach (var choice in Presets) PresetOptions.Add(new PresetOptionViewModel(choice, c => SelectedPreset = c));
        SelectedPreset = Presets.FirstOrDefault(p => p.Id == keep) ?? Presets[0];
        foreach (var option in PresetOptions) option.IsCurrent = option.Choice == SelectedPreset;
    }

    // ---------------------------------------------------------------- the stage behind the hero

    /// <summary>The fighters on the stage (Controls/FighterStage.cs), in the order they take it.</summary>
    [ObservableProperty] private IReadOnlyList<StageFigure> _stageFigures = [];
    /// <summary>The mode's stage behind the fighters (FighterArt.Stages), or none.</summary>
    [ObservableProperty] private Bitmap? _stageBackdrop;
    /// <summary>(tests) the stage's art is being looked for</summary>
    [ObservableProperty] private bool _isStageLoading;
    /// <summary>The game is running: the stage stops moving.</summary>
    [ObservableProperty] private bool _isGameRunning;

    const int StageCount = 12, FewestOnStage = 3;
    // (the pool shuffled once for the launcher's run and dealt to the modes in turn, so no fighter is on two modes' stages)
    string[]? _deck;
    readonly Dictionary<string, string[]> _stagePicks = new();
    IReadOnlyList<string>? _mains;
    string _stageAsked = "";
    int _stageAsk;

    static string BackdropOf(string mode) => mode switch
    {
        "ranked" => "end",
        "vanilla" => "battlefield",
        "modded" => "zelda_skyward",
        _ => "poke_stadium2",
    };

    // Ranked: the player's own ranked fighters and no one else, the most played first (SSBU Arena's; until it has
    // answered, the ones it gave last time, so the stage does not start with someone else). With fewer than three, others
    // after them, so there is still a cut to make; with none (not signed in, not placed), as the other modes.
    // The other modes: fighters dealt at random, kept for the mode while the launcher runs. A few more than shown, for
    // any without art.
    IReadOnlyList<string> StageKeys(string mode)
    {
        if (mode != "ranked") return Picks(mode);
        _mains ??= FighterArt.KeptMains(_play?.Root).Select(Fighters.Key).OfType<string>().Select(FighterArt.Stands).Distinct().ToList();
        if (_online?.Ranked is { } row)
        {
            var now = row.Fighters.OrderByDescending(f => f.Games).Select(f => Fighters.Key(f.Fighter)).OfType<string>()
                .Select(FighterArt.Stands).Distinct().ToList();
            if (!now.SequenceEqual(_mains)) FighterArt.KeepMains(_play?.Root, _mains = now);
        }
        if (_mains.Count == 0) return Picks(mode);
        return _mains.Concat(Picks(mode).Where(k => !_mains.Contains(k)).Take(Math.Max(0, FewestOnStage - _mains.Count))).ToList();
    }

    string[] Picks(string mode)
    {
        if (_stagePicks.TryGetValue(mode, out var picks)) return picks;
        _deck ??= FighterArt.Pool.OrderBy(_ => Random.Shared.Next()).ToArray();
        int from = _stagePicks.Count * (StageCount + 2);
        return _stagePicks[mode] = Enumerable.Range(from, StageCount + 2).Select(i => _deck[i % _deck.Length]).ToArray();
    }

    void UpdateStage()
    {
        var keys = StageKeys(SelectedMode.Id);
        string backdrop = BackdropOf(SelectedMode.Id);
        string ask = backdrop + ":" + string.Join(",", keys);
        if (ask == _stageAsked) return;
        _stageAsked = ask;
        int asked = ++_stageAsk;
        IsStageLoading = true;
        _ = LoadStageAsync(keys, backdrop, asked);
    }

    async Task LoadStageAsync(IReadOnlyList<string> keys, string backdrop, int asked)
    {
        var art = await FighterArt.LoadAsync(_play?.Root, keys);
        var stage = await FighterArt.LoadStageAsync(_play?.Root, backdrop);
        Dispatcher.UIThread.Post(() =>
        {
            if (asked != _stageAsk) return;
            // (the ones with art; the stage's own figures only when none has any, rather than a mix of the two)
            var withArt = keys.Where(art.ContainsKey).Select(k => new StageFigure(k, art[k], Fighters.Name(k))).Take(StageCount).ToList();
            StageFigures = withArt.Count > 0 ? withArt : keys.Take(3).Select(k => new StageFigure(k, null)).ToList();
            StageBackdrop = stage;
            IsStageLoading = false;
        });
    }

    // ---------------------------------------------------------------- what the hero says

    void Refresh()
    {
        UpdateStage();
        ModsNote = "";
        if (_play == null)
        {
            (Heading, Description, Detail) = (SelectedMode.Title.ToUpperInvariant(), NoProjectText, "");
            (PrimaryText, CanPrimary, HasSecondary, HasPrivate, HasManage, HasPresets) = (UiText.T("Play"), false, false, false, false, false);
            return;
        }
        bool busy = _play.Busy || _play.Playing;
        IsGameRunning = _play.Playing;
        bool room = _play.RoomMode;
        Links.Clear();
        HasSecondary = false;
        HasManage = false;
        HasPresets = false;
        IsModded = SelectedMode.Id == "modded";
        HasPrivate = !room && !busy && _play.Built;
        var place = _online?.Place();
        var chips = new List<HeroChip>();
        var (modsOn, modsAll) = _play.ModCounts();
        string online = room
            ? string.Format(UiText.T("Online: the Yuzu room {0}"), Room?.ServerText ?? "")
            : place != null ? string.Format(UiText.T("Online: {0}"), place.Short) : "";
        OnlineLine = online;
        Live(place);
        // (the official servers: the region is the picker's, the line says the rest; HDR's queue has its own region)
        HasServerPicker = !room && place is { Official: true } && SelectedMode.Id != "hdr" && _settings != null;
        ShowsChange = !HasServerPicker && SelectedMode.Id != "hdr";
        if (HasServerPicker)
        {
            LoadServers(place!);
            OnlineLine = "";
            chips.Add(place!.Lobby == "private"
                ? new HeroChip(place.Mode + "  ·  " + string.Format(UiText.T("code {0}"), place.Code), Icons.Users)
                : new HeroChip(place.Mode, Icons.Globe));
        }
        switch (SelectedMode.Id)
        {
            case "ranked":
                HasPrivate = false;
                RankedHero();
                OnlineLine = "";
                // (Ranked plays on its own servers: the online mode is not its)
                chips.Clear();
                if (place != null && _online != null) chips.AddRange(RankedChips(place, _online, server: !HasServerPicker));
                if (_arena?.State.Version is { } arenaVersion) chips.Add(new HeroChip("SSBU Arena v" + arenaVersion, Muted: true));
                // (not "incompatible mods are skipped": Ranked loads none of them, compatible or not)
                ModsNote = UiText.T("Your mods stay off in Ranked: SSBU Arena plays the unmodded game.");
                break;
            case "vanilla":
                Heading = UiText.T("Vanilla").ToUpperInvariant();
                Description = UiText.T("The game as it shipped, with no mods: the same for everyone online.");
                Detail = "";
                PrimaryText = UiText.T(room ? "Join the room" : "Play");
                CanPrimary = !busy && !_play.HdrBusy;
                break;
            case "modded":
            {
                Heading = UiText.T("Modded").ToUpperInvariant();
                Description = UiText.T("Your mods and plugins. Online, the players you meet need the same ones.");
                HasPresets = Presets.Count > 1;
                string preset = SelectedPreset is { Id: not LaunchPresets.AllId } p
                    ? string.Format(UiText.T("{0} in the preset"), p.CountText)
                    : string.Format(UiText.T("{0} of {1} mods on"), modsOn, modsAll);
                Detail = "";
                chips.Insert(0, new HeroChip(preset, Icons.Layers));
                PrimaryText = UiText.T(room ? "Join the room" : "Play modded");
                CanPrimary = !busy && !_play.HdrBusy;
                break;
            }
            case "hdr":
                HdrHero(busy);
                if (!room && place != null) { OnlineLine = ""; chips.Add(new HeroChip(HdrPlace(place), Icons.Globe)); }
                break;
        }
        if (busy && SelectedMode.Id != "ranked") CanPrimary = false;
        if (_play.Playing && SelectedMode.Id != "ranked") { PrimaryText = UiText.T("Back to the game"); CanPrimary = true; HasPrivate = false; }
        if (!_play.Built && SelectedMode.Id != "ranked") { CanPrimary = false; HasPrivate = false; }

        string version = _play.GameVersion();
        IsReady = _play.Built;
        ReadyText = UiText.T(_play.Playing ? "PLAYING" : _play.Built ? "READY" : "NOT BUILT");
        SetChips(chips);
        OnPropertyChanged(nameof(HasOptions));
        var parts = new List<string>();
        if (version.Length > 0) parts.Add(string.Format(UiText.T("Game {0}"), version));
        parts.Add("OpenSmash " + InstallVersion.Text(_play.Root));
        parts.Add(string.Format(UiText.T(modsOn == 1 ? "{0} mod on" : "{0} mods on"), modsOn));
        if (_play.Built) parts.Add(UiText.T("F1 opens the game's menu"));
        StatusText = string.Join("   ·   ", parts);
        OnPropertyChanged(nameof(HasLinks));
    }

    // "● NA East · 37 players · 4 open rooms" in the strip at the bottom (the official servers), or where it plays instead.
    void Live(OnlinePlace? place)
    {
        if (place == null || _online == null) { (LiveText, IsLive) = ("", false); return; }
        LiveTip = UiText.T("Settings > Online");
        if (!place.Official)
        {
            LiveText = place.Mode;
            IsLive = place.Lobby != "offline";
            return;
        }
        string numbers = _online.NumbersText(place, brief: true);
        IsLive = _online.Asked && !_online.LobbyDown;
        LiveText = IsLive ? place.RegionLabel + (numbers.Length > 0 ? "  ·  " + numbers : "") : numbers.Length > 0 ? numbers : place.RegionLabel;
        LiveTip = IsLive ? UiText.T("Online now on the official servers") : numbers;
    }

    // What HDR's start plays on (OpenSmash.Core HdrQueue): its own Quickplay queue on the official servers, else the
    // player's choice. A leftover hdr1-3 is that queue too.
    string HdrPlace(OnlinePlace place)
    {
        var (kind, code, region) = HdrQueue.State(_play!.Root);
        return kind switch
        {
            HdrQueue.Kind.Queue => string.Format(UiText.T("HDR queue · {0} ({1})"), HdrQueue.LabelOf(region), code),
            HdrQueue.Kind.Own when OnlineStatus.IsHdrCode(code) => string.Format(UiText.T("HDR queue · {0} ({1})"), OnlineStatus.HdrRegion(code), code),
            HdrQueue.Kind.Off => UiText.T("Quickplay off (hdr.py quickplay off)"),
            _ => place.Short,
        };
    }

    // Ranked: SSBU Arena's servers in this region (the ping), and the player's tier, rating and rank once placed.
    static IEnumerable<HeroChip> RankedChips(OnlinePlace place, OnlineStatus online, bool server)
    {
        if (server) yield return new HeroChip(place.Ms >= 0 ? place.ServerText : place.RegionLabel, Icons.Wifi);
        if (online.Ranked is not { } r) yield break;
        if (r.Tier.Length > 0)
            yield return new HeroChip(r.Tier, Dot: r.TierColor is { } c && Color.TryParse(c, out var color) ? new SolidColorBrush(color) : Brushes.Gray);
        yield return new HeroChip(string.Format(UiText.T("{0} rating"), RankedBoard.RatingShown(r)), Icons.Star);
        yield return new HeroChip(string.Format(UiText.T("Rank #{0}"), r.Rank), Icons.Trophy);
    }

    // (only when they changed: Refresh runs on every online update)
    void SetChips(List<HeroChip> chips)
    {
        if (chips.Select(c => c.Text).SequenceEqual(Chips.Select(c => c.Text))) return;
        Chips.Clear();
        foreach (var chip in chips) Chips.Add(chip);
        OnPropertyChanged(nameof(HasChips));
    }

    void HdrHero(bool busy)
    {
        var hdr = _play!.Hdr();
        Heading = "HEWDRAW REMIX";
        Links.Add(new HeroLink("hdr-about", UiText.T("What is HDR?")));
        Description = UiText.T("The competitive overhaul. It runs alone: your other mods stay off while you play it.");
        CanPrimary = !busy;
        switch (hdr.Phase)
        {
            case HdrPhase.NotInstalled:
            case HdrPhase.Incomplete:
                Detail = string.Format(UiText.T(hdr.Phase == HdrPhase.Incomplete ? "HDR's install did not finish. {0} to download." : "Not installed. {0} to download."),
                    PlayService.Size(hdr.DownloadBytes) is { Length: > 0 } size ? size : UiText.T("Nothing"));
                PrimaryText = UiText.T(hdr.Phase == HdrPhase.Incomplete ? "Finish installing HDR" : "Install HDR");
                HasPrivate = false;
                break;
            case HdrPhase.Working:
                Detail = UiText.T("HDR is being installed or removed: the card at the bottom right shows how far.");
                PrimaryText = UiText.T("Working…");
                CanPrimary = false;
                HasPrivate = false;
                break;
            default:
                bool update = hdr.Phase == HdrPhase.UpdateAvailable;
                Detail = string.Format(UiText.T("HDR {0}."), hdr.Installed)
                         + (update ? "  " + string.Format(UiText.T("OpenSmash now plays {0} ({1}): you are asked before it starts."), hdr.Pinned, PlayService.Size(hdr.DownloadBytes)) : "");

                PrimaryText = UiText.T("Play HDR");
                HasSecondary = update && !busy;
                SecondaryText = UiText.T("Update HDR");
                HasManage = !busy;
                ManageText = UiText.T("Remove HDR");
                break;
        }
    }

    // Ranked's buttons are SSBU Arena's state: an action each (RankedAction), as the Windows launcher's RANKED card has
    // them (LauncherForm.Arena.cs ArenaButtons): a fix of its own for each error SSBU Arena offers one for.
    string _rankedPrimary = "", _rankedSecondary = "";
    bool _rankedOffline;

    void RankedHero()
    {
        Heading = UiText.T("Ranked 1v1").ToUpperInvariant();
        Description = UiText.T("Online ranked matches on SSBU Arena's servers, with your rating and tier.");
        var account = _play!.Account;
        var plan = _arena == null
            ? new RankedPlan(OperatingSystem.IsWindows() ? "Ranked is not set up on this PC." : "Ranked plays on Windows only for now.")
            : Plan(_arena.State, account.SignedIn, account.Available, account.Busy, account.Name);
        Detail = UiText.T(plan.Detail);
        (_rankedPrimary, PrimaryText, CanPrimary) = (plan.Primary, UiText.T(plan.PrimaryText), plan.PrimaryOn);
        (_rankedSecondary, SecondaryText, HasSecondary) = (plan.Secondary, UiText.T(plan.SecondaryText), plan.Secondary.Length > 0);
        foreach (var (id, text) in plan.Links) Links.Add(new HeroLink(id, UiText.T(text)));
        if (_play.Busy || _play.Playing) { CanPrimary = false; HasSecondary = false; }
    }

    /// <summary>What Ranked's hero says and which buttons it has, for SSBU Arena's state (English: translated when shown).</summary>
    internal sealed record RankedPlan(string Detail)
    {
        public string Primary { get; set; } = "";
        public string PrimaryText { get; set; } = "Play Ranked";
        public bool PrimaryOn { get; set; }
        public string Secondary { get; set; } = "";
        public string SecondaryText { get; set; } = "";
        public List<(string Id, string Text)> Links { get; } = new();
    }

    internal static RankedPlan Plan(ArenaState s, bool signedIn, bool canSignIn, bool signingIn, string name)
    {
        bool v2 = s.Protocol >= 2;
        string version = s.Version == null ? "" : "v" + s.Version;
        var plan = new RankedPlan(s.Kind switch
        {
            ArenaStateKind.Checking => "Looking at Ranked's install…",
            ArenaStateKind.NotSupported => "Ranked plays on Windows only for now.",
            ArenaStateKind.NotInstalled => "Ranked is not set up yet: it is built from your OpenSmash files (about 4 GB).",
            ArenaStateKind.Incomplete => "Ranked's setup did not finish. It goes on where it stopped.",
            ArenaStateKind.Installing => s.Progress is { } progress ? $"{progress.Title ?? "Setting up…"} · {progress.Percent:0}%" : "Setting up…",
            ArenaStateKind.Starting => s.Progress?.Title is { Length: > 0 } step ? step : "Starting…",
            ArenaStateKind.Playing => s.Play?.Online == false ? "Playing offline." : "Playing online.",
            ArenaStateKind.UpdateAvailable when s.UpdateRequired => $"An update is needed to play ({version} → v{s.LatestVersion}).",
            ArenaStateKind.Error when s.Offer == ArenaOffer.SignIn => "Sign in to OpenSmash to play Ranked online, or play offline.",
            ArenaStateKind.Error => s.Message is { Length: > 0 } m ? m : ArenaViewModel.ErrorText(s.ErrorName),
            // (the version is a chip, the account is in the top bar)
            _ => signedIn ? "" : "Online needs your OpenSmash account.",
        });
        void Main(string id, string text, bool on = true) { plan.Primary = id; plan.PrimaryText = text; plan.PrimaryOn = on; }
        void Second(string id, string text) { plan.Secondary = id; plan.SecondaryText = text; }
        void Link(string id, string text) => plan.Links.Add((id, text));
        void SignInOrPlay()
        {
            if (signedIn) Main("play", "Play Ranked");
            else Main("signin", signingIn ? "Signing in…" : "Sign in to play", canSignIn && !signingIn);
            if (v2) Second("offline", "Play offline");
        }
        switch (s.Kind)
        {
            case ArenaStateKind.NotInstalled: Main("install", "Set up Ranked"); break;
            case ArenaStateKind.Incomplete: Main("install", "Finish setting up Ranked"); break;
            case ArenaStateKind.Installing:
                Main("", s.Operation == "update" ? "Updating Ranked…" : "Setting up Ranked…", false);
                Link("cancel", "Cancel");
                break;
            case ArenaStateKind.Starting: Main("", "Starting…", false); Link("cancel", "Cancel"); break;
            case ArenaStateKind.Playing: Main("", "Ranked is running", false); break;
            case ArenaStateKind.UpdateAvailable when s.UpdateRequired: Main("update", "Update Ranked"); break;
            case ArenaStateKind.Error:
                switch (s.Offer)
                {
                    case ArenaOffer.Retry: case ArenaOffer.RetryLater: case ArenaOffer.CloseArena: case ArenaOffer.CloseGame:
                    case ArenaOffer.FreeSpace: case ArenaOffer.FinishOpenSmashSetup: case ArenaOffer.NewTicket:
                        Main("retry", "Try again"); break;
                    case ArenaOffer.OtherFolder: Main("folder", "Choose a folder…"); break;
                    case ArenaOffer.RepairOpenSmashFiles: Main("verify", "Check game files"); Second("retry", "Try again"); break;
                    case ArenaOffer.Install: Main("install", "Set up Ranked"); break;
                    case ArenaOffer.OpenSettings: Main("settings", "Ranked's online settings"); break;
                    case ArenaOffer.RepairFiles:
                        Main("fix", "Repair");
                        if (s.ErrorCode == ArenaCodes.ArenaMenu) Second("origmenu", "Play with the original menu");
                        break;
                    case ArenaOffer.InstallCodecs: Main("fix", "Install codecs"); break;
                    case ArenaOffer.RepairCode: Main("fix", "Rebuild Ranked"); break;
                    case ArenaOffer.Setup: Main("install", "Link the game files again"); break;
                    case ArenaOffer.SignIn:
                        Main("signin", signingIn ? "Signing in…" : "Sign in", canSignIn && !signingIn);
                        if (v2) Second("offline", "Play offline");
                        break;
                    default:
                        if (s.Installed && s.Ready) SignInOrPlay();
                        else Main("retry", "Try again");
                        break;
                }
                if (s.Installed && v2) Link("logs", "Send logs");
                if (s.Message is { Length: > 0 } || s.ErrorCode != null) Link("details", "Details");
                break;
            case ArenaStateKind.Checking: case ArenaStateKind.NotSupported: break;
            default:   // Ready, or an update that can wait
                SignInOrPlay();
                if (s.Kind == ArenaStateKind.UpdateAvailable) Link("update", $"Update to v{s.LatestVersion}");
                break;
        }
        return plan;
    }

    // ---------------------------------------------------------------- the buttons

    [RelayCommand]
    async Task Primary()
    {
        if (_play == null || !CanPrimary) return;
        if (SelectedMode.Id != "ranked" && await BackToGame()) return;
        switch (SelectedMode.Id)
        {
            case "ranked": await RankedAction(_rankedPrimary); break;
            case "vanilla":
            case "modded":
                if (_play.RoomMode) { OpenRoom(); break; }
                await Start(new PlayStart(SelectedMode.Id == "vanilla" ? PlayMode.Vanilla : PlayMode.Modded, SelectedPreset?.Id));
                break;
            case "hdr":
                var phase = _play.Hdr().Phase;
                if (phase is HdrPhase.NotInstalled or HdrPhase.Incomplete) await _play.InstallHdrAsync();
                else await Start(new PlayStart(PlayMode.Hdr));
                break;
        }
    }

    [RelayCommand]
    async Task Secondary()
    {
        if (_play == null) return;
        if (SelectedMode.Id == "ranked") await RankedAction(_rankedSecondary);
        else if (SelectedMode.Id == "hdr") await _play.InstallHdrAsync();
    }

    [RelayCommand]
    async Task Manage()
    {
        if (_play != null && SelectedMode.Id == "hdr") await _play.UninstallHdrAsync();
    }

    // Play while the game runs: its window to the front instead (the Windows launcher's BringGameToFront). True when it was.
    async Task<bool> BackToGame()
    {
        if (_play == null || !(_play.Playing || Tools.GameRunning(_play.Root))) return false;
        if (!Tools.BringGameToFront(_play.Root))
            await Dialogs.Instance.TellAsync("Not now", UiText.T("The game is running already, but its window could not be brought forward. Close it first to start another way."));
        return true;
    }

    [RelayCommand]
    async Task Link(string id)
    {
        switch (id)
        {
            case "hdr-about": Tools.Open("https://github.com/HDR-Development/HewDraw-Remix"); break;
            default: await RankedAction(id); break;
        }
    }

    /// <summary>One of Ranked's buttons (RankedHero says which is where).</summary>
    async Task RankedAction(string id)
    {
        if (_arena == null || _play == null || id.Length == 0) return;
        var s = _arena.State;
        try
        {
            switch (id)
            {
                case "install": await _arena.InstallAsync(); break;
                case "update":
                    if (s.GameRunning || _arena.Busy) { await Dialogs.Instance.TellAsync("Not now", UiText.T("Close SSBU Arena's game first.")); break; }
                    await _arena.UpdateAsync();
                    break;
                case "folder":
                    if (await Pickers.FolderAsync(UiText.T("Where SSBU Arena is installed (about 4 GB)")) is { } dir) await _arena.InstallAsync(dir);
                    break;
                case "cancel": _arena.Cancel(); break;
                case "play": await PlayRanked(offline: false); break;
                case "offline": await PlayRanked(offline: true); break;
                case "origmenu": await PlayRanked(_rankedOffline, originalMenu: true); break;
                case "signin":
                    await _play.Account.SignInAsync();
                    if (_play.Account.SignedIn) await PlayRanked(offline: false);
                    else if (_play.Account.Problem.Length > 0) await Dialogs.Instance.TellAsync("Not signed in", UiText.T(_play.Account.Problem));
                    break;
                case "retry":
                    string op = s.Operation ?? "";
                    if (op == "install") await _arena.InstallAsync();
                    else if (op == "update") await _arena.UpdateAsync();
                    else if (op == "play") await PlayRanked(_rankedOffline);
                    else if (op.StartsWith("action:", StringComparison.Ordinal)) await Fix(op[7..], thenPlay: false);
                    else await _arena.RefreshAsync(forceRelease: true);
                    break;
                case "fix":
                    await Fix(s.ErrorAction ?? s.Offer switch
                    {
                        ArenaOffer.InstallCodecs => "install-codecs",
                        ArenaOffer.RepairCode => "repair-code",
                        _ => "repair-files",
                    }, thenPlay: s.Operation == "play");
                    break;
                case "verify": _openSettings("Game files"); break;
                case "settings": _openSettings("Online"); break;
                case "logs":
                    var page = await _arena.OpenPageAsync("settings:help", new ArenaAccount(_play.Account.Account));
                    if (page.ErrorCode is int code)
                        await Dialogs.Instance.TellAsync("SSBU Arena", UiText.T(code == ArenaCodes.Busy ? "Close SSBU Arena's window first." : ArenaViewModel.ErrorText(ArenaCodes.Name(code))));
                    break;
                case "details": await Dialogs.Instance.TellAsync("SSBU Arena", ArenaViewModel.DetailLines(s)); break;
            }
        }
        catch (Exception error)
        {
            AppLog.Write("ranked " + id + ": " + error);
            await Dialogs.Instance.TellAsync("Ranked", error.Message);
        }
        Refresh();
    }

    // An SSBU Arena action (repair, codecs, rebuild); asked by a Play's error, Play again after it.
    async Task Fix(string action, bool thenPlay)
    {
        var end = await _arena!.RunActionAsync(action);
        if (thenPlay && end.Kind is ArenaStateKind.Ready or ArenaStateKind.UpdateAvailable && !end.UpdateRequired) await PlayRanked(_rankedOffline);
    }

    async Task PlayRanked(bool offline, bool originalMenu = false)
    {
        if (_play == null || _arena == null) return;
        if (_play.Playing || Tools.GameRunning(_play.Root))
        {
            await Dialogs.Instance.TellAsync("Not now", UiText.T("Close OpenSmash's game first."));
            return;
        }
        // (Ranked never plays with HDR's workspace: the normal one back first)
        await _play.LeaveHdrAsync(step => Working = step);
        Working = "";
        _rankedOffline = offline;
        LastMode.Save(_play.Root, "ranked");
        var end = await _arena.PlayAsync(new ArenaAccount(_play.Account.Account), new ArenaPlayOptions
        {
            Offline = offline, AllowOriginalMenu = originalMenu,
            // (OpenSmash's "Send crash reports" is SSBU Arena's too: off here, nothing is uploaded)
            UploadCrash = !LastMode.SaysOff(Path.Combine(_play.Root, "config", "crash_reports.txt")),
        });
        if (end.Kind == ArenaStateKind.Error && end.Offer != ArenaOffer.SignIn && end.Message is { Length: > 0 } message)
            await Dialogs.Instance.TellAsync("Ranked did not start", ArenaHandoff.WithFullLogPaths(message, end.InstallDir));
        else if (end.Play?.HintMessage is { Length: > 0 } hint)
            await Dialogs.Instance.TellAsync("Ranked", hint);
        Refresh();
    }

    internal async Task Start(PlayStart start)
    {
        if (_play == null) return;
        IsPrivateOpen = false;
        if (await BackToGame()) return;
        LastMode.Save(_play.Root, start.Mode switch { PlayMode.Hdr => "hdr", PlayMode.Modded => "modded", _ => "vanilla" });
        await _play.PlayAsync(start, step => Dispatcher.UIThread.Post(() => Working = step));
        Working = "";
        LoadPresets();
        Refresh();
    }

    [RelayCommand]
    void OpenPrivate()
    {
        if (_play == null || !HasPrivate) return;
        PrivateRoom.Open(SelectedMode.Id switch { "hdr" => PlayMode.Hdr, "modded" => PlayMode.Modded, _ => PlayMode.Vanilla });
        IsPrivateOpen = true;
    }

    internal void ClosePrivate() => IsPrivateOpen = false;

    void OpenRoom()
    {
        if (Room == null) return;
        Room.Load();
        IsRoomOpen = true;
    }

    [RelayCommand] void CloseRoom() => IsRoomOpen = false;

    [RelayCommand]
    void OpenPlayLog()
    {
        if (_play == null) return;
        string log = Path.Combine(_play.Root, "build", "play.log");
        Tools.Open(File.Exists(log) ? log : Path.Combine(_play.Root, "build"));
    }

    [RelayCommand] void OpenGameFiles() => _openSettings("Game files");
    [RelayCommand] void ManageMods() => OpenMods?.Invoke("Installed");

    // Report a problem: play.log shown in its folder (Explorer selects it; crash reports are in build\reports) and the
    // bug form with this version filled in, as the Windows launcher's strip does (LauncherForm.Report.cs).
    [RelayCommand]
    void Report()
    {
        if (_play == null) return;
        string build = Path.Combine(_play.Root, "build"), log = Path.Combine(build, "play.log");
        try
        {
            if (OperatingSystem.IsWindows() && File.Exists(log))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe") { Arguments = $"/select,\"{log}\"" })?.Dispose();
            else Tools.Open(Directory.Exists(build) ? build : _play.Root);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { AppLog.Write("report: " + e.Message); }
        string version = InstallVersion.Text(_play.Root);
        Tools.Open("https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate/issues/new?template=bug_report.yml"
                   + (version.Length > 0 ? "&version=" + Uri.EscapeDataString(version) : ""));
    }

    /// <summary>Escape: a panel open over the hero closes.</summary>
    public bool Escape()
    {
        if (IsPrivateOpen) { IsPrivateOpen = false; return true; }
        if (IsRoomOpen && Room?.IsBusy != true) { IsRoomOpen = false; return true; }
        return false;
    }
}

/// <summary>
/// Host or Join a private room: both players start the game with the same mods (the card's: none, the preset's, or HDR);
/// the host's game makes the room code, the joiner types it. Before the start: the host's router is asked to open the port
/// (UPnP), the joiner checks the host answers. The last code joined is kept in launcher.ini ([opensmash] join_code).
/// </summary>
internal sealed partial class PrivateRoomViewModel : ObservableObject
{
    readonly PlayViewModel _page;
    readonly string? _root;
    PlayMode _mode;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsJoin))] private bool _isHost = true;
    [ObservableProperty] private string _code = "";
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private string _working = "";
    [ObservableProperty] private string _modeText = "";
    public bool IsJoin => !IsHost;

    public string Title => UiText.T("Private room");
    public string Intro => UiText.T("Both players start the game with the same mods: the host and the joiner need the same ones.");
    public string HostText => UiText.T("Host");
    public string JoinText => UiText.T("Join");
    public string HostHelp => UiText.T("In the game: Local Wireless > Create a Room. The game copies your room code: send it to your friend.");
    public string HostWarning => UiText.T("The code contains your internet address: share it only with people you trust.");
    public string JoinHelp => UiText.T("Your friend's room code. In the game: Local Wireless > Join a Room.");
    public string PasteText => UiText.T("Paste");
    public string StartText => UiText.T("Start the game");
    public string BackText => UiText.T("Back");

    public PrivateRoomViewModel(PlayViewModel page, string? root)
    {
        _page = page;
        _root = root;
    }

    string Ini => Path.Combine(_root ?? "", "config", "launcher.ini");

    internal void Open(PlayMode mode)
    {
        _mode = mode;
        ModeText = UiText.T(mode switch
        {
            PlayMode.Hdr => "With HDR: both players need the same HDR version.",
            PlayMode.Modded => "With your mods (the preset chosen for Modded).",
            _ => "Without mods.",
        });
        Error = "";
        Working = "";
        if (_root != null && Code.Length == 0) Code = IniFile.Value(Ini, "opensmash", "join_code") ?? "";
    }

    partial void OnIsHostChanged(bool value) => Error = "";

    [RelayCommand] void Host() => IsHost = true;
    [RelayCommand] void Join() => IsHost = false;
    [RelayCommand] void Back() => _page.ClosePrivate();

    [RelayCommand]
    async Task Paste()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime
            { MainWindow.Clipboard: { } clipboard })
        {
            string? text = await clipboard.TryGetTextAsync();
            if (!string.IsNullOrWhiteSpace(text)) Code = text.Trim();
        }
    }

    [RelayCommand]
    async Task Start()
    {
        if (_root == null || Working.Length > 0) return;
        Error = "";
        string code = "";
        if (!IsHost)
        {
            code = PrivatePlay.CleanCode(Code);
            if (!OnlineSettings.IsRoomCode(code))
            {
                Error = UiText.T("That is not a room code: it has 10 letters and digits, like XXXXX-XXXXX.");
                return;
            }
            try { IniFile.Set(Ini, "opensmash", "join_code", code); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        try
        {
            if (IsHost && !string.Equals(IniFile.Value(Ini, "opensmash", "upnp_warn"), "off", StringComparison.OrdinalIgnoreCase))
            {
                Working = UiText.T("Checking the router…");
                bool opens = await Task.Run(PrivatePlay.RouterOpensPorts);
                Working = "";
                if (!opens)
                {
                    var (yes, never) = await Dialogs.Instance.ConfirmWithCheckAsync("Your router did not open the port (UPnP).",
                        string.Format(UiText.T("Friends outside your network may not be able to join. Turn on UPnP in the router, or forward UDP port {0} to this PC."), PrivatePlay.Port),
                        "Host anyway", "Don't warn me again", false);
                    if (!yes) return;
                    if (never)
                        try { IniFile.Set(Ini, "opensmash", "upnp_warn", "off"); }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
            }
            else if (!IsHost)
            {
                Working = UiText.T("Looking for the host…");
                bool answers = await PrivatePlay.HostAnswersAsync(code);
                Working = "";
                if (!answers && !await Dialogs.Instance.ConfirmAsync("The host does not answer.",
                        UiText.T("Check the room code, and that the host's game is running."), "Join anyway")) return;
            }
        }
        finally { Working = ""; }
        await _page.Start(new PlayStart(_mode, _mode == PlayMode.Modded ? _page.SelectedPreset?.Id : null, Private: true, Host: IsHost, Code: code));
    }
}

/// <summary>
/// Settings > Online's Yuzu room: Vanilla and Modded join it through tools\yuzu_client.ps1, which connects to the room
/// server and starts the game itself. The room (server, nickname, format) is set on Settings > Online; the password is
/// typed here and never saved.
/// </summary>
internal sealed partial class YuzuRoomViewModel(PlayService play, Action openSettings) : ObservableObject
{
    YuzuRoomSettings _room = new();
    System.Diagnostics.Process? _game;
    CancellationTokenSource? _tail;

    [ObservableProperty] private string _password = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _isError;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanConnect))] private bool _isBusy;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanConnect))] private bool _isConnected;
    [ObservableProperty] private string _serverText = "";
    [ObservableProperty] private string _nicknameText = "";
    public bool CanConnect => !IsBusy && !IsConnected;
    public ObservableCollection<string> Lines { get; } = new();

    public string Title => UiText.T("Yuzu room");
    public string Intro => UiText.T("Settings > Online is set to a Yuzu room: the game connects to the room server, and matches are made in the game's Local Wireless.");
    public string PasswordHint => UiText.T("Room password (if it has one)");
    public string ConnectText => UiText.T("Connect and play");
    public string CheckText => UiText.T("Check setup");
    public string ConnectionLogText => UiText.T("Connection log");
    public string SetupLogText => UiText.T("Setup log");
    public string SettingsText => UiText.T("Room settings");
    public string BackText => UiText.T("Back");

    public void Load()
    {
        try { _room = YuzuRoomSettings.Load(play.Root); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
        { _room = new YuzuRoomSettings(); }
        ServerText = _room.Server.Length > 0 ? _room.Server : UiText.T("(no server set)");
        NicknameText = string.Format(UiText.T("As {0} · {1} format"), _room.Nickname, _room.Profile);
        if (!IsBusy && !IsConnected) { Status = ""; IsError = false; }
    }

    [RelayCommand] void OpenSettings() => openSettings();
    [RelayCommand] void OpenConnectionLog() => OpenLog("yuzu-client.log");
    [RelayCommand] void OpenSetupLog() => OpenLog("yuzu-ui-prepare.log");

    void OpenLog(string name)
    {
        string path = Path.Combine(play.Root, "build", name);
        Tools.Open(File.Exists(path) ? path : Path.Combine(play.Root, "build"));
    }

    [RelayCommand] Task Check() => Run(checkOnly: true);
    [RelayCommand] Task Connect() => Run(checkOnly: false);

    async Task Run(bool checkOnly)
    {
        if (IsBusy || IsConnected) return;
        Load();
        if (_room.Validate(Password) is string invalid) { Say(UiText.T(invalid), error: true); return; }
        if (!checkOnly && play.NotNow() is { Length: > 0 } busy) { Say(UiText.T(busy), error: true); return; }
        IsBusy = true;
        Lines.Clear();
        Say(UiText.T(checkOnly ? "Checking the room setup…" : "Preparing the room connection…"), error: false);
        string prepareLog = Path.Combine(play.Root, "build", "yuzu-ui-prepare.log");
        try
        {
            if (!checkOnly) await play.LeaveHdrAsync();
            Directory.CreateDirectory(Path.GetDirectoryName(prepareLog)!);
            await using var writer = new StreamWriter(prepareLog, false) { AutoFlush = true };
            var start = _room.StartInfo(play.Root, Password, checkOnly);
            var game = await YuzuRoomLaunch.RunAsync(start, line =>
            {
                lock (writer) writer.WriteLine(line);
                Dispatcher.UIThread.Post(() => Add(line));
            });
            if (checkOnly) { Say(UiText.T("The room setup is ready."), error: false); return; }
            if (game == null) { Say(YuzuRoomLaunch.EarlyExitMessage(play.Root), error: true); return; }
            _game = game;
            IsConnected = true;
            Say(UiText.T("Connecting to the room server…"), error: false);
            _ = Follow(game);
        }
        catch (Exception error)
        {
            AppLog.Write("yuzu room: " + error.Message);
            Say(error.Message, error: true);
        }
        finally { IsBusy = false; }
    }

    void Add(string line)
    {
        if (Lines.Count == 200) Lines.RemoveAt(0);
        Lines.Add(line);
    }

    void Say(string text, bool error)
    {
        Status = text;
        IsError = error;
    }

    /// <summary>The connection's lines (build\yuzu-client.log) followed while the game runs: the room's state as it changes.</summary>
    async Task Follow(System.Diagnostics.Process game)
    {
        _tail = new CancellationTokenSource();
        string log = Path.Combine(play.Root, "build", "yuzu-client.log");
        long at = 0;
        bool sawError = false;
        try
        {
            while (!game.HasExited && !_tail.IsCancellationRequested)
            {
                at = ReadNew(log, at, line =>
                {
                    if (YuzuRoomLaunch.RoomStatus(line) is string status)
                    {
                        sawError = YuzuRoomLaunch.ConnectionError(line) != null;
                        Dispatcher.UIThread.Post(() => Say(UiText.T(status), sawError));
                    }
                });
                await Task.Delay(500);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException) { }
        int exit = 0;
        try { exit = game.ExitCode; } catch (InvalidOperationException) { }
        game.Dispose();
        Dispatcher.UIThread.Post(() =>
        {
            _game = null;
            IsConnected = false;
            if (exit != 0 && !sawError) Say(YuzuRoomLaunch.EarlyExitMessage(play.Root), error: true);
            else if (!sawError) Say(UiText.T("The game closed."), error: false);
        });
    }

    static long ReadNew(string path, long from, Action<string> line)
    {
        if (!File.Exists(path)) return from;
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (input.Length < from) from = 0;
        input.Seek(from, SeekOrigin.Begin);
        using var reader = new StreamReader(input);
        string text = reader.ReadToEnd();
        int end = text.LastIndexOf('\n');
        if (end < 0) return from;
        foreach (string l in text[..end].Split('\n')) line(l.TrimEnd('\r'));
        return from + System.Text.Encoding.UTF8.GetByteCount(text[..(end + 1)]);
    }
}
