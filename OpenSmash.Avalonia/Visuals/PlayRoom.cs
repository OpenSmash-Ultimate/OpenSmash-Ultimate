// The private room, a menu under Vanilla's, Modded's and HDR's: two large panels, Host and Join, and behind Join the page where a
// friend's room code goes in. MainWindow.HostJoin.cs asks the host or the router and starts the game.
using System.Drawing;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using OpenSmash.Core;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    // A menu's name says where it is: "vanilla", "vanilla/room", "vanilla/room/code".
    static string PanelOf(string menu) => menu.Split('/')[0];
    static string MenuAbove(string menu) => menu.LastIndexOf('/') is var at and > 0 ? menu[..at] : "";
    // The choice that opens a menu from the one above it, and the mark on it, which becomes the white behind the menu.
    static string WayInto(string menu) => menu.EndsWith("/code") ? "play:room:join" : PanelOf(menu) == "hdr" ? "hdr:room" : "play:" + PanelOf(menu) + ":room";
    static string MenuKind(string menu) => menu.EndsWith("/code") ? "join" : menu.EndsWith("/room") ? "room" : menu;

    PlayMenu? MenuOf(string id, PlayMenu[] menus) => RoomMenuOf(id, menus) is { } menu ? WhileShut(menu) : null;   // (ShaderProgress.cs)
    PlayMenu? RoomMenuOf(string id, PlayMenu[] menus)
    {
        if (menus.FirstOrDefault(m => m.Id == PanelOf(id)) is not { } panel) return null;
        if (id == panel.Id) return panel;
        bool on = !Taken;   // (not dimmed for the moment before the page says that it asks: ActivateRoom does nothing then)
        // (while the host or the router is asked: what is being done, and a way to stop it)
        bool host = !id.EndsWith("/code");   // (each as large as the tile it takes the place of)
        PlayItem doing = new("", _roomDoing, "", host || !_playRows), stop = new("play:room:stop", "Cancel", "Go back without starting the game.", host, Icon: "cancel");
        if (!host)
        {
            PlayItem code = new("play:room:code", "Room code", "Type or paste your friend's room code.", true, on);
            return new(id, "Join", "", RoomLooking ? "" : _roomSays != "" ? _roomSays : _roomTyped == "" ? "Your friend gets the code when they host." : "", RoomLooking ? [code, doing, stop] :
            [
                code,
                new("play:room:paste", "Paste code", "A whole message with the code in it works too.", On: on),
                new("play:room:go", "Join", "In the game: Local Wireless > Rooms List.", On: on),
            ]);
        }
        // (the line under the two is about the one that is chosen)
        bool join = !RoomLooking && _playOpen == id && _sel == 1; string same = panel.Id == "mods" ? "Everyone in the room needs the same mods." : "";
        string trust = UiLocaleText("Send it only to people you trust: it holds your internet address.");
        return new(id, "Private room", "", join ? "Your friend gets the code when they host." : "The game copies your room code when it starts.", RoomLooking ? [doing, stop] :
        [
            new("play:room:host", "Host", "In the game: Local Wireless > Create a Room.", true, on),
            new("play:room:join", "Join", "Type or paste your friend's room code.", true, on),
        ], join ? same : same != "" ? trust + "\n" + UiLocaleText(same) : trust);
    }

    // Two buttons of the size of Vanilla's, one over the other, beside the logo in a head of the room's mark. The code's page is laid out alike, with its own mark whole.
    static MenuLook RoomLook => new(_ =>
        [[(168, 106), (708, 144), (702, 316), (138, 292)], [(136, 314), (700, 338), (680, 498), (112, 496)]],
        (13.5f, 17), (1022, 272), (35, 17), (1702, 240), 0, new(800, 40, 444, 464), .5f, new(66, 520, 770, 76), Big: .7f, Behind: "room");
    static MenuLook CodeLook => new(_ =>
        [[(158, 130), (836, 160), (826, 316), (134, 306)], [(132, 328), (470, 333), (452, 458), (114, 460)], [(496, 333), (824, 338), (814, 454), (478, 458)]],
        (23, 24), (1040, 292), (44, 24), (1181, 287), 0, default, 0, new(106, 486, 720, 60), Behind: "join");

    // ---- the code ----
    const int CodeLetters = 10;
    string _roomTyped = ""; bool _roomWrong; object? _roomAsking;
    string _roomSays = "";     // (what is wrong with the code or the paste, below it)
    bool _roomKept;            // (the code is an earlier one or was tried, untouched since: what is typed takes its place)
    string _roomDoing = ""; double _roomAskedAt;
    // An answer that comes at once is not worth a change of the page.
    bool RoomLooking => _roomAsking != null && !HasPrompt && Now - _roomAskedAt >= .2;
    bool CodeOpen => !IsInstaller && _view == "play" && _playOpen.EndsWith("/code");

    /// <summary>the way to play that the open room menu belongs to</summary>
    public string RoomPanel => PanelOf(_playOpen);
    public string RoomCode => _roomTyped.Length == CodeLetters ? _roomTyped[..5] + "-" + _roomTyped[5..] : _roomTyped;
    /// <summary>the menu waits for the host's or the router's answer and says what is being done; it can be stopped or left meanwhile, and RoomAsked is false from then on</summary>
    public object RoomAsk(string doing) { _roomDoing = doing; _roomAsking = new(); RoomAskAgain(_roomAsking); return _roomAsking; }
    public void RoomAskAgain(object asked)
    {
        if (!RoomAsked(asked)) return;
        _roomKept = CodeOpen; _roomAskedAt = Now; _hover = ""; _sel = CodeOpen ? 2 : 0; InvalidateVisual();
        Avalonia.Threading.DispatcherTimer.RunOnce(InvalidateVisual, TimeSpan.FromMilliseconds(220));
    }
    public bool RoomAsked(object asked) => ReferenceEquals(asked, _roomAsking);
    public void RoomAskEnd(object asked) { if (RoomAsked(asked)) RoomStop(); }
    void RoomStop() { _roomAsking = null; _hover = ""; _sel = CodeOpen ? 2 : 0; InvalidateVisual(); }

    /// <summary>a question about the answer: "yes", "mid", "also" or "no"</summary>
    public Task<string> RoomWarn(string title, string text, string yes, string mid = "", string small = "", bool main = false, string also = "")
    {
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _modal = new Prompt { Title = title, Body = text, Small = small, Main = main, Yes = yes, Mid = mid, Also = also, No = "Back", OnYes = () => answer.TrySetResult("yes"), OnMid = () => answer.TrySetResult("mid"), OnAlso = also == "" ? null : () => answer.TrySetResult("also"), OnNo = () => answer.TrySetResult("no") };
        UpdateNativeControls(); InvalidateVisual();
        return answer.Task;
    }

    /// <summary>hosting is not possible as things are: why, and what to do. "yes" a lobby code instead, "also" host anyway, "mid" that and no warning again, "no"</summary>
    public Task<string> RouterWarn(bool behindAnother)
    {
        var answer = RoomWarn(behindAnother ? "Your router is behind another one" : "Your router did not open the port",
            behindAnother ? "Your router opened the port, but your internet provider's box is in front of it and keeps friends out. A lobby code works without an open port." : "Friends outside your network may not be able to join. A lobby code works without an open port.",
            "Use a lobby code", "Don't warn again",
            behindAnother ? "To host here all the same: put that box in bridge mode, or forward UDP port 39420 in it to your router." : "To host here all the same: turn on UPnP in your router, or forward UDP port 39420 to this PC.", main: true, also: "Host anyway");
        return answer;
    }
    /// <summary>Online mode on Private lobby, with the player's code or a new one, and what the friends have to do; the code, "" when it could not be set</summary>
    public string UseLobbyCode()
    {
        if (!_settingsLoaded) LoadSettings();
        ChangeSetting("lobby", "private");
        string code = GetSetting("code").Replace(" ", "");
        if (code == "") ChangeSetting("code", code = OpenSmash.Core.PrivatePlay.NewLobbyCode());
        if (HasPrompt || GetSetting("lobby") != "private") return "";   // (it could not be saved, and that is said)
        OnlineRow("code");
        _modal = new Prompt { Title = "Your lobby code", Main = true, Body = OpenSmash.Launcher.UiLocale.Format("{0} is your lobby code, and it is copied: send it to your friends. They choose Settings > Online > Private lobby and type it too.", code),
            Small = "Then everyone starts the game and goes to Local Wireless. If you don't see each other, choose the same Server region. Official servers brings you back to everyone's lobby." };
        UpdateNativeControls(); InvalidateVisual();
        return code;
    }

    /// <summary>opens the private room's menu under a panel's</summary>
    public void OpenRoomMenu(string panel) { if (!Busy) OpenPlayMenu(panel + "/room"); }

    void OpenRoomCode()
    {   // (with the code that was last joined)
        if (_roomTyped.Length != CodeLetters || _roomWrong) _roomTyped = Project == null ? "" : CodeOnly(MainWindow.JoinedCode(Project));
        _roomWrong = false; _roomSays = ""; OpenPlayMenu(PanelOf(_playOpen) + "/room/code");
        _roomKept = _roomTyped.Length == CodeLetters;
        if (_roomKept) _sel = 2;
        _codeBoardDue = _padKey && _roomTyped == "";
    }
    // With a controller the code is the only thing to do there: its keyboard comes up by itself once the page has arrived.
    bool _codeBoardDue;
    void CodeBoardComes()
    {
        if (!_codeBoardDue || !CodeOpen) return;
        _codeBoardDue = false;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (CodeOpen && _roomTyped == "" && _roomAsking == null && _board == null && !Busy && !HasPrompt) OpenCodeBoard(); });   // (not while painting)
    }

    // (O is written 0, and I and L are 1, as the game reads them: no code has these letters)
    static string CodeOnly(string text) => string.Concat(OpenSmash.Core.PrivatePlay.CleanCode(text).Where(char.IsAsciiLetterOrDigit).Take(CodeLetters)).Replace('O', '0').Replace('I', '1').Replace('L', '1');
    // The letters that cannot be right: U is in no code, and the first one is 0 to 7. With none of them it is all of it.
    static bool BadLetter(string code, int i) => code[i] == 'U' || i == 0 && code[0] > '7';
    static bool IsCode(string typed) => typed.Length == CodeLetters && OpenSmash.Core.PrivatePlay.ReadRoomCode(typed, out _, out _);
    bool RoomRight()
    {
        if (IsCode(_roomTyped)) { _roomWrong = false; _roomSays = ""; return true; }
        int left = CodeLetters - _roomTyped.Length; _roomWrong = left == 0; _hover = ""; _sel = 0;
        _roomSays = left > 0 ? OpenSmash.Launcher.UiLocale.Format("A room code has {0} letters and digits.", CodeLetters) : "That is not a room code. Check it with your friend.";
        Refuse(Key.Right); InvalidateVisual(); return false;
    }

    void RoomType(string text)
    {
        if (_roomAsking != null) return;
        string more = CodeOnly(text), now = _roomKept ? "" : _roomTyped;
        if (more == "") { if (text.Any(c => c != '-' && !char.IsWhiteSpace(c) && !char.IsControl(c))) Refuse(Key.Right); return; }   // (a letter no code has, of another alphabet)
        _hover = ""; _keys = true;
        if (now.Length == CodeLetters) { _sel = _roomWrong ? 0 : 2; Refuse(Key.Right); return; }
        _roomTyped = CodeOnly(now + more); _roomWrong = _roomKept = false; _roomSays = ""; _sel = 0;
        if (_roomTyped.Length == CodeLetters && RoomRight()) _sel = 2;   // (a whole code: on to Join)
        InvalidateVisual();
    }
    void RoomErase(bool all = false)
    {
        if (_roomAsking != null) return;
        if (_roomTyped == "") { Bump(Key.Left); return; }
        _roomTyped = all ? "" : _roomTyped[..^1]; _roomWrong = _roomKept = false; _roomSays = ""; _hover = ""; _sel = 0; InvalidateVisual();
    }
    async void RoomPaste()
    {
        string copied = "";
        // (a clipboard that fails to answer must not end the launcher: this handler has no caller to catch it)
        try { if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard) copied = await clipboard.TryGetTextAsync() ?? ""; }
        catch (Exception) { }
        if (!CodeOpen || HasPrompt || _roomAsking != null) return;   // (left, or already on the way, while the clipboard was read)
        if (OpenSmash.Core.PrivatePlay.FindCode(copied) is { } code) { _roomTyped = ""; RoomType(code); return; }
        _roomSays = "There is no room code to paste. Copy it first."; _hover = ""; _sel = 1; Refuse(Key.Right); InvalidateVisual();
    }
    void RoomGo() { if (!StartShut() && RoomRight()) ActionRequested?.Invoke("room:join"); }

    bool ActivateRoom(string id)
    {
        switch (id)
        {
            case "play:room:host": if (!Busy && _roomAsking == null) ActionRequested?.Invoke("room:host"); return true;
            case "play:room:join": if (_roomAsking == null) OpenRoomCode(); return true;
            case "play:room:stop": if (Now - _roomAskedAt > .6) RoomStop(); return true;   // (not by the second half of a double click on what was there)
            case "play:room:code" when _padKey:   // (a controller has the keyboard on the screen: PadBoard.cs)
                if (!Busy && _roomAsking == null) OpenCodeBoard(); return true;
            case "play:room:code" when _used == UsedLast.Mouse: _hover = ""; _sel = 0; return true;   // (a click there is about to type)
            case "play:room:code":
            case "play:room:go": if (!Busy && _roomAsking == null) RoomGo(); return true;
            case "play:room:paste": RoomPaste(); return true;
            default: return false;
        }
    }

    // The ten places of the code on their tile, turned the way it is: the letters like the names of the menus, the next place framed.
    void PaintRoomCode(Graphics g, (float X, float Y)[] at, Color c, bool on) => PaintCode(g, at, c, on, _roomTyped, _roomWrong);
    void PaintCode(Graphics g, (float X, float Y)[] at, Color c, bool on, string typed, bool wrong)
    {
        float s = _s, w = (at[1].X - at[0].X + at[2].X - at[3].X) / 2, h = (at[3].Y - at[0].Y + at[2].Y - at[1].Y) / 2;
        var tile = new Perspective(w, h, new(at[0].X, at[0].Y), new(at[1].X, at[1].Y), new(at[2].X, at[2].Y), new(at[3].X, at[3].Y));
        float gap = w * .012f, dash = w * .05f, one = (w * .9f - 8 * gap - dash) / CodeLetters, high = Math.Min(h * .62f, one * 1.5f), y = (h - high) / 2, x = w * .05f;
        void Box(float l, float t, float r, float b, Color k)
        {   // (slanted like the tiles)
            float lean = high * .07f; (float X, float Y) P(float px, float py) => tile.At(px + lean * (1 - 2 * (py - y) / high), py) is var p ? (p.X, p.Y) : default;
            using var path = PolyPath([P(l, t), P(r, t), P(r, b), P(l, b)]); using var fill = new SolidBrush(A(k)); g.FillPath(fill, path);
        }
        for (int i = 0; i < CodeLetters; i++)
        {
            bool full = i < typed.Length, next = on && i == typed.Length, bad = wrong && full && (BadLetter(typed, i) || !typed.Select((_, j) => BadLetter(typed, j)).Any(b => b)); float k = 5 * s;
            if (next) Box(x - k, y - k, x + one + k, y + high + k, Color.FromArgb(255, 255, 244, 58));
            Box(x, y, x + one, y + high, next || !full ? Color.FromArgb(next ? 255 : 150, 12, 9, 6) : Color.FromArgb(215, 12, 9, 6));
            Box(x + one * .14f, y + high * .86f, x + one * .86f, y + high * .9f, bad ? Color.FromArgb(255, 255, 244, 58) : full ? ArtworkTheme.Fade(Color.White, .35f) : ArtworkTheme.Mix(c, Color.White, .6f));
            if (full)
            {
                string letter = typed[i].ToString(); float px = high * .66f; var (_, nw, ntop, cap) = NamePath(letter); float q = px / 100; var f = FH(px);
                using var p = new GraphicsPath(); p.AddString(letter, f.FontFamily, (int)f.Style, px, new PointF(x + (one - nw * q) / 2, y + high * .46f - (ntop + cap / 2) * q), ArtworkTheme.Typo);
                p.Warp(tile); InkName(g, p, px, bad ? Color.FromArgb(255, 255, 244, 58) : Color.White, 1, Color.Transparent);
            }
            x += one + gap;
            if (i == CodeLetters / 2 - 1) { Box(x + dash * .12f - gap * .5f, y + high * .46f, x + dash * .88f - gap * .5f, y + high * .54f, ArtworkTheme.Mix(c, Color.White, .8f)); x += dash - gap; }
        }
    }
}
