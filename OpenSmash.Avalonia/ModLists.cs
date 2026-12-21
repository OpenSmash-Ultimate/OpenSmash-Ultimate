using Avalonia.Input.Platform;
using System.Text;
using System.Text.Json;
using Avalonia.Platform.Storage;

namespace OpenSmash;

public sealed partial class MainWindow
{
    static JsonElement ModResult(string output)
    {
        string? line = output.Split('\n').LastOrDefault(l => l.StartsWith("RESULT "));
        if (line == null) throw new InvalidOperationException(output);
        using var doc = JsonDocument.Parse(line[7..]);
        if (!doc.RootElement.GetProperty("ok").GetBoolean()) throw new InvalidOperationException(output);
        return doc.RootElement.Clone();
    }

    void CheckModIdle()
    {
        if (Surface.GameRunning || Surface.IsInstalling || Surface.ModsRunning || Surface.OperationRunning)
            throw new InvalidOperationException("Close the game and wait for the current operation to finish.");
    }

    async Task CheckMods()
    {
        CheckModIdle(); Surface.SetOperationLabel("CHECKING MODS"); Surface.OperationRunning = true;
        try
        {
            var conflicts = ModResult(await Python("os_mods.py", "conflicts"));
            var updates = ModResult(await Python("os_mods.py", "updates"));
            var text = new StringBuilder();
            var list = conflicts.GetProperty("conflicts");
            int count = list.GetArrayLength();
            text.AppendLine(count == 0 ? "No file is changed by two turned-on mods." : $"{count} file(s) changed by more than one turned-on mod (the game reads the last one's):");
            foreach (var item in list.EnumerateArray().Take(12))
                text.AppendLine($"  {item.GetProperty("path").GetString()}: {string.Join(", ", item.GetProperty("mods").EnumerateArray().Select(m => m.GetString()))} -> {item.GetProperty("wins").GetString()}");
            if (count > 12) text.AppendLine($"  ... and {count - 12} more");
            text.AppendLine();
            var available = updates.GetProperty("updates").EnumerateArray().Select(item =>
                (gb: item.GetProperty("gamebanana").GetString() ?? "", file: item.GetProperty("file_id").ToString(), title: item.GetProperty("title").GetString() ?? "")).ToList();
            text.AppendLine(available.Count == 0 ? "Every GameBanana mod is up to date." : $"{available.Count} mod(s) with a newer file on GameBanana:");
            foreach (var item in available) text.AppendLine("  " + item.title);
            Surface.ShowModCheck(text.ToString().Trim(), available);
        }
        finally { Surface.OperationRunning = false; Surface.InvalidateVisual(); }
    }

    async Task AddLocalMod()
    {
        CheckModIdle();
        if(_addingLocalMod)return;
        _addingLocalMod=true;
        try
        {
        // (asked before the folder picker, so the choice is seen up front)
        string choice=await Surface.ChooseModImport();if(choice=="cancel"||_closed)return;
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = choice=="link" ? "Choose a mod folder to add as a link" : "Choose a mod folder to copy", AllowMultiple = false });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is not string path) return;
        CheckModIdle();
        string name=Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        string destination=RequireProject().PathIn("mods",name);
        if(Directory.Exists(destination)||File.Exists(destination))throw new InvalidOperationException("A mod called "+name+" is already installed.");
        string sourceRoot=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if(Path.GetFullPath(destination).StartsWith(sourceRoot+Path.DirectorySeparatorChar,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal))
            throw new IOException("Choose the mod folder itself, outside this project's mods folder.");
        Directory.CreateDirectory(RequireProject().PathIn("mods"));
        if(choice=="link")Directory.CreateSymbolicLink(destination,path);
        else
        {
            Surface.SetOperationLabel("COPYING MOD");Surface.OperationRunning=true;
            try{await Task.Run(()=>CopyModFolder(path,destination));}
            finally{Surface.OperationRunning=false;}
        }
        await ModCommand("enable",[name]);
        }
        finally{_addingLocalMod=false;}
    }
    static void CopyModFolder(string source,string destination)
    {
        Directory.CreateDirectory(destination);
        foreach(string file in Directory.GetFiles(source))File.Copy(file,Path.Combine(destination,Path.GetFileName(file)));
        foreach(string folder in Directory.GetDirectories(source))
        {
            if((File.GetAttributes(folder)&FileAttributes.ReparsePoint)!=0)
                throw new IOException("The mod contains a linked subfolder. Use Add as link to keep its layout.");
            CopyModFolder(folder,Path.Combine(destination,Path.GetFileName(folder)));
        }
    }

    // ---- Mods > Share mods: the list out (a code on the clipboard, or a file) and a friend's in (tools/os_mods.py) ----
    static string[] ModListNames(JsonElement result, string key) =>
        result.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Select(v => v.GetString() ?? "").ToArray() : [];
    // (the mods a friend's launcher cannot download: said when the list goes out, so it is no surprise on the other side)
    static string ModListLocalNote(JsonElement result)
    {
        var local = ModListNames(result, "local");
        return local.Length == 0 ? "" : "\n\nNot from GameBanana, so a friend has to get these another way: " + string.Join(", ", local);
    }

    async Task ShareModList(bool export)
    {
        CheckModIdle();
        var json = new FilePickerFileType("Mod list (*.json)") { Patterns = ["*.json"] };
        if (!export)
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                { Title = "Install shared mods", AllowMultiple = false, FileTypeFilter = [json] });
            if (files.FirstOrDefault()?.TryGetLocalPath() is string list) await InstallSharedList(list);
            return;
        }
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            { Title = "Share mods", SuggestedFileName = "opensmash-mods.json", DefaultExtension = "json", FileTypeChoices = [json] });
        if (file?.TryGetLocalPath() is not string path) return;
        CheckModIdle(); Surface.SetOperationLabel("SAVING THE LIST"); Surface.OperationRunning = true;
        try
        {
            var result = ModResult(await Python("os_mods.py", "export-list", path));
            Surface.Alert("SHARE MODS", "Saved: " + path + ModListLocalNote(result));
        }
        finally { Surface.OperationRunning = false; Surface.InvalidateVisual(); }
    }

    async Task CopyModCode()
    {
        CheckModIdle(); Surface.SetOperationLabel("MAKING THE CODE"); Surface.OperationRunning = true;
        try
        {
            var result = ModResult(await Python("os_mods.py", "export-code"));
            if (result.GetProperty("count").GetInt32() == 0) { Surface.Alert("SHARE MODS", "No mods to share yet."); return; }
            if (Clipboard == null) throw new InvalidOperationException("The clipboard is not available.");
            await Clipboard.SetTextAsync(result.GetProperty("code").GetString() ?? "");
            Surface.Alert("SHARE MODS", "Code copied. Send it to a friend: they pick Share mods, then Paste code." + ModListLocalNote(result));
        }
        finally { Surface.OperationRunning = false; Surface.InvalidateVisual(); }
    }

    async Task PasteModCode()
    {
        CheckModIdle();
        string? code = OpenSmash.Core.ModListCode.Find(Clipboard == null ? "" : await Clipboard.TryGetTextAsync() ?? "");
        if (code == null) { Surface.Alert("SHARE MODS", "Copy a friend's mod list code first, then pick Paste code."); return; }
        string path = Path.Combine(Path.GetTempPath(), "opensmash-pasted-mod-list.txt");
        File.WriteAllText(path, code);
        await InstallSharedList(path);
    }

    // (a friend's list, from a file or a pasted code: what it would do is shown first, nothing downloads before a Yes)
    async Task InstallSharedList(string path)
    {
        CheckModIdle();
        var plan = ModResult(await Python("os_mods.py", "plan-list", path));
        string[] install = ModListNames(plan, "install"), already = ModListNames(plan, "already"), missing = ModListNames(plan, "missing");
        string notHere = missing.Length == 0 ? "" : "\n\nNot on GameBanana (ask your friend for them): " + string.Join(", ", missing);
        if (install.Length + already.Length == 0) { Surface.Alert("SHARE MODS", "This list has no mods to install." + notHere); return; }
        Surface.Confirm("INSTALL THESE MODS?", $"Download {install.Length} mods from GameBanana? {already.Length} are already here.\n\nYour mods are turned on or off, and put in order, as the list has them." + notHere, async () =>
        {
            try
            {
                CheckModIdle(); Surface.SetOperationLabel("INSTALLING THE LIST"); Surface.OperationRunning = true;
                try
                {
                    var result = ModResult(await Python("os_mods.py", "import-list", path));
                    if (result.TryGetProperty("installed", out var installed)) new OpenSmash.Core.ModChanges(RequireProject()).Remember(installed.EnumerateArray().Select(n => n.GetString()!));
                    await RefreshMods();
                    string[] failed = ModListNames(result, "failed"), left = ModListNames(result, "missing");
                    Surface.Alert("SHARE MODS", $"{ModListNames(result, "installed").Length} installed, {ModListNames(result, "already").Length} already here."
                        + (failed.Length == 0 ? "" : "\n\nDid not download (try again later): " + string.Join(", ", failed))
                        + (left.Length == 0 ? "" : "\n\nNot on GameBanana (ask your friend for them): " + string.Join(", ", left)));
                }
                finally { Surface.OperationRunning = false; Surface.InvalidateVisual(); }
            }
            catch (Exception error) { Surface.Alert("COULD NOT INSTALL", error.Message); }
        });
    }
}
