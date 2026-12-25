// What the launcher lets go of while it is open. The pictures of a menu that was left stayed on the graphics card until the room there was
// full (about 150 MB after a walk through every page, in a window of 2560 x 1540), and .NET let up to 155 MB of what nobody needs any
// more lie before it cleared up. tests/desktop --memory lists what is held, page by page.
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    const int Unseen = 4000;   // (ms a picture stays on the card after it was last shown)
    /// <summary>a PC with 6 GB or less, of which Windows and the game need nearly all: the processor's pictures, up to 144 MB, get the room of twelve
    /// windows (44 MB in one of 1280x720), which is Play with its menus</summary>
    internal static bool LittleMemory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes <= 6L << 30;
    double _settledAt; long _clearedAt, _restedAt;

    /// <summary>once for every frame, or every few seconds at rest</summary>
    void LetGoOfUnseen()
    {
        WindowFrame.Unused = StartingGame ? 500 : 10_000;
        // (the game is about to need the card: once the window is hidden nothing is drawn any more, and what is there then stays there)
        if (WindowFrame.OnCard && StartingGame && Now - _settledAt > .3) { _settledAt = Now; _menuShown = []; _warm = ""; CardPictures.Settle(500, _ => false); }
        else if (WindowFrame.OnCard && Now - _settledAt > 1)
        {
            _settledAt = Now;
            // (the way back to Play, and there the menu that Enter opens next, or the open one with the light of each choice)
            var keep = _scenes.Where(v => (_view == "play" || HomeShown) && MenuShown.Length > 0 && v.Key.Item1.StartsWith("page:" + MenuShown) || v.Key.Item1 == _playKept.Panels || v.Key.Item1.StartsWith(_playKept.Panels + "+") && (_view == "play" && _playOpen.Length == 0 || v.Key.Item1 == _playKept.Panels + "+play:open:" + _playKept.Alone.Split(':')[^1])).Select(v => v.Value.Image).ToHashSet();
            if (_view != "play" && _menuShown.Count > 0 && Now - _viewAt > Unseen / 1000.0) { _menuShown = []; _warm = ""; }   // (sent again when Play is come back to)
            CardPictures.Settle(Unseen, one => keep.Contains(one) || _view == "play" && _menuShown.Contains(one));
        }
        // (a clearing of the newest things takes well under a millisecond while there are few of them)
        long made = GC.GetTotalAllocatedBytes();
        if (made - _clearedAt > 8 << 20) { _clearedAt = made; GC.Collect(0, GCCollectionMode.Forced, true); }
        // (Direct3D's own Trim here as well brought nothing more: 452 against 453 MB on a Radeon 780M)
        // (nor once the window hides for a game, on the thread that draws: the card then counted 252 MB for the launcher against 244 without)
        // (all of it once the page has come to rest, and what is free goes back to the system)
        if (made - _restedAt > 4 << 20 && Now - _wokenAt > Living + 1) { _restedAt = _clearedAt = made; GC.Collect(2, GCCollectionMode.Aggressive, true, true); }
    }
}
