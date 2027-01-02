// Work under way in setup, the first download and the build alike: a round picture with the way there round its rim, the steps as rows,
// what stopped it, and the log on a tab of its own.
using System.Drawing;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    // One line of the list. State: wait, run, done, skip, dry, fail, stop (by the player); Share: how far this step is, or less than 0 when that is not known.
    readonly record struct SetupStep(string Title, string State, string End, float Share = -1);

    // The picture: OpenSmash's mark on the page's colour, green when it is done and red when it stopped. `share` less than 0: not known.
    void PaintSetupRing(Graphics g, float cx, float cy, float r, float share, bool? ended)
    {
        float s = _s, since = ended == null || !Lively ? 9 : (float)(Now - _setupEndAt), rim = r * .11f, wide = r * .13f, q = r + rim + wide * .5f + 3 * s, k = ended == true ? .9f + .1f * Land(since / .3f) : 1;
        Color c = Vivid(ended == true ? SetupGreen : ended == false ? SetupRed : PageColor());
        var st = g.Save(); g.TranslateTransform(cx - cx * k, cy - cy * k); g.ScaleTransform(k, k);
        void Disc(float d, Color fill, float down = 0) { using var b = new SolidBrush(A(fill)); g.FillEllipse(b, cx - d, cy - d + down, 2 * d, 2 * d); }
        Disc(q + wide / 2 + 3 * s, Color.FromArgb(34, 0, 0, 0), 5 * s); Disc(q + wide / 2 + 3 * s, OptInk); Disc(q - wide / 2, Color.White); Disc(r, c);
        // (a lighter slanted stripe over the disc, as on the other menus' pictures)
        using (var round = new GraphicsPath())
        {
            round.AddEllipse(new RectangleF(cx - r, cy - r, 2 * r, 2 * r)); var clip = g.Save(); g.SetClip(round, CombineMode.Intersect);
            Poly(g, ArtworkTheme.Fade(Color.White, .13f), (cx - r * .1f, cy - r), (cx + r * .75f, cy - r), (cx + r * .1f, cy + r), (cx - r * .75f, cy + r)); g.Restore(clip);
        }
        LivingMark(g, "vanilla", cx, cy, r * 1.2f, A(Color.White));
        void Arc(float from, float sweep, Color ink) { using var path = new GraphicsPath(); using var pen = new Pen(A(ink), wide); path.AddArc(cx - q, cy - q, 2 * q, 2 * q, from, sweep); g.DrawPath(pen, path); }
        Color way = ended == false ? Color.FromArgb(255, 236, 92, 80) : ended == true ? Color.FromArgb(255, 92, 210, 120) : Color.FromArgb(255, 255, 214, 50);
        if (share < 0) Arc(Awake ? (float)(Now % 1.4 / 1.4 * 360) - 90 : -90, 80, way);
        else
        {
            float sweep = 360 * Glide("setup:ring", Math.Clamp(share, 0, 1), 6);
            if (sweep > .5f) Arc(-90, Math.Min(359.9f, sweep), way);
            // (a glint runs along what is done, so that a long step does not look stuck)
            float glint = (float)(Now % 2.6 / 1.5);
            if (_running && Lively && glint < 1 && sweep > 6) Arc(-90 + (sweep - Math.Min(22, sweep)) * glint, Math.Min(22, sweep), ArtworkTheme.Fade(Color.White, .7f * Life * MathF.Sin(MathF.PI * glint)));
        }
        if (ended == true) Shine(g, cx, cy, r, (since - .18f) / .5f, .8f);
        g.Restore(st);
        if (ended == true && since < .45f)
        {   // (a ring of light goes out from it)
            float p = since / .45f, d = q + wide + 70 * s * ArtworkTheme.Ease(p); using var pen = new Pen(ArtworkTheme.Fade(SetupGreen, .55f * (1 - p)), 9 * s * (1 - p) + 1); g.DrawEllipse(pen, cx - d, cy - d, 2 * d, 2 * d);
        }
    }

    // What is under the picture: how far, and one or two lines.
    void PaintSetupShare(Graphics g, float cx, float y, float w, string large, string line, string small, bool bad)
    {
        float s = _s, px = 58 * s; px = Math.Min(px, px * w / Math.Max(1, NameWidth(large, px)));
        PaintName(g, large, cx, y + 26 * s, px, OptInk, 0, Color.Transparent);
        void Line(string text, float at, float size, Color c, bool bold)
        {
            if (text == "") return;
            var (f, shown) = FitNav(g, text, size, w, bold); ArtworkTheme.Label(g, shown, f, A(c), cx - w / 2, at, 24 * s, 0, StringAlignment.Center, w);
        }
        Line(line, y + 66 * s, 18 * s, OptInk, true); Line(small, y + (line == "" ? 66 : 92) * s, 16 * s, bad ? SetupRed : ArtworkTheme.Muted, bad);
    }

    // The steps in the room there is: those round the one under way when there are too many.
    void PaintSetupSteps(Graphics g, IReadOnlyList<SetupStep> steps, float x, float y, float w, float room, float most = 48)
    {
        float s = _s, pitch = Math.Clamp(room / Math.Max(1, steps.Count), 37 * s, most * s), h = pitch - Math.Min(9 * s, pitch * .2f); int fit = Math.Max(1, (int)((room + 9.5f * s) / pitch));
        int focus = 0; for (int i = 0; i < steps.Count; i++) if (steps[i].State is "run" or "fail" or "stop") { focus = i; break; } else if (steps[i].State != "wait") focus = i;
        int first = Math.Clamp(focus - fit / 2, 0, Math.Max(0, steps.Count - fit)), last = Math.Min(steps.Count, first + fit);
        for (int i = first; i < last; i++) { var st = PushIn(g, i - first); PaintSetupStep(g, i, steps[i], x, y + (i - first) * pitch, w, h); PopFade(g, st); }
        if (steps.Count > fit) ArtworkTheme.Label(g, OpenSmash.Launcher.UiLocale.Format("Steps {0} to {1} of {2}", first + 1, last, steps.Count), FB(14 * s), A(ArtworkTheme.Muted), x, y + (last - first) * pitch - 4 * s, 22 * s, 0, StringAlignment.Far, w);
    }
    float _gearTurn;
    void PaintSetupStep(Graphics g, int n, SetupStep step, float x, float y, float w, float h)
    {
        float s = _s, end = Math.Min(170 * s, w * .32f), split = x + w - end; string state = step.State;
        Still(g, $"step:{n}:{step.Title}:{state}", x, y, w, h, 8 * s, (d, l, t) =>
        {
            float at = l + w - end, cut = h * .42f; bool wait = state == "wait";
            OptEdge(d, l, t, w, h, wait ? .35f : 1);
            using (var b = new SolidBrush(wait ? ArtworkTheme.Mix(OptPale, ArtworkTheme.Bg, .4f) : state is "run" or "fail" or "stop" ? Color.White : OptPale)) d.FillRectangle(b, l, t, w, h);
            using var p = PolyPath((l, t), (at + cut / 2, t), (at - cut / 2, t + h), (l, t + h));
            Color dark = state switch { "run" => Vivid(PageColor()), "fail" => Vivid(SetupRed), "wait" => ArtworkTheme.Mix(OptPale, ArtworkTheme.Bg, .1f), _ => OptSlate };
            using (var b = new SolidBrush(dark)) d.FillPath(b, p);
            if (!wait) { var clip = d.Save(); d.SetClip(p, CombineMode.Intersect); Hatch(d, l, t, w - end + cut, h, state == "run" ? .1f : .055f, 7); d.Restore(clip); }
        });
        float cy = y + h / 2, z = h * .5f, mx = x + h * .72f, cut = h * .42f;
        // (a step that has just begun or ended flashes, and its mark lands)
        string key = n + ":" + step.Title; if (!_stepSeen.TryGetValue(key, out var seen) || seen.State != state) _stepSeen[key] = seen = (state, seen.State == null ? -9 : Now);
        float fresh = Lively ? Clamp01((float)(Now - seen.At) / .25f) : 1, pop = state == "run" ? 1 : .4f + .6f * Land(fresh);
        if (fresh < 1) { using var p = PolyPath((x, y), (split + cut / 2, y), (split - cut / 2, y + h), (x, y + h)); using var b = new SolidBrush(A(ArtworkTheme.Fade(Color.White, .55f * (1 - fresh)))); g.FillPath(b, p); }
        if (state == "run" && step.Share > 0)
        {   // (how far this step is, lighter over its name)
            float share = Glide("setup:step" + n, Math.Clamp(step.Share, 0, 1), 8), to = x + (split - x) * share;
            using var p = PolyPath((x, y), (split + cut / 2, y), (split - cut / 2, y + h), (x, y + h)); var clip = g.Save(); g.SetClip(p, CombineMode.Intersect);
            Poly(g, ArtworkTheme.Fade(Color.White, .24f), (x, y), (to + cut / 2, y), (to - cut / 2, y + h), (x, y + h)); g.Restore(clip);
        }
        Color ink = state == "wait" ? ArtworkTheme.Fade(OptInk, .55f) : Color.White;
        if (state == "wait") PaintName(g, (n + 1).ToString(), mx, cy, 16 * s, ink, 0, Color.Transparent);
        else if (state == "run")
        {   // (a gear that turns)
            if (Lively && Life > 0) _gearTurn = (float)(Now % 4 / 4 * Math.Tau);   // (it stands still on a page that rests: once a second would be a jerk)
            float turn = Lively ? _gearTurn : 0, a = z * 1.1f / 48 * MathF.Cos(turn), b = z * 1.1f / 48 * MathF.Sin(turn);
            DrawMark(g, "gear", new Turn(a, b, mx - 24 * a + 24 * b, cy - 24 * b - 24 * a).At, A(ink));
        }
        else DrawMarkIn(g, state switch { "fail" => "opt:warn", "stop" => "opt:pause", "skip" => "skip", "dry" => "about", _ => "check" }, mx - z * pop / 2, cy - z * pop / 2, z * pop, A(state == "done" ? Color.FromArgb(255, 104, 224, 134) : ink));
        float left = x + h * 1.4f, npx = 19 * s, room = split - left - 16 * s; string title = UiLocaleText(step.Title);
        npx *= Math.Clamp(room / Math.Max(1, WordWidth(title, npx)), .74f, 1);
        while (title.Length > 2 && WordWidth(title, npx) > room) title = title.TrimEnd('\u2026')[..^1].TrimEnd() + "\u2026";
        PaintWord(g, title, left + WordWidth(title, npx) / 2, cy, npx, ink, state == "run" ? 1 : 0);
        if (step.End == "") return;
        float ex = split + cut / 2, er = x + w - ex, epx = 17 * s; epx *= Math.Min(1, (er - 16 * s) / Math.Max(1, NameWidth(step.End, epx)));
        PaintName(g, step.End, ex + er / 2, cy, epx, state == "fail" ? SetupRed : state is "run" or "stop" ? OptInk : ArtworkTheme.Fade(OptInk, .72f), 0, Color.Transparent);
    }

    // The scripts write for a console: on the page the card says that it is an error, the log is another tab and a button runs it again.
    internal static string ForThePage(string error)
    {
        error = System.Text.RegularExpressions.Regex.Replace(error.Trim(), "^(ERROR|FAILED): *", "").Replace(" (see above)", " (see the log)");
        // (the setup's look at the folders ends in how to name another one on a command line; the page has a button for that)
        if (System.Text.RegularExpressions.Regex.Match(error, @"^The \w+ folder is not usable \((?<why>.+)\)\. Name it with --.+$", System.Text.RegularExpressions.RegexOptions.Singleline) is { Success: true } folder)
        {
            error = folder.Groups["why"].Value; int problem = error.LastIndexOf("Problem: ", StringComparison.Ordinal); if (problem >= 0) error = error[(problem + 9)..];
            error = char.ToUpperInvariant(error[0]) + error[1..];
        }
        return System.Text.RegularExpressions.Regex.Replace(error, @"\brun this again\b", "resume");
    }

    // What the player can do something about, said plainly in place of a program's own words; "" for anything else. The report and the
    // log keep the error as it was.
    string _errShown = "";
    string SetupTrouble()
    {
        var said = _log.Skip(Math.Max(0, _log.Count - 400)).Append(_errMsg).ToList();
        if (!Installed && said.Any(OpenSmash.Core.Antivirus.Mentions) || OpenSmash.Core.Antivirus.Mentions(_errMsg)) return OpenSmash.Core.Antivirus.Advice.Replace("{0}", OpenSmash.Core.Antivirus.File(said));
        return said.Any(OpenSmash.Core.SmartAppControl.Mentions) ? OpenSmash.Core.SmartAppControl.FileAdvice.Replace("{0}", OpenSmash.Core.SmartAppControl.File(said)) : said.Any(DriveFull) ? "The drive is full. Free some space, then resume." : "";
    }
    // (0.6.5) The setup came to its end with no error, and the game is not there: never only "exit 0".
    string Unfinished() => Project is { } p && p.Platform == OpenSmash.Core.DesktopPlatform.Windows && !System.IO.File.Exists(p.PathIn("build", "ssbu.exe"))
        ? "The setup came to its end, but the game's program (build\\ssbu.exe) is not there. An antivirus may have taken it away: look in its protection history, then resume."
        : "The setup came to its end, but the game is not ready. The log says more. Resume goes on from what is missing.";
    internal static bool DriveFull(string line) => new[] { "No space left on device", "[Errno 28]", "WinError 112", "not enough space on the disk" }.Any(words => line.Contains(words, StringComparison.OrdinalIgnoreCase));

    // What stopped it, on a red card. Returns where it ends.
    float PaintSetupStop(Graphics g, float x, float y, float w, float most, string error, string hint, string title = "What stopped it", string mark = "opt:warn", Color? tone = null)
    {
        float s = _s, pad = 24 * s, iw = w - 2 * pad; var ef = FB(17 * s, true); var hf = FB(15.5f * s);
        float High(string text, Font f, float limit) => text == "" ? 0 : Math.Min(limit, g.MeasureString(OpenSmash.Launcher.UiLocale.Text(text), f, (int)iw).Height + 4 * s);
        // (a compiler's error can be long: smaller then, and cut at a word when that is not enough; the log has all of it)
        float limit = most - 90 * s; float Tall(string text) => g.MeasureString(text, ef, (int)iw).Height + 4 * s;
        error = OpenSmash.Launcher.UiLocale.Message(ForThePage(error));
        if (System.Text.RegularExpressions.Regex.IsMatch(error, "^[a-z]+ ")) error = char.ToUpperInvariant(error[0]) + error[1..];   // (the build's own begin small: they follow a name in its log)
        hint = OpenSmash.Launcher.UiLocale.Message(hint);
        if (Tall(error) > limit) ef = FB(14.5f * s);
        if (Tall(error) > limit)
        {
            var words = error.Split(' '); int from = 1, to = words.Length;
            while (from < to) { int mid = (from + to + 1) / 2; if (Tall(string.Join(' ', words[..mid]) + "\u2026") <= limit) from = mid; else to = mid - 1; }
            error = string.Join(' ', words[..from]) + "\u2026";
        }
        float eh = High(error, ef, most - 50 * s - 40 * s), hh = High(hint, hf, Math.Max(0, most - 50 * s - 52 * s - eh)), h = 50 * s + 20 * s + eh + (hh > 0 ? 10 * s + hh : 0) + 20 * s;
        OptCard(g, x, y, w, h, mark, title, tone ?? SetupRed);
        ArtworkTheme.DrawWrapped(g, error, ef, A(OptInk), x + pad - 2 * s, y + 70 * s, iw, eh);
        if (hh > 0) ArtworkTheme.DrawWrapped(g, hint, hf, A(ArtworkTheme.Muted), x + pad - 2 * s, y + 80 * s + eh, iw, hh);
        return y + h;
    }

    /// <summary>the setup stopped at the player's own files (the folder without the game, without its update, with another game's files ...):
    /// with the same files it stops again, so the folders come first and then Resume</summary>
    internal bool StoppedAtFiles => !_running && !_succeeded && !_halted && _jobKind == "install" && _steps.Any(x => x.State == "fail" && x.Title.Contains("game files", StringComparison.OrdinalIgnoreCase));

    void PaintBuild(Graphics g, int W, int H)
    {
        float s = _s; var (down, foot) = SetupSpan(H); float top = 158 * s + down, by = foot - 84 * s; var (x, w) = SetupColumn(W);
        bool over = !_running && !_succeeded, halted = over && _halted, failed = over && !halted, game = _jobKind == "install" && !_jobDry;
        string title = _stopping ? "Stopping the build" : _running ? _jobKind == "bootstrap" ? "Getting ready" : _jobKind == "update" ? "Updating" : _jobDry ? "Dry run" : "Building the game"
            : SetupWaits ? _shadersStopped ? "The shaders could not be prepared." : "Preparing the shaders" : _succeeded ? game ? "Game ready" : "Finished" : StoppedAtFiles ? "Check your game files" : "Build stopped";
        PaintSetupHead(g, W, title, null, ["Progress", "Log"], _logTab ? 1 : 0);
        if (_logTab) PaintSetupLog(g, x, top, w, by - 26 * s - top);
        else
        {
            // (while the build's own steps are shown, the installer's that come after it stand under them: the shaders, minutes of it, came out of nowhere)
            var listed = _outer == null ? _steps : _steps.Concat(_outer.SkipWhile(st => st.State != "run").Skip(1));
            var steps = listed.Select(st => new SetupStep(st.Title, st.State, st.State switch
            {
                "run" when st.Total > 0 && !st.EstP => st.Msg == "MB" ? Megabytes($"{OpenSmash.Launcher.UiLocale.Number(st.Done)} / {OpenSmash.Launcher.UiLocale.Number(st.Total)}") : $"{OpenSmash.Launcher.UiLocale.Number(st.Done)} / {OpenSmash.Launcher.UiLocale.Number(st.Total)}", "run" when st.T0 != null => FmtDur((OpenSmash.Core.SteadyClock.UtcNow - st.T0.Value).TotalSeconds),
                "skip" => "Skipped", "dry" => "Would run", "fail" or "stop" => "Stopped", "done" when st.Secs >= 1 => FmtDur(st.Secs), _ => "",
            }, st.Id == "shaders" ? (float)st.Share : st.Total > 0 ? (float)(st.Done / st.Total) : -1)).ToList();
            string left = "", took = Working ? OpenSmash.Launcher.UiLocale.Format("Elapsed {0}", FmtDur((OpenSmash.Core.SteadyClock.UtcNow - _jobStart).TotalSeconds)) : _jobEnd > _jobStart ? OpenSmash.Launcher.UiLocale.Format("Took {0}", FmtDur((_jobEnd - _jobStart).TotalSeconds)) : "";
            var now = Working ? _steps.FirstOrDefault(st => st.State == "run") : null;
            if (now is { Share: >= 0, Left: double said }) left = FmtLeft(said + ShadersToCome(now));   // (the build knows its files and this computer's pace)
            else if (now is { Total: > 0, Done: > 0, T0: { } from } && (now.Share < 0 || IsShaders(now)))
            {
                double part = Math.Clamp(now.Done / now.Total, 0, .999), gone = (OpenSmash.Core.SteadyClock.UtcNow - from).TotalSeconds;
                if (part >= .03 && gone >= 8) left = FmtLeft(gone * (1 - part) / part);
            }
            if (_stopping) left = "";
            // (a build that fills the drive fails after hours: said while there is still time)
            bool full = _running && FreeSpace(Project!.Root) is < 3; if (full) took = OpenSmash.Launcher.UiLocale.Format("Only {0} GB left on this drive", Math.Floor(FreeSpace(Project!.Root)!.Value));
            if (left != "") left = char.ToUpperInvariant(left[0]) + left[1..];
            string large = _succeeded && !SetupWaits ? game ? "Ready!" : "Done" : $"{(int)Math.Round(Progress * 100)}%";
            PaintSetupWork(g, x, top, w, by - 30 * s - top, (float)Progress, Working || halted ? null : _succeeded, large, left, took, full, (rx, rw, room) =>
            {
                float y = top;
                if (halted) { var st = PushIn(g, 0); y = PaintSetupStop(g, rx, y, rw, 250 * s, _errMsg != "" ? _errMsg : "What finished is kept. Resume goes on from there.", "", "You stopped the build", "opt:pause", PageColor()) + 26 * s; PopFade(g, st); }
                if (failed) { var st = PushIn(g, 0); y = PaintSetupStop(g, rx, y, rw, 250 * s, _errShown != "" ? _errShown : _errMsg == "" ? "Setup stopped. The log says more." : _errMsg, _errHint) + 26 * s; PopFade(g, st); }
                if (!over && _vulkan.Missing) { var st = PushIn(g, 0); y = PaintSetupStop(g, rx, y, rw, 250 * s, OpenSmash.Core.VulkanPart.Words, "", OpenSmash.Core.VulkanPart.Title, "opt:warn", Color.FromArgb(255, 196, 120, 16)) + 26 * s; PopFade(g, st); }
                if (steps.Count > 0) PaintSetupSteps(g, steps, rx, y, rw, top + room - y);
                else if (_running) ArtworkTheme.DrawText(g, "Waiting for the first step\u2026", FB(17 * s), A(ArtworkTheme.Muted), rx, y, rw, 40 * s);
            });
        }

        var last = PushRound(g, 5); float bx = x + 4 * s;
        if (_running) bx = SetupStopButton(g, "act:stop", _stopping ? "Stopping\u2026" : "Stop", _stopping, bx, by, _stopping ? "One moment: the build's programs are being closed." : "You can pick up later. Nothing that finished is lost.");
        else if (StoppedAtFiles) bx = SetupButton(g, "act:resume", "Resume", "retry", bx, by, "Nothing that finished is lost. The bar starts lower, as some steps run again.");
        else if (over || !game) bx = SetupButton(g, "act:back", "Back to files", "folder", bx, by, "Choose other files or options.");
        if (failed && _errAction == "msvc") bx = SetupButton(g, "act:msvc", "Install build tools", "opt:wrench", bx, by, "Installs Microsoft's compiler.");
        if (!ByPad) SetupButton(g, "act:logs", "Open logs", "opt:page", bx, by, "The folder with the build's logs.");
        PopFade(g, last);
        if (BuildTip() is var tip and not "") _help = OpenSmash.Launcher.UiLocale.Text(tip);
        if (_succeeded && !_running && game) { _corner = ("act:continue", Installed ? "Continue" : "Close", "play", true); if (Sel("act:continue")) _help = OpenSmash.Launcher.UiLocale.Text(SetupWaits && !_shadersStopped ? "Play opens when they are done." : "The game is built."); }
        else if (StoppedAtFiles) { _corner = ("act:back", "Choose a folder", "folder", true); if (Sel("act:back")) _help = OpenSmash.Launcher.UiLocale.Text("Choose other files or options."); }
        else if (over) { _corner = ("act:resume", _jobKind == "install" ? "Resume" : "Retry", "retry", true); if (Sel("act:resume")) _help = OpenSmash.Launcher.UiLocale.Text("Nothing that finished is lost. The bar starts lower, as some steps run again."); }
    }

    // It stays the chosen thing once it was pressed, until what it stops has ended.
    float SetupStopButton(Graphics g, string id, string label, bool pressed, float x, float y, string help)
    {
        return SetupButton(g, id, label, "cancel", x, y, help, !pressed);
    }

    // A build takes its time: once nothing was touched for a while, the help line tells what else the launcher does, one thing after
    // another, as the game's loading screens do. Any key or move brings the chosen button's own line back.
    static readonly string[] BuildTips = ["Tip: a private room lets you play a friend online.", "Tip: Browse mods finds mods on GameBanana.", "Tip: Share mods sends your mods to a friend as a code.",
        "Tip: presets keep sets of mods to switch between.", "Tip: each controller has its own button layout in Settings.", "Tip: the whole launcher works with a controller."];
    string BuildTip()
    {
        double rest = Now - Math.Max(_inputAt, Math.Max(_viewAt, _settingsPageAt)) - 8;
        return _running && rest > 0 && !HasPrompt && !_stopping ? BuildTips[(int)(rest / 10) % BuildTips.Length] : "";
    }

    // The picture at the left with how far it is, and the rest beside it; in a tall window the picture comes first and the rest under it.
    void PaintSetupWork(Graphics g, float x, float y, float w, float h, float share, bool? ended, string large, string line, string small, bool bad, Action<float, float, float> rest)
    {
        float s = _s; var st = PushIn(g, 0);
        float side = Math.Min(300 * s, w * .34f), under = (small != "" && line != "" ? 146 : line + small != "" ? 120 : 84) * s, r = Math.Min(side * .36f, ((h - under) / 2 - 6 * s) / 1.27f), outer = r * 1.27f + 6 * s;
        float all = 2 * outer + under, top = y + Math.Clamp((h - all) * .4f, 0, 60 * s);
        PaintSetupRing(g, x + side / 2, top + outer, r, share, ended);
        PaintSetupShare(g, x + side / 2, top + 2 * outer + 26 * s, side, large, line, small, bad);
        PopFade(g, st);
        rest(x + side + 56 * s, w - side - 56 * s, h);
    }

    // The log's lines as they stand on the page: a long one goes on in the next row, a little further in, so that an error can be read to its end.
    int _logAt; (int At, int Wide, List<(string Text, string Whole)> Rows) _logRows = (-1, 0, []);
    internal static List<(string Text, string Whole)> WrapLogLines(IReadOnlyList<string> source, int wide, Func<string, string>? transform = null)
    {
        wide = Math.Max(20, wide);
        var rows = new List<(string Text, string Whole)>(source.Count);
        foreach (string raw in source)
        {
            string whole = transform != null ? transform(raw) : raw, text = whole.TrimEnd();   // (the page has a bar of its own)
            int indent = Math.Min(Math.Min(12, Math.Max(0, wide / 3 - 2)), Math.Max(0, text.Length - text.TrimStart().Length));
            string further = new string(' ', indent + 2);
            while (text.Length > wide)
            {
                int cut = text.LastIndexOf(' ', wide);
                if (cut < wide / 2 || cut <= further.Length) cut = wide;
                rows.Add((text[..cut], whole));
                text = further + text[cut..].TrimStart();
            }
            rows.Add((text, whole));
        }
        return rows;
    }
    List<(string Text, string Whole)> LogRows(int wide)
    {
        wide = Math.Max(20, wide);
        if (_logRows.At == _logAt && _logRows.Wide == wide) return _logRows.Rows;
        var rows = WrapLogLines(_log, wide, WithoutBar);
        if (_logScroll > 0 && _logRows.Wide == wide) _logScroll += Math.Max(0, rows.Count - _logRows.Rows.Count);   // (what is being read stays where it is while more comes in)
        _logRows = (_logAt, wide, rows);
        return rows;
    }

    static Color LogLineColor(string whole) =>
        whole.StartsWith("ERROR", StringComparison.Ordinal) || whole.Contains("FAILED", StringComparison.Ordinal) || whole.Contains("error:", StringComparison.OrdinalIgnoreCase)
            ? Color.FromArgb(255, 255, 138, 128)
            : whole.StartsWith("  hint:", StringComparison.Ordinal) || whole.StartsWith("=== Attempt ", StringComparison.Ordinal)
                ? Color.FromArgb(255, 255, 204, 64)
                : Color.FromArgb(255, 208, 217, 225);

    (int Over, int Rows) PaintConsoleBox(Graphics g, string hitId, float x, float y, float w, float h, string emptyText, int lineCount, Func<int, List<(string Text, string Whole)>> getRows, ref int scroll)
    {
        float s = _s, pad = 18 * s, line = 19 * s; bool on = Sel(hitId); var st = PushIn(g, 0);
        if (on) OptFrame(g, x, y, w, h, OptSince(hitId)); else OptEdge(g, x, y, w, h);
        using (var b = new SolidBrush(A(Color.FromArgb(255, 30, 38, 45)))) g.FillRectangle(b, x, y, w, h);
        AddHit(hitId, x, y, w, h);
        var f = FM(13.5f * s); float wide = Math.Max(40 * s, w - 2 * pad - 16 * s);
        float charW = Math.Max(1f, ArtworkTheme.TextWidth(g, new string('0', 100), f, 0, false) / 100f);
        var lines = getRows((int)((wide - 4 * s) / charW));
        int rows = Math.Max(1, (int)((h - 2 * pad) / line)), over = Math.Max(0, lines.Count - rows);
        scroll = Math.Clamp(scroll, 0, over); int start = over - scroll;
        var clip = g.Save(); g.SetClip(new RectangleF(x + pad - 2 * s, y + pad - 2 * s, wide + 6 * s, h - 2 * pad + 4 * s), CombineMode.Intersect);
        for (int i = 0; i < rows && start + i < lines.Count; i++)
        {
            var (text, whole) = lines[start + i];
            ArtworkTheme.DrawText(g, text, f, A(LogLineColor(whole)), x + pad, y + pad + i * line, wide, line, localize: false);
        }
        g.Restore(clip);
        if (lineCount == 0 && emptyText != "") ArtworkTheme.DrawText(g, emptyText, FB(16 * s), A(Color.FromArgb(255, 150, 162, 172)), x + pad, y + pad, Math.Max(40 * s, w - 2 * pad), 24 * s);
        if (over > 0)
        {
            float th = Math.Max(10 * s, h - 2 * pad), thumb = Math.Max(36 * s, th * rows / lines.Count), at = y + pad + (th - thumb) * start / over, tx = x + w - 17 * s;
            using (var p = ArtworkTheme.RoundRect(tx, y + pad, 7 * s, th, 3.5f * s)) using (var b = new SolidBrush(A(Color.FromArgb(40, 255, 255, 255)))) g.FillPath(b, p);
            using (var p = ArtworkTheme.RoundRect(tx, at, 7 * s, thumb, 3.5f * s)) using (var b = new SolidBrush(A(Color.FromArgb(255, 176, 188, 198)))) g.FillPath(b, p);
        }
        PopFade(g, st);
        return (over, rows);
    }

    void PaintSetupLog(Graphics g, float x, float y, float w, float h)
    {
        var (over, rows) = PaintConsoleBox(g, "log", x, y, w, h, "Nothing yet.", _log.Count, LogRows, ref _logScroll);
        _logOver = over; _logPage = rows;
        if (Sel("log")) _help = OpenSmash.Launcher.UiLocale.Text("Up and Down scroll the log.");
    }
}
