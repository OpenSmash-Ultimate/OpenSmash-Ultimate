using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSmash.Launcher;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>One row of the Settings page. The subclass says which control it has (SettingsView.axaml has one template
/// for each); Refresh copies the service's value in without writing it back.</summary>
internal abstract partial class SettingRowViewModel : ObservableObject
{
    protected readonly SettingsViewModel Owner;
    public SettingSpec Spec { get; }
    public string Key => Spec.Key;

    [ObservableProperty] private string _label = "";
    [ObservableProperty] private string _help = "";
    [ObservableProperty] private string _badge = "";
    [ObservableProperty] private bool _isEnabled = true;

    public bool HasHelp => Help.Length > 0;
    public bool HasBadge => Badge.Length > 0;
    partial void OnHelpChanged(string value) => OnPropertyChanged(nameof(HasHelp));
    partial void OnBadgeChanged(string value) => OnPropertyChanged(nameof(HasBadge));

    // (set while the service's values are copied in, so the setters do not write them back)
    protected bool Refreshing;

    protected SettingRowViewModel(SettingsViewModel owner, SettingSpec spec)
    {
        Owner = owner;
        Spec = spec;
        Retranslate();
    }

    public virtual void Retranslate()
    {
        Label = UiText.T(Spec.Label);
        Help = UiText.T(Spec.Help);
    }

    public void Refresh(SettingsService service)
    {
        Refreshing = true;
        try
        {
            IsEnabled = service.Enabled(Key) && Owner.Usable(Key);
            Badge = UiText.T(service.Badge(Key));
            // (a row both games have says so when SSBU Arena's side differs; a button row may say how things stand)
            string help = UiText.T(Spec.Help), note = UiText.T(service.Note(Key) is { Length: > 0 } n ? n : Owner.Status(Key) ?? "");
            Help = note.Length == 0 ? help : help.Length == 0 ? note : help + " " + note;
            Load(service);
        }
        finally { Refreshing = false; }
    }

    protected abstract void Load(SettingsService service);

    protected void Commit(string value)
    {
        if (!Refreshing) Owner.Change(Key, value);
    }

    public static SettingRowViewModel Create(SettingsViewModel owner, SettingSpec spec) => Services.SettingsService.Kind(spec) switch
    {
        RowKind.Switch => new SwitchRowViewModel(owner, spec),
        RowKind.Slider => new SliderRowViewModel(owner, spec),
        RowKind.Text => new TextRowViewModel(owner, spec),
        RowKind.Button => new ButtonRowViewModel(owner, spec),
        _ => new ChoiceRowViewModel(owner, spec),
    };
}

/// <summary>A value in a list. Swatches are the three colors of a theme (empty for every other list).</summary>
internal sealed class OptionViewModel(string value, string label, IReadOnlyList<IBrush>? swatches = null)
{
    public string Value { get; } = value;
    public string Label { get; } = label;
    public IReadOnlyList<IBrush> Swatches { get; } = swatches ?? [];
    public bool HasSwatches => Swatches.Count > 0;
}

internal sealed partial class ChoiceRowViewModel : SettingRowViewModel
{
    public ObservableCollection<OptionViewModel> Options { get; } = new();
    [ObservableProperty] private OptionViewModel? _selected;

    string[] _values = [];
    string[]? _labels;

    public ChoiceRowViewModel(SettingsViewModel owner, SettingSpec spec) : base(owner, spec) { }

    protected override void Load(SettingsService service)
    {
        var (values, labels) = service.Choices(Key);
        if (!values.SequenceEqual(_values) || !(labels ?? []).SequenceEqual(_labels ?? []) || Options.Count == 0)
        {
            _values = values;
            _labels = labels;
            BuildOptions(service);
        }
        string value = service.Value(Key);
        Selected = Options.FirstOrDefault(o => o.Value == value);
    }

    void BuildOptions(SettingsService service)
    {
        Selected = null;
        Options.Clear();
        for (int i = 0; i < _values.Length; i++)
        {
            string label = _labels != null && i < _labels.Length ? _labels[i] : _values[i];
            IReadOnlyList<IBrush>? swatches = null;
            if (Key == "theme_preset" && service.ThemeFor(_values[i]) is { } theme)
                swatches = [Brush.Parse(theme.Background), Brush.Parse(theme.Accent), Brush.Parse(theme.Text)];
            Options.Add(new OptionViewModel(_values[i], UiText.T(label), swatches));
        }
    }

    partial void OnSelectedChanged(OptionViewModel? value)
    {
        if (value != null) Commit(value.Value);
    }

    public override void Retranslate()
    {
        base.Retranslate();
        Options.Clear();   // (rebuilt by the next Refresh, in the new language)
    }
}

internal sealed partial class SwitchRowViewModel : SettingRowViewModel
{
    [ObservableProperty] private bool _isOn;

    public SwitchRowViewModel(SettingsViewModel owner, SettingSpec spec) : base(owner, spec) { }

    // (the catalog's On value is the first: "on" or "1")
    protected override void Load(SettingsService service) => IsOn = service.Value(Key) == Spec.Values[0];

    partial void OnIsOnChanged(bool value) => Commit(value ? Spec.Values[0] : Spec.Values[1]);
}

internal sealed partial class SliderRowViewModel : SettingRowViewModel
{
    [ObservableProperty] private double _value;
    [ObservableProperty] private double _minimum;
    [ObservableProperty] private double _maximum = 100;
    [ObservableProperty] private double _step = 1;
    string _unit = "%";

    double Snapped => Math.Round(Value / Step) * Step;
    public string ValueText => Snapped.ToString(System.Globalization.CultureInfo.InvariantCulture) + _unit;

    readonly DispatcherTimer _settle;

    public SliderRowViewModel(SettingsViewModel owner, SettingSpec spec) : base(owner, spec)
    {
        // (written once the slider rests, not at every step of a drag)
        _settle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _settle.Tick += (_, _) => { _settle.Stop(); Commit(Snapped.ToString(System.Globalization.CultureInfo.InvariantCulture)); };
    }

    protected override void Load(SettingsService service)
    {
        _settle.Stop();
        (Minimum, Maximum, Step, _unit) = service.Range(Key);
        Value = double.TryParse(service.Value(Key), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : Maximum;
        OnPropertyChanged(nameof(ValueText));
    }

    partial void OnValueChanged(double value)
    {
        OnPropertyChanged(nameof(ValueText));
        if (Refreshing) return;
        _settle.Stop();
        _settle.Start();
    }
}

internal sealed partial class TextRowViewModel : SettingRowViewModel
{
    [ObservableProperty] private string _text = "";
    public string Placeholder => UiText.T(SettingCatalog.Placeholder(Key));

    public TextRowViewModel(SettingsViewModel owner, SettingSpec spec) : base(owner, spec) { }

    protected override void Load(SettingsService service) => Text = service.Value(Key);

    // (bound with UpdateSourceTrigger=LostFocus: written when the field is left or Enter is pressed)
    partial void OnTextChanged(string value) => Commit(value.Trim());
}

internal sealed partial class ButtonRowViewModel : SettingRowViewModel
{
    public string ButtonText => UiText.T(Owner.ButtonText(Key) ?? (Spec.Labels is { Length: > 0 } l ? l[0] : "Open"));

    public ButtonRowViewModel(SettingsViewModel owner, SettingSpec spec) : base(owner, spec) { }

    protected override void Load(SettingsService service) => OnPropertyChanged(nameof(ButtonText));

    public override void Retranslate()
    {
        base.Retranslate();
        OnPropertyChanged(nameof(ButtonText));
    }

    [RelayCommand]
    void Run() => Owner.Run(Key);
}

/// <summary>One toggle of a group row: a member switch's short name, bound to that switch's own row.</summary>
internal sealed class GroupToggleViewModel(SwitchRowViewModel row, string shortLabel)
{
    public SwitchRowViewModel Row { get; } = row;
    public string Label { get; } = UiText.T(shortLabel);
}

/// <summary>Switches shown together as one row of toggles (Services/RowGroups.cs); each toggle writes its own setting.</summary>
internal sealed class SwitchGroupRowViewModel : SettingRowViewModel
{
    public IReadOnlyList<GroupToggleViewModel> Toggles { get; }

    public SwitchGroupRowViewModel(SettingsViewModel owner, SettingSpec spec, IReadOnlyList<GroupToggleViewModel> toggles) : base(owner, spec)
        => Toggles = toggles;

    // (the tag and whether it can be used: its members', as the group itself is no setting)
    protected override void Load(SettingsService service)
    {
        Badge = Toggles.Select(t => t.Row.Badge).FirstOrDefault(b => b.Length > 0) ?? "";
        IsEnabled = Toggles.Any(t => t.Row.IsEnabled);
    }
}
