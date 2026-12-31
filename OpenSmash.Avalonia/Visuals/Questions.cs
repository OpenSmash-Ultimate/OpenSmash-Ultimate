// The boxes that ask or tell something: a title on black, a few words, and the answers as tiles side by side. A box springs open
// over the darkened page and is gone at once when it is answered. The chosen answer has the menus' yellow frame.
using System.Drawing;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    /// <param name="Loses">what it does takes something away: red instead of yellow</param>
    sealed record Answer(string Id, string Text, bool Main = false, bool On = true, bool Loses = false);
    /// <param name="Key">the same for as long as it is the same question</param>
    /// <param name="Extra">paints what stands between the words and the answers, in the box's inner width: at x, y, width</param>
    /// <param name="Still">it only fades in, for a text box of the window's own that lies over it</param>
    sealed record Question(object Key, string Title, (string Text, float Px)[] Words, Answer[] Answers, float Wide = 660,
        float ExtraHeight = 0, Action<Graphics, float, float, float>? Extra = null, bool Still = false);

    readonly Dictionary<object, (Question Q, double At)> _asked = [];
    readonly HashSet<object> _askedNow = [];
    (Question Q, double At)? _askedLast;

    // What is told while a question is open waits for its answer: in the question's place it would take the answer meant for it.
    readonly Queue<Prompt> _toldLate = [];
    void TellLate() { if (_modal == null && _toldLate.TryDequeue(out var told)) _modal = told; }

    void PaintQuestions(Graphics g, int W, int H)
    {
        _askedNow.Clear();
        if (_pluginPrompt) PaintPluginPrompt(g, W, H);
        if (_newModsPrompt) PaintNewModsPrompt(g, W, H);
        if (_rebuildPrompt) PaintRebuildPrompt(g, W, H);
        if (_shaderPrompt) PaintShaderPrompt(g, W, H);
        if (_updatePrompt) PaintUpdatePrompt(g, W, H);
        if (_sharePrompt) PaintSharePrompt(g, W, H);
        if (_checkModsPrompt) PaintCheckModsPrompt(g, W, H);
        if (_presetAsk != "") PaintPresetAsk(g, W, H);
        if (_modal != null) PaintModal(g, W, H);
        foreach (var gone in _asked.Keys.Where(k => !_askedNow.Contains(k)).ToArray()) { _askedLast = (_asked[gone].Q, Now); _asked.Remove(gone); }
        if (_askedLast is not { } last) return;
        float left = Lively && _askedNow.Count == 0 ? 1 - (float)(Now - last.At) / .09f : 0;
        if (left is <= 0 or > 1) { _askedLast = null; return; }
        int hits = _hits.Count;
        PaintBox(g, W, H, last.Q, left, .97f + .03f * left);
        _hits.RemoveRange(hits, _hits.Count - hits);   // (nothing of a box that is going can be pressed)
    }

    // The question's own hits lie over a block that keeps the page from being pressed.
    void Ask(Graphics g, int W, int H, Question q)
    {
        _askedNow.Add(q.Key);
        double at = _asked.TryGetValue(q.Key, out var was) ? was.At : Now;
        _asked[q.Key] = (q, at);
        float t = Lively ? Clamp01((float)(Now - at) / .15f) : 1, u = t - 1;
        PaintBox(g, W, H, q, Clamp01(t * 2.2f), q.Still ? 1 : .86f + .14f * (1 + 2.4f * u * u * u + 1.4f * u * u));   // (a little past its size, then back)
    }

    static readonly Color AskInk = Color.FromArgb(255, 32, 38, 46);
    const float AskPad = 36, AskHead = 64, AskButton = 54, AnswerPx = 20;
    void PaintBox(Graphics g, int W, int H, Question q, float seen, float size)
    {
        float s = _s, pad = AskPad * s, gap = 16 * s, bh = AskButton * s, longest = q.Answers.Length == 0 ? 0 : q.Answers.Max(a => WordWidth(a.Text, AnswerPx * s) + (Signed(a.Id) ? StartRoom * s : 0));   // (with or without a controller, so that the box keeps its size)
        using (var b = new SolidBrush(Color.FromArgb((int)(165 * seen), 0, 0, 0))) g.FillRectangle(b, 0, 0, W, H - StatusH * s);   // (not the help bar: it says what the buttons do in the box)

        // the answers, all as wide as the longest: beside each other, or above each other in a window too narrow for that
        float wide = q.Answers.Length == 0 ? 0 : Math.Max(170 * s, longest + 60 * s);
        int across = Math.Max(1, q.Answers.Length); bool stacked = false;
        // (a box is a little wider for long answers, as other languages have them)
        float mw = Math.Min(Within(across * wide + (across - 1) * gap + 2 * pad, q.Wide * s, q.Wide * 1.25f * s), W - 40 * s), inner = mw - 2 * pad;
        // (a tall window has room for them above each other before their words get too small)
        if (across * wide + (across - 1) * gap > inner)
        {
            float fit = (inner - (across - 1) * gap) / across;
            if (fit >= wide * .8f || fit >= 150 * s && (W > H * 1.3f || fit - 28 * s >= longest * .74f)) wide = fit; else { (stacked, across) = (true, 1); wide = Math.Min(inner, wide * 1.4f); }
        }
        float px = Math.Min(1, (wide - 28 * s) / Math.Max(1, longest)) * AnswerPx * s;   // (all of them in one size)
        int down = stacked ? q.Answers.Length : q.Answers.Length > 0 ? 1 : 0;
        float answers = down * bh + Math.Max(0, down - 1) * gap;

        // the words, smaller when a long list would not fit
        float extra = q.ExtraHeight * s, room = H - 40 * s - AskHead * s - 26 * s - extra - 30 * s - answers - 30 * s, small = 1;
        float[] tall; float words;
        while (true)
        {
            tall = q.Words.Select(p => p.Text == "" ? 0 : g.MeasureString(OpenSmash.Launcher.UiLocale.Text(p.Text), FB(p.Px * small * s), (int)inner).Height + 4 * s).ToArray();
            words = tall.Sum() + Math.Max(0, tall.Count(t => t > 0) - 1) * 14 * s;
            if (words <= room || small < .7f) break;
            small -= .06f;
        }
        words = Math.Min(words, Math.Max(room, 20 * s));
        float mh = AskHead * s + 26 * s + words + extra + 30 * s + answers + 30 * s, mx = MathF.Round((W - mw) / 2), my = MathF.Round((H - mh) / 2);

        var st = PushFade(g, seen, 0);
        g.TranslateTransform(W / 2f * (1 - size), H / 2f * (1 - size)); g.ScaleTransform(size, size);
        using (var b = new SolidBrush(A(Color.Black))) g.FillRectangle(b, mx - 4 * s, my - 4 * s, mw + 8 * s, mh + 8 * s);
        using (var b = new SolidBrush(A(Color.FromArgb(255, 246, 248, 250)))) g.FillRectangle(b, mx, my, mw, mh);
        PromptHead(g, q.Title, mx, my, mw, s);
        float y = my + (AskHead + 26) * s, end = y + words;
        for (int i = 0; i < q.Words.Length; i++)
        {
            if (tall[i] <= 0 || y >= end) continue;
            ArtworkTheme.DrawWrapped(g, q.Words[i].Text, FB(q.Words[i].Px * small * s), A(q.Words[i].Px >= q.Words[0].Px ? AskInk : ArtworkTheme.Mix(AskInk, Color.White, .3f)), mx + pad - 2 * s, y, inner + 4 * s, Math.Min(tall[i], end - y));
            y += tall[i] + 14 * s;
        }
        q.Extra?.Invoke(g, mx + pad, end, inner);
        float ay = my + mh - 30 * s - answers, ax = mx + (mw - across * wide - (across - 1) * gap) / 2;
        for (int i = 0; i < q.Answers.Length; i++)
        {
            var a = q.Answers[stacked ? q.Answers.Length - 1 - i : i];   // (the main one is the last beside the others, the first above them)
            PaintAnswer(g, a, stacked ? ax : ax + i * (wide + gap), stacked ? ay + i * (bh + gap) : ay, wide, bh, px);
        }
        PopFade(g, st);
    }

    // The page's colour, but not Ranked's red, which would say that something is lost.
    Color ChosenAnswer() { var c = ArtworkTheme.Accent; return c.R > 180 && c.G < 90 && c.B < 90 ? Slate : Vivid(c); }

    // One answer, as the game's OK: a straight tile, yellow for what the box is for (red where that takes something away) and pale for
    // the others. Chosen, it has the rows' frame, its colour in full and its word in white with a black edge.
    void PaintAnswer(Graphics g, Answer a, float x, float y, float w, float h, float px)
    {
        float s = _s;
        (float, float)[] shape = [(x, y), (x + w, y), (x + w, y + h), (x, y + h)];
        bool on = a.On && _hover == a.Id;
        void Fill((float X, float Y)[] at, Color c) { using var p = PolyPath(at); using var b = new SolidBrush(A(c)); g.FillPath(b, p); }
        Pressable(g, a.Id, shape, () =>
        {
            if (on)
            {
                float o = 8 * s;
                using (var b = new LinearGradientBrush(new RectangleF(x - o, y - o, w + 2 * o, h + 2 * o), A(FrameYellow), A(FrameOrange), LinearGradientMode.Horizontal)) g.FillRectangle(b, x - o, y - o, w + 2 * o, h + 2 * o);
                BreatheFrame(g, shape, 8 * s, 3.5f * s);
            }
            Fill(Wider(shape, (on ? 3.5f : 2) * s), !a.On ? Color.FromArgb(255, 150, 156, 163) : on ? Color.Black : SlateEdge);
            Fill(shape, !a.On ? Color.FromArgb(255, 196, 201, 207) : a.Loses ? SetupRed : a.Main ? on ? Color.FromArgb(255, 255, 214, 40) : Color.FromArgb(255, 253, 228, 62) : on ? ChosenAnswer() : Pale);
            if (on) Hatch(g, x, y, w, h, .12f);
            Color ink = !a.On ? Color.FromArgb(255, 120, 126, 133) : on || a.Loses ? Color.White : a.Main ? Color.FromArgb(255, 60, 40, 8) : Slate;
            bool dense = UiLocaleText(a.Text).Any(c => c >= 0x2e80);   // (kanji and hangul fill up under a black edge at this size)
            if (dense && on && a.Main && !a.Loses) ink = Color.FromArgb(255, 60, 40, 8);
            // Start presses it: its sign stands at the left end, and the word in the middle of the tile, or of what is left where it is long
            float sign = a.On ? PaintStart(g, a.Id, x + 12 * s, y + h / 2, MathF.Round(30 * s)) : 0, from = sign > 0 ? sign + 25 * s : 0;
            float size = Math.Min(px, px * (w - (sign > 0 ? from + 12 * s : 28 * s)) / Math.Max(1, WordWidth(a.Text, px)));
            PaintWord(g, a.Text, Math.Max(x + w / 2, x + from + WordWidth(a.Text, size) / 2), y + h / 2, size, ink, on && !dense ? 1 : 0);
        }, on);
        Says(a.Id, a.Text); if (a.On) AddHit(a.Id, x, y, w, h);
    }

    void PaintModal(Graphics g, int W, int H)
    {
        var m = _modal!;
        _hits.Clear();
        var answers = new List<Answer>();
        if (m.No != "") answers.Add(new("modal:no", m.No));
        if (m.Mid != "") answers.Add(new("modal:mid", m.Mid));
        if (m.Also != "") answers.Add(new("modal:also", m.Also));
        answers.Add(new("modal:yes", m.Yes, true, Loses: m.Loses));
        int files = m.Files?.Count ?? 0;
        Ask(g, W, H, new(m, m.Title, [(OpenSmash.Launcher.UiLocale.Message(m.Body), 18), (OpenSmash.Launcher.UiLocale.Message(m.Small), 15.5f)], [.. answers], m.Also != "" ? 900 : m.Mid != "" ? 780 : files > 0 ? 700 : 640,
            files > 0 ? files * FoundRow + 14 : 0, files > 0 ? (d, x, y, w) => PaintFoundFiles(d, m.Files!, x, y, w) : null));
    }

    void PaintPluginPrompt(Graphics g, int W, int H)
    {
        AddHit("plugin_prompt:block", 0, 0, W, H);
        string title = _pluginPromptKind switch { "refresh" => "Refresh plugin", "game" => "Update the game", _ => "Update plugins" };
        Ask(g, W, H, new("plugin", title, [(_pluginPromptText, 18)],
            _pluginPromptMust ? [new("plugin_prompt:cancel", _pluginPromptPlays ? "Cancel" : "Later"), new("plugin_prompt:build", title, true)] : _pluginPromptPlays ? [new("plugin_prompt:cancel", "Cancel"), new("plugin_prompt:play", "Play anyway"), new("plugin_prompt:build", title, true)] : [new("plugin_prompt:cancel", "Later"), new("plugin_prompt:build", title, true)], 760));
    }

    void PaintNewModsPrompt(Graphics g, int W, int H)
    {
        AddHit("newmods:block", 0, 0, W, H);
        int count = _newMods.Count;
        string names = string.Join(", ", _newMods.Take(4));
        if (count > 4) names += OpenSmash.Launcher.UiLocale.Format(" and {0} more", count - 4);
        string body = OpenSmash.Launcher.UiLocale.Format(count == 1 ? "{0} is new in the mods folder." : "{0} are new in the mods folder.", names);
        // (this only switches them on; a plugin that must be built has a question of its own afterwards: PrepareExternalChanges)
        string then = count == 1 ? "Adding it turns it on. You can turn it off on the Mods page." : "Adding them turns them on. You can turn them off on the Mods page.";
        Ask(g, W, H, new("newmods", count == 1 ? "New mod found" : "New mods found", [(body, 18), (then, 18)], [new("newmods:build", count == 1 ? "Add mod" : "Add mods", true)], 700));
    }

    void PaintRebuildPrompt(Graphics g, int W, int H)
    {
        AddHit("rebuild_prompt:block", 0, 0, W, H);
        Ask(g, W, H, new("rebuild", "Rebuild plugins",
            [("Refresh plugins when a moveset or plugin has changed.", 18), ("Update plugins when a mod changes the game itself, or after adding a community plugin. This builds part of the game again.", 18)],
            [new("rebuild_prompt:cancel", "Cancel"), new("rebuild_prompt:update", "Update plugins"), new("rebuild_prompt:refresh", "Refresh plugins", true)], 760));
    }

    void PaintShaderPrompt(Graphics g, int W, int H)
    {
        AddHit("shader_prompt:block", 0, 0, W, H);
        Ask(g, W, H, new("shaders", "Finish shaders",
            [("Shaders aren't done yet, so effects can stutter the first time they show up. Pick how hard this PC works on them. You can play while they compile.", 18)],
            [new("shader_prompt:later", "Later"), new("shader_prompt:low", "Low"), new("shader_prompt:medium", "Medium"), new("shader_prompt:high", "High", true)], 820));
    }

    void PaintUpdatePrompt(Graphics g, int W, int H)
    {
        AddHit("update_prompt:block", 0, 0, W, H);
        Ask(g, W, H, new("update", "Update available", [(OpenSmash.Launcher.UiLocale.Message(_updateMessage), 19), (_updateDetail ?? "", 16)],
            [new("update_prompt:later", "Remind later"), new("update_prompt:update", "Update", true, !_updateApplying)], 700, 52, (d, x, y, w) =>
            {
                float s = _s, z = 24 * s, by = y + 16 * s, h = 36 * s, top = by + (h - z) / 2; const string text = "Don't show this again";
                bool on = _hover == "update_prompt:dont";
                (float, float)[] box = [(x, top), (x + z, top), (x + z, top + z), (x, top + z)];
                void Fill((float X, float Y)[] at, Color c) { using var p = PolyPath(at); using var b = new SolidBrush(A(c)); d.FillPath(b, p); }
                if (on) Fill(Wider(box, 6 * s), FrameYellow);
                Fill(Wider(box, 2.5f * s), Color.Black); Fill(box, _updateDontShow ? Vivid(ArtworkTheme.Accent) : Color.White);
                if (_updateDontShow)
                    using (var pen = new Pen(A(Color.White), 3.4f * s) { LineJoin = LineJoin.Miter })
                        d.DrawLines(pen, new[] { new PointF(x + z * .2f, top + z * .52f), new PointF(x + z * .42f, top + z * .74f), new PointF(x + z * .8f, top + z * .28f) });
                ArtworkTheme.Label(d, text, FB(16 * s), A(AskInk), x + z + 14 * s, by, h);
                AddHit("update_prompt:dont", x - 6 * s, by, z + 26 * s + ArtworkTheme.TextWidth(d, text, FB(16 * s)), h);
            }));
    }

    // (two rows, each a code (one line of text to paste in a chat) or a file: yours out, a friend's in)
    void PaintSharePrompt(Graphics g, int W, int H)
    {
        AddHit("share_prompt:block", 0, 0, W, H);
        Ask(g, W, H, new("share", "Share mods",
            [("Send your mods to a friend as a code or a file, or install a friend's. The mods download from GameBanana.", 18)],
            [new("share_prompt:cancel", "Close")], 760, 16 + 2 * 70, (d, x, y, w) =>
            {
                float s = _s, gap = 16 * s, bw = Math.Min(200 * s, (w - 190 * s) / 2 - gap), left = x + w - 2 * bw - gap, ry = y + 22 * s;
                float px = 19 * s, most = new[] { "Copy code", "Save file", "Paste code", "Open file" }.Max(l => WordWidth(l, px)); px = Math.Min(px, px * (bw - 30 * s) / most);   // (all four alike)
                foreach (var (name, code, codeText, file, fileText) in new[] { ("Your mods", "share_prompt:copy", "Copy code", "share_prompt:share", "Save file"), ("A friend's mods", "share_prompt:paste", "Paste code", "share_prompt:install", "Open file") })
                {
                    var (f, shown) = FitNav(d, name, 19 * s, left - x - 14 * s);
                    ArtworkTheme.Label(d, shown, f, A(AskInk), x, ry, 50 * s);
                    PaintAnswer(d, new(code, codeText, true), left, ry, bw, 50 * s, px);
                    PaintAnswer(d, new(file, fileText), left + bw + gap, ry, bw, 50 * s, px);
                    ry += 70 * s;
                }
            }));
    }

    void PaintCheckModsPrompt(Graphics g, int W, int H)
    {
        AddHit("check_prompt:block", 0, 0, W, H);
        Ask(g, W, H, new("check", "Check mods", [(_checkModsText, 17)],
            _checkModsUpdates.Count > 0 ? [new("check_prompt:close", "Close"), new("check_prompt:install", "Install updates", true)] : [new("check_prompt:close", "Close", true)], 760));
    }
}
