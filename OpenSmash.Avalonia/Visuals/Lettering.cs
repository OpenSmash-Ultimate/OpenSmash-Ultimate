// How far apart the letters of the large names stand. The font's own widths are uneven at this size (the two f of "offline"
// touch, a and v stand far apart), so each pair is set by its shapes: the white between them is made alike, and they never
// come closer than a set distance.
using SkiaSharp;
using System.Drawing;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    const float LetterGap = 13.5f, LetterLeast = 10, LetterSpace = 38, LetterDeep = 16;   // (at 100 pixels: between two straight stems, at the closest, a space, how deep a hollow counts)
    const int LetterBands = 32;   // (from above the capitals to below the line, each 4 high)
    sealed record Letter(float L, float R, float Wide, float[] Left, float[] Right);
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Letter> Letters = new();

    // A letter's ink: its ends, and how far each band of it stays back from them. Skia measures on every system, so that a name is as wide on each.
    Letter LetterOf(string c, Font? f = null) => Letters.GetOrAdd(OpenSmash.Launcher.UiLocale.Language + c, _ =>
    {
        using var paint = (f ?? FH(100)).Paint(Color.White); using var path = paint.Outline(c, 0, 0);
        var box = path.TightBounds; var (l, r) = (new float[LetterBands], new float[LetterBands]);
        Array.Fill(l, float.MaxValue); Array.Fill(r, float.MinValue);
        using var along = new SKPathMeasure(path);
        do for (float d = 0; d < along.Length; d += 1)
        {
            var p = along.GetPosition(d); int band = Math.Clamp((int)((p.Y + 96) / 4), 0, LetterBands - 1);
            l[band] = Math.Min(l[band], p.X); r[band] = Math.Max(r[band], p.X);
        }
        while (along.NextContour());
        return new(box.Left, box.Right, paint.Wide(c), l.Select(x => Math.Min(LetterDeep, x == float.MaxValue ? LetterDeep : x - box.Left)).ToArray(), r.Select(x => Math.Min(LetterDeep, x == float.MinValue ? LetterDeep : box.Right - x)).ToArray());
    });

    // Measuring one takes a millisecond or two, and a menu that opens has many new ones: they are measured beside the window's own thread
    // as the launcher starts, so that nothing waits for them.
    void LettersEarly()
    {
        var f = FH(100);
        Task.Run(() => { foreach (char c in "aeiorntslduhVPMcpgmyfkwbvxjqzABCDEFGHIJKLNOQRSTUWXYZ0123456789.,:'&+-/()") LetterOf(c.ToString(), f); });
    }

    // Where each letter of a name goes, its first one's ink at 0, and where the last one's ends.
    (List<(string Letter, float X)> At, float W) Spaced(string text, float apart = 0)
    {
        var at = new List<(string, float)>(); float x = 0, end = 0; Letter? last = null; bool space = false;
        for (var e = System.Globalization.StringInfo.GetTextElementEnumerator(Faces.Stops(text)); e.MoveNext();)
        {
            string c = e.GetTextElement();
            if (c.Trim() == "") { if (last != null) { if (space) x += LetterSpace; space = true; } continue; }
            var it = LetterOf(c);
            if (last == null) x = -it.L;
            else if (space) x += last.R + LetterSpace + apart - it.L;
            else if (Wide(at[^1].Item1) || Wide(c)) x += last.Wide + apart;   // (Chinese, Japanese and Korean signs keep their squares)
            else
            {
                // (from the top of the small letters to the line, or of the capitals where both are tall)
                float hollow = 0; int n = 0; const int top = 10, low = 24;
                for (int i = top; i < low; i++, n++) hollow += last.Right[i] + it.Left[i];
                float gap = LetterGap - .5f * hollow / n, near = Enumerable.Range(0, LetterBands).Min(i => last.Right[i] >= LetterDeep || it.Left[i] >= LetterDeep ? 99 : last.Right[i] + it.Left[i]);
                x += last.R + Math.Max(gap, LetterLeast - near) + apart - it.L;
            }
            at.Add((c, x)); end = x + it.R; last = it; space = false;
        }
        return (at, end);
        static bool Wide(string c) => c[0] >= 0x1100 && c[0] != '\u2026' && !(c[0] is >= '\u2000' and < '\u2100');
    }
    (GraphicsPath Path, float W) SpacedName(string text, float apart = 0)
    {
        var f = FH(100); var p = new GraphicsPath(); var (at, w) = Spaced(text, apart);
        foreach (var (c, x) in at) p.AddString(c, f.FontFamily, (int)f.Style, 100, new PointF(x, 0), ArtworkTheme.Typo);
        return (p, w);
    }
}
