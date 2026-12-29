// The Profile page (the player at the header's right), as the Windows launcher's LauncherForm.Competitive.cs: the account on
// the left (sign in; or name, rank, mastery per fighter, the leaderboard choice, sign out) and one leaderboard on the right,
// SSBU Arena's ranked top 10 (by region) or the top mastery (every fighter's, or one's). MainWindow.Discord.cs asks for both.
// Also here: the fighters' stock icons (Max_Hamm's, as ssbuarena.com serves them: OpenSmash.Core.Fighters).
using System.Drawing;
using System.Globalization;
using Avalonia.Input;
using OpenSmash.Core;
using OpenSmash.Launcher;
using SkiaSharp;
namespace OpenSmash.Visuals;

public sealed partial class ClassicSurface
{
    readonly Dictionary<string, Bitmap?> _fighterIcons = new();

    /// <summary>SSBU Arena's ranked is offered (OPENSMASH_MASTERY_UI=0 or OPENSMASH_ARENA_CARD=0: not)</summary>
    internal static bool CompetitiveOn => Mastery.UiOn && Mastery.ArenaCardOn;

    Bitmap? FighterIcon(string? fighter)
    {
        string? folder = Fighters.IconFolder(fighter);
        if (folder == null || fighter == null) return null;
        if (_fighterIcons.TryGetValue(folder, out var img)) return img;   // (null: what came is not a picture)
        if (Community.IconBytes?.Invoke(fighter) is not { } bytes) return null;
        img = Bitmap.Read(bytes) is { } decoded ? new Bitmap(decoded) : null;
        _fighterIcons[folder] = img;
        return img;
    }

    /// <summary>a fighter's stock icon in a size x size square; without one, its initial on a disc</summary>
    void DrawFighter(Graphics g, string? fighter, float x, float y, float size)
    {
        if (string.IsNullOrEmpty(fighter)) return;
        if (FighterIcon(fighter) is { } img) { g.DrawImage(img, new RectangleF(x, y, size, size), _alpha); return; }
        x += size * .08f; y += size * .08f; size *= .84f;
        using (var b = new SolidBrush(A(ArtworkTheme.Bg3))) g.FillEllipse(b, x, y, size, size);
        string name = Fighters.Name(fighter);
        ArtworkTheme.Label(g, name.Length > 0 ? name[..1].ToUpperInvariant() : "?", FB(size * 0.42f, true), A(ArtworkTheme.Muted), x, y, size, 0, StringAlignment.Center, size);
    }

    static Color TierColor(RankedRow r)
    {
        string c = r.TierColor ?? "#8C9AAD";
        try { return Color.FromArgb(255, Convert.ToInt32(c.Substring(1, 2), 16), Convert.ToInt32(c.Substring(3, 2), 16), Convert.ToInt32(c.Substring(5, 2), 16)); }
        catch (FormatException) { return Color.FromArgb(255, 0x8C, 0x9A, 0xAD); }
    }

    /// <summary>the signed-in player's own ranked row, once they have played their placements: from the board shown, or found by name</summary>
    RankedRow? MyRankedRow() => Community.Me is { Username.Length: > 0 } me
        ? RankedBoard.Player(Community.RankedRows, me.Username, me.Tag) ?? RankedBoard.Player(Community.RankedMine is { } mine ? [mine] : null, me.Username, me.Tag) : null;

    /// <summary>the place of that row on the ranked board shown; 0 on a region's board that it isn't on</summary>
    long MyRankedPlace(RankedRow? mine)
    {
        var c = Community; string region = RankedBoard.Regions[c.RankedRegion];
        if (mine == null || region != null && mine.Region != region) return 0;
        // (a region's rows are numbered as the service numbers them: within the region, or over all)
        return region != null && c.RankedRows is { } rows && rows.All(r => r.RegionRank == 0 || r.Rank == r.RegionRank) ? mine.RegionRank : mine.Rank;
    }
    /// <summary>the player is on the board shown, but further down than its rows go</summary>
    bool MeBelow(string tab)
    {
        var c = Community;
        if (tab == "ranked") return c.RankedRows is { Count: > 0 } rows && MyRankedRow() is { } mine && !rows.Contains(mine) && MyRankedPlace(mine) > rows.Count;
        return tab == "mastery" && c.AccountMode && c.SignedIn && c.BoardFighter == null && c.TopMastery is { Count: > 0 } top && c.Mastery?.Rank is { } my && my.Pos > top.Count && top.All(r => r.Id != my.Id);
    }

    // A tier: its diamond and its name, in its colour. x is its left end, or its right end with fromRight.
    void PaintTier(Graphics g, RankedRow r, float x, float y, float h, float px, bool fromRight = false, float room = 0, Color? ink = null)
    {
        float s = _s, d = px * 0.55f, cy = y + h / 2;
        var f = FB(px, true);
        string name = r.Tier != "" ? r.Tier : UiLocale.Text("Unranked");
        if (room > 0) name = NewsFit(g, name, f, room - 2 * d - 8 * s);
        if (fromRight) x -= ArtworkTheme.TextWidth(g, name, f, 0, false) + 2 * d + 8 * s;
        var c = TierColor(r);
        using (var b = new SolidBrush(A(c))) g.FillPolygon(b, new[] { new PointF(x + d, cy - d * 1.15f), new PointF(x + 2 * d, cy), new PointF(x + d, cy + d * 1.15f), new PointF(x, cy) });
        ArtworkTheme.Label(g, name, f, A(ink ?? c), x + 2 * d + 8 * s, y, h);
    }

    static string N(long v) => v.ToString("N0", CultureInfo.InvariantCulture);

    // ---- the page
    string _boardTab = "";   // (one of BoardTabs, or "me": the account, a tab of its own in a narrow window)
    List<string> BoardTabs()
    {
        var tabs = new List<string>();
        if (CompetitiveOn) tabs.Add("ranked");
        if (CompetitiveOn && Community is { AccountMode: true, SignedIn: true }) tabs.Add("matches");
        if (!Mastery.UiOn) tabs.Add("gsp");
        else if (Mastery.TopOn) tabs.Add("mastery");
        if (CompetitiveOn) tabs.Add("replays");   // (ReplaysArtwork.cs)
        return tabs;
    }

    // The page as the game's Vault: the player's card on a plain pale ground at the left, and the leaderboard as dark
    // tiles on the coloured field at the right. A narrow window has the card as a tab of its own.
    void PaintProfile(Graphics g, int W, int H)
    {
        float s = _s, top = HeaderH * s, bottom = H - StatusH * s;
        Color c = PageColor();
        var tabs = BoardTabs();
        bool me = Community.AccountMode || Community.HasApp || Community.SignedIn, narrow = W < 860 * s;
        if (me && tabs.Count > 0 && narrow) tabs.Insert(0, "me");
        ProfileSelect(tabs, me, narrow);
        float split = ProfileSplit(W), margin = (narrow ? 30 : 40) * s;
        g.DrawImage(PageImage("profile:" + (int)split, W, top, bottom, q => PaintProfileField(q, W, top, bottom, split, c)), new RectangleF(0, top, W, bottom - top));
        PaintCorner(g, "Profile", "person", top);
        if (split > 0)
        {
            CardShows();
            var st = ProfileIn(g, 0, -1, _cardAt);
            float w = Math.Min(split - 2 * margin, 420 * s);
            PaintAccount(g, tabs.Count == 0 ? (W - w) / 2 : margin, top + 72 * s, w, bottom - 30 * s);
            PopFade(g, st);
        }
        if (tabs.Count == 0) return;
        float x = split + margin, y = top + (split > 0 ? 32 : 70) * s;
        using (new Scheme(ArtworkTheme, TileDark(c), Color.White, Slate)) PaintBoard(g, x, W - x - margin, y, bottom - 30 * s, tabs);
    }

    // How wide the card's side is: none in a narrow window, all of it without a leaderboard.
    float ProfileSplit(int W) => W < 860 * _s || !(Community.AccountMode || Community.HasApp || Community.SignedIn) ? 0 : BoardTabs().Count == 0 ? W : Math.Clamp(W * .342f, 400 * _s, 460 * _s);
    Color TileDark(Color c) => ArtworkTheme.Mix(c, Color.Black, .84f);
    Color TilePale(Color c) => ArtworkTheme.Mix(c, Color.White, .84f);

    // A part of the page coming in: a short slide from the side it lies on.
    GraphicsState ProfileIn(Graphics g, int i, int side = 1, double at = 0)
    {
        float e = ArtworkTheme.Ease(Clamp01(((float)(Now - Math.Max(at, _viewAt)) - i * .008f) / .15f));
        var st = PushFade(g, e, 0);
        g.TranslateTransform(side * 46 * _s * (1 - e), 0);
        return st;
    }

    // What the arrows and the pointer both move: one thing on the page is selected, wears the frame and is told about along
    // the bottom. It stays selected when the pointer leaves.
    string _profSel = "", _profHover = "", _profTab = "";   // (_profTab: the open tab, one that is there)
    double _profSelAt, _profViewAt = -1;
    bool _profNarrow;
    List<string> _profIds = [];

    void ProfileSelect(List<string> tabs, bool me, bool narrow)
    {
        var c = Community;
        if (narrow != _profNarrow) { _profNarrow = narrow; if (_boardTab == "" && _profViewAt == _viewAt) _boardTab = _profTab; }   // (the window was made narrow or wide: the same board stays)
        string tab = tabs.Contains(_boardTab) ? _boardTab : tabs.Count > 0 ? tabs[0] : "";
        _profTab = tab;
        var ids = tabs.Select(t => "comp:tab:" + t).ToList();
        if (me && (!narrow || tab == "me" || tabs.Count == 0))
        {
            if (!c.SignedIn) { if (c.Busy) ids.Add("community:cancel"); else if (c.Unreachable) ids.Add("community:retry:account"); else if (!c.Resuming) ids.Add("community:signin"); }
            else { if (c.AccountMode && c.AccountPage) ids.Add("community:manage"); ids.AddRange(["community:signout", "community:shown"]); if (CardOpens && c.Mastery is { } my) ids.AddRange(my.Fighters.Where(f => Mastery.FighterKeys.Contains(f.Fighter)).Select(f => "comp:mine:" + f.Fighter)); }
        }
        if (tab == "ranked") ids.AddRange(RankedBoard.Regions.Select((_, i) => "community:region:" + i.ToString(CultureInfo.InvariantCulture)));
        if (tab == "mastery" && c.AccountMode) ids.Add("comp:fighter");
        if (tab == "ranked" && c.RankedAsked && c.RankedFailed && c.RankedRows is not { Count: > 0 }) ids.Add("community:retry:ranked");
        if (tab == "matches" && c.MatchesAsked && c.Matches == null) ids.Add("community:retry:matches");
        if (tab == "mastery" && !(c.AccountMode && c.BoardFighter != null) && c.TopMasteryAsked && c.TopMastery == null) ids.Add("community:retry:mastery");
        if (tab == "mastery" && c.AccountMode && c.BoardFighter != null && c.FighterAsked && c.FighterRows == null) ids.Add("community:retry:fighter");
        if (tab == "replays") ids.AddRange(ReplayIds());
        else if (tab is not ("" or "me")) ids.Add(tab is "ranked" or "matches" ? "community:arena-board" : "community:board");
        _profIds = ids;
        if (_profViewAt != _viewAt) { _profViewAt = _viewAt; _profSel = ""; _profHover = _hover; }
        if (_hover != _profHover) { _profHover = _hover; if (!_fighterPickOpen && ids.Contains(_hover)) SelectProfile(_hover); }
        if (_profSel == "" && ids.Contains(_replayBack)) SelectProfile(_replayBack);   // (back from a replay: on its row)
        if (ids.Contains(_profSel)) return;
        if (_profSel.StartsWith("community:retry:") && _profSel != "community:retry:account" && tab != "") { SelectProfile("comp:tab:" + tab); return; }   // (asking again: its board's tab)
        // (signing in comes first; its place is kept while the browser has it)
        SelectProfile(ids.FirstOrDefault(i => i is "community:signin" or "community:cancel" or "community:retry:account") ?? (tab != "" ? "comp:tab:" + tab : ids.FirstOrDefault() ?? ""));
    }
    // A fighter on the player's card leads to its best players, where there is a board of them.
    bool CardOpens => Community.AccountMode && Mastery.UiOn && Mastery.TopOn;
    void SelectProfile(string id) { if (_profSel != id) (_profSel, _profSelAt) = (id, Now); }

    // From the selected thing to the nearest one in the arrow's direction; up and down to the tabs or the regions: to the open one.
    bool ProfileMove(Key key)
    {
        var at = _hits.LastOrDefault(h => h.Id == _profSel).R;
        if (at.Width <= 0) { SelectProfile("comp:tab:" + _profTab); return true; }   // (it is not on the page any more)
        bool across = key is Key.Left or Key.Right; int way = key is Key.Right or Key.Down ? 1 : -1; string from = _profSel;
        // (between the tabs Left and Right open the next one, whichever way one came to them)
        if (WayBack(from, key, id => _profIds.Contains(id) && _hits.Exists(h => h.Id == id)) is { } back && !(across && from.StartsWith("comp:tab:") && back.StartsWith("comp:tab:"))) { SelectProfile(back); _lastMove = (from, back, key); return true; }
        // (Up and Down stay on their side: the player's card at the left, the open board at the right. From a tab Down goes to what its board is chosen by)
        bool OnCard(string id) => id is "community:signin" or "community:cancel" or "community:retry:account" or "community:manage" or "community:signout" or "community:shown" || id.StartsWith("comp:mine:");
        string chooser = key == Key.Down && from.StartsWith("comp:tab:") ? _profTab == "ranked" ? "community:region:" + Community.RankedRegion.ToString(CultureInfo.InvariantCulture) : _profTab == "mastery" ? "comp:fighter" : "" : "";
        if (chooser != "" && _profIds.Contains(chooser) && _hits.Exists(h => h.Id == chooser)) { SelectProfile(chooser); _lastMove = (from, chooser, key); return true; }
        (string Id, float Far) best = ("", float.MaxValue);
        foreach (var (id, q) in _hits)
        {
            if (id == _profSel || !_profIds.Contains(id) || !across && !_profNarrow && OnCard(id) != OnCard(from)) continue;
            float ahead = way * (across ? q.X + q.Width / 2 - at.X - at.Width / 2 : q.Y + q.Height / 2 - at.Y - at.Height / 2);
            float clear = across ? way > 0 ? q.X - at.Right : at.X - q.Right : way > 0 ? q.Y - at.Bottom : at.Y - q.Bottom;
            float beside = across ? Math.Max(0, Math.Max(q.Y - at.Bottom, at.Y - q.Bottom)) : Math.Max(0, Math.Max(q.X - at.Right, at.X - q.Right));
            if (ahead <= 0 || clear < -2) continue;
            float off = Math.Abs(across ? q.Y + q.Height / 2 - at.Y - at.Height / 2 : q.X + q.Width / 2 - at.X - at.Width / 2);
            float far = clear + (beside > 0 ? 700 * _s + beside * 4 : 0) + off * .1f;   // (what lies straight ahead comes first)
            if (far < best.Far) best = (id, far);
        }
        if (best.Id == "") return false;
        string kind(string id) => id[..(id.LastIndexOf(':') + 1)];
        if (!across && kind(best.Id) == "comp:tab:") best.Id = _profIds.FirstOrDefault(i => i == "comp:tab:" + _profTab) ?? best.Id;
        if (!across && kind(best.Id) == "community:region:") best.Id = "community:region:" + Community.RankedRegion.ToString(CultureInfo.InvariantCulture);
        if (!across && kind(best.Id) == "comp:rshow:") best.Id = "comp:rshow:" + _replayShow;
        // (from a fighter on the card: to what its board is chosen by, not to the far end of the page)
        if (key == Key.Right && _profSel.StartsWith("comp:mine:")) best.Id = _profTab == "ranked" ? "community:region:" + Community.RankedRegion.ToString(CultureInfo.InvariantCulture) : _profIds.Contains("comp:fighter") ? "comp:fighter" : best.Id;
        bool next = across && kind(best.Id) == "comp:tab:" && kind(_profSel) == "comp:tab:";
        SelectProfile(best.Id); _lastMove = (from, best.Id, key);
        if (next) { Activate(best.Id); _fired = ""; }   // (from one tab to the next: it opens at once, and flashes as selected, not as confirmed)
        return true;
    }

    string ProfileHelp(string id) => UiLocale.Text(id switch
    {
        "comp:tab:me" => "Your rank and mastery.",
        "comp:tab:ranked" => "The best players in SSBU Arena's ranked matches.",
        "comp:tab:mastery" => "The players with the most mastery points.",
        "comp:tab:replays" => "Your last 100 SSBU Arena matches, to watch again.",
        "comp:rshow:all" => "Every recorded match.",
        "comp:rshow:won" => "The matches you won.",
        "comp:rshow:lost" => "The matches you lost.",
        "comp:tab:gsp" => "The players with the highest GSP.",
        "community:signin" => Community.AccountMode ? "Sign in with your OpenSmash account." : "Sign in with Discord.",
        "community:cancel" => "Stop signing in.",
        "community:retry:account" => "Try to reach your account again.",
        "community:manage" => "Open your account page in your browser.",
        "community:signout" => "Sign out on this computer.",
        "community:shown" => "Let other players see your name on the leaderboards.",
        "comp:fighter" => "Choose a fighter to see its best players.",
        "community:board" or "community:arena-board" => "Open the whole list in your browser.",
        "community:region:0" => "The best players of every region.",
        "community:retry:ranked" or "community:retry:mastery" or "community:retry:fighter" => "Ask for the leaderboard again.",
        _ when id.StartsWith("comp:replay:") => "Watch this match.",
        _ when id.StartsWith("comp:mine:") => UiLocale.Format("The best players of {0}.", Mastery.FighterName(id[10..])),
        _ => id.StartsWith("community:region:") ? "The best players of this region." : "",
    });

    // The frame round what is selected, closing in on it: a dark halo, gold, yellow and black, `k` times as thick as on Play.
    void ProfileFrame(Graphics g, (float X, float Y)[] at, float k)
    {
        float s = _s * k, o = (1 - ArtworkTheme.Ease(Clamp01((float)(Now - _profSelAt) / .12f))) * 12 * s;
        void Fill(float d, Color c) { using var p = PolyPath(Wider(at, d)); using var b = new SolidBrush(A(c)); g.FillPath(b, p); }
        using (var p = PolyPath(Wider(at, 13 * s + o))) Glow(g, p, Color.Black, 11 * s, .6f);
        Fill(14 * s + o, Color.FromArgb(255, 214, 178, 0)); Fill(12 * s + o, Color.FromArgb(255, 255, 244, 58)); Fill(3.5f * s, Color.FromArgb(255, 226, 196, 16)); Fill(1.5f * s, Color.Black);
    }

    // What lies still behind the page: plain light ground with one large disc behind the card, and the leaderboard's plain
    // field with its round corner.
    void PaintProfileField(Graphics g, int W, float top, float bottom, float split, Color c)
    {
        float s = _s;
        if (split > 0)
        {
            float cx = split / 2, cy = top + (bottom - top) * .5f, disc = 290 * s;
            using (var b = new SolidBrush(ArtworkTheme.Mix(c, Color.White, .87f))) g.FillRectangle(b, 0, top, W, bottom - top);
            using (var b = new SolidBrush(ArtworkTheme.Mix(c, Color.White, .72f))) g.FillEllipse(b, cx - disc, cy - disc, 2 * disc, 2 * disc);
            if (split >= W) return;
        }
        (float X, float Y)[] at = [(split, top - 1), (W + 1, top - 1), (W + 1, bottom + 1), (split, bottom + 1)];
        if (split > 0) at = Rounded(at, 0, 0, 0, 150 * s);
        Poly(g, ArtworkTheme.Mix(c, Color.Black, .16f), at);
    }

    // A dark tile with its mark and name in the middle; bright in the yellow frame when it is selected, and in the page's
    // colour with a point towards what it opened when it is the open one (`lit`).
    void ProfileTile(Graphics g, string id, string label, string mark, float x, float y, float w, float h, bool lit, float px, float left = 0, float right = 0, bool low = false, Color? dark = null, bool stack = false)
    {
        Says(id, label); AddHit(id, x, y, w, h);
        bool on = _profSel == id;
        if (on) _help = ProfileHelp(id);
        void Tile(Graphics to) => DrawTile(to, id, label, mark, x, y, w, h, lit, px, left, right, low, dark, stack);
        // (its glow and shades are the page's dearest part: once they stand still, one picture; Feel.cs has the rest)
        void Shown()
        {
            if (on && Now - _profSelAt < .2 || _alpha < 1) { Tile(g); return; }
            float edge = 32 * _s, ox = MathF.Floor(x - edge), oy = MathF.Floor(y - edge);
            var still = Drawn($"profile:tile:{UiLocale.Language}{id}{label}{lit}{on}{x - ox}{y - oy}", x + w + edge - ox, y + h + edge - oy, (to, _, _) => { to.TranslateTransform(-ox, -oy); Tile(to); });
            g.DrawImage(still, new RectangleF(ox, oy, still.Width, still.Height));
        }
        if (!on) { Shown(); return; }
        var at = TileShape(x, y, w, h, left, right, low);
        Pressable(g, id, at, Shown);
        if (!Moving(id)) BreatheFrame(g, at, 7.75f * TileFrame(h) * _s, 6 * TileFrame(h) * _s);
    }

    // The card's and the board's lines are many small texts that stand still nearly always: once they do (`still`), they are one
    // picture, made again when something in `of` is another. What can be pressed on it is kept with it.
    readonly Dictionary<string, (object?[] Of, (string, int, int) Key, List<(string Id, RectangleF R)> Hits)> _stills = [];
    int _stillNew;
    void Still(Graphics g, string id, bool still, float x, float y, float w, float h, object?[] of, Action<Graphics> paint)
    {
        if (!still || _alpha < 1) { paint(g); return; }
        of = [.. of, x, y, w, h, _s, UiLocale.Language, Community.Icons];
        float ox = MathF.Floor(x), oy = MathF.Floor(y), wide = x + w - ox, high = y + h - oy;
        if (!_stills.TryGetValue(id, out var was) || !was.Of.SequenceEqual(of))
        {
            if (was.Of != null && _scenes.Remove(was.Key, out var old)) old.Image.Dispose();
            _stills[id] = was = (of, ($"profile:still:{id}{++_stillNew}", Math.Max(1, (int)MathF.Ceiling(wide)), Math.Max(1, (int)MathF.Ceiling(high))), []);
        }
        var picture = Drawn(was.Key.Item1, wide, high, (to, _, _) =>
        {
            int before = _hits.Count; to.TranslateTransform(-ox, -oy); paint(to);
            was.Hits.Clear(); was.Hits.AddRange(_hits.Skip(before)); _hits.RemoveRange(before, _hits.Count - before);
        });
        g.DrawImage(picture, new RectangleF(ox, oy, picture.Width, picture.Height));
        _hits.AddRange(was.Hits);
    }

    static (float X, float Y)[] TileShape(float x, float y, float w, float h, float left, float right, bool low)
    {
        (float X, float Y)[] at = [(x, y), (x + w, y), (x + w, y + h), (x, y + h)];
        return left + right == 0 ? at : low ? Rounded(at, 0, 0, right, left) : Rounded(at, left, right);
    }
    // The size at which every one of these names fits a tile this wide: tiles side by side are lettered alike.
    float TileSize(float px, float w, params string[] labels) => px * labels.Min(l => Math.Min(1, (w - 48 * _s) / (px * 1.9f + NameWidth(UiLocale.Text(l), px))));
    // How thick a tile's frame is, against Play's large panels: a low tile has a thinner one, as in the Vault, where it takes
    // about a tenth of the tile's height.
    float TileFrame(float h) => h < 60 * _s ? .58f : h < 96 * _s ? .74f : .88f;
    void DrawTile(Graphics g, string id, string label, string mark, float x, float y, float w, float h, bool lit, float px, float left, float right, bool low, Color? dark, bool stack)
    {
        float s = _s, since = (float)(Now - _profSelAt);
        bool on = _profSel == id, small = h < 60 * s;
        Color c = PageColor(), bright = Vivid(c);
        var at = TileShape(x, y, w, h, left, right, low);
        float frame = TileFrame(h), edge = on ? 13 * frame : -1;
        if (lit) Poly(g, on ? Color.FromArgb(255, 255, 244, 58) : bright, (x + w / 2 - 15 * s, y + h + edge * s), (x + w / 2 + 15 * s, y + h + edge * s), (x + w / 2, y + h + (edge + 12) * s));
        if (on) ProfileFrame(g, at, frame);
        using (var path = PolyPath(on ? Wider(at, -6 * frame * s) : at))
        {
            var box = path.GetBounds();
            if (on) using (var b = new LinearGradientBrush(new RectangleF(box.X, box.Y - 1, box.Width, box.Height + 2), A(ArtworkTheme.Mix(bright, Color.Black, .1f)), A(bright), LinearGradientMode.Vertical)) g.FillPath(b, path);
            else using (var b = new SolidBrush(A(lit ? bright : dark ?? ArtworkTheme.Fade(TileDark(c), .95f)))) g.FillPath(b, path);
            if (lit || on)
            {
                var st = g.Save(); g.SetClip(path, CombineMode.Intersect);
                Hatch(g, x, y, w, h, .045f, 5);
                if (on)
                {
                    for (int i = 1; i <= 5; i++) using (var pen = new Pen(A(ArtworkTheme.Fade(Color.Black, .05f)), i * 5 * frame * s) { LineJoin = LineJoin.Round }) g.DrawPath(pen, path);
                    if (since < .16f) using (var b = new SolidBrush(A(ArtworkTheme.Fade(Color.White, .6f * (1 - since / .16f))))) g.FillPath(b, path);
                }
                g.Restore(st);
            }
        }
        label = UiLocale.Text(label);
        float z = px * 1.4f, gap = px * .5f, nw = NameWidth(label, px), fit = Math.Min(1, (w - 48 * s) / (z + gap + nw));
        if (stack)
        {   // (a narrow tile has its mark above its name, as the Vault's small ones)
            fit = Math.Min(1, (w - 28 * s) / nw); z = 40 * s; gap = 0;
        }
        px *= fit; z *= stack ? 1 : fit; gap *= fit; nw *= fit;
        float mx = x + (w - z - gap - nw) / 2 + (left - right) * .08f, cy = y + h / 2;   // (away from a round corner)
        Color ink = lit || on ? Color.White : TilePale(c);
        float nx = mx + z + gap + nw / 2, my = cy;
        if (stack) (mx, my, nx, cy) = (x + (w - z) / 2, y + h * .36f, x + w / 2, y + h * .77f);
        var put = new Turn(z / 48, 0, mx, my - z / 2);
        if (on) foreach (var p in MarkPaths(mark, put.At)) using (p) Glow(g, p, ArtworkTheme.Mix(c, Color.White, .4f), 9 * s, .6f);
        DrawMark(g, mark, put.At, ink);
        PaintName(g, label, nx, cy, px, ink, on ? 1 : 0, Color.Transparent);
    }

    readonly Dictionary<string, (string Says, double At)> _pills = [];
    // A pill lands with a flash when what it says was just chosen; one that is only left (`lands` is false) goes grey at once.
    void PillLands(Graphics g, string id, string says, bool lands, float x, float y, float w, float h, Action paint)
    {
        if (!_pills.TryGetValue(id, out var was)) _pills[id] = was = (says, -9);
        if (was.Says != says) _pills[id] = was = (says, lands ? Now : -9);
        float t = Lively ? (float)(Now - was.At) : 9, k = t < .2f ? 1 - 11 * _s / w * (1 - Land(t / .2f)) : 1;
        var st = g.Save(); float cx = x + w / 2, cy = y + h / 2;
        g.TranslateTransform(cx - cx * k, cy - cy * k); g.ScaleTransform(k, k);
        paint();
        if (t < .14f) using (var b = new SolidBrush(A(ArtworkTheme.Fade(Color.White, .8f * (1 - t / .14f))))) g.FillRectangle(b, x, y, w, h);
        g.Restore(st);
    }
    // A pill, a box or a row that can be selected: its frame round it, and what it answers when it is pressed.
    void ProfileChoice(Graphics g, string id, float x, float y, float w, float h, float out_, Action paint, float k = .54f)
    {
        AddHit(id, x, y, w, h);
        if (_profSel != id || _fighterPickOpen) { paint(); return; }   // (an open list has the frame)
        (float X, float Y)[] at = [(x - out_, y - out_), (x + w + out_, y - out_), (x + w + out_, y + h + out_), (x - out_, y + h + out_)];
        Pressable(g, id, at, () => { ProfileFrame(g, at, k); paint(); });
        if (!Moving(id)) BreatheFrame(g, at, 7.8f * k * _s, 5.9f * k * _s);
        _help = ProfileHelp(id);
    }

    // The board's part of the page comes in again when it shows something else: from the side its tab lies on.
    string _boardShown = "";
    double _vaultAt;
    int _boardSide = 1;
    bool _boardWaited;   // (what shows now was waited for: its rows come over the ones that stood for them)
    int _boardHad, _boardLeft;   // (how many rows there are, and how many the board before it had)
    void BoardShows(string what, int had)
    {
        if (what == _boardShown) { _boardHad = had; return; }
        (_boardLeft, _boardHad) = (_boardHad, had);
        _boardWaited = _boardShown.EndsWith('?');
        (_boardShown, _vaultAt) = (what, Now);
    }

    // The player's card, as the game shows a save file: a sheet of paper over another, a black corner with the name, a picture
    // and lines of numbers; under it the leaderboard choice and what the account can do.
    bool? _cardIn; bool _cardWaited, _cardRated, _cardPoints; double _cardAt, _ratedAt, _pointsAt;
    // Whose card it is changes when the player signs in or out: the new one comes in like a page. A number that arrives runs up.
    void CardShows()
    {
        var c = Community; bool rated = MyRankedRow() != null, points = c.Mastery != null;
        // (the session kept from last time: its card stands there already, only what is on it arrives)
        if (_cardIn != c.SignedIn) { if (_cardWaited && c.SignedIn) _ratedAt = _pointsAt = Now; else _cardAt = Now; _cardIn = c.SignedIn; }
        _cardWaited = c.Resuming && !c.Unreachable;
        if (rated != _cardRated) (_cardRated, _ratedAt) = (rated, Now);
        if (points != _cardPoints) (_cardPoints, _pointsAt) = (points, Now);
    }
    void PaintAccount(Graphics g, float x, float y, float w, float bottom)
    {
        float s = _s, gap = 14 * s;
        var c = Community;
        if (!c.SignedIn && c.Resuming && !c.Unreachable && !c.Busy)
        {   // (signed in as last time in a moment: the card as it will be, its lines still empty)
            bool slim = bottom - y < 400 * s; float rest = slim ? (11 * 2 + 46 + 40 + 6) * s : (14 * 2 + 52 + 44 + 6) * s, ch = bottom - rest - y, disk = (w > 480 * s ? 78 : 96) * s;
            PaintSheet(g, x, y, w, ch, UiLocale.Text("Your account"));
            using (var faint = new SolidBrush(A(ArtworkTheme.Mix(Paper, PaperLine, .7f))))
            {
                float lx0 = x + 27 * s, ly0 = y + 70 * s, right = x + w - 22 * s;
                g.FillEllipse(faint, lx0 - 5 * s, ly0 - 5 * s, disk + 10 * s, disk + 10 * s);
                for (int i = 0; i < 3; i++) { g.FillRectangle(faint, lx0 + disk + 22 * s, ly0 + (8 + 30 * i) * s, 60 * s, 8 * s); g.FillRectangle(faint, right - 48 * s, ly0 + (8 + 30 * i) * s, 48 * s, 8 * s); }
            }
            CardBlanks(g, x + 22 * s, y + 70 * s + disk + 28 * s, w - 44 * s, y + ch - 10 * s);
            Sweep(g, x, y + 46 * s, w, ch - 46 * s, (float)(Now % 1.1 / 1.1), Paper, .9f); KeepsMoving();
            return;
        }
        if (!c.SignedIn)
        {
            bool lost = c.Unreachable && !c.Busy;   // (there is a session, and no answer about it)
            float th = 104 * s, sh = bottom - y - th - 36 * s;
            PaintSheet(g, x, y, w, sh, UiLocale.Text("Your account"));
            string line = c.Busy ? "Finish in the browser." : lost ? c.NoAnswer("Can't reach your account. Check your internet connection.") : c.Error != "" ? c.Error : Mastery.UiOn ? "Sign in to see your mastery and rank." : "Sign in to see your GSP and rank.";
            line = UiLocale.Message(line);
            var lines = ProfileLines(g, line, FB(16 * s), w - 48 * s);
            // (each sentence on its own lines, where there is room: the second one began at the end of the first line)
            var apart = line.Replace(". ", ".\n").Replace("。", "。\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).SelectMany(q => ProfileLines(g, q, FB(16 * s), w - 48 * s)).ToList();
            if (lines.Count > 1 && apart.Count <= 3) lines = apart;
            if (lines.Count > 3) lines = [lines[0], lines[1], NewsFit(g, string.Join(' ', lines.Skip(2)), FB(16 * s), w - 48 * s)];
            float said = lines.Count * 24 * s, disc = Math.Min(108 * s, (sh - 46 * s - said - 76 * s) / 2), mark = disc * 1.35f, my = y + 46 * s + (sh - 46 * s - 2 * disc - said - 22 * s) / 2 + disc - mark / 2;
            Color c0 = PageColor();
            using (var b = new SolidBrush(A(ArtworkTheme.Mix(c0, Color.White, .8f)))) g.FillEllipse(b, x + w / 2 - disc, my + mark / 2 - disc, 2 * disc, 2 * disc);
            LivingMark(g, lost ? "plug" : "vanilla", x + w / 2, my + mark / 2, mark * .92f, c0, (float)(Now - _viewAt) - .12f);   // (Feel.cs)
            if (c.Busy || c.Resuming)
            {   // (a piece of the ring runs round while the browser has the sign-in, or the account is asked for again)
                KeepsMoving();
                float turn = (float)(Now % 1.2 / 1.2 * 360);
                Poly(g, PageColor(), ArcBand(x + w / 2, my + mark / 2, disc + 9 * s, 7 * s, turn, 80));
            }
            for (int i = 0; i < lines.Count; i++) DrawCentered(g, lines[i], FB(16 * s), c.Error != "" && !c.Busy && !lost ? PaperBad : PaperInk, x, my + mark / 2 + disc + (22 + 24 * i) * s, w, 24 * s);
            string id = c.Busy ? "community:cancel" : lost ? "community:retry:account" : "community:signin";
            ProfileTile(g, id, c.Busy ? "Cancel" : lost ? "Try again" : "Sign in", c.Busy ? "cancel" : lost ? "retry" : "person", x, bottom - th, w, th, false, 44 * s, 46 * s, 46 * s, true);
            return;
        }

        // from the bottom up: the account's tiles, the leaderboard choice, the card in the room left
        bool low = bottom - y < 400 * s;   // (a narrow window)
        if (low) gap = 11 * s;
        float bh = (low ? 46 : 52) * s, by = bottom - bh, rowH = (low ? 40 : 44) * s, half = (w - gap) / 2;
        bool manage = c.AccountMode && c.AccountPage;
        // (the two are as wide as each other, until one's name in this language needs more room)
        float Needs(string label) => 21 * s * 1.9f + NameWidth(UiLocale.Text(label), 21 * s) + 48 * s;
        float mw = Needs("Sign out") <= half && Needs("Account") <= half ? half : (w - gap) * Needs("Account") / (Needs("Account") + Needs("Sign out"));
        float bpx = manage ? Math.Min(TileSize(21 * s, mw, "Account"), TileSize(21 * s, w - gap - mw, "Sign out")) : 21 * s;
        if (manage) ProfileTile(g, "community:manage", "Account", "person", x, by, mw, bh, false, bpx, 26 * s, 0, true);
        ProfileTile(g, "community:signout", "Sign out", "leave", manage ? x + mw + gap : x, by, manage ? w - gap - mw : w, bh, false, bpx, manage ? 0 : 26 * s, 26 * s, true);
        float ry = by - gap - rowH;
        bool shownOn = _profSel == "community:shown";
        float gapTwo = 7 * s, pw = Math.Clamp(2 * Math.Max(WordWidth("Off", 15.5f * s), WordWidth("On", 15.5f * s)) + 40 * s + gapTwo, 130 * s, Math.Min(230 * s, w * .5f)), end = pw + 36 * s;   // (Off and On as in Settings: SettingsMotion.cs)
        Color rc = PageColor();
        bool resting = !shownOn && _valuesShown.TryGetValue("community:shown", out var last) && last.Value == (c.Shown ? "On" : "Off") && Now - Math.Max(last.At, Math.Max(_viewAt, _cardAt)) > .4;
        ProfileChoice(g, "community:shown", x, ry, w, rowH, 0, () => Still(g, "shown", resting, x - 4 * s, ry - 4 * s, w + 8 * s, rowH + 8 * s, [c.Shown], g => {
        RowBar(g, x, ry, w, rowH, false, end, 0, shownOn ? Vivid(rc) : TileDark(rc));
        string show = UiLocale.Text("Show me on leaderboards");
        float spx = 19 * s, sw = NameWidth(show, spx), sroom = w - end - 48 * s;
        int middle = sroom / sw < .75f ? Enumerable.Range(1, show.Length - 2).Where(i => show[i] == ' ').OrderBy(i => Math.Abs(2 * i - show.Length)).FirstOrDefault() : 0;
        string[] lines = middle > 0 ? [show[..middle], show[(middle + 1)..]] : [show];   // (two lines before it gets too small to read)
        if (lines.Length > 1) { spx = 16.5f * s; sw = lines.Max(l => NameWidth(l, spx)); }
        if (sw > sroom) { spx *= sroom / sw; sw = sroom; }
        for (int i = 0; i < lines.Length; i++)
            PaintName(g, lines[i], x + 22 * s + NameWidth(lines[i], spx) / 2, ry + rowH / 2 + (i - (lines.Length - 1) / 2f) * 18.5f * s, spx, shownOn ? Color.White : TilePale(rc), shownOn ? 1 : 0, Color.Transparent);
        float px = x + w - pw - 14 * s, py = ry + 8 * s, ph = rowH - 16 * s;
        OptTwo(g, "community:shown", "Off", "On", px, py, pw, ph, gapTwo, 15.5f * s);
        }));

        float h = ry - gap - 6 * s - y; var ranked = MyRankedRow(); var mastery = c.Mastery;
        bool listed = Mastery.UiOn && c.AccountMode ? mastery?.Fighters.Count > 0 : c.Records.Count > 0;   // (without a list there is a moving picture)
        bool still = listed && !_profSel.StartsWith("comp:mine:") && Now - Math.Max(Math.Max(_viewAt + .1, _cardAt), Math.Max(_ratedAt, _pointsAt)) > 1;
        Still(g, "card", still, x - 14 * s, y - 14 * s, w + 28 * s, h + 28 * s, [c.Me, c.ShownName, c.Avatar, mastery, mastery?.Rank, ranked, ranked?.Rating, ranked?.Tier, c.Mine, c.Rank, c.Records, c.FighterRanks, c.Error, CardOpens], to => PaintCard(to, x, y, w, h));
    }

    // The sheet itself: who it is, their numbers and their fighters.
    void PaintCard(Graphics g, float x, float y, float w, float h)
    {
        float s = _s, head = 46 * s, pad = 22 * s; var c = Community;
        bool wide = w > 480 * s;   // (the lines in two columns)
        PaintSheet(g, x, y, w, h, c.ShownName ?? "You");
        float cy = y + head + 24 * s, a = (wide ? 78 : 96) * s;
        x += 5 * s;   // (the ring's edge on the line of the text)
        using (var b = new SolidBrush(A(PageColor()))) g.FillEllipse(b, x + pad - 5 * s, cy - 5 * s, a + 10 * s, a + 10 * s);
        using (var b = new SolidBrush(A(Color.White))) g.FillEllipse(b, x + pad - 2 * s, cy - 2 * s, a + 4 * s, a + 4 * s);
        string called = c.ShownName ?? "";
        if (AvatarImage() == null && called != "" && Lettered(called[..1]))
        {
            using (var b = new SolidBrush(A(PageColor()))) g.FillEllipse(b, x + pad + 2 * s, cy + 2 * s, a - 4 * s, a - 4 * s);
            PaintName(g, called[..1].ToUpperInvariant(), x + pad + a / 2, cy + a / 2, 56 * s, Color.White, 0, ArtworkTheme.Mix(PageColor(), Color.Black, .35f));
        }
        else if (AvatarImage() == null && called != "")
        {
            string first = FirstLetter(called); var f = FB(44 * s, true);
            using (var b = new SolidBrush(A(PageColor()))) g.FillEllipse(b, x + pad + 2 * s, cy + 2 * s, a - 4 * s, a - 4 * s);
            DrawCentered(g, first, f, Color.White, x + pad, cy, a, a);
        }
        else PaintAvatar(g, x + pad + 2 * s, cy + 2 * s, a - 4 * s);

        x -= 5 * s;
        float lx = x + pad + a + 28 * s, lr = x + w - pad, lh = 27 * s, ly = cy - 6 * s, lt = ly + (wide ? 6 * s : 0), second = (lx + lr) / 2 + 12 * s, end2 = lr;
        if (wide) { lr = second - 24 * s; lh = 34 * s; ly = lt; }
        void Line(string label, string value, RankedRow? tier = null)
        {
            var lf = FB(14 * s);
            float lw = ArtworkTheme.TextWidth(g, label, lf, 0);
            float vw = tier != null ? 0 : ArtworkTheme.Label(g, value, FB(17.5f * s, true), A(PaperInk), 0, ly, lh, 0, StringAlignment.Far, lr);
            if (tier != null) PaintTier(g, tier, lr, ly, lh, 15.5f * s, true, lr - lx - 44 * s, PaperInk);
            if (lw > lr - lx - vw - 8 * s) lf = FB(14 * s * Math.Max(.78f, (lr - lx - vw - 8 * s) / lw));   // (smaller before it is cut)
            if (tier == null) ArtworkTheme.Label(g, ArtworkTheme.FitText(g, label, lf, 0, lr - lx - vw - 8 * s), lf, A(PaperMuted), lx, ly, lh);
            if (tier != null) ArtworkTheme.Label(g, label, lf, A(PaperMuted), lx, ly, lh);
            using (var pen = new Pen(A(PaperLine), Math.Max(1, s))) g.DrawLine(pen, lx, ly + lh, lr, ly + lh);
            ly += lh;
        }
        var m = c.Mastery;
        // (the numbers run up to what they are while the page comes in, or when they arrive)
        float Up(double at) => !Lively ? 1 : ArtworkTheme.Ease(Clamp01((float)(Now - Math.Max(at, Math.Max(_viewAt + .1, _cardAt))) / .3f));
        bool points = Mastery.UiOn && c.AccountMode;
        if (CompetitiveOn)
        {
            var mine = MyRankedRow();
            Line("Rank", "\u2013", mine);
            Line("Rating", mine != null ? Up(_ratedAt) is < 1 and var part ? N((long)(mine.Rating * part)) : RankedBoard.RatingShown(mine) : "\u2013");
        }
        if (wide && CompetitiveOn) { lx = second; lr = end2; ly = lt; }
        if (points)
        {
            Line("Mastery", m != null && m.Fighters.Count > 0 ? N((long)(m.Total * Up(_pointsAt))) : "\u2013");
            Line("Mastery place", m?.Rank != null ? Mastery.Place(m.Rank) : "\u2013");
        }
        else
        {
            int place = c.Mine?.Rank > 0 ? c.Mine.Rank : c.Rank;
            Line("Place", place > 0 ? "#" + place.ToString(CultureInfo.InvariantCulture) : "\u2013");
        }
        float fy = Math.Max(cy + a, ly) + 20 * s, fb = y + h - 10 * s;
        if (c.Error != "")
        {
            var said = Wrap2(g, UiLocale.Message(c.Error), FB(13.5f * s), w - 2 * pad);
            fb -= said.Count * 19 * s + 4 * s;
            for (int i = 0; i < said.Count; i++) DrawName(g, said[i], FB(13.5f * s), PaperBad, x + pad, fb + (2 + 19 * i) * s, 19 * s);
        }
        if (points) PaintMyMastery(g, x + pad, fy, w - 2 * pad, fb);
        else PaintMyGsp(g, x + pad, fy, w - 2 * pad, fb);
    }

    static readonly Color Paper = Color.FromArgb(255, 246, 245, 241), PaperInk = Color.FromArgb(255, 58, 54, 52), PaperMuted = Color.FromArgb(255, 112, 107, 103), PaperLine = Color.FromArgb(255, 212, 208, 200), PaperBad = Color.FromArgb(255, 190, 30, 40);

    // A sheet of paper lying on another, its black corner with a name and the page's colour beside it.
    void PaintSheet(Graphics g, float x, float y, float w, float h, string name)
    {
        float edge = 14 * _s, ox = MathF.Floor(x - edge), oy = MathF.Floor(y - edge);
        var sheet = Drawn($"profile:sheet:{UiLocale.Language}{name}{x - ox}{y - oy}", x + w + edge - ox, y + h + edge - oy, (to, _, _) => { to.TranslateTransform(-ox, -oy); DrawSheet(to, x, y, w, h, name); });
        g.DrawImage(sheet, new RectangleF(ox, oy, sheet.Width, sheet.Height), _alpha);
    }
    void DrawSheet(Graphics g, float x, float y, float w, float h, string name)
    {
        float s = _s, head = 46 * s, k = 2 * s;
        Poly(g, ArtworkTheme.Fade(Color.Black, .22f), (x - 4 * s, y + 12 * s), (x + w + 10 * s, y - 6 * s), (x + w + 7 * s, y + h + 3 * s), (x + 5 * s, y + h + 11 * s));
        Poly(g, Color.FromArgb(255, 30, 24, 28), (x - k, y - k), (x + w + k, y - k), (x + w + k, y + h + k), (x - k, y + h + k));
        using (var b = new SolidBrush(A(Paper))) g.FillRectangle(b, x, y, w, h);
        float room = w * .72f - 40 * s;
        bool heavy = Lettered(name);
        float px = 24 * s, nw = heavy ? NameWidth(name, px) : ArtworkTheme.TextWidth(g, name, FB(px, true), 0, false);
        if (nw > room) { px *= Math.Max(.66f, room / nw); nw = room; }
        float cut = Math.Max(w * .56f, nw + 46 * s);
        using (var b = new SolidBrush(A(PageColor()))) g.FillRectangle(b, x, y, w, head);
        var st = g.Save(); g.SetClip(new RectangleF(x, y, w, head)); Hatch(g, x, y, w, head, .07f); g.Restore(st);
        Poly(g, Color.Black, (x, y), (x + cut + 22 * s, y), (x + cut, y + head), (x, y + head));
        // (smaller at first, then cut; the player's number stays)
        int tag = name.LastIndexOf('#'); string end = tag > 0 ? name[tag..] : "", start = tag > 0 ? name[..tag] : name, shown = name;
        float Wide(string text) => heavy ? NameWidth(text, px) : ArtworkTheme.TextWidth(g, text, FB(px, true), 0, false);
        while (start.Length > 1 && Wide(shown) > room + s) { start = start[..^1]; shown = start.TrimEnd() + "..." + end; }
        if (heavy) PaintName(g, shown, x + 22 * s + Wide(shown) / 2, y + head / 2, px, Color.White, 0, Color.Transparent);
        else DrawName(g, shown, FB(px, true), Color.White, x + 22 * s, y, head);
    }

    // The heavy face has only Latin letters: a player's name in others is drawn in the text's face, which finds them.
    static bool Lettered(string name) => name.All(k => k <= 0xFF);
    // A text in as many lines as it needs; one without spaces (Japanese, Chinese) breaks between letters.
    List<string> ProfileLines(Graphics g, string text, Font f, float room)
    {
        var lines = new List<string>(); string line = "";
        bool spaced = text.Contains(' ');
        foreach (string part in spaced ? text.Split(' ') : text.EnumerateRunes().Select(q => q.ToString()))
        {
            string longer = line == "" || !spaced ? line + part : line + " " + part;
            if (line != "" && ArtworkTheme.TextWidth(g, longer, f, 0, false) > room && !(part.Length == 1 && "、。，．！？」』）".Contains(part[0]))) { lines.Add(line); line = part; }
            else line = longer;
        }
        if (line != "") lines.Add(line);
        return lines;
    }
    void PaintHeading(Graphics g, string text, float x, float y, float h, float px, Color c)
    {
        text = UiLocale.Text(text);
        PaintName(g, text, x + NameWidth(text, px) / 2, y + h / 2, px, c, 0, Color.Transparent);
    }
    void DrawCentered(Graphics g, string text, Font f, Color c, float x, float y, float w, float h) =>
        DrawName(g, text, f, c, x + (w - ArtworkTheme.TextWidth(g, text, f, 0, false)) / 2, y, h);

    // The card's fighters: points, games and wins, the best first.
    void PaintMyMastery(Graphics g, float x, float y, float w, float bottom)
    {
        float s = _s, rowH = 30 * s, icon = 24 * s;
        using var paper = new Scheme(ArtworkTheme, Paper, PaperInk, Slate);
        var m = Community.Mastery;
        if (m == null || m.Fighters.Count == 0)
        {
            if (!Community.MasteryAsked)
            {
                CardBlanks(g, x, y, w, bottom);
                Sweep(g, x, y, w, bottom - y, (float)(Now % 1.1 / 1.1), Paper, .9f); KeepsMoving();
                return;
            }
            CardNote(g, x, y, w, bottom, m == null ? "plug" : "medal", m == null ? "Not available now." : "No mastery points yet. You get them by playing online.");
            return;
        }
        // (each column is as wide as its name needs in this language)
        var hf = FB(12.5f * s);
        float Named(string name) => ArtworkTheme.TextWidth(g, name, hf, 0) + 10 * s;
        float all = Named("Points") + Named("Games") + Named("Wins"), space = Math.Min(142 * s, w - NameWidth("Fighters", 18 * s) - 8 * s);
        if (all > space) hf = FB(Math.Max(10.5f, 12.5f * space / all) * s);
        // (and as wide as its longest number, from 10,000 games on)
        float Counted(Func<MasteryFighter, int> of) => ArtworkTheme.TextWidth(g, N(m.Fighters.Max(of)), FB(14 * s), 0, false) + 12 * s;
        float cWins = x + w, cGames = cWins - Math.Max(Math.Max(38 * s, Named("Wins")), Counted(f => f.Wins)), cPoints = cGames - Math.Max(Math.Max(49 * s, Named("Games")), Counted(f => f.Games));
        PaintHeading(g, "Fighters", x, y - 2 * s, 18 * s, 18 * s, PaperInk);
        foreach (var (name, right) in new[] { ("Points", cPoints), ("Games", cGames), ("Wins", cWins) }) ArtworkTheme.Label(g, name, hf, A(PaperMuted), 0, y, 16 * s, 0, StringAlignment.Far, right);
        y += 24 * s;
        var list = m.Fighters.Take(Math.Max(1, (int)((bottom - y) / (24.5f * s)))).ToList();
        rowH = Math.Min((bottom - y) / list.Count, 38 * s); icon = Math.Min(rowH - s, 31 * s);   // (few fighters: taller, and closed by a line where the paper goes on)
        // (the names all alike: as large as the longest fits beside its points; one that is far too long gets smaller by itself)
        float npx = 15 * s * list.Min(r => Math.Clamp((cPoints - ArtworkTheme.TextWidth(g, N(r.Total), FB(15 * s, true), 0, false) - 10 * s - x - icon - 6 * s) / ArtworkTheme.TextWidth(g, Mastery.FighterName(r.Fighter), FB(15 * s, true), 0, false) * .98f, .88f, 1));
        float whole = _alpha, listTop = y;
        if (listTop + list.Count * rowH < bottom - 8 * s) using (var pen = new Pen(A(PaperLine), Math.Max(1, s))) g.DrawLine(pen, x, listTop + list.Count * rowH, x + w, listTop + list.Count * rowH);
        foreach (int row in Enumerable.Range(0, list.Count).OrderBy(n => "comp:mine:" + list[n].Fighter == _profSel))
        {   // (one after the other when they arrive)
            var r = list[row]; float ry = listTop + row * rowH;
            float e = !Lively ? 1 : ArtworkTheme.Ease(Clamp01(((float)(Now - _pointsAt) - row * .025f) / .15f));
            var st = PushFade(g, whole * e, 0); g.TranslateTransform(-24 * s * (1 - e), 0);
            using (var pen = new Pen(A(PaperLine), Math.Max(1, s))) g.DrawLine(pen, x, ry, x + w, ry);
            string id = "comp:mine:" + r.Fighter;
            void Row()
            {
                if (_profSel == id) using (var b = new SolidBrush(A(Color.White))) g.FillRectangle(b, x - 6 * s, ry + 2.5f * s, w + 12 * s, rowH - 4 * s);
                DrawFighter(g, r.Fighter, x, ry + (rowH - icon) / 2, icon);
                float pw = ArtworkTheme.Label(g, N(r.Total), FB(15 * s, true), A(PaperInk), 0, ry, rowH, 0, StringAlignment.Far, cPoints);
                string name = Mastery.FighterName(r.Fighter);
                float room = cPoints - pw - 10 * s - x - icon - 6 * s;
                float nw = ArtworkTheme.TextWidth(g, name, FB(npx, true), 0, false);
                var nf = FB(nw > room ? npx * Math.Max(.78f, room / nw * .98f) : npx, true);
                DrawName(g, NewsFit(g, name, nf, room), nf, PaperInk, x + icon + 6 * s, ry, rowH);
                ArtworkTheme.Label(g, N(r.Games), FB(14 * s), A(PaperMuted), 0, ry, rowH, 0, StringAlignment.Far, cGames);
                ArtworkTheme.Label(g, N(r.Wins), FB(14 * s), A(PaperMuted), 0, ry, rowH, 0, StringAlignment.Far, cWins);
            }
            if (_profIds.Contains(id)) ProfileChoice(g, id, x - 6 * s, ry + 2.5f * s, w + 12 * s, rowH - 4 * s, 0, Row, .38f); else Row();
            PopFade(g, st); _alpha = whole;
        }
    }

    // The lines of the card that are still to come.
    void CardBlanks(Graphics g, float x, float y, float w, float bottom)
    {
        float s = _s, rowH = 30 * s, icon = 24 * s;
        using var faint = new SolidBrush(A(ArtworkTheme.Mix(Paper, PaperLine, .7f)));
        for (int i = 0; y + (i + 1) * rowH <= bottom; i++)
        { g.FillEllipse(faint, x, y + i * rowH + 3 * s, icon, icon); g.FillRectangle(faint, x + 36 * s, y + i * rowH + 11 * s, (70 + i * 37 % 50) * s, 8 * s); g.FillRectangle(faint, x + w - 50 * s, y + i * rowH + 11 * s, 50 * s, 8 * s); }
    }

    // The card with nothing to list: a small mark and what is the case.
    void CardNote(Graphics g, float x, float y, float w, float bottom, string mark, string note)
    {
        float s = _s; var f = FB(15 * s); var lines = Wrap2(g, UiLocale.Text(note), f, w);
        float text = lines.Count * 22 * s, z = Math.Min(46 * s, bottom - y - text - 14 * s), ty = y + (bottom - y - z - 14 * s - text) / 2;
        if (z > 20 * s) LivingMark(g, mark, x + w / 2, ty + z / 2, z, ArtworkTheme.Mix(PageColor(), Paper, .45f), (float)(Now - Math.Max(_viewAt, _cardAt)) - .1f);
        for (int i = 0; i < lines.Count; i++) DrawCentered(g, lines[i], f, PaperMuted, x, ty + z + 14 * s + i * 22 * s, w, 22 * s);
    }

    void PaintMyGsp(Graphics g, float x, float y, float w, float bottom)
    {
        float s = _s, rowH = 30 * s;
        var c = Community;
        if (c.Records.Count == 0) { CardNote(g, x, y, w, bottom, "medal", "No online matches yet."); return; }
        PaintHeading(g, "GSP per fighter", x, y - 2 * s, 18 * s, 18 * s, PaperInk);
        y += 22 * s;
        foreach (var r in c.Records.Take(Math.Max(1, (int)((bottom - y) / rowH))))
        {
            using (var pen = new Pen(A(PaperLine), Math.Max(1, s))) g.DrawLine(pen, x, y, x + w, y);
            string gsp = N(r.Gsp);
            if (c.FighterRanks.TryGetValue(r.Fighter, out int fr) && fr > 0) gsp = $"#{fr}   " + gsp;
            float gw = ArtworkTheme.Label(g, gsp, FB(15 * s, true), A(PaperInk), x, y, rowH, 0, StringAlignment.Far, w);
            string name = DiscordAccount.FighterName(r.Fighter); float icon = 28 * s;
            using (new Scheme(ArtworkTheme, Paper, PaperInk, Slate)) DrawFighter(g, name, x, y + (rowH - icon) / 2, icon);
            DrawName(g, NewsFit(g, name, FB(14.5f * s, true), w - gw - icon - 16 * s), FB(14.5f * s, true), PaperInk, x + icon + 6 * s, y, rowH);
            y += rowH;
        }
    }

    // One leaderboard: its tabs as the page's large tiles, the filter, ten rows, and the way to the whole list.
    void PaintBoard(Graphics g, float x, float cw, float top, float bottom, List<string> tabs)
    {
        float s = _s, gap = 18 * s, tabH = (tabs.Count > 2 ? 88 : 76) * s;
        bool stack = tabs.Count > 2;
        var c = Community;
        string tab = tabs.Contains(_boardTab) ? _boardTab : tabs[0];
        var st = ProfileIn(g, 1);
        float tw = (cw - gap * (tabs.Count - 1)) / tabs.Count;
        static (string Name, string Mark) Tab(string tab) => tab switch { "me" => ("You", "person"), "ranked" => ("Ranked", "arena"), "matches" => ("Matches", "list"), "mastery" => ("Mastery", "medal"), "replays" => ("Replays", "replays"), _ => ("GSP", "board") };
        string[] names = tabs.Select(t => Tab(t).Name).ToArray();
        float tpx = stack ? 24 * s * Math.Min(1, (tw - 28 * s) / names.Max(n => NameWidth(UiLocale.Text(n), 24 * s))) : TileSize(40 * s, tw, names);
        foreach (int i in Enumerable.Range(0, tabs.Count).OrderBy(i => "comp:tab:" + tabs[i] == _profSel))   // (the selected one last: its frame lies over the others)
        {
            var (name, icon) = Tab(tabs[i]);
            string id = "comp:tab:" + tabs[i];
            ProfileTile(g, id, name, icon, x + i * (tw + gap), top, tw, tabH, tabs[i] == tab, tpx, i == 0 ? 54 * s : 0, i == tabs.Count - 1 ? 54 * s : 0, stack: stack);
        }
        PopFade(g, st);
        float y = top + tabH + (stack ? 29 : 34) * s;
        bool asked = tab == "ranked" ? c.RankedAsked : tab == "matches" ? c.MatchesAsked : tab == "replays" ? _replays != null || !ReplaysHere : tab == "gsp" ? c.Asked : tab != "mastery" || (c.BoardFighter != null ? c.FighterAsked : c.TopMasteryAsked);
        int had = tab == "ranked" ? c.RankedRows?.Count ?? 0 : tab == "mastery" ? (c.BoardFighter != null ? c.FighterRows : c.TopMastery)?.Count ?? 0 : tab == "gsp" ? c.Top.Count : tab == "matches" ? c.Matches?.Count ?? 0 : tab == "replays" ? _replayList.Count : 1;
        BoardShows(tab + (tab == "replays" ? _replayShow : tab == "ranked" ? c.RankedRegion.ToString(CultureInfo.InvariantCulture) : tab == "mastery" ? c.BoardFighter : "") + (had > 0 ? "." : asked ? "0" : "?"), tab == "me" ? 0 : had);
        OwnBelow(MeBelow(tab));
        if (tab == "me") { CardShows(); st = ProfileIn(g, 0, _boardSide, Math.Max(_vaultAt, _cardAt)); PaintAccount(g, x, y, cw, bottom); PopFade(g, st); return; }
        if (tab == "replays") { PaintReplays(g, x, cw, y, bottom); return; }   // (ReplaysArtwork.cs)

        st = ProfileIn(g, 2);
        float pillH = 30 * s, boxW = Math.Min(250 * s, cw * .6f), boxX = x + cw - boxW;
        bool pick = tab == "mastery" && c.AccountMode;
        if (tab == "ranked")
        {
            int n = RankedBoard.Regions.Length;
            float pg = 10 * s, pw = cw > 640 * s ? 104 * s : (cw - pg * (n - 1)) / n, px = x + cw - n * pw - (n - 1) * pg;
            for (int i = 0; i < n; i++, px += pw + pg)
            {
                bool here = i == c.RankedRegion;
                int at = i; float left = px;
                ProfileChoice(g, "community:region:" + i.ToString(CultureInfo.InvariantCulture), px, y, pw, pillH, 2 * s, () =>
                {
                    PillLands(g, "region" + at, here ? "here" : "", here, left, y, pw, pillH, () =>
                    {
                        PaintPill(g, "", left, y, pw, pillH, here, true);
                        DrawCentered(g, RegionName(at), FB(15.5f * s, true), here ? PillInk : Color.FromArgb(255, 66, 73, 78), left, y, pw, pillH);
                    });
                });
            }
        }
        else if (pick)
        {
            ProfileChoice(g, "comp:fighter", boxX, y, boxW, pillH, 2 * s, () => PillLands(g, "fighter", c.BoardFighter ?? "", true, boxX, y, boxW, pillH, () => PaintPill(g, c.BoardFighter != null ? Mastery.FighterName(c.BoardFighter) : UiLocale.Text("All fighters"), boxX, y, boxW, pillH, true, true, arrow: true)));
            if (FighterIcon(c.BoardFighter) is { }) DrawFighter(g, c.BoardFighter, boxX + 8 * s, y + s, pillH - 2 * s);
        }
        if (cw > 640 * s || tab != "ranked") PaintHeading(g, tab == "matches" ? "Last 10" : "Top 10", x, y, pillH, 26 * s, Color.White);
        PopFade(g, st);

        // the whole list on its site
        float fh = 44 * s, fy = bottom - fh;
        {
            string id = tab is "ranked" or "matches" ? "community:arena-board" : "community:board";
            ProfileTile(g, id, "Full leaderboard", "board", x, fy, Math.Min(270 * s, cw), fh, false, 21 * s, 26 * s, 0, true);
            if (tab != "gsp" && cw > 520 * s && had > 0 && _fighterIcons.Values.Any(i => i != null)) ArtworkTheme.Label(g, "Stock icons by Max_Hamm", FB(12.5f * s), A(ArtworkTheme.Fade(Color.White, .75f)), x, fy, fh, 0, StringAlignment.Far, cw);
        }
        float rowsTop = y + pillH + 34 * s, rowsBottom = fy - 16 * s;
        if (tab == "ranked") PaintRankedRows(g, x, cw, rowsTop, rowsBottom);
        else if (tab == "matches") PaintMatchRows(g, x, cw, rowsTop, rowsBottom);
        else PaintPointsRows(g, x, cw, rowsTop, rowsBottom, tab == "mastery");
        if (_fighterPickOpen && pick) { _fighterShutAt = Now; PaintFighterPick(g, boxX, y + pillH + 5 * s, boxW, bottom); }
        else if (pick && Lively && Now - _fighterShutAt < .1)
        {   // (it rolls up again; by then it answers nothing)
            int hits = _hits.Count; string help = _help;
            PaintFighterPick(g, boxX, y + pillH + 5 * s, boxW, bottom);
            _hits.RemoveRange(hits, _hits.Count - hits); _help = help;
        }
    }

    void PaintChevron(Graphics g, float cx, float cy, bool open)
    {
        float s = _s, a = 4.5f * s, d = open ? -1 : 1;
        using var pen = new Pen(A(ArtworkTheme.Text), Math.Max(1.2f, 1.6f * s));
        g.DrawLines(pen, new[] { new PointF(cx - a, cy - a * 0.5f * d), new PointF(cx, cy + a * 0.5f * d), new PointF(cx + a, cy - a * 0.5f * d) });
    }

    void BoardHead(Graphics g, float top, params (string Name, float X, bool Right)[] columns)
    {
        for (int i = 0; i < columns.Length; i++)
        {
            var (name, x, right) = columns[i]; var f = FB(13 * _s, true);
            // (a long name gets smaller before it touches the next one)
            float room = !right && i + 1 < columns.Length && !columns[i + 1].Right ? columns[i + 1].X - x - 12 * _s : float.MaxValue, wide = ArtworkTheme.TextWidth(g, name, f, 0);
            if (wide > room) f = FB(13 * _s * room / wide, true);
            ArtworkTheme.Label(g, name, f, A(ArtworkTheme.Fade(Color.White, .82f)), right ? 0 : x, top - 23 * _s, 18 * _s, 0, right ? StringAlignment.Far : StringAlignment.Near, right ? x : 0);
        }
    }

    // A board with nothing to show: its mark, what is the case and what to do about it; after a failure, the way to ask again.
    void BoardNote(Graphics g, float x, float top, float bottom, float cw, string mark, string title, string line, string again = "")
    {
        float s = _s, px = 28 * s, th = 48 * s, cx = x + cw / 2, room = cw - 60 * s;
        var lines = Wrap2(g, UiLocale.Text(line), FB(16.5f * s), Math.Min(room, 520 * s));
        float under = 54 * s + lines.Count * 24 * s + (again != "" ? th + 30 * s : 0);   // (what stands below the disc)
        float disc = Math.Min(Math.Min(74 * s, (bottom - top) * .19f), (bottom - top - under - 48 * s) / 2), z = disc * 1.06f;
        Color c = PageColor();
        float first = top + 18 * s; var (rowH, gap) = TenRows(bottom - first);   // (the rows' places, below their headings)
        BoardBlanksGo(g, x, cw, first, rowH, gap);
        var st = ProfileIn(g, 1, _boardWaited ? 0 : _boardSide, _vaultAt);
        using (var b = new SolidBrush(A(ArtworkTheme.Fade(TileDark(c), .95f)))) g.FillRectangle(b, x, top, cw, bottom - top);
        Hatch(g, x, top, cw, bottom - top, .035f);
        float y = top + (bottom - top - 2 * disc - under) / 2;
        using (var b = new SolidBrush(A(ArtworkTheme.Mix(c, Color.Black, .56f)))) g.FillEllipse(b, cx - disc, y, 2 * disc, 2 * disc);
        LivingMark(g, mark, cx, y + disc, z, mark == "plug" ? ArtworkTheme.Mix(c, Color.White, .3f) : PillYellow, (float)(Now - Math.Max(_vaultAt, _viewAt)));   // (Feel.cs)
        y += 2 * disc + 30 * s;
        title = UiLocale.Text(title);
        PaintName(g, title, cx, y, px * Math.Min(1, room / NameWidth(title, px)), Color.White, 0, Color.Transparent);
        y += 24 * s;
        foreach (string l in lines) { DrawCentered(g, l, FB(16.5f * s), TilePale(c), x, y, cw, 24 * s); y += 24 * s; }
        if (again != "") ProfileTile(g, again, "Try again", "retry", cx - 120 * s, y + 30 * s, 240 * s, th, false, 21 * s, dark: ArtworkTheme.Mix(c, Color.Black, .5f));
        PopFade(g, st);
    }

    // A board on its way: its ten rows still empty, a light running over them.
    void BoardWait(Graphics g, float x, float cw, float top, float bottom)
    {
        var (rowH, gap) = TenRows(bottom - top); float run = (float)(Now - _vaultAt) % 1.1f / 1.1f;
        Color c = PageColor();
        BoardPlaces(g, x, cw, top, rowH, gap);
        BoardBlanksGo(g, x, cw, top, rowH, gap);
        var st = ProfileIn(g, 0, 0, _vaultAt);
        for (int i = 0; i < 10; i++) BoardBlank(g, i, x, top + i * (rowH + gap), cw, rowH);
        Sweep(g, x, top, cw, bottom - top, run, Color.White, .1f); KeepsMoving();
        PopFade(g, st);
        // (a slow connection: said after a while, over the middle rows)
        float late = Clamp01(((float)(Now - _vaultAt) - 5) / .2f);
        if (late <= 0) return;
        float s = _s, h = 2 * rowH + gap, y = top + 4 * (rowH + gap); var said = PushFade(g, late, 0);
        using (var b = new SolidBrush(A(TileDark(c)))) g.FillRectangle(b, x, y, cw, h);
        string text = UiLocale.Text("Still loading"); float px = 24 * s;
        PaintName(g, text, x + cw / 2, y + h / 2, px * Math.Min(1, (cw - 40 * s) / NameWidth(text, px)), TilePale(c), 0, Color.Transparent);
        PopFade(g, said);
    }
    // The row that stands for one still to come.
    void BoardBlank(Graphics g, int i, float x, float y, float cw, float rowH, bool lines = true)
    {
        float s = _s, dot = 24 * s, bar = 9 * s; Color c = PageColor();
        using (var b = new SolidBrush(A(ArtworkTheme.Fade(TileDark(c), .95f)))) g.FillRectangle(b, x, y, cw, rowH);
        Poly(g, ArtworkTheme.Mix(c, Color.Black, .58f), (x, y), (x + 58 * s, y), (x + 48 * s, y + rowH), (x, y + rowH));
        if (!lines) return;
        using var faint = new SolidBrush(A(ArtworkTheme.Fade(Color.White, .1f)));
        g.FillEllipse(faint, x + 72 * s, y + (rowH - dot) / 2, dot, dot);
        g.FillRectangle(faint, x + 110 * s, y + (rowH - bar) / 2, (90 + i * 53 % 80) * s, bar);
        g.FillRectangle(faint, x + cw - 74 * s, y + (rowH - bar) / 2, 56 * s, bar);
    }
    // The rows that were waited with, or the last board's without their names, as they make way for what comes.
    void BoardBlanksGo(Graphics g, float x, float cw, float top, float rowH, float gap)
    {
        int left = _boardWaited ? 10 : Math.Min(10, _boardLeft);
        for (int i = 0; i < left; i++)
        {
            float gone = Clamp01(((float)(Now - _vaultAt) - i * .008f) / .15f);
            if (gone >= 1) continue;
            var st = PushFade(g, 1 - gone, 0); BoardBlank(g, i, x, top + i * (rowH + gap), cw, rowH, _boardWaited); PopFade(g, st);
        }
    }
    // A slanted band of light across a box, at `run` of its way.
    void Sweep(Graphics g, float x, float y, float w, float h, float run, Color c, float strength)
    {
        if (_calm) return;
        float wide = Math.Min(w * .5f, 260 * _s), lean = h * .35f, at = x - wide - lean + run * (w + 2 * wide + 2 * lean);
        var st = g.Save(); g.SetClip(new RectangleF(x, y, w, h), CombineMode.Intersect);
        for (int i = 0; i < 6; i++) { float d = wide * i / 12; Poly(g, ArtworkTheme.Fade(c, strength / 4), (at + d + lean, y), (at + wide - d + lean, y), (at + wide - d - lean, y + h), (at + d - lean, y + h)); }
        g.Restore(st);
    }

    // The player's own row under the ten when it is further down: they move closer together for it.
    bool _ownBelow; double _ownAt = -9;
    float OwnRoom() { float e = Lively ? ArtworkTheme.Ease(Clamp01((float)(Now - _ownAt) / .15f)) : 1; return _ownBelow ? e : 1 - e; }
    void OwnBelow(bool on)
    {
        if (on == _ownBelow) return;
        _ownBelow = on; _ownAt = Now - _vaultAt < .05 ? -9 : Now;   // (there from the start when it comes with its board)
    }

    // How high ten rows are in this room, and what lies between them: closer together before one has to go.
    (float Row, float Gap) TenRows(float room)
    {
        float s = _s; room -= OwnRoom() * 34 * s;
        float gap = Math.Clamp((room - 220 * s) / 9, 3 * s, 5 * s);
        return (Math.Clamp((room + gap) / 10 - gap, 20.5f * s, 46 * s), gap);
    }
    // The ten places, faint: they stay while one board goes and the next comes, and show the ones that nobody has yet.
    void BoardPlaces(Graphics g, float x, float cw, float top, float rowH, float gap)
    {
        var st = ProfileIn(g, 2);
        using (var b = new SolidBrush(A(ArtworkTheme.Fade(TileDark(PageColor()), .16f)))) for (int i = 0; i < 10; i++) g.FillRectangle(b, x, top + i * (rowH + gap), cw, rowH);
        PopFade(g, st);
    }
    // ten rows, or as many as are there: what draws one gets its top and height. The player's own is bright and framed.
    void BoardRows(Graphics g, int count, int own, float x, float cw, float top, float bottom, Action<Graphics, int, float, float> row, params object?[] of)
    {   // (row number `count` is the player's own from further down, when _ownBelow says there is one)
        float s = _s; var (rowH, gap) = TenRows(bottom - top);
        if (_ownBelow) own = count;
        bool still = Now - Math.Max(Math.Max(_vaultAt, _viewAt), _ownAt) > .5;
        Still(g, "rows", still, x - 4 * s, top - 4 * s, cw + 8 * s, bottom - top + 16 * s, [count, own, _ownBelow, .. of], to => PaintBoardRows(to, count, own, x, cw, top, bottom, row));
        // (a light runs down the three medals once the rows are in, and again now and then)
        float shine = (float)(Now - Math.Max(_vaultAt, _viewAt)) - .35f, glint = !Lively || shine < 0 || Life < 1 ? -1 : shine % 6 / .55f;
        for (int i = 0; i < Math.Min(count, Medals.Length); i++)
        {
            float ry = top + i * (rowH + gap), run = glint - i * .22f;
            if (run is <= 0 or >= 1) continue;
            var clip = g.Save(); using var slab = PolyPath((x, ry), (x + 58 * s, ry), (x + 48 * s, ry + rowH), (x, ry + rowH)); g.SetClip(slab, CombineMode.Intersect);
            float at = x - 40 * s + 130 * s * run; Poly(g, ArtworkTheme.Fade(Color.White, .75f), (at + 9 * s, ry), (at + 25 * s, ry), (at + 16 * s, ry + rowH), (at, ry + rowH));
            g.Restore(clip);
        }
    }
    void PaintBoardRows(Graphics g, int count, int own, float x, float cw, float top, float bottom, Action<Graphics, int, float, float> row)
    {
        float s = _s; var (rowH, gap) = TenRows(bottom - top);
        BoardPlaces(g, x, cw, top, rowH, gap);
        BoardBlanksGo(g, x, cw, top, rowH, gap);
        foreach (int i in Enumerable.Range(0, count + (_ownBelow ? 1 : 0)).Where(i => i == own || top + (i + 1) * rowH + i * gap <= bottom + 2 * s).OrderBy(i => i == own))
        {
            var st = ProfileIn(g, 1 + i, _boardSide, i == count ? Math.Max(_vaultAt, _ownAt) : _vaultAt);
            float ry = top + i * (rowH + gap) + (i == count ? 6 * s : 0);
            Color c = PageColor();
            if (i == own) using (var b = new SolidBrush(A(Color.White))) g.FillRectangle(b, x - 2.5f * s, ry - 2.5f * s, cw + 5 * s, rowH + 5 * s);
            using (var b = new SolidBrush(A(i == own ? Vivid(c) : ArtworkTheme.Fade(TileDark(c), .95f)))) g.FillRectangle(b, x, ry, cw, rowH);
            if (i == own)
            {
                var clip = g.Save(); g.SetClip(new RectangleF(x, ry, cw, rowH)); Hatch(g, x, ry, cw, rowH, .045f, 5); g.Restore(clip);
                using (new Scheme(ArtworkTheme, Vivid(c), Color.White, Slate)) row(g, i, ry, rowH);
            }
            else row(g, i, ry, rowH);
            PopFade(g, st);
        }
    }

    static readonly Color[] Medals = [Color.FromArgb(255, 255, 208, 56), Color.FromArgb(255, 206, 214, 224), Color.FromArgb(255, 222, 148, 92)];
    // A row's place at its left end, slanted off: gold, silver, bronze, then dark.
    void PaintPlace(Graphics g, long place, float x, float y, float h)
    {
        float s = _s; Color c = PageColor(); bool medal = place >= 1 && place <= Medals.Length;
        Poly(g, medal ? Medals[place - 1] : ArtworkTheme.Bg == Vivid(c) ? ArtworkTheme.Mix(c, Color.Black, .34f) : ArtworkTheme.Mix(c, Color.Black, .58f), (x, y), (x + 58 * s, y), (x + 48 * s, y + h), (x, y + h));
        string text = place.ToString(CultureInfo.InvariantCulture);
        float px = 21 * s; px *= Math.Min(1, 38 * s / NameWidth(text, px));
        PaintName(g, text, x + 26 * s, y + h / 2, px, medal ? Color.FromArgb(255, 34, 18, 24) : Color.White, 0, Color.Transparent);
    }

    void PaintRankedRows(Graphics g, float x, float cw, float top, float bottom)
    {
        float s = _s;
        var c = Community;
        var rows = c.RankedRows ?? new List<RankedRow>();
        if (rows.Count == 0)
        {
            if (!c.RankedAsked) BoardWait(g, x, cw, top, bottom);
            else if (c.RankedFailed) BoardFailed(g, x, top, bottom, cw, "ranked");
            else BoardNote(g, x, top - 18 * s, bottom, cw, "arena", "No ranked results yet", "Players show up here after their placement matches.");
            return;
        }
        bool narrow = cw < 560 * s;
        int icons = narrow ? 1 : cw < 700 * s ? 2 : 3;   // (the names come first)
        float icon = Math.Min(28 * s, TenRows(bottom - top).Row), cIcons = x + 68 * s, cName = cIcons + (icons == 2 ? 2.2f : icons) * (icon + 2 * s) + 10 * s;
        float cRating = x + cw - 18 * s, cWl = cRating - Math.Max(74 * s, ArtworkTheme.TextWidth(g, "Rating", FB(13 * s, true), 0) + 16 * s), cTier = (narrow ? cRating - 70 * s : cWl - 80 * s) - 138 * s;
        BoardHead(g, top, narrow ? [("Player", cName, false), ("Tier", cTier, false), ("Rating", cRating, true)]
            : [("Fighters", cIcons, false), ("Player", cName, false), ("Tier", cTier, false), ("W / L", cWl, true), ("Rating", cRating, true)]);
        var mine = MyRankedRow();
        long place = MyRankedPlace(mine);
        BoardRows(g, rows.Count, mine == null ? -1 : rows.IndexOf(mine), x, cw, top, bottom, (g, i, y, h) =>
        {
            var r = i < rows.Count ? rows[i] : mine!;
            PaintPlace(g, i == rows.Count ? place : r.Rank > 0 ? r.Rank : i + 1, x, y, h);
            float ix = cIcons;
            foreach (var f in r.Fighters.Take(icons)) { DrawFighter(g, f.Fighter, ix, y + (h - icon) / 2, icon); ix += icon + 2 * s; }
            var nf = FB(16.5f * s, true);
            float room = cTier - cName - 12 * s;
            string name = NewsFit(g, r.Username, nf, room), tag = "#" + r.Tag.ToString("0000", CultureInfo.InvariantCulture);
            float nw = ArtworkTheme.TextWidth(g, name, nf, 0, false);
            DrawName(g, name, nf, ArtworkTheme.Text, cName, y, h);
            if (nw + 5 * s + ArtworkTheme.TextWidth(g, tag, FB(13 * s), 0, false) <= room) ArtworkTheme.Label(g, tag, FB(13 * s), A(r == mine ? ArtworkTheme.Muted : ArtworkTheme.Dim), cName + nw + 5 * s, y, h);
            PaintTier(g, r, cTier, y, h, 13.5f * s, room: 132 * s, ink: r == mine ? Color.White : null);
            if (!narrow) ArtworkTheme.Label(g, $"{r.Wins} / {r.Losses}", FB(14 * s), A(ArtworkTheme.Muted), 0, y, h, 0, StringAlignment.Far, cWl);
            ArtworkTheme.Label(g, RankedBoard.RatingShown(r), FB(17.5f * s, true), A(ArtworkTheme.Text), 0, y, h, 0, StringAlignment.Far, cRating);
        }, rows, mine, place);
    }

    // The player's own last ranked matches, newest first: won or lost, who with and against whom, when, the points and the rating after.
    void PaintMatchRows(Graphics g, float x, float cw, float top, float bottom)
    {
        float s = _s; var c = Community;
        if (c.Matches is not { Count: > 0 } rows)
        {
            if (!c.MatchesAsked) BoardWait(g, x, cw, top, bottom);
            else if (c.Matches == null) BoardNote(g, x, top - 18 * s, bottom, cw, "plug", "Can't load your matches", c.NoAnswer("Check your internet connection, then try again."), "community:retry:matches");
            else BoardNote(g, x, top - 18 * s, bottom, cw, "arena", "No ranked matches yet", "Your last 10 ranked matches show up here.");
            return;
        }
        bool narrow = cw < 560 * s;
        float slab = 74 * s, icon = Math.Min(28 * s, TenRows(bottom - top).Row), vsW = ArtworkTheme.TextWidth(g, "vs", FB(13 * s, true), 0), cMine = x + slab + 8 * s, cVs = cMine + icon + 7 * s, cTheirs = cVs + vsW + 7 * s, cName = cTheirs + icon + 9 * s;
        float Head(string name) => ArtworkTheme.TextWidth(g, name, FB(13 * s, true), 0) + 16 * s;
        float cRating = x + cw - 18 * s, cPoints = cRating - Math.Max(74 * s, Head("Rating")), cWhen = cPoints - Math.Max(74 * s, Head("Points"));
        BoardHead(g, top, ("Player", cName, false), ("Points", cPoints, true), ("Rating", cRating, true));
        BoardRows(g, rows.Count, -1, x, cw, top, bottom, (g, i, y, h) =>
        {
            var m = rows[i];
            // (its result where a place on the boards is, as on a replay)
            Poly(g, m.Won ? WonGreen : LostGrey, (x, y), (x + slab, y), (x + slab - 12 * s, y + h), (x, y + h));
            string result = UiLocale.Text(m.Won ? "Win" : "Loss"); float px = 18 * s; px *= Math.Min(1, (slab - 20 * s) / NameWidth(result, px));
            PaintName(g, result, x + (slab - 10 * s) / 2, y + h / 2, px, Color.FromArgb(255, 20, 26, 24), 0, Color.Transparent);
            DrawFighter(g, m.Fighter, cMine, y + (h - icon) / 2, icon); DrawFighter(g, m.OpponentFighter, cTheirs, y + (h - icon) / 2, icon);
            ArtworkTheme.Label(g, "vs", FB(13 * s, true), A(ArtworkTheme.Muted), cVs, y, h);
            string when = narrow || m.At is not { } at ? "" : at.ToLocalTime() is var here && here.Date == Today() ? ReplayTime(here) : ReplayDay(here.Date);
            float ww = when == "" ? 0 : ArtworkTheme.Label(g, when, FB(14 * s), A(ArtworkTheme.Muted), 0, y, h, 0, StringAlignment.Far, cWhen) + 12 * s;
            var nf = FB(16.5f * s, true);
            DrawName(g, NewsFit(g, m.Opponent, nf, Math.Max(20 * s, cWhen - ww - cName)), nf, ArtworkTheme.Text, cName, y, h);
            ArtworkTheme.Label(g, RankedBoard.DeltaShown(m), FB(15.5f * s, true), A(!m.Counted || Math.Round(m.Delta, 1) == 0 ? ArtworkTheme.Muted : m.Delta > 0 ? WonGreen : LostRed), 0, y, h, 0, StringAlignment.Far, cPoints);
            ArtworkTheme.Label(g, Math.Round(m.Rating).ToString("N0", CultureInfo.InvariantCulture), FB(17.5f * s, true), A(ArtworkTheme.Text), 0, y, h, 0, StringAlignment.Far, cRating);
        }, rows, Today());
    }
    static readonly Color LostRed = Color.FromArgb(255, 255, 128, 120);

    // The regions keep their short names in every language: a translated "NA East" is too long for the row.
    static string RegionName(int i) => i == 0 ? UiLocale.Text("All") : RankedBoard.RegionLabels[i].Replace("EAST", "East");

    // (names come from the board as they are: never looked up for a translation)
    void DrawName(Graphics g, string name, Font f, Color color, float x, float y, float h)
    {
        var (cap, top) = ArtworkTheme.Caps(f);
        using var b = new SolidBrush(A(color));
        g.DrawString(name, f, b, x, y + (h - cap) / 2 - top, ArtworkTheme.Typo);
    }

    void BoardFailed(Graphics g, float x, float top, float bottom, float cw, string board) =>
        BoardNote(g, x, top - 18 * _s, bottom, cw, "plug", "Can't load the leaderboard", Community.NoAnswer("Check your internet connection, then try again."), board == "" ? "" : "community:retry:" + board);

    // The top mastery (each row with its main fighter) or, with OPENSMASH_MASTERY_UI=0, the GSP top 10.
    void PaintPointsRows(Graphics g, float x, float cw, float top, float bottom, bool mastery)
    {
        float s = _s, icon = Math.Min(28 * s, TenRows(bottom - top).Row), cIcon = x + 70 * s, cPoints = x + cw - 18 * s;
        var c = Community;
        string? only = mastery && c.AccountMode ? c.BoardFighter : null;
        var rows = only != null ? c.FighterRows : c.TopMastery;
        int count = mastery ? rows?.Count ?? 0 : c.Top.Count;
        if (count == 0)
        {
            bool asked = !mastery ? c.Asked : only != null ? c.FighterAsked : c.TopMasteryAsked;
            if (!asked) BoardWait(g, x, cw, top, bottom);
            else if (mastery ? rows != null : !c.Down) BoardNote(g, x, top - 18 * s, bottom, cw, "medal", "No one yet", only != null ? "Play online as this fighter to be the first." : "Play online to be the first.");
            else BoardFailed(g, x, top, bottom, cw, !mastery ? "" : only != null ? "fighter" : "mastery");
            return;
        }
        float cName = mastery ? cIcon + icon + 12 * s : cIcon;
        BoardHead(g, top, ("Player", cName, false), (mastery ? "Points" : "GSP", cPoints, true));
        int own = mastery ? c.Mastery?.Rank is { Id.Length: > 0 } me ? rows!.FindIndex(r => r.Id == me.Id) : -1 : c.Mine == null ? -1 : c.Top.FindIndex(r => r.Id == c.Mine.Id);
        BoardRows(g, count, own, x, cw, top, bottom, (g, i, y, h) =>
        {
            string who, points; long place;
            if (mastery)
            {
                var r = i < count ? rows![i] : null; var my = c.Mastery?.Rank;
                (who, points, place) = r == null ? (c.Me?.Username ?? "", N(my!.Total), my.Pos) : (Mastery.Who(r), N(r.Total), r.Pos > 0 ? r.Pos : i + 1);
                if ((r == null ? my!.MainFighter : only ?? r.MainFighter) is { Length: > 0 } fighter) DrawFighter(g, fighter, cIcon, y + (h - icon) / 2, icon);
            }
            else
            {
                var r = c.Top[i];
                (who, points, place) = (CommunityFeed.Who(r), N(r.Gsp), r.Rank);
            }
            PaintPlace(g, place, x, y, h);
            float pw = ArtworkTheme.Label(g, points, FB(17.5f * s, true), A(ArtworkTheme.Text), 0, y, h, 0, StringAlignment.Far, cPoints);
            var nf = FB(16.5f * s, true);
            DrawName(g, NewsFit(g, who, nf, cPoints - pw - 16 * s - cName), nf, ArtworkTheme.Text, cName, y, h);
        }, mastery ? rows : c.Top, only, c.Mastery?.Rank, c.Me, c.Mine);
    }

    // ---- the mastery board's list of fighters: typing narrows it, the wheel and Up / Down move through it
    bool _fighterPickOpen; double _fighterShutAt = -9;
    string _fighterQuery = "";
    int _fighterSel, _fighterFirst, _fighterShown = 1;

    /// <summary>the open list's rows: every fighter (null) first when nothing is searched, then those whose name has what was typed</summary>
    List<string?> FighterEntries()
    {
        var rows = new List<string?>();
        if (_fighterQuery == "") rows.Add(null);
        rows.AddRange(Mastery.FighterKeys.Where(k => Mastery.FighterName(k).Contains(_fighterQuery, StringComparison.OrdinalIgnoreCase))
            .OrderBy(k => !Mastery.FighterName(k).StartsWith(_fighterQuery, StringComparison.OrdinalIgnoreCase)));   // (the ones that begin with it first)
        return rows;
    }

    double _fighterOpenAt, _fighterDrawnAt, _fighterSelAt;
    float _fighterScroll;
    string _fighterHover = "";

    void PaintFighterPick(Graphics g, float x, float y, float w, float bottom)
    {
        float s = _s, rowH = 34 * s, searchH = 40 * s, inset = 8 * s;
        var rows = FighterEntries();
        int tall = Math.Clamp((int)((bottom - y - searchH - 2 * inset) / rowH), 1, Mastery.FighterKeys.Count + 1);   // (as high while a search leaves a few)
        int shown = _fighterShown = Math.Min(tall, Math.Max(1, rows.Count));
        if (_fighterPickOpen && _pressed.StartsWith("comp:bar:") && (_hover.StartsWith("comp:bar:") ? _hover : _pressed) is var place && int.TryParse(place[9..], out int dragged))
        {
            _fighterFirst = dragged; PickFighterLine(Math.Clamp(_fighterSel, dragged, dragged + shown - 1));
        }
        _fighterFirst = Math.Clamp(_fighterFirst, 0, Math.Max(0, rows.Count - shown));
        if (_fighterPickOpen && _hover != _fighterHover)
        {   // (the pointer moves the same selection as the arrows)
            _fighterHover = _hover;
            if (_hover.StartsWith("comp:pick:") && rows.FindIndex(k => "comp:pick:" + k == _hover) is >= 0 and var under) PickFighterLine(under);
        }
        _fighterSel = Math.Clamp(_fighterSel, 0, Math.Max(0, rows.Count - 1));
        float dt = (float)Math.Clamp(Now - _fighterDrawnAt, 0, 1); _fighterDrawnAt = Now;
        _fighterScroll += (_fighterFirst - _fighterScroll) * (1 - MathF.Exp(-dt * 40));
        if (Math.Abs(_fighterFirst - _fighterScroll) < .02f) _fighterScroll = _fighterFirst;

        // (it unrolls from under its box)
        float h = searchH + tall * rowH + 2 * inset, open = ArtworkTheme.Ease(Clamp01((float)(Now - _fighterOpenAt) / .13f)) * (1 - ArtworkTheme.Ease(Clamp01((float)(Now - _fighterShutAt) / .1f))), k = 3 * s;
        var roll = g.Save(); g.SetClip(new RectangleF(x - 30 * s, y - k, w + 60 * s, (h + 30 * s) * open + k), CombineMode.Intersect);
        using (var p = PolyPath((x - k, y - k), (x + w + k, y - k), (x + w + k, y + h + k), (x - k, y + h + k))) Glow(g, p, Color.Black, 14 * s, .6f);
        ListBox(g, x, y, w, h);
        AddHit("comp:fighter:panel", x, y, w, h);
        float tx = x + 20 * s, fz = 17 * s;
        DrawMark(g, "find", new Turn(fz / 48, 0, tx, y + (searchH - fz) / 2).At, TilePale(PageColor()));
        if (_fighterQuery == "") ArtworkTheme.Label(g, "Type to search", FB(15 * s), A(ArtworkTheme.Muted), tx + 28 * s, y, searchH);
        else DrawName(g, _fighterQuery, FB(15 * s, true), ArtworkTheme.Text, tx + 28 * s, y, searchH);
        if (_used == UsedLast.Pad && _fighterQuery == "" && SignFor(Key.F3) is { } sign) { float z = MathF.Round(23 * s); PaintSign(g, sign, x + w - SignWidth(sign, z) - 10 * s, y + searchH / 2, z); }   // (in the box, as on Mods: PadSigns.cs)
        if (_fighterQuery != "" && (Now % 1 < .6 || Life < 1))
        {
            float qw = ArtworkTheme.TextWidth(g, _fighterQuery, FB(15 * s, true), 0, false);
            using var b = new SolidBrush(A(PillYellow)); g.FillRectangle(b, tx + 31 * s + qw, y + 11 * s, 2 * s, searchH - 22 * s);
        }
        using (var b = new SolidBrush(A(Color.Black))) g.FillRectangle(b, x, y + searchH, w, 2 * s);
        float ly = y + searchH + inset + s;
        if (rows.Count == 0)
        {
            var said = ProfileLines(g, UiLocale.Text("No fighter by that name."), FB(15 * s), w - 40 * s);
            float z = 44 * s, my = ly + (tall * rowH - z - 14 * s - said.Count * 21 * s) * .42f;
            if (my > ly) DrawMark(g, "find", new Turn(z / 48, 0, x + (w - z) / 2, my).At, ArtworkTheme.Fade(TilePale(PageColor()), .45f)); else my = ly - z;
            for (int i = 0; i < said.Count; i++) DrawCentered(g, said[i], FB(15 * s), ArtworkTheme.Text, x, my + z + (14 + 21 * i) * s, w, 21 * s);
            g.Restore(roll); _help = UiLocale.Text("Choose a fighter to see its best players."); return;
        }
        bool bar = rows.Count > shown;
        float rw = w - (bar ? 34 : 20) * s, rx = x + 10 * s;
        var list = g.Save(); g.SetClip(new RectangleF(x, ly - 6 * s, w, shown * rowH + 12 * s), CombineMode.Intersect);
        int first = (int)MathF.Floor(_fighterScroll);
        foreach (int at in Enumerable.Range(first, shown + 1).Where(i => i >= 0 && i < rows.Count && i - _fighterScroll < shown).OrderBy(i => i == _fighterSel))
        {
            string? key = rows[at];
            float ry = ly + (at - _fighterScroll) * rowH + (at == _fighterSel ? Nudge.Y * .5f : 0), icon = 29 * s, bh = rowH - 4 * s;
            bool current = key == Community.BoardFighter, on = at == _fighterSel;
            if (on)
            {
                float o = 5 * s + (1 - ArtworkTheme.Ease(Clamp01((float)(Now - _fighterSelAt) / .1f))) * 4 * s;
                using (var b = new SolidBrush(A(Color.FromArgb(255, 255, 244, 58)))) g.FillRectangle(b, rx - o, ry - o + 2 * s, rw + 2 * o, bh + 2 * o);
                using (var b = new SolidBrush(A(Color.Black))) g.FillRectangle(b, rx - 2 * s, ry, rw + 4 * s, bh + 4 * s);
                using (var b = new SolidBrush(A(Vivid(PageColor())))) g.FillRectangle(b, rx, ry + 2 * s, rw, bh);
            }
            Color ink = on ? Color.White : current ? PillYellow : TilePale(PageColor());
            if (key != null) DrawFighter(g, key, rx + 7 * s, ry + (rowH - icon) / 2, icon);
            else DrawMark(g, "list", new Turn(18 * s / 48, 0, rx + 13 * s, ry + (rowH - 18 * s) / 2).At, ink);
            string name = key != null ? Mastery.FighterName(key) : UiLocale.Text("All fighters"); float space = rw - (current ? 82 : 58) * s;
            var f = FB(15.5f * s * Within(space / Math.Max(1, ArtworkTheme.TextWidth(g, name, FB(15.5f * s, true), 0, false)), .72f, 1), true);   // (smaller before it is cut)
            DrawName(g, NewsFit(g, name, f, space), f, ink, rx + 44 * s, ry, rowH);
            if (current) DrawMark(g, "check", new Turn(16 * s / 48, 0, rx + rw - 26 * s, ry + (rowH - 16 * s) / 2).At, ink);
            float ht = Math.Max(ry, ly), hb = Math.Min(ry + rowH, ly + shown * rowH);
            if (hb - ht > 1) AddHit("comp:pick:" + key, rx, ht, rw, hb - ht);
        }
        g.Restore(list);
        if (bar)
        {
            float bh = shown * rowH - 4 * s, th = Math.Max(24 * s, bh * shown / rows.Count), bx = x + w - 15 * s;
            using (var b = new SolidBrush(A(Color.Black))) g.FillRectangle(b, bx, ly + 2 * s, 7 * s, bh);
            using (var b = new SolidBrush(A(PillYellow))) g.FillRectangle(b, bx + 1.5f * s, ly + 3.5f * s + (bh - th - 3 * s) * _fighterScroll / (rows.Count - shown), 4 * s, th);
            // (dragged: each place along it is one hit, over the window's whole width while it is held)
            int last = rows.Count - shown; float step = (bh - th) / last; bool held = _pressed.StartsWith("comp:bar:");
            for (int i = 0; i <= last; i++)
            {
                float from = i == 0 ? held ? -9999 * s : ly : ly + 2 * s + th / 2 + (i - .5f) * step, to = i == last ? held ? 99999 * s : ly + shown * rowH : ly + 2 * s + th / 2 + (i + .5f) * step;
                AddHit("comp:bar:" + i.ToString(CultureInfo.InvariantCulture), held ? 0 : bx - 8 * s, from, held ? 99999 * s : 23 * s, to - from);
            }
        }
        g.Restore(roll);
        _help = _fighterSel < rows.Count && rows[_fighterSel] is { } who ? UiLocale.Format("The best players of {0}.", Mastery.FighterName(who)) : UiLocale.Text("The players with the most mastery points.");
    }
    void PickFighterLine(int to) { if (to != _fighterSel) (_fighterSel, _fighterSelAt) = (to, Now); }

    bool FighterWheel(double delta)
    {
        if (!_fighterPickOpen) return false;
        _fighterFirst = Math.Clamp(_fighterFirst - Math.Sign(delta) * 3, 0, Math.Max(0, FighterEntries().Count - _fighterShown));
        PickFighterLine(Math.Clamp(_fighterSel, _fighterFirst, _fighterFirst + _fighterShown - 1));   // (the selected one stays in sight)
        InvalidateVisual();
        return true;
    }

    // A pad has no letters to type into the open list: its search button brings the keyboard on the screen.
    bool FighterSearchHere => _view == "profile" && !IsInstaller && _fighterPickOpen && !HasPrompt;
    void SearchFighters() => OpenBoard("Search", _fighterQuery, 24, false, text => { _fighterQuery = text.Trim(); _fighterSel = _fighterFirst = 0; }, fresh: true);

    // (while the list is open every key is its own)
    bool FighterPickKey(Key key)
    {
        if (!_fighterPickOpen)
        {
            if (_editRow == "community:shown" && _profSel == _editRow && HandleTwoWay(key) is { } held) return held;   // (SettingsEdit.cs)
            _editRow = null;
            if (key == Key.Enter && _profSel == "community:shown") { StartTwoWay(_profSel); return true; }
            if (key is Key.Left or Key.Right or Key.Up or Key.Down) { _keys = true; if (!(ReplaysMove(key) ?? ProfileMove(key))) Bump(key); return true; }
            if (key == Key.Delete && ReplayToDelete is { } replay) { ReplayDelete(replay); return true; }   // (ReplaysArtwork.cs)
            // (on the open tab confirm goes on to what it shows, as from a category in Settings)
            if (key == Key.Enter && _profSel == "comp:tab:" + _profTab) { _keys = true; if (!(ReplaysMove(Key.Down) ?? ProfileMove(Key.Down))) Bump(Key.Down); return true; }
            if (key == Key.Enter && _profSel != "") { Activate(_profSel); return true; }
            return false;
        }
        var rows = FighterEntries();
        char typed = key is >= Key.A and <= Key.Z ? (char)('a' + (key - Key.A)) : key is >= Key.D0 and <= Key.D9 ? (char)('0' + (key - Key.D0)) : key == Key.Space ? ' ' : '\0';
        if (key is Key.Up or Key.Down or Key.Left or Key.Right)
        {   // (Left and Right: a whole list's height at a time)
            _keys = true;
            int line = key is Key.Up or Key.Down ? ListStep(_fighterSel + (key == Key.Down ? 1 : -1), rows.Count) : Math.Clamp(_fighterSel + (key == Key.Right ? _fighterShown : -_fighterShown), 0, Math.Max(0, rows.Count - 1));   // (PadMenu.cs)
            if (line == _fighterSel) Bump(key);
            PickFighterLine(line);
            int ahead = _fighterShown > 3 ? 1 : 0;   // (the next one shows before it is reached, and a held key never outruns the list)
            _fighterFirst = Math.Clamp(Math.Clamp(_fighterFirst, _fighterSel - _fighterShown + 1 + ahead, _fighterSel - ahead), 0, Math.Max(0, rows.Count - _fighterShown));
        }
        else if (key == Key.Enter) { if (_fighterSel < rows.Count) Activate("comp:pick:" + rows[_fighterSel]); }
        else if (key == Key.Escape) _fighterPickOpen = false;
        else if (key == Key.Back) { if (_fighterQuery.Length > 0) { _fighterQuery = _fighterQuery[..^1]; _fighterSel = _fighterFirst = 0; } }
        else if (typed != '\0' && _fighterQuery.Length < 24) { _fighterQuery += typed; _fighterSel = _fighterFirst = 0; }
        return true;
    }

    bool ActivateProfile(string id)
    {
        if (_profIds.Contains(id)) SelectProfile(id);
        if (id == "community:signout") { _fighterPickOpen = false; _modal = new Prompt { Title = "Sign out?", Body = "Your rank and mastery stay with your account.", Yes = "Sign out", No = "Cancel", OnYes = () => ActionRequested?.Invoke(id) }; return true; }
        if (!id.StartsWith("comp:")) { if (id.StartsWith("community:")) _fighterPickOpen = false; return false; }
        if (id == "comp:fighter:panel" || id.StartsWith("comp:bar:")) return true;
        bool open = _fighterPickOpen;
        _fighterPickOpen = false;
        if (id == "comp:fighter")
        {   // (opened at its top each time, nothing searched)
            _fighterPickOpen = !open;
            if (open) return true;
            _fighterQuery = ""; _fighterSel = _fighterFirst = 0; _fighterScroll = 0; _fighterOpenAt = _fighterDrawnAt = Now; _fighterHover = _hover;
        }
        else if (id.StartsWith("comp:tab:")) { _boardSide = _profIds.IndexOf(id) < _profIds.IndexOf("comp:tab:" + _profTab) ? -1 : 1; _boardTab = id[9..]; SelectProfile(id); if (_boardTab == "replays") ReplaysLook(); }
        else if (ActivateReplays(id)) { }   // (ReplaysArtwork.cs)
        else if (id.StartsWith("comp:pick:") || id.StartsWith("comp:mine:"))
        {
            string? key = id.Length > 10 ? id[10..] : null;
            if (id.StartsWith("comp:mine:"))
            {
                if (_profTab != "mastery") (_boardSide, _boardTab) = (1, "mastery");
                if (_profNarrow) SelectProfile("comp:fighter");   // (the card made way for the board)
            }
            if (key != Community.BoardFighter)
            {
                Community.BoardFighter = key; Community.FighterRows = null; Community.FighterAsked = false;
                if (key != null) ActionRequested?.Invoke("community:fighter");   // (MainWindow.Discord.cs)
            }
        }
        return true;
    }
}
