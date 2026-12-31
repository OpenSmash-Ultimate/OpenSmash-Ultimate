// The player's rank beside Play on Ranked's menu, once SSBU Arena is installed: the season, the tier and its emblem, the rating, the
// placement matches so far, won and lost, the place on the board and the fighters it was played with. It shows what the accounts
// service answers about the player anyway (my_ranked and ranked_board, MainWindow.Discord.cs); nothing in it is a choice.
using System.Drawing;
using System.Globalization;
using OpenSmash.Core;
using OpenSmash.Launcher;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    // Ranked's menu once it is installed, arranged as Vanilla's: a large tilted Play over a row of dark tiles, the rank in the picture's place.
    static readonly MenuLook RankedHomeLook = VanillaLook with { PicturePart = -1, Picture = new(), Shade = .2f, Mark1 = (13.2f, 2), Page1 = (906, 20), Mark2 = (34.8f, 2), Page2 = (1230, 20), Paper = new(700, 0, 580, 616) };

    enum RankState { SignedOut, SigningIn, Loading, NoAnswer, None, Placing, Placed }
    RankState RankNow => Community is var c && c.Resuming ? RankState.SigningIn : c.Unreachable && !c.SignedIn ? RankState.NoAnswer : !c.SignedIn ? RankState.SignedOut
        : c.MyRank == null ? c.MatchesAsked ? RankState.NoAnswer : RankState.Loading : c.MyRank.Best is not { } best ? RankState.None : best.Placed ? RankState.Placed : RankState.Placing;

    bool RankCardOn(PlayMenu m) => m.Id == "arena" && _rankedHome && Community.AccountMode;

    const float RankBandHigh = 104;   // (a narrow window: a band above the tiles)
    (float X, float Y)[] RankCardAt(int W, float top, float bottom)
    {
        float s = _s, v = (bottom - top) / 616, f = W / 1280f;
        if (_playRows) return [(46 * s, top + 72 * v), (W - 30 * s, top + 72 * v), (W - 46 * s, top + 72 * v + RankBandHigh * s), (30 * s, top + 72 * v + RankBandHigh * s)];
        return [(912 * f, top + 56 * v), (1246 * f, top + 56 * v), (1224 * f, top + 568 * v), (890 * f, top + 568 * v)];
    }
    static RectangleF RankBox((float X, float Y)[] at) { float l = at.Min(p => p.X), t = at.Min(p => p.Y); return new(l, t, at.Max(p => p.X) - l, at.Max(p => p.Y) - t); }

    // Everything the card shows: its picture is made anew when one of these changes.
    string RankCardMark()
    {
        var c = Community; var row = MyRankedRow();
        return "+rank:" + RankNow + c.Icons + c.NoInternet + row?.Rank + "/" + row?.RegionRank + row?.Region + c.MyRank?.Season + c.MyRank?.Placements
            + string.Join(',', (c.MyRank?.Fighters ?? []).Take(4).Select(f => f.Fighter + f.Tier + f.Rating.ToString(CultureInfo.InvariantCulture) + f.Games + "-" + f.Wins + "-" + f.Losses));
    }

    static string RankTier(RankedOwn f) => f.Placed && f.Tier != "" ? f.Tier : UiLocale.Text("Unranked");
    static string RankRating(RankedOwn f) => Math.Round(f.Rating).ToString("N0", CultureInfo.InvariantCulture);
    static Color RankColor(string? hex) => hex is { Length: 7 } && int.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int c) ? Color.FromArgb(255, c >> 16 & 255, c >> 8 & 255, c & 255) : Color.FromArgb(255, 0x8C, 0x9A, 0xAD);
    // (the place over every region, once the board has the player)
    string RankPlace => MyRankedRow() is { Rank: > 0 } row ? "#" + N(row.Rank) : "\u2013";
    string RankRegion => MyRankedRow() is { RegionRank: > 0 } row && Array.IndexOf(RankedBoard.Regions, row.Region) is > 0 and var i ? RankedBoard.RegionLabels[i] + " #" + N(row.RegionRank) : "";

    // The two sentences of a card without a rank to show.
    (string Head, string Text) RankSays() => RankNow switch
    {
        RankState.SignedOut => (UiLocale.Text("Sign in to get your rank"), UiLocale.Text("Your tier, your rating and your place show up here.")),
        RankState.SigningIn => (UiLocale.Text("Signing in\u2026"), ""),
        RankState.Loading => (UiLocale.Text("Loading\u2026"), ""),
        RankState.NoAnswer => (UiLocale.Text("Can't load your rank"), UiLocale.Text(Community.NoAnswer("Check your internet connection."))),
        RankState.None => (UiLocale.Text("No ranked matches yet"), UiLocale.Format("Play {0} matches with a fighter to get your tier.", Community.MyRank!.Placements)),
        _ => ("", ""),
    };

    /// <summary>the card for a screen reader</summary>
    string RankCardRead()
    {
        var (head, text) = RankSays();
        if (head != "") return Sentences([Community.MyRank?.Season ?? "", head, text]);
        var me = Community.MyRank!; var best = me.Best!;
        return Sentences([me.Season, Joined(RankTier(best), Fighters.Name(best.Fighter)), UiLocale.Text("Rating") + " " + RankRating(best), best.Placed ? "" : RankPlaced(me, best),
            UiLocale.Text("Wins") + " " + N(best.Wins) + ", " + UiLocale.Text("Losses") + " " + N(best.Losses), best.Placed && RankPlace != "\u2013" ? UiLocale.Text("Place") + " " + RankPlace : ""]);
    }
    static string RankPlaced(RankedMe me, RankedOwn f) => UiLocale.Format("Placement matches: {0} of {1}", Math.Min(f.Games, me.Placements), me.Placements);

    // SSBU Arena's emblem, as its launcher and its site draw it (56 x 62): a hexagon with a diamond in it, a small diamond below for
    // each division, a star for a Grandmaster; steel without a tier.
    static readonly (float X, float Y)[] EmblemHex = [(28, 1), (54, 16), (54, 46), (28, 61), (2, 46), (2, 16)], EmblemIn = [(28, 7), (49, 19), (49, 43), (28, 55), (7, 43), (7, 19)],
        EmblemGem = [(28, 18), (39, 31), (28, 44), (17, 31)], EmblemCore = [(28, 26), (32.5f, 31), (28, 36), (23.5f, 31)], EmblemStar = [(28, 24), (30, 29), (35, 31), (30, 33), (28, 38), (26, 33), (21, 31), (26, 29)];
    void PaintEmblem(Graphics g, RankedOwn? of, float cx, float cy, float high)
    {
        float k = high / 62; bool tier = of is { Placed: true } && of.TierFamily is not ("" or "Unranked"); var deep = Color.FromArgb(255, 13, 23, 36);
        Color c = tier ? RankColor(of!.TierColor) : Color.FromArgb(255, 0x8C, 0x9A, 0xAD);
        (float X, float Y)[] At((float X, float Y)[] p, float dx = 0, float dy = 0, float z = 1) => p.Select(q => (cx + ((q.X - 28) * z + dx) * k, cy + ((q.Y - 31) * z + dy) * k)).ToArray();
        void Line((float X, float Y)[] p, Color ink, float w) { using var path = PolyPath(At(p)); using var pen = new Pen(A(ink), w * k) { LineJoin = LineJoin.Round }; g.DrawPath(pen, path); }
        void Fill((float X, float Y)[] p, Color ink) { using var path = PolyPath(p); using var b = new SolidBrush(A(ink)); g.FillPath(b, path); }
        using (var hex = PolyPath(At(EmblemHex)))
        {
            if (tier) Glow(g, hex, c, 9 * k, of!.TierFamily is "Master" or "Grandmaster" ? .8f : .35f);
            var box = hex.GetBounds();
            using var b = new LinearGradientBrush(new RectangleF(box.X, box.Y - 1, box.Width, box.Height + 2), A(ArtworkTheme.Mix(deep, c, tier ? .34f : .22f)), A(deep), LinearGradientMode.Vertical); g.FillPath(b, hex);
        }
        Line(EmblemHex, ArtworkTheme.Mix(c, Color.White, tier ? .2f : .25f), 2); Line(EmblemIn, ArtworkTheme.Fade(c, .4f), 1);
        Fill(At(EmblemGem), ArtworkTheme.Fade(c, .25f)); Line(EmblemGem, c, 2);
        var core = ArtworkTheme.Mix(c, Color.White, tier ? .25f : 0);
        Fill(At(tier && of!.TierFamily == "Grandmaster" ? EmblemStar : EmblemCore), core);
        if (tier && of!.TierDivision is { } n) for (int i = 0; i < n; i++) { float x = 28 + (i - (n - 1) / 2f) * 6; Fill(At([(x, 46.5f), (x + 2.5f, 49), (x, 51.5f), (x - 2.5f, 49)]), core); }
    }

    // The placement matches as diamonds: the ones played are full.
    void PaintPlacements(Graphics g, float cx, float cy, float z, int played, int of, Color c)
    {
        of = Math.Min(of, 12); float step = z * 1.45f;
        for (int i = 0; i < of; i++)
        {
            float x = cx + (i - (of - 1) / 2f) * step, r = z / 2;
            (float, float)[] at = [(x, cy - r), (x + r, cy), (x, cy + r), (x - r, cy)];
            Poly(g, i < played ? c : ArtworkTheme.Fade(Color.White, .14f), at);
            using var path = PolyPath(at); using var pen = new Pen(A(i < played ? ArtworkTheme.Mix(c, Color.White, .5f) : ArtworkTheme.Fade(Color.White, .4f)), 1.6f * _s); g.DrawPath(pen, path);
        }
    }

    (float X, float Y)[]? _rankCardAt;   // (where the menu open now has its card, for the checks)
    void PaintRankCard(Graphics g, (float X, float Y)[] at, Color c)
    {
        float s = _s; var box = RankBox(at); var c0 = Community; var now = RankNow; var me = c0.MyRank; var best = now is RankState.Placed or RankState.Placing ? me!.Best : null;
        Color tier = best is { Placed: true } ? RankColor(best.TierColor) : Color.FromArgb(255, 0x8C, 0x9A, 0xAD), dark = ArtworkTheme.Mix(c, Color.Black, .84f), soft = ArtworkTheme.Fade(Color.White, .62f);
        using (var path = PolyPath(Wider(at, 7 * s))) using (var b = new SolidBrush(A(Color.Black))) g.FillPath(b, path);
        using (var path = PolyPath(at))
        {
            using (var b = new LinearGradientBrush(new RectangleF(box.X, box.Y - 1, box.Width, box.Height + 2), A(ArtworkTheme.Mix(dark, tier, best is { Placed: true } ? .34f : .16f)), A(dark), LinearGradientMode.Vertical)) g.FillPath(b, path);
            var st = g.Save(); g.SetClip(path, CombineMode.Intersect); Hatch(g, box.X, box.Y, box.Width, box.Height, .04f, 5); g.Restore(st);
        }
        void Middle(string text, Font f, Color ink, float cx, float y, float h, float room)
        {
            float w = ArtworkTheme.TextWidth(g, text, f, 0, false);
            if (w > room) { f = FB(f.Size * Math.Max(.7f, room / w), true); text = NewsFit(g, text, f, room); w = ArtworkTheme.TextWidth(g, text, f, 0, false); }
            DrawName(g, text, f, ink, cx - w / 2, y, h);
        }
        void Heavy(string text, float cx, float cy, float px, Color ink, float room) { float w = NameWidth(text, px); if (w > room) px *= room / w; PaintName(g, text, cx, cy, px, ink, 0, Color.Transparent); }
        var (head, says) = RankSays();
        string games = best == null ? "" : N(best.Wins) + " \u2013 " + N(best.Losses);
        if (_playRows)
        {   // a band: the emblem, the tier with its fighter, the numbers at the right
            float z = box.Height - 22 * s, ex = box.X + 24 * s + z / 2, tx = ex + z / 2 + 18 * s, right = box.Right - 34 * s, mid = box.Y + box.Height / 2;
            PaintEmblem(g, best, ex, mid, z);
            if (best == null)
            {
                float room = right - tx; var hf = FB(20 * s, true);
                DrawName(g, NewsFit(g, head, hf, room), hf, Color.White, tx, box.Y + 14 * s, 26 * s);
                if (says != "") ArtworkTheme.DrawWrapped(g, says, FB(15 * s), A(soft), tx - 2 * s, box.Y + 45 * s, room, 44 * s);
                return;
            }
            string rating = RankRating(best); float rw = NameWidth(rating, 34 * s);
            PaintName(g, rating, right - rw / 2, mid - 13 * s, 34 * s, Color.White, 0, Color.Transparent);
            string line = games + (best.Placed && RankPlace != "\u2013" ? "   " + RankPlace : ""); var lf = FB(15 * s, true); float lw = ArtworkTheme.TextWidth(g, line, lf, 0, false);
            DrawName(g, line, lf, soft, right - lw, mid + 14 * s, 22 * s);
            float most = right - Math.Max(rw, lw) - 20 * s - tx; string name = RankTier(best); float px = Math.Min(30 * s, 30 * s * most / Math.Max(1, NameWidth(name, 30 * s)));
            PaintName(g, name, tx + NameWidth(name, px) / 2, mid - 13 * s, px, best.Placed ? tier : Color.White, 0, Color.Transparent);
            if (best.Placed) { DrawFighter(g, best.Fighter, tx, mid + 11 * s, 28 * s); var nf = FB(15 * s, true); DrawName(g, NewsFit(g, Fighters.Name(best.Fighter), nf, most - 34 * s), nf, Color.White, tx + 34 * s, mid + 14 * s, 22 * s); }
            else PaintPlacements(g, tx + 62 * s, mid + 24 * s, 17 * s, best.Games, me!.Placements, PillYellow);
            return;
        }
        float u = box.Height / 512, lean = (at[0].X - at[3].X) / box.Height;
        float Cx(float y) => (at[2].X + at[3].X) / 2 + lean * (at[2].Y - y);   // (the middle at a height: the card leans)
        float Y(float y) => box.Y + y * u; float wide = at[1].X - at[0].X - 44 * s, k = Math.Min(s, u);
        // the season, and the player's region once there is one
        string season = me?.Season is { Length: > 0 } named ? named : "Ranked";
        float band = Y(44); Poly(g, ArtworkTheme.Mix(c, Color.Black, .22f), at[0], at[1], (at[1].X - lean * (band - at[1].Y), band), (at[0].X - lean * (band - at[0].Y), band));
        string region = best is { Placed: true } ? RankRegion : "";
        { var f = FH(20 * k); float y = Y(22) - 13 * k, l = Cx(Y(22)) - wide / 2, rw = region == "" ? 0 : ArtworkTheme.TextWidth(g, region, FB(16 * k, true), 0, false);
          DrawName(g, NewsFit(g, season, f, wide - rw - 12 * k), f, Color.White, l, y, 26 * k); if (rw > 0) DrawName(g, region, FB(16 * k, true), Color.White, l + wide - rw, y, 26 * k); }
        PaintEmblem(g, best, Cx(Y(best == null ? 170 : 122)), Y(best == null ? 170 : 122), (best == null ? 150 : 126) * k);
        if (best == null)
        {
            Middle(head, FB(24 * k, true), Color.White, Cx(Y(284)), Y(284) - 16 * k, 32 * k, wide);
            if (now == RankState.None) PaintPlacements(g, Cx(Y(328)), Y(328), 22 * k, 0, me!.Placements, PillYellow);
            if (says != "")
            {
                var f = FB(17 * k); float y = Y(now == RankState.None ? 356 : 316), w = wide - 10 * s;
                foreach (string line in RankLines(g, says, f, w)) { Middle(line, f, soft, Cx(y), y, 24 * k, w); y += 25 * k; }
            }
            return;
        }
        Heavy(RankTier(best), Cx(Y(214)), Y(214), 38 * k, best.Placed ? ArtworkTheme.Mix(tier, Color.White, .12f) : Color.White, wide);
        // the rating, large; in the placement matches how far they are
        if (best.Placed) { Heavy(RankRating(best), Cx(Y(268)), Y(268), 56 * k, Color.White, wide); Middle(UiLocale.Text("Rating"), FB(15 * k, true), soft, Cx(Y(303)), Y(303) - 10 * k, 20 * k, wide); }
        else { PaintPlacements(g, Cx(Y(258)), Y(258), 25 * k, best.Games, me!.Placements, PillYellow); Middle(RankPlaced(me, best), FB(17 * k, true), Color.White, Cx(Y(295)), Y(295) - 12 * k, 24 * k, wide); }
        // three numbers beside each other
        float cell = wide / 3, cy = Y(346);
        (string Value, string Name)[] cells = [(games, UiLocale.Text("W / L")), (best.Games > 0 ? Math.Round(100.0 * best.Wins / Math.Max(1, best.Wins + best.Losses)) + "%" : "\u2013", UiLocale.Text("Win rate")),
            !best.Placed ? (RankRating(best), UiLocale.Text("Rating")) : RankPlace != "\u2013" ? (RankPlace, UiLocale.Text("Place")) : (N(best.Games), UiLocale.Text("Matches"))];   // (not on the board yet, or it did not answer: no place)
        using (var pen = new Pen(A(ArtworkTheme.Fade(Color.White, .16f)), Math.Max(1, 1.5f * s)))
        {
            g.DrawLine(pen, Cx(Y(320)) - wide / 2, Y(320), Cx(Y(320)) + wide / 2, Y(320)); g.DrawLine(pen, Cx(Y(392)) - wide / 2, Y(392), Cx(Y(392)) + wide / 2, Y(392));
        }
        for (int i = 0; i < 3; i++)
        {
            Heavy(cells[i].Value, Cx(cy) + (i - 1) * cell, cy, 23 * k, Color.White, cell - 12 * k);
            Middle(cells[i].Name, FB(13.5f * k, true), soft, Cx(Y(374)) + (i - 1) * cell, Y(374) - 9 * k, 18 * k, cell - 6 * k);
        }
        // the fighters, each with a rating of its own
        var rows = new[] { best }.Concat(me!.Fighters.Where(f => f != best && f.Games > 0)).Take(3).ToArray();
        for (int i = 0; i < rows.Length; i++)
        {
            float y = Y(403 + i * 34), h = 32 * u, l = Cx(y) - wide / 2, z = Math.Min(h, 30 * k); var f = FB(16.5f * k, true); var row = rows[i];
            string value = row.Placed ? RankRating(row) : Math.Min(row.Games, me.Placements) + " / " + me.Placements; float vw = ArtworkTheme.TextWidth(g, value, f, 0, false);
            DrawFighter(g, row.Fighter, l, y + (h - z) / 2, z);
            DrawName(g, value, f, row.Placed ? Color.White : soft, l + wide - vw, y, h);
            Color own = row.Placed ? RankColor(row.TierColor) : Color.FromArgb(255, 0x8C, 0x9A, 0xAD); float dx = l + wide - vw - 16 * k, dy = y + h / 2, r = 7 * k;
            Poly(g, own, (dx, dy - r), (dx + r, dy), (dx, dy + r), (dx - r, dy));
            DrawName(g, NewsFit(g, Fighters.Name(row.Fighter), f, dx - r - 10 * k - l - z - 9 * k), f, Color.White, l + z + 9 * k, y, h);
        }
    }

    // A sentence in lines no wider than w; a language without spaces is cut between its letters.
    List<string> RankLines(Graphics g, string text, Font f, float w)
    {
        var lines = new List<string>(); string line = "";
        foreach (string part in text.Contains(' ') ? text.Split(' ').Select((p, i) => i == 0 ? p : " " + p) : text.Select(ch => ch.ToString()))
        {
            if (line != "" && ArtworkTheme.TextWidth(g, line + part, f, 0, false) > w && !"\u3001\u3002\uFF0C".Contains(part)) { lines.Add(line); line = part.TrimStart(); }
            else line += part;
        }
        if (line != "") lines.Add(line);
        return lines;
    }
}
