using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using OpenSmash.Core;

namespace OpenSmash.Launcher
{
    // The COMPETITIVE page (top menu, between MODS and SETTINGS): SSBU Arena's ranked 1v1, the competitive ladder of the
    // same account (OpenSmash itself has mastery points, no ranking). Its top 10 from the accounts service's public
    // ranked_board (OpenSmash.Core.RankedBoard; All / EU / NA East / SA), each row with the player's fighters (Max_Hamm's stock
    // icons as ssbuarena.com serves them: OpenSmash.Core.Fighters), name#tag, tier (its colour) and rating; the main
    // button opens the Play page's RANKED card (LauncherForm.Arena.cs: SSBU Arena installed, updated and started from there); "Full leaderboard" opens ssbuarena.com's. An empty board
    // or no answer is said quietly; the page asks again every minute while it is shown.
    // Also here: the fighter icons the home's top mastery and the account card draw.
    public partial class LauncherForm
    {
        List<RankedRow>? _rankedRows;
        bool _rankedAsked, _rankedFailed;
        int _rankedRegion;   // (an index of RankedBoard.Regions: 0 every region)
        int _rankedBusy;
        DateTime _rankedAt = DateTime.MinValue;
        readonly Dictionary<string, Image?> _fighterIcons = new();

        /// <summary>the COMPETITIVE page is offered (OPENSMASH_MASTERY_UI=0 or OPENSMASH_ARENA_CARD=0: not)</summary>
        static bool CompetitiveOn => Mastery.UiOn && Mastery.ArenaCardOn;

        async Task RankedRefresh(bool force = false)
        {
            if (!force && _rankedAsked && CommunityPoll.Fresh(_rankedAt, DateTime.UtcNow, CommunityPoll.Interval)) return;   // (the accounts service: at most every 5 minutes)
            if (Interlocked.Exchange(ref _rankedBusy, 1) == 1) return;
            try
            {
                int region = _rankedRegion;
                var rows = await RankedBoard.TopAsync(_account, RankedBoard.Regions[region], 10);
                if (region != _rankedRegion) return;   // (another region was picked meanwhile: its own answer follows)
                _rankedFailed = rows == null;
                if (rows != null) _rankedRows = rows;
                _rankedAsked = true;
                _rankedAt = DateTime.UtcNow;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { _rankedFailed = true; _rankedAsked = true; }
            finally { Interlocked.Exchange(ref _rankedBusy, 0); }
            if (_view == "competitive") Invalidate();
        }

        bool ActivateCompetitiveHit(string id)
        {
            switch (id)
            {
                case "comp:full":
                    OpenUrl(RankedBoard.LeaderboardPage);
                    return true;
            }
            if (id.StartsWith("comp:tab:") && int.TryParse(id.Substring(9), out int tab) && tab >= 0 && tab < BoardTabs().Count)
            {
                _boardTab = tab;
                _fighterPickOpen = false;
                Invalidate();
                return true;
            }
            if (id == "comp:fighter")
            {
                _fighterPickOpen = !_fighterPickOpen;
                // (opened at its top each time: nothing searched, on "All fighters")
                if (_fighterPickOpen) { _fighterQuery = ""; _fighterSel = _fighterFirst = 0; }
                Invalidate();
                return true;
            }
            if (id is "comp:fighter:panel" or "comp:fighter:bar") return true;
            if (id.StartsWith("comp:pick:"))
            {
                string key = id.Substring(10);
                FighterPick(key == "" ? null : key);
                return true;
            }
            if (id.StartsWith("comp:region:") && int.TryParse(id.Substring(12), out int r) && r >= 0 && r < RankedBoard.Regions.Length)
            {
                if (r != _rankedRegion) { _rankedRegion = r; _rankedRows = null; _rankedAsked = false; _ = RankedRefresh(force: true); }
                Invalidate();
                return true;
            }
            return false;
        }

        // ---- the fighter icons ---------------------------------------------------------------------------------------
        /// <summary>a fighter's icon (any spelling), once downloaded; null meanwhile or when there is none</summary>
        Image? FighterIcon(string? fighter)
        {
            string? folder = Fighters.IconFolder(fighter);
            if (folder == null) return null;
            if (_fighterIcons.TryGetValue(folder, out var img) && img != null) return img;
            byte[]? bytes = Fighters.Icon(_httpClient, fighter, () => { try { BeginInvoke(new Action(Invalidate)); } catch (InvalidOperationException) { } });
            if (bytes == null) return null;
            try
            {
                using var ms = new MemoryStream(bytes);
                using var raw = Image.FromStream(ms);
                img = new Bitmap(raw);
            }
            catch (Exception e) when (e is ArgumentException or OutOfMemoryException or ExternalException) { img = null; }
            _fighterIcons[folder] = img;
            return img;
        }

        /// <summary>a fighter's stock icon in a size x size square; without one, its initial on a disc</summary>
        void DrawFighter(Graphics g, string? fighter, float x, float y, float size)
        {
            if (string.IsNullOrEmpty(fighter)) return;
            if (FighterIcon(fighter) is { } img)
            {
                var im = g.InterpolationMode;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                if (_alpha >= 0.999f) g.DrawImage(img, x, y, size, size);
                else
                {
                    using var ia = new System.Drawing.Imaging.ImageAttributes();
                    ia.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix { Matrix33 = _alpha });
                    g.DrawImage(img, new Rectangle((int)x, (int)y, (int)size, (int)size), 0, 0, img.Width, img.Height, GraphicsUnit.Pixel, ia);
                }
                g.InterpolationMode = im;
                return;
            }
            using (var b = new SolidBrush(A(Theme.Bg3))) g.FillEllipse(b, x, y, size, size);
            string name = Fighters.Name(fighter);
            Theme.Label(g, name.Length > 0 ? name.Substring(0, 1).ToUpperInvariant() : "?", FM(size * 0.42f, true), A(Theme.Muted), x, y, size, 0, StringAlignment.Center, size);
        }

        // the text, cut with an ellipsis to fit w (names come from the board as they are: they are not localized)
        static string Fit(Graphics g, string text, Font f, float w, float spacing = 0)
        {
            if (Theme.TextWidth(g, text, f, spacing, false) <= w) return text;
            for (int n = text.Length - 1; n > 0; n--)
            {
                string t = text.Substring(0, n).TrimEnd() + "…";
                if (Theme.TextWidth(g, t, f, spacing, false) <= w) return t;
            }
            return "…";
        }

        static Color TierColor(RankedRow r)
        {
            string c = r.TierColor ?? "#8C9AAD";
            try { return Color.FromArgb(255, Convert.ToInt32(c.Substring(1, 2), 16), Convert.ToInt32(c.Substring(3, 2), 16), Convert.ToInt32(c.Substring(5, 2), 16)); }
            catch (FormatException) { return Color.FromArgb(255, 0x8C, 0x9A, 0xAD); }
        }

        // ---- the page ------------------------------------------------------------------------------------------------
        // The PROFILE page: the player on the left (the account: its name, its mastery per fighter, the leaderboard choice,
        // sign out; signed out, the sign-in), one leaderboard on the right with a switch between SSBU Arena's ranked top 10
        // and the top mastery (the GSP top 10 with OPENSMASH_MASTERY_UI=0). Playing ranked starts from the Play page and
        // the players online are said there: neither is repeated here.
        int _boardTab;   // (an index of BoardTabs())
        // the MASTERY board of one fighter (the accounts service's opensmash_mastery_board(p_fighter)): the fighter key
        // picked (null: every fighter, _topMastery) and its rows. The list to pick from is open under its chip: what is
        // typed to search it, the row the keys are on, its first row shown and how many it shows.
        string? _masteryFighter;
        List<MasteryRow>? _fighterMastery;
        bool _fighterMasteryAsked, _fighterPickOpen;
        string _fighterQuery = "";
        int _fighterSel, _fighterFirst, _fighterShown = 1;
        // (its bar, as PaintFighterPick last drew it, for the drag: the track's top and height, the thumb's height, the rows)
        bool _fighterBarDrag;
        float _fighterTrackTop, _fighterTrackH, _fighterThumbH;
        int _fighterCount;

        /// <summary>the fighter filter is offered: only the accounts service has a board per fighter</summary>
        bool FighterFilterOn => AccountMode;

        /// <summary>the mouse went down on the list's bar: the thumb is dragged from there (LauncherForm.cs OnMouseDown)</summary>
        void FighterBarDown(int y) { _fighterBarDrag = true; FighterBarTo(y); }

        /// <summary>the list's thumb centred on y, as far as the track goes</summary>
        void FighterBarTo(int y)
        {
            float travel = _fighterTrackH - _fighterThumbH;
            if (!_fighterPickOpen || travel <= 0 || _fighterCount <= _fighterShown) return;
            float frac = Math.Clamp((y - _fighterThumbH / 2 - _fighterTrackTop) / travel, 0f, 1f);
            _fighterFirst = (int)Math.Round(frac * (_fighterCount - _fighterShown));
            Invalidate();
        }

        /// <summary>the open list's rows: "All fighters" (null) first when nothing is searched, then the fighters whose
        /// name has what was typed</summary>
        List<string?> FighterEntries()
        {
            var rows = new List<string?>();
            if (_fighterQuery == "") rows.Add(null);
            foreach (string k in Mastery.FighterKeys)
                if (Mastery.FighterName(k).Contains(_fighterQuery, StringComparison.OrdinalIgnoreCase)) rows.Add(k);
            return rows;
        }

        void FighterPick(string? key)
        {
            _fighterPickOpen = false;
            if (key == null) _masteryFighter = null;
            else if (key != _masteryFighter)
            {
                _masteryFighter = key; _fighterMastery = null; _fighterMasteryAsked = false;
                _ = FighterMasteryLoad(key);
            }
            Invalidate();
        }

        /// <summary>the wheel over the PROFILE page: the open fighter list, three rows a notch</summary>
        bool CompetitiveWheel(int delta)
        {
            if (!_fighterPickOpen) return false;
            _fighterFirst = Math.Max(0, _fighterFirst - Math.Sign(delta) * 3);   // (PaintFighterPick keeps it inside the list)
            Invalidate();
            return true;
        }

        /// <summary>the keys while the fighter list is open: Up / Down move through it, Enter picks, Esc closes, letters
        /// and digits search by name, Backspace takes one back. Every key is the list's while it is open.</summary>
        bool FighterPickKey(KeyEventArgs e)
        {
            var rows = FighterEntries();
            char typed = e.KeyCode >= Keys.A && e.KeyCode <= Keys.Z ? (char)('a' + (e.KeyCode - Keys.A))
                : e.KeyCode >= Keys.D0 && e.KeyCode <= Keys.D9 ? (char)('0' + (e.KeyCode - Keys.D0))
                : e.KeyCode == Keys.Space ? ' ' : '\0';
            if (e.KeyCode is Keys.Up or Keys.Down)
            {
                _fighterSel = Math.Clamp(_fighterSel + (e.KeyCode == Keys.Down ? 1 : -1), 0, Math.Max(0, rows.Count - 1));
                if (_fighterSel < _fighterFirst) _fighterFirst = _fighterSel;
                if (_fighterSel >= _fighterFirst + _fighterShown) _fighterFirst = _fighterSel - _fighterShown + 1;
            }
            else if (e.KeyCode == Keys.Enter) { if (_fighterSel >= 0 && _fighterSel < rows.Count) FighterPick(rows[_fighterSel]); }
            else if (e.KeyCode == Keys.Escape) _fighterPickOpen = false;
            else if (e.KeyCode == Keys.Back) { if (_fighterQuery.Length > 0) { _fighterQuery = _fighterQuery.Substring(0, _fighterQuery.Length - 1); _fighterSel = _fighterFirst = 0; } }
            else if (typed != '\0' && !e.Control && !e.Alt) { if (_fighterQuery.Length < 24) { _fighterQuery += typed; _fighterSel = _fighterFirst = 0; } }
            e.SuppressKeyPress = true;
            Invalidate();
            return true;
        }

        async Task FighterMasteryLoad(string fighter)
        {
            List<MasteryRow>? rows = null;
            try { rows = await Mastery.ServiceBoardAsync(_account, 10, fighter); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { }
            if (fighter != _masteryFighter) return;   // (another fighter was picked meanwhile: its own answer follows)
            _fighterMastery = rows;
            _fighterMasteryAsked = true;
            if (_view == "competitive") Invalidate();
        }

        /// <summary>the leaderboards this build offers, in the switch's order: "ranked" (SSBU Arena), "mastery" or "gsp"</summary>
        static List<string> BoardTabs()
        {
            var tabs = new List<string>();
            if (CompetitiveOn) tabs.Add("ranked");
            if (!Mastery.UiOn) tabs.Add("gsp");
            else if (Mastery.TopOn) tabs.Add("mastery");
            return tabs;
        }

        // (the old sign-in with a Discord application, a local build's: its card only when there is something to show)
        bool ProfileMeShown => AccountMode || _discordHasApp || _discord != null || _mine != null || _boardMeId != null;

        void PaintCompetitive(Graphics g, int W, int H)
        {
            float s = _s, x = Gutter * s, total = W - 2 * x, gap = 28 * s;
            PaintSectionHead(g, "04 / PROFILE", "PROFILE");
            float top = ContentTop * s, bottom = H - StatusH * s - 30 * s;
            var tabs = BoardTabs();
            bool me = ProfileMeShown;
            float meW = !me ? 0 : tabs.Count == 0 ? Math.Min(total, 520 * s) : Math.Clamp(total * 0.36f, 320 * s, 400 * s);
            if (me)
            {
                var st = PushReveal(g, 0);
                PaintProfileMe(g, x, top, meW, bottom - top);
                PopFade(g, st);
            }
            if (tabs.Count > 0) PaintBoard(g, me ? x + meW + gap : x, me ? total - meW - gap : total, top, bottom, tabs);
        }

        // The player's card, from y down, at most maxH high (it is as high as what it holds).
        void PaintProfileMe(Graphics g, float x, float y, float w, float maxH)
        {
            float s = _s, pad = 20 * s, ix = x + pad, iw = w - 2 * pad, cut = 22 * s, bh = 34 * s;
            void Card(float h)
            {
                using (var path = Theme.CutCorner(x, y, w, h, cut))
                {
                    using (var b = new SolidBrush(A(Theme.Bg2))) g.FillPath(b, path);
                    using (var pen = new Pen(A(Theme.Line), Math.Max(1, s))) g.DrawPath(pen, path);
                }
                using (var pen = new Pen(A(Theme.Dim), Math.Max(1, 1.5f * s))) g.DrawLine(pen, x + w - cut, y, x + w, y + cut);
            }
            bool mastery = Mastery.UiOn;
            var me = AccountMode && _account!.SignedIn ? _account.Me : null;

            // signed out (the accounts service, or a local build's Discord application): one line and the sign-in
            if ((AccountMode && me == null) || (!AccountMode && _discord == null && _discordHasApp))
            {
                bool busy = AccountMode ? _accountBusy : _discordBusy;
                string error = AccountMode ? _accountError : "";
                string label = busy ? "FINISH IN THE BROWSER  ×" : !AccountMode || _account?.Service.SignInPage == null ? "SIGN IN WITH DISCORD" : "SIGN IN";
                string id = AccountMode ? (busy ? "discord:cancel" : "discord:signin") : busy ? "community:cancel" : "community:signin";
                string line = mastery ? "Sign in to see your mastery and rank." : "Sign in to see your GSP and rank.";
                var lf = FB(15 * s);
                float lineH = (float)Math.Ceiling(g.MeasureString(UiLocale.Text(line), lf, (int)Math.Max(1, iw - cut)).Height);
                float h = pad + lineH + 14 * s + bh + (error != "" ? 24 * s : 0) + pad;
                Card(h);
                Theme.DrawWrapped(g, line, lf, A(Theme.Muted), ix, y + pad, iw - cut, lineH + 2 * s);
                float by = y + pad + lineH + 14 * s;
                Theme.ButtonAnimated(g, label, ix, by, iw, bh, s, primary: true, Hov(id, _hover == id), true, 12 * s, _alpha, press: Press(id));
                AddHit(id, ix, by, iw, bh);
                if (error != "") Theme.Label(g, Fit(g, UiLocale.Text(error), FB(12 * s), iw), FB(12 * s), A(Theme.Bad), ix, by + bh + 6 * s, 16 * s);
                return;
            }

            // who: the picture (or the initial), the name, and the place in the corner
            float a = 48 * s, headH = pad + a + 16 * s;
            string? accountName = me?.Username;
            string who = _discord?.Shown ?? me?.Display ?? "You";
            int rank = _mine?.Rank > 0 ? _mine.Rank : _discordRank;
            if (mastery && AccountMode) rank = 0;   // (the mastery place is said in the MASTERY section's head)
            uint best = _mine?.Gsp ?? (_discordRecords.Count > 0 ? _discordRecords[0].Gsp : 0u);
            int bestFighter = _mine?.Fighter ?? (_discordRecords.Count > 0 ? _discordRecords[0].Fighter : -1);
            string gspLine = best > 0
                ? UiLocale.Format("{0} GSP  ·  {1}", best.ToString("N0", CultureInfo.InvariantCulture), DiscordAccount.FighterName(bestFighter))
                : UiLocale.Text("No GSP yet: play Quickplay online");
            void Head(string sub)
            {
                float ay = y + pad;
                using (var clip = new GraphicsPath())
                {
                    clip.AddEllipse(ix, ay, a, a);
                    if (_discordAvatar != null) { var gs = g.Save(); g.SetClip(clip, CombineMode.Intersect); g.DrawImage(_discordAvatar, ix, ay, a, a); g.Restore(gs); }
                    else
                    {
                        using (var b = new SolidBrush(A(_discord != null || accountName != null ? Color.FromArgb(255, 88, 101, 242) : Theme.Bg3))) g.FillPath(b, clip);
                        // (the signed-in account without a picture: its initial, as the header shows it)
                        if (_discord == null && !string.IsNullOrEmpty(accountName))
                            Theme.Label(g, accountName.Substring(0, 1).ToUpperInvariant(), FB(21 * s, true), A(Color.White), ix, ay, a, 0, StringAlignment.Center, a);
                    }
                }
                float rw = rank > 0 ? Theme.Label(g, "#" + rank.ToString(CultureInfo.InvariantCulture), FD(26 * s), A(Theme.Accent), x, ay, a, 0, StringAlignment.Far, w - pad - cut / 2) : 0;
                float tx = ix + a + 14 * s, tw = Math.Max(1, iw - a - 14 * s - (rw > 0 ? rw + cut / 2 + 10 * s : cut / 2));
                var nf = FB(19 * s, true);
                Theme.Label(g, Fit(g, who, nf, tw), nf, A(Theme.Text), tx, ay + 1 * s, 24 * s);
                Theme.Label(g, Fit(g, UiLocale.Text(sub), FB(13 * s), tw), FB(13 * s), A(Theme.Muted), tx, ay + 27 * s, 18 * s);
            }

            // (a local build's Discord sign-in, or only the install's leaderboard row: the name and the GSP; its card
            // under the header - LauncherForm.Discord.cs - has the rest)
            if (!AccountMode)
            {
                Card(headH + 4 * s);
                Head(gspLine);
                if (_discord != null) AddHit("community:me", x, y, w, headH + 4 * s);
                return;
            }

            // the account: its ranked row when the board shown has it, its mastery per fighter (as many as fit), then
            // the leaderboard choice, the account page and sign out
            var mine = CompetitiveOn ? MyRankedRow() : null;
            float rankedH = mine != null ? 34 * s : 0, mRowH = 22 * s;
            float errorH = _accountError != "" ? 22 * s : 0, buttonsH = bh + 10 * s + bh;
            float fixedH = headH + rankedH + errorH + 16 * s + buttonsH + pad;
            float masteryFixed = 26 * s + 18 * s + 14 * s;   // (PaintAccountMastery: its head and its columns)
            int fit = mastery ? (int)Math.Clamp(Math.Floor((maxH - fixedH - masteryFixed) / mRowH), 1, 8) : 0;
            var mrows = mastery && _mastery != null ? _mastery.Fighters.Take(fit).ToList() : new List<MasteryFighter>();
            float bodyH = mastery ? masteryFixed + Math.Max(1, mrows.Count) * mRowH : 30 * s;
            float ch = fixedH + bodyH;
            Card(ch);
            Head(me!.DiscordId != null ? "Signed in with Discord" : "Signed in");
            float cy = y + headH;
            HLine(g, ix, ix + iw, cy);
            if (mine != null)
            {
                var tc = TierColor(mine);
                float em = 12 * s, ey = cy + rankedH / 2;
                float lw = Theme.Label(g, "RANKED", FM(12 * s, true), A(Theme.Dim), ix, cy, rankedH, 12 * s * 0.12f);
                float ex = ix + lw + 14 * s;
                using (var b = new SolidBrush(A(tc)))
                    g.FillPolygon(b, new[] { new PointF(ex + em / 2, ey - em / 2 - 2 * s), new PointF(ex + em + 1 * s, ey), new PointF(ex + em / 2, ey + em / 2 + 2 * s), new PointF(ex - 1 * s, ey) });
                Theme.Label(g, mine.Tier != "" ? mine.Tier.ToUpperInvariant() : "UNRANKED", FM(12 * s, true), A(tc), ex + em + 10 * s, cy, rankedH, 12 * s * 0.1f);
                Theme.Label(g, RankedBoard.RatingShown(mine), FD(20 * s), A(Theme.Text), ix, cy, rankedH, 0.3f * s, StringAlignment.Far, iw);
                cy += rankedH;
                HLine(g, ix, ix + iw, cy);
            }
            cy += 14 * s;
            if (mastery) PaintAccountMastery(g, ix, cy, iw, mrows, mRowH);
            else Theme.Label(g, Fit(g, gspLine, FB(14 * s), iw), FB(14 * s), A(Theme.Muted), ix, cy, 20 * s);
            float by2 = y + ch - pad - bh, by1 = by2 - 10 * s - bh;
            if (_accountError != "") Theme.Label(g, Fit(g, UiLocale.Text(_accountError), FB(12 * s), iw), FB(12 * s), A(Theme.Bad), ix, by1 - errorH, 16 * s);
            // (v0.5.0) the leaderboard choice: the official lobbies list a signed-in account by its name unless it hides
            string shownLabel = _accountShown ? "HIDE MY NAME ON THE LEADERBOARD" : "SHOW MY NAME ON THE LEADERBOARD";
            Theme.ButtonAnimated(g, shownLabel, ix, by1, iw, bh, s, primary: !_accountShown, Hov("account:shown", _hover == "account:shown"), true, 11 * s, _alpha, press: Press("account:shown"));
            AddHit("account:shown", ix, by1, iw, bh);
            float half = (iw - 10 * s) / 2;
            bool page = _account?.Service.AccountPage != null;
            if (page)
            {
                Theme.ButtonAnimated(g, "ACCOUNT PAGE", ix, by2, half, bh, s, primary: false, Hov("account:page", _hover == "account:page"), true, 12 * s, _alpha, press: Press("account:page"));
                AddHit("account:page", ix, by2, half, bh);
            }
            float sx = page ? ix + half + 10 * s : ix, sw = page ? half : iw;
            Theme.ButtonAnimated(g, "SIGN OUT", sx, by2, sw, bh, s, primary: false, Hov("discord:signout", _hover == "discord:signout"), true, 12 * s, _alpha, press: Press("discord:signout"));
            AddHit("discord:signout", sx, by2, sw, bh);
        }

        // One leaderboard, cw wide from x, between cy and bottom: the switch (when there are two) and the region filter,
        // the columns, ten rows at most, and the link to the whole list.
        void PaintBoard(Graphics g, float x, float cw, float cy, float bottom, List<string> tabs)
        {
            float s = _s;
            if (_boardTab < 0 || _boardTab >= tabs.Count) _boardTab = 0;
            string tab = tabs[_boardTab];
            float top = cy + 56 * s;
            var hf = FM(11 * s);
            float sp = 11 * s * 0.16f;
            // (a chip of the switch and of the region filter; right = its right edge is at px. The x after or before it.)
            float Chip(string id, string text, bool on, float px, bool right)
            {
                var f = FM(11 * s, true);
                float w = Theme.TextWidth(g, text, f, sp) + 26 * s, h = 26 * s;
                if (right) px -= w;
                float hv = Hov(id, _hover == id);
                using (var p = Theme.Para(px, cy, w, h, 6 * s))
                {
                    if (on) { using var b = new SolidBrush(A(Theme.Accent)); g.FillPath(b, p); }
                    else
                    {
                        using (var b = new SolidBrush(A(Theme.Mix(Theme.Bg2, Theme.Bg3, hv)))) g.FillPath(b, p);
                        using (var pen = new Pen(A(Theme.Line), Math.Max(1, s))) g.DrawPath(pen, p);
                    }
                }
                Theme.Label(g, text, f, A(on ? Color.White : Theme.Mix(Theme.Muted, Theme.Text, hv)), px, cy, h, sp, StringAlignment.Center, w);
                AddHit(id, px, cy, w, h);
                return right ? px - 8 * s : px + w + 8 * s;
            }
            {
                var st = PushReveal(g, 1);
                if (tabs.Count > 1)
                {
                    float tx = x;
                    for (int i = 0; i < tabs.Count; i++)
                        tx = Chip("comp:tab:" + i.ToString(CultureInfo.InvariantCulture), tabs[i] == "ranked" ? "RANKED" : tabs[i] == "mastery" ? "MASTERY" : "GSP", i == _boardTab, tx, false);
                }
                else
                {
                    string title = tab == "ranked" ? "RANKED TOP 10" : tab == "mastery" ? "TOP MASTERY"
                        : _ranked > 0 ? UiLocale.Format("GSP LEADERBOARD  ·  {0} RANKED", _ranked.ToString("N0", CultureInfo.InvariantCulture)) : "GSP LEADERBOARD";
                    Theme.Label(g, title, FM(12 * s, true), A(Theme.Dim), x, cy, 26 * s, 12 * s * 0.14f);
                }
                if (tab == "ranked")
                {
                    // (All / EU / NA East / SA: the board's region filter)
                    float rx = x + cw;
                    for (int i = RankedBoard.Regions.Length - 1; i >= 0; i--)
                        rx = Chip("comp:region:" + i.ToString(CultureInfo.InvariantCulture), RankedBoard.RegionLabels[i], i == _rankedRegion, rx, true);
                }
                else if (tab == "mastery" && FighterFilterOn)
                {
                    // (every fighter, or one fighter's board: the chip opens the list to pick from and says the one picked)
                    string label = _masteryFighter != null ? Mastery.FighterName(_masteryFighter).ToUpperInvariant() : UiLocale.Text("ALL FIGHTERS");
                    Chip("comp:fighter", label + "  ▾", _masteryFighter != null || _fighterPickOpen, x + cw, true);
                }
                PopFade(g, st);
            }
            // the whole list on its site, under the rows
            {
                string id = tab == "ranked" ? "comp:full" : "community:board";
                float hv = Hov(id, _hover == id), lh = 22 * s;
                float lw = Theme.Label(g, "FULL LEADERBOARD  →", FM(12 * s, true), A(Theme.Mix(Theme.Muted, Theme.Accent, hv)), x, bottom + 4 * s, lh, 12 * s * 0.08f);
                AddHit(id, x, bottom + 4 * s, lw, lh);
                if (tab != "gsp") Theme.Label(g, "Stock icons by Max_Hamm", FB(11 * s), A(Theme.Dim), 0, bottom + 6 * s, 16 * s, 0, StringAlignment.Far, x + cw);
            }
            if (tab == "ranked") PaintRankedRows(g, x, cw, top, bottom, hf, sp);
            else PaintPointsRows(g, x, cw, top, bottom, hf, sp, tab == "mastery");
            if (tab == "mastery" && FighterFilterOn && _fighterPickOpen) PaintFighterPick(g, x + cw, cy + 30 * s, bottom);
            else _fighterPickOpen = false;
        }

        // What a board says in place of its rows: still asked, or nothing to show.
        void BoardNote(Graphics g, float x, float top, string text)
        {
            var st = PushReveal(g, 2);
            Theme.Label(g, text, FB(15 * _s), A(Theme.Muted), x, top + 20 * _s, 22 * _s);
            PopFade(g, st);
        }

        // The top mastery (each row with its main fighter's icon) or, with OPENSMASH_MASTERY_UI=0, the GSP top 10 (each
        // row with the player's picture): #, the player, the points.
        void PaintPointsRows(Graphics g, float x, float cw, float top, float bottom, Font hf, float sp, bool mastery)
        {
            float s = _s;
            float cPos = x + 34 * s, cIcon = x + 52 * s, cPoints = x + cw - 14 * s;
            {
                var st = PushReveal(g, 1);
                Theme.Label(g, "#", hf, A(Theme.Dim), x, top - 22 * s, 20 * s, sp, StringAlignment.Far, cPos - x);
                Theme.Label(g, "PLAYER", hf, A(Theme.Dim), cIcon, top - 22 * s, 20 * s, sp);
                Theme.Label(g, mastery ? "POINTS" : "GSP", hf, A(Theme.Dim), 0, top - 22 * s, 20 * s, sp, StringAlignment.Far, cPoints);
                HLine(g, x, x + cw, top);
                PopFade(g, st);
            }
            // (one fighter's board when one is picked: every row is then that fighter's)
            string? only = mastery && FighterFilterOn ? _masteryFighter : null;
            var mrows = only != null ? _fighterMastery : _topMastery;
            int n = mastery ? mrows?.Count ?? 0 : _top.Count;
            if (n == 0)
            {
                bool asked = !mastery ? _lobbyAsked : only != null ? _fighterMasteryAsked : _topMasteryAsked;
                BoardNote(g, x, top, !asked ? "Loading..." : only != null && mrows != null ? "No one yet." : "Not available now.");
                return;
            }
            float rowH = Math.Min(40 * s, Math.Max(22 * s, (bottom - top - 4 * s) / Math.Max(10, n)));
            for (int i = 0; i < n; i++)
            {
                float ry = top + i * rowH;
                if (ry + rowH > bottom + 1) break;
                var st = PushReveal(g, 2 + i);
                if (i % 2 == 1) using (var b = new SolidBrush(A(Color.FromArgb(70, Theme.Bg2)))) g.FillRectangle(b, x, ry, cw, rowH);
                float isz = Math.Min(28 * s, rowH - 8 * s), iy = ry + (rowH - isz) / 2, nx = cIcon + isz + 12 * s;
                long pos; string who, points; bool mineRow = false;
                if (mastery)
                {
                    var r = mrows![i];
                    pos = r.Pos > 0 ? r.Pos : i + 1; who = Mastery.Who(r); points = Mastery.N(r.Total);
                    if (only != null || r.MainFighter != "") DrawFighter(g, only ?? r.MainFighter, cIcon, iy, isz);
                }
                else
                {
                    var r = _top[i];
                    pos = r.Rank; who = CommunityFeed.Who(r); points = r.Gsp.ToString("N0", CultureInfo.InvariantCulture);
                    mineRow = _mine != null && r.Id == _mine.Id;
                    using var clip = new GraphicsPath();
                    clip.AddEllipse(cIcon, iy, isz, isz);
                    if (r.Avatar != "" && _boardAvatars.TryGetValue(r.Avatar, out var pic) && pic != null)
                    {
                        var gs = g.Save(); g.SetClip(clip, CombineMode.Intersect); g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.DrawImage(pic, cIcon, iy, isz, isz); g.Restore(gs);
                    }
                    else
                    {
                        using (var b = new SolidBrush(A(Theme.Bg3))) g.FillPath(b, clip);
                        Theme.Label(g, CommunityFeed.Initials(who), FM(isz * 0.36f, true), A(Theme.Muted), cIcon, iy, isz, 0, StringAlignment.Center, isz);
                    }
                }
                Theme.Label(g, pos.ToString(CultureInfo.InvariantCulture), FM(15 * s, true), A(pos <= 3 ? Theme.Accent : Theme.Dim), x, ry, rowH, 0, StringAlignment.Far, cPos - x);
                var nf = FB(16 * s, true);
                Theme.Label(g, Fit(g, who, nf, cPoints - nx - 110 * s), nf, A(mineRow ? Theme.Accent : Theme.Text), nx, ry, rowH);
                Theme.Label(g, points, FD(20 * s), A(mineRow ? Theme.Accent : Theme.Text), 0, ry, rowH, 0.3f * s, StringAlignment.Far, cPoints);
                HLine(g, x, x + cw, ry + rowH);
                PopFade(g, st);
            }
        }

        // The list to pick the MASTERY board's fighter from, open under its chip (its right edge at right, from y down to
        // bottom at most): a search line (what is typed narrows the list by name), then "All fighters" and every fighter
        // that has a board with its stock icon and name, in the roster's order. The wheel and Up / Down move through it;
        // the bar at its right says where it is.
        void PaintFighterPick(Graphics g, float right, float y, float bottom)
        {
            float s = _s, w = 260 * s, x = right - w, rowH = 30 * s, searchH = 34 * s;
            var rows = FighterEntries();
            int count = rows.Count;
            int shown = Math.Clamp((int)((bottom - y - searchH) / rowH), 1, Math.Max(1, count));
            _fighterShown = shown;
            _fighterFirst = Math.Clamp(_fighterFirst, 0, Math.Max(0, count - shown));
            _fighterSel = Math.Clamp(_fighterSel, 0, Math.Max(0, count - 1));
            float h = searchH + shown * rowH;
            using (var b = new SolidBrush(A(Theme.Bg))) g.FillRectangle(b, x, y, w, h);
            using (var pen = new Pen(A(Theme.Line), Math.Max(1, s))) g.DrawRectangle(pen, x, y, w, h);
            AddHit("comp:fighter:panel", x, y, w, h);   // (a click between the rows does not go through to the page)
            // the search line: what was typed and a caret, or what to do
            if (_fighterQuery == "") Theme.Label(g, "Type to search", FB(14 * s), A(Theme.Dim), x + 14 * s, y, searchH);
            else
            {
                float qw = Theme.Label(g, _fighterQuery, FB(14 * s), A(Theme.Text), x + 14 * s, y, searchH, 0, StringAlignment.Near, 0);
                using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, x + 14 * s + qw + 2 * s, y + 9 * s, Math.Max(1, 1.5f * s), searchH - 18 * s);
            }
            HLine(g, x, x + w, y + searchH);
            float ly = y + searchH;
            if (count == 0)
            {
                Theme.Label(g, "No fighter by that name.", FB(14 * s), A(Theme.Muted), x + 14 * s, ly, rowH);
                return;
            }
            bool bar = count > shown;
            float rw = bar ? w - 16 * s : w;
            for (int i = 0; i < shown; i++)
            {
                int at = _fighterFirst + i;
                string? key = rows[at];
                string id = "comp:pick:" + (key ?? "");
                float ry = ly + i * rowH, isz = 22 * s;
                float hv = Math.Max(Hov(id, _hover == id), _keys && at == _fighterSel ? 1 : 0);
                bool on = key == _masteryFighter;
                if (hv > 0) using (var b = new SolidBrush(A(Theme.Mix(Theme.Bg, Theme.Bg3, hv)))) g.FillRectangle(b, x + 1, ry, rw - 2, rowH);
                if (on) using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, x + 1, ry, 3 * s, rowH);
                if (key != null) DrawFighter(g, key, x + 12 * s, ry + (rowH - isz) / 2, isz);
                var f = FB(14 * s, on);
                string name = key != null ? Mastery.FighterName(key) : UiLocale.Text("All fighters");
                Theme.Label(g, Fit(g, name, f, rw - 58 * s), f, A(on ? Theme.Text : Theme.Mix(Theme.Muted, Theme.Text, hv)), x + 12 * s + isz + 10 * s, ry, rowH);
                AddHit(id, x, ry, rw, rowH);
            }
            _fighterCount = count;
            if (bar)
            {
                // (where the list is: the thumb's place and size are the rows shown out of all. It is dragged, and a
                // press on the track brings it there: LauncherForm.cs OnMouseDown / OnMouseMove)
                float bx = x + w - 11 * s, bh = shown * rowH - 8 * s, by = ly + 4 * s;
                float th = Math.Max(24 * s, bh * shown / count), ty = by + (bh - th) * _fighterFirst / Math.Max(1, count - shown);
                float hv = Math.Max(Hov("comp:fighter:bar", _hover == "comp:fighter:bar"), _fighterBarDrag ? 1 : 0);
                using (var b = new SolidBrush(A(Theme.Bg3))) g.FillRectangle(b, bx, by, 6 * s, bh);
                using (var b = new SolidBrush(A(Theme.Mix(Theme.Muted, Theme.Text, hv)))) g.FillRectangle(b, bx, ty, 6 * s, th);
                _fighterTrackTop = by; _fighterTrackH = bh; _fighterThumbH = th;
                AddHit("comp:fighter:bar", x + w - 16 * s, ly, 16 * s, shown * rowH);
            }
        }

        // SSBU Arena's ranked top 10.
        void PaintRankedRows(Graphics g, float x, float cw, float top, float bottom, Font hf, float sp)
        {
            float s = _s;
            // (the columns, left to right: #, three fighter icons, the player, the tier, W / L and the rating, the last two
            // right-aligned. Narrow, the icons are smaller and the tier column is just wide enough for its emblem and name,
            // so the player keeps its own space: the 20/11 constants put TIER left of PLAYER at the 1044 px window)
            bool compact = cw < 900 * s, narrow = cw < 640 * s;
            float iconSz = (narrow ? 24 : 30) * s, iconGap = (narrow ? 4 : 6) * s;
            float cPos = x + (narrow ? 26 : 34) * s, cIcons = x + (narrow ? 38 : 52) * s, cName = cIcons + 3 * (iconSz + iconGap) + (narrow ? 8 : 14) * s;
            float cRating = x + cw - 14 * s, cWl = cRating - (compact ? 68 : 120) * s;
            float tierW = (narrow ? 112 : compact ? 140 : 190) * s, cTier = cWl - (compact ? 66 : 110) * s - tierW;   // (112: GRANDMASTER whole)
            {
                var st = PushReveal(g, 1);
                Theme.Label(g, "#", hf, A(Theme.Dim), x, top - 22 * s, 20 * s, sp, StringAlignment.Far, cPos - x);
                Theme.Label(g, "FIGHTERS", hf, A(Theme.Dim), cIcons, top - 22 * s, 20 * s, sp);
                Theme.Label(g, "PLAYER", hf, A(Theme.Dim), cName, top - 22 * s, 20 * s, sp);
                Theme.Label(g, "TIER", hf, A(Theme.Dim), cTier, top - 22 * s, 20 * s, sp);
                Theme.Label(g, "W / L", hf, A(Theme.Dim), 0, top - 22 * s, 20 * s, sp, StringAlignment.Far, cWl);
                Theme.Label(g, "RATING", hf, A(Theme.Dim), 0, top - 22 * s, 20 * s, sp, StringAlignment.Far, cRating);
                HLine(g, x, x + cw, top);
                PopFade(g, st);
            }

            var rows = _rankedRows ?? new List<RankedRow>();
            if (rows.Count == 0)
            {
                // (quietly: still asked, an empty board today, or no answer - asked again in a few minutes)
                BoardNote(g, x, top, !_rankedAsked ? "Loading..." : _rankedFailed ? "Not available now." : "No ranked results yet.");
                return;
            }

            float rowH = Math.Min(40 * s, Math.Max(24 * s, (bottom - top - 4 * s) / Math.Max(10, rows.Count)));
            var mine = MyRankedRow();
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                float ry = top + i * rowH;
                if (ry + rowH > bottom + 1) break;
                var st = PushReveal(g, 2 + i);
                if (i % 2 == 1) using (var b = new SolidBrush(A(Color.FromArgb(70, Theme.Bg2)))) g.FillRectangle(b, x, ry, cw, rowH);
                long pos = r.Rank > 0 ? r.Rank : i + 1;
                Theme.Label(g, pos.ToString(CultureInfo.InvariantCulture), FM(15 * s, true), A(pos <= 3 ? Theme.Accent : Theme.Dim), x, ry, rowH, 0, StringAlignment.Far, cPos - x);
                float ix = cIcons, isz = Math.Min(iconSz, rowH - 10 * s);
                foreach (var f in r.Fighters.Take(3))
                {
                    DrawFighter(g, f.Fighter, ix, ry + (rowH - isz) / 2, isz);
                    ix += isz + iconGap;
                }
                // the player and its tag, clipped to their column (the tag only when it fits after the name)
                float nameW = cTier - cName - 12 * s;
                string tag = "#" + r.Tag.ToString("0000", CultureInfo.InvariantCulture);
                var nf = FB((narrow ? 15 : 16) * s, true);
                float tagW = Theme.TextWidth(g, tag, FM(12 * s), 0, false) + 4 * s;
                bool showTag = Theme.TextWidth(g, r.Username, nf, 0, false) + tagW <= nameW;
                var cs = g.Save();
                g.SetClip(new RectangleF(cName, ry, Math.Max(1, nameW), rowH), CombineMode.Intersect);
                float nw = Theme.Label(g, Fit(g, r.Username, nf, nameW), nf, A(r == mine ? Theme.Accent : Theme.Text), cName, ry, rowH);
                if (showTag) Theme.Label(g, tag, FM(12 * s), A(Theme.Dim), cName + nw + 4 * s, ry + 1 * s, rowH);
                g.Restore(cs);
                // the tier: its emblem (a diamond in its colour) and its name
                var tc = TierColor(r);
                float em = 12 * s, ex = cTier, ey = ry + rowH / 2;
                using (var b = new SolidBrush(A(tc)))
                    g.FillPolygon(b, new[] { new PointF(ex + em / 2, ey - em / 2 - 2 * s), new PointF(ex + em + 1 * s, ey), new PointF(ex + em / 2, ey + em / 2 + 2 * s), new PointF(ex - 1 * s, ey) });
                string tier = r.Tier != "" ? r.Tier.ToUpperInvariant() : "UNRANKED";
                var tf = FM((narrow ? 11 : 12) * s, true);
                float tierTextW = tierW - em - 10 * s;
                tier = Fit(g, tier, tf, tierTextW, 12 * s * 0.1f);
                Theme.Label(g, tier, tf, A(tc), ex + em + 10 * s, ry, rowH, 12 * s * 0.1f);
                Theme.Label(g, r.Wins.ToString(CultureInfo.InvariantCulture) + " / " + r.Losses.ToString(CultureInfo.InvariantCulture), FM(13 * s), A(Theme.Muted), 0, ry, rowH, 0, StringAlignment.Far, cWl);
                Theme.Label(g, RankedBoard.RatingShown(r), FD(20 * s), A(Theme.Text), 0, ry, rowH, 0.3f * s, StringAlignment.Far, cRating);
                HLine(g, x, x + cw, ry + rowH);
                PopFade(g, st);
            }
        }
    }
}
