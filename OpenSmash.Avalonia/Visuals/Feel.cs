// How the launcher answers the player on every page: a press sinks in, a confirmed choice blinks, the frame nudges the
// edge when there is nothing further that way, and what is selected breathes a little. Also the way in when the launcher
// opens and the screen while the game starts.
using System.Drawing;
using Avalonia.Input;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    // (a stopped clock shows a page at rest, unless pictures of a move are taken: PageWipe.cs)
    Graphics? _screen;   // (what the window is painted on, not one of the kept pictures)
    bool Lively => Awake && !_calm;   // (Calm.cs)
    bool Awake => FrozenTime == null || WipeWhenFrozen;

    // ---- nowhere to go ----
    double _bumpAt = -9, _bumpAsked = -9; float _bumpX, _bumpY;
    const float BumpTime = .17f;
    /// <summary>an arrow was pressed and nothing lies that way: the selected frame nudges the edge once, however long the key is held</summary>
    internal void Bump(Key key) { EdgeSound(key); NudgeOnce(key); }   // (MenuSounds.cs)
    /// <summary>what was pressed is there but cannot be done now: the same nudge, with the sound of a refusal</summary>
    internal void Refuse(Key key) { if (NudgeOnce(key)) Sound(MenuSound.Bump); }
    bool NudgeOnce(Key key)
    {
        bool held = Now - _bumpAsked < .12; _bumpAsked = Now;
        if (held) return false;
        (_bumpX, _bumpY) = key switch { Key.Left => (-1, 0), Key.Right => (1, 0), Key.Up => (0, -1), Key.Down => (0f, 1f), _ => (0, 0) }; _bumpAt = Now;
        return true;
    }
    /// <summary>how far the selected frame is off its place now</summary>
    (float X, float Y) Nudge
    {
        get
        {
            float p = (float)(Now - _bumpAt) / BumpTime;
            if (p <= 0 || p >= 1 || !Lively) return (0, 0);
            float d = 7 * _s * MathF.Sin(MathF.PI * MathF.Sqrt(p));   // (out quickly, back slowly)
            return (_bumpX * d, _bumpY * d);
        }
    }

    // ---- pressed and confirmed ----
    string _fired = ""; double _firedAt = -9;
    void Fired(string id) => (_fired, _firedAt) = (id, Now);
    /// <summary>how white a confirmed choice is: it blinks twice</summary>
    float Flash(string id)
    {
        float t = (float)(Now - _firedAt);
        if (_fired != id || t < 0 || t >= .24f || !Lively) return 0;
        return .75f * (1 - t % .12f / .12f) * (t < .12f ? 1 : .7f);
    }
    bool Down(string id) => id != "" && _pressed == id && _hover == id;

    // ---- what is selected breathes ----
    /// <summary>0 to 1 and back, about every two seconds</summary>
    float Breath => FrozenTime != null && !WipeWhenFrozen ? 0 : Life * (.5f - .5f * MathF.Cos((float)(Now * Math.PI % (2 * Math.PI))));

    /// <summary>true while a choice looks other than at rest, so that it cannot come from a kept picture</summary>
    bool Moving(string id) => Down(id) || Flash(id) > 0 || Nudge != (0, 0);

    // Drawn about its middle: moved by the nudge, a little smaller while it is held down, and white as it is confirmed.
    void Pressable(Graphics g, string id, (float X, float Y)[] at, Action paint, bool chosen = true)
    {
        var (dx, dy) = chosen ? Nudge : (0, 0); float k = Down(id) ? .965f : 1, white = Flash(id);
        float cx = (at.Min(p => p.X) + at.Max(p => p.X)) / 2, cy = (at.Min(p => p.Y) + at.Max(p => p.Y)) / 2;
        var st = g.Save();
        g.TranslateTransform(cx + dx - cx * k, cy + dy - cy * k); g.ScaleTransform(k, k);
        paint();
        if (white > 0) { using var p = PolyPath(at); using var b = new SolidBrush(A(ArtworkTheme.Fade(Color.White, white))); g.FillPath(b, p); }
        if (Down(id)) { using var p = PolyPath(at); using var b = new SolidBrush(A(ArtworkTheme.Fade(Color.Black, .16f))); g.FillPath(b, p); }
        g.Restore(st);
    }
    // The frame's own light, over a tile that is otherwise at rest.
    void BreatheFrame(Graphics g, (float X, float Y)[] at, float off, float wide)
    {
        float b = Breath; if (b < .02f) return;
        using var p = PolyPath(Wider(at, off)); using var pen = new Pen(A(ArtworkTheme.Fade(Color.White, .62f * b)), wide) { LineJoin = LineJoin.Miter };
        g.DrawPath(pen, p);
    }

    // ---- work that goes on ----
    (string Detail, float Frac, string Eta)? _job; double _jobCame = -9, _jobLeft = -1; bool _jobDone; float _jobUp;
    /// <summary>what the help bar shows of it: it comes up from below, and goes there again; what got to its end is said to be done first
    /// (Up: how far it stands in the bar; Done: for how long it has been)</summary>
    (string Detail, float Frac, string Eta, float Up, float Done)? JobStrip((string Detail, float Frac, string Eta)? now)
    {
        if (now is { } going)
        {
            if (_job == null) _jobCame = Now;
            _job = going; _jobLeft = -1;
            _jobUp = Lively ? ArtworkTheme.Ease(Clamp01((float)(Now - _jobCame) / .18f)) : 1;
            return (going.Detail, going.Frac, going.Eta, _jobUp, 0);
        }
        if (_job is not { } last) return null;
        if (_jobLeft < 0) { _jobLeft = Now; _jobDone = last.Frac >= .995f && !HasPrompt; if (_jobDone) Sound(MenuSound.Done); }   // (a question that comes with the end may say that it failed)
        float gone = (float)(Now - _jobLeft), stay = _jobDone ? 1.6f : 0;
        if (!Awake || gone >= stay + .15f) { _job = null; _jobUp = 0; return null; }
        _jobUp = 1 - ArtworkTheme.Ease(Clamp01((gone - stay) / .15f));
        return _jobDone ? ("Done", 1, "", _jobUp, gone + .001f) : (last.Detail, last.Frac, last.Eta, _jobUp, 0);
    }

    // ---- pictures ----
    /// <summary>a picture on a page: one flat mark in one colour on a plain ground. It lands when it is new (`since` seconds ago)
    /// and then floats a little. Drawn straight on the window, never into a kept picture.</summary>
    internal void LivingMark(Graphics g, string kind, float cx, float cy, float size, Color c, float since = 9)
    {
        float k = !Lively ? 1 : .8f + .2f * Land(since / .28f), t = Lively ? (float)(Now % 1000) : 0, live = Life;
        float dy = size * .02f * live * MathF.Sin(t * MathF.Tau / 3.6f), lean = .022f * live * MathF.Sin(t * MathF.Tau / 5.2f), z = size * k / 48, a = z * MathF.Cos(lean), b = z * MathF.Sin(lean);
        var box = MarkBox(kind); float mx = box.X + box.Width / 2, my = box.Y + box.Height / 2;   // (about the middle of what is seen of it)
        DrawMark(g, kind, new Turn(a, b, cx - a * mx + b * my, cy + dy - b * mx - a * my).At, ArtworkTheme.Fade(c, Lively ? Clamp01(since / .1f) : 1));
    }

    // ---- along the top bar ----
    string[] TopPages => _friends == null ? ["play", "mods", "news", "settings", "profile"] : ["play", "mods", "news", "friends", "settings", "profile"];
    /// <summary>L / R and Page Up / Page Down: the page before or after this one in the top bar</summary>
    bool StepTopBar(Key key)
    {
        if (key is not (Key.PageUp or Key.PageDown)) return false;
        int at = Array.IndexOf(TopPages, _view switch { "rooms" => "settings", "friends_blocked" => "friends", "replay" => "profile", ModsHome or "mods_browser" or "setup_modding" or "presets" or DownloadsPage => "mods", _ => _view }), to = at + (key == Key.PageUp ? -1 : 1);
        if (at < 0) return false;
        if (to < 0 || to >= TopPages.Length) { _navBump = (Now, to < 0 ? -1 : 1); EdgeSound(key); return true; }
        Activate("nav:" + TopPages[to]); _keys = true;
        return true;
    }
    (double At, int Way) _navBump = (-9, 0);

    // The arrow under the open page's name runs along the bar to the next one.
    float _navTo = -1, _navFrom; double _navAt = -9;
    float NavPlace(float x)
    {
        if (_navTo < 0 || !Lively) { _navTo = _navFrom = x; _navAt = -9; return x; }
        float Shown() => _navFrom + (_navTo - _navFrom) * ArtworkTheme.Ease(Clamp01((float)(Now - _navAt) / .2f));
        if (Math.Abs(x - _navTo) > 1) (_navFrom, _navTo, _navAt) = (Shown(), x, Now);
        float p = (float)(Now - _navBump.At) / BumpTime;
        return Shown() + (p > 0 && p < 1 ? _navBump.Way * 7 * _s * MathF.Sin(MathF.PI * MathF.Sqrt(p)) : 0);
    }

    // ---- opening the launcher ----
    // The picture in the middle lands on a black page first; then the panels come in under it and the bars from above and below.
    const float LeadTime = .5f;
    float _lead;   // (how long the panels wait for it; 0 on every later visit)
    float Lead => (float)(Now - _shownAt);
    /// <summary>how far a bar is still off the window: 1 at the start, 0 once it is in</summary>
    float BarAway => _lead <= 0 || !Lively ? 0 : 1 - ArtworkTheme.Ease(Clamp01((Lead - _lead) / .28f));
    // A stripe of light runs over the picture once it has landed.
    void LandingLight(Graphics g, float cx, float cy, float r) => Shine(g, cx, cy, r, (Lead - .24f) / .34f, .85f);
    // While nothing happens on Play, one runs over it now and then.
    void IdleLight(Graphics g, float cx, float cy, float r, float since) { if (since > 3) Shine(g, cx, cy, r, (since - 3) % 5.5f / .7f, .5f); }
    void Shine(Graphics g, float cx, float cy, float r, float p, float bright)
    {
        if (p <= 0 || p >= 1 || !Lively) return;
        using var round = new GraphicsPath(); round.AddEllipse(new RectangleF(cx - r, cy - r, 2 * r, 2 * r));
        var st = g.Save(); g.SetClip(round, CombineMode.Intersect);
        float x = cx - 2.1f * r + 4.2f * r * p, w = r * .42f, lean = r * .5f; Color c = ArtworkTheme.Fade(Color.White, bright * MathF.Sin(MathF.PI * p));
        Poly(g, c, (x + lean, cy - r), (x + lean + w, cy - r), (x - lean + w, cy + r), (x - lean, cy + r));
        Poly(g, c, (x + lean + w * 1.3f, cy - r), (x + lean + w * 1.5f, cy - r), (x - lean + w * 1.5f, cy + r), (x - lean + w * 1.3f, cy + r));
        g.Restore(st);
    }
    // How far something is, moving on to each new number instead of jumping there.
    string _jobOf = ""; float _jobFrom, _jobTo; double _jobAt = -9;
    float JobShown(PlayMenu m)
    {
        if (m.Percent < 0) return -1;
        float now = _jobFrom + (_jobTo - _jobFrom) * ArtworkTheme.Ease(Clamp01((float)(Now - _jobAt) / .6f));
        if (!Lively || _jobOf != m.Id || m.Percent < _jobTo) { _jobOf = m.Id; _jobFrom = _jobTo = now = m.Percent; }
        else if (m.Percent != _jobTo) { _jobFrom = now; _jobTo = m.Percent; _jobAt = Now; }
        return now;
    }
    // The part of a tile that is done: from its left side, the edge turning from that side's slope to the right one's.
    static GraphicsPath Done((float X, float Y)[] at, float percent, bool curved)
    {
        float far = Math.Clamp(percent, 0, 100) / 100f, l = at.Min(p => p.X), r = at.Max(p => p.X), t = at.Min(p => p.Y), b = at.Max(p => p.Y);
        (float, float) Along((float X, float Y) a, (float X, float Y) b) => (a.X + (b.X - a.X) * far, a.Y + (b.Y - a.Y) * far);
        if (curved)
        {   // (HDR's: its upper left, upper right and lower right corner, then the round left side from below. The first percent lie along that side.)
            float high = at[3].Y - at[0].Y;
            var edge = at[3..].Append(at[0]).Select(p => { float down = (p.Y - at[0].Y) / high; return Along(p, (at[1].X + (at[2].X - at[1].X) * down, at[1].Y + (at[2].Y - at[1].Y) * down)); });
            return PolyPath([(l, b), .. edge, (l, t)]);
        }
        return at.Length == 4 ? PolyPath([(l, t), Along(at[0], at[1]), Along(at[3], at[2]), (l, b)]) : PolyPath([(l, t), (l + (r - l) * far, t), (l + (r - l) * far, b), (l, b)]);
    }
    /// <summary>a light that keeps passing over a tile while something is being done: over the part that is done, or all of it where that isn't known</summary>
    void WorkingLight(Graphics g, (float X, float Y)[] outline, float percent, bool curved)
    {
        if (!Lively || JobRests) return;   // (Pace.cs)
        float far = percent < 0 ? 1 : Math.Clamp(percent, 0, 100) / 100f, l = outline.Min(p => p.X), r = outline.Max(p => p.X), t = outline.Min(p => p.Y), b = outline.Max(p => p.Y), h = b - t;
        KeepsMoving(); float p = (float)(Now % 2.2) / 1.3f; if (p >= 1 || far <= 0) return;
        using var path = PolyPath(outline); var st = g.Save(); g.SetClip(path, CombineMode.Intersect);
        if (percent >= 0)
        {
            using var done = Done(outline, percent, curved);
            g.SetClip(done, CombineMode.Intersect);
        }
        float wide = 90 * _s, lean = h * .22f, x = l - wide - lean + (r - l + 2 * (wide + lean)) * ArtworkTheme.Ease(p); Color c = ArtworkTheme.Fade(Color.White, percent < 0 ? .1f : .2f);
        Poly(g, c, (x + lean, t), (x + lean + wide, t), (x - lean + wide, b), (x - lean, b));
        Poly(g, c, (x + lean + wide * 1.25f, t), (x + lean + wide * 1.45f, t), (x - lean + wide * 1.45f, b), (x - lean + wide * 1.25f, b));
        g.Restore(st);
    }
    // Past its size and back, like something that lands.
    static float Land(float p) { p = Clamp01(p) - 1; return 1 + p * p * (2.4f * p + 1.4f); }
}
