using System.Collections.ObjectModel;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSmash.Core;
using OpenSmash.Core.Arena;
using OpenSmash.Launcher;
using OpenSmash.Launcher2.Controls;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>One of the Play page's modes (the tabs over the hero): Ranked, Vanilla, Modded, HDR.</summary>
internal sealed partial class PlayModeViewModel(string id, string title, Geometry icon) : ObservableObject
{
    public string Id { get; } = id;
    public Geometry Icon { get; } = icon;
    [ObservableProperty] private string _title = UiText.T(title);
    public string English { get; } = title;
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
    [ObservableProperty] private PresetChoice? _selectedPreset;
    public ObservableCollection<PresetChoice> Presets { get; } = new();

    /// <summary>What a start is doing now ("Applying the mods"); "" when nothing.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsWorking))] private string _working = "";
    public bool IsWorking => Working.Length > 0;
    [ObservableProperty] private double _workingPercent;
    [ObservableProperty] private bool _workingIndeterminate = true;

    // ---- where the start plays online (Change: Settings > Online), and how busy it is there (the strip at the bottom)
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasOnlineLine))] private string _onlineLine = "";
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
            new("ranked", "Ranked", Icons.Trophy),
            new("vanilla", "Vanilla", Icons.Gamepad),
            new("modded", "Modded", Icons.Layers),
            new("hdr", "HDR", Icons.Zap),
        ];
        _selectedMode = Modes[play?.Arena?.Handoff == null ? 1 : 0];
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

    partial void OnSelectedPresetChanged(PresetChoice? value) => Refresh();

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
        SelectedPreset = Presets.FirstOrDefault(p => p.Id == keep) ?? Presets[0];
    }

    // ---------------------------------------------------------------- what the hero says

    void Refresh()
    {
        if (_play == null)
        {
            (Heading, Description, Detail) = (SelectedMode.Title.ToUpperInvariant(), NoProjectText, "");
            (PrimaryText, CanPrimary, HasSecondary, HasPrivate, HasManage, HasPresets) = (UiText.T("Play"), false, false, false, false, false);
            return;
        }
        bool busy = _play.Busy || _play.Playing;
        bool room = _play.RoomMode;
        HasSecondary = false;
        HasManage = false;
        HasPresets = false;
        HasPrivate = !room && !busy && _play.Built;
        var place = _online?.Place();
        string online = room
            ? string.Format(UiText.T("Online: the Yuzu room {0}"), Room?.ServerText ?? "")
            : place != null ? string.Format(UiText.T("Online: {0}"), place.Short) : "";
        OnlineLine = online;
        Live(place);
        switch (SelectedMode.Id)
        {
            case "ranked":
                HasPrivate = false;
                RankedHero();
                OnlineLine = place != null && _online != null ? RankedFacts(place, _online) : "";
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
                var (on, all) = _play.ModCounts();
                string preset = SelectedPreset is { Id: not LaunchPresets.AllId } p
                    ? string.Format(UiText.T("Preset \"{0}\": {1}."), p.Name.TrimEnd(' ', '★'), p.CountText)
                    : string.Format(UiText.T("{0} of {1} mods on."), on, all);
                Detail = preset;
                PrimaryText = UiText.T(room ? "Join the room" : "Play modded");
                CanPrimary = !busy && !_play.HdrBusy;
                break;
            }
            case "hdr":
                HdrHero(busy);
                if (!room && place != null) OnlineLine = string.Format(UiText.T("Online: {0}"), HdrPlace(place));
                break;
        }
        if (busy && SelectedMode.Id != "ranked") CanPrimary = false;
        if (_play.Playing && SelectedMode.Id != "ranked") PrimaryText = UiText.T("The game is running");
        if (!_play.Built && SelectedMode.Id != "ranked") { CanPrimary = false; HasPrivate = false; }

        string version = _play.GameVersion();
        IsReady = _play.Built;
        ReadyText = UiText.T(_play.Playing ? "PLAYING" : _play.Built ? "READY" : "NOT BUILT");
        var (modsOn, _) = _play.ModCounts();
        var parts = new List<string>();
        if (version.Length > 0) parts.Add(string.Format(UiText.T("Game {0}"), version));
        parts.Add("OpenSmash " + VersionInfo.Launcher);
        parts.Add(string.Format(UiText.T(modsOn == 1 ? "{0} mod on" : "{0} mods on"), modsOn));
        StatusText = string.Join("   ·   ", parts);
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
    static string RankedFacts(OnlinePlace place, OnlineStatus online)
    {
        var parts = new List<string> { string.Format(UiText.T("Server: {0}"), place.Ms >= 0 ? place.ServerText : place.RegionLabel) };
        if (online.Ranked is { } r)
        {
            if (r.Tier.Length > 0) parts.Add(r.Tier);
            parts.Add(string.Format(UiText.T("{0} rating"), RankedBoard.RatingShown(r)));
            parts.Add(string.Format(UiText.T("Rank #{0}"), r.Rank));
        }
        return string.Join("  ·  ", parts);
    }

    void HdrHero(bool busy)
    {
        var hdr = _play!.Hdr();
        Heading = "HEWDRAW REMIX";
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

    void RankedHero()
    {
        Heading = UiText.T("Ranked 1v1").ToUpperInvariant();
        Description = UiText.T("Online ranked matches on SSBU Arena's servers, with your rating and tier.");
        Detail = "";
        if (_arena == null)
        {
            Detail = UiText.T(OperatingSystem.IsWindows() ? "Ranked is not set up on this PC." : "Ranked plays on Windows only for now.");
            PrimaryText = UiText.T("Play Ranked");
            CanPrimary = false;
            return;
        }
        var s = _arena.State;
        var account = _play!.Account;
        bool signedIn = account.SignedIn;
        string version = s.Version == null ? "" : "v" + s.Version;
        switch (s.Kind)
        {
            case ArenaStateKind.Checking:
                Detail = UiText.T("Looking at Ranked's install…");
                PrimaryText = UiText.T("Play Ranked");
                CanPrimary = false;
                break;
            case ArenaStateKind.NotSupported:
                Detail = UiText.T("Ranked plays on Windows only for now.");
                PrimaryText = UiText.T("Play Ranked");
                CanPrimary = false;
                break;
            case ArenaStateKind.NotInstalled:
            case ArenaStateKind.Incomplete:
                Detail = UiText.T(s.Kind == ArenaStateKind.Incomplete ? "Ranked's setup did not finish." : "Ranked is not set up yet: it is built from your OpenSmash files.");
                PrimaryText = UiText.T(s.Kind == ArenaStateKind.Incomplete ? "Finish setting up Ranked" : "Set up Ranked");
                CanPrimary = true;
                break;
            case ArenaStateKind.Installing:
                Detail = s.Progress is { } progress ? $"{progress.Title} · {progress.Percent:0}%" : UiText.T("Setting up…");
                PrimaryText = UiText.T("Setting up Ranked…");
                CanPrimary = false;
                break;
            case ArenaStateKind.Starting:
                Detail = s.Progress?.Title is { Length: > 0 } step ? UiText.T(step) : UiText.T("Starting…");
                PrimaryText = UiText.T("Starting…");
                CanPrimary = false;
                break;
            case ArenaStateKind.Playing:
                Detail = UiText.T(s.Play?.Online == false ? "Playing offline." : "Playing online.");
                PrimaryText = UiText.T("Ranked is running");
                CanPrimary = false;
                break;
            case ArenaStateKind.Error when s.Offer == ArenaOffer.SignIn:
                Detail = UiText.T("Sign in to OpenSmash to play Ranked online, or play offline.");
                PrimaryText = UiText.T(account.Busy ? "Signing in…" : "Sign in");
                CanPrimary = account.Available && !account.Busy;
                HasSecondary = true;
                SecondaryText = UiText.T("Play offline");
                break;
            case ArenaStateKind.Error:
                Detail = UiText.T(s.Message ?? "Something went wrong.");
                PrimaryText = UiText.T(s.Installed && s.Ready ? "Play Ranked" : "Open Ranked's settings");
                CanPrimary = true;
                HasSecondary = s.Installed && s.Ready;
                SecondaryText = UiText.T("Play offline");
                break;
            case ArenaStateKind.UpdateAvailable when s.UpdateRequired:
                Detail = string.Format(UiText.T("An update is needed to play ({0} → v{1})."), version, s.LatestVersion);
                PrimaryText = UiText.T("Update Ranked");
                CanPrimary = true;
                break;
            default:   // Ready, or an update that can wait
                Detail = (s.Kind == ArenaStateKind.UpdateAvailable
                             ? string.Format(UiText.T("{0}: v{1} is out (Settings > SSBU Arena)."), version, s.LatestVersion)
                             : version)
                         + (signedIn ? "  ·  " + string.Format(UiText.T("Signed in as {0}."), account.Name)
                                     : "  ·  " + UiText.T("Online needs your OpenSmash account."));
                PrimaryText = UiText.T(signedIn ? "Play Ranked" : account.Busy ? "Signing in…" : "Sign in to play");
                CanPrimary = signedIn || (account.Available && !account.Busy);
                HasSecondary = true;
                SecondaryText = UiText.T("Play offline");
                break;
        }
        if (_play.Busy || _play.Playing) { CanPrimary = false; HasSecondary = false; }
    }

    // ---------------------------------------------------------------- the buttons

    [RelayCommand]
    async Task Primary()
    {
        if (_play == null || !CanPrimary) return;
        switch (SelectedMode.Id)
        {
            case "ranked": await RankedPrimary(); break;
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
        if (SelectedMode.Id == "ranked") await PlayRanked(offline: true);
        else if (SelectedMode.Id == "hdr") await _play.InstallHdrAsync();
    }

    [RelayCommand]
    async Task Manage()
    {
        if (_play != null && SelectedMode.Id == "hdr") await _play.UninstallHdrAsync();
    }

    async Task RankedPrimary()
    {
        var s = _arena!.State;
        if (s.Kind is ArenaStateKind.NotInstalled or ArenaStateKind.Incomplete
            || (s.Kind == ArenaStateKind.UpdateAvailable && s.UpdateRequired)
            || (s.Kind == ArenaStateKind.Error && s.Offer != ArenaOffer.SignIn && !(s.Installed && s.Ready)))
        {
            _openSettings("SSBU Arena");
            return;
        }
        if (!_play!.Account.SignedIn)
        {
            await _play.Account.SignInAsync();
            if (!_play.Account.SignedIn)
            {
                if (_play.Account.Problem.Length > 0) await Dialogs.Instance.TellAsync("Not signed in", UiText.T(_play.Account.Problem));
                return;
            }
        }
        await PlayRanked(offline: false);
    }

    async Task PlayRanked(bool offline)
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
        var end = await _arena.PlayAsync(new ArenaAccount(_play.Account.Account), new ArenaPlayOptions { Offline = offline });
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
