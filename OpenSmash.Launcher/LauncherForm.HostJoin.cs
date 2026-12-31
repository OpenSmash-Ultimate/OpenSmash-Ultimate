using System.Windows.Forms;

namespace OpenSmash.Launcher;

public partial class LauncherForm
{
    // This start's private play (OpenSmash.Core.PrivatePlay.Environment), or null: Play as the settings say.
    Dictionary<string, string>? _privatePlay;

    // Host / Join: the game started once, hosting a room or joining one by its code: without mods (the VANILLA card's
    // Private room) or with the MODDED card's preset (prepare switches it on after the code is typed). Nothing saved changes
    // but the last code typed (launcher.ini) and, with mods, the preset's switches.
    async void StartHostJoin(bool withMods = true, Func<Task<bool>>? prepare = null) => await StartHostJoinCore(hdr: false, withMods, prepare);

    // hdr: the HDR card's private room (LauncherForm.Hdr.cs HdrPrivateRoom): HDR's workspace; else the one from before HDR's
    // (StartPlayCore leaves HDR's workspace for every start that isn't HDR's).
    async Task StartHostJoinCore(bool hdr, bool withMods = true, Func<Task<bool>>? prepare = null)
    {
        if (Busy || !ShadersOpen) return;
        if (YuzuGameRunning() || (_gameProcess != null && !_gameProcess.HasExited))
        {
            UiLocale.Message("Close the game first.", "OpenSmash");
            return;
        }
        if (ArenaGameRunningNow())
        {   // (the two games never run together: SSBU Arena's game, also one started by its own launcher)
            UiLocale.Message("Close SSBU Arena's game first.", "OpenSmash");
            return;
        }
        string ini = GameFolder.ConfigFile(_repo, "launcher.ini");
        string code = IniValue(ini, "opensmash", "join_code") ?? "";
        bool host;
        string? lobbyRoom = null;   // (a host's room in the official lobby: its code)
        while (true)
        {
            using (var dialog = new HostJoinForm(code, DeviceDpi / 96f))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                host = dialog.Host;
                if (!host) code = dialog.Code;
            }
            if (!host) try { SetIni(ini, "opensmash", "join_code", code); } catch { }
            _startingPlay = true;
            bool go;
            try { go = host ? await CheckRouter(ini, room => lobbyRoom = room) : OpenSmash.Core.PrivatePlay.IsLobbyRoom(code) ? await CheckLobbyRoom(code) : await CheckHost(code); }
            finally
            {
                ClearLoad();
                _startingPlay = false;
                Invalidate();
            }
            if (go) break;
        }

        string mode = _launchMode;
        _privatePlay = OpenSmash.Core.PrivatePlay.Environment(host, host ? lobbyRoom ?? "" : code);
        _launchMode = hdr || withMods ? "mods" : "vanilla";   // (not written to launch_mode.txt: Play stays as it was)
        _hdrLaunch = hdr;
        _startingPlay = true;
        Invalidate();
        try { if (prepare == null || await prepare()) await StartPlayCore(); }
        finally
        {
            _launchMode = mode;
            _hdrLaunch = false;
            _privatePlay = null;
            _startingPlay = false;
            Invalidate();
        }
    }

    // Host: a router that opens no port may keep friends on the internet out (the game tries STUN then): said first.
    async Task<bool> CheckRouter(string ini, Action<string> inLobby)
    {
        if (string.Equals(IniValue(ini, "opensmash", "upnp_warn"), "off", StringComparison.OrdinalIgnoreCase)) return true;
        SetLoad("CHECKING THE ROUTER", -1);
        var router = await Task.Run(OpenSmash.Core.PrivatePlay.AskRouter);
        ClearLoad();
        if (router == OpenSmash.Core.PrivatePlay.RouterAnswer.Opens) return true;
        bool behindAnother = router == OpenSmash.Core.PrivatePlay.RouterAnswer.BehindAnother;
        var online = new TaskDialogButton(UiLocale.Text("Host online"));
        var go = new TaskDialogButton(UiLocale.Text("Host anyway"));
        var back = new TaskDialogButton(UiLocale.Text("Back"));
        var never = new TaskDialogVerificationCheckBox(UiLocale.Text("Don't warn me again"));
        var page = new TaskDialogPage
        {
            Caption = "OpenSmash",
            Heading = UiLocale.Text(behindAnother ? "Your router is behind another one" : "Your router did not open the port"),
            Text = UiLocale.Text(behindAnother ? "Your router opened the port, but your internet provider's box is in front of it and keeps friends out. Host online needs no open port: the game starts and copies a code for your friends." : "Friends outside your network may not be able to join. Host online needs no open port: the game starts and copies a code for your friends. Or turn on UPnP in the router, or forward UDP port 39420 to this PC."),
            Icon = TaskDialogIcon.Warning,
            Buttons = { online, go, back },
            DefaultButton = online,
            Verification = never,
            AllowCancel = true
        };
        var chosen = TaskDialog.ShowDialog(this, page);
        if (chosen == online)
        {   // (a room in the official lobby, for this start only: it needs no open port, and friends type its code in Join)
            inLobby(OpenSmash.Core.PrivatePlay.NewLobbyRoom(OpenSmash.Core.ServerRegion.Current(_repo)));
            return true;
        }
        if (chosen != go) return false;
        if (never.Checked) try { SetIni(ini, "opensmash", "upnp_warn", "off"); } catch { }
        return true;
    }

    // Join: a lobby room with nobody hosting is warned before the game starts.
    async Task<bool> CheckLobbyRoom(string code)
    {
        SetLoad("LOOKING FOR THE HOST", -1);
        string ticket = OpenSmash.Core.LobbyBoard.StoredTicket(_repo) ?? "";
        var answer = await OpenSmash.Core.PrivatePlay.AskLobbyRoomAsync(code, ticket, _repo);
        ClearLoad();
        if (answer == OpenSmash.Core.PrivatePlay.LobbyAnswer.Found) return true;
        if (answer == OpenSmash.Core.PrivatePlay.LobbyAnswer.Unauthorized)
        {
            UiLocale.Message("Sign in to play online.", "OpenSmash");
            return false;
        }
        if (answer == OpenSmash.Core.PrivatePlay.LobbyAnswer.Empty)
        {
            UiLocale.Message("Check the room code, and that the host's game is running.", "OpenSmash");
            return false;
        }
        var go = new TaskDialogButton(UiLocale.Text("Join anyway"));
        var back = new TaskDialogButton(UiLocale.Text("Back"));
        var page = new TaskDialogPage
        {
            Caption = "OpenSmash",
            Heading = UiLocale.Text("The host does not answer."),
            Text = UiLocale.Text("Check the room code, and that the host's game is running."),
            Icon = TaskDialogIcon.Warning,
            Buttons = { go, back },
            DefaultButton = back,
            AllowCancel = true
        };
        return TaskDialog.ShowDialog(this, page) == go;
    }

    // Join: a host that does not answer is said before the game starts.
    async Task<bool> CheckHost(string code)
    {
        SetLoad("LOOKING FOR THE HOST", -1);
        bool answers = await OpenSmash.Core.PrivatePlay.HostAnswersAsync(code);
        ClearLoad();
        if (answers) return true;
        var go = new TaskDialogButton(UiLocale.Text("Join anyway"));
        var back = new TaskDialogButton(UiLocale.Text("Back"));
        var page = new TaskDialogPage
        {
            Caption = "OpenSmash",
            Heading = UiLocale.Text("The host does not answer."),
            Text = UiLocale.Text("Check the room code, and that the host's game is running."),
            Icon = TaskDialogIcon.Warning,
            Buttons = { go, back },
            DefaultButton = back,
            AllowCancel = true
        };
        return TaskDialog.ShowDialog(this, page) == go;
    }
}
