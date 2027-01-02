// Mods > Downloads: what is being installed now, what waits for its turn and what is done, as long as the launcher is open.
// MainWindow (MarketplaceBridge.cs) runs the jobs one after the other and says here when one begins and ends; this file keeps
// their list, shows it, and takes out of it what the player does not want any more. The way in is the pale strip under the Mods
// menu (ModsMenu.cs), which says how far the job is.
using System.Drawing;
using Avalonia.Input;
using OpenSmash.Launcher;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    const string DownloadsPage = "mods_downloads", DownloadsId = "act:downloads";

    /// <summary>one mod to install: its numbers at GameBanana ("" for one from elsewhere), its name, and what Browse mods asked for, word for word</summary>
    internal sealed class ModJob(string id, string file, string name, string message = "")
    {
        static int _made;
        public readonly string Id = id, File = file, Name = name, Message = message;
        public readonly int Key = ++_made;   // (the row keeps its frame while the ones before it go)
    }
    internal const int ModsDoneKept = 20;
    internal readonly List<ModJob> ModQueue = [];
    internal readonly List<(ModJob Job, string Outcome, bool Ok)> ModsDone = [];   // (the newest first)
    internal ModJob? ModNow { get; private set; }
    /// <summary>the job can be ended without leaving anything behind, and is being ended</summary>
    internal bool ModCanStop, ModStopping;

    internal void ModBegins(ModJob job) { (ModNow, ModCanStop, ModStopping) = (job, false, false); InvalidateVisual(); }
    internal void ModEnds(string outcome, bool ok)
    {
        if (ModNow is not { } job) return;
        ModsDone.Insert(0, (job, outcome, ok)); if (ModsDone.Count > ModsDoneKept) ModsDone.RemoveAt(ModsDoneKept);
        (ModNow, ModCanStop, ModStopping) = (null, false, false); InvalidateVisual();
    }

    // ---- the strip under the Mods menu ----

    string DownloadsPercent => ModNow != null && _loadProgress >= 0 ? (int)Math.Round(_loadProgress * 100) + "%" : "";
    // (what is cut where the name is too long, and what is always there)
    (string Head, string Tail) DownloadsLine()
    {
        const string dot = "  \u00B7  ";
        return (UiLocaleText(ModNow != null ? _operationLabel : "Downloads"),
            (DownloadsPercent is { Length: > 0 } far ? dot + far : "") + (ModQueue.Count > 0 ? dot + UiLocale.Format("{0} waiting", ModQueue.Count) : ""));
    }
    string DownloadsLabel => DownloadsLine() is var (head, tail) ? head + tail : "";

    // Its words change with every percent, so they are in none of the menu's pictures (PaintPlayMenu) but painted over them.
    void PaintDownloadsStrip(Graphics g, (float X, float Y)[] at, Color c, bool lit)
    {
        float s = _s; var (l, r, tl, tr, bl, br) = TileRoom(at); float w = r - l, h = (bl - tl + br - tr) / 2;
        var on = new Perspective(w, h, new(l, tl), new(r, tr), new(r, br), new(l, bl));
        Color ink = lit ? Color.White : ArtworkTheme.Mix(c, Color.Black, .62f);
        float px = Math.Min(h * .4f, 24 * s), k = px / 100, z = px * 1.25f, between = px * .5f, room = w - 24 * s - z - between;
        var (head, tail) = DownloadsLine(); string line = head + tail;
        float Wide() => Spaced(line).W * k;
        if (Wide() is var all && all > room) { k *= Math.Max(.75f, room / all * .99f); px = k * 100; }
        for (int n = head.Length - 1; n > 0 && Wide() > room; n--) line = head[..n].TrimEnd() + "\u2026" + tail;
        float x = (w - z - between - Wide()) / 2, y = (h - z) / 2;
        DrawMark(g, "get", (a, b) => on.At(x + a * z / 48, y + b * z / 48), ink);
        var f = FH(px); var (cap, top) = ArtworkTheme.Caps(FH(100)); using var p = new GraphicsPath();
        foreach (var (letter, lx) in Spaced(line).At) p.AddString(letter, f.FontFamily, (int)f.Style, px, new PointF(x + z + between + lx * k, h / 2 - (top + cap / 2) * k), ArtworkTheme.Typo);
        p.Warp(on); InkName(g, p, px, ink, lit ? 1 : 0, Color.Transparent);
    }

    // ---- the page: its rows and which one is picked ----

    enum DownloadKind { Now, Waits, Done }
    readonly record struct DownloadRow(string Id, DownloadKind Kind, ModJob Job, int At);
    List<DownloadRow> DownloadRows() =>
    [
        .. ModNow is { } now ? new DownloadRow[] { new("dl:job:" + now.Key, DownloadKind.Now, now, 0) } : [],
        .. ModQueue.Select((job, i) => new DownloadRow("dl:job:" + job.Key, DownloadKind.Waits, job, i)),
        .. ModsDone.Select((done, i) => new DownloadRow("dl:done:" + done.Job.Key, DownloadKind.Done, done.Job, i)),
    ];
    string _dlFocus = "", _dlHover = "", _dlFramed = ""; int _dlAt; double _dlFramedAt = -9, _dlSlipped = -9;
    float _dlScroll, _dlMost, _dlRoom; bool _dlReveal; PresetGlide _dlGlide;

    void DownloadsEnter() { (_dlFocus, _dlHover, _dlFramed, _dlAt, _dlScroll, _dlReveal) = ("", _hover, "", 0, 0, false); }

    // The picked row. When it is gone (its job is done, or it was taken out) the one that came into its place is.
    int DownloadPicked(List<DownloadRow> rows)
    {
        if (rows.Count == 0) { _dlFocus = ""; return -1; }
        int at = rows.FindIndex(r => r.Id == _dlFocus);
        if (at < 0) { if (_dlFocus != "") _dlSlipped = Now; at = Math.Clamp(_dlAt, 0, rows.Count - 1); _dlFocus = rows[at].Id; }
        return _dlAt = at;
    }
    // What the upper button (Delete on the keyboard) does with it: "Remove" on one that waits, "Stop" on the one at work, "" on the rest.
    string DownloadAct
    {
        get
        {
            if (_view != DownloadsPage || IsInstaller || HasPrompt) return "";
            var rows = DownloadRows(); return DownloadPicked(rows) is >= 0 and var at ? DownloadActOf(rows[at]) : "";
        }
    }
    string DownloadActOf(DownloadRow row) => row.Kind switch { DownloadKind.Waits => "Remove", DownloadKind.Now when ModCanStop && !ModStopping => "Stop", _ => "" };
    void DownloadPress()
    {
        if (DownloadAct == "" || Now - _dlSlipped < .4) return;   // (meant for the row that was there a moment ago)
        Activate("dl:out:" + _dlFocus[7..]);
    }

    bool ActivateDownloads(string id)
    {
        if (id == DownloadsId) { Navigate(DownloadsPage); return true; }
        if (!id.StartsWith("dl:")) return false;
        if (!id.StartsWith("dl:out:")) { _dlFocus = id; return true; }
        var rows = DownloadRows(); int at = rows.FindIndex(r => r.Id == "dl:job:" + id[7..]);
        if (at < 0) return true;
        var row = rows[at];
        if (DownloadActOf(row) == "Stop") AskModStop(row.Job);
        else if (row.Kind == DownloadKind.Waits)
        {
            RemoveQueuedMod(row.Job); DownloadPicked(DownloadRows()); _dlSlipped = -9;
        }
        return true;
    }
    void RemoveQueuedMod(ModJob job)
    {
        ModQueue.Remove(job);
        Sound(MenuSound.Delete);
        _ = MarketplaceScript($"window.__osm && window.__osm.status({System.Text.Json.JsonSerializer.Serialize(new { modId = job.Id, state = "gone" })});");
    }
    void AskModStop(ModJob job)
    {
        Confirm("Stop this install?", job.Name + "\n\n" + UiLocaleText("What is half done is cleared away. Your other mods stay as they are."), () => { if (ModNow == job) ActionRequested?.Invoke("mods:stop"); }, "Stop", "Keep going");
        (_stopAsk, _stopRuns) = (_modal, () => ModNow == job && !ModStopping);   // (StopQuestion.cs: the question goes when the install is done under it)
    }

    bool HandleDownloadsKey(Key key)
    {
        if (key is not (Key.Up or Key.Down or Key.Left or Key.Right or Key.Enter or Key.Delete or Key.Home or Key.End)) return false;
        (_keys, _hover, _dlHover) = (true, "", "");
        if (key == Key.Delete) { DownloadPress(); return true; }
        if (key == Key.Enter) return true;   // (nothing to confirm on a row)
        var rows = DownloadRows(); int at = DownloadPicked(rows);
        int to = at < 0 ? at : key switch { Key.Up => ListStep(at - 1, rows.Count), Key.Down => ListStep(at + 1, rows.Count), Key.Home => 0, Key.End => rows.Count - 1, _ => at };   // (PadMenu.cs)
        if (to == at) Bump(key switch { Key.Home => Key.Up, Key.End => Key.Down, _ => key }); else DownloadGo(rows, to);
        return true;
    }
    void DownloadGo(List<DownloadRow> rows, int to) { (_dlAt, _dlFocus, _dlReveal) = (to, rows[to].Id, true); InvalidateVisual(); }
    // The triggers: about as many rows further as the page shows.
    bool JumpDownloads(int way)
    {
        var rows = DownloadRows(); int at = DownloadPicked(rows), to = Math.Clamp(at + way * Math.Max(1, (int)(_dlRoom / (DlPitch * _s)) - 1), 0, Math.Max(0, rows.Count - 1));
        if (at < 0 || to == at) return false;
        (_keys, _hover, _dlHover) = (true, "", ""); DownloadGo(rows, to); return true;
    }
    void DownloadsWheel(double delta) => _dlScroll = Math.Clamp(_dlScroll - Math.Sign(delta) * DlPitch * _s, 0, _dlMost);

    // ---- the page as it is painted ----

    const float DlNow = 104, DlRow = 54, DlPitch = 64, DlHead = 40;

    void PaintDownloads(Graphics g, int W, int H)
    {
        float s = _s, x = Gutter * s, w = W - 2 * x, top = (ContentTop - 8) * s, bottom = H - (StatusH + 22) * s, t = (float)(Now - _viewAt);
        PaintSectionHead(g, "Downloads", sub: true);
        var rows = DownloadRows(); _dlRoom = bottom - top;
        if (rows.Count == 0)
        {
            var none = PushFade(g, ArtworkTheme.Ease(Clamp01(t / .25f)), 0);
            ArtworkTheme.DrawWrapped(g, UiLocaleText("Nothing is downloading. Mods you install from Browse mods show up here."), FB(20 * s), A(ArtworkTheme.Text), x - 5 * s, top + 6 * s, w, 120 * s);
            PopFade(g, none); (_dlFocus, _dlMost, _dlScroll, _soundAt) = ("", 0, 0, ""); return;
        }
        // (the pointer moves the same selection as the keys, and it stays where the pointer left it)
        if (_hover != _dlHover)
        {
            _dlHover = _hover;
            if (_hover.StartsWith("dl:") && !HasPrompt) _dlFocus = _hover.StartsWith("dl:out:") ? "dl:job:" + _hover[7..] : _hover;
        }
        int picked = DownloadPicked(rows);
        if (_dlFocus != _dlFramed) (_dlFramedAt, _dlFramed) = (_dlFramed == "" ? -9 : Now, _dlFocus);
        _soundAt = _dlFocus;   // (MenuSounds.cs)

        // (where each row lies, the names over the second and third part between them)
        var place = new float[rows.Count]; var heads = new List<(string Text, float Y)>(); float y = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Kind != DownloadKind.Now && (i == 0 || rows[i - 1].Kind != rows[i].Kind)) { heads.Add((rows[i].Kind == DownloadKind.Waits ? "Waiting" : "Done", y)); y += DlHead * s; }
            place[i] = y; y += (rows[i].Kind == DownloadKind.Now ? DlNow + 16 : DlPitch) * s;
        }
        float Tall(int i) => (rows[i].Kind == DownloadKind.Now ? DlNow : DlRow) * s;
        _dlMost = Math.Max(0, y - (DlPitch - DlRow) * s - _dlRoom);
        if (_dlReveal)
        {   // (with a part of the next row in sight, and the first with all that stands over it)
            float more = 34 * s, up = picked == 0 ? 0 : place[picked] - DlHead * s, down = place[picked] + Tall(picked) + more - _dlRoom;
            _dlScroll = Math.Max(Math.Min(_dlScroll, up), down); _dlReveal = false;
        }
        _dlScroll = Math.Clamp(_dlScroll, 0, _dlMost); float from = top - MathF.Round(_dlGlide.To(_dlScroll, Now));

        var clip = g.Save(); g.SetClip(new RectangleF(0, top - 9 * s, W, _dlRoom + 18 * s), CombineMode.Intersect);
        foreach (var (text, hy) in heads) if (from + hy > top - DlHead * s && from + hy < bottom) RowText(g, text, 20 * s, ArtworkTheme.Text, x, from + hy, w, 28 * s);
        // (the picked one last: its frame lies over the rows beside it)
        foreach (int i in Enumerable.Range(0, rows.Count).OrderBy(i => i == picked))
        {
            float ry = from + place[i], h = Tall(i); if (ry + h < top - 9 * s || ry > bottom + 9 * s) continue;
            var st = Enter(i); bool on = i == picked; float at = (float)(Now - _dlFramedAt);
            if (on) { CloseIn(g, x, ry, w, h, at); SelectFrame(g, x, ry, w, h); }
            if (rows[i].Kind == DownloadKind.Now) PaintDownloadNow(g, rows[i], x, ry, w, h, on); else PaintDownloadRow(g, rows[i], x, ry, w, h, on);
            if (on) ModsFlash(g, x, ry, w, h, at);
            float seen = Math.Max(ry, top - 9 * s), low = Math.Min(ry + h, bottom + 9 * s); if (low - seen > 6 * s) AddHit(rows[i].Id, x, seen, w, low - seen);
            if (on && !ByPad && DownloadActOf(rows[i]) != "") Cross(rows[i], x + w - 44 * s, ry + (h - 36 * s) / 2, 36 * s);
            PopFade(g, st);
        }
        g.Restore(clip);
        if (_dlMost > 0 && t > .3f)
        {   // (how far the list is scrolled)
            using (var b = new SolidBrush(A(ArtworkTheme.Bg3))) g.FillRectangle(b, x + w + 11 * s, top, 5 * s, _dlRoom);
            using (var b = new SolidBrush(A(ArtworkTheme.Accent))) g.FillRectangle(b, x + w + 11 * s, top + _dlRoom * (top - from) / (_dlRoom + _dlMost), 5 * s, _dlRoom * _dlRoom / (_dlRoom + _dlMost));
        }
        _help = rows[picked] switch
        {
            { Kind: DownloadKind.Now } => UiLocaleText(ModQueue.Count > 0 ? "The mods that wait come after this one." : "This mod is being installed. You can leave this page."),
            { Kind: DownloadKind.Waits } => UiLocaleText("This one starts when the ones before it are done."),
            var done => ModsDone[done.At].Ok ? UiLocaleText("It is in Your mods now.") : UiLocale.Message(ModsDone[done.At].Outcome),
        };

        // (the rows come in one after the other, as on the other Mods pages)
        GraphicsState Enter(int i)
        {
            float e = ArtworkTheme.Ease(Clamp01((t - Math.Min(i, 8) * .018f) / .2f));
            var st = PushFade(g, e, 0); g.TranslateTransform(90 * s * (1 - e), 0); return st;
        }
        // (for the mouse, on the row it is on; a controller has a button for that)
        void Cross(DownloadRow row, float cx, float cy, float z)
        {
            string id = "dl:out:" + row.Job.Key; var r = new RectangleF(cx, cy, z, z); bool over = _hover == id, gone = Down(id); var held = PushDown(g, gone, r, 2 * s);
            if (over) using (var b = new SolidBrush(A(SetupRed))) g.FillRectangle(b, r);
            float mx = cx + z / 2, my = cy + z / 2, a = 6 * s;
            using (var pen = new Pen(A(Color.White), Math.Max(1.6f, 2.4f * s))) { g.DrawLine(pen, mx - a, my - a, mx + a, my + a); g.DrawLine(pen, mx - a, my + a, mx + a, my - a); }
            PopDown(g, held, gone, r); Says(id, DownloadActOf(row), row.Job.Name); AddHit(id, cx, cy, z, z);
        }
    }

    // The one at work: its name, its step in the words of the strip along the window's bottom, how far it is, and a bar.
    void PaintDownloadNow(Graphics g, DownloadRow row, float x, float y, float w, float h, bool on)
    {
        float s = _s, pad = 20 * s; Color fill = ModFill("mods", on, true), ink = ModInk("mods", on, true);
        string far = DownloadsPercent, step = ArtworkTheme.FitText(g, UiLocaleText(_operationLabel), FB(16 * s, true), 0, w - 2 * pad - (far == "" || !on || ByPad ? 0 : 40 * s));
        Says(row.Id, row.Job.Name, Joined(UiLocaleText(_operationLabel), _loadProgress < 0 ? "" : (int)(_loadProgress * 10) * 10 + "%"));   // (every tenth, as on the page's words)
        RowPlate(g, "mods", x, y, w, h, on, framed: true);
        float right = x + w - pad - (on && !ByPad && DownloadActOf(row) != "" ? 36 * s : 0), pw = far == "" ? 0 : ArtworkTheme.TextWidth(g, "100%", FH(30 * s), 0, false) + 14 * s;
        RowText(g, row.Job.Name, 26 * s, ink, x + pad, y + 10 * s, right - pw - x - pad, 34 * s, localize: false);
        if (far != "") RowText(g, far, 30 * s, ink, right - RowName(far, true).W * .3f * s, y + 10 * s, pw + 10 * s, 34 * s, localize: false, smaller: false);
        ArtworkTheme.DrawText(g, step, FB(16 * s, true), A(ink), x + pad - 2 * s, y + 47 * s, w - 2 * pad, 22 * s, localize: false);
        float bx = x + pad, by = y + h - 24 * s, bw = w - 2 * pad, bh = 12 * s, a = 0, b = _loadProgress;
        if (b < 0) { KeepsMoving(); float run = (float)(Now % 1.3 / 1.3) * 1.28f; (a, b) = (Math.Max(0, run - .28f), Math.Min(1, run)); }   // (no number yet: a piece runs along it)
        using (var back = new SolidBrush(A(ArtworkTheme.Mix(fill, Color.Black, on ? .42f : .16f)))) g.FillRectangle(back, bx, by, bw, bh);
        if (b > a) using (var done = new SolidBrush(A(on ? FrameYellow : KindColor("mods")))) g.FillRectangle(done, bx + bw * a, by, bw * (b - a), bh);
    }

    // One that waits, with its number, or one that is done, with what came of it. At rest it is a picture.
    void PaintDownloadRow(Graphics g, DownloadRow row, float x, float y, float w, float h, bool on)
    {
        float s = _s, block = 54 * s; bool waits = row.Kind == DownloadKind.Waits, ok = waits || ModsDone[row.At].Ok, cross = on && waits && !ByPad;
        string under = waits ? "" : UiLocale.Message(ModsDone[row.At].Outcome).Replace('\n', ' '), number = (row.At + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        Says(row.Id, row.Job.Name, waits ? Joined(UiLocaleText("Waiting"), number) : under);
        Kept(g, $"dl:{row.Kind}|{(waits ? number : "")}|{row.Job.Name}|{under}|{ok}|{on}|{cross}", x, y, w, h, g =>
        {
            RowPlate(g, "mods", x, y, w, h, on, framed: true);
            Color ink = ModInk("mods", on, true), side = !ok ? SetupRed : !waits ? SetupGreen : on ? ArtworkTheme.Mix(KindColor("mods"), Color.Black, .22f) : KindTint("mods", true);
            Poly(g, side, (x, y), (x + block + 6 * s, y), (x + block - 6 * s, y + h), (x, y + h));
            float z = 22 * s;
            if (waits) RowText(g, number, 24 * s, Color.White, x + (block - RowName(number, true).W * .24f * s) / 2, y, block, h, localize: false, smaller: false);
            else DrawMark(g, ok ? "check" : "cancel", new Turn(z / 48, 0, x + (block - z) / 2, y + (h - z) / 2).At, Color.White);
            float tx = x + block + 16 * s, tw = w - block - 32 * s - (cross ? 40 * s : 0);
            RowText(g, row.Job.Name, 21 * s, ink, tx, waits ? y : y + 5 * s, tw, waits ? h : 26 * s, localize: false);
            if (!waits) ArtworkTheme.DrawText(g, ArtworkTheme.FitText(g, under, FB(14.5f * s, true), 0, tw), FB(14.5f * s, true), A(ok || on ? ink : SetupRed), tx - 2 * s, y + 31 * s, tw + 4 * s, 19 * s, localize: false);
        });
    }
}
