using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;

namespace OpenSmash.Launcher2.Services;

/// <summary>
/// The system's folder and file pickers, and the clipboard, for a view model (Game files, Storage, SSBU Arena's install folder). Null or an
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

    /// <summary>Where to save a file (the system's Save dialog); null when cancelled.</summary>
    public static async Task<string?> SaveAsync(string title, string fileName, string filterName, params string[] patterns)
    {
        if (Answer != null) return Answer(title);
        if (Window?.StorageProvider is not { CanSave: true } storage) return null;
        var picked = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = UiText.T(title),
            SuggestedFileName = fileName,
            ShowOverwritePrompt = true,
            FileTypeChoices = [new FilePickerFileType(UiText.T(filterName)) { Patterns = patterns }],
        });
        return picked?.TryGetLocalPath();
    }

    /// <summary>(tests) the text the clipboard has, in place of the system's: what was copied last.</summary>
    public static string? ClipboardText { get; set; }

    /// <summary>Text put on the clipboard; false when there is no window to do it with.</summary>
    public static async Task<bool> CopyAsync(string text)
    {
        if (Answer != null || Window?.Clipboard is not { } clipboard) { ClipboardText = text; return Answer != null; }
        await Avalonia.Input.Platform.ClipboardExtensions.SetTextAsync(clipboard, text);
        return true;
    }

    /// <summary>The clipboard's text, or "".</summary>
    public static async Task<string> PasteAsync()
    {
        if (Answer != null || Window?.Clipboard is not { } clipboard) return ClipboardText ?? "";
        return await Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(clipboard) ?? "";
    }
}
