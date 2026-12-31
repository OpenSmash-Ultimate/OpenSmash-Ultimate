using OpenSmash.Core;

namespace OpenSmash;

// The game's window closed and the game did not (Core/GameLaunch.Unseen.cs): the launcher, hidden behind it, comes back and asks whether
// to end it. Asked once a run; a game that does not end although it was told to is asked about again.
public sealed partial class MainWindow
{
    bool _unseenAsked, _unseenEnded;

    /// <summary>for a game that begins now; null where it cannot be told what this launcher started (macOS, a container)</summary>
    GameLaunch.Unseen? LooksForUnseen(Project p)
    {
        _unseenAsked = _unseenEnded = false;
        return StartedGameStops(p) ? new(GameUnseen, GameSeenAgain) : null;
    }

    void GameUnseen(Action end)
    {
        if (_closed || !Surface.GameRunning) return;
        if (!Surface.GameUnseen) { Surface.GameUnseen = true; if (!_unseenAsked) { Surface.InFrontOfGame(); ShowAfterGame(); } }
        if (_unseenAsked || Surface.HasPrompt) return;   // (another question first: this one comes with the next look)
        _unseenAsked = true;
        Surface.AskUnseen(() =>
        {
            _unseenEnded = true; if (_project != null) Updater.Log(_project.Root, "game: ran on without its window, ended by the player"); _ = Task.Run(end);
            Avalonia.Threading.DispatcherTimer.RunOnce(() => _unseenAsked = false, GameLaunch.Unseen.Every * GameLaunch.Unseen.Looks);
        });
    }

    /// <summary>a window is there after all: as before, unless the player was asked and left it</summary>
    void GameSeenAgain()
    {
        if (!Surface.GameUnseen) return;
        bool open = Surface.UnseenOver(); Surface.GameUnseen = false;
        if (open || !_unseenAsked) { _unseenAsked = false; _ = HideWhile(() => Surface.GameRunning && !Surface.GameUnseen); }
    }
}
