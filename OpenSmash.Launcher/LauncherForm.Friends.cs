// SPDX-License-Identifier: GPL-3.0-or-later
using System.Drawing.Drawing2D;
using OpenSmash.Core;

namespace OpenSmash.Launcher
{
    // The FRIENDS page (docs/FRIENDS.md; OpenSmash.Core/FriendsClient.cs asks the server): the friends of the account, online
    // first, on the left; the player's own name, "add a friend" and the requests on the right; the blocked players on a page
    // of their own (view "friends_blocked"). Without SSBU_FRIENDS_URL _friends stays null: no page in the header, no timer,
    // nothing asked.
    public partial class LauncherForm
    {
        FriendsClient? _friends;
        TextBox? _friendsBox;                    // the name typed under ADD A FRIEND
        string _friendsSel = "";                 // the friend whose REMOVE and BLOCK are shown
        (string Action, Friend Who)? _friendsAsk;   // the question over the page: remove or block
        double _friendsAskAt, _friendsCopiedAt = -10;
        float _friendsScroll, _friendsMax;       // (in unscaled units)
        RectangleF _friendsView;                 // where the list is drawn

        /// <summary>after AccountInit; client: a test's</summary>
        internal void FriendsInit(FriendsClient? client = null)
        {
            _friends = client ?? FriendsClient.For(_account, _repo);
            if (_friends == null) return;
            _friendsBox = new TextBox { Name = "friend", Visible = false, BorderStyle = BorderStyle.None, MaxLength = 40 };
            _friendsBox.TextChanged += (_, _) => { if (_friendsBox.Text != "") _friends.ClearLine(); };   // (emptied after ADD: the server's line stays)
            _friendsBox.KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Enter) FriendsAdd();
                else if (e.KeyCode == Keys.Escape) { ActiveControl = null; Focus(); }
                else return;
                e.SuppressKeyPress = true;
            };
            Controls.Add(_friendsBox);
            MouseWheel += (_, e) => { if (_view.StartsWith("friends")) FriendsScrollBy(-Math.Sign(e.Delta) * 46); };
            var timer = new System.Windows.Forms.Timer { Interval = 1000 };
            // (not while the game runs: it says itself where the player is)
            timer.Tick += async (_, _) => { if (!OpenSmashGameRunning) await _friends.TickAsync(); };
            timer.Start();
            FormClosed += (_, _) => timer.Dispose();
        }

        // (GoView: every change of page)
        void FriendsEnter(string view)
        {
            if (_friendsBox != null) _friendsBox.Visible = false;   // (shown by the page's paint)
            _friendsAsk = null; _friendsSel = ""; _friendsScroll = 0;
            if (view == "friends") _friends?.Opened();
        }

        (string Id, string Label)[] HeaderPagesNow =>
            _friends == null ? HeaderPages : HeaderPages.SkipLast(1).Append(("nav:friends", "FRIENDS")).Append(HeaderPages[^1]).ToArray();

        /// <summary>somebody asked to be friends: the dot beside FRIENDS</summary>
        bool FriendsWaiting => _friends?.Status == FriendsStatus.Ready && _friends.List.Requests.Count > 0;

        async void FriendsAct(string action, string to)
        {
            if (_friends == null) return;
            if (await _friends.ActAsync(action, to) && action == "add" && _friendsBox?.Text.Trim() == to) _friendsBox.Clear();
        }

        void FriendsAdd()
        {
            string name = _friendsBox?.Text.Trim() ?? "";
            if (FriendsClient.FullName(name) && _friends?.Status == FriendsStatus.Ready) FriendsAct("add", name);
        }

        bool ActivateFriendsHit(string id)
        {
            if (_friends == null || !id.StartsWith("friends:")) return false;
            var part = id.Split(':', 3);
            string to = part.Length > 2 ? part[2] : "";
            switch (part[1])
            {
                case "row": _friendsSel = _friendsSel == to ? "" : to; break;
                case "remove" or "block":
                    var who = _friends.List.Friends.Concat(_friends.List.Requests).FirstOrDefault(f => f.Id == to);
                    if (who != null) { _friendsAsk = (part[1], who); _friendsAskAt = Now; _playFocus = "friends:no"; }
                    break;
                case "yes": if (_friendsAsk is { } ask) FriendsAct(ask.Action, ask.Who.Id); _friendsAsk = null; break;
                case "no": _friendsAsk = null; break;
                case "accept" or "decline" or "unblock": FriendsAct(part[1], to); break;
                case "add": FriendsAdd(); break;
                case "field": _friendsBox?.Focus(); break;
                case "blocked": GoView("friends_blocked"); break;
                case "copy":
                    try { Clipboard.SetText(FriendsMe); _friendsCopiedAt = Now; } catch (System.Runtime.InteropServices.ExternalException) { }
                    break;
            }
            Invalidate();
            return true;
        }

        string FriendsMe => _friends?.List.Me is { Length: > 0 } me ? me : _account?.Me?.Display ?? "";

        void FriendsScrollBy(float by) { _friendsScroll = Math.Clamp(_friendsScroll + by, 0, _friendsMax); Invalidate(); }

        /// <summary>every control by the arrows, as on PROFILE; the list follows, so that the next row is always drawn</summary>
        void FriendsKey(KeyEventArgs e)
        {
            if (_friendsAsk != null && e.KeyCode is Keys.Escape or Keys.Back) { _friendsAsk = null; Invalidate(); return; }
            ProfileKey(e);
            if (e.KeyCode is not (Keys.Up or Keys.Down) || !_playFocus.StartsWith("friends:row:")) return;
            var r = _playFocusables.FirstOrDefault(f => f.Id == _playFocus).R;
            if (r.Bottom + 46 * _s > _friendsView.Bottom) FriendsScrollBy(46);
            else if (r.Top - 46 * _s < _friendsView.Top) FriendsScrollBy(-46);
        }

        // ---- the page ------------------------------------------------------------------------------------------------
        void PaintFriends(Graphics g, int W, int H)
        {
            float s = _s, x = Gutter * s, top = (ContentTop + 12) * s;
            bool blockedPage = _view == "friends_blocked";
            PaintSectionHead(g, "05 / FRIENDS", blockedPage ? "BLOCKED" : "FRIENDS");
            if (_friends == null || _friendsBox == null) return;
            var status = _friends.Status;
            bool prompt = _friendsAsk != null || _shaderPrompt || _pluginPrompt || _newModsPrompt || BootScreenOn || _rebuildPrompt || _sharePrompt || _checkModsPrompt;
            _friendsBox.Visible = status != FriendsStatus.SignedOut && !prompt;

            if (status == FriendsStatus.SignedOut)
            {
                var so = PushReveal(g, 0);
                float ty = top + 22 * s + FriendsOutline(g, "SIGN IN TO SEE FRIENDS.", x, top + 22 * s) + 14 * s;
                Theme.Label(g, "Your friends list belongs to your OpenSmash account, the one you play online with.", FB(15 * s), A(Theme.Muted), x, ty, 22 * s);
                string id = _accountBusy ? "discord:cancel" : "discord:signin", label = _accountBusy ? "FINISH IN THE BROWSER  ×" : "SIGN IN";
                FriendsButton(g, id, label, x, ty + 40 * s, Math.Max(180 * s, Theme.TextWidth(g, label, FB(13 * s, true), 13 * s * 0.12f) + 60 * s), 46 * s, 13, primary: true);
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
            var st = PushReveal(g, 1);
            if (status is FriendsStatus.Unreachable or FriendsStatus.Refused)
            {
                bool down = status == FriendsStatus.Unreachable;
                using (var b = new SolidBrush(A(Theme.Bg2))) g.FillRectangle(b, x, y, w, 54 * s);
                using (var b = new SolidBrush(A(Theme.Bad))) g.FillRectangle(b, x, y, 3 * s, 54 * s);
                Theme.Label(g, down ? "THE FRIENDS SERVER IS NOT ANSWERING" : "THE FRIENDS SERVER DID NOT TAKE YOUR SIGN-IN", FB(13 * s, true), A(Theme.Bad), x + 20 * s, y + 7 * s, 20 * s);
                Theme.Label(g, !down ? "Sign out and in again if this stays." : list.Rev != "" ? "This is the last list it gave. Trying again by itself." : "Trying again by itself.",
                    FB(13 * s), A(Theme.Muted), x + 20 * s, y + 28 * s, 18 * s);
                y += 70 * s;
            }
            else if (status == FriendsStatus.Connecting)
                Theme.Label(g, "Loading...", FB(15 * s), A(Theme.Muted), x, y, 24 * s);

            if (list.Rev != "" && blockedPage)
            {
                y = FriendsHead(g, UiLocale.Format("BLOCKED  ({0})", list.Blocked.Count), x, y, w);
                if (list.Blocked.Count == 0) { Theme.Label(g, "Nobody is blocked.", FB(15 * s), A(Theme.Muted), x, y + 8 * s, 24 * s); y += 40 * s; }
                foreach (var p in list.Blocked)
                {
                    FriendsName(g, p.Name, 16, x + 14 * s, y, 46 * s, w - 150 * s, Theme.Text);
                    FriendsButton(g, "friends:unblock:" + p.Id, "UNBLOCK", x + w - 112 * s, y + 8 * s, 104 * s, 30 * s, 11, on: ready && !_friends.Acting);
                    y += 46 * s;
                    HLine(g, x, x + w, y);
                }
            }
            else if (list.Rev != "")
            {
                if (list.Friends.Count == 0)
                {
                    y += 22 * s;
                    y += FriendsOutline(g, "NO FRIENDS YET.", x, y) + 14 * s;
                    Theme.Label(g, "Add someone by name on the right, or copy your own name and send it to them.", FB(15 * s), A(Theme.Muted), x, y, 22 * s);
                    y += 44 * s;
                }
                // (not answering: who is online now is not known)
                var parts = ready ? new[] { ("ONLINE  ({0})", list.Friends.Where(f => f.Online)), ("OFFLINE  ({0})", list.Friends.Where(f => !f.Online)) }
                                  : new[] { ("FRIENDS  ({0})", list.Friends.AsEnumerable()) };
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
                    string link = UiLocale.Format("BLOCKED PLAYERS ({0})  →", list.Blocked.Count);
                    float lw = Theme.Label(g, link, FM(12 * s, true), A(Theme.Mix(Theme.Muted, Theme.Accent, Hov("friends:blocked", _hover == "friends:blocked"))), x, y, 24 * s, 12 * s * 0.08f);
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
            "launcher" => "IN THE LAUNCHER", "menus" => "IN THE MENUS", "arena" => "IN AN ARENA", "match" => "IN A MATCH", "busy" => "IN THE GAME", _ => "OFFLINE",
        };

        void PaintFriend(Graphics g, Friend p, float x, float y, float w, bool ready)
        {
            float s = _s, h = 46 * s;
            string id = "friends:row:" + p.Id;
            bool sel = _friendsSel == p.Id, on = p.Online && ready;
            float e = Theme.Ease(Math.Max(Hov(id, _hover == id), sel ? 1 : 0)), shift = 6 * s * e;
            RowWash(g, x, y, w, h, e, sel ? 0.2f : 0.14f);
            if (sel) using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, x, y, 3 * s, h);
            float dot = 8 * s, dx = x + 14 * s + shift, dy = y + (h - dot) / 2;
            if (on) using (var b = new SolidBrush(A(Theme.Ready))) g.FillEllipse(b, dx, dy, dot, dot);
            else using (var pen = new Pen(A(Theme.Dim), Math.Max(1, 1.5f * s))) g.DrawEllipse(pen, dx, dy, dot, dot);
            FriendsName(g, p.Name, 16, x + 36 * s + shift, y, h, 300 * s - shift, on ? Theme.Text : Theme.Dim);
            Theme.Label(g, ready ? FriendsWhere(p.State) : "NOT KNOWN", FM(12 * s, on), A(on ? Theme.Text : Theme.Dim), x + 348 * s, y, h, 12 * s * 0.1f);
            // (the row's own hit first and only up to its buttons: the arrows reach them)
            FriendsHit(id, x, y, sel && ready ? w - 200 * s : w, h);
            if (sel && ready)
            {
                FriendsButton(g, "friends:remove:" + p.Id, "REMOVE", x + w - 196 * s, y + 8 * s, 96 * s, 30 * s, 11, on: !_friends!.Acting);
                FriendsButton(g, "friends:block:" + p.Id, "BLOCK", x + w - 92 * s, y + 8 * s, 84 * s, 30 * s, 11, on: !_friends.Acting);
            }
            HLine(g, x, x + w, y + h);
        }

        // The right column: the player's own name, ADD A FRIEND, the requests
        void PaintFriendsSide(Graphics g, float x, float y, float w, float bottom, FriendsList list, bool ready)
        {
            float s = _s, cut = 16 * s;
            var st = PushReveal(g, 0);
            bool can = ready && !_friends!.Acting;
            using (var path = Theme.CutCorner(x, y, w, 64 * s, cut))
            {
                using (var b = new SolidBrush(A(Theme.Bg2))) g.FillPath(b, path);
                using (var pen = new Pen(A(Theme.Line), Math.Max(1, s))) g.DrawPath(pen, path);
            }
            using (var pen = new Pen(A(Theme.Dim), Math.Max(1, 1.5f * s))) g.DrawLine(pen, x + w - cut, y, x + w, y + cut);
            Theme.Label(g, "YOUR NAME", FB(11 * s, true), A(Theme.Dim), x + 18 * s, y + 9 * s, 18 * s);
            FriendsName(g, FriendsMe, 18, x + 18 * s, y + 29 * s, 26 * s, w - 160 * s, Theme.Text);
            FriendsButton(g, "friends:copy", Now - _friendsCopiedAt < 1.5 ? "COPIED" : "COPY", x + w - 124 * s, y + 22 * s, 96 * s, 30 * s, 11, on: FriendsMe != "");

            y += 88 * s;
            Theme.Label(g, "ADD A FRIEND", FB(13 * s, true), A(Theme.Muted), x, y, 20 * s);
            float fw = w - 104 * s, fh = 44 * s, fy = y + 27 * s;
            using (var b = new SolidBrush(A(Theme.Bg3))) g.FillRectangle(b, x, fy, fw, fh);
            using (var pen = new Pen(A(_friendsBox!.Focused ? Theme.Accent : Theme.Line), Math.Max(1, s))) g.DrawRectangle(pen, x, fy, fw, fh);
            AddHit("friends:field", x, fy, fw, fh);
            var font = FB(15 * s);
            if (_friendsBox.Font != font) _friendsBox.Font = font;
            if (_friendsBox.BackColor != Theme.Bg3) _friendsBox.BackColor = Theme.Bg3;
            if (_friendsBox.ForeColor != Theme.Text) _friendsBox.ForeColor = Theme.Text;
            var place = new Rectangle((int)(x + 14 * s), (int)(fy + (fh - _friendsBox.Height) / 2), (int)(fw - 28 * s), _friendsBox.Height);
            if (_friendsBox.Bounds != place) _friendsBox.Bounds = place;
            FriendsButton(g, "friends:add", "ADD", x + w - 92 * s, fy, 92 * s, fh, 13, primary: true, on: can && FriendsClient.FullName(_friendsBox.Text));
            string said = _friends!.Line;
            Theme.DrawText(g, said != "" ? said : "Ask for their full name, for example Mossy#7731.", FB(13 * s), A(said == "" ? Theme.Dim : _friends.LineBad ? Theme.Bad : Theme.Text),
                x - 2 * s, y + 79 * s, w, 20 * s);

            y += 118 * s;
            int all = list.Requests.Count + list.Sent.Count;
            y = FriendsHead(g, all == 0 ? UiLocale.Text("REQUESTS") : UiLocale.Format("REQUESTS  ({0})", all), x, y, w);
            if (all == 0 && list.Rev != "") Theme.Label(g, "No requests.", FB(13 * s), A(Theme.Dim), x, y + 4 * s, 24 * s);
            int shown = 0;
            foreach (var p in list.Requests.Concat(list.Sent))
            {
                if (y + (shown == all - 1 ? 58 : 80) * s > bottom) { Theme.Label(g, UiLocale.Format("{0} more", all - shown), FB(12 * s), A(Theme.Dim), x + 10 * s, y + 4 * s, 18 * s); break; }
                bool mine = shown++ >= list.Requests.Count;
                float bx = mine ? x + w : x + w - 186 * s;
                FriendsName(g, p.Name, 15, x + 10 * s, y + 8 * s, 22 * s, bx - x - 24 * s, Theme.Text);
                float tw = Theme.Label(g, mine ? "Sent, waiting" : "Wants to be friends", FB(12 * s), A(Theme.Muted), x + 10 * s, y + 31 * s, 18 * s);
                if (!mine)
                {
                    string id = "friends:block:" + p.Id;
                    if (can)
                    {
                        var f = FB(12 * s, true);
                        float lx = x + 10 * s + tw + 12 * s, lw = Theme.Label(g, "Block", f, A(Theme.Mix(Theme.Text, Theme.Accent, Hov(id, _hover == id))), lx, y + 31 * s, 18 * s);
                        HLine(g, lx, lx + lw, y + 48 * s);
                        AddHit(id, lx - 4 * s, y + 28 * s, lw + 8 * s, 24 * s);
                    }
                    FriendsButton(g, "friends:accept:" + p.Id, "ACCEPT", bx, y + 14 * s, 92 * s, 30 * s, 11, primary: true, on: can);
                    FriendsButton(g, "friends:decline:" + p.Id, "DECLINE", bx + 94 * s, y + 14 * s, 92 * s, 30 * s, 11, on: can);
                }
                y += 58 * s;
                HLine(g, x, x + w, y);
            }
            PopFade(g, st);
        }

        // Remove or block: asked first (as PaintSetupPrompt). Its two buttons are then the only ones on the page.
        void PaintFriendsAsk(Graphics g, int W, int H)
        {
            if (_friendsAsk is not { } ask) return;
            float s = _s, e = Theme.Ease(Clamp01((float)(Now - _friendsAskAt) / 0.4f));
            bool remove = ask.Action == "remove";
            _hits.RemoveAll(h => h.Id != "close" && h.Id != "min");
            using (var b = new SolidBrush(Color.FromArgb((int)(180 * e), 0, 0, 0))) g.FillRectangle(b, 0, 0, W, H);
            var st = PushFade(g, e, 24 * s);
            float mw = 540 * s, mh = 226 * s, mx = (W - mw) / 2, my = (H - mh) / 2, pad = 26 * s;
            using (var p = Theme.CutCorners(mx, my, mw, mh, 30 * s))
            {
                using (var b = new SolidBrush(A(Theme.Bg2))) g.FillPath(b, p);
                using (var pen = new Pen(A(Theme.Line), Math.Max(1, s))) g.DrawPath(pen, p);
                var cs = g.Save();
                g.SetClip(p, CombineMode.Intersect);
                using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, mx, my, mw, 4 * s);
                g.Restore(cs);
            }
            Theme.Label(g, remove ? "REMOVE FRIEND" : "BLOCK PLAYER", FD(28 * s), A(Theme.Text), mx + pad, my + 30 * s, 26 * s, 0.28f * s);
            Theme.DrawWrapped(g, UiLocale.Format(remove ? "{0} leaves your list and you leave theirs. Either of you can send a new request later."
                                                        : "{0} is taken off your list, cannot send you requests and no longer sees when you are online. They are not told.", ask.Who.Name),
                FB(13.5f * s), A(Theme.Muted), mx + pad, my + 72 * s, mw - 2 * pad, 64 * s);
            float bw = 190 * s, bh = 44 * s, by = my + mh - bh - pad;
            FriendsButton(g, "friends:no", "CANCEL", mx + mw - 2 * bw - pad - 12 * s, by, bw, bh, 14);
            FriendsButton(g, "friends:yes", remove ? "REMOVE" : "BLOCK", mx + mw - bw - pad, by, bw, bh, 14, primary: true);
            PopFade(g, st);
        }

        // ---- small parts ---------------------------------------------------------------------------------------------
        void FriendsButton(Graphics g, string id, string label, float x, float y, float w, float h, float px, bool primary = false, bool on = true)
        {
            while (px > 8 && Theme.TextWidth(g, label, FB(px * _s, true), px * _s * 0.08f) > w - 16 * _s) px -= 0.5f;   // (a longer word in another language)
            Theme.ButtonAnimated(g, label, x, y, w, h, _s, primary, Hov(id, on && _hover == id), on, px * _s, _alpha, press: Press(id));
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
            float lw = Theme.Label(g, text, FM(11 * _s), A(Theme.Dim), x, y, 20 * _s, 11 * _s * 0.16f);
            HLine(g, x + lw + 14 * _s, x + w, y + 10 * _s);
            return y + 28 * _s;
        }

        // "Ann #0002": a player's name is never translated; too long, it ends in "..."
        void FriendsName(Graphics g, string full, float px, float x, float y, float h, float max, Color color)
        {
            int at = full.LastIndexOf('#');
            string name = at > 0 ? full.Substring(0, at) : full, tag = at > 0 ? full.Substring(at) : "";
            Font f = FB(px * _s, true), tf = FM(px * 0.75f * _s);
            float tw = Theme.TextWidth(g, tag, tf, 0, false) + 4 * _s;
            string shown = name;
            for (int n = name.Length - 1; n > 0 && Theme.TextWidth(g, shown, f, 0, false) > max - tw; n--) shown = name.Substring(0, n) + "...";
            void Draw(string t, Font font, Color c, float tx)
            {
                var (cap, top) = Theme.Caps(font);
                using var b = new SolidBrush(A(c));
                g.DrawString(t, font, b, tx, y + (h - cap) / 2 - top, Theme.Typo);
            }
            Draw(shown, f, color, x);
            Draw(tag, tf, Theme.Dim, x + Theme.TextWidth(g, shown, f, 0, false) + 4 * _s);
        }

        // The big outlined words of an empty page (as NO MODS YET.): their height
        float FriendsOutline(Graphics g, string text, float x, float y)
        {
            var path = TextPath(text, 46 * _s);
            var b = path.GetBounds();
            var ps = g.Save();
            g.TranslateTransform(x, y - b.Top);
            using (var pen = new Pen(A(Theme.Dim), Math.Max(1, 1.5f * _s))) g.DrawPath(pen, path);
            g.Restore(ps);
            return b.Height;
        }
    }
}
