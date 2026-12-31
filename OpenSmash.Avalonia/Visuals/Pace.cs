// How often the window is painted. While something happens, every frame of the screen; then what breathes and floats goes on a
// little and comes to rest; and at rest the launcher does next to nothing. Behind other windows it rests at once.
using Avalonia.Controls;
using Avalonia.Threading;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    internal const double Full = 1.2, Living = 12;   // (seconds since the last thing happened)
    double _wokenAt; bool _resting; DispatcherTimer? _rest;
    internal int Painted;   // (tests/desktop/PaceChecks.cs)

    /// <summary>something has changed: it is painted, and what it sets moving is seen at the screen's own pace</summary>
    public new void InvalidateVisual() { _wokenAt = Now; base.InvalidateVisual(); if (_resting) { Rested(); NextFrame(); } }

    /// <summary>how far a job is: seen with the next frame, but it does not set a resting page moving again</summary>
    internal void TellProgress() { if (FrozenTime != null || !_resting) base.InvalidateVisual(); }

    /// <summary>1 while what is selected breathes and pictures float, 0 once they rest</summary>
    float Life => _calm ? 0 : FrozenTime != null ? 1 : Plain ? 0 : SetupBusy && !JobRests ? 1 : SetupBusy || ArenaInstalls ? Clamp01((float)(Full - (Now - _wokenAt)) / .4f) : Clamp01((float)(Living - (Now - _wokenAt)) / 1.5f);

    /// <summary>called while painting by what goes on by itself until its work is done (a bar that runs, a light over a job): it is
    /// not left standing when the rest of the page comes to rest</summary>
    void KeepsMoving() => _movesAt = Now;
    double _movesAt = -9;

    // ---- a PC that cannot keep up ----
    // Two processor cores without a graphics card manage 30 to 50 frames a second in a window of 1920x1080, and what floats and breathes
    // then takes all they have for 12 s after every key. Such a PC does without it: menus still open and close with their moves, and
    // the page is at rest as soon as they are done.
    /// <summary>nothing floats or breathes, and a menu is flown into at half the points where the processor paints it</summary>
    internal bool Plain { get; private set; }
    /// <summary>OPENSMASH_MOTION=full or plain: chosen by hand (and less: Calm.cs). (tests/desktop: full, a test's own frames come as slowly as it makes them)</summary>
    internal static string Motion = Environment.GetEnvironmentVariable("OPENSMASH_MOTION") ?? "";
    const int Judged = 40; const double Late = 1 / 45.0;
    int _frames, _late; double _frameAt = -9; bool _again;
    // (every frame that follows on another at the screen's own pace. Not while the launcher opens, a game starts or something is being
    // built: then the computer is busy with that, however fast it is. Three quarters of them have to be late, so that a few pictures that are made do not count)
    void Judge()
    {
        double took = Now - _frameAt; _frameAt = Now;
        if (Motion == "full" || FrozenTime != null) return;
        if (Motion == "plain") { Plain = true; return; }
        if (_loadOn || GameRunning || IsInstaller || ArenaInstalls || Now - _shownAt < 3 || took > .5 || TopLevel.GetTopLevel(this) is not Window { IsActive: true }) return;
        _frames++; if (took > Late) _late++;
        if (_frames < (Plain ? 3 : 1) * Judged) return;
        // (once it may have been something else that kept the PC busy, and it all comes back. A second time it stays: no to and fro)
        if (!Plain) Plain = _late * 4 >= _frames * 3; else if (!_again && _late * 10 <= _frames) (Plain, _again) = (false, true);
        _frames = _late = 0;
    }
    double _madeAt = -9;   // (when a kept picture was last made: more are waiting, one a frame, PlayArtwork.cs)

    /// <summary>beside an install of SSBU Arena the page is painted twice a second: by the processor, on a slow PC, and behind other windows.
    /// The light over the tile is left out there (Feel.cs): in steps of half a second it looked as if the launcher hung. Setup's pages
    /// while something is built or downloaded: the same (SetupMenu.cs SetupPace).</summary>
    bool JobRests => (ArenaInstalls || SetupBusy) && (Plain || !WindowFrame.OnCard || TopLevel.GetTopLevel(this) is Window { IsActive: false });

    // Seconds between two frames: 0 is as fast as the screen.
    double Pace()
    {
        double since = Now - _wokenAt; bool front = TopLevel.GetTopLevel(this) is not Window w || w.IsActive;
        bool busy = _loadOn || Now - _movesAt < 1;
        if (StartingGame) return 0;
        if (GameRunning) return since < Full && front ? 0 : 10;   // (and nothing is painted behind the game: Tick)
        if (SetupBusy) return SetupPace(since, front);   // (SetupMenu.cs)
        if (!front && ReplayReady && _replayPlays && TopLevel.GetTopLevel(this) is Window { WindowState: not WindowState.Minimized }) return WindowFrame.OnCard ? 1 / 60.0 : 1 / 30.0;   // (a match is watched, also beside another window)
        if (since < Full) return front ? 0 : 1 / 30.0;
        if (ArenaInstalls) return JobRests || !busy ? .5 : 1 / 60.0;   // (SSBU Arena is being built, or its shaders made: the processor is theirs, but the light over its tile is seen to pass)
        if (front && Plain && since < Living && Now - _madeAt < .1) return 1 / 30.0;
        if (Pacing == "every" && front && since < Living) return 0;
        if (front && (busy || since < Living && !Plain)) return Plain || !WindowFrame.OnCard ? 1 / 30.0 : 1 / 60.0;   // (painted by the processor, 60 took more than one of it)
        return busy ? .25 : front ? 2 : 10;
    }

    /// <summary>OPENSMASH_PACE=timer: what floats is paced by a timer, as before, and not by the screen's own frames; every: it is painted in
    /// every frame of the screen (tests/desktop --handover compares them)</summary>
    internal static string Pacing = Environment.GetEnvironmentVariable("OPENSMASH_PACE")?.ToLowerInvariant() ?? "";
    static bool ByTimer => Pacing is "timer" or "render";   // (render: tried, the timer before all that waits)
    double _screenAt = -9; bool _leftOut; readonly double[] _apart = new double[8]; int _apartN;
    // What floats and breathes is painted about 60 times a second (30 by the processor), on a screen that may show 165. A timer of 1/60 s
    // did that unevenly: Avalonia's render thread waits for the screen's next refresh before it draws, and on a laptop whose screen
    // slows down while nothing new is shown (a Windows laptop with an RTX 50 card: 5 ms until the next refresh after a frame was drawn, 10 after one without,
    // 12 to 17 after two) the frames came 8 to 30 ms apart, and in every second menu one came after 30 to 45. The timer itself was
    // late as well: Avalonia puts off what it wakes while anything else waits in the window's queue, by 10 ms or more each time.
    // So the screen's own frames go on, and on a fast screen every second one is left out, never two in a row. Fast: one of the
    // last eight came sooner than 0.57 of the pace after the one before (above 105 Hz; 53 for the processor). One that is left out
    // hands the window nothing new, so nothing is drawn or shown for it. Tried and worse there: leaving out by the time since the
    // last painted frame (two in a row: 155 to 184 late frames in 90 menus), and by the time since the frame before alone (after
    // one left out that is 10 ms, so two were painted, then one left out: 6 and 21 ms apart in turn).
    void Paced()
    {
        TopLevel.GetTopLevel(this)?.RequestAnimationFrame(_ =>
        {
            if (!_animating) return;
            double now = Now, pace = Pace(); _apart[_apartN++ % _apart.Length] = now - _screenAt; _screenAt = now;
            if (pace > 0 && pace < .1 && !ByTimer && !_leftOut && _apartN >= _apart.Length && _apart.Min() < pace * .57)
            {
                _leftOut = true; FrameLog.Note?.Invoke("left out");
                // (an empty hand-over: without one the next frame would be called by a timer of Avalonia's, 16 ms later)
                Avalonia.Rendering.Composition.ElementComposition.GetElementVisual(this)?.Compositor.RequestCommitAsync();
                Paced(); return;
            }
            _leftOut = false;
            if (pace == 0) { FrameLog.Note?.Invoke("frame"); Judge(); } else { FrameLog.Note?.Invoke("paced"); _frameAt = -9; }
            FrameLog.Note?.Invoke("tick"); Tick(); NextFrame(); FrameLog.Note?.Invoke("ticked");
        });
    }

    void NextFrame()
    {
        if (!_animating) return;
        double pace = Pace();
        if (pace > 0 && pace < .1 && !ByTimer) { Paced(); return; }
        if (pace > 0)
        {
            _frameAt = -9;   // (a timer, not a frame of the screen: those would go on 60 to 165 times a second for nothing. And one that nothing is painted
            // in is followed by the next only 1/60 s later: skipping those until it was time gave 33 a second in place of 60)
            _resting = true;
            if (_rest == null) { _rest = new DispatcherTimer(Pacing == "render" ? DispatcherPriority.Render : DispatcherPriority.Background); _rest.Tick += (_, _) => Waken(); }
            FrameLog.Note?.Invoke("timer set");
            if (pace >= 2 && (!Plain || Now - _wokenAt > Living)) GiveBack(_wokenAt);   // (a slow PC rests sooner, and needs what it freed at the next key)
            _rest.Interval = TimeSpan.FromSeconds(pace < .1 && OperatingSystem.IsWindows() ? pace - .005 : pace);   // (Windows' own timer goes in steps of 1/64 s, up from what is asked)
            _rest.Start(); return;
        }
        Paced();
    }
    // Linux keeps what a program has freed, in case it asks again: after 200 s of random use 427 MB stayed at rest and 325 when
    // minimized, 279 and 148 when it is asked for them. Once each time the launcher comes to rest or out of sight, and beside
    // the window (0.6 to 6 ms).
    double _givenBack = -9;
    void GiveBack(double since)
    {
        if (_givenBack == since || !OperatingSystem.IsLinux() || FrozenTime != null) return;
        _givenBack = since; Task.Run(() => { try { malloc_trim(0); } catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { } });   // (musl has none)
    }
    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "malloc_trim")] static extern int malloc_trim(nuint keep);

    void Waken() { FrameLog.Note?.Invoke("timer"); Rested(); if (!_animating) return; Tick(); NextFrame(); }
    void Rested() { _rest?.Stop(); _resting = false; }
}
