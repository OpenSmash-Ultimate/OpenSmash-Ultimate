using Avalonia.Platform.Storage;
namespace OpenSmash;

// Choosing a folder: in the system's own window, or in the launcher's when a controller asked for it (Visuals/FolderBoard.cs).
public sealed partial class MainWindow
{
    /// <param name="title">of the system's window</param>
    /// <param name="heading">of the launcher's own, shorter</param>
    async Task<string?> PickFolder(string title, string heading, string start = "", string file = "", string found = "", params string[] places)
    {
        if (Surface.FoldersHere) return await Surface.ChooseFolder(heading, start, file, found, places);
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = OpenSmash.Launcher.UiLocale.Text(title), AllowMultiple = false });
        // (a phone or a network place that is no folder on this PC: nothing happened, and nobody said why)
        if (picked.FirstOrDefault() is { } place && place.TryGetLocalPath() == null) Surface.Alert("This folder can't be used", "Choose a folder on one of this PC's drives.");
        return picked.FirstOrDefault()?.TryGetLocalPath();
    }

    /// <summary>what game files end in (tools/gamefiles.py): the folders that hold some have a check mark</summary>
    const string GameFileNames = "*.nsp|*.xci|*.nsz|*.nca";

    /// <param name="kind">what the files are, for the system's window</param>
    /// <param name="endings">.zip</param>
    async Task<string[]> PickFiles(string title, string heading, string kind, string[] endings, bool many, bool others = false)
    {
        if (Surface.FoldersHere) return await Surface.ChooseFiles(heading, endings, many, DownloadsFolder());
        // (both cases: a file window on Linux tells .NSP from .nsp)
        var type = new FilePickerFileType(kind) { Patterns = [.. endings.SelectMany(e => new[] { "*" + e, "*" + e.ToUpperInvariant() })] };
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = many, FileTypeFilter = others ? [type, FilePickerFileTypes.All] : [type] });
        return [.. files.Select(f => f.TryGetLocalPath()).OfType<string>()];
    }
    /// <summary>where a file that was fetched most likely is; "" without one: the places of this computer</summary>
    internal static string DownloadsFolder()
    {
        string at = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        // (Windows: it can be moved, to another drive or into OneDrive, and only Windows knows where to)
        if (OperatingSystem.IsWindows() && SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out string moved) == 0) at = moved;
        if (OperatingSystem.IsLinux() && NamedDownloads(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)) is { } named) at = named;
        return Directory.Exists(at) ? at : "";
    }
    /// <summary>Linux: the folder has a name in the desktop's language (Téléchargements), written down in user-dirs.dirs; null without it</summary>
    internal static string? NamedDownloads(string home, string config)
    {
        try
        {
            string? line = File.ReadLines(Path.Combine(config, "user-dirs.dirs")).Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("XDG_DOWNLOAD_DIR="));
            string at = line?[(line.IndexOf('=') + 1)..].Trim('"').Replace("$HOME", home) ?? "";
            return Path.IsPathRooted(at) && Directory.Exists(at) ? at : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    static extern int SHGetKnownFolderPath(in Guid folder, uint flags, IntPtr user, out string path);

    // Where the emulators keep the keys, for those that are there.
    static string[] KeyPlaces()
    {
        string data = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return [.. new[] { "eden", "yuzu", "suyu", "sudachi", "citron", "torzu" }.SelectMany(name => new[] { Path.Combine(data, name, "keys"), Path.Combine(local, name, "keys") }).Append(Path.Combine(data, "Ryujinx", "system"))
            .Where(at => File.Exists(Path.Combine(at, "prod.keys"))).Distinct()];
    }
}
