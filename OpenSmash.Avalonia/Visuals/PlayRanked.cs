// Ranked's menu, after the game's Vault: a sheet of colour with round lower corners, the launcher's logo at its left, and tiles of
// different sizes that follow the sheet's corners. The sheet is the opening in the handle of a very large trophy, Ranked's mark.
using System.Drawing;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    // As RankedMenu() (ArenaArtwork.cs) last filled the menu: it has a line to say, its first tile is a job's progress.
    // It is installed: Play and the player's rank beside it (RankCard.cs).
    bool _rankedSays, _rankedJob, _rankedHome;

    const float HandleL = 34.6f, HandleR = 42.8f, HandleTop = 9, HandleLow = 19;   // (the opening in the right handle)
    static (float X, float Y)[] Trophy()
    {
        (float X, float Y)[] right = [(35, 2), (35, 5.4f), (46.8f, 5.4f), .. Rounded([(46.8f, 14), (46.8f, 23), (33.6f, 23)], 0, 8.5f, 0).Skip(1), (30.5f, 27.5f), (26.8f, 30), (26.8f, 37), (34.5f, 40.5f), (34.5f, 46)];
        return [.. right, .. right.Reverse().Select(p => (48 - p.X, p.Y))];
    }
    static (float X, float Y)[] TrophyHandle(int side) =>
        Rounded([(HandleL, HandleTop), (HandleR, HandleTop), (HandleR, HandleLow), (HandleL, HandleLow)], .5f, .5f, 1.4f, 1.4f).Select(p => (side > 0 ? p.X : 48 - p.X, p.Y)).ToArray();

    MenuLook RankedLook
    {
        get
        {
            if (_rankedHome) return RankedHomeLook;
            const float sheet = 262, l = sheet + 40, r = 1240, t = 74, gap = 18, turn = 134;   // (40 inside the sheet's own corners, so that both curve alike)
            float low = _rankedSays ? 500 : 576, mid = t + (low - t) * .52f;
            var strip = new RectangleF(l + 24, 520, r - l - 24, 60);
            return new(n =>
            {
                (float X, float Y)[] Tile(float x0, float y0, float x1, float y1) =>
                    Rounded([(x0, y0), (x1, y0), (x1, y1), (x0, y1)], x0 == l && y0 == t ? turn : 0, x1 == r && y0 == t ? turn : 0, x1 == r && y1 == low ? turn : 0, x0 == l && y1 == low ? turn : 0);
                List<(float X, float Y)[]> Row(float y0, float y1, params float[] shares)
                {
                    var row = new List<(float X, float Y)[]>();
                    float room = r - l - gap * (shares.Length - 1), x = l;
                    for (int i = 0; i < shares.Length; i++) { float x1 = i == shares.Length - 1 ? r : x + room * shares[i]; row.Add(Tile(x, y0, x1, y1)); x = x1 + gap; }
                    return row;
                }
                if (_rankedJob) return n == 2 ? [Tile(l, t, r, mid), Tile(l, mid + gap, r, low)] : [Tile(l, t, r, mid), .. Row(mid + gap, low, .38f, .62f)];
                return n switch
                {
                    1 => Row(t, low, 1), 2 => Row(t, low, .56f, .44f),
                    3 => [.. Row(t, mid, .58f, .42f), .. Row(mid + gap, low, 1)],
                    4 => [.. Row(t, mid, .58f, .42f), .. Row(mid + gap, low, .44f, .56f)],
                    _ => [.. Row(t, mid, .58f, .42f), .. Row(mid + gap, low, [.. Enumerable.Repeat(1f / (n - 2), n - 2)])],
                };
            }, (HandleL, HandleLow), (sheet, 616), (HandleR, HandleLow), (1280, 616), -1, new(0, 0, 450, 616), .3f, strip, Shade: .2f, Big: .47f, Above: 2.7f, Paper: new(1040, 380, 240, 236));   // (Paper: outside the sheet's lower right corner)
        }
    }
}
