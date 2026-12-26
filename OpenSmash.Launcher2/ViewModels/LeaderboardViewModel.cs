using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSmash.Core;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>One fighter's stock icon on a board row (Fighters: the icon pack, or ssbuarena.com's PNG); null until it came.</summary>
internal sealed partial class FighterIconViewModel(string name) : ObservableObject
{
    public string Name { get; } = Fighters.Name(name);
    [ObservableProperty] private Bitmap? _image;
    public bool HasImage => Image != null;
    partial void OnImageChanged(Bitmap? value) => OnPropertyChanged(nameof(HasImage));
}

/// <summary>A row of the board: rank, fighters, name#tag, tier (its colour) and rating; IsMe for the player's own.</summary>
internal sealed class LeaderboardRowViewModel
{
    public LeaderboardRowViewModel(RankedRow row, long rank, bool isMe, IReadOnlyList<FighterIconViewModel> fighters)
    {
        Rank = rank > 0 ? "#" + rank : "";
        Name = row.Username;
        Tag = "#" + row.Tag.ToString("0000");
        Tier = row.Tier.Length > 0 ? row.Tier : UiText.T("Unranked");
        TierBrush = row.TierColor is { } c && Color.TryParse(c, out var color) ? new SolidColorBrush(color) : Brushes.Gray;
        Rating = RankedBoard.RatingShown(row);
        Record = string.Format(UiText.T("{0}W {1}L"), row.Wins, row.Losses);
        IsMe = isMe;
        Fighters = fighters;
    }

    public string Rank { get; }
    public string Name { get; }
    public string Tag { get; }
    public string Tier { get; }
    public IBrush TierBrush { get; }
    public string Rating { get; }
    public string Record { get; }
    public bool IsMe { get; }
    public IReadOnlyList<FighterIconViewModel> Fighters { get; }
}

/// <summary>A region chip over the board (ALL, EU, NA EAST, SA).</summary>
internal sealed partial class LeaderboardRegionViewModel(int index, string label) : ObservableObject
{
    public int Index { get; } = index;
    public string Label { get; } = label;
    [ObservableProperty] private bool _isOn;
}

/// <summary>
/// The Play page's Ranked leaderboard, as the Windows launcher's COMPETITIVE page has it: SSBU Arena's ranked board from
/// the accounts service (OpenSmash.Core.RankedBoard, anyone may read it), its top 10 for every region or one, each row
/// with the player's fighters, name#tag, tier and rating. The signed-in player's own row is marked, or pinned under the
/// ten when they are placed lower (OnlineStatus.Ranked). Asked when shown, at most every 5 minutes (CommunityPoll), and
/// at once when the region changes; Full leaderboard opens ssbuarena.com's.
/// </summary>
internal sealed partial class LeaderboardViewModel : ObservableObject
{
    const int Top = 10;
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    readonly AccountLink? _account;
    readonly OnlineStatus? _online;
    readonly Dictionary<int, (List<RankedRow> Rows, DateTime At)> _boards = new();
    int _asking = -1;

    public LeaderboardViewModel(AccountLink? account, OnlineStatus? online)
    {
        _account = account;
        _online = online;
        for (int i = 0; i < RankedBoard.Regions.Length; i++) Regions.Add(new LeaderboardRegionViewModel(i, RankedBoard.RegionLabels[i]));
        Regions[0].IsOn = true;
        if (online != null) online.Changed += () => Dispatcher.UIThread.Post(Build);
        if (account != null) account.Changed += () => Dispatcher.UIThread.Post(Build);
        Build();
    }

    public ObservableCollection<LeaderboardRegionViewModel> Regions { get; } = new();
    public ObservableCollection<LeaderboardRowViewModel> Rows { get; } = new();
    [ObservableProperty] private LeaderboardRowViewModel? _me;
    [ObservableProperty] private string _message = "";
    public bool HasMe => Me != null;
    public bool HasMessage => Message.Length > 0;
    public bool HasRows => Rows.Count > 0;
    public string Title => UiText.T("Leaderboard").ToUpperInvariant();
    public string FullText => UiText.T("Full leaderboard");
    partial void OnMeChanged(LeaderboardRowViewModel? value) => OnPropertyChanged(nameof(HasMe));
    partial void OnMessageChanged(string value) => OnPropertyChanged(nameof(HasMessage));

    int Region => Regions.FirstOrDefault(r => r.IsOn)?.Index ?? 0;

    [RelayCommand]
    void ChooseRegion(LeaderboardRegionViewModel region)
    {
        foreach (var r in Regions) r.IsOn = r == region;
        Build();
        _ = Ask(force: false);
    }

    [RelayCommand]
    static void OpenFull() => Tools.Open(RankedBoard.LeaderboardPage);

    /// <summary>The Ranked mode is shown: the board is asked for when it is older than 5 minutes.</summary>
    public void OnShown() => _ = Ask(force: false);

    async Task Ask(bool force)
    {
        int region = Region;
        if (!force && _boards.TryGetValue(region, out var had) && CommunityPoll.Fresh(had.At, DateTime.UtcNow, CommunityPoll.Interval)) return;
        if (_account?.Account is not { Service.Configured: true } account)
        {
            Message = UiText.T("The leaderboard needs the accounts service, which this build does not have.");
            return;
        }
        if (_asking == region) return;
        _asking = region;
        if (!_boards.ContainsKey(region)) Message = UiText.T("Asking the leaderboard…");
        var rows = await RankedBoard.TopAsync(account, RankedBoard.Regions[region], Top);
        _asking = -1;
        if (rows != null) _boards[region] = (rows, DateTime.UtcNow);
        else if (!_boards.ContainsKey(region)) { if (region == Region) { Rows.Clear(); OnPropertyChanged(nameof(HasRows)); Message = UiText.T("The leaderboard does not answer right now. It is asked again later."); } return; }
        if (region == Region) Build();
    }

    // The chosen region's rows, the player's marked (or pinned under the ten).
    void Build()
    {
        int region = Region;
        Rows.Clear();
        Me = null;
        var mine = _account is { SignedIn: true } a ? a.Account!.Me : null;
        bool Mine(RankedRow r) => mine != null && string.Equals(r.Username, mine.Username, StringComparison.OrdinalIgnoreCase) && r.Tag == mine.Tag;
        if (_boards.TryGetValue(region, out var board))
        {
            foreach (var r in board.Rows.Take(Top)) Rows.Add(Row(r, r.Rank, Mine(r)));
            Message = board.Rows.Count == 0 ? UiText.T("No one is placed here yet.") : "";
            string? wanted = RankedBoard.Regions[region];
            if (_online?.Ranked is { } me && !board.Rows.Any(Mine) && (wanted == null || me.Region == wanted))
                Me = Row(me, wanted == null ? me.Rank : me.RegionRank, true);
        }
        OnPropertyChanged(nameof(HasRows));
    }

    LeaderboardRowViewModel Row(RankedRow r, long rank, bool me) =>
        new(r, rank, me, r.Fighters.Take(3).Select(f => Icon(f.Fighter)).ToList());

    static FighterIconViewModel Icon(string fighter)
    {
        var icon = new FighterIconViewModel(fighter);
        void Load()
        {
            if (Fighters.Icon(Http, fighter, () => Dispatcher.UIThread.Post(Load)) is not { } bytes || icon.Image != null) return;
            try { icon.Image = new Bitmap(new MemoryStream(bytes)); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException) { }
        }
        Load();
        return icon;
    }
}
