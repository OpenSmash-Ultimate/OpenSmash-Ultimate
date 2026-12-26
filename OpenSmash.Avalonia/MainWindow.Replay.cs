using OpenSmash.Core;
using OpenSmash.Core.Arena;
using OpenSmash.Visuals;

namespace OpenSmash;

// Recorded matches in OpenSmash's own game (OpenSmash.Core/Arena/ReplayGame.cs). Replay mode, which the player turns on and leaves, keeps
// a game ready: started unseen, it stands where only the match has to load. It costs what a game costs, so nothing else starts it, and it is
// gone with the replays' pages, with the launcher, and after a while without a match. "Watch in the game" turns it on as well: the
// starting screen stays until the fighters stand on the stage, which is when the game shows its window, and the page is there again after.
public sealed partial class MainWindow
{
    /// <summary>how long the way to the match may take: a first start prepares shaders for minutes</summary>
    static readonly TimeSpan ReplayPatience = TimeSpan.FromMinutes(5);
    internal static TimeSpan ReplayIdle = TimeSpan.FromMinutes(10);

    sealed class ReadyGame
    {
        public required CancellationTokenSource Stop; public required string Log; public Task<int> Run = null!; public Action? Opened; public bool Taken; public DateTime Started = DateTime.UtcNow;
    }
    ReadyGame? _ready; bool _replayMode; DateTime _replayUsed;

    // What is in the way of a match in the game, said; null: nothing.
    async Task<bool> ReplayGameCan(Project p)
    {
        string no = await Task.Run(() => CompleteSave.GameRunning(p.Root) ? "open" : !ReplayGame.Knows(p.GameExecutable) ? "old" : !ReplayGame.HasSave(p.Root) ? "save" : "");
        // (without them the game leaves out what it can't draw yet, a match that comes at once is black and white, and a game that is open
        // pauses their preparation)
        if (no == "" && !ShadersCompiled()) { if (_shaderCancel == null) _ = CompileShaders("low"); no = "shaders"; }
        if (no == "") return true;
        var (title, text) = no switch { "open" => ("The game is already open", "Close it first, then try again."), "old" => ("The game needs an update", "Update the game to watch replays in it."), "shaders" => ("Replay mode didn't start", "The shaders are still being prepared. Try again when they are done."), _ => ("Play the game once first", "Replays in the game need a save.") };
        Surface.Alert(title, text); return false;
    }

    // (the mode and a match that is asked for meanwhile want the same one)
    Task<ReadyGame>? _readyStarts;
    async Task<ReadyGame> ReplayGameStart(Project p)
    {
        if (_readyStarts is { } under) return await under;
        try { return await (_readyStarts = Start()); } finally { _readyStarts = null; }
        async Task<ReadyGame> Start()
        {
            var with = await Task.Run(() => ReplayGame.Start(p.Root)); var ready = new ReadyGame { Stop = new(), Log = GameLog(p) };
            ready.Run = GameLaunch.Monitor(Commands.Play(p, false) with { Environment = with }, ready.Log, () => ready.Opened?.Invoke(), cancellation: ready.Stop.Token);
            return _ready = ready;
        }
    }
    /// <summary>the game that waits is closed, and gone when this is done; one that shows a match is left alone</summary>
    async Task ReplayGameStop()
    {
        if (_ready is not { Taken: false } ready) return;
        _ready = null; ready.Stop.Cancel();
        try { await ready.Run; } catch (Exception e) when (e is OperationCanceledException or IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    async Task ReplayModeOn()
    {
        if (_replayMode || _replayTurning) return;
        var p = RequireProject(); if (Surface.GameRunning || Surface.RoomGameRunning || Surface.IsInstalling || Surface.ModsRunning || Surface.OperationRunning || _playPreflight || _checkingChanges || ArenaInTheWay() || GameMissing(p)) return;
        _replayTurning = true; Surface.ReplayMode = ReplayModes.Starting;
        try { if (await ReplayGameCan(p) && !_closed && Surface.ReplaysHere) { _replayMode = true; _replayUsed = DateTime.UtcNow; _ = ReplayModeRuns(p); } }
        finally { _replayTurning = false; if (!_replayMode) Surface.ReplayMode = ReplayModes.Off; }
    }
    bool _replayTurning;
    void ReplayModeOff() { _replayMode = false; Surface.ReplayMode = ReplayModes.Off; _ = ReplayGameStop(); }

    // While the mode is on: a game is kept ready, a new one after each match; and it is seen when the player is no longer here.
    async Task ReplayModeRuns(Project p)
    {
        while (_replayMode)
        {
            if (_closed || !Surface.GameRunning && (!Surface.ReplaysHere || DateTime.UtcNow - _replayUsed > ReplayIdle || Surface.IsInstalling || Surface.ModsRunning || Surface.OperationRunning)) { ReplayModeOff(); return; }
            if (!Surface.GameRunning && _startStop == null)
            {
                if (_ready is { Run.IsCompleted: true } over)
                {   // (it ended while nobody watched: not tried again and again)
                    _ready = null; ReplayModeOff(); if (over.Run.IsFaulted) _ = over.Run.Exception; Surface.Alert("Replay mode stopped", "The game closed by itself. Turn it on again to go on."); return;
                }
                if (_ready == null)
                    try { await ReplayGameStart(p); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { ReplayModeOff(); Surface.Alert("Replay mode didn't start", FetchError(e.Message)); return; }
                if (!_replayMode) { await ReplayGameStop(); return; }   // (left while it started)
                Surface.ReplayMode = ReplayGame.IsReady(p.Root) ? ReplayModes.Ready : ReplayModes.Starting;
            }
            await Task.Delay(300);
        }
    }

    async Task WatchInGame(string replay)
    {
        var p = RequireProject();
        if (Surface.GameRunning || Surface.RoomGameRunning || Surface.IsInstalling || Surface.ModsRunning || Surface.OperationRunning) return;
        if (_playPreflight || _checkingChanges || _replayTurning || Surface.HasPrompt || ArenaInTheWay() || GameMissing(p)) return;
        using var stop = _startStop = new CancellationTokenSource();
        bool opened = false, late = false; DateTime started = DateTime.UtcNow; ReadyGame? game = null;
        Surface.StartReplay = true; Surface.StartStopping = false; Surface.StartingGame = true;
        try
        {
            if (_readyStarts is { } starts) await starts;
            if (_ready is not { Run.IsCompleted: false }) { _ready = null; if (!await ReplayGameCan(p)) return; }
            stop.Token.ThrowIfCancellationRequested();
            game = _ready ?? await ReplayGameStart(p); game.Taken = true; stop.Token.ThrowIfCancellationRequested();
            Surface.GameRunning = true; Surface.InvalidateVisual(); PresenceStop(); Surface.GivePads();
            game.Opened = () => { opened = true; Surface.GameOpened(); _ = HideForGame(); };
            await Task.Run(() => ReplayGame.Play(p.Root, replay)); stop.Token.ThrowIfCancellationRequested();
            using var waits = CancellationTokenSource.CreateLinkedTokenSource(stop.Token); waits.CancelAfter(ReplayPatience); using var ends = waits.Token.Register(game.Stop.Cancel);
            try { RestoreAfterGame(await game.Run, game.Log, p.PathIn("build"), opened, started, again: false); }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { late = true; }
            if (late) { ShowAfterGame(); Surface.Alert("The replay didn't start", "The game didn't get to the match. You can still watch it here."); }
            else if (opened && !_replayMode && !_closed) { _replayMode = true; _ = ReplayModeRuns(p); }   // (whoever watched one here is in the mode, and sees that they are)
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { ShowAfterGame(); }   // (Cancel)
        catch (NotSupportedException) { Surface.Alert("The replay didn't start", "The game can't set up this match. You can still watch it here."); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            if (!_closed) Surface.ShowGameFailure(new("The replay didn't start", SmartAppControl.Blocked(error) ? SmartAppControl.Advice : FetchError(error.Message), ""), () => Surface.OpenOrSay(p.PathIn("build")), again: false);
            ShowAfterGame();
        }
        finally
        {
            if (game is { Run.IsCompleted: false }) { game.Taken = false; _ready = game; await ReplayGameStop(); }   // (told of a match nobody waits for any more)
            _ready = null; _replayUsed = DateTime.UtcNow;
            Surface.GameRunning = false; StartEnded(); Surface.StartReplay = false; PresenceStart();
        }
    }
}
