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
        await EndFreeing();   // (it may be changing which file the data is read from: MainWindow.UpdateBuild.cs)
        List<string> missing;
        try
        {
            missing = GameSource.Missing(p.Root);
            if (missing.Any(GameSource.PlainCopy)) { await Task.Run(() => GameSource.FollowFolder(p.Root)); missing = GameSource.Missing(p.Root); }   // (the install's folder was moved: our own file in it is not asked for)
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
        foreach (string old in missing)
        {
            if (File.Exists(old)) continue;   // (back meanwhile: a drive connected)
            string ask = GameSource.MissingText(p.Root, old, OpenSmash.Launcher.UiLocale.Text) + "\n\n" + OpenSmash.Launcher.UiLocale.Text(GameSource.MissingPick);
            while (true)
            {
                if (!await AskSource("Game file not found", ask)) return false;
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

    Task<bool> AskSource(string title, string text, string yes = "Yes", string no = "No")
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Surface.Choose(title, text, yes, no, () => answer.TrySetResult(true), () => answer.TrySetResult(false), waits: true);
        return answer.Task;
    }

    /// <summary>before an install that will read the player's files in place: they are told to keep them; false: not now</summary>
    bool _keepAsked;
    async Task<bool> KeepSaid(Project p)
    {
        if (_keepAsked || !GameSource.WillKeep(p.Root)) return true;
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Surface.Choose("Keep your game files", OpenSmash.Launcher.UiLocale.Text(GameSource.KeepBefore), "Install", "Cancel", () => answer.TrySetResult(true), () => answer.TrySetResult(false), waits: true);
        return _keepAsked = await answer.Task;
    }

    /// <summary>Settings > Storage > Make my own copy (as LauncherForm.GameSource.cs): the update's data copied into the install
    /// (tools/own_copy.py), so that the player's update file can go</summary>
    async Task MakeOwnCopy()
    {
        var p = RequireProject();
        string file = GameSource.Spare(p.Root);
        if (file == "") { Surface.ReadSaveRow(); return; }
        if (Surface.GameRunning || Surface.RoomGameRunning) { Surface.Alert("Close the game", OpenSmash.Launcher.UiLocale.Text("Close the game first.")); return; }
        if (_updateBusy || Surface.OperationRunning || Surface.IsInstalling || Surface.ModsRunning || Surface.HasPrompt || !await GameSourceReady(p)) return;
        long bytes = GameSource.UpdateBytes(p.Root);
        string why = GameSource.CopyProblem(p.Root, OpenSmash.Launcher.UiLocale.Text);
        if (why != "") { Surface.Alert("Make my own copy", why); return; }
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Surface.Choose("Make my own copy", OpenSmash.Launcher.UiLocale.Format(GameSource.CopyAsk, bytes / 1e9), "OK", "Cancel", () => answer.TrySetResult(true), () => answer.TrySetResult(false), waits: true);
        if (!await answer.Task || _updateBusy || Surface.OperationRunning || Surface.GameRunning) return;
        _updateBusy = true; Surface.SetOperationLabel("Copying the update's data"); Surface.OperationRunning = true;
        int trackedId = BeginTrackedJob("storage", "Copying the update's data", p.PathIn("build", "logs", "own_copy.log"), step: "Copying the update's data");
        string said = ""; bool ok = false;
        try
        {
            var work = Python("own_copy.py", Array.Empty<string>(), line => ProgressLine(trackedId, line), logPath: p.PathIn("build", "logs", "own_copy.log"));
            do
            {
                int done = await Task.Run(() => GameSource.CopyPercent(p.Root, bytes));
                string step = OpenSmash.Launcher.UiLocale.Text(GameSource.CopyRuns) + (done >= 0 ? " " + done + " %" : "");
                Surface.SetStorageProgress(step);
                ProgressStep(trackedId, step, done >= 0 ? done / 100f : null);
            }
            while (await Task.WhenAny(work, Task.Delay(700)) != work);
            await work;
            ok = true;
            said = GameSource.CopySaid(p.Root, file, OpenSmash.Launcher.UiLocale.Text);
        }
        catch (Exception e) { said = OpenSmash.Launcher.UiLocale.Text(GameSource.CopyFailed) + "\n" + (e.Message.Trim().Split('\n').LastOrDefault() ?? "").Trim(); }
        finally { EndTrackedJob(trackedId, ok ? ProgressStatus.Done : ProgressStatus.Failed, ok ? "" : said); _updateBusy = false; Surface.OperationRunning = false; Surface.SetStorageResult(said); Surface.ReadSaveRow(); }
        Updater.Log(p.Root, "own copy of the update's data: " + (GameSource.Update(p.Root) == "" ? "made" : "not made"));
    }
}
