using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSmash.Core;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>One of the two big folders: where it is, and how much room its drive has left.</summary>
internal sealed class StorageFolderViewModel(string name, string what, string path, bool moved, string free)
{
    public string Name { get; } = name;
    public string What { get; } = what;
    public string Path { get; } = path;
    public string Moved { get; } = moved ? UiText.T("Moved here: a link is left in the OpenSmash folder.") : "";
    public bool IsMoved { get; } = moved;
    public string Free { get; } = free;
}

/// <summary>
/// Settings > Manage install > Storage (the Windows launcher's Storage tab): where the game's files (dump) and the compiled
/// game (build) are, a move of both to another drive (tools\data_location.py --move, which leaves a link in their place
/// and puts back what it moved when it stops), and Save disk space (config\save_disk.txt, OpenSmash.Core DiskSpace: the
/// next build keeps no second copy of the game's files).
/// </summary>
internal sealed partial class StorageViewModel(string root) : PanelViewModel
{
    public override string Title => UiText.T("Storage");
    public string IntroText => UiText.T("The game's files (dump) and the compiled game (build) take tens of GB. They can live on another drive: the move leaves a link in their place, so everything finds them where they were.");
    public string OpenText => UiText.T("Open");
    public string MoveText => UiText.T("Move to another drive…");
    public string SaveDiskLabel => UiText.T("Save disk space");
    public string SaveDiskHelp => UiText.T("About 14 GB less. Don't move your game files after this. Applies at the next build.");
    public bool ShowsSaveDisk => !OperatingSystem.IsMacOS();

    [ObservableProperty] private IReadOnlyList<StorageFolderViewModel> _folders = [];
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _statusBad;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _saveDisk;
    bool _loading;

    public bool CanMove => !Busy && Tools.Project(root) != null;

    partial void OnBusyChanged(bool value) => OnPropertyChanged(nameof(CanMove));

    public override void OnShown() => Load();
    public override void OnWindowActivated() => Load();

    void Load()
    {
        Folders = [Folder("dump", UiText.T("Game files")), Folder("build", UiText.T("Compiled game"))];
        _loading = true;
        SaveDisk = DiskSpace.Saving(root);
        _loading = false;
        OnPropertyChanged(nameof(CanMove));
    }

    StorageFolderViewModel Folder(string name, string what)
    {
        string path = System.IO.Path.Combine(root, name);
        bool moved = false;
        string shown = path, free = "";
        try
        {
            var info = new DirectoryInfo(path);
            if (info.LinkTarget is { } target)
            {
                moved = true;
                shown = System.IO.Path.GetFullPath(target, root);
            }
            if (!info.Exists) shown = UiText.T("Not made yet (the install makes it).");
            else
            {
                var drive = new DriveInfo(System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(moved ? shown : path))!);
                free = string.Format(UiText.T("{0} GB free on {1}"), Math.Round(drive.AvailableFreeSpace / 1e9), drive.Name.TrimEnd('\\', '/'));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        return new StorageFolderViewModel(name, what, shown, moved, free);
    }

    partial void OnSaveDiskChanged(bool value)
    {
        if (_loading) return;
        try
        {
            DiskSpace.SetSaving(root, value);
            SetStatus(value ? UiText.T("On: the next build keeps no second copy of the game's files.") : UiText.T("Off from the next build."), false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { SetStatus(UiText.T("Could not save: ") + error.Message, true); }
    }

    [RelayCommand]
    async Task Move()
    {
        if (Tools.Project(root) is not { } p || Busy) return;
        if (Tools.GameRunning(root)) { SetStatus(UiText.T("Close the game first."), true); return; }
        string? target = await Pickers.FolderAsync("The folder on another drive for the game's files (dump) and the compiled game (build): tens of GB");
        if (target == null) return;
        if (!await Dialogs.Instance.ConfirmAsync("Move the game's folders?",
                string.Format(UiText.T("Move dump and build into {0}?\n\nClose the game first. A link is left in their place, so everything finds them where they were. This can take a while."), target),
                "Move")) return;
        Busy = true;
        var job = Jobs.Instance.Start(UiText.T("Moving the game's folders"));
        job.Report(string.Format(UiText.T("Into {0}. Don't start the game meanwhile."), target));
        try
        {
            var (exit, last) = await Task.Run(() => Tools.RunAsync(p, Tools.Python(p, "data_location.py", "--move", target), "data_location.log"));
            if (exit == 0) { job.Finish(UiText.T("Moved.")); SetStatus(UiText.T("Moved."), false); }
            else
            {
                job.Fail(UiText.T("The move stopped (what was moved was put back)."));
                SetStatus(UiText.T("The move stopped (what was moved was put back):") + "\n" + Tools.Tail(last), true);
            }
        }
        catch (Exception error) { job.Fail(error.Message); SetStatus(error.Message, true); }
        finally { Busy = false; Load(); }
    }

    [RelayCommand]
    void Open(StorageFolderViewModel folder)
    {
        try { Tools.Open(System.IO.Path.Combine(root, folder.Name)); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { SetStatus(error.Message, true); }
    }

    void SetStatus(string text, bool bad)
    {
        Status = text;
        StatusBad = bad;
    }
}
