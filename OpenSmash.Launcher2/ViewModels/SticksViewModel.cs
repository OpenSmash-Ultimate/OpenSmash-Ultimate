using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSmash.Launcher;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>One stick of the Calibrate sticks screen: where it is now, its Dead zone and Range, its Calibrate button.</summary>
internal sealed partial class StickViewModel(SticksViewModel owner, int index) : ObservableObject
{
    public int Index { get; } = index;
    public string Title { get; } = UiText.T(index == 0 ? "Left stick" : "Right stick");

    /// <summary>Where the stick is, -1..1 each way (+y down, as SDL reads it).</summary>
    [ObservableProperty] private double _x;
    [ObservableProperty] private double _y;
    [ObservableProperty] private int _deadzone;
    [ObservableProperty] private int _range = 100;
    /// <summary>While this stick is measured: the farthest reached in each of StickCalibration.Sectors directions.</summary>
    [ObservableProperty] private double[]? _reach;
    [ObservableProperty] private string _reading = "";
    [ObservableProperty] private bool _isMeasuring;

    public int MaxDeadzone => StickCalibration.MaxDeadzone;
    public int MinRange => StickCalibration.MinOuter;
    public string DeadzoneLabel => UiText.T("Dead zone");
    public string RangeLabel => UiText.T("Range");
    public string CalibrateText => IsMeasuring ? UiText.T("Start over") : UiText.T("Calibrate");
    partial void OnIsMeasuringChanged(bool value) => OnPropertyChanged(nameof(CalibrateText));

    // (a slider moved by hand is saved at once; one moved by a calibration or a pad change is not written back)
    internal bool Loading;
    partial void OnDeadzoneChanged(int value) { if (!Loading) owner.SlidersMoved(); }
    partial void OnRangeChanged(int value) { if (!Loading) owner.SlidersMoved(); }

    [RelayCommand] void Calibrate() => owner.Calibrate(Index);
}

/// <summary>
/// Settings > Controls > Calibrate sticks (OpenSmash.Avalonia's Visuals/StickArtwork.cs StickState, the Windows launcher's
/// StickPage.cs): each stick's Dead zone and Range, set by hand or measured by Calibrate (let go, then roll it round the
/// edge: StickCalibration.cs), saved in the pad's [device &lt;GUID&gt;] section of controllers.ini (StickZones).
/// </summary>
internal sealed partial class SticksViewModel : PadPanelViewModel
{
    readonly StickCalibration _cal = new();

    public override string Title => UiText.T("Calibrate sticks");
    public StickViewModel Left { get; }
    public StickViewModel Right { get; }
    [ObservableProperty] private string _prompt = "";
    public string ResetText => UiText.T("Reset sticks");
    public string HelpText => UiText.T("Dead zone: how far round the centre is ignored (a drifting stick needs some). Range: how far counts as all the way. Calibrate measures both for one stick.");

    bool Measuring => _cal.Now is StickCalibration.Step.LetGo or StickCalibration.Step.Roll;

    public SticksViewModel(string root, Func<IPadSource>? makeSource = null) : base(root, makeSource)
    {
        Left = new StickViewModel(this, 0);
        Right = new StickViewModel(this, 1);
        ShowPrompt();
    }

    StickViewModel Of(int k) => k == 0 ? Left : Right;

    protected override bool CanRescan => !Measuring;

    protected override void Stopping()
    {
        _cal.Cancel();
        ShowCalibration();
    }

    protected override void PadChanged()
    {
        _cal.Cancel();
        SetStatus("", false);
        LoadSliders();
        ShowCalibration();
    }

    // The sliders back on what the pad's sections hold (or its defaults).
    void LoadSliders()
    {
        int[] dz = [0, 0], range = [100, 100];
        if (Pad is { } pad) (dz, range) = StickZones.Read(IniText(), pad);
        for (int k = 0; k < 2; k++)
        {
            var s = Of(k);
            s.Loading = true;
            s.Deadzone = dz[k];
            s.Range = range[k];
            s.Loading = false;
        }
    }

    internal void SlidersMoved()
    {
        if (!Ready || Measuring || Pad is not { } pad) return;
        if (Save(StickZones.Write(IniText(), pad, [Left.Deadzone, Right.Deadzone], [Left.Range, Right.Range]))) SetStatus(UiText.T("Saved."), false);
    }

    internal void Calibrate(int stick)
    {
        if (!Ready) return;
        _cal.Start(DateTime.UtcNow, stick);
        SetStatus("", false);
        ShowCalibration();
    }

    public override bool Escape()
    {
        if (!Measuring) return false;
        _cal.Cancel();
        SetStatus(UiText.T("Cancelled."), false);
        ShowCalibration();
        return true;
    }

    [RelayCommand]
    void Reset()
    {
        if (Pad is not { } pad) return;
        _cal.Cancel();
        if (Save(StickZones.Clear(IniText(), pad))) { SetStatus(UiText.T("Sticks reset."), false); LoadSliders(); }
        ShowCalibration();
    }

    protected override void Poll()
    {
        if (Pad is not { } pad || Source == null)
        {
            Left.X = Left.Y = Right.X = Right.Y = 0;
            return;
        }
        Source.Pressed(pad.Id);   // (SDL's update)
        var l = Source.Stick(pad.Id, false);
        var r = Source.Stick(pad.Id, true);
        Place(Left, l);
        Place(Right, r);
        var was = _cal.Now;
        _cal.Feed(DateTime.UtcNow, l, r);
        if (_cal.Now != was && _cal.Now == StickCalibration.Step.Done) SaveMeasured();
        ShowCalibration();
    }

    void Place(StickViewModel s, (int X, int Y) v)
    {
        s.X = Math.Clamp(v.X / 32767.0, -1, 1);
        s.Y = Math.Clamp(v.Y / 32767.0, -1, 1);
        if (!s.IsMeasuring) s.Reading = Pad == null ? "" : StickCalibration.Percent(v.X, v.Y) + "%";
    }

    // A finished measurement: the measured stick's sliders go to what fits it, and are saved. A stick not measured, or
    // never moved, keeps what it had.
    void SaveMeasured()
    {
        if (Pad is not { } pad) return;
        for (int k = 0; k < 2; k++)
        {
            if (!_cal.Measures(k) || !_cal.Moved(k)) continue;
            var (dz, outer) = _cal.Result(pad.Type, k);
            var s = Of(k);
            s.Loading = true;
            s.Deadzone = dz ?? StickCalibration.DefaultDeadzone(pad.Type);
            s.Range = outer ?? StickCalibration.DefaultOuter(pad.Type);
            s.Loading = false;
        }
        if (Save(StickZones.Write(IniText(), pad, [Left.Deadzone, Right.Deadzone], [Left.Range, Right.Range]))) SetStatus(UiText.T("Saved."), false);
        _cal.Cancel();
    }

    void ShowCalibration()
    {
        for (int k = 0; k < 2; k++)
        {
            var s = Of(k);
            bool measured = Measuring && _cal.Measures(k);
            s.IsMeasuring = measured;
            s.Reach = measured ? _cal.ReachOf(k) : null;
            if (measured) s.Reading = string.Format(UiText.T("Drift {0}%   Reach {1}%"), _cal.DriftPercent(k), _cal.ReachPercent(k));
        }
        ShowPrompt();
    }

    void ShowPrompt() =>
        Prompt = Status.Length > 0 ? "" : _cal.Now == StickCalibration.Step.Idle && Pad != null ? "" : UiText.T(StickCalibration.Prompt(_cal.Now));
}
