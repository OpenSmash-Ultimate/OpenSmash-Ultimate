using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSmash.Core;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>A preset's row: its name (renamed in place), its mods, whether Modded plays it first, its code patches.</summary>
internal sealed partial class PresetRowViewModel : ObservableObject
{
    readonly PresetsViewModel _owner;
    public LaunchPreset Preset { get; }
    public string Id => Preset.Id;

    [ObservableProperty] private string _name;
    [ObservableProperty] private bool _isDefault;
    [ObservableProperty] private string _modsText = "";
    [ObservableProperty] private string _missingText = "";
    public bool HasMissing => MissingText.Length > 0;
    public IReadOnlyList<string> CodeChoices { get; }
    [ObservableProperty] private string _codeChoice;
    public string DefaultTip => UiText.T(IsDefault ? "Modded on the Play page starts with this preset. Press to stop." : "Make Modded on the Play page start with this preset.");

    bool _ready;

    public PresetRowViewModel(PresetsViewModel owner, LaunchPreset preset, bool isDefault, IReadOnlyDictionary<string, bool> installed)
    {
        _owner = owner;
        Preset = preset;
        _name = preset.Name;
        _isDefault = isDefault;
        CodeChoices = [UiText.T("Code patches as the game decides"), UiText.T("Code patches on"), UiText.T("Code patches off")];
        _codeChoice = CodeChoices[preset.CodePatches switch { null => 0, true => 1, false => 2 }];
        int here = preset.Mods.Count(installed.ContainsKey), gone = preset.Mods.Count - here;
        _modsText = string.Format(UiText.T(here == 1 ? "{0} mod" : "{0} mods"), here);
        _missingText = gone == 0 ? "" : string.Format(UiText.T(gone == 1 ? "{0} mod of it is not installed any more" : "{0} mods of it are not installed any more"), gone);
        _ready = true;
    }

    partial void OnIsDefaultChanged(bool value) => OnPropertyChanged(nameof(DefaultTip));
    partial void OnMissingTextChanged(string value) => OnPropertyChanged(nameof(HasMissing));

    partial void OnCodeChoiceChanged(string value)
    {
        if (!_ready) return;
        Preset.CodePatches = CodeChoices.ToList().IndexOf(value) switch { 1 => true, 2 => false, _ => null };
        _owner.Save();
    }

    /// <summary>The name, written when the field lets go of it (Enter or leaving it).</summary>
    public void Rename()
    {
        string name = LaunchPresets.CleanName(Name);
        if (name.Length == 0 || name == Preset.Name) { Name = Preset.Name; return; }
        Preset.Name = name;
        Name = name;
        _owner.Save();
    }

    [RelayCommand] void ToggleDefault() => _owner.SetDefault(this);
    [RelayCommand] void ChooseMods() => _owner.ChooseMods(this);
    [RelayCommand] Task Delete() => _owner.DeleteAsync(this);
}

/// <summary>
/// Mods > Presets: the named sets of mods the Play page's Modded mode plays (OpenSmash.Core.LaunchPresets,
/// config\launch_presets.json, the same file the other launchers keep). A preset's mods are chosen on Installed with the
/// preset picked in its Preset list; here a preset is made, renamed, deleted, made Modded's first choice, and given its
/// code patches' switch, as the Windows launcher's preset editor does (LauncherForm.PresetEditor.cs).
/// </summary>
internal sealed partial class PresetsViewModel : PanelViewModel
{
    readonly ModsViewModel _page;
    LaunchPresets _presets = new();
    public override string Title => UiText.T("Presets");

    public ObservableCollection<PresetRowViewModel> Rows { get; } = new();
    [ObservableProperty] private bool _isEmpty = true;
    [ObservableProperty] private string _notice = "";
    public bool HasNotice => Notice.Length > 0;
    public string Intro => UiText.T("A preset is a set of mods to play together. Modded on the Play page plays the one you pick there; the mods stay installed, and \"All my mods\" brings your own set back.");
    public string EmptyText => UiText.T("No presets yet.");

    public PresetsViewModel(ModsViewModel page)
    {
        _page = page;
        page.StatusChanged += Load;
    }

    partial void OnNoticeChanged(string value) => OnPropertyChanged(nameof(HasNotice));

    public override void OnShown() => Load();

    void Load()
    {
        if (_page.Service == null) return;
        _presets = LaunchPresets.Load(_page.Service.Root);
        var installed = _page.Installed();
        Rows.Clear();
        foreach (var p in _presets.Presets) Rows.Add(new PresetRowViewModel(this, p, _presets.Default == p.Id, installed));
        IsEmpty = Rows.Count == 0;
        Notice = _presets.Foreign ? UiText.T("config\\launch_presets.json is not one this launcher reads, so presets cannot be changed here.") : "";
    }

    public void Save()
    {
        if (_page.Service == null) return;
        if (!_presets.Save(_page.Service.Root) && _presets.Foreign)
            Notice = UiText.T("config\\launch_presets.json is not one this launcher reads, so presets cannot be changed here.");
        _page.Service.Play?.ModsChanged();
        _page.Mine?.LoadPresets();
    }

    bool CanAdd()
    {
        if (_presets.Foreign) return false;
        if (_presets.Presets.Count < LaunchPresets.MaxPresets) return true;
        _ = Dialogs.Instance.TellAsync("Presets", string.Format(UiText.T("{0} presets at most: delete one first."), LaunchPresets.MaxPresets));
        return false;
    }

    /// <summary>An empty preset, its mods chosen next on Installed.</summary>
    [RelayCommand]
    void New()
    {
        if (!CanAdd()) return;
        var p = _presets.Add(_presets.FreeName(UiText.T("My preset")), [], null);
        Save();
        Load();
        _page.Mine?.EditPreset(p.Id);
        _page.ShowTab("Installed");
    }

    /// <summary>The mods on now, kept as a preset.</summary>
    [RelayCommand]
    void SaveCurrent()
    {
        if (!CanAdd()) return;
        var on = _page.Installed().Where(kv => kv.Value).Select(kv => kv.Key).OrderBy(n => n, StringComparer.Ordinal).ToList();
        bool? code = _page.Status?.Mods.FirstOrDefault(m => m.Name == ModsService.CodePatches)?.Enabled;
        _presets.Add(_presets.FreeName(UiText.T("My preset")), on, code);
        Save();
        Load();
    }

    public void SetDefault(PresetRowViewModel row)
    {
        _presets.Default = _presets.Default == row.Id ? null : row.Id;
        Save();
        foreach (var r in Rows) r.IsDefault = r.Id == _presets.Default;
    }

    public void ChooseMods(PresetRowViewModel row)
    {
        _page.Mine?.EditPreset(row.Id);
        _page.ShowTab("Installed");
    }

    public async Task DeleteAsync(PresetRowViewModel row)
    {
        if (!await Dialogs.Instance.ConfirmAsync("Delete the preset?",
                string.Format(UiText.T("Delete the preset \"{0}\"? Its mods stay installed."), row.Preset.Name), "Delete", danger: true)) return;
        _presets.Remove(row.Id);
        Save();
        Load();
    }
}
