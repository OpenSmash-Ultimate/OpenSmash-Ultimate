using System.Net.NetworkInformation;
using Avalonia.Threading;
using OpenSmash.Core;

namespace OpenSmash;

// What did not come for want of an answer is asked for again by itself: soon after the connection is back (the system says so,
// or the lobby answers again), and else after half a minute, then twice as long each time, up to 10 minutes. Nothing is asked
// while nothing is missing. The Profile page looks after its own boards while it is open (MainWindow.Discord.cs ProfileHeal).
public sealed partial class MainWindow
{
    bool _updateUnknown, _regionUnknown, _askingAgain, _networkHooked;
    int _againTries;
    DateTime _againAt = DateTime.MaxValue;

    bool SomethingMissing => _newsLacks || _updateUnknown || _regionUnknown || Surface.Community.Unreachable || Fighters.IconsFailed || Surface.PicturesMissing;

    internal static TimeSpan AskAgainAfter(int tries) => TimeSpan.FromSeconds(Math.Min(600, 30 << Math.Min(tries, 5)));

    void ConnectionWatch()
    {
        // (macOS: its network calls are kept apart from each other, see CommunityStart, and this would add one that comes at any time)
        if (_networkHooked || OperatingSystem.IsMacOS()) return;
        _networkHooked = true;
        NetworkAvailabilityChangedEventHandler available = (_, e) => { if (e.IsAvailable) Dispatcher.UIThread.Post(ConnectionBack); };
        NetworkAddressChangedEventHandler address = (_, _) => Dispatcher.UIThread.Post(ConnectionBack);
        try { NetworkChange.NetworkAvailabilityChanged += available; NetworkChange.NetworkAddressChanged += address; }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException) { return; }
        Closed += (_, _) => { NetworkChange.NetworkAvailabilityChanged -= available; NetworkChange.NetworkAddressChanged -= address; };
    }

    /// <summary>there may be a connection again: what is missing is asked for in a moment (an address is there before the way out is)</summary>
    internal void ConnectionBack()
    {
        if (_closed) return;
        var soon = SteadyClock.UtcNow.AddSeconds(2);
        _againTries = 0; if (_againAt > soon) _againAt = soon;
        if (Surface.Community.Down && _communityAt > DateTime.MinValue) _communityAt = DateTime.MinValue;
        if (_healAt > soon) (_healTries, _healAt) = (0, soon);
        if (Surface.CurrentView == "mods_browser") _ = Surface.MarketplaceScript("window.__osm&&window.__osm.again&&window.__osm.again()");
    }

    // (every 5 seconds: only looks)
    void ConnectionTick()
    {
        StaleTick();
        if (!SomethingMissing) { _againTries = 0; _againAt = DateTime.MaxValue; return; }
        if (_againAt == DateTime.MaxValue) _againAt = SteadyClock.UtcNow + AskAgainAfter(0);
        if (_askingAgain || SteadyClock.UtcNow < _againAt || !CommunityShown && !Surface.GameRunning) return;
        _ = AskAgain();
    }

    // A launcher that is left open for days, or on a PC that slept: once the window is seen again it shows what one that was just opened
    // would, the news and whether there is an update (which does not begin by itself: only a start does that). Not hidden, minimized or
    // behind a game.
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromHours(1);
    DateTime _seenAt = DateTime.MinValue;
    void StaleTick()
    {
        if (_seenAt == DateTime.MinValue) _seenAt = SteadyClock.UtcNow;   // (its start has asked)
        if (_askingAgain || !CommunityShown || Surface.GameRunning || Surface.StartingGame || Surface.OperationRunning || Surface.IsInstaller || SteadyClock.UtcNow - _seenAt < StaleAfter) return;
        if (Surface.CurrentView == "settings") return;   // (Update is there: not under the player's hand, but once they leave)
        _seenAt = SteadyClock.UtcNow; _ = SeenAgain();
    }

    async Task SeenAgain()
    {
        _askingAgain = true;
        try
        {
            // (what did not come is asked for again above, and so is what does not come now)
            if (_newsReady && !_newsLacks) { _newsAsked = false; await NewsRefresh(quiet: true); }
            if (!_closed && _updateStatus is "uptodate" or "available" or "error" && !Surface.OperationRunning) await CheckUpdates(quiet: true);
            if (!_closed && ProfileShown && _accountRoot is { } root) await AccountLoadGsp(root);
            if (!_closed && _communityRoot is { } here) await RegionMeasure(here);   // (a laptop that has travelled while the launcher was open)
        }
        finally { _askingAgain = false; }
    }

    internal async Task AskAgain()
    {
        if (_askingAgain) return;
        _askingAgain = true;
        try
        {
            await AccountAgain();   // (while the game runs too: its ticket for the lobbies comes with it)
            if (!CommunityShown || _closed) return;
            if (_newsLacks) await NewsRefresh(quiet: true);
            if (_updateUnknown && !Surface.OperationRunning) await CheckUpdates(quiet: true);
            if (_regionUnknown && _communityRoot is { } root) await RegionMeasure(root);
            Fighters.AskAgain(); Surface.PicturesAgain();
            if (!_closed) Surface.InvalidateVisual();
        }
        finally { _askingAgain = false; _againAt = SteadyClock.UtcNow + AskAgainAfter(++_againTries); }
    }
}
