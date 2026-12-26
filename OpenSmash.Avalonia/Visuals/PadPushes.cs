// Which way the controllers are pushed, when there are several and not all of them are in good order: a throttle or a pedal that
// rests at one end, a direction that is stuck, one controller that Windows shows twice, two players at once.
using OpenSmash.Launcher;
namespace OpenSmash.Visuals;

/// <summary>the directions the controllers are held in (one of these for the D-pad and left stick, one for the right stick): the newest
/// one counts, and one that no longer counts does so again only after it was let go</summary>
internal sealed class PadPushes
{
    // (a direction held this long is a controller that lies on its stick, or an axis that is none. 1,500 rows of a list have gone by
    // then: at 20 seconds, 250 rows, a player who held Down through a long list of mods was stopped half way)
    internal const double Longest = 120;
    readonly Dictionary<uint, (string Way, double Since, bool Over)> _of = []; uint _by;
    public string Way { get; private set; } = "";
    public string Of(uint pad) => _of.TryGetValue(pad, out var p) ? p.Way : "";
    public bool Over(uint pad) => _of.TryGetValue(pad, out var p) && p is { Over: true, Way: not "" };
    public void Clear() { _of.Clear(); Way = ""; }
    /// <summary>what is held now is not carried on into what comes next</summary>
    public void LetGoFirst() { foreach (uint id in _of.Keys.ToArray()) _of[id] = _of[id] with { Over = true }; Way = ""; }

    /// <summary>this one was used just now: what the others are held in is over</summary>
    public void OnlyFrom(uint pad) { foreach (uint id in _of.Keys.Where(i => i != pad).ToArray()) _of[id] = _of[id] with { Over = true }; if (_by != pad) Way = ""; }

    /// <summary>one reading of all of them ("" is a controller that is not pushed); null: none is pushed that counts</summary>
    public PadDevice? Read(List<(PadDevice Pad, string Way)> now, double at, double longest = Longest)
    {
        foreach (uint gone in _of.Keys.Where(id => !now.Exists(n => n.Pad.Id == id)).ToArray()) _of.Remove(gone);
        PadDevice? by = null; bool newest = false;
        foreach (var (pad, way) in now)
        {
            var mine = _of.GetValueOrDefault(pad.Id, (Way: "", Since: at, Over: false)); bool fresh = way != mine.Way;
            if (fresh) mine = (way, at, false); else if (at - mine.Since > longest) mine.Over = true;
            _of[pad.Id] = mine;
            if (way == "" || mine.Over) continue;
            bool other = fresh && way != Way;   // (the same way on a second one is no new push: it goes on with the first)
            if (by == null || other && !newest || !newest && pad.Id == _by && way == Way) by = pad;
            newest |= other;
        }
        if (by == null) { Way = ""; return null; }
        (Way, _by) = (Of(by.Id), by.Id);
        foreach (var (pad, way) in now) if (way != "" && way != Way) _of[pad.Id] = _of[pad.Id] with { Over = true };
        return by;
    }
}

public sealed partial class ClassicSurface
{
    // What a controller holds when it turns up is no press, and an axis that lies at an end then is no stick that is pushed (a throttle, a
    // pedal, a stuck button): each counts once it was let go. ("5:dpup", "5:left" and "5:right" for its sticks)
    readonly HashSet<string> _padRests = [];
    void PadComes(PadDevice pad)
    {
        foreach (string c in _menuPads!.Pressed(pad.Id)) { _menuHeld.Add(pad.Id + ":" + c); if (c.StartsWith("dp")) _padRests.Add(pad.Id + ":" + c); }
        foreach (bool right in new[] { false, true }) if (Pushed(_menuPads.Stick(pad.Id, right))) _padRests.Add(pad.Id + (right ? ":right" : ":left"));
    }
    static bool Pushed((int X, int Y) stick) => Math.Max(Math.Abs(stick.X), Math.Abs(stick.Y)) >= 13000;
    (int X, int Y) MenuStick(PadDevice pad, bool right)
    {
        var at = _menuPads!.Stick(pad.Id, right); if (_padRests.Count == 0) return at;
        string id = pad.Id + (right ? ":right" : ":left"); if (!Pushed(at)) _padRests.Remove(id);
        return _padRests.Contains(id) ? default : at;
    }
    ISet<string> MenuCross(PadDevice pad, ISet<string> now)
    {
        if (_padRests.Count == 0) return now;
        foreach (string c in new[] { "dpup", "dpdown", "dpleft", "dpright" }) if (!now.Contains(c)) _padRests.Remove(pad.Id + ":" + c);
        return now.Where(c => !_padRests.Contains(pad.Id + ":" + c)).ToHashSet();
    }

    // One controller that shows up twice, itself and the copy Steam or vJoy makes of it, presses everything twice: the same press on
    // another one within a moment, while the first is still down, is the same press.
    // (by where the button is, too: a copy that says it is an Xbox controller has its back where a Nintendo one confirms)
    readonly Dictionary<string, (uint Pad, string Held, double At)> _padPresses = [];
    bool PressedTwice(PadDevice pad, string control, HashSet<string> held)
    {
        string[] what = [control, PadMeaning(pad, control)?.ToString() ?? control];
        if (what.Any(w => _padPresses.TryGetValue(w, out var last) && last.Pad != pad.Id && held.Contains(last.Held) && Math.Abs(Now - last.At) < .06)) return true;
        foreach (string w in what) _padPresses[w] = (pad.Id, pad.Id + ":" + control, Now);
        return false;
    }

    // Browse mods scrolls from a fifth of the way on, and a worn stick can rest beyond that: one that has not moved for four seconds
    // and is not far out is at rest there, and is measured from that place. A stick that comes back to its middle is not worn: held
    // still a little way down by a thumb, to read slowly, it scrolls for as long as it is held (it stopped after four seconds, and let
    // go it went back up for four more).
    readonly Dictionary<uint, (int At, double Since, int From, double Mid, bool Sound)> _scrollRests = [];
    int ScrollPush(PadDevice pad)
    {
        var (x, y) = MenuStick(pad, true); var was = _scrollRests.TryGetValue(pad.Id, out var known) ? known : (At: y, Since: Now, From: 0, Mid: -1, Sound: false);
        if (Math.Abs(y - was.At) > 2000) was = was with { At = y, Since = Now };
        if (Math.Abs(y) >= 4000) was.Mid = -1; else if (was.Mid < 0) was.Mid = Now; else if (Now - was.Mid >= .5) (was.Sound, was.From) = (true, 0);
        if (!was.Sound && Now - was.Since >= 4 && Math.Abs(y) < 13000) was.From = was.At;
        _scrollRests[pad.Id] = was; y -= was.From;
        return Math.Abs(y) > Math.Abs(x) && !_menuFar.Over(pad.Id) ? y : 0;
    }
}
