// Where an arrow, or a controller's stick or D-pad, goes from what is selected: always to something that lies on that side.
// Judged by the outlines as they are drawn, not by their middles: in rows of different widths the middle of the tile
// above can lie further right than that of the tile below it, and Right went up.
using Avalonia.Input;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    // The move just made, for the way back: up from the second tile of a row and down again is the second tile.
    (string From, string To, Key Way) _lastMove;
    static Key Opposite(Key key) => key switch { Key.Left => Key.Right, Key.Right => Key.Left, Key.Up => Key.Down, _ => Key.Up };

    // Straight back to where one came from, whatever lies nearer: one press the wrong way costs one press.
    string? WayBack(string id, Key key, Func<string, bool> there) => _lastMove.To == id && _lastMove.Way == Opposite(key) && there(_lastMove.From) ? _lastMove.From : null;

    // The neighbour of `id` that way, or null where nothing lies there.
    string? Neighbour(IReadOnlyList<(string Id, (float X, float Y)[] At)> spots, string id, Key key)
    {
        var from = spots.FirstOrDefault(p => p.Id == id).At;
        if (from == null) return null;
        // (every way is judged as Right: Up and Down with x and y exchanged, Left and Up mirrored)
        bool upright = key is Key.Up or Key.Down, mirrored = key is Key.Left or Key.Up;
        (float X, float Y)[] Turned((float X, float Y)[] at) => at.Select(p => upright ? (X: p.Y, Y: p.X) : p).Select(p => mirrored ? (-p.X, p.Y) : p).ToArray();
        var me = Turned(from); float top = me.Min(p => p.Y), bottom = me.Max(p => p.Y);
        var found = new List<(string Id, float Gap, float Beside, float Off)>();
        foreach (var (other, shape) in spots)
        {
            if (other == id) continue;
            var it = Turned(shape); float t = it.Min(p => p.Y), b = it.Max(p => p.Y), beside = Math.Min(bottom, b) - Math.Max(top, t);
            // (a corner that reaches past the other's edge does not put a tile beside it)
            if (beside < .12f * Math.Min(bottom - top, b - t)) continue;
            float at = (Math.Max(top, t) + Math.Min(bottom, b)) / 2, gap = Across(it, at).L - Across(me, at).R;
            if (gap < -12 * _s) continue;
            found.Add((other, gap, beside, Math.Abs((t + b) / 2 - (top + bottom) / 2)));
        }
        if (found.Count == 0) return null;
        // (only the nearest row or column counts; the way back too stays in it, or what lies between is never reached)
        float near = found.Min(f => f.Gap) + 24 * _s; found.RemoveAll(f => f.Gap > near);
        if (_lastMove.To == id && _lastMove.Way == Opposite(key) && found.Exists(f => f.Id == _lastMove.From)) return _lastMove.From;
        return found.OrderByDescending(f => MathF.Round(f.Beside / (8 * _s))).ThenBy(f => f.Off).First().Id;
    }
}
