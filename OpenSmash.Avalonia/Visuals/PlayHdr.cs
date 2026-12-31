// HDR's menu, after the game's Spirits: one tall tile that curves along the picture, the others to its right with one curve
// down their right ends, all sloped the same way.
using System.Drawing;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    // The picture's side is an arc round (HdrDiscX, HdrDiscY), the main tile's an arc round the same point.
    const float HdrDiscX = -300, HdrDiscY = 130, HdrDiscR = 650, HdrBoltX1 = 36, HdrBoltY1 = 24.17f, HdrBoltX2 = 28.9f, HdrBoltY2 = 32.23f;
    static float HdrSide(float y, float away) => HdrDiscX + MathF.Sqrt((HdrDiscR + away) * (HdrDiscR + away) - (y - HdrDiscY) * (y - HdrDiscY));
    // The bolt behind the menu: the mark with its long lower side bent into that arc.
    static (float X, float Y)[] HdrBolt()
    {
        // (from the page back to the mark: the turn that MenuMark makes of the look's two points, undone)
        float x0 = HdrSide(0, 0), px = HdrSide(616, 0) - x0, py = 616, mx = HdrBoltX2 - HdrBoltX1, my = HdrBoltY2 - HdrBoltY1, all = px * px + py * py;
        (float X, float Y) Back(float x, float y) { float dx = x - x0, u = (dx * px + y * py) / all, v = (y * px - dx * py) / all; return (HdrBoltX1 + u * mx - v * my, HdrBoltY1 + u * my + v * mx); }
        return [(30, 0), (7, 27), (20.5f, 27), (15, 48), .. Enumerable.Range(0, 33).Select(i => 616 - 19.25f * i).Select(y => Back(HdrSide(y, 0), y)), (41, 18.5f), (27.5f, 18.5f)];
    }
    static MenuLook HdrLook => new(n =>
    {
        // the main tile; the others keep to its right side and to the slope of its top
        const float slope = -.063f, apart = 36, between = 26, top = 74, bottom = 492;
        const float away = 40, y0 = 150, y1 = 564;
        var tiles = new List<(float X, float Y)[]> { new[] { (772f, 124f), (690, 536) }.Concat(Enumerable.Range(0, 25).Select(i => y1 + (y0 - y1) * i / 24).Select(y => (HdrSide(y, away), y))).ToArray() };
        tiles[0] = [tiles[0][^1], .. tiles[0][..^1]];   // (from its upper left corner on)
        float Left(float y) => 772 + apart - .2f * (y - 124);
        float Right(float y) => 1216 - 900 + MathF.Sqrt(900 * 900 - (y - 190) * (y - 190));
        (float X, float Y)[] Tile(float y, float h, float from = 0, float to = 1, float cut = 0)
        {   // (y is where its left side starts; from..to is its part of the row)
            (float X, float Y) At(float yy, float part, float off) { float l = Left(yy), r = Right(yy), x = l + (r - l) * part + off; return (x, yy + slope * (x - l)); }
            if (to < 1) return [At(y, from, cut), At(y, to, -cut), At(y + h, to, -cut), At(y + h, from, cut)];
            return [At(y, from, cut), .. Enumerable.Range(0, 13).Select(i => At(y + h * i / 12, 1, 0)), At(y + h, from, cut)];
        }
        if (n == 2) tiles.Add(Tile(top, bottom - top));
        if (n < 3) return tiles;
        float low = 126, high = bottom - top - between - low;
        tiles.Add(Tile(top, high));
        for (int i = 0; i < n - 2; i++) tiles.Add(Tile(bottom - low, low, i / (n - 2f), (i + 1) / (n - 2f), i == 0 ? 0 : 13));
        return tiles;
    }, (HdrBoltX1, HdrBoltY1), (HdrSide(0, 0), 0), (HdrBoltX2, HdrBoltY2), (HdrSide(616, 0), 616), 0, new(0, 0, 392, 616), .33f, new(728, 522, 488, 60), Shade: .3f, Lit: Color.FromArgb(255, 92, 190, 32), Pattern: "hdr", Dark: .73f, Big: .58f, Behind: "hdr:page", Sloped: true);
}
