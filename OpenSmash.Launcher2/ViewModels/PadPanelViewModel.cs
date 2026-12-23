using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using OpenSmash.Launcher;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>A connected pad in the pad list.</summary>
internal sealed class PadChoiceViewModel(PadDevice pad)
{
    public PadDevice Pad { get; } = pad;
    public string Name { get; } = pad.Name;
    /// <summary>The kind of pad as the game sees it ("xbox", "ps5"...), under its name on its card.</summary>
    public string Kind { get; } = pad.Type.Length > 0 ? UiText.T("Connected") + "  ·  " + pad.Type : UiText.T("Connected");
    public override string ToString() => Name;
}

/// <summary>
/// What the two controller screens share (Button layout, Calibrate sticks): the pads read through the game's own SDL
/// (build\SDL3.dll on Windows: PadProbe.cs, linked from OpenSmash.Avalonia), so a pad is named, typed and identified as the
/// game sees it, and the pad's own [device &lt;GUID&gt;] section of config\controllers.ini (PadProfile.cs) that the game reads
/// for that model of pad on any port. SDL is open only while the screen is shown, so the game finds the pads free.
/// </summary>
internal abstract partial class PadPanelViewModel : PanelViewModel
{
    protected readonly string Root;
    readonly Func<IPadSource> _makeSource;
    protected IPadSource? Source;
    DispatcherTimer? _timer;
    DateTime _nextScan;
    const string NoPads = "Connect a controller.";

    public ObservableCollection<PadChoiceViewModel> Pads { get; } = new();
    [ObservableProperty] private PadChoiceViewModel? _selectedPad;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _statusBad;

    public bool HasPads => Pads.Count > 0;
    public bool Ready => SelectedPad != null && Source != null;
    public string NoPadText => UiText.T("No controller connected.");
    public string AppliesText => UiText.T("Changes apply the next time the game starts.");
    protected PadDevice? Pad => SelectedPad?.Pad;
    protected string IniPath => ProjectFolder.ConfigFile(Root, "controllers.ini");

    protected PadPanelViewModel(string root, Func<IPadSource>? makeSource = null)
    {
        Root = root;
        _makeSource = makeSource ?? (() => DefaultSource(root));
    }

    /// <summary>The game's own SDL: build\SDL3.dll on Windows (read beside the settings, so a folder copied to try the page
    /// on works with the DLL copied in); elsewhere where the game's build keeps it.</summary>
    static IPadSource DefaultSource(string root) =>
        OperatingSystem.IsWindows() ? new SdlPadSource(Path.Combine(root, "build", "SDL3.dll"), root) : PadSources.ForProject(root);

    /// <summary>(tests) the simulated pads in place of SDL.</summary>
    public static Func<IPadSource>? TestSource { get; set; }

    public override void OnShown()
    {
        if (Source == null)
        {
            try { Source = (TestSource ?? _makeSource)(); }
            catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException
                                          or InvalidOperationException or ArgumentException)
            {
                Source = null;
                SetStatus(UiText.T("Controllers could not be read: ") + e.Message, true);
            }
        }
        if (Source != null && Source.Problem != "") SetStatus(UiText.T(Source.Problem), true);
        Scan();
        // (shown again with the same pads: its values as the file has them now, and usable again)
        OnPropertyChanged(nameof(Ready));
        PadChanged();
        _timer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Input, (_, _) => Tick());
        _timer.Start();
    }

    public override void OnHidden()
    {
        _timer?.Stop();
        Stopping();
        Source?.Dispose();
        Source = null;
        OnPropertyChanged(nameof(Ready));
    }

    /// <summary>The screen goes (a capture or a measurement is dropped).</summary>
    protected virtual void Stopping() { }

    /// <summary>Whether the pad list may change now (not while a button waits for its press, or a stick is measured).</summary>
    protected virtual bool CanRescan => true;

    void Tick()
    {
        if (DateTime.UtcNow >= _nextScan && CanRescan) Scan();
        Poll();
    }

    /// <summary>One reading of the chosen pad (60 a second while the screen is shown).</summary>
    protected abstract void Poll();

    /// <summary>Another pad was chosen: its saved values are shown.</summary>
    protected abstract void PadChanged();

    void Scan()
    {
        _nextScan = DateTime.UtcNow.AddSeconds(1);
        var now = Source?.Pads() ?? [];
        if (!now.SequenceEqual(Pads.Select(p => p.Pad)))
        {
            var keep = Pad;
            Pads.Clear();
            foreach (var pad in now) Pads.Add(new PadChoiceViewModel(pad));
            SelectedPad = Pads.FirstOrDefault(p => p.Pad == keep) ?? Pads.FirstOrDefault();
            OnPropertyChanged(nameof(HasPads));
        }
        if (Source != null && Source.Problem == "" && Pads.Count == 0) SetStatus(UiText.T(NoPads), false);
        else if (Source != null && Source.Problem == "" && Status == UiText.T(NoPads)) SetStatus("", false);
    }

    partial void OnSelectedPadChanged(PadChoiceViewModel? value)
    {
        OnPropertyChanged(nameof(Ready));
        PadChanged();
    }

    protected string IniText()
    {
        try { return File.Exists(IniPath) ? File.ReadAllText(IniPath) : ""; }
        catch (IOException) { return ""; }
    }

    protected bool Save(string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(IniPath)!);
            File.WriteAllText(IniPath, text, new UTF8Encoding(false));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            SetStatus(UiText.T("controllers.ini could not be written: ") + e.Message, true);
            return false;
        }
    }

    protected void SetStatus(string text, bool bad)
    {
        Status = text;
        StatusBad = bad;
    }

    // (for the parts of a panel: ControllerViewModel's buttons and sticks)
    internal PadDevice? CurrentPad => Pad;
    internal IPadSource? CurrentSource => Source;
    internal string ReadIni() => IniText();
    internal bool WriteIni(string text) => Save(text);
    internal void Say(string text, bool bad) => SetStatus(text, bad);

    /// <summary>Opens controllers.ini in the system's editor (made with the game's first lines when it is not there yet).</summary>
    [CommunityToolkit.Mvvm.Input.RelayCommand]
    void OpenFile()
    {
        try
        {
            if (!File.Exists(IniPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(IniPath)!);
                File.WriteAllText(IniPath, "[general]\nkeyboard_player = 1\nbackground = 1\n");
            }
            Tools.Open(IniPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { SetStatus(e.Message, true); }
    }
}
