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
            string ask = GameSource.MissingText(p.Root, old, OpenSmash.Launcher.UiLocale.Text) + "\n\n" + OpenSmash.Launcher.UiLocale.Text(GameSource.MissingPick);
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

    /// <summary>before an install that will read the player's files in place: they are told to keep them; false: not now</summary>
    bool _keepAsked;
    async Task<bool> KeepSaid(Project p)
    {
        if (_keepAsked || !GameSource.WillKeep(p.Root)) return true;
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Surface.Choose(GameSource.KeepTitle, OpenSmash.Launcher.UiLocale.Text(GameSource.KeepBefore), "INSTALL", "CANCEL", () => answer.TrySetResult(true), () => answer.TrySetResult(false), waits: true);
        return _keepAsked = await answer.Task;
    }

    /// <summary>Settings > Storage > MAKE MY OWN COPY (as LauncherForm.GameSource.cs): the update's data copied into the install
    /// (tools/own_copy.py), so that the player's update file can go</summary>
    async Task MakeOwnCopy()
    {
        var p = RequireProject();
        string file = GameSource.Update(p.Root);
        if (file == "") { Surface.ReadSaveRow(); return; }
        if (Surface.GameRunning || Surface.RoomGameRunning) { Surface.Alert("CLOSE THE GAME", OpenSmash.Launcher.UiLocale.Text("Close the game first.")); return; }
        if (_updateBusy || Surface.OperationRunning || Surface.IsInstalling || Surface.ModsRunning || Surface.HasPrompt || !await GameSourceReady(p)) return;
        long bytes = GameSource.UpdateBytes(p.Root);
        string why = GameSource.CopyProblem(p.Root, OpenSmash.Launcher.UiLocale.Text);
        if (why != "") { Surface.Alert("MAKE MY OWN COPY", why); return; }
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Surface.Choose("MAKE MY OWN COPY", OpenSmash.Launcher.UiLocale.Format(GameSource.CopyAsk, bytes / 1e9), "OK", "CANCEL", () => answer.TrySetResult(true), () => answer.TrySetResult(false), waits: true);
        if (!await answer.Task || _updateBusy || Surface.OperationRunning || Surface.GameRunning) return;
        _updateBusy = true; Surface.SetOperationLabel("COPYING THE UPDATE'S DATA"); Surface.OperationRunning = true;
        string said = "";
        try
        {
            var work = Python("own_copy.py");
            do
            {
                int done = await Task.Run(() => GameSource.CopyPercent(p.Root, bytes));
                Surface.SetStorageProgress(OpenSmash.Launcher.UiLocale.Text(GameSource.CopyRuns) + (done >= 0 ? " " + done + " %" : ""));
            }
            while (await Task.WhenAny(work, Task.Delay(700)) != work);
            await work;
            said = OpenSmash.Launcher.UiLocale.Text(GameSource.CopyDone) + "\n" + file;
        }
        catch (Exception e) { said = OpenSmash.Launcher.UiLocale.Text(GameSource.CopyFailed) + "\n" + (e.Message.Trim().Split('\n').LastOrDefault() ?? "").Trim(); }
        finally { _updateBusy = false; Surface.OperationRunning = false; Surface.SetStorageResult(said); Surface.ReadSaveRow(); }
        Updater.Log(p.Root, "own copy of the update's data: " + (GameSource.Update(p.Root) == "" ? "made" : "not made"));
    }
}
