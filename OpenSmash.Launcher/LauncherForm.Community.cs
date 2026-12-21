using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace OpenSmash.Launcher
{
    // What the PROFILE and PLAY pages show of the community (drawn in LauncherForm.Competitive.cs and LauncherForm.PlayMenu.cs):
    // the lobby's players online now and open rooms, and the GSP leaderboard's top 10 with a link to the site's page
    // (CommunityFeed.cs). The lobby's own pages are asked again every minute; a lobby that does not answer shows as
    // offline, the last numbers kept. What comes from the accounts service (the top mastery, the region's players
    // online, the COMPETITIVE board) is asked at most every 5 minutes and only while the window is shown
    // (OpenSmash.Core.CommunityPoll, OPENSMASH_COMMUNITY_POLL_S). And the launcher's own Discord Rich Presence,
    // "In the launcher" (DiscordPresence.cs).
    // (mastery, OpenSmash.Core/Mastery.cs) The GSP becomes mastery points: the account's total in place of its GSP and
    // place, and a "SSBU Arena · Competitive" card (Arena's launcher when installed, else its download page) with the
    // top mastery in place of the GSP leaderboard. OPENSMASH_MASTERY_UI=0: the GSP views as before.
    public partial class LauncherForm
    {
        LobbyStatus? _lobby;
        List<BoardRow> _top = new();
        BoardRow? _mine;
        int _ranked;
        bool _lobbyAsked, _lobbyDown;
        System.Windows.Forms.Timer? _communityTimer, _presenceTimer, _serviceTimer;
        DiscordPresence? _presence;
        int _communityBusy, _serviceBusy;
        // (the accounts service's part: when it was last asked, the region's count it gave, and the lobby's own last
        // status page; LobbyCompose puts the two together)
        DateTime _serviceAt = DateTime.MinValue;
        DateTime _boardAt = DateTime.MinValue;   // (the top mastery's last answer: asked at most every CommunityPoll.BoardInterval)
        (int Players, int Rooms)? _count;
        LobbyStatus? _lobbyPage;
        bool _lobbyPageUp, _shownHooked;
        // the leaderboard rows' Discord profile pictures by URL: null while asked or when it could not be had (initials)
        readonly Dictionary<string, Image?> _boardAvatars = new();
        // (mastery) the home's "SSBU Arena · Competitive" card in place of the GSP leaderboard: Arena's launcher when it is
        // installed (OpenSmash.Core.ArenaEdition, looked for at each refresh), and the official lobbies' top mastery
        // (/mastery.json, summed over the regions; null with _topMasteryAsked: no lobby has it yet)
        List<OpenSmash.Core.MasteryRow>? _topMastery;
        bool _topMasteryAsked;

        void CommunityInit()
        {
            RegionView();
            _ = RegionMeasure();   // (in the background: the launcher does not wait for it)
            _ = CommunityRefresh();
            _ = ServiceRefresh();   // (the first load, at once)
            // (0.6.0: the lobby's own pages every 5 minutes too, not every minute - CommunityFeed.Every stays for the
            // Avalonia launcher - and neither is asked while the window is minimized or hidden or a game runs)
            _communityTimer = new System.Windows.Forms.Timer { Interval = (int)LobbyEvery.TotalMilliseconds };
            _communityTimer.Tick += (_, _) => { if (CommunityShown) _ = CommunityRefresh(); };   // (hidden: asked when shown again)
            _communityTimer.Start();
            _serviceTimer = new System.Windows.Forms.Timer { Interval = ServiceWaitMs() };
            _serviceTimer.Tick += (_, _) => { if (CommunityShown) _ = ServiceRefresh(); };   // (hidden: asked when shown again)
            _serviceTimer.Start();
            if (!_shownHooked)
            {
                _shownHooked = true;
                VisibleChanged += (_, _) => CommunityShownAgain();
                Resize += (_, _) => CommunityShownAgain();   // (minimized and restored)
            }
            PresenceStart();
        }

        static int ServiceWaitMs() => (int)Math.Clamp(OpenSmash.Core.CommunityPoll.Next().TotalMilliseconds, 1000, int.MaxValue);

        /// <summary>the lobby's own pages (status.json, leaderboard.json) asked again: every 5 minutes on Windows</summary>
        internal static readonly TimeSpan LobbyEvery = TimeSpan.FromMinutes(5);
        DateTime _communityAt = DateTime.MinValue;

        // the window is on screen: not minimized, not hidden (while the game runs), and no game (OpenSmash's, SSBU Arena's) running
        bool CommunityShown => Visible && WindowState != FormWindowState.Minimized
                               && !(_gameProcess != null && !_gameProcess.HasExited) && !ArenaPlayBusy;

        // shown again: the accounts service asked at once when its last answer is older than the interval
        void CommunityShownAgain()
        {
            if (_serviceTimer == null || !CommunityShown) return;
            if (OpenSmash.Core.CommunityPoll.Due(_serviceAt, DateTime.UtcNow, OpenSmash.Core.CommunityPoll.Interval)) _ = ServiceRefresh();
            if (DateTime.UtcNow - _communityAt >= LobbyEvery - TimeSpan.FromSeconds(5)) _ = CommunityRefresh();
        }

        // The server region (OpenSmash.Core.ServerRegion). With Auto, every region's lobby is asked at each launcher start
        // and the closest is kept in config\server_region_auto.txt, which the game starts from; the players online and
        // the leaderboard are then that region's.
        async Task RegionMeasure()
        {
            if (OpenSmash.Core.OfficialLobby.Override(_repo) != null || OpenSmash.Core.ServerRegion.Setting(_repo) != OpenSmash.Core.ServerRegion.Auto) return;
            string before = OpenSmash.Core.OfficialLobby.Current(_repo);
            try { await OpenSmash.Core.ServerRegion.Measure(_repo); }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException) { return; }
            RegionView();
            if (OpenSmash.Core.OfficialLobby.Current(_repo) != before) await CommunityAgain();
            Invalidate();
        }

        // What the pages show of the region, read when it changes (not at every paint): Auto's pick and its ping, an
        // install's own official server, the region the home page's numbers are of.
        string? _regionShown;
        string _regionLabel = "";
        bool _regionOverride;

        void RegionView()
        {
            _regionOverride = OpenSmash.Core.OfficialLobby.Override(_repo) != null;
            _regionShown = SettingDefaults.RegionShown(_repo, OpenSmash.Core.ServerRegion.Auto);
            _regionLabel = OpenSmash.Core.ServerRegion.Current(_repo)?.Label.ToUpperInvariant() ?? "";
            var (kept, ms) = OpenSmash.Core.ServerRegion.AutoPick(_repo);   // (the last measured time, when it is this region's)
            _regionMs = kept != null && kept == OpenSmash.Core.ServerRegion.Current(_repo) ? ms : -1;
        }
        int _regionMs = -1;

        // The region was changed in the settings: measured when it is Auto, and the home page asks the new lobby.
        async Task RegionChanged()
        {
            await RegionMeasure();
            RegionView();
            await CommunityAgain();
        }

        async Task CommunityAgain()
        {
            for (int i = 0; i < 100 && (Volatile.Read(ref _communityBusy) == 1 || Volatile.Read(ref _serviceBusy) == 1); i++)
                await Task.Delay(100);   // (an answer on its way is the old lobby's)
            _lobby = null;
            _lobbyPage = null;
            _lobbyPageUp = false;
            _count = null;
            _lobbyAsked = false;
            await Task.WhenAll(CommunityRefresh(), ServiceRefresh());   // (another region: its numbers at once)
        }

        // The selected (or Auto's) region's players online from the accounts service (OpenSmash.Core.OnlineCount), or
        // null: no accounts service in this build, an official server of the install's own (no region), no fresh row
        // for the region, or the service not reached. Then the lobby's own status page is what is shown, as before.
        async Task<(int Players, int Rooms)?> RegionCount()
        {
            try
            {
                var account = _account;
                if (account == null || !account.Service.Configured || !OpenSmash.Core.OnlineCount.Wanted) return null;
                if (OpenSmash.Core.OfficialLobby.Override(_repo) != null) return null;
                string? region = OpenSmash.Core.ServerRegion.Current(_repo)?.Id;
                if (string.IsNullOrEmpty(region)) return null;
                var asked = account.AnonAsync(OpenSmash.Core.OnlineCount.Path(region));
                if (await Task.WhenAny(asked, Task.Delay(TimeSpan.FromSeconds(8))) != asked)
                {
                    _ = asked.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);   // (a late failure is nobody's)
                    return null;
                }
                return OpenSmash.Core.OnlineCount.Parse(await asked, DateTimeOffset.UtcNow);
            }
            catch (Exception e) when (e is OpenSmash.Core.AccountException or System.Net.Http.HttpRequestException or TaskCanceledException or InvalidOperationException or System.IO.IOException) { return null; }
        }

        // The lobby's own pages (status.json, leaderboard.json), every 5 minutes (LobbyEvery): not the accounts service.
        async Task CommunityRefresh()
        {
            if (Interlocked.Exchange(ref _communityBusy, 1) == 1) return;
            _communityAt = DateTime.UtcNow;
            try
            {
                var (status, board) = await CommunityFeed.Fetch(_httpClient, CancellationToken.None, _repo);
                _lobbyAsked = true;
                _lobbyPage = status;
                _lobbyPageUp = status != null || board != null;
                LobbyCompose();
                if (board != null && CommunityFeed.ParseBoard(board) is { } parsed)
                {
                    _top = parsed.Top;
                    _ranked = parsed.Ranked;
                    string nsa = await Task.Run(() => DiscordAccount.NsaId(_repo));
                    // (signed in: the account's row, as /gsp/me named it; else the install's)
                    _mine = CommunityFeed.Mine(board, _boardMeId ?? (nsa == "" ? "" : DiscordAccount.PlayerId(nsa)));
                    _ = BoardAvatarsLoad(_top);
                }
            }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) { }
            finally { Interlocked.Exchange(ref _communityBusy, 0); }
            if (_view is "competitive" or "play") Invalidate();
        }

        // The accounts service's part (OpenSmash.Core.CommunityPoll): the region's players online and the top mastery,
        // and the COMPETITIVE page's board while it is shown. At start, then every 5 minutes while the window is shown.
        async Task ServiceRefresh()
        {
            if (Interlocked.Exchange(ref _serviceBusy, 1) == 1) return;
            _serviceAt = DateTime.UtcNow;
            if (_serviceTimer != null) { _serviceTimer.Stop(); _serviceTimer.Interval = ServiceWaitMs(); _serviceTimer.Start(); }   // (the next one an interval from now)
            try
            {
                var counted = RegionCount();
                bool mastery = OpenSmash.Core.Mastery.UiOn;
                // (the top mastery: the accounts service's board, the lobbies' lists only when it fails)
                var top = mastery && OpenSmash.Core.Mastery.TopOn
                          && OpenSmash.Core.CommunityPoll.BoardDue(_boardAt, DateTime.UtcNow, OpenSmash.Core.CommunityPoll.BoardInterval)
                    ? OpenSmash.Core.Mastery.TopAsync(_account, _httpClient, OpenSmash.Core.OfficialLobby.All(_repo), CancellationToken.None, 10) : null;   // (ten: the PROFILE page's MASTERY board, as the ranked one)
                _count = await counted;
                if (_count != null) _lobbyAsked = true;
                LobbyCompose();
                if (top != null)
                {
                    var rows = await top;
                    if (rows != null) { _topMastery = rows; _boardAt = DateTime.UtcNow; }   // (a failed ask: tried again at the next poll)
                    _topMasteryAsked = true;
                }
            }
            catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) { }
            finally { Interlocked.Exchange(ref _serviceBusy, 0); }
            if (_view is "competitive" or "play") Invalidate();
            if (_view == "competitive") _ = RankedRefresh();   // (the COMPETITIVE page's board, asked again with the rest while shown)
        }

        // The players online shown: the region's row of the accounts service's lobby_status, when it has one that is
        // fresh (the open rooms stay the lobby's own when it answered); else the lobby's own status page, as before.
        void LobbyCompose()
        {
            _lobbyDown = !_lobbyPageUp && _count == null;
            var status = _lobbyPage;
            if (_count is { } c)
                _lobby = new LobbyStatus
                {
                    Online = c.Players, OpenRooms = status?.OpenRooms ?? c.Rooms, Rooms = status?.Rooms ?? c.Rooms,
                    Arenas = status?.Arenas ?? 0, Playing = status?.Playing ?? 0, Ranked = status?.Ranked ?? 0,
                };
            else if (status != null) _lobby = status;
        }

        // The top rows' profile pictures, each URL asked once (a failed one stays initials until the launcher restarts).
        async Task BoardAvatarsLoad(List<BoardRow> rows)
        {
            foreach (var r in rows)
            {
                if (r.Avatar == "" || _boardAvatars.ContainsKey(r.Avatar)) continue;
                _boardAvatars[r.Avatar] = null;
                try
                {
                    var bytes = await _httpClient.GetByteArrayAsync(r.Avatar);
                    using var ms = new System.IO.MemoryStream(bytes);
                    using var img = Image.FromStream(ms);
                    _boardAvatars[r.Avatar] = new Bitmap(img);
                }
                catch (Exception e) when (e is System.Net.Http.HttpRequestException or TaskCanceledException or ArgumentException
                                          or System.IO.IOException or OutOfMemoryException) { }
            }
            if (_view is "competitive" or "play") Invalidate();
        }

        // ---- Rich Presence: the launcher's, until the game starts ---------------------------------------------------
        void PresenceStart()
        {
            if (_presence != null) return;
            string app = DiscordAccount.AppId(_repo);
            if (app == "") return;
            try { _presence = DiscordPresence.Start(_buildDir, app); }
            catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or System.Runtime.InteropServices.SEHException) { _presence = null; }
            if (_presence == null) return;
            _presence.Show("In the launcher");
            _presenceTimer = new System.Windows.Forms.Timer { Interval = 100 };
            _presenceTimer.Tick += (_, _) =>
            {
                try { _presence?.Tick(); }
                catch (System.Runtime.InteropServices.SEHException) { PresenceStop(); }
            };
            _presenceTimer.Start();
        }

        // (before the game starts: its own Rich Presence takes over; and when the window closes)
        void PresenceStop()
        {
            _presenceTimer?.Stop();
            _presenceTimer?.Dispose();
            _presenceTimer = null;
            _presence?.Dispose();
            _presence = null;
        }

        void CommunityStop()
        {
            _communityTimer?.Stop();
            _communityTimer?.Dispose();
            _communityTimer = null;
            _serviceTimer?.Stop();
            _serviceTimer?.Dispose();
            _serviceTimer = null;
            PresenceStop();
        }

        bool ActivateCommunityHit(string id)
        {
            switch (id)
            {
                case "community:signin": DiscordSignIn(); return true;
                case "community:cancel": _discordCancel?.Cancel(); return true;
                case "community:me":
                    _discordOpen = !_discordOpen;
                    if (_discordOpen) _ = AccountMode ? AccountLoadGsp() : DiscordLoadGsp();
                    Invalidate(); return true;
                case "community:arena":   // (mastery) the Play page's RANKED card (LauncherForm.Arena.cs)
                    ShowRankedCard();
                    return true;
                case "community:board":
                    try { Process.Start(new ProcessStartInfo(CommunityFeed.SitePage) { UseShellExecute = true }); }
                    catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
                    return true;
            }
            return false;
        }
    }
}
