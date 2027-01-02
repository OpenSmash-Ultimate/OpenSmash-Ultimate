using OpenSmash.Core;
using OpenSmash.Launcher;
using Avalonia;
using Avalonia.Controls;

namespace OpenSmash;

// A start of OpenSmash's game from the press of Play to the launcher's return. The starting screen (Visuals/GameStart.cs
// PaintStarting) comes with the press, not after the checks, and goes while something asks or a build of minutes runs. It can
// be stopped until the game's window is there. Then this window hides, and comes back as it was.
public sealed partial class MainWindow
{
    CancellationTokenSource? _startStop;
    bool _closeAfterStart;
    Task? _onlineFiles;
    /// <summary>how long a start waits for the internet once all else is done</summary>
    static readonly TimeSpan NetworkPatience = TimeSpan.FromSeconds(1.5);

    async Task Play()
    {
        if (Surface.RoomGameRunning) { Surface.Navigate("rooms"); return; }   // rooms: the room session owns the game
        var p = RequireProject();
        if (Surface.GameRunning || Surface.IsInstalling || Surface.ModsRunning || Surface.OperationRunning && _ownModsBack is not { IsCompleted: false }) return;
        if (_playPreflight || _checkingChanges || Surface.HasPrompt || ArenaInTheWay()) return;
        if (GameMissing(p)) return;
        if (Surface.RoomMode && !Surface.HdrLaunch && Surface.PrivatePlay == null) { Surface.PlayRoom(); return; }   // (Online mode's Yuzu room: the room page connects and starts the game, RoomsArtwork.cs)
        using var stop = _startStop = new CancellationTokenSource();
        _playPreflight = true; Surface.StartStopping = false; Surface.StartingGame = true;
        Surface.FinishOpening();   // (the account, whose ticket the game takes along)
        bool go = false;
        try
        {
            await EndFreeing();   // (its test start is a game too: MainWindow.UpdateBuild.cs)
            if (await Task.Run(() => CompleteSave.GameRunning(p.Root)))
            { Surface.Alert("The game is already open", "Close it first, then press Play again."); return; }
            if (_ownModsBack is { IsCompleted: false } back) await back;   // (pressed right after a game with a preset: MainWindow.Presets.cs)
            if (stop.IsCancellationRequested || !await PrepareExternalChanges(forPlay: true)) return;
            if (stop.IsCancellationRequested || !Surface.ValidateSettingsForPlay()) return;
            if (Surface.OnOfficialServers && Surface.PrivatePlay == null)
            {
                bool isPublicOfficial = Surface.GetSetting("lobby") == OpenSmash.Core.OnlineSettings.Official;
                if (isPublicOfficial && (stop.IsCancellationRequested || !await OpenSmashBenchGate(p))) return;
                if (!_playOfflineOnce)
                {
                    if (stop.IsCancellationRequested || !await RoomsAnswered(p.Root)) return;
                    if (_roomsJustAsked) { _roomsJustAsked = false; ArenaShareOne("rooms_relay"); }   // (SSBU Arena's too)
                }
            }
            if (stop.IsCancellationRequested || !await ShadersLetPlay()) return;   // (MainWindow.ShaderGate.cs)
            if (stop.IsCancellationRequested || !await GameSourceReady(p)) return;   // (the game's own file, moved: MainWindow.GameSource.cs)
            if (!await SomethingToPlayWith(p) || stop.IsCancellationRequested) return;
            if (_closed || await CheckStaleGame(p)) return;   // (v0.5.5: a game not rebuilt after an update said first; Play again starts it as it is)
            go = !stop.IsCancellationRequested && !_closed;
        }
        finally { _playPreflight = false; if (!go) { StartEnded(); await OwnModsHome(); } }   // (a preset may have been switched to already)
        if (!go) return;
        Surface.StartingGame = true; Surface.GameRunning = true; Surface.InvalidateVisual();
        bool opened = false;
        try
        {
            // (the internet holds no start back. The lobby ticket and Discord's files, #394: OnlineFiles.cs, are asked for beside the
            // mods, and what takes longer than NetworkPatience more comes too late for this start: the game looks for its ticket
            // again while it runs, and the files are there next time)
            if (_onlineFiles is not { IsCompleted: false }) _onlineFiles = EnsureOnlineFiles();
            // (v0.5.0: the account's lobby ticket for the official lobbies, renewed while the game runs; MainWindow.Account.cs)
            bool ticketThere = LobbyBoard.StoredTicket(p.Root) != null;
            var pass = AccountPassForGame(p.Root);
            // (0.6.4: a plugin put in by hand needs no mod: Vanilla takes it off the game's list, the next start with mods puts it back - tools/skyline.py write_list)
            bool hasMods = Directory.Exists(p.PathIn("mods")) && File.Exists(p.PathIn("mods", "mods.json"));
            if (!Surface.HdrLaunch && (hasMods || File.Exists(p.PathIn("dump", "skyline", Surface.LaunchMode == "vanilla" ? "plugins_all.txt" : "plugins_vanilla.txt")))) await ModCommand(Surface.LaunchMode == "vanilla" ? "vanilla" : "apply", refresh: false);
            stop.Token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(p.PathIn("build"));
            await Task.WhenAny(ticketThere ? _onlineFiles : Task.WhenAll(_onlineFiles, pass), Task.Delay(NetworkPatience, stop.Token));
            stop.Token.ThrowIfCancellationRequested();
            string log = await Task.Run(() => GameLog(p));   // (a long game writes a long log, and this copies it)
            stop.Token.ThrowIfCancellationRequested();   // (Stop pressed while it was copied)
            var ticket = pass.IsCompletedSuccessfully ? pass.Result : AccountPassLater(p.Root);
            async Task KeepTicket() { await pass; if (Surface.GameRunning) AccountGameStarted(); }
            PresenceStop();   // (the game's own Rich Presence takes over; MainWindow.Discord.cs)
            int exit; int? pid = null;
            DateTime started = DateTime.UtcNow;
            if (!StartedGameStops(p)) Surface.StartCanStop = false;
            if (OperatingSystem.IsLinux()) PowerSession.BeforeGame();
            Surface.GivePads();   // (Visuals/PadMenu.cs)
            try
            {
                exit = await GameLaunch.Monitor(Commands.Play(p, true) with { Environment = WithBenchOffline(WithShaderWord(WithHdr(WithPrivatePlay(ticket)))) }, log,
                    () => { opened = true; Surface.GameOpened(); _ = KeepTicket(); _ = HideForGame(); },
                    nativeLog: p.Platform == DesktopPlatform.MacOS ? p.PathIn("build", "play.log") : null, Surface.StartCanStop ? stop.Token : default, LooksForUnseen(p), id => pid = id);
            }
            finally { _playOfflineOnce = false; AccountGameEnded(p.Root); }
            if (_unseenEnded) exit = 0;   // (MainWindow.Unseen.cs: the player ended it, that is no crash)
            string said = p.Platform == DesktopPlatform.MacOS ? p.PathIn("build", "play.log") : log;
            // (v0.5.5: the report the game wrote, or one made from its exit code when it crashed without one; MainWindow.Account.cs)
            _ = AccountCrashReport(p.Root, started, exit, said, OperatingSystem.IsWindows() ? pid : null);
            // (a window this launcher did not see, in a game that ran for a minute, is no failed start)
            RestoreAfterGame(exit, said, p.PathIn("build"), opened || DateTime.UtcNow - started > TimeSpan.FromMinutes(1), started);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { ShowAfterGame(); }   // (the player stopped it)
        catch (Exception error)
        {
            string why = FetchError(error.Message);
            if (SmartAppControl.Blocked(error)) why = SmartAppControl.Advice;
            if (Antivirus.Blocked(error)) why = OpenSmash.Launcher.UiLocale.Format(Antivirus.Advice, "ssbu.exe");
            if (!_closed) Surface.ShowGameFailure(new("The game didn't start", why, ""), () => Surface.OpenOrSay(p.PathIn("build")), again: Surface.PrivatePlay == null);
            ShowAfterGame();
        }
        finally { Surface.GameRunning = false; StartEnded(); PresenceStart(); await OwnModsHome(); }
    }

    internal const string RoomsTitle = "Rooms are now direct", RoomsYes = "OK, play", RoomsRelayed = "Always use the relay",
        RoomsText = "In Local Wireless rooms and Battle Arenas, in OpenSmash and in SSBU Arena, your game connects straight to the other players when it can: less delay. The people you play with there can then see your internet (IP) address.\n\nWith \"Always use the relay\" everything goes through our servers and nobody gets your address.",
        RoomsSmall = "Quickplay and Ranked always use our servers. You can change this in Settings > Online.";
    internal static bool AsksAboutRooms = true;   // (tests: their stand-in games start unasked)
    bool _roomsJustAsked;
    /// <summary>Said once, before the first online start of OpenSmash or SSBU Arena: rooms are direct, and the others then see
    /// the address. Until there is an answer both games relay everything (runtime/net_relay.c; SSBU Arena's rooms_relay), and
    /// so they do when it cannot be saved: the start goes on. false: turned down (Back), nothing starts and it is asked again.</summary>
    async Task<bool> RoomsAnswered(string root)
    {
        if (!AsksAboutRooms || !IsVisible || Surface.RoomsAsked) return true;
        string answer = await Surface.RoomWarn(RoomsTitle, RoomsText, RoomsYes, RoomsRelayed, RoomsSmall, main: true);
        if (answer == "no" || _closed) return false;
        _roomsJustAsked = Surface.AnswerRooms(relay: answer != "yes");
        if (!_roomsJustAsked) Updater.Log(root, "direct rooms: the answer could not be saved, everything stays on the relay");
        return true;
    }

    internal static bool AsksForController = true;   // (tests: a machine without one starts its stand-in games unasked)
    /// <summary>The keyboard plays for nobody until it is given a player (runtime/hle_pad.c), so without a controller the game
    /// would open and answer to nothing. Asked until one of the two is chosen; "Start anyway" is remembered.</summary>
    async Task<bool> SomethingToPlayWith(Project p)
    {
        string quiet = p.ConfigFile("no_controller_ok.txt");
        if (!AsksForController || !IsVisible || !Surface.NothingToPlayWith || File.Exists(quiet)) return true;
        string answer = await Surface.RoomWarn("No controller connected", "Connect one now, or play as player 1 with the keyboard.", "Use the keyboard", "Start anyway", "Its keys are in Settings > Controls.", main: true);
        if (answer == "no" || _closed) return false;
        if (answer == "yes") Surface.ChangeSetting("keyboard_player", "1");
        else try { Directory.CreateDirectory(Path.GetDirectoryName(quiet)!); File.WriteAllText(quiet, ""); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // (asked again next time)
        return !Surface.HasPrompt;   // (it could not be saved)
    }

    // The file the game's words go to. On Windows build/play.log, as the Windows launcher writes it: the game's own Esc menu opens it,
    // and the crash, setup and shader tools read the last game there. Elsewhere the script that starts the game writes play.log
    // itself (tools/linux/bundle/run.sh, tools/mac/launch.sh), and this launcher keeps its own copy beside it.
    // The game before is kept as play.prev.log: a player who starts again before sending it still has it.
    internal static string GameLog(Project p)
    {
        string log = p.PathIn("build", "play.log");
        try { if (new FileInfo(log) is { Exists: true, Length: > 0 }) File.Copy(log, p.PathIn("build", "play.prev.log"), true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // (a start is not held up by it)
        return p.Platform == DesktopPlatform.Windows ? log : p.PathIn("build", "opensmash-play.log");
    }

    void StartEnded()
    {
        _playOfflineOnce = false;
        _startStop = null; Surface.UnseenOver(); Surface.GameUnseen = false; Surface.TakePadsBack(); Surface.StartingGame = false; Surface.StartStopping = false; Surface.StartCanStop = true; Surface.InvalidateVisual();
        if (_closeAfterStart && !_closed) { _closeAfterStart = false; Close(); }
    }

    /// <summary>Cancel on the starting screen (or Esc): nothing more is prepared, and a game that has no window yet is ended</summary>
    void StopStart()
    {
        _playQueued = "";
        if (_arenaStarting) { ArenaStopStart(); return; }   // (Ranked: MainWindow.Arena.cs)
        if (_startStop is not { } stop) { if (!_playPreflight) Surface.StartingGame = false; return; }
        if (!Surface.StartCanStop || stop.IsCancellationRequested) return;
        Surface.StartStopping = true; stop.Cancel();
        Surface.CancelChangePrompt();   // (closing under a question)
    }

    // The start's own processes are this launcher's children, and end with it. Not the game macOS' `open` starts, nor one in a container.
    static bool StartedGameStops(Project p) => p.Platform == DesktopPlatform.Windows || p.Platform == DesktopPlatform.Linux && !File.Exists(p.PathIn("build", "container.txt"));

    /// <summary>work that takes minutes in the middle of a start (a build): the starting screen makes way for the page and the
    /// job's own strip, and comes back after it</summary>
    async Task InTheOpen(Func<Task> work)
    {
        bool was = Surface.StartingGame; Surface.StartingGame = false;
        try { await work(); }
        finally { Surface.StartingGame = was && !_closed && _startStop is not { IsCancellationRequested: true }; }
    }

    /// <summary>what the game is made of is not there: said, true</summary>
    bool GameMissing(Project p)
    {
        if (GameFiles.Look(p) is not { } missing) return false;
        if (missing.Away) Surface.Alert("Game files not found", AwayText(missing.Path));
        else Surface.Confirm("Game files are missing", UiLocale.Format("This file is missing: {0}", Path.GetRelativePath(p.Root, missing.Path)) + "\n" + UiLocale.Text("Setup can put it back."), () => Surface.Navigate("setup"), "Open setup", "Close");
        return true;
    }
    static string AwayText(string path) => UiLocale.Format("They should be at {0}. If that is on another drive, connect it and try again.", path);

    // ---- the window, out of the way while a game runs (SSBU Arena's too: MainWindow.Arena.cs)

    WindowState? _stateBefore; PixelPoint _placeBefore;

    async Task HideForGame()
    {
        await Task.Delay(300);   // (the ring is seen closing under the game's own window as it opens)
        await HideWhile(() => Surface.GameRunning);
    }
    async Task HideWhile(Func<bool> game)
    {
        if (!game() || _closed) return;
        await Surface.LetGoOfCard();
        if (game() && !_closed) HideWindow(); else Surface.BackInSight();   // (over in that moment)
    }
    void HideWindow()
    {
        if (!IsVisible) return;
        (_stateBefore, _placeBefore) = (WindowState, Position);
        Hide(); Surface.RestBehindGame();   // (Visuals/BehindGame.cs)
        WatchFront();   // (MainWindow.Front.cs)
    }

    /// <summary>back as it was before the game: as large, and where it stood</summary>
    void ShowAfterGame()
    {
        if (_closed) return;
        var (state, hidden) = (_stateBefore ?? WindowState, _stateBefore != null); _stateBefore = null;
        bool minimized = state == WindowState.Minimized, free = FrontIsFree();
        if (minimized) state = _stateToKeep;   // (as large as it was before that: MainWindow.Size.cs)
        Surface.BackInSight(); Show();
        if (WindowState != state) WindowState = state;
        // (Windows puts a minimized window at -32000, -32000: that is no place to come back to)
        if (hidden && !minimized && state == WindowState.Normal && Position != _placeBefore) Position = _placeBefore;
        ScreensChanged(); StayInReach();   // (the screen it stood on may have gone during the game)
        ComeToFront(free); Surface.Focus(); Surface.InvalidateVisual();   // (a hidden window forgets what had the keys)
    }

    void RestoreAfterGame(int exit, string log, string logsDirectory, bool opened, DateTime started)
    {
        Surface.UnseenOver();   // (over by itself while it was asked about: MainWindow.Unseen.cs)
        Surface.GameRunning = false; Surface.StartingGame = false;
        // (v0.5.5) a game that could not use its game library, or wrote nothing: reported, its code in the message
        string line = exit != 0 ? ReportGameStart(_project?.Root, exit, log) : "";
        if (!_closed && GameExitReport.Describe(exit, log, opened) is { } end)
        {
            if (line.Length > 0) end = end with { Small = (end.Small + "\n" + line).Trim() };
            // (a crash in a mod's plugin: which mod, and its switch. OpenSmash.Core CrashBlame.cs)
            var hint = _project == null ? (null, null) : CrashBlame.Hint(_project.Root, started);
            string? mod = hint.Mod != null && Surface.ModIsOn(hint.Mod) ? hint.Mod : null;
            if (hint.Text != null) { end = end with { Body = hint.Text }; Updater.Log(_project!.Root, "crash: " + hint.Text); }
            // (a preset was played: its list is what the mod was on by, not the player's own switches)
            string? preset = mod == null ? null : Surface.PresetPlayedWith(mod);
            Surface.ShowGameFailure(end, () => Surface.OpenOrSay(logsDirectory), mod == null ? null : preset != null ? () => TakeOutAfterCrash(preset, mod) : () => _ = TurnOffAfterCrash(mod),
                again: Surface.PrivatePlay == null, preset != null ? "Take out of preset" : "Turn off the mod");
        }
        ShowAfterGame();
    }

    async Task TurnOffAfterCrash(string mod)
    {
        try { await OwnModsBack(); await ModCommand("disable", [mod]); }
        catch (Exception error) when (error is InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { Surface.Alert("Could not switch mods", FetchError(error.Message)); }
    }
}
