using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Linq;
using System.Windows.Forms;

namespace OpenSmash.Launcher
{
    // ============================================================================
    // LauncherForm drawing and animation, in the style of the OpenSmash site: the
    // hero's slashes, speed lines and sparks, the staggered entrance, the section
    // headings' wipe, slanted buttons and cut-corner cards. Every view is drawn in
    // launcher units (the window is 1280 x 720 of them, _s pixels each).
    // ============================================================================
    public partial class LauncherForm
    {
        const float Gutter = 96, HeaderH = 64, StatusH = 40, SectionTitleTop = 112, ContentTop = 184;

        Bitmap _bg;
        float _s;

        Setting[] _settings;
        SettingTab[] _settingsTabs;
        int _settingsTab = 0;
        int _ddFirst;
        float _settingsScroll;
        float _settingsMaxScroll;
        float _settingsViewTop;
        float _settingsViewH;
        float _settingsRowH = 74;
        float[] _sectionTop = Array.Empty<float>();
        float[] _rowTop = Array.Empty<float>();
        float[] _rowHeadH = Array.Empty<float>();   // (the height of the section heading over a row, 0: none)
        bool _settingsThumbDrag;
        float _settingsThumbGrab;
        float _settingsTrackTop;
        float _settingsTrackH;
        float _settingsThumbH;
        bool _modThumbDrag;
        float _modThumbGrab;
        float _modTrackTop;
        float _modTrackH;
        float _modThumbH;
        int _modMaxScroll;

        // (each row's help line: SettingCatalog.Help, shared with OpenSmash.Avalonia)

        // A setting's help text is a tooltip, not a line in the row: plain text beside the row's name while the pointer is on
        // the row or the keyboard has it selected, so the list stays names and controls only (a row with no help text shows nothing).
        // (Same in OpenSmash.Avalonia's DetailsArtwork.cs.)
        void PaintSettingTip(Graphics g, string help, float nameX, float nameW, float right, float rowTop, float rowH, float viewBottom, float e, float listRight = float.MaxValue)
        {
            string text = UiLocale.Text(help);
            if (string.IsNullOrEmpty(text) || e <= 0.01f) return;
            float s = _s, padX = 14 * s, padY = 10 * s;
            Font font = FB(14 * s);
            // (beside the name, in the row's own empty middle, so it covers nothing; a name too long to leave room: under it)
            float x = nameX + nameW + 10 * s, room = right - x - padX * 2;
            bool beside = room >= 200 * s;
            if (!beside) x = nameX;
            // (under the name: as wide as 420, but not past the list's right edge in a narrow window)
            float under = Math.Max(120 * s, Math.Min(420 * s, listRight - nameX - padX * 2));
            int maxW = (int)(beside ? Math.Min(420 * s, room) : under);
            using var sf = new StringFormat { Trimming = StringTrimming.EllipsisWord, FormatFlags = StringFormatFlags.LineLimit };
            SizeF size = g.MeasureString(text, font, maxW, sf);
            if (beside && size.Height > rowH - 8 * s)
            {   // (wrapped to more lines than the row is high: under the name, at full width, where it stays readable)
                beside = false; x = nameX; maxW = (int)under;
                size = g.MeasureString(text, font, maxW, sf);
            }
            float w = MathF.Ceiling(size.Width) + padX * 2, h = MathF.Ceiling(size.Height) + padY * 2;
            float y = beside ? rowTop + (rowH - h) / 2 : rowTop + rowH - 8 * s;
            if (!beside && y + h > viewBottom) y = rowTop + 8 * s - h;   // (the last rows: above the name instead)
            // (plain text, no box: beside the name nothing is under it; under the name it lies on another row, so a flat
            // background there)
            if (!beside)
                using (var b = new SolidBrush(A(Theme.Fade(Theme.Bg2, e)))) g.FillRectangle(b, x, y, w, h);
            Theme.DrawWrapped(g, help, font, A(Theme.Fade(Theme.Mix(Theme.Muted, Theme.Text, 0.3f), e)), x + padX, y + padY, maxW, h - padY);
        }

        // ---------------------------------------------------------------------------
        // Animation clock, hover progress and the pointer for parallax
        readonly Stopwatch _clock = Stopwatch.StartNew();
        System.Windows.Forms.Timer _animTimer;
        double _lastTick, _pendingDt;
        double _shownAt = -1, _heroAt, _viewAt, _promptAt, _ddAt;
        string _paintedView = "", _paintedDd;
        bool _paintedPrompt, _paintedPluginPrompt, _paintedNewModsPrompt, _paintedRebuildPrompt, _paintedSharePrompt, _paintedCheckModsPrompt;
        double _pluginPromptAt, _newModsPromptAt, _rebuildPromptAt, _sharePromptAt, _checkModsPromptAt;
        float _alpha = 1;                                        // multiplies every colour drawn through A()
        readonly Dictionary<string, float> _hov = new();         // hit id -> hover progress 0..1
        readonly HashSet<string> _hovOn = new();                 // hit ids hovered or selected this frame
        float _mx, _my, _tx, _ty;
        List<EmulatorInfo> _emus = new();

        double Now => _clock.Elapsed.TotalSeconds;
        Color A(Color c) => _alpha >= 1 ? c : Theme.Fade(c, _alpha);
        static Color White(int a) => Color.FromArgb(Math.Clamp(a, 0, 255), 255, 255, 255);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (_animTimer != null) return;
            _animTimer = new System.Windows.Forms.Timer { Interval = 15 };
            _animTimer.Tick += OnAnimTick;
            _animTimer.Start();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _animTimer?.Stop();
            _animTimer?.Dispose();
            PadDispose();
            _newsFaded?.Dispose();
            base.OnFormClosed(e);
        }

        protected override void OnShown(EventArgs e)
        {
            _shownAt = _heroAt = _viewAt = Now;
            base.OnShown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (ClientSize.Width > 0 && ClientSize.Height > 0)
            {
                _mx = (e.X / (float)ClientSize.Width - 0.5f) * 2;
                _my = (e.Y / (float)ClientSize.Height - 0.5f) * 2;
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _mx = _my = 0;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_view == "settings" && _openDropdownKey != null)
            {
                _ddFirst -= Math.Sign(e.Delta);
                Invalidate();
            }
            else if (_view == "settings")
                ScrollSettings(_settingsScroll - Math.Sign(e.Delta) * _settingsRowH);
        }

        // The header's pages, left to right (0.6.0: PLAY first, no HOME; PROFILE is the old COMPETITIVE page, always there);
        // PageUp / PageDown (a pad's shoulder buttons) step through them.
        static readonly (string Id, string Label)[] HeaderPages =
            { ("nav:play", "PLAY"), ("nav:news", "NEWS"), ("nav:mods", "MODS"), ("nav:competitive", "PROFILE"), ("nav:settings", "SETTINGS") };

        static string HeaderPageOf(string view) => view switch
        {
            "play" or "home" => "nav:play", "competitive" => "nav:competitive", "news" => "nav:news",
            "settings" or "yuzu" or "remap" or "sticks" => "nav:settings", _ => "nav:mods",
        };

        // (true: the key was PageUp / PageDown and moved the page)
        bool HeaderPageKey(Keys key)
        {
            if (key != Keys.PageUp && key != Keys.PageDown) return false;
            if (_view == "yuzu" || _view == "remap" || _view == "sticks" || _view == "mods_browser") return false;   // (pages with their own fields)
            var pages = HeaderPages;
            int i = Array.FindIndex(pages, p => p.Id == HeaderPageOf(_view));
            int next = i < 0 ? (key == Keys.PageDown ? 0 : pages.Length - 1) : Math.Clamp(i + (key == Keys.PageDown ? 1 : -1), 0, pages.Length - 1);
            if (next != i) ActivateNavHit(pages[next].Id);
            return true;
        }

        bool ActivateNavHit(string id)
        {
            switch (id)
            {
                case "brand":
                case "nav:home":
                case "nav:play": OpenPlayPage(); return true;
                case "nav:mods": GoView("mods"); return true;
                case "nav:settings": GoView("settings"); return true;
                case "nav:competitive": GoView("competitive"); return true;
                case "nav:news": GoView("news"); return true;
                case "nav:yuzu": OpenYuzuRoom(); return true;
                case "nav:back": GoBack(); return true;
                case "min": WindowState = FormWindowState.Minimized; return true;
            }
            return false;
        }

        void OnAnimTick(object sender, EventArgs e)
        {
            double now = Now;
            _pendingDt += now - _lastTick;
            _lastTick = now;
            if (WindowState == FormWindowState.Minimized || !Visible) { _pendingDt = 0; return; }
            // In the background (the game in front, another app focused) it redraws at about 20 fps.
            if (ActiveForm != this && _pendingDt < 0.05) return;
            float dt = (float)Math.Min(0.1, _pendingDt);
            _pendingDt = 0;

            foreach (var key in _hov.Keys.ToList())
            {
                bool on = _hovOn.Contains(key);
                float v = _hov[key];
                v = on ? Math.Min(1, v + dt / 0.3f) : Math.Max(0, v - dt / 0.3f);
                if (v == 0 && !on) _hov.Remove(key); else _hov[key] = v;
            }
            float k = 1 - MathF.Pow(0.94f, dt * 60);
            _tx += (_mx - _tx) * k;
            _ty += (_my - _ty) * k;
            StepField(dt * 60);
            MaybeShowBootPrompts();
            PadTick();   // (LauncherForm.Pad.cs: a controller as the arrows / Enter / Esc / PageUp / PageDown)

            // The marketplace page covers everything below the heading; only that strip moves.
            if (_view == "mods_browser" && _marketplaceWebView != null && _marketplaceWebView.Visible)
                Invalidate(new Rectangle(0, 0, ClientSize.Width, (int)(ContentTop * _s)));
            else
                Invalidate();
        }

        float Hov(string id, bool on)
        {
            if (on) _hovOn.Add(id);
            if (!_hov.TryGetValue(id, out float v))
            {
                if (!on) return 0;
                // Seed so the anim tick can ramp hover; without this, Hov stayed 0 forever.
                _hov[id] = 0;
                return 0;
            }
            return v;
        }

        static float Clamp01(float v) => Math.Clamp(v, 0f, 1f);
        static float Up(float t, float delay, float dur = 0.8f) => Theme.Ease(Clamp01((t - delay) / dur));

        // .reveal: opacity 0 -> 1, translateY(40px) -> none, 70 ms apart
        float Reveal(int i) => Theme.Ease(Clamp01(((float)(Now - _viewAt) - 0.2f - (i % 6) * 0.07f) / 0.9f));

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

        GraphicsState PushReveal(Graphics g, int i) => PushFade(g, Reveal(i), 40 * _s);

        // ---------------------------------------------------------------------------
        // Fonts and display-type outlines, cached per size
        readonly Dictionary<(int, int), Font> _fontCache = new();
        readonly Dictionary<(string, int, bool), GraphicsPath> _pathCache = new();

        Font Fnt(int kind, float px)
        {
            var key = (kind, (int)MathF.Round(px * 4));
            if (!_fontCache.TryGetValue(key, out var f))
            {
                f = kind switch
                {
                    0 => Theme.Display(px),
                    1 => Theme.Body(px),
                    2 => Theme.Body(px, true),
                    3 => Theme.Mono(px),
                    5 => Theme.Display(px, localize: false),
                    _ => Theme.Mono(px, true),
                };
                _fontCache[key] = f;
            }
            return f;
        }
        Font FD(float px) => Fnt(0, px);
        Font FB(float px, bool bold = false) => Fnt(bold ? 2 : 1, px);
        Font FM(float px, bool bold = false) => Fnt(bold ? 4 : 3, px);

        // Prompts are as tall as their text: the title band, the body measured at the prompt's
        // width, then the button row. Fixed heights left a tall empty gap under short messages.
        float PromptHeight(float bodyH, float H) => Math.Min(H - 80 * _s, 84 * _s + bodyH + 32 * _s + 46 * _s + 28 * _s);
        float BodyHeight(Graphics g, string text, Font font, float mw)
            => string.IsNullOrEmpty(text) ? 0 : g.MeasureString(UiLocale.Text(text), font, (int)(mw - 64 * _s)).Height;

        GraphicsPath TextPath(string text, float px, bool localize = true)
        {
            if (localize) text = UiLocale.Text(text);
            var key = (text, (int)MathF.Round(px * 4), localize);
            if (!_pathCache.TryGetValue(key, out var p))
            {
                p = new GraphicsPath();
                p.AddString(text, (localize ? FD(px) : Fnt(5, px)).FontFamily, (int)FontStyle.Regular, px, PointF.Empty, Theme.Typo);
                _pathCache[key] = p;
            }
            return p;
        }

        void ClearScaleCaches()
        {
            foreach (var f in _fontCache.Values) f.Dispose();
            _fontCache.Clear();
            foreach (var p in _pathCache.Values) p.Dispose();
            _pathCache.Clear();
            _bg?.Dispose();
            _bg = null;
            _fieldSize = Size.Empty;
        }

        float Advance(Graphics g, string text, float px, bool localize = true) =>
            g.MeasureString(localize ? UiLocale.Text(text) : text, localize ? FD(px) : Fnt(5, px), 100000, Theme.Typo).Width;

        // ---------------------------------------------------------------------------
        // Speed lines and sparks (the site's hero canvas), drifting along -14 degrees
        struct SpeedLine { public float X, Y, Len, V, W, A, Z; public bool Red; }
        struct Spark { public float X, Y, Sz, Vy, Vx, A, Z; public bool Red; }

        SpeedLine[] _lines = Array.Empty<SpeedLine>();
        Spark[] _sparks = Array.Empty<Spark>();
        readonly Random _rng = new();
        Size _fieldSize;
        float Rnd() => (float)_rng.NextDouble();

        void EnsureField(int W, int H)
        {
            if (_fieldSize.Width == W && _fieldSize.Height == H) return;
            _fieldSize = new Size(W, H);
            int n = (int)Math.Round(Math.Min(70, W / _s / 18));
            _lines = new SpeedLine[n];
            for (int i = 0; i < n; i++) _lines[i] = NewLine(true);
            _sparks = new Spark[(int)Math.Round(n * 0.9)];
            for (int i = 0; i < _sparks.Length; i++) _sparks[i] = NewSpark(true);
        }

        SpeedLine NewLine(bool anywhere)
        {
            float W = _fieldSize.Width, H = _fieldSize.Height, len = (60 + Rnd() * 260) * _s;
            return new SpeedLine
            {
                X = anywhere ? Rnd() * W * 1.4f - W * 0.2f : W + len + Rnd() * W * 0.3f,
                Y = Rnd() * H * 1.4f - H * 0.2f,
                Len = len,
                V = (6 + Rnd() * 16) * _s,
                W = Math.Max(1, (Rnd() < 0.12f ? 2 : 1) * _s),
                A = 0.08f + Rnd() * 0.32f,
                Red = Rnd() < 0.08f,
                Z = 0.4f + Rnd(),
            };
        }

        Spark NewSpark(bool anywhere)
        {
            float W = _fieldSize.Width, H = _fieldSize.Height;
            return new Spark
            {
                X = Rnd() * W,
                Y = anywhere ? Rnd() * H : H + 10 * _s,
                Sz = Math.Max(1, (0.6f + Rnd() * 1.8f) * _s),
                Vy = (0.2f + Rnd() * 0.9f) * _s,
                Vx = (Rnd() - 0.5f) * 0.4f * _s,
                A = 0.2f + Rnd() * 0.6f,
                Z = 0.3f + Rnd(),
                Red = Rnd() < 0.25f,
            };
        }

        void StepField(float frames)
        {
            float W = _fieldSize.Width;
            for (int i = 0; i < _lines.Length; i++)
            {
                _lines[i].X -= _lines[i].V * frames;
                if (_lines[i].X + _lines[i].Len < -W * 0.3f) _lines[i] = NewLine(false);
            }
            for (int i = 0; i < _sparks.Length; i++)
            {
                _sparks[i].Y -= _sparks[i].Vy * frames;
                _sparks[i].X += _sparks[i].Vx * frames;
                if (_sparks[i].Y < -10 * _s) _sparks[i] = NewSpark(false);
            }
        }

        static readonly float Cos14 = MathF.Cos(-14 * MathF.PI / 180), Sin14 = MathF.Sin(-14 * MathF.PI / 180);

        void DrawField(Graphics g, int W, int H, float intensity)
        {
            foreach (var l in _lines)
            {
                float px = l.X + _tx * 30 * l.Z * _s, py = l.Y + _ty * 20 * l.Z * _s;
                float x2 = px + Cos14 * l.Len, y2 = py + Sin14 * l.Len;
                if (px > W + 4 || x2 < -4 || Math.Max(py, y2) < -4 || Math.Min(py, y2) > H + 4) continue;
                Color c = l.Red ? Theme.Accent : Color.White;
                using var pen = new Pen(Color.FromArgb((int)(l.A * 200 * intensity), c), l.W);
                g.DrawLine(pen, px, py, x2, y2);
            }
            foreach (var sp in _sparks)
            {
                Color c = sp.Red ? Color.FromArgb((int)(sp.A * 255 * intensity), 255, 90, 70) : White((int)(sp.A * 0.8f * 255 * intensity));
                using var b = new SolidBrush(c);
                g.FillRectangle(b, sp.X + _tx * 50 * sp.Z * _s, sp.Y + _ty * 30 * sp.Z * _s, sp.Sz, sp.Sz);
            }
        }

        // The hero's five slashes: they sweep in from the left on the first frames, then a
        // soft glint runs along each one every 4.5 s.
        static readonly (float Top, float H, float Delay, float Op, bool Red)[] Slashes =
        {
            (0.30f, 3, 0.15f, 1f, false), (0.34f, 18, 0.30f, 0.95f, false), (0.66f, 6, 0.45f, 1f, true),
            (0.71f, 1, 0.60f, 0.7f, false), (0.12f, 1, 0.75f, 0.4f, false),
        };

        Bitmap _slashCache;
        const int SlashMargin = 40;

        // Once the slashes have swept in they only move with the pointer, so they are drawn
        // into a bitmap (with room for the parallax) and only the glint is drawn per frame.
        void DrawSlashes(Graphics g, int W, int H, float t)
        {
            bool settled = t > Slashes.Max(sl => sl.Delay) + 0.95f;
            int m = (int)(SlashMargin * _s);
            if (settled && (_slashCache == null || _slashCache.Width != W + 2 * m || _slashCache.Height != H + 2 * m))
            {
                _slashCache?.Dispose();
                _slashCache = new Bitmap(W + 2 * m, H + 2 * m, PixelFormat.Format32bppPArgb);
                using var cg = Graphics.FromImage(_slashCache);
                cg.SmoothingMode = SmoothingMode.AntiAlias;
                cg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                cg.TranslateTransform(m, m);
                DrawSlashBars(cg, W, H, 0, 0, t, glint: false);
            }
            if (settled)
            {
                g.DrawImageUnscaled(_slashCache, (int)Math.Round(_tx * 24 * _s) - m, (int)Math.Round(_ty * 14 * _s) - m);
                DrawSlashBars(g, W, H, _tx * 24 * _s, _ty * 14 * _s, t, glint: true, bars: false);
            }
            else
            {
                _slashCache?.Dispose();
                _slashCache = null;
                DrawSlashBars(g, W, H, _tx * 24 * _s, _ty * 14 * _s, t, glint: true);
            }
        }

        void DrawSlashBars(Graphics g, int W, int H, float ox, float oy, float t, bool glint, bool bars = true)
        {
            var st = g.Save();
            g.TranslateTransform(W / 2f + ox, H / 2f + oy);
            g.RotateTransform(-14);
            g.TranslateTransform(-W / 2f, -H / 2f);
            float cw = W * 1.2f, ch = H * 1.4f, x0 = -W * 0.1f, y0 = -H * 0.2f;
            float left = x0 - 0.1f * cw, full = 1.3f * cw;
            foreach (var sl in Slashes)
            {
                float e = Theme.Ease(Clamp01((t - sl.Delay) / 0.9f));
                if (e <= 0) continue;
                float y = y0 + sl.Top * ch, h = Math.Max(1, sl.H * _s), w = full * e;
                Color c = sl.Red ? Theme.Accent : Theme.Text;

                float glow = 40 * _s, ga = (sl.Red ? 0.6f : 0.35f) * sl.Op;
                var gr = new RectangleF(left, y - glow, w, h + glow * 2);
                if (bars)
                using (var gb = new LinearGradientBrush(gr, Color.Transparent, Color.Transparent, LinearGradientMode.Vertical))
                {
                    float mid = 0.5f, half = h / 2 / gr.Height;
                    gb.InterpolationColors = new ColorBlend(6)
                    {
                        Colors = new[] { Color.FromArgb(0, c), Color.FromArgb((int)(40 * ga), c), Color.FromArgb((int)(150 * ga), c),
                                         Color.FromArgb((int)(150 * ga), c), Color.FromArgb((int)(40 * ga), c), Color.FromArgb(0, c) },
                        Positions = new[] { 0f, mid - half - 0.22f, mid - half, mid + half, mid + half + 0.22f, 1f }
                    };
                    g.FillRectangle(gb, gr);
                }
                if (bars)
                    using (var b = new SolidBrush(Color.FromArgb((int)(255 * sl.Op), c)))
                        g.FillRectangle(b, left, y, w, h);

                if (glint && t > 1.6f)
                {
                    float ph = (float)(((t - 1.6f) % 4.5f) / 4.5f);
                    if (ph < 0.7f)
                    {
                        float op = ph < 0.1f ? ph / 0.1f : ph > 0.6f ? (0.7f - ph) / 0.1f : 1f;
                        float gw = full * 0.25f, gx = left + gw * (-0.3f + 4.5f * (ph / 0.7f));
                        using var path = new GraphicsPath();
                        var r = new RectangleF(gx, y - 10 * _s, gw, h + 20 * _s);
                        path.AddEllipse(r);
                        using var pb = new PathGradientBrush(path)
                        {
                            CenterColor = White((int)(230 * op * sl.Op)),
                            SurroundColors = new[] { Color.FromArgb(0, 255, 255, 255) },
                        };
                        g.FillEllipse(pb, r);
                    }
                }
            }
            g.Restore(st);
        }

        // ---------------------------------------------------------------------------
        // Paint
        void OnPaint(object sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            int W = ClientSize.Width, H = ClientSize.Height;
            if (W <= 0 || H <= 0) return;
            float s = H / 720f;
            if (s != _s) { _s = s; ClearScaleCaches(); }

            _hits.Clear();
            _hovOn.Clear();
            if (_view != _paintedView)
            {
                bool homeChanged = (_view == "home") != (_paintedView == "home");
                _paintedView = _view;
                _viewAt = Now;
                if (_view == "home") _heroAt = Now;
                if (_view == "setup_modding") _emus = FindEmulators();
                if (homeChanged) { _bg?.Dispose(); _bg = null; }
            }
            if (_showSetupPrompt != _paintedPrompt) { _paintedPrompt = _showSetupPrompt; _promptAt = Now; }
            if (_pluginPrompt != _paintedPluginPrompt) { _paintedPluginPrompt = _pluginPrompt; _pluginPromptAt = Now; }
            if (_newModsPrompt != _paintedNewModsPrompt) { _paintedNewModsPrompt = _newModsPrompt; _newModsPromptAt = Now; }
            if (_rebuildPrompt != _paintedRebuildPrompt) { _paintedRebuildPrompt = _rebuildPrompt; _rebuildPromptAt = Now; }
            if (_sharePrompt != _paintedSharePrompt) { _paintedSharePrompt = _sharePrompt; _sharePromptAt = Now; }
            if (_checkModsPrompt != _paintedCheckModsPrompt) { _paintedCheckModsPrompt = _checkModsPrompt; _checkModsPromptAt = Now; }
            if (_openDropdownKey != _paintedDd) { _paintedDd = _openDropdownKey; _ddAt = Now; _ddFirst = -1; }

            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            bool home = _view == "home";
            if (_bg == null || _bg.Width != W || _bg.Height != H)
            {
                _bg?.Dispose();
                using var raw = Theme.MakeBackground(W, H, null, slashes: !home);
                _bg = raw.Clone(new Rectangle(0, 0, W, H), PixelFormat.Format32bppPArgb);
            }
            g.DrawImageUnscaled(_bg, 0, 0);

            EnsureField(W, H);
            DrawField(g, W, H, home ? 1f : 0.55f);
            if (home) DrawSlashes(g, W, H, _shownAt < 0 ? 0 : (float)(Now - _shownAt));

            switch (_view)
            {
                case "mods": PaintMods(g, W, H); break;
                case "mods_browser": PaintModsBrowser(g, W, H); break;
                case "setup_modding": PaintSetupModding(g, W, H); break;
                case "settings": PaintSettings(g, W, H); break;
                case "competitive": PaintCompetitive(g, W, H); break;   // (LauncherForm.Competitive.cs: SSBU Arena's ranked)
                case "yuzu": PaintYuzuRoom(g, W, H); break;
                case "play": PaintPlayPage(g, W, H); break;
                case "remap": PaintRemap(g, W, H); break;
                case "sticks": PaintSticks(g, W, H); break;
                case "news": PaintNews(g, W, H); break;   // (LauncherForm.Notices.cs)
                case "presets": PaintPresetEditor(g, W, H); break;   // (LauncherForm.PresetEditor.cs)
                default: PaintPlayPage(g, W, H); break;
            }

            PaintHeader(g, W, H);
            PaintDiscordCard(g, W, H);
            if (_loadOn && _view is not ("mods" or "play" or "presets")) PaintLoad(g, W, H);   // (PLAY: in the status strip, under the cards)
            PaintStatus(g, W, H);
            if (_view is "play" or "competitive" or "setup_modding") NavFocusables(W, H);
            if (_keys && _view is "competitive" or "setup_modding" && _playFocusables.FirstOrDefault(f => f.Id == _playFocus) is { Id: not null } kf)
            {   // (the arrows' control on these pages: a red outline, the hover look alone is too faint)
                float o = 3 * _s;
                using var pen = new Pen(A(Theme.Accent), Math.Max(1.5f, 2 * _s));
                g.DrawRectangle(pen, kf.R.X - o, kf.R.Y - o, kf.R.Width + 2 * o, kf.R.Height + 2 * o);
            }   // (LauncherForm.PlayMenu.cs: the header and the status links too)
            if (_view == "mods" && _showSetupPrompt) PaintSetupPrompt(g, W, H);
            if (_shaderPrompt) PaintShaderPrompt(g, W, H);
            if (_pluginPrompt) PaintPluginPrompt(g, W, H);
            if (_newModsPrompt) PaintNewModsPrompt(g, W, H);
            if (_rebuildPrompt) PaintRebuildPrompt(g, W, H);
            if (_sharePrompt) PaintSharePrompt(g, W, H);
            if (_checkModsPrompt) PaintCheckModsPrompt(g, W, H);
            if (BootScreenOn) PaintBootScreen(g, W, H);   // (0.6.0: the forced update's start screen, over everything)
        }

        // ---------------------------------------------------------------------------
        // Header: brand, section links, the PLAY call to action, window buttons
        void PaintHeader(Graphics g, int W, int H)
        {
            float s = _s;
            float e = _shownAt < 0 ? 0 : Up((float)(Now - _shownAt), 0, 0.6f);
            var st = PushFade(g, e, -10 * s);

            if (_view != "home")
                using (var pen = new Pen(A(Theme.Line), Math.Max(1, s)))
                    g.DrawLine(pen, 0, HeaderH * s, W, HeaderH * s);

            // Brand: the emblem tilts on hover (.brand:hover .brand-mark)
            float bh = Theme.Ease(Hov("brand", _hover == "brand"));
            float mark = 34 * s, mx = 40 * s, my = (HeaderH * s - mark) / 2;
            if (_logo != null)
            {
                var ms = g.Save();
                g.TranslateTransform(mx + mark / 2, my + mark / 2);
                g.RotateTransform(-8 * bh);
                g.ScaleTransform(1 + 0.08f * bh, 1 + 0.08f * bh);
                using var ia = new ImageAttributes();
                ia.SetColorMatrix(new ColorMatrix { Matrix33 = _alpha });
                g.DrawImage(_logo, new Rectangle((int)(-mark / 2), (int)(-mark / 2), (int)mark, (int)mark), 0, 0, _logo.Width, _logo.Height, GraphicsUnit.Pixel, ia);
                g.Restore(ms);
            }
            float wx = mx + mark + 10 * s;
            float ww = Theme.Label(g, "OPENSMASH", FD(21 * s), A(Theme.Text), wx, 0, HeaderH * s, 0.84f * s);
            float ww2 = Theme.Label(g, "-ULTIMATE", FD(21 * s), A(Theme.Dim), wx + ww + 0.84f * s, 0, HeaderH * s, 0.84f * s);
            AddHit("brand", mx, my, mark + 10 * s + ww + ww2, mark);
            if (_view != "home" || AccountMode) PaintDiscordHeader(g, wx + ww + 0.84f * s + ww2 + 36 * s, HeaderH * s / 2);   // (LauncherForm.Discord.cs; home: the right column's; the v0.5.0 account: on every page)

            // Window buttons
            float cx = W - 40 * s, cy = HeaderH * s / 2, a = 7 * s;
            float ch = Hov("close", _hover == "close");
            using (var pen = new Pen(A(Theme.Mix(Theme.Muted, Theme.Accent, ch)), Math.Max(1.4f, 1.6f * s)))
            {
                g.DrawLine(pen, cx - a, cy - a, cx + a, cy + a);
                g.DrawLine(pen, cx + a, cy - a, cx - a, cy + a);
            }
            AddHit("close", cx - 17 * s, cy - 17 * s, 34 * s, 34 * s);
            float nx = cx - 40 * s, mh = Hov("min", _hover == "min");
            using (var pen = new Pen(A(Theme.Mix(Theme.Muted, Theme.Text, mh)), Math.Max(1.4f, 1.6f * s)))
                g.DrawLine(pen, nx - a, cy, nx + a, cy);
            AddHit("min", nx - 17 * s, cy - 17 * s, 34 * s, 34 * s);

            // (0.6.0: no PLAY button here any more: PLAY is the first of the pages)
            var cf = FB(13 * s, true);
            float csp = 13 * s * 0.12f;

            // Section links with the red skewed underline
            string active = HeaderPageOf(_view);
            float lx = nx - 38 * s;
            // (right to left: SETTINGS, PROFILE - LauncherForm.Competitive.cs - MODS, NEWS - LauncherForm.Notices.cs - PLAY)
            foreach (var (id, label) in HeaderPages.Reverse())
            {
                float tw = Theme.TextWidth(g, label, cf, csp), bw = tw + 24 * s;
                lx -= bw;
                bool on = id == active;
                float hv = Hov(id, _hover == id), u = on ? 1 : Theme.Ease(hv);
                Theme.Label(g, label, cf, A(on ? Theme.Text : Theme.Mix(Theme.Muted, Theme.Text, hv)), lx + 12 * s, 0, HeaderH * s, csp);
                if (u > 0)
                {
                    float uy = cy + 13 * s, uw = tw * u, k = 2 * s * 0.577f;
                    using var b = new SolidBrush(A(Theme.Accent));
                    g.FillPolygon(b, new[] { new PointF(lx + 12 * s + k, uy), new PointF(lx + 12 * s + uw + k, uy), new PointF(lx + 12 * s + uw, uy + 2 * s), new PointF(lx + 12 * s, uy + 2 * s) });
                }
                if (id == "nav:news" && NewsUnseen)   // (a post not read yet)
                {
                    float d = 7 * s, pulse = 0.6f + 0.4f * (float)Math.Abs(Math.Sin(Now * 3));
                    using var b = new SolidBrush(A(Color.FromArgb((int)(255 * pulse), Theme.Accent)));
                    g.FillEllipse(b, lx + 12 * s + tw + 1 * s, cy - 13 * s, d, d);
                }
                AddHit(id, lx, cy - 18 * s, bw, 36 * s);
            }

            PopFade(g, st);
        }

        // ---------------------------------------------------------------------------
        // Status strip along the bottom: build state, counts, keyboard hints
        void PaintStatus(Graphics g, int W, int H)
        {
            float s = _s, y = H - StatusH * s, h = StatusH * s;
            float e = _shownAt < 0 ? 0 : Up((float)(Now - _shownAt), 0.3f, 0.6f);
            var st = PushFade(g, e, 10 * s);

            using (var pen = new Pen(A(Theme.Line), Math.Max(1, s)))
                g.DrawLine(pen, 0, y, W, y);

            if (_maintenanceBuildUi)
            {
                PaintJobStrip(g, W, y, h, s,
                    string.IsNullOrEmpty(_maintenanceDetail) ? "Building the game and launcher" : _maintenanceDetail,
                    _maintenanceFrac, _maintenanceEta);
                PopFade(g, st);
                return;
            }
            if (_loadOn && _presetApplyLabel != "" && _loadLabel == _presetApplyLabel)
            {   // (a launch preset being applied: its line first, over the shaders' or a plugin build's, until the apply ends)
                PaintJobStrip(g, W, y, h, s, _loadLabel, _loadProgress, "");
                PopFade(g, st);
                return;
            }
            if (_shaderUi && _loadOn && !_pluginBuildUi && _view is "mods" or "play" or "presets" && !string.IsNullOrEmpty(_loadLabel))
            {   // (0.6.0 e2e: a start - LEAVING HDR, PLAY WITHOUT MODS, STARTING THE GAME - over the background shaders' line,
                // which pause while the game runs; else the strip said "Reading shader files" while PLAY was greyed)
                PaintJobStrip(g, W, y, h, s, _loadLabel, _loadProgress, "");
                PopFade(g, st);
                return;
            }
            if (_shaderUi)
            {
                PaintJobStrip(g, W, y, h, s,
                    string.IsNullOrEmpty(_shaderDetail) ? "Preparing shaders" : _shaderDetail,
                    _shaderFrac, _shaderEta);
                PopFade(g, st);
                return;
            }
            if (_pluginBuildUi)
            {
                PaintJobStrip(g, W, y, h, s,
                    string.IsNullOrEmpty(_pluginDetail) ? "Starting the plugin build" : _pluginDetail,
                    _pluginFrac, _pluginEta);
                PopFade(g, st);
                return;
            }
            if (_loadOn && _view is "mods" or "play" or "presets")
            {
                PaintJobStrip(g, W, y, h, s,
                    string.IsNullOrEmpty(_loadLabel) ? "WORKING" : _loadLabel,
                    _loadProgress, "");
                PopFade(g, st);
                return;
            }

            float x = 40 * s, dot = 8 * s, dy = y + h / 2;
            Color dc = _built ? Theme.Ready : Theme.Bad;
            if (_built)
            {
                float ph = (float)(Now % 2.0 / 2.0);
                if (ph < 0.7f)
                {
                    float r = dot / 2 + 10 * s * (ph / 0.7f);
                    using var rb = new SolidBrush(A(Color.FromArgb((int)(150 * (1 - ph / 0.7f)), dc)));
                    g.FillEllipse(rb, x + dot / 2 - r, dy - r, r * 2, r * 2);
                }
            }
            using (var b = new SolidBrush(A(dc))) g.FillEllipse(b, x, dy - dot / 2, dot, dot);

            var fb = FM(11 * s, true);
            float sp = 11 * s * 0.12f;
            float lw = Theme.Label(g, _built ? "READY" : "NOT BUILT", fb, A(Theme.Text), x + dot + 10 * s, y, h, sp);
            string info = _built
                ? (_version != "" ? $"GAME {_version}  /  " : "") + $"{_mods.Count} MOD{(_mods.Count == 1 ? "" : "S")}  /  {_plugins} PLUGIN{(_plugins == 1 ? "" : "S")}"   // (no "GAME ?" when the version is not known)
                : "RUN THE INSTALLER TO BUILD THE GAME";
            if (_built && _view == "play") info += "  /  " + RendererChip() + "  /  F1  GAME MENU";   // (the old home page's chips)
            float infoX = x + dot + 10 * s + lw + 18 * s;

            string hint = _view switch
            {
                "play" => "ARROWS  MOVE     ENTER  CONFIRM",
                "presets" => "ARROWS  MOVE     ENTER  TICK / CHANGE     ESC  BACK",
                "mods" => _padRemoveSel >= 0 && _padRemoveSel == _sel && Now - _padRemoveAt < 4 ? "PRESS X AGAIN TO DELETE THIS MOD     ANY OTHER BUTTON  KEEP IT" : "ARROWS  SELECT     ENTER  ON / OFF     DEL  REMOVE     ESC  BACK",
                "competitive" => "ARROWS  MOVE     ENTER  CONFIRM     ESC  BACK",
                "settings" => "\u2190 \u2192  TABS     ENTER  CHANGE     ESC  BACK",
                "yuzu" => "TAB  NEXT FIELD     ENTER  CONNECT     ESC  BACK",
                "remap" or "sticks" => "ARROWS  MOVE     ENTER  CONFIRM     ESC  BACK",
                "news" => "\u2190 \u2192  POSTS     ENTER  OPEN     ESC  BACK",
                _ => "ESC  BACK",
            };
            Theme.Label(g, hint, FM(11 * s), A(Theme.Dim), 0, y, h, sp, StringAlignment.Far, W - 40 * s);

            // "Report a problem": opens build\play.log in Explorer and the bug form (LauncherForm.Report.cs).
            {
                var rf = FM(11 * s);
                string rl = UiLocale.Text("REPORT A PROBLEM");
                float rw = Theme.TextWidth(g, rl, rf, sp), hw = Theme.TextWidth(g, hint, rf, sp);
                float rx = W - 40 * s - hw - 32 * s - rw;
                float rh = Hov("report", _hover == "report");
                Theme.Label(g, rl, rf, A(Theme.Mix(Theme.Muted, Theme.Text, rh)), rx, y, h, sp);
                AddHit("report", rx - 6 * s, y, rw + 12 * s, h);
                // "Verify game files": the install checked, a repair offered (LauncherForm.FileCheck.cs).
                if (OpenSmash.Core.FileCheck.Shown)
                {
                    string vl = UiLocale.Text("VERIFY GAME FILES");
                    float vw = Theme.TextWidth(g, vl, rf, sp), vx = rx - 28 * s - vw;
                    float vh = Hov("verify", _hover == "verify");
                    Theme.Label(g, vl, rf, A(Theme.Mix(Theme.Muted, Theme.Text, vh)), vx, y, h, sp);
                    AddHit("verify", vx - 6 * s, y, vw + 12 * s, h);
                    rx = vx;
                }
                // The text after READY / NOT BUILT gets the room left of the links, cut with "..." when the window is
                // narrow: drawn over them it was unreadable ("RUN THE INSTALLER TO BUILD THE GAME" on VERIFY GAME FILES).
                var inf = FM(11 * s);
                float room = rx - 28 * s - infoX;
                string shown = UiLocale.Text(info);
                if (Theme.TextWidth(g, shown, inf, sp, localize: false) > room)
                {
                    while (shown.Length > 0 && Theme.TextWidth(g, shown + "\u2026", inf, sp, localize: false) > room) shown = shown[..^1];
                    shown = shown.Length > 0 ? shown.TrimEnd() + "\u2026" : "";
                }
                Theme.Label(g, shown, inf, A(Theme.Dim), infoX, y, h, sp);
            }

            PopFade(g, st);
        }

        // Full-width bar in the status strip: the step on the left, percent and time left on the right.
        void PaintJobStrip(Graphics g, int W, float y, float h, float s, string detail, float frac, string eta)
        {
            float barH = Math.Max(6, 8 * s);
            using (var track = new SolidBrush(A(White(36))))
                g.FillRectangle(track, 0, y, W, barH);
            if (frac < 0)
            {
                float span = 0.28f * W;
                float t = (float)(Now % 1.3 / 1.3);
                float x0 = t * (W + span) - span;
                float c0 = Math.Max(0, x0), c1 = Math.Min(W, x0 + span);
                if (c1 > c0)
                {
                    using var fill = new SolidBrush(A(Theme.Accent));
                    g.FillRectangle(fill, c0, y, c1 - c0, barH);
                }
            }
            else
            {
                using var fill = new SolidBrush(A(Theme.Accent));
                g.FillRectangle(fill, 0, y, Math.Max(barH, W * Math.Clamp(frac, 0f, 1f)), barH);
            }

            string step = string.IsNullOrEmpty(detail) ? "Working" : detail;
            if (step.Length > 0) step = char.ToUpper(step[0]) + step.Substring(1);
            string right = frac < 0 ? "" : $"{(int)Math.Round(frac * 100)}%   {eta}".Trim();
            var font = FM(12 * s);
            float pad = 28 * s;
            float rw = string.IsNullOrEmpty(right) ? 0 : g.MeasureString(right, font).Width;
            float maxW = Math.Max(40 * s, W - pad * 2 - rw - 18 * s);
            string full = step;
            while (step.Length > 12 && g.MeasureString(step, font).Width > maxW)
                step = step.Substring(0, step.Length - 2);
            if (step.Length < full.Length)
                step = step.TrimEnd() + "\u2026";

            float textTop = y + barH;
            float textH = Math.Max(1, h - barH);
            float sp = 12 * s * 0.04f;
            Theme.Label(g, step, font, A(Theme.Text), pad, textTop, textH, sp);
            if (right.Length > 0)
                Theme.Label(g, right, font, A(Theme.Muted), 0, textTop, textH, sp, StringAlignment.Far, W - pad);
        }

        // The open strip under the home chips: how far Play has got before the game window is up.
        void PaintLoad(Graphics g, int W, int H)
        {
            float s = _s;
            float x = 104 * s;
            float w = Math.Min(640 * s, W - x - 80 * s);
            float labelY = 618 * s;
            float barY = 644 * s;
            float barH = 8 * s;
            float statusTop = H - StatusH * s;
            if (barY + barH > statusTop - 10 * s)
            {
                barY = statusTop - 18 * s;
                labelY = barY - 24 * s;
            }
            // The mods page keeps its buttons in this band, so the bar sits above them.
            float occupied = statusTop - 12 * s;
            if (_view == "mods") occupied = Math.Min(occupied, H - 104 * s - 14 * s);
            if (barY + barH > occupied)
            {
                barY = occupied - barH;
                labelY = barY - 24 * s;
            }
            string label = string.IsNullOrEmpty(_loadLabel) ? "STARTING THE GAME" : _loadLabel;
            Theme.Label(g, label, FM(12 * s), A(Theme.Muted), x, labelY, 18 * s, 12 * s * 0.08f);

            float cut = 5 * s;
            using (var track = Theme.Para(x, barY, w, barH, cut))
            using (var b = new SolidBrush(A(White(16))))
                g.FillPath(b, track);

            float p0, p1;
            if (_loadProgress < 0)
            {
                float span = 0.28f;
                float t = (float)(Now % 1.3 / 1.3);
                p0 = t * (1 + span) - span;
                p1 = p0 + span;
            }
            else
            {
                p0 = 0;
                p1 = Math.Clamp(_loadProgress, 0.02f, 1f);
            }
            float x0 = x + Math.Max(0, p0) * w;
            float x1 = x + Math.Min(1, p1) * w;
            if (x1 - x0 > 1)
            {
                var st = g.Save();
                using (var clip = Theme.Para(x, barY, w, barH, cut))
                    g.SetClip(clip);
                using (var fill = Theme.Para(x0, barY, Math.Max(barH, x1 - x0), barH, cut))
                using (var b = new SolidBrush(A(Theme.Accent)))
                    g.FillPath(b, fill);
                g.Restore(st);
            }
        }

        // M5 12h12 M12 5l7 7-7 7, the arrow of the site's GET IT button
        void DrawArrow(Graphics g, Color c, float x, float cy)
        {
            float u = 18 * _s / 24f;
            using var pen = new Pen(c, 2.5f * u) { LineJoin = LineJoin.Miter };
            g.DrawLine(pen, x + 0 * u, cy, x + 14 * u, cy);
            g.DrawLines(pen, new[] { new PointF(x + 7 * u, cy - 7 * u), new PointF(x + 14 * u, cy), new PointF(x + 7 * u, cy + 7 * u) });
        }

        // ---------------------------------------------------------------------------
        // Section heading: "03 / MODS" eyebrow and the big title, which slides in skewed
        // under a white bar that wipes across it (.big.reveal)
        // "05 / SETTINGS": the number as is, the word through the catalog (a whole "NN / WORD" key wins when a catalog has one)
        // The section a sub-page belongs to ("MODS" above PLUGINS.), without the old "02 / " number, which followed each
        // launcher's own nav order. A top-level page's big title already names its section, so it gets no eyebrow.
        static string SectionEyebrow(string eyebrow, string title = "")
        {
            int i = eyebrow.IndexOf(" / ", StringComparison.Ordinal);
            string section = i < 0 ? eyebrow : eyebrow.Substring(i + 3);
            return section == title ? "" : UiLocale.Text(section);
        }

        void PaintSectionHead(Graphics g, string eyebrow, string title)
        {
            float s = _s, t = (float)(Now - _viewAt), x = Gutter * s;

            {
                var st = PushFade(g, Up(t, 0), 24 * s);
                float ey = 86 * s, eh = 16 * s;
                // (2026-12-20) A sub-page (PLUGINS under Mods, CALIBRATE STICKS under Settings) has a small BACK button
                // where a page's section name would be: a slanted outline, as the page's other buttons, lit when pointed
                // at. A top-level page has none: the header's tabs and Esc go back.
                float ex = x;
                if (SectionEyebrow(eyebrow, title) != "")
                {
                    float hv = Hov("nav:back", _hover == "nav:back");
                    string label = UiLocale.Text("Back").ToUpperInvariant();
                    float tw = Theme.TextWidth(g, label, FM(11 * s), 11 * s * 0.2f, localize: false), bh = 24 * s, by = 76 * s, bw = 36 * s + tw + 14 * s;   // (12 px clear of the header and of the title)
                    using (var p = Theme.Para(ex, by, bw, bh, 6 * s))
                    {
                        using (var b = new SolidBrush(A(Color.FromArgb(12 + (int)(14 * hv), 255, 255, 255)))) g.FillPath(b, p);
                        using (var pen = new Pen(A(Theme.Mix(Color.FromArgb(90, 255, 255, 255), Theme.Accent, hv)), Math.Max(1, 1.2f * s))) g.DrawPath(pen, p);
                    }
                    float chx = ex + 19 * s, chy = by + bh / 2, ca = 3.5f * s;
                    using (var pen = new Pen(A(Theme.Accent), Math.Max(1.2f, 1.6f * s)))
                        g.DrawLines(pen, new[] { new PointF(chx + ca * 0.5f, chy - ca), new PointF(chx - ca * 0.5f, chy), new PointF(chx + ca * 0.5f, chy + ca) });
                    Theme.Label(g, label, FM(12 * s), A(Theme.Mix(Theme.Muted, Theme.Text, 0.6f + 0.4f * hv)), ex + 36 * s, by, bh, 12 * s * 0.2f);
                    AddHit("nav:back", ex, by, bw, bh);
                }
                PopFade(g, st);
            }

            float px = 66 * s, capTop = SectionTitleTop * s;
            var path = TextPath(title, px);
            var dot = TextPath(".", px);
            var b0 = path.GetBounds();
            float adv = Advance(g, title, px), full = adv + Advance(g, ".", px);

            float tr = Theme.Ease(Clamp01((t - 0.2f) / 0.9f));
            float op = Clamp01((t - 0.35f) / 0.4f);
            float boxTop = capTop - 0.08f * px, boxH = b0.Height + 0.16f * px;

            var st2 = g.Save();
            g.TranslateTransform(x - 40 * s * (1 - tr), capTop - b0.Top);
            if (tr < 1)
            {
                float cy = b0.Top + b0.Height / 2;
                float sk = MathF.Tan(-10 * MathF.PI / 180) * (1 - tr);
                g.MultiplyTransform(new Matrix(1, 0, sk, 1, -sk * cy, 0));
            }
            if (op > 0)
            {
                using (var b = new SolidBrush(Theme.Fade(Theme.Text, op))) g.FillPath(b, path);
                var ds = g.Save();
                g.TranslateTransform(adv, 0);
                using (var b = new SolidBrush(Theme.Fade(Theme.Accent, op))) g.FillPath(b, dot);
                g.Restore(ds);
            }

            float wt = t / 0.85f;
            if (wt < 1)
            {
                float bl = -0.02f * full, bw = 1.04f * full, wl, wr;
                if (wt <= 0.45f) { wl = bl; wr = bl + bw * Theme.Ease(wt / 0.45f); }
                else { wl = bl + bw * Theme.Ease(Clamp01((wt - 0.46f) / 0.54f)); wr = bl + bw; }
                float top = boxTop - capTop + b0.Top, hgt = boxH;
                using var b = new SolidBrush(Theme.Text);
                g.FillRectangle(b, wl, top + 0.04f * hgt, Math.Max(0, wr - wl), hgt * 0.92f);
            }
            g.Restore(st2);
        }

        // ---------------------------------------------------------------------------
        // Small parts: badges, cards, list rows, fields
        float Badge(Graphics g, string text, float x, float y, Color bg, Color fg, bool outline = false)
        {
            var f = FM(11 * _s, true);
            float sp = 11 * _s * 0.12f, h = 20 * _s;
            float w = Theme.TextWidth(g, text, f, sp) + 20 * _s;
            using (var p = Theme.Para(x, y, w, h, 5 * _s))
            {
                if (outline) using (var pen = new Pen(A(Theme.Dim), Math.Max(1, _s))) g.DrawPath(pen, p);
                else using (var b = new SolidBrush(A(bg))) g.FillPath(b, p);
            }
            Theme.Label(g, text, f, A(fg), x, y, h, sp, StringAlignment.Center, w);
            return w;
        }

        void PaintCard(Graphics g, string id, float x, float y, float w, float h, int reveal, bool keyHot,
            string badge, Color badgeBg, Color badgeFg, string title, string desc, bool wrap = false, string? number = null, float titlePx = 0)
        {
            float s = _s;
            var st = PushReveal(g, reveal);
            bool live = id != "";
            float hv = live ? Hov(id, _hover == id || keyHot) : 0, e = Theme.Ease(hv);
            float cut = 22 * s;
            using var path = Theme.CutCorner(x, y, w, h, cut);
            using (var b = new SolidBrush(A(Theme.Mix(Theme.Bg2, Theme.Bg3, e)))) g.FillPath(b, path);

            // (2026-12-19) A hovered card only lightens: it no longer lifts, sweeps a light band or slides its arrow.
            using (var pen = new Pen(A(Theme.Mix(Theme.Line, White(102), e)), Math.Max(1, s))) g.DrawPath(pen, path);
            using (var pen = new Pen(A(Theme.Dim), Math.Max(1, 1.5f * s))) g.DrawLine(pen, x + w - cut, y, x + w, y + cut);

            float pad = 24 * s;
            if (number != null)
            {   // a tall card (the PLAY page's): its number big and faint at the top right, the title big at the bottom
                // with the description under it and the arrow at the bottom right
                PaintTallCard(g, x, y, w, h, e, live, badge, badgeBg, badgeFg, title, desc, number);
                if (live) AddHit(id, x, y, w, h);
                PopFade(g, st);
                return;
            }
            Badge(g, badge, x + pad, y + 20 * s, badgeBg, badgeFg, badgeBg == Color.Empty);
            if (titlePx <= 0) titlePx = CardTitlePx(g, title, w, wrap);
            Theme.Label(g, title, FD(titlePx), A(Theme.Text), x + pad, y + 52 * s, 26 * s, 0.3f * s);
            if (wrap) Theme.DrawWrapped(g, desc, FB(13 * s), A(Theme.Muted), x + pad, y + 84 * s, w - pad * 2, h - 90 * s);   // (a narrow card: two lines)
            else Theme.DrawText(g, desc, FB(14 * s), A(Theme.Muted), x + pad, y + 88 * s, w - pad * 2 - 40 * s, 20 * s);
            if (live)
            {
                float ax = x + w - 44 * s;
                DrawArrow(g, A(Theme.Mix(Theme.Dim, Theme.Accent, e)), ax, wrap ? y + 66 * s : y + h / 2 + 8 * s);   // (wrapped: by the title, over the text)
                AddHit(id, x, y, w, h);
            }
            PopFade(g, st);
        }

        // The biggest title size (30 px down to 15 or 18) that fits a card of this width, clear of its arrow.
        float CardTitlePx(Graphics g, string title, float w, bool wrap)
        {
            float s = _s, px = 30 * s, maxW = w - 24 * s - 52 * s;
            while (px > (wrap ? 15 : 18) * s && Theme.TextWidth(g, title, FD(px), 0.3f * s) > maxW) px -= 1 * s;
            return px;
        }

        void PaintTallCard(Graphics g, float x, float y, float w, float h, float e, bool live,
            string badge, Color badgeBg, Color badgeFg, string title, string desc, string number)
        {
            float s = _s, pad = 26 * s, cut = 22 * s;
            Badge(g, badge, x + pad, y + 24 * s, badgeBg, badgeFg, badgeBg == Color.Empty);
            // the number: as the section's "01 / PLAY", faint, brighter on hover
            Theme.Label(g, number, FD(84 * s), A(Theme.Mix(White(18), Theme.Fade(Theme.Accent, 0.35f), e)), x + pad, y + 26 * s, 64 * s, 0.5f * s,
                StringAlignment.Far, w - pad - cut - 10 * s);
            // a short red rule, then the title as big as fits, then the description (two lines)
            float tw = w - pad * 2 - 36 * s;
            float titlePx = 46 * s;
            while (titlePx > 22 * s && Theme.TextWidth(g, title, FD(titlePx), 0.3f * s) > tw) titlePx -= 1 * s;
            float titleY = y + h - 132 * s;
            using (var b = new SolidBrush(A(Theme.Mix(Theme.Dim, Theme.Accent, Math.Max(e, badgeBg == Theme.Accent ? 1 : 0)))))
                g.FillRectangle(b, x + pad, titleY - 14 * s, 28 * s, 3 * s);
            Theme.Label(g, title, FD(titlePx), A(Theme.Text), x + pad, titleY, 40 * s, 0.3f * s);
            string d = UiLocale.Text(desc);
            float dpx = 15 * s;
            while (dpx > 12 * s && g.MeasureString(d, FB(dpx), (int)Math.Max(1, tw)).Height > 46 * s) dpx -= 0.5f * s;
            Theme.DrawWrapped(g, desc, FB(dpx), A(Theme.Muted), x + pad, y + h - 78 * s, tw, 48 * s);
            if (live)
            {
                float ax = x + w - 46 * s;
                DrawArrow(g, A(Theme.Mix(Theme.Dim, Theme.Accent, e)), ax, y + h - 56 * s);
            }
        }

        // .road-item hover: a red wash that grows from the left
        void RowWash(Graphics g, float x, float y, float w, float h, float e, float strength = 0.14f)
        {
            if (e <= 0) return;
            float ww = Math.Max(1, w * e);
            using var lg = new LinearGradientBrush(new RectangleF(x - 1, y, ww + 2, h), A(Color.FromArgb((int)(255 * strength), Theme.Accent)), Color.FromArgb(0, Theme.Accent), LinearGradientMode.Horizontal);
            g.FillRectangle(lg, x, y, ww, h);
        }

        void HLine(Graphics g, float x1, float x2, float y)
        {
            using var pen = new Pen(A(Theme.Line), Math.Max(1, _s));
            g.DrawLine(pen, x1, y, x2, y);
        }

        // ---------------------------------------------------------------------------
        // Mods
        // (2026-12-20) One toolbar: ADD MOD came up from the row of buttons under the list, which is gone (the list runs to the
        // status strip). REMOVE is the x on a mod's row, OPEN FOLDER a link over the list, REBUILD PLUGINS is on the Plugins page.
        int ModActionCount => 6;
        static readonly string[] ModActionIds = { "act:browse", "act:add", "act:check", "act:setup", "act:share", "act:presets" };
        string ModActionId(int index) => ModActionIds[Math.Clamp(index, 0, ModActionIds.Length - 1)];
        bool ModPresetNote => _presets.Base != null && _presets.Find(_presets.Applied) is { } applied && PresetIsOnNow(applied);
        float ModListTop => (ModPresetNote ? 286 : 262) * _s;   // (2026-12-20: under the row of buttons and the search box; 368 under the cards)
        // (2026-12-20) the list's search text and which mods it shows: all, the ones on, the ones off, the ones with a warning chip
        string _modFind = "", _modShow = "all";
        bool _modFindOn;   // (the search box was clicked: it shows its caret before a letter is typed)
        int[] _modCounts = new int[4];
        static readonly string[] ModShowKeys = { "all", "on", "off", "warn" };
        static readonly string[] ModShowNames = { "All", "On", "Off", "Warnings" };
        void ModsRefilter(bool firstRow)
        {
            BuildModLines();
            _modScroll = 0;
            if (firstRow || _sel >= ModActionCount) _sel = _modLines.Count > 0 ? ModActionCount : 0;
            Invalidate();
        }
        void ModsShowStep(int step)
        {
            var keys = ModShowKeys.Where((k, i) => i < 3 || _modCounts[3] > 0 || _modShow == "warn").ToArray();
            int at = Math.Clamp(Array.IndexOf(keys, _modShow) + step, 0, keys.Length - 1);
            if (keys[at] == _modShow) return;
            _modShow = keys[at];
            ModsRefilter(false);
        }
        bool ModsSearchOff()
        {
            if (_modFind.Length == 0 && !_modFindOn) return false;
            _modFind = ""; _modFindOn = false;
            ModsRefilter(false);
            return true;
        }
        float ModListView => Math.Max(68f, (ClientSize.Height - (StatusH + 14) * _s - ModListTop) / _s);

        void EnsureModVisible()
        {
            if (_sel < ModActionCount) return;
            int row = _sel - ModActionCount;
            if (row < 0 || row >= _modLines.Count) return;
            float y = 0;
            for (int i = 0; i < row; i++) y += _modLines[i].RowH;
            float view = ModListView;
            if (y < _modScroll) _modScroll = (int)y;
            else if (y + _modLines[row].RowH > _modScroll + view)
                _modScroll = (int)Math.Ceiling(y + _modLines[row].RowH - view);
        }

        void PaintMods(Graphics g, int W, int H)
        {
            float s = _s, x = Gutter * s, cw = W - 2 * x;
            PaintSectionHead(g, "03 / MODS", "MODS");

            // (2026-12-20) One row of buttons where five cards were (their tags and lines said the titles again): BROWSE MODS
            // filled, the others outlined; the list gets the room. The keys and pad walk them in this order.
            {
                var st = PushReveal(g, 0);
                float by = ContentTop * s, bh = 36 * s, bx = x, px = 12 * s;
                var labels = new[] { "BROWSE MODS", "ADD MOD", "CHECK MODS", "PLUGINS", "SHARE MODS", "PRESETS" };
                for (int i = 0; i < ModActionCount; i++)
                {
                    string id = ModActionIds[i];
                    float bw = Theme.TextWidth(g, labels[i], FM(px), px * 0.12f) + 40 * s;
                    bool keyHot = _keys && _sel == i;
                    bool enabled = id != "act:add" || !Busy;
                    Theme.ButtonAnimated(g, labels[i], bx, by, bw, bh, s, primary: i == 0, Hov(id, enabled && (_hover == id || keyHot)), enabled, px, _alpha, press: Press(id));
                    if (keyHot) PaintFocusRing(g, bx, by, bw, bh, Math.Min(12 * s, bh * 0.24f), 1);
                    if (enabled) AddHit(id, bx, by, bw, bh);
                    bx += bw + (i == 0 ? 22 : 10) * s;
                }
                PopFade(g, st);
            }

            // List. _modScroll is a pixel offset in unscaled units; rows grow when they carry a description.
            float top = ModListTop;
            float view = ModListView;
            float content = 0;
            foreach (var line in _modLines) content += line.RowH;
            int maxScroll = (int)Math.Max(0, content - view);
            if (_modScroll > maxScroll) _modScroll = maxScroll;
            float typeX = x + cw - 96 * s;
            {
                var st = PushReveal(g, 2);
                var hf = FM(11 * s);
                float sp = 11 * s * 0.16f, hy = top - 32 * s, hh = 24 * s, hx = x;
                // (a launch preset's set is on now: All my mods on the PLAY page brings this page's own back; only while the
                // mods on are the preset's own: a mod turned on or off here by hand makes it a set of your own again. Its own
                // line over the search box: ModListTop makes the room)
                if (ModPresetNote && _presets.Find(_presets.Applied) is { } applied)
                    Theme.Label(g, UiLocale.Format("PRESET \"{0}\" IS ON  ·  ALL MY MODS BRINGS YOUR OWN BACK", applied.Name.ToUpperInvariant()), hf, A(Theme.Warn),
                        x, hy - 24 * s, 20 * s, sp);
                if (_mods.Count == 0)
                    Theme.Label(g, "INSTALLED  (0)", hf, A(Theme.Dim), x, hy, hh, sp);
                else
                {
                    // (2026-12-20) Finding a mod in a long list: a search box (typing anywhere on the page goes to it) and
                    // ALL / ON / OFF / WARNINGS with their counts, where INSTALLED (n) was. BuildModLines keeps the rows that fit.
                    float fw = 190 * s;
                    bool typing = _modFind.Length > 0 || _modFindOn;
                    float fe = Theme.Ease(Hov("modfind", _hover == "modfind" || typing));
                    using (var p = Theme.Para(hx, hy, fw, hh, 6 * s))
                    {
                        using (var b = new SolidBrush(A(White(10 + (int)(8 * fe))))) g.FillPath(b, p);
                        using (var pen = new Pen(A(typing ? Theme.Accent : Theme.Mix(Theme.Line, White(150), fe)), Math.Max(1, s))) g.DrawPath(pen, p);
                    }
                    float gx = hx + 17 * s, gy = hy + hh / 2 - s, gr = 4 * s;
                    using (var pen = new Pen(A(Theme.Muted), Math.Max(1.2f, 1.4f * s)))
                    {
                        g.DrawEllipse(pen, gx - gr, gy - gr, gr * 2, gr * 2);
                        g.DrawLine(pen, gx + gr * 0.75f, gy + gr * 0.75f, gx + gr * 1.8f, gy + gr * 1.8f);
                    }
                    float fx = hx + 32 * s, fmax = fw - 32 * s - 28 * s;
                    if (!typing) Theme.Label(g, UiLocale.Text("Search").ToUpperInvariant(), hf, A(Theme.Dim), fx, hy, hh, sp);
                    else
                    {
                        var ff = FB(13 * s);
                        float fwid = _modFind.Length == 0 ? 0 : g.MeasureString(_modFind, ff).Width;
                        float shown = Math.Min(fwid, fmax);
                        var fc = g.Save();
                        g.SetClip(new RectangleF(fx, hy, fmax, hh), CombineMode.Intersect);
                        Theme.DrawText(g, _modFind, ff, A(Theme.Text), fx - (fwid - shown), hy, fwid + 4 * s, hh, localize: false);   // (a long one shows its end)
                        g.Restore(fc);
                        using var caret = new SolidBrush(A(Theme.Accent));
                        g.FillRectangle(caret, fx + shown + s, hy + 5 * s, Math.Max(1, 1.5f * s), hh - 10 * s);
                    }
                    AddHit("modfind", hx, hy, fw - 28 * s, hh);
                    if (_modFind.Length > 0)
                    {
                        float cxx = hx + fw - 17 * s, cyy = hy + hh / 2, ca = 3.5f * s;
                        float ce = Theme.Ease(Hov("modfind:clear", _hover == "modfind:clear"));
                        using var pen = new Pen(A(Theme.Mix(Theme.Muted, Theme.Text, ce)), Math.Max(1.2f, 1.4f * s));
                        g.DrawLine(pen, cxx - ca, cyy - ca, cxx + ca, cyy + ca);
                        g.DrawLine(pen, cxx - ca, cyy + ca, cxx + ca, cyy - ca);
                        AddHit("modfind:clear", hx + fw - 28 * s, hy, 28 * s, hh);
                    }
                    hx += fw + 22 * s;
                    for (int i = 0; i < ModShowKeys.Length; i++)
                    {
                        if (i == 3 && _modCounts[3] == 0 && _modShow != "warn") continue;   // (no warnings: no tab for them)
                        string id = "modshow:" + ModShowKeys[i];
                        bool on = _modShow == ModShowKeys[i];
                        float te = Theme.Ease(Hov(id, _hover == id));
                        float w1 = Theme.Label(g, UiLocale.Text(ModShowNames[i]).ToUpperInvariant(), FM(11 * s, on), A(on ? Theme.Text : Theme.Mix(Theme.Dim, Theme.Text, te)), hx, hy, hh, sp);
                        float w2 = Theme.Label(g, _modCounts[i].ToString(), hf, A(on ? Theme.Muted : Theme.Dim), hx + w1 + 6 * s, hy, hh, sp);
                        if (on) using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, hx, hy + hh - 2 * s, w1 - sp, Math.Max(1, 2 * s));
                        AddHit(id, hx - 8 * s, hy, w1 + w2 + 22 * s, hh);
                        hx += w1 + w2 + 26 * s;
                    }
                }
                // (the mods folder: a link here, where the ON column's name was - the switches say ON / OFF themselves)
                {
                    float lw = Theme.TextWidth(g, "OPEN FOLDER", hf, sp), lx = x + cw - lw;
                    float lh = Theme.Ease(Hov("act:open", _hover == "act:open"));
                    Theme.Label(g, "OPEN FOLDER", hf, A(Theme.Mix(Theme.Muted, Theme.Text, lh)), lx, hy, hh, sp);
                    AddHit("act:open", lx - 8 * s, hy, lw + 16 * s, hh);
                }
                HLine(g, x, x + cw, top);
                PopFade(g, st);
            }

            if (_mods.Count == 0 && _modLines.Count == 0 && _modsChecked)
            {
                var st = PushReveal(g, 3);
                var path = TextPath("NO MODS YET.", 46 * s);
                var b = path.GetBounds();
                var ps = g.Save();
                g.TranslateTransform(x, top + 34 * s - b.Top);
                using (var pen = new Pen(A(Theme.Dim), Math.Max(1, 1.5f * s))) g.DrawPath(pen, path);
                g.Restore(ps);
                Theme.Label(g, "Find some with Browse mods above. New ones turn on by themselves.", FB(15 * s), A(Theme.Muted), x, top + 34 * s + b.Height + 14 * s, 22 * s);
                PopFade(g, st);
            }
            else if (_modLines.Count == 0 && _mods.Count > 0 && _modsChecked)
            {
                var st = PushReveal(g, 3);
                Theme.Label(g, "No mods match.", FB(15 * s), A(Theme.Muted), x, top + 18 * s, 22 * s);
                PopFade(g, st);
            }

            float yAcc = 0;
            int drawn = 0;
            float listBottom = top + view * s;
            int openPick = -1;
            float openPickX = 0, openPickY = 0, openPickW = 0, openPickH = 0;
            var listClip = g.Save();
            g.SetClip(new RectangleF(0, top, W, Math.Max(1, listBottom - top)), CombineMode.Intersect);
            for (int i = 0; i < _modLines.Count; i++)
            {
                var m = _modLines[i];
                float rowUnscaled = m.RowH;
                float topUnscaled = yAcc - _modScroll;
                yAcc += rowUnscaled;
                if (topUnscaled + rowUnscaled < 0) continue;
                if (topUnscaled > view) break;
                int rowIndex = ModActionCount + i;
                string id = $"modrow:{rowIndex}";
                float ry = top + topUnscaled * s;
                float rowH = rowUnscaled * s;
                bool sel = rowIndex == _sel;
                var st = PushReveal(g, 3 + drawn);
                drawn++;
                string removeId = "modremove:" + i;
                bool over = _hover == id || _hover == removeId || _hover == "modtoggle:" + i || _hover == "modpick:dd:" + i;
                float e = Theme.Ease(Math.Max(Hov(id, over), sel ? 1 : 0));
                RowWash(g, x, ry, cw, rowH, e, sel ? 0.2f : 0.14f);
                if (sel) using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, x, ry, 3 * s, rowH);
                float indent = m.Child ? 36 * s : 0;
                float thumb = m.Child ? 0 : 24 * s;
                float tx = x + 14 * s + indent;   // (2026-12-19) a hovered row no longer slides right
                if (m.Header)
                {
                    float cy = ry + rowH / 2, ca = 5 * s;
                    using var pen = new Pen(A(Theme.Muted), Math.Max(1.4f, 1.6f * s));
                    if (m.Open)
                        g.DrawLines(pen, new[] { new PointF(tx, cy - ca * 0.4f), new PointF(tx + ca, cy + ca * 0.45f), new PointF(tx + ca * 2, cy - ca * 0.4f) });
                    else
                        g.DrawLines(pen, new[] { new PointF(tx, cy - ca), new PointF(tx + ca * 0.8f, cy), new PointF(tx, cy + ca) });
                    tx += 22 * s;
                }
                if (!m.Child)
                {
                    float dw = thumb, dh = thumb;
                    if (!string.IsNullOrEmpty(m.Thumb) && _modThumbs.TryGetValue(m.Thumb, out var pic) && pic.Width > 0 && pic.Height > 0)
                    {
                        float maxW = 56 * s;
                        dh = thumb;
                        dw = dh * pic.Width / (float)pic.Height;
                        if (dw > maxW) { dw = maxW; dh = dw * pic.Height / (float)pic.Width; }
                        g.DrawImage(pic, tx, ry + (rowH - dh) / 2, dw, dh);
                    }
                    else
                    {
                        using var b = new SolidBrush(A(Theme.Bg2));
                        g.FillRectangle(b, tx, ry + (rowH - thumb) / 2, thumb, thumb);
                    }
                    tx += dw + 14 * s;
                }
                // Pick rows: … FILES | COLOR ▾ | ON — dropdown sits just left of the toggle.
                float pickW = m.Pick ? 120 * s : 0;
                // (2026-12-20) the row's own remove, an x left of its switch (and of a colors list): shown on the row the pointer
                // is on and on the picked one, so it is next to the mod it deletes. It asks first, as DEL does.
                float removeW = 28 * s, removeX = (m.Pick ? typeX - pickW - 8 * s : typeX) - removeW - 8 * s;
                float filesRight = removeX - 4 * s;
                // (2026-12-20) one line per mod so a long list fits: name, then category/author and warning chips beside it
                float textW = Math.Max(40 * s, filesRight - tx - 24 * s);
                float limit = tx + textW;
                var titleFont = FB(14 * s, sel);
                float titleW = Math.Min(textW, g.MeasureString(m.Title, titleFont).Width + 6 * s);   // (DrawString's own measure: the typographic one cut names short)
                Theme.DrawText(g, m.Title, titleFont, A(m.Enabled || m.Mixed ? Theme.Text : Theme.Dim), tx, ry, titleW, rowH, localize: false);
                float bx = tx + titleW + 14 * s;
                string meta = !string.IsNullOrEmpty(m.Sub) ? m.Sub : m.Meta;
                if (!string.IsNullOrEmpty(meta) && bx < limit - 40 * s)
                {
                    var mf = FM(11 * s);
                    float mw = Math.Min(limit - bx, Theme.TextWidth(g, meta, mf, 0.08f * s) + 4 * s);
                    var mc = g.Save();
                    g.SetClip(new RectangleF(bx, ry, Math.Max(1, mw), rowH), CombineMode.Intersect);
                    Theme.Label(g, meta, mf, A(Theme.Dim), bx, ry, rowH, 0.08f * s);
                    g.Restore(mc);
                    bx += mw + 10 * s;
                }
                if (m.HasChips)
                {
                    float cy = ry + (rowH - 20 * s) / 2;
                    void Chip(string text, Color bg, Color fg, bool outline = false)
                    {
                        if (bx >= limit - 40 * s) return;
                        bx += Badge(g, text, bx, cy, bg, fg, outline) + 6 * s;
                    }
                    if (m.Online == "unsafe") Chip("NOT ONLINE SAFE", Color.FromArgb(56, 255, 59, 48), Theme.Bad);
                    else if (m.Online == "same") Chip("EVERYONE NEEDS IT", Color.FromArgb(48, 255, 194, 26), Theme.Warn);
                    else if (m.Online == "caution") Chip("CHECK BEFORE ONLINE", Color.FromArgb(48, 255, 194, 26), Theme.Warn);
                    if (m.Code == "waiting") Chip("PLUGIN NOT BUILT", Color.FromArgb(56, 255, 59, 48), Theme.Bad);
                    if (m.Skipped > 0) Chip(m.Skipped + " NOT LOADED", Color.FromArgb(56, 255, 59, 48), Theme.Bad);
                }
                if ((over || sel) && !_modsBusy)
                {
                    float rh = Theme.Ease(Hov(removeId, _hover == removeId));
                    float rcx = removeX + removeW / 2, rcy = ry + rowH / 2, ra = 4.5f * s;
                    using var pen = new Pen(A(Theme.Mix(Theme.Dim, Theme.Bad, rh)), Math.Max(1.4f, 1.6f * s));
                    g.DrawLine(pen, rcx - ra, rcy - ra, rcx + ra, rcy + ra);
                    g.DrawLine(pen, rcx - ra, rcy + ra, rcx + ra, rcy - ra);
                }
                string toggle = m.Mixed ? "MIX" : m.Enabled ? "ON" : "OFF";
                float tw = 64 * s, txx = typeX, tyy = ry + (rowH - 24 * s) / 2;
                if (m.Pick && m.Variants.Length > 0)
                {
                    float ddH = 26 * s, ddX = typeX - pickW - 8 * s, ddY = ry + (rowH - ddH) / 2;
                    string pickKey = "modpick:" + m.GroupKey;
                    bool isOpen = _openDropdownKey == pickKey;
                    string ddId = "modpick:dd:" + i;
                    float fh = Theme.Ease(Hov(ddId, _hover == ddId || isOpen));
                    using (var p = Theme.Para(ddX, ddY, pickW, ddH, 6 * s))
                    {
                        using (var b = new SolidBrush(A(White(14 + (int)(10 * fh))))) g.FillPath(b, p);
                        using (var pen = new Pen(A(isOpen ? Theme.Accent : Theme.Mix(Theme.Line, White(150), fh)), Math.Max(1, s)))
                            g.DrawPath(pen, p);
                    }
                    int ai = Math.Clamp(m.Active, 0, m.Variants.Length - 1);
                    string label = (m.Variants[ai] ?? "").ToUpperInvariant();
                    var ddClip = g.Save();
                    g.SetClip(new RectangleF(ddX + 10 * s, ddY, Math.Max(1, pickW - 36 * s), ddH), CombineMode.Intersect);
                    Theme.Label(g, label, FM(11 * s, true), A(m.Enabled ? Theme.Text : Theme.Muted), ddX + 12 * s, ddY, ddH, 0);
                    g.Restore(ddClip);
                    float chx = ddX + pickW - 18 * s, chy = ddY + ddH / 2, ca = 4 * s, dir = isOpen ? -1 : 1;
                    using (var pen = new Pen(A(isOpen ? Theme.Accent : Theme.Mix(Theme.Muted, Theme.Text, fh)), Math.Max(1.2f, 1.6f * s)))
                        g.DrawLines(pen, new[] { new PointF(chx - ca, chy - ca * 0.5f * dir), new PointF(chx, chy + ca * 0.5f * dir), new PointF(chx + ca, chy - ca * 0.5f * dir) });
                    float ddHitTop = Math.Max(ddY, top), ddHitH = Math.Min(ddY + ddH, listBottom) - ddHitTop;
                    if (ddHitH > 0) AddHit(ddId, ddX, ddHitTop, pickW, ddHitH);
                    if (isOpen) { openPick = i; openPickX = ddX; openPickY = ddY; openPickW = pickW; openPickH = ddH; }
                }
                using (var pth = Theme.Para(txx, tyy, tw, 24 * s, 6 * s))
                {
                    if (m.Enabled) using (var b = new SolidBrush(A(Theme.Text))) g.FillPath(b, pth);
                    using (var pen = new Pen(A(m.Enabled ? Theme.Text : Theme.Line), Math.Max(1, s))) g.DrawPath(pen, pth);
                }
                Theme.Label(g, toggle, FM(11 * s, true), A(m.Enabled ? Theme.Bg : Theme.Muted), txx, tyy, 24 * s, 0, StringAlignment.Center, tw);
                HLine(g, x, x + cw, ry + rowH);
                float hitTop = Math.Max(ry, top), hitH = Math.Min(ry + rowH, listBottom) - hitTop;
                if (hitH > 0)
                {
                    AddHit(id, x, hitTop, Math.Max(8 * s, removeX - x), hitH);
                    if (m.Header) AddHit("modopen:" + i, x, hitTop, removeX - x, hitH);
                    if (!_modsBusy) AddHit(removeId, removeX, hitTop, removeW + 4 * s, hitH);
                    float toggleTop = Math.Max(tyy, top), toggleH = Math.Min(tyy + 24 * s, listBottom) - toggleTop;
                    if (toggleH > 0) AddHit("modtoggle:" + i, txx, toggleTop, tw + 8 * s, toggleH);
                }
                PopFade(g, st);
            }
            g.Restore(listClip);

            if (openPick >= 0 && openPick < _modLines.Count)
                PaintModPickDropdown(g, H, _modLines[openPick], openPickX, openPickY, openPickW, openPickH);

            if (maxScroll > 0)
            {
                float trackX = x + cw + 16 * s;
                float trackH = view * s;
                float thumbH = Math.Max(28 * s, trackH * trackH / Math.Max(trackH, content * s));
                float thumbY = top + (trackH - thumbH) * _modScroll / maxScroll;
                _modTrackTop = top;
                _modTrackH = trackH;
                _modThumbH = thumbH;
                _modMaxScroll = maxScroll;
                using (var b = new SolidBrush(White(28))) g.FillRectangle(b, trackX, top, 3 * s, trackH);
                using (var b = new SolidBrush(Theme.Accent)) g.FillRectangle(b, trackX, thumbY, 3 * s, thumbH);
                AddHit("modscroll", trackX - 10 * s, top, 24 * s, trackH);
            }
            else
                _modMaxScroll = 0;

        }

        void PaintSetupPrompt(Graphics g, int W, int H)
        {
            float s = _s, e = Theme.Ease(Clamp01((float)(Now - _promptAt) / 0.4f));
            using (var b = new SolidBrush(Color.FromArgb((int)(200 * e), 5, 5, 5))) g.FillRectangle(b, 0, 0, W, H);

            var st = PushFade(g, e, 24 * s);
            string body = "No mods yet. Set up modding first? It installs Skyline and ARCropolis, which all mods need.";
            float mw = 540 * s, bodyH = BodyHeight(g, body, FB(15 * s), mw);
            float mh = PromptHeight(bodyH, H), mx = (W - mw) / 2, my = (H - mh) / 2;
            using (var p = Theme.CutCorners(mx, my, mw, mh, 30 * s))
            {
                using (var b = new SolidBrush(A(Theme.Bg2))) g.FillPath(b, p);
                using (var pen = new Pen(A(Theme.Line), Math.Max(1, s))) g.DrawPath(pen, p);
                var cs = g.Save();
                g.SetClip(p, CombineMode.Intersect);
                using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, mx, my, mw, 4 * s);
                g.Restore(cs);
            }
            float pad = 32 * s;
            Theme.Label(g, "NO MODS INSTALLED", FD(32 * s), A(Theme.Text), mx + pad, my + 34 * s, 30 * s, 0.32f * s);
            Theme.DrawWrapped(g, body, FB(15 * s), A(Theme.Muted), mx + pad, my + 84 * s, mw - pad * 2, bodyH + 4 * s);

            float bh = 46 * s, by = my + mh - bh - 28 * s;
            float w1 = 210 * s, w2 = 150 * s;
            float x1 = mx + mw - pad - w1, x2 = x1 - 12 * s - w2;
            Theme.ButtonAnimated(g, "CANCEL", x2, by, w2, bh, s, false, Hov("setup_prompt:cancel", _hover == "setup_prompt:cancel"), true, 13 * s, _alpha, press: Press("setup_prompt:cancel"));
            AddHit("setup_prompt:cancel", x2, by, w2, bh);
            Theme.ButtonAnimated(g, "SET UP MODDING", x1, by, w1, bh, s, true, Hov("setup_prompt:setup", _hover == "setup_prompt:setup"), true, 13 * s, _alpha, press: Press("setup_prompt:setup"));
            AddHit("setup_prompt:setup", x1, by, w1, bh);
            PopFade(g, st);
        }

        void PaintShaderPrompt(Graphics g, int W, int H)
        {
            float s = _s, e = Theme.Ease(Clamp01((float)(Now - _shaderPromptAt) / 0.4f));
            using (var b = new SolidBrush(Color.FromArgb((int)(200 * e), 5, 5, 5))) g.FillRectangle(b, 0, 0, W, H);
            AddHit("shader_prompt:block", 0, 0, W, H);

            var st = PushFade(g, e, 24 * s);
            string body = "Shaders aren't done yet, so effects can stutter the first time they show up. Pick how hard this PC works on them. You can play while they compile.";
            float mw = 760 * s, bodyH = BodyHeight(g, body, FB(15 * s), mw);
            float mh = PromptHeight(bodyH, H), mx = (W - mw) / 2, my = (H - mh) / 2;
            using (var p = Theme.CutCorners(mx, my, mw, mh, 30 * s))
            {
                using (var b = new SolidBrush(A(Theme.Bg2))) g.FillPath(b, p);
                using (var pen = new Pen(A(Theme.Line), Math.Max(1, s))) g.DrawPath(pen, p);
                var cs = g.Save();
                g.SetClip(p, CombineMode.Intersect);
                using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, mx, my, mw, 4 * s);
                g.Restore(cs);
            }
            float pad = 32 * s;
            Theme.Label(g, "FINISH SHADERS", FD(32 * s), A(Theme.Text), mx + pad, my + 34 * s, 30 * s, 0.32f * s);
            Theme.DrawWrapped(g, body, FB(15 * s), A(Theme.Muted), mx + pad, my + 84 * s, mw - pad * 2, bodyH + 4 * s);

            float bh = 46 * s, by = my + mh - bh - 28 * s, gap = 10 * s;
            float wLater = 120 * s, wPri = 140 * s;
            float xHigh = mx + mw - pad - wPri;
            float xMed = xHigh - gap - wPri;
            float xLow = xMed - gap - wPri;
            float xLater = xLow - gap - wLater;
            Theme.ButtonAnimated(g, "LATER", xLater, by, wLater, bh, s, false, Hov("shader_prompt:later", _hover == "shader_prompt:later"), true, 13 * s, _alpha, press: Press("shader_prompt:later"));
            AddHit("shader_prompt:later", xLater, by, wLater, bh);
            Theme.ButtonAnimated(g, "LOW", xLow, by, wPri, bh, s, false, Hov("shader_prompt:low", _hover == "shader_prompt:low"), true, 13 * s, _alpha, press: Press("shader_prompt:low"));
            AddHit("shader_prompt:low", xLow, by, wPri, bh);
            Theme.ButtonAnimated(g, "MEDIUM", xMed, by, wPri, bh, s, false, Hov("shader_prompt:medium", _hover == "shader_prompt:medium"), true, 13 * s, _alpha, press: Press("shader_prompt:medium"));
            AddHit("shader_prompt:medium", xMed, by, wPri, bh);
            Theme.ButtonAnimated(g, "HIGH", xHigh, by, wPri, bh, s, true, Hov("shader_prompt:high", _hover == "shader_prompt:high"), true, 13 * s, _alpha, press: Press("shader_prompt:high"));
            AddHit("shader_prompt:high", xHigh, by, wPri, bh);
            PopFade(g, st);
        }

        void PaintPluginPrompt(Graphics g, int W, int H)
        {
            float s = _s, e = Theme.Ease(Clamp01((float)(Now - _pluginPromptAt) / 0.4f));
            using (var b = new SolidBrush(Color.FromArgb((int)(200 * e), 5, 5, 5))) g.FillRectangle(b, 0, 0, W, H);
            AddHit("plugin_prompt:block", 0, 0, W, H);

            var st = PushFade(g, e, 24 * s);
            float mw = 640 * s, bodyH = BodyHeight(g, _pluginPromptText, FB(15 * s), mw);
            float mh = PromptHeight(bodyH, H), mx = (W - mw) / 2, my = (H - mh) / 2;
            using (var p = Theme.CutCorners(mx, my, mw, mh, 30 * s))
            {
                using (var b = new SolidBrush(A(Theme.Bg2))) g.FillPath(b, p);
                using (var pen = new Pen(A(Theme.Line), Math.Max(1, s))) g.DrawPath(pen, p);
                var cs = g.Save();
                g.SetClip(p, CombineMode.Intersect);
                using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, mx, my, mw, 4 * s);
                g.Restore(cs);
            }
            float pad = 32 * s;
            bool refresh = _pluginPromptKind == "refresh";
            Theme.Label(g, refresh ? "REFRESH PLUGIN" : "UPDATE PLUGINS", FD(32 * s), A(Theme.Text), mx + pad, my + 34 * s, 30 * s, 0.32f * s);
            Theme.DrawWrapped(g, _pluginPromptText, FB(15 * s), A(Theme.Muted), mx + pad, my + 84 * s, mw - pad * 2, bodyH + 4 * s);

            float bh = 46 * s, by = my + mh - bh - 28 * s, gap = 12 * s;
            float wBuild = 230 * s, wPlay = 160 * s, wCancel = 120 * s;
            float xBuild = mx + mw - pad - wBuild;
            float xPlay = xBuild - gap - wPlay;
            float xCancel = xPlay - gap - wCancel;
            Theme.ButtonAnimated(g, "CANCEL", xCancel, by, wCancel, bh, s, false, Hov("plugin_prompt:cancel", _hover == "plugin_prompt:cancel"), true, 13 * s, _alpha, press: Press("plugin_prompt:cancel"));
            AddHit("plugin_prompt:cancel", xCancel, by, wCancel, bh);
            Theme.ButtonAnimated(g, "PLAY ANYWAY", xPlay, by, wPlay, bh, s, false, Hov("plugin_prompt:play", _hover == "plugin_prompt:play"), true, 13 * s, _alpha, press: Press("plugin_prompt:play"));
            AddHit("plugin_prompt:play", xPlay, by, wPlay, bh);
            Theme.ButtonAnimated(g, refresh ? "REFRESH PLUGIN" : "UPDATE PLUGINS", xBuild, by, wBuild, bh, s, true, Hov("plugin_prompt:build", _hover == "plugin_prompt:build"), true, 13 * s, _alpha, press: Press("plugin_prompt:build"));
            AddHit("plugin_prompt:build", xBuild, by, wBuild, bh);
            PopFade(g, st);
        }

        // ---------------------------------------------------------------------------
        // Mods browser (WebView2 marketplace below the heading)
        void PaintModsBrowser(Graphics g, int W, int H)
        {
            float s = _s, x = Gutter * s;
            PaintSectionHead(g, "03 / MODS", "BROWSE MODS");
            {
                var st = PushFade(g, Up((float)(Now - _viewAt), 0.4f), 16 * s);
                Theme.Label(g, "POWERED BY GAMEBANANA", FM(12 * s), A(Theme.Dim), 0, SectionTitleTop * s + 14 * s, 20 * s, 12 * s * 0.16f, StringAlignment.Far, W - x);
                PopFade(g, st);
            }

            if (_marketplaceWebView != null)
            {
                int y = (int)Math.Round(ContentTop * s - 8 * s);
                int height = H - y - (int)Math.Round(StatusH * s) - 1;
                // (inset by the resize band: the page would take the edge's mouse otherwise)
                int grip = ResizeGrip;
                var bounds = new Rectangle(grip, y, Math.Max(1, W - 2 * grip), Math.Max(1, height));
                if (_marketplaceWebView.Bounds != bounds) _marketplaceWebView.Bounds = bounds;
                if (!_marketplaceWebView.Visible) _marketplaceWebView.Visible = true;
                _marketplaceWebView.BringToFront();

                // The page owns everything below the heading; keep only the header's hit regions.
                _hits.RemoveAll(h => h.Id != "close" && h.Id != "min" && h.Id != "brand" && !h.Id.StartsWith("nav:"));
            }
            else if (!string.IsNullOrEmpty(_marketplaceError))
            {
                Theme.DrawText(g, _marketplaceError, FB(15 * s), Theme.Bad, x, H / 2 - 40 * s, W - 2 * x, 90 * s,
                    StringAlignment.Center, StringAlignment.Center);
            }
        }

        // ---------------------------------------------------------------------------
        // Setup modding
        void PaintSetupModding(Graphics g, int W, int H)
        {
            float s = _s, x = Gutter * s, cw = W - 2 * x;
            PaintSectionHead(g, "03 / MODS", "PLUGINS");

            {
                var st = PushReveal(g, 0);
                Theme.DrawWrapped(g, "Plugins that some movesets and new fighters need.",
                    FB(16 * s), A(Theme.Muted), x, ContentTop * s - 4 * s, cw, 52 * s);
                PopFade(g, st);
            }

            var items = _stdPlugins.Where(p => p.Status == "runs").ToArray();
            float listY = ContentTop * s + 62 * s, rowH = 40 * s;
            {
                var st = PushReveal(g, 1);
                HLine(g, x, x + cw, listY);
                for (int i = 0; i < items.Length; i++)
                {
                    float ry = listY + i * rowH;
                    string label = items[i].Name.Replace(".nro", "") + "   " + items[i].Version;
                    bool custom = items[i].Source == "custom";
                    if (custom) Badge(g, "CUSTOM", x, ry + (rowH - 20 * s) / 2, Color.FromArgb(255, 34, 197, 94), Theme.Bg);
                    else if (items[i].Fetched) Badge(g, "FETCHED", x, ry + (rowH - 20 * s) / 2, Theme.Text, Theme.Bg);
                    else Badge(g, "MISSING", x, ry + (rowH - 20 * s) / 2, Color.Empty, Theme.Muted, outline: true);
                    Theme.Label(g, label, FB(15 * s), A(items[i].Fetched || custom ? Theme.Text : Theme.Muted), x + 104 * s, ry, rowH);
                    HLine(g, x, x + cw, ry + rowH);
                }
                PopFade(g, st);
            }

            float barY = listY + items.Length * rowH + 34 * s;
            {
                var st = PushReveal(g, 2);
                var f = FM(12 * s);
                Theme.Label(g, string.IsNullOrEmpty(_setupStep) ? "PROGRESS" : _setupStep.ToUpperInvariant(), f, A(Theme.Muted), x, barY - 24 * s, 18 * s, 1.4f * s);
                Theme.Label(g, $"{_setupProgress}%", FM(12 * s, true), A(Theme.Text), 0, barY - 24 * s, 18 * s, 1.4f * s, StringAlignment.Far, x + cw);
                DrawBar(g, x, barY, cw, 8 * s, _setupProgress / 100f, Theme.Accent);
                PopFade(g, st);
            }

            float logY = barY + 26 * s, logH = H - 124 * s - logY;
            if (logH > 30 * s)
            {
                var st = PushReveal(g, 3);
                using (var b = new SolidBrush(A(Theme.Bg2))) g.FillRectangle(b, x, logY, cw, logH);
                using (var pen = new Pen(A(Theme.Line), Math.Max(1, s))) g.DrawRectangle(pen, x, logY, cw, logH);
                float lh = 16 * s;
                var lines = _setupLog.Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
                int n = Math.Max(0, (int)((logH - 20 * s) / lh));
                var shown = lines.Skip(Math.Max(0, lines.Length - n)).ToArray();
                if (shown.Length == 0)
                    Theme.Label(g, "THE LOG SHOWS UP HERE.", FM(11.5f * s), A(Theme.Dim), x + 14 * s, logY + 10 * s, lh, 1.2f * s);
                for (int i = 0; i < shown.Length; i++)
                    Theme.DrawText(g, shown[i], FM(11.5f * s), A(Theme.Dim), x + 14 * s, logY + 10 * s + i * lh, cw - 28 * s, lh);
                PopFade(g, st);
            }

            {
                var st = PushReveal(g, 4);
                float bx = x, by = H - 104 * s, bh = 46 * s;
                var f = FB(13 * s, true);
                string a = "DOWNLOAD MISSING", b = "DOWNLOAD AGAIN", cbtn = "ADD PLUGINS", d = "REBUILD PLUGINS";
                float wa = Theme.TextWidth(g, a, f, 1.3f * s) + 52 * s;
                float wb = Theme.TextWidth(g, b, f, 1.3f * s) + 52 * s;
                float wc = Theme.TextWidth(g, cbtn, f, 1.3f * s) + 52 * s;
                float wd = Theme.TextWidth(g, d, f, 1.3f * s) + 52 * s;
                bool busy = _setupModding;
                Theme.ButtonAnimated(g, a, bx, by, wa, bh, s, true, Hov("setup_start", _hover == "setup_start"), !busy, 13 * s, _alpha, press: Press("setup_start"));
                if (!busy) AddHit("setup_start", bx, by, wa, bh);
                Theme.ButtonAnimated(g, b, bx + wa + 12 * s, by, wb, bh, s, false, Hov("setup_again", _hover == "setup_again"), !busy, 13 * s, _alpha, press: Press("setup_again"));
                if (!busy) AddHit("setup_again", bx + wa + 12 * s, by, wb, bh);
                float xc = bx + wa + 12 * s + wb + 12 * s;
                Theme.ButtonAnimated(g, cbtn, xc, by, wc, bh, s, false, Hov("setup_add", _hover == "setup_add"), !busy, 13 * s, _alpha, press: Press("setup_add"));
                if (!busy) AddHit("setup_add", xc, by, wc, bh);
                // (2026-12-20: from under the Mods list; it rebuilds the plugins that mods bring. Left out when the window is too narrow for it)
                float xd = xc + wc + 12 * s;
                bool canRebuild = !busy && !Busy;
                if (xd + wd <= x + cw)
                {
                    Theme.ButtonAnimated(g, d, xd, by, wd, bh, s, false, Hov("act:rebuild", canRebuild && _hover == "act:rebuild"), canRebuild, 13 * s, _alpha, press: Press("act:rebuild"));
                    if (canRebuild) AddHit("act:rebuild", xd, by, wd, bh);
                }
                PopFade(g, st);
            }
        }

        // .bar: a slanted track with a fill
        void DrawBar(Graphics g, float x, float y, float w, float h, float frac, Color fill)
        {
            using (var p = Theme.Para(x, y, w, h, h * 0.5f))
            using (var b = new SolidBrush(A(White(26))))
                g.FillPath(b, p);
            frac = Clamp01(frac);
            if (frac <= 0) return;
            using (var p = Theme.Para(x, y, Math.Max(h, w * frac), h, h * 0.5f))
            using (var b = new SolidBrush(A(fill)))
                g.FillPath(b, p);
        }

        // ---------------------------------------------------------------------------
        // Settings
        void ScrollSettings(float to)
        {
            float next = Math.Clamp(to, 0, Math.Max(0, _settingsMaxScroll));
            if (Math.Abs(next - _settingsScroll) < 0.5f) return;
            CommitEdit();
            _openDropdownKey = null;
            _dropdownHoverIndex = -1;
            _settingsScroll = next;
            Invalidate();
        }

        void EnsureSettingsVisible()
        {
            if (_rowTop == null || _sel < 0 || _sel >= _rowTop.Length || _settingsViewH <= 0) return;
            float top = _rowTop[_sel] - (_sel < _rowHeadH.Length ? _rowHeadH[_sel] : 0);   // (a section's first row brings its heading into view with it)
            float bottom = _rowTop[_sel] + _settingsRowH;
            if (top < _settingsScroll) ScrollSettings(top);
            else if (bottom > _settingsScroll + _settingsViewH) ScrollSettings(bottom - _settingsViewH);
        }

        float _settingsScrollScale;   // (the scale _settingsScroll was measured at)
        void PaintSettings(Graphics g, int W, int H)
        {
            float s = _s, x = Gutter * s, cw = W - 2 * x;
            PaintSectionHead(g, "05 / SETTINGS", "SETTINGS");
            // (the rows grow and shrink with the window: a resize keeps the list where it was, and its scroll bar with it)
            if (_settingsScrollScale > 0 && _settingsScrollScale != s) _settingsScroll *= s / _settingsScrollScale;
            _settingsScrollScale = s;

            var vis = GetVisibleSettings();
            float headerH = 34 * s, rowH = 60 * s;   // (was 74: the help line under the name is a tooltip now, PaintSettingTip)
            _settingsRowH = rowH;
            int tab = _settingsTabs.Length == 0 ? 0 : Math.Clamp(_settingsTab, 0, _settingsTabs.Length - 1);
            _settingsTab = tab;
            int pageStart = SectionStart(tab);
            int pageCount = tab < _settingsTabs.Length ? _settingsTabs[tab].SettingKeys.Count(SettingVisible) : 0;
            if (pageCount > 0 && (_sel < pageStart || _sel >= pageStart + pageCount)) _sel = pageStart;

            Font valueFont = FM(13 * s);
            float valueSpacing = 13 * s * 0.06f;
            float longestValue = 0;
            foreach (var set in _settings.Where(x => IsArenaKey(x.Key) == IsArenaTab(tab)))   // (SSBU Arena's long choices size its own tab only)
            {
                if (set.Labels == null) continue;
                for (int vi = 0; vi < set.Labels.Length; vi++)
                {
                    string lab = set.Labels[vi];
                    if (string.IsNullOrEmpty(lab)) continue;
                    longestValue = Math.Max(longestValue, Theme.TextWidth(g, set.Text ? lab : lab.ToUpperInvariant(), valueFont, valueSpacing));
                }
            }
            // (the lists take at most 36% of the width, so the help text keeps the rest: one very long choice - the
            // renderer's Auto - used to push every list out to the help column's edge; an open list still shows it whole)
            float ctlW = Math.Clamp(longestValue + 72 * s, 260 * s, Math.Max(260 * s, Math.Min(cw - 340 * s, cw * 0.36f)));
            // (2026-12-19) A window narrower than 16:9 (Windows Snap's halves): the scale comes from the height, so a long name
            // ran under its control. The controls give up width, down to 42% of the list, until the longest name fits beside
            // them; at 16:9 every name fits and nothing moves. A name that still does not fit shrinks, then takes two lines
            // (FitName). (Same in OpenSmash.Avalonia's DetailsArtwork.cs.)
            Font nameFont = FD(24 * s);
            float nameSpacing = 0.24f * s, nameGap = 16 * s, longestName = 0;
            foreach (var set in _settings.Where(x => IsArenaKey(x.Key) == IsArenaTab(tab)))
                if (!string.IsNullOrEmpty(set.Label)) longestName = Math.Max(longestName, Theme.TextWidth(g, set.Label.ToUpperInvariant(), nameFont, nameSpacing));
            if (cw - 16 * s - nameGap - ctlW < longestName)
                ctlW = Math.Max(Math.Min(ctlW, cw * 0.42f), cw - 16 * s - nameGap - longestName);
            float ctlX = x + cw - ctlW, ctlH = 40 * s;

            var rowTops = new float[vis.Length];
            var rowHeads = new string[vis.Length];   // (the section heading over a row, null: none)
            var rowHeadH = new float[vis.Length];
            float headH = 44 * s;
            if (tab < _settingsTabs.Length && !IsArenaTab(tab)) headerH = 0;   // (no red header over the rows: it only repeated the tab's name; SSBU Arena's tabs keep the line for their note)
            float content = headerH;
            int cursor = pageStart;
            if (tab < _settingsTabs.Length)
            {
                // (a section's name over its first listed row - SettingCatalog.Headings: the rows a choice hides - Online
                // mode's - take their heading with them only when the whole section is hidden)
                string[] heads = SettingCatalog.Headings(vis.Skip(pageStart).Take(pageCount).Select(v => v.Key).ToArray());
                foreach (var key in _settingsTabs[tab].SettingKeys)
                {
                    if (cursor >= vis.Length || vis[cursor].Key != key) continue;
                    if (cursor - pageStart < heads.Length && heads[cursor - pageStart] != "")
                    {
                        rowHeads[cursor] = heads[cursor - pageStart];
                        rowHeadH[cursor] = content == headerH ? headH - 8 * s : headH;   // (the first sits closer to the tab strip)
                        content += rowHeadH[cursor];
                    }
                    rowTops[cursor] = content;
                    content += rowH;
                    cursor++;
                }
            }
            content += 12 * s;
            _sectionTop = new[] { 0f };
            _rowTop = rowTops;
            _rowHeadH = rowHeadH;

            float listTop = ContentTop * s + 52 * s + SettingsSubRowH(tab);   // (a group's own row under the strip)
            float listBottom = H - StatusH * s - 8 * s;
            float viewH = Math.Max(rowH, listBottom - listTop);
            _settingsViewTop = listTop;
            _settingsViewH = viewH;
            _settingsMaxScroll = Math.Max(0, content - viewH);
            if (_settingsScroll > _settingsMaxScroll) _settingsScroll = _settingsMaxScroll;

            int active = tab;

            PaintSettingsTabStrip(g, x, cw, active);   // (LauncherForm.SettingsTabs.cs)

            if (tab < _settingsTabs.Length && string.Equals(_settingsTabs[tab].Name, "Storage", StringComparison.OrdinalIgnoreCase))
            {
                _settingsMaxScroll = 0;
                _settingsScroll = 0;
                if (_storageText.Length == 0 && !_storageBusy) _ = StorageStatusAsync();
                PaintStorageSettings(g, W, H, x, cw, listTop, viewH);
                return;
            }
            if (tab < _settingsTabs.Length && _settingsTabs[tab].Name == "DLC")
            {
                _settingsMaxScroll = 0;
                _settingsScroll = 0;
                PaintDlcSettings(g, W, H, x, cw, listTop, viewH);   // (LauncherForm.Dlc.cs)
                return;
            }
            if (tab < _settingsTabs.Length && string.Equals(_settingsTabs[tab].Name, "Update", StringComparison.OrdinalIgnoreCase))
            {
                _settingsMaxScroll = 0;
                _settingsScroll = 0;
                PaintUpdateSettings(g, W, H, x, cw, listTop, viewH);
                return;
            }

            // (Settings > SSBU Arena: nothing to read since 2026-12-20; its rows open SSBU Arena's own settings window)

            _volTrackValid = false;
            var clip = g.Save();
            g.SetClip(new RectangleF(x - 8 * s, listTop, cw + 36 * s, viewH));
            if (pageStart >= rowHeads.Length || rowHeads[pageStart] == null) HLine(g, x, x + cw, listTop + (0 - _settingsScroll));   // (a heading draws the line under itself)
            int openIdx = -1, tipIdx = -1;
            float tipE = 0;
            cursor = pageStart;
            if (tab < _settingsTabs.Length)
            {
                float hy = listTop + (0 - _settingsScroll);
                string name = _settingsTabs[tab].Name.ToUpperInvariant();
                Font hf = FM(12 * s);
                if (headerH > 0)
                {
                    Theme.Label(g, name, hf, A(Theme.Accent), x, hy, headerH, 12 * s * 0.16f);
                    float rule = x + Theme.TextWidth(g, name, hf, 12 * s * 0.16f) + 14 * s;
                    if (rule < x + cw) HLine(g, rule, x + cw, hy + headerH / 2);
                }
                if (IsArenaTab(tab)) PaintArenaTabNote(g, x, hy, cw, headerH);   // (LauncherForm.ArenaSettings.cs)
                foreach (var key in _settingsTabs[tab].SettingKeys)
                {
                    if (cursor >= vis.Length || vis[cursor].Key != key) continue;
                    var set = vis[cursor];
                    int idx = Array.IndexOf(_settings, set);
                    int i = cursor;
                    cursor++;
                    string id = $"set:{idx}";
                    bool isOpen = _openDropdownKey == set.Key;
                    if (isOpen) openIdx = i;
                    bool enabled = SettingOn(set);
                    bool on = enabled && (_hover == id || _hover == id + ":dd" || isOpen || (_keys && _sel == i));
                    float e = Theme.Ease(Hov(id, on));
                    float ry = listTop + (rowTops[i] - _settingsScroll), rh = rowH;
                    bool inView = ry + rh > listTop && ry < listTop + viewH;
                    if (on && inView && _openDropdownKey == null) { tipIdx = i; tipE = e; }
                    var st = PushReveal(g, i + 1);

                    if (rowHeads[i] != null)
                    {   // (small and muted, in the list's own value font: a label for the rows under it, not a title; no hit, no highlight)
                        Font headFont = FM(12 * s);
                        Theme.Label(g, rowHeads[i].ToUpperInvariant(), headFont, A(Theme.Muted), x + 16 * s, ry - 30 * s, 30 * s, 12 * s * 0.16f);
                        HLine(g, x, x + cw, ry);
                    }
                    RowWash(g, x, ry, cw, rh, e);

                    float lx = x + 16 * s;   // (no row numbers: the name starts just past the hover bar, and a hovered row does not slide)
                    var (names, nf, nsp, _) = FitName(g, set.Label.ToUpperInvariant(), nameFont, nameSpacing, ctlX - nameGap - lx);
                    float nh = 22 * s * nf.Size / nameFont.Size, nLead = 6 * s, ny = ry + (rh - names.Length * nh - (names.Length - 1) * nLead) / 2;
                    for (int li = 0; li < names.Length; li++)
                        Theme.Label(g, names[li], nf, A(enabled ? Theme.Text : Theme.Dim), lx, ny + li * (nh + nLead), nh, nsp);

                    float cy = ry + (rh - ctlH) / 2;
                    string val = ShownValue(set);
                    if (set.Text && inView)
                        _editRects[set.Key] = new Rectangle((int)ctlX, (int)cy, (int)ctlW, (int)ctlH);
                    if (set.Slider)
                    {
                        if (inView) PaintVolume(g, ctlX, cy, ctlW, ctlH);
                    }
                    else if (set.Button)
                    {   // (Remap controller, controllers.ini: they act on a click, so a button, not a list with one choice)
                        Theme.ButtonAnimated(g, val.ToUpperInvariant(), ctlX, cy, ctlW, ctlH, s, false,
                            Hov(id + ":dd", enabled && _hover == id + ":dd"), enabled, 13 * s, _alpha, press: Press(id + ":dd"));
                    }
                    else if (set.Check)
                    {   // (a checkbox - Settings > Mods > HDR: LauncherForm.Hdr.cs - the box at the right, its state beside it)
                        bool ticked = _iniValues.GetValueOrDefault(set.Key, "off") == "on";
                        float fh = Hov(id + ":dd", enabled && _hover == id + ":dd");
                        float box = 24 * s, bx = ctlX + ctlW - box - 16 * s, by = cy + (ctlH - box) / 2;
                        using (var p = Theme.Para(bx, by, box, box, 5 * s))
                        {
                            using (var b = new SolidBrush(A(ticked ? Theme.Accent : White(14 + (int)(14 * fh))))) g.FillPath(b, p);
                            using (var pen = new Pen(A(ticked ? Theme.Accent : !enabled ? Theme.Dim : Theme.Mix(Theme.Line, White(170), fh)), Math.Max(1, 1.4f * s))) g.DrawPath(pen, p);
                        }
                        if (ticked)
                            using (var pen = new Pen(A(Theme.Bg), Math.Max(1.6f, 2.4f * s)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                                g.DrawLines(pen, new[] { new PointF(bx + box * 0.24f, by + box * 0.52f), new PointF(bx + box * 0.43f, by + box * 0.72f), new PointF(bx + box * 0.78f, by + box * 0.3f) });
                        string state = !enabled ? "SETTING UP" : ticked ? "ON" : "OFF";
                        float tw = Theme.TextWidth(g, state, valueFont, valueSpacing);
                        Theme.Label(g, state, valueFont, A(!enabled ? Theme.Dim : ticked ? Theme.Text : Theme.Muted), bx - 14 * s - tw, cy, ctlH, valueSpacing);
                    }
                    else
                    {
                        float fh = Hov(id + ":dd", enabled && (_hover == id + ":dd" || isOpen));
                        using (var p = Theme.Para(ctlX, cy, ctlW, ctlH, 8 * s))
                        {
                            using (var b = new SolidBrush(A(White(14 + (int)(10 * fh))))) g.FillPath(b, p);
                            bool editingBox = set.Text && _editingKey == set.Key;
                        using (var pen = new Pen(A(isOpen || editingBox ? Theme.Accent : Theme.Mix(Theme.Line, White(150), fh)), Math.Max(1, s))) g.DrawPath(pen, p);
                        }
                        bool editing = set.Text && _editingKey == set.Key;
                        bool hint = set.Text && string.IsNullOrEmpty(_iniValues.GetValueOrDefault(set.Key, ""));
                        if (!editing)
                        {
                            var valueClip = g.Save();
                            g.SetClip(new RectangleF(ctlX + 14 * s, cy, Math.Max(1, ctlW - (set.Text ? 28 * s : 52 * s)), ctlH), CombineMode.Intersect);
                            Theme.Label(g, FitValue(g, set.Text ? val : val.ToUpperInvariant(), valueFont, valueSpacing, ctlW - (set.Text ? 34 * s : 58 * s)), valueFont, A(!enabled ? Theme.Dim : hint ? Theme.Muted : Theme.Text), ctlX + 20 * s, cy, ctlH, valueSpacing);
                            g.Restore(valueClip);
                        }
                        if (set.Switch)
                        {   // (an On / Off row: a switch, flipped by a click, instead of a list of two)
                            // (the knob sits on the saved value even when the row is dimmed - an ON beside an Off-looking switch read wrong - and only the colour fades)
                            PaintSwitchKnob(g, ctlX, cy, ctlW, ctlH, _iniValues.GetValueOrDefault(set.Key, set.Values[0]) == set.Values[0], fh, enabled);
                        }
                        else if (!set.Text && !ArenaButtonRow(set))   // (buttons, not lists: no arrow)
                        {
                            float chx = ctlX + ctlW - 32 * s, chy = cy + ctlH / 2, ca = 4.5f * s, dir = isOpen ? -1 : 1;
                            using (var pen = new Pen(A(isOpen ? Theme.Accent : Theme.Mix(Theme.Muted, Theme.Text, fh)), Math.Max(1.2f, 1.6f * s)))
                                g.DrawLines(pen, new[] { new PointF(chx - ca, chy - ca * 0.5f * dir), new PointF(chx, chy + ca * 0.5f * dir), new PointF(chx + ca, chy - ca * 0.5f * dir) });
                        }
                    }
                    if (enabled && inView)
                    {
                        AddHit(id, x, Math.Max(ry, listTop), cw, Math.Min(ry + rh, listTop + viewH) - Math.Max(ry, listTop));
                        // (a control half under the list's bottom edge: only its visible part, not the status bar under it)
                        float hitY = Math.Max(cy, listTop), hitH = Math.Min(cy + ctlH, listTop + viewH) - hitY;
                        if (hitH > 0) AddHit(set.Slider ? "vol:" + set.Key : id + ":dd", ctlX, hitY, ctlW, hitH);
                    }
                    HLine(g, x, x + cw, ry + rh);
                    PopFade(g, st);
                }
            }
            g.Restore(clip);

            if (_settingsMaxScroll > 0)
            {
                float trackX = x + cw + 16 * s;
                float thumbH = Math.Max(28 * s, viewH * viewH / content);
                float thumbY = listTop + (viewH - thumbH) * (_settingsScroll / _settingsMaxScroll);
                _settingsTrackTop = listTop;
                _settingsTrackH = viewH;
                _settingsThumbH = thumbH;
                using (var b = new SolidBrush(White(28))) g.FillRectangle(b, trackX, listTop, 3 * s, viewH);
                using (var b = new SolidBrush(Theme.Accent)) g.FillRectangle(b, trackX, thumbY, 3 * s, thumbH);
                AddHit("setscroll", trackX - 10 * s, listTop, 24 * s, viewH);
            }

            if (_editingKey != null && _settingEdit != null && _settingEdit.Visible && _editRects.TryGetValue(_editingKey, out var editAt))
                FitSettingEdit(editAt);

            if (tipIdx >= 0)
                PaintSettingTip(g, SettingHelp(vis[tipIdx]), x + 16 * s, FitName(g, vis[tipIdx].Label.ToUpperInvariant(), nameFont, nameSpacing, ctlX - nameGap - x - 16 * s).Width,
                    ctlX - 24 * s, listTop + (rowTops[tipIdx] - _settingsScroll), rowH, listTop + viewH, tipE, x + cw);

            if (openIdx >= 0)
            {
                float ry = listTop + (rowTops[openIdx] - _settingsScroll);
                PaintDropdown(g, H, vis[openIdx], Array.IndexOf(_settings, vis[openIdx]), ctlX, ry + (rowH - ctlH) / 2, ctlW, ctlH);
            }
        }
        void PaintNewModsPrompt(Graphics g, int W, int H)
        {
            float s = _s, e = Theme.Ease(Clamp01((float)(Now - _newModsPromptAt) / 0.4f));
            using (var b = new SolidBrush(Color.FromArgb((int)(200 * e), 5, 5, 5))) g.FillRectangle(b, 0, 0, W, H);
            AddHit("newmods:block", 0, 0, W, H);
            var st = PushFade(g, e, 24 * s);
            int count = _newMods.Count;
            bool build = _newMods.Any(n => !ModHasPlugin(n));
            string names = string.Join(", ", _newMods.Take(4));
            if (count > 4) names += UiLocale.Format(" and {0} more", count - 4);
            string body = count == 1
                ? UiLocale.Format("{0} is new in the mods folder.", names)
                : UiLocale.Format("{0} are new in the mods folder.", names);
            if (build)
                body += count == 1
                    ? UiLocale.Text(" Build its plugin now, or your other mods break. Only the plugin is built, not the game.")
                    : UiLocale.Text(" Build their plugins now, or your other mods break. Only the plugins are built, not the game.");
            else
                body += count == 1 ? UiLocale.Text(" Add it now, or your other mods break.") : UiLocale.Text(" Add them now, or your other mods break.");
            float mw = 660 * s, bodyH = BodyHeight(g, body, FB(15 * s), mw);
            float mh = PromptHeight(bodyH, H), mx = (W - mw) / 2, my = (H - mh) / 2;
            using (var p = Theme.CutCorners(mx, my, mw, mh, 30 * s))
            {
                using (var b = new SolidBrush(A(Theme.Bg2))) g.FillPath(b, p);
                using (var pen = new Pen(A(Theme.Line), Math.Max(1, s))) g.DrawPath(pen, p);
                var cs = g.Save();
                g.SetClip(p, CombineMode.Intersect);
                using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, mx, my, mw, 4 * s);
                g.Restore(cs);
            }
            float pad = 32 * s;
            Theme.Label(g, count == 1 ? "NEW MOD FOUND" : "NEW MODS FOUND", FD(32 * s), A(Theme.Text), mx + pad, my + 34 * s, 30 * s, 0.32f * s);
            Theme.DrawWrapped(g, body, FB(15 * s), A(Theme.Muted), mx + pad, my + 84 * s, mw - pad * 2, bodyH + 4 * s);
            float bh = 46 * s, by = my + mh - bh - 28 * s;
            float wBuild = 260 * s;
            float xBuild = mx + (mw - wBuild) / 2;
            Theme.ButtonAnimated(g, build ? "BUILD PLUGIN" : "ADD MOD", xBuild, by, wBuild, bh, s, true, Hov("newmods:build", _hover == "newmods:build"), true, 13 * s, _alpha, press: Press("newmods:build"));
            AddHit("newmods:build", xBuild, by, wBuild, bh);
            PopFade(g, st);
        }

        void PaintRebuildPrompt(Graphics g, int W, int H)
        {
            float s = _s, e = Theme.Ease(Clamp01((float)(Now - _rebuildPromptAt) / 0.4f));
            using (var b = new SolidBrush(Color.FromArgb((int)(200 * e), 5, 5, 5))) g.FillRectangle(b, 0, 0, W, H);
            AddHit("rebuild_prompt:block", 0, 0, W, H);
            var st = PushFade(g, e, 24 * s);
            string refresh = "REFRESH PLUGIN only rebuilds the mod plugins. Use it when a moveset or plugin changes.", update = "UPDATE PLUGINS also relinks the game. Use it when a mod hooks or patches the game, or adds a community plugin.";
            float mw = 700 * s, h1 = BodyHeight(g, refresh, FB(14.5f * s), mw), h2 = BodyHeight(g, update, FB(14.5f * s), mw);
            float mh = PromptHeight(h1 + 16 * s + h2, H), mx = (W - mw) / 2, my = (H - mh) / 2;
            using (var p = Theme.CutCorners(mx, my, mw, mh, 30 * s))
            {
                using (var b = new SolidBrush(A(Theme.Bg2))) g.FillPath(b, p);
                using (var pen = new Pen(A(Theme.Line), Math.Max(1, s))) g.DrawPath(pen, p);
                var cs = g.Save();
                g.SetClip(p, CombineMode.Intersect);
                using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, mx, my, mw, 4 * s);
                g.Restore(cs);
            }
            float pad = 32 * s;
            Theme.Label(g, "REBUILD PLUGINS", FD(32 * s), A(Theme.Text), mx + pad, my + 34 * s, 30 * s, 0.32f * s);
            Theme.DrawWrapped(g, refresh, FB(14.5f * s), A(Theme.Muted), mx + pad, my + 84 * s, mw - pad * 2, h1 + 4 * s);
            Theme.DrawWrapped(g, update, FB(14.5f * s), A(Theme.Muted), mx + pad, my + 84 * s + h1 + 16 * s, mw - pad * 2, h2 + 4 * s);
            float bh = 46 * s, by = my + mh - bh - 28 * s, gap = 12 * s;
            float wUp = 190 * s, wRef = 190 * s, wCancel = 120 * s;
            float xUp = mx + mw - pad - wUp;
            float xRef = xUp - gap - wRef;
            float xCancel = xRef - gap - wCancel;
            Theme.ButtonAnimated(g, "CANCEL", xCancel, by, wCancel, bh, s, false, Hov("rebuild_prompt:cancel", _hover == "rebuild_prompt:cancel"), true, 13 * s, _alpha, press: Press("rebuild_prompt:cancel"));
            AddHit("rebuild_prompt:cancel", xCancel, by, wCancel, bh);
            Theme.ButtonAnimated(g, "REFRESH PLUGIN", xRef, by, wRef, bh, s, false, Hov("rebuild_prompt:refresh", _hover == "rebuild_prompt:refresh"), true, 13 * s, _alpha, press: Press("rebuild_prompt:refresh"));
            AddHit("rebuild_prompt:refresh", xRef, by, wRef, bh);
            Theme.ButtonAnimated(g, "UPDATE PLUGINS", xUp, by, wUp, bh, s, true, Hov("rebuild_prompt:update", _hover == "rebuild_prompt:update"), true, 13 * s, _alpha, press: Press("rebuild_prompt:update"));
            AddHit("rebuild_prompt:update", xUp, by, wUp, bh);
            PopFade(g, st);
        }

        // The On / Off switch at the right of a control box (ctlX, cy, ctlW, ctlH): a settings row's, Storage's Save disk space.
        void PaintSwitchKnob(Graphics g, float ctlX, float cy, float ctlW, float ctlH, bool on, float fh, bool enabled = true)
        {
            float s = _s;
            bool lit = enabled && on;
            float sw = 34 * s, sh = 18 * s, sx = ctlX + ctlW - 32 * s - sw / 2 - 6 * s, sy = cy + (ctlH - sh) / 2, kr = sh / 2 - 3 * s;
            using (var b = new SolidBrush(A(lit ? Theme.Accent : White(20)))) { g.FillEllipse(b, sx, sy, sh, sh); g.FillEllipse(b, sx + sw - sh, sy, sh, sh); g.FillRectangle(b, sx + sh / 2, sy, sw - sh, sh); }
            float kx = on ? sx + sw - sh / 2 : sx + sh / 2;
            using (var b = new SolidBrush(A(lit ? Theme.Bg : !enabled ? Theme.Dim : Theme.Mix(Theme.Muted, Theme.Text, fh)))) g.FillEllipse(b, kx - kr, sy + sh / 2 - kr, kr * 2, kr * 2);
        }

        void PaintStorageSettings(Graphics g, int W, int H, float x, float cw, float listTop, float viewH)
        {
            float s = _s;
            var st = PushFade(g, Up((float)(Now - _viewAt), 0.2f), 16 * s);
            float cwIn = cw;   // (2026-12-20: as wide as the other tabs' rows, so the group's row at the right sits over its edge; the text keeps a readable width)
            float saveH = 78 * s;   // (the Save disk space row, between the text and the buttons)
            float pad = 30 * s;
            float textW = Math.Min(cwIn - pad * 2, 660 * s);
            string text = _storageText.Length > 0 ? _storageText : "The game's files (dump) and the compiled game (build) take tens of GB. They can live on another drive: the move leaves a link in their place.";
            // (as tall as what it holds, as the Update card: no empty band between the text and Save disk space)
            float textH = Math.Max(44 * s, g.MeasureString(UiLocale.Text(text), FB(14 * s), (int)Math.Max(1, textW)).Height + 4 * s);
            // (2026-12-19) A card narrower than its two buttons (a window narrower than 16:9): Refresh on a row of its own above
            // Move (Rebuild shaders beside Refresh when there is room), each no wider than the card. At 16:9 they share one
            // row as before. (Same in OpenSmash.Avalonia's DetailsArtwork.cs.)
            float bh = 44 * s, gap = 12 * s, inner = cwIn - pad * 2, wMove = 260 * s, wRef = 150 * s;
            bool stack = wRef + gap + wMove > inner;
            float extra = stack ? bh + gap : 0, kMove = stack ? Math.Min(1, inner / wMove) : 1;
            wMove *= kMove;
            float ch = Math.Min(viewH, 118 * s + saveH + textH + extra);
            using (var p = Theme.CutCorners(x, listTop, cwIn, ch, 18 * s))
            {
                using (var b = new SolidBrush(A(White(10)))) g.FillPath(b, p);
                using (var pen = new Pen(A(Theme.Line), Math.Max(1, s))) g.DrawPath(pen, p);
            }
            Theme.DrawWrapped(g, text, FB(14 * s), A(Theme.Muted), x + pad, listTop + 28 * s, textW, Math.Max(0, ch - 118 * s - saveH - extra));
            float by = listTop + ch - bh - 28 * s, byRef = by - extra;
            float xMove = x + cwIn - pad - wMove, xRef = stack ? x + cwIn - pad - wRef : xMove - gap - wRef;
            bool can = !_storageBusy;
            {
                // Save disk space: one switch (config\save_disk.txt, OpenSmash.Core DiskSpace.cs), read by the installer and
                // every update's build. Off by default.
                if (!_settingsLoaded) ReadSettings();
                float sy = byRef - saveH, wSw = 150 * s, hSw = 40 * s, xSw = x + cwIn - pad - wSw;
                HLine(g, x + pad, x + cwIn - pad, sy);
                Theme.DrawText(g, "Save disk space", FB(15 * s), A(Theme.Text), x + pad, sy + 8 * s, xSw - x - pad - 16 * s, 22 * s, StringAlignment.Near, StringAlignment.Near);
                Theme.DrawWrapped(g, "About 14 GB less. Don't move your game files. Applies at the next build.",
                    FB(12 * s), A(Theme.Muted), x + pad, sy + 32 * s, xSw - x - pad - 16 * s, saveH - 36 * s);
                // (the settings rows' On / Off box and switch, not a button)
                float ySw = sy + (saveH - hSw) / 2, fh = Hov("storage:save_disk", _hover == "storage:save_disk");
                using (var p = Theme.Para(xSw, ySw, wSw, hSw, 8 * s))
                {
                    using (var b = new SolidBrush(A(White(14 + (int)(10 * fh))))) g.FillPath(b, p);
                    using (var pen = new Pen(A(Theme.Mix(Theme.Line, White(150), fh)), Math.Max(1, s))) g.DrawPath(pen, p);
                }
                Theme.Label(g, _saveDisk ? "ON" : "OFF", FM(13 * s), A(Theme.Text), xSw + 20 * s, ySw, hSw, 13 * s * 0.06f);
                PaintSwitchKnob(g, xSw, ySw, wSw, hSw, _saveDisk, fh);
                AddHit("storage:save_disk", xSw, sy + (saveH - hSw) / 2, wSw, hSw);
            }
            Theme.ButtonAnimated(g, "REFRESH", xRef, byRef, wRef, bh, s, false, Hov("storage:refresh", can && _hover == "storage:refresh"), can, 12 * s, _alpha, press: Press("storage:refresh"));
            if (can) AddHit("storage:refresh", xRef, byRef, wRef, bh);
            Theme.ButtonAnimated(g, _storageBusy ? "WORKING…" : "MOVE TO ANOTHER DRIVE", xMove, by, wMove, bh, s, true, Hov("storage:move", can && _hover == "storage:move"), can, 13 * s * kMove, _alpha, press: Press("storage:move"));
            if (can) AddHit("storage:move", xMove, by, wMove, bh);
            float xShaders = x + pad, wShaders = Math.Min(230 * s, xRef - 12 * s - xShaders);
            bool shadersRunning = _shaderClearing || (_shaderProc != null && !_shaderProc.HasExited);
            bool canShaders = !_storageBusy && !Busy && !shadersRunning;
            if (wShaders >= 150 * s)   // (a narrow window: no room beside the other two)
            {
                Theme.ButtonAnimated(g, shadersRunning ? "PREPARING SHADERS…" : "REBUILD SHADERS", xShaders, byRef, wShaders, bh, s, false, Hov("storage:shaders", canShaders && _hover == "storage:shaders"), canShaders, 12 * s, _alpha, press: Press("storage:shaders"));
                if (canShaders) AddHit("storage:shaders", xShaders, byRef, wShaders, bh);
            }
            PopFade(g, st);
        }

        void PaintUpdateSettings(Graphics g, int W, int H, float x, float cw, float listTop, float viewH)
        {
            float s = _s;
            var st = PushFade(g, Up((float)(Now - _viewAt), 0.2f), 16 * s);
            float cwIn = cw;   // (2026-12-20: as wide as the other tabs' rows, so the group's row at the right sits over its edge; the text keeps a readable width)
            float pad = 30 * s, bh = 44 * s, gap = 12 * s, inner = cwIn - pad * 2;
            float textW = Math.Min(cwIn - pad * 2, 660 * s);
            float wBuild = 220 * s, wApply = 150 * s, wCheck = 210 * s;
            bool showApply = _updateState == "available" || _updateApplying;
            // (2026-12-19) A card narrower than its buttons' row (a window narrower than 16:9, Windows Snap): Build on a row of
            // its own above the others, and a row still too wide shrinks to the card. At 16:9 the row fits as before.
            // (Same in OpenSmash.Avalonia's DetailsArtwork.cs.)
            float rowW = wCheck + (showApply ? gap + wApply : 0);
            bool stack = wBuild + gap + rowW > inner;
            float gaps = showApply ? gap : 0, k = stack ? Math.Min(1, (inner - gaps) / (rowW - gaps)) : 1, kBuild = Math.Min(1, inner / wBuild), extra = stack ? bh + gap : 0;
            // (as tall as what it holds, top to bottom: the message, the detail, the version lines, then the buttons. A fixed
            // height left an empty band under a one-line message)
            string message = string.IsNullOrEmpty(_updateMessage) ? "Check GitHub for a newer version of OpenSmash. Play is paused while an update installs." : _updateMessage;
            float Measure(string text, Font font, float cap)
            {
                using var sf = new StringFormat { Trimming = StringTrimming.EllipsisWord, FormatFlags = StringFormatFlags.LineLimit };
                return Math.Min(cap, g.MeasureString(UiLocale.Text(text), font, (int)Math.Max(1, textW), sf).Height + 2 * s);
            }
            float ty = listTop + 76 * s;
            float msgH = Measure(message, FB(15 * s), 64 * s);
            float detailY = ty + msgH + 8 * s;
            float detailH = string.IsNullOrEmpty(_updateDetail) ? 0 : Measure(_updateDetail, FB(13 * s), 54 * s);
            float verY = detailY + (detailH > 0 ? detailH + 8 * s : 0) + 14 * s;
            bool commits = _updateLocal.Length > 0 || _updateHead.Length > 0;
            float by = verY + (commits ? 38 * s : 16 * s) + 18 * s + extra;
            float ch = Math.Min(viewH, by + bh + 28 * s - listTop);
            by = Math.Min(by, listTop + ch - bh - 28 * s);
            float byBuild = by - extra;
            using (var p = Theme.CutCorners(x, listTop, cwIn, ch, 18 * s))
            {
                using (var b = new SolidBrush(A(White(10)))) g.FillPath(b, p);
                using (var pen = new Pen(A(Theme.Line), Math.Max(1, s))) g.DrawPath(pen, p);
            }
            string status; Color color;
            switch (_updateState)
            {
                case "checking": status = "CHECKING GITHUB\u2026"; color = Theme.Muted; break;
                case "updating": status = "UPDATING OPENSMASH\u2026"; color = Theme.Accent; break;
                case "available": status = _updateBehind == 1 ? "1 NEW COMMIT" : UiLocale.Interpolate($"{_updateBehind} NEW COMMITS"); color = Theme.Accent; break;
                case "uptodate": status = "UP TO DATE"; color = Theme.Text; break;
                case "error": status = "COULD NOT CHECK"; color = Theme.Muted; break;
                default: status = "NOT CHECKED YET"; color = Theme.Dim; break;
            }
            Theme.Label(g, status, FD(34 * s), A(color), x + pad, listTop + 24 * s, 34 * s, 0.34f * s);
            Theme.DrawWrapped(g, message, FB(15 * s), A(Theme.Muted), x + pad, ty, textW, 64 * s);
            if (!string.IsNullOrEmpty(_updateDetail)) Theme.DrawWrapped(g, _updateDetail, FB(13 * s), A(Theme.Dim), x + pad, detailY, textW, detailH);
            // (the three versions a report asks for: OpenSmash.Core.VersionInfo; the game's Esc menu shows them too. The lines
            // end 18 px over the buttons: they touched them once)
            Theme.Label(g, OpenSmash.Core.VersionInfo.Line(_repo), FM(12 * s), A(Theme.Dim), x + pad, verY, 16 * s, 12 * s * 0.08f);
            if (commits)
            {
                Font vf = FM(12 * s);
                string versions = UiLocale.Interpolate($"THIS COPY  {(_updateLocal.Length > 0 ? ShortCommit(_updateLocal) : "?")}   \u00B7   GITHUB  {(_updateHead.Length > 0 ? ShortCommit(_updateHead) : "?")}");
                Theme.Label(g, versions, vf, A(Theme.Dim), x + pad, verY + 22 * s, 16 * s, 12 * s * 0.08f);
            }
            if (stack) { wCheck *= k; wApply *= k; wBuild *= kBuild; } else kBuild = 1;
            float xApply = stack ? x + pad + wCheck + gap : x + cwIn - pad - wApply;
            // (the buttons end at the card's right edge, the main one last, as on Storage and DLC)
            float xCheck = stack ? x + pad : (showApply ? xApply - gap : x + cwIn - pad) - wCheck;
            float xBuild = stack ? x + pad : xCheck - gap - wBuild;
            bool canBuild = !Busy && !_updateChecking && !_updateApplying;
            bool canCheck = !_updateChecking && !_updateApplying;
            Theme.ButtonAnimated(g, _maintenanceBuildUi ? "BUILDING\u2026" : "BUILD GAME + LAUNCHER",
                xBuild, byBuild, wBuild, bh, s, false, Hov("update:build", canBuild && _hover == "update:build"), canBuild, 11 * s * kBuild, _alpha,
                press: Press("update:build"));
            if (canBuild) AddHit("update:build", xBuild, byBuild, wBuild, bh);
            Theme.ButtonAnimated(g, _updateState == "checking" ? "CHECKING\u2026" : "CHECK FOR UPDATE", xCheck, by, wCheck, bh, s, !showApply,   // (the page's main action, until an update is found)
                Hov("update:check", canCheck && _hover == "update:check"), canCheck, 12 * s * k, _alpha, press: Press("update:check"));
            if (canCheck) AddHit("update:check", xCheck, by, wCheck, bh);
            bool canApply = _updateState == "available" && !_updateApplying && !_updateChecking;
            if (showApply)
            {
                Theme.ButtonAnimated(g, _updateApplying ? "UPDATING\u2026" : "UPDATE", xApply, by, wApply, bh, s, true, Hov("update:apply", canApply && _hover == "update:apply"), canApply, 13 * s * k, _alpha, press: Press("update:apply"));
                if (canApply) AddHit("update:apply", xApply, by, wApply, bh);
            }
            PopFade(g, st);
        }

        void PaintSharePrompt(Graphics g, int W, int H)
        {
            float s = _s, e = Theme.Ease(Clamp01((float)(Now - _sharePromptAt) / 0.4f));
            using (var b = new SolidBrush(Color.FromArgb((int)(200 * e), 5, 5, 5))) g.FillRectangle(b, 0, 0, W, H);
            AddHit("share_prompt:block", 0, 0, W, H);
            var st = PushFade(g, e, 24 * s);
            string body = "Send your mods to a friend as a code or a file, or install a friend's. The mods download from GameBanana.";
            float mw = 700 * s, bodyH = BodyHeight(g, body, FB(15 * s), mw);
            // (2026-12-20) two rows, each a code (one line of text to paste in a chat) or a file: yours out, a friend's in
            float rowH = 54 * s;
            float mh = Math.Min(H - 40 * s, PromptHeight(bodyH, H) + 2 * rowH), mx = (W - mw) / 2, my = (H - mh) / 2;
            using (var p = Theme.CutCorners(mx, my, mw, mh, 30 * s))
            {
                using (var b = new SolidBrush(A(Theme.Bg2))) g.FillPath(b, p);
                using (var pen = new Pen(A(Theme.Line), Math.Max(1, s))) g.DrawPath(pen, p);
                var cs = g.Save();
                g.SetClip(p, CombineMode.Intersect);
                using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, mx, my, mw, 4 * s);
                g.Restore(cs);
            }
            float pad = 32 * s;
            Theme.Label(g, "SHARE MODS", FD(32 * s), A(Theme.Text), mx + pad, my + 34 * s, 30 * s, 0.32f * s);
            Theme.DrawWrapped(g, body, FB(15 * s), A(Theme.Muted), mx + pad, my + 84 * s, mw - pad * 2, bodyH + 4 * s);
            float bh = 40 * s, gap = 12 * s, ry = my + 84 * s + bodyH + 22 * s, colX = mx + pad + 210 * s, wBtn = 160 * s;
            var rows = new[] { ("YOUR MODS", "share_prompt:copy", "COPY CODE", "share_prompt:share", "SAVE FILE"), ("A FRIEND'S MODS", "share_prompt:paste", "PASTE CODE", "share_prompt:install", "OPEN FILE") };
            foreach (var (name, codeId, codeText, fileId, fileText) in rows)
            {
                Theme.Label(g, name, FM(11 * s), A(Theme.Dim), mx + pad, ry, bh, 11 * s * 0.16f);
                Theme.ButtonAnimated(g, codeText, colX, ry, wBtn, bh, s, true, Hov(codeId, _hover == codeId), true, 12 * s, _alpha, press: Press(codeId));
                AddHit(codeId, colX, ry, wBtn, bh);
                Theme.ButtonAnimated(g, fileText, colX + wBtn + gap, ry, wBtn, bh, s, false, Hov(fileId, _hover == fileId), true, 12 * s, _alpha, press: Press(fileId));
                AddHit(fileId, colX + wBtn + gap, ry, wBtn, bh);
                ry += rowH;
            }
            float wCancel = 120 * s, xCancel = mx + mw - pad - wCancel, by = my + mh - bh - 26 * s;
            Theme.ButtonAnimated(g, "CLOSE", xCancel, by, wCancel, bh, s, false, Hov("share_prompt:cancel", _hover == "share_prompt:cancel"), true, 12 * s, _alpha, press: Press("share_prompt:cancel"));
            AddHit("share_prompt:cancel", xCancel, by, wCancel, bh);
            PopFade(g, st);
        }

        void PaintCheckModsPrompt(Graphics g, int W, int H)
        {
            float s = _s, e = Theme.Ease(Clamp01((float)(Now - _checkModsPromptAt) / 0.4f));
            using (var b = new SolidBrush(Color.FromArgb((int)(200 * e), 5, 5, 5))) g.FillRectangle(b, 0, 0, W, H);
            AddHit("check_prompt:block", 0, 0, W, H);
            var st = PushFade(g, e, 24 * s);
            float mw = 720 * s, bodyH = BodyHeight(g, _checkModsText, FB(13.5f * s), mw);
            float mh = PromptHeight(bodyH, H), mx = (W - mw) / 2, my = (H - mh) / 2;
            using (var p = Theme.CutCorners(mx, my, mw, mh, 30 * s))
            {
                using (var b = new SolidBrush(A(Theme.Bg2))) g.FillPath(b, p);
                using (var pen = new Pen(A(Theme.Line), Math.Max(1, s))) g.DrawPath(pen, p);
                var cs = g.Save();
                g.SetClip(p, CombineMode.Intersect);
                using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, mx, my, mw, 4 * s);
                g.Restore(cs);
            }
            float pad = 32 * s;
            Theme.Label(g, "CHECK MODS", FD(32 * s), A(Theme.Text), mx + pad, my + 34 * s, 30 * s, 0.32f * s);
            Theme.DrawWrapped(g, _checkModsText, FB(13.5f * s), A(Theme.Muted), mx + pad, my + 84 * s, mw - pad * 2, mh - 84 * s - 32 * s - 46 * s - 28 * s);
            float bh = 46 * s, by = my + mh - bh - 28 * s, gap = 12 * s;
            bool hasUpdates = _checkModsUpdates.Count > 0;
            float wClose = 130 * s, wInstall = 190 * s;
            float xClose, xInstall = 0;
            if (hasUpdates)
            {
                xInstall = mx + mw - pad - wInstall;
                xClose = xInstall - gap - wClose;
            }
            else
            {
                xClose = mx + (mw - wClose) / 2;
            }
            Theme.ButtonAnimated(g, "CLOSE", xClose, by, wClose, bh, s, false, Hov("check_prompt:close", _hover == "check_prompt:close"), true, 13 * s, _alpha, press: Press("check_prompt:close"));
            AddHit("check_prompt:close", xClose, by, wClose, bh);
            if (hasUpdates)
            {
                Theme.ButtonAnimated(g, "INSTALL UPDATES", xInstall, by, wInstall, bh, s, true, Hov("check_prompt:install", _hover == "check_prompt:install"), true, 12 * s, _alpha, press: Press("check_prompt:install"));
                AddHit("check_prompt:install", xInstall, by, wInstall, bh);
            }
            PopFade(g, st);
        }

        // A value wider than its field (a long server address or name) ends in "…" instead of being cut through a letter.
        // (Same in OpenSmash.Avalonia's DetailsArtwork.cs.)
        // A row's name in the room left of its control: as it is when it fits (always at 16:9), else smaller, down to 70%,
        // then on two lines at 70% (split between words where the longer line is shortest), each ending in "…" if it
        // still does not fit. (Same in OpenSmash.Avalonia's DetailsArtwork.cs.)
        (string[] Lines, Font Font, float Spacing, float Width) FitName(Graphics g, string name, Font font, float spacing, float room)
        {
            float w = Theme.TextWidth(g, name, font, spacing);
            if (w <= room) return (new[] { name }, font, spacing, w);
            float k = Math.Max(0.7f, MathF.Floor(room / w * 20) / 20);   // (in 5% steps: a few cached fonts, not one per pixel)
            Font small = FD(font.Size * k); float sp = spacing * k;
            if ((w = Theme.TextWidth(g, name, small, sp)) <= room) return (new[] { name }, small, sp, w);
            string shown = UiLocale.Text(name);
            string[] words = shown.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string[] lines = { shown };
            float best = float.MaxValue;
            for (int i = 1; i < words.Length; i++)
            {
                string a = string.Join(' ', words[..i]), b = string.Join(' ', words[i..]);
                float m = Math.Max(Theme.TextWidth(g, a, small, sp, localize: false), Theme.TextWidth(g, b, small, sp, localize: false));
                if (m < best) { best = m; lines = new[] { a, b }; }
            }
            lines = lines.Select(l => FitValue(g, l, small, sp, room)).ToArray();
            return (lines, small, sp, lines.Max(l => Theme.TextWidth(g, l, small, sp, localize: false)));
        }

        string FitValue(Graphics g, string text, Font font, float spacing, float w)
        {
            string shown = UiLocale.Text(text);
            if (Theme.TextWidth(g, shown, font, spacing, localize: false) <= w) return text;   // (as before: Label translates it)
            int n = shown.Length;
            while (n > 0 && Theme.TextWidth(g, shown[..n].TrimEnd() + "\u2026", font, spacing, localize: false) > w) n--;
            return shown[..n].TrimEnd() + "\u2026";
        }

        void PaintVolume(Graphics g, float ctlX, float cy, float ctlW, float ctlH)
        {
            float s = _s;
            int vol = 100;
            int.TryParse(_iniValues.GetValueOrDefault("volume", "100"), out vol);
            vol = Math.Clamp(vol, 0, 100);
            float pad = 16 * s, labelW = 52 * s;
            float trackX = ctlX + pad;
            float trackW = Math.Max(20 * s, ctlW - pad - labelW - 8 * s);
            float trackH = Math.Max(3 * s, 4 * s);
            float mid = cy + ctlH / 2;
            _volTrackX = trackX;
            _volTrackW = trackW;
            _volTrackY = cy;
            _volTrackH = ctlH;
            _volTrackValid = true;
            using (var b = new SolidBrush(A(White(40)))) g.FillRectangle(b, trackX, mid - trackH / 2, trackW, trackH);
            using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, trackX, mid - trackH / 2, trackW * vol / 100f, trackH);
            float r = 7 * s, tx = trackX + trackW * vol / 100f;
            using (var b = new SolidBrush(A(Theme.Text))) g.FillEllipse(b, tx - r, mid - r, r * 2, r * 2);
            Theme.Label(g, vol.ToString(), FM(13 * s), A(Theme.Text), ctlX + ctlW - labelW - 10 * s, cy, ctlH, 13 * s * 0.04f, StringAlignment.Far, labelW);
        }

        void PaintDropdown(Graphics g, int H, Setting set, int idx, float fx, float fy, float fw, float fh)
        {
            float s = _s;
            var vals = set.Values;
            const int MaxRows = 8;
            int count = Math.Min(vals.Length, MaxRows);
            string current = _iniValues.GetValueOrDefault(set.Key, vals.Length > 0 ? vals[0] : "");
            {   // (the list column is capped - PaintSettings - so an open list grows to the left until its longest choice fits)
                float want = 0;
                for (int vi = 0; vi < vals.Length; vi++)
                {
                    string opt = set.Labels != null && vi < set.Labels.Length ? set.Labels[vi] : vals[vi];
                    want = Math.Max(want, Theme.TextWidth(g, opt.ToUpperInvariant(), FM(13 * s), 13 * s * 0.06f) + 72 * s);
                }
                float wide = Math.Min(want, fx + fw - Gutter * s);
                if (wide > fw) { fx += fw - wide; fw = wide; }
            }
            if (_ddFirst < 0) _ddFirst = Math.Max(0, Array.IndexOf(vals, current) - MaxRows / 2);
            if (_dropdownHoverIndex >= 0 && _dropdownHoverIndex < _ddFirst) _ddFirst = _dropdownHoverIndex;
            if (_dropdownHoverIndex >= _ddFirst + MaxRows) _ddFirst = _dropdownHoverIndex - MaxRows + 1;
            _ddFirst = Math.Clamp(_ddFirst, 0, Math.Max(0, vals.Length - MaxRows));

            float itemH = 34 * s, listH = count * itemH + 8 * s;
            float ly = fy + fh + 6 * s;
            bool up = ly + listH > H - StatusH * s - 8 * s;
            if (up) ly = fy - 6 * s - listH;
            float e = Theme.Ease(Clamp01((float)(Now - _ddAt) / 0.25f));

            var st = g.Save();
            float shown = listH * e;
            g.SetClip(new RectangleF(fx - 2 * s, up ? ly + listH - shown : ly, fw + 4 * s, shown + 2 * s), CombineMode.Intersect);
            using (var p = Theme.CutCorner(fx, ly, fw, listH, 14 * s))
            {
                using (var b = new SolidBrush(Theme.Bg2)) g.FillPath(b, p);
                using (var pen = new Pen(White(60), Math.Max(1, s))) g.DrawPath(pen, p);
            }
            for (int r = 0; r < count; r++)
            {
                int vi = _ddFirst + r;
                float iy = ly + 4 * s + r * itemH;
                bool hot = _dropdownHoverIndex == vi, sel = vals[vi] == current;
                if (hot)
                {
                    using (var b = new SolidBrush(Color.FromArgb(46, Theme.Accent))) g.FillRectangle(b, fx + 1, iy, fw - 2, itemH);
                    using (var b = new SolidBrush(Theme.Accent)) g.FillRectangle(b, fx + 1, iy, 3 * s, itemH);
                }
                string opt = set.Labels != null && vi < set.Labels.Length ? set.Labels[vi] : vals[vi];
                var optClip = g.Save();
                g.SetClip(new RectangleF(fx + 14 * s, iy, Math.Max(1, fw - 48 * s), itemH), CombineMode.Intersect);
                Theme.Label(g, opt.ToUpperInvariant(), FM(13 * s), hot || sel ? Theme.Text : Theme.Muted, fx + 20 * s, iy, itemH, 13 * s * 0.06f);
                g.Restore(optClip);
                if (sel)
                    using (var b = new SolidBrush(Theme.Accent))
                        g.FillPolygon(b, new[] { new PointF(fx + fw - 28 * s, iy + itemH / 2 - 4 * s), new PointF(fx + fw - 18 * s, iy + itemH / 2 - 4 * s), new PointF(fx + fw - 21 * s, iy + itemH / 2 + 4 * s), new PointF(fx + fw - 31 * s, iy + itemH / 2 + 4 * s) });
                AddHit($"set:{idx}:opt:{vi}", fx, iy, fw, itemH);
            }
            if (vals.Length > MaxRows)
            {
                float trackH = count * itemH, thumbH = trackH * MaxRows / vals.Length;
                float thumbY = ly + 4 * s + (trackH - thumbH) * _ddFirst / (vals.Length - MaxRows);
                using var b = new SolidBrush(Theme.Accent);
                g.FillRectangle(b, fx + fw - 5 * s, thumbY, 2 * s, thumbH);
            }
            g.Restore(st);
        }

        void PaintModPickDropdown(Graphics g, int H, ModLine line, float fx, float fy, float fw, float fh)
        {
            float s = _s;
            var vals = line.Variants;
            if (vals == null || vals.Length == 0) return;
            const int MaxRows = 8;
            int count = Math.Min(vals.Length, MaxRows);
            int current = Math.Clamp(line.Active, 0, vals.Length - 1);
            if (_ddFirst < 0) _ddFirst = Math.Max(0, current - MaxRows / 2);
            if (_dropdownHoverIndex >= 0 && _dropdownHoverIndex < _ddFirst) _ddFirst = _dropdownHoverIndex;
            if (_dropdownHoverIndex >= _ddFirst + MaxRows) _ddFirst = _dropdownHoverIndex - MaxRows + 1;
            _ddFirst = Math.Clamp(_ddFirst, 0, Math.Max(0, vals.Length - MaxRows));

            float itemH = 34 * s, listH = count * itemH + 8 * s;
            float ly = fy + fh + 6 * s;
            bool up = ly + listH > H - StatusH * s - 8 * s;
            if (up) ly = fy - 6 * s - listH;
            float e = Theme.Ease(Clamp01((float)(Now - _ddAt) / 0.25f));

            var st = g.Save();
            float shown = listH * e;
            g.SetClip(new RectangleF(fx - 2 * s, up ? ly + listH - shown : ly, fw + 4 * s, shown + 2 * s), CombineMode.Intersect);
            using (var p = Theme.CutCorner(fx, ly, fw, listH, 14 * s))
            {
                using (var b = new SolidBrush(Theme.Bg2)) g.FillPath(b, p);
                using (var pen = new Pen(White(60), Math.Max(1, s))) g.DrawPath(pen, p);
            }
            for (int r = 0; r < count; r++)
            {
                int vi = _ddFirst + r;
                float iy = ly + 4 * s + r * itemH;
                bool hot = _dropdownHoverIndex == vi, sel = vi == current;
                if (hot)
                {
                    using (var b = new SolidBrush(Color.FromArgb(46, Theme.Accent))) g.FillRectangle(b, fx + 1, iy, fw - 2, itemH);
                    using (var b = new SolidBrush(Theme.Accent)) g.FillRectangle(b, fx + 1, iy, 3 * s, itemH);
                }
                string opt = (vals[vi] ?? "").ToUpperInvariant();
                var optClip = g.Save();
                g.SetClip(new RectangleF(fx + 14 * s, iy, Math.Max(1, fw - 48 * s), itemH), CombineMode.Intersect);
                Theme.Label(g, opt, FM(13 * s), hot || sel ? Theme.Text : Theme.Muted, fx + 20 * s, iy, itemH, 13 * s * 0.06f);
                g.Restore(optClip);
                if (sel)
                    using (var b = new SolidBrush(Theme.Accent))
                        g.FillPolygon(b, new[] { new PointF(fx + fw - 28 * s, iy + itemH / 2 - 4 * s), new PointF(fx + fw - 18 * s, iy + itemH / 2 - 4 * s), new PointF(fx + fw - 21 * s, iy + itemH / 2 + 4 * s), new PointF(fx + fw - 31 * s, iy + itemH / 2 + 4 * s) });
                AddHit($"modpick:opt:{vi}", fx, iy, fw, itemH);
            }
            if (vals.Length > MaxRows)
            {
                float trackH = count * itemH, thumbH = trackH * MaxRows / vals.Length;
                float thumbY = ly + 4 * s + (trackH - thumbH) * _ddFirst / (vals.Length - MaxRows);
                using var b = new SolidBrush(Theme.Accent);
                g.FillRectangle(b, fx + fw - 5 * s, thumbY, 2 * s, thumbH);
            }
            g.Restore(st);
        }
    }
}
