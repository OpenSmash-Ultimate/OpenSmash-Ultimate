// What every page shares: the header, the strip of the work going on, page names, tags and lines.
using System.Drawing;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
        // Minimize, maximize and close, at the header's right end. Returns where they start.
        float PaintWindowButtons(Graphics g, int W)
        {
            float s = _s, cy = HeaderH * s / 2;
            bool maximized = Avalonia.Controls.TopLevel.GetTopLevel(this) is Avalonia.Controls.Window { WindowState: Avalonia.Controls.WindowState.Maximized };
            float bx = W - 40 * s, a = 6.5f * s;
            foreach (string id in new[] { "close", "max", "min" })
            {
                float lit = ArtworkTheme.Ease(Hov(id, _hover == id)); bool held = Down(id);
                if (lit > 0) using (var b = new SolidBrush(A(ArtworkTheme.Fade(held ? ArtworkTheme.Mix(WindowButton(id), Color.Black, .25f) : WindowButton(id), lit)))) g.FillRectangle(b, bx - 20 * s, cy - 20 * s, 40 * s, 40 * s);
                Color ink = A(ArtworkTheme.Mix(ArtworkTheme.Muted, ArtworkTheme.Text, lit));
                using var pen = new Pen(ink, Math.Max(1.3f, 1.6f * s));
                if (id == "close") { g.DrawLine(pen, bx - a, cy - a, bx + a, cy + a); g.DrawLine(pen, bx + a, cy - a, bx - a, cy + a); }
                else if (id == "min") g.DrawLine(pen, bx - a, cy, bx + a, cy);
                else if (!maximized) g.DrawRectangle(pen, bx - a, cy - a, 2 * a, 2 * a);
                else
                {
                    float d = 3 * s;
                    g.DrawRectangle(pen, bx - a, cy - a + d, 2 * a - d, 2 * a - d);
                    g.DrawLines(pen, new[] { new PointF(bx - a + d, cy - a), new PointF(bx + a, cy - a), new PointF(bx + a, cy + a - d) });
                }
                AddHit(id, bx - 20 * s, cy - 20 * s, 40 * s, 40 * s);
                bx -= 42 * s;
            }
            return bx + 10 * s;
        }

        static Color WindowButton(string id) => id == "close" ? Color.FromArgb(255, 214, 32, 40) : Color.FromArgb(255, 62, 62, 68);

        // The header on every page: the brand, the pages in the middle (the open one in white on its own colour), the player and the window's
        // buttons at the right. A narrow window drops the player's name, then the brand's second word.
        void PaintHeader(Graphics g, int W, int H)
        {
            float s = _s, h = HeaderH * s, cy = h / 2;
            var st = PushFade(g, _shownAt < 0 ? 0 : _lead > 0 ? 1 : Up((float)(Now - _shownAt), 0, 0.6f), 0); g.TranslateTransform(0, -h * BarAway);   // (Feel.cs)
            using (var bar = new SolidBrush(Color.Black)) g.FillRectangle(bar, 0, 0, W, h * 2 * (BarAway > 0 ? 1 : .5f));
            ArtworkTheme.Accent = BarColor();

            float right = PaintWindowButtons(g, W);
            using (var pen = new Pen(A(ArtworkTheme.Fade(ArtworkTheme.Text, 0.22f)), Math.Max(1, s))) g.DrawLine(pen, right, cy - 15 * s, right, cy + 15 * s);

            var nf = FH(17.5f * s);
            string[] ids = ["nav:play", "nav:mods", "nav:news", "nav:settings"], names = ["Play", "Mods", "News", "Settings"], marks = ["play", "mods", "news", "gear"];
            float z = 20 * s, lead = z + 9 * s, gap = 44 * s;   // (each name has its mark before it, where there is room)
            float NavWidth() => names.Sum(n => ArtworkTheme.TextWidth(g, n, nf) + lead) + gap * (names.Length - 1);
            float navW = NavWidth(), brandX = 28 * s, mark = 40 * s, wx = brandX + mark + 10 * s;
            // (two lines, one width: the name, and Ultimate spaced out under it)
            Font brandFont = Fnt(7, 21 * s), smallFont = Fnt(7, 9.5f * s);
            float w1 = ArtworkTheme.TextWidth(g, "OPENSMASH", brandFont, 0, false), spread = (w1 - ArtworkTheme.TextWidth(g, "ULTIMATE", smallFont, 0, false) - 2 * s) / 7;

            // the player: their picture (or first letter) and name; signed out, the way to sign in
            bool profile = _view is "profile" or "replay", signedIn = Community.SignedIn;
            string who = signedIn ? Community.ShownName ?? "You" : (Community.AccountMode || Community.HasApp) && !Community.Resuming && !Community.Unreachable ? "Sign in" : "Profile";
            // (without a picture only the name: a letter on a disc of the page's colour changed with everything the pointer passed)
            bool face = !signedIn || AvatarImage() != null;
            float av = 30 * s, room = right - 20 * s - (wx + w1) - navW - 2 * 30 * s;
            var pf = FH(16 * s);
            float nameW = ArtworkTheme.TextWidth(g, who, pf, 0, !signedIn);
            if (!signedIn || !Community.AccountMode) nameW = Math.Min(nameW, 170 * s);
            else if (nameW > room)
            {   // (an account's name with its number is never cut: smaller, and the marks before the pages' names give way to it)
                pf = FH(MathF.Floor(Math.Clamp(16 * room / nameW, 12.5f, 16) * 4) / 4 * s); nameW = ArtworkTheme.TextWidth(g, who, pf, 0, false);
                if (nameW > room) room += lead * names.Length;
            }
            bool named = (face ? av + 12 * s : 0) + nameW <= room; face |= !named;
            float beside = face ? av + 12 * s : 0, chipW = named ? beside + nameW : av, px = right - 20 * s - chipW;
            float ph = ArtworkTheme.Ease(Hov("nav:profile", _hover == "nav:profile"));
            var chip = g.Save(); NavLift(g, "nav:profile", px + chipW / 2, cy, ph);
            if (face) PaintAvatar(g, px, cy - av / 2, av, ArtworkTheme.Fade(ArtworkTheme.Text, 0.16f));
            if (named)
            {
                string shown = signedIn ? Fit(g, who, pf, nameW + 1) : ArtworkTheme.FitText(g, who, pf, 0, nameW + 1);
                var (cap, top) = ArtworkTheme.Caps(pf);
                using var b = new SolidBrush(A(profile ? ArtworkTheme.Text : ArtworkTheme.Mix(ArtworkTheme.Muted, ArtworkTheme.Text, 0.6f + 0.4f * ph)));
                g.DrawString(shown, pf, b, px + beside, cy - cap / 2 - top, ArtworkTheme.Typo);
            }
            g.Restore(chip);
            if (profile) NavPointer(g, NavPlace(px + chipW / 2), h); else NavPeek(g, "profile", px + chipW / 2, h, ph);
            AddHit("nav:profile", px - 8 * s, cy - 22 * s, chipW + 16 * s, 44 * s);

            // the brand
            float navRoom = px - 24 * s - (wx + w1);
            if (navW + 24 * s > navRoom) { lead = 0; navW = NavWidth(); }
            if (_logo != null) g.DrawImage(_logo, new RectangleF((int)brandX, (int)(cy - mark / 2), (int)mark, (int)mark), _alpha);
            bool brand = navW + 24 * s <= navRoom;   // (a window narrower still: only the emblem)
            if (brand) 
            {
                ArtworkTheme.Label(g, "OPENSMASH", brandFont, A(ArtworkTheme.Text), wx, cy - 19 * s, 24 * s);
                ArtworkTheme.Label(g, "ULTIMATE", smallFont, A(ArtworkTheme.Mix(ArtworkTheme.Bg, ArtworkTheme.Text, .72f)), wx + s, cy + 6 * s, 12 * s, spread);
            }
            PaintTestLabel(g, brandX, h);
            float brandR = brand ? wx + w1 : brandX + mark;
            AddHit("brand", brandX, cy - mark / 2, brandR - brandX, mark);

            // the pages, in the middle of the window where they fit there, else of the room between brand and player
            float lo = brandR + 24 * s, hi = px - 24 * s;
            if (navW > hi - lo) { gap = Math.Max(16 * s, gap - (navW - (hi - lo)) / (names.Length - 1)); navW = NavWidth(); }
            if (navW > hi - lo)   // (long names in a narrow window: smaller ones, not names over the emblem and the picture)
            {
                nf = FH(MathF.Floor(17.5f * (hi - lo - gap * (names.Length - 1)) / (navW - gap * (names.Length - 1)) * 4) / 4 * s);
                navW = NavWidth();
            }
            float x = (W - navW) / 2;
            if (x < lo || x + navW > hi) x = lo + (hi - lo - navW) / 2;
            // (with a controller: the two buttons that lead from page to page, at both ends, where there is room; not where they do
            // something else: inside Controls they are tried out)
            if (_used == UsedLast.Pad && !IsInstaller && !StartingGame && !(OnPadPage && !InColumn) && SignFor(Avalonia.Input.Key.PageUp) is { } before && SignFor(Avalonia.Input.Key.PageDown) is { } after)
            {
                foreach (float high in new[] { 27, 22 })   // (smaller, and closer to the names, where these are long)
                {
                    float tall = MathF.Round(high * s), l = SignWidth(before, tall), r = SignWidth(after, tall), off = Math.Min(24 * s, Math.Min(x - l - lo, hi - x - navW - r) + 16 * s);
                    if (off < (high > 22 ? 10 : 5) * s) continue;
                    PaintSign(g, before, x - off - l, cy, tall); PaintSign(g, after, x + navW + off, cy, tall); break;
                }
            }
            string active = SectionOf(_view) switch { "play" => "nav:play", "news" => "nav:news", "settings" => "nav:settings", "profile" => "", _ => "nav:mods" };
            for (int i = 0; i < ids.Length; i++)
            {
                float w = ArtworkTheme.TextWidth(g, names[i], nf) + lead;
                bool on = ids[i] == active;
                float hv = ArtworkTheme.Ease(Hov(ids[i], _hover == ids[i]));
                Color ink = on ? ArtworkTheme.Text : ArtworkTheme.Mix(ArtworkTheme.Bg, ArtworkTheme.Text, .7f + .3f * hv);
                var lift = g.Save(); if (!on) NavLift(g, ids[i], x + w / 2, cy, hv);
                if (lead > 0) { var at = new Turn(z / 48, 0, x, cy - z / 2); DrawMark(g, marks[i], at.At, ink); }
                ArtworkTheme.Label(g, names[i], nf, A(ink), x + lead, 0, h);
                g.Restore(lift);
                if (on) NavPointer(g, NavPlace(x + w / 2), h); else NavPeek(g, ids[i][4..], x + w / 2, h, hv);
                if (ids[i] == "nav:news" && NewsUnseen) using (var b = new SolidBrush(A(NewsYellow))) g.FillEllipse(b, x + w + 4 * s, cy - 11 * s, 7 * s, 7 * s);   // (News' own colour)
                AddHit(ids[i], x - gap / 2, 0, w + gap, h - s);
                x += w + gap;
            }
            ArtworkTheme.Accent = PageColor();
            PopFade(g, st);
        }

        // A page's name under the pointer stands up a little, and sinks while it is held down.
        void NavLift(Graphics g, string id, float cx, float cy, float over)
        {
            float k = 1 + .07f * over - (Down(id) ? .1f : 0); if (k == 1) return;
            g.TranslateTransform(cx - cx * k, cy - cy * k); g.ScaleTransform(k, k);
        }
        // The arrow of a page one could go to rises under its name, in that page's colour.
        void NavPeek(Graphics g, string page, float cx, float h, float over)
        {
            if (over <= 0) return;
            float s = _s, up = 11 * s * over;
            var c = page == _view ? PageColor() : PageColor(page);
            Poly(g, ArtworkTheme.Mix(c, Color.White, .12f), (cx, h - up), (cx + up, h), (cx - up, h));
        }

        // The page's colour in the header: a new one flashes up, as a selection does.
        Color _barNow; double _barAt = -9;
        Color BarColor()
        {
            var c = PageColor(); if (c != _barNow) (_barAt, _barNow) = (_barNow.A == 0 ? -9 : Now, c);
            return Lively ? ArtworkTheme.Mix(c, Color.White, .7f * (1 - ArtworkTheme.Ease(Clamp01((float)(Now - _barAt) / .25f)))) : c;
        }

        // The open page in the header: a small arrow up at its name, in the page's colour.
        void NavPointer(Graphics g, float cx, float h)
        {
            float s = _s;
            Poly(g, ArtworkTheme.Mix(ArtworkTheme.Accent, Color.White, .12f), (cx, h - 11 * s), (cx + 11 * s, h), (cx - 11 * s, h));
        }

        // Work going on (the game starting, shaders, plugins, mods): a strip along the window's bottom. Nothing is there otherwise.
        void PaintStatus(Graphics g, int W, int H)
        {
            float s = _s, h = StatusH * s, y = H - h, was = _ringWide; _ringWide = 0;
            (string, float, string)? job = null;
            if (ShaderStrip || _pluginBuildUi)
                job = (ShaderStrip ? _shaderDetail : _pluginDetail, ShaderStrip ? _shaderFrac : _pluginFrac, ShaderStrip ? _shaderEta : _pluginEta);
            else if (_loadOn && !_startOn && !StartingGame && !(HdrJob != "" && _view == "play"))   // (there the HDR panel and its menu show it: HdrArtwork.cs)
                job = (_loadLabel, _loadProgress, OperationRunning ? WorkSays : "");
            var (activeCount, primaryActive) = ProgressJobs.ActiveSummary();
            bool clickable = !IsInstaller && !HasPrompt && !StartingGame && _folders == null && _board == null && _openDropdownKey == null && _view != ProgressPage;
            if (job == null && clickable && HdrJob == "" && primaryActive is { } primary)
                job = (string.IsNullOrEmpty(primary.Step) ? primary.Name : primary.Step, primary.Fraction, primary.Eta);
            int extraJobs = Math.Max(0, activeCount - 1);
            if (JobStrip(job) is { } shown)   // (Feel.cs)
            {
                var st = g.Save(); g.SetClip(new RectangleF(0, y, W, h)); g.TranslateTransform(0, h * (1 - shown.Up));
                PaintJobStrip(g, W, y, h, s, shown.Detail, shown.Frac, shown.Eta, shown.Done, extraJobs, clickable); g.Restore(st);
            }
            else if (clickable && ProgressJobs.UnseenFailure() is { } failed)
                PaintFailureStrip(g, W, y, h, s, failed);
            if (was != _ringWide) Avalonia.Threading.Dispatcher.UIThread.Post(InvalidateVisual);   // (the help line makes room)
        }
        float _ringWide;   // (what the ring takes of a short help bar)

        // Work that goes on while the launcher is used: a yellow line along the help bar, and at its right end a ring with what is
        // done and how long it takes. Only the ring and its number where the bar is short or ends in a page's button.
        void PaintJobStrip(Graphics g, int W, float y, float h, float s, string detail, float frac, string eta, float ready = 0, int extraJobs = 0, bool clickable = false)
        {
            using var dark = OnBlack();
            float line = Math.Max(3, 4 * s), corner = CornerWidth(W), right = W - corner; bool small = W <= 1050 * s || corner > 0 || _view == "mods_downloads" && !IsInstaller;   // (Downloads names the job itself: its help line keeps the room)
            string step = string.IsNullOrEmpty(detail) ? OpenSmash.Launcher.UiLocale.Text("Working") : OpenSmash.Launcher.UiLocale.Text(detail);
            step = char.ToUpperInvariant(step[0]) + step[1..];
            eta = OpenSmash.Launcher.UiLocale.Message(eta);
            string done = frac < 0 || ready > 0 && !small ? "" : $"{(int)Math.Round(frac * 100)}%", clock = small && frac < 0 && !ShaderStrip && !_pluginBuildUi && OperationRunning ? WorkClock : "";
            string more = extraJobs > 0 ? $"+{extraJobs}" : "";
            string left = small ? (done + clock + (more != "" ? " " + more : "")).Trim() : (done + "   " + eta + (more != "" ? "   " + more : "")).Trim();
            Font big = FB(15 * s, true), low = FB((small ? 16 : 13.5f) * s, small);
            float z = 30 * s, pad = 22 * s, room = W * .31f - z - 2 * pad;
            string name = small ? "" : ArtworkTheme.FitText(g, step, big, 0, room);
            float words = Math.Max(ArtworkTheme.TextWidth(g, name, big), left == "" ? 0 : ArtworkTheme.TextWidth(g, left, low));
            float wide = pad + z + (words > 0 ? 12 * s + words : 0) + pad, x = right - wide;
            if (small) _ringWide = pad + z + 12 * s + Math.Max(ArtworkTheme.TextWidth(g, "100%" + (more != "" ? " " + more : ""), low), ArtworkTheme.TextWidth(g, new string([.. clock.Select(c => c == ':' ? c : '0')]) + (more != "" ? " " + more : ""), low));   // (one width all along: the help line stands still)
            if (!ShaderStrip || ready > 0 || frac < 0 && Life > 0) KeepsMoving();
            float turn = (float)(Now % 1.3 / 1.3), span = .28f * right, from = frac < 0 ? turn * (right + span) - span : 0, to = frac < 0 ? from + span : right * Clamp01(frac);
            (from, to) = (Math.Max(0, from), Math.Min(right, to));
            PaintStripFrame(g, W, x, y, wide, h, s, FrameYellow, from, to, clickable, hoverTint: FrameYellow);

            float cx = x + pad, cy = y + line + (h - line - z) / 2, thick = 5 * s;
            var ring = new RectangleF(cx + thick / 2, cy + thick / 2, z - thick, z - thick);
            using (var pen = new Pen(ArtworkTheme.Fade(Color.White, .22f), thick)) g.DrawEllipse(pen, ring.X, ring.Y, ring.Width, ring.Height);
            using (var arc = new GraphicsPath()) using (var pen = new Pen(FrameYellow, thick))
            { arc.AddArc(ring.X, ring.Y, ring.Width, ring.Height, frac < 0 ? turn * 360 - 90 : -90, frac < 0 ? 100 : Math.Max(8, 360 * Clamp01(frac))); g.DrawPath(pen, arc); }
            if (ready > 0)
            {   // (all of it done: a tick in the ring, which shines up once)
                float mx = cx + z / 2, my = cy + z / 2, k = z / 30 * (1 + .5f * MathF.Max(0, 1 - ready / .2f));
                using (var b = new SolidBrush(FrameYellow)) g.FillEllipse(b, mx - 15 * k, my - 15 * k, 30 * k, 30 * k);
                using var tick = new Pen(Color.Black, 4 * k); g.DrawLines(tick, [new PointF(mx - 7 * k, my), new PointF(mx - 2 * k, my + 5.5f * k), new PointF(mx + 7.5f * k, my - 5 * k)]);
            }
            float tx = cx + z + 12 * s, top = y + line, tall = h - line;
            if (clickable)
            {
                AddHit("job:strip", x - 6 * s, y, wide + 6 * s, h);
                Says("job:strip", "Progress", extraJobs > 0 ? Joined(step, OpenSmash.Launcher.UiLocale.Format("+{0} more", extraJobs)) : step);
                if (_hover == "job:strip") _help = OpenSmash.Launcher.UiLocale.Text("View task progress and logs (F9).");
            }
            if (small) { if (left != "") ArtworkTheme.Label(g, left, low, Color.White, tx, top, tall); return; }
            ArtworkTheme.Label(g, name, big, Color.White, tx, top + (left == "" ? 0 : 1 * s), left == "" ? tall : tall * .54f);
            if (left != "") ArtworkTheme.Label(g, left, low, ArtworkTheme.Fade(Color.White, .72f), tx, top + tall * .5f, tall * .46f);
        }

        void PaintStripFrame(Graphics g, int W, float x, float y, float wide, float h, float s, Color barColor, float barFrom, float barTo, bool clickable, Color hoverTint)
        {
            float line = Math.Max(3, 4 * s), right = W - CornerWidth(W);
            using (var b = new SolidBrush(Color.Black)) g.FillRectangle(b, x - 6 * s, y, wide + 6 * s, h);
            var under = g.Save(); g.SetClip(new RectangleF(x - 6 * s, y, wide + 6 * s, h), CombineMode.Intersect); Hatch(g, 0, y, W, h, .07f); g.Restore(under);   // (the bar's own lines go on)
            if (clickable && _hover == "job:strip")
                using (var b = new SolidBrush(ArtworkTheme.Fade(hoverTint, .2f))) g.FillRectangle(b, x - 6 * s, y + line, wide + 6 * s, h - line);
            using (var track = new SolidBrush(ArtworkTheme.Fade(Color.White, .16f))) g.FillRectangle(track, barFrom == 0 && barTo == wide ? x - 6 * s : 0, y, barFrom == 0 && barTo == wide ? wide + 6 * s : right, line);
            if (barTo > barFrom) using (var fill = new SolidBrush(barColor)) g.FillRectangle(fill, barFrom, y, barTo - barFrom, line);
        }

        void PaintFailureStrip(Graphics g, int W, float y, float h, float s, OpenSmash.Core.ProgressSnapshot failed)
        {
            using var dark = OnBlack();
            float line = Math.Max(3, 4 * s), corner = CornerWidth(W), right = W - corner; bool small = W <= 1050 * s || corner > 0 || _view == "mods_downloads";
            string title = OpenSmash.Launcher.UiLocale.Text("Task failed"), sub = ArtworkTheme.FitText(g, OpenSmash.Launcher.UiLocale.Text("View log") + "  \u00B7  " + failed.Name, FB(13.5f * s), 0, W * .28f);
            Font big = FB(15 * s, true), low = FB((small ? 15 : 13.5f) * s, small);
            float z = 28 * s, pad = 20 * s, room = W * .30f - z - 2 * pad;
            string name = small ? title : ArtworkTheme.FitText(g, title, big, 0, room);
            float words = small ? ArtworkTheme.TextWidth(g, name, low) : Math.Max(ArtworkTheme.TextWidth(g, name, big), ArtworkTheme.TextWidth(g, sub, low));
            float wide = pad + z + 12 * s + words + pad, x = right - wide;
            if (small) _ringWide = wide;
            PaintStripFrame(g, W, x, y, wide, h, s, SetupRed, x - 6 * s, x + wide, true, SetupRed);
            if (_hover == "job:strip") _help = OpenSmash.Launcher.UiLocale.Text("A task stopped with an error. Click to inspect its log (F9).");
            float cx = x + pad, cy = y + line + (h - line - z) / 2;
            using (var b = new SolidBrush(SetupRed)) g.FillEllipse(b, cx, cy, z, z);
            DrawMarkIn(g, "cancel", cx + z * .22f, cy + z * .22f, z * .56f, Color.White);
            float tx = cx + z + 12 * s, top = y + line, tall = h - line;
            if (small) ArtworkTheme.Label(g, name, low, Color.White, tx, top, tall);
            else
            {
                ArtworkTheme.Label(g, name, big, Color.White, tx, top + 1 * s, tall * .54f);
                ArtworkTheme.Label(g, sub, low, ArtworkTheme.Fade(Color.White, .78f), tx, top + tall * .5f, tall * .46f);
            }
            AddHit("job:strip", x - 6 * s, y, wide + 6 * s, h);
            Says("job:strip", title, failed.Name);
        }

        Font Fnt(int kind, float px)
        {
            var key = (kind, (int)MathF.Round(px * 4));
            if (!_fontCache.TryGetValue(key, out var f))
            {
                f = kind switch
                {
                    0 => ArtworkTheme.Display(px),
                    1 => ArtworkTheme.Body(px),
                    2 => ArtworkTheme.Body(px, true),
                    3 => ArtworkTheme.Mono(px),
                    6 => ArtworkTheme.Heavy(px),
                    7 => ArtworkTheme.Heavy(px, false),
                    _ => ArtworkTheme.Mono(px, true),
                };
                _fontCache[key] = f;
            }
            return f;
        }

        // A page's name. A page under another one (Plugins under Mods, Button layout under Settings) has a small Back button
        // over it; the others are left by the header's names and Esc.
        static string Capital(string view) => PartOf(view) switch { "mods" => "Mods", "settings" => "Settings", "news" => "News", "profile" => "Profile", _ => "Play" };
        string _bandPage = "";
        void PaintSectionHead(Graphics g, string title, bool sub = false)
        {
            float s = _s, t = (float)(Now - _viewAt), x = Gutter * s; int W = _frame!.PixelSize.Width;
            var st = PushFade(g, 1, 0);
            PaintBand(g, W, title, sub ? Capital(ParentView) : _bandPage == "" ? null : _bandPage, t);
            if (sub) PaintBack(g);
            PopFade(g, st);
        }

        // A small tag: tinted, or outlined.
        float Badge(Graphics g, string text, float x, float y, Color bg, Color fg, bool outline = false)
        {
            float s = _s, h = 20 * s;
            var f = FB(11.5f * s, true);
            float w = ArtworkTheme.TextWidth(g, text, f) + 16 * s;
            using (var p = ArtworkTheme.RoundRect(x, y, w, h, 4 * s))
            {
                if (outline) using (var pen = new Pen(A(ArtworkTheme.Fade(ArtworkTheme.Text, 0.3f)), Math.Max(1, s))) g.DrawPath(pen, p);
                else using (var b = new SolidBrush(A(bg))) g.FillPath(b, p);
            }
            ArtworkTheme.Label(g, text, f, A(fg), x, y, h, 0, StringAlignment.Center, w);
            return w;
        }

        GraphicsState PushFade(Graphics g, float e, float dy)
        {
            var st = g.Save();
            g.TranslateTransform(0, dy * (1 - e));
            _alpha = e;
            return st;
        }

        void PopFade(Graphics g, GraphicsState st)
        {
            g.Restore(st);
            _alpha = 1;
        }
}
