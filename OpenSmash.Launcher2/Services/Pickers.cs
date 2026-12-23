using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;

namespace OpenSmash.Launcher2.Services;

/// <summary>
/// The system's folder and file pickers, for a view model (Game files, Storage, SSBU Arena's install folder). Null or an
/// empty list when nothing was chosen, or when there is no window (the screenshot tests).
/// </summary>
internal static class Pickers
{
    /// <summary>(tests) answers in place of the system's picker: the title asked, then the path chosen (null: cancelled).</summary>
    public static Func<string, string?>? Answer { get; set; }

    static TopLevel? Window =>
        (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    public static async Task<string?> FolderAsync(string title, string? start = null)
    {
        if (Answer != null) return Answer(title);
        if (Window?.StorageProvider is not { CanPickFolder: true } storage) return null;
        var options = new FolderPickerOpenOptions { Title = UiText.T(title), AllowMultiple = false };
        if (start != null && Directory.Exists(start)) options.SuggestedStartLocation = await storage.TryGetFolderFromPathAsync(start);
        var picked = await storage.OpenFolderPickerAsync(options);
        return picked.FirstOrDefault()?.TryGetLocalPath();
    }

    public static async Task<IReadOnlyList<string>> FilesAsync(string title, string filterName, params string[] patterns)
    {
        if (Answer != null) return Answer(title) is { } one ? [one] : [];
        if (Window?.StorageProvider is not { CanOpen: true } storage) return [];
        var picked = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = UiText.T(title),
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType(UiText.T(filterName)) { Patterns = patterns }, FilePickerFileTypes.All],
        });
        return picked.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
    }
}
