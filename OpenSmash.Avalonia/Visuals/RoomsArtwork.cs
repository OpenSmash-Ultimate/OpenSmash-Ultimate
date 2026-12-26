// The optional yuzu-compatible room client (main's YuzuRoomPage/RoomButton/LauncherForm.Yuzu), Windows only:
// Settings > Online > Online mode's Yuzu room lists the room's rows (SettingsDefinitions.cs), and Play with it opens the
// "rooms" view, which connects and shows how it goes. tools/yuzu_client.ps1 prepares and starts the game.
// Text inputs are Avalonia TextBox overlays, like _username/_settingEdit; the rest is painted.
using System.Diagnostics;
using System.Drawing;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash.Core;
using OpenSmash.Launcher;

[assembly: InternalsVisibleTo("OpenSmash.Tests")]

namespace OpenSmash.Visuals;

public sealed partial class ClassicSurface
{
    internal static bool? RoomsHere;   // (tests: as on Windows)
    public static bool RoomsSupported => RoomsHere ?? OperatingSystem.IsWindows();
    TextBox? _roomServer, _roomNick, _roomPassword;
    readonly Rect[] _roomRects = new Rect[3];
    double _roomFont = 16;
    readonly Queue<string> _roomRecent = new();
    string _roomProfile = "eden", _roomStatus = "Enter the room's address, then connect.";
    string? _roomConnError;
    bool _roomError, _roomBusy;
    Process? _roomGame;
    StreamReader? _roomLog;
    DispatcherTimer? _roomTimer;

    public bool RoomGameRunning => _roomGame is { HasExited: false };
    public bool RoomBusy => _roomBusy;
    public string RoomStatus => _roomStatus;
    internal string RoomProfile => _roomProfile;
    internal TextBox RoomField(string name) { EnsureRooms(); return name switch { "server" => _roomServer!, "nickname" => _roomNick!, _ => _roomPassword! }; }

    void EnsureRooms()
    {
        if (_roomServer != null) return;
        TextBox Box(string name, string placeholder, int max, bool secret)
        {
            var box = new TextBox { Name = name, PlaceholderText = placeholder, MaxLength = max, IsVisible = false,
                PasswordChar = secret ? '\u2022' : default, FontFamily = _settingEdit.FontFamily,
                Background = Avalonia.Media.Brushes.Transparent, Foreground = Avalonia.Media.Brush.Parse(Hex(OptInk)), PlaceholderForeground = Avalonia.Media.Brush.Parse(Hex(Color.FromArgb(255, 110, 119, 127))),
                BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(0), Padding = new Thickness(1, 0), MinHeight = 0,
                VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center };
            box.CaretBrush = box.Foreground; Bare(box);
            box.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) { _ = RoomLaunch(false); e.Handled = true; }
                else if (e.Key == Key.Escape) { Focus(); Navigate("settings"); e.Handled = true; }
            };
            box.GotFocus += (_, _) => InvalidateVisual(); box.LostFocus += (_, _) => InvalidateVisual();
            LogicalChildren.Add(box); VisualChildren.Add(box);
            return box;
        }
        _roomServer = Box("server", "room.example:24872", 255, false);
        _roomNick = Box("nickname", "", 20, false);
        _roomPassword = Box("password", "", 255, true);
        // (Tab goes straight into them: the frame goes along, instead of staying on the button it was on)
        foreach (var (box, i) in new[] { _roomServer, _roomNick, _roomPassword }.Select((b, i) => (b, i))) box.GotFocus += (_, _) => { if (_keys) { _hover = "rooms:field:" + i; InvalidateVisual(); } };
        if (Project == null) return;
        try
        {
            var saved = YuzuRoomSettings.Load(Project.Root);
            _roomServer.Text = saved.Server; _roomNick.Text = saved.Nickname; _roomProfile = saved.Profile;
            if (_roomProfile is not ("eden" or "yuzu")) SetRoomStatus("The saved room format isn't supported. Choose another one below.", true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        { _roomNick.Text = "OpenSmash"; SetRoomStatus("Saved settings could not be read: " + e.Message, true); }
    }

    // Called from UpdateNativeControls and ArrangeOverride.
    void UpdateRoomControls()
    {
        if (_roomServer == null) return;
        bool on = !IsInstaller && _view == "rooms" && !HasPrompt, edit = !_roomBusy && !RoomGameRunning;
        foreach (var box in new[] { _roomServer, _roomNick!, _roomPassword! }) { box.IsVisible = on; box.IsEnabled = edit; }
    }
    void ArrangeRooms()
    {
        if (_roomServer == null) return;
        var boxes = new[] { _roomServer, _roomNick!, _roomPassword! };
        for (int i = 0; i < 3; i++) { boxes[i].FontSize = _roomFont; boxes[i].Measure(_roomRects[i].Size); boxes[i].Arrange(_roomRects[i]); }
    }

    // As a page of Settings: its rows at the left, how it stands on a card at the right (under them in a narrow window),
    // and Connect & play in the corner. A line under the rows is about the chosen one.
    void PaintRooms(Graphics g, int W, int H)
    {
        PaintSectionHead(g, "Yuzu room", sub: true);
        EnsureRooms();
        float s = _s, pw = Math.Min(W - 2 * Gutter * s, 1180 * s), x = (W - pw) / 2, top = ContentTop * s, bottom = H - (StatusH + 54) * s;
        bool stacked = pw < 780 * s, edit = !_roomBusy && !RoomGameRunning, tight = stacked && bottom - top < 560 * s;
        float w = stacked ? pw : pw * .57f, rh = (tight ? 50 : 62) * s, step = rh + (tight ? 7 : 10) * s, ctlH = 38 * s, ctlW = Math.Min(330 * s, w * (stacked || w > 560 * s ? .5f : .46f)), ctlX = x + w - ctlW - 20 * s, split = ctlX - 26 * s;
        (string Mark, string Name)[] rows = [("room_server", "Server"), ("room_nickname", "Nickname"), ("room_password", "Password"), ("room_format", "Room format")];
        TextBox[] boxes = [_roomServer!, _roomNick!, _roomPassword!];
        int lit = Array.FindIndex(boxes, b => b.IsFocused);
        if (lit < 0) lit = _hover.StartsWith("rooms:field:") ? _hover[^1] - '0' : _hover is "rooms:eden" or "rooms:legacy" ? 3 : -1;
        foreach (int i in Enumerable.Range(0, rows.Length).OrderBy(i => i == lit))   // (the chosen one last: its frame lies over its neighbours)
        {
            float y = top + i * step, cy = y + (rh - ctlH) / 2; string id = "rooms:field:" + i;
            var (names, npx, _) = OptName(rows[i].Name, 25 * s, split - x - OptNameLeft(rh, true) - 26 * s);
            OptRow(g, x, y, w, rh, split, RowMark(rows[i].Mark), names, npx, i == lit, i == lit ? OptSince("rooms:" + i) : 1, edit);
            if (i == 3)
            {
                float gap = 12 * s, each = (ctlW - gap) / 2;
                foreach (var (choice, name, on, cx) in new[] { ("rooms:eden", "Eden", _roomProfile == "eden", ctlX), ("rooms:legacy", "Yuzu", _roomProfile == "yuzu", ctlX + each + gap) })
                {
                    if (_keys && _hover == choice) using (var p = ArtworkTheme.RoundRect(cx - 7 * s, cy - 7 * s, each + 14 * s, ctlH + 14 * s, 9 * s)) using (var b = new SolidBrush(A(Vivid(PageColor())))) g.FillPath(b, p);
                    OptPill(g, name, cx, cy, each, ctlH, on, edit, over: Hov(choice, _hover == choice));
                    if (edit) AddHit(choice, cx, cy, each, ctlH); else AddCant(choice, WhyCant(choice), cx, cy, each, ctlH);
                }
                continue;
            }
            using (new Scheme(ArtworkTheme, Color.White, OptInk, Slate)) SettingsBox(g, ctlX, cy, ctlW, ctlH, Hov(id, _hover == id), boxes[i].IsFocused, edit);
            if (edit) AddHit(id, x, y, w, rh); else AddCant(id, WhyCant(id), x, y, w, rh);   // (CantUse.cs)
            var r = new Rect((ctlX + 14 * s) / _pixelScale, (cy + 5 * s) / _pixelScale, Math.Max(1, (ctlW - 28 * s) / _pixelScale), 28 * s / _pixelScale);
            if (r != _roomRects[i] || Math.Abs(_roomFont - 17 * s / _pixelScale) > .01) { _roomRects[i] = r; _roomFont = 17 * s / _pixelScale; Dispatcher.UIThread.Post(InvalidateArrange); }
        }
        float at = top + 4 * step + 2 * s, bh = 46 * s, bw = Math.Min(Math.Max(230 * s, NameWidth("Check setup", 16.5f * s) + 64 * s), (w - 26 * s) / 2);
        string note = lit == 3 ? "Eden fits most rooms. Yuzu is for older ones." : "Your password is never saved. Everyone needs the same OpenSmash version: not checked here.";
        if (tight) at += 6 * s;
        else { ArtworkTheme.DrawWrapped(g, note, FB(16 * s), A(ArtworkTheme.Muted), x, at, w, 44 * s); at += 54 * s; }
        OptButton(g, "rooms:check", "Check setup", "opt:wrench", x + EdgeIn * s, at, bw, bh, edit, beside: "Save");
        OptButton(g, "rooms:save", "Save", "check", x + (18 + EdgeIn) * s + bw, at, bw, bh, edit, beside: "Check setup");

        float cardX = stacked ? x : x + w + 34 * s, cardW = stacked ? pw : pw - w - 34 * s, cardY = stacked ? at + bh + 22 * s : top;
        float logs = (cardW - 62 * s) / 2 - 55 * s;   // (what each log's name gets, beside the other)
        bool pile = !stacked && (cardW < 400 * s || Math.Max(NameWidth("Connection log", 13 * s), NameWidth("Setup log", 13 * s)) > logs);
        float cardH = Math.Max(150 * s, stacked || pile ? bottom - cardY : at + bh - top);
        // (what to do, with the size it is written in and the space after it)
        (string Text, float Size, bool Bold, float After)[] steps = [("1. Connect to the room", 17, true, 0), ("Use the same server as your friends.", 15, false, 10), ("2. Open local wireless", 17, true, 0),
            ("In the game, create a room or join one from the list.", 15, false, 10), ("Mods that are on are used. Rollback and run-ahead are off.", 15, false, 0)];
        string status = OpenSmash.Launcher.UiLocale.Message(_roomStatus);
        float High(string text, float size, bool bold, float wide) => g.MeasureString(OpenSmash.Launcher.UiLocale.Text(text), FB(size * s, bold), (int)wide).Height + 2 * s;
        if (!stacked && _roomRecent.Count == 0 && !_roomError)   // (as low as the rows beside it, or lower where the words need it)
            cardH = Math.Clamp((68 + (pile ? 120 : 62) + 14 + steps.Sum(p => p.After)) * s + High(status, 16.5f, false, cardW - 48 * s) + steps.Sum(p => High(p.Text, p.Size, p.Bold, cardW - 48 * s)), at + bh - top, Math.Max(at + bh - top, bottom - cardY));
        string state = _roomError ? "Needs attention" : _roomBusy ? "Preparing" : RoomGameRunning ? "Game session" : "Ready to connect";
        OptCard(g, cardX, cardY, cardW, cardH, _roomError ? "opt:warn" : _roomBusy ? "retry" : RoomGameRunning ? "play" : "opt:link", state, _roomError ? Color.FromArgb(255, 196, 40, 34) : null);
        float tx = cardX + 24 * s, all = cardW - 48 * s, side = Math.Min(230 * s, all * .46f), tw = tight ? all - side - 18 * s : all, ty = cardY + (tight ? 62 : 68) * s;
        float end = cardY + cardH - (tight ? 8 : pile ? 120 : 62) * s;   // (the two logs stand at its foot, or at its right in a short window)
        float Para(string text, float size, bool bold, Color c, float after, bool whole = false)
        {
            var f = FB(size * s, bold); float h = High(text, size, bold, tw);
            if (ty + (whole ? h - 4 * s : Math.Min(h, size * 1.5f * s)) > end) { if (whole) ty = end; return 0; }   // (no half of a hint, and none after one left out)
            ArtworkTheme.DrawWrapped(g, text, f, A(c), tx - 2 * s, ty, tw, Math.Min(h, end - ty)); ty += h + after * s; return h;
        }
        float said = 16.5f; while (said > 12.5f && High(status, said, _roomError, tw) > end - ty) said -= .5f;   // (all of it, a little smaller in a short window)
        Para(status, said, _roomError, _roomError ? Color.FromArgb(255, 176, 32, 28) : OptInk, 14);
        if (_roomRecent.Count > 0)
        {
            int fit = Math.Max(0, (int)((end - ty) / (18 * s)));
            foreach (string line in _roomRecent.TakeLast(Math.Min(9, fit)).ToArray()) { ArtworkTheme.DrawText(g, line, FM(12 * s), A(ArtworkTheme.Muted), tx - 2 * s, ty, tw, 18 * s, localize: false); ty += 18 * s; }
        }
        else if (!_roomError)
        {
            for (int i = 0; i < steps.Length; i++)
            {
                var p = steps[i]; if (p.Bold && ty + High(p.Text, p.Size, true, tw) + High(steps[i + 1].Text, 15, false, tw) - 4 * s > end) break;   // (a step with its line, or not at all)
                Para(p.Text, p.Size, p.Bold, p.Bold ? OptInk : ArtworkTheme.Muted, p.After, true);
            }
        }
        float lh = 38 * s, lw = tight ? side : pile ? all : (all - 14 * s) / 2, foot = cardY + cardH - (tight ? 8 : 16) * s - lh;
        bool under = tight || pile; float lx = tight ? tx + all - side : tx;
        OptButton(g, "rooms:log:connection", "Connection log", "opt:page", lx, under ? foot - lh - (pile ? 14 : 8) * s : foot, lw, lh, true, beside: "Setup log");
        OptButton(g, "rooms:log:setup", "Setup log", "opt:page", under ? lx : lx + lw + 14 * s, foot, lw, lh, true, beside: "Connection log");
        _corner = ("rooms:connect", "Connect & play", "play", edit);
    }

    bool RoomFieldFocused => _roomServer is { IsFocused: true } || _roomNick is { IsFocused: true } || _roomPassword is { IsFocused: true };
    // Up and Down leave the box that is typed in; the rest is as on every page of buttons (PadMenu.cs).
    bool HandleRoomsKey(Key key)
    {
        var boxes = new[] { _roomServer, _roomNick, _roomPassword }; int typing = Array.FindIndex(boxes, b => b is { IsFocused: true });
        if (typing < 0) { if (HandleFocusKey(key)) return true; if (key is not (Key.Left or Key.Right)) return false; Bump(key); return true; }   // (Feel.cs)
        if (key is not (Key.Up or Key.Down)) return false;
        _hover = "rooms:field:" + typing; _keys = true; Focus();
        return HandleFocusKey(key);
    }
    void EditRoomField(int i)
    {
        var box = new[] { _roomServer!, _roomNick!, _roomPassword! }[i];
        if (!_padKey) { box.Focus(); box.SelectAll(); return; }
        _boardBack = _hover;
        OpenBoard(new[] { "Server", "Nickname", "Password (not saved)" }[i], box.Text ?? "", box.MaxLength, i == 2, v => box.Text = v);
    }

    bool ActivateRooms(string id)
    {
        if (id == "nav:rooms")
        {
            if (RoomsSupported && Project != null && (!Busy || _roomBusy)) { EnsureRooms(); Navigate("rooms"); }
            return true;
        }
        if (!id.StartsWith("rooms:")) return false;
        bool edit = !_roomBusy && !RoomGameRunning;
        switch (id)
        {
            case "rooms:eden" when edit: _roomProfile = "eden"; break;
            case "rooms:legacy" when edit: _roomProfile = "yuzu"; break;
            case "rooms:field:0" or "rooms:field:1" or "rooms:field:2" when edit: EditRoomField(id[^1] - '0'); break;
            case "rooms:save" when edit: SaveRoom(); PullRoomFields(); break;
            case "rooms:connect": _ = RoomLaunch(false); break;
            case "rooms:check": _ = RoomLaunch(true); break;
            case "rooms:log:connection": OpenRoomLog("yuzu-client.log"); break;
            case "rooms:log:setup": OpenRoomLog("yuzu-ui-prepare.log"); break;
        }
        return true;
    }

    // Play with Online mode's Yuzu room: the rows checked, then the room page connects with them (and the row's password).
    public void PlayRoom()
    {
        if (Project == null || !RoomsSupported) return;
        CommitEdit(); if (!_settingsLoaded) LoadSettings();
        if (_roomBusy || RoomGameRunning) { Navigate("rooms"); return; }
        var room = RoomRowSettings();
        if (room.Validate(GetSetting("room_password")) is string error) { Alert("Check your room", error); return; }
        try { room.Save(Project.Root); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Alert("Could not save", e.Message); return; }
        PushRoomFields();
        Navigate("rooms");
        _ = RoomLaunch(false);
    }
    // The rows into the page's fields (when it is not connecting), and the page's back into the rows when it is left.
    void PushRoomFields()
    {
        EnsureRooms();
        if (_roomBusy || RoomGameRunning) return;
        _roomServer!.Text = GetSetting("room_server"); _roomNick!.Text = GetSetting("room_nickname"); _roomPassword!.Text = GetSetting("room_password");
        if (GetSetting("room_format") is "eden" or "yuzu") _roomProfile = GetSetting("room_format");
    }
    void PullRoomFields()
    {
        if (_roomServer == null || Project == null || !_settingsLoaded) return;
        _iniValues["room_password"] = _roomPassword!.Text ?? "";
        bool changed = false;
        foreach (var (key, value) in new[] { ("room_server", (_roomServer.Text ?? "").Trim()), ("room_nickname", _roomNick!.Text ?? ""), ("room_format", _roomProfile) })
            if (GetSetting(key) != value) { _iniValues[key] = value; _changedSettings.Add(key); changed = true; }
        if (changed) try { WriteSettingsFiles(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    YuzuRoomSettings ReadRoomSettings() => new() { Server = (_roomServer?.Text ?? "").Trim(), Nickname = _roomNick?.Text ?? "", Profile = _roomProfile };
    void SetRoomStatus(string text, bool error) { _roomStatus = text; _roomError = error; InvalidateVisual(); }
    void SaveRoom()
    {
        if (Project == null) return;
        try { ReadRoomSettings().Save(Project.Root); SetRoomStatus("Saved. Your password is never saved.", false); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { SetRoomStatus(e.Message, true); }
    }
    void OpenRoomLog(string name)
    {
        if (Project == null) return;
        string path = Project.PathIn("build", name);
        if (!File.Exists(path)) { SetRoomStatus("No log yet. Run Check setup or Connect & play first.", false); return; }
        try { Commands.OpenPath(path); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { SetRoomStatus(e.Message, true); }
    }
    void SetRoomBusy(bool busy) { _roomBusy = busy; UpdateRoomControls(); InvalidateVisual(); }

    internal async Task RoomLaunch(bool checkOnly)
    {
        if (_roomBusy || RoomGameRunning || Project == null) return;
        EnsureRooms();
        string repo = Project.Root, password = _roomPassword!.Text ?? "";
        var settings = ReadRoomSettings();
        if (settings.Validate(password) is string error) { SetRoomStatus(error, true); return; }
        _roomConnError = null; _roomRecent.Clear(); SetRoomBusy(true);
        SetRoomStatus(checkOnly ? "Checking setup and preparing plugins\u2026" : "Preparing game and client libraries\u2026", false);
        try
        {
            if (!checkOnly)
            {
                if (GameRunning) throw new IOException("Close the current game before starting a room session.");
                if (!ValidateSettingsForPlay()) throw new IOException("Game settings could not be saved.");
            }
            Directory.CreateDirectory(Path.Combine(repo, "build"));
            using var output = new StreamWriter(Path.Combine(repo, "build", "yuzu-ui-prepare.log"), false, new System.Text.UTF8Encoding(false)) { AutoFlush = true };
            if (!checkOnly && OperatingSystem.IsLinux()) PowerSession.BeforeGame();
            var game = await YuzuRoomLaunch.RunAsync(settings.StartInfo(repo, password, checkOnly), line =>
            {
                lock (output) output.WriteLine(line);
                Dispatcher.UIThread.Post(() => { if (_roomRecent.Count >= 60) _roomRecent.Dequeue(); _roomRecent.Enqueue(line); InvalidateVisual(); });
            });
            if (checkOnly) SetRoomStatus("Setup is ready. No connection was made and room settings were not changed.", false);
            else
            {
                _roomGame?.Dispose(); _roomGame = game;   // (the password stays for this run: Settings > Online's Room password row)
                _roomLog?.Dispose(); _roomLog = null;
                if (game == null || game.HasExited) { _roomConnError = YuzuRoomLaunch.EarlyExitMessage(repo); SetRoomStatus(_roomConnError, true); return; }
                SetRoomStatus("Game started. Waiting for the room connection\u2026", false);
                _roomTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(700), DispatcherPriority.Background, (_, _) => PollRoomGame());
                _roomTimer.Start(); ActionRequested?.Invoke("room:playing"); PollRoomGame();
            }
        }
        catch (Exception e)
        {
            Dispatcher.UIThread.Post(() => { _roomRecent.Enqueue(e.Message); InvalidateVisual(); });
            string summary = e.Message.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "Unknown error";
            SetRoomStatus("Could not start: " + (summary.Length > 160 ? summary[..160] + "\u2026" : summary), true);
        }
        finally { SetRoomBusy(false); }
    }
    void PollRoomGame()
    {
        if (Project == null) return;
        try
        {
            string path = Project.PathIn("build", "yuzu-client.log");
            if (_roomLog == null && File.Exists(path)) _roomLog = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            // Limit each tick so a busy runtime cannot freeze the page.
            for (int i = 0; i < 250 && _roomLog != null; i++)
            {
                string? line = _roomLog.ReadLine(); if (line == null) break;
                if (YuzuRoomLaunch.ConnectionError(line) is string error) _roomConnError = error;
                if (YuzuRoomLaunch.RoomStatus(line) is string text) SetRoomStatus(text, _roomConnError != null);
            }
            if (!RoomGameRunning)
            {
                _roomTimer?.Stop(); _roomLog?.Dispose(); _roomLog = null; ActionRequested?.Invoke("room:over");
                SetRoomStatus(_roomConnError ?? "Game closed. You can change settings and connect again. See the connection log if it exited unexpectedly.", _roomConnError != null);
                UpdateRoomControls();
            }
        }
        catch (IOException) { /* A running game may briefly hold or rotate its log. Try next tick. */ }
    }
}
