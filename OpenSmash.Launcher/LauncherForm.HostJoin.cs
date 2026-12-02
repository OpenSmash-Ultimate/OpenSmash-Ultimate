using System.Windows.Forms;

namespace OpenSmash.Launcher;

public partial class LauncherForm
{
    // This start's private play (OpenSmash.Core.PrivatePlay.Environment), or null: Play as the settings say.
    Dictionary<string, string>? _privatePlay;

    // Host / Join: the game started once without mods, hosting a room or joining one by its code. Nothing saved
    // changes but the last code (launcher.ini) and password (join_password.txt: launcher.ini's reader would alter some) typed.
    async void StartHostJoin()
    {
        if (Busy) return;
        if (YuzuGameRunning() || (_gameProcess != null && !_gameProcess.HasExited))
        {
            UiLocale.Message("Close the game first.", "OpenSmash");
            return;
        }
        string ini = GameFolder.ConfigFile(_repo, "launcher.ini");
        string code = IniValue(ini, "opensmash", "join_code") ?? "";
        string passwordFile = GameFolder.ConfigFile(_repo, "join_password.txt"), password = "";
        try { password = File.ReadAllText(passwordFile).TrimEnd('\r', '\n'); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        bool host;
        while (true)
        {
            using (var dialog = new HostJoinForm(code, password, DeviceDpi / 96f))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                host = dialog.Host;
                if (!host) { code = dialog.Code; password = dialog.Password; }
            }
            if (!host) try { SetIni(ini, "opensmash", "join_code", code); File.WriteAllText(passwordFile, password); } catch { }
            _startingPlay = true;
            bool go;
            try { go = host ? await CheckRouter(ini) : await CheckHost(code); }
            finally
            {
                ClearLoad();
                _startingPlay = false;
                Invalidate();
            }
            if (go) break;
        }

        string mode = _launchMode;
        _privatePlay = OpenSmash.Core.PrivatePlay.Environment(host, code, password);
        _launchMode = "vanilla";   // (not written to launch_mode.txt: Play stays as it was)
        _startingPlay = true;
        Invalidate();
        try { await StartPlayCore(); }
        finally
        {
            _launchMode = mode;
            _privatePlay = null;
            _startingPlay = false;
            Invalidate();
        }
    }

    // Host: a router that opens no port may keep friends on the internet out (the game tries STUN then): said first.
    async Task<bool> CheckRouter(string ini)
    {
        if (string.Equals(IniValue(ini, "opensmash", "upnp_warn"), "off", StringComparison.OrdinalIgnoreCase)) return true;
        SetLoad("CHECKING THE ROUTER", -1);
        bool opens = await Task.Run(OpenSmash.Core.PrivatePlay.RouterOpensPorts);
        ClearLoad();
        if (opens) return true;
        var go = new TaskDialogButton(UiLocale.Text("Host anyway"));
        var back = new TaskDialogButton(UiLocale.Text("Back"));
        var never = new TaskDialogVerificationCheckBox(UiLocale.Text("Don't warn me again"));
        var page = new TaskDialogPage
        {
            Caption = "OpenSmash",
            Heading = UiLocale.Text("Your router did not open the port (UPnP)."),
            Text = UiLocale.Text("Friends outside your network may not be able to join. Turn on UPnP in the router, or forward UDP port 39420 to this PC."),
            Icon = TaskDialogIcon.Warning,
            Buttons = { go, back },
            DefaultButton = back,
            Verification = never,
            AllowCancel = true
        };
        if (TaskDialog.ShowDialog(this, page) != go) return false;
        if (never.Checked) try { SetIni(ini, "opensmash", "upnp_warn", "off"); } catch { }
        return true;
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
            Heading = UiLocale.Text("The host or server does not answer."),
            Text = UiLocale.Text("Check the room code, and that the host's game or the server is running."),
            Icon = TaskDialogIcon.Warning,
            Buttons = { go, back },
            DefaultButton = back,
            AllowCancel = true
        };
        return TaskDialog.ShowDialog(this, page) == go;
    }
}
