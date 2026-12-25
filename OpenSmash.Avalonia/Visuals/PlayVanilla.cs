// Vanilla's menu, after the game's Smash menu: a tilted tile over a row of dark ones, the picture at the right.
using System.Drawing;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    static MenuLook VanillaLook => new(n =>
    {
        const float gap = 14;
        var tiles = new List<(float X, float Y)[]> { new[] { (167f, 72f), (842, 142), (836, 352), (130, 312) } };
        if (n == 3) { tiles.Add([(126, 334), (596, 361), (544, 556), (98, 548)]); tiles.Add([(620, 362), (834, 374), (834, 561), (568, 557)]); }
        else tiles.AddRange(TileRow(Math.Max(1, n - 1), 126, 834, (334, 374), (548, 560), 28, gap).Take(n - 1));
        return tiles;
    }, Mark("vanilla")[0][0][1], (84, 240), Mark("vanilla")[0][1][3], (890, 372), 1, new(870, 0, 410, 456), .59f, new(66, 568, 712, 60));
}
