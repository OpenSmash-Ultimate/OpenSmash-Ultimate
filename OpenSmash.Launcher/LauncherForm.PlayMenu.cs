using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using OpenSmash.Core;
using OpenSmash.Core.Arena;

namespace OpenSmash.Launcher
{
    // The PLAY page (0.6.0, the launcher's first page): RANKED · SSBU ARENA as a big panel on the left (LauncherForm.Arena.cs
    // installs, updates and starts it), and three compact cards on the right: VANILLA, MODDED (a launch preset picked from
    // its list: LauncherForm.Presets.cs) and HDR (LauncherForm.Hdr.cs). Each card's PLAY starts exactly what it
    // says, and PRIVATE ROOM (an outlined button beside it) hosts or joins a room by code with that card's mods. Without SSBU Arena's card
    // (OPENSMASH_ARENA_CARD=0 or OPENSMASH_MASTERY_UI=0) VANILLA takes the big panel.
    // Keys and the pad (LauncherForm.Pad.cs): the arrows move between every button, link and the preset list on the page
    // (by where they are drawn), Enter presses, Esc closes the list. The last card played is marked (build\launch_mode.txt:
    // vanilla, mods, arena, hdr; it only marks: what PLAY does is the card's).
    public partial class LauncherForm
    {
        string _playFocus = "";   // (keys / pad: the control chosen on the page)
        readonly List<(string Id, RectangleF R)> _playFocusables = new();
        string _lastMode = "mods";   // (the card last played: marked)
        RectangleF _presetSelRect;

        /// <summary>the PLAY page (the brand, the header's PLAY, the game's own news asking for RANKED)</summary>
        void OpenPlayPage()
        {
            GoView("play");
            _ = ArenaLook();   // (LauncherForm.Arena.cs: the install looked at again, at most every 30 s)
            Invalidate();
        }

        void PlayEnter()
        {
            _presetsOpen = false;
            _playFocus = "";
            PresetsReload();
            if (CompetitiveOn) { _ = ArenaLook(); _ = RankedRefresh(); }   // (the player's own row of the ranked board, when it is in it)
        }

        /// <summary>the focus for keys put on the last played card's main button</summary>
        string PlayDefaultFocus() => _lastMode switch
        {
            "vanilla" => "play:vanilla",
            "arena" when CompetitiveOn => ArenaButtons(_arenaState).FirstOrDefault(b => b.Primary && b.On).Id ?? "play:mods",
            "hdr" => _playFocusables.Select(f => f.Id).FirstOrDefault(i => i.StartsWith("hdr:")) ?? "play:mods",
            _ => "play:mods",
        };

        void SetLastMode(string mode)
        {
            _lastMode = mode;
            try
            {
                Directory.CreateDirectory(_buildDir);
                File.WriteAllText(Path.Combine(_buildDir, "launch_mode.txt"), mode + "\n");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        void LoadLastMode()
        {
            try
            {
                string path = Path.Combine(_buildDir, "launch_mode.txt");
                string m = File.Exists(path) ? File.ReadAllText(path).Trim().ToLowerInvariant() : "";
                _lastMode = m is "vanilla" or "mods" or "arena" or "hdr" ? m : "mods";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _lastMode = "mods"; }
        }

        bool ActivatePlayHit(string id)
        {
            switch (id)
            {
                case "play:vanilla": PlayVanilla(room: false); return true;
                case "play:vanilla:room": PlayVanilla(room: true); return true;
                case "play:mods": PlayModded(room: false); return true;
                case "play:mods:room": PlayModded(room: true); return true;
                case "play:preset": PresetsToggle(); return true;
                case "play:leaderboard": GoView("competitive"); return true;
                case "play:hdr:about": OpenUrl(HdrPage); return true;
                case "hdr:install": case "hdr:retry": case "hdr:update":
                    if (id == "hdr:update") SetLastMode("hdr");
                    _ = HdrInstallOrUpdateAsync(); Invalidate(); return true;
                case "hdr:cancel": HdrCancel(); Invalidate(); return true;
                case "hdr:play": SetLastMode("hdr"); HdrPlay(skipUpdate: false); return true;
                case "hdr:skip": SetLastMode("hdr"); HdrPlay(skipUpdate: true); return true;
                case "hdr:room": SetLastMode("hdr"); HdrPrivateRoom(); return true;
                case "hdr:uninstall": HdrUninstallAsk(); return true;
            }
            if (ActivatePresetHit(id)) return true;   // (LauncherForm.Presets.cs: the list and the editor)
            return false;
        }

        const string HdrPage = "https://github.com/HDR-Development/HewDraw-Remix";

        void HdrUninstallAsk()
        {
            if (UiLocale.Message(this, "Remove HewDraw Remix from this PC? Your other mods stay.", "OpenSmash", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            _ = HdrUninstallAsync();
            Invalidate();
        }

        // (HDR, LauncherForm.Hdr.cs: Vanilla and Modded leave HDR's workspace - HdrRestoreNormalWorkspace's "hdr-only off" -
        // without blocking the window: HdrLeaveAsync in StartPlayCore for every start that isn't HDR's, and for Modded also
        // before the preset is switched on, so the preset's switches land in the normal workspace.)
        void PlayVanilla(bool room)
        {
            if (Busy) return;
            SetLastMode("vanilla");
            if (room) StartHostJoin(withMods: false);
            else { _launchMode = "vanilla"; StartPlay(); }
        }

        void PlayModded(bool room)
        {
            if (Busy) return;
            SetLastMode("mods");
            string preset = _presetSel;
            async Task<bool> prepare() => await HdrLeaveAsync() && await PresetPrepare(preset);
            if (room) StartHostJoin(withMods: true, prepare: prepare);
            else { _launchMode = "mods"; StartPlay(prepare); }
        }

        // ---- keys and pad ----------------------------------------------------------------------------------------------

        // (0.6.0) What the arrows / the pad's d-pad reach besides the page's own controls: the header (the pages, the
        // account's SIGN IN, the window's close - the old home page's QUIT) and the status strip's links (VERIFY GAME
        // FILES, REPORT A PROBLEM). On PROFILE every control drawn is reached this way (its own paint adds none).
        void NavFocusables(int W, int H)
        {
            float s = _s, headerBottom = HeaderH * s, statusTop = H - StatusH * s;
            bool all = _view is "competitive" or "setup_modding";   // (pages that add no focus of their own: every control drawn)
            if (all) _playFocusables.Clear();
            var have = new HashSet<string>(_playFocusables.Select(f => f.Id));
            foreach (var h in _hits)
            {
                if (h.Id is "brand" or "min" or "modscroll" || h.Id.EndsWith(":block", StringComparison.Ordinal) || h.Id.EndsWith(":panel", StringComparison.Ordinal)) continue;
                bool chrome = h.Y + h.H <= headerBottom + 1 || h.Y >= statusTop - 1;
                if (!chrome && !all) continue;
                if (h.W < 2 || h.H < 2 || !have.Add(h.Id)) continue;
                _playFocusables.Add((h.Id, new RectangleF(h.X, h.Y, h.W, h.H)));
            }
            if (all && _keys && (_playFocus == "" || !have.Contains(_playFocus)))
                _playFocus = have.Contains("comp:arena") ? "comp:arena" : have.Contains("setup_start") ? "setup_start" : _playFocusables.FirstOrDefault().Id ?? "";
        }

        /// <summary>PROFILE: the arrows over every control, Enter, Esc back</summary>
        bool ProfileKey(KeyEventArgs e)
        {
            if (e.KeyCode is Keys.Escape or Keys.Back) { GoBack(); return true; }
            return PlayKey(e);
        }

        bool PlayKey(KeyEventArgs e)
        {
            if (_presetsOpen) return PresetsKey(e);
            if (e.KeyCode is Keys.Left or Keys.Right or Keys.Up or Keys.Down)
            {
                if (_playFocusables.Count == 0) return true;
                if (_playFocus == "" || !_playFocusables.Any(f => f.Id == _playFocus))
                {
                    string d = PlayDefaultFocus();
                    _playFocus = _playFocusables.Any(f => f.Id == d) ? d : _playFocusables[0].Id;
                }
                else _playFocus = FocusStep(_playFocusables, _playFocus, e.KeyCode);
                _hover = _playFocus;   // (the header's and PROFILE's controls light up on _hover)
            }
            else if (e.KeyCode == Keys.Enter)
            {
                string id = _hover != "" && _playFocusables.Any(f => f.Id == _hover) ? _hover : _playFocus;
                if (id == "" || !_playFocusables.Any(f => f.Id == id)) id = PlayDefaultFocus();
                if (_playFocusables.Any(f => f.Id == id)) { _playFocus = id; ActivateHit(id); }
            }
            else if (e.KeyCode is Keys.Escape or Keys.Back) { }   // (the first page: nothing to go back to)
            else return false;
            Invalidate();
            return true;
        }

        /// <summary>the control drawn next in a direction: the closest whose centre is that way, the sideways gap between the
        /// two counting double (so Down from a button goes to what is under it - a wide box too - not one far to the side)</summary>
        static string FocusStep(List<(string Id, RectangleF R)> all, string from, Keys key)
        {
            var cur = all.First(f => f.Id == from).R;
            float cx = cur.X + cur.Width / 2, cy = cur.Y + cur.Height / 2;
            string best = from;
            float bestScore = float.MaxValue;
            foreach (var (id, r) in all)
            {
                if (id == from) continue;
                float x = r.X + r.Width / 2, y = r.Y + r.Height / 2;
                float along, side;
                switch (key)
                {
                    case Keys.Left: along = cx - x; side = Gap(r.Top, r.Bottom, cur.Top, cur.Bottom) + 0.1f * Math.Abs(y - cy); if (r.Right > cur.Left + 1) continue; break;
                    case Keys.Right: along = x - cx; side = Gap(r.Top, r.Bottom, cur.Top, cur.Bottom) + 0.1f * Math.Abs(y - cy); if (r.Left < cur.Right - 1) continue; break;
                    case Keys.Up: along = cy - y; side = Gap(r.Left, r.Right, cur.Left, cur.Right) + 0.1f * Math.Abs(x - cx); if (r.Bottom > cur.Top + 1) continue; break;
                    default: along = y - cy; side = Gap(r.Left, r.Right, cur.Left, cur.Right) + 0.1f * Math.Abs(x - cx); if (r.Top < cur.Bottom - 1) continue; break;
                }
                if (along <= 0) continue;
                float score = along + 2 * side;
                if (score < bestScore) { bestScore = score; best = id; }
            }
            return best;
            static float Gap(float a0, float a1, float b0, float b1) => Math.Max(0, Math.Max(a0 - b1, b0 - a1));
        }

        void AddFocus(string id, float x, float y, float w, float h) => _playFocusables.Add((id, new RectangleF(x, y, w, h)));

        /// <summary>a control lit: under the mouse, or chosen with the keys / pad</summary>
        bool PlayHot(string id) => _hover == id || (_keys && !_presetsOpen && _playFocus == id);

        // ---- the page --------------------------------------------------------------------------------------------------

        void PaintPlayPage(Graphics g, int W, int H)
        {
            float s = _s;
            _playFocusables.Clear();
            float left = 84 * s, top = (HeaderH + 50) * s, bottom = H - StatusH * s - 26 * s;
            PaintOnlineLine(g, left, (HeaderH + 14) * s, 24 * s);
            float aw = W - 2 * left, gap = 20 * s;
            float rw = Math.Max(300 * s, aw * 0.3615f), hw = aw - gap - rw;
            float h = bottom - top;
            string[] side = CompetitiveOn ? new[] { "vanilla", "mods", "hdr" } : new[] { "mods", "hdr" };
            if (CompetitiveOn) PaintRankedHero(g, left, top, hw, h);
            else PaintVanillaHero(g, left, top, hw, h);
            float cg = 12 * s, ch = (h - cg * (side.Length - 1)) / side.Length;
            for (int i = 0; i < side.Length; i++)
                PaintModeCard(g, side[i], left + hw + gap, top + i * (ch + cg), rw, ch, i + 1);
            if (_keys && _playFocus == "" && _playFocusables.Count > 0)
            {
                string d = PlayDefaultFocus();
                _playFocus = _playFocusables.Any(f => f.Id == d) ? d : _playFocusables[0].Id;
            }
            if (_presetsOpen) PaintPresetList(g, W, H);   // (LauncherForm.Presets.cs: over the cards)
        }

        // ONLINE NOW · EU · 12 PLAYERS · 3 OPEN ROOMS, above the panels: what the PROFILE page's column shows (the home
        // page's before), from the same answers (LauncherForm.Community.cs: every 5 minutes, only while the window is shown)
        void PaintOnlineLine(Graphics g, float x, float y, float h)
        {
            float s = _s;
            bool up = _lobby != null && !_lobbyDown;
            Color dot = !_lobbyAsked ? Theme.Dim : up ? Theme.Ready : Theme.Bad;
            float d = 8 * s;
            using (var b = new SolidBrush(A(dot))) g.FillEllipse(b, x, y + (h - d) / 2, d, d);
            string head = UiLocale.Text(!_lobbyAsked ? "ASKING THE LOBBY..." : !up ? "LOBBY OFFLINE" : "ONLINE NOW");
            if (_regionLabel != "") head += "  ·  " + _regionLabel;
            float tx = x + d + 10 * s;
            tx += Theme.Label(g, head, FM(11.5f * s, true), A(Theme.Muted), tx, y, h, 11.5f * s * 0.12f);
            if (_lobby != null)
            {
                string players = UiLocale.Format(_lobby.Online == 1 ? "{0} PLAYER" : "{0} PLAYERS", _lobby.Online.ToString(CultureInfo.InvariantCulture));
                string rooms = UiLocale.Format(_lobby.OpenRooms == 1 ? "{0} OPEN ROOM" : "{0} OPEN ROOMS", _lobby.OpenRooms.ToString(CultureInfo.InvariantCulture));
                tx += Theme.Label(g, "   ·   ", FM(11.5f * s, true), A(Theme.Dim), tx, y, h, 0);
                tx += Theme.Label(g, players, FB(14 * s, true), A(up ? Theme.Text : Theme.Muted), tx, y, h);
                Theme.Label(g, "  ·  " + rooms, FB(13 * s), A(Theme.Muted), tx, y, h);
            }
        }

        /// <summary>the player's own row of the ranked board the launcher has (the COMPETITIVE / PROFILE page's top 10), or
        /// null: nothing is shown that the board did not give</summary>
        RankedRow? MyRankedRow()
        {
            var me = _account?.Me;
            if (me == null || string.IsNullOrEmpty(me.Username) || _rankedRows == null) return null;
            return _rankedRows.FirstOrDefault(r => string.Equals(r.Username, me.Username, StringComparison.OrdinalIgnoreCase) && r.Tag == me.Tag && r.Placed);
        }

        // A panel: dark with a red wash from the top left, a thin red slash, the red edge on the left.
        void PaintHeroPanel(Graphics g, float x, float y, float w, float h, bool marked)
        {
            float s = _s, cut = 26 * s;
            using var path = Theme.CutCorner(x, y, w, h, cut);
            using (var b = new SolidBrush(A(Theme.Mix(Theme.Bg2, Theme.Accent, 0.05f)))) g.FillPath(b, path);
            var cs = g.Save();
            g.SetClip(path, CombineMode.Intersect);
            var r = new RectangleF(x, y, w, h);
            using (var lg = new LinearGradientBrush(r, A(Color.FromArgb(46, Theme.Accent)), Color.FromArgb(0, Theme.Accent), 30f))
            {
                lg.SetBlendTriangularShape(0f, 1f);
                var blend = new Blend { Factors = new[] { 1f, 0.35f, 0f, 0f }, Positions = new[] { 0f, 0.25f, 0.45f, 1f } };
                lg.Blend = blend;
                g.FillRectangle(lg, r);
            }
            float sx = x + w * 0.62f, k = h * 0.36f, band = 10 * s;   // (the slash, as the site's)
            using (var b = new SolidBrush(A(Color.FromArgb(64, Theme.Accent))))
                g.FillPolygon(b, new[] { new PointF(sx + k, y), new PointF(sx + k + band, y), new PointF(sx + band - k * 1.8f, y + h), new PointF(sx - k * 1.8f, y + h) });
            using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, x, y, 5 * s, h);
            g.Restore(cs);
            using (var pen = new Pen(A(Theme.Mix(Theme.Bg2, Theme.Accent, marked ? 0.42f : 0.26f)), Math.Max(1, s))) g.DrawPath(pen, path);
            using (var pen = new Pen(A(Theme.Dim), Math.Max(1, 1.5f * s))) g.DrawLine(pen, x + w - cut, y, x + w, y + cut);
        }

        // A link: words and an arrow, lighter when lit.
        float PaintLink(Graphics g, string id, string text, float x, float y, float h, bool live = true)
        {
            float s = _s;
            var f = FB(12.5f * s, true);
            float hv = live ? Hov(id, PlayHot(id)) : 0;
            float tw = Theme.Label(g, UiLocale.Text(text) + "  →", f, A(live ? Theme.Mix(Theme.Muted, Theme.Text, hv) : Theme.Fade(Theme.Muted, 0.5f)), x, y, h, 0.4f * s);
            if (live)
            {
                if (hv > 0) using (var b = new SolidBrush(A(Theme.Fade(Theme.Accent, hv)))) g.FillRectangle(b, x, y + h - 3 * s, tw * Theme.Ease(hv), 2 * s);
                AddHit(id, x - 4 * s, y, tw + 8 * s, h);
                AddFocus(id, x - 4 * s, y, tw + 8 * s, h);
            }
            return tw;
        }

        void PaintButton(Graphics g, string id, string label, float x, float y, float w, float h, bool primary, bool on, float px)
        {
            // (the focus - keys, pad or the pointer - is a red outline with a soft glow, not the grey of a dimmed button:
            // a focused PLAY must not look off)
            float hv = on ? Hov(id, PlayHot(id)) : 0;
            Theme.ButtonAnimated(g, label, x, y, w, h, _s, primary, 0, on, px, _alpha, press: on ? Press(id) : 0);
            if (hv > 0.01f) PaintFocusRing(g, x, y, w, h, Math.Min(12 * _s, h * 0.24f), hv);
            if (on) { AddHit(id, x, y, w, h); AddFocus(id, x, y, w, h); }
        }

        /// <summary>(2026-12-20) a card's PRIVATE ROOM: an outlined button left of its PLAY, a little smaller, so PLAY stays the
        /// main one; right: where it ends. Returns where it starts (right when there is no room for it).</summary>
        float RoomButton(Graphics g, string id, float right, float left, float goY, float goH, bool live)
        {
            float s = _s, px = 11 * s, h = goH * 0.8f;
            float w = ButtonWidth(g, "PRIVATE ROOM", px, 0);
            if (right - w < left) return right;
            PaintButton(g, id, "PRIVATE ROOM", right - w, goY + (goH - h) / 2, w, h, false, live, px);
            return right - w;
        }

        void PaintFocusRing(Graphics g, float x, float y, float w, float h, float cut, float hv)
        {
            float s = _s, e = Theme.Ease(hv), o = 4 * s;
            float oc = cut * (h + 2 * o) / h;   // (the same slant, a little bigger)
            using var path = Theme.Para(x - o, y - o, w + 2 * o, h + 2 * o, oc);
            using (var glow = new Pen(A(Color.FromArgb((int)(70 * e), Theme.Accent)), 8 * s)) g.DrawPath(glow, path);
            using (var pen = new Pen(A(Color.FromArgb((int)(255 * e), Theme.Accent)), Math.Max(1.5f, 2.5f * s))) g.DrawPath(pen, path);
        }

        float ButtonWidth(Graphics g, string label, float px, float min) => Math.Max(min, Theme.TextWidth(g, label, FM(px), px * 0.12f) + 44 * _s);

        // ---- RANKED · SSBU ARENA ---------------------------------------------------------------------------------------

        void PaintRankedHero(Graphics g, float x, float y, float w, float h)
        {
            float s = _s;
            var st = PushReveal(g, 0);
            var a = _arenaState;
            PaintHeroPanel(g, x, y, w, h, _lastMode == "arena");
            float ft = (float)(Now - _rankedFlashAt);
            if (ft >= 0 && ft < 2.4f)
            {   // (the game's news asked for this panel, LauncherForm.Notices.cs: three red pulses over it)
                float k = MathF.Pow(MathF.Sin(ft / 0.8f * MathF.PI), 2);
                using var path = Theme.CutCorner(x, y, w, h, 26 * s);
                using (var b = new SolidBrush(A(Color.FromArgb((int)(50 * k), Theme.Accent)))) g.FillPath(b, path);
                using (var pen = new Pen(A(Color.FromArgb((int)(255 * k), Theme.Accent)), Math.Max(2, 3 * s))) g.DrawPath(pen, path);
            }
            float pad = 40 * s, ix = x + pad, iw = w - 2 * pad, right = x + w - pad;

            // the top row: badge, version; the folder / free space small at the right
            float bw = Badge(g, "SSBU ARENA", ix, y + 32 * s, Theme.Accent, Color.White);
            string ver = a.Version != null ? "v" + a.Version : "";
            if (a.Kind == ArenaStateKind.UpdateAvailable && a.LatestVersion != null) ver = (a.Version != null ? a.Version + "  →  " : "") + a.LatestVersion;
            float verEnd = ix + bw;
            if (ver != "")
            {
                var vf = FM(11.5f * s, true);
                Theme.Label(g, ver, vf, A(Theme.Muted), ix + bw + 12 * s, y + 32 * s, 20 * s, 11.5f * s * 0.08f);
                verEnd += 12 * s + Theme.TextWidth(g, ver, vf, 11.5f * s * 0.08f, localize: false);
            }
            string meta = "";
            if (a.Kind == ArenaStateKind.NotInstalled && a.HintDrive != null)
                meta = a.HintFreeGb is double free
                    ? UiLocale.Format("Needs {0} GB free on {1} ({2} GB free)", ArenaState.NeedGbNew, a.HintDrive.TrimEnd('\\'), Math.Floor(free))
                    : UiLocale.Format("Needs {0} GB free on {1}", ArenaState.NeedGbNew, a.HintDrive.TrimEnd('\\'));
            else if (a.Kind == ArenaStateKind.Ready && _arena?.PlayBusy == true) meta = UiLocale.Text("SSBU Arena's window is open");
            if (meta != "")
            {
                float mx = verEnd + 24 * s, mw = right - 20 * s - mx;
                float px = 12 * s;
                while (px > 9.5f * s && Theme.TextWidth(g, meta, FB(px), 0, localize: false) > mw) px -= 0.5f * s;
                if (mw > 80 * s) Theme.DrawText(g, meta, FB(px), A(Theme.Muted), mx, y + 30 * s, mw, 24 * s, StringAlignment.Far, localize: false);
            }

            // the title, as big as fits
            var (title, line, more) = ArenaTexts(a);
            float titlePx = Math.Min(92 * s, h * 0.17f);
            while (titlePx > 30 * s && Theme.TextWidth(g, title, FD(titlePx), 0.3f * s) > iw) titlePx -= 2 * s;
            float ty = y + 66 * s;
            var tpath = TextPath(title, titlePx);
            var tb = tpath.GetBounds();
            var ts = g.Save();
            g.TranslateTransform(ix, ty - tb.Top);
            using (var b = new SolidBrush(A(a.Kind == ArenaStateKind.Error ? Theme.Accent : Theme.Text))) g.FillPath(b, tpath);
            g.Restore(ts);
            float textTop = ty + tb.Height + 20 * s;

            // the buttons, at the bottom: SSBU Arena's for the state (the main one big and white), then the links
            float actH = 58 * s, actY = y + h - 34 * s - actH;
            var buttons = ArenaButtons(a);
            float bx = ix;
            float linkRoom = 0;
            bool links = a.Kind is ArenaStateKind.Ready or ArenaStateKind.UpdateAvailable or ArenaStateKind.NotInstalled or ArenaStateKind.Incomplete or ArenaStateKind.Error or ArenaStateKind.Checking;
            {
                var lf = FB(12.5f * s, true);
                if (links) linkRoom += Theme.TextWidth(g, UiLocale.Text("Leaderboard") + "  →", lf, 0.4f * s, localize: false) + 22 * s;
                if (links && ArenaTabOn && a.Installed) linkRoom += Theme.TextWidth(g, UiLocale.Text("Arena settings") + "  →", lf, 0.4f * s, localize: false) + 22 * s;
            }
            float[] widths = buttons.Select(b => b.Primary ? ButtonWidth(g, b.Label, 17 * s, 230 * s) : ButtonWidth(g, b.Label, 13 * s, 130 * s)).ToArray();
            float need = widths.Sum() + 14 * s * Math.Max(0, buttons.Count - 1) + linkRoom;
            if (need > iw)
            {   // (narrow: no minimum widths, then the links go)
                widths = buttons.Select(b => ButtonWidth(g, b.Label, b.Primary ? 15 * s : 12 * s, 0)).ToArray();
                need = widths.Sum() + 14 * s * Math.Max(0, buttons.Count - 1) + linkRoom;
                if (need > iw) { links = false; }
            }
            for (int i = 0; i < buttons.Count; i++)
            {
                var (bid, label, primary, on) = buttons[i];
                float bh = primary ? actH : 44 * s;
                PaintButton(g, bid, label, bx, actY + (actH - bh) / 2, widths[i], bh, primary, on, primary ? 17 * s : 13 * s);
                bx += widths[i] + 14 * s;
            }
            if (links)
            {
                float lx = bx + 8 * s, lh = 24 * s, ly = actY + (actH - lh) / 2;
                lx += PaintLink(g, "play:leaderboard", "Leaderboard", lx, ly, lh) + 22 * s;
                if (ArenaTabOn && a.Installed) PaintLink(g, "arena:settings", "Arena settings", lx, ly, lh);   // (SSBU Arena's own settings window)
            }

            // what the state says; the progress; the player's tier, rating and place when the board has them
            string m = more;
            if (_arenaNote != "" && a.Kind is not (ArenaStateKind.Installing or ArenaStateKind.Starting or ArenaStateKind.Playing)) m = _arenaNote;
            float textBottom = actY - 24 * s;
            var p = a.Progress;
            var mine = a.Kind is ArenaStateKind.Ready or ArenaStateKind.UpdateAvailable ? MyRankedRow() : null;
            if (mine != null)
            {
                float sh = 64 * s;
                PaintRankStats(g, mine, ix, textBottom - sh, iw, sh);
                textBottom -= sh + 18 * s;
            }
            if (a.Kind is not (ArenaStateKind.Installing or ArenaStateKind.Starting or ArenaStateKind.Playing))
            {   // what is known already, no new data: the mode, the server region (and its last measured time), the version
                float ih = 56 * s;
                if (textBottom - ih - textTop > 70 * s)
                {
                    var cells = new List<(string Label, string Value, Color Color)>();   // (no MODE cell: the title says RANKED 1V1)
                    if (_regionLabel != "") cells.Add(("SERVER", _regionMs >= 0 ? _regionLabel + "  ·  " + _regionMs.ToString(CultureInfo.InvariantCulture) + " MS" : _regionLabel, Theme.Text));
                    cells.Add(("SSBU ARENA", a.Version != null ? "v" + a.Version : "NOT INSTALLED", a.Version != null ? Theme.Text : Theme.Muted));
                    PaintCells(g, cells, ix, textBottom - ih, iw, ih, 20 * s);
                    textBottom -= ih + 18 * s;
                }
            }
            float tw = Math.Min(iw, 600 * s);
            if (a.Kind is ArenaStateKind.Installing or ArenaStateKind.Starting && p != null)
            {
                string what = UiLocale.Text(ArenaPhaseText(p.Phase, a.Kind == ArenaStateKind.Starting));
                string pct = p.Indeterminate ? "" : "  " + Math.Floor(p.Percent).ToString("0", CultureInfo.InvariantCulture) + " %";
                var bits = new List<string>();
                if (p.EtaSeconds is double eta && eta > 0) bits.Add(eta < 90 ? UiLocale.Text("less than 2 min left") : UiLocale.Format("about {0} min left", Math.Round(eta / 60)));
                if (!string.IsNullOrEmpty(p.Detail)) bits.Add(p.Detail);
                float py = textTop;
                Theme.DrawText(g, what + pct, FB(16 * s, true), A(Theme.Text), ix, py, iw, 22 * s, localize: false);
                float barY = py + 32 * s, barH = 5 * s, bw2 = Math.Min(iw, 620 * s);
                using (var b = new SolidBrush(A(White(28)))) g.FillRectangle(b, ix, barY, bw2, barH);
                using (var b = new SolidBrush(A(Theme.Accent)))
                {
                    if (p.Indeterminate)
                    {
                        float t = (float)(Now % 1.6 / 1.6), seg = bw2 * 0.25f;
                        float sx = ix + (bw2 + seg) * t - seg;
                        float l = Math.Max(ix, sx), r = Math.Min(ix + bw2, sx + seg);
                        if (r > l) g.FillRectangle(b, l, barY, r - l, barH);
                    }
                    else g.FillRectangle(b, ix, barY, bw2 * (float)Math.Clamp(p.Percent / 100, 0, 1), barH);
                }
                float ny = barY + 16 * s;
                if (bits.Count > 0) { Theme.DrawText(g, string.Join("  ·  ", bits), FB(13 * s), A(Theme.Muted), ix, ny, iw, 20 * s, localize: false); ny += 26 * s; }
                if (m != "" && textBottom - ny > 16 * s) ArenaTextBlock(g, new[] { (m, A(Theme.Dim)) }, ix, ny, tw, textBottom - ny, 13.5f * s);
            }
            else
            {
                var parts = new List<(string, Color)>();
                if (line != "") parts.Add((line, A(Theme.Mix(Theme.Muted, Theme.Text, 0.35f))));
                if (m != "") parts.Add((m, A(_arenaNote != "" && m == _arenaNote ? Theme.Text : Theme.Muted)));
                if (parts.Count > 0 && textBottom - textTop > 16 * s) ArenaTextBlock(g, parts, ix, textTop, tw, textBottom - textTop, 17 * s);
            }
            PopFade(g, st);
        }

        // TIER · RATING · RANK, boxed, from the player's own row of the board
        void PaintRankStats(Graphics g, RankedRow r, float x, float y, float maxW, float h)
        {
            var cells = new List<(string Label, string Value, Color Color)>
            {
                ("TIER", r.Tier != "" ? r.Tier.ToUpperInvariant() : "UNRANKED", TierColor(r)),
                ("RATING", RankedBoard.RatingShown(r), Theme.Text),
            };
            if (r.Rank > 0) cells.Add(("RANK", "#" + r.Rank.ToString(CultureInfo.InvariantCulture), Theme.Text));
            PaintCells(g, cells, x, y, maxW, h, 28 * _s);
        }

        // boxed cells, a small label over a value (the rank stats; the info row)
        void PaintCells(Graphics g, List<(string Label, string Value, Color Color)> cells, float x, float y, float maxW, float h, float valuePx)
        {
            float s = _s;
            var lf = FM(10.5f * s);
            float cx = x;
            var line = Theme.Mix(Theme.Bg2, Theme.Accent, 0.2f);
            foreach (var (label, value, color) in cells)
            {
                float vw = Theme.TextWidth(g, value, FD(valuePx), 0.3f * s, localize: false);
                float cw = Math.Max(vw, Theme.TextWidth(g, label, lf, 1.3f * s)) + 44 * s;
                if (cx + cw > x + maxW) break;
                using (var pen = new Pen(A(line), Math.Max(1, s))) g.DrawRectangle(pen, cx, y, cw, h);
                Theme.Label(g, label, lf, A(Theme.Muted), cx + 22 * s, y + 10 * s, 14 * s, 1.3f * s);
                Theme.Label(g, value, FD(valuePx), A(color), cx + 22 * s, y + 28 * s, valuePx, 0.3f * s);
                cx += cw;
            }
        }

        // Without SSBU Arena's card: VANILLA as the big panel.
        void PaintVanillaHero(Graphics g, float x, float y, float w, float h)
        {
            float s = _s;
            var st = PushReveal(g, 0);
            PaintHeroPanel(g, x, y, w, h, _lastMode == "vanilla");
            float pad = 40 * s, ix = x + pad, iw = w - 2 * pad;
            float px = Math.Min(92 * s, h * 0.17f);
            while (px > 30 * s && Theme.TextWidth(g, "VANILLA", FD(px), 0.3f * s) > iw) px -= 2 * s;
            var tpath = TextPath("VANILLA", px);
            var tb = tpath.GetBounds();
            var ts = g.Save();
            g.TranslateTransform(ix, y + 66 * s - tb.Top);
            using (var b = new SolidBrush(A(Theme.Text))) g.FillPath(b, tpath);
            g.Restore(ts);
            ArenaTextBlock(g, new[] { ("The game as it is. Quickplay and mastery points count here.", A(Theme.Mix(Theme.Muted, Theme.Text, 0.35f))) },
                ix, y + 66 * s + tb.Height + 20 * s, Math.Min(iw, 520 * s), 80 * s, 15 * s);
            float actH = 58 * s, actY = y + h - 34 * s - actH;
            bool on = _built && !Busy;
            float bw = ButtonWidth(g, "PLAY", 17 * s, 230 * s);
            PaintButton(g, "play:vanilla", "PLAY", ix, actY, bw, actH, true, on, 17 * s);
            float rh = actH * 0.72f, rpx = 13 * s;
            PaintButton(g, "play:vanilla:room", "PRIVATE ROOM", ix + bw + 16 * s, actY + (actH - rh) / 2, ButtonWidth(g, "PRIVATE ROOM", rpx, 150 * s), rh, false, on, rpx);
            PopFade(g, st);
        }

        // ---- the compact cards: VANILLA, MODDED, HDR -------------------------------------------------------------------

        void PaintModeCard(Graphics g, string mode, float x, float y, float w, float h, int reveal)
        {
            float s = _s, cut = 22 * s;
            var st = PushReveal(g, reveal);
            bool marked = _lastMode == mode;
            using (var path = Theme.CutCorner(x, y, w, h, cut))
            {
                using (var b = new SolidBrush(A(Theme.Bg2))) g.FillPath(b, path);
                using (var pen = new Pen(A(marked ? Theme.Mix(Theme.Bg2, Theme.Text, 0.4f) : Theme.Line), Math.Max(1, s))) g.DrawPath(pen, path);
                if (marked)
                {
                    var cs = g.Save();
                    g.SetClip(path, CombineMode.Intersect);
                    using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, x, y, w, 3 * s);
                    g.Restore(cs);
                }
            }
            using (var pen = new Pen(A(Theme.Dim), Math.Max(1, 1.5f * s))) g.DrawLine(pen, x + w - cut, y, x + w, y + cut);

            float pad = 20 * s, ix = x + pad, iw = w - 2 * pad;
            float goH = Math.Min(36 * s, h * 0.22f), goY = y + h - 14 * s - goH;
            float bpx = 12.5f * s;
            bool live = _built && !Busy;
            var lf = FB(12.5f * s, true);
            switch (mode)
            {
                case "vanilla":
                {
                    CardTitle(g, "VANILLA", ix, y + 18 * s, iw);
                    // (2026-12-20: no line under the name, the title says enough)
                    float bw = ButtonWidth(g, "PLAY", bpx, 110 * s);
                    PaintButton(g, "play:vanilla", "PLAY", x + w - pad - bw, goY, bw, goH, true, live, bpx);
                    RoomButton(g, "play:vanilla:room", x + w - pad - bw - 10 * s, ix, goY, goH, live);
                    break;
                }
                case "mods":
                {
                    CardTitle(g, "MODDED", ix, y + 18 * s, iw);
                    // the preset's box: its name, how many mods, the arrow; opens the list
                    float selY = y + 64 * s, selH = Math.Min(34 * s, goY - selY - 8 * s);
                    if (selH > 18 * s)
                    {
                        const string sid = "play:preset";
                        float hv = Hov(sid, PlayHot(sid) || _presetsOpen);
                        _presetSelRect = new RectangleF(ix, selY, iw, selH);
                        using (var b = new SolidBrush(A(Theme.Bg))) g.FillRectangle(b, _presetSelRect);
                        using (var pen = new Pen(A(Theme.Mix(Theme.Mix(Theme.Bg2, Theme.Text, 0.4f), Theme.Accent, hv)), Math.Max(1, (1 + 1.5f * hv) * s))) g.DrawRectangle(pen, ix, selY, iw, selH);
                        var (name, count, _, missing) = PresetSummary(_presetSel);
                        string countText = missing > 0 ? UiLocale.Format("{0} MISSING", missing) : UiLocale.Format(count == 1 ? "{0} MOD" : "{0} MODS", count);
                        var cf = FM(10 * s);
                        float cw = Theme.TextWidth(g, "  ·  " + countText, cf, 1.2f * s, localize: false);
                        float nameW = iw - 20 * s - 22 * s - cw;
                        float npx = 12.5f * s;
                        while (npx > 10 * s && Theme.TextWidth(g, name, FB(npx, true), 0, localize: false) > nameW) npx -= 0.5f * s;
                        float nw = Math.Min(nameW, Theme.TextWidth(g, name, FB(npx, true), 0, localize: false));
                        Theme.DrawText(g, name, FB(npx, true), A(Theme.Text), ix + 10 * s, selY, nameW, selH, localize: false);
                        Theme.Label(g, "  ·  " + countText, cf, A(missing > 0 ? Theme.Warn : Theme.Muted), ix + 10 * s + nw, selY, selH, 1.2f * s);
                        float ax = ix + iw - 18 * s, ay = selY + selH / 2;
                        using (var b = new SolidBrush(A(Theme.Mix(Theme.Muted, Theme.Text, hv))))
                            g.FillPolygon(b, _presetsOpen
                                ? new[] { new PointF(ax - 5 * s, ay + 3 * s), new PointF(ax + 5 * s, ay + 3 * s), new PointF(ax, ay - 3 * s) }
                                : new[] { new PointF(ax - 5 * s, ay - 3 * s), new PointF(ax + 5 * s, ay - 3 * s), new PointF(ax, ay + 3 * s) });
                        AddHit(sid, ix, selY, iw, selH);
                        AddFocus(sid, ix, selY, iw, selH);
                    }
                    float bw = ButtonWidth(g, "PLAY", bpx, 110 * s);
                    PaintButton(g, "play:mods", "PLAY", x + w - pad - bw, goY, bw, goH, true, live, bpx);
                    RoomButton(g, "play:mods:room", x + w - pad - bw - 10 * s, ix, goY, goH, live);
                    break;
                }
                case "hdr":
                    PaintHdrCard(g, x, y, w, h, ix, iw, goY, goH, bpx);
                    break;
            }
            PopFade(g, st);
        }

        // the card's name with a short accent bar under it; returns the name's width
        float CardTitle(Graphics g, string title, float x, float y, float w)
        {
            float px = 32 * _s;
            while (px > 20 * _s && Theme.TextWidth(g, title, FD(px), 0.3f * _s) > w) px -= 1 * _s;
            Theme.Label(g, title, FD(px), A(Theme.Text), x, y, 30 * _s, 0.3f * _s);
            using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, x, y + 34 * _s, 28 * _s, 3 * _s);
            return Theme.TextWidth(g, title, FD(px), 0.3f * _s);
        }

        // HDR: Not installed (INSTALL · size), Installing (percent, Cancel), Ready (PLAY HDR, PRIVATE ROOM, Uninstall), Update
        // (UPDATE & PLAY, Play without updating), Error (the reason, Retry). All from HdrStatus() (feat/060-hdr's).
        void PaintHdrCard(Graphics g, float x, float y, float w, float h, float ix, float iw, float goY, float goH, float bpx)
        {
            float s = _s, pad = 20 * s;
            var hdr = HdrStatus();
            bool live = _built && !Busy;
            string? shownVer = hdr.Phase is HdrPhase.Ready or HdrPhase.UpdateAvailable ? HdrShownVersion(hdr.InstalledVersion) : null;   // (as the game's title)
            string ver = shownVer != null ? "v" + shownVer.TrimStart('v', 'V') : "";
            float titleW = CardTitle(g, "HDR", ix, y + 18 * s, iw);
            // (2026-12-20) the full name and the version under the title, while nothing else is written there
            if (hdr.Phase is HdrPhase.NotInstalled or HdrPhase.Ready)
            {
                string v = ver != "" ? ver : hdr.PinnedVersion is { Length: > 0 } pv ? "v" + pv.TrimStart('v', 'V') : "";
                string sub = v != "" ? "HewDraw Remix  ·  " + v : "HewDraw Remix";
                Theme.Label(g, sub, FM(11 * s), A(Theme.Muted), ix, y + 64 * s, 18 * s, 11 * s * 0.08f);
            }
            else if (ver != "") Theme.Label(g, ver, FM(11 * s, true), A(Theme.Muted), ix + titleW + 10 * s, y + 24 * s, 20 * s, 11 * s * 0.08f);
            string size = hdr.DownloadBytes > 0 ? FormatSize(hdr.DownloadBytes) : "";
            float textY = y + 64 * s, textH = Math.Max(16 * s, goY - textY - 6 * s);
            var tf = FB(12.5f * s);
            float lh = 22 * s, ly = goY + (goH - lh) / 2;
            switch (hdr.Phase)
            {
                case HdrPhase.NotInstalled:
                {
                    // (2026-12-20: no line about HDR here; INSTALL shows the size and "What is HDR?" says the rest)
                    string label = size != "" ? UiLocale.Format("INSTALL  ·  {0}", size) : "INSTALL";
                    float bw = ButtonWidth(g, label, bpx, 110 * s);
                    PaintButton(g, "hdr:install", label, x + w - pad - bw, goY, bw, goH, false, live, bpx);
                    PaintLink(g, "play:hdr:about", "What is HDR?", ix, ly, lh);
                    break;
                }
                case HdrPhase.Installing:
                {
                    int pct = Math.Clamp(hdr.Percent, 0, 100);
                    Theme.Label(g, UiLocale.Format("Installing HDR  ·  {0} %", pct), FB(13 * s, true), A(Theme.Text), ix, textY, 18 * s);
                    float barY = textY + 26 * s, barH = 4 * s;
                    using (var b = new SolidBrush(A(White(28)))) g.FillRectangle(b, ix, barY, iw, barH);
                    using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, ix, barY, iw * pct / 100f, barH);
                    float bw = ButtonWidth(g, "CANCEL", bpx, 110 * s);
                    PaintButton(g, "hdr:cancel", "CANCEL", x + w - pad - bw, goY, bw, goH, false, true, bpx);
                    break;
                }
                case HdrPhase.Ready:
                {
                    // (2026-12-20: no description line, only the queue below)
                    // (Quickplay's queue: HDR's own lobby code in HDR mode - tools/hdr_queue.py, OpenSmash.Core.HdrQueue)
                    if (textH >= 36 * s) Theme.Label(g, HdrQueueLine(), FB(11.5f * s, true), A(Theme.Text), ix, textY + textH - 18 * s, 18 * s);
                    float bw = ButtonWidth(g, "PLAY HDR", bpx, 110 * s);
                    PaintButton(g, "hdr:play", "PLAY HDR", x + w - pad - bw, goY, bw, goH, true, live, bpx);
                    float rl = RoomButton(g, "hdr:room", x + w - pad - bw - 10 * s, ix, goY, goH, live);
                    if (live && ix + Theme.TextWidth(g, UiLocale.Text("Uninstall") + "  →", FB(12.5f * s, true), 0.4f * s, localize: false) < rl - 8 * s)
                        PaintLink(g, "hdr:uninstall", "Uninstall", ix, ly, lh);
                    break;
                }
                case HdrPhase.UpdateAvailable:
                {
                    string what = hdr.PinnedVersion != null
                        ? (size != "" ? UiLocale.Format("HDR {0} is out ({1}).", hdr.PinnedVersion, size) : UiLocale.Format("HDR {0} is out.", hdr.PinnedVersion))
                        : UiLocale.Text("An update of HDR is out.");
                    Theme.DrawWrapped(g, what, tf, A(Theme.Text), ix, textY, iw, textH);
                    float bw = ButtonWidth(g, "UPDATE & PLAY", bpx, 110 * s);
                    PaintButton(g, "hdr:update", "UPDATE & PLAY", x + w - pad - bw, goY, bw, goH, true, live, bpx);
                    if (live)
                    {   // (small: the old version as it is)
                        var sf = FB(11 * s);
                        float hv = Hov("hdr:skip", PlayHot("hdr:skip"));
                        float tw = Theme.Label(g, "Play without updating", sf, A(Theme.Mix(Theme.Dim, Theme.Text, hv)), ix, ly, lh);
                        AddHit("hdr:skip", ix - 4 * s, ly, tw + 8 * s, lh);
                        AddFocus("hdr:skip", ix - 4 * s, ly, tw + 8 * s, lh);
                    }
                    break;
                }
                case HdrPhase.Incomplete:
                {   // (an install or update stopped half way, or its folders gone: tools/hdr.py puts a stopped one right first)
                    Theme.DrawWrapped(g, "HDR is incomplete. Repair puts it right.", tf, A(Theme.Warn), ix, textY, iw, textH);
                    float bw = ButtonWidth(g, "REPAIR", bpx, 110 * s);
                    PaintButton(g, "hdr:retry", "REPAIR", x + w - pad - bw, goY, bw, goH, true, live, bpx);
                    PaintLink(g, "play:hdr:about", "What is HDR?", ix, ly, lh);
                    break;
                }
                case HdrPhase.Error:
                {
                    string why = string.IsNullOrEmpty(hdr.Error) ? UiLocale.Text("HDR did not install.") : UiLocale.Format("HDR did not install: {0}", hdr.Error);
                    Theme.DrawWrapped(g, why, tf, A(Theme.Accent), ix, textY, iw, textH);
                    float bw = ButtonWidth(g, "RETRY", bpx, 110 * s);
                    PaintButton(g, "hdr:retry", "RETRY", x + w - pad - bw, goY, bw, goH, true, live, bpx);
                    PaintLink(g, "play:hdr:about", "What is HDR?", ix, ly, lh);
                    break;
                }
            }
        }
    }
}
