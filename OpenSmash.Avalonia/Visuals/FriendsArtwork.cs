// SPDX-License-Identifier: GPL-3.0-or-later
// The FRIENDS page (docs/FRIENDS.md), as the WinForms launcher's LauncherForm.Friends.cs: OpenSmash.Core/FriendsClient.cs
// asks the server. The name to add is an Avalonia TextBox overlay, like the other pages' boxes; the rest is painted. Without
// SSBU_FRIENDS_URL _friends stays null: no page in the header, no timer, nothing asked.
using System.Drawing;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using OpenSmash.Core;
using OpenSmash.Launcher;
namespace OpenSmash.Visuals;

public sealed partial class ClassicSurface
{
    FriendsClient? _friends;
    DispatcherTimer? _friendsTimer;
    readonly TextBox _friendsBox = new() { Name = "friend", MaxLength = 40, IsVisible = false, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(0),
        Padding = new Thickness(1, 0), MinHeight = 0, VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center };
    Rect _friendsBoxRect;
    string _friendsSel = "";                 // the friend whose REMOVE and BLOCK are shown
    double _friendsCopiedAt = -10;
    float _friendsScroll, _friendsMax;       // (in unscaled units)
    RectangleF _friendsView;                 // where the list is drawn

    /// <summary>MainWindow.AccountInit: the account of the project; client: a test's</summary>
    internal void FriendsInit(Account? account, string root, FriendsClient? client = null)
    {
        _friendsTimer?.Stop(); _friendsTimer = null;
        _friends = client ?? FriendsClient.For(account, root);
        if (_friends == null) { if (FriendsPage) Navigate("play"); return; }
        if (_friendsBox.Parent == null)
        {
            _friendsBox.FontFamily = new("avares://OpenSmash.Avalonia/Assets/MPLUS1p-Medium.ttf#M PLUS 1p");
            _friendsBox.Foreground = _friendsBox.CaretBrush = Avalonia.Media.Brush.Parse(Hex(OptInk)); Bare(_friendsBox);
            _friendsBox.GotFocus += (_, _) => InvalidateVisual(); _friendsBox.LostFocus += (_, _) => InvalidateVisual();
            _friendsBox.TextChanged += (_, _) => { if (!string.IsNullOrEmpty(_friendsBox.Text)) _friends?.ClearLine(); };   // (emptied after ADD: the server's line stays)
            _friendsBox.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) FriendsAdd(); else if (e.Key == Key.Escape) Focus(); else return;
                e.Handled = true;
            };
            LogicalChildren.Add(_friendsBox); VisualChildren.Add(_friendsBox);
            DetachedFromVisualTree += (_, _) => _friendsTimer?.Stop();
        }
        _friendsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        // (not while the game runs: it says itself where the player is)
        _friendsTimer.Tick += async (_, _) => { if (!GameRunning && _friends != null) { await _friends.TickAsync(); UpdateFriendsBox(); InvalidateVisual(); } };
        _friendsTimer.Start();
    }

    bool FriendsPage => _view is "friends" or "friends_blocked";

    /// <summary>somebody asked to be friends: the dot beside FRIENDS</summary>
    bool FriendsWaiting => _friends?.Status == FriendsStatus.Ready && _friends.List.Requests.Count > 0;

    void PaintFriendsDot(Graphics g, float x, float y)
    {
        if (!FriendsWaiting) return;
        using var b = new SolidBrush(A(ArtworkTheme.Accent));
        g.FillEllipse(b, x, y, 7 * _s, 7 * _s);
    }

    // Called from UpdateNativeControls and ArrangeOverride
    void UpdateFriendsBox() => _friendsBox.IsVisible = !IsInstaller && FriendsPage && !HasPrompt && _friends != null && _friends.Status != FriendsStatus.SignedOut;
    void ArrangeFriendsBox() { if (_friendsBox.Parent != null) { _friendsBox.Measure(_friendsBoxRect.Size); _friendsBox.Arrange(_friendsBoxRect); } }
    void PlaceFriendsBox(Rect place, double font)
    {
        if (_friendsBoxRect == place && _friendsBox.FontSize == font) return;
        _friendsBoxRect = place;
        Dispatcher.UIThread.Post(() =>   // (not during the paint)
        {
            _friendsBox.FontSize = font;
            InvalidateArrange();
        });
    }

    async void FriendsAct(string action, string to)
    {
        if (_friends == null) return;
        if (await _friends.ActAsync(action, to) && action == "add" && _friendsBox.Text?.Trim() == to) _friendsBox.Clear();
        InvalidateVisual();
    }

    void FriendsAdd()
    {
        string name = _friendsBox.Text?.Trim() ?? "";
        if (FriendsClient.FullName(name) && _friends?.Status == FriendsStatus.Ready) FriendsAct("add", name);
    }

    bool ActivateFriends(string id)
    {
        if (_friends == null) return false;
        if (id == "nav:friends" || id == "nav:back" && _view == "friends_blocked") { FriendsGo("friends"); return true; }
        if (!id.StartsWith("friends:")) return false;
        var part = id.Split(':', 3);
        string to = part.Length > 2 ? part[2] : "";
        switch (part[1])
        {
            case "row": _friendsSel = _friendsSel == to ? "" : to; break;
            case "remove" or "block":
                var who = _friends.List.Friends.Concat(_friends.List.Requests).FirstOrDefault(f => f.Id == to);
                bool remove = part[1] == "remove";
                if (who != null)
                    _modal = new Prompt { Title = UiLocale.Text(remove ? "Remove friend" : "Block player"), Yes = remove ? "Remove" : "Block", No = "Cancel", OnYes = () => FriendsAct(part[1], to),
                        Body = UiLocale.Format(remove ? "{0} leaves your list and you leave theirs. Either of you can send a new request later."
                                                      : "{0} is taken off your list, cannot send you requests and no longer sees when you are online. They are not told.", who.Name) };
                break;
            case "accept" or "decline" or "unblock": FriendsAct(part[1], to); break;
            case "add": FriendsAdd(); break;
            case "field":
                if (!_padKey) { _friendsBox.Focus(); break; }
                _boardBack = _hover;
                OpenBoard("Add a friend", _friendsBox.Text ?? "", _friendsBox.MaxLength, false, v => _friendsBox.Text = v);
                break;
            case "blocked": FriendsGo("friends_blocked"); break;
            case "copy":
                _friendsCopiedAt = Now;
                _ = TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(FriendsMe);
                break;
        }
        return true;
    }

    void FriendsGo(string view)
    {
        _friendsSel = ""; _friendsScroll = 0;
        if (view == "friends") _friends?.Opened();
        Navigate(view);
    }

    string FriendsMe => _friends?.List.Me is { Length: > 0 } me ? me : Community.Me?.Display ?? "";

    void FriendsScrollBy(float by) => _friendsScroll = Math.Clamp(_friendsScroll + by, 0, _friendsMax);

    // ---- the page ------------------------------------------------------------------------------------------------
    void PaintFriends(Graphics g, int W, int H)
    {
        float s = _s, x = Gutter * s, top = (ContentTop + 12) * s;
        bool blockedPage = _view == "friends_blocked";
        PaintSectionHead(g, blockedPage ? "Blocked" : "Friends", sub: blockedPage);
        if (_friends == null) return;
        var status = _friends.Status;

        if (status == FriendsStatus.SignedOut)
        {
            var so = PushFade(g, 1, 0);
            float ty = top + 22 * s + FriendsOutline(g, "Sign in to see friends", x, top + 22 * s) + 14 * s;
            ArtworkTheme.Label(g, "Your friends list belongs to your OpenSmash account, the one you play online with.", FB(15 * s), A(ArtworkTheme.Muted), x, ty, 22 * s);
            string id = Community.Busy ? "community:cancel" : "community:signin", label = Community.Busy ? "Cancel" : "Sign in";
            FriendsButton(g, id, label, x, ty + 40 * s, Math.Max(180 * s, ArtworkTheme.TextWidth(g, label, FB(13 * s, true), 13 * s * 0.12f) + 60 * s), 46 * s, 13, primary: true);
            PopFade(g, so);
            return;
        }

        var list = _friends.List;
        bool ready = status == FriendsStatus.Ready;
        float side = 372 * s, w = W - 2 * x - side - 32 * s;
        PaintFriendsSide(g, W - x - side, top, side, H - (StatusH + 14) * s, list, ready);

        // the list: scrolled in one piece, clipped to its place
        _friendsView = new RectangleF(x, top, w, H - (StatusH + 14) * s - top);
        _friendsScroll = Math.Min(_friendsScroll, _friendsMax);
        var clip = g.Save();
        g.SetClip(new RectangleF(x, top, w + 1, _friendsView.Height), CombineMode.Intersect);
        float y = top - _friendsScroll * s;
        var st = PushFade(g, 1, 0);
        if (status is FriendsStatus.Unreachable or FriendsStatus.Refused)
        {
            bool down = status == FriendsStatus.Unreachable;
            using (var b = new SolidBrush(A(ArtworkTheme.Bg2))) g.FillRectangle(b, x, y, w, 54 * s);
            using (var b = new SolidBrush(A(ArtworkTheme.Bad))) g.FillRectangle(b, x, y, 3 * s, 54 * s);
            ArtworkTheme.Label(g, down ? "The friends server is not answering" : "The friends server did not take your sign-in", FB(13 * s, true), A(ArtworkTheme.Bad), x + 20 * s, y + 7 * s, 20 * s);
            ArtworkTheme.Label(g, !down ? "Sign out and in again if this stays." : list.Rev != "" ? "This is the last list it gave. Trying again by itself." : "Trying again by itself.",
                FB(13 * s), A(ArtworkTheme.Muted), x + 20 * s, y + 28 * s, 18 * s);
            y += 70 * s;
        }
        else if (status == FriendsStatus.Connecting)
            ArtworkTheme.Label(g, "Loading...", FB(15 * s), A(ArtworkTheme.Muted), x, y, 24 * s);

        if (list.Rev != "" && blockedPage)
        {
            y = FriendsHead(g, UiLocale.Format("Blocked  ({0})", list.Blocked.Count), x, y, w);
            if (list.Blocked.Count == 0) { ArtworkTheme.Label(g, "Nobody is blocked.", FB(15 * s), A(ArtworkTheme.Muted), x, y + 8 * s, 24 * s); y += 40 * s; }
            foreach (var p in list.Blocked)
            {
                FriendsName(g, p.Name, 16, x + 14 * s, y, 46 * s, w - 150 * s, ArtworkTheme.Text);
                FriendsButton(g, "friends:unblock:" + p.Id, "Unblock", x + w - 112 * s, y + 8 * s, 104 * s, 30 * s, 11, on: ready && !_friends.Acting);
                y += 46 * s;
                HLine(g, x, x + w, y);
            }
        }
        else if (list.Rev != "")
        {
            if (list.Friends.Count == 0)
            {
                y += 22 * s;
                y += FriendsOutline(g, "No friends yet", x, y) + 14 * s;
                ArtworkTheme.Label(g, "Add someone by name on the right, or copy your own name and send it to them.", FB(15 * s), A(ArtworkTheme.Muted), x, y, 22 * s);
                y += 44 * s;
            }
            // (not answering: who is online now is not known)
            var parts = ready ? new[] { ("Online  ({0})", list.Friends.Where(f => f.Online)), ("Offline  ({0})", list.Friends.Where(f => !f.Online)) }
                              : new[] { ("Friends  ({0})", list.Friends.AsEnumerable()) };
            foreach (var (head, people) in parts)
            {
                if (!people.Any()) continue;
                y = FriendsHead(g, UiLocale.Format(head, people.Count()), x, y, w);
                foreach (var p in people)
                {
                    if (y + 46 * s > top && y < _friendsView.Bottom) PaintFriend(g, p, x, y, w, ready);
                    y += 46 * s;
                }
                y += 18 * s;
            }
            if (list.Blocked.Count > 0)
            {
                string link = UiLocale.Format("Blocked players ({0})  →", list.Blocked.Count);
                float lw = ArtworkTheme.Label(g, link, FB(14 * s, true), A(ArtworkTheme.Mix(ArtworkTheme.Muted, ArtworkTheme.Accent, Hov("friends:blocked", _hover == "friends:blocked"))), x, y, 24 * s);
                FriendsHit("friends:blocked", x, y, lw, 24 * s);
                y += 24 * s;
            }
        }
        PopFade(g, st);
        g.Restore(clip);
        _friendsMax = Math.Max(0, (y - top) / s + _friendsScroll - _friendsView.Height / s);
    }

    static string FriendsWhere(string state) => state switch
    {
        "launcher" => "In the launcher", "menus" => "In the menus", "arena" => "In an arena", "match" => "In a match", "busy" => "In the game", _ => "Offline",
    };

    void PaintFriend(Graphics g, Friend p, float x, float y, float w, bool ready)
    {
        float s = _s, h = 46 * s;
        string id = "friends:row:" + p.Id;
        bool sel = _friendsSel == p.Id, on = p.Online && ready;
        float e = ArtworkTheme.Ease(Math.Max(Hov(id, _hover == id), sel ? 1 : 0)), shift = 6 * s * e;
        if (e > 0) using (var b = new SolidBrush(A(ArtworkTheme.Fade(PageColor(), e * (sel ? .2f : .14f))))) g.FillRectangle(b, x, y, w, h);
        if (sel) using (var b = new SolidBrush(A(ArtworkTheme.Accent))) g.FillRectangle(b, x, y, 3 * s, h);
        float dot = 8 * s, dx = x + 14 * s + shift, dy = y + (h - dot) / 2;
        if (on) using (var b = new SolidBrush(A(ArtworkTheme.Ready))) g.FillEllipse(b, dx, dy, dot, dot);
        else using (var pen = new Pen(A(ArtworkTheme.Dim), Math.Max(1, 1.5f * s))) g.DrawEllipse(pen, dx, dy, dot, dot);
        FriendsName(g, p.Name, 16, x + 36 * s + shift, y, h, 300 * s - shift, on ? ArtworkTheme.Text : ArtworkTheme.Dim);
        ArtworkTheme.Label(g, ready ? FriendsWhere(p.State) : "Not known", FB(14 * s, on), A(on ? ArtworkTheme.Text : ArtworkTheme.Dim), x + 348 * s, y, h);
        // (the row's own hit: up to its buttons)
        FriendsHit(id, x, y, sel && ready ? w - 200 * s : w, h);
        if (sel && ready)
        {
            FriendsButton(g, "friends:remove:" + p.Id, "Remove", x + w - 196 * s, y + 8 * s, 92 * s, 30 * s, 11, on: !_friends!.Acting);
            FriendsButton(g, "friends:block:" + p.Id, "Block", x + w - 92 * s, y + 8 * s, 84 * s, 30 * s, 11, on: !_friends.Acting);
        }
        HLine(g, x, x + w, y + h);
    }

    // The right column: the player's own name, ADD A FRIEND, the requests
    void PaintFriendsSide(Graphics g, float x, float y, float w, float bottom, FriendsList list, bool ready)
    {
        float s = _s;
        var st = PushFade(g, 1, 0);
        bool can = ready && !_friends!.Acting;
        using (var b = new SolidBrush(A(OptInk))) g.FillRectangle(b, x - 2.4f * s, y - 2.4f * s, w + 4.8f * s, 68.8f * s);
        using (var b = new SolidBrush(A(ArtworkTheme.Bg2))) g.FillRectangle(b, x, y, w, 64 * s);
        ArtworkTheme.Label(g, "Your name", FB(11 * s, true), A(ArtworkTheme.Dim), x + 18 * s, y + 9 * s, 18 * s);
        FriendsName(g, FriendsMe, 18, x + 18 * s, y + 29 * s, 26 * s, w - 160 * s, ArtworkTheme.Text);
        FriendsButton(g, "friends:copy", Now - _friendsCopiedAt < 1.5 ? "Copied" : "Copy", x + w - 124 * s, y + 22 * s, 96 * s, 30 * s, 11, on: FriendsMe != "");

        y += 88 * s;
        ArtworkTheme.Label(g, "Add a friend", FB(13 * s, true), A(ArtworkTheme.Muted), x, y, 20 * s);
        float fw = w - 104 * s, fh = 44 * s, fy = y + 27 * s;
        using (new Scheme(ArtworkTheme, Color.White, OptInk, Slate)) SettingsBox(g, x, fy, fw, fh, Hov("friends:field", _hover == "friends:field"), _friendsBox.IsFocused);
        AddHit("friends:field", x, fy, fw, fh);
        PlaceFriendsBox(new Rect((x + 13 * s) / _pixelScale, (fy + 2 * s) / _pixelScale, (fw - 26 * s) / _pixelScale, (fh - 4 * s) / _pixelScale), 15 * s / _pixelScale);
        FriendsButton(g, "friends:add", "Add", x + w - 92 * s, fy, 92 * s, fh, 13, primary: true, on: can && FriendsClient.FullName(_friendsBox.Text ?? ""));
        string said = _friends!.Line;
        ArtworkTheme.DrawText(g, said != "" ? said : "Ask for their full name, for example Mossy#7731.", FB(13 * s), A(said == "" ? ArtworkTheme.Dim : _friends.LineBad ? ArtworkTheme.Bad : ArtworkTheme.Text),
            x - 2 * s, y + 79 * s, w, 20 * s);

        y += 118 * s;
        int all = list.Requests.Count + list.Sent.Count;
        y = FriendsHead(g, all == 0 ? UiLocale.Text("Requests") : UiLocale.Format("Requests  ({0})", all), x, y, w);
        if (all == 0 && list.Rev != "") ArtworkTheme.Label(g, "No requests.", FB(13 * s), A(ArtworkTheme.Dim), x, y + 4 * s, 24 * s);
        int shown = 0;
        foreach (var p in list.Requests.Concat(list.Sent))
        {
            if (y + (shown == all - 1 ? 58 : 80) * s > bottom) { ArtworkTheme.Label(g, UiLocale.Format("{0} more", all - shown), FB(12 * s), A(ArtworkTheme.Dim), x + 10 * s, y + 4 * s, 18 * s); break; }
            bool mine = shown++ >= list.Requests.Count;
            float bx = mine ? x + w : x + w - 186 * s;
            FriendsName(g, p.Name, 15, x + 10 * s, y + 8 * s, 22 * s, bx - x - 24 * s, ArtworkTheme.Text);
            float tw = ArtworkTheme.Label(g, mine ? "Sent, waiting" : "Wants to be friends", FB(12 * s), A(ArtworkTheme.Muted), x + 10 * s, y + 31 * s, 18 * s);
            if (!mine)
            {
                string id = "friends:block:" + p.Id;
                if (can)
                {
                    var f = FB(12 * s, true);
                    float lx = x + 10 * s + tw + 12 * s, lw = ArtworkTheme.Label(g, "Block", f, A(ArtworkTheme.Mix(ArtworkTheme.Text, ArtworkTheme.Accent, Hov(id, _hover == id))), lx, y + 31 * s, 18 * s);
                    HLine(g, lx, lx + lw, y + 48 * s);
                    AddHit(id, lx - 4 * s, y + 28 * s, lw + 8 * s, 24 * s);
                }
                FriendsButton(g, "friends:accept:" + p.Id, "Accept", bx, y + 14 * s, 87 * s, 30 * s, 11, primary: true, on: can);
                FriendsButton(g, "friends:decline:" + p.Id, "Decline", bx + 99 * s, y + 14 * s, 87 * s, 30 * s, 11, on: can);
            }
            y += 58 * s;
            HLine(g, x, x + w, y);
        }
        PopFade(g, st);
    }

    // ---- small parts ---------------------------------------------------------------------------------------------
    void FriendsButton(Graphics g, string id, string label, float x, float y, float w, float h, float px, bool primary = false, bool on = true)
    {
        while (px > 8 && ArtworkTheme.TextWidth(g, label, FB(px * _s, true), px * _s * 0.08f) > w - 16 * _s) px -= 0.5f;   // (a longer word in another language)
        ArtworkTheme.ButtonAnimated(g, label, x, y, w, h, _s, primary, Hov(id, on && _hover == id), on, px * _s, _alpha, press: Press(id));
        if (!on) return;
        if (id.StartsWith("friends:unblock:")) FriendsHit(id, x, y, w, h); else AddHit(id, x, y, w, h);
    }

    // (a control in the scrolled list: only what is drawn of it)
    void FriendsHit(string id, float x, float y, float w, float h)
    {
        float y1 = Math.Max(y, _friendsView.Top), y2 = Math.Min(y + h, _friendsView.Bottom);
        if (y2 - y1 > 4 * _s) AddHit(id, x, y1, w, y2 - y1);
    }

    // "ONLINE  (3) ------": what comes under it starts at the returned y
    float FriendsHead(Graphics g, string text, float x, float y, float w)
    {
        float lw = ArtworkTheme.Label(g, text, FB(14 * _s, true), A(ArtworkTheme.Muted), x, y, 20 * _s);
        HLine(g, x + lw + 14 * _s, x + w, y + 10 * _s);
        return y + 28 * _s;
    }

    // "Ann #0002": a player's name is never translated; too long, it ends in "..."
    void FriendsName(Graphics g, string full, float px, float x, float y, float h, float max, Color color)
    {
        int at = full.LastIndexOf('#');
        string name = at > 0 ? full.Substring(0, at) : full, tag = at > 0 ? full.Substring(at) : "";
        Font f = FB(px * _s, true), tf = FB(px * 0.8f * _s);
        float tw = ArtworkTheme.TextWidth(g, tag, tf, 0, false) + 4 * _s;
        string shown = name;
        for (int n = name.Length - 1; n > 0 && ArtworkTheme.TextWidth(g, shown, f, 0, false) > max - tw; n--) shown = name.Substring(0, n) + "...";
        void Draw(string t, Font font, Color c, float tx)
        {
            var (cap, top) = ArtworkTheme.Caps(font);
            using var b = new SolidBrush(A(c));
            g.DrawString(t, font, b, tx, y + (h - cap) / 2 - top, ArtworkTheme.Typo);
        }
        Draw(shown, f, color, x);
        Draw(tag, tf, ArtworkTheme.Dim, x + ArtworkTheme.TextWidth(g, shown, f, 0, false) + 4 * _s);
    }

    // The large words of an empty page: their height
    float FriendsOutline(Graphics g, string text, float x, float y)
    {
        ArtworkTheme.Label(g, text, FH(30 * _s), A(ArtworkTheme.Text), x, y, 36 * _s);
        return 36 * _s;
    }

    void HLine(Graphics g, float x1, float x2, float y)
    {
        using var pen = new Pen(A(ArtworkTheme.Fade(OptInk, .25f)), Math.Max(1, 1.2f * _s));
        g.DrawLine(pen, x1, y, x2, y);
    }

    // The arrows and Enter, as on every page of buttons (PadMenu.cs); up and down leave the box that is typed in.
    bool HandleFriendsKey(Key key)
    {
        if (_friendsBox.IsFocused)
        {
            if (key is not (Key.Up or Key.Down)) return false;
            _hover = "friends:field"; _keys = true; Focus();
        }
        return HandleFocusKey(key);
    }
}
