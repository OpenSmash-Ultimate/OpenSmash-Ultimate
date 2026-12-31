using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace OpenSmash.Launcher;

public partial class LauncherForm
{
    YuzuRoomPage? _yuzuPage;
    bool YuzuGameRunning() => _yuzuPage?.IsRunning == true;
    void OpenYuzuRoom()
    {
        if (Busy && _yuzuPage?.IsBusy != true) return;
        if (_yuzuPage == null)
        {
            _yuzuPage = new YuzuRoomPage(_repo, () => {
                if (_gameProcess != null && !_gameProcess.HasExited)
                    throw new IOException("Close the current game before starting a room session.");
                return SaveGameSettings();
            });
            _yuzuPage.Visible = false;
            _yuzuPage.BusyChanged += () => Invalidate();
            _yuzuPage.BackRequested += GoBack;
            _yuzuPage.Saved += PullRoomFields;
            Controls.Add(_yuzuPage);
        }
        if (_settingsLoaded) _yuzuPage.SetFields(RoomRowSettings(), _iniValues.GetValueOrDefault("room_password", ""));   // (Settings > Online's room rows)
        GoView("yuzu");
    }

    // Play with Online mode's Yuzu room: the rows checked, then the room page connects with them (and the row's password),
    // showing how it goes.
    void PlayYuzuRoom()
    {
        CommitEdit();
        var room = RoomRowSettings();
        string roomPassword = _iniValues.GetValueOrDefault("room_password", "");
        if (room.Validate(roomPassword) is string error) { UiLocale.Message(error, "OpenSmash"); return; }
        try { room.Save(_repo); }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { UiLocale.Message(e.Message, "OpenSmash"); return; }
        OpenYuzuRoom();
        if (_view == "yuzu" && _yuzuPage != null) _ = _yuzuPage.Connect();
    }

    // The page's fields back into the rows when it is left or saved: the page and the rows show the same room.
    void PullRoomFields()
    {
        if (_yuzuPage == null || !_settingsLoaded) return;
        _iniValues["room_password"] = _yuzuPage.Password;
        var room = _yuzuPage.Fields;
        bool changed = false;
        foreach (var (key, value) in new[] { ("room_server", room.Server), ("room_nickname", room.Nickname), ("room_format", room.Profile) })
            if (_iniValues.GetValueOrDefault(key, "") != value) { _iniValues[key] = value; _changed.Add(key); changed = true; }
        if (changed) PersistSettings();
    }
    void PaintYuzuRoom(Graphics g, int width, int height)
    {
        PaintSectionHead(g, "05 / SETTINGS", "YUZU ROOM");
        if (_yuzuPage == null) return;
        var bounds = new Rectangle((int)(Gutter * _s), (int)(212 * _s), width - (int)(2 * Gutter * _s), (int)(450 * _s));
        if (_yuzuPage.Bounds != bounds) { _yuzuPage.Bounds = bounds; _yuzuPage.LayoutPage(_s); }
        bool modal = _shaderPrompt || _pluginPrompt || _newModsPrompt || BootScreenOn || _rebuildPrompt || _sharePrompt || _checkModsPrompt;
        _yuzuPage.Visible = !modal;
    }
}
