// A setting is changed only once it was chosen with Enter or a pad's confirm: the arrows alone go from row to row and back to the
// categories, so that nothing is changed on the way (2026-12-24: Left on its way to the categories changed what it passed). A
// list or a text box is opened by the confirm; choices beside each other (Off and On too), a level, the sticks' sliders,
// Keyboard player and Setup's options are held here: Left and Right change them, the confirm again keeps the new value, Esc or a
// pad's back puts the old one back. The mouse changes things at once, as before.
using System.Drawing;
using Avalonia.Input;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    string? _editRow;          // (a setting's key, or the id of a slider or a step on Controls or in Setup)
    string _editValue = "";    // (a setting: the value shown, written when it is kept. The others show theirs at once: the value to put back)
    uint _editPad;             // (a stick's slider: the controller it is of)
    void StartEdit(string row, string value) { (_editRow, _editValue) = (row, value); _optAt = Now; _keys = true; Sound(MenuSound.Edit); }
    void EndEdit(bool keep) { _editRow = null; if (keep) _optAt = Now; Sound(keep ? MenuSound.Choose : MenuSound.Back); }

    // While a row is held or its list is open, the rest of the page lies in the shade: what the arrows change is plain at a glance.
    // Painted over everything but that row, which comes last.
    float _heldShade; static readonly Color HeldDark = Color.FromArgb(255, 16, 18, 26);
    void HeldShade(Graphics g, int W, int H, bool held)
    {
        float k = _heldShade = Glide("held", held ? 1 : 0, 34);
        if (k <= .01f) return;
        using var b = new SolidBrush(ArtworkTheme.Fade(HeldDark, .45f * k));
        g.FillRectangle(b, 0, HeaderH * _s, W, H - (HeaderH + StatusH) * _s);
    }

    // How long ago a row's value became another one; long ago when it is shown for the first time. (Its choice blinks then, as in the game.)
    readonly Dictionary<string, (string Value, double At)> _valuesShown = [];
    bool Blinks(string key, string value)
    {
        if (!_valuesShown.TryGetValue(key, out var was)) _valuesShown[key] = was = (value, -10);
        if (was.Value != value) _valuesShown[key] = was = (value, Now);
        return Lively && Now - was.At is >= 0 and < .16;
    }
    void ValueLands(Graphics g, string key, string value, float x, float y, float w, float h)
    {
        if (!Blinks(key, value)) return;
        float t = (float)(Now - _valuesShown[key].At);
        using var p = ArtworkTheme.RoundRect(x, y, w, h, 5 * _s); using var b = new SolidBrush(A(ArtworkTheme.Fade(Color.White, .75f * (1 - t / .16f)))); g.FillPath(b, p);
    }

    // What a row shows: while it is held, the value that is not written yet.
    string HeldValue(Setting row) => _editRow == row.Key ? _editValue : _iniValues.GetValueOrDefault(row.Key, row.Slider ? row.Max.ToString() : row.Values.Length > 0 ? row.Values[0] : "");

    // The keys while a row of Settings is held. null: none is.
    bool? HandleEditKey(Key key)
    {
        if (_editRow == null) return null;
        if (IsTwoWay(_editRow)) return HandleTwoWay(key);
        var visible = GetVisibleSettings(); var row = !InColumn && _sel >= 0 && _sel < visible.Length ? visible[_sel] : null;
        if (row?.Key != _editRow || !SettingOn(row) || !row.Slider && !_pillRows.Contains(row.Key)) { _editRow = null; return null; }   // (gone from under it: a game was started, the window grew narrow)
        if (key == Key.Escape) { EndEdit(false); return true; }
        if (key == Key.Enter)
        {
            string value = _editValue; bool turned = value != GetSetting(row.Key);
            if (turned && IsSwitch(row)) { _editRow = null; _optAt = Now; Activate($"set:{Array.IndexOf(_settings, row)}:opt:{Array.IndexOf(row.Values, value)}"); return true; }   // (heard as On or Off)
            EndEdit(true); if (turned) ChangeSetting(row.Key, value); return true;
        }
        if (key is not (Key.Left or Key.Right)) { if (key is Key.Up or Key.Down) Bump(key); return true; }
        int way = key == Key.Left ? -1 : 1; string was = _editValue;
        if (row.Slider) { int.TryParse(was, out int level); _editValue = LevelAt(row, level + way * (row.Max > 50 ? 5 : 1)); }
        else _editValue = row.Values[Math.Clamp(Array.IndexOf(row.Values, was) + (IsSwitch(row) ? -way : way), 0, row.Values.Length - 1)];
        if (_editValue == was) Bump(key);
        return true;
    }

    // The same for two answers outside of Settings' own rows: Storage's Save disk space, Setup's options, Profile's name on the leaderboards.
    static bool IsTwoWay(string id) => id is "storage:save_disk" or "community:shown" || id.StartsWith("opt:") && id != "opt:jobs";
    bool TwoWayOn(string id) => id switch { "storage:save_disk" => SaveDiskOn, "community:shown" => Community.Shown, _ => SetupOption(id) };
    void StartTwoWay(string id) => StartEdit(id, TwoWayOn(id) ? "on" : "off");
    bool? HandleTwoWay(Key key)
    {
        string id = _editRow!;
        if (!_hits.Exists(h => h.Id == id)) { _editRow = null; return null; }
        if (key == Key.Escape) EndEdit(false);
        else if (key is Key.Enter or Key.Space)
        {
            if (_editValue == "on" == TwoWayOn(id)) EndEdit(true); else { _editRow = null; _optAt = Now; Activate(id); }
        }
        else if (key is Key.Left or Key.Right) { string to = key == Key.Left ? "off" : "on"; if (to == _editValue) Bump(key); else { _editValue = to; Sound(MenuSound.Step); } }
        else if (key is Key.Up or Key.Down) Bump(key);
        return true;
    }
    // A click on the answer it has already.
    bool AnsweredSo(string id, bool finger = false) => IsTwoWay(id) && _pointerAt is { } p && _twoWays.TryGetValue(id, out var two) && (finger ? FingerAnswer(two, TwoWayOn(id), p.Y) : TwoWayOn(id) ? two.Yes : two.No).Contains(p);

    // The same on Controls: a stick's slider or Keyboard player. What they do is seen at once, on the drawn sticks too.
    bool? HandlePadEdit(Key key)
    {
        if (_editRow == null) return null;
        var slider = _sticks?.Selected != null ? StickSliderOf(_editRow) : null; bool player = _editRow == "keys:player" && OnKeyboard && _keyMap != null;
        if (InColumn || _remapFocus != _editRow || slider == null && !player || slider != null && _sticks!.Selected!.Id != _editPad) { _editRow = null; return null; }   // (unplugged, and the page shows another controller: its old value is not that one's)
        if (key is Key.Enter or Key.Escape)
        {
            if (key == Key.Escape && slider != null) SetStick(slider.Value, int.Parse(_editValue));
            else if (key == Key.Escape) for (int i = 0; i < 9 && _keyMap!.Player != _editValue; i++) StepKeyboardPlayer(1);
            EndEdit(key == Key.Enter); return true;
        }
        if (key is not (Key.Left or Key.Right)) { if (key is Key.Up or Key.Down) Bump(key); return true; }
        int way = key == Key.Left ? -1 : 1;
        if (slider is { } at) { int was = StickAt(at); SetStick(at, was + way); if (StickAt(at) == was) Bump(key); else Sound(MenuSound.Step); }
        else { StepKeyboardPlayer(way); Sound(MenuSound.Step); }
        return true;
    }
    bool StartPadEdit()
    {
        if (_sticks?.Selected != null && StickSliderOf(_remapFocus) is { } at) { StartEdit(_remapFocus, StickAt(at).ToString()); _editPad = _sticks.Selected.Id; }
        else if (_remapFocus == "keys:player" && _keyMap != null) StartEdit(_remapFocus, _keyMap.Player);
        else return false;
        return true;
    }
    int StickAt((bool Dz, int Stick) of) => of.Dz ? _sticks!.Deadzone[of.Stick] : _sticks!.Range[of.Stick];
    void SetStick((bool Dz, int Stick) of, int value) => Said(() => { if (of.Dz) _sticks!.SetDeadzone(of.Stick, value); else _sticks!.SetRange(of.Stick, value); });

    // The two arrows beside what is held, each while there is something on its side. (Smaller between two choices, where they have only the gap.)
    void EditArrows(Graphics g, float left, float right, float cy, bool less, bool more, float size = 1)
    {
        float s = _s * size, a = 8 * s, h = 7.5f * s, out_ = 1.5f * s * Life * (1 + MathF.Sin((float)(Now % 100) * 6));
        void Arrow(float x, int way)
        {   // (with a white edge: a level's own colours are under it)
            foreach (float k in new[] { 2.5f * s, 0 })
                Poly(g, k > 0 ? Color.White : Vivid(PageColor()), (x - way * k * .6f, cy - h - 3 * s - k * 1.6f), (x + way * (a + 4 * s + k * 1.6f), cy), (x - way * k * .6f, cy + h + 3 * s + k * 1.6f));
        }
        if (less) Arrow(left - out_, -1);
        if (more) Arrow(right + out_, 1);
    }
}
