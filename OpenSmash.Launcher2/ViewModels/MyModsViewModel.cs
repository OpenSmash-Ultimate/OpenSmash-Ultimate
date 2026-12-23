using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text.Json;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSmash.Core;
using OpenSmash.Launcher2.Controls;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>A filter over the list: All, On, Off, Warnings, with how many rows it keeps.</summary>
internal sealed partial class ModFilterViewModel(string key, string english, Action<string> choose) : ObservableObject
{
    public string Key { get; } = key;
    public string English { get; } = english;
    [ObservableProperty] private string _text = UiText.T(english);
    [ObservableProperty] private bool _isOn;
    [RelayCommand] void Choose() => choose(Key);
}

/// <summary>
/// A row of Installed. Kinds, as the Windows launcher lists them (LauncherForm.cs BuildModLines):
///   a mod (one folder);
///   a group: the parts of one download (os_mods.py status "group"), with its parts under it while it is open;
///   a part of an open group;
///   a pick: a costume pack's colors (status "pick"), one of them on at a time, chosen in a list.
/// </summary>
internal sealed partial class ModRowViewModel : ObservableObject
{
    readonly MyModsViewModel _owner;

    public string Key { get; init; } = "";
    public string[] Names { get; init; } = [];
    public string Title { get; init; } = "";
    /// <summary>What kind of mod it is (Fighter, Skins, Stage, Interface...) and its icon.</summary>
    public string Kind { get; init; } = "";
    public Geometry KindIcon { get; init; } = Icons.Puzzle;
    public string Meta { get; init; } = "";
    public string About { get; init; } = "";
    public string Folder { get; init; } = "";
    public string Gamebanana { get; init; } = "";
    public bool HasGamebanana => Gamebanana.Length > 0;
    public bool IsGroup { get; init; }
    public bool IsChild { get; init; }
    public bool IsPick { get; init; }
    public bool CanRemove { get; init; } = true;
    /// <summary>Its warnings (online, plugin, files not loaded), worst first; the Warnings filter keeps these rows.</summary>
    public IReadOnlyList<(string Text, string Tip)> Warnings { get; init; } = [];
    public bool HasWarning => Warnings.Count > 0;
    /// <summary>A warning that matters now: the mod (or part of the group) is on. An off mod's warning is told, not marked.</summary>
    public bool ShowsWarning => HasWarning && IsOn != false;
    public string WarningTip => string.Join("\n\n", Warnings.Select(w => w.Text + ": " + w.Tip));
    /// <summary>Its picture: a preview in its folder (status "thumb"), or its GameBanana picture (ModArt) once it is here.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasThumb))] private Bitmap? _thumb;
    public bool HasThumb => Thumb != null;
    /// <summary>Its GameBanana picture's address (mods.json "image"), "" when none.</summary>
    public string ImageUrl { get; init; } = "";
    /// <summary>The list has a picture column (some mod in it has a picture): this row keeps its place, with its picture,
    /// the kind's icon when it has none, or a part's line to its group.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsPicture), nameof(ShowsBranch), nameof(IndentsTitle))] private bool _hasPictureColumn;
    /// <summary>A part's name is set in from its group's when there is no picture column to show its line.</summary>
    public bool IndentsTitle => IsChild && !HasPictureColumn;
    /// <summary>The name's tooltip: the whole name (a long one is cut at two lines), and what it changes.</summary>
    public string TitleTip => About.Length > 0 ? Title + "\n\n" + About : Title;
    public bool ShowsPicture => HasPictureColumn && !IsChild;
    public bool ShowsBranch => HasPictureColumn && IsChild;
    /// <summary>The last part of an open group (its line to the group ends there).</summary>
    public bool IsLastChild { get; init; }
    /// <summary>A group's "2 parts", on its button that shows and hides them.</summary>
    public string PartsText { get; init; } = "";
    public IReadOnlyList<string> Variants { get; init; } = [];
    public string OpenText => UiText.T(IsOpen ? "Hide its parts" : "Show its parts");

    /// <summary>On (true), off (false), or a group with some parts on (null).</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsDim))] private bool? _isOn;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(OpenText))] private bool _isOpen;
    [ObservableProperty] private string? _variant;
    /// <summary>What the row is now: "Enabled · Ready to use", "Offline / friends only".</summary>
    [ObservableProperty] private string _state = "";
    [ObservableProperty] private bool _stateIsWarning;
    /// <summary>A change of this row runs.</summary>
    [ObservableProperty] private bool _isWorking;

    public bool IsDim => IsOn == false;

    bool _ready;

    public ModRowViewModel(MyModsViewModel owner, bool? on, string? variant, bool open)
    {
        _owner = owner;
        _isOn = on;
        _variant = variant;
        _isOpen = open;
    }

    /// <summary>(once its properties are set: a change of Variant from now on is the player's)</summary>
    public ModRowViewModel Ready() { _ready = true; return this; }

    partial void OnVariantChanged(string? value)
    {
        if (_ready && value != null) _ = _owner.PickAsync(this, value);
    }

    [RelayCommand] Task Toggle() => _owner.ToggleAsync(this);
    [RelayCommand] Task Remove() => _owner.RemoveAsync(this);
    [RelayCommand] void Open() => _owner.OpenGroup(this);
    [RelayCommand] Task Details() => _owner.DetailsAsync(this);

    [RelayCommand]
    void OpenFolder()
    {
        if (Folder.Length > 0 && Directory.Exists(Folder)) Tools.Open(Folder);
    }

    [RelayCommand]
    void OpenGamebanana()
    {
        if (HasGamebanana) Tools.Open("https://gamebanana.com/mods/" + Gamebanana);
    }
}

internal sealed partial class MyModsViewModel : PanelViewModel
{
    readonly ModsViewModel _page;
    public override string Title => UiText.T("Installed");
    public ModsViewModel Page => _page;

    public RowList<ModRowViewModel> Rows { get; } = new();
    public ObservableCollection<ModFilterViewModel> Filters { get; } = new();

    /// <summary>The Preset list: All my mods (the switches turn mods on and off), or a launch preset (the switches choose
    /// what it plays, saved in config\launch_presets.json; nothing else changes until the Play page plays it).</summary>
    public ObservableCollection<PresetChoice> Presets { get; } = new();
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(EditsPreset))] private PresetChoice? _selectedPreset;
    public bool EditsPreset => SelectedPreset is { } p && p.Id != LaunchPresets.AllId;

    [ObservableProperty] private string _search = "";
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private string _emptyText = "";
    [ObservableProperty] private string _presetNote = "";
    [ObservableProperty] private string _hdrNote = "";
    [ObservableProperty] private string _pluginNote = "";
    [ObservableProperty] private bool _pluginNoteIsBuild;

    // (Check mods: what it found, until closed)
    [ObservableProperty] private bool _hasCheck;
    [ObservableProperty] private string _checkText = "";
    [ObservableProperty] private bool _hasUpdates;
    [ObservableProperty] private string _updatesText = "";
    /// <summary>Check mods' updates: one for each GameBanana file installed (a mod of several parts is one), with the
    /// file it replaces (its folders make way for the new version: os_mods.py install … --replace).</summary>
    List<(string Gamebanana, string File, string Title, string Replaces)> _updates = new();

    // (mods copied into mods\ by hand)
    [ObservableProperty] private bool _hasNewMods;
    [ObservableProperty] private string _newModsText = "";

    public bool IsLoading => _page.IsLoading;
    public bool IsBusy => _page.IsBusy;
    public string StatusError => _page.StatusError;
    public bool HasStatusError => StatusError.Length > 0 && _page.Status is not { Full: true };

    public string SearchHint => UiText.T("Search installed mods");
    public string PresetLabel => UiText.T("Preset");
    public string LoadingText => UiText.T("Reading the mods…");

    string _filter = "all";
    readonly HashSet<string> _openGroups = new(StringComparer.Ordinal);
    readonly HashSet<string> _knownGroups = new(StringComparer.Ordinal);
    // (read by ReadPicturesAsync away from the window's thread, and by the rows on it)
    readonly ConcurrentDictionary<string, Bitmap?> _thumbs = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Each group's part rows, made with the list: showing or hiding them puts them in or takes them out of Rows,
    /// without making the list again.</summary>
    readonly Dictionary<string, ModRowViewModel[]> _partsOf = new(StringComparer.Ordinal);
    LaunchPresets _presets = new();

    public MyModsViewModel(ModsViewModel page)
    {
        _page = page;
        foreach (var (key, name) in new[] { ("all", "All"), ("on", "On"), ("off", "Off"), ("warn", "Warnings") })
            Filters.Add(new ModFilterViewModel(key, name, ChooseFilter));
        page.StatusChanged += Rebuild;
        page.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ModsViewModel.IsLoading)) { OnPropertyChanged(nameof(IsLoading)); OnPropertyChanged(nameof(ShowsRefreshing)); }
            if (e.PropertyName == nameof(ModsViewModel.HasRead)) { OnPropertyChanged(nameof(ShowsSpinner)); OnPropertyChanged(nameof(ShowsRefreshing)); }
            if (e.PropertyName == nameof(ModsViewModel.IsBusy)) OnPropertyChanged(nameof(IsBusy));
        };
        LoadPresets();
    }

    /// <summary>The first read of the mods since the launcher started is not done: a spinner, not the list.</summary>
    public bool ShowsSpinner => !_page.HasRead;
    /// <summary>A later read (the window came back, a change was made): the list stays, with a note.</summary>
    public bool ShowsRefreshing => _page.IsLoading && _page.HasRead;

    public override void OnShown()
    {
        bool presetsChanged = LoadPresets();
        // (before the first read, the read makes the list when it is done; after it, only a change makes it again: a
        // long list takes a moment)
        if (_page.HasRead && (presetsChanged || !ReferenceEquals(_page.Status, _builtFrom))) Rebuild();
    }

    /// <summary>The pictures of these mods read (decoded) on another thread, so that making the rows does not wait on them.</summary>
    public Task ReadPicturesAsync(ModStatus status)
    {
        if (_page.Service is not { } service) return Task.CompletedTask;
        var paths = status.Mods.SelectMany(m => new[] { m.Thumb, m.GroupThumb, ModArt.CachePath(service.Root, m.Image) })
            .Where(p => p.Length > 0 && !_thumbs.ContainsKey(p) && File.Exists(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return paths.Count == 0 ? Task.CompletedTask : Task.Run(() => { foreach (string p in paths) Picture(p); });
    }

    partial void OnSearchChanged(string value) => Rebuild();
    partial void OnSelectedPresetChanged(PresetChoice? value) => Rebuild();

    void ChooseFilter(string key)
    {
        _filter = key;
        Rebuild();
    }

    /// <summary>The presets again (config\launch_presets.json), keeping the one chosen. True when they changed.</summary>
    public bool LoadPresets()
    {
        if (_page.Service == null) return false;
        _presets = LaunchPresets.Load(_page.Service.Root);
        string sign = string.Join("\n", _presets.Presets.Select(p => p.Id + "\t" + p.Name + "\t" + string.Join("\t", p.Mods)))
            + "\n" + _presets.Default + "\n" + _presets.Applied + "\n" + (_presets.Base == null ? "" : string.Join("\t", _presets.Base.Mods));
        string keep = SelectedPreset?.Id ?? LaunchPresets.AllId;
        var choices = new List<PresetChoice> { new(LaunchPresets.AllId, UiText.T("All my mods"), 0) };
        foreach (var p in _presets.Presets) choices.Add(new PresetChoice(p.Id, p.Name + (_presets.Default == p.Id ? "  ★" : ""), p.Mods.Count));
        // (the same presets as shown: the list is left alone, so showing the page makes no rows again)
        bool changed = sign != _presetsSign;
        _presetsSign = sign;
        if (choices.Select(c => (c.Id, c.Name, c.Count)).SequenceEqual(Presets.Select(c => (c.Id, c.Name, c.Count)))) return changed;
        Presets.Clear();
        foreach (var choice in choices) Presets.Add(choice);
        SelectedPreset = Presets.FirstOrDefault(p => p.Id == keep) ?? Presets[0];
        return true;
    }

    /// <summary>Installed with a preset chosen (Presets' "Choose its mods").</summary>
    public void EditPreset(string id)
    {
        LoadPresets();
        SelectedPreset = Presets.FirstOrDefault(p => p.Id == id) ?? SelectedPreset;
    }

    LaunchPreset? Editing => EditsPreset ? _presets.Find(SelectedPreset!.Id) : null;
    // (what the list was made from: showing the page again makes it again only when they changed)
    ModStatus? _builtFrom;
    string? _presetsSign;

    // ---------------------------------------------------------------- the list

    /// <summary>The rows again, from the page's status, with the search text, the filter and the preset.</summary>
    public void Rebuild()
    {
        var status = _page.Status;
        _builtFrom = status;
        var editing = Editing;
        var mods = status?.Mods.Where(m => !status.HdrFolders.Contains(m.Name) && (editing == null || m.Name != ModsService.CodePatches)).ToList() ?? [];
        // (with a preset chosen, "on" is "in the preset")
        bool On(ModEntry m) => editing == null ? m.Enabled : editing.Mods.Contains(m.Name);
        var all = new List<(ModRowViewModel Row, string Find, ModRowViewModel[] Parts)>();
        _partsOf.Clear();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in mods)
        {
            if (m.Group.Length == 0)
            {
                all.Add((ModRow(m, m.Shown, false, On(m)), Find(m.Shown, m), []));
                continue;
            }
            if (!seen.Add(m.Group)) continue;
            var parts = mods.Where(x => x.Group == m.Group).ToArray();
            string title = parts[0].GroupTitle.Length > 0 ? parts[0].GroupTitle : m.Group;
            string find = string.Join("\n", parts.Select(p => Find(p.Part, p)).Prepend(title));
            int on = parts.Count(On);
            var (kind, icon) = KindOf(parts.FirstOrDefault(p => p.Code.Length > 0) ?? parts[0]);
            if (parts.Any(p => p.Pick))
            {
                // a costume pack's colors: one row, the color chosen in a list, one of them on at a time
                int active = Math.Max(0, Array.FindIndex(parts, On));
                var variants = parts.Select(p => p.Variant.Length > 0 ? p.Variant : p.Part.Length > 0 ? p.Part : p.Name).ToArray();
                all.Add((Fill(new ModRowViewModel(this, on > 0, variants[active], false)
                {
                    Key = "g:" + m.Group, Names = parts.Select(p => p.Name).ToArray(), Title = title, IsPick = true,
                    Kind = UiText.T("Skins"), KindIcon = Icons.Palette, Variants = variants,
                    Meta = Join(string.Format(UiText.T("{0} colors"), parts.Length), Meta(parts[active])),
                    About = parts[active].About, Warnings = Warnings(parts), Gamebanana = parts[0].Gamebanana,
                    Folder = Path.Combine(_page.Service!.ModsFolder, parts[active].Name),
                    Thumb = Art(parts[0].GroupThumb.Length > 0 ? parts[0].GroupThumb : parts[active].Thumb, parts[active].Image),
                    ImageUrl = parts[active].Image,
                }, on > 0, "").Ready(), find, []));
                continue;
            }
            // the parts of one download: a row for them all (open the first time it is seen), each part under it
            if (_knownGroups.Add(m.Group)) _openGroups.Add(m.Group);
            bool open = _openGroups.Contains(m.Group);
            bool? groupOn = on == parts.Length ? true : on == 0 ? false : null;
            var group = Fill(new ModRowViewModel(this, groupOn, null, open)
            {
                Key = "g:" + m.Group, Names = parts.Select(p => p.Name).ToArray(), Title = title, IsGroup = true,
                Kind = kind, KindIcon = icon, Meta = Meta(parts[0]), PartsText = string.Format(UiText.T("{0} parts"), parts.Length),
                Warnings = Warnings(parts), Gamebanana = parts[0].Gamebanana,
                Folder = _page.Service!.ModsFolder,
                Thumb = Art(parts[0].GroupThumb.Length > 0 ? parts[0].GroupThumb : parts[0].Thumb, parts[0].Image),
                ImageUrl = parts[0].Image,
            }, groupOn, groupOn == null ? string.Format(UiText.T("{0} of {1} parts on"), on, parts.Length) : "").Ready();
            var partRows = parts.Select((p, i) => ModRow(p, p.Part.Length > 0 ? p.Part : p.Name, true, On(p), i == parts.Length - 1)).ToArray();
            _partsOf[group.Key] = partRows;
            all.Add((group, find, open ? partRows : []));
        }

        // the search text, then All / On / Off / Warnings: a group stays with its parts; the counts are of what the text finds
        string text = Search.Trim();
        var counts = new int[4];
        var shown = new List<ModRowViewModel>(all.Count);
        foreach (var (row, find, parts) in all)
        {
            if (text.Length > 0 && !find.Contains(text, StringComparison.OrdinalIgnoreCase)) continue;
            bool on = row.IsOn != false, off = row.IsOn != true;
            counts[0]++;
            if (on) counts[1]++;
            if (off) counts[2]++;
            if (row.ShowsWarning) counts[3]++;
            if (_filter == "on" && !on || _filter == "off" && !off || _filter == "warn" && !row.ShowsWarning) continue;
            shown.Add(row);
            shown.AddRange(parts);
        }
        // (one change for the list, not one a row: a long list is made again at once)
        Rows.ReplaceAll(shown);
        if (_filter == "warn" && counts[3] == 0) { _filter = "all"; Rebuild(); return; }
        // (a picture column only when some mod has a picture, or one is on its way from GameBanana)
        bool pictures = all.Any(x => x.Row.Thumb != null || ModArt.CachePath(_page.Service!.Root, x.Row.ImageUrl).Length > 0);
        foreach (var row in all.SelectMany(x => x.Parts.Prepend(x.Row))) row.HasPictureColumn = pictures;
        foreach (var parts in _partsOf.Values) foreach (var part in parts) part.HasPictureColumn = pictures;
        FetchArt();
        for (int i = 0; i < Filters.Count; i++)
        {
            Filters[i].IsOn = Filters[i].Key == _filter;
            Filters[i].Text = UiText.T(Filters[i].English) + "  " + counts[i];
        }

        int installed = all.Count(x => x.Row.Names.All(n => n != ModsService.CodePatches));
        IsEmpty = Rows.Count == 0;
        EmptyText = installed == 0
            ? UiText.T("No mods yet. Browse mods finds them on GameBanana; the … menu adds a mod's folder.")
            : UiText.T("No mod fits the search.");

        HdrNote = status != null && status.HdrFolders.Any(h => Directory.Exists(Path.Combine(_page.Service!.ModsFolder, h)))
            ? UiText.T("HDR is played from the Play page, as a mode of its own, so it is not in this list.") : "";
        PluginNote = status switch
        {
            { NeedsBuild.Length: > 0 } s => UiText.T("Plugins need building before mods run:") + " " + s.NeedsBuild,
            { NeedsRefresh.Length: > 0 } s => UiText.T("Mods have new plugin files:") + " " + s.NeedsRefresh,
            _ => "",
        };
        PluginNoteIsBuild = status?.NeedsBuild.Length > 0;
        PresetNote = editing != null
            ? string.Format(UiText.T("The switches choose the mods of the preset \"{0}\". Nothing else changes until the Play page plays it (Modded)."), editing.Name)
            : PresetOn();
        OnPropertyChanged(nameof(StatusError));
        OnPropertyChanged(nameof(HasStatusError));
    }

    ModRowViewModel ModRow(ModEntry m, string title, bool child, bool on, bool last = false)
    {
        var (kind, icon) = KindOf(m);
        return Fill(new ModRowViewModel(this, on, null, false)
        {
            Key = m.Name, Names = [m.Name], Title = title, IsChild = child, Kind = kind, KindIcon = icon,
            Meta = child ? Files(m) : Meta(m), About = m.About, Warnings = Warnings([m]), Gamebanana = m.Gamebanana,
            CanRemove = m.Name != ModsService.CodePatches, Thumb = child ? null : Art(m.Thumb, m.Image), ImageUrl = child ? "" : m.Image,
            IsLastChild = last,
            Folder = m.Name == ModsService.CodePatches ? "" : Path.Combine(_page.Service!.ModsFolder, m.Name),
        }, on, "").Ready();
    }

    /// <summary>The row's state line: its worst warning, else on or off ("in the preset" while one is chosen).</summary>
    ModRowViewModel Fill(ModRowViewModel row, bool? on, string mixed)
    {
        bool editing = EditsPreset;
        string onText = editing ? UiText.T("In this preset") : UiText.T("Enabled");
        string offText = editing ? UiText.T("Not in this preset") : UiText.T("Disabled");
        if (row.HasWarning)
        {
            row.State = (on == true ? onText : on == false ? offText : mixed) + "  ·  " + row.Warnings[0].Text;
            row.StateIsWarning = on != false;
        }
        else row.State = mixed.Length > 0 ? mixed : on == true ? onText + (editing ? "" : "  ·  " + UiText.T("Ready to use")) : offText;
        return row;
    }

    static string Find(string title, ModEntry m) => string.Join("\n", title, m.Name, m.Title, m.Category, m.Author, m.Variant);

    static string Join(params string[] parts) => string.Join("  ·  ", parts.Where(p => p.Length > 0));

    static string Meta(ModEntry m) => Join(m.Author.Length > 0 ? string.Format(UiText.T("by {0}"), m.Author) : "", Files(m));

    static string Files(ModEntry m) => m.Files <= 0 ? "" : string.Format(UiText.T(m.Files == 1 ? "{0} file" : "{0} files"), m.Files);


    /// <summary>What kind of mod it is, from what os_mods.py's scan says it changes (status "about") and its GameBanana
    /// category: the word and the icon of its row.</summary>
    public static (string Kind, Geometry Icon) KindOf(ModEntry m)
    {
        if (m.Name == ModsService.CodePatches) return (UiText.T("Code patches"), Icons.Wrench);
        string about = m.About.ToLowerInvariant(), category = m.Category.ToLowerInvariant();
        bool Has(params string[] words) => words.Any(w => about.Contains(w) || category.Contains(w));
        if (about.StartsWith("code only") || about.Contains("changes how the game plays")) return (UiText.T("Gameplay"), Icons.Gamepad);
        if (about.Contains("new character") || Has("moveset")) return (UiText.T("Fighter"), Icons.User);
        if (about.Contains("assist trophy")) return (UiText.T("Assist Trophy"), Icons.User);
        if (about.StartsWith("a skin") || Has("skin", "costume", "recolor")) return (UiText.T("Skins"), Icons.Palette);
        if (about.Contains("stage") || Has("stage")) return (UiText.T("Stage"), Icons.Layers);
        if (Has("layout", "menu", "css", "hud", "ui", "interface", "title screen")) return (UiText.T("Interface"), Icons.Monitor);
        if (Has("effect")) return (UiText.T("Effects"), Icons.Sparkle);
        if (Has("sound", "music", "voice", "audio")) return (UiText.T("Sounds"), Icons.Music);
        if (category == "full") return (UiText.T("Fighter"), Icons.User);
        return (m.Category.Length > 0 && m.Category.Length <= 18 ? m.Category : UiText.T("Mod"), Icons.Puzzle);
    }

    /// <summary>The warnings of a mod or of a group's parts, worst first: online, its plugin, files not loaded.</summary>
    static IReadOnlyList<(string, string)> Warnings(IReadOnlyList<ModEntry> parts)
    {
        var list = new List<(string, string)>();
        string online = new[] { "unsafe", "caution", "same" }.FirstOrDefault(o => parts.Any(p => p.Online == o)) ?? "";
        if (parts.Any(p => p.Code == "waiting"))
            list.Add((UiText.T("Plugin not built"), UiText.T("Its plugin is built at the next start with mods, or on the Plugins tab.")));
        int skipped = parts.Sum(p => p.Skipped);
        if (skipped > 0)
            list.Add((string.Format(UiText.T("{0} files not loaded"), skipped), UiText.T("Files of it the game cannot load (another mod has them, or they do not fit).")));
        if (online == "unsafe")
            list.Add((UiText.T("Offline / friends only"), UiText.T("It changes how the game plays, so it is not for public matchmaking: players without it would see something else. Play it offline, or in a private room with friends who have it.")));
        else if (online == "same")
            list.Add((UiText.T("Everyone online needs it"), UiText.T("Online, the other players need the same mod.")));
        else if (online == "caution")
            list.Add((UiText.T("Check before online"), UiText.T("It may change something the other players see differently.")));
        return list;
    }

    /// <summary>A mod's picture: its preview (status "thumb"), else its GameBanana picture when it is kept already.</summary>
    Bitmap? Art(string thumb, string image)
    {
        if (Picture(thumb) is { } picture) return picture;
        string kept = ModArt.CachePath(_page.Service!.Root, image);
        return kept.Length > 0 && File.Exists(kept) ? Picture(kept) : null;
    }

    readonly HashSet<string> _artAsked = new(StringComparer.Ordinal);

    /// <summary>The GameBanana pictures the rows shown want and that are not here: each downloaded once (ModArt), then
    /// put on the rows that show it.</summary>
    void FetchArt()
    {
        if (_page.Service is not { } service) return;
        foreach (string url in Rows.Where(r => r.Thumb == null && !r.IsChild && r.ImageUrl.Length > 0).Select(r => r.ImageUrl).Distinct().ToList())
            if (_artAsked.Add(url)) _ = ArtAsync(service.Root, url);
    }

    async Task ArtAsync(string root, string url)
    {
        string? path = await ModArt.GetAsync(root, url);
        if (path == null) return;
        Dispatcher.UIThread.Post(() =>
        {
            _thumbs.TryRemove(path, out _);
            if (Picture(path) is not { } picture) return;
            foreach (var row in Rows.Where(r => r.ImageUrl == url && r.Thumb == null)) row.Thumb = picture;
        });
    }

    /// <summary>A mod's picture (os_mods.py status's thumb: a small image under build\work\modthumbs), read once.</summary>
    Bitmap? Picture(string path)
    {
        if (path.Length == 0) return null;
        if (_thumbs.TryGetValue(path, out var known)) return known;
        Bitmap? picture = null;
        try
        {
            if (File.Exists(path))
            {
                using var file = File.OpenRead(path);
                picture = Bitmap.DecodeToHeight(file, 144);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException) { }
        _thumbs[path] = picture;
        return picture;
    }

    /// <summary>"The preset "Tourney" is on…": the mods on now are a launch preset's (the Play page played it).</summary>
    string PresetOn()
    {
        if (_presets.Base == null || _presets.Find(_presets.Applied) is not { } applied) return "";
        var installed = _page.Installed();
        var want = new HashSet<string>(applied.Mods.Where(installed.ContainsKey), StringComparer.Ordinal);
        if (!want.SetEquals(installed.Where(kv => kv.Value).Select(kv => kv.Key))) return "";
        return string.Format(UiText.T("The preset \"{0}\" is on. Playing \"All my mods\" on the Play page brings your own set back."), applied.Name);
    }

    public void OpenGroup(ModRowViewModel row)
    {
        string key = row.Key.StartsWith("g:") ? row.Key[2..] : row.Key;
        bool open = !_openGroups.Remove(key);
        if (open) _openGroups.Add(key);
        int at = Rows.IndexOf(row);
        if (at < 0 || !_partsOf.TryGetValue(row.Key, out var parts)) { Rebuild(); return; }
        // (only its parts go in or out: the other rows stay as they are)
        row.IsOpen = open;
        if (open)
            for (int i = 0; i < parts.Length; i++)
            {
                if (Rows.Contains(parts[i])) continue;
                Rows.Insert(at + 1 + i, parts[i]);
            }
        else
            foreach (var part in parts) Rows.Remove(part);
    }

    public async Task DetailsAsync(ModRowViewModel row)
    {
        var lines = new List<string>();
        if (row.About.Length > 0) lines.Add(row.About);
        if (row.Meta.Length > 0) lines.Add(row.Meta);
        foreach (var (text, tip) in row.Warnings) lines.Add(text + ": " + tip);
        if (row.Folder.Length > 0 && !row.IsGroup) lines.Add(row.Folder);
        await Dialogs.Instance.TellAsync(row.Title, string.Join("\n\n", lines));
    }

    // ---------------------------------------------------------------- changes

    /// <summary>The switch of a row: a mod or a group on or off (a group with some parts on: all on); a pick: off, or its
    /// chosen color on. With a preset chosen: in that preset or not.</summary>
    public async Task ToggleAsync(ModRowViewModel row)
    {
        bool turnOn = row.IsOn != true;
        int chosen = Math.Max(0, row.Variants.ToList().IndexOf(row.Variant ?? ""));
        string[] names = row.IsPick && turnOn ? [row.Names[chosen]] : row.Names;
        if (Editing is { } preset)
        {
            foreach (string n in row.Names) preset.Mods.Remove(n);
            if (turnOn) preset.Mods.AddRange(names);
            SavePresets();
            Rebuild();
            return;
        }
        await SwitchAsync(row, turnOn, names, UiText.T(turnOn ? "Turning on {0}" : "Turning off {0}"));
    }

    /// <summary>Another color of a pick chosen: that one on (the others off: os_mods.py does it).</summary>
    public async Task PickAsync(ModRowViewModel row, string variant)
    {
        int i = row.Variants.ToList().IndexOf(variant);
        if (i < 0) return;
        if (Editing is { } preset)
        {
            if (row.IsOn != true) return;
            foreach (string n in row.Names) preset.Mods.Remove(n);
            preset.Mods.Add(row.Names[i]);
            SavePresets();
            Rebuild();
            return;
        }
        if (row.IsOn == true && _page.Status?.Mods.FirstOrDefault(m => m.Name == row.Names[i])?.Enabled == true) return;
        await SwitchAsync(row, true, [row.Names[i]], UiText.T("Switching the color of {0}"));
    }

    void SavePresets()
    {
        if (_page.Service == null) return;
        if (!_presets.Save(_page.Service.Root) && _presets.Foreign)
            _ = Dialogs.Instance.TellAsync("Presets", UiText.T("config\\launch_presets.json is not one this launcher reads: presets cannot be saved."));
        _page.Service.Play?.ModsChanged();
    }

    async Task SwitchAsync(ModRowViewModel row, bool on, string[] names, string title)
    {
        row.IsWorking = true;
        row.State = UiText.T(on ? "Turning on…" : "Turning off…");
        var result = await _page.ChangeAsync(string.Format(title, row.Title), [on ? "enable" : "disable", .. names]);
        row.IsWorking = false;
        // (the switch shows what is so: the list as it was when the change did not run, or as it is now, until status answers)
        if (result != null && _page.Status is { } status)
            foreach (var m in status.Mods.Where(m => row.Names.Contains(m.Name)))
                m.Enabled = row.IsPick ? on && names.Contains(m.Name) : on;
        Rebuild();
    }

    /// <summary>The row's mod (a group or a pick: all its parts) deleted from mods\, after asking.</summary>
    public async Task RemoveAsync(ModRowViewModel row)
    {
        if (!row.CanRemove) return;
        string what = row.IsGroup ? string.Format(UiText.T("\"{0}\" and its {1} parts"), row.Title, row.Names.Length)
            : row.IsPick ? string.Format(UiText.T("\"{0}\" and its {1} colors"), row.Title, row.Names.Length)
            : "\"" + row.Title + "\"";
        if (!await Dialogs.Instance.ConfirmAsync("Delete the mod?",
                string.Format(UiText.T("Delete {0}? Its folder is removed from mods\\."), what), "Delete", danger: true)) return;
        row.IsWorking = true;
        row.State = UiText.T("Deleting…");
        var result = await _page.ChangeAsync(string.Format(UiText.T("Deleting {0}"), row.Title), ["remove", .. row.Names]);
        row.IsWorking = false;
        if (result != null && _page.Status is { } status)
        {
            status.Mods.RemoveAll(m => row.Names.Contains(m.Name));
            _page.SetStatus(status);
        }
        else Rebuild();
    }

    /// <summary>A mod's folder (picked) copied into mods\, or linked there, then turned on (its plugin built).</summary>
    [RelayCommand]
    async Task Add()
    {
        if (_page.Service is not { } service) return;
        if (service.WhyNot() is { Length: > 0 } why) { await Dialogs.Instance.TellAsync("Not now", UiText.T(why)); return; }
        string? source = await Pickers.FolderAsync("Add a mod: its folder");
        if (string.IsNullOrEmpty(source)) return;
        source = source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string name = Path.GetFileName(source);
        string target = Path.Combine(service.ModsFolder, name);
        if (Directory.Exists(target) || File.Exists(target))
        {
            await Dialogs.Instance.TellAsync("Add a mod", string.Format(UiText.T("A mod called \"{0}\" is already installed."), name));
            return;
        }
        int how = await Dialogs.Instance.ChooseAsync("Add a mod",
            string.Format(UiText.T("Add \"{0}\"?\n\nCopy puts a copy in OpenSmash's mods folder. Link leaves it where it is (changes to it show in the game), and needs Windows' developer mode or an administrator."), name),
            "Copy it", "Link to it");
        if (how == 0) return;
        var job = Jobs.Instance.Start(string.Format(UiText.T("Adding {0}"), name));
        try
        {
            Directory.CreateDirectory(service.ModsFolder);
            if (how == 2) Directory.CreateSymbolicLink(target, source);
            else await Task.Run(() => CopyFolder(source, target));
            job.Finish(UiText.T("Copied"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            job.Fail(e.Message);
            await Dialogs.Instance.TellAsync("Add a mod", string.Format(UiText.T(how == 2 ? "Could not add the link: {0}" : "Could not copy: {0}"), e.Message));
            return;
        }
        _page.Remember([name]);
        await _page.ChangeAsync(string.Format(UiText.T("Turning on {0}"), name), ["enable", name]);
    }

    static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)), true);
        foreach (string dir in Directory.GetDirectories(from)) CopyFolder(dir, Path.Combine(to, Path.GetFileName(dir)));
    }

    [RelayCommand]
    void OpenFolder()
    {
        if (_page.Service is not { } service) return;
        try
        {
            Directory.CreateDirectory(service.ModsFolder);
            Tools.Open(service.ModsFolder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { AppLog.Write("mods: open: " + e.Message); }
    }

    [RelayCommand] Task Refresh() => _page.RefreshAsync();

    /// <summary>Files more than one mod on changes (the game reads the last one's), and GameBanana mods with a newer file.</summary>
    [RelayCommand]
    async Task CheckMods()
    {
        var conflicts = await _page.ChangeAsync("Checking for conflicts", ["conflicts"], refresh: false);
        if (conflicts == null) return;
        var text = new System.Text.StringBuilder();
        if (conflicts is { } c && c.TryGetProperty("conflicts", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            int n = list.GetArrayLength();
            text.AppendLine(n == 0 ? UiText.T("No file is changed by two mods that are on.")
                : string.Format(UiText.T(n == 1 ? "{0} file is changed by more than one mod that is on (the game reads the last one's):"
                                                : "{0} files are changed by more than one mod that is on (the game reads the last one's):"), n));
            foreach (var x in list.EnumerateArray().Take(12))
            {
                string mods = x.TryGetProperty("mods", out var ms) && ms.ValueKind == JsonValueKind.Array
                    ? string.Join(", ", ms.EnumerateArray().Select(m => m.GetString())) : "";
                text.AppendLine("  " + ModsService.Text(x, "path") + ":  " + mods + "  →  " + ModsService.Text(x, "wins"));
            }
            if (n > 12) text.AppendLine("  " + string.Format(UiText.T("… and {0} more"), n - 12));
        }
        _updates = new();
        string updates;
        var job = Jobs.Instance.Start(UiText.T("Checking GameBanana for updates"));
        try
        {
            var found = await _page.Service!.RunAsync(["updates"], line => job.Report(line));
            if (found.TryGetProperty("updates", out var ul) && ul.ValueKind == JsonValueKind.Array)
                foreach (var x in ul.EnumerateArray())
                    _updates.Add((ModsService.Text(x, "gamebanana"), ModsService.Text(x, "file_id"), ModsService.Text(x, "title"), ModsService.Text(x, "replaces")));
            updates = _updates.Count == 0 ? UiText.T("Every GameBanana mod is up to date.")
                : string.Format(UiText.T(_updates.Count == 1 ? "{0} mod has a newer file on GameBanana:" : "{0} mods have a newer file on GameBanana:"), _updates.Count)
                  + "\n" + string.Join("\n", _updates.Select(u => "  " + u.Title));
            job.Finish();
        }
        catch (InvalidOperationException e)
        {
            job.Fail(e.Message);
            updates = UiText.T("Updates: GameBanana could not be reached.") + " " + e.Message.Split('\n')[0];
        }
        CheckText = text.ToString().TrimEnd();
        UpdatesText = updates;
        HasUpdates = _updates.Count > 0;
        HasCheck = true;
    }

    [RelayCommand] void CloseCheck() => HasCheck = false;

    /// <summary>The mods Check mods found newer files of, downloaded again from GameBanana.</summary>
    [RelayCommand]
    async Task InstallUpdates()
    {
        var updates = _updates.ToList();
        var failed = new List<string>();
        foreach (var (gb, file, title, replaces) in updates)
        {
            // (the old version's folders make way: not a second copy of the mod beside it, both on)
            var args = new List<string> { "install", gb };
            if (file.Length > 0) args.Add(file);
            if (replaces.Length > 0) args.AddRange(["--replace", replaces]);
            if (await _page.ChangeAsync(string.Format(UiText.T("Updating {0}"), title), [.. args], refresh: false, installs: true) == null) failed.Add(title);
        }
        _updates = new();
        HasUpdates = false;
        HasCheck = false;
        await _page.RefreshAsync();
        if (failed.Count > 0) await Dialogs.Instance.TellAsync("Some mods were not updated", string.Join("\n", failed));
    }

    /// <summary>The plugins the mods need, built now (offered here when status says so; also on the Plugins tab).</summary>
    [RelayCommand]
    Task BuildPlugins() => _page.ChangeAsync(PluginNoteIsBuild ? "Building the plugins" : "Refreshing the plugins",
        [PluginNoteIsBuild ? "build" : "refresh"]);

    // ---------------------------------------------------------------- mods copied in by hand

    public void NewModsFound()
    {
        var names = _page.NewMods;
        HasNewMods = names.Count > 0;
        NewModsText = names.Count == 0 ? "" : string.Format(UiText.T(names.Count == 1
            ? "A new mod is in the mods folder: {0}. Turn it on? Its plugin, if it has one, is built."
            : "{1} new mods are in the mods folder: {0}. Turn them on? Their plugins, if they have any, are built."),
            names.Count > 3 ? string.Format(UiText.T("{0} and {1} more"), string.Join(", ", names.Take(3)), names.Count - 3) : string.Join(", ", names),
            names.Count);
    }

    [RelayCommand]
    async Task TurnOnNewMods()
    {
        var names = _page.NewMods.ToArray();
        if (names.Length == 0) return;
        if (await _page.ChangeAsync(UiText.T(names.Length == 1 ? "Turning on the new mod" : "Turning on the new mods"), ["enable", .. names]) == null) return;
        _page.Remember(names);
        _page.NewModsHandled();
    }

    [RelayCommand]
    void LeaveNewMods()
    {
        _page.Remember(_page.NewMods);
        _page.NewModsHandled();
    }
}

/// <summary>An ObservableCollection that can be filled again in one change (a Reset) rather than one a row.</summary>
internal sealed class RowList<T> : ObservableCollection<T>
{
    public void ReplaceAll(IEnumerable<T> items)
    {
        Items.Clear();
        foreach (var item in items) Items.Add(item);
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
    }
}
