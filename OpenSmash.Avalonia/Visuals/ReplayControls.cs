// What stands over and under a recorded match. Over it, as in a battle of the game: each player's damage, tag and stocks and
// the time, on Training's grid. Under it the controls, as rows of Settings (SettingsMenu.cs). The match is ReplayArtwork.cs.
using System.Drawing;
using System.Globalization;
using OpenSmash.Core.Arena;
using OpenSmash.Launcher;
namespace OpenSmash.Visuals;

public sealed partial class ClassicSurface
{
    // ---- as in a battle
    // Training's grid: a line every ten units, the middle red and every fifty blue. It moves with the camera.
    void PaintReplayGrid(Graphics g, int W, float top, float bottom, float k, float left, float ground)
    {
        float s = _s; const float step = 10;
        void Lines(float from, float to, float zero, bool across)
        {
            for (int i = (int)MathF.Ceiling((from - zero) / k / step); zero + i * step * k <= to; i++)
            {
                int unit = (int)(i * step); float at = MathF.Round(zero + unit * k), wide = Math.Max(1, s);
                Color ink = unit == 0 ? Color.FromArgb(84, 232, 74, 84) : unit % 50 == 0 ? Color.FromArgb(70, 96, 122, 214) : Color.FromArgb(30, 70, 74, 84);
                using var b = new SolidBrush(A(ink)); if (across) g.FillRectangle(b, 0, at, W, wide); else g.FillRectangle(b, at, top, wide, bottom - top);
            }
        }
        Lines(0, W, left, false); Lines(top, bottom, ground, true);
    }

    // Behind the stage: a clear day, lighter towards the horizon, and clouds that go by slower than the camera as they are far away.
    static readonly (float X, float Y, float Size, int Shape)[] Clouds = [(-150, 74, 1.5f, 0), (-62, 98, .9f, 1), (24, 66, 1.2f, 2), (108, 92, 1.6f, 1), (190, 58, 1.1f, 0), (-226, 48, 1, 2)];
    void PaintReplaySky(Graphics g, int W, int H, float left, float ground, float k)
    {
        using (var sky = new SkiaSharp.SKPaint())
        {
            using var shade = SkiaSharp.SKShader.CreateLinearGradient(new(0, 0), new(0, H), [new(58, 124, 206), new(132, 188, 236), new(214, 234, 246), new(188, 212, 228)], [0, .42f, .74f, 1], SkiaSharp.SKShaderTileMode.Clamp);
            sky.Shader = shade; sky.Color = SkiaSharp.SKColors.White.WithAlpha((byte)(255 * _alpha)); g.Canvas.DrawRect(0, 0, W, H, sky);
        }
        float far = .35f, z = H / 130f * .75f + k * .25f, mx = W / 2f + (left - W / 2f) * far, my = H * .62f + (ground - H * .62f) * far;
        foreach (var (x, y, size, shape) in Clouds)
        {
            float cx = mx + x * z, cy = my - y * z, u = size * z; if (cx + 40 * u < 0 || cx - 40 * u > W) continue;
            foreach (var (dx, dy, rx, ry) in shape == 0 ? new[] { (-16f, 0f, 14f, 4f), (0f, -3f, 15f, 7f), (15f, 0f, 16f, 4.5f) } : shape == 1 ? [(-9f, 0f, 14f, 4f), (7f, -2f, 13f, 6f)] : [(-20f, 1f, 13f, 3f), (-5f, -2f, 14f, 6f), (10f, -1f, 12f, 5f), (23f, 1f, 11f, 3f)])
            { using var b = new SolidBrush(A(Color.FromArgb(92, 255, 255, 255))); g.FillEllipse(b, cx + (dx - rx) * u, cy + (dy - ry) * u, 2 * rx * u, 2 * ry * u); }
        }
    }

    // Where a hit lands, as large as it was hard: a flash, a ring and sparks, for a quarter of a second of the match.
    void PaintReplayStruck(Graphics g, ReplayFile r, float at, Func<float, float, PointF> on, float k)
    {
        const float lasts = 15;
        foreach (var (from, player, damage) in _replayStats!.Struck)
        {
            float t = (at - from) / lasts; if (t < 0) break; if (t >= 1 || r.Frames[from].Of(player) is not { } b) continue;
            // (in the middle of the body, on the side the blow came from where that is recorded)
            float x = b.X, y = b.Y + 7; if (b.Hurts.Length > 0) y = b.Hurts.Average(h => (h.Y + h.Y2) / 2);
            for (int p = 0; p < r.Players.Count; p++)
                if (p != player && r.Frames[Math.Max(0, from - 1)].Of(p) is { Hits.Length: > 0 } by) { var h = by.Hits.MinBy(h => Math.Abs(h.X - x) + Math.Abs(h.Y - y)); if (Math.Abs(h.X - x) + Math.Abs(h.Y - y) < 24) (x, y) = ((x + h.X) / 2, (y + h.Y) / 2); }
            var m = on(x, y); float hard = Math.Clamp(damage / 14, .35f, 1.6f), u = k * (4 + 5 * hard), grown = ArtworkTheme.Ease(Math.Min(1, t * 2.2f)), fade = 1 - t * t; int seed = from * 7 + player;
            if (t < .5f) { float z = u * (.55f + .5f * grown) * (1 - t); foreach (var (size, ink) in new[] { (1f, Color.FromArgb(150, 255, 168, 40)), (.72f, Color.FromArgb(230, 255, 232, 120)), (.42f, Color.White) }) Star(m, z * size, ArtworkTheme.Fade(ink, ink.A / 255f * (1 - 2 * t))); }
            using (var pen = new Pen(A(ArtworkTheme.Fade(Color.White, .7f * fade)), Math.Max(1, u * .11f * (1 - t)))) { float z = u * (.4f + 1.1f * grown); g.DrawEllipse(pen, m.X - z, m.Y - z, 2 * z, 2 * z); }
            int sparks = 5 + (int)(5 * hard);
            for (int i = 0; i < sparks; i++)
            {
                float a = seed * 1.7f + i * MathF.Tau / sparks + .4f * MathF.Sin(seed + i * 5), out0 = u * (.5f + (1.5f + .5f * MathF.Sin(seed * 3 + i * 2.3f)) * grown), len = u * .5f * (1 - t), half = u * .07f * (1 - t); float cx = MathF.Cos(a), sy = MathF.Sin(a);
                Poly(g, ArtworkTheme.Fade(i % 2 == 0 ? Color.FromArgb(255, 255, 214, 72) : Color.White, .95f * fade), (m.X + cx * out0 - sy * half, m.Y + sy * out0 + cx * half), (m.X + cx * (out0 + len), m.Y + sy * (out0 + len)), (m.X + cx * out0 + sy * half, m.Y + sy * out0 - cx * half));
            }
            void Star(PointF c, float z, Color ink)
            {
                var points = new PointF[16]; for (int i = 0; i < 16; i++) { float a = seed + i * MathF.Tau / 16, far = i % 2 == 0 ? z * (i % 4 == 0 ? 1.25f : .95f) : z * .5f; points[i] = new(c.X + far * MathF.Cos(a), c.Y + far * MathF.Sin(a)); }
                using var b = new SolidBrush(A(ink)); g.FillPolygon(b, points);
            }
        }
    }

    // Who it is, over their head as the game has it: P1 with a small arrow. Out of the window, a bubble at its edge with the fighter's icon.
    void PaintReplayTag(Graphics g, ReplayFile r, int player, Color side, PointF head, float seen, float top, float bottom)
    {
        float s = _s, low = head.Y - 6 * s; Color ink = ArtworkTheme.Mix(side, Color.White, .12f);
        if (head.X > 0 && head.X < seen && low > top + 40 * s && head.Y < bottom)
        {
            Poly(g, Color.Black, (head.X - 10 * s, low - 11.5f * s), (head.X + 10 * s, low - 11.5f * s), (head.X, low + 2 * s)); Poly(g, ink, (head.X - 6 * s, low - 9 * s), (head.X + 6 * s, low - 9 * s), (head.X, low - 1.5f * s));
            PaintName(g, r.Players[player].Computer ? "CPU" : "P" + (player + 1), head.X, low - 22 * s, 21 * s, ink, 1, Color.Transparent); return;
        }
        float icon = 40 * s, x = Math.Clamp(head.X, icon, seen - icon), y = Math.Clamp(low, top + 50 * s + icon, bottom - icon), dx = head.X - x, dy = low - y, far = MathF.Max(1, MathF.Sqrt(dx * dx + dy * dy)); (dx, dy) = (dx / far, dy / far);
        void Bubble(float z, Color c)
        {
            float tip = z + 9 * s; Poly(g, c, (x + dx * tip, y + dy * tip), (x + dx * z * .7f - dy * z * .5f, y + dy * z * .7f + dx * z * .5f), (x + dx * z * .7f + dy * z * .5f, y + dy * z * .7f - dx * z * .5f));
            using var b = new SolidBrush(A(c)); g.FillEllipse(b, x - z, y - z, 2 * z, 2 * z);
        }
        Bubble(icon * .74f, Color.Black); Bubble(icon * .68f, ink); using (var b = new SolidBrush(A(Color.White))) g.FillEllipse(b, x - icon * .57f, y - icon * .57f, icon * 1.14f, icon * 1.14f);
        DrawFighter(g, FighterOf(r.Players[player]), x - icon * .42f, y - icon * .42f, icon * .84f);
    }

    // White, then yellow, orange, red and a dark red, as the game's.
    static readonly (float At, Color Ink)[] PercentInks = [(0, Color.White), (15, Color.FromArgb(255, 255, 246, 214)), (35, Color.FromArgb(255, 255, 206, 66)), (57, Color.FromArgb(255, 255, 134, 8)), (80, Color.FromArgb(255, 244, 72, 24)), (105, Color.FromArgb(255, 222, 28, 36)), (150, Color.FromArgb(255, 156, 14, 34))];
    static Color PercentInk(float damage)
    {
        int i = Array.FindIndex(PercentInks, p => p.At > damage); if (i < 0) return PercentInks[^1].Ink;
        var (a, b) = (PercentInks[Math.Max(0, i - 1)], PercentInks[i]); return Mixed(a.Ink, b.Ink, (damage - a.At) / Math.Max(1, b.At - a.At));
    }

    static Color Mixed(Color a, Color b, float t) => Color.FromArgb(255, (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));

    // Each player's damage along the bottom: the fighter on a tilted square of the player's colour, the percent, a line with the
    // name under it, the stocks that are left.
    void PaintReplayMeters(Graphics g, ReplayFile r, int at, float W, float bottom)
    {
        int n = r.Players.Count; if (n == 0) return;
        float s = _s * .8f, wide = 236 * s, gap = Math.Min(130 * s, (W - 40 * s - n * wide) / Math.Max(1, n)), z = 78 * s; if (gap < 10 * s) { s *= (W - 40 * s) / n / (wide + 10 * s); wide = 236 * s; gap = 10 * s; z = 78 * s; }
        float x = (W - n * wide - (n - 1) * gap) / 2, y = bottom - 122 * s;
        for (int p = 0; p < n; p++, x += wide + gap)
        {
            var (damage, stocks) = _replayTold[p][at]; Color side = Sides[p % 4]; bool gone = stocks == 0; float cx = x + 50 * s, cy = y + 50 * s, line = y + 74 * s, from = x + 62 * s, end = x + wide;
            // the strip with the name, and the line over it
            using (var b = new SolidBrush(A(ReplayStrip))) g.FillRectangle(b, from, line, end - from, 22 * s);
            using (var b = new SolidBrush(A(gone ? LostGrey : side))) g.FillRectangle(b, from, line - 3 * s, end - from, 3 * s);
            // the fighter
            var st = g.Save(); g.TranslateTransform(cx, cy); g.RotateTransform(-21); float half = z / 2;
            using (var b = new SolidBrush(A(Color.FromArgb(70, 0, 0, 0)))) g.FillRectangle(b, -half + 2 * s, -half + 3 * s, z, z);
            using (var b = new SolidBrush(A(gone ? LostGrey : side))) g.FillRectangle(b, -half, -half, z, z);
            Poly(g, ArtworkTheme.Fade(Color.White, .16f), (-half, -half), (half, -half), (-half, half));
            g.Restore(st); DrawFighter(g, FighterOf(r.Players[p]), cx - 33 * s, cy - 34 * s, 66 * s);
            var named = r.Players[p]; string name = named.Name == "" || named.Computer ? FighterCalled(named).ToUpperInvariant() : named.Name; var nf = FB(14.5f * s, true); float left = x + 100 * s, room = end - left - 6 * s;
            name = NewsFit(g, name, nf, room); DrawName(g, name, nf, Color.White, left + (room - ArtworkTheme.TextWidth(g, name, nf, 0, false)) / 2, line, 22 * s);
            // the percent; a hit throws it about for a moment
            if (!gone)
            {
                string whole = ((int)damage).ToString(CultureInfo.InvariantCulture), rest = "." + (int)(damage * 10 % 10) + "%"; float big = (damage < 100 ? 54 : 48) * s, small = 23 * s, ww = NameWidth(whole, big), rw = NameWidth(rest, small); int hit = 0;
                for (int back = 1; back <= 14 && at - back >= 0; back++) if (_replayTold[p][at - back].Damage < damage - .05f) { hit = 15 - back; break; }
                float jolt = _calm ? 0 : hit / 14f * 5 * s, a = at * 2.4f; var kept = g.Save(); g.TranslateTransform(end - 4 * s - rw + jolt * MathF.Cos(a), y + 68 * s + jolt * MathF.Sin(a * 1.7f)); g.MultiplyTransform(new Matrix(1, 0, -.12f, 1, 0, 0));
                Color ink = PercentInk(damage); PaintName(g, rest, rw / 2 - 1 * s, -small * .4f, small, ink, 1.0f, Color.Transparent); PaintName(g, whole, -ww / 2 - 5 * s, -big * .39f, big, ink, 1, Color.Transparent); g.Restore(kept);
            }
            // the stocks; on time what they have scored
            float sy = line + 25 * s, sz = 20 * s; if (!r.Timed && stocks > 0) using (var b = new SolidBrush(A(Color.FromArgb(110, 14, 12, 16)))) g.FillRectangle(b, left - 5 * s, sy - 1 * s, stocks > 5 ? 58 * s : stocks * 23 * s + 7 * s, sz + 2 * s);   // (a white icon on a light ground)
            if (!r.Timed) { if (stocks > 5) { DrawFighter(g, FighterOf(named), left, sy, sz); PaintName(g, "x" + stocks, left + sz + 20 * s, sy + sz / 2, 15 * s, Color.White, 1, Color.Transparent); } else for (int i = 0; i < stocks; i++) DrawFighter(g, FighterOf(named), left + i * 23 * s, sy, sz); }
            else if (n == 2) { string ko = _replayStats!.Knockouts.Count(o => o.Player != p && o.At <= at) + "  KO"; PaintName(g, ko, left + NameWidth(ko, 15 * s) / 2, sy + sz / 2, 15 * s, Color.White, 1, Color.Transparent); }
            // (standing still, with the hitboxes: what they are doing, and how many frames into it)
            if (!_replayBoxes || r.Frames[at].Of(p) is not { Out: false } body || _replayPlays || ReplayNames.Move(body.Motion) is not { } move) continue;
            var mf = FB(13.5f * s, true); string says = NewsFit(g, UiLocale.Text(move) + "  " + ((int)body.MotionFrame + 1), mf, wide - 24 * s); float tw = ArtworkTheme.TextWidth(g, says, mf, 0) + 20 * s, ty = y - 26 * s;
            using (var b = new SolidBrush(A(ReplayStrip))) g.FillRectangle(b, x + 24 * s, ty, tw, 22 * s); using (var b = new SolidBrush(A(side))) g.FillRectangle(b, x + 24 * s, ty, 4 * s, 22 * s);
            DrawName(g, says, mf, Color.White, x + 36 * s, ty, 22 * s);
        }
    }

    // The time at the top right in the game's figures, each in a place of its own so that they stand still.
    void PaintReplayTimer(Graphics g, ReplayFile r, int at, float W, float top)
    {
        float s = _s, x = W - 22 * s, y = top + 26 * s, wide = NameWidth("0", 100) / 100;
        void Figures(string text, float px)
        {
            for (int i = text.Length - 1; i >= 0; i--) { float w = (char.IsDigit(text[i]) ? wide : .34f) * px; PaintName(g, text[i].ToString(), x - w / 2, y + (px < 24 * s ? 5 * s : 0), px, Color.White, 1, Color.Transparent); x -= w; }
        }
        Figures($".{at % 60 * 100 / 60:00}", 17 * s); Figures(ReplayLength(at), 31 * s);
        string under = _replayMaking ? UiLocale.Text("Getting the fighters ready") : !_replayPlays ? UiLocale.Text("Frame") + " " + (at + 1) : ""; if (under == "") return;
        var f = FB(13.5f * s, true); float room = ArtworkTheme.TextWidth(g, under, f, 0) + 18 * s;
        using (var b = new SolidBrush(A(ReplayStrip))) g.FillRectangle(b, W - 18 * s - room, top + 47 * s, room, 20 * s); ArtworkTheme.Label(g, under, f, A(Color.White), 0, top + 47 * s, 20 * s, 0, StringAlignment.Far, W - 27 * s);
    }
    static readonly Color ReplayStrip = Color.FromArgb(178, 14, 12, 16);
    void PaintReplayWhere(Graphics g, ReplayFile r, float W, float top)
    {
        ReplayCorner(g, top); float s = _s, x = CornerWidth("Replay", true) + 8 * s, room = W - 150 * s - x; if (room < 110 * s) return;
        var f = FB(14.5f * s, true); string where = NewsFit(g, Joined(ReplayNames.Stage(r.Stage), ReplayDay(r.When.Date), ReplayTime(r.When)), f, room - 26 * s); float w = ArtworkTheme.TextWidth(g, where, f, 0) + 28 * s, y = top + 9 * s, h = 28 * s, cut = h * 14 / 46;
        Poly(g, ReplayStrip, (x, y), (x + w, y), (x + w - cut, y + h), (x - cut, y + h)); ArtworkTheme.Label(g, where, f, A(Color.White), x + 9 * s, y, h);
    }

    // ---- the controls
    // While a match plays and nobody touches anything, all but the match and the header goes: the help bar and the controls.
    // Moving the mouse, a key or a button brings them back.
    float _replayBare; const double ReplayStays = 2.2;
    float ReplayBare()
    {
        bool away = _reader == null && ReplayReady && _replayPlays && !HasPrompt && _pressed == "" && Now - _inputAt > ReplayStays && Now - _replayFrom > 2 * ReplayStays && !(_hover.StartsWith("replay:") && _hover != "replay:field" && !_keys);
        return _replayBare = Glide("replay:bare", away ? 1 : 0, 14);
    }
    // What goes with them, `by` units up or down; not painted, nor to be pressed, once it is gone.
    void ReplayAway(Graphics g, float by, Action paint)
    {
        float bare = _view == "replay" && _replay != null ? _replayBare : 0; if (bare >= 1) return;
        if (bare <= 0) { paint(); return; }
        var st = g.Save(); g.TranslateTransform(0, MathF.Round(by * _s * bare)); paint(); g.Restore(st);
    }

    // What the last press did, large over the match for a moment.
    double _replayPressedAt = -9;
    void PaintReplayPressed(Graphics g, float seen, float top, int H)
    {
        float t = (float)(Now - _replayPressedAt) / .5f; if (t is < 0 or >= 1) return;
        KeepsMoving(); float z = 92 * _s * (_calm ? 1 : .85f + .25f * ArtworkTheme.Ease(t)), cx = seen / 2, cy = top + (H - top) * .42f, fade = 1 - t * t;
        using (var b = new SolidBrush(A(ArtworkTheme.Fade(ReplayStrip, .8f * fade)))) g.FillEllipse(b, cx - z / 2, cy - z / 2, z, z);
        DrawMarkIn(g, _replayPlays ? "play" : "pause", cx - z * .24f, cy - z * .24f, z * .48f, A(ArtworkTheme.Fade(Color.White, fade)));
    }

    // One row of Settings: on its dark end the buttons and the time, on its pale one the match as a level, the speed and two switches.
    void PaintReplayPanel(Graphics g, ReplayFile r, int at, int W, float y)
    {
        float s = _s, x = 24 * s, w = W - 48 * s, h = 44 * s, z = 36 * s, bx = x + 8 * s; int n = r.Frames.Count; bool slim = _replaySlim = W < 900 * s, over = !_replayPlays && at >= n - 1;
        string time = ReplayLength(at) + (slim ? "" : " / " + ReplayLength(n)); float told = (slim ? 52 : 108) * s, split = x + 8 * s + (slim ? 3 : 5) * z + 10 * s + told + 18 * s;
        AddHit("replay:bar", x, y, w, h); OptRow(g, x, y, w, h, split, "", [], 1, false, 1);
        string tip = "", tipKey = ""; float tipAt = 0;
        void Button(string id, string mark, string what, float size, string key)
        {
            Says(id, what); if (_hover == id && !_keys) (tip, tipKey, tipAt) = (UiLocale.Text(what), key, bx + z / 2); AddHit(id, bx, y, z, h); float hv = ArtworkTheme.Ease(Hov(id, _hover == id)); size *= Down(id) ? .9f : 1;
            DrawMarkIn(g, mark, bx + (z - size) / 2, y + (h - size) / 2, size, ArtworkTheme.Mix(Color.White, PillYellow, hv)); bx += z;
        }
        Button("replay:before", "ko:before", "Previous knockout", 15 * s, "PgUp"); if (!slim) Button("replay:back", _replayPlays ? "wind:before" : "step:before", _replayPlays ? "Back 2 seconds" : "Back one frame", 17 * s, "\u2190"); Button("replay:play", over ? "retry" : _replayPlays ? "pause" : "play", over ? "Watch again" : _replayPlays ? "Pause" : "Play", 24 * s, "Space"); if (!slim) Button("replay:on", _replayPlays ? "wind:after" : "step:after", _replayPlays ? "Forward 2 seconds" : "Forward one frame", 17 * s, "\u2192"); Button("replay:after", "ko:after", "Next knockout", 15 * s, "PgDn");
        ArtworkTheme.Label(g, time, FB(15 * s, true), A(Color.White), bx + 10 * s, y, h);

        // (from the right)
        float right = x + w - 9 * s, ph = h - 14 * s; bool words = W > 1240 * s;
        void Pill(string id, string mark, string word, string value, bool on, float pw, string key)
        {
            string says = mark != "" && words ? UiLocale.Text(word) : ""; var wf = FB(14.5f * s, true); if (says != "") pw = 38 * s + ArtworkTheme.TextWidth(g, says, wf, 0);
            right -= pw; Says(id, word, value, on); AddHit(id, right, y, pw, h); if (_hover == id && !_keys) (tip, tipKey, tipAt) = (UiLocale.Text(word), key, right + pw / 2); OptPill(g, value, right, y + 7 * s, pw, ph, on, true, over: Hov(id, _hover == id), px: 15 * s);
            Color ink = on ? OptInk : Color.FromArgb(255, 72, 79, 85); if (says != "") { DrawMarkIn(g, mark, right + 8 * s, y + h / 2 - 9 * s, 18 * s, ink); ArtworkTheme.Label(g, says, wf, A(ink), right + 30 * s, y, h); right -= 11 * s; return; }
            if (mark != "") DrawMarkIn(g, mark, right + pw / 2 - 9.5f * s, y + h / 2 - 9.5f * s, 19 * s, ink); right -= 11 * s;
        }
        Pill("replay:stats", "board", "Stats", "", _replayNumbers, 42 * s, "S"); Pill("replay:boxes", "hitbox", "Hitboxes", "", _replayBoxes, 42 * s, "H");
        if (ReplayGameHere && _replayFits) Pill("replay:game", "screen", "Watch in the game", "", false, 42 * s, "G");
        if (_replayMode != ReplayModes.Off) Pill("replay:leave", "leave", "Leave replay mode", "", true, 42 * s, "");   // (left of it: whoever just pressed the one is not to press the other)
        void Arrow(string id, string mark, string what, bool more, string key)
        {
            float aw = 26 * s; right -= aw; Says(id, what); AddHit(id, right, y, aw, h); if (_hover == id && !_keys) (tip, tipKey, tipAt) = (UiLocale.Text(what), key, right + aw / 2);
            DrawMarkIn(g, mark, right + (aw - 16 * s) / 2, y + (h - 16 * s) / 2, 16 * s, more ? ArtworkTheme.Mix(OptInk, OptMark, Hov(id, _hover == id)) : Color.FromArgb(255, 178, 190, 197));
        }
        if (!slim) { right += 3 * s; Arrow("replay:faster", "step:after", "Play faster", _replaySpeed < ReplaySpeeds.Length - 1, "\u2191"); right -= 4 * s; }
        Pill("replay:speed", "", "Speed", _replaySpeed switch { 0 => "¼x", 1 => "½x", var i => ReplaySpeeds[i].ToString(CultureInfo.InvariantCulture) + "x" }, _replaySpeed != 2, 50 * s, "");
        if (!slim) { right += 7 * s; Arrow("replay:slower", "step:before", "Play slower", _replaySpeed > 0, "\u2193"); right -= 6 * s; }

        // the match as a level: how far it is, and where stocks were lost
        float tx = split + 24 * s, tw = right - 12 * s - tx; _replayLine = new(tx, y, tw, h); AddHit("replay:line", tx - 10 * s, y, tw + 20 * s, h); Says("replay:line", "Time", ReplayLength(at));
        OptSlider(g, tx, y + 13 * s, tw, h - 26 * s, at / (float)Math.Max(1, n - 1), _hover == "replay:line" || _pressed == "replay:line");
        foreach (var ko in _replayStats!.Knockouts)
        {   // (the icon of who lost it)
            float kx = tx + tw * ko.At / Math.Max(1, n - 1), d = 11 * s, cy = y + h / 2; using (var b = new SolidBrush(A(OptInk))) g.FillEllipse(b, kx - d, cy - d, 2 * d, 2 * d);
            using (var b = new SolidBrush(A(Sides[ko.Player % 4]))) g.FillEllipse(b, kx - d + 1.6f * s, cy - d + 1.6f * s, 2 * d - 3.2f * s, 2 * d - 3.2f * s); DrawFighter(g, FighterOf(r.Players[ko.Player]), kx - 7 * s, cy - 7 * s, 14 * s);
        }
        // (on the line: where a press leads to)
        if ((_hover == "replay:line" || _pressed == "replay:line") && !_keys && _pointerAt is { } p)
        {
            var near = ReplayKnockoutAt(p.X); double to = near is { } ko ? ko.At : ReplayFrameAt(p.X); tipAt = tx + tw * (float)to / Math.Max(1, n - 1); (tip, tipKey) = near != null ? (UiLocale.Text("Knockout"), ReplayLength((int)to)) : (ReplayLength((int)to), "");
            if (near == null) using (var b = new SolidBrush(A(OptInk))) g.FillRectangle(b, tipAt - 1 * s, y + 9 * s, 2 * s, h - 18 * s);
        }
        if (tip != "") PaintReplayTip(g, tip, tipKey, tipAt, y - 10 * s, W);
    }
    bool _replaySlim;
    // What the button under the pointer does, and the key that does it too.
    void PaintReplayTip(Graphics g, string says, string key, float cx, float foot, int W)
    {
        float s = _s, h = 27 * s; var f = FB(15 * s, true); float tw = ArtworkTheme.TextWidth(g, says, f, 0), kw = key == "" ? 0 : ArtworkTheme.TextWidth(g, key, f, 0) + 10 * s, w = tw + kw + 22 * s, x = Math.Clamp(cx - w / 2, 8 * s, Math.Max(8 * s, W - w - 8 * s)), y = foot - h;
        using (var p = ArtworkTheme.RoundRect(x, y, w, h, 4 * s)) using (var b = new SolidBrush(A(Color.FromArgb(240, 14, 12, 16)))) g.FillPath(b, p);
        Poly(g, Color.FromArgb(240, 14, 12, 16), (cx - 6 * s, foot), (cx + 6 * s, foot), (cx, foot + 6 * s));
        ArtworkTheme.Label(g, says, f, A(Color.White), x + 11 * s, y, h); if (key != "") ArtworkTheme.Label(g, key, f, A(PillYellow), x + 21 * s + tw, y, h);
    }

    // ---- the match in numbers: a row's dark name in the middle, each player's number at their side; both players' damage below
    float ReplayBoard(float W) => Math.Min(W, 476 * _s);
    void PaintReplayStats(Graphics g, ReplayFile r, int W, float top, float bottom)
    {
        float s = _s, w = ReplayBoard(W) - 32 * s, x = W - w - 16 * s, y = top + 16 * s; int n = Math.Min(2, r.Players.Count); if (n == 0) return;
        if (W - ReplayBoard(W) < 560 * s) y += 58 * s;   // (over the match: under the time)
        float room = bottom - 14 * s - y, head = 50 * s, line = room < 330 * s ? -9 * s : Math.Min(70 * s, room * .2f), row = Math.Min(33 * s, (room - head - line - 14 * s) / 8), h = head + 8 * row + line + 14 * s; var st = _replayStats!;
        OptEdge(g, x, y, w, h); using (var b = new SolidBrush(A(OptPale))) g.FillRectangle(b, x, y, w, h); AddHit("replay:stats:block", x, y, w, h);
        float half = w / 2, icon = 38 * s;
        for (int p = 0; p < n; p++)
        {
            float px = x + p * half; using (var b = new SolidBrush(A(Sides[p]))) g.FillRectangle(b, px, y, half, head); Hatch(g, px, y, half, head, .1f, 7);
            float ix = p == 0 ? px + 8 * s : px + half - icon - 8 * s; DrawFighter(g, FighterOf(r.Players[p]), ix, y + 6 * s, icon);
            var f = FB(17 * s, true); string name = NewsFit(g, r.Players[p].Computer ? FighterCalled(r.Players[p]) : ReplayName(r, p), f, half - icon - 28 * s); float nw = ArtworkTheme.TextWidth(g, name, f, 0, false);
            DrawName(g, name, f, Color.White, p == 0 ? ix + icon + 8 * s : ix - 8 * s - nw, y, head);
        }
        float ry = y + head + 5 * s; string Per(int p) => n > 1 && st.Players[1 - p].Lost is > 0 and var lost ? (int)MathF.Round(st.Players[p].Dealt / lost) + "%" : "-";
        string[] names = ["Damage dealt", "Hits", "Knockouts", "Damage per knockout"];
        void Row(string what, Func<int, string> of)
        {
            float bar = w * .4f, bh = row - 5 * s, bx = x + (w - bar) / 2, cut = bh * .21f, size = 15 * s; size = Math.Min(size, bh * .6f) * Math.Min(1, (bar - 26 * s) / names.Max(q => WordWidth(q, size)));
            Poly(g, OptSlate, (bx + cut, ry), (bx + bar + cut, ry), (bx + bar - cut, ry + bh), (bx - cut, ry + bh)); PaintWord(g, what, bx + bar / 2, ry + bh / 2, size, Color.FromArgb(255, 228, 234, 242));
            for (int p = 0; p < n; p++) PaintWord(g, of(p), p == 0 ? x + (w - bar) / 4 : x + w - (w - bar) / 4, ry + bh / 2, Math.Min(21 * s, bh * .72f), OptInk);
            ry += row;
        }
        Row(names[0], p => (int)MathF.Round(st.Players[p].Dealt) + "%"); Row(names[1], p => st.Players[p].Hits.ToString(CultureInfo.InvariantCulture)); Row(names[2], p => n > 1 ? st.Players[1 - p].Lost.ToString(CultureInfo.InvariantCulture) : "-"); Row(names[3], Per);
        using (var b = new SolidBrush(A(OptBlock))) g.FillRectangle(b, x + 12 * s, ry + row - 6 * s, w - 24 * s, 2 * s);
        PaintWord(g, "Most used moves", x + half, ry + row / 2 - 4 * s, 15 * s, OptMark); ry += row;
        for (int i = 0; i < 3; i++, ry += row)
            for (int p = 0; p < n; p++)
            {
                if (st.Players[p].Moves.Count <= i) continue; var (move, times) = st.Players[p].Moves[i]; var f = FB(15 * s); var bold = FB(15.5f * s, true); float px = x + p * half + 16 * s, side = half - 32 * s;
                ArtworkTheme.Label(g, NewsFit(g, UiLocale.Text(move), f, side - 40 * s), f, A(OptInk), px, ry, row); ArtworkTheme.Label(g, times.ToString(CultureInfo.InvariantCulture), bold, A(OptInk), px, ry, row, 0, StringAlignment.Far, side);
            }
        if (line < 0) return;
        // the damage of both, all through the match
        int frames = r.Frames.Count; float cw = w - 24 * s; var curves = Drawn($"replay:line:{_replayFile}:{_replayAsked}", cw, line, (q, lw, lh) =>
        {
            using (var b = new SolidBrush(OptSlate)) q.FillRectangle(b, 0, 0, lw, lh); Hatch(q, 0, 0, lw, lh, .055f, 7);
            float most = Math.Max(100, _replayTold.Max(t => t.Max(v => v.Damage))); int wide = Math.Max(2, (int)(lw / 2));
            for (int p = 0; p < r.Players.Count; p++)
            {
                var curve = Enumerable.Range(0, wide + 1).Select(i => new PointF(lw * i / wide, lh - 2 - (lh - 8 * s) * _replayTold[p][Math.Min(frames - 1, (int)((long)frames * i / wide))].Damage / most)).ToArray();
                using (var path = new GraphicsPath()) { path.AddPolygon([new(0, lh), .. curve, new(lw, lh)]); using var b = new SolidBrush(ArtworkTheme.Fade(Sides[p % 4], .3f)); q.FillPath(b, path); }
                using var pen = new Pen(ArtworkTheme.Mix(Sides[p % 4], Color.White, .2f), 2.4f * s) { LineJoin = LineJoin.Round }; q.DrawLines(pen, curve);
            }
        });
        g.DrawImage(curves, new RectangleF(x + 12 * s, ry, curves.Width, curves.Height), _alpha); using (var b = new SolidBrush(A(PillYellow))) g.FillRectangle(b, x + 12 * s + (cw - 3 * s) * ReplayFrameNow / Math.Max(1, frames - 1), ry - 2 * s, 3 * s, line + 4 * s);
    }
}
