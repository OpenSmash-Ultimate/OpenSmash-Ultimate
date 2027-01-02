// SPDX-License-Identifier: GPL-3.0-or-later
using System.Runtime.ExceptionServices;
using System.Text.RegularExpressions;
using OpenSmash.Core;
using OpenSmash.Launcher;
namespace OpenSmash;

// The game's build after an update, as today's Windows launcher does it (OpenSmash.Launcher/LauncherForm.cs): what the build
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

    /// <summary>the folder the last build used, as tools/build_game.py wrote it down; "" for none</summary>
    static string LastFolder(Project p, string key)
    {
        try { return File.ReadLines(p.PathIn("dump", "build_folders.txt")).LastOrDefault(l => l.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..].Trim() ?? ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    async Task BuildAfterUpdate(Project p)
    {
        var more = new List<string>(); string asks = "1"; var vulkan = new VulkanPart();
        for (int ask = 0; ; ask++)
        {
            string need = ""; ExceptionDispatchInfo stopped;
            var command = p.Platform != DesktopPlatform.Windows ? Commands.BuildAfterUpdate(p, more) : new Command("powershell.exe", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", p.Installer, "-BuildAfterUpdate", .. more], p.Root)
                { Environment = new Dictionary<string, string> { ["OPENSMASH_ASKS_LICENSE"] = asks } };
            try
            {
                if (_activeUpdateJobId is int uId) { ProgressStep(uId, canCancel: true); lock (_progressGate) _jobCancels[uId] = StopBuildFromProgress; }
                await RunUpdateStep(command, "update_game_build.log", BuildStoppable(), line => { need = BuildNeeds(line) ?? need; vulkan.Line(p, line); });
                Avalonia.Threading.Dispatcher.UIThread.Post(() => Surface.SayNoVulkan(vulkan)); return;
            }
            catch (InvalidOperationException error) when (ask < 3 && need != "" && !_closeAfterBuild && !_buildCancelledByUser) { stopped = ExceptionDispatchInfo.Capture(error); }
            finally { if (_buildCancelledByUser && !_closeAfterBuild) _userStoppedBuild = true; if (_activeUpdateJobId is int uId) { ProgressStep(uId, canCancel: false); lock (_progressGate) _jobCancels.Remove(uId); } BuildStoppableDone(); }
            ProgressRestart(_activeUpdateJobId, "missing " + need);
            if (need == "license")
            {   // (asked once: with a no the game is built with the compiler that is here, and the build says so)
                if (await AskSource("Microsoft license terms", UiLocale.Format("This update needs a newer compiler, and with it Microsoft's C runtime and Windows SDK (about 570 MB, from Microsoft). Accept their license terms?\n\n{0}\n\nWithout it the old compiler builds the game, and mods may stop working.", "https://go.microsoft.com/fwlink/?LinkId=2327714"), "Accept", "Decline")) more.Add("-AcceptLicense");
                asks = "0"; continue;
            }
            bool keys = need == "keys";
            string last = LastFolder(p, need);
            string? folder = await AskSource(keys ? "Your keys" : "Your game files", UiLocale.Text(keys ? "The update needs the folder with your keys, and the one used last time is gone. Choose it now?" : "The update needs the folder with your game files, and the one used last time is gone. Choose it now?") + (last != "" ? "\n\n" + last : ""), "Choose folder", "Cancel")
                ? await PickFolder(keys ? "Choose the folder with your keys" : "Choose the folder with your game files", keys ? "Keys" : "Game files", file: keys ? "prod.keys" : GameFileNames, found: keys ? "prod.keys found" : "Game files found", places: keys ? KeyPlaces() : []) : null;
            if (_closed) stopped.Throw();
            // (a no is no fault of the build's: said in its own words, and asked again at the next opening. 0.6.5 showed "Nobody can answer here")
            if (folder == null) throw new OperationCanceledException(UiLocale.Text(keys ? "The game cannot be built without the folder with your keys." : "The game cannot be built without the folder with your game files."));
            string named = p.Platform != DesktopPlatform.Windows ? keys ? "--keys" : "--game" : keys ? "-Keys" : "-Game";
            if (more.IndexOf(named) is >= 0 and var at) more[at + 1] = folder; else more.AddRange([named, folder]);   // (PowerShell takes a name once)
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

    // The 14 GB copy of the game's data an older version made ("Save disk space"; tools/free_copy.py, OpenSmash.Core CopyCleanup.cs): looked
    // at once the shaders are ready and nothing else runs, on every system. It waits while a game runs, and is ended before a start, a
    // build or a change of the mods: whatever it was at, the game reads its data, and the next run goes on.
    CancellationTokenSource? _free; Task _freeing = Task.CompletedTask; bool _freeTried, _freeSaid; string _freeRoot = "";
    void FreeTheCopy()
    {
        if (_closed || _project is not { } p || _playPreflight || _arenaStarting || _checkingChanges || _updateBusy || Surface.StartingGame || Surface.RoomGameRunning) return;
        if (_freeRoot != p.Root) { _freeRoot = p.Root; _freeTried = _freeSaid = false; }
        if (!_freeSaid && !Surface.HasPrompt && _free == null)
        {   // (said once the launcher has nothing else to say: a launcher closed before it says it the next time)
            _freeSaid = true;
            if (CopyCleanup.TellNow(p.Root, OpenSmash.Launcher.UiLocale.Text) is { Length: > 0 } text) { Surface.Alert(CopyCleanup.DoneTitle, text); return; }
        }
        if (_freeTried || _free != null || _store != null || _arena is { } ranked && (!_arenaFollows || ranked.Busy)) return;   // (SSBU Arena's own update of this opening first)
        _freeTried = true;
        if (!CopyCleanup.Wanted(p.Root)) return;
        _free = new(); _freeing = Run(_free);
        async Task Run(CancellationTokenSource stop)
        {
            var arguments = new List<string> { p.PathIn("tools", CopyCleanup.Tool) }; string last = "";
            if (_arenaRoot == p.Root && _arena?.State.InstallDir is { Length: > 0 } arena) arguments.AddRange(["--arena", arena]);
            try { await ProcessRunner.Run(new Command(p.Python, arguments, p.Root), line => { if (line.StartsWith('{')) last = line; }, stop.Token, logPath: p.PathIn("build", "logs", "free_copy.log")); }
            catch (Exception e) when (e is OperationCanceledException or InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
            finally { if (_free == stop) _free = null; stop.Dispose(); }
            if (last != "") Updater.Log(p.Root, "the old copy of the game's data: " + last);
            if (CopyCleanup.Parse(last).State == "done") _freeSaid = false;
            if (!_closed) Surface.ReadSaveRow();
        }
    }
    void SaveDiskTurned(bool on) { _freeTried = false; if (!on) _ = EndFreeing(); }
    async Task EndFreeing()
    {
        if (_free is not { } stop) return;
        await stop.CancelAsync(); await Task.WhenAny(_freeing, Task.Delay(10_000));
        _freeTried = false;
    }

    /// <summary>before anything that builds, links or moves the files it may hold; it is taken up again after it</summary>
    async Task EndStoring()
    {
        await EndFreeing();
        if (_store is { } stop) { await stop.CancelAsync(); await Task.WhenAny(_storing, Task.Delay(10_000)); }
        _storeTried = false;
    }
}
