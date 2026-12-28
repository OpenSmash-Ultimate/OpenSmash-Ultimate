using System.Text.Json;

namespace OpenSmash;

// Settings > Ultrawide main menu (Visuals/UltrawideMenu.cs): tools/os_mods.py ultrawide-menu makes the menu's mod and turns it on.
public sealed partial class MainWindow
{
    async Task UltrawideMenu(string choice)
    {
        if (Surface.OperationRunning || Surface.ModsRunning || _playPreflight || _checkingChanges) { Surface.UltrawideMenuShown(); Surface.Alert("One moment", "Wait for the current job to finish."); return; }
        Surface.SetOperationLabel("Preparing mods"); Surface.OperationRunning = true; Surface.InvalidateVisual();
        bool missing = false; string why = "";
        try
        {
            var result = ModResult(await Python("os_mods.py", "ultrawide-menu", choice));
            missing = result.TryGetProperty("missing", out var none) && none.ValueKind == JsonValueKind.True;
            await RefreshMods();
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or JsonException or System.ComponentModel.Win32Exception) { why = FetchError(error.Message); }
        finally { Surface.OperationRunning = false; Surface.UltrawideMenuShown(); }
        if (_closed) return;
        if (why.Length > 0) Surface.Alert("The ultrawide main menu wasn't made", why);
        else if (missing)
            Surface.Confirm("Dark Transparent Menu isn't installed", "Install it first (by Omegah, on GameBanana), then choose this again: OpenSmash makes the ultrawide version from your copy.",
                () => Surface.OpenOrSay("https://gamebanana.com/search?_sSearchString=Dark%20Transparent%20Menu&_idGameRow=6498"), "Open GameBanana", "Close", main: true);
    }
}
