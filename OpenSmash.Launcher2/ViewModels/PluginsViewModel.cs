using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSmash.Core;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>A plugin's row: its name, version, where it comes from, and whether it is here.</summary>
internal sealed record PluginRowViewModel(string Name, string Version, string Badge, bool IsGood, bool IsMissing, string Source, string Link)
{
    public bool HasLink => Link.Length > 0;
    public bool HasVersion => Version.Length > 0;
    public void Open() { if (HasLink) Tools.Open(Link); }
}

/// <summary>
/// Mods > Plugins: the community plugins some movesets and new fighters need (tools/std_plugins.py pins them; os_mods.py
/// status lists them), and plugins dropped into skyline\plugins by hand. Download the missing ones (os_mods.py fetch),
/// download them all again (fetch --again), add .nro files from a folder (OpenSmash.Core.PluginImport), and rebuild the
/// plugins mods bring (os_mods.py build), as the Windows launcher's Plugins page does (LauncherForm.Paint.cs
/// PaintSetupModding).
/// </summary>
internal sealed partial class PluginsViewModel : PanelViewModel
{
    readonly ModsViewModel _page;
    public override string Title => UiText.T("Plugins");

    public ObservableCollection<PluginRowViewModel> Rows { get; } = new();
    [ObservableProperty] private string _note = "";
    [ObservableProperty] private bool _noteIsBuild;
    [ObservableProperty] private string _log = "";
    [ObservableProperty] private bool _isEmpty;

    public bool HasNote => Note.Length > 0;
    public bool HasLog => Log.Length > 0;
    public bool IsBusy => _page.IsBusy;
    public string Intro => UiText.T("Plugins that some movesets and new fighters need. OpenSmash downloads the ones it knows; a plugin added by hand shows as Custom.");
    public string EmptyText => UiText.T("The plugin list shows once the mods have been read.");

    public PluginsViewModel(ModsViewModel page)
    {
        _page = page;
        page.StatusChanged += Rebuild;
        page.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ModsViewModel.IsBusy)) OnPropertyChanged(nameof(IsBusy)); };
        Rebuild();
    }

    partial void OnNoteChanged(string value) => OnPropertyChanged(nameof(HasNote));
    partial void OnLogChanged(string value) => OnPropertyChanged(nameof(HasLog));

    public override void OnShown() => Rebuild();

    void Rebuild()
    {
        Rows.Clear();
        var status = _page.Status;
        foreach (var p in status?.Plugins ?? [])
        {
            bool custom = p.Source == "custom", native = p.Status == "native";
            string name = p.Name.EndsWith(".nro", StringComparison.OrdinalIgnoreCase) ? p.Name[..^4] : p.Name;
            string badge = custom ? UiText.T("Custom") : native ? UiText.T("Built into the game") : p.Fetched ? UiText.T("Downloaded") : UiText.T("Missing");
            string source = custom ? UiText.T("Added by hand to skyline\\plugins") : p.Source;
            string link = custom || source.Length == 0 ? "" : "https://" + source.Split(' ')[0];
            Rows.Add(new PluginRowViewModel(name, p.Version, badge, custom || native || p.Fetched, !custom && !native && !p.Fetched, source, link));
        }
        IsEmpty = Rows.Count == 0;
        Note = status switch
        {
            { NeedsBuild.Length: > 0 } s => UiText.T("Plugins need building before mods run:") + " " + s.NeedsBuild,
            { NeedsRefresh.Length: > 0 } s => UiText.T("Mods have new plugin files:") + " " + s.NeedsRefresh,
            _ => "",
        };
        NoteIsBuild = status?.NeedsBuild.Length > 0;
    }

    void Logged(string line)
    {
        var lines = (Log.Length == 0 ? [] : Log.Split('\n')).Append(line).TakeLast(10);
        Avalonia.Threading.Dispatcher.UIThread.Post(() => Log = string.Join("\n", lines));
    }

    [RelayCommand]
    Task DownloadMissing()
    {
        Log = "";
        return _page.ChangeAsync("Downloading the missing plugins", ["fetch"], log: Logged);
    }

    [RelayCommand]
    async Task DownloadAgain()
    {
        if (!await Dialogs.Instance.ConfirmAsync("Download the plugins again?",
                UiText.T("Every community plugin OpenSmash knows is downloaded again and replaces the one here. Plugins added by hand stay."),
                "Download again")) return;
        Log = "";
        await _page.ChangeAsync("Downloading the plugins again", ["fetch", "--again"], log: Logged);
    }

    /// <summary>.nro plugins from a folder (picked) copied into skyline\plugins.</summary>
    [RelayCommand]
    async Task AddPlugins()
    {
        if (_page.Service is not { } service) return;
        if (service.WhyNot() is { Length: > 0 } why) { await Dialogs.Instance.TellAsync("Not now", UiText.T(why)); return; }
        string? folder = await Pickers.FolderAsync("Add plugins: a folder with .nro files");
        if (string.IsNullOrEmpty(folder)) return;
        try
        {
            var result = PluginImport.Import([folder], service.PluginsFolder);
            Log = PluginImport.Summary(result);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            await Dialogs.Instance.TellAsync("Add plugins", e.Message);
            return;
        }
        await _page.RefreshAsync();
    }

    /// <summary>The plugins mods bring, built again (os_mods.py build): after an update, or when one does not load.</summary>
    [RelayCommand]
    async Task RebuildPlugins()
    {
        if (!NoteIsBuild && !await Dialogs.Instance.ConfirmAsync("Rebuild the plugins?",
                UiText.T("The plugins mods bring are built again for this version of the game. It takes a few minutes; the game cannot start meanwhile."),
                "Rebuild")) return;
        Log = "";
        await _page.ChangeAsync("Building the plugins", ["build"], log: Logged);
    }

    [RelayCommand]
    Task RefreshPlugins() => _page.ChangeAsync("Refreshing the plugins", ["refresh"], log: Logged);

    [RelayCommand]
    void OpenFolder()
    {
        if (_page.Service is not { } service) return;
        try
        {
            Directory.CreateDirectory(service.PluginsFolder);
            Tools.Open(service.PluginsFolder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { AppLog.Write("plugins: open: " + e.Message); }
    }

    [RelayCommand] static void OpenLink(PluginRowViewModel row) => row.Open();
}
