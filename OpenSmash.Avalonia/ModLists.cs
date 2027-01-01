using Avalonia.Input.Platform;
using System.Text;
using System.Text.Json;
using Avalonia.Platform.Storage;
using OpenSmash.Launcher;

namespace OpenSmash;

public sealed partial class MainWindow
{
    static JsonElement ModResult(string output)
    {
        string? line = output.Split('\n').LastOrDefault(l => l.StartsWith("RESULT "));
        if (line == null) throw new InvalidOperationException(output);
        using var doc = JsonDocument.Parse(line[7..]);
        if (!doc.RootElement.GetProperty("ok").GetBoolean()) throw new InvalidOperationException(FetchError(output));
        return doc.RootElement.Clone();
    }

    void CheckModIdle()
    {
        if (Surface.GameRunning || Surface.IsInstalling || Surface.ModsRunning || Surface.OperationRunning)
            throw new InvalidOperationException("Close the game and wait for the current operation to finish.");
    }

    async Task CheckMods()
    {
        CheckModIdle(); if (Surface.NoModsYet) { Surface.Alert("Check mods", "No mods to check yet."); return; }
        Surface.SetOperationLabel("Checking mods"); _gateLooks = true; Surface.OperationRunning = true;
        try
        {
            var conflicts = ModResult(await Python("os_mods.py", "conflicts"));
            var shared = conflicts.GetProperty("conflicts").EnumerateArray().Select(item =>
                (item.GetProperty("mods").EnumerateArray().Select(m => m.GetString() ?? "").ToArray(), item.GetProperty("wins").GetString() ?? "")).ToList();
            List<(string name, string file, string title)>? available = null;   // (GameBanana did not say: what was found here is still shown)
            try
            {
                available = ModResult(await Python("os_mods.py", "updates")).GetProperty("updates").EnumerateArray().Select(item =>
                    (name: item.GetProperty("name").GetString() ?? "", file: item.GetProperty("file_id").ToString(), title: item.GetProperty("title").GetString() ?? "")).ToList();
            }
            catch (InvalidOperationException) { }
            Surface.ShowModCheck(Surface.ModCheckText(shared, available?.Select(item => item.title).Distinct().ToArray()), available ?? []);
        }
        finally { Surface.OperationRunning = _gateLooks = false; Surface.InvalidateVisual(); }
    }

    // (each download once, though it may have brought many folders; one that fails does not stop the others)
    async Task UpdateMods()
    {
        var failed = new List<string>(); string why = "";
        foreach (var mod in Surface.ModUpdates.GroupBy(item => item.file).ToList())
            try { await ModCommand("update", [mod.Key, .. mod.Select(item => item.name)], title: mod.First().title); }
            catch (ModStoppedException) { break; }   // (and the ones after it)
            catch (InvalidOperationException error) { failed.Add(mod.First().title); why = PlainCause(error.Message); }
        if (failed.Count > 0) Surface.Alert("Check mods", UiLocale.Format("Not updated: {0}", string.Join(", ", failed)) + "\n\n" + UiLocale.Text(why));
    }

    async Task AddMods(string[] paths)
    {
        try{await ModCommand("add",paths,title:string.Join(", ",paths.Select(path=>Path.GetFileName(Path.TrimEndingDirectorySeparator(path)))));}
        catch(ModStoppedException){}
        // (os_mods.py names each file it left out; anything else went wrong after they were added)
        catch(InvalidOperationException error) when(paths.Any(path=>error.Message.StartsWith(Path.GetFileName(Path.TrimEndingDirectorySeparator(path))+": "))){Surface.Alert("Not added",Visuals.ClassicSurface.NotAddedText(PlainCause(error.Message)));}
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
        if(choice=="file")
        {
            string[] picked=await PickFiles(UiLocale.Text("Choose the mods you downloaded"),"Add mod",UiLocale.Text("Mods")+" (*.zip, *.7z, *.rar)",[".zip",".7z",".rar"],many:true);
            if(picked.Length>0)await AddMods(picked);
            return;
        }
        if (await PickFolder(choice=="link" ? "Choose a mod folder to add as a link" : "Choose a mod folder to copy", "Add mod") is not { } path) return;
        CheckModIdle();
        if(choice=="link"){await ModCommand("link",[path]);return;}   // (tools/mods.py link: a junction on Windows, where a symbolic link needs an administrator)
        string name=Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        string destination=RequireProject().PathIn("mods",name);
        if(Directory.Exists(destination)||File.Exists(destination))throw new InvalidOperationException(UiLocale.Format("{0} is already installed.",name));
        string sourceRoot=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if(Path.GetFullPath(destination).StartsWith(sourceRoot+Path.DirectorySeparatorChar,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal))
            throw new IOException("Choose the mod folder itself, outside this project's mods folder.");
        Directory.CreateDirectory(RequireProject().PathIn("mods"));
        await AddMods([path]);   // (it finds the mod inside the folder, also one level down, and says when there is none)
        }
        finally{_addingLocalMod=false;}
    }

    // ---- Mods > Share mods: the list out (a code on the clipboard, or a file) and a friend's in (tools/os_mods.py) ----
    static string[] ModListNames(JsonElement result, string key) =>
        result.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Select(v => v.GetString() ?? "").ToArray() : [];
    // (the mods a friend's launcher cannot download: said when the list goes out, so it is no surprise on the other side)
    static string ModListLocalNote(JsonElement result)
    {
        var local = ModListNames(result, "local");
        return local.Length == 0 ? "" : "\n\n" + UiLocale.Format("Not from GameBanana, so a friend has to get these another way: {0}", string.Join(", ", local));
    }

    // (nobody is asked for a name with a controller: a list that is there already is kept)
    static string FreeName(string folder, string name, string ending)
    {
        string path = Path.Combine(folder, name + ending);
        for (int n = 2; File.Exists(path); n++) path = Path.Combine(folder, $"{name}-{n}{ending}");
        return path;
    }

    async Task ShareModList(bool export)
    {
        CheckModIdle();
        if (!export)
        {
            if ((await PickFiles(UiLocale.Text("Install shared mods"), "Install shared mods", UiLocale.Text("Mod list") + " (*.json)", [".json"], many: false)).FirstOrDefault() is { } list) await InstallSharedList(list);
            return;
        }
        string? path;
        if (Surface.NoModsYet) { Surface.Alert("Share mods", "No mods to share yet."); return; }   // (before a place for the file is asked for)
        if (Surface.FoldersHere) path = await PickFolder(UiLocale.Text("Share mods"), "Share mods", DownloadsFolder()) is { } folder ? FreeName(folder, "opensmash-mods", ".json") : null;
        else path = (await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            { Title = UiLocale.Text("Share mods"), SuggestedFileName = "opensmash-mods.json", DefaultExtension = "json", FileTypeChoices = [new FilePickerFileType(UiLocale.Text("Mod list") + " (*.json)") { Patterns = ["*.json"] }] }))?.TryGetLocalPath();
        if (path == null) return;
        CheckModIdle(); Surface.SetOperationLabel("Saving the list"); _gateLooks = true; Surface.OperationRunning = true;
        try
        {
            var result = ModResult(await Python("os_mods.py", "export-list", path));
            Surface.Alert("Share mods", UiLocale.Format("Saved: {0}", path) + ModListLocalNote(result));
        }
        finally { Surface.OperationRunning = _gateLooks = false; Surface.InvalidateVisual(); }
    }

    async Task CopyModCode()
    {
        CheckModIdle(); Surface.SetOperationLabel("Making the code"); _gateLooks = true; Surface.OperationRunning = true;
        try
        {
            var result = ModResult(await Python("os_mods.py", "export-code"));
            if (result.GetProperty("count").GetInt32() == 0) { Surface.Alert("Share mods", "No mods to share yet."); return; }
            if (Clipboard == null) throw new InvalidOperationException("The clipboard is not available.");
            await Clipboard.SetTextAsync(result.GetProperty("code").GetString() ?? "");
            Surface.Alert("Share mods", UiLocale.Text("Code copied. Send it to a friend: they pick Share, then Paste code.") + ModListLocalNote(result));
        }
        finally { Surface.OperationRunning = _gateLooks = false; Surface.InvalidateVisual(); }
    }

    async Task PasteModCode()
    {
        CheckModIdle();
        string? code = OpenSmash.Core.ModListCode.Find(Clipboard == null ? "" : await Clipboard.TryGetTextAsync() ?? "");
        if (code == null) { Surface.Alert("Share mods", "Copy your friend's code first, then pick Paste code."); return; }
        string path = Path.Combine(Path.GetTempPath(), "opensmash-pasted-mod-list.txt");
        File.WriteAllText(path, code);
        await InstallSharedList(path);
    }

    // (a friend's list, from a file or a pasted code: what it would do is shown first, nothing downloads before a Yes)
    async Task InstallSharedList(string path)
    {
        CheckModIdle();
        var plan = ModResult(await Python("os_mods.py", "plan-list", path));
        string[] install = ModListNames(plan, "install"), already = ModListNames(plan, "already"), missing = ModListNames(plan, "missing"), others = ModListNames(plan, "others");
        string notHere = missing.Length == 0 ? "" : "\n\n" + UiLocale.Format("Not on GameBanana, ask your friend for them: {0}", string.Join(", ", missing));
        string makesWay = others.Length == 0 ? "" : "\n\n" + UiLocale.Format("Not as in the list, will be replaced or turned off: {0}", string.Join(", ", others));
        if (install.Length + already.Length == 0) { Surface.Alert("Share mods", UiLocale.Text("This list has no mods to install.") + notHere); return; }
        Surface.Confirm("Install these mods?", UiLocale.Format("To download: {0}. Already here: {1}.", install.Length, already.Length) + "\n\n" + UiLocale.Text("Your mods are turned on or off, and put in order, as in the list.") + makesWay + notHere, async () =>
        {
            try
            {
                CheckModIdle(); Surface.SetOperationLabel("Installing the list"); Surface.OperationRunning = true;
                string outcome = ""; bool ok = false; Surface.ModBegins(new("", "", UiLocale.Text("Mod list")));   // (the Downloads page shows it too)
                try
                {
                    var result = ModResult(await Python("os_mods.py", "import-list", path));
                    if (result.TryGetProperty("installed", out var installed)) RememberMods(installed.EnumerateArray().Select(n => n.GetString()!));
                    (outcome, ok) = ("Installed", true);
                    await RefreshMods();
                    string[] failed = ModListNames(result, "failed"), left = ModListNames(result, "missing");
                    Surface.Alert("Share mods", UiLocale.Format("Installed: {0}. Already here: {1}.", ModListNames(result, "installed").Length, ModListNames(result, "already").Length)
                        + (failed.Length == 0 ? "" : "\n\n" + UiLocale.Format("Did not download, try again later: {0}", string.Join(", ", failed)))
                        + (left.Length == 0 ? "" : "\n\n" + UiLocale.Format("Not on GameBanana, ask your friend for them: {0}", string.Join(", ", left))));
                }
                catch (Exception error) when (!ok) { outcome = PlainCause(error.Message); throw; }
                finally { Surface.ModEnds(outcome, ok); Surface.OperationRunning = false; Surface.InvalidateVisual(); LookAtModQueue(NextMod); }
            }
            catch (Exception error) { Surface.Alert("Could not install", PlainCause(error.Message)); }
        }, "Install");
    }
}
