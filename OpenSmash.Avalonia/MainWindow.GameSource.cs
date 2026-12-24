// SPDX-License-Identifier: GPL-3.0-or-later
// "Save disk space" (on by default since 0.6.4) reads the game's data straight from the player's own game file
// (OpenSmash.Core GameSource.cs). When that file was moved, renamed or deleted, or its drive is not connected, Play says so and
// asks where it is now, as the Windows launcher does (LauncherForm.GameSource.cs): the file picked is checked (the same game
// data) and the install's lines are pointed at it. Nothing is downloaded, set up or built again.
using Avalonia.Platform.Storage;
using OpenSmash.Core;

namespace OpenSmash;

public sealed partial class MainWindow
{
    /// <summary>true when every game file the data is read from in place is there (asked for and relinked if one is not)</summary>
    async Task<bool> GameSourceReady(Project p)
    {
        List<string> missing;
        try { missing = GameSource.Missing(p.Root); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
        foreach (string old in missing)
        {
            if (File.Exists(old)) continue;   // (back meanwhile: a drive connected)
            string ask = GameSource.MissingText([old]) + "\n\nPick the file now?";
            while (true)
            {
                if (!await AskSource("GAME FILE NOT FOUND", ask)) return false;
                var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Where is " + Path.GetFileName(old) + " now?", AllowMultiple = false,
                    FileTypeFilter = [new FilePickerFileType("Switch game files") { Patterns = ["*.xci", "*.nsp", "*.nca", "*.xcz", "*.nsz"] }, FilePickerFileTypes.All],
                });
                if (picked.FirstOrDefault()?.TryGetLocalPath() is not string file) return false;
                string why = await Task.Run(() => GameSource.Fits(p.Root, old, file));
                if (why == "")
                {
                    GameSource.Relink(p.Root, old, file);   // (a write that fails: Action's message)
                    Updater.Log(p.Root, "game data file relinked: " + old + " -> " + file);
                    break;
                }
                ask = file + ": " + why + ".\n\nPick another file?";
            }
        }
        return true;
    }

    Task<bool> AskSource(string title, string text)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Surface.Choose(title, text, "YES", "NO", () => answer.TrySetResult(true), () => answer.TrySetResult(false), waits: true);
        return answer.Task;
    }
}
