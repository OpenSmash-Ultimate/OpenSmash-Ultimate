// SPDX-License-Identifier: GPL-3.0-or-later
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using OpenSmash.Core;
using OpenSmash.Launcher;
namespace OpenSmash;

// (Windows) The game's build after an update, as today's Windows launcher does it (OpenSmash.Launcher/LauncherForm.cs): what the build
// stops for is asked here and it runs again with the answer, and what a slow disk left to be stored compressed is stored later.
public sealed partial class MainWindow
{
    /// <summary>what the build stopped for: "keys" or "game" (the folder used last time can no longer be read, tools/build_game.py
    /// need_folder), "license" (the update's newer compiler needs Microsoft's terms accepted, build_with_newer), or null</summary>
    internal static string? BuildNeeds(string line)
    {
        line = line.Trim();
        return line == "__OPENSMASH_NEED_LICENSE__" ? "license" : Regex.Match(line, "^__OPENSMASH_NEED_FOLDER__ (game|keys)$") is { Success: true } m ? m.Groups[1].Value : null;
    }

    async Task BuildAfterUpdate(Project p)
    {
        var more = new List<string>(); string asks = "1"; var vulkan = new VulkanPart();
        for (int ask = 0; ; ask++)
        {
            string need = ""; ExceptionDispatchInfo stopped;
            var command = new Command("powershell.exe", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", p.Installer, "-BuildAfterUpdate", .. more], p.Root)
                { Environment = new Dictionary<string, string> { ["OPENSMASH_ASKS_LICENSE"] = asks } };
            try { await RunUpdateStep(command, "update_game_build.log", BuildStoppable(), line => { need = BuildNeeds(line) ?? need; vulkan.Line(p, line); }); Avalonia.Threading.Dispatcher.UIThread.Post(() => Surface.SayNoVulkan(vulkan)); return; }
            catch (InvalidOperationException error) when (ask < 3 && need != "" && !_closeAfterBuild) { stopped = ExceptionDispatchInfo.Capture(error); }
            finally { BuildStoppableDone(); }
            if (need == "license")
            {   // (asked once: with a no the game is built with the compiler that is here, and the build says so)
                if (await AskSource("Microsoft license terms", UiLocale.Format("This update needs a newer compiler, and with it Microsoft's C runtime and Windows SDK (about 570 MB, from Microsoft). Accept their license terms?\n\n{0}\n\nWithout it the old compiler builds the game, and mods may stop working.", "https://go.microsoft.com/fwlink/?LinkId=2327714"), "Accept", "Decline")) more.Add("-AcceptLicense");
                asks = "0"; continue;
            }
            bool keys = need == "keys";
            string? folder = await AskSource(keys ? "Your keys" : "Your game files", keys ? "The update needs the folder with your keys, and the one used last time is gone. Choose it now?" : "The update needs the folder with your game files, and the one used last time is gone. Choose it now?", "Choose folder", "Cancel")
                ? await PickFolder(keys ? "Choose the folder with your keys" : "Choose the folder with your game files", keys ? "Keys" : "Game files", file: keys ? "prod.keys" : GameFileNames, found: keys ? "prod.keys found" : "Game files found", places: keys ? KeyPlaces() : []) : null;
            if (folder == null || _closed) stopped.Throw();
            more.AddRange([keys ? "-Keys" : "-Game", folder!]);
        }
    }

    // What a build on a slow disk left to be stored compressed ("Save disk space"; tools/compact.py LATER): once the shaders are ready, in
    // the background, paused by itself while the game runs, stopped for a build and with the launcher. The next start goes on with it.
    CancellationTokenSource? _store; Task _storing = Task.CompletedTask; bool _storeTried;
    void StoreTheRest()
    {
        if (_storeTried || _closed || _project is not { Platform: DesktopPlatform.Windows } p || !File.Exists(p.PathIn("build", "compact_later.txt"))) return;
        _storeTried = true; _store = new(); _storing = Run(_store);
        async Task Run(CancellationTokenSource stop)
        {
            try { await ProcessRunner.Run(new Command(p.Python, [p.PathIn("tools", "compact.py"), "--setting", "--later"], p.Root), _ => { }, stop.Token, logPath: p.PathIn("build", "logs", "compact_later.log")); }
            catch (Exception e) when (e is OperationCanceledException or InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { }
            finally { if (_store == stop) _store = null; stop.Dispose(); }
        }
    }
    /// <summary>before anything that builds, links or moves the files it may hold; it is taken up again after it</summary>
    async Task EndStoring()
    {
        if (_store is { } stop) { await stop.CancelAsync(); await Task.WhenAny(_storing, Task.Delay(10_000)); }
        _storeTried = false;
    }
}
