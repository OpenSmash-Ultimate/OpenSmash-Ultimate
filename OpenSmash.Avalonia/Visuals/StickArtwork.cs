// The sticks of Settings > Controls > Button layout (its page: ControllerArtwork.cs): press a stick's Calibrate, let go of
// it, roll it round the edge, and what fits that stick is saved straight away (the other is left as it is). Its Dead zone
// and Range sliders set the two by hand (a calibration moves them to what it measured), in the pad's [device <GUID>]
// section of config/controllers.ini (StickZones, StickCalibration.cs, shared with the Windows launcher).
using System.Text;
using OpenSmash.Launcher;

namespace OpenSmash.Visuals;

// The page's state, apart from its drawing (the desktop tests drive it with simulated pads and a clock).
internal sealed class StickState
{
    readonly string iniPath;
    readonly Func<IPadSource> makeSource;
    readonly Func<DateTime> clock;
    IPadSource? source;
    DateTime nextScan;
    internal const string NoPads = "Connect a controller.";

    public StickCalibration Cal { get; } = new();
    public IReadOnlyList<PadDevice> Pads { get; private set; } = Array.Empty<PadDevice>();
    public PadDevice? Selected { get; private set; }
    public (int X, int Y) Left { get; private set; }
    public (int X, int Y) Right { get; private set; }
    public string Status { get; private set; } = "";
    public bool StatusBad { get; private set; }
    public bool Ready => Selected != null && source != null;
    public bool Measuring => Cal.Now is StickCalibration.Step.LetGo or StickCalibration.Step.Roll;
    public int[] Deadzone { get; } = { 0, 0 };      // (each stick's sliders, 0 left 1 right: 0-50, 50-100)
    public int[] Range { get; } = { 100, 100 };

    // A slider moved by hand: the pad's four keys saved straight away (StickZones, StickCalibration.cs).
    public void SetDeadzone(int stick, int value, bool save = true) => SetSlider(Deadzone, stick, Math.Clamp(value, 0, StickCalibration.MaxDeadzone), save);
    public void SetRange(int stick, int value, bool save = true) => SetSlider(Range, stick, Math.Clamp(value, StickCalibration.MinOuter, 100), save);
    // (one that is being dragged is saved when it is let go: Drop)
    bool held;
    public void Drop() { if (!held) return; held = false; if (Selected != null && WriteText(StickZones.Write(IniText(), Selected, Deadzone, Range))) SetStatus("Saved.", false); }
    void SetSlider(int[] slider, int stick, int value, bool save)
    {
        if (!Ready || Measuring || slider[stick] == value) return;
        slider[stick] = value;
        if (!save) held = true;
        else if (WriteText(StickZones.Write(IniText(), Selected!, Deadzone, Range))) SetStatus("Saved.", false);
    }

    // The sliders back on what the pad's section holds (or its defaults).
    // One slider as it is without a line of its own in the file.
    int DefaultOf(bool dz, int stick) { var (d, r) = StickZones.Read(StickZones.Clear(IniText(), Selected!), Selected!); return (dz ? d : r)[stick]; }
    public bool IsDefault(bool dz, int stick) => Selected == null || (dz ? Deadzone : Range)[stick] == DefaultOf(dz, stick);
    public void Default(bool dz, int stick) { if (Selected == null) return; if (dz) SetDeadzone(stick, DefaultOf(dz, stick)); else SetRange(stick, DefaultOf(dz, stick)); }
    void SyncSliders()
    {
        if (Selected == null) { Deadzone[0] = Deadzone[1] = 0; Range[0] = Range[1] = 100; return; }
        var (dz, range) = StickZones.Read(IniText(), Selected);
        for (int k = 0; k < 2; k++) { Deadzone[k] = dz[k]; Range[k] = range[k]; }
    }

    public StickState(string iniPath, Func<IPadSource> makeSource, Func<DateTime>? clock = null)
    {
        this.iniPath = iniPath; file = new(iniPath);
        this.makeSource = makeSource;
        this.clock = clock ?? (() => OpenSmash.Core.SteadyClock.UtcNow);
    }

    readonly PadFile file;
    public string IniText() => file.Text();

    public void Start()
    {
        if (source == null)
        {
            try { source = makeSource(); }
            catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or InvalidOperationException)
            {
                source = null; SetStatus("Controllers could not be read: " + e.Message, true);
            }
        }
        if (source != null && source.Problem != "") SetStatus(source.Problem, true);
        Scan();
    }

    public void Stop()
    {
        Cal.Cancel();
        source?.Dispose();
        source = null;
    }

    void Scan()
    {
        nextScan = clock().AddSeconds(1);
        if (source == null) { Pads = Array.Empty<PadDevice>(); Selected = null; return; }
        Pads = source.Pads();
        if (Selected != null && !Pads.Contains(Selected)) { Selected = null; Cancel(); }
        if (Selected == null && Pads.Count > 0) { Selected = Pads[0]; SyncSliders(); }
        if (source.Problem == "" && Pads.Count == 0) SetStatus(NoPads, false);
        else if (source.Problem == "" && Status == NoPads) SetStatus("", false);
    }

    public void Choose(int index)
    {
        if (index < 0 || index >= Pads.Count) return;
        Selected = Pads[index]; Cal.Cancel(); SyncSliders(); SetStatus("", false);
    }

    // One reading of the sticks (the surface's timer; the tests call it with their own pad and clock).
    public void Poll()
    {
        if (clock() >= nextScan) Scan();   // (while it measures too: a pad unplugged then ends it, RemapArtwork.cs)
        if (Selected == null || source == null) { Left = Right = (0, 0); return; }
        source.Pressed(Selected.Id);   // (SDL's update)
        Left = source.Stick(Selected.Id, false);
        Right = source.Stick(Selected.Id, true);
        var was = Cal.Now;
        Cal.Feed(clock(), Left, Right);
        if (Cal.Now != was)
        {
            SetStatus("", false);
            if (Cal.Now == StickCalibration.Step.Done) SaveMeasured();
        }
    }

    // One stick measured (0 left, 1 right); the other keeps its values.
    public void Calibrate(int stick)
    {
        if (!Ready) return;
        Cal.Start(clock(), stick);
        SetStatus("", false);
    }

    public bool Cancel()
    {
        if (!Measuring) return false;
        Cal.Cancel(); SetStatus("Cancelled.", false);
        return true;
    }

    // A finished calibration: the measured stick's sliders moved to what it measured, and saved. A stick not measured,
    // or never moved, keeps what it had.
    void SaveMeasured()
    {
        for (int k = 0; k < 2; k++)
        {
            if (!Cal.Measures(k) || !Cal.Moved(k)) continue;
            var (dz, outer) = Cal.Result(Selected!.Type, k);
            Deadzone[k] = dz ?? StickCalibration.DefaultDeadzone(Selected.Type);
            Range[k] = outer ?? StickCalibration.DefaultOuter(Selected.Type);
        }
        if (WriteText(StickZones.Write(IniText(), Selected!, Deadzone, Range))) SetStatus("Saved.", false);
        Cal.Cancel();
    }

    public void Reset()
    {
        if (Selected == null) return;
        Cal.Cancel();
        if (WriteText(StickZones.Clear(IniText(), Selected))) { SetStatus("Sticks reset.", false); SyncSliders(); }
    }

    bool WriteText(string text)
    {
        try
        {
            file.Write(text);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { SetStatus("controllers.ini could not be written: " + e.Message, true); return false; }
    }

    void SetStatus(string text, bool bad) { Status = text; StatusBad = bad; }
}

public sealed partial class ClassicSurface
{
    readonly float[] _dzTrackX = new float[2], _dzTrackW = new float[2], _rangeTrackX = new float[2], _rangeTrackW = new float[2];   // (the sliders' tracks, for a drag: ClassicSurface's pointer handlers)

    // A slider's id: "sticks:dz:0" (the left stick's Dead zone), "sticks:range:1" (the right stick's Range).
    static (bool Dz, int Stick)? StickSliderOf(string id) =>
        id.StartsWith("sticks:dz:") && int.TryParse(id[10..], out int a) && a is 0 or 1 ? (true, a)
        : id.StartsWith("sticks:range:") && int.TryParse(id[13..], out int b) && b is 0 or 1 ? (false, b) : null;

    // A press or drag on one of the sliders (the pointer's x in the surface's pixels).
    internal bool DragStickSlider(string pressed, float px)
    {
        if (_sticks == null || StickSliderOf(pressed) is not { } sl) return false;
        int k = sl.Stick;
        if (sl.Dz && _dzTrackW[k] > 0) _sticks.SetDeadzone(k, (int)Math.Round((px - _dzTrackX[k]) / _dzTrackW[k] * StickCalibration.MaxDeadzone), save: false);
        else if (!sl.Dz && _rangeTrackW[k] > 0) _sticks.SetRange(k, StickCalibration.MinOuter + (int)Math.Round((px - _rangeTrackX[k]) / _rangeTrackW[k] * (100 - StickCalibration.MinOuter)), save: false);
        else return false;
        return true;
    }
}
