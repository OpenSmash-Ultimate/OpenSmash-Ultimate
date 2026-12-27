using System.Text;
using OpenSmash.Core;

namespace OpenSmash;

public sealed partial class MainWindow
{
    CancellationTokenSource? _fileCheckCancel;
    Task _fileCheck = Task.CompletedTask;

    Task CheckFiles()
    {
        if (!Surface.CheckFolders()) { Surface.Alert("Fix these folders", "Choose your game files and keys. Firmware can be left empty."); return Task.CompletedTask; }
        return Surface.CheckingFiles || _buildBegins ? Task.CompletedTask : _fileCheck = RunFileCheck(RequireProject());
    }

    // Once a folder with game files and one with keys are there, the installer's own check looks into them (tools/gamefiles.py), so that what is
    // missing is said before the build and not after it was started. It changes nothing when it cannot run: the build checks them too.
    int _looks;
    bool _buildBegins;   // (Install ends what runs before it says that it is installing: no check may begin then, as it would set up the same Python as the build)
    async Task LookAtFiles()
    {
        int look = ++_looks; if (_buildBegins) return;
        await EndFileCheck(python: false);
        if (look != _looks || _closed || _buildBegins || Surface.IsInstalling || Surface.CheckingFiles || _project is not { } p) return;
        await (_fileCheck = RunFileCheck(p, quiet: true));
    }
    // (the player was elsewhere, perhaps to put the missing file there)
    void LookAgain() { if (Surface.FilesWrong && !Surface.CheckingFiles) _ = LookAtFiles(); }

    // On a Mac without Apple's tools, starting python3 opens a window that offers them: nothing that comes by itself may do that.
    static async Task<bool> MacHasPython()
    {
        try { return await ProcessRunner.Run(new Command("/usr/bin/xcode-select", ["-p"], "/"), _ => { }, CancellationToken.None) == 0; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    async Task RunFileCheck(Project p, bool quiet = false)
    {
        using var cancel = _fileCheckCancel = new CancellationTokenSource(); string game = Surface.GameFolder, keys = Surface.KeysFolder; var log = new StringBuilder();
        Surface.CheckingFiles = true;
        try
        {
            if (quiet && p.Platform == DesktopPlatform.MacOS && !await MacHasPython()) return;
            await EnsureToolsPython(quiet: quiet); if (cancel.IsCancellationRequested) return;
            using var answer = await GameFileCheck.Run(p, game, keys, log, cancel.Token, on => Surface.PreparingCheck = on);
            if (cancel.IsCancellationRequested || _closed || Surface.GameFolder != game || Surface.KeysFolder != keys) return;   // (another folder was chosen meanwhile: this answer is not about it)
            if (answer != null) { if (quiet) Surface.KnowFiles(answer.RootElement); else Surface.ShowFileCheck(answer.RootElement); return; }
            Surface.ForgetFiles(); Directory.CreateDirectory(p.PathIn("build", "logs")); await File.WriteAllTextAsync(p.PathIn("build", "logs", "file_check.log"), log.ToString());
            if (!quiet) Surface.Alert("The check could not run", "Your files may be fine. The build checks them too, or see file_check.log under Open logs.");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (quiet && error is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { Surface.ForgetFiles(); Updater.Log(p.Root, "the game files were not checked before the build: " + error.Message); }
        finally { _fileCheckCancel = null; Surface.CheckingFiles = false; }
    }

    // A build checks the files itself, with the same Python: a check that still runs is ended first.
    async Task EndFileCheck(bool python = true) { if (_fileCheckCancel is { } cancel) { await cancel.CancelAsync(); if (python && _pythonStop is { } stop) await stop.CancelAsync(); await _fileCheck; } }
}
