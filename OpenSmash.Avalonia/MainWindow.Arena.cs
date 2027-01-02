// SSBU Arena, the ranked 1v1 game of the same account (Windows only): installed, updated and started from the Play page's Ranked
// card through OpenSmash.Core.Arena.ArenaHandoff (SSBU-Arena.exe without its window), as the Windows launcher's
// LauncherForm.Arena.cs. While its game runs this window is hidden but the launcher runs on: it renews the game's lobby ticket
// (one of its own, never the OpenSmash game's) and comes back when the game closes. The two games never run together.
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using OpenSmash.Core;
using OpenSmash.Core.Arena;
using OpenSmash.Launcher;
using OpenSmash.Visuals;

namespace OpenSmash;

public sealed partial class MainWindow
{
    ArenaHandoff? _arena;
    string? _arenaRoot;
    DateTime _arenaLookedAt = DateTime.MinValue;
    bool _arenaHidden;        // (this window hidden while SSBU Arena's game runs)
    bool _arenaLastOffline;   // (the last Play: Retry plays the same way)
    bool _arenaStarting;      // (Play was pressed, SSBU Arena's settings are read before its start)
    bool _arenaStop;          // (stopped before SSBU Arena was asked to start)
    bool _arenaOpened;        // (SSBU Arena's update of this opening: begun, or there is none)
    string? _arenaSynced;     // (the revision of SSBU Arena's settings that has OpenSmash's values, null: not looked at)

    /// <summary>the hand-off of the project in root (made again when the project changes)</summary>
    void ArenaInit(string root)
    {
        if (!Surface.ArenaSupported || !ClassicSurface.CompetitiveOn || _arenaRoot == root) return;
        // (OPENSMASH_ARENA_INSTALL_PATH_FILE: another install_path.txt than SSBU Arena's own, for a test install)
        string? pathFile = Environment.GetEnvironmentVariable("OPENSMASH_ARENA_INSTALL_PATH_FILE");
        ArenaAttach(root, new ArenaHandoff(root, new ArenaOptions { InstallPathFile = string.IsNullOrWhiteSpace(pathFile) ? null : pathFile.Trim(),
            Python = OperatingSystem.IsWindows() ? null : new Project(root, Project.CurrentPlatform).Python }));
        _ = ArenaAtOpening();
    }

    async Task ArenaAtOpening()
    {
        await ArenaLook(force: true, release: true);
        await ArenaForcedUpdate();
        _arenaFollows = true; ArenaShadersFollow();
    }

    bool _arenaFollows;       // (the opening's own update has had its turn)
    bool _arenaShadersStay;   // (stopped by hand, or ended without a word: not again by itself)

    /// <summary>shaders that have to be prepared are prepared by themselves: after an install or an update, for a new graphics driver, when they
    /// were deleted. Play is offered when they are ready</summary>
    internal void ArenaShadersFollow()
    {
        if (!_arenaFollows || _arenaShadersStay || _closed || _arena is not { Busy: false } arena || !arena.State.NeedsShaders) return;
        if (arena.State.Kind is not (ArenaStateKind.Ready or ArenaStateKind.UpdateAvailable) || arena.State.GameRunning || arena.State.SetupRunning) return;
        if (_arenaStarting || _openingHolds || _updateFirst || _updateBegins || Surface.ArenaBlocked != "" || Surface.Arena.PlayBusy) return;
        if (_arenaRoot != null) Updater.Log(_arenaRoot, "SSBU Arena: its shaders are prepared before Play");
        _ = ArenaPrepareShaders();
    }

    async Task ArenaPrepareShaders()
    {
        _arenaShadersStay = true;
        ArenaState? end = null;
        await ArenaRun(async () => end = await _arena!.RunActionAsync(ArenaCard.PrepareShaders));
        if (end is { Kind: not ArenaStateKind.Error, Cancelled: false }) _arenaShadersStay = false;
    }

    /// <summary>(0.6.4) the forced update at the launcher's opening is SSBU Arena's too: it begins by itself, once for each opening, after
    /// OpenSmash's own (which restarts the launcher and could not go in during SSBU Arena's). The card shows it and Cancel stops it. When it
    /// fails the installed game is still there and plays offline. OPENSMASH_UPDATE=off, OPENSMASH_FORCED_UPDATE=0: not by itself.</summary>
    internal async Task ArenaForcedUpdate()
    {
        if (_arenaOpened || _arena == null) return;
        _arenaOpened = true;
        if (!ForcedUpdateAtBoot("available", true)) return;
        while (!_closed && (_openingHolds || _updateFirst || _updateBegins || Surface.OperationRunning || Surface.GameRunning)) await Task.Delay(100);
        if (_closed || _arena is not { Busy: false } arena || _arenaStarting || Surface.Arena.PlayBusy || !arena.State.UpdateToBegin) return;
        if (_arenaRoot != null) Updater.Log(_arenaRoot, "SSBU Arena: its update begins by itself (" + arena.State + ")");
        await ArenaUpdate();
    }

    internal void ArenaAttach(string root, ArenaHandoff arena)
    {
        _arena?.Dispose();
        _arenaRoot = root;
        _arena = arena;
        Surface.ReplayLog = said => Updater.Log(root, said);
        _arenaSynced = null;
        _arenaRead = null; _arenaUnsent.Clear(); Surface.ArenaRowsRead(null);
        Surface.ArenaSharedChanged -= ArenaShareOne; Surface.ArenaSharedChanged += ArenaShareOne;
        Surface.ArenaRowChanged -= ArenaRowChanged; Surface.ArenaRowChanged += ArenaRowChanged;
        arena.Log = s => Updater.Log(root, s);
        arena.StateChanged += (_, s) => { if (_arena == arena && !_closed) ArenaShow(s); };   // (on the UI thread, where it was made)
        ArenaShow(arena.State);
    }

    /// <summary>the install looked at again (about a second: at most every 30 s unless forced); release: GitHub is asked for the latest
    /// one now, not only once an hour</summary>
    async Task ArenaLook(bool force = false, bool release = false)
    {
        _ = MatchesRefresh(); _ = RankedMineRefresh();   // (the player's rank beside Play: RankCard.cs; each sees to it that it doesn't ask too often, nor on a page without it)
        if (_arena == null || _arena.Busy) return;
        if (!force && SteadyClock.UtcNow - _arenaLookedAt < TimeSpan.FromSeconds(30)) return;
        _arenaLookedAt = SteadyClock.UtcNow;
        await ArenaRun(() => _arena.RefreshAsync(forceRelease: release));
        ArenaShadersFollow();
    }

    void ArenaShow(ArenaState s)
    {
        var view = Surface.Arena;
        var before = view.State;
        view.State = s;
        view.PlayBusy = _arena?.PlayBusy == true || s.Kind is ArenaStateKind.Starting or ArenaStateKind.Playing;
        // (what an install, an update or an action did; a cancelled one says nothing, the card's own line does)
        if (before.Kind == ArenaStateKind.Installing && s.Kind != ArenaStateKind.Installing)
            view.Note = s.Kind == ArenaStateKind.Error || s.Cancelled ? "" : UiLocale.Text(ArenaText.Result(before.Operation, s.Result));
        else if (before.Kind != s.Kind) view.Note = "";
        if (before.Kind == ArenaStateKind.Installing && s.Kind == ArenaStateKind.Ready && view.Note != "" && before.Operation?.StartsWith("action:") == true && Surface.CurrentView == "settings")
            Surface.Alert("SSBU Arena", view.Note);   // (Check, Reset: what came of it is said where it was asked for)
        Surface.ArenaSettingsUpdate();
        if (before.Kind != s.Kind || before.InstallDir != s.InstallDir) Surface.ReplaysLook();   // (a match may have been recorded)
        if (before.Kind == ArenaStateKind.Installing && s.Kind == ArenaStateKind.Error && Surface.CurrentView == "settings")
            Surface.Alert("SSBU Arena", UiLocale.Text(ArenaText.Error(s.ErrorName)));   // (asked for in Settings: its error said there too)
        _ = ArenaReadRows();
        bool game = s.Kind == ArenaStateKind.Playing && s.Play?.Exited != true;
        if (Surface.StartRanked && Surface.StartingGame && before.Kind == ArenaStateKind.Starting && s.Kind != ArenaStateKind.Starting)
        { if (game) Surface.GameOpened(); else Surface.StartingGame = false; }   // (what stopped it is on Ranked's page)
        // (the first start compiles the shaders, ten minutes: Ranked's page shows how far it is and the launcher can be used)
        else if (Surface.StartRanked && s.Kind == ArenaStateKind.Starting && !Surface.StartStopping)
        {
            bool shaders = s.Progress?.Phase == "shaders";
            if (shaders && s.Progress!.EtaSeconds > 60) Surface.StartingGame = false;
            else if (!shaders && !Surface.StartingGame && !Surface.HasPrompt) Surface.StartingGame = true;
        }
        ArenaHideForGame(game);
        if (s.Kind == ArenaStateKind.Installing && before.Kind == s.Kind) Surface.TellProgress(); else Surface.InvalidateVisual();
    }

    void ArenaHideForGame(bool game)
    {
        if (game == _arenaHidden) return;
        _arenaHidden = game;
        if (game) { PresenceStop(); if (Surface.StartRanked) _ = HideForArena(); else HideWindow(); return; }
        ShowAfterGame();   // (MainWindow.Play.cs)
        PresenceStart();
        _matchesPace.Old(); _ownPace.Old(); _ = MatchesRefresh(); _ = RankedMineRefresh();   // (what was just played counts)
    }

    async Task HideForArena()
    {
        await Task.Delay(300);   // (as HideForGame, MainWindow.Play.cs)
        await HideWhile(() => _arenaHidden);
    }

    /// <summary>the window closed: a start still under way is stopped (a running setup goes on, the next launcher follows it)</summary>
    void ArenaClosed()
    {
        if (_arena == null) return;
        if (Surface.Arena.State.Kind == ArenaStateKind.Starting) _arena.Cancel();
        _arena.Dispose();
    }

    /// <summary>SSBU Arena's game or a start of it is in the way of OpenSmash's game: said, true</summary>
    bool ArenaInTheWay()
    {
        if (_arena == null || !(Surface.Arena.PlayBusy || ArenaProcesses.ArenaGame(Surface.Arena.State))) return false;
        Surface.Alert("SSBU Arena is running", UiLocale.Text("Close SSBU Arena's game first."));
        return true;
    }

    /// <summary>an update of OpenSmash replaces files SSBU Arena's game and setup read: said, true while one of them runs</summary>
    bool ArenaHoldsUpdate()
    {
        if (_arena == null) return false;
        if (Surface.Arena.State.Kind != ArenaStateKind.Installing) return ArenaInTheWay();
        Surface.Alert("SSBU Arena", UiLocale.Text("SSBU Arena is being set up. Update OpenSmash when it has finished."));
        return true;
    }

    void ArenaNote(string text)
    {
        Surface.Arena.Note = UiLocale.Text(text);
        if (text != "" && Surface.CurrentView == "settings") Surface.Alert("SSBU Arena", Surface.Arena.Note);   // (the note is the Play page's)
        Surface.InvalidateVisual();
    }

    async Task ArenaRun(Func<Task> run)
    {
        try { await run(); }
        catch (Exception e) { if (_arenaRoot != null) Updater.Log(_arenaRoot, "SSBU Arena: " + e); ArenaNote(e.Message); }
        if (_arena != null) Surface.Arena.PlayBusy = _arena.PlayBusy;
        _ = ArenaReadRows();   // (what was changed in the game's own menu is on the settings page when the game has ended)
        Surface.InvalidateVisual();
    }

    internal async Task ArenaAction(string id)
    {
        if (_arena == null) return;
        var s = Surface.Arena.State;
        switch (id)
        {
            case "arena:look": await ArenaLook(); return;   // (the Play page was opened)
            case "arena:cancel": _arena.Cancel(); return;
            case "arena:logfolder":
                if (ArenaHandoff.LogsFolder(s.InstallDir) is { } logs) Surface.OpenOrSay(logs);
                return;
            case "arena:details": Surface.Alert("SSBU Arena", ArenaText.Details(s, UiLocale.Text)); return;
        }
        ArenaNote("");
        switch (id)
        {
            case "arena:install": case "arena:setup": await ArenaInstall(); break;
            case "arena:shaders": await ArenaPrepareShaders(); break;
            case "arena:folder": await ArenaChooseFolder(); break;
            case "arena:update": await ArenaUpdate(); break;
            case "arena:play": await ArenaPlay(offline: false); break;
            case "arena:offline": await ArenaPlay(offline: true); break;
            case "arena:origmenu": await ArenaPlay(_arenaLastOffline, originalMenu: true); break;
            case "arena:signin":
                await CommunityAction("community:signin");
                if (Surface.Community.Error != "") ArenaNote(Surface.Community.Error);
                break;
            case "arena:verify": Surface.Navigate("setup"); break;   // (its Check files; finished steps are skipped)
            case "arena:remove": await ArenaRemove(); break;
            case "arena:settings": Surface.OpenArenaSettings(); break;
            case "arena:benchmark": case "arena:do:benchmark": await ArenaSend(); await ArenaBenchmark(thenPlay: false); break;
            case var action when action.StartsWith("arena:do:"): await ArenaSend(); await ArenaFix(action[9..], thenPlay: false); break;
            case "arena:logs": await ArenaOpenPage("settings:help"); break;
            case "arena:fix": await ArenaFix(ArenaText.FixAction(s), thenPlay: s.Operation == "play"); break;
            case "arena:retry": await ArenaRetry(s.Operation ?? ""); break;
        }
    }

    /// <summary>the last operation again</summary>
    async Task ArenaRetry(string operation)
    {
        if (operation == "install") await ArenaInstall();
        else if (operation == "update") await ArenaUpdate();
        else if (operation == "play") await ArenaPlay(_arenaLastOffline);
        else if (operation.StartsWith("action:", StringComparison.Ordinal)) await ArenaFix(operation[7..], thenPlay: false);
        else await ArenaLook(force: true);
    }

    async Task ArenaChooseFolder()
    {
        if (await PickFolder(UiLocale.Text("Where SSBU Arena is installed (about 4 GB)"), "SSBU Arena") is { } folder) await ArenaInstall(folder);
    }

    async Task ArenaInstall(string? folder = null)
    {
        await ArenaRun(() => _arena!.InstallAsync(folder));
        ArenaDone();
    }

    /// <summary>an install, an update or a repair has ended: its shaders follow</summary>
    void ArenaDone()
    {
        if (_arena is not { State.Cancelled: false, State.Kind: not ArenaStateKind.Error }) return;
        _arenaShadersStay = false; ArenaShadersFollow();
    }

    async Task ArenaUpdate()
    {
        if (Surface.Arena.PlayBusy || ArenaProcesses.ArenaGame(Surface.Arena.State)) { ArenaNote("Close SSBU Arena's game first."); return; }
        await ArenaRun(() => _arena!.UpdateAsync());
        ArenaDone();
    }

    /// <summary>an action of SSBU Arena (repair, codecs...); one asked for by a start's error starts the game after it</summary>
    async Task ArenaFix(string action, bool thenPlay)
    {
        ArenaState? end = null;
        await ArenaRun(async () => end = await _arena!.RunActionAsync(action));
        if (action != "make-stages") ArenaDone();
        if (thenPlay && end is { NeedsShaders: false, UpdateRequired: false, Kind: ArenaStateKind.Ready or ArenaStateKind.UpdateAvailable }) await ArenaPlay(_arenaLastOffline);
    }

    async Task ArenaPlay(bool offline, bool originalMenu = false)
    {
        if (_arena == null || _arenaRoot == null) return;
        string blocked = Surface.ArenaBlocked;
        if (blocked == "") await EndFreeing();   // (it may be at SSBU Arena's link, or at its own test start: MainWindow.UpdateBuild.cs)
        if (blocked == "" && ArenaProcesses.OpenSmashGame(_arenaRoot)) blocked = "Close OpenSmash's game to play SSBU Arena.";
        if (blocked != "") { ArenaNote(blocked); return; }
        _arenaLastOffline = offline;
        var options = new ArenaPlayOptions
        {
            Offline = offline, AllowOriginalMenu = originalMenu,
            // (OpenSmash's "Send crash reports" is SSBU Arena's too: off here, nothing is uploaded)
            UploadCrash = CrashReportsOn(_arenaRoot),
        };
        if (_arenaStarting) return;
        bool shaders = false;
        _arenaStarting = true; _arenaStop = false;
        try
        {
            if (!offline && AsksForBenchmark && IsVisible && _arena.State.NeedsBenchmark)
            {
                string why = _arena.State.BenchReason ?? "Online Ranked requires a passing 60 FPS benchmark on your current graphics settings.";
                string ans = await Surface.RoomWarn(
                    "60 FPS Benchmark Required",
                    why + "\n\nThe game will open and automatically walk through the menus to run a short test match (your controller and keyboard input are disabled until it closes). If your PC falls short, SSBU Arena will automatically test lighter settings and let you apply them.",
                    "Run Benchmark",
                    "Play Offline",
                    "Runs inside OpenSmash's launcher.",
                    main: true);
                if (ans == "no" || _closed) return;
                if (ans == "alt") { _arenaStarting = false; await ArenaPlay(offline: true, originalMenu: originalMenu); return; }
                _arenaStarting = false;
                await ArenaBenchmark(thenPlay: true);
                return;
            }
            if (!offline && !await RoomsAnswered(_arenaRoot)) return;   // (MainWindow.Play.cs; the answer goes along with ArenaShareAll)
            _arenaSynced = _roomsJustAsked ? null : _arenaSynced; _roomsJustAsked = false;
            if (!await HdrLeave()) return;   // (Ranked is always without mods: nothing of HDR's workspace left on)
            // (the same screen as OpenSmash's own game has: Visuals/GameStart.cs)
            Surface.StartRanked = true; Surface.StartStopping = false; Surface.StartCanStop = true; Surface.StartingGame = true;
            await ArenaRun(async () =>
            {
                await ArenaSend();
                await ArenaShareAll();
                if (_arenaStop || _closed) return;
                if (_arena.State.Shaders != null)
                {   // (a new graphics driver, a deleted cache: seen before every start, without starting the game)
                    await _arena.RefreshAsync(checkRelease: false);
                    if (_arenaStop || _closed || (shaders = _arena.State.NeedsShaders)) return;
                }
                await _arena.PlayAsync(new ArenaAccount(_account), options);
            });
        }
        finally
        {
            _arenaStarting = false;
            if (Surface.StartRanked) { Surface.StartingGame = Surface.StartRanked = Surface.StartStopping = false; Surface.InvalidateVisual(); }
            if (_closeAfterStart && !_closed) { _closeAfterStart = false; Close(); }
        }
        if (shaders && !_closed) await ArenaPrepareShaders();
    }

    /// <summary>Cancel on the starting screen while Ranked starts</summary>
    void ArenaStopStart()
    {
        if (Surface.StartStopping) return;
        _arenaStop = Surface.StartStopping = true; _arena?.Cancel(); Surface.InvalidateVisual();
    }

    /// <summary>SSBU Arena's own window on one page</summary>
    async Task ArenaOpenPage(string page)
    {
        if (_arena!.PageOpen) { ArenaNote("An SSBU Arena page is already open."); return; }
        await ArenaRun(async () =>
        {
            var r = await _arena.OpenPageAsync(page, new ArenaAccount(_account));
            if (r.ErrorCode is int code) ArenaNote(code == ArenaCodes.Busy ? "Close SSBU Arena's window first." : ArenaText.Error(ArenaCodes.Name(code)));
        });
    }

    // ---- the settings both games share (only region, ping, crash reports and Always use the relay: ArenaShared.Rows):
    // OpenSmash's own value is sent to SSBU Arena, never the other way. Nothing else of SSBU Arena's is written from here.

    bool ArenaTakesSettings => _arena != null && Surface.Arena.State is { Installed: true, Protocol: >= 2 } s && s.Kind != ArenaStateKind.Installing;

    /// <summary>one of them changed in Settings. A failure is only logged: the next Play sends them all again.</summary>
    async void ArenaShareOne(string key)
    {
        if (!ArenaTakesSettings || _arenaRoot == null) return;
        _arenaSynced = null;
        string root = _arenaRoot, value = Surface.GetSetting(key);
        await _arenaTurn.WaitAsync();
        try
        {
            var r = await _arena!.SetSharedAsync(key, value);
            if (r.Ok) _arenaRead = r.Rev ?? _arenaRead;   // (only what was written changed: nothing to read again)
            else Updater.Log(root, "SSBU Arena: shared " + key + " not written: " + r);
        }
        catch (Exception e) { Updater.Log(root, "SSBU Arena: shared " + key + ": " + e.Message); }
        finally { _arenaTurn.Release(); }
    }

    /// <summary>before a start: all of them, and SSBU Arena's input delay back to auto (ArenaShared.Fixed), read only when its
    /// settings changed since the last time (about a second). A failure does not stop the start.</summary>
    async Task ArenaShareAll()
    {
        if (!ArenaTakesSettings || _arenaRoot == null || _arenaSynced != null && _arenaSynced == Surface.Arena.State.SettingsRev) return;
        try
        {
            var r = await _arena!.SyncSharedAsync(Surface.ArenaSharedValues());
            if (r.Ok) _arenaSynced = r.Rev; else Updater.Log(_arenaRoot, "SSBU Arena: settings before Play: " + r);
        }
        catch (Exception e) { Updater.Log(_arenaRoot, "SSBU Arena: settings before Play: " + e.Message); }
    }

    // ---- SSBU Arena's own settings (Settings > SSBU Arena), without its window

    // SSBU-Arena.exe answers in about a second, so its list is read in the background, only when its settings files changed
    // since (State.SettingsRev), and never after a change made here.
    readonly SemaphoreSlim _arenaTurn = new(1, 1);   // (one at a time: each run reads its files, changes them and writes them)
    readonly Dictionary<string, object> _arenaUnsent = [];
    string? _arenaRead;   // (the revision the page shows)
    int _arenaChange;

    async Task ArenaReadRows()
    {
        if (!ArenaTakesSettings || !_arena!.State.Installed) { if (_arena != null && !Surface.Arena.State.Installed) { _arenaRead = null; Surface.ArenaRowsRead(null); } return; }
        if (Surface.Arena.PlayBusy || _arenaTurn.CurrentCount == 0) return;
        string rev = Surface.Arena.State.SettingsRev ?? "";
        if (_arenaRead == rev) return;
        await _arenaTurn.WaitAsync();
        try
        {
            var read = await _arena!.GetSettingsAsync();
            if (_closed || _arenaUnsent.Count > 0) return;
            _arenaRead = read.Rev ?? rev;
            Surface.ArenaRowsRead(read);
        }
        catch (Exception e) { _arenaRead = rev; if (_arenaRoot != null) Updater.Log(_arenaRoot, "SSBU Arena: settings not read: " + e.Message); }
        finally { _arenaTurn.Release(); }
    }

    /// <summary>a row changed: sent with the others half a second after the last change</summary>
    async void ArenaRowChanged(string id, object value)
    {
        _arenaUnsent[id] = value;
        int change = ++_arenaChange;
        await Task.Delay(500);
        if (change == _arenaChange && !_closed) await ArenaSend();
    }

    async Task ArenaSend()
    {
        if (_arena == null || _arenaRoot == null || _arenaUnsent.Count == 0) return;
        await _arenaTurn.WaitAsync();
        ArenaSettingsResult r; bool wrong;
        try
        {
            if (_arenaUnsent.Count == 0) return;
            var values = new Dictionary<string, object>(_arenaUnsent); _arenaUnsent.Clear();
            try { r = await _arena.SetSettingsAsync(values); }
            catch (Exception e) { r = new ArenaSettingsResult { ErrorCode = ArenaCodes.Internal, ErrorName = ArenaCodes.Name(ArenaCodes.Internal), Message = e.Message }; }
            wrong = !r.Ok || r.Rejected.Count > 0;
            _arenaRead = wrong ? null : r.Rev ?? _arenaRead;
        }
        finally { _arenaTurn.Release(); }
        if (_closed) return;
        if (wrong)
        {
            Updater.Log(_arenaRoot, "SSBU Arena: settings not written: " + r);
            Surface.Alert("SSBU Arena", UiLocale.Text(r.Ok ? "SSBU Arena did not take that change." : ArenaText.Error(r.ErrorName)));
            await ArenaReadRows();   // (what it has kept)
        }
        else if (r.FollowUp.Contains("make-stages")) Surface.ArenaAskStages(() => _ = ArenaFix("make-stages", thenPlay: false));
    }

    // ---- removing

    async Task ArenaRemove()
    {
        var s = Surface.Arena.State;
        if (!s.Installed) return;
        if (Surface.Arena.PlayBusy || ArenaProcesses.ArenaGame(s)) { ArenaNote("Close SSBU Arena's game first."); return; }
        if (s.Protocol < 2 || !s.Has("uninstall")) { Surface.Alert("SSBU Arena", UiLocale.Text("Update SSBU Arena to remove it from here, or remove its folder.")); return; }
        // first SSBU Arena's own dry run: the question names the folders it would remove, and the ones it leaves
        ArenaState? dry = null;
        await ArenaRun(async () => dry = await _arena!.UninstallAsync(keepSaves: true, dryRun: true));
        if (dry?.Result != "dry_run") return;   // (its error is shown)
        if (dry.Removed is not { Length: > 0 }) { Surface.Alert("SSBU Arena", UiLocale.Text("SSBU Arena found nothing of its own to remove here.")); return; }
        Surface.ArenaAskRemove(ArenaText.Removal(UiLocale.Text("These folders will be deleted:"), dry.Removed, null, dry.Left, UiLocale.Text, 4), keep => _ = ArenaRemoveNow(keep));
    }

    async Task ArenaRemoveNow(bool keepSaves)
    {
        ArenaState? end = null;
        await ArenaRun(async () => end = await _arena!.UninstallAsync(keepSaves));
        if (end?.Result != "removed") return;
        // (never "everything is gone" when SSBU Arena kept or left folders: say which)
        string stay = ArenaText.Removal(null, null, end.Kept, end.Left, UiLocale.Text, 4);
        Surface.Alert("SSBU Arena", stay == "" ? UiLocale.Text("SSBU Arena was removed.") : UiLocale.Text("SSBU Arena was removed, except these folders:") + "\n\n" + stay);
    }
}
