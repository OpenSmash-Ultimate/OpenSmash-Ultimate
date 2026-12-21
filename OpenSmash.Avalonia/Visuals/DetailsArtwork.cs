// Original Windows drawing layouts, now maintained in the shared launcher.
using System.Drawing;
using OpenSmash.Launcher;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
        // (each row's help line: SettingHelp, SettingsDefinitions.cs - OpenSmash.Launcher/SettingCatalog.cs's)

        // A setting's help text is a tooltip, not a line in the row: plain text beside the row's name while the pointer is on
        // the row or the keyboard has it selected, so the list stays names and controls only (a row with no help text shows nothing).
        // (Same in OpenSmash.Launcher's LauncherForm.Paint.cs.)
        void PaintSettingTip(Graphics g, string help, float nameX, float nameW, float right, float rowTop, float rowH, float viewBottom, float e, float listRight = float.MaxValue)
        {
            string text = OpenSmash.Launcher.UiLocale.Text(help);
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
                using (var b = new SolidBrush(A(ArtworkTheme.Fade(ArtworkTheme.Bg2, e)))) g.FillRectangle(b, x, y, w, h);
            ArtworkTheme.DrawWrapped(g, help, font, A(ArtworkTheme.Fade(ArtworkTheme.Mix(ArtworkTheme.Muted, ArtworkTheme.Text, 0.3f), e)), x + padX, y + padY, maxW, h - padY);
        }

        float _settingsScrollScale;   // (the scale _settingsScroll was measured at)
        void PaintSettings(Graphics g, int W, int H)
        {
            float s = _s, x = Gutter * s, cw = W - 2 * x;
            PaintSectionHead(g, "04 / SETTINGS", "SETTINGS");
            // (the rows grow and shrink with the window: a resize keeps the list where it was, and its scroll bar with it)
            if (_settingsScrollScale > 0 && _settingsScrollScale != s) _settingsScroll *= s / _settingsScrollScale;
            _settingsScrollScale = s;

            var vis = GetVisibleSettings();
            float headerH = 0, rowH = 60 * s;   // (no red header over the rows: it only repeated the selected tab's name; 60: the help line is a tooltip, PaintSettingTip)
            _settingsRowH = rowH;
            int tab = _settingsTabs.Length == 0 ? 0 : Math.Clamp(_settingsTab, 0, _settingsTabs.Length - 1);
            _settingsTab = tab;
            int pageStart = SectionStart(tab);
            int pageCount = tab < _settingsTabs.Length ? _settingsTabs[tab].SettingKeys.Count(SettingVisible) : 0;
            if (pageCount > 0 && (_sel < pageStart || _sel >= pageStart + pageCount)) _sel = pageStart;
            Font valueFont = FM(13 * s);
            float valueSpacing = 13 * s * 0.06f;
            float longestValue = 0;
            foreach (var set in _settings)
            {
                if (set.Labels == null) continue;
                for (int vi = 0; vi < set.Labels.Length; vi++)
                {
                    // A fixed monospace budget keeps the established settings columns
                    // stable when the automatic renderer's description changes.
                    string lab = set.Key=="renderer"&&vi==0?new string('M',48):set.Labels[vi];
                    if (string.IsNullOrEmpty(lab)) continue;
                    longestValue = Math.Max(longestValue, ArtworkTheme.TextWidth(g, set.Text ? lab : lab.ToUpperInvariant(), valueFont, valueSpacing));
                }
            }
            // (the lists take at most 36% of the width, so the help text keeps the rest; an open list still shows a long choice whole)
            float ctlW = Math.Clamp(longestValue + 72 * s, 260 * s, Math.Max(260 * s, Math.Min(cw - 340 * s, cw * 0.36f)));
            // (2026-12-19) A window narrower than 16:9 (Windows Snap's halves, a tiling window manager): the scale comes from the
            // height, so a long name ran under its control. The controls give up width, down to 42% of the list, until the
            // longest name fits beside them; at 16:9 every name fits and nothing moves. A name that still does not fit
            // shrinks, then ends in "…" (below).
            Font nameFont = FD(24 * s);
            float nameSpacing = 0.24f * s, nameGap = 16 * s, longestName = 0;
            foreach (var set in _settings)
                if (!string.IsNullOrEmpty(set.Label)) longestName = Math.Max(longestName, ArtworkTheme.TextWidth(g, set.Label.ToUpperInvariant(), nameFont, nameSpacing));
            if (cw - 16 * s - nameGap - ctlW < longestName)
                ctlW = Math.Max(Math.Min(ctlW, cw * 0.42f), cw - 16 * s - nameGap - longestName);
            float ctlX = x + cw - ctlW, ctlH = 40 * s;
            _settingRowRects.Clear();

            var rowTops = new float[vis.Length];
            var rowHeads = new string[vis.Length];   // (the section heading over a row, null: none)
            var rowHeadH = new float[vis.Length];
            float headH = 44 * s;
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

            PaintSettingsTabStrip(g, x, cw, active);   // (SettingsTabStrip.cs)

            if (tab < _settingsTabs.Length && string.Equals(_settingsTabs[tab].Name, "Storage", StringComparison.OrdinalIgnoreCase))
            {
                _settingsMaxScroll = 0;
                _settingsScroll = 0;
                if (_storageText.Length == 0 && !_storageBusy) Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = StorageStatusAsync());
                PaintStorageSettings(g, W, H, x, cw, listTop, viewH);
                return;
            }
            if (tab < _settingsTabs.Length && string.Equals(_settingsTabs[tab].Name, "Update", StringComparison.OrdinalIgnoreCase))
            {
                _settingsMaxScroll = 0;
                _settingsScroll = 0;
                PaintUpdateSettings(g, W, H, x, cw, listTop, viewH);
                return;
            }

            _volTrackValid = false;
            var clip = g.Save();
            g.SetClip(new RectangleF(x - 8 * s, listTop, cw + 36 * s, viewH));
            if (pageStart >= rowHeads.Length || rowHeads[pageStart] == null) HLine(g, x, x + cw, listTop + (0 - _settingsScroll));   // (a heading draws the line under itself)
            int openIdx = -1, tipIdx = -1;
            float tipE = 0;
            cursor = pageStart;
            if (tab < _settingsTabs.Length)
            {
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
                    float e = ArtworkTheme.Ease(Hov(id, on));
                    float ry = listTop + (rowTops[i] - _settingsScroll), rh = rowH;
                    bool inView = ry + rh > listTop && ry < listTop + viewH;
                    if (on && inView && _openDropdownKey == null) { tipIdx = i; tipE = e; }
                    var st = PushReveal(g, i + 1);

                    if (rowHeads[i] != null)
                    {   // (small and muted, in the list's own value font: a label for the rows under it, not a title; no hit, no highlight)
                        Font headFont = FM(12 * s);
                        ArtworkTheme.Label(g, rowHeads[i].ToUpperInvariant(), headFont, A(ArtworkTheme.Muted), x + 16 * s, ry - 30 * s, 30 * s, 12 * s * 0.16f);
                        HLine(g, x, x + cw, ry);
                    }
                    RowWash(g, x, ry, cw, rh, e);

                    float lx = x + 16 * s;   // (no row numbers: the name starts just past the hover bar, and a hovered row does not slide)
                    var (names, nf, nsp, nw) = FitName(g, set.Label.ToUpperInvariant(), nameFont, nameSpacing, ctlX - nameGap - lx);
                    float nh = 22 * s * nf.Size / nameFont.Size, nLead = 6 * s, ny = ry + (rh - names.Length * nh - (names.Length - 1) * nLead) / 2;
                    for (int li = 0; li < names.Length; li++)
                        ArtworkTheme.Label(g, names[li], nf, A(enabled ? ArtworkTheme.Text : ArtworkTheme.Dim), lx, ny + li * (nh + nLead), nh, nsp);
                    if (inView) _settingRowRects.Add((set.Key, new RectangleF(lx, ny, nw, names.Length * nh + (names.Length - 1) * nLead), new RectangleF(ctlX, ry + (rh - ctlH) / 2, ctlW, ctlH)));

                    float cy = ry + (rh - ctlH) / 2;
                    string val = ShownValue(set);
                    if (set.Text && inView)
                        _editRects[set.Key] = new Rectangle((int)ctlX, (int)cy, (int)ctlW, (int)ctlH);
                    if (set.Action != null)
                    {
                        ArtworkTheme.ButtonAnimated(g, val.ToUpperInvariant(), ctlX, cy, ctlW, ctlH, s, false,
                            Hov(id + ":dd", enabled && _hover == id + ":dd"), enabled, 13 * s, _alpha, press: Press(id + ":dd"));
                    }
                    else if (set.Slider)
                    {
                        if (inView) PaintVolume(g, ctlX, cy, ctlW, ctlH);
                    }
                    else
                    {
                        float fh = Hov(id + ":dd", enabled && (_hover == id + ":dd" || isOpen));
                        using (var p = ArtworkTheme.Para(ctlX, cy, ctlW, ctlH, 8 * s))
                        {
                            using (var b = new SolidBrush(A(White(14 + (int)(10 * fh))))) g.FillPath(b, p);
                            bool editingBox = set.Text && _editingKey == set.Key;
                        using (var pen = new Pen(A(isOpen || editingBox ? ArtworkTheme.Accent : ArtworkTheme.Mix(ArtworkTheme.Line, White(150), fh)), Math.Max(1, s))) g.DrawPath(pen, p);
                        }
                        bool editing = set.Text && _editingKey == set.Key;
                        bool hint = set.Text && string.IsNullOrEmpty(_iniValues.GetValueOrDefault(set.Key, ""));
                        if (!editing)
                        {
                            var valueClip = g.Save();
                            g.SetClip(new RectangleF(ctlX + 14 * s, cy, Math.Max(1, ctlW - (set.Text ? 28 * s : 52 * s)), ctlH), CombineMode.Intersect);
                            ArtworkTheme.Label(g, FitValue(g, set.Text ? val : val.ToUpperInvariant(), valueFont, valueSpacing, ctlW - (set.Text ? 34 * s : 58 * s)), valueFont, A(!enabled ? ArtworkTheme.Dim : hint ? ArtworkTheme.Muted : ArtworkTheme.Text), ctlX + 20 * s, cy, ctlH, valueSpacing);
                            g.Restore(valueClip);
                        }
                        if (IsSwitch(set))
                        {   // (an On / Off row: a switch, flipped by a click, instead of a list of two)
                            // (the knob sits on the saved value even when the row is dimmed - an ON beside an Off-looking switch read wrong - and only the colour fades)
                            bool isOn = _iniValues.GetValueOrDefault(set.Key, set.Values[0]) == set.Values[0], lit = enabled && isOn;
                            float sw = 34 * s, sh = 18 * s, sx = ctlX + ctlW - 32 * s - sw / 2 - 6 * s, sy = cy + (ctlH - sh) / 2, kr = sh / 2 - 3 * s;
                            using (var b = new SolidBrush(A(lit ? ArtworkTheme.Accent : White(20)))) { g.FillEllipse(b, sx, sy, sh, sh); g.FillEllipse(b, sx + sw - sh, sy, sh, sh); g.FillRectangle(b, sx + sh / 2, sy, sw - sh, sh); }
                            float kx = isOn ? sx + sw - sh / 2 : sx + sh / 2;
                            using (var b = new SolidBrush(A(lit ? ArtworkTheme.Bg : !enabled ? ArtworkTheme.Dim : ArtworkTheme.Mix(ArtworkTheme.Muted, ArtworkTheme.Text, fh)))) g.FillEllipse(b, kx - kr, sy + sh / 2 - kr, kr * 2, kr * 2);
                        }
                        else if (!set.Text)
                        {
                            float chx = ctlX + ctlW - 32 * s, chy = cy + ctlH / 2, ca = 4.5f * s, dir = isOpen ? -1 : 1;
                            using (var pen = new Pen(A(isOpen ? ArtworkTheme.Accent : ArtworkTheme.Mix(ArtworkTheme.Muted, ArtworkTheme.Text, fh)), Math.Max(1.2f, 1.6f * s)))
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
                using (var b = new SolidBrush(ArtworkTheme.Accent)) g.FillRectangle(b, trackX, thumbY, 3 * s, thumbH);
                AddHit("setscroll", trackX - 10 * s, listTop, 24 * s, viewH);
            }


            // (the text box follows its field when the window is resized while it is open, as LauncherForm.Paint.cs; after
            // this frame: a control's size cannot change during the render pass)
            if (_editingKey != null && _settingEdit.IsVisible && _editRects.TryGetValue(_editingKey, out var editAt) && editAt != _editFitted)
            {
                string key = _editingKey;
                Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (_editingKey == key) FitSettingEdit(editAt); });
            }

            if (tipIdx >= 0)
                PaintSettingTip(g, SettingHelp(vis[tipIdx].Key), x + 16 * s, FitName(g, vis[tipIdx].Label.ToUpperInvariant(), nameFont, nameSpacing, ctlX - nameGap - x - 16 * s).Width,
                    ctlX - 24 * s, listTop + (rowTops[tipIdx] - _settingsScroll), rowH, listTop + viewH, tipE, x + cw);

            if (openIdx >= 0)
            {
                float ry = listTop + (rowTops[openIdx] - _settingsScroll);
                PaintDropdown(g, H, vis[openIdx], Array.IndexOf(_settings, vis[openIdx]), ctlX, ry + (rowH - ctlH) / 2, ctlW, ctlH);
            }
        }

        // A row's name in the room left of its control: as it is when it fits (always at 16:9), else smaller, down to 70%,
        // then on two lines at 70% (split between words where the longer line is shortest), each ending in "…" if it
        // still does not fit. (Same in OpenSmash.Launcher's LauncherForm.Paint.cs.)
        (string[] Lines, Font Font, float Spacing, float Width) FitName(Graphics g, string name, Font font, float spacing, float room)
        {
            float w = ArtworkTheme.TextWidth(g, name, font, spacing);
            if (w <= room) return (new[] { name }, font, spacing, w);
            float k = Math.Max(0.7f, MathF.Floor(room / w * 20) / 20);   // (in 5% steps: a few cached fonts, not one per pixel)
            Font small = FD(font.Size * k); float sp = spacing * k;
            if ((w = ArtworkTheme.TextWidth(g, name, small, sp)) <= room) return (new[] { name }, small, sp, w);
            string shown = OpenSmash.Launcher.UiLocale.Text(name);
            string[] words = shown.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string[] lines = { shown };
            float best = float.MaxValue;
            for (int i = 1; i < words.Length; i++)
            {
                string a = string.Join(' ', words[..i]), b = string.Join(' ', words[i..]);
                float m = Math.Max(ArtworkTheme.TextWidth(g, a, small, sp, localize: false), ArtworkTheme.TextWidth(g, b, small, sp, localize: false));
                if (m < best) { best = m; lines = new[] { a, b }; }
            }
            lines = lines.Select(l => FitValue(g, l, small, sp, room)).ToArray();
            return (lines, small, sp, lines.Max(l => ArtworkTheme.TextWidth(g, l, small, sp, localize: false)));
        }
        readonly List<(string Key, RectangleF Name, RectangleF Control)> _settingRowRects = new();   // (this frame's rows: tests/desktop/SettingsChecks.cs)

        // A value wider than its field (a long server address or name) ends in "…" instead of being cut through a letter.
        // (Same in OpenSmash.Launcher's LauncherForm.Paint.cs.)
        string FitValue(Graphics g, string text, Font font, float spacing, float w)
        {
            string shown = OpenSmash.Launcher.UiLocale.Text(text);
            if (ArtworkTheme.TextWidth(g, shown, font, spacing, localize: false) <= w) return text;   // (as before: Label translates it)
            int n = shown.Length;
            while (n > 0 && ArtworkTheme.TextWidth(g, shown[..n].TrimEnd() + "\u2026", font, spacing, localize: false) > w) n--;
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
            using (var b = new SolidBrush(A(ArtworkTheme.Accent))) g.FillRectangle(b, trackX, mid - trackH / 2, trackW * vol / 100f, trackH);
            float r = 7 * s, tx = trackX + trackW * vol / 100f;
            using (var b = new SolidBrush(A(ArtworkTheme.Text))) g.FillEllipse(b, tx - r, mid - r, r * 2, r * 2);
            ArtworkTheme.Label(g, vol.ToString(), FM(13 * s), A(ArtworkTheme.Text), ctlX + ctlW - labelW - 10 * s, cy, ctlH, 13 * s * 0.04f, StringAlignment.Far, labelW);
        }

        void PaintDropdown(Graphics g, int H, Setting set, int idx, float fx, float fy, float fw, float fh)
        {
            float s = _s;
            var vals = set.Values;
            const int MaxRows = SettingsDropdownRows;
            int count = Math.Min(vals.Length, MaxRows);
            string current = _iniValues.GetValueOrDefault(set.Key, vals.Length > 0 ? vals[0] : "");
            {   // (the list column is capped - PaintSettings - so an open list grows to the left until its longest choice fits)
                float want = 0;
                for (int vi = 0; vi < vals.Length; vi++)
                {
                    string opt = set.Labels != null && vi < set.Labels.Length ? set.Labels[vi] : vals[vi];
                    want = Math.Max(want, ArtworkTheme.TextWidth(g, opt.ToUpperInvariant(), FM(13 * s), 13 * s * 0.06f) + 72 * s);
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
            float e = ArtworkTheme.Ease(Clamp01((float)(Now - _ddAt) / 0.25f));

            var st = g.Save();
            float shown = listH * e;
            g.SetClip(new RectangleF(fx - 2 * s, up ? ly + listH - shown : ly, fw + 4 * s, shown + 2 * s), CombineMode.Intersect);
            using (var p = ArtworkTheme.CutCorner(fx, ly, fw, listH, 14 * s))
            {
                using (var b = new SolidBrush(ArtworkTheme.Bg2)) g.FillPath(b, p);
                using (var pen = new Pen(White(60), Math.Max(1, s))) g.DrawPath(pen, p);
            }
            for (int r = 0; r < count; r++)
            {
                int vi = _ddFirst + r;
                float iy = ly + 4 * s + r * itemH;
                bool hot = _dropdownHoverIndex == vi, sel = vals[vi] == current;
                if (hot)
                {
                    using (var b = new SolidBrush(Color.FromArgb(46, ArtworkTheme.Accent))) g.FillRectangle(b, fx + 1, iy, fw - 2, itemH);
                    using (var b = new SolidBrush(ArtworkTheme.Accent)) g.FillRectangle(b, fx + 1, iy, 3 * s, itemH);
                }
                string opt = set.Labels != null && vi < set.Labels.Length ? set.Labels[vi] : vals[vi];
                var optClip = g.Save();
                g.SetClip(new RectangleF(fx + 14 * s, iy, Math.Max(1, fw - 48 * s), itemH), CombineMode.Intersect);
                ArtworkTheme.Label(g, opt.ToUpperInvariant(), FM(13 * s), hot || sel ? ArtworkTheme.Text : ArtworkTheme.Muted, fx + 20 * s, iy, itemH, 13 * s * 0.06f);
                g.Restore(optClip);
                if (sel)
                    using (var b = new SolidBrush(ArtworkTheme.Accent))
                        g.FillPolygon(b, new[] { new PointF(fx + fw - 28 * s, iy + itemH / 2 - 4 * s), new PointF(fx + fw - 18 * s, iy + itemH / 2 - 4 * s), new PointF(fx + fw - 21 * s, iy + itemH / 2 + 4 * s), new PointF(fx + fw - 31 * s, iy + itemH / 2 + 4 * s) });
                AddHit($"set:{idx}:opt:{vi}", fx, iy, fw, itemH);
            }
            if (vals.Length > MaxRows)
            {
                float trackH = count * itemH, thumbH = trackH * MaxRows / vals.Length;
                float thumbY = ly + 4 * s + (trackH - thumbH) * _ddFirst / (vals.Length - MaxRows);
                using var b = new SolidBrush(ArtworkTheme.Accent);
                g.FillRectangle(b, fx + fw - 5 * s, thumbY, 2 * s, thumbH);
            }
            g.Restore(st);
        }

        void PaintStorageSettings(Graphics g, int W, int H, float x, float cw, float listTop, float viewH)
        {
            float s = _s;
            var st = PushFade(g, Up((float)(Now - _viewAt), 0.2f), 16 * s);
            float cwIn = cw;   // (2026-12-20: as wide as the other tabs' rows, so the group's row at the right sits over its edge; the text keeps a readable width)
            // (2026-12-20, as the Windows launcher's Storage card) Save disk space, an On / Off row between the text and the
            // buttons: macOS builds don't read the data in place (tools/build_game.py data_in_place), so it has none.
            bool saveRow = SaveDiskSupported && Project != null;
            float saveH = saveRow ? 78 * s : 0;
            float pad = 30 * s;
            float textW = Math.Min(cwIn - pad * 2, 660 * s);
            string text = _storageText.Length > 0 ? _storageText : "The game's files (dump) and the compiled game (build) take tens of GB. They can live on another drive: the move leaves a link in their place.";
            // (as tall as what it holds, as the Update card: no empty band between the text and the buttons)
            float textH;
            using (var sf = new StringFormat { Trimming = StringTrimming.EllipsisWord, FormatFlags = StringFormatFlags.LineLimit })
                textH = Math.Max(44 * s, g.MeasureString(OpenSmash.Launcher.UiLocale.Text(text), FB(14 * s), (int)Math.Max(1, textW), sf).Height + 4 * s);
            // (2026-12-19) A card narrower than its two buttons (a window narrower than 16:9): Refresh on a row of its own above
            // Move, each no wider than the card. At 16:9 they share one row as before.
            float bh = 44 * s, gap = 12 * s, inner = cwIn - pad * 2, wMove = 260 * s, wRef = 150 * s;
            bool stack = wRef + gap + wMove > inner;
            float extra = stack ? bh + gap : 0, kMove = stack ? Math.Min(1, inner / wMove) : 1;
            wMove *= kMove;
            float ch = Math.Min(viewH, 118 * s + saveH + textH + extra);
            using (var p = ArtworkTheme.CutCorners(x, listTop, cwIn, ch, 18 * s))
            {
                using (var b = new SolidBrush(A(White(10)))) g.FillPath(b, p);
                using (var pen = new Pen(A(ArtworkTheme.Line), Math.Max(1, s))) g.DrawPath(pen, p);
            }
            ArtworkTheme.DrawWrapped(g, text, FB(14 * s), A(ArtworkTheme.Muted), x + pad, listTop + 28 * s, textW, Math.Max(0, ch - 118 * s - saveH - extra));
            float by = listTop + ch - bh - 28 * s, byRef = by - extra;
            float xMove = x + cwIn - pad - wMove, xRef = stack ? x + cwIn - pad - wRef : xMove - gap - wRef;
            bool can = !_storageBusy;
            if (saveRow)
            {
                // config/save_disk.txt (OpenSmash.Core DiskSpace.cs), read by the installer and every update's build. Off by default.
                bool on = SaveDiskOn;
                float sy = byRef - saveH, wSw = 150 * s, hSw = 40 * s, xSw = x + cwIn - pad - wSw;
                HLine(g, x + pad, x + cwIn - pad, sy);
                ArtworkTheme.DrawText(g, "Save disk space", FB(15 * s), A(ArtworkTheme.Text), x + pad, sy + 8 * s, xSw - x - pad - 16 * s, 22 * s, StringAlignment.Near, StringAlignment.Near);
                ArtworkTheme.DrawWrapped(g, "About 14 GB less. Don't move your game files. Applies at the next build.",
                    FB(12 * s), A(ArtworkTheme.Muted), x + pad, sy + 32 * s, xSw - x - pad - 16 * s, saveH - 36 * s);
                // (the settings rows' On / Off box and switch, not a button)
                float ySw = sy + (saveH - hSw) / 2, fh = Hov("storage:save_disk", _hover == "storage:save_disk");
                using (var p = ArtworkTheme.Para(xSw, ySw, wSw, hSw, 8 * s))
                {
                    using (var b = new SolidBrush(A(White(14 + (int)(10 * fh))))) g.FillPath(b, p);
                    using (var pen = new Pen(A(ArtworkTheme.Mix(ArtworkTheme.Line, White(150), fh)), Math.Max(1, s))) g.DrawPath(pen, p);
                }
                ArtworkTheme.Label(g, on ? "ON" : "OFF", FM(13 * s), A(ArtworkTheme.Text), xSw + 20 * s, ySw, hSw, 13 * s * 0.06f);
                float sw = 34 * s, sh = 18 * s, kx0 = xSw + wSw - 32 * s - sw / 2 - 6 * s, ky = ySw + (hSw - sh) / 2, kr = sh / 2 - 3 * s;
                using (var b = new SolidBrush(A(on ? ArtworkTheme.Accent : White(20)))) { g.FillEllipse(b, kx0, ky, sh, sh); g.FillEllipse(b, kx0 + sw - sh, ky, sh, sh); g.FillRectangle(b, kx0 + sh / 2, ky, sw - sh, sh); }
                float kx = on ? kx0 + sw - sh / 2 : kx0 + sh / 2;
                using (var b = new SolidBrush(A(on ? ArtworkTheme.Bg : ArtworkTheme.Mix(ArtworkTheme.Muted, ArtworkTheme.Text, fh)))) g.FillEllipse(b, kx - kr, ky + sh / 2 - kr, kr * 2, kr * 2);
                AddHit("storage:save_disk", xSw, ySw, wSw, hSw);
            }
            ArtworkTheme.ButtonAnimated(g, "REFRESH", xRef, byRef, wRef, bh, s, false, Hov("storage:refresh", can && _hover == "storage:refresh"), can, 12 * s, _alpha, press: Press("storage:refresh"));
            if (can) AddHit("storage:refresh", xRef, byRef, wRef, bh);
            ArtworkTheme.ButtonAnimated(g, _storageBusy ? "WORKING…" : "MOVE TO ANOTHER DRIVE", xMove, by, wMove, bh, s, true, Hov("storage:move", can && _hover == "storage:move"), can, 13 * s * kMove, _alpha, press: Press("storage:move"));
            if (can) AddHit("storage:move", xMove, by, wMove, bh);
            PopFade(g, st);
        }

        void PaintUpdateSettings(Graphics g, int W, int H, float x, float cw, float listTop, float viewH)
        {
            float s = _s;
            var st = PushFade(g, Up((float)(Now - _viewAt), 0.2f), 16 * s);
            float cwIn = cw;   // (2026-12-20: as wide as the other tabs' rows, so the group's row at the right sits over its edge; the text keeps a readable width)
            float pad = 30 * s, bh = 44 * s, gap = 12 * s, inner = cwIn - pad * 2;
            float textW = Math.Min(cwIn - pad * 2, 660 * s);
            float wApply = 150 * s, wCheck = 210 * s, wBuild = 220 * s;
            bool showApply = _updateState == "available" || _updateApplying;
            // (2026-12-19) A card narrower than its buttons' row (a window narrower than 16:9, Windows Snap): Build on a row of
            // its own above the others, and a row still too wide shrinks to the card. At 16:9 the row fits as before.
            float rowW = wCheck + (showApply ? gap + wApply : 0);
            bool stack = wBuild + gap + rowW > inner;
            float gaps = showApply ? gap : 0, k = stack ? Math.Min(1, (inner - gaps) / (rowW - gaps)) : 1, kBuild = Math.Min(1, inner / wBuild), extra = stack ? bh + gap : 0;
            // (as tall as what it holds, top to bottom: the message, the detail, the version lines, then the buttons. A fixed
            // height left an empty band under a one-line message)
            string message = string.IsNullOrEmpty(_updateMessage) ? "Check GitHub for a newer version of OpenSmash. Play is paused while an update installs." : _updateMessage;
            float Measure(string text, Font font, float cap)
            {
                using var sf = new StringFormat { Trimming = StringTrimming.EllipsisWord, FormatFlags = StringFormatFlags.LineLimit };
                return Math.Min(cap, g.MeasureString(OpenSmash.Launcher.UiLocale.Text(text), font, (int)Math.Max(1, textW), sf).Height + 2 * s);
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
            using (var p = ArtworkTheme.CutCorners(x, listTop, cwIn, ch, 18 * s))
            {
                using (var b = new SolidBrush(A(White(10)))) g.FillPath(b, p);
                using (var pen = new Pen(A(ArtworkTheme.Line), Math.Max(1, s))) g.DrawPath(pen, p);
            }
            string status; Color color;
            switch (_updateState)
            {
                case "checking": status = "CHECKING GITHUB\u2026"; color = ArtworkTheme.Muted; break;
                case "updating": status = "UPDATING OPENSMASH\u2026"; color = ArtworkTheme.Accent; break;
                case "available": status = _updateBehind == 1 ? "1 NEW COMMIT" : $"{_updateBehind} NEW COMMITS"; color = ArtworkTheme.Accent; break;
                case "uptodate": status = "UP TO DATE"; color = ArtworkTheme.Text; break;
                case "error": status = "COULD NOT CHECK"; color = ArtworkTheme.Muted; break;
                default: status = "NOT CHECKED YET"; color = ArtworkTheme.Dim; break;
            }
            ArtworkTheme.Label(g, status, FD(34 * s), A(color), x + pad, listTop + 24 * s, 34 * s, 0.34f * s);
            ArtworkTheme.DrawWrapped(g, message, FB(15 * s), A(ArtworkTheme.Muted), x + pad, ty, textW, 64 * s);
            if (!string.IsNullOrEmpty(_updateDetail)) ArtworkTheme.DrawWrapped(g, _updateDetail, FB(13 * s), A(ArtworkTheme.Dim), x + pad, detailY, textW, detailH);
            // (the three versions a report asks for: OpenSmash.Core.VersionInfo; the game's Esc menu shows them too)
            if (Project != null) ArtworkTheme.Label(g, OpenSmash.Core.VersionInfo.Line(Project.Root), FM(12 * s), A(ArtworkTheme.Dim), x + pad, verY, 16 * s, 12 * s * 0.08f);
            if (commits)
            {
                Font vf = FM(12 * s);
                string versions = $"THIS COPY  {(_updateLocal.Length > 0 ? ShortCommit(_updateLocal) : "?")}   \u00B7   GITHUB  {(_updateHead.Length > 0 ? ShortCommit(_updateHead) : "?")}";
                ArtworkTheme.Label(g, versions, vf, A(ArtworkTheme.Dim), x + pad, verY + 22 * s, 16 * s, 12 * s * 0.08f);
            }
            if (stack) { wCheck *= k; wApply *= k; wBuild *= kBuild; } else kBuild = 1;
            float xApply = stack ? x + pad + wCheck + gap : x + cwIn - pad - wApply;
            // (the buttons end at the card's right edge, the main one last, as on Storage and DLC)
            float xCheck = stack ? x + pad : (showApply ? xApply - gap : x + cwIn - pad) - wCheck;
            float xBuild = stack ? x + pad : xCheck - gap - wBuild;
            bool canCheck = !_updateChecking && !_updateApplying;
            // Rebuild action (main's update:build, tools/rebuild-all.ps1): MainWindow.RebuildAll.
            bool canBuild = !Busy && canCheck;
            ArtworkTheme.ButtonAnimated(g, "BUILD GAME + LAUNCHER", xBuild, byBuild, wBuild, bh, s, false, Hov("update:build", canBuild && _hover == "update:build"), canBuild, 11 * s * kBuild, _alpha, press: Press("update:build"));
            if (canBuild) AddHit("update:build", xBuild, byBuild, wBuild, bh);
            ArtworkTheme.ButtonAnimated(g, _updateState == "checking" ? "CHECKING\u2026" : "CHECK FOR UPDATE", xCheck, by, wCheck, bh, s, !showApply, Hov("update:check", canCheck && _hover == "update:check"), canCheck, 12 * s * k, _alpha, press: Press("update:check"));
            if (canCheck) AddHit("update:check", xCheck, by, wCheck, bh);
            bool canApply = _updateState == "available" && !_updateApplying && !_updateChecking;
            if (showApply)
            {
                ArtworkTheme.ButtonAnimated(g, _updateApplying ? "UPDATING\u2026" : "UPDATE", xApply, by, wApply, bh, s, true, Hov("update:apply", canApply && _hover == "update:apply"), canApply, 13 * s * k, _alpha, press: Press("update:apply"));
                if (canApply) AddHit("update:apply", xApply, by, wApply, bh);
            }
            PopFade(g, st);
        }

        void PaintMods(Graphics g, int W, int H)
        {
            float s = _s, x = Gutter * s, cw = W - 2 * x;
            PaintSectionHead(g, "02 / MODS", "MODS");

            // (2026-12-20) One row of buttons where four cards were (their tags and lines said the titles again): BROWSE MODS
            // filled, the others outlined; the list gets the room. ADD MOD came up from the row of buttons under the list, which
            // is gone: REMOVE is the x on a mod's row, OPEN FOLDER a link over the list, REBUILD PLUGINS is on the Plugins page.
            {
                var st = PushReveal(g, 0);
                float by = ContentTop * s, bh = 36 * s, bx = x, px = 12 * s;
                var ids = ModActionIds;
                var labels = new[] { "BROWSE MODS", "ADD MOD", "CHECK MODS", "PLUGINS", "SHARE MODS" };
                for (int i = 0; i < ids.Length && i < ModActionCount; i++)
                {
                    float bw = ArtworkTheme.TextWidth(g, labels[i], FM(px), px * 0.12f) + 40 * s;
                    bool keyHot = _keys && _sel == i;
                    bool enabled = ids[i] != "act:add" || !Busy;
                    ArtworkTheme.ButtonAnimated(g, labels[i], bx, by, bw, bh, s, i == 0, Hov(ids[i], enabled && (_hover == ids[i] || keyHot)), enabled, px, _alpha, press: Press(ids[i]));
                    if (enabled) AddHit(ids[i], bx, by, bw, bh);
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
                if (_mods.Count == 0)
                    ArtworkTheme.Label(g, "INSTALLED  (0)", hf, A(ArtworkTheme.Dim), x, hy, hh, sp);
                else
                {
                    // (2026-12-20) Finding a mod in a long list: a search box (typing anywhere on the page goes to it) and
                    // ALL / ON / OFF / WARNINGS with their counts, where INSTALLED (n) was. BuildModLines keeps the rows that fit.
                    float fw = 190 * s;
                    bool typing = _modFind.Length > 0 || _modFindOn;
                    float fe = ArtworkTheme.Ease(Hov("modfind", _hover == "modfind" || typing));
                    using (var p = ArtworkTheme.Para(hx, hy, fw, hh, 6 * s))
                    {
                        using (var b = new SolidBrush(A(White(10 + (int)(8 * fe))))) g.FillPath(b, p);
                        using (var pen = new Pen(A(typing ? ArtworkTheme.Accent : ArtworkTheme.Mix(ArtworkTheme.Line, White(150), fe)), Math.Max(1, s))) g.DrawPath(pen, p);
                    }
                    float gx = hx + 17 * s, gy = hy + hh / 2 - s, gr = 4 * s;
                    using (var pen = new Pen(A(ArtworkTheme.Muted), Math.Max(1.2f, 1.4f * s)))
                    {
                        g.DrawEllipse(pen, gx - gr, gy - gr, gr * 2, gr * 2);
                        g.DrawLine(pen, gx + gr * 0.75f, gy + gr * 0.75f, gx + gr * 1.8f, gy + gr * 1.8f);
                    }
                    float fx = hx + 32 * s, fmax = fw - 32 * s - 28 * s;
                    if (!typing) ArtworkTheme.Label(g, OpenSmash.Launcher.UiLocale.Text("Search").ToUpperInvariant(), hf, A(ArtworkTheme.Dim), fx, hy, hh, sp);
                    else
                    {
                        var ff = FB(13 * s);
                        float fwid = _modFind.Length == 0 ? 0 : g.MeasureString(_modFind, ff).Width;
                        float shown = Math.Min(fwid, fmax);
                        var fc = g.Save();
                        g.SetClip(new RectangleF(fx, hy, fmax, hh), CombineMode.Intersect);
                        ArtworkTheme.DrawText(g, _modFind, ff, A(ArtworkTheme.Text), fx - (fwid - shown), hy, fwid + 4 * s, hh);   // (a long one shows its end)
                        g.Restore(fc);
                        using var caret = new SolidBrush(A(ArtworkTheme.Accent));
                        g.FillRectangle(caret, fx + shown + s, hy + 5 * s, Math.Max(1, 1.5f * s), hh - 10 * s);
                    }
                    AddHit("modfind", hx, hy, fw - 28 * s, hh);
                    if (_modFind.Length > 0)
                    {
                        float cxx = hx + fw - 17 * s, cyy = hy + hh / 2, ca = 3.5f * s;
                        float ce = ArtworkTheme.Ease(Hov("modfind:clear", _hover == "modfind:clear"));
                        using var pen = new Pen(A(ArtworkTheme.Mix(ArtworkTheme.Muted, ArtworkTheme.Text, ce)), Math.Max(1.2f, 1.4f * s));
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
                        float te = ArtworkTheme.Ease(Hov(id, _hover == id));
                        float w1 = ArtworkTheme.Label(g, OpenSmash.Launcher.UiLocale.Text(ModShowNames[i]).ToUpperInvariant(), FM(11 * s, on), A(on ? ArtworkTheme.Text : ArtworkTheme.Mix(ArtworkTheme.Dim, ArtworkTheme.Text, te)), hx, hy, hh, sp);
                        float w2 = ArtworkTheme.Label(g, _modCounts[i].ToString(), hf, A(on ? ArtworkTheme.Muted : ArtworkTheme.Dim), hx + w1 + 6 * s, hy, hh, sp);
                        if (on) using (var b = new SolidBrush(A(ArtworkTheme.Accent))) g.FillRectangle(b, hx, hy + hh - 2 * s, w1 - sp, Math.Max(1, 2 * s));
                        AddHit(id, hx - 8 * s, hy, w1 + w2 + 22 * s, hh);
                        hx += w1 + w2 + 26 * s;
                    }
                }
                // (the mods folder: a link here, where the ON column's name was - the switches say ON / OFF themselves)
                {
                    float lw = ArtworkTheme.TextWidth(g, "OPEN FOLDER", hf, sp), lx = x + cw - lw;
                    float lh = ArtworkTheme.Ease(Hov("act:open", _hover == "act:open"));
                    ArtworkTheme.Label(g, "OPEN FOLDER", hf, A(ArtworkTheme.Mix(ArtworkTheme.Muted, ArtworkTheme.Text, lh)), lx, hy, hh, sp);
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
                using (var pen = new Pen(A(ArtworkTheme.Dim), Math.Max(1, 1.5f * s))) g.DrawPath(pen, path);
                g.Restore(ps);
                ArtworkTheme.Label(g, "Find some with Browse mods above. New ones turn on by themselves.", FB(15 * s), A(ArtworkTheme.Muted), x, top + 34 * s + b.Height + 14 * s, 22 * s);
                PopFade(g, st);
            }
            else if (_modLines.Count == 0 && _mods.Count > 0 && _modsChecked)
            {
                var st = PushReveal(g, 3);
                ArtworkTheme.Label(g, "No mods match.", FB(15 * s), A(ArtworkTheme.Muted), x, top + 18 * s, 22 * s);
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
                float e = ArtworkTheme.Ease(Math.Max(Hov(id, over), sel ? 1 : 0));
                RowWash(g, x, ry, cw, rowH, e, sel ? 0.2f : 0.14f);
                if (sel) using (var b = new SolidBrush(A(ArtworkTheme.Accent))) g.FillRectangle(b, x, ry, 3 * s, rowH);
                float indent = m.Child ? 36 * s : 0;
                float thumb = m.Child ? 0 : 24 * s;
                float tx = x + 14 * s + indent;   // (2026-12-19) a hovered row no longer slides right
                if (m.Header)
                {
                    float cy = ry + rowH / 2, ca = 5 * s;
                    using var pen = new Pen(A(ArtworkTheme.Muted), Math.Max(1.4f, 1.6f * s));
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
                        using var b = new SolidBrush(A(ArtworkTheme.Bg2));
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
                float titleW = Math.Min(textW, g.MeasureString(m.Title, titleFont).Width + 6 * s);
                ArtworkTheme.DrawText(g, m.Title, titleFont, A(m.Enabled || m.Mixed ? ArtworkTheme.Text : ArtworkTheme.Dim), tx, ry, titleW, rowH);
                float bx = tx + titleW + 14 * s;
                string meta = !string.IsNullOrEmpty(m.Sub) ? m.Sub : m.Meta;
                if (!string.IsNullOrEmpty(meta) && bx < limit - 40 * s)
                {
                    var mf = FM(11 * s);
                    float mw = Math.Min(limit - bx, ArtworkTheme.TextWidth(g, meta, mf, 0.08f * s) + 4 * s);
                    var mc = g.Save();
                    g.SetClip(new RectangleF(bx, ry, Math.Max(1, mw), rowH), CombineMode.Intersect);
                    ArtworkTheme.Label(g, meta, mf, A(ArtworkTheme.Dim), bx, ry, rowH, 0.08f * s);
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
                    if (m.Online == "unsafe") Chip("NOT ONLINE SAFE", Color.FromArgb(56, 255, 59, 48), ArtworkTheme.Bad);
                    else if (m.Online == "same") Chip("EVERYONE NEEDS IT", Color.FromArgb(48, 255, 194, 26), ArtworkTheme.Warn);
                    else if (m.Online == "caution") Chip("CHECK BEFORE ONLINE", Color.FromArgb(48, 255, 194, 26), ArtworkTheme.Warn);
                    if (m.Code == "waiting") Chip("PLUGIN NOT BUILT", Color.FromArgb(56, 255, 59, 48), ArtworkTheme.Bad);
                    if (m.Skipped > 0) Chip(m.Skipped + " NOT LOADED", Color.FromArgb(56, 255, 59, 48), ArtworkTheme.Bad);
                }
                if ((over || sel) && !Busy)
                {
                    float rh = ArtworkTheme.Ease(Hov(removeId, _hover == removeId));
                    float rcx = removeX + removeW / 2, rcy = ry + rowH / 2, ra = 4.5f * s;
                    using var pen = new Pen(A(ArtworkTheme.Mix(ArtworkTheme.Dim, ArtworkTheme.Bad, rh)), Math.Max(1.4f, 1.6f * s));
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
                    float fh = ArtworkTheme.Ease(Hov(ddId, _hover == ddId || isOpen));
                    using (var p = ArtworkTheme.Para(ddX, ddY, pickW, ddH, 6 * s))
                    {
                        using (var b = new SolidBrush(A(White(14 + (int)(10 * fh))))) g.FillPath(b, p);
                        using (var pen = new Pen(A(isOpen ? ArtworkTheme.Accent : ArtworkTheme.Mix(ArtworkTheme.Line, White(150), fh)), Math.Max(1, s)))
                            g.DrawPath(pen, p);
                    }
                    int ai = Math.Clamp(m.Active, 0, m.Variants.Length - 1);
                    string label = (m.Variants[ai] ?? "").ToUpperInvariant();
                    var ddClip = g.Save();
                    g.SetClip(new RectangleF(ddX + 10 * s, ddY, Math.Max(1, pickW - 36 * s), ddH), CombineMode.Intersect);
                    ArtworkTheme.Label(g, label, FM(11 * s, true), A(m.Enabled ? ArtworkTheme.Text : ArtworkTheme.Muted), ddX + 12 * s, ddY, ddH, 0);
                    g.Restore(ddClip);
                    float chx = ddX + pickW - 18 * s, chy = ddY + ddH / 2, ca = 4 * s, dir = isOpen ? -1 : 1;
                    using (var pen = new Pen(A(isOpen ? ArtworkTheme.Accent : ArtworkTheme.Mix(ArtworkTheme.Muted, ArtworkTheme.Text, fh)), Math.Max(1.2f, 1.6f * s)))
                        g.DrawLines(pen, new[] { new PointF(chx - ca, chy - ca * 0.5f * dir), new PointF(chx, chy + ca * 0.5f * dir), new PointF(chx + ca, chy - ca * 0.5f * dir) });
                    float ddHitTop = Math.Max(ddY, top), ddHitH = Math.Min(ddY + ddH, listBottom) - ddHitTop;
                    if (ddHitH > 0) AddHit(ddId, ddX, ddHitTop, pickW, ddHitH);
                    if (isOpen) { openPick = i; openPickX = ddX; openPickY = ddY; openPickW = pickW; openPickH = ddH; }
                }
                using (var pth = ArtworkTheme.Para(txx, tyy, tw, 24 * s, 6 * s))
                {
                    if (m.Enabled) using (var b = new SolidBrush(A(ArtworkTheme.Text))) g.FillPath(b, pth);
                    using (var pen = new Pen(A(m.Enabled ? ArtworkTheme.Text : ArtworkTheme.Line), Math.Max(1, s))) g.DrawPath(pen, pth);
                }
                ArtworkTheme.Label(g, toggle, FM(11 * s, true), A(m.Enabled ? ArtworkTheme.Bg : ArtworkTheme.Muted), txx, tyy, 24 * s, 0, StringAlignment.Center, tw);
                HLine(g, x, x + cw, ry + rowH);
                float hitTop = Math.Max(ry, top), hitH = Math.Min(ry + rowH, listBottom) - hitTop;
                if (hitH > 0)
                {
                    AddHit(id, x, hitTop, Math.Max(8 * s, removeX - x), hitH);
                    if (m.Header) AddHit("modopen:" + i, x, hitTop, removeX - x, hitH);
                    if (!Busy) AddHit(removeId, removeX, hitTop, removeW + 4 * s, hitH);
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
                using (var b = new SolidBrush(ArtworkTheme.Accent)) g.FillRectangle(b, trackX, thumbY, 3 * s, thumbH);
                AddHit("modscroll", trackX - 10 * s, top, 24 * s, trackH);
            }
            else
                _modMaxScroll = 0;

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
            float e = ArtworkTheme.Ease(Clamp01((float)(Now - _ddAt) / 0.25f));

            var st = g.Save();
            float shown = listH * e;
            g.SetClip(new RectangleF(fx - 2 * s, up ? ly + listH - shown : ly, fw + 4 * s, shown + 2 * s), CombineMode.Intersect);
            using (var p = ArtworkTheme.CutCorner(fx, ly, fw, listH, 14 * s))
            {
                using (var b = new SolidBrush(ArtworkTheme.Bg2)) g.FillPath(b, p);
                using (var pen = new Pen(White(60), Math.Max(1, s))) g.DrawPath(pen, p);
            }
            for (int r = 0; r < count; r++)
            {
                int vi = _ddFirst + r;
                float iy = ly + 4 * s + r * itemH;
                bool hot = _dropdownHoverIndex == vi, sel = vi == current;
                if (hot)
                {
                    using (var b = new SolidBrush(Color.FromArgb(46, ArtworkTheme.Accent))) g.FillRectangle(b, fx + 1, iy, fw - 2, itemH);
                    using (var b = new SolidBrush(ArtworkTheme.Accent)) g.FillRectangle(b, fx + 1, iy, 3 * s, itemH);
                }
                string opt = (vals[vi] ?? "").ToUpperInvariant();
                var optClip = g.Save();
                g.SetClip(new RectangleF(fx + 14 * s, iy, Math.Max(1, fw - 48 * s), itemH), CombineMode.Intersect);
                ArtworkTheme.Label(g, opt, FM(13 * s), hot || sel ? ArtworkTheme.Text : ArtworkTheme.Muted, fx + 20 * s, iy, itemH, 13 * s * 0.06f);
                g.Restore(optClip);
                if (sel)
                    using (var b = new SolidBrush(ArtworkTheme.Accent))
                        g.FillPolygon(b, new[] { new PointF(fx + fw - 28 * s, iy + itemH / 2 - 4 * s), new PointF(fx + fw - 18 * s, iy + itemH / 2 - 4 * s), new PointF(fx + fw - 21 * s, iy + itemH / 2 + 4 * s), new PointF(fx + fw - 31 * s, iy + itemH / 2 + 4 * s) });
                AddHit($"modpick:opt:{vi}", fx, iy, fw, itemH);
            }
            if (vals.Length > MaxRows)
            {
                float trackH = count * itemH, thumbH = trackH * MaxRows / vals.Length;
                float thumbY = ly + 4 * s + (trackH - thumbH) * _ddFirst / (vals.Length - MaxRows);
                using var b = new SolidBrush(ArtworkTheme.Accent);
                g.FillRectangle(b, fx + fw - 5 * s, thumbY, 2 * s, thumbH);
            }
            g.Restore(st);
        }

        void PaintSetupModding(Graphics g, int W, int H)
        {
            float s = _s, x = Gutter * s, cw = W - 2 * x;
            PaintSectionHead(g, "02 / MODS", "PLUGINS");

            {
                var st = PushReveal(g, 0);
                ArtworkTheme.DrawWrapped(g, "Plugins that some movesets and new fighters need.",
                    FB(16 * s), A(ArtworkTheme.Muted), x, ContentTop * s - 4 * s, cw, 52 * s);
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
                    if (custom) Badge(g, "CUSTOM", x, ry + (rowH - 20 * s) / 2, Color.FromArgb(255, 34, 197, 94), ArtworkTheme.Bg);
                    else if (items[i].Fetched) Badge(g, "FETCHED", x, ry + (rowH - 20 * s) / 2, ArtworkTheme.Text, ArtworkTheme.Bg);
                    else Badge(g, "MISSING", x, ry + (rowH - 20 * s) / 2, Color.Empty, ArtworkTheme.Muted, outline: true);
                    ArtworkTheme.Label(g, label, FB(15 * s), A(items[i].Fetched || custom ? ArtworkTheme.Text : ArtworkTheme.Muted), x + 104 * s, ry, rowH);
                    HLine(g, x, x + cw, ry + rowH);
                }
                PopFade(g, st);
            }

            float barY = listY + items.Length * rowH + 34 * s;
            {
                var st = PushReveal(g, 2);
                var f = FM(12 * s);
                ArtworkTheme.Label(g, string.IsNullOrEmpty(_setupStep) ? "PROGRESS" : _setupStep.ToUpperInvariant(), f, A(ArtworkTheme.Muted), x, barY - 24 * s, 18 * s, 1.4f * s);
                ArtworkTheme.Label(g, $"{_setupProgress}%", FM(12 * s, true), A(ArtworkTheme.Text), 0, barY - 24 * s, 18 * s, 1.4f * s, StringAlignment.Far, x + cw);
                DrawBar(g, x, barY, cw, 8 * s, _setupProgress / 100f, ArtworkTheme.Accent);
                PopFade(g, st);
            }

            float logY = barY + 26 * s, logH = H - 124 * s - logY;
            if (logH > 30 * s)
            {
                var st = PushReveal(g, 3);
                using (var b = new SolidBrush(A(ArtworkTheme.Bg2))) g.FillRectangle(b, x, logY, cw, logH);
                using (var pen = new Pen(A(ArtworkTheme.Line), Math.Max(1, s))) g.DrawRectangle(pen, x, logY, cw, logH);
                float lh = 16 * s;
                var lines = _setupLog.Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
                int n = Math.Max(0, (int)((logH - 20 * s) / lh));
                var shown = lines.Skip(Math.Max(0, lines.Length - n)).ToArray();
                if (shown.Length == 0)
                    ArtworkTheme.Label(g, "THE LOG SHOWS UP HERE.", FM(11.5f * s), A(ArtworkTheme.Dim), x + 14 * s, logY + 10 * s, lh, 1.2f * s);
                for (int i = 0; i < shown.Length; i++)
                    ArtworkTheme.DrawText(g, shown[i], FM(11.5f * s), A(ArtworkTheme.Dim), x + 14 * s, logY + 10 * s + i * lh, cw - 28 * s, lh);
                PopFade(g, st);
            }

            {
                var st = PushReveal(g, 4);
                float bx = x, by = H - 104 * s, bh = 46 * s;
                var f = FB(13 * s, true);
                string a = "DOWNLOAD MISSING", b = "DOWNLOAD AGAIN", cbtn = "ADD PLUGINS", d = "REBUILD PLUGINS";
                float wa = ArtworkTheme.TextWidth(g, a, f, 1.3f * s) + 52 * s;
                float wb = ArtworkTheme.TextWidth(g, b, f, 1.3f * s) + 52 * s;
                float wc = ArtworkTheme.TextWidth(g, cbtn, f, 1.3f * s) + 52 * s;
                float wd = ArtworkTheme.TextWidth(g, d, f, 1.3f * s) + 52 * s;
                bool busy = _setupModding;
                ArtworkTheme.ButtonAnimated(g, a, bx, by, wa, bh, s, true, Hov("setup_start", _hover == "setup_start"), !busy, 13 * s, _alpha, press: Press("setup_start"));
                if (!busy) AddHit("setup_start", bx, by, wa, bh);
                ArtworkTheme.ButtonAnimated(g, b, bx + wa + 12 * s, by, wb, bh, s, false, Hov("setup_again", _hover == "setup_again"), !busy, 13 * s, _alpha, press: Press("setup_again"));
                if (!busy) AddHit("setup_again", bx + wa + 12 * s, by, wb, bh);
                float xc = bx + wa + 12 * s + wb + 12 * s;
                ArtworkTheme.ButtonAnimated(g, cbtn, xc, by, wc, bh, s, false, Hov("setup_add", _hover == "setup_add"), !busy, 13 * s, _alpha, press: Press("setup_add"));
                if (!busy) AddHit("setup_add", xc, by, wc, bh);
                // (2026-12-20: from under the Mods list; it rebuilds the plugins that mods bring. Left out when the window is too narrow for it)
                float xd = xc + wc + 12 * s;
                bool canRebuild = !busy && !Busy;
                if (xd + wd <= x + cw)
                {
                    ArtworkTheme.ButtonAnimated(g, d, xd, by, wd, bh, s, false, Hov("act:rebuild", canRebuild && _hover == "act:rebuild"), canRebuild, 13 * s, _alpha, press: Press("act:rebuild"));
                    if (canRebuild) AddHit("act:rebuild", xd, by, wd, bh);
                }
                PopFade(g, st);
            }
        }

        void PaintSharePrompt(Graphics g, int W, int H)
        {
            float s = _s, e = ArtworkTheme.Ease(Clamp01((float)(Now - _sharePromptAt) / 0.4f));
            using (var b = new SolidBrush(Color.FromArgb((int)(200 * e), 5, 5, 5))) g.FillRectangle(b, 0, 0, W, H);
            AddHit("share_prompt:block", 0, 0, W, H);
            var st = PushFade(g, e, 24 * s);
            string body = "Send your mods to a friend as a code or a file, or install a friend's. The mods download from GameBanana.";
            float mw = 700 * s, bodyH = BodyHeight(g, body, FB(15 * s), mw);
            // (2026-12-20) two rows, each a code (one line of text to paste in a chat) or a file: yours out, a friend's in
            float rowH = 54 * s;
            float mh = Math.Min(H - 40 * s, PromptHeight(bodyH, H) + 2 * rowH), mx = (W - mw) / 2, my = (H - mh) / 2;
            using (var p = ArtworkTheme.CutCorners(mx, my, mw, mh, 30 * s))
            {
                using (var b = new SolidBrush(A(ArtworkTheme.Bg2))) g.FillPath(b, p);
                using (var pen = new Pen(A(ArtworkTheme.Line), Math.Max(1, s))) g.DrawPath(pen, p);
                var cs = g.Save();
                g.SetClip(p, CombineMode.Intersect);
                using (var b = new SolidBrush(A(ArtworkTheme.Accent))) g.FillRectangle(b, mx, my, mw, 4 * s);
                g.Restore(cs);
            }
            float pad = 32 * s;
            ArtworkTheme.Label(g, "SHARE MODS", FD(32 * s), A(ArtworkTheme.Text), mx + pad, my + 34 * s, 30 * s, 0.32f * s);
            ArtworkTheme.DrawWrapped(g, body, FB(15 * s), A(ArtworkTheme.Muted), mx + pad, my + 84 * s, mw - pad * 2, bodyH + 4 * s);
            float bh = 40 * s, gap = 12 * s, ry = my + 84 * s + bodyH + 22 * s, colX = mx + pad + 210 * s, wBtn = 160 * s;
            var rows = new[] { ("YOUR MODS", "share_prompt:copy", "COPY CODE", "share_prompt:share", "SAVE FILE"), ("A FRIEND'S MODS", "share_prompt:paste", "PASTE CODE", "share_prompt:install", "OPEN FILE") };
            foreach (var (name, codeId, codeText, fileId, fileText) in rows)
            {
                ArtworkTheme.Label(g, name, FM(11 * s), A(ArtworkTheme.Dim), mx + pad, ry, bh, 11 * s * 0.16f);
                ArtworkTheme.ButtonAnimated(g, codeText, colX, ry, wBtn, bh, s, true, Hov(codeId, _hover == codeId), true, 12 * s, _alpha, press: Press(codeId));
                AddHit(codeId, colX, ry, wBtn, bh);
                ArtworkTheme.ButtonAnimated(g, fileText, colX + wBtn + gap, ry, wBtn, bh, s, false, Hov(fileId, _hover == fileId), true, 12 * s, _alpha, press: Press(fileId));
                AddHit(fileId, colX + wBtn + gap, ry, wBtn, bh);
                ry += rowH;
            }
            float wCancel = 120 * s, xCancel = mx + mw - pad - wCancel, by = my + mh - bh - 26 * s;
            ArtworkTheme.ButtonAnimated(g, "CLOSE", xCancel, by, wCancel, bh, s, false, Hov("share_prompt:cancel", _hover == "share_prompt:cancel"), true, 12 * s, _alpha, press: Press("share_prompt:cancel"));
            AddHit("share_prompt:cancel", xCancel, by, wCancel, bh);
            PopFade(g, st);
        }

        void PaintCheckModsPrompt(Graphics g, int W, int H)
        {
            float s = _s, e = ArtworkTheme.Ease(Clamp01((float)(Now - _checkModsPromptAt) / 0.4f));
            using (var b = new SolidBrush(Color.FromArgb((int)(200 * e), 5, 5, 5))) g.FillRectangle(b, 0, 0, W, H);
            AddHit("check_prompt:block", 0, 0, W, H);
            var st = PushFade(g, e, 24 * s);
            float mw = 720 * s, bodyH = BodyHeight(g, _checkModsText, FB(13.5f * s), mw);
            float mh = PromptHeight(bodyH, H), mx = (W - mw) / 2, my = (H - mh) / 2;
            using (var p = ArtworkTheme.CutCorners(mx, my, mw, mh, 30 * s))
            {
                using (var b = new SolidBrush(A(ArtworkTheme.Bg2))) g.FillPath(b, p);
                using (var pen = new Pen(A(ArtworkTheme.Line), Math.Max(1, s))) g.DrawPath(pen, p);
                var cs = g.Save();
                g.SetClip(p, CombineMode.Intersect);
                using (var b = new SolidBrush(A(ArtworkTheme.Accent))) g.FillRectangle(b, mx, my, mw, 4 * s);
                g.Restore(cs);
            }
            float pad = 32 * s;
            ArtworkTheme.Label(g, "CHECK MODS", FD(32 * s), A(ArtworkTheme.Text), mx + pad, my + 34 * s, 30 * s, 0.32f * s);
            ArtworkTheme.DrawWrapped(g, _checkModsText, FB(13.5f * s), A(ArtworkTheme.Muted), mx + pad, my + 84 * s, mw - pad * 2, mh - 84 * s - 32 * s - 46 * s - 28 * s);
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
            ArtworkTheme.ButtonAnimated(g, "CLOSE", xClose, by, wClose, bh, s, false, Hov("check_prompt:close", _hover == "check_prompt:close"), true, 13 * s, _alpha, press: Press("check_prompt:close"));
            AddHit("check_prompt:close", xClose, by, wClose, bh);
            if (hasUpdates)
            {
                ArtworkTheme.ButtonAnimated(g, "INSTALL UPDATES", xInstall, by, wInstall, bh, s, true, Hov("check_prompt:install", _hover == "check_prompt:install"), true, 12 * s, _alpha, press: Press("check_prompt:install"));
                AddHit("check_prompt:install", xInstall, by, wInstall, bh);
            }
            PopFade(g, st);
        }

        void DrawBar(Graphics g, float x, float y, float w, float h, float frac, Color fill)
        {
            using (var p = ArtworkTheme.Para(x, y, w, h, h * 0.5f))
            using (var b = new SolidBrush(A(White(26))))
                g.FillPath(b, p);
            frac = Clamp01(frac);
            if (frac <= 0) return;
            using (var p = ArtworkTheme.Para(x, y, Math.Max(h, w * frac), h, h * 0.5f))
            using (var b = new SolidBrush(A(fill)))
                g.FillPath(b, p);
        }
}
