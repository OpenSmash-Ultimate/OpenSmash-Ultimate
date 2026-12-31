// Original Windows drawing layouts, now maintained in the shared launcher.
using System.Drawing;
using OpenSmash.Launcher;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
        float _settingsScrollScale;   // (the scale _settingsScroll was measured at)
        string[] RowHeadings(string[] keys) => keys.Any(k => k.StartsWith("arena")) ? ArenaHeadings(keys) : SettingCatalog.Headings(keys);
        readonly HashSet<string> _pillRows = new();   // (the rows that show all their choices: a click steps to the next one)
        void PaintSettings(Graphics g, int W, int H)
        {
            bool side = SettingsSide && _settingsTabs.Length > 0;   // (the version with a column: SettingsColumn.cs)
            if (side) _settingsOpen = true;
            PaintSettingsLeaving(g, W, H);
            if (!_settingsOpen || _settingsTabs.Length == 0) { PaintSettingsTiles(g, W, H); return; }   // (SettingsMenu.cs)
            float s = _s, cw = Math.Min(980 * s, W - 2 * Math.Min(Gutter, 40) * s), x = (W - cw) / 2;
            if (side) { (_, _, x, cw) = SideLayout(W); PaintSettingsColumn(g, W, H); }
            int tab = _settingsTab = Math.Clamp(_settingsTab, 0, _settingsTabs.Length - 1);
            bool strip = !side && W < TabsNarrow * s && SettingsGroupMembers(tab).Length > 1;
            if (strip) using (var b = new SolidBrush(PageColor())) g.FillRectangle(b, 0, HeaderH * s, W, 106 * s);
            void Head()
            {
                if (side) { PaintSectionHead(g, "Settings"); return; }
                (_bandPage, _bandEnd) = ("Settings", SettingsGroupMembers(tab).Length > 1 ? 54 : 40); PaintSectionHead(g, TabLabel(tab)); (_bandPage, _bandEnd) = ("", 40); PaintBack(g);
                PaintSettingsTabs(g, W, tab);
            }
            // (the rows grow and shrink with the window: a resize keeps the list where it was, and its scroll bar with it)
            if (_settingsScrollScale > 0 && _settingsScrollScale != s) _settingsScroll *= s / _settingsScrollScale;
            _settingsScrollScale = s;
            _heldShade = 0; _levelTracks.Clear(); _headsShown.Clear(); _settingRowRects.Clear(); _pillRows.Clear();
            if (_settingsTabs[tab].Name is "Storage" or "Update" or "DLC")
            {
                _settingsMaxScroll = _settingsScroll = 0;
                if (_settingsTabs[tab].Name == "Update") { PaintUpdateSettings(g, W, x, cw); Head(); return; }
                if (_settingsTabs[tab].Name == "DLC") { PaintDlcSettings(g, W, x, cw); Head(); return; }   // (DlcArtwork.cs)
                if (!_storageBusy && (_storageText.Length == 0 || _storageFailed is { } failed && failed != _settingsPageAt))
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => _ = StorageStatusAsync());   // (one that failed is tried again when the page is opened again)
                PaintStorageSettings(g, W, x, cw); Head(); return;
            }

            if (PadTab(tab)) { PaintPadPage(g, W, H, x, cw); Head(); PaintSettingsBar(g, W, x, cw, _settingsViewTop, _settingsViewH, _settingsMaxScroll + _settingsViewH, MathF.Round(_settingsScroll)); return; }   // (the controller itself: ControllerArtwork.cs)

            var vis = GetVisibleSettings();
            int pageStart = SectionStart(tab), pageCount = _settingsTabs[tab].SettingKeys.Count(SettingVisible);
            if (pageCount > 0 && (_sel < pageStart || _sel >= pageStart + pageCount)) _sel = pageStart;
            if (pageCount > 0 && !SettingOn(vis[_sel])) _sel = RowNear(vis, pageStart, pageCount, _sel);   // (it turned grey under the selection: SettingsRowLast.cs)
            float bh = 64 * s, rowH = 80 * s, headH = 44 * s, content = 0, ctlH = (side ? 31 : 38) * s, namePx = (side ? 20 : 25) * s, optPx = side ? SideValue * s : 0;
            if (side) (bh, rowH, headH) = (SideRow * s, SideStep * s, SideHead * s);
            // (a page that is only a little too long for the window stands closer instead of scrolling)
            int headed = RowHeadings(vis.Skip(pageStart).Take(pageCount).Select(v => v.Key).ToArray()).Count(h => h != ""); float seen = H - (StatusH + 156) * s;
            if (!side && pageCount * rowH + headed * headH - 10 * s > seen && pageCount * 72 * s + headed * 40 * s - 10 * s <= seen) (bh, rowH, headH) = (58 * s, 72 * s, 40 * s);
            _settingsRowH = rowH;
            // (a section's name over its first listed row - SettingCatalog.Headings: the rows a choice hides - Online mode's -
            // take their heading with them only when the whole section is hidden)
            var rowTops = new float[vis.Length]; var rowHeadH = new float[vis.Length];
            string[] heads = RowHeadings(vis.Skip(pageStart).Take(pageCount).Select(v => v.Key).ToArray());
            for (int i = pageStart; i < pageStart + pageCount; i++)
            {
                if (heads[i - pageStart] != "") content += rowHeadH[i] = i == pageStart ? headH - 10 * s : headH;
                rowTops[i] = content; content += rowH;
            }
            _rowTop = rowTops; _rowHeadH = rowHeadH;

            float listTop = side ? SideTop(W) - (pageCount > 0 ? rowHeadH[pageStart] : 0) : 156 * s, viewH = Math.Max(rowH, H - StatusH * s - listTop);
            if (content < viewH && !side) listTop += Math.Min(48 * s, (viewH - content) * .3f);   // (a short page stands a little lower)
            viewH = Math.Max(rowH, H - StatusH * s - listTop);
            _settingsViewTop = listTop; _settingsViewH = viewH;
            _settingsMaxScroll = content > viewH ? content + 6 * s - viewH : 0;   // (rows that just fit need no scrollbar)
            if (_rowReveal && !_warming && pageCount > 0) { _rowReveal = false; _settingsScroll = Math.Max(0, rowTops[_sel] + rowH - viewH); }
            _settingsScroll = Math.Min(_settingsScroll, _settingsMaxScroll);
            float scrolled = _settingsMaxScroll == 0 ? 0 : MathF.Round(Glide("scroll:" + tab, _settingsScroll, 24, _pressed == "setscroll"));   // (whole pixels: the letters stay sharp)

            // (the row pointed at stays the selected one when the pointer moves off it)
            for (int i = pageStart; !_keys && _editRow == null && _openDropdownKey == null && i < pageStart + pageCount; i++)
                if (SettingOn(vis[i]) && ($"{_hover}:".StartsWith($"set:{Array.IndexOf(_settings, vis[i])}:") || _hover == "vol:" + vis[i].Key)) _sel = i;
            RowUsed(vis, pageStart);
            var clip = g.Save();
            g.SetClip(new RectangleF(0, HeaderH * s, W, H - HeaderH * s));   // (the list runs under the band at the top and the help bar)
            int openIdx = -1; RectangleF openAt = default;
            // (beside the categories every name on the page has one size: the longest's)
            float nameRoom = cw - SideChoices(cw) - (14 + 24 + 26) * s - OptNameLeft(bh, true), pagePx = side && pageCount > 0 ? Enumerable.Range(pageStart, pageCount).Min(i => OptName(vis[i].Label, namePx, nameRoom).Px) : 0;
            pagePx = Math.Max(pagePx, namePx * .74f);   // (one very long word does not make all of them small)
            bool Lit(int i) { return SettingOn(vis[i]) && (_openDropdownKey == vis[i].Key || _openDropdownKey == null && _sel == i && !InColumn); }
            foreach (int i in Enumerable.Range(pageStart, pageCount).OrderBy(Lit))   // (the selected one last: its frame lies over its neighbours)
            {
                var set = vis[i];
                int idx = Array.IndexOf(_settings, set);
                string id = $"set:{idx}", val = ShownValue(set);
                bool enabled = SettingOn(set), on = Lit(i), cards = set.Action != null && set.Key is not ("preload_shaders" or "arena_update" or "arena_logs" or "arena_remove" or "arena_cancel") && !IsArenaRow(set.Key);
                float ry = listTop + rowTops[i] - scrolled, since = on ? OptSince("row:" + set.Key) : 1;
                bool inView = ry + bh > HeaderH * s && ry < listTop + viewH;
                if (on)
                {
                    _help = OpenSmash.Launcher.UiLocale.Text(SettingHelp(set.Key));
                }
                if (set.Text && (inView || _sel == i))   // (where its text box goes: where the row will be, not where it is on the way there)
                { float ew = side ? SideChoices(cw) : Math.Min(330 * s, cw * .46f); _editRects[set.Key] = new Rectangle((int)(x + cw - ew - (side ? 14 : 24) * s), (int)(listTop + rowTops[i] - MathF.Round(_settingsScroll) + (bh - ctlH) / 2), (int)ew, (int)ctlH); }
                if (!inView && (ry - rowHeadH[i] > listTop + viewH || ry < listTop) || SettingsIn(i - pageStart) <= 0 || Later) continue;
                // (beside the categories a row goes out as it leaves the list at the top: no sliver of it stays under the band)
                float left = side ? 1 - Clamp01((listTop - ry) / (bh * .8f)) : 1; if (left <= 0) continue;
                if (on) HeldShade(g, W, H, _editRow == set.Key || _openDropdownKey == set.Key || _editingKey == set.Key);   // (SettingsEdit.cs)
                var st = PushIn(g, i - pageStart); _alpha *= left; if (on && _openDropdownKey == null && _editingKey == null) Lean(g);
                // (a heading is above its row, so it leaves the list first: gone before its letters reach the band)
                float headLeft = side ? 1 - Clamp01((SideTop(W) - ry) / (8 * s)) : 1;
                if (rowHeadH[i] > 0 && headLeft > 0)
                {
                    float rowAlpha = _alpha; _alpha *= headLeft;
                    string head = heads[i - pageStart]; float wide = NameWidth(head, 17 * s);
                    Still(g, "head:" + head, x + 2 * s, ry - (side ? 33 : 40) * s, wide, 26 * s, 3 * s, (d, l, t) => PaintName(d, head, l + wide / 2, t + 13 * s, 17 * s, ArtworkTheme.Mix(OptMark, OptInk, .35f), 0, Color.Transparent));
                    _alpha = rowAlpha; _headsShown.Add((head, ry - 33 * s, headLeft));
                }

                // the pale end: every choice beside the others where there is room, else the current one with a list to open
                float gap = side ? 10 : 14, inset = (side ? 14 : 24) * s, nameLeft = OptNameLeft(bh, true), nameW = WordWidth(set.Label, namePx), gapName = 46 * s;
                bool onOff = IsSwitch(set); int[] order = onOff ? [1, 0] : Enumerable.Range(0, set.Values.Length).ToArray();   // (Off at the left, On at the right)
                float pw = 0, ctlW = side ? SideChoices(cw) : Math.Min(330 * s, cw * .46f);
                bool pills = false;
                if (side && set.Action == null && !set.Text && !set.Slider && set.Values.Length is 2 or 3 && set.Labels != null)
                {
                    pw = (ctlW - gap * s * (order.Length - 1)) / order.Length;
                    pills = onOff || set.Labels.Max(l => WordWidth(l, optPx)) * .8f <= pw - 16 * s;   // (a little smaller, or a list)
                }
                else if (set.Action == null && !set.Text && !set.Slider && set.Values.Length is 2 or 3 && set.Labels != null)
                {
                    pw = Math.Max((side ? 130 : 158) * s, set.Labels.Max(l => WordWidth(l, 19 * s)) + 26 * s);
                    float all = pw * order.Length + gap * s * (order.Length - 1), room = cw - inset - gapName - nameLeft - Math.Min(nameW, cw * .42f);
                    if (onOff && all > room) { pw = Math.Max(64 * s, (room - gap * s) / 2); all = pw * 2 + gap * s; }
                    if (pills = onOff || all <= room) ctlW = all;
                }
                if (cards) (ctlW, inset) = side ? (ctlW + inset, 0) : (Math.Min(392 * s, cw * .4f), 0);
                if (set.Slider && !side) ctlW = Math.Min(620 * s, cw * .56f);
                float ctlX = x + cw - ctlW - inset, cy = ry + (bh - ctlH) / 2, split = cards ? ctlX - (side ? 24 * s : 0) : ctlX - (side ? 24 : 34) * s;
                var (names, npx, shownW) = OptName(set.Label, namePx, split - x - nameLeft - 26 * s);
                if (side && npx > pagePx) (shownW, npx) = (shownW * pagePx / npx, pagePx);
                OptRow(g, x, ry, cw, bh, split, RowMark(set.Key), names, npx, on, since, enabled);
                var control = new RectangleF(ctlX, cy, ctlW, ctlH);
                if (inView) _settingRowRects.Add((set.Key, new RectangleF(x + nameLeft, ry + bh / 2 - names.Length * npx * .55f, shownW, names.Length * npx * 1.1f), control));
                if (_openDropdownKey == set.Key) (openIdx, openAt) = (i, control);

                bool live = enabled && inView;
                float Top(float y) => Math.Max(y, listTop);
                void Hit(string hit, float hx, float hy, float hw, float hh) { float t = Top(hy), b = Math.Min(hy + hh, listTop + viewH); if (live && b > t) AddHit(hit, hx, t, hw, b - t); }
                Hit(id, x, ry, cw, bh);
                if (!enabled && inView && Math.Min(ry + bh, listTop + viewH) - Top(ry) is > 0 and var inList) AddCant(id, WhyOff(set), x, Top(ry), cw, inList);   // (SettingsWhyOff.cs)
                if (cards) OptCards(g, set.Key, split, ry, cw - (split - x), bh, on);
                else if (set.Slider) { if (inView) PaintLevel(g, set, x, ry, cw, bh, split, on, enabled); Hit("vol:" + set.Key, ctlX, ry, ctlW - 90 * s, bh); }
                else if (pills)
                {
                    _pillRows.Add(set.Key);
                    int current = Array.IndexOf(set.Values, HeldValue(set)), place = Array.IndexOf(order, current);
                    OptChoices(g, set.Key, id, set.Labels!, order, current, ctlX, cy, pw, ctlH, gap * s, enabled, optPx);
                    if (_editRow == set.Key && current >= 0 && ctlX + _glides["pill:" + set.Key].Value * (pw + gap * s) is var held) EditArrows(g, held - 4.5f * s, held + pw + 4.5f * s, cy + ctlH / 2, place > 0, place < order.Length - 1, .62f);
                    for (int n = 0; n < order.Length; n++) Hit($"{id}:opt:{order[n]}", ctlX + n * (pw + gap * s), cy, pw, ctlH);
                }
                else if (set.Key is "arena_about" or "arena_progress")   // (SSBU Arena's version, or how far its setup is: nothing to set)
                    PaintWord(g, val, ctlX + ctlW / 2, cy + ctlH / 2, 22 * s, OptInk);
                else if (set.Text)
                {
                    using var field = new Scheme(ArtworkTheme, Color.White, OptInk, Slate);
                    bool editing = _editingKey == set.Key, hint = string.IsNullOrEmpty(_iniValues.GetValueOrDefault(set.Key, ""));
                    SettingsBox(g, ctlX, cy, ctlW, ctlH, Hov(id + ":dd", enabled && _hover == id + ":dd"), editing, enabled, side);
                    if (!editing)
                    {
                        var (vf, shown) = FitNav(g, val, 17 * s, ctlW - 32 * s, !hint);
                        ArtworkTheme.Label(g, shown, vf, A(!enabled ? ArtworkTheme.Dim : hint ? ArtworkTheme.Muted : ArtworkTheme.Text), ctlX + 16 * s, cy, ctlH);
                    }
                    Hit(id + ":dd", ctlX, cy, ctlW, ctlH);
                }
                else { var pill = g.Save(); Sink(g, id + ":dd", ctlX, cy, ctlW, ctlH); OptValue(g, set, val, id, ctlX, cy, ctlW, ctlH, on, enabled, optPx); g.Restore(pill); Hit(id + ":dd", ctlX, cy, ctlW, ctlH); }
                PopFade(g, st);
            }
            g.Restore(clip);
            Head();

            PaintSettingsBar(g, W, x, cw, listTop, viewH, content, scrolled);

            // (the text box follows its field when the window is resized while it is open, as LauncherForm.Paint.cs; after
            // this frame: a control's size cannot change during the render pass)
            if (_editingKey != null && _settingEdit.IsVisible && _editRects.TryGetValue(_editingKey, out var editAt) && editAt != _editFitted)
            {
                string key = _editingKey;
                Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (_editingKey == key) FitSettingEdit(editAt); });
            }
            // (a list goes the way it came when it is closed)
            if (openIdx >= 0) { (_listLeaving, _listAt) = (vis[openIdx], openAt); PaintDropdown(g, W, H, vis[openIdx], Array.IndexOf(_settings, vis[openIdx]), openAt.X, openAt.Y, openAt.Width, openAt.Height, true); }
            else if (_listLeaving is { } gone) PaintDropdown(g, W, H, gone, Array.IndexOf(_settings, gone), _listAt.X, _listAt.Y, _listAt.Width, _listAt.Height, false);
            if (scrolled != MathF.Round(_settingsScroll) || _scrollWas != scrolled) HoverFollows();
            _scrollWas = scrolled;
        }

        void PaintSettingsBar(Graphics g, int W, float x, float cw, float listTop, float viewH, float content, float scrolled)
        {
            float s = _s; if (_settingsMaxScroll <= 0) return;
            float trackX = Math.Min(x + cw + 26 * s, W - 12 * s), thumbH = Math.Max(36 * s, viewH * viewH / content), trackH = viewH - 14 * s, thumbY = listTop + (trackH - thumbH) * (scrolled / _settingsMaxScroll);
            (_settingsTrackTop, _settingsTrackH, _settingsThumbH) = (listTop, trackH, thumbH);
            using (var p = ArtworkTheme.RoundRect(trackX, listTop, 7 * s, trackH, 3.5f * s)) using (var b = new SolidBrush(ArtworkTheme.Fade(OptInk, .14f))) g.FillPath(b, p);
            using (var p = ArtworkTheme.RoundRect(trackX, thumbY, 7 * s, thumbH, 3.5f * s)) using (var b = new SolidBrush(ArtworkTheme.Mix(_pressed == "setscroll" ? Vivid(PageColor()) : OptMark, HeldDark, .45f * _heldShade))) g.FillPath(b, p);
            AddHit("setscroll", trackX - 9 * s, listTop, 25 * s, viewH);
        }

        Setting? _listLeaving; RectangleF _listAt; double _listShutAt = -1; float _scrollWas;
        readonly List<(string Name, float Top, float Seen)> _headsShown = new();   // (this frame's headings: tests/desktop/SettingsChecks.cs)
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

        // A row with a level: Volume between a quiet and a loud speaker, one of SSBU Arena's alone; its number at the row's slanted end.
        void PaintLevel(Graphics g, Setting set, float x, float y, float w, float h, float split, bool on, bool enabled)
        {
            float s = _s, cut = h * .42f, end = 84 * s, z = 20 * s;
            int.TryParse(HeldValue(set), out int vol); vol = Math.Clamp(vol, set.Min, set.Max); bool sound = set.Key == "volume";
            Poly(g, on ? Color.Black : OptBlock, (x + w - end + cut / 2, y), (x + w, y), (x + w, y + h), (x + w - end - cut / 2, y + h));
            string number = vol.ToString(); PaintName(g, number, x + w - 14 * s - NameWidth(number, 24 * s) / 2, y + h / 2, 24 * s, on ? Color.White : OptInk, 0, Color.Transparent);
            float l = split + cut / 2 + 16 * s, r = x + w - end - cut / 2 - 10 * s; sound &= r - l > 150 * s;   // (in a narrow window the level has the room of its two speakers)
            if (sound) { DrawMarkIn(g, "opt:sound", l, y + (h - z * .8f) / 2, z * .8f, Color.FromArgb(255, 82, 140, 240)); DrawMarkIn(g, "opt:sound", r - z * 1.2f, y + (h - z * 1.2f) / 2, z * 1.2f, Color.FromArgb(255, 222, 60, 72)); }
            float trackX = sound ? l + z + 12 * s : l, trackW = Math.Max(30 * s, r - (sound ? z * 1.2f + 18 * s : 8 * s) - trackX);
            OptSlider(g, trackX, y, trackW, h, Glide("level:" + set.Key, (vol - set.Min) / (float)(set.Max - set.Min), 30, _pressed == "vol:" + set.Key), on, enabled);
            if (_editRow == set.Key) { float at = trackX + trackW * _glides["level:" + set.Key].Value; EditArrows(g, at - 11 * s, at + 11 * s, y + h / 2, vol > set.Min, vol < set.Max); }
            _levelTracks[set.Key] = (trackX, trackW);
        }

        void PaintDropdown(Graphics g, int W, int H, Setting set, int idx, float fx, float fy, float fw, float fh, bool open)
        {
            float s = _s, e;
            if (open) { _listShutAt = -1; e = ArtworkTheme.Ease(Clamp01((float)(Now - _ddAt) / .13f)); }
            else
            {
                if (_listShutAt < 0) _listShutAt = FrozenTime != null && !WipeWhenFrozen ? Now - 1 : Now;
                e = 1 - (float)(Now - _listShutAt) / .08f;
                if (e <= 0 || e > 1) { _listLeaving = null; _listShutAt = -1; return; }
            }
            var vals = set.Values;
            const int MaxRows = SettingsDropdownRows;
            int count = Math.Min(vals.Length, MaxRows);
            string current = _iniValues.GetValueOrDefault(set.Key, vals.Length > 0 ? vals[0] : "");
            {   // (the list column is capped - PaintSettings - so an open list grows to the left until its longest choice fits)
                float want = 0;
                for (int vi = 0; vi < vals.Length; vi++)
                {
                    string opt = set.Labels != null && vi < set.Labels.Length ? set.Labels[vi] : vals[vi];
                    want = Math.Max(want, WordWidth(opt, 19 * s) + 74 * s);
                }
                float wide = Math.Min(want, fx + fw - Math.Min(Gutter, 40) * s);
                if (wide > fw) { fx += fw - wide; fw = wide; }
            }
            if (_ddFirst < 0) _ddFirst = Math.Max(0, Array.IndexOf(vals, current) - MaxRows / 2);
            if (_dropdownHoverIndex >= 0 && _dropdownHoverIndex < _ddFirst) _ddFirst = _dropdownHoverIndex;
            if (_dropdownHoverIndex >= _ddFirst + MaxRows) _ddFirst = _dropdownHoverIndex - MaxRows + 1;
            _ddFirst = Math.Clamp(_ddFirst, 0, Math.Max(0, vals.Length - MaxRows));

            float itemH = 40 * s, listH = count * itemH + 8 * s;
            float ly = fy + fh + 9 * s;
            bool up = ly + listH > H - StatusH * s - 8 * s;
            if (up) ly = Math.Max(_settingsViewTop, fy - 9 * s - listH);   // (a long one over a low window's row covers its field, not the page's head)
            var st = g.Save();
            float shown = listH * (.35f + .65f * e); _alpha = Math.Min(1, e * 1.4f);   // (it grows out of its field and is there at once)
            g.SetClip(new RectangleF(fx - 4 * s, up ? ly + listH - shown : ly - 4 * s, fw + 8 * s, shown + 8 * s), CombineMode.Intersect);
            using (var b = new SolidBrush(A(Color.Black))) g.FillRectangle(b, fx - 3.5f * s, ly - 3.5f * s, fw + 7 * s, listH + 7 * s);
            using (var b = new SolidBrush(A(ArtworkTheme.Bg2))) g.FillRectangle(b, fx, ly, fw, listH);
            // (a long list glides from line to line)
            float first = Glide("list:" + set.Key, _ddFirst, 24);
            var inside = g.Save(); g.SetClip(new RectangleF(fx, ly + 4 * s, fw, count * itemH), CombineMode.Intersect);
            for (int vi = Math.Max(0, (int)MathF.Floor(first)); vi < vals.Length && vi < first + count; vi++)
            {
                float iy = ly + 4 * s + (vi - first) * itemH;
                bool hot = open && _dropdownHoverIndex == vi, sel = vals[vi] == current;
                if (sel || hot)
                    using (var b = new SolidBrush(A(hot ? Vivid(PageColor()) : Color.FromArgb(255, 248, 202, 66)))) g.FillRectangle(b, fx + 4 * s, iy, fw - 8 * s, itemH);
                string opt = set.Labels != null && vi < set.Labels.Length ? set.Labels[vi] : vals[vi];
                float opx = 19 * s, ow = WordWidth(opt, opx), oroom = fw - 66 * s; if (ow > oroom) { opx *= Math.Max(.6f, oroom / ow); ow = Math.Min(oroom, WordWidth(opt, opx)); }
                Color ink = hot ? Color.White : sel ? OptInk : ArtworkTheme.Mix(OptInk, Color.White, .25f);
                Still(g, $"line:{opt}:{opx}:{ink.ToArgb()}", fx + 20 * s, iy, ow, itemH, 3 * s, (d, l, t) => PaintWord(d, opt, l + ow / 2, t + itemH / 2, opx, ink));
                if (sel)
                    using (var pen = new Pen(A(ink), Math.Max(1.6f, 2.6f * s)))
                        g.DrawLines(pen, new[] { new PointF(fx + fw - 30 * s, iy + itemH / 2), new PointF(fx + fw - 25 * s, iy + itemH / 2 + 5 * s), new PointF(fx + fw - 16 * s, iy + itemH / 2 - 5 * s) });
                if (open) { float t = Math.Max(iy, ly), b = Math.Min(iy + itemH, ly + listH); if (b > t) AddHit($"set:{idx}:opt:{vi}", fx, t, fw, b - t); }
            }
            g.Restore(inside);
            if (vals.Length > MaxRows)
            {
                float trackH = count * itemH, thumbH = trackH * MaxRows / vals.Length;
                float thumbY = ly + 4 * s + (trackH - thumbH) * first / (vals.Length - MaxRows);
                using var b = new SolidBrush(A(ArtworkTheme.Fade(OptInk, .45f)));
                g.FillRectangle(b, fx + fw - 5 * s, thumbY, 3 * s, thumbH);
            }
            g.Restore(st); _alpha = 1;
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
            float ly = fy + fh + 8 * s;
            bool up = ly + listH > H - StatusH * s - 8 * s;
            if (up) ly = fy - 8 * s - listH;
            float e = ArtworkTheme.Ease(Clamp01((float)(Now - _ddAt) / 0.1f));

            var st = g.Save();
            float shown = listH * e;
            g.SetClip(new RectangleF(fx - 3 * s, (up ? ly + listH - shown : ly) - 3 * s, fw + 6 * s, shown + 6 * s), CombineMode.Intersect);
            ListBox(g, fx, ly, fw, listH);   // (as every list of choices: SmashLook.cs)
            for (int r = 0; r < count; r++)
            {
                int vi = _ddFirst + r;
                float iy = ly + 4 * s + r * itemH;
                bool hot = _dropdownHoverIndex == vi, sel = vi == current;
                ListLine(g, fx, iy, fw, itemH, sel, hot);
                if (hot && sel) using (var edge = new Pen(A(Color.Black), 2 * s)) g.DrawRectangle(edge, fx + 5 * s, iy + s, fw - 10 * s, itemH - 2 * s);
                string opt = vals[vi] ?? "";
                var optClip = g.Save();
                g.SetClip(new RectangleF(fx + 14 * s, iy, Math.Max(1, fw - 24 * s), itemH), CombineMode.Intersect);
                ArtworkTheme.Label(g, opt, FB(14.5f * s, true), sel ? PillInk : hot ? ArtworkTheme.Text : ArtworkTheme.Muted, fx + 16 * s, iy, itemH, 0);
                g.Restore(optClip);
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
}
