// One recorded match, played back: not a video but the fighters' own hurt boxes as figures, what attacks and what grabs, the
// stage's lines and the blast zones, as SSBU Arena's game wrote them down in every frame (OpenSmash.Core/Arena/ReplayFile.cs).
// Over it what the game itself shows in a match, under it the controls as Settings has its rows: ReplayControls.cs. The list
// is ReplaysArtwork.cs.
using System.Drawing;
using Avalonia.Input;
using OpenSmash.Core.Arena;
using OpenSmash.Launcher;
namespace OpenSmash.Visuals;

public sealed partial class ClassicSurface
{
    ReplayFile? _replay; ReplayStats? _replayStats; string _replayTrouble = "";
    double _replayPos, _replayTickAt; bool _replayPlays, _replayBoxes, _replayNumbers, _replayWaits; bool? _replayAskedBoxes;   // (null: hitboxes only where there are no models, which show nothing without them)
    int _replaySpeed = 2, _replayAsked;
    static readonly double[] ReplaySpeeds = [.25, .5, 1, 2, 4];
    (float L, float R, float B, float T)[] _replayView = [];       // (what the camera has to show in every frame)
    HashSet<(int, int)> _replayHits = [];                           // (the kinds of items that ever hit)
    (float Damage, int Stocks)[][] _replayTold = [];               // (each player's percent and stocks in every frame, also while they are away)
    RectangleF _replayLine;
    static readonly Color[] Sides = [Color.FromArgb(255, 232, 58, 48), Color.FromArgb(255, 48, 116, 240), Color.FromArgb(255, 240, 178, 24), Color.FromArgb(255, 44, 168, 84)];
    static readonly Color HitRed = Color.FromArgb(255, 255, 92, 40), GrabViolet = Color.FromArgb(255, 150, 70, 230);

    int ReplayFrameNow => _replay == null ? 0 : Math.Clamp((int)_replayPos, 0, _replay.Frames.Count - 1);
    bool ReplayReady => _view == "replay" && _replay is { Frames.Count: > 0 } && !_replayWaits;

    void ReplayOpen(ReplayFile of)
    {
        _replay = null; _replayStats = null; _replayTrouble = ""; _replayNumbers = false; _replayWaits = true; _replayAheadStop?.Cancel(); int asked = ++_replayAsked; _replayStop?.Cancel(); ReplayNoScene();
        Navigate("replay");
        ReplayWork = Read();
        async Task Read()
        {
            try
            {
                var (r, stats, view, told, hits) = await Task.Run(() => { var file = ReplayFile.Read(of.Path); return (file, ReplayStats.Of(file), ReplayCamera(file), ReplayTelling(file), file.Frames.SelectMany(f => f.Objects).Where(o => o.Hits.Length > 0).Select(o => (o.Category, o.Kind)).ToHashSet()); });
                if (asked != _replayAsked) return;
                if (r.Frames.Count == 0) throw new InvalidDataException("no frames");
                (_replay, _replayStats, _replayView, _replayTold, _replayHits) = (r, stats, view, told, hits);
                (_replayPos, _replayPlays) = (0, true); _replayFile = of.Path; _replayFits = ReplayGame.Fits(r); ReplayModelWork = ReplayModel(of.Path, r, asked);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
            { if (asked != _replayAsked) return; _replayTrouble = e is NotSupportedException ? "This replay needs a newer version of OpenSmash." : "The file can't be read."; }
            InvalidateVisual();
        }
    }
    string _replayFile = "";

    // The match begins with the game's own fighters and stage in it, not before: they are read within a second. The first time with a
    // fighter SSBU Arena's tool makes their files, some seconds, which ReplayPrepares mostly has done by then. Without them, plain figures.
    ReplayScene? _replayScene; System.Threading.CancellationTokenSource? _replayStop; bool _replayMaking; double _replaySceneAt; uint[] _replayInk = []; SkiaSharp.SKImage? _replayPicture; (ReplayFrame, int, int, float, float, float) _replayPainted; (int X, int Y, int W, int H) _replayPart;
    internal Task ReplayModelWork { get; private set; } = Task.CompletedTask;
    async Task ReplayModel(string path, ReplayFile r, int asked)
    {
        if (Arena.State?.InstallDir is not { Length: > 0 } install) { ReplayBegins(); return; }
        var stop = _replayStop = new();
        try
        {
            void Making() => Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (asked == _replayAsked) { _replayMaking = _replayScene == null; InvalidateVisual(); } });
            var (scene, why) = await Task.Run(async () => { var (models, said) = await ReplayModels.Load(install, path, Making, stop.Token); return (models == null ? null : new ReplayScene(models, r), said); });
            if (asked != _replayAsked) { scene?.Dispose(); return; }
            if (why != null) ReplayLog?.Invoke("Replay models: " + why);
            (_replayScene, _replaySceneAt) = (scene, Now);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException or ArgumentException or NotSupportedException or AggregateException) { ReplayLog?.Invoke("Replay models: " + e.Message); }
        finally { if (asked == _replayAsked) { _replayMaking = false; ReplayBegins(); InvalidateVisual(); } }
    }
    double _replayFrom;
    void ReplayBegins() { (_replayWaits, _replayTickAt, _replayFrom) = (false, Now, Now); _replayBoxes = _replayAskedBoxes ?? _replayScene == null; }

    // What the match the list stands on needs is made while the list is looked at, so that it opens at once: after a moment on it, one
    // at a time, with a low priority, and not beside a game.
    System.Threading.CancellationTokenSource? _replayAheadStop; string _replayFor = "";
    internal Task ReplayAheadWork { get; private set; } = Task.CompletedTask;
    void ReplayPrepares()
    {
        string path = _view == "profile" && _boardTab == "replays" && _replayAt < _replayList.Count ? _replayList[_replayAt].Path : "";
        if (path == _replayFor) return; _replayFor = path; _replayAheadStop?.Cancel(); _replayAheadStop = null;
        if (path == "" || Busy || Arena.State?.GameRunning == true || Arena.State?.InstallDir is not { Length: > 0 } install) return;
        var stop = _replayAheadStop = new(); ReplayAheadWork = Make();
        async Task Make()
        {
            try { await Task.Delay(700, stop.Token); await Task.Run(() => ReplayModels.Prepare(install, path, stop.Token), stop.Token); }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException or ArgumentException or NotSupportedException or AggregateException) { ReplayLog?.Invoke("Replay models, ahead: " + e.Message); }
        }
    }
    internal Action<string>? ReplayLog;
    void ReplayNoScene() { _replayScene?.Dispose(); _replayPicture?.Dispose(); (_replayScene, _replayMaking, _replayInk, _replayPicture, _replayPainted) = (null, false, [], null, default); }
    // Left: nothing of it is kept, a long match is some 100 MB.
    void ReplayLeave(string to)
    {
        _replayBack = ""; if (_view != "replay" || to == "replay") return;
        _replayAsked++; _replay = null; _replayStats = null; _replayView = []; _replayTold = []; _replayPlays = false;
        _replayStop?.Cancel(); _replayStop = null; ReplayNoScene(); _ground = default;
        if (to == "profile" && _replayAt < _replayList.Count) { _boardTab = "replays"; _replayBack = "comp:replay:" + _replayAt; }
    }

    // What there is to see in every frame, eased back and forth over the match: the camera is ahead of a launch, and stands
    // where it stood when the match is wound back.
    static (float L, float R, float B, float T)[] ReplayCamera(ReplayFile r)
    {
        var zone = r.Blast; int n = r.Frames.Count; var at = new float[4][]; for (int i = 0; i < 4; i++) at[i] = new float[n];
        float[] now = [-60, 60, -10, 50];
        for (int f = 0; f < n; f++)
        {
            float left = float.MaxValue, right = float.MinValue, low = float.MaxValue, high = float.MinValue;
            for (int p = 0; p < r.Players.Count; p++)
                if (r.Frames[f].Of(p) is { Out: false } b)
                {
                    float x = Math.Clamp(b.X, zone.Left, zone.Right), y = Math.Clamp(b.Y, zone.Bottom, zone.Top);
                    (left, right, low, high) = (Math.Min(left, x), Math.Max(right, x), Math.Min(low, y), Math.Max(high, y));
                }
            if (left <= right) now = [left - 34, right + 34, low - 16, high + 34];
            for (int i = 0; i < 4; i++) at[i][f] = now[i];
        }
        foreach (var line in at)
            for (int way = 0; way < 4; way++)
            {
                float was = way % 2 == 0 ? line[0] : line[n - 1];
                for (int i = 0; i < n; i++) { int f = way % 2 == 0 ? i : n - 1 - i; line[f] = was += (line[f] - was) * .06f; }
            }
        return [.. Enumerable.Range(0, n).Select(f => (at[0][f], at[1][f], at[2][f], at[3][f]))];
    }

    static (float, int)[][] ReplayTelling(ReplayFile r) => [.. r.Players.Select((p, k) =>
    {
        var told = new (float Damage, int Stocks)[r.Frames.Count]; (float, int) was = (0, r.Frames.Select(f => f.Of(k)).FirstOrDefault(b => b != null)?.Stocks ?? 0);
        for (int f = 0; f < told.Length; f++) told[f] = was = r.Frames[f].Of(k) is { } b ? (b.Damage, r.Timed ? b.Out ? 0 : -1 : b.Stocks) : was;   // (on time nobody has stocks: -1)
        if (r.Ended && told.Length > 0 && p.EndStocks < was.Item2) told[^1] = (was.Item1, p.EndStocks);   // (the last knockout is not in a frame)
        return told;
    })];

    // ---- the page
    void PaintReplay(Graphics g, int W, int H)
    {
        ReplayRuns(); float s = _s, bare = ReplayBare(), top = HeaderH * s, bottom = H - StatusH * s * (1 - bare); Color c = PageColor();
        using (var b = new SolidBrush(A(Color.FromArgb(255, 232, 233, 236)))) g.FillRectangle(b, 0, 0, W, H);   // (Training's grey; its lines are the field's, PaintReplayGrid)
        if (_replay == null || _replayStats == null || _replayWaits)
        {
            if (_replayTrouble != "")
            {
                float cy = top + (bottom - top) * .4f; LivingMark(g, "cancel", W / 2f, cy, 74 * s, c, (float)(Now - _viewAt));
                string title = UiLocale.Text("Can't open this replay"); PaintName(g, title, W / 2f, cy + 82 * s, 30 * s * Math.Min(1, (W - 60 * s) / NameWidth(title, 30 * s)), TileDark(c), 0, Color.Transparent);
                DrawCentered(g, UiLocale.Text(_replayTrouble), FB(16.5f * s), TileDark(c), 0, cy + 106 * s, W, 26 * s);
            }
            else if (Now - _viewAt > .3)
            {
                float cy = top + (bottom - top) * .42f; LivingMark(g, "replays", W / 2f, cy, 90 * s, ArtworkTheme.Mix(c, Color.White, .35f), (float)(Now - _viewAt) - .3f); KeepsMoving();
                if (_replayMaking) { string title = UiLocale.Text("Getting the fighters ready"); PaintName(g, title, W / 2f, cy + 82 * s, 26 * s * Math.Min(1, (W - 60 * s) / NameWidth(title, 26 * s)), TileDark(c), 0, Color.Transparent); }
            }
            ReplayCorner(g, top); return;
        }
        // (the match goes on under everything; all but the header slides away while it plays)
        var r = _replay; int at = ReplayFrameNow;
        float board = ReplayBoard(W), seen = W - (W - board >= 560 * s ? board * Glide("replay:board", _replayNumbers ? 1 : 0, 16) : 0), low = bottom - 64 * s * (1 - bare);
        AddHit("replay:field", 0, top, W, bottom - top); PaintReplayField(g, r, at, W, seen, H); PaintReplayMeters(g, r, at, seen, low);
        if (_replayNumbers) PaintReplayStats(g, r, W, top, low);
        PaintReplayTimer(g, r, at, seen, top); PaintReplayPressed(g, seen, top, H);
        if (bare >= 1) return;
        ReplayAway(g, 64, () => PaintReplayPanel(g, r, at, W, bottom - 56 * s)); ReplayAway(g, -56, () => PaintReplayWhere(g, r, seen, top));
    }
    void ReplayCorner(Graphics g, float top)
    {
        PaintCorner(g, "Replay", "replays", top, PageColor(), Hov("nav:back", _hover == "nav:back")); AddHit("nav:back", 0, top, 66 * _s, 46 * _s);
    }

    // The match goes on by the time since the last frame that was painted.
    void ReplayRuns()
    {
        double since = Math.Clamp(Now - _replayTickAt, 0, .25); _replayTickAt = Now; ReplayHeld();
        if (_replay == null || _replayWaits || !_replayPlays || HasPrompt || _pressed == "replay:line") return;
        _replayPos += since * 60 * ReplaySpeeds[_replaySpeed]; KeepsMoving();
        if (_replayPos >= _replay.Frames.Count - 1) (_replayPos, _replayPlays) = (_replay.Frames.Count - 1, false);
    }

    void PaintReplayField(Graphics g, ReplayFile r, int at, int W, float seen, int H)
    {
        float s = _s, top = 0, bottom = H; Color c = PageColor(), dark = OptSlate; var fr = r.Frames[at]; var view = _replayView[at];
        // (a screen shows more frames than the 60 a second that are recorded: what lies between two of them, unless the match stands)
        float part = _replayPlays && at + 1 < r.Frames.Count ? (float)(_replayPos - at) : 0;
        if (part > 0) { fr = ReplayFrame.Between(fr, r.Frames[at + 1], part); var n = _replayView[at + 1]; view = (view.L + (n.L - view.L) * part, view.R + (n.R - view.R) * part, view.B + (n.B - view.B) * part, view.T + (n.T - view.T) * part); }
        // (clear of the header and of the players' damage, whether the bars are there or not: the camera does not jump when they go)
        float over = (HeaderH + 14) * s, roomH = H - over - 150 * s, roomW = seen - 40 * s, wide = Math.Max(view.R - view.L, 120), tall = Math.Max(view.T - view.B, 68), k = Math.Min(roomW / wide, roomH / tall);
        float cx = (view.L + view.R) / 2, cy = (view.B + view.T) / 2, mx = seen / 2, my = over + roomH / 2;
        PointF On(float x, float y) => new(mx + (x - cx) * k, my - (y - cy) * k);

        // (with the hitboxes it is Training, to measure in; without them a sky)
        if (_replayBoxes || _replayScene?.StageShown != true) PaintReplayGrid(g, W, top, bottom, k, mx - cx * k, my + cy * k); else PaintReplaySky(g, W, H, mx - cx * k, my + cy * k, k);

        // the blast zones: past them a stock is lost
        var zone = r.Blast; var tl = On(zone.Left, zone.Top); var br = On(zone.Right, zone.Bottom);
        if (_replayBoxes) using (var b = new SolidBrush(A(ArtworkTheme.Fade(c, .3f))))
        {
            if (tl.X > 0) g.FillRectangle(b, 0, top, tl.X, bottom - top);
            if (br.X < W) g.FillRectangle(b, br.X, top, W - br.X, bottom - top);
            float x0 = Math.Max(0, tl.X), x1 = Math.Min(W, br.X);
            if (tl.Y > top) g.FillRectangle(b, x0, top, x1 - x0, tl.Y - top);
            if (br.Y < bottom) g.FillRectangle(b, x0, br.Y, x1 - x0, bottom - br.Y);
        }

        // the stage: closed outlines are solid ground, a platform is a bar
        var scene = _replayScene; if (scene?.StageShown != true) foreach (var (points, closed, thin) in ReplayGround(r, fr))
        {
            var on = points.Select(p => On(p.X, p.Y)).ToArray();
            if (closed) { using var path = new GraphicsPath(); path.AddPolygon(on); using var b = new SolidBrush(A(dark)); g.FillPath(b, path); }
            else for (int i = 1; i < on.Length; i++) Capsule(g, on[i - 1], on[i], (thin ? 1.1f : 1.5f) * k, thin ? OptInk : dark);
        }

        // where a stock was just lost: a burst from the edge
        foreach (var ko in _replayStats!.Knockouts)
        {
            float t = (at - ko.At) / 42f; if (ko.At == r.Frames.Count - 1 && at == ko.At) t = .3f;
            if (t is < 0 or >= 1) continue;
            ReplayBody? was = null; for (int f = Math.Min(ko.At, r.Frames.Count - 1); f >= 0 && was == null; f--) was = r.Frames[f].Of(ko.Player) is { } b && b.Damage + .1f >= ko.Damage ? b : null;
            if (was == null) continue;
            var p = On(was.X, was.Y); p = new(Math.Clamp(p.X, 0, W), Math.Clamp(p.Y, top, bottom));
            float to = MathF.Atan2(my - p.Y, mx - p.X), far = (120 + 520 * ArtworkTheme.Ease(Math.Min(1, t * 2.4f))) * s, fade = 1 - t * t;
            for (int i = -2; i <= 2; i++)
            {
                float a = to + i * .2f, half = (i % 2 == 0 ? .075f : .05f) * (1 - t * .6f), len = far * (i == 0 ? 1 : i % 2 == 0 ? .7f : .85f);
                Poly(g, ArtworkTheme.Fade(i % 2 == 0 ? Sides[ko.Player % 4] : Color.White, .85f * fade), (p.X, p.Y), (p.X + len * MathF.Cos(a - half), p.Y + len * MathF.Sin(a - half)), (p.X + len * MathF.Cos(a + half), p.Y + len * MathF.Sin(a + half)));
            }
        }

        // the way of one who was hit hard
        for (int p = 0; p < r.Players.Count; p++)
        {
            Color side = Sides[p % 4];
            for (int back = 14; back >= 2; back -= 2)
                if (at - back >= 0 && r.Frames[at - back].Of(p) is { } a && r.Frames[at - back + 1].Of(p) is { } b && Math.Abs(b.X - a.X) + Math.Abs(b.Y - a.Y) is > 2.4f and < 40)
                { var d = On(a.X, a.Y + 7); float z = (4.6f - back * .2f) * k; using var brush = new SolidBrush(A(ArtworkTheme.Fade(side, .34f - back * .02f))); g.FillEllipse(brush, d.X - z, d.Y - z, 2 * z, 2 * z); }
        }
        if (scene != null) PaintReplayScene(g, scene, r, fr, W, top, bottom, k, mx - cx * k, my + cy * k);

        var tags = new List<(int Player, PointF Head)>();
        // the fighters: their model, or a figure of their player's colour with a dark edge
        for (int p = 0; p < r.Players.Count; p++)
        {
            Color side = Sides[p % 4];
            if (fr.Others != null) foreach (var (of, body) in fr.Others) if (of == p && !body.Out) Figure(body, side, false);
            if (fr.Main[p] is { Out: false } main) Figure(main, side, true);
        }
        void Figure(ReplayBody b, Color side, bool named)
        {
            float edge = Math.Max(1.6f * s, .5f * k), high = b.Y + 12; bool safe = b.Hurts.Length > 0 && b.Hurts.All(h => h.Safe); int who = named ? Array.IndexOf(fr.Main, b) : -1;
            bool model = scene != null && (named ? scene.Shown(who) : scene.OtherShown(b.Slot));
            if (model) { foreach (var h in b.Hurts) { high = Math.Max(high, Math.Max(h.Y, h.Y2) + h.R); if (_replayBoxes) Capsule(g, On(h.X, h.Y), On(h.X2, h.Y2), h.R * k, ArtworkTheme.Fade(safe || h.Safe ? Color.White : side, .2f)); } }
            else if (b.Hurts.Length == 0) { var m = On(b.X, b.Y + 6); Capsule(g, m, m, 5 * k + edge, Color.Black); Capsule(g, m, m, 5 * k, side); }
            if (!model) foreach (var h in b.Hurts) { high = Math.Max(high, Math.Max(h.Y, h.Y2) + h.R); Capsule(g, On(h.X, h.Y), On(h.X2, h.Y2), h.R * k + edge, Color.FromArgb(255, 20, 16, 22)); }
            if (!model) foreach (var h in b.Hurts) Capsule(g, On(h.X, h.Y), On(h.X2, h.Y2), h.R * k, safe || h.Safe ? ArtworkTheme.Mix(side, Color.White, .62f) : side);
            if (ReplayNames.Shielding(b))
            {
                float z = (3 + 7 * Math.Clamp(b.Shield / 50, 0, 1)) * k; var m = On(b.X, b.Y + 7);
                using (var brush = new SolidBrush(A(ArtworkTheme.Fade(side, .38f)))) g.FillEllipse(brush, m.X - z, m.Y - z, 2 * z, 2 * z);
                using (var pen = new Pen(A(ArtworkTheme.Mix(side, Color.White, .5f)), 2.5f * s)) g.DrawEllipse(pen, m.X - z, m.Y - z, 2 * z, 2 * z);
            }
            if (_replayBoxes) foreach (var h in b.Hits) Box(h);
            if (!named || r.Players.Count == 0) return;
            tags.Add((who, On(b.X, high)));
        }
        void Box(ReplayHit h)
        {
            Color ink = h.Grab ? GrabViolet : HitRed; PointF a = On(h.X, h.Y), b = On(h.X2, h.Y2);
            Capsule(g, a, b, h.R * k, ArtworkTheme.Fade(ink, .55f)); Capsule(g, b, b, h.R * k * .45f, ArtworkTheme.Fade(ArtworkTheme.Mix(ink, Color.White, .5f), .8f));
        }

        // projectiles and items
        foreach (var it in fr.Objects)
        {
            int of = r.Players.FindIndex(p => p.Slot == it.Owner); Color ink = of >= 0 ? Sides[of % 4] : ArtworkTheme.Mix(c, Color.Black, .5f); var m = On(it.X, it.Y); float z = 2.2f * k;
            if (scene?.ObjectShown(it.Id) == true) { }
            else if (Glow(scene?.Called(it) ?? "") is { } light)
            {   // (fire, ice and lightning have no model in the game either: a ball of light)
                float far = (it.Hits.Length > 0 ? Math.Clamp(it.Hits.Max(h => h.R), 1.5f, 8) : 2.2f) * k;
                foreach (var (size, tone) in new[] { (1.25f, ArtworkTheme.Fade(light, .3f)), (.95f, ArtworkTheme.Fade(light, .85f)), (.55f, ArtworkTheme.Mix(light, Color.White, .75f)) })
                { using var brush = new SolidBrush(A(tone)); g.FillEllipse(brush, m.X - far * size, m.Y - far * size, 2 * far * size, 2 * far * size); }
            }
            else if (scene == null || _replayHits.Contains((it.Category, it.Kind)))   // (beside the models, what never hits and has none is the game's own help and not to be seen)
            {
                Poly(g, Color.FromArgb(255, 20, 16, 22), (m.X, m.Y - z * 1.35f), (m.X + z * 1.35f, m.Y), (m.X, m.Y + z * 1.35f), (m.X - z * 1.35f, m.Y));
                Poly(g, ink, (m.X, m.Y - z), (m.X + z, m.Y), (m.X, m.Y + z), (m.X - z, m.Y));
            }
            if (_replayBoxes) foreach (var h in it.Hits) Box(h);
        }

        PaintReplayStruck(g, r, at + part, On, k);

        // who they are, over all of it; of two close to each other the higher one's makes room
        tags.Sort((a, b) => b.Head.Y.CompareTo(a.Head.Y)); PointF? under = null;
        foreach (var (player, head) in tags)
        {
            var place = head; if (under is { } u && Math.Abs(u.X - head.X) < 46 * s && u.Y - head.Y < 38 * s) place = new(head.X, u.Y - 38 * s);
            PaintReplayTag(g, r, player, Sides[player % 4], place, seen, top, bottom); under = place;
        }
    }

    // The models: the stage's pictures, shadows on its ground, then the fighters as one picture under everything that is drawn
    // over them; a very large window gets them a little coarser.
    void PaintReplayScene(Graphics g, ReplayScene scene, ReplayFile r, ReplayFrame fr, int W, float top, float bottom, float k, float left, float ground)
    {
        float seen = _alpha * ArtworkTheme.Ease((float)Math.Clamp((Now - _replaySceneAt) / .25, 0, 1)); if (seen < _alpha || scene.Changing) KeepsMoving();
        using var paint = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColors.White.WithAlpha((byte)(255 * seen)) };
        foreach (var (sheet, moved) in scene.Stage(r, fr)) sheet.Draw(g.Canvas, moved, k, left, ground, paint);
        int y0 = (int)top; float high = bottom - y0, fine = Math.Min(1, MathF.Sqrt(1_600_000 / Math.Max(1, W * high))); int w = Math.Max(1, (int)(W * fine)), h = Math.Max(1, (int)(high * fine));
        float at = (float)w / W; var now = (fr, w, h, k * at, left * at, (ground - y0) * at);
        if (_replayPainted != now)
        {   // (a match that stands is painted once. Copied: the window may still be drawing the picture before)
            _replayPart = scene.Paint(r, fr, ref _replayInk, w, h, k * at, left * at, (ground - y0) * at); _replayPicture?.Dispose(); _replayPicture = null; _replayPainted = now;
            if (_replayPart.W > 0) _replayPicture = SkiaSharp.SKImage.FromPixelCopy(new SkiaSharp.SKImageInfo(_replayPart.W, _replayPart.H, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul), System.Runtime.InteropServices.MemoryMarshal.AsBytes(_replayInk.AsSpan(0, _replayPart.W * _replayPart.H)));
        }
        if (scene.StageShown) for (int p = 0; p < r.Players.Count; p++) if (scene.Shown(p) && fr.Of(p) is { } b) Shadow(b);
        if (_replayPicture == null) return;
        g.Canvas.DrawImage(_replayPicture, new SkiaSharp.SKRect(_replayPart.X / at, y0 + _replayPart.Y / at, (_replayPart.X + _replayPart.W) / at, y0 + (_replayPart.Y + _replayPart.H) / at), new SkiaSharp.SKSamplingOptions(fine < 1 ? SkiaSharp.SKFilterMode.Linear : SkiaSharp.SKFilterMode.Nearest), paint);

        // (on the nearest ground below, smaller and fainter the higher they are)
        void Shadow(ReplayBody b)
        {
            float floor = float.MinValue;
            for (int i = 0; i < r.Lines.Count && i < fr.Lines.Length; i++)
            {
                var l = fr.Lines[i]; if (!fr.Shows(r.Lines[i], i) || l[0] == l[2] || b.X < Math.Min(l[0], l[2]) || b.X > Math.Max(l[0], l[2])) continue;
                float y = l[1] + (l[3] - l[1]) * (b.X - l[0]) / (l[2] - l[0]); if (y <= b.Y + 1.5f && y > floor) floor = y;
            }
            float off = 1 - Math.Max(0, b.Y - floor) / 45; if (!(off > 0)) return;
            float half = (3 + 3 * off) * k; using var brush = new SolidBrush(ArtworkTheme.Fade(Color.Black, .34f * off * seen)); g.FillEllipse(brush, left + b.X * k - half, ground - floor * k - half * .2f, 2 * half, half * .4f);
        }
    }

    static Color? Glow(string called) =>
        new[] { "fire", "flame", "flare", "burn" }.Any(called.Contains) ? called.StartsWith("luigi", StringComparison.Ordinal) ? Color.FromArgb(255, 72, 196, 92) : Color.FromArgb(255, 255, 122, 24)
        : new[] { "blizzard", "ice", "freez" }.Any(called.Contains) ? Color.FromArgb(255, 120, 208, 255)
        : new[] { "star", "thunder", "spark", "dengeki", "kaminari", "lightning", "elec" }.Any(called.Contains) ? Color.FromArgb(255, 255, 208, 40) : null;

    // A thick line with round ends.
    void Capsule(Graphics g, PointF a, PointF b, float r, Color c)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y, far = MathF.Sqrt(dx * dx + dy * dy); using var brush = new SolidBrush(A(c));
        if (far < .5f) { g.FillEllipse(brush, a.X - r, a.Y - r, 2 * r, 2 * r); return; }
        // (one path: two halves that lie over each other would show in a colour that is seen through)
        float turn = MathF.Atan2(dy, dx); var at = new PointF[26];
        for (int i = 0; i < 13; i++)
        {
            float q = turn + MathF.PI / 2 + MathF.PI * i / 12; at[i] = new(a.X + r * MathF.Cos(q), a.Y + r * MathF.Sin(q));
            q += MathF.PI; at[13 + i] = new(b.X + r * MathF.Cos(q), b.Y + r * MathF.Sin(q));
        }
        g.FillPolygon(brush, at);
    }

    // The stage's lines joined end to end, kept for as long as none of them moves.
    (float[][]? Of, ulong On, int First, List<(PointF[] Points, bool Closed, bool Thin)>? Is) _ground;
    List<(PointF[] Points, bool Closed, bool Thin)> ReplayGround(ReplayFile r, ReplayFrame fr)
    {
        int there = Enumerable.Range(0, r.Lines.Count).Count(i => fr.Shows(r.Lines[i], i));
        if (_ground.Of == fr.Lines && _ground.On == fr.LinesOn && _ground.First == there && _ground.Is != null) return _ground.Is;
        var made = new List<(PointF[], bool, bool)>(); var left = new List<(PointF A, PointF B)>();
        for (int i = 0; i < r.Lines.Count; i++)
        {
            if (!fr.Shows(r.Lines[i], i)) continue; var l = fr.Lines[i]; PointF a = new(l[0], l[1]), b = new(l[2], l[3]);
            if (r.Lines[i].Passable) made.Add(([a, b], false, true)); else left.Add((a, b));
        }
        static bool Meet(PointF a, PointF b) => Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y) < 1;
        while (left.Count > 0)
        {
            var chain = new List<PointF> { left[0].A, left[0].B }; left.RemoveAt(0);
            for (bool grew = true; grew && !(chain.Count > 3 && Meet(chain[0], chain[^1]));)
            {
                grew = false;
                for (int i = 0; i < left.Count && !grew; i++)
                {
                    var (a, b) = left[i]; grew = true;
                    if (Meet(chain[^1], a)) chain.Add(b); else if (Meet(chain[^1], b)) chain.Add(a); else if (Meet(chain[0], a)) chain.Insert(0, b); else if (Meet(chain[0], b)) chain.Insert(0, a); else { grew = false; continue; }
                    left.RemoveAt(i);
                }
            }
            made.Add(([.. chain], chain.Count > 3 && Meet(chain[0], chain[^1]), false));
        }
        _ground = (fr.Lines, fr.LinesOn, there, made); return made;
    }

    // ---- what is pressed
    void ReplaySeek(double frame) { if (_replay == null) return; _replayPos = Math.Clamp(frame, 0, _replay.Frames.Count - 1); _replayTickAt = Now; InvalidateVisual(); }
    float? _replayOnKnockout;   // (where a knockout's icon was pressed: a hand that trembles does not leave it)
    void ReplayDrag(bool down = false)
    {
        if (_pressed != "replay:line" || !ReplayReady || _pointerAt is not { } p) return;
        if (down) { _replayOnKnockout = null; if (ReplayKnockoutAt(p.X) is { } ko) { _replayOnKnockout = p.X; ReplaySeek(Math.Max(0, ko.At - ReplayAhead)); return; } }
        if (_replayOnKnockout is { } x && Math.Abs(p.X - x) < 5 * _s) return;
        _replayOnKnockout = null; ReplaySeek(ReplayFrameAt(p.X));
    }
    double ReplayFrameAt(float x) => Math.Clamp((x - _replayLine.X) / Math.Max(1, _replayLine.Width), 0, 1) * (_replay!.Frames.Count - 1);
    // The knockout whose icon on the line is under the pointer: pressed, it shows how it came, as the buttons do.
    (int At, int Player)? ReplayKnockoutAt(float x)
    {
        float Off(int at) => Math.Abs(_replayLine.X + _replayLine.Width * at / Math.Max(1, _replay!.Frames.Count - 1) - x);
        return _replayStats!.Knockouts.Where(k => Off(k.At) <= 10 * _s).OrderBy(k => Off(k.At)).Select(k => ((int, int)?)(k.At, k.Player)).FirstOrDefault();
    }
    const int ReplayAhead = 90;
    // To a knockout: a second and a half before it, to see how it came.
    bool ReplayKnockout(int way)
    {
        var at = _replayStats!.Knockouts.Select(k => Math.Max(0, k.At - ReplayAhead)).Order().ToList(); double now = _replayPos;
        int to = way > 0 ? at.FindIndex(k => k > now + 1) : at.FindLastIndex(k => k < now - (_replayPlays ? 45 : 1));   // (while it plays, twice goes to the one before)
        if (to < 0) { if (way > 0) return false; ReplaySeek(0); return now > 1; }
        ReplaySeek(at[to]); return true;
    }
    void ReplayPlay()
    {
        if (!_replayPlays && ReplayFrameNow >= _replay!.Frames.Count - 1) _replayPos = 0;
        _replayPlays = !_replayPlays; _replayTickAt = _replayPressedAt = Now;
    }
    // Two seconds while it plays, one frame while it stands.
    double ReplayStepped(int way) => Math.Clamp(_replayPlays ? _replayPos + way * 120 : Math.Floor(_replayPos) + way, 0, _replay!.Frames.Count - 1);
    bool ReplayStep(int way) { double was = _replayPos; ReplaySeek(ReplayStepped(way)); return _replayPos != was; }
    // The two buttons for that go on while they are held.
    string _replayHolds = ""; double _replayHoldsAt; bool _replayHeldOn;
    void ReplayHeld()
    {
        string held = _pressed is "replay:back" or "replay:on" && _hover == _pressed ? _pressed : "";
        if (held != _replayHolds) { (_replayHolds, _replayHoldsAt) = (held, Now + .4); if (held != "") _replayHeldOn = false; }
        if (held == "") return;
        KeepsMoving(); double each = _replayPlays ? .3 : 1 / 15.0; if (Now < _replayHoldsAt) return;
        _replayHoldsAt = Now + each; _replayHeldOn = true; _replayPos = ReplayStepped(held == "replay:back" ? -1 : 1);   // (this is while it paints: KeepsMoving asks for the next frame)
    }
    bool ReplaySpeedTo(int to) { if (to < 0 || to >= ReplaySpeeds.Length) return false; _replaySpeed = to; return true; }
    bool ActivateReplay(string id)
    {
        if (!id.StartsWith("replay:")) return false;
        if (!ReplayReady) return true;
        switch (id)
        {
            case "replay:play" or "replay:field": ReplayPlay(); break;
            case "replay:before": ReplayKnockout(-1); break;
            case "replay:after": ReplayKnockout(1); break;
            case "replay:boxes": _replayAskedBoxes = _replayBoxes = !_replayBoxes; break;
            case "replay:stats": _replayNumbers = !_replayNumbers; break;
            case "replay:leave": ActionRequested?.Invoke("replay:mode:off"); break;
            case "replay:game": ReplayInGame(_replayFile); break;
            case "replay:back" or "replay:on": if (!_replayHeldOn) ReplayStep(id == "replay:back" ? -1 : 1); _replayHeldOn = false; break;
            case "replay:slower": ReplaySpeedTo(_replaySpeed - 1); break;
            case "replay:faster": ReplaySpeedTo(_replaySpeed + 1); break;
            case "replay:speed": _replaySpeed = _replaySlim ? (_replaySpeed + 1) % ReplaySpeeds.Length : 2; break;   // (narrow, there are no arrows beside it)
        }
        return true;
    }

    // OpenSmash's own game plays it (MainWindow.Replay.cs). Windows alone hides the game's way there, and SSBU Arena is for Windows too.
    internal static bool ReplayGameHere = OperatingSystem.IsWindows();
    bool _replayFits;
    void ReplayInGame(string file) { if (!ReplayGameHere || Busy || file == "") return; _replayPlays = false; ActionRequested?.Invoke("replay:game:" + file); }

    void ReplayStepKnockout(int way) { if (ReplayKnockout(way)) Sound(MenuSound.Move); else Bump(way < 0 ? Key.Left : Key.Right); }

    /// <summary>Left and Right go through the match: a frame at a time while it stands, two seconds while it plays</summary>
    bool ReplayKey(Key key)
    {
        if (_view != "replay" || IsInstaller || HasPrompt) return false;
        if (key == Key.Escape && _replayNumbers) { _replayNumbers = false; return true; }
        if (!ReplayReady) return false;
        switch (key)
        {
            case Key.Enter or Key.Space: Activate("replay:play"); return true;
            case Key.Left or Key.Right:
                if (!ReplayStep(key == Key.Left ? -1 : 1)) Bump(key); return true;
            case Key.OemComma or Key.OemPeriod:   // (a single frame, also out of a match that plays)
                _replayPlays = false; if (!ReplayStep(key == Key.OemComma ? -1 : 1)) Bump(key == Key.OemComma ? Key.Left : Key.Right); return true;
            case Key.Home or Key.End when !_padKey: ReplaySeek(key == Key.Home ? 0 : _replay!.Frames.Count - 1); Sound(MenuSound.Move); return true;
            case Key.Up or Key.Down:
                if (ReplaySpeedTo(_replaySpeed + (key == Key.Up ? 1 : -1))) Sound(MenuSound.Move); else Bump(key);
                return true;
            case Key.PageUp or Key.PageDown when !_padKey: ReplayStepKnockout(key == Key.PageUp ? -1 : 1); return true;   // (on a controller these two lead to the next page: its triggers do this, PadMenu.cs)
            case Key.H: Activate("replay:boxes"); return true;
            case Key.G when ReplayGameHere && _replayFits: Activate("replay:game"); return true;
            case Key.S or Key.F10: Activate("replay:stats"); return true;
        }
        return false;
    }
}
