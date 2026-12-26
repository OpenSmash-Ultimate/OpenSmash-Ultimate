// The Profile page's third tab: the matches SSBU Arena recorded on this PC, the newest first, day by day. Its files are read
// by OpenSmash.Core.Arena (ReplayFile, ArenaReplays), never by opening SSBU Arena. One is opened in ReplayArtwork.cs.
using System.Drawing;
using System.Globalization;
using Avalonia.Input;
using Avalonia.Threading;
using OpenSmash.Core;
using OpenSmash.Core.Arena;
using OpenSmash.Launcher;
namespace OpenSmash.Visuals;

/// <summary>the game that is kept ready for replays: none, on its way, or waiting for a match</summary>
public enum ReplayModes { Off, Starting, Ready }

public sealed partial class ClassicSurface
{
    static readonly string[] ReplayShows = ["all", "won", "lost"], ReplayShowNames = ["All", "Wins", "Losses"];
    List<ReplayFile>? _replays;   // (null: not read yet)
    string _replayShow = "all", _replayBack = "";   // (_replayBack: the row to stand on when its page is left)
    string? _replayFolder; bool _replaysRecorded = true, _replaysLooking, _replaysAgain;
    int _replayAt, _replayFirst, _replayShown = 1, _replaysNew;   // (_replayFirst: the first line shown; days are lines too)
    List<ReplayFile> _replayList = []; List<(string Day, int At)> _replayLines = [];   // (what the choice leaves; a day's heading has At -1)
    internal Task ReplayWork = Task.CompletedTask;   // (tests wait for it)

    bool ReplaysOpen => _view == "profile" && _profTab == "replays" && !IsInstaller;

    /// <summary>the recorded matches read again: when Profile or the tab is opened and when SSBU Arena's state has changed</summary>
    internal void ReplaysLook()
    {
        if (!RankedShown || Arena.State.Kind == ArenaStateKind.Checking) return;
        if (_replaysLooking) { _replaysAgain = true; return; }
        _replaysLooking = true; string? install = Arena.State.InstallDir;
        ReplayWork = Look();
        async Task Look()
        {
            var (folder, recorded, list) = await Task.Run(() =>
            {
                var (at, on) = ArenaReplays.Look(install);
                try { return (at, on, ArenaReplays.List(at)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (at, on, new List<ReplayFile>()); }
            });
            _replaysLooking = false;
            (_replayFolder, _replaysRecorded) = (folder, recorded);
            if (_replays == null || !_replays.Select(r => (r.Path, r.UnixTime)).SequenceEqual(list.Select(r => (r.Path, r.UnixTime))))
            {   // (the same match stays selected when a new one comes in above it)
                string on = _replayAt < _replayList.Count ? _replayList[_replayAt].Path : "", chosen = ReplaySelected is >= 0 and var row ? _replayList[row].Path : "";
                _replays = list; ReplaysSort();
                if (_replayList.FindIndex(r => r.Path == on) is > 0 and var at) ReplayTo(at);
                // (and the row the arrows are on: its number is another match's now, which Delete or the upper button would ask about)
                if (chosen != "" && _replayList.FindIndex(r => r.Path == chosen) is >= 0 and var same) { _profSel = "comp:replay:" + same.ToString(CultureInfo.InvariantCulture); ReplayTo(same); }
            }
            InvalidateVisual();
            if (_replaysAgain) { _replaysAgain = false; ReplaysLook(); }
            _replayFor = ""; ReplayPrepares();
        }
    }

    void ReplaysSort()
    {
        _replaysNew++;
        _replayList = (_replays ?? []).Where(r => _replayShow == "all" || r.Won == (_replayShow == "won")).ToList();
        _replayLines = []; DateTime day = default;
        for (int i = 0; i < _replayList.Count; i++)
        {
            if (_replayList[i].When.Date != day) _replayLines.Add((ReplayDay(day = _replayList[i].When.Date), -1));
            _replayLines.Add(("", i));
        }
        _replayFirst = 0; ReplayTo(Math.Clamp(_replayAt, 0, Math.Max(0, _replayList.Count - 1)));
    }

    /// <summary>today's date, which a test stops</summary>
    internal static Func<DateTime> Today = () => DateTime.Today;
    static CultureInfo Dates() { try { return CultureInfo.GetCultureInfo(UiLocale.Language); } catch (CultureNotFoundException) { return CultureInfo.InvariantCulture; } }
    static string ReplayDay(DateTime day)
    {
        int ago = (Today() - day).Days;
        return ago == 0 ? UiLocale.Text("Today") : ago == 1 ? UiLocale.Text("Yesterday") : day.ToString(day.Year == Today().Year ? "M" : "D", Dates());
    }
    static string ReplayTime(DateTime when) => when.ToString("t", Dates());
    static string ReplayLength(double frames) => TimeSpan.FromSeconds(Math.Max(0, frames) / 60) is var t ? $"{(int)t.TotalMinutes}:{t.Seconds:00}" : "";
    static string FighterOf(ReplayPlayer p) => p.Fighter is { } f ? Mastery.FighterName(f) : "";
    /// <summary>the fighter's name as the game has it with this costume (FighterOf finds the icon)</summary>
    static string FighterCalled(ReplayPlayer p) => p.CostumeName ?? FighterOf(p);
    /// <summary>a player as the page calls them: the name they had, else what they are</summary>
    static string ReplayName(ReplayFile r, int player)
    {
        var p = r.Players[player];
        return p.Computer ? "CPU" : p.Name != "" ? p.Name : player == r.Me ? UiLocale.Text("You") : UiLocale.Format("Player {0}", player + 1);
    }
    // Who is told about first: this PC's player.
    static (int Mine, int Theirs) ReplaySides(ReplayFile r) => r.Players.Count < 2 ? (0, 0) : r.Me == 1 ? (1, 0) : (0, 1);
    static string ReplayScore(ReplayFile r) => !r.Ended || r.Timed || r.Players.Count != 2 ? "" : ReplaySides(r) is var (a, b) ? $"{r.Players[a].EndStocks} - {r.Players[b].EndStocks}" : "";
    static string ReplayResult(ReplayFile r) => r.Won switch { true => "Win", false => "Loss", _ => "" };

    // ---- the tab
    const float ReplayRow = 44, ReplayDayRow = 34, ReplayGap = 5;
    void PaintReplays(Graphics g, float x, float cw, float y, float bottom)
    {
        float s = _s, pillH = 30 * s, top = y + pillH + 14 * s, foot = bottom - 22 * s;
        var state = Arena.State;
        if (_replays is not { Count: > 0 })
        {
            if (state.Kind is ArenaStateKind.NotInstalled or ArenaStateKind.NotSupported || state.InstallDir == null && state.Kind == ArenaStateKind.Incomplete)
                BoardNote(g, x, y, bottom, cw, "arena", "SSBU Arena isn't installed", "It records your matches. Install it from Play, under Ranked.");
            else if (_replays == null) BoardWait(g, x, cw, y, bottom);
            else if (!_replaysRecorded) BoardNote(g, x, y, bottom, cw, "replays", "Recording is off", "Turn it on in Settings, under SSBU Arena.");
            else BoardNote(g, x, y, bottom, cw, "replays", "No replays yet", "Matches you play in SSBU Arena show up here.");
            return;
        }
        var st = ProfileIn(g, 2);
        float pg = 10 * s, pw = cw > 640 * s ? 118 * s : (cw - 2 * pg) / 3, px = x + cw - 3 * pw - 2 * pg;
        for (int i = 0; i < 3; i++, px += pw + pg)
        {
            bool here = ReplayShows[i] == _replayShow; int at = i; float left = px;
            ProfileChoice(g, "comp:rshow:" + ReplayShows[i], px, y, pw, pillH, 2 * s, () => PillLands(g, "rshow" + at, here ? "here" : "", here, left, y, pw, pillH, () => PaintPill(g, ReplayShowNames[at], left, y, pw, pillH, here, true)));
        }
        if (cw > 640 * s) PaintHeading(g, "Your matches", x, y, pillH, 26 * s, Color.White);
        PopFade(g, st);
        if (_replayList.Count == 0) { BoardNote(g, x, top, bottom, cw, "replays", _replayShow == "won" ? "No wins yet" : "No losses", "Choose All to see every match."); return; }

        if (ReplayGameHere) { PaintReplayMode(g, x, top, cw, 40 * s); top += 50 * s; }

        // as many lines as fit, from the first one shown
        var lines = new List<(int Line, float Y)>(); float ly = top;
        _replayFirst = Math.Clamp(_replayFirst, 0, Math.Max(0, _replayLines.Count - 1));
        while (_replayFirst > 0 && Tall(_replayFirst - 1) <= foot - top) _replayFirst--;   // (no room left empty at the end)
        for (int i = _replayFirst; i < _replayLines.Count; i++)
        {
            float h = High(i); if (ly + h > foot + 1) break;
            lines.Add((i, ly)); ly += h + ReplayGap * s;
        }
        _replayShown = Math.Max(1, lines.Count);
        float High(int i) => (_replayLines[i].At < 0 ? ReplayDayRow : ReplayRow) * s;
        float Tall(int from) { float h = 0; for (int i = from; i < _replayLines.Count; i++) h += High(i) + ReplayGap * s; return h - ReplayGap * s; }

        bool more = _replayShown < _replayLines.Count; float rw = cw - (more ? 18 * s : 0);
        bool still = Now - Math.Max(_vaultAt, _viewAt) > .5; string sel = _profSel, over = _keys ? "" : _hover;
        Still(g, "replays", still, x - 4 * s, top - 4 * s, cw + 8 * s, foot - top + 8 * s, [_replaysNew, _replayFirst, sel, _replayShow, Today()], to =>
        {
            foreach (var (i, at) in lines)
            {
                var row = ProfileIn(to, 1 + i - _replayFirst, _boardSide, _vaultAt);
                if (_replayLines[i].At < 0) PaintName(to, _replayLines[i].Day, x + 2 * s + NameWidth(_replayLines[i].Day, 18 * s) / 2, at + ReplayDayRow * s * .56f, 18 * s, TilePale(PageColor()), 0, Color.Transparent);
                else if ("comp:replay:" + _replayLines[i].At != sel) { AddHit("comp:replay:" + _replayLines[i].At, x, at, rw, ReplayRow * s); PaintReplayRow(to, _replayList[_replayLines[i].At], x, at, rw, ReplayRow * s, false); }
                PopFade(to, row);
            }
        });
        foreach (var (i, at) in lines)
        {
            if (_replayLines[i].At is var n && n < 0) continue;
            string id = "comp:replay:" + n, bin = "comp:rdel:" + n;
            if (id == sel) ProfileChoice(g, id, x, at, rw, ReplayRow * s, 0, () => PaintReplayRow(g, _replayList[n], x, at, rw, ReplayRow * s, true), .5f);
            // (deleting is the mouse's own here: keys have Delete, a controller its upper button)
            if (over != id && over != bin) continue;
            float z = 32 * s, bx = x + rw - z - 6 * s, by = at + (ReplayRow * s - z) / 2;
            using (var p = ArtworkTheme.RoundRect(bx, by, z, z, 4 * s)) using (var b = new SolidBrush(A(over == bin ? SetupRed : TileDark(PageColor())))) g.FillPath(b, p);
            DrawMark(g, "bin", new Turn(z * .56f / 48, 0, bx + z * .22f, by + z * .22f).At, Color.White);
            AddHit(bin, bx, by, z, z); if (over == bin) _help = UiLocale.Text("Delete this replay.");
        }
        if (more)
        {   // (where in the list this is)
            float bw = 6 * s, bh = foot - top, th = Math.Max(30 * s, bh * _replayShown / _replayLines.Count), ty = top + (bh - th) * _replayFirst / Math.Max(1, _replayLines.Count - _replayShown);
            using (var b = new SolidBrush(A(ArtworkTheme.Fade(Color.Black, .35f)))) g.FillRectangle(b, x + cw - bw, top, bw, bh);
            using (var b = new SolidBrush(A(TilePale(PageColor())))) g.FillRectangle(b, x + cw - bw, Math.Min(ty, foot - th), bw, th);
        }
        if (cw > 520 * s && _fighterIcons.Values.Any(i => i != null)) ArtworkTheme.Label(g, "Stock icons by Max_Hamm", FB(12.5f * s), A(ArtworkTheme.Fade(Color.White, .75f)), x, bottom - 16 * s, 18 * s, 0, StringAlignment.Far, cw);
    }

    // ---- replay mode (MainWindow.Replay.cs): a game kept ready costs what a game costs, so it is turned on and left here, and the line says so
    ReplayModes _replayMode;
    internal ReplayModes ReplayMode { get => _replayMode; set { if (_replayMode == value) return; _replayMode = value; InvalidateVisual(); } }
    /// <summary>the replays are what is looked at: their list, or one of them</summary>
    internal bool ReplaysHere => ReplaysOpen || _view == "replay";
    string ReplayModeSays => UiLocale.Text(_replayMode switch { ReplayModes.Off => "Starts the game ahead, so replays open faster.", ReplayModes.Starting => "Getting the game ready...", _ => "The game is ready, and uses memory until you leave." });
    void PaintReplayMode(Graphics g, float x, float y, float w, float h)
    {
        float s = _s; bool on = _replayMode != ReplayModes.Off; string id = "comp:rmode", word = on ? "Leave" : "Turn on";
        Says(id, "Replay mode", ReplayModeSays, on);
        ProfileChoice(g, id, x, y, w, h, 0, () =>
        {
            Color c = PageColor(); float pw = 112 * s, px = x + w - pw - 7 * s, tx = x + 14 * s;
            using (var b = new SolidBrush(A(on ? ArtworkTheme.Mix(WonGreen, Color.Black, .55f) : TileDark(c)))) g.FillRectangle(b, x, y, w, h);
            using (var b = new SolidBrush(A(_replayMode switch { ReplayModes.Ready => WonGreen, ReplayModes.Starting => PillYellow, _ => LostGrey }))) g.FillEllipse(b, tx, y + h / 2 - 5 * s, 10 * s, 10 * s); tx += 20 * s;
            string name = UiLocale.Text("Replay mode"); var nf = FB(16.5f * s, true); ArtworkTheme.Label(g, name, nf, A(Color.White), tx, y, h); tx += ArtworkTheme.TextWidth(g, name, nf, 0) + 14 * s;
            var tf = FB(14.5f * s); if (px - tx > 90 * s) ArtworkTheme.Label(g, NewsFit(g, ReplayModeSays, tf, px - tx - 12 * s), tf, A(Color.White), tx, y, h);
            PaintPill(g, word, px, y + 6 * s, pw, h - 12 * s, on, true);
        }, .5f);
    }

    static readonly Color WonGreen = Color.FromArgb(255, 88, 208, 96), LostGrey = Color.FromArgb(255, 150, 158, 168);
    void PaintReplayRow(Graphics g, ReplayFile r, float x, float y, float w, float h, bool on)
    {
        float s = _s; Color c = PageColor(); bool narrow = w < 560 * s, wide = w > 720 * s; var (mine, theirs) = ReplaySides(r);
        using (var b = new SolidBrush(A(on ? Vivid(c) : ArtworkTheme.Fade(TileDark(c), .95f)))) g.FillRectangle(b, x, y, w, h);
        // the result at its left end, slanted off as a place on the boards is
        float slab = 74 * s; string result = UiLocale.Text(ReplayResult(r));
        Poly(g, r.Won == true ? WonGreen : r.Won == false ? LostGrey : ArtworkTheme.Mix(c, Color.Black, on ? .34f : .58f), (x, y), (x + slab, y), (x + slab - 12 * s, y + h), (x, y + h));
        if (result != "") { float px = 19 * s; px *= Math.Min(1, (slab - 20 * s) / NameWidth(result, px)); PaintName(g, result, x + (slab - 10 * s) / 2, y + h / 2, px, Color.FromArgb(255, 20, 26, 24), 0, Color.Transparent); }
        Color ink = Color.White, soft = on ? Color.White : ArtworkTheme.Mix(TileDark(c), Color.White, .8f);
        float icon = 32 * s, ix = x + slab + 10 * s, end = x + w - 16 * s;
        // from the right: the time, the length, the stocks left
        void Far(string text, float room, bool bold = false) { ArtworkTheme.Label(g, text, FB((bold ? 17 : 14.5f) * s, bold), A(bold ? ink : soft), 0, y, h, 0, StringAlignment.Far, end); end -= room; }
        Far(ReplayTime(r.When), narrow ? 74 * s : 84 * s);
        if (!narrow) Far(ReplayLength(r.Length), 66 * s);
        Far(ReplayScore(r), 62 * s, true);
        float stage = wide ? 190 * s : 0;
        if (wide) { end -= stage; ArtworkTheme.Label(g, NewsFit(g, ReplayNames.Stage(r.Stage), FB(14.5f * s), stage - 14 * s), FB(14.5f * s), A(soft), end, y, h); }
        DrawFighter(g, FighterOf(r.Players[mine]), ix, y + (h - icon) / 2, icon); ix += icon + 7 * s;
        if (r.Players.Count > 1)
        {
            var vs = FB(13 * s, true); ArtworkTheme.Label(g, "vs", vs, A(soft), ix, y, h); ix += ArtworkTheme.TextWidth(g, "vs", vs, 0) + 8 * s;
            DrawFighter(g, FighterOf(r.Players[theirs]), ix, y + (h - icon) / 2, icon); ix += icon + 9 * s;
        }
        // (two people at one PC: neither is "you", so both are named)
        string name = r.Me >= 0 || r.Players.Count < 2 ? ReplayName(r, theirs) : ReplayName(r, mine) + " / " + ReplayName(r, theirs); var nf = FB(16.5f * s, true);
        DrawName(g, NewsFit(g, name, nf, Math.Max(20 * s, end - ix - 10 * s)), nf, ink, ix, y, h);
    }

    // ---- keys and choices
    int ReplaySelected => _profSel.StartsWith("comp:replay:") && int.TryParse(_profSel[12..], NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n < _replayList.Count ? n : -1;
    void ReplayTo(int n)
    {   // (the row comes into view, with its day's heading where it is the first)
        _replayAt = n; ReplayPrepares(); int line = _replayLines.FindIndex(l => l.At == n); if (line < 0) return;
        if (line > 0 && _replayLines[line - 1].At < 0) line--;
        if (line < _replayFirst) _replayFirst = line; else if (line > _replayFirst + _replayShown - 3) _replayFirst = Math.Clamp(line - _replayShown + 3, 0, line);
    }
    IEnumerable<string> ReplayIds() => _replays is not { Count: > 0 } ? [] : ReplayShows.Select(k => "comp:rshow:" + k).Concat(ReplayGameHere ? ["comp:rmode"] : []).Concat(_replayList.Select((_, i) => "comp:replay:" + i.ToString(CultureInfo.InvariantCulture)));

    // null: not a key of the list. Up and Down go through all of it, whatever part is shown.
    bool? ReplaysMove(Key key)
    {
        if (!ReplaysOpen || _replayList.Count == 0) return null;
        void To(int n) { ReplayTo(n); SelectProfile("comp:replay:" + n.ToString(CultureInfo.InvariantCulture)); }
        if (ReplaySelected is >= 0 and var at)
        {
            if (key == Key.Right) return false;
            if (key == Key.Left) return null;   // (to the player's card)
            if (key == Key.Up && at == 0) { SelectProfile(ReplayGameHere ? "comp:rmode" : "comp:rshow:" + _replayShow); return true; }
            int to = ListStep(at + (key == Key.Down ? 1 : -1), _replayList.Count); if (to == at) return false;   // (PadMenu.cs)
            To(to); return true;
        }
        if (key == Key.Up && _profSel == "comp:rmode") { SelectProfile("comp:rshow:" + _replayShow); return true; }
        if (key == Key.Right && _profSel == "comp:rmode") return false;
        if (key == Key.Down && ReplayGameHere && _profSel.StartsWith("comp:rshow:")) { SelectProfile("comp:rmode"); return true; }
        if (key == Key.Down && (_profSel == "comp:rmode" || _profSel.StartsWith("comp:rshow:"))) { To(Math.Clamp(_replayAt, 0, _replayList.Count - 1)); return true; }
        return null;
    }
    bool ReplaysWheel(double by)
    {
        if (!ReplaysOpen || _replayLines.Count == 0) return false;
        _replayFirst = Math.Clamp(_replayFirst - (int)by, 0, Math.Max(0, _replayLines.Count - _replayShown)); return true;
    }

    /// <summary>the match that Delete, or a controller's upper button, would remove; null: none is selected</summary>
    ReplayFile? ReplayToDelete => ReplaysOpen && !HasPrompt && ReplaySelected is >= 0 and var n ? _replayList[n] : null;
    void ReplayDelete(ReplayFile r)
    {
        var (mine, theirs) = ReplaySides(r); string stage = ReplayNames.Stage(r.Stage);
        string what = Joined(mine == theirs ? ReplayName(r, mine) : ReplayName(r, mine) + " vs " + ReplayName(r, theirs), stage, ReplayDay(r.When.Date), ReplayTime(r.When));
        _modal = new Prompt
        {
            Title = "Delete this replay?", Body = what, Small = "This can't be undone.", Yes = "Delete", No = "Cancel", OnYes = () =>
            {
                try { ArenaReplays.Delete(_replayFolder!, r); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Alert("Can't delete the replay", e.Message); return; }
                int at = _replayList.IndexOf(r); _replays!.Remove(r); ReplaysSort();
                if (_replayList.Count == 0) { SelectProfile("comp:tab:replays"); return; }
                ReplayTo(Math.Clamp(at, 0, _replayList.Count - 1)); SelectProfile("comp:replay:" + _replayAt.ToString(CultureInfo.InvariantCulture));
            },
        };
    }

    bool ActivateReplays(string id)
    {
        if (id == "comp:rmode") { ActionRequested?.Invoke(_replayMode == ReplayModes.Off ? "replay:mode:on" : "replay:mode:off"); return true; }
        if (id.StartsWith("comp:rshow:")) { _replayShow = id[11..]; _replayAt = 0; _boardSide = 1; ReplaysSort(); return true; }
        bool gone = id.StartsWith("comp:rdel:");
        if (!gone && !id.StartsWith("comp:replay:")) return false;
        if (!int.TryParse(id[(id.LastIndexOf(':') + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n >= _replayList.Count) return true;
        _replayAt = n;
        if (gone) { SelectProfile("comp:replay:" + n.ToString(CultureInfo.InvariantCulture)); ReplayDelete(_replayList[n]); } else ReplayOpen(_replayList[n]);   // (ReplayArtwork.cs)
        return true;
    }

    /// <summary>a recorded match in a line, for a screen reader</summary>
    string ReplayTold(int n)
    {
        var r = _replayList[n]; var (mine, theirs) = ReplaySides(r);
        string Who(int p) => Joined(ReplayName(r, p), FighterCalled(r.Players[p]));
        return Joined(UiLocale.Text(ReplayResult(r)), mine == theirs ? Who(mine) : Who(mine) + " vs " + Who(theirs), ReplayNames.Stage(r.Stage), ReplayScore(r), ReplayLength(r.Length), ReplayDay(r.When.Date), ReplayTime(r.When));
    }
}
