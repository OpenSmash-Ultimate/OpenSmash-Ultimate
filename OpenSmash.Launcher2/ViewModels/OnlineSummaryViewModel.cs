using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>
/// Settings > Online, over the tab's rows: where the game plays online now, in plain words (Public · NA East), what that
/// means and how matches connect, how busy it is there (players online, open rooms, the server's ping), HDR's Quickplay
/// queue while HDR mode has it, an HDR queue code left behind as if it were a Friends code (with Back to Public), and
/// ranked's place (SSBU Arena's servers, this region; the player's tier, rating and rank when signed in).
/// </summary>
internal sealed partial class OnlineSummaryViewModel : PanelViewModel
{
    readonly OnlineStatus _status;
    readonly Action _backToPublic;
    bool _shown;

    public OnlineSummaryViewModel(OnlineStatus status, Action backToPublic)
    {
        _status = status;
        _backToPublic = backToPublic;
        _status.Changed += () => Dispatcher.UIThread.Post(Refresh);
        Refresh();
    }

    public override string Title => UiText.T("Online");

    [ObservableProperty] private string _kicker = "";
    [ObservableProperty] private string _heading = "";
    [ObservableProperty] private string _meaning = "";
    [ObservableProperty] private string _numbers = "";
    [ObservableProperty] private bool _isLive;
    [ObservableProperty] private string _serverText = "";
    [ObservableProperty] private string _hdrNote = "";
    [ObservableProperty] private string _leftoverText = "";
    [ObservableProperty] private string _rankedText = "";

    public bool HasNumbers => Numbers.Length > 0;
    public bool HasServer => ServerText.Length > 0;
    public bool HasHdrNote => HdrNote.Length > 0;
    public bool HasLeftover => LeftoverText.Length > 0;
    public bool HasRanked => RankedText.Length > 0;
    public string BackText => UiText.T("Back to Public");

    partial void OnNumbersChanged(string value) => OnPropertyChanged(nameof(HasNumbers));
    partial void OnServerTextChanged(string value) => OnPropertyChanged(nameof(HasServer));
    partial void OnHdrNoteChanged(string value) => OnPropertyChanged(nameof(HasHdrNote));
    partial void OnLeftoverTextChanged(string value) => OnPropertyChanged(nameof(HasLeftover));
    partial void OnRankedTextChanged(string value) => OnPropertyChanged(nameof(HasRanked));

    /// <summary>Read again: the Online rows changed, or new numbers came.</summary>
    public void Refresh()
    {
        var place = _status.Place();
        Kicker = UiText.T("You're playing on").ToUpperInvariant();
        Heading = place.Short;
        Meaning = place.Meaning;
        Numbers = _status.NumbersText(place);
        IsLive = place.Official && _status.Asked && !_status.LobbyDown;
        ServerText = place.Official ? string.Format(UiText.T("Server: {0}"), place.ServerText) : "";
        HdrNote = place.HdrCode is { } code
            ? string.Format(UiText.T("HDR is using its own Quickplay queue ({0}, {1}) while you play HDR. Your choice below comes back for everything else."),
                code, OnlineStatus.HdrRegion(code))
            : "";
        LeftoverText = place.Leftover
            ? string.Format(UiText.T("\"{0}\" is HDR's Quickplay queue for {1}, left here after HDR mode ended. As a Friends code it only meets other players with the same leftover."),
                place.Code, OnlineStatus.HdrRegion(place.Code))
            : "";
        RankedText = _status.RankedText(place);
    }

    [RelayCommand]
    void BackToPublic() => _backToPublic();

    public override void OnShown()
    {
        if (_shown) return;
        _shown = true;
        _status.Start();
        Refresh();
    }

    public override void OnHidden()
    {
        if (!_shown) return;
        _shown = false;
        _status.Stop();
    }
}
