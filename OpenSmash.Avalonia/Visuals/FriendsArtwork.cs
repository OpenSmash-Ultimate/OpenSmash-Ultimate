// The themed Friends page inside Private Room: fits the launcher's slanted Smash UI,
// supports pre-launch Host/Guest room pairing (Invite / Ask to join), online/in-game status,
// and controller + keyboard navigation. Back / Escape returns to the Private Room menu.
using System.Drawing;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash.Core;
using OpenSmash.Launcher;

namespace OpenSmash.Visuals;

public sealed record FriendEntry(
    string Name,
    string Kind,
    bool Online,
    bool InGame,
    string? Code,
    bool Invited,
    string? PairKind,
    string? PairStatus,
    bool PairIncoming,
    bool PairHost,
    string? PairRoom);

public sealed record FriendPairState(
    bool Host,
    string Code,
    string? Peer,
    bool Pending,
    string Kind,
    bool OpenToAll);

public sealed partial class ClassicSurface
{
    TextBox? _friendsInput;
    Rect _friendsInputRect;
    double _friendsInputFont = 16;
    string _friendsPanel = "mods";
    string _friendsMe = "";
    string _friendsStatus = "Add a friend with their full OpenSmash name and four-digit tag.";
    bool _friendsError, _friendsBusy, _friendsVisible = true, _friendsCanHost;
    FriendEntry[] _friendsList = [];
    FriendPairState? _friendsPair;
    string _friendsSelected = "";
    float _friendsScroll, _friendsMaxScroll;

    public string FriendsPanel => _friendsPanel;
    public string FriendsInputText => _friendsInput?.Text?.Trim() ?? "";
    public void ClearFriendsInput() { if (_friendsInput != null) _friendsInput.Text = ""; }

    /// <summary>Opens the themed Friends view from the current Private Room menu.</summary>
    public void OpenFriendsPage(string panel, string accountDisplay)
    {
        _friendsPanel = string.IsNullOrEmpty(panel) ? "mods" : panel;
        _friendsMe = accountDisplay;
        _friendsScroll = 0;
        EnsureFriendsInput();
        if (_view == "play" && _playOpen != "")
            OpenFromPlay(_playOpen, "play:room:friends", "friends", () => Navigate("friends"));
        else
            Navigate("friends");
    }

    public void SetFriendsState(
        FriendEntry[] contacts,
        string status,
        bool error,
        bool busy,
        bool visible,
        bool canHost,
        FriendPairState? activePair)
    {
        _friendsList = SortFriends(contacts);
        _friendsStatus = status;
        _friendsError = error;
        _friendsBusy = busy;
        _friendsVisible = visible;
        _friendsCanHost = canHost;
        _friendsPair = activePair;
        if (_friendsSelected == "" || !_friendsList.Any(f => f.Name == _friendsSelected))
            _friendsSelected = _friendsList.FirstOrDefault()?.Name ?? "";
        UpdateFriendsControls();
        InvalidateVisual();
    }

    static FriendEntry[] SortFriends(FriendEntry[] contacts) => contacts
        .OrderBy(c => Priority(c))
        .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    static int Priority(FriendEntry c)
    {
        if (c.Kind == "friend" && c.PairStatus == "pending" && c.PairIncoming) return 0;
        if (c.Kind == "friend" && c.PairStatus == "accepted") return 1;
        if (c.Kind == "friend" && c.PairStatus == "pending") return 2;
        if (c.Kind == "friend" && OpenSmash.Core.PrivatePlay.IsLobbyRoom(c.Code)) return 3;
        if (c.Kind == "friend" && c.InGame) return 4;
        if (c.Kind == "friend" && c.Online) return 5;
        if (c.Kind == "received") return 6;
        if (c.Kind == "friend") return 7;
        if (c.Kind == "sent") return 8;
        return 9;
    }

    void EnsureFriendsInput()
    {
        if (_friendsInput != null) return;
        var box = new TextBox
        {
            Name = "friends_add_input",
            PlaceholderText = "Username#0000",
            MaxLength = 80,
            IsVisible = false,
            FontFamily = _settingEdit.FontFamily,
            Background = Avalonia.Media.Brushes.Transparent,
            Foreground = Avalonia.Media.Brush.Parse(Hex(OptInk)),
            PlaceholderForeground = Avalonia.Media.Brush.Parse(Hex(Color.FromArgb(255, 110, 119, 127))),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(1, 0),
            MinHeight = 0,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        box.CaretBrush = box.Foreground;
        Bare(box);
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { ActionRequested?.Invoke("friends:add"); e.Handled = true; }
            else if (e.Key == Key.Escape) { Focus(); GoBack(); e.Handled = true; }
        };
        box.GotFocus += (_, _) => { if (_keys) _hover = "friends:input"; InvalidateVisual(); };
        box.LostFocus += (_, _) => InvalidateVisual();
        LogicalChildren.Add(box);
        VisualChildren.Add(box);
        _friendsInput = box;
    }

    void UpdateFriendsControls()
    {
        if (_friendsInput == null) return;
        bool on = !IsInstaller && _view == "friends" && !HasPrompt;
        _friendsInput.IsVisible = on;
        _friendsInput.IsEnabled = !Taken && !_friendsBusy;
    }

    void ArrangeFriends()
    {
        if (_friendsInput == null) return;
        _friendsInput.FontSize = _friendsInputFont;
        _friendsInput.Measure(_friendsInputRect.Size);
        _friendsInput.Arrange(_friendsInputRect);
    }

    void FriendsWheel(double delta)
    {
        _friendsScroll = Math.Clamp(_friendsScroll - (float)delta * 48 * _s, 0, _friendsMaxScroll);
    }

    static string FriendStateLine(FriendEntry f) => f.Kind switch
    {
        "received" => "Incoming friend request",
        "sent" => "Friend request sent",
        "blocked" => "Blocked",
        _ when f.PairStatus == "accepted" => f.PairHost ? "Paired · You are Host" : "Paired · You are Guest",
        _ when f.PairStatus == "pending" && f.PairIncoming => f.PairKind == "join_request" ? "Asked to join you" : "Invited you to a room",
        _ when f.PairStatus == "pending" => f.PairKind == "join_request" ? "Join request sent" : "Invite sent — waiting",
        _ when OpenSmash.Core.PrivatePlay.IsLobbyRoom(f.Code) => f.InGame ? "In game · Hosting room" : "Hosting room",
        _ when f.InGame => "In game",
        _ when f.Online => "Online in launcher",
        _ => "Offline",
    };

    static Color FriendDotColor(FriendEntry f) => f.Kind switch
    {
        "blocked" => Color.FromArgb(255, 200, 56, 56),
        "received" => Color.FromArgb(255, 240, 174, 34),
        "sent" => Color.FromArgb(255, 136, 146, 158),
        _ when f.PairStatus == "accepted" => Color.FromArgb(255, 42, 198, 102),
        _ when f.PairStatus == "pending" => Color.FromArgb(255, 248, 192, 42),
        _ when OpenSmash.Core.PrivatePlay.IsLobbyRoom(f.Code) => Color.FromArgb(255, 42, 198, 102),
        _ when f.InGame => Color.FromArgb(255, 52, 186, 232),
        _ when f.Online => Color.FromArgb(255, 64, 152, 240),
        _ => Color.FromArgb(255, 132, 140, 150),
    };

    void PaintFriends(Graphics g, int W, int H)
    {
        PaintSectionHead(g, "Friends", sub: true);
        EnsureFriendsInput();
        float s = _s, pw = Math.Min(W - 2 * Gutter * s, 1220 * s), x = (W - pw) / 2;
        float top = ContentTop * s, bottom = H - (StatusH + 54) * s;
        bool stacked = pw < 840 * s, edit = !Taken && !_friendsBusy;
        float w = stacked ? pw : pw * .58f;
        Color accent = PageColor();

        // ---- Add friend row + toolbar ----
        float barH = 44 * s;
        float addBtnW = Math.Clamp(NameWidth("Add friend", 16.5f * s) + 66 * s, 150 * s, 210 * s);
        float boxW = Math.Max(140 * s, w - addBtnW - 14 * s);
        using (new Scheme(ArtworkTheme, Color.White, OptInk, Slate))
            SettingsBox(g, x, top, boxW, barH, Hov("friends:input", _hover == "friends:input"), _friendsInput!.IsFocused, edit);
        if (edit) AddHit("friends:input", x, top, boxW, barH);
        var r = new Rect((x + 14 * s) / _pixelScale, (top + 6 * s) / _pixelScale, Math.Max(1, (boxW - 28 * s) / _pixelScale), Math.Max(1, (barH - 12 * s) / _pixelScale));
        if (r != _friendsInputRect || Math.Abs(_friendsInputFont - 16.5 * s / _pixelScale) > .01)
        {
            _friendsInputRect = r;
            _friendsInputFont = 16.5 * s / _pixelScale;
            Dispatcher.UIThread.Post(InvalidateArrange);
        }
        OptButton(g, "friends:add", "Add friend", "opt:link", x + boxW + 14 * s, top, addBtnW, barH, edit);

        float toolY = top + barH + 12 * s, toolH = 38 * s;
        float refW = Math.Clamp(NameWidth("Refresh", 15.5f * s) + 56 * s, 120 * s, 165 * s);
        float visW = Math.Clamp(NameWidth("Appear offline", 15.5f * s) + 46 * s, 156 * s, 210 * s);
        OptButton(g, "friends:refresh", "Refresh", "retry", x, toolY, refW, toolH, edit);
        string visLabel = _friendsVisible ? "Online" : "Offline";
        if (_keys && _hover == "friends:visibility")
            using (var p = ArtworkTheme.RoundRect(x + refW + 12 * s - 6 * s, toolY - 6 * s, visW + 12 * s, toolH + 12 * s, 9 * s))
            using (var b = new SolidBrush(A(Vivid(accent)))) g.FillPath(b, p);
        OptPill(g, _friendsVisible ? "Online" : "Appear offline", x + refW + 12 * s, toolY, visW, toolH, _friendsVisible, edit, over: Hov("friends:visibility", _hover == "friends:visibility"));
        if (edit) AddHit("friends:visibility", x + refW + 12 * s, toolY, visW, toolH);
        if (_friendsMe != "")
        {
            float badgeX = x + refW + visW + 26 * s, badgeW = Math.Max(0, x + w - badgeX);
            if (badgeW > 80 * s)
                ArtworkTheme.DrawText(g, _friendsMe, FB(14.5f * s, true), A(ArtworkTheme.Muted), badgeX, toolY, badgeW, toolH, StringAlignment.Far, StringAlignment.Center, localize: false);
        }

        // ---- Friends list container ----
        float listTop = toolY + toolH + 14 * s;
        float listBottom = stacked ? Math.Min(bottom - 220 * s, listTop + 260 * s) : bottom;
        float listH = Math.Max(140 * s, listBottom - listTop);
        float rowH = 68 * s, rowGap = 9 * s, rowStep = rowH + rowGap;
        float totalH = _friendsList.Length == 0 ? 0 : _friendsList.Length * rowStep - rowGap + 12 * s;
        _friendsMaxScroll = Math.Max(0, totalH - listH);
        _friendsScroll = Math.Clamp(_friendsScroll, 0, _friendsMaxScroll);

        // Soft framed list backdrop matching Smash UI cards
        using (var bg = new SolidBrush(A(Color.FromArgb(225, 240, 243, 248))))
        using (var border = new Pen(A(ArtworkTheme.Fade(OptInk, .2f)), Math.Max(1, 1.5f * s)))
        using (var path = ArtworkTheme.RoundRect(x, listTop, w, listH, 10 * s))
        {
            g.FillPath(bg, path);
            g.DrawPath(border, path);
        }

        if (_friendsList.Length == 0)
        {
            float pad = 26 * s;
            string emptyTitle = _friendsBusy ? "Checking friends..." : _friendsError ? "Friends unavailable" : "No friends yet";
            PaintName(g, emptyTitle, x + w / 2, listTop + listH * .40f, 22 * s, OptInk, 0, Color.Transparent);
            ArtworkTheme.DrawWrapped(g, UiLocale.Message(_friendsStatus), FB(15.5f * s), A(_friendsError ? Color.FromArgb(255, 182, 34, 30) : ArtworkTheme.Muted), x + pad, listTop + listH * .48f, w - 2 * pad, listH * .42f);
        }
        else
        {
            var clip = g.Save();
            g.SetClip(new RectangleF(x + 2 * s, listTop + 2 * s, w - 4 * s, listH - 4 * s));
            float pad = 10 * s;
            float scrollBarW = _friendsMaxScroll > 0 ? 12 * s : 0;
            float innerW = w - 2 * pad - scrollBarW;
            for (int i = 0; i < _friendsList.Length; i++)
            {
                var f = _friendsList[i];
                float ry = listTop + 8 * s + i * rowStep - _friendsScroll;
                if (ry + rowH < listTop - 4 * s || ry > listTop + listH + 4 * s) continue;
                PaintFriendRow(g, f, x + pad, ry, innerW, rowH, edit, accent);
            }
            g.Restore(clip);

            if (_friendsMaxScroll > 0)
            {
                float barX = x + w - 10 * s, trackY = listTop + 10 * s, trackH = listH - 20 * s;
                float thumbH = Math.Max(28 * s, trackH * (listH / totalH));
                float thumbY = trackY + (trackH - thumbH) * (_friendsScroll / _friendsMaxScroll);
                using var tb = new SolidBrush(A(ArtworkTheme.Fade(OptInk, .32f)));
                using var tp = ArtworkTheme.RoundRect(barX, thumbY, 5 * s, thumbH, 3 * s);
                g.FillPath(tb, tp);
            }
        }

        // ---- Right column: Room Session card + Selected Friend card ----
        float cardX = stacked ? x : x + w + 28 * s;
        float cardW = stacked ? pw : pw - w - 28 * s;
        float cardY = stacked ? listBottom + 16 * s : top;
        float availH = Math.Max(180 * s, bottom - cardY);

        var selectedFriend = _friendsList.FirstOrDefault(f => f.Name == _friendsSelected);
        bool showDetailCard = !stacked && availH >= 420 * s;
        float sessionH = showDetailCard ? Math.Min(284 * s, availH * .60f) : availH;

        PaintFriendSessionCard(g, cardX, cardY, cardW, sessionH, edit, accent);
        if (showDetailCard)
            PaintSelectedFriendCard(g, selectedFriend, cardX, cardY + sessionH + 12 * s, cardW, bottom - (cardY + sessionH + 12 * s), edit, accent);

        // ---- Corner main action ----
        if (_friendsPair is { } pair)
        {
            string startLabel = pair.Host ? (pair.Pending ? "Start as host" : "Start as host") : "Start as guest";
            _corner = ("friends:start", startLabel, "play", edit);
        }
        else
        {
            _corner = ("friends:host_all", "Host for friends", "play", edit && _friendsCanHost);
        }
    }

    void PaintFriendRow(Graphics g, FriendEntry f, float x, float y, float w, float h, bool edit, Color accent)
    {
        float s = _s;
        string rowId = "friends:select:" + f.Name;
        bool selected = _friendsSelected == f.Name;
        bool hovered = _hover == rowId;
        bool incoming = f.Kind == "friend" && f.PairStatus == "pending" && f.PairIncoming;
        bool paired = f.Kind == "friend" && f.PairStatus == "accepted";

        if (hovered && _keys)
            SelectFrame(g, x, y, w, h, 1);

        Color fill = paired ? ArtworkTheme.Mix(Color.White, Color.FromArgb(255, 224, 248, 232), .9f)
            : incoming ? ArtworkTheme.Mix(Color.White, Color.FromArgb(255, 255, 246, 210), .9f)
            : selected ? Color.White
            : Color.FromArgb(255, 248, 250, 252);
        Color edge = paired ? Color.FromArgb(255, 36, 172, 88)
            : incoming ? Color.FromArgb(255, 234, 152, 22)
            : selected ? Vivid(accent)
            : ArtworkTheme.Fade(OptInk, .24f);

        using (var path = ArtworkTheme.RoundRect(x, y, w, h, 9 * s))
        using (var b = new SolidBrush(A(fill)))
        using (var pen = new Pen(A(edge), (selected || incoming || paired ? 2.4f : 1.3f) * s))
        {
            g.FillPath(b, path);
            g.DrawPath(pen, path);
        }

        // Slanted left accent stripe matching Smash Ultimate rows
        if (selected || incoming || paired)
        {
            var st = g.Save();
            using var clip = ArtworkTheme.RoundRect(x, y, w, h, 9 * s);
            g.SetClip(clip, CombineMode.Intersect);
            Poly(g, edge, (x, y), (x + 12 * s, y), (x + 6 * s, y + h), (x, y + h));
            g.Restore(st);
        }

        // Avatar disc + live status dot
        float av = 38 * s, avX = x + 18 * s, avY = y + (h - av) / 2;
        Color avColor = f.Kind == "blocked" ? Color.FromArgb(255, 110, 116, 124) : ArtworkTheme.Mix(accent, Slate, f.Online || paired ? .15f : .55f);
        using (var b = new SolidBrush(A(avColor))) g.FillEllipse(b, avX, avY, av, av);
        ArtworkTheme.DrawText(g, FirstLetter(f.Name), FB(av * .48f, true), A(Color.White), avX, avY, av, av, StringAlignment.Center, StringAlignment.Center, localize: false);
        float dot = 12 * s;
        using (var ring = new SolidBrush(A(fill))) g.FillEllipse(ring, avX + av - dot + 1 * s, avY + av - dot + 1 * s, dot + 2 * s, dot + 2 * s);
        using (var db = new SolidBrush(A(FriendDotColor(f)))) g.FillEllipse(db, avX + av - dot + 2 * s, avY + av - dot + 2 * s, dot, dot);

        // Action pills on the right
        var actions = RowActions(f);
        float pillH = 32 * s, pillGap = 7 * s, right = x + w - 12 * s;
        float actionsW = 0;
        var widths = new float[actions.Length];
        for (int i = 0; i < actions.Length; i++)
        {
            widths[i] = Math.Clamp(NameWidth(actions[i].Label, 13.5f * s) + 26 * s, 66 * s, 124 * s);
            actionsW += widths[i] + (i > 0 ? pillGap : 0);
        }
        float textX = avX + av + 14 * s;
        float textW = Math.Max(80 * s, right - actionsW - 12 * s - textX);

        ArtworkTheme.DrawText(g, f.Name, FB(17.5f * s, true), A(OptInk), textX, y + 10 * s, textW, 24 * s, StringAlignment.Near, StringAlignment.Center, localize: false);
        ArtworkTheme.DrawText(g, UiLocale.Text(FriendStateLine(f)), FB(13.5f * s), A(incoming ? Color.FromArgb(255, 174, 96, 10) : paired ? Color.FromArgb(255, 22, 134, 66) : ArtworkTheme.Muted), textX, y + 36 * s, textW, 20 * s, StringAlignment.Near, StringAlignment.Center, localize: false);

        // Row select hit covers the non-button area first so action pills take click priority
        AddHit(rowId, x, y, w, h);

        float px = right - actionsW;
        float py = y + (h - pillH) / 2;
        for (int i = 0; i < actions.Length; i++)
        {
            var act = actions[i];
            if (_keys && _hover == act.Id)
                using (var p = ArtworkTheme.RoundRect(px - 5 * s, py - 5 * s, widths[i] + 10 * s, pillH + 10 * s, 8 * s))
                using (var b = new SolidBrush(A(Color.FromArgb(255, 255, 214, 60)))) g.FillPath(b, p);
            OptPill(g, act.Label, px, py, widths[i], pillH, act.Primary, edit, over: Hov(act.Id, _hover == act.Id), px: 13.5f * s);
            if (edit) AddHit(act.Id, px, py, widths[i], pillH);
            px += widths[i] + pillGap;
        }
    }

    static (string Id, string Label, bool Primary)[] RowActions(FriendEntry f)
    {
        if (f.Kind == "received")
            return [("friends:accept:" + f.Name, "Accept", true), ("friends:remove:" + f.Name, "Decline", false)];
        if (f.Kind == "sent")
            return [("friends:remove:" + f.Name, "Cancel", false)];
        if (f.Kind == "blocked")
            return [("friends:unblock:" + f.Name, "Unblock", false)];

        // Accepted friend
        if (f.PairStatus == "pending" && f.PairIncoming)
            return [("friends:accept_pair:" + f.Name, "Accept", true), ("friends:decline_pair:" + f.Name, "Decline", false)];
        if (f.PairStatus == "accepted")
            return [("friends:start", "Start", true), ("friends:decline_pair:" + f.Name, "Leave", false)];
        if (f.PairStatus == "pending")
            return [("friends:decline_pair:" + f.Name, "Cancel", false)];
        if (OpenSmash.Core.PrivatePlay.IsLobbyRoom(f.Code))
            return [("friends:join:" + f.Name, "Join", true), ("friends:invite:" + f.Name, "Invite", false)];
        return [("friends:invite:" + f.Name, "Invite", true), ("friends:ask:" + f.Name, "Ask to join", false)];
    }

    void PaintFriendSessionCard(Graphics g, float x, float y, float w, float h, bool edit, Color accent)
    {
        float s = _s;
        var pair = _friendsPair;
        string title = pair == null ? "Private room"
            : pair.OpenToAll ? "Hosting for friends"
            : pair.Pending ? (pair.Kind == "join_request" ? "Join request sent" : "Invite sent")
            : "Paired room";
        Color? tone = pair == null ? null
            : pair.Pending ? Color.FromArgb(255, 224, 146, 24)
            : Color.FromArgb(255, 36, 166, 86);
        string mark = pair == null ? "room" : pair.Pending ? "retry" : "play";
        OptCard(g, x, y, w, h, mark, title, tone);

        float tx = x + 22 * s, tw = w - 44 * s, ty = y + 64 * s;
        float footH = 40 * s, footY = y + h - footH - 16 * s;

        if (pair != null)
        {
            OptFact(g, "Role", pair.Host ? "Host" : "Guest", tx, ty, tw, pair.Host ? accent : OptInk); ty += 34 * s;
            OptFact(g, "Player", pair.Peer ?? "All friends", tx, ty, tw); ty += 34 * s;
            OptFact(g, "Room code", pair.Code, tx, ty, tw); ty += 40 * s;
            string note = pair.OpenToAll
                ? "Any online friend can join directly from their Friends list."
                : pair.Pending
                    ? (pair.Kind == "join_request"
                        ? "Waiting for your friend to accept. If they are in-game, a popup will appear on their screen."
                        : "Room code is ready. You can start as host now or wait for your friend to accept.")
                    : (pair.Host
                        ? "Both players are paired! Start the game to open Create a Room automatically."
                        : "Both players are paired! Start anytime — if you launch first, your game will wait in Local Wireless for the host.");
            if (footY - ty > 20 * s)
                ArtworkTheme.DrawWrapped(g, note, FB(14 * s), A(ArtworkTheme.Muted), tx, ty, tw, footY - ty - 6 * s);

            float bw = (tw - 12 * s) / 2;
            OptButton(g, "friends:copy_code", "Copy code", "opt:page", tx, footY, bw, footH, edit, beside: "Cancel room");
            OptButton(g, "friends:cancel_pair", pair.Pending ? "Cancel" : "Leave room", "cancel", tx + bw + 12 * s, footY, bw, footH, edit, beside: "Copy code");
        }
        else
        {
            string statusLine = UiLocale.Message(_friendsStatus);
            ArtworkTheme.DrawWrapped(g, statusLine, FB(14.5f * s), A(_friendsError ? Color.FromArgb(255, 182, 34, 30) : OptInk), tx, ty, tw, Math.Max(30 * s, (footY - ty) * .55f));
            ty += 58 * s;
            if (footY - ty > 26 * s)
                ArtworkTheme.DrawWrapped(g, "Invite pairs you as Host and your friend as Guest before launching. Ask to join notifies friends even while they are in-game.", FB(13.5f * s), A(ArtworkTheme.Muted), tx, ty, tw, footY - ty - 8 * s);
            OptButton(g, "friends:host_all", "Host for all friends", "play", tx, footY, tw, footH, edit && _friendsCanHost);
        }
    }

    void PaintSelectedFriendCard(Graphics g, FriendEntry? f, float x, float y, float w, float h, bool edit, Color accent)
    {
        float s = _s;
        if (h < 120 * s) return;
        OptCard(g, x, y, w, h, "opt:link", f != null ? "Selected player" : "How it works");
        float tx = x + 22 * s, tw = w - 44 * s, ty = y + 56 * s;
        float footH = 36 * s, footY = y + h - footH - 12 * s;
        if (f == null)
        {
            ArtworkTheme.DrawWrapped(g, "Select a friend on the left to invite them, ask to join their session, or manage your friend list.", FB(14 * s), A(ArtworkTheme.Muted), tx, ty, tw, h - 70 * s);
            return;
        }
        ArtworkTheme.DrawText(g, f.Name, FB(17.5f * s, true), A(OptInk), tx, ty, tw, 22 * s, StringAlignment.Near, StringAlignment.Center, localize: false);
        ty += 22 * s;
        if (footY - ty >= 20 * s)
            ArtworkTheme.DrawText(g, UiLocale.Text(FriendStateLine(f)), FB(13.5f * s), A(ArtworkTheme.Muted), tx, ty, tw, 18 * s, StringAlignment.Near, StringAlignment.Center, localize: false);
        if (f.Kind == "blocked")
        {
            OptButton(g, "friends:unblock:" + f.Name, "Unblock", "check", tx, footY, tw, footH, edit);
        }
        else
        {
            float bw = (tw - 12 * s) / 2;
            string remLabel = f.Kind == "received" ? "Decline" : f.Kind == "sent" ? "Cancel" : "Remove";
            OptButton(g, "friends:remove:" + f.Name, remLabel, "cancel", tx, footY, bw, footH, edit, beside: "Block");
            OptButton(g, "friends:block:" + f.Name, "Block", "opt:warn", tx + bw + 12 * s, footY, bw, footH, edit, beside: remLabel);
        }
    }

    bool FriendsFieldFocused => _friendsInput is { IsFocused: true };

    bool HandleFriendsKey(Key key)
    {
        if (_friendsInput is { IsFocused: true })
        {
            if (key is not (Key.Up or Key.Down)) return false;
            _hover = "friends:input"; _keys = true; Focus();
            return HandleFocusKey(key);
        }
        if (HandleFocusKey(key)) return true;
        if (key is Key.Left or Key.Right) { Bump(key); return true; }
        return false;
    }

    bool ActivateFriends(string id)
    {
        if (!id.StartsWith("friends:")) return false;
        if (id == "friends:input")
        {
            if (_friendsInput == null || Taken || _friendsBusy) return true;
            if (!_padKey) { _friendsInput.Focus(); _friendsInput.SelectAll(); return true; }
            _boardBack = _hover;
            OpenBoard("Add friend (Username#0000)", _friendsInput.Text ?? "", _friendsInput.MaxLength, false, v => _friendsInput.Text = v);
            return true;
        }
        if (id.StartsWith("friends:select:"))
        {
            _friendsSelected = id["friends:select:".Length..];
            InvalidateVisual();
            return true;
        }
        ActionRequested?.Invoke(id);
        return true;
    }
}
