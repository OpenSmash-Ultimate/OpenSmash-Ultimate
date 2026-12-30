// The keyboard on the screen: a pad's way to fill a text box of Settings. Confirm types the chosen letter, back takes the last
// one away, the start button is done. A real keyboard types into it too.
using System.Drawing;
using Avalonia.Input;
using OpenSmash.Launcher;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    sealed class TextBoard { public string Title = "", Text = ""; public int Max; public bool Secret, Shift, Code, Fresh; public required Action<string> Done; public Func<string, string[]>? Offer; public string[] Offered => Fresh || Offer == null ? [] : Offer(Text); }   // (Offer: whole words for what is typed so far)
    TextBoard? _board; double _boardAt;
    static readonly string[] BoardSmall = ["1234567890", "qwertyuiop", "asdfghjkl-", "zxcvbnm.:/"], BoardLarge = ["!@#$%^&*()", "QWERTYUIOP", "ASDFGHJKL_", "ZXCVBNM,;'"];
    internal string? BoardText => _board?.Text;

    /// <param name="fresh">the text is only a suggestion or an earlier search: the first letter takes its place</param>
    void OpenBoard(string title, string text, int max, bool secret, Action<string> done, bool fresh = false)
    {
        _board = new TextBoard { Title = title, Text = text, Max = max, Secret = secret, Fresh = fresh && text != "", Done = done }; _boardAt = Now; _hover = "";
        UpdateNativeControls(); InvalidateVisual();
    }
    void CloseBoard(bool keep)
    {
        var b = _board; _board = null; _hover = _boardBack; _boardBack = ""; UpdateNativeControls(); InvalidateVisual();
        if (keep) b?.Done(b.Text);
    }
    string _boardBack = "";   // (what was chosen under it)

    // For a room code: only the letters a code has, and its ten places in place of the text box (PlayRoom.cs). The game's digits, room_code.h.
    static readonly string[] BoardCode = ["01234567", "89abcdef", "ghjkmnpq", "rstvwxyz"];
    void OpenCodeBoard()
    {
        OpenBoard("Room code", _roomTyped, CodeLetters, false, v => { if (v == _roomTyped) return; if (_roomTyped != "") RoomErase(true); RoomType(v); });
        _board!.Code = true;
    }
    static bool CodeKey(TextBoard b, char small) => b.Text.Length != 0 || FirstKey(small);
    static bool FirstKey(char small) => OpenSmash.Core.PrivatePlay.FirstLetter(char.ToUpperInvariant(small));   // (few letters can be the first)

    void BoardType(string text)
    {
        if (_board is { Code: true } b)
        {
            foreach (char c in CodeOnly(text).ToLowerInvariant())
            {
                if (!BoardCode.Any(r => r.Contains(c)) || !CodeKey(b, c) || b.Text.Length == CodeLetters && !FirstKey(c)) { Refuse(Key.Right); continue; }
                Sound(MenuSound.Type); b.Text = (b.Text.Length == CodeLetters ? "" : b.Text) + char.ToUpperInvariant(c);   // (over a whole code a new one begins)
                if (b.Text.Length == CodeLetters) _hover = "key:done";
            }
            return;
        }
        if (_board!.Fresh && text.Any(c => !char.IsControl(c))) { _board.Text = ""; _board.Fresh = false; }
        bool full = _board!.Text.Length >= _board.Max;
        foreach (char c in text) if (!char.IsControl(c)) { if (full) { Refuse(Key.Right); break; } Sound(MenuSound.Type); _board.Text += c; full = _board.Text.Length >= _board.Max; }
    }
    void BoardDelete() { if (_board!.Text == "") { Bump(Key.Left); return; } Sound(MenuSound.Erase); if (_board.Fresh) { _board.Text = ""; _board.Fresh = false; } else if (_board.Text.Length > 0) _board.Text = _board.Text[..^1]; }
    double _boardDeleted = -9;   // (when a controller last deleted there)
    bool BoardBacksOut => _board is { Text: "" };
    void BoardKeyDown(Key key)
    {
        // (a controller's back deletes; on an empty box it closes without saving, so that back leads back here too. Not in a row
        // of quick presses: the one after the last letter would close it, and the next would leave the page.)
        if (key == Key.Escape && _padKey && BoardBacksOut && Now - _boardDeleted > .5) { _boardDeleted = -9; Activate("key:cancel"); }
        else if (key == Key.Escape && _padKey) { if (_board!.Text.Length > 0) _boardDeleted = Now; BoardDelete(); }
        else if (key == Key.Escape) Activate("key:cancel");
        else if (key == Key.Back) BoardDelete();
        else if (key == Key.F10 || key == Key.Enter && !_padKey) Activate("key:done");
        else if (key == Key.Space && _padKey) BoardType(" ");
        else if (key is Key.PageUp or Key.PageDown && _padKey && !_board!.Code) _board!.Shift = !_board.Shift;
        else if (key is Key.Left or Key.Right && _keys && !_padStill && RowEnd(key) is { } end) _hover = end;
        else HandleFocusKey(key);
        InvalidateVisual();
    }
    // The triggers go along the words that are offered, from wherever on the keyboard; without any they are the capitals.
    bool StepOffer(int way)
    {
        int n = _board?.Offered.Length ?? 0; if (n == 0) return false;
        int at = _hover.StartsWith("key:offer:") && int.TryParse(_hover[10..], out int on) ? on + way : way > 0 ? 0 : n - 1;
        _hover = "key:offer:" + (at + n) % n; Sound(MenuSound.Move); return true;
    }
    // Past the end of a row of keys: its other end, so that p is one press from q.
    string? RowEnd(Key key)
    {
        var items = FocusItems(); var on = items.FirstOrDefault(i => i.Id == _hover); if (on.Id == null) return null;
        var row = items.Where(i => Math.Abs(i.R.Top - on.R.Top) < 2).OrderBy(i => i.R.X).ToList();
        return row.Count < 2 ? null : key == Key.Right && row[^1].Id == on.Id ? row[0].Id : key == Key.Left && row[0].Id == on.Id ? row[^1].Id : null;
    }
    void ActivateBoard(string id)
    {
        if (!id.StartsWith("key:")) return;
        switch (id)
        {
            case "key:shift": _board!.Shift = !_board.Shift; break;
            case "key:space": BoardType(" "); break;
            case "key:delete": BoardDelete(); break;
            case "key:cancel": CloseBoard(false); break;
            case "key:done": CloseBoard(true); break;
            case { } word when word.StartsWith("key:offer:"):
                if (int.TryParse(word[10..], out int nth) && _board!.Offered is var offered && nth < offered.Length) { _board.Text = offered[nth]; CloseBoard(true); }
                break;
            default:
                if (_board!.Code) { BoardType(id[4..]); break; }
                // (named by the small letter, so that the choice stays where it is when the letters change)
                for (int r = 0; r < 4; r++) if (BoardSmall[r].IndexOf(id[4..]) is var i and >= 0) BoardType((_board!.Shift ? BoardLarge : BoardSmall)[r][i].ToString());
                break;
        }
        InvalidateVisual();
    }

    void PaintBoard(Graphics g, int W, int H)
    {
        if (_board is not { } b) return;
        float s = _s, k = Math.Min(1, (W / s - 32) / 800) * s, e = ArtworkTheme.Ease(Clamp01((float)(Now - _boardAt) / .14f));
        _hits.Clear();
        using (var veil = new SolidBrush(Color.FromArgb((int)(170 * e), 0, 0, 0))) g.FillRectangle(veil, 0, 0, W, H - StatusH * s);
        float w = 800 * k, h = (b.Offer != null ? 526 : 472) * k, x = (W - w) / 2, y = (H - StatusH * s - h) / 2 + 12 * s + (1 - e) * 24 * s;
        float was = _alpha; _alpha = e;
        using (var edge = new SolidBrush(A(Color.Black))) g.FillRectangle(edge, x - 4 * k, y - 4 * k, w + 8 * k, h + 8 * k);
        using (var paper = new SolidBrush(A(OptPale))) g.FillRectangle(paper, x, y, w, h);
        PromptHead(g, b.Title, x, y, w, k, 54);

        // what is typed, its end always in sight
        float fx = x + 26 * k, fy = y + 72 * k, fw = w - 52 * k, fh = 54 * k;
        if (b.Code)
        {   // (the places as they are on the page)
            fh = 96 * k;
            using (var under = new SolidBrush(A(ArtworkTheme.Mix(PageColor(), Color.Black, .84f)))) g.FillRectangle(under, fx, fy, fw, fh);
            PaintCode(g, [(fx, fy), (fx + fw, fy), (fx + fw, fy + fh), (fx, fy + fh)], PageColor(), true, b.Text, false);
        }
        else SettingsBox(g, fx, fy, fw, fh, 1, true);
        string shown = b.Code ? "" : b.Secret ? new string('\u2022', b.Text.Length) : b.Text; var f = FB(24 * k, true);
        float Width(string t) => t == "" ? 0 : ArtworkTheme.TextWidth(g, t + "|", f, localize: false) - ArtworkTheme.TextWidth(g, "|", f, localize: false);
        while (shown.Length > 0 && Width(shown) > fw - 44 * k) shown = shown[1..];
        if (b.Fresh) using (var marked = new SolidBrush(A(PillYellow))) g.FillRectangle(marked, fx + 17 * k, fy + 9 * k, Width(shown) + 4 * k, fh - 18 * k);   // (as chosen text is in the other boxes: Look.cs)
        if (shown != "") ArtworkTheme.DrawText(g, shown, f, A(OptInk), fx + 16 * k, fy + 10 * k, fw, fh - 12 * k, localize: false);
        if (!b.Code && (FrozenTime != null || (Now - _boardAt) % 1 < .6)) using (var caret = new SolidBrush(A(Vivid(PageColor())))) g.FillRectangle(caret, fx + 19 * k + Width(shown), fy + 11 * k, 3 * k, fh - 22 * k);

        float gap = 8 * k, cw = (fw - 9 * gap) / 10, ch = 52 * k, top = fy + fh + (b.Offer != null ? 74 : 20) * k;
        void Cap(string id, string label, float cx, float cy, float wide, bool lit = false, bool off = false)
        {
            float full = _alpha; if (off) _alpha *= .35f;
            bool on = _hover == id, down = Press(id) > 0, main = id == "key:done";   // (yellow, as the answer of a box)
            Still(g, $"cap:{label}:{on}:{lit}:{main}:{down}:{wide}", cx, cy, wide, ch, 8 * k, (d, l, t) =>
            {
                if (on) using (var p = ArtworkTheme.RoundRect(l - 6 * k, t - 6 * k, wide + 12 * k, ch + 12 * k, 12 * k)) using (var br = new SolidBrush(PillYellow)) d.FillPath(br, p);
                using (var p = ArtworkTheme.RoundRect(l - 2 * k, t - 2 * k, wide + 4 * k, ch + 4 * k, 9 * k)) using (var br = new SolidBrush(OptInk)) d.FillPath(br, p);
                using (var p = ArtworkTheme.RoundRect(l, t, wide, ch, 7 * k)) using (var br = new SolidBrush(on || lit ? Vivid(PageColor()) : main ? Color.FromArgb(255, 253, 228, 62) : down ? OptBlock : Color.White)) d.FillPath(br, p);
                float px = (label.Length > 1 ? 20 : 25) * k; px *= Math.Min(1, (wide - 14 * k) / NameWidth(label, px));
                if (label.Length == 1 && !char.IsLetterOrDigit(label[0])) { var cf = FB(25 * k, true); ArtworkTheme.Label(d, label, cf, on ? Color.White : OptInk, l, t, ch, 0, StringAlignment.Center, wide); }
                else PaintName(d, label, l + wide / 2, t + ch / 2, px, on || lit ? Color.White : OptInk, 0, Color.Transparent);
            });
            _alpha = full; if (off) return;
            Key? key = id switch { "key:shift" when _used == UsedLast.Pad => Key.PageUp, "key:space" => Key.Space, "key:delete" when _used == UsedLast.Pad && _board!.Text != "" => Key.Escape, "key:done" => _used == UsedLast.Pad ? Key.F10 : Key.Enter, _ => null };
            if (key is { } does) PaintBadge(g, does, cx + 2 * k, cy + 2 * k, MathF.Round(26 * k));   // (PadSigns.cs)
            AddHit(id, cx, cy, wide, ch);
        }
        if (b.Offered is { Length: > 0 } words)
        {   // (over the keys: one press up from their top row, and the search is done)
            float full = ch, each = (fw - 3 * gap) / 4; ch = 42 * k;
            for (int i = 0; i < words.Length; i++) Cap("key:offer:" + i, words[i], fx + i * (each + gap), top - 54 * k, each, true);
            if (_used == UsedLast.Pad && _usedPad is { } with && !IsGameCube(with))   // (a GameCube controller's triggers are the capitals)
            {
                PaintBadge(g, Key.Home, fx + 2 * k, top - 52 * k, MathF.Round(26 * k));
                PaintBadge(g, Key.End, fx + words.Length * (each + gap) - gap - 6 * k, top - 52 * k, MathF.Round(26 * k));
            }
            ch = full;
        }
        if (b.Code)
        {
            ch = 47 * k; gap = 7 * k; cw = (fw - 7 * gap) / 8; top = fy + fh + 16 * k; float third = (fw - 2 * gap) / 3;
            for (int r = 0; r < 4; r++) for (int i = 0; i < 8; i++) Cap("key:" + BoardCode[r][i], char.ToUpperInvariant(BoardCode[r][i]).ToString(), fx + i * (cw + gap), top + r * (ch + gap), cw, off: !CodeKey(b, BoardCode[r][i]));
            for (int i = 0; i < 3; i++) Cap(new[] { "key:delete", "key:cancel", "key:done" }[i], new[] { "Delete", "Cancel", "Done" }[i], fx + i * (third + gap), top + 4 * (ch + gap), third);
        }
        else for (int r = 0; r < 4; r++) for (int i = 0; i < 10; i++) Cap("key:" + BoardSmall[r][i], (b.Shift ? BoardLarge : BoardSmall)[r][i].ToString(), fx + i * (cw + gap), top + r * (ch + gap), cw);
        string[] low = ["key:shift", "key:space", "key:delete", "key:cancel", "key:done"], names = [b.Shift ? "abc" : "ABC", "Space bar", "Delete", "Cancel", "Done"];
        float bw = (fw - 4 * gap) / 5;
        if (!b.Code) for (int i = 0; i < 5; i++) Cap(low[i], names[i], fx + i * (bw + gap), top + 4 * (ch + gap), bw);
        _alpha = was;
    }
}
