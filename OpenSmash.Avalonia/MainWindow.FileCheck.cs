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
        return Surface.CheckingFiles ? Task.CompletedTask : _fileCheck = RunFileCheck(RequireProject());
    }

    async Task RunFileCheck(Project p)
    {
        using var cancel = _fileCheckCancel = new CancellationTokenSource(); string game = Surface.GameFolder, keys = Surface.KeysFolder; var log = new StringBuilder();
        Surface.CheckingFiles = true;
        try
        {
            await EnsureToolsPython();
            using var answer = await GameFileCheck.Run(p, game, keys, log, cancel.Token);
            if (cancel.IsCancellationRequested || _closed || Surface.GameFolder != game || Surface.KeysFolder != keys) return;   // (another folder was chosen meanwhile: this answer is not about it)
            if (answer != null) { Surface.ShowFileCheck(answer.RootElement); return; }
            Directory.CreateDirectory(p.PathIn("build", "logs")); await File.WriteAllTextAsync(p.PathIn("build", "logs", "file_check.log"), log.ToString());
            Surface.Alert("The check could not run", "Your files may be fine. The build checks them too, or see file_check.log under Open logs.");
        }
        catch (OperationCanceledException) { }
        finally { _fileCheckCancel = null; Surface.CheckingFiles = false; }
    }

    // A build checks the files itself, with the same Python: a check that still runs is ended first.
    async Task EndFileCheck() { if (_fileCheckCancel is { } cancel) { await cancel.CancelAsync(); await _fileCheck; } }
}
