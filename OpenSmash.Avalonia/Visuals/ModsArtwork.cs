// Your mods, the list behind the Mods menu (ModsMenu.cs): two buttons like the tiles of the game's Options, the mods as compact rows like its rules, and the picked
// mod's picture down the right side. Drawn here; none of the game's pictures are used.
#nullable disable
using System.Drawing;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
        // (units of 1/720 of the height) A wide window has the picked mod's picture beside the list, as the game's rules have
        // beside their rows; a narrow one gives the list the room.
        bool ModsWide => ClientSize.Width / _s > 1120;
        float ModsListWidth => ModsWide ? ClientSize.Width / _s * .6f - 20 - Gutter : ClientSize.Width / _s - 2 * Gutter;
        const float ModTilesTop = 156, ModTilesH = 50;

        // What is picked: one of the tiles or of the mods (_sel), or a control over the list (_modBar: the search, a tab, the
        // folder), and in a mod's row its switch or one of the smaller things beside it (_modPart). The pointer picks what it
        // moves onto, as the game's cursor does, and that stays picked when the pointer leaves; the arrow keys go on from there.
        string _modWas = "";   // (the mod chosen when the page was left)
        string _modBar = "", _modPart = "", _modHover = "";
        bool _modFresh;
        bool _pageNew = true; string _pageSeen = "";
        void PageSeen() { if (_view == _pageSeen) return; if (_pageSeen == "mods" && _modArrived == "") _modsNew.Clear(); (_pageSeen, _pageNew) = (_view, true); }   // (whether this page was just opened)
        // Mods that came since the last look at the list (added, downloaded): marked until the page is left, and the first is picked.
        HashSet<string> _modsNew = [], _modsKnown = []; string _modsKnownIn = null, _modArrived = "";
        void ModsArrived()
        {
            var now = RealMods.Select(m => m.Name).ToHashSet();
            if (_modsKnownIn == Project?.Root && _modsKnownIn != null && now.FirstOrDefault(n => !_modsKnown.Contains(n)) is { } first)
            { if (_modsKnown.Count > 0) _modsNew.UnionWith(now.Except(_modsKnown)); _modArrived = first; }
            (_modsKnown, _modsKnownIn) = (now, Project?.Root);
        }
        void PickArrived()
        {
            int row = _modLines.FindIndex(m => m.Names.Contains(_modArrived)); _modArrived = "";
            if (row < 0) return;   // (another tab or search is open)
            (_sel, _modBar, _modPart, _modFresh) = (ModActionCount + row, "", "", false);
            int above = _modLines.Take(row).Sum(m => m.RowH), view = (int)ModListView;
            if (above < _modScroll || above + _modLines[row].RowH > _modScroll + view) _modScroll = Math.Max(0, above - view / 2);
        }
        int PickedMod()
        {
            PageSeen();
            if (_pageNew)
            {   // (the page opens on the mod that was chosen last, else its first)
                _pageNew = false; (_modBar, _modPart, _modHover, _modFresh) = ("", "", "", _sel == 0);
                if (_sel == 0) _modScroll = 0;   // (the chosen mod is brought into view from there)
                _modShown = _modScroll;
            }
            if (_modFresh && _modLines.Count > 0)
            {
                int was = _modWas == "" ? 0 : Math.Max(0, _modLines.FindIndex(m => m.Names.Contains(_modWas)));
                _sel = ModActionCount + was; _modFresh = false; if (was > 0) { ModShowRow(was); _modShown = _modScroll; }
            }
            if (_modLines.Count == 0 && _sel >= ModActionCount) { _sel = 0; if (_modFind != "") _modBar = ModSearchBar; }
            if (_modArrived != "" && _view == "mods") PickArrived();
            string hover = _hover ?? "";
            if (hover != _modHover)
            {
                _modHover = hover;
                int tile = Array.IndexOf(ModActionIds, hover), colon = hover.LastIndexOf(':');
                if (tile >= 0) (_sel, _modBar, _modPart, _modFresh) = (tile, "", "", false);
                else if (hover is "modfind" or "act:open" or "modsort" || hover.StartsWith("modshow:")) (_modBar, _modFresh) = (hover, false);
                else if (colon > 0 && int.TryParse(hover[(colon + 1)..], out int n))
                {
                    string part = hover[..colon];
                    if (part == "modrow") n -= ModActionCount;
                    if (part is "modrow" or "modopen" or "modfolder" or "modremove" or "modtoggle" or "modpick:dd" && n >= 0 && n < _modLines.Count)
                        (_sel, _modBar, _modPart) = (ModActionCount + n, "", part switch { "modremove" => "remove", "modfolder" => "folder", "modpick:dd" => "pick", "modopen" => "open", _ => "" });
                }
            }
            return _modLines.Count == 0 ? -1 : Math.Clamp(_sel - ModActionCount, 0, _modLines.Count - 1);
        }
        // (a pack's parts each have a folder, and ARCropolis' code patches, ":code_patches", are no mod at all)
        static bool HasFolder(ModLine m) => !m.Header && m.Names.Length > 0 && !m.Names[0].StartsWith(':');
        // What a mod's row has beside its switch, from left to right. The folder and the x are the mouse's and the keyboard's: a
        // controller has a button that removes (PadModKey), so nothing is in the way between the mods.
        bool ByPad => _used == UsedLast.Pad;
        string[] ModParts(ModLine m) => [.. m.Header ? ["open"] : HasFolder(m) && !ByPad ? ["folder"] : Array.Empty<string>(), .. Busy || ByPad ? Array.Empty<string>() : ["remove"], .. m.Pick ? ["pick"] : Array.Empty<string>(), ""];
        // (nor are the search and the mods folder: a button searches, and the folder's window is nothing for a controller)
        string ModSearchBar => ByPad ? "modshow:" + _modShow : "modfind";
        string[] ModBarIds() => _mods.Count == 0 ? ByPad ? [] : ["act:open"] : [.. ByPad ? Array.Empty<string>() : ["modfind"], .. ModShowKeys.Where((_, i) => i < 3 || _modCounts[3] > 0 || _modShow == "warn").Select(k => "modshow:" + k), "modsort", .. ByPad ? Array.Empty<string>() : ["act:open"]];

        // The list goes to where it was scrolled to in a tenth of a second.
        float _modShown; double _modShownAt;
        float ModsScrolled()
        {
            float left = _modScroll - _modShown, dt = (float)(Now - _modShownAt); _modShownAt = Now;
            if (_pressed == "modscroll" || Math.Abs(left) < .5f || dt > .1f) return _modShown = _modScroll;
            return _modShown += left * (1 - MathF.Exp(-dt / .03f));
        }

        // A mod's switch goes over at once; the work behind it follows, all that were switched the same way meanwhile together.
        readonly List<(string[] Names, bool On)> _modWant = [];
        (string[] Names, bool On) _modWanted; bool _modsWorking; string[] _modFlipped = []; double _modFlippedAt = -9;
        internal (string[] Names, bool On) ModWanted => _modWanted;
        bool ModShownOn(ModLine m) { int i = _modWant.FindIndex(w => w.Names.SequenceEqual(m.Names)); return i < 0 ? m.Enabled : _modWant[i].On; }
        bool ModShownMixed(ModLine m) => m.Mixed && !_modWant.Any(w => w.Names.SequenceEqual(m.Names));
        void ModToggle(int row)
        {
            if (row < 0 || row >= _modLines.Count) return;
            var m = _modLines[row]; bool on = !ModShownOn(m);
            _modWant.RemoveAll(w => w.Names.SequenceEqual(m.Names)); _modWant.Add((m.Names, on));
            (_modFlipped, _modFlippedAt) = (m.Names, Now);
            if (!_modsWorking) _ = ModsWork();
            InvalidateVisual();
        }
        async Task ModsWork()
        {
            _modsWorking = true;
            try
            {
                while (_modWant.Count > 0)
                {
                    while (OperationRunning) await Task.Delay(20);
                    if (_modWant.Count == 0) break;
                    // (switched there and back again: nothing to do)
                    bool Needs((string[] Names, bool On) want) => _mods.Where(m => want.Names.Contains(m.Name)).ToArray() is { Length: > 0 } parts
                        && (parts[0].Pick ? parts.Any(m => m.Enabled) != want.On : parts.Any(m => m.Enabled != want.On));
                    bool Alone((string[] Names, bool On) want) => _mods.Any(m => m.Pick && want.Names.Contains(m.Name));   // (of these only one part goes on)
                    var next = _modWant[0];
                    var now = Alone(next) ? [next] : _modWant.Where(w => w.On == next.On && !Alone(w)).ToList();
                    string[] names = [.. now.Where(Needs).SelectMany(w => w.Names).Distinct()];
                    if (names.Length > 0)
                    {
                        _modWanted = (names, next.On);
                        ActionRequested?.Invoke("mods:set");
                        while (OperationRunning) await Task.Delay(20);
                    }
                    foreach (var done in now) _modWant.Remove(done);
                }
            }
            finally { _modsWorking = false; InvalidateVisual(); }
        }

        // As ARCropolis lists mods: a white row with a black edge and a block in the color of the mod's kind at its start. One that is
        // off is paler; the picked one has the frame, all of it in that color, and its name in white with a black line round it.
        static readonly Color ModOff = Color.FromArgb(255, 217, 240, 248), ModInkOn = Color.FromArgb(255, 20, 24, 32), ModInkOff = Color.FromArgb(255, 66, 112, 136), ModEdge = Color.FromArgb(255, 14, 16, 20);
        static Color ModFill(string kind, bool lit, bool on) => lit ? KindColor(kind) : on ? Color.White : ModOff;
        static Color ModInk(string kind, bool lit, bool on) => lit ? kind == "effects" ? ModInkOn : Color.White : on ? ModInkOn : ModInkOff;
        Color KindTint(string kind, bool on) => on ? KindColor(kind) : ArtworkTheme.Mix(KindColor(kind), Color.White, .55f);
        void RowPlate(Graphics g, string kind, float x, float y, float w, float h, bool lit, bool on = true, bool framed = false)
        {
            if (lit) { if (!framed) SelectFrame(g, x, y, w, h); }   // (framed: it lies under it already)
            else PlateEdge(g, ModEdge, x, y, w, h, 2 * _s);
            using (var b = new SolidBrush(A(ModFill(kind, lit, on)))) g.FillRectangle(b, x, y, w, h);
        }
        // What is held down sinks in and is darker (as Pressable in Feel.cs; a wide row by no more than a few pixels).
        static GraphicsState PushDown(Graphics g, bool down, RectangleF r, float s) => PushHop(g, r.X + r.Width / 2, r.Y + r.Height / 2, down ? -Math.Min(.05f, 12 * s / r.Width) : 0);
        void PopDown(Graphics g, GraphicsState st, bool down, RectangleF r)
        {
            if (down) using (var b = new SolidBrush(A(ArtworkTheme.Fade(Color.Black, .16f)))) g.FillRectangle(b, r);
            g.Restore(st);
        }
        // The line round a plate. Only the line while the plate comes in: black behind a half clear white one made it grey.
        void PlateEdge(Graphics g, Color c, float x, float y, float w, float h, float t)
        {
            using var b = new SolidBrush(A(c));
            if (_alpha >= 1) { g.FillRectangle(b, x - t, y - t, w + 2 * t, h + 2 * t); return; }
            g.FillRectangle(b, x - t, y - t, w + 2 * t, t); g.FillRectangle(b, x - t, y + h, w + 2 * t, t);
            g.FillRectangle(b, x - t, y, t, h); g.FillRectangle(b, x + w, y, t, h);
        }
        void KindBlock(Graphics g, string kind, float x, float y, float w, float h, bool lit, bool on, float hop = 0)
        {
            float cut = Math.Min(h * .4f, 16 * _s), z = Math.Min(h * .62f, 24 * _s);
            Poly(g, lit ? ArtworkTheme.Mix(KindColor(kind), Color.Black, .22f) : KindTint(kind, on), (x, y), (x + w + cut / 2, y), (x + w - cut / 2, y + h), (x, y + h));
            z *= 1 + .3f * hop;
            PaintKindMark(g, kind, x + (w - z) / 2, y + (h - z) / 2, z, Color.White);
        }
        // Its switch: yellow while on, else white with a blue edge.
        void ModSwitch(Graphics g, string name, float x, float y, float w, float h, bool on, bool alarm = false)
        {
            if (on) { PaintPill(g, name, x, y, w, h, true, true); return; }
            Color ink = alarm ? Color.FromArgb(255, 200, 40, 32) : ModInkOff;   // (red where something is not there)
            PillPlate(g, alarm ? ink : ArtworkTheme.Mix(ink, Color.White, .35f), x, y, w, h, 2 * _s);
            PillPlate(g, Color.White, x, y, w, h); PillWord(g, name, x, y, w, h, ink);
        }

        // A row at rest: painted once, then a picture until something about it changes (`look` says all there is to it).
        void Kept(Graphics g, string look, float x, float y, float w, float h, Action<Graphics> paint)
        {
            float edge = MathF.Ceiling(3 * _s), left = MathF.Floor(x) - edge, top = MathF.Round(y) - edge;   // (whole pixels: it would blur between them)
            var image = Drawn($"{look}|{PillW}|{OpenSmash.Launcher.UiLocale.Language}", x + w + edge - left, h + 2 * edge, (to, _, _) => { to.TranslateTransform(-left, edge - y); paint(to); });
            g.DrawImage(image, new RectangleF(left, top, image.Width, image.Height), _alpha);
        }
        bool _nameCut;   // (a name painted since this was last put back was too long for its row: it slides while it is picked)

        // The frame round something just picked closes in on it.
        void CloseIn(Graphics g, float x, float y, float w, float h, float since)
        {
            float k = 1 - since / .05f; if (k <= 0) return;
            float o = (7 + 9 * k) * _s; var r = new RectangleF(x - o, y - o, w + 2 * o, h + 2 * o);
            using var b = new LinearGradientBrush(r, A(FrameYellow), A(FrameOrange), LinearGradientMode.Horizontal); g.FillRectangle(b, r);
        }

        // What is picked, and since when: a change is at once, with a white flash (as on Play's tiles).
        string _modLit = ""; double _modLitAt = -9;
        float ModsLitFor(string what) { if (what != _modLit) { _modLit = what; _modLitAt = Now; } return (float)(Now - _modLitAt); }
        void ModsFlash(Graphics g, float x, float y, float w, float h, float since)
        {
            if (since >= .16f) return;
            using var b = new SolidBrush(A(ArtworkTheme.Fade(Color.White, .6f * (1 - since / .16f)))); g.FillRectangle(b, x, y, w, h);
        }
        // A mod was switched: yellow runs through its row to the switch when it goes on, a pale light back from it when it goes off.
        // ... and its switch, its mark and its picture jump up a little, or go down for off.
        static float Hop(float since, bool on) => since >= .24f ? 0 : (float)Math.Sin(Math.PI * since / .24f) * (on ? 1 : -.7f);
        static GraphicsState PushHop(Graphics g, float cx, float cy, float size)
        {
            var st = g.Save();
            if (size != 0) { g.TranslateTransform(cx, cy); g.ScaleTransform(1 + size, 1 + size); g.TranslateTransform(-cx, -cy); }
            return st;
        }
        void ModSweep(Graphics g, float x, float y, float w, float h, float since, bool on)
        {
            if (since >= .3f) return;
            float lean = h * .8f, far = w + 2 * lean;
            float head = ArtworkTheme.Ease(Clamp01(since / .18f)) * far, tail = ArtworkTheme.Ease(Clamp01((since - .1f) / .2f)) * far;
            var (a, b) = on ? (x - lean + tail, x - lean + head) : (x + w + lean - head, x + w + lean - tail);
            var st = g.Save(); g.SetClip(new RectangleF(x, y, w, h), CombineMode.Intersect);
            Poly(g, on ? PillYellow : ModOff, (a + lean / 2, y), (b + lean / 2, y), (b - lean / 2, y + h), (a - lean / 2, y + h));
            g.Restore(st);
        }
        // A mod was removed, or a pack opened or closed: the rows under it slide to their new places.
        string[] _modRowsWere = []; string _modRowsOf = ""; int _modGap, _modGapFrom; double _modGapAt = -9;
        void ModRowsMoved(string of)
        {
            if (_modLines.Count == _modRowsWere.Length && of == _modRowsOf) return;
            var now = _modLines.Select(m => (m.Header ? "+" : "") + string.Join("/", m.Names)).ToArray();
            int same = 0;
            while (same < now.Length && same < _modRowsWere.Length && now[same] == _modRowsWere[same]) same++;
            bool slides = of == _modRowsOf && _modRowsWere.Length > 0 && Now - _viewAt > .4;
            (_modGap, _modGapFrom, _modGapAt) = (Math.Clamp(now.Length - _modRowsWere.Length, -8, 8), same, slides ? Now : -9);
            (_modRowsWere, _modRowsOf) = (now, of);
        }
        // A row's switch, wider where its words are long ("Desactivado"): as wide on every row.
        float _pillW = SwitchW; string _pillWFor = "";
        float PillW => _pillW;
        void FitPills(Graphics g)
        {
            if (_pillWFor == OpenSmash.Launcher.UiLocale.Language + _s) return;
            _pillWFor = OpenSmash.Launcher.UiLocale.Language + _s;
            float widest = new[] { "On", "Off", "Some" }.Max(word => ArtworkTheme.TextWidth(g, word, FB(15.5f * _s, true))) / _s;
            _pillW = Math.Clamp(widest * .9f + 13, SwitchW, 88);
        }
        // The page's parts come in from the left, one just after the other, all within .3 s.
        GraphicsState PushModsIn(Graphics g, int i)
        {
            float e = ArtworkTheme.Ease(Clamp01(((float)(Now - _viewAt) - Math.Min(i, 14) * .01f) / .16f));
            var st = PushFade(g, e, 0); g.TranslateTransform(-90 * _s * (1 - e), 0); return st;
        }

        // A name's outline at 100 pixels, its letters a little apart as in the game's rows.
        readonly Dictionary<string, (GraphicsPath Path, float W)> _rowNames = [];
        (GraphicsPath Path, float W) RowName(string name, bool apart)
        {
            string key = (apart ? "+" : "-") + OpenSmash.Launcher.UiLocale.Language + name;   // (another language can have other faces)
            if (_rowNames.TryGetValue(key, out var known)) return known;
            if (_rowNames.Count > 800) { foreach (var old in _rowNames.Values) old.Path.Dispose(); _rowNames.Clear(); }
            return _rowNames[key] = SpacedName(name, apart ? 5 : 0);   // (Lettering.cs)
        }

        // A mod's own name in the heavy face, its left end at x; one with letters that face lacks in the body face. Never translated.
        float ModName(Graphics g, string name, float x, float cy, float px, Color c, float line, float room, bool apart = true, float since = 0, float least = .88f)
        {
            bool heavy = name.All(k => k < 0x180 || k == '\u2026');
            float Wide(string q) => heavy ? RowName(q, apart).W * px / 100 : ArtworkTheme.TextWidth(g, q, FB(px, true), 0, false);
            // (a little too long: a little smaller, rather than cut)
            if (Wide(name) is var wide && wide > room && room > wide * least) px *= room / wide * .995f;
            bool cut = Wide(name) > room; _nameCut |= cut;
            float slid = NameSlid(since, Wide(name) - room, px);
            var window = g.Save();
            if (slid > 0) { g.SetClip(new RectangleF(x - 2 * _s, cy - px, room + 2 * _s, 2 * px), CombineMode.Intersect); x -= slid; }
            else if (cut)
            {
                int keep = name.Length;
                while (keep > 1 && Wide(name[..keep].TrimEnd() + "\u2026") > room) keep--;
                name = name[..keep].TrimEnd() + "\u2026";
            }
            float w = Wide(name);
            if (heavy)
            {
                var (cap, top) = ArtworkTheme.Caps(FH(100)); float k = px / 100;
                var st = g.Save(); g.TranslateTransform(x, cy - (top + cap / 2) * k); g.ScaleTransform(k, k);
                InkName(g, RowName(name, apart).Path, 100, c, line, Color.Transparent);
                g.Restore(st);
            }
            else { using var b = new SolidBrush(A(c)); var f = FB(px, true); var (cap, top) = ArtworkTheme.Caps(f); g.DrawString(name, f, b, x, cy - cap / 2 - top, ArtworkTheme.Typo); }
            g.Restore(window);
            return cut ? Math.Max(room, 0) : w;   // (what is beside a cut name stays put while it slides)
        }
        // The picked row's name, where it is too long for its row: after a moment it slides to its end, waits there and starts over.
        static float NameSlid(float since, float over, float px)
        {
            const float before = .8f, after = 1.4f;
            if (since <= 0 || over <= 0) return 0;
            float moves = over / (3.4f * px), t = since % (before + moves + after);
            return t <= before ? 0 : Math.Min(over, (t - before) * 3.4f * px);
        }

        static readonly string[] ModActionNames = ["Add a mod", "Check mods"];
        static readonly string[] ModActionMarks = ["add", "check"];
        static readonly string[] ModActionHelp = ["Add a mod from a folder or a zip file.", "Look for updates and mods that change the same files."];

        // The picked tile, or none.
        string LitModAction() => _modBar == "" && _sel < ModActionCount ? ModActionIds[_sel] : "";

        // One tile: what it does when clicked, its name, mark and line for the help bar.
        readonly record struct ModTile(string Id, string Name, string Mark, string Help, bool On = true);
        ModTile[] ModTiles() => Enumerable.Range(0, Math.Min(ModActionIds.Length, ModActionCount)).Select(i =>
            new ModTile(ModActionIds[i], ModActionNames[i], ModActionMarks[i], ModActionHelp[i], ModActionIds[i] != "act:add" || !Busy)).ToArray();

        // What can be done on a page: a row of tiles like the ones on the game's Options page, the mark on a darker end.
        // (`wide`: as wide together as the list; else each as wide as its name needs)
        void PaintModTiles(Graphics g, ModTile[] tiles, string lit, float since, bool wide = true)
        {
            float s = _s, x = Gutter * s, y = ModTilesTop * s, h = ModTilesH * s, gap = 14 * s, room = ModsListWidth * s;
            int n = tiles.Length;
            float px = 20 * s, side = 50 * s, pad = 34 * s;
            // (a narrower page: less room round the names, then only the marks' ends get smaller too, then the names)
            float Names() => Enumerable.Range(0, n).Sum(i => NameWidth(tiles[i].Name, px));
            float left = room - gap * (n - 1) - side * n;
            if (Names() + pad * n > left) { gap = 10 * s; side = 36 * s; pad = 22 * s; left = room - gap * (n - 1) - side * n; }
            // (long names in a narrow window: the mark over the name)
            bool over = Names() * .62f + pad * n > left;
            if (over) { side = 0; pad = 20 * s; left = room - gap * (n - 1); px = 14.5f * s; }
            if (Names() + pad * n > left) px *= (left - pad * n) / Names();
            float extra = wide ? Math.Max(0, left - pad * n - Names()) / n : 0;
            var at = new RectangleF[n];
            for (int i = 0; i < n; i++) { float w = side + pad + extra + NameWidth(tiles[i].Name, px); at[i] = new(x, y, w, h); x += w + gap; }
            foreach (int i in Enumerable.Range(0, n).OrderBy(i => tiles[i].Id == lit))
            {
                string id = tiles[i].Id, name = tiles[i].Name;
                var r = at[i];
                bool enabled = tiles[i].On, on = id == lit && enabled;
                bool down = enabled && Down(id);
                var st = PushModsIn(g, i); var held = PushDown(g, down, r, s);
                Color block = enabled ? PageColor() : ArtworkTheme.Mix(PageColor(), Color.White, .6f);   // (pale while it cannot be used)
                if (on) { CloseIn(g, r.X, r.Y, r.Width, r.Height, since); SelectFrame(g, r.X, r.Y, r.Width, r.Height); }
                if (down || on && since < .2f) Tile(g); else Kept(g, $"tile:{id}|{on}|{enabled}|{over}|{side}", r.X, r.Y, r.Width, r.Height, Tile);
                void Tile(Graphics g)
                {
                if (!on) PlateEdge(g, enabled ? ModEdge : block, r.X, r.Y, r.Width, r.Height, 2 * s);
                using (var b = new SolidBrush(A(on ? PageColor() : enabled ? Color.White : ModOff))) g.FillRectangle(b, r);
                if (!over) Poly(g, on ? ArtworkTheme.Mix(block, Color.Black, .3f) : block, (r.X, r.Y), (r.X + side + 6 * s, r.Y), (r.X + side - 6 * s, r.Bottom), (r.X, r.Bottom));
                if (on) { ModsFlash(g, r.X, r.Y, r.Width, r.Height, since); }
                float z = over ? 22 * s : side * .6f, mx = r.X + ((over ? r.Width : side) - z) / 2, my = over ? r.Y + 6 * s : r.Y + (h - z) / 2;
                DrawMark(g, tiles[i].Mark, (a, b) => new(mx + a * z / 48, my + b * z / 48), over && !on ? block : Color.White);
                PaintName(g, name, (r.X + side + r.Right) / 2, over ? r.Bottom - 12 * s : r.Y + h / 2, px, on ? Color.White : enabled ? ModInkOn : ArtworkTheme.Mix(ModInkOff, Color.White, .3f), on ? 1 : 0, Color.Transparent);
                }
                PopDown(g, held, down, r); PopFade(g, st);
                Says(id, tiles[i].Name); if (enabled) AddHit(id, r.X, r.Y, r.Width, r.Height);
                if (on) _help = UiLocaleText(tiles[i].Help);
            }
        }

        string _modSlides = "";   // (the picked row, when its name slides)
        string _modPicture = ""; double _modPictureAt = -9;
        string _modShowSeen = "all"; int _modShowFrom; double _modShowAt = -9;   // (the list's tab, and since when)
        // The picked mod: its picture in a black frame beside the list, its name, kind, maker and description under it.
        void PaintModPicture(Graphics g, int W, int H, int index)
        {
            // (nothing to pick: the plate says so, and why)
            _modEmpty = index >= 0 ? "" : _modFind != "" ? "Try another name, or clear the search." : _modShow == "on" ? "Every mod is off." : _modShow == "off" ? "Every mod is on." : "No mod has a warning.";
            var m = index >= 0 ? _modLines[index] : _mods.Count > 0
                ? new ModLine { Title = UiLocaleText("No mods match"), About = UiLocaleText(_modEmpty) }
                : new ModLine { Title = UiLocaleText("No mods yet"), About = UiLocaleText("Get some in Browse mods, or add one from a file. New ones turn on by themselves.") };
            if (index < 0 && !_modsChecked) m = new ModLine { Title = UiLocaleText("Your mods") };
            string of = index >= 0 ? PictureKey(m) : ""; if (of != _modPictureFor) (_modPictureFor, _modPictureForAt) = (of, Now);
            var (pw, ph) = SidePictureSize(W, H); var (ready, image) = PictureOf(of, pw, ph);
            // (nothing yet for a moment, rather than its kind's shape first and then the picture)
            bool waits = !ready && image == null && Now - _modPictureForAt < .25;
            if (ready && index >= 0) foreach (int next in new[] { index + 1, index - 1 }) if (next >= 0 && next < _modLines.Count) PictureOf(PictureKey(_modLines[next]), pw, ph);
            // (another picture comes in from the right; the shape for mods without one stays while it is the same)
            string scene = KindOf(m.Names), shown = image == null ? scene : of; if (shown != _modPicture && !waits) (_modPicture, _modPictureAt) = (shown, Now);
            PaintSidePicture(g, W, H, image, scene, m.Title, !string.IsNullOrEmpty(m.Meta) ? m.Meta : m.Sub, m.About, (float)(Now - _modPictureAt), m.Names.Length > 0 && m.Names.All(_modFlipped.Contains) ? (float)(Now - _modFlippedAt) : 9, ModShownOn(m), waits);
        }
        string _modEmpty = "";
        string _pluginsSay = "";   // (what the Plugins page says beside its picture: for the checks)
        string _modPictureFor = ""; double _modPictureForAt = -9;
        (float W, float H) SidePictureSize(int W, int H)
        {
            float s = _s, w = W - Gutter * .62f * s - (Gutter + ModsListWidth) * s - 58 * s;
            return (w, Math.Min(w * 9 / 16, (H - (StatusH + 14) * s - ModTilesTop * s) * .56f));
        }

        // A page's side: a picture (or a scene drawn from a mark) in a black frame, and under it a name and what there is to say.
        // Returns where the text starts and the room it has.
        (float X, float Y, float Room) PaintSidePicture(Graphics g, int W, int H, Bitmap image, string scene, string title, string meta, string about, float since, float flipped = 9, bool flippedOn = true, bool waits = false)
        {
            float s = _s, top = ModTilesTop * s, bottom = H - (StatusH + 14) * s, x = (Gutter + ModsListWidth) * s + 58 * s;
            var (w, h) = SidePictureSize(W, H); float room = w, edge = 4 * s;
            float t = Clamp01((float)(Now - _viewAt - .05) / .25f), into = (1 - ArtworkTheme.Ease(t)) * 120 * s;
            var move = PushFade(g, Clamp01(t * 1.5f), 0); g.TranslateTransform(into, 0);
            Poly(g, ArtworkTheme.Fade(Color.Black, .16f), (x + w + edge, top + 7 * s), (x + w + 9 * s, top + 7 * s), (x + w + 9 * s, top + h + 9 * s), (x + 5 * s, top + h + 9 * s), (x + 5 * s, top + h + edge), (x + w + edge, top + h + edge));
            PlateEdge(g, ModEdge, x, top, w, h, edge);
            var clip = g.Save(); g.SetClip(new RectangleF(x, top, w, h), CombineMode.Intersect);
            float slide = (1 - ArtworkTheme.Ease(Clamp01(since / .13f))) * 34 * s;
            PushHop(g, x + w / 2, top + h / 2, .05f * Math.Max(0, Hop(flipped, flippedOn)));   // (undone with the clip)
            if (image != null && image.Width > 0 && image.Height > 0)
            {
                using (var b = new SolidBrush(A(KindTint(scene, false)))) g.FillRectangle(b, x, top, w, h);
                g.DrawImage(image, new RectangleF(x + slide, top, w, h), _alpha);   // (read at this size: ModPictures.cs)
            }
            else if (waits) { using var b = new SolidBrush(A(KindTint(scene, false))); g.FillRectangle(b, x, top, w, h); }
            else PaintModScene(g, scene, x, top, w, h, x + w / 2 + slide);
            g.Restore(clip);

            float px = 30 * s, y = top + h + 36 * s; bool latin = title.All(k => k < 0x180);
            float Wide(string q, float px) => latin ? NameWidth(q, px) : ArtworkTheme.TextWidth(g, q, FB(px, true), 0, false);
            float full = Wide(title, px);
            // (a long name on two lines, broken at the space nearest its middle)
            int half = full <= room * 1.4f ? -1 : Enumerable.Range(1, Math.Max(0, title.Length - 2)).Where(i => title[i] == ' ').OrderBy(i => Math.Abs(i - title.Length / 2)).DefaultIfEmpty(-1).First();
            if (half > 0)
            {
                string one = title[..half], two = title[(half + 1)..];
                px = 23 * s; px = Math.Clamp(px * room / Math.Max(Wide(one, px), Wide(two, px)) * .99f, 17 * s, px);
                ModName(g, one, x, y - 4 * s, px, ModInkOn, 0, room, false);
                ModName(g, two, x, y - 4 * s + px * 1.2f, px, ModInkOn, 0, room, false);
                y += px * 1.2f - 4 * s;
            }
            else
            {
                if (full > room) px = Math.Max(17 * s, px * room / full * .99f);
                ModName(g, title, x, y, px, ModInkOn, 0, room, false);
            }
            y += 24 * s;
            if (!string.IsNullOrEmpty(meta))
            {   // (its kind on the color that its row has, then who made it)
                var parts = meta.Split('\u00B7', 2, StringSplitOptions.TrimEntries); float at = x;
                if (parts.Length == 2 || scene != "mods")
                {
                    float cw = ArtworkTheme.TextWidth(g, parts[0], FB(14.5f * s, true)) + 24 * s;
                    if (cw < room * .7f)
                    {
                        Poly(g, KindColor(scene), (x, y), (x + cw + 5 * s, y), (x + cw - 5 * s, y + 25 * s), (x, y + 25 * s));
                        ArtworkTheme.Label(g, parts[0], FB(14.5f * s, true), A(Color.White), x + 10 * s, y, 25 * s);
                        at += cw + 14 * s; parts[0] = "";
                    }
                }
                string rest = string.Join("  \u00B7  ", parts.Where(p => p != ""));
                if (rest != "") ArtworkTheme.Label(g, ArtworkTheme.FitText(g, rest, FB(16 * s), 0, x + room - at), FB(16 * s), A(ArtworkTheme.Muted), at, y, 25 * s);
                y += 38 * s;
            }
            if (!string.IsNullOrEmpty(about)) ArtworkTheme.DrawWrapped(g, about, FB(16 * s), A(ArtworkTheme.Text), x - 2 * s, y, room, Math.Max(0, bottom - y));
            PopFade(g, move);
            return (x, y, room);
        }

        // Where a list has nothing in it (yet): the places of its rows, paler and paler, the first one saying why. A light runs
        // over them while something loads.
        void PaintEmptyRows(Graphics g, float x, float y, float w, float h, float pitch, int count, string text, bool loading)
        {
            float s = _s, run = loading ? (float)(Now * 1.1 % 1.6) - .3f : -9;
            for (int i = 0; i < count; i++, y += pitch)
            {
                float k = MathF.Max(0, 1 - i / 6f); if (k <= 0) break;
                var st = PushModsIn(g, 4 + i);
                using (var b = new SolidBrush(A(ArtworkTheme.Fade(ArtworkTheme.Mix(ModOff, PageColor(), .3f), .75f * k)))) g.FillRectangle(b, x, y, w, h);
                using (var b = new SolidBrush(A(ArtworkTheme.Fade(ArtworkTheme.Mix(Color.White, ModOff, .7f), k)))) g.FillRectangle(b, x + 1.5f * s, y + 1.5f * s, w - 3 * s, h - 3 * s);
                if (loading)
                {
                    var clip = g.Save(); g.SetClip(new RectangleF(x, y, w, h), CombineMode.Intersect);
                    float at = x + w * (run - i * .03f), wide = 90 * s;
                    Poly(g, ArtworkTheme.Fade(Color.White, .75f * k), (at, y), (at + wide, y), (at + wide - 14 * s, y + h), (at - 14 * s, y + h));
                    g.Restore(clip);
                }
                if (i == 0) ArtworkTheme.Label(g, text, FB(16 * s, true), A(ArtworkTheme.Muted), x + 16 * s, y, h);
                PopFade(g, st);
            }
        }

        static readonly string[] PluginTiles = ["setup_start", "setup_again", "setup_add", "act:rebuild"];
        bool HasSetupLog => !string.IsNullOrWhiteSpace(_setupLog);
        string[] PluginActionIds => HasSetupLog ? [.. PluginTiles, "setup_log"] : PluginTiles;
        // The Plugins page: what can be done as tiles, a row for each community plugin, and the download's progress on the side's plate.
        void PaintSetupModding(Graphics g, int W, int H)
        {
            float s = _s, x = Gutter * s, cw = ModsListWidth * s, end = 128 * s;
            bool busy = _setupModding, log = HasSetupLog;
            string about = "Plugins that some movesets and new fighters need.", step = string.IsNullOrEmpty(_setupStep) ? "" : UiLocaleText(_setupStep);
            var items = _stdPlugins.Where(p => p.Status == "runs").ToArray();
            // (never "ready" above a row that says Missing)
            if (_setupStep == PluginsReady && items.Count(p => p.Source != "custom" && !p.Fetched) is > 0 and var missing)
                step = missing == 1 ? UiLocaleText("1 plugin is missing") : OpenSmash.Launcher.UiLocale.Format("{0} plugins are missing", missing);
            _pluginsSay = step;
            bool stopped = !busy && _setupStep == "Download stopped";
            // (a download that stopped is red as far as it got)
            void Bar(float bx, float by, float bw)
            {
                PaintPanelBar(g, _setupProgress, bx, by, bw);
                if (stopped) using (var b = new SolidBrush(A(KindColor("skins")))) g.FillRectangle(b, bx, by, bw * Math.Clamp(_setupProgress, 0, 100) / 100f, 10 * s);
            }
            // What it is doing, or why it stopped, in words. Returns where that ends.
            float Said(float px, float py, float pw)
            {
                if (_setupSaid == "") return py;
                Font f = FB(16 * s, stopped); Color ink = stopped ? ArtworkTheme.Bad : ArtworkTheme.Text; float line = 24 * s;
                bool two = ArtworkTheme.TextWidth(g, _setupSaid, f) > pw;
                if (two && !busy) { ArtworkTheme.DrawWrapped(g, _setupSaid, f, A(ink), px - 2 * s, py, pw + 4 * s, 3 * line); return py + 3 * line; }
                ArtworkTheme.Label(g, ArtworkTheme.FitText(g, _setupSaid, f, 0, pw), f, A(ink), px, py, line);
                return py + line;
            }
            float logX = x, logY = 0;
            void Progress(float px, float py, float pw, Color ink)
            {
                ArtworkTheme.Label(g, step, FB(15 * s), A(ink), px, py, 20 * s);
                ArtworkTheme.Label(g, _setupProgress + "%", FB(15 * s, true), A(ink), 0, py, 20 * s, 0, StringAlignment.Far, px + pw);
                Bar(px, py + 28 * s, pw);
            }
            if (ModsWide)
            {
                var (tx, ty, room) = PaintSidePicture(g, W, H, null, "plugins", UiLocaleText(step != "" ? step : "Community plugins"), "", step != "" ? "" : UiLocaleText(about), 9);
                if (step != "")
                {
                    if (busy || stopped) { Bar(tx, ty + 4 * s, room); ty += 26 * s; }   // (nothing to show once they are ready)
                    ty = Said(tx, ty, room);
                }
                (logX, logY) = (tx + 3 * s, ty + 14 * s);
            }
            PaintSectionHead(g, "Plugins", sub: true);

            if (_pageNew) (_pageNew, _sel) = (false, 0);
            if (Array.IndexOf(PluginActionIds, _hover) is >= 0 and int over) _sel = over;
            string lit = PluginActionIds[Math.Clamp(_sel, 0, PluginActionIds.Length - 1)];
            float since = ModsLitFor(lit);
            if (busy) _help = step;
            PaintModTiles(g, [
                new("setup_start", "Download", "get", "Download the community plugins that are missing.", !busy),
                new("setup_again", "Download again", "retry", "Download every community plugin again.", !busy),
                new("setup_add", "Add", "add", "Add plugin files of your own.", !busy),
                new("act:rebuild", "Rebuild", "build", "Build the plugins that your mods bring.", !busy && !Busy)], lit, since);

            float y = 222 * s, bottom = H - (StatusH + 14) * s;
            if (!ModsWide)
            {
                if (step != "") { Progress(x, y, cw, ArtworkTheme.Text); y = Said(x, y + 48 * s, cw - (log ? 110 * s : 0)); if (log) { (logX, logY) = (x + cw - ArtworkTheme.TextWidth(g, "Log", FB(18 * s, true)) - 59 * s, y - 24 * s); y += 14 * s; } y += 8 * s; }
                else { ArtworkTheme.Label(g, about, FB(16 * s), A(ArtworkTheme.Muted), x, y, 24 * s); y += 32 * s; }
            }
            float rowH = 48 * s, rows = Math.Min(rowH, (bottom - y) / Math.Max(1, items.Length));
            for (int i = 0; i < items.Length; i++)
            {
                var st = PushModsIn(g, 4 + i);
                bool custom = items[i].Source == "custom", ready = custom || items[i].Fetched;
                RowPlate(g, "plugins", x, y + 4 * s, cw, rows - 7 * s, false, ready);
                KindBlock(g, "plugins", x, y + 4 * s, 52 * s, rows - 7 * s, false, ready);
                float cy = y + 4 * s + (rows - 7 * s) / 2;
                using (new Scheme(ArtworkTheme, ModFill("plugins", false, ready), ModInk("plugins", false, ready), Slate))
                {
                    float room = cw - end - 100 * s;
                    float w = ModName(g, items[i].Name.Replace(".nro", ""), x + 68 * s, cy, Math.Min(19 * s, rows * .46f), ArtworkTheme.Text, 0, room);
                    if (w + 60 * s < room) ArtworkTheme.Label(g, ArtworkTheme.FitText(g, items[i].Version, FB(14 * s), 0, room - w - 14 * s), FB(14 * s), A(ArtworkTheme.Muted), x + 82 * s + w, cy - 12 * s, 24 * s);
                }
                ModSwitch(g, custom ? "Yours" : ready ? "Ready" : "Missing", x + cw - end, cy - Math.Min(26 * s, rows - 15 * s) / 2, end - 12 * s, Math.Min(26 * s, rows - 15 * s), ready, !ready);
                PopFade(g, st);
                y += rows;
            }
            if (items.Length == 0) PaintEmptyRows(g, x, y + 4 * s, cw, rowH - 7 * s, rowH, 6, busy || !_modsChecked ? "Loading\u2026" : "Nothing here yet. Download gets them all.", busy || !_modsChecked);
            if (log)
            {   // (all that was said while it ran, in a box: only for who asks)
                float bw = ArtworkTheme.TextWidth(g, "Log", FB(18 * s, true)) + 56 * s, bh = 44 * s; bool on = lit == "setup_log";
                if (on) CloseIn(g, logX, logY, bw, bh, since);
                Color second = ArtworkTheme.Second; ArtworkTheme.Second = PageColor();
                ArtworkTheme.ButtonAnimated(g, "Log", logX, logY, bw, bh, s, false, on ? 1 : 0, true, 18 * s, _alpha, press: Press("setup_log"));
                ArtworkTheme.Second = second;
                AddHit("setup_log", logX, logY, bw, bh);
                if (on) _help = "See what the download wrote.";
            }
        }

        void PaintMods(Graphics g, int W, int H)
        {
            float s = _s, x = Gutter * s, cw = ModsListWidth * s;
            FitPills(g);
            int picked = PickedMod();
            string litAction = LitModAction();
            float since = ModsLitFor(litAction != "" ? litAction : _modBar != "" ? _modBar : "mod:" + (picked < 0 ? "" : string.Join("/", _modLines[picked].Names)));   // (going along a row's own buttons does not pick it anew)
            if (ModsWide) PaintModPicture(g, W, H, picked);
            PaintSectionHead(g, "Your mods", sub: true);
            _soundAt = _modBar + _modPart + (_openDropdownKey != null ? _dropdownHoverIndex : "");   // (MenuSounds.cs)
            PaintModTiles(g, ModTiles(), litAction, since, wide: false);

            // List. _modScroll is a pixel offset in unscaled units; rows grow when they carry a description.
            float top = ModListTop;
            float view = ModListView;
            string note = PresetNote();
            if (note != "")
            {
                var st = PushModsIn(g, 1);
                if (ArtworkTheme.TextWidth(g, note, FB(14.5f * s, true), 0, false) > cw - 28 * s) note = PresetNote(shorter: true);
                // (on yellow, as everything that is on)
                float ny = top - 74 * s, nw = Math.Min(cw + 2 * s, ArtworkTheme.TextWidth(g, note, FB(14.5f * s, true), 0, false) + 30 * s);
                Poly(g, PillYellow, (x - 2 * s, ny), (x + nw, ny), (x + nw - 8 * s, ny + 23 * s), (x - 2 * s, ny + 23 * s));
                ArtworkTheme.Label(g, note, FB(14.5f * s, true), A(PillInk), x + 10 * s, ny, 23 * s);
                PopFade(g, st);
            }
            float content = 0;
            foreach (var line in _modLines) content += line.RowH;
            int maxScroll = (int)Math.Max(0, content - view);
            if (_modScroll > maxScroll) _modScroll = maxScroll;
            float typeX = x + cw - (PillW + 12) * s;
            {
                var st = PushModsIn(g, 2);
                var hf = FB(14 * s);
                var tf = FB(14 * s, true);
                float sp = 0, hy = top - 44 * s, hh = 32 * s, hx = x;
                bool bar = _mods.Count > 0;   // (the tabs and the link on a black bar beside the box)
                Color faint = Color.FromArgb(255, 190, 204, 212);
                if (bar)
                {
                    // (2026-12-20) Finding a mod in a long list: a search box (typing anywhere on the page goes to it) and
                    // ALL / ON / OFF / WARNINGS with their counts, where INSTALLED (n) was. BuildModLines keeps the rows that fit.
                    float Others()   // (the box gets what the tabs and the link leave)
                    {
                        float all = ArtworkTheme.TextWidth(g, "Open folder", hf) + ArtworkTheme.TextWidth(g, ModSortWords, hf) + 88 * s;
                        for (int i = 0; i < ModShowKeys.Length; i++)
                            if (i < 3 || _modCounts[3] > 0 || _modShow == "warn") all += ArtworkTheme.TextWidth(g, ModShowNames[i], tf) + ArtworkTheme.TextWidth(g, _modCounts[i].ToString(), hf) + 32 * s;
                        return all;
                    }
                    float others = Others(), gap = 26 * s;
                    if (cw - others < 130 * s)
                    {   // (long words, little room: the tabs closer together, then everything on the line smaller)
                        gap = 18 * s; others -= 32 * s;
                        if (cw - others < 116 * s)
                        {
                            float fit = Math.Clamp((cw - 116 * s - 120 * s) / (others - 120 * s), .72f, 1);
                            (hf, tf) = (FB(hf.Size * fit), FB(tf.Size * fit, true)); others = Others() - 32 * s;
                        }
                    }
                    float fw = Math.Clamp(cw - others, 100 * s, 250 * s);
                    bool typing = _modFind.Length > 0 || _modFindOn;
                    float fe = typing ? 1 : 0; bool find = _modBar == "modfind";
                    if (find) { CloseIn(g, hx, hy, fw, hh, since); SelectFrame(g, hx, hy, fw, hh); _help = UiLocaleText("Find a mod by its name, maker or category."); }
                    SettingsBox(g, hx, hy, fw, hh, fe, typing);
                    float gx = hx + 17 * s, gy = hy + hh / 2 - s, gr = 4 * s;
                    using (var pen = new Pen(A(ArtworkTheme.Muted), Math.Max(1.2f, 1.4f * s)))
                    {
                        g.DrawEllipse(pen, gx - gr, gy - gr, gr * 2, gr * 2);
                        g.DrawLine(pen, gx + gr * 0.75f, gy + gr * 0.75f, gx + gr * 1.8f, gy + gr * 1.8f);
                    }
                    float fx = hx + 32 * s, fmax = fw - 32 * s - 28 * s;
                    if (!typing) ArtworkTheme.Label(g, ArtworkTheme.FitText(g, UiLocaleText("Search"), hf, 0, fw - 40 * s), hf, A(ArtworkTheme.Dim), fx, hy, hh, sp);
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
                    if (ByPad && _modFind.Length == 0 && SignFor(Avalonia.Input.Key.F3) is { } sign) { float z = MathF.Round(23 * s); PaintSign(g, sign, hx + fw - SignWidth(sign, z) - 6 * s, hy + hh / 2, z); }   // (the button that searches: PadSigns.cs)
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
                    Poly(g, ModEdge, (hx + fw + 14 * s, hy - s), (x + cw + 2 * s, hy - s), (x + cw + 2 * s, hy + hh + s), (hx + fw + 4 * s, hy + hh + s));
                    hx += fw + 28 * s;
                    for (int i = 0; i < ModShowKeys.Length; i++)
                    {
                        if (i == 3 && _modCounts[3] == 0 && _modShow != "warn") continue;   // (no warnings: no tab for them)
                        string id = "modshow:" + ModShowKeys[i];
                        bool on = _modShow == ModShowKeys[i];
                        bool there = _modBar == id;
                        bool down = Down(id);
                        float tabW = ArtworkTheme.TextWidth(g, ModShowNames[i], tf) + ArtworkTheme.TextWidth(g, _modCounts[i].ToString(), hf) + 6 * s;
                        var tabAt = new RectangleF(hx - 9 * s, hy + 3 * s, tabW + 18 * s, hh - 6 * s); var held = PushDown(g, down, tabAt, s);
                        if (there)
                        {
                            CloseIn(g, hx - 9 * s, hy + 3 * s, tabW + 18 * s, hh - 6 * s, since); SelectFrame(g, hx - 9 * s, hy + 3 * s, tabW + 18 * s, hh - 6 * s);
                            using (var b = new SolidBrush(A(on ? PillYellow : Color.White))) g.FillRectangle(b, hx - 9 * s, hy + 3 * s, tabW + 18 * s, hh - 6 * s);
                            _help = UiLocaleText(i switch { 0 => "Show every mod.", 1 => "Show the mods that are on.", 2 => "Show the mods that are off.", _ => "Show the mods with a warning." });
                        }
                        else if (on)
                        {
                            float over = Math.Min(13 * s, gap * .5f);   // (clear of the next one's name where they stand close)
                            Poly(g, PillYellow, (hx - over + 6 * s, hy + 3 * s), (hx + tabW + over, hy + 3 * s), (hx + tabW + over - 6 * s, hy + hh - 3 * s), (hx - over, hy + hh - 3 * s));
                        }
                        float w1 = ArtworkTheme.Label(g, ModShowNames[i], tf, A(on || there ? PillInk : Color.White), hx, hy, hh, sp);
                        float w2 = ArtworkTheme.Label(g, _modCounts[i].ToString(), hf, A(on || there ? PillInk : faint), hx + w1 + 6 * s, hy, hh, sp);
                        PopDown(g, held, down, tabAt);
                        AddHit(id, hx - 8 * s, hy, w1 + w2 + 22 * s, hh);
                        hx += w1 + w2 + gap;
                    }
                    {   // (the list's order: each press the next one - ModSort.cs)
                        float sortW = ArtworkTheme.TextWidth(g, ModSortWords, hf); bool there = _modBar == "modsort", down = Down("modsort");
                        var sortAt = new RectangleF(hx - 9 * s, hy + 3 * s, sortW + 18 * s, hh - 6 * s); var held = PushDown(g, down, sortAt, s);
                        if (there)
                        {
                            CloseIn(g, sortAt.X, sortAt.Y, sortAt.Width, sortAt.Height, since); SelectFrame(g, sortAt.X, sortAt.Y, sortAt.Width, sortAt.Height);
                            using (var b = new SolidBrush(A(Color.White))) g.FillRectangle(b, sortAt.X, sortAt.Y, sortAt.Width, sortAt.Height);
                            _help = UiLocaleText("Change the order of the list.");
                        }
                        ArtworkTheme.Label(g, ModSortWords, hf, A(there ? PillInk : faint), hx, hy, hh, sp);
                        PopDown(g, held, down, sortAt); AddHit("modsort", hx - 8 * s, hy, sortW + 16 * s, hh);
                    }
                }
                else if (!ByPad && !_modsChecked) { bar = true; Poly(g, ModEdge, (x - 2 * s, hy - s), (x + cw + 2 * s, hy - s), (x + cw + 2 * s, hy + hh + s), (x - 2 * s, hy + hh + s)); }   // (the list is on its way: its bar stands already. Without any mod there is nothing to stand on it)
                // (the mods folder: a link here, where the ON column's name was - the switches say ON / OFF themselves)
                if (!ByPad)
                {
                    float lw = ArtworkTheme.TextWidth(g, "Open folder", hf, sp), lx = x + cw - lw - (bar ? 14 * s : 0);
                    var link = new RectangleF(lx - 9 * s, hy + 3 * s, lw + 18 * s, hh - 6 * s); bool down = Down("act:open"); var held = PushDown(g, down, link, s);
                    if (_modBar == "act:open")
                    {
                        CloseIn(g, lx - 9 * s, hy + 3 * s, lw + 18 * s, hh - 6 * s, since); SelectFrame(g, lx - 9 * s, hy + 3 * s, lw + 18 * s, hh - 6 * s);
                        using (var b = new SolidBrush(A(Color.White))) g.FillRectangle(b, lx - 9 * s, hy + 3 * s, lw + 18 * s, hh - 6 * s);
                        _help = UiLocaleText("Open the folder that holds your mods.");
                    }
                    ArtworkTheme.Label(g, "Open folder", hf, A(_modBar == "act:open" ? PillInk : bar ? Color.White : ArtworkTheme.Muted), lx, hy, hh, sp);
                    PopDown(g, held, down, link);
                    AddHit("act:open", lx - 8 * s, hy, lw + 16 * s, hh);
                }
                PopFade(g, st);
            }

            if (_modLines.Count == 0)
            {
                bool none = _mods.Count == 0;
                PaintEmptyRows(g, x, top + 5 * s, cw, 31 * s, 38 * s, Math.Max(1, (int)(view / 38)), !_modsChecked ? "Loading\u2026" : ModsWide ? "" : none ? "No mods yet" : "No mods match", !_modsChecked);
                if (none && _modsChecked && !ModsWide)
                {
                    var st = PushModsIn(g, 5);
                    // (a sentence in each row, as large as the longer one fits)
                    var told = UiLocaleText("Get some in Browse mods, or add one from a file. New ones turn on by themselves.").Replace(". ", ".\n").Replace("。", "。\n").TrimEnd().Split('\n');
                    float px = 15.5f * s, wide = told.Max(l => ArtworkTheme.TextWidth(g, l, FB(px), 0, false)); if (wide > cw - 28 * s) px *= (cw - 28 * s) / wide;
                    for (int i = 0; i < told.Length; i++) ArtworkTheme.Label(g, told[i], FB(px), A(ArtworkTheme.Muted), x + 14 * s, top + (43 + 38 * i) * s, 31 * s);
                    PopFade(g, st);
                }
            }

            float yAcc = 0, scrolled = Math.Min(ModsScrolled(), maxScroll);
            int drawn = 0;
            float listBottom = top + view * s;
            int openPick = -1;
            float openPickX = 0, openPickY = 0, openPickW = 0, openPickH = 0;
            var listClip = g.Save();
            g.SetClip(new RectangleF(0, top - 3 * s, W, Math.Max(1, listBottom - top + 6 * s)), CombineMode.Intersect);
            // (another tab: its mods come in from that tab's side)
            if (_modShow != _modShowSeen) (_modShowFrom, _modShowSeen, _modShowAt) = (Math.Sign(Array.IndexOf(ModShowKeys, _modShow) - Array.IndexOf(ModShowKeys, _modShowSeen)), _modShow, Now - _viewAt < .4 ? -9 : Now);
            float comes = 1 - ArtworkTheme.Ease(Clamp01((float)(Now - _modShowAt) / .13f));
            var tab = PushFade(g, 1 - .7f * comes, 0); g.TranslateTransform(_modShowFrom * 60 * s * comes, 0);
            var seen = new List<(int I, float Y, int N)>();
            ModRowsMoved(_modShow + "/" + _modFind);
            float closes = 1 - ArtworkTheme.Ease(Clamp01((float)(Now - _modGapAt) / .13f));
            for (int i = 0; i < _modLines.Count; yAcc += _modLines[i++].RowH)
            {
                float ly = yAcc - scrolled - (i >= _modGapFrom ? _modGap * _modLines[i].RowH * closes : 0);
                if (ly + _modLines[i].RowH > 0 && ly < view) seen.Add((i, ly, drawn++));
            }
            // (the picked one last: its frame lies over the rows beside it)
            // (and a pack's parts come out from under it)
            if (closes > 0 && _modGap > 0) seen.Reverse();
            foreach (var (i, topUnscaled, order) in seen.OrderBy(r => r.I == picked))
            {
                var m = _modLines[i];
                float rowUnscaled = m.RowH;
                bool isOn = ModShownOn(m), mixed = ModShownMixed(m);
                int rowIndex = ModActionCount + i;
                string id = $"modrow:{rowIndex}";
                float ry = MathF.Round(top + topUnscaled * s);   // (whole pixels: a row at rest is a picture, which would blur between them)
                float rowH = rowUnscaled * s;
                var st = PushModsIn(g, 4 + order);
                string removeId = "modremove:" + i, folderId = "modfolder:" + i;
                float line0 = m.Child ? 40 * s : 0;
                bool lit = i == picked && _sel >= ModActionCount && _modBar == "";
                float barX = x + line0, barY = ry + MathF.Round(5 * s), barW = cw - line0, barH = rowH - 7 * s;
                // The row's own remove, an x left of its switch (and of a list of colors), and the list left of the switch.
                float pickW = m.Pick ? 150 * s : 0, removeW = 28 * s, removeX = (m.Pick ? typeX - pickW - 34 * s : typeX - 26 * s) - removeW - 8 * s;
                // ... and left of that the mod's own folder.
                float folderW = HasFolder(m) ? 30 * s : 0, folderX = removeX - folderW;
                float tw = PillW * s, txx = typeX, tyy = ry + s + (rowH - 24 * s) / 2;
                float ddH = 26 * s, ddX = typeX - pickW - 34 * s, ddY = ry + s + (rowH - ddH) / 2;
                bool picks = m.Pick && m.Variants.Length > 0, isOpen = picks && _openDropdownKey == "modpick:" + m.GroupKey;
                string ddId = "modpick:dd:" + i;
                float opens = picks ? ArtworkTheme.Ease(Hov(ddId, _hover == ddId || isOpen)) : 0;
                float flipped = _modFlippedAt > Now - .3 && m.Names.All(_modFlipped.Contains) ? (float)(Now - _modFlippedAt) : 9;
                float topped = ry; string kind = KindOf(m.Names);
                void Row(Graphics g)
                {
                float ry = topped;
                RowPlate(g, kind, barX, barY, barW, barH, lit, isOn || mixed, framed: true);
                if (lit) ModsFlash(g, barX, barY, barW, barH, since);
                ModSweep(g, barX, barY, barW, barH, flipped, isOn);
                using var onRow = new Scheme(ArtworkTheme, ModFill(kind, lit, isOn || mixed), ModInk(kind, lit, isOn || mixed), Slate);
                ry += s;
                float tx;
                {   // (the same block on every row, so that the names line up)
                    float block = (m.Child ? 22 : 54) * s;
                    if (m.Child) Poly(g, lit ? ArtworkTheme.Mix(KindColor(kind), Color.Black, .22f) : KindTint(kind, isOn), (barX, barY), (barX + block + 6 * s, barY), (barX + block - 6 * s, barY + barH), (barX, barY + barH));
                    else KindBlock(g, kind, barX, barY, block, barH, lit, isOn || mixed, Hop(flipped, isOn));
                    tx = barX + block + 16 * s;
                }
                if (m.Header)
                {
                    float cy = ry + rowH / 2, ca = 5 * s;
                    using var pen = new Pen(A(lit && _modPart == "open" ? FrameYellow : ArtworkTheme.Text), Math.Max(2, 2.6f * s));
                    if (m.Open)
                        g.DrawLines(pen, new[] { new PointF(tx, cy - ca * 0.4f), new PointF(tx + ca, cy + ca * 0.45f), new PointF(tx + ca * 2, cy - ca * 0.4f) });
                    else
                        g.DrawLines(pen, new[] { new PointF(tx, cy - ca), new PointF(tx + ca * 0.8f, cy), new PointF(tx, cy + ca) });
                    tx += 20 * s;
                }
                float filesRight = folderX - 4 * s;
                // (2026-12-20) one line per mod so a long list fits: name, then category/author and warning chips beside it
                float textW = Math.Max(40 * s, filesRight - tx - 24 * s);
                // (the warnings first: the name and what is beside it get the room they leave)
                var chips = new List<(string Text, bool Red)>();
                if (m.HasChips)
                {
                    if (m.Online == "unsafe") chips.Add(("Not online safe", true));
                    else if (m.Online == "same") chips.Add(("Everyone needs it", false));
                    else if (m.Online == "caution") chips.Add(("Check before online", false));
                    if (m.Code == "waiting") chips.Add(("Plugin not built", true));
                    if (m.Skipped > 0) chips.Add((OpenSmash.Launcher.UiLocale.Format("{0} not loaded", m.Skipped), true));
                }
                if (_modsNew.Count > 0 && m.Names.Any(_modsNew.Contains)) chips.Add(("Just added", false));
                float ChipsW() => chips.Sum(c => ArtworkTheme.TextWidth(g, c.Text, FB(11.5f * s, true)) + 22 * s);
                while (chips.Count > 1 && ChipsW() > textW * .55f) chips.RemoveAt(chips.Count - 1);
                if (chips.Count > 0) textW = Math.Max(40 * s, textW - ChipsW() + 10 * s);
                float limit = tx + textW;
                float titleW = ModName(g, m.Title, tx, ry + rowH / 2, 17.5f * s, lit ? Color.White : ArtworkTheme.Text, lit ? 1 : 0, textW, since: lit ? since : 0);
                float bx = tx + titleW + 14 * s;
                string meta = !string.IsNullOrEmpty(m.Sub) ? m.Sub : m.Meta;
                if (!string.IsNullOrEmpty(meta) && bx < limit - 40 * s)
                {
                    var mf = FB(13 * s);
                    // (no room for all of it: its first part, the category, or nothing)
                    if (ArtworkTheme.TextWidth(g, meta, mf) > limit - bx) meta = meta.Split('\u00B7')[0].Trim();
                    if (ArtworkTheme.TextWidth(g, meta, mf) > limit - bx) meta = "";
                    float mw = ArtworkTheme.Label(g, meta, mf, A(lit ? Color.White : isOn || mixed ? ArtworkTheme.Muted : ArtworkTheme.Text), bx, ry, rowH);
                    if (mw > 0) bx += mw + 10 * s; else bx -= 4 * s;
                }
                foreach (var (text, red) in chips)
                    bx += Badge(g, text, bx, ry + (rowH - 20 * s) / 2, red ? Color.FromArgb(255, 200, 40, 32) : PillYellow, red ? Color.White : PillInk) + 6 * s;
                if (lit && HasFolder(m) && !ByPad)
                {
                    bool opened = Down(folderId), there = _modPart == "folder"; var at = new RectangleF(folderX, barY + 3 * s, 28 * s, barH - 6 * s); var held = PushDown(g, opened, at, 2 * s);
                    if (there) using (var b = new SolidBrush(A(Color.White))) g.FillRectangle(b, at);
                    float fcx = at.X + at.Width / 2, fcy = ry + rowH / 2;
                    Poly(g, there ? PillInk : ArtworkTheme.Muted, (fcx - 7.5f * s, fcy - 6 * s), (fcx - 1.5f * s, fcy - 6 * s), (fcx + .5f * s, fcy - 3.5f * s), (fcx + 7.5f * s, fcy - 3.5f * s), (fcx + 7.5f * s, fcy + 6 * s), (fcx - 7.5f * s, fcy + 6 * s));
                    PopDown(g, held, opened, at);
                }
                if (lit && !Busy && !ByPad)
                {
                    bool gone = Down(removeId); var cross = new RectangleF(removeX, barY + 3 * s, removeW, barH - 6 * s); var held = PushDown(g, gone, cross, 2 * s);
                    if (_modPart == "remove") using (var b = new SolidBrush(A(Color.FromArgb(255, 200, 40, 32)))) g.FillRectangle(b, removeX, barY + 3 * s, removeW, barH - 6 * s);
                    float rcx = removeX + removeW / 2, rcy = ry + rowH / 2, ra = 4.5f * s;
                    using var pen = new Pen(A(_modPart == "remove" ? Color.White : ArtworkTheme.Muted), Math.Max(1.6f, 2 * s));
                    g.DrawLine(pen, rcx - ra, rcy - ra, rcx + ra, rcy + ra);
                    g.DrawLine(pen, rcx - ra, rcy + ra, rcx + ra, rcy - ra);
                    PopDown(g, held, gone, cross);
                }
                if (picks)
                {
                    if (lit && _modPart == "pick") using (var b = new SolidBrush(A(FrameYellow))) g.FillRectangle(b, ddX - 3 * s, ddY - 3 * s, pickW + 6 * s, ddH + 6 * s);
                    using var inList = new Scheme(ArtworkTheme, Color.White, isOn || lit ? ModInkOn : ModInkOff, Slate);
                    SettingsBox(g, ddX, ddY, pickW, ddH, opens, isOpen);
                    int ai = Math.Clamp(m.Active, 0, m.Variants.Length - 1);
                    string label = m.Variants[ai] ?? "";
                    var ddClip = g.Save();
                    g.SetClip(new RectangleF(ddX + 10 * s, ddY, Math.Max(1, pickW - 36 * s), ddH), CombineMode.Intersect);
                    ArtworkTheme.Label(g, label, FB(13 * s), A(isOn ? ArtworkTheme.Text : ArtworkTheme.Muted), ddX + 12 * s, ddY, ddH, 0);
                    g.Restore(ddClip);
                    PaintChevron(g, ddX + pickW - 18 * s, ddY + ddH / 2, isOpen);
                }
                var hop = PushHop(g, txx + tw / 2, ry + rowH / 2, Down("modtoggle:" + i) ? -.08f : .16f * Hop(flipped, isOn));
                float pillH = Math.Min(SwitchH * s, rowH - 9 * s);   // (clear of the row's own edge)
                ModSwitch(g, mixed ? "Some" : isOn ? "On" : "Off", txx, ry + (rowH - pillH) / 2, tw, pillH, isOn || mixed);
                g.Restore(hop);
                ModsFlash(g, txx, ry + (rowH - SwitchH * s) / 2, tw, SwitchH * s, flipped);
                }
                // (what the picked row can do is said here: its picture says nothing)
                if (lit) _help = UiLocaleText(_modPart switch { "remove" => "Remove this mod.", "folder" => "Open this mod's folder.", "pick" => "Choose a color.", "open" => "Open or close this pack.", _ => m.Header ? "Switch this pack on or off." : "Switch this mod on or off." });
                bool isNew = _modsNew.Count > 0 && m.Names.Any(_modsNew.Contains);
                string look = $"mod:{m.Header}{m.Open}{m.Child}{isOn}{mixed}{isNew}|{m.Title}|{m.Sub}|{m.Meta}|{m.Online}|{m.Code}|{m.Skipped}|{kind}|{(picks ? m.Variants[Math.Clamp(m.Active, 0, m.Variants.Length - 1)] : "")}|{(lit ? "lit" + _modPart + Busy + ByPad : "")}";
                bool rowDown = Down(id) || Down("modopen:" + i) || lit && (Down(removeId) || Down(folderId) || Down("modtoggle:" + i)); var whole = new RectangleF(barX, barY, barW, barH);
                var held = PushDown(g, Down(id) || Down("modopen:" + i), whole, s);
                if (lit) { CloseIn(g, barX, barY, barW, barH, since); SelectFrame(g, barX, barY, barW, barH); }
                if (rowDown || flipped < .3f || isOpen || opens > 0 || lit && (since < .2f || _modSlides == look))
                {
                    _nameCut = false; Row(g); if (lit) _modSlides = _nameCut ? look : "";
                }
                else Kept(g, look, barX, barY, barW, barH, Row);
                PopDown(g, held, Down(id) || Down("modopen:" + i), whole);
                ry += s;
                if (picks)
                {
                    float ddHitTop = Math.Max(ddY, top), ddHitH = Math.Min(ddY + ddH, listBottom) - ddHitTop;
                    if (ddHitH > 0) AddHit(ddId, ddX, ddHitTop, pickW, ddHitH);
                    if (isOpen) { openPick = i; openPickX = ddX; openPickY = ddY; openPickW = pickW; openPickH = ddH; }
                }
                float hitTop = Math.Max(ry, top), hitH = Math.Min(ry + rowH, listBottom) - hitTop;
                if (hitH > 0)
                {
                    AddHit(id, x, hitTop, Math.Max(8 * s, folderX - x), hitH);
                    if (m.Header) AddHit("modopen:" + i, x, hitTop, removeX - x, hitH);
                    if (HasFolder(m) && !ByPad) AddHit(folderId, folderX, hitTop, folderW, hitH);
                    if (!Busy && !ByPad) AddHit(removeId, removeX, hitTop, removeW + 4 * s, hitH);
                    float toggleTop = Math.Max(tyy, top), toggleH = Math.Min(tyy + 24 * s, listBottom) - toggleTop;
                    if (toggleH > 0) AddHit("modtoggle:" + i, txx - 6 * s, toggleTop, tw + 18 * s, toggleH);
                }
                PopFade(g, st);
            }
            PopFade(g, tab);
            g.Restore(listClip);

            if (openPick >= 0 && openPick < _modLines.Count)
                PaintModPickDropdown(g, H, _modLines[openPick], openPickX, openPickY, openPickW, openPickH);

            if (maxScroll > 0)
            {
                float trackX = x + cw + 14 * s;
                float trackH = view * s;
                float thumbH = Math.Max(28 * s, trackH * trackH / Math.Max(trackH, content * s));
                float thumbY = top + (trackH - thumbH) * scrolled / maxScroll;
                _modTrackTop = top;
                _modTrackH = trackH;
                _modThumbH = thumbH;
                _modMaxScroll = maxScroll;
                using (var b = new SolidBrush(ArtworkTheme.Bg3)) g.FillRectangle(b, trackX, top, 5 * s, trackH);
                using (var b = new SolidBrush(ArtworkTheme.Accent)) g.FillRectangle(b, trackX, thumbY, 5 * s, thumbH);
                AddHit("modscroll", trackX - 10 * s, top, 24 * s, trackH);
            }
            else
                _modMaxScroll = 0;

        }
}
