using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSmash.Launcher;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>A part of the Controls tab's controller panel (its buttons, its sticks): the panel (ControllerViewModel) has
/// the pads, SDL and the file; a part reads and writes through it.</summary>
internal abstract partial class PadPart(ControllerViewModel host) : ObservableObject
{
    protected ControllerViewModel Host { get; } = host;
    protected PadDevice? Pad => Host.CurrentPad;
    protected IPadSource? Source => Host.CurrentSource;
    public bool Ready => Host.Ready;
    protected string Status => Host.Status;
    protected string IniText() => Host.ReadIni();
    protected bool Save(string text) => Host.WriteIni(text);
    protected void SetStatus(string text, bool bad) => Host.Say(text, bad);

    protected internal virtual bool CanRescan => true;
    protected internal virtual void Stopping() { }
    protected internal abstract void PadChanged();
    protected internal abstract void Poll();
    public virtual bool Escape() => false;
}

/// <summary>
/// Settings > Controls, over the tab's rows: the connected controllers as cards, and the chosen one's sticks (live, with
/// their calibration: SticksViewModel) and buttons (RemapViewModel), saved in that model of pad's own [device &lt;GUID&gt;]
/// section of controllers.ini. The rows under it are every controller's defaults.
/// </summary>
internal sealed partial class ControllerViewModel : PadPanelViewModel
{
    public override string Title => UiText.T("Controllers");
    public RemapViewModel Remap { get; }
    public SticksViewModel Sticks { get; }

    public string PadsText => UiText.T("Your controllers").ToUpperInvariant();
    public string ResetText => UiText.T("Reset to default");
    public string OwnText => UiText.T("This controller's own sticks and buttons, kept for this model of controller on any port.");
    public string ConnectText => UiText.T("Connect a controller to calibrate its sticks and set its buttons. It shows here as soon as the game can use it.");
    public string PadName => SelectedPad?.Name ?? "";

    public ControllerViewModel(string root, Func<IPadSource>? makeSource = null) : base(root, makeSource)
    {
        Remap = new RemapViewModel(this);
        Sticks = new SticksViewModel(this);
    }

    protected override bool CanRescan => Remap.CanRescan && Sticks.CanRescan;

    protected override void Stopping()
    {
        Remap.Stopping();
        Sticks.Stopping();
    }

    protected override void PadChanged()
    {
        OnPropertyChanged(nameof(PadName));
        Remap.PadChanged();
        Sticks.PadChanged();
    }

    protected override void Poll()
    {
        Sticks.Poll();
        Remap.Poll();
    }

    public override bool Escape() => Remap.Escape() || Sticks.Escape();

    /// <summary>The chosen pad's own buttons, switches and sticks taken out: it plays as every controller does.</summary>
    [RelayCommand]
    void ResetPad()
    {
        Remap.ResetPad();
        Sticks.Reset();
        SetStatus(UiText.T("Controller reset."), false);
    }
}
