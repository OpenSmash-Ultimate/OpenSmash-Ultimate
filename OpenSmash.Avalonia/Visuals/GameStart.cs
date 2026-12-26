// The screen between Play and the game: a round shutter closes on the page, and the picture stays with the way to it round its rim. It is
// still closed when the launcher comes back after the game, and opens on the page the game was started from.
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    double _startAt = -9, _openedAt = -9; bool _startOn, _behindGame; float _startReached; double _startUsual; Color _startColor;
    /// <summary>Cancel was pressed: what runs now is let finish, then the page is back</summary>
    internal bool StartStopping;
    /// <summary>the start can still be stopped (not once another program than this one has the game)</summary>
    internal bool StartCanStop = true;
    /// <summary>the game that starts is SSBU Arena's (Ranked): its own pace, colour and lines</summary>
    internal bool StartRanked;
    /// <summary>the game starts to show a replay (MainWindow.Replay.cs), which takes longer</summary>
    internal bool StartReplay;
    // The game is up, one of the two: the shutter stays shut.
    bool GameIsUp => GameRunning || StartRanked && Arena.State is { Kind: OpenSmash.Core.Arena.ArenaStateKind.Playing, Play: not { Exited: true } };

    // Seconds the last start here took, from Play to the game's window (build/work/start_seconds.txt): the ring's pace.
    string? StartFile => Project?.PathIn("build", "work", StartRanked ? "start_seconds_ranked.txt" : StartReplay ? "start_seconds_replay.txt" : "start_seconds.txt");
    void StartBegins()
    {
        _startingAt = Now; _startReached = 0; _behindGame = false; _startUsual = 0;
        try { if (StartFile is { } file && File.Exists(file) && double.TryParse(File.ReadAllText(file).Trim(), CultureInfo.InvariantCulture, out double took)) _startUsual = Math.Clamp(took, 1, 300); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>the game's window is there: the ring closes, and the shutter stays shut until the game is over</summary>
    internal void GameOpened()
    {
        double took = Now - _startingAt; _openedAt = Now; _behindGame = true;
        StartingGame = false;
        try { if (StartFile is { } file) { Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllText(file, took.ToString("0.0", CultureInfo.InvariantCulture) + "\n"); } }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>shown although the game runs (its news asked for a page): the shutter opens</summary>
    internal void InFrontOfGame() => _behindGame = false;

    // How much of the ring is filled: nine tenths in the time the last start took, then ever slower, and full once the window is there.
    // It never goes back.
    float StartShare()
    {
        double t = Now - _startingAt, usual = _startUsual > 0 ? _startUsual : 15;
        // (SSBU Arena says how far its longest step is, the shaders')
        float share = StartStep is { Indeterminate: false } step ? .9f * (float)Math.Clamp(step.Percent / 100, 0, 1) : t < usual ? (float)(.9 * t / usual) : 1 - .1f * (float)Math.Exp(-(t - usual) / usual);
        _startReached = Math.Max(_startReached, Math.Min(share, .98f));
        return _behindGame ? _startReached + (1 - _startReached) * (Lively ? ArtworkTheme.Ease(Clamp01((float)(Now - _openedAt) / .2f)) : 1) : _startReached;
    }

    OpenSmash.Core.Arena.ArenaProgress? StartStep => StartRanked ? Arena.State.Progress : null;

    // The line under the name: what takes long now, and that a start takes longer than it did.
    string StartSays()
    {
        double t = Now - _startingAt;
        if (_behindGame) return "";
        if (OperationRunning && t > 1.5) return _operationLabel;
        if (StartStep is { } step && (t > 1.5 || !step.Indeterminate))
        {
            string does = OpenSmash.Launcher.UiLocale.Text(OpenSmash.Core.Arena.ArenaText.Phase(step.Phase, true));
            if (step.Indeterminate) return does;
            string left = step.EtaSeconds is not > 0 ? "" : "  \u00B7  " + (step.EtaSeconds < 90 ? OpenSmash.Launcher.UiLocale.Text("less than 2 min left") : OpenSmash.Launcher.UiLocale.Format("about {0} min left", Math.Round(step.EtaSeconds.Value / 60)));
            return does + "  " + (int)Math.Floor(step.Percent) + "%" + left;
        }
        return _startUsual > 0 && t > Math.Max(8, _startUsual * 1.8) ? "Taking longer than last time" : StartReplay && t > 3 ? "The replay starts by itself." : t > 25 ? "Still starting" : "";
    }

    void PaintStarting(Graphics g, int W, int H)
    {
        if (_behindGame && !GameIsUp) _behindGame = false;
        bool on = (StartingGame || _behindGame) && !HasPrompt;
        if (on != _startOn) { (_startOn, _startAt) = (on, Now); if (on) Sound(MenuSound.Start); else _warmOnce.Clear(); /* (Memory.cs let go of the pictures for the game) */ if (on) _startColor = PanelColor(StartRanked ? "arena" : HdrLaunch ? "hdr" : LaunchMode == "vanilla" ? "vanilla" : "mods"); }
        float t = (float)(Now - _startAt), p = Lively ? Clamp01(t / (on ? .38f : .3f)) : 1;
        if (!on && p >= 1) return;
        float s = _s, top = HeaderH * s, cx = W / 2f, cy = top + (H - top) * .43f, far = MathF.Sqrt(cx * cx + MathF.Pow(Math.Max(cy - top, H - cy), 2)), r = 128 * s;
        // (the hole starts just outside the corners: any wider, and nothing would be seen to happen at first)
        float shut = on ? p * p : 1 - p * p, open = far * (1 - shut);
        if (on) _hits.Clear();   // (nothing of the page under it can be pressed or lights up)
        var clip = g.Save(); g.SetClip(new RectangleF(0, top, W, H - top));
        // (the page is seen through a round hole that closes: a very wide ring, which a graphics card draws by itself. The window with a
        // hole cut out of it would pass through the processor in every frame)
        if (open > 1) { float past = far + 4; using var ring = new Pen(Color.Black, past - open); g.DrawEllipse(ring, cx - (open + past) / 2, cy - (open + past) / 2, open + past, open + past); }
        else { using var b = new SolidBrush(Color.Black); g.FillRectangle(b, 0, top, W, H - top); }
        float come = on ? Clamp01((t - .35f) / .2f) : 1 - Clamp01(t / .12f); if (!Lively) come = on ? 1 : 0;
        if (come > 0)
        {
            float k = on ? .8f + .2f * Land(come) : Lively ? Math.Max(.01f, come * (2 - come)) : 1; var st = PushFade(g, on ? Clamp01(come * 5) : 1, 0);   // (it comes once the hole is smaller than itself)
            g.TranslateTransform(cx - cx * k, cy - cy * k); g.ScaleTransform(k, k);
            void Disc(float q, Color c) { using var b = new SolidBrush(A(c)); g.FillEllipse(b, cx - q, cy - q, 2 * q, 2 * q); }
            float rim = 17 * s, wide = 9 * s; Disc(r + rim, Color.White);
            using (var round = new GraphicsPath())
            {
                round.AddEllipse(new RectangleF(cx - r, cy - r, 2 * r, 2 * r)); var inner = g.Save(); g.SetClip(round, CombineMode.Intersect);
                g.DrawImage(SceneImage(_startColor, 2 * r, 2 * r), new RectangleF(cx - r, cy - r, 2 * r, 2 * r), _alpha); g.Restore(inner);
            }
            // (the way there, round the picture)
            float q = r + rim + 12 * s, share = Math.Clamp(StartShare(), .02f, 1);
            using (var pen = new Pen(A(Color.FromArgb(255, 52, 54, 58)), wide)) g.DrawEllipse(pen, cx - q, cy - q, 2 * q, 2 * q);
            using (var path = new GraphicsPath()) using (var pen = new Pen(A(FrameYellow), wide)) { path.AddArc(cx - q, cy - q, 2 * q, 2 * q, -90, 360 * share); g.DrawPath(pen, path); }
            PaintName(g, StartStopping ? "Stopping" : "Starting the game", cx, cy + r + 88 * s, 34 * s, Color.White, 0, Color.Transparent);
            if (!StartStopping && StartSays() is { Length: > 0 } says)
                ArtworkTheme.Label(g, OpenSmash.Launcher.UiLocale.Text(says), FB(18 * s), A(Color.FromArgb(255, 176, 182, 190)), 0, cy + r + 112 * s, 32 * s, 0, StringAlignment.Center, W);
            PopFade(g, st);
        }
        // (a way out from the first second: a start that hangs would keep the launcher, and one pressed by mistake is not waited for)
        if (on && come >= 1 && StartingGame && StartCanStop && !StartStopping)
        {
            float w = 190 * s, h = 46 * s, x = cx - w / 2, y = Math.Min(H - h - 26 * s, cy + r + 160 * s);
            AddHit("play:stop", x, y, w, h);
            var st = PushFade(g, Lively ? Clamp01((t - .55f) / .12f) : 1, 0); PaintAnswer(g, new("play:stop", "Cancel"), x, y, w, h, AnswerPx * s); PopFade(g, st);
        }
        g.Restore(clip);
    }
}
