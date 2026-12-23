using CommunityToolkit.Mvvm.Input;
using OpenSmash.Core;
using OpenSmash.Launcher2.Services;

namespace OpenSmash.Launcher2.ViewModels;

/// <summary>
/// Installed's "…" menu, its sharing part: the mod list to a friend and a friend's list in (tools/os_mods.py export-code,
/// export-list, plan-list, import-list), as the Windows launcher's Share mods does (LauncherForm.cs ShareModList,
/// CopyModCode, PasteModCode, InstallSharedList). A friend's list is read first and what it would do is shown: nothing is
/// downloaded before a yes.
/// </summary>
internal sealed partial class ShareModsViewModel(ModsViewModel page)
{
    /// <summary>The installed mods as one line of text, on the clipboard.</summary>
    [RelayCommand]
    async Task CopyCode()
    {
        if (page.Installed().Count == 0) { await Dialogs.Instance.TellAsync("Share mods", UiText.T("No mods to share yet.")); return; }
        if (await page.ChangeAsync("Making the share code", ["export-code"], refresh: false) is not { } result) return;
        string code = ModsService.Text(result, "code");
        if (!await Pickers.CopyAsync(code))
        {
            await Dialogs.Instance.TellAsync("Share mods", UiText.T("The code could not be put on the clipboard."));
            return;
        }
        await Dialogs.Instance.TellAsync("Code copied", UiText.T("Send it to a friend: they choose Paste a friend's code in their Mods page's … menu.") + LocalNote(result));
    }

    /// <summary>A friend's code from the clipboard: read, shown, and installed after a yes.</summary>
    [RelayCommand]
    async Task PasteCode()
    {
        string? code = ModListCode.Find(await Pickers.PasteAsync());
        if (code == null)
        {
            await Dialogs.Instance.TellAsync("Paste a friend's code", UiText.T("Copy a friend's mod list code first (it starts with OSMODS1:), then choose Paste a friend's code."));
            return;
        }
        string path = Path.Combine(page.Service!.Root, "build", "work", "pasted-mod-list.txt");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, code);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            await Dialogs.Instance.TellAsync("Paste a friend's code", string.Format(UiText.T("Could not read the list: {0}"), e.Message));
            return;
        }
        await InstallListAsync(path);
    }

    /// <summary>The installed mods' list, saved to a file to send.</summary>
    [RelayCommand]
    async Task SaveList()
    {
        if (page.Installed().Count == 0) { await Dialogs.Instance.TellAsync("Share mods", UiText.T("No mods to share yet.")); return; }
        string? path = await Pickers.SaveAsync("Save the mod list", "opensmash-mods.json", "Mod list", "*.json");
        if (string.IsNullOrEmpty(path)) return;
        if (await page.ChangeAsync("Saving the mod list", ["export-list", path], refresh: false) is not { } result) return;
        await Dialogs.Instance.TellAsync("Mod list saved", string.Format(UiText.T("Saved: {0}"), path) + LocalNote(result));
    }

    /// <summary>A friend's list file: read, shown, and installed after a yes.</summary>
    [RelayCommand]
    async Task OpenList()
    {
        var files = await Pickers.FilesAsync("Open a friend's mod list", "Mod list", "*.json", "*.txt");
        if (files.Count == 0) return;
        await InstallListAsync(files[0]);
    }

    async Task InstallListAsync(string path)
    {
        if (await page.ChangeAsync("Reading the mod list", ["plan-list", path], refresh: false) is not { } plan) return;
        string[] install = ModsService.Names(plan, "install"), already = ModsService.Names(plan, "already"), missing = ModsService.Names(plan, "missing"),
                 update = ModsService.Names(plan, "update"), off = ModsService.Names(plan, "off");
        string notHere = missing.Length == 0 ? "" : "\n\n" + string.Format(UiText.T("Not on GameBanana (ask your friend for them): {0}"), string.Join(", ", missing));
        // (so the mods match your friend's: their version of a mod you have in another, a part they took out off)
        string changes = (update.Length == 0 ? "" : "\n\n" + string.Format(UiText.T("Your copy is swapped for your friend's version: {0}"), string.Join(", ", update)))
            + (off.Length == 0 ? "" : "\n\n" + string.Format(UiText.T("Turned off (your friend does not have these parts): {0}"), string.Join(", ", off)));
        if (install.Length == 0)
        {
            await Dialogs.Instance.TellAsync("Mod list", (already.Length > 0
                ? string.Format(UiText.T("All {0} of its GameBanana mods are here already."), already.Length)
                : UiText.T("This list has no mods to install.")) + changes + notHere);
            if (already.Length == 0) return;
        }
        else if (!await Dialogs.Instance.ConfirmAsync("Install the mod list?",
                     string.Format(UiText.T(install.Length == 1 ? "Download {0} mod from GameBanana?" : "Download {0} mods from GameBanana?"), install.Length)
                     + (already.Length == 0 ? "" : " " + string.Format(UiText.T(already.Length == 1 ? "{0} is already here." : "{0} are already here."), already.Length))
                     + "\n\n" + UiText.T("Your mods are turned on or off, and put in order, as the list has them.") + changes + notHere,
                     "Download and install"))
            return;
        if (await page.ChangeAsync("Installing the mod list", ["import-list", path], installs: true) is not { } result) return;
        string[] failed = ModsService.Names(result, "failed"), left = ModsService.Names(result, "missing"),
                 updated = ModsService.Names(result, "updated"), newer = ModsService.Names(result, "newer");
        await Dialogs.Instance.TellAsync("Mod list installed",
            string.Format(UiText.T("{0} installed, {1} already here."), install.Length - failed.Length, ModsService.Names(result, "already").Length)
            + (updated.Length == 0 ? "" : "\n\n" + string.Format(UiText.T("Swapped for your friend's version: {0}"), string.Join(", ", updated)))
            + (newer.Length == 0 ? "" : "\n\n" + string.Format(UiText.T("Your friend's file is no longer on GameBanana, so the newest one was installed: {0}"), string.Join(", ", newer)))
            + (failed.Length == 0 ? "" : "\n\n" + string.Format(UiText.T("Did not download (try again later): {0}"), string.Join(", ", failed)))
            + (left.Length == 0 ? "" : "\n\n" + string.Format(UiText.T("Not on GameBanana (ask your friend for them): {0}"), string.Join(", ", left))));
    }

    // (the mods a friend's launcher cannot download: said when the list goes out, so it is no surprise on the other side)
    static string LocalNote(System.Text.Json.JsonElement result)
    {
        var local = ModsService.Names(result, "local");
        return local.Length == 0 ? "" : "\n\n" + string.Format(UiText.T("Not from GameBanana, so a friend has to get these another way: {0}"), string.Join(", ", local));
    }
}
