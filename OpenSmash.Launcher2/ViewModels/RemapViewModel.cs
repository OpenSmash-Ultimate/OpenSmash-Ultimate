using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSmash.Launcher;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>One console button of the Button layout screen: what it is now, Set (then press the pad's button), Default.</summary>
internal sealed partial class RemapButtonViewModel(RemapViewModel owner, string button) : ObservableObject
{
    public string Button { get; } = button;
    public string Label { get; } = UiText.T(PadProfile.ButtonLabel(button));
    /// <summary>The button as its cap reads ("A", "ZL", "+").</summary>
    public string Glyph { get; } = button switch
    {
        "PLUS" => "+", "MINUS" => "\u2212", "LSTICK" => "LS", "RSTICK" => "RS",
        "UP" => "\u2191", "DOWN" => "\u2193", "LEFT" => "\u2190", "RIGHT" => "\u2192",
        _ => button,
    };
    /// <summary>What the button does with the game's own controls as they come (the game's Options > Controls changes that).</summary>
    public string Action { get; } = UiText.T(button switch
    {
        "A" => "Attack", "B" => "Special", "X" or "Y" => "Jump", "L" or "R" => "Grab", "ZL" or "ZR" => "Shield",
        "PLUS" => "Pause", "MINUS" => "Select", _ => PadProfile.ButtonLabel(button),
    });
    /// <summary>On the row's chip: the pad's button for it, or that its press is waited for.</summary>
    public string ChipText => IsCapturing ? UiText.T("Press a button…") : Shown;
    partial void OnShownChanged(string value) => OnPropertyChanged(nameof(ChipText));
    [ObservableProperty] private string _shown = "";
    [ObservableProperty] private bool _isCapturing;
    /// <summary>Set by this pad's own section (not the pad's defaults, or another section such as its type's).</summary>
    [ObservableProperty] private bool _isOwn;
    public string DefaultText => UiText.T("Default");
    public string SetText => IsCapturing ? UiText.T("Press…") : UiText.T("Set");
    partial void OnIsCapturingChanged(bool value) { OnPropertyChanged(nameof(SetText)); OnPropertyChanged(nameof(ChipText)); }

    [RelayCommand] void Set() => owner.BeginCapture(Button);
    [RelayCommand] void Default() => owner.Write(Button, null);
}

/// <summary>
/// Settings > Controls > Button layout (OpenSmash.Avalonia's Visuals/RemapArtwork.cs RemapState, the Windows launcher's
/// RemapPage.cs): pick a pad, press Set beside a console button, then the pad's button for it. Written to the pad's
/// [device &lt;GUID&gt;] section of controllers.ini.
/// </summary>
internal sealed partial class RemapViewModel : PadPanelViewModel
{
    ISet<string> _before = new HashSet<string>();
    DateTime _captureUntil;
    string? _capturing;

    public override string Title => UiText.T("Button layout");
    public ObservableCollection<RemapButtonViewModel> Buttons { get; } = new();
    [ObservableProperty] private bool _dpadOn;
    [ObservableProperty] private bool _tauntsOn;
    bool _showing;
    public string DpadText => UiText.T("D-pad moves the fighter");
    public string TauntText => UiText.T("Left stick taunts");
    public string PadsText => UiText.T("Your controllers").ToUpperInvariant();
    public string ButtonsText => UiText.T("Buttons").ToUpperInvariant();
    public string ResetText => UiText.T("Reset to default");
    public string HelpText => UiText.T("Click a button's box, then press the button on your controller that should do it. Saved for this model of controller, on any port.");
    public string ActionsText => UiText.T("Named by what each does with the game's own controls; the game's Options > Controls changes those.");
    public string ConnectText => UiText.T("Connect a controller to set its buttons. It shows here as soon as the game can use it.");
    public string PadName => SelectedPad?.Name ?? "";

    public RemapViewModel(string root, Func<IPadSource>? makeSource = null) : base(root, makeSource)
    {
        foreach (string b in PadProfile.Buttons) Buttons.Add(new RemapButtonViewModel(this, b));
        Show();
    }

    protected override bool CanRescan => _capturing == null;

    protected override void Stopping() => EndCapture();

    protected override void PadChanged()
    {
        EndCapture();
        Show();
    }

    /// <summary>The rows and switches as the pad's sections say now.</summary>
    void Show()
    {
        var pad = Pad;
        string ini = pad == null ? "" : IniText();
        foreach (var row in Buttons)
        {
            if (pad == null) { row.Shown = ""; row.IsOwn = false; continue; }
            var (value, from) = PadProfile.Effective(ini, pad.Guid, pad.Name, pad.Type, row.Button);
            string shown = string.Join(" + ", value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(s => UiText.T(PadProfile.SourceLabel(s))));
            bool own = from.Equals(PadProfile.SectionFor(pad.Guid), StringComparison.OrdinalIgnoreCase);
            row.Shown = shown + (from == "" || own ? "" : "  (" + from + ")");
            row.IsOwn = own;
        }
        _showing = true;
        DpadOn = On(ini, "dpad_moves");
        TauntsOn = On(ini, "stick_taunts");
        _showing = false;
        OnPropertyChanged(nameof(PadName));
        OnPropertyChanged(nameof(Ready));
    }

    bool On(string ini, string key) =>
        Pad is { } pad && PadProfile.Effective(ini, pad.Guid, pad.Name, pad.Type, key).Value.Equals("on", StringComparison.OrdinalIgnoreCase);

    // (the two switches, turned by hand: written at once)
    partial void OnDpadOnChanged(bool value) { if (!_showing) Write("dpad_moves", value ? "on" : "off"); }
    partial void OnTauntsOnChanged(bool value) { if (!_showing) Write("stick_taunts", value ? "on" : "off"); }

    public void BeginCapture(string button)
    {
        if (!Ready || Pad is not { } pad) return;
        EndCapture();
        _capturing = button;
        _before = Source!.Pressed(pad.Id);
        _captureUntil = DateTime.UtcNow.AddSeconds(8);
        Buttons.First(b => b.Button == button).IsCapturing = true;
        SetStatus(string.Format(UiText.T("Press a button for {0}. Esc to cancel."), UiText.T(PadProfile.ButtonLabel(button))), false);
    }

    void EndCapture()
    {
        _capturing = null;
        foreach (var row in Buttons) row.IsCapturing = false;
    }

    public override bool Escape()
    {
        if (_capturing == null) return false;
        EndCapture();
        SetStatus(UiText.T("Cancelled."), false);
        return true;
    }

    protected override void Poll()
    {
        if (_capturing == null || Pad is not { } pad || Source == null) return;
        var now = Source.Pressed(pad.Id);
        string? pressed = PadProfile.NewlyPressed(_before, now);
        _before = new HashSet<string>(_before.Intersect(now));   // (let go since: pressing it again counts)
        if (pressed != null)
        {
            string button = _capturing;
            EndCapture();
            Write(button, pressed);
        }
        else if (DateTime.UtcNow > _captureUntil)
        {
            EndCapture();
            SetStatus(UiText.T("No button pressed. Try again."), false);
        }
    }

    public void Write(string key, string? value)
    {
        if (Pad is not { } pad) return;
        string text = PadProfile.Set(IniText(), PadProfile.SectionFor(pad.Guid), key, value, pad.Name + " (" + pad.Type + ")");
        if (!Save(text)) return;
        if (PadProfile.Buttons.Contains(key))
            SetStatus(value == null
                ? string.Format(UiText.T("{0} is back to default."), UiText.T(PadProfile.ButtonLabel(key)))
                : string.Format(UiText.T("{0} is now {1}."), UiText.T(PadProfile.ButtonLabel(key)), UiText.T(PadProfile.SourceLabel(value))), false);
        else SetStatus(UiText.T("Saved."), false);
        Show();
    }

    void Toggle(string key)
    {
        if (Pad is not { } pad) return;
        bool on = PadProfile.Effective(IniText(), pad.Guid, pad.Name, pad.Type, key).Value.Equals("on", StringComparison.OrdinalIgnoreCase);
        Write(key, on ? "off" : "on");
    }

    [RelayCommand] void ToggleDpad() => Toggle("dpad_moves");
    [RelayCommand] void ToggleTaunts() => Toggle("stick_taunts");

    [RelayCommand]
    void ResetPad()
    {
        if (Pad is not { } pad) return;
        string text = IniText();
        foreach (string k in PadProfile.Buttons.Concat(PadProfile.Switches)) text = PadProfile.Set(text, PadProfile.SectionFor(pad.Guid), k, null);
        if (Save(text)) SetStatus(UiText.T("Controller reset."), false);
        Show();
    }
}
