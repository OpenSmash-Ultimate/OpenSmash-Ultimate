// A finger or a pen on the page. A mouse is over a thing before it presses it and stays there after; a finger is there only while it
// presses, is never quite still, and is what a list is moved with. The mouse's own way is in ClassicSurface.cs, as it was.
using System.Drawing;
using Avalonia;
using Avalonia.Input;
using Avalonia.VisualTree;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    const double FingerSlips = 12;   // (up to here a tap: 1.4 mm on a Steam Deck)
    enum FingerDoes { Presses, Strays, Scrolls, Slides, Done }   // (Strays: too far for a tap, nothing to scroll there. Done: what it was for has happened)
    IPointer? _finger; Avalonia.Point _fingerFrom; FingerDoes _fingerDoes;
    Action<float>? _fingerMoves; float _fingerY, _fling; double _fingerAt, _flingAt; string _flingOn = "";

    static bool ByFinger(PointerEventArgs e) => e.Pointer.Type is PointerType.Touch or PointerType.Pen;
    bool IsSlide(string id) => id.StartsWith("vol:") || id == "replay:line" || OnPadPage && StickSliderOf(id) != null;

    // What a finger presses: HitAt, but a choice in a row of Settings takes the row's whole height (4.1 mm of it were drawn on a Steam
    // Deck, and a tap a little over or under Off pressed the row, which turns it round), and two beside each other share the gap.
    string TouchAt(Avalonia.Point p)
    {
        string hit = HitAt(p);
        if (_openDropdownKey != null || !hit.StartsWith("set:") || hit.IndexOf(':', 4) >= 0) return hit;
        float x = (float)(p.X * _pixelScale); var parts = _hits.Where(h => h.Id.StartsWith(hit + ":")).ToList();
        return parts.Count == 0 || x < parts.Min(h => h.R.Left) || x > parts.Max(h => h.R.Right) ? hit : parts.MinBy(h => Math.Max(h.R.Left - x, x - h.R.Right)).Id;
    }
    // The same for two answers outside of those rows, whose one target is the whole row (SettingsEdit.cs).
    static RectangleF FingerAnswer((RectangleF No, RectangleF Yes) two, bool yes, float y)
    {
        float middle = (two.No.Right + two.Yes.Left) / 2;
        return yes ? RectangleF.FromLTRB(middle, y - 1, two.Yes.Right, y + 1) : RectangleF.FromLTRB(two.No.Left, y - 1, middle, y + 1);
    }

    // A tap on a text box: the box would take it, and a handheld has no keys to fill it with.
    void TakeTapsOnText() => AddHandler(PointerPressedEvent, (_, e) =>
    {
        if (e.Pointer.Type != PointerType.Touch || e.Source is not Visual at || ReferenceEquals(at, this)) return;
        while (at is not Avalonia.Controls.TextBox && at.GetVisualParent() is { } up && up != this) at = up;
        if (at is Avalonia.Controls.TextBox && WantsText(HitAt(e.GetPosition(this)))) { FingerDown(e); e.Handled = true; }
    }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

    void FingerDown(PointerPressedEventArgs e)
    {
        if (_finger != null && _finger != e.Pointer)
        {   // (a second finger does nothing. On the keyboard on the screen two thumbs overlap: the first letter is typed)
            if (_board == null || _fingerDoes != FingerDoes.Presses) return;
            FingerUp(_finger, _fingerFrom);
        }
        var p = e.GetPosition(this); _fling = 0; _inputAt = Now;
        if (_modal == null && EdgeAt(p) is { } edge) { ResizeRequested?.Invoke(edge, e); return; }
        if (SkipOpening()) return;
        (_mouseRests, _mouseStarts, _keys, _used) = (false, null, false, UsedLast.Mouse);
        _pressed = _hover = TouchAt(p); _pointerAt = new((float)(p.X * _pixelScale), (float)(p.Y * _pixelScale)); if (_pressed != "") _editRow = null;
        if (_view == "play" && !IsInstaller && !HasPrompt) PlayPointed(_hover);
        InvalidateVisual();
        if (_pressed == "" && _modal == null && p.Y * _pixelScale < HeaderH * _s) { if (e.ClickCount == 2) ActionRequested?.Invoke("max"); else DragRequested?.Invoke(e); return; }
        Focus(); (_finger, _fingerFrom, _fingerDoes) = (e.Pointer, p, FingerDoes.Presses); e.Pointer.Capture(this);
        if (_pressed is "modscroll" or "setscroll" || _pressed.StartsWith("comp:bar:")) { _fingerDoes = FingerDoes.Slides; Slide(p); }
    }

    void FingerMove(PointerEventArgs e)
    {
        if (e.Pointer != _finger) return;
        var p = e.GetPosition(this); double dx = p.X - _fingerFrom.X, dy = p.Y - _fingerFrom.Y; _inputAt = Now;
        if (_fingerDoes is FingerDoes.Presses or FingerDoes.Strays)
        {
            if (_fingerDoes == FingerDoes.Presses && Math.Max(Math.Abs(dx), Math.Abs(dy)) <= FingerSlips) return;
            if (IsSlide(_pressed) && Math.Abs(dx) >= Math.Abs(dy)) _fingerDoes = FingerDoes.Slides;
            else if (Math.Abs(dy) > Math.Abs(dx) && ListUnder() is { } list) { _fingerDoes = FingerDoes.Scrolls; _fingerMoves = list; _pressed = _hover = ""; _pointerAt = null; _fingerY = 0; _fingerAt = Now; }
            else if (Math.Abs(dx) > 48 && Math.Abs(dx) > 2 * Math.Abs(dy) && _view == "news" && _newsOpen && !IsInstaller && !HasPrompt) { _fingerDoes = FingerDoes.Done; _pressed = _hover = ""; NewsWheel(Math.Sign(dx)); }   // (a page is turned)
            else { _fingerDoes = FingerDoes.Strays; _hover = TouchAt(p); _pointerAt = new((float)(p.X * _pixelScale), (float)(p.Y * _pixelScale)); }
        }
        if (_fingerDoes == FingerDoes.Slides) Slide(p);
        if (_fingerDoes == FingerDoes.Scrolls)
        {
            float y = (float)(dy * _pixelScale); double took = Now - _fingerAt;
            if (took > 0) { _fling = took > .1 ? 0 : _fling * .4f + (y - _fingerY) / (float)took * .6f; (_fingerY, _fingerAt) = (y, Now); }
            _fingerMoves!(y);
        }
        InvalidateVisual();
    }
    void Slide(Avalonia.Point p)
    {
        float x = (float)(p.X * _pixelScale), y = (float)(p.Y * _pixelScale); _pointerAt = new(x, y);
        if (_pressed is "modscroll" or "setscroll") ScrollDetailsTo(y); else if (_pressed.StartsWith("comp:bar:")) _hover = HitAt(p);   // (the fighters' bar: ProfileArtwork.cs)
        if (_pressed.StartsWith("vol:")) DragLevel(x);
        DragStickSlider(_pressed, x); ReplayDrag();
    }

    void FingerUp(IPointer finger, Avalonia.Point p)
    {
        if (finger != _finger) return;
        var does = _fingerDoes; string pressed = _pressed; if (does == FingerDoes.Presses) p = _fingerFrom;
        if (does == FingerDoes.Presses && IsSlide(pressed)) Slide(p);
        string hit = TouchAt(p); _finger = null; _pressed = ""; finger.Capture(null); DropSliders();
        _pointerAt = new((float)(p.X * _pixelScale), (float)(p.Y * _pixelScale));
        bool run = does == FingerDoes.Scrolls && !_calm && Now - _fingerAt < .06 && Math.Abs(_fling) > 120 * _s;
        if (run) (_flingAt, _flingOn) = (Now, _view); else _fling = 0;
        bool touch = finger.Type == PointerType.Touch;
        if (does is FingerDoes.Presses or FingerDoes.Strays && hit != "" && hit == pressed && !JustChanged(hit) && !AnsweredSo(hit, true))
        {
            bool was = _padKey; _padKey = was || touch && WantsText(hit);   // (as from a controller: the keyboard on the screen opens. A real one types into it too)
            try { Activate(hit); } finally { _padKey = was; }
        }
        if (touch) { if ((_hover == pressed || _hover == hit) && !_cant.ContainsKey(_hover)) _hover = ""; _boardBack = ""; _pointerAt = null; }   // (nothing is under a finger that is gone; but why a thing could not be pressed is still to be read)
        InvalidateVisual();
    }
    /// <summary>the system took it: a palm, or a gesture of its own</summary>
    void FingerLost() { _finger = null; _pressed = _hover = ""; _pointerAt = null; _fling = 0; InvalidateVisual(); }

    bool WantsText(string id) => id is "modfind" or "ps:ask:name" or "play:room:code" || id.StartsWith("rooms:field:")
        || id.StartsWith("set:") && int.TryParse(id.Split(':')[1], out int row) && row >= 0 && row < _settings.Length && _settings[row].Text;

    // What a finger moves here: called with how far it is from where it began. Null: nothing here is longer than the page.
    Action<float>? ListUnder()
    {
        // (the height of one row, from two that lie under each other)
        float Row(string of) { var tops = _hits.Where(h => h.Id.StartsWith(of)).Select(h => h.R.Y).Distinct().Order().ToArray(); return tops.Length < 2 ? 44 * _s : Math.Max(12 * _s, Enumerable.Range(1, tops.Length - 1).Min(i => tops[i] - tops[i - 1] is > 2 and var d ? d : 44 * _s)); }
        static int By(int from, float dy, float row, int most) => Math.Clamp(from - (int)MathF.Round(dy / row), 0, Math.Max(0, most));
        if (_board != null || StartingGame) return null;
        if (_folders is { } f) { int was = f.First; float row = Row("folder:row:"); return dy => { if (_folders == f) f.First = By(was, dy, row, f.Rows.Count - FolderRows); }; }
        if (HasPrompt) return null;
        if (_openDropdownKey is { } open)
        {
            if (_settings.FirstOrDefault(r => r.Key == open) is not { } list || list.Values.Length <= SettingsDropdownRows) return null;
            int was = Math.Max(0, _ddFirst); float row = Row($"set:{Array.IndexOf(_settings, list)}:opt:"); return dy => { _dropdownHoverIndex = -1; _ddFirst = By(was, dy, row, list.Values.Length - SettingsDropdownRows); };
        }
        if (IsInstaller) { if (!_hits.Any(h => h.Id == "log")) return null; int was = _logScroll; return dy => _logScroll = Math.Clamp(was + (int)MathF.Round(dy / (19 * _s)), 0, _logOver); }
        switch (_view)
        {
            case "settings" when _settingsMaxScroll > 0: { float was = _settingsScroll; return dy => _settingsScroll = Math.Clamp(was - dy, 0, _settingsMaxScroll); }
            case "news" when !_newsOpen: { float was = _newsScroll; return dy => _newsScroll = Math.Clamp(was - dy / _s, 0, NewsScrollMax); }
            case "mods" when _modMaxScroll > 0: { int was = _modScroll; return dy => _modScroll = Math.Clamp(was - (int)MathF.Round(dy / _s), 0, _modMaxScroll); }
            case "presets":
                if (_fingerFrom.X * _pixelScale < _presetSplit) { int was = _presetFirst; float row = Row("ps:sel:"); return dy => _presetFirst = By(was, dy, row, int.MaxValue); }   // (the painting ends them)
                else { int was = _presetModFirst; float row = Row("ps:mod:"); return dy => _presetModFirst = By(was, dy, row, int.MaxValue); }
            case DownloadsPage when _dlMost > 0: { float was = _dlScroll; return dy => _dlScroll = Math.Clamp(was - dy, 0, _dlMost); }
            case ProgressPage:
                if (_progWide ? _fingerFrom.X * _pixelScale < _progSplit : _fingerFrom.Y * _pixelScale < _progSplitY)
                { if (_progMost <= 0) return null; float was = _progScroll; return dy => _progScroll = Math.Clamp(was - dy, 0, _progMost); }
                if (_progLogOver <= 0) return null;
                { int was = _progLogScroll; return dy => _progLogScroll = Math.Clamp(was + (int)MathF.Round(dy / (19 * _s)), 0, _progLogOver); }
            case "profile" when _fighterPickOpen:
                { int was = _fighterFirst; float row = Row("comp:pick:"); return dy => { _fighterFirst = By(was, dy, row, FighterEntries().Count - _fighterShown); PickFighterLine(Math.Clamp(_fighterSel, _fighterFirst, _fighterFirst + _fighterShown - 1)); }; }
            case "profile" when ReplaysOpen && _replayLines.Count > _replayShown:
                { int was = _replayFirst; float row = Row("comp:replay:"); return dy => _replayFirst = By(was, dy, row, _replayLines.Count - _replayShown); }
            default: return null;
        }
    }

    // Let go in motion, a list runs on for a moment. A press, a key or another page ends it.
    void RunOn()
    {
        if (_fling == 0 || _finger != null) return;
        float dt = (float)Math.Clamp(Now - _flingAt, 0, .05); _flingAt = Now;
        if (_view != _flingOn || HasPrompt && _folders == null || _keys || _used != UsedLast.Mouse || Math.Abs(_fling) < 40 * _s) { _fling = 0; return; }
        _fingerY += _fling * dt; _fling *= MathF.Exp(-dt * 4.5f); _fingerMoves!(_fingerY); InvalidateVisual();
    }
}
