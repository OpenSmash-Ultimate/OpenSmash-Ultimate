// The buttons of Settings > Controls > Button layout (its page: ControllerArtwork.cs): pick a connected pad, press a
// console button's box, then the pad's button for it. Written to config/controllers.ini as
// [device <GUID>] (PadProfile.cs), which the game takes for that model of pad on any port, over [device default]
// and the pad's type's and name's sections (runtime/hle_pad.c). SDL is open only while the page is shown, so the
// game finds the pads free.
using System.Text;
using OpenSmash.Launcher;

namespace OpenSmash.Visuals;

// The page's state, apart from its drawing (the desktop tests drive it with simulated pads).
internal sealed class RemapState
{
    readonly string iniPath;
    readonly Func<IPadSource> makeSource;
    readonly Func<DateTime> clock;
    IPadSource? source;
    ISet<string> before = new HashSet<string>();
    DateTime captureUntil, nextScan;
    internal const string NoPads = "Connect a controller.";

    public IReadOnlyList<PadDevice> Pads { get; private set; } = Array.Empty<PadDevice>();
    public PadDevice? Selected { get; private set; }
    public string? Capturing { get; private set; }   // the console button waiting for a press
    public Func<string, string?>? Printed { get; init; }   // (what is printed on the pad for a control)
    public Func<string, string?>? Known { get; init; }     // (another name for a console button)
    string Called(string button) => Known?.Invoke(button) ?? UiLocale.Text(PadProfile.ButtonLabel(button));
    public ISet<string> Held { get; private set; } = new HashSet<string>();   // (the pad's controls pressed now)
    public string Status { get; private set; } = "";
    public bool StatusBad { get; private set; }
    public bool Ready => Selected != null && source != null;

    public RemapState(string iniPath, Func<IPadSource> makeSource, Func<DateTime>? clock = null)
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
        Capturing = null;
        source?.Dispose();
        source = null;
    }

    void Scan()
    {
        nextScan = clock().AddSeconds(1);
        if (source == null) { Pads = Array.Empty<PadDevice>(); Selected = null; return; }
        Pads = source.Pads();
        if (Selected != null && !Pads.Contains(Selected)) { Selected = null; CancelCapture(); }
        if (Selected == null && Pads.Count > 0) Selected = Pads[0];
        if (source.Problem == "" && Pads.Count == 0) SetStatus(NoPads, false);
        else if (source.Problem == "" && Status == NoPads) SetStatus("", false);
    }

    public void Choose(int index)
    {
        if (index < 0 || index >= Pads.Count) return;
        Selected = Pads[index]; Capturing = null;
    }

    // One step of the capture (the surface's timer; the tests call it with their own pad).
    public void Poll()
    {
        if (clock() >= nextScan) Scan();   // (while it waits too: unplugged then, the pad could not answer, and plugged in again it was not heard until the time was up)
        if (Selected == null || source == null) { Held = new HashSet<string>(); return; }
        var now = Held = source.Pressed(Selected.Id);
        if (Capturing == null) return;
        string? pressed = PadProfile.NewlyPressed(before, now);
        before = new HashSet<string>(before.Intersect(now));   // (released since: a second press of it counts)
        if (pressed != null)
        {
            string b = Capturing;
            Capturing = null;
            Write(b, pressed);
        }
        else if (clock() > captureUntil)
        {
            Capturing = null;
            SetStatus("No button pressed. Try again.", false);
        }
    }

    public void BeginCapture(string button, bool byPad = false)
    {
        if (Selected == null || source == null || !PadProfile.Buttons.Contains(button)) return;
        Capturing = button;
        before = source.Pressed(Selected.Id);
        captureUntil = clock().AddSeconds(8);
        SetStatus(UiLocale.Format(byPad ? "Press a button for {0}. Wait to cancel." : "Press a button for {0}. Esc to cancel.", Called(button)), false);   // (every button of the pad can be the answer: with a pad, only time cancels)
    }

    public bool CancelCapture()
    {
        if (Capturing == null) return false;
        Capturing = null; SetStatus("Cancelled.", false);
        return true;
    }

    public void Write(string key, string? value)
    {
        if (Selected == null) return;
        try
        {
            string text = PadProfile.Set(IniText(), PadProfile.SectionFor(Selected.Guid), key, value, Selected.Name + " (" + Selected.Type + ")");
            Save(text);
            if (PadProfile.Buttons.Contains(key))
                SetStatus(value == null ? UiLocale.Format("{0} is back to default.", Called(key))
                                        : UiLocale.Format("{0} is now {1}.", Called(key), Printed?.Invoke(value) ?? UiLocale.Text(PadProfile.SourceLabel(value))), false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { SetStatus("controllers.ini could not be written: " + e.Message, true); }
    }

    public string Effective(string key) => Selected == null ? "" : PadProfile.Effective(IniText(), Selected.Guid, Selected.Name, Selected.Type, key).Value;

    public void Toggle(string key)
    {
        if (Selected == null) return;
        Write(key, Effective(key).Equals("on", StringComparison.OrdinalIgnoreCase) ? "off" : "on");
    }

    public void ResetPad()
    {
        if (Selected == null) return;
        string text = IniText();
        foreach (string k in PadProfile.Buttons) text = PadProfile.Set(text, PadProfile.SectionFor(Selected.Guid), k, null);
        // (D-pad moves and Stick taunts are only in the game's own menu now: one left on is taken out wherever this pad has it from)
        foreach (var (section, keys) in PadProfile.Layers(text, Selected.Guid, Selected.Name, Selected.Type))
            foreach (string k in PadProfile.Switches) if (keys.ContainsKey(k)) text = PadProfile.Set(text, section, k, null);
        try { Save(text); SetStatus("Controller reset.", false); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { SetStatus("controllers.ini could not be written: " + e.Message, true); }
    }

    void Save(string text) => file.Write(text);

    void SetStatus(string text, bool bad) { Status = text; StatusBad = bad; }
}
