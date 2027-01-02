// SPDX-License-Identifier: GPL-3.0-or-later
using System.Drawing;
using Avalonia.Input;
using OpenSmash.Core;
using OpenSmash.Launcher;

namespace OpenSmash.Visuals;

public sealed partial class ClassicSurface
{
    internal const string ProgressPage = "progress";
    const int MaxCopiedChars = 512 * 1024;

    enum ProgressRowKind { Active, Queued, History }
    readonly record struct ProgressRow(
        string Id,
        ProgressRowKind Kind,
        ProgressSnapshot Snap,
        ModJob? ModWait,
        (ModJob Job, string Outcome, bool Ok)? ModDone);

    string _progressParent = "play", _progressPlayOpen = "";
    int _progressPlaySel;
    string _progJobId = "", _progFocus = "", _progHover = "", _progFramed = "";
    int _progAt, _progLogScroll, _progLogOver, _progLogPage = 1;
    float _progScroll, _progMost, _progRoom, _progSplit, _progSplitY;
    bool _progWide = true, _progReveal;
    double _progFramedAt = -9, _progSlipped = -9, _progCopiedAt = -9;
    PresetGlide _progGlide;
    readonly List<string> _progBtnIds = [];
    (string Key, int Rev, int Count, int Dropped, string Tag, int Wide, List<(string Text, string Whole)> Rows) _progLogCache = ("", -1, -1, 0, "", 0, []);

    void ProgressEnter(string next)
    {
        if (next != ProgressPage) return;
        ProgressJobs.ClearUnseenFailure();
        if (_view != ProgressPage && !IsInstaller)
        {
            _progressParent = string.IsNullOrEmpty(_view) ? "play" : _view;
            if (_view == "play" && _playOpen != "") (_progressPlayOpen, _progressPlaySel) = (_playOpen, _sel);
            else _progressPlayOpen = "";
        }
        (_progJobId, _progFocus, _progHover, _progFramed, _progAt, _progScroll, _progLogScroll, _progReveal, _progCopiedAt) = ("", "", _hover, "", 0, 0, 0, false, -9);
        _progGlide = default;
        _progLogCache = ("", -1, -1, 0, "", 0, []);
        var rows = ProgressRows();
        if (rows.FirstOrDefault(r => r.Kind == ProgressRowKind.Active) is { Id.Length: > 0 } act)
            _progJobId = _progFocus = act.Id;
        else if (rows.FirstOrDefault(r => r.Snap.Status == ProgressStatus.Failed) is { Id.Length: > 0 } fail)
            _progJobId = _progFocus = fail.Id;
    }

    void ProgressLeave(string next)
    {
        if (_view == ProgressPage && next != ProgressPage)
        {
            if (next != "play") _progressPlayOpen = "";
            _progLogCache = ("", -1, -1, 0, "", 0, []);
        }
    }

    internal void OpenProgressFromStrip()
    {
        if (IsInstaller || HasPrompt || StartingGame || _folders != null || _board != null || _openDropdownKey != null) return;
        var (activeCount, _) = ProgressJobs.ActiveSummary();
        ProgressSnapshot? focusFail = activeCount == 0 ? ProgressJobs.UnseenFailure() : null;
        Navigate(ProgressPage);
        if (focusFail is { } fail)
        {
            string wanted = "prog:job:" + fail.Id;
            if (ProgressRows().Any(r => r.Id == wanted)) _progJobId = _progFocus = wanted;
        }
        InvalidateVisual();
    }

    void RestoreProgressPlayMenu()
    {
        if (_progressPlayOpen == "" || MenuOf(_progressPlayOpen, PlayMenus()) == null) return;
        string menu = _progressPlayOpen; int sel = _progressPlaySel;
        _progressPlayOpen = "";
        OpenPlayMenu(menu);
        _playOpenAt = Now - FlyIn;
        _sel = Math.Clamp(sel, 0, Math.Max(0, PlayChoices.Length - 1));
    }

    List<ProgressRow> ProgressRows()
    {
        var (active, queued, history) = ProgressJobs.Snapshots(includeLines: false);
        var list = new List<ProgressRow>(active.Count + queued.Count + history.Count + 8);
        foreach (var snap in active) list.Add(new("prog:job:" + snap.Id, ProgressRowKind.Active, snap, null, null));
        AddSyntheticActiveRows(list, active);

        foreach (var snap in queued) list.Add(new("prog:job:" + snap.Id, ProgressRowKind.Queued, snap, null, null));
        foreach (var q in ModQueue)
            if (!queued.Any(a => a.Kind == "mods" && string.Equals(a.Name, q.Name, StringComparison.Ordinal)))
                list.Add(new("prog:modwait:" + q.Key, ProgressRowKind.Queued,
                    new ProgressSnapshot(-10 - q.Key, "mods", q.Name, ProgressStatus.Queued, "Waiting", -1, "", 1, "", "", null, true, false, 0, 0, []), q, null));

        foreach (var snap in history) list.Add(new("prog:job:" + snap.Id, ProgressRowKind.History, snap, null, null));
        foreach (var d in ModsDone)
            if (!history.Any(a => a.Kind == "mods" && string.Equals(a.Name, d.Job.Name, StringComparison.Ordinal)))
                list.Add(new("prog:moddone:" + d.Job.Key, ProgressRowKind.History,
                    new ProgressSnapshot(-1000 - d.Job.Key, "mods", d.Job.Name, d.Ok ? ProgressStatus.Done : d.Outcome == "Stopped" ? ProgressStatus.Stopped : ProgressStatus.Failed,
                        d.Ok ? "Done" : d.Outcome, d.Ok ? 1f : -1f, "", 1, "", d.Ok ? "" : d.Outcome, null, false, false, 0, 0, []), null, d));
        return list;
    }

    void AddSyntheticActiveRows(List<ProgressRow> list, IReadOnlyList<ProgressSnapshot> active)
    {
        if (ModNow is { } mn && !active.Any(a => a.Kind == "mods"))
            list.Add(new("prog:job:modnow:" + mn.Key, ProgressRowKind.Active,
                new ProgressSnapshot(-1, "mods", mn.Name, ProgressStatus.Running, _operationLabel, _loadProgress, "", 1, "", "", null, ModCanStop && !ModStopping, ModStopping, _workSince is { } ms ? Math.Max(0, Now - ms) : 0, 0, []), null, null));
        else if (_loadOn && !active.Any(a => a.Kind is "update" or "build" or "storage" or "mods"))
            list.Add(new("prog:job:loadnow", ProgressRowKind.Active,
                new ProgressSnapshot(-2, "task", string.IsNullOrEmpty(_loadLabel) ? "Working" : _loadLabel, ProgressStatus.Running, _loadLabel, _loadProgress, "", 1, "", "", null, false, false, _workSince is { } ls ? Math.Max(0, Now - ls) : 0, 0, []), null, null));
        if (_shaderUi && !active.Any(a => a.Kind == "shaders"))
            list.Add(new("prog:job:shadersnow", ProgressRowKind.Active,
                new ProgressSnapshot(-3, "shaders", "Preparing shaders", ProgressStatus.Running, _shaderDetail, _shaderFrac, _shaderEta, 1, "", "", null, false, false, 0, 0, []), null, null));
        if (_pluginBuildUi && !active.Any(a => a.Kind == "plugins"))
            list.Add(new("prog:job:pluginsnow", ProgressRowKind.Active,
                new ProgressSnapshot(-4, "plugins", "Building plugins", ProgressStatus.Running, _pluginDetail, _pluginFrac, _pluginEta, 1, "", "", null, false, false, 0, 0, []), null, null));
    }

    ProgressSnapshot DetailSnapshot(ProgressRow row) =>
        row.Snap.Id > 0 ? ProgressJobs.Get(row.Snap.Id, includeLines: true) ?? row.Snap : row.Snap;

    bool CanOpenLogFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || Project is not { } p) return false;
        try
        {
            string full = Path.GetFullPath(path);
            string ext = Path.GetExtension(full);
            if (!ext.Equals(".log", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".txt", StringComparison.OrdinalIgnoreCase)) return false;
            string allowedRoot = Path.GetFullPath(p.PathIn("build")).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            if (!full.StartsWith(allowedRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) return false;
            return (File.GetAttributes(full) & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException) { return false; }
    }

    int ProgressPicked(List<ProgressRow> rows)
    {
        if (rows.Count == 0) { _progJobId = _progFocus = ""; return -1; }
        int at = rows.FindIndex(r => r.Id == _progJobId);
        if (at < 0)
        {
            if (_progJobId != "") _progSlipped = Now;
            at = Math.Clamp(_progAt, 0, rows.Count - 1);
            _progJobId = rows[at].Id;
            if (!IsProgButton(_progFocus)) _progFocus = _progJobId;
        }
        if (string.IsNullOrEmpty(_progFocus)) _progFocus = _progJobId;
        return _progAt = at;
    }

    static bool IsProgButton(string id) => id is "prog:copy" or "prog:openlog" or "prog:stop";

    ProgressRow? SelectedProgressRow(out List<ProgressRow> rows)
    {
        rows = ProgressRows();
        int at = ProgressPicked(rows);
        return at >= 0 ? rows[at] : null;
    }

    string ProgressCancelLabel(ProgressRow row) =>
        row.Kind == ProgressRowKind.Queued ? "Remove" : row.Snap.Cancelling ? "Stopping..." : row.Snap.CanCancel ? "Stop" : "";

    string ProgressCancelAct => _view != ProgressPage || IsInstaller || HasPrompt ? "" : SelectedProgressRow(out _) is { } row ? ProgressCancelLabel(row) : "";

    void ProgressCancelPress()
    {
        if (ProgressCancelAct == "" || Now - _progSlipped < .4) return;
        Activate("prog:stop");
    }

    bool ProgressConfirmHere =>
        _view == ProgressPage && !IsInstaller && !HasPrompt && IsProgButton(_progFocus) && _progBtnIds.Contains(_progFocus) && !_cant.ContainsKey(_progFocus);

    bool ActivateProgress(string id)
    {
        if (id == "job:strip") { if (_view == ProgressPage) GoBack(); else OpenProgressFromStrip(); return true; }
        if (!id.StartsWith("prog:")) return false;
        if (id == "prog:log") { _progHover = id; return true; }
        if (id.StartsWith("prog:job:") || id.StartsWith("prog:mod"))
        {
            if (_progJobId != id) _progLogScroll = 0;
            _progJobId = _progFocus = id;
            return true;
        }
        if (SelectedProgressRow(out _) is not { } row) return true;
        switch (id)
        {
            case "prog:copy": CopySelectedLog(row); break;
            case "prog:openlog": if (CanOpenLogFile(row.Snap.LogPath)) OpenOrSay(row.Snap.LogPath!); break;
            case "prog:stop": TriggerProgressStop(row); break;
        }
        return true;
    }

    void CopySelectedLog(ProgressRow row)
    {
        string payload = FormatCopiedLog(DetailSnapshot(row));
        if (payload.Length == 0 || CopyTextRequested is not { } copy) return;
        _ = CompleteCopyAsync(copy(payload));
    }

    async Task CompleteCopyAsync(Task<bool> copyTask)
    {
        if (await copyTask) _progCopiedAt = Now;
        else if (!HasPrompt) Alert("Could not copy the log", "");
        InvalidateVisual();
    }

    void TriggerProgressStop(ProgressRow row)
    {
        if (row.ModWait is { } waitJob)
        {
            RemoveQueuedMod(waitJob);
            ProgressPicked(ProgressRows());
            _progSlipped = -9;
        }
        else if (row.Snap.Status == ProgressStatus.Queued && ProgressJobs.RemoveQueued(row.Snap.Id))
        {
            Sound(MenuSound.Delete);
            ProgressPicked(ProgressRows());
        }
        else if (row.Snap.CanCancel && !row.Snap.Cancelling && row.Snap.Id > 0)
        {
            int cancelId = row.Snap.Id;
            Confirm("Stop this task?", row.Snap.Name, () => CancelTrackedJobRequested?.Invoke(cancelId), "Stop", "Keep going");
            (_stopAsk, _stopRuns) = (_modal, () => ProgressJobs.Get(cancelId, includeLines: false) is { Status: ProgressStatus.Running, CanCancel: true, Cancelling: false });
        }
        else if (row.Snap.Id == -1 && ModNow is { } mn && ModCanStop && !ModStopping)
        {
            AskModStop(mn);
        }
    }

    static string FormatCopiedLog(ProgressSnapshot s)
    {
        var lines = LogLinesFor(s);
        if (lines.Count == 0 && s.Error == "" && s.RestartReason == "") return "";
        var header = new List<string> { $"[{s.Name}] {StatusWords(s)}" + (s.Attempts > 1 ? $" (attempt {s.Attempts})" : "") };
        if (!string.IsNullOrEmpty(s.Step)) header.Add($"Step: {s.Step}");
        if (!string.IsNullOrEmpty(s.RestartReason)) header.Add($"Restart: {s.RestartReason}");
        if (!string.IsNullOrEmpty(s.Error)) header.Add($"Error: {s.Error}");
        if (lines.Count > 0) header.Add("");
        header.AddRange(lines);
        string text = string.Join(Environment.NewLine, header);
        return text.Length > MaxCopiedChars ? text[^MaxCopiedChars..] : text;
    }

    static IReadOnlyList<string> LogLinesFor(ProgressSnapshot s)
    {
        if (s.Lines.Count > 0) return s.Lines;
        var synthetic = new List<string>(2);
        if (!string.IsNullOrEmpty(s.Step)) synthetic.Add(s.Step);
        if (!string.IsNullOrEmpty(s.Error)) synthetic.Add("ERROR: " + s.Error);
        return synthetic;
    }

    bool HandleProgressKey(Key key)
    {
        if (key == Key.Delete) { ProgressCancelPress(); return true; }
        var rows = ProgressRows();
        if (rows.Count == 0)
        {
            if (key is Key.Up or Key.Down or Key.Left or Key.Right) { Bump(key); return true; }
            if (key is Key.Home or Key.End) { Bump(key == Key.Home ? Key.Up : Key.Down); return true; }
            return false;
        }
        if (key is Key.Home or Key.End) return HandleProgressHomeEnd(rows, key);
        if (key == Key.Enter) { if (IsProgButton(_progFocus)) Activate(_progFocus); return true; }
        if (key is not (Key.Up or Key.Down or Key.Left or Key.Right)) return false;

        (_keys, _hover, _progHover) = (true, "", "");
        return IsProgButton(_progFocus) ? HandleProgressButtonKey(key) : HandleProgressRowKey(rows, key);
    }

    bool HandleProgressHomeEnd(List<ProgressRow> rows, Key key)
    {
        (_keys, _hover, _progHover) = (true, "", "");
        if (_progLogOver > 0)
        {
            int was = _progLogScroll;
            _progLogScroll = key == Key.Home ? _progLogOver : 0;
            if (_progLogScroll == was) EdgeSound(key);
            InvalidateVisual();
            return true;
        }
        ProgressGoRow(rows, key == Key.Home ? 0 : rows.Count - 1);
        return true;
    }

    bool HandleProgressRowKey(List<ProgressRow> rows, Key key)
    {
        int at = ProgressPicked(rows);
        switch (key)
        {
            case Key.Up: if (at > 0) ProgressGoRow(rows, at - 1); else Bump(Key.Up); return true;
            case Key.Down:
                if (at < rows.Count - 1) ProgressGoRow(rows, at + 1);
                else if (!_progWide && _progBtnIds.Count > 0) _progFocus = _progBtnIds[0];
                else Bump(Key.Down);
                return true;
            case Key.Right: if (_progBtnIds.Count > 0) _progFocus = _progBtnIds[0]; else Bump(Key.Right); return true;
            default: Bump(Key.Left); return true;
        }
    }

    bool HandleProgressButtonKey(Key key)
    {
        int bi = Math.Max(0, _progBtnIds.IndexOf(_progFocus));
        switch (key)
        {
            case Key.Left: _progFocus = bi > 0 ? _progBtnIds[bi - 1] : _progJobId; return true;
            case Key.Right: if (bi < _progBtnIds.Count - 1) _progFocus = _progBtnIds[bi + 1]; else Bump(Key.Right); return true;
            case Key.Up: if (!_progWide) _progFocus = _progJobId; else Bump(Key.Up); return true;
            default: Bump(Key.Down); return true;
        }
    }

    void ProgressGoRow(List<ProgressRow> rows, int to)
    {
        if (to < 0 || to >= rows.Count) return;
        if (_progJobId != rows[to].Id) _progLogScroll = 0;
        (_progAt, _progJobId, _progFocus, _progReveal) = (to, rows[to].Id, rows[to].Id, true);
        InvalidateVisual();
    }

    bool ProgressPadJumps => !IsInstaller && _view == ProgressPage && !HasPrompt && !StartingGame && _openDropdownKey == null && (_progLogOver > 0 || _progMost > 0);

    bool JumpProgress(int way)
    {
        if (_progLogOver > 0)
        {
            int next = Math.Clamp(_progLogScroll - way * Math.Max(3, _progLogPage - 2), 0, _progLogOver);
            if (next != _progLogScroll) { (_keys, _hover, _progHover) = (true, "", ""); _progLogScroll = next; Sound(MenuSound.Page); InvalidateVisual(); return true; }
        }
        var rows = ProgressRows();
        int at = ProgressPicked(rows), to = Math.Clamp(at + way * Math.Max(1, (int)(_progRoom / (80 * _s)) - 1), 0, Math.Max(0, rows.Count - 1));
        if (at < 0 || to == at) return false;
        (_keys, _hover, _progHover) = (true, "", "");
        ProgressGoRow(rows, to); Sound(MenuSound.Page);
        return true;
    }

    void ProgressWheel(double delta, double pointerX, double pointerY)
    {
        bool onList = _progWide ? pointerX < _progSplit : pointerY < _progSplitY;
        if (onList && _progMost > 0)
        {
            double rows = WheelWhole(delta);
            if (rows != 0) _progScroll = Math.Clamp(_progScroll - Math.Sign(rows) * 76 * _s, 0, _progMost);
        }
        else
        {
            double steps = WheelWhole(delta, 1 / 3d);
            if (steps != 0) _progLogScroll = Math.Clamp(_progLogScroll + (int)Math.Round(steps * 3), 0, _progLogOver);
        }
    }

    static string ProgressKindMark(string kind) => kind switch
    {
        "shaders" => "opt:spark", "plugins" => "plug", "hdr" => "presets", "mods" => "get", "storage" => "opt:drive",
        "build" or "update" or "bootstrap" => "build", _ => "opt:page",
    };

    static Color ProgressKindColor(string kind) => kind switch
    {
        "shaders" => Color.FromArgb(255, 118, 88, 224), "plugins" => ModsTeal, "hdr" => HdrGreen, "mods" => KindColor("mods"),
        "storage" => PlayOrange, "build" or "update" or "bootstrap" => Color.FromArgb(255, 36, 106, 212), _ => Color.FromArgb(255, 62, 126, 206),
    };

    static string StatusWords(ProgressSnapshot s) => s.Cancelling ? "Stopping" : s.Status switch
    {
        ProgressStatus.Queued => "Waiting", ProgressStatus.Running => "Running", ProgressStatus.Done => "Done", ProgressStatus.Failed => "Failed", ProgressStatus.Stopped => "Stopped", _ => "",
    };

    static Color StatusColor(ProgressSnapshot s) => s.Status switch
    {
        ProgressStatus.Done => SetupGreen, ProgressStatus.Failed => SetupRed, ProgressStatus.Stopped => PlayOrange,
        ProgressStatus.Queued => Color.FromArgb(255, 92, 110, 126), _ => ProgressKindColor(s.Kind),
    };

    List<(string Text, string Whole)> ProgressLogRows(string key, ProgressSnapshot snap, int wide)
    {
        wide = Math.Max(20, wide);
        var source = LogLinesFor(snap);
        string tag = snap.Lines.Count > 0 ? "" : snap.Step + "\0" + snap.Error;
        if (_progLogCache.Key == key && _progLogCache.Rev == snap.LogRevision && _progLogCache.Count == source.Count && _progLogCache.Dropped == snap.DroppedLines && _progLogCache.Tag == tag && _progLogCache.Wide == wide)
            return _progLogCache.Rows;
        var rows = WrapLogLines(source, wide, WithoutBar);
        if (_progLogScroll > 0 && _progLogCache.Key == key && _progLogCache.Wide == wide && snap.Lines.Count > 0)
        {
            int added = (source.Count + snap.DroppedLines) - (_progLogCache.Count + _progLogCache.Dropped);
            if (added > 0 && snap.DroppedLines == _progLogCache.Dropped) _progLogScroll += Math.Max(0, rows.Count - _progLogCache.Rows.Count);
            else if (added > 0) _progLogScroll += added;
        }
        _progLogCache = (key, snap.LogRevision, source.Count, snap.DroppedLines, tag, wide, rows);
        return rows;
    }

    void PaintProgress(Graphics g, int W, int H)
    {
        float s = _s, x = Gutter * s, w = W - 2 * x, top = (ContentTop - 8) * s, bottom = H - (StatusH + 22) * s, t = (float)(Now - _viewAt);
        PaintSectionHead(g, "Progress", sub: true);
        _progBtnIds.Clear();

        var rows = ProgressRows();
        if (rows.Count == 0)
        {
            (_progJobId, _progFocus, _progMost, _progScroll, _progLogOver, _soundAt) = ("", "", 0, 0, 0, "");
            _progLogCache = ("", -1, -1, 0, "", 0, []);
            var none = PushFade(g, ArtworkTheme.Ease(Clamp01(t / .25f)), 0);
            ArtworkTheme.DrawWrapped(g, UiLocaleText("No background tasks have run in this session yet. Updates, game builds, plugin builds, shader compilation, HDR installs, storage moves, and mod installs appear here with live logs."), FB(20 * s), A(ArtworkTheme.Text), x - 2 * s, top + 6 * s, w, 140 * s);
            ArtworkTheme.DrawWrapped(g, UiLocaleText("Press F9 or click the bottom status strip while a task runs to inspect it here."), FB(16 * s), A(ArtworkTheme.Muted), x - 2 * s, top + 116 * s, w, 80 * s);
            PopFade(g, none);
            return;
        }

        if (_hover != _progHover)
        {
            _progHover = _hover;
            if (_hover.StartsWith("prog:") && _hover != "prog:log" && !HasPrompt)
            {
                _progFocus = _hover;
                if (!IsProgButton(_hover)) { if (_progJobId != _hover) _progLogScroll = 0; _progJobId = _hover; }
            }
        }
        int picked = ProgressPicked(rows);
        if (_progFocus != _progFramed) (_progFramedAt, _progFramed) = (_progFramed == "" ? -9 : Now, _progFocus);
        _soundAt = _progFocus;

        bool wide = _progWide = W >= 940 * s;
        float totalH = Math.Max(140 * s, bottom - top);
        float lx = x, ly = top, lw, lh, dx, dy, dw, dh;
        if (wide) { lw = Math.Clamp(w * .36f, 270 * s, 420 * s); lh = totalH; _progSplit = lx + lw + 18 * s; dx = lx + lw + 32 * s; dy = top; dw = Math.Max(260 * s, x + w - dx); dh = totalH; }
        else { lw = w; lh = Math.Clamp(rows.Count * 76 * s + 44 * s, 148 * s, totalH * .38f); _progSplitY = ly + lh + 12 * s; dx = x; dy = ly + lh + 24 * s; dw = w; dh = Math.Max(160 * s, bottom - dy); }
        _progRoom = lh;
        PaintProgressList(g, rows, picked, lx, ly, lw, lh, t);
        PaintProgressDetail(g, rows[picked], dx, dy, dw, dh);
    }

    void PaintProgressList(Graphics g, List<ProgressRow> rows, int picked, float x, float y, float w, float h, float t)
    {
        float s = _s;
        const float RowH = 66f, Pitch = 76f, HeadH = 30f;
        var place = new float[rows.Count]; var heads = new List<(string Text, float Y)>(); float ryOff = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            if (i == 0 || rows[i - 1].Kind != rows[i].Kind)
            {
                heads.Add((rows[i].Kind switch { ProgressRowKind.Active => "Active", ProgressRowKind.Queued => "Waiting", _ => "Session history" }, ryOff));
                ryOff += HeadH * s;
            }
            place[i] = ryOff; ryOff += Pitch * s;
        }
        float rowTall = RowH * s;
        _progMost = Math.Max(0, ryOff - (Pitch - RowH) * s - h);
        if (_progReveal) { _progScroll = Math.Max(Math.Min(_progScroll, picked == 0 ? 0 : place[picked] - HeadH * s), place[picked] + rowTall + 26 * s - h); _progReveal = false; }
        _progScroll = Math.Clamp(_progScroll, 0, _progMost);
        float from = y - MathF.Round(_progGlide.To(_progScroll, Now));

        var clip = g.Save(); g.SetClip(new RectangleF(x - 14 * s, y - 6 * s, w + 28 * s, h + 6 * s), CombineMode.Intersect);
        foreach (var (text, hy) in heads) if (from + hy >= y - 4 * s && from + hy + 22 * s <= y + h) RowText(g, text, 18 * s, ArtworkTheme.Text, x, from + hy, w, 24 * s);
        foreach (int i in Enumerable.Range(0, rows.Count).OrderBy(i => rows[i].Id == _progFocus ? 2 : i == picked ? 1 : 0))
        {
            float ry = from + place[i]; if (ry + rowTall < y - 9 * s || ry > y + h + 9 * s) continue;
            var row = rows[i]; bool chosen = i == picked, framed = _progFocus == row.Id;
            float e = ArtworkTheme.Ease(Clamp01((t - Math.Min(i, 8) * .018f) / .2f));
            var st = PushFade(g, e, 0); g.TranslateTransform(40 * s * (1 - e), 0);
            float at = (float)(Now - _progFramedAt);
            if (framed) { CloseIn(g, x, ry, w, rowTall, at); SelectFrame(g, x, ry, w, rowTall); }
            PaintProgressRowCard(g, row, x, ry, w, rowTall, chosen);
            if (framed) ModsFlash(g, x, ry, w, rowTall, at);
            float seen = Math.Max(ry, y - 4 * s), low = Math.Min(ry + rowTall, y + h + 4 * s);
            if (low - seen > 6 * s) AddHit(row.Id, x, seen, w, low - seen);
            PopFade(g, st);
        }
        g.Restore(clip);
        if (_progMost > 0 && h > 20 * s)
        {
            using (var b = new SolidBrush(A(ArtworkTheme.Bg3))) g.FillRectangle(b, x + w + 8 * s, y, 5 * s, h);
            using (var b = new SolidBrush(A(ArtworkTheme.Accent))) g.FillRectangle(b, x + w + 8 * s, y + h * (y - from) / (h + _progMost), 5 * s, h * h / (h + _progMost));
        }
    }

    void PaintProgressRowCard(Graphics g, ProgressRow row, float x, float y, float w, float h, bool lit)
    {
        float s = _s, block = 44 * s;
        var snap = row.Snap;
        Color side = StatusColor(snap), ink = ModInk("mods", lit, true), fill = ModFill("mods", lit, true);
        string status = StatusWords(snap);
        string sub = snap.Status == ProgressStatus.Running
            ? (snap.Attempts > 1 ? UiLocale.Format("Attempt {0}", snap.Attempts) + "  \u00B7  " : "") + (snap.Fraction >= 0 ? $"{(int)Math.Round(snap.Fraction * 100)}%" : "") + (snap.Eta != "" ? "  " + UiLocale.Message(snap.Eta) : snap.Step != "" ? (snap.Fraction >= 0 ? "  \u00B7  " : "") + UiLocaleText(snap.Step) : "")
            : snap.Status == ProgressStatus.Failed && snap.Error != ""
                ? UiLocale.Message(snap.Error).Replace('\n', ' ')
                : UiLocaleText(status) + (snap.ElapsedSeconds >= 1 && snap.Status != ProgressStatus.Queued ? "  \u00B7  " + FmtDur(snap.ElapsedSeconds) : "");
        sub = sub.Trim();
        Says(row.Id, snap.Kind != "mods" ? UiLocaleText(snap.Name) : snap.Name, Joined(UiLocaleText(status), sub));

        RowPlate(g, "mods", x, y, w, h, lit, framed: _progFocus == row.Id);
        Poly(g, side, (x, y), (x + block + 6 * s, y), (x + block - 6 * s, y + h), (x, y + h));
        float z = 20 * s;
        string mark = snap.Status switch { ProgressStatus.Done => "check", ProgressStatus.Failed => "cancel", ProgressStatus.Stopped => "pause", _ => ProgressKindMark(snap.Kind) };
        DrawMarkIn(g, mark, x + (block - z) / 2, y + (h - z) / 2, z, Color.White);

        float tx = x + block + 14 * s, tw = Math.Max(40 * s, w - block - 28 * s);
        RowText(g, snap.Name, 19 * s, ink, tx, y + 6 * s, tw, 25 * s, localize: snap.Kind != "mods");
        Color subInk = !lit && snap.Status == ProgressStatus.Failed ? SetupRed : lit ? ArtworkTheme.Fade(ink, .9f) : ArtworkTheme.Fade(ink, .72f);
        ArtworkTheme.DrawText(g, ArtworkTheme.FitText(g, sub, FB(13.5f * s, true), 0, tw), FB(13.5f * s, true), A(subInk), tx - 2 * s, y + 33 * s, tw + 4 * s, 19 * s, localize: false);

        if (snap.Status == ProgressStatus.Running)
        {
            float bx = tx, by = y + h - 9 * s, bw = tw, bh = 5 * s, a = 0, b = snap.Fraction;
            if (b < 0) { KeepsMoving(); float run = (float)(Now % 1.3 / 1.3) * 1.28f; (a, b) = (Math.Max(0, run - .28f), Math.Min(1, run)); }
            using (var back = new SolidBrush(A(ArtworkTheme.Mix(fill, Color.Black, lit ? .42f : .18f)))) g.FillRectangle(back, bx, by, bw, bh);
            if (b > a) using (var bar = new SolidBrush(A(lit ? FrameYellow : side))) g.FillRectangle(bar, bx + bw * a, by, bw * (b - a), bh);
        }

        if (_progFocus == row.Id)
            _help = UiLocaleText(snap.Status switch
            {
                ProgressStatus.Running => "Press Right for log actions, or wait here as output updates.",
                ProgressStatus.Queued => "Waiting in the queue. Press Delete to remove.",
                ProgressStatus.Failed => "This task stopped with an error. Inspect the log on the right.",
                _ => "Completed during this session.",
            });
    }

    void PaintProgressDetail(Graphics g, ProgressRow row, float x, float y, float w, float h)
    {
        float s = _s;
        var snap = DetailSnapshot(row);
        float headH = PaintProgressSummaryCard(g, snap, x, y, w);
        float by = y + headH + 12 * s, bh = 42 * s;
        var lines = LogLinesFor(snap);
        PaintProgressActions(g, row, snap, lines.Count > 0 || !string.IsNullOrEmpty(snap.Error) || !string.IsNullOrEmpty(snap.RestartReason), x + 2 * s, by, bh);
        float logY = by + bh + 14 * s, logH = Math.Max(90 * s, y + h - logY);
        var (over, page) = PaintConsoleBox(g, "prog:log", x, logY, w, logH, "Waiting for log output\u2026", lines.Count, cols => ProgressLogRows(row.Id, snap, cols), ref _progLogScroll);
        (_progLogOver, _progLogPage) = (over, page);
    }

    float PaintProgressSummaryCard(Graphics g, ProgressSnapshot snap, float x, float y, float w)
    {
        float s = _s, pad = 16 * s;
        Color accent = StatusColor(snap);
        bool hasRestart = snap.Attempts > 1, hasError = snap.Status == ProgressStatus.Failed && !string.IsNullOrEmpty(snap.Error);
        float headH = (hasRestart && hasError ? 116 : hasRestart || hasError ? 96 : 78) * s;
        using (var card = ArtworkTheme.RoundRect(x, y, w, headH, 8 * s))
        {
            using (var bg = new SolidBrush(A(ArtworkTheme.Bg2))) g.FillPath(bg, card);
            var cardClip = g.Save(); g.SetClip(card, CombineMode.Intersect);
            Poly(g, accent, (x, y), (x + 8 * s, y), (x + 8 * s, y + headH), (x, y + headH));
            g.Restore(cardClip);
            using (var pen = new Pen(A(ArtworkTheme.Fade(OptInk, .25f)), Math.Max(1, 1.5f * s))) g.DrawPath(pen, card);
        }
        string badgeText = UiLocaleText(StatusWords(snap)) + (snap.Fraction >= 0 && snap.Status == ProgressStatus.Running ? $" {(int)Math.Round(snap.Fraction * 100)}%" : "");
        float badgeW = ArtworkTheme.TextWidth(g, badgeText, FB(12f * s, true)) + 20 * s;
        string meta = snap.ElapsedSeconds >= 1 ? FmtDur(snap.ElapsedSeconds) : "";
        if (snap.Eta != "" && snap.Status == ProgressStatus.Running) meta = (meta != "" ? meta + "  \u00B7  " : "") + UiLocale.Message(snap.Eta);
        float metaW = meta == "" ? 0 : ArtworkTheme.TextWidth(g, meta, FB(13.5f * s, false)) + 14 * s;
        float titleW = Math.Max(60 * s, w - 2 * pad - badgeW - metaW - 14 * s);
        RowText(g, snap.Name, 22 * s, ArtworkTheme.Text, x + pad, y + 10 * s, titleW, 28 * s, localize: snap.Kind != "mods");
        Badge(g, badgeText, x + w - pad - badgeW, y + 13 * s, accent, Color.White);
        if (meta != "") ArtworkTheme.DrawText(g, meta, FB(13.5f * s), A(ArtworkTheme.Muted), x + w - pad - badgeW - metaW, y + 15 * s, metaW - 6 * s, 20 * s, localize: false);

        float lineY = y + 44 * s;
        if (!string.IsNullOrEmpty(snap.Step))
        {
            ArtworkTheme.DrawText(g, ArtworkTheme.FitText(g, UiLocaleText(snap.Step), FB(15 * s, true), 0, w - 2 * pad), FB(15 * s, true), A(ArtworkTheme.Text), x + pad, lineY, w - 2 * pad, 22 * s, localize: false);
            lineY += 23 * s;
        }
        if (hasRestart)
        {
            string restartLine = UiLocale.Format("Attempt {0}", snap.Attempts) + (!string.IsNullOrEmpty(snap.RestartReason) ? ": " + snap.RestartReason : "");
            ArtworkTheme.DrawText(g, ArtworkTheme.FitText(g, restartLine, FB(14 * s, true), 0, w - 2 * pad), FB(14 * s, true), A(PlayOrange), x + pad, lineY, w - 2 * pad, 20 * s, localize: false);
            lineY += 21 * s;
        }
        if (hasError)
            ArtworkTheme.DrawText(g, ArtworkTheme.FitText(g, UiLocale.Message(snap.Error).Replace('\n', ' '), FB(14 * s, true), 0, w - 2 * pad), FB(14 * s, true), A(SetupRed), x + pad, lineY, w - 2 * pad, 20 * s, localize: false);
        return headH;
    }

    void PaintProgressActions(Graphics g, ProgressRow row, ProgressSnapshot snap, bool canCopy, float bx, float by, float bh)
    {
        float s = _s;
        bool copiedNow = Now - _progCopiedAt is >= 0 and < 1.6;
        string copyLabel = copiedNow ? "Copied" : "Copy log";
        float copyW = Math.Max(NameWidth("Copy log", 18 * s), NameWidth("Copied", 18 * s)) + bh * .92f + 36 * s;
        OptButton(g, "prog:copy", copyLabel, copiedNow ? "check" : "paste", bx, by, copyW, bh, canCopy, _keys && _progFocus == "prog:copy");
        _progBtnIds.Add("prog:copy");
        if (_progFocus == "prog:copy") _help = UiLocaleText(canCopy ? "Copy the full output log to the clipboard." : "No log output yet.");
        bx += copyW + 14 * s;

        if (!string.IsNullOrEmpty(snap.LogPath))
        {
            bool canOpen = CanOpenLogFile(snap.LogPath);
            float openW = NameWidth("Open log", 18 * s) + bh * .92f + 36 * s;
            OptButton(g, "prog:openlog", "Open log", "folder", bx, by, openW, bh, canOpen, _keys && _progFocus == "prog:openlog");
            _progBtnIds.Add("prog:openlog");
            if (_progFocus == "prog:openlog") _help = UiLocaleText(canOpen ? "Open the log file on disk." : "This task has not written a log file.");
            bx += openW + 14 * s;
        }

        string cancelLabel = ProgressCancelLabel(row);
        if (cancelLabel != "")
        {
            bool canAct = row.Kind == ProgressRowKind.Queued || (snap.CanCancel && !snap.Cancelling);
            float stopW = NameWidth(cancelLabel, 18 * s) + bh * .92f + 36 * s;
            OptButton(g, "prog:stop", cancelLabel, "cancel", bx, by, stopW, bh, canAct, _keys && _progFocus == "prog:stop");
            _progBtnIds.Add("prog:stop");
            if (_progFocus == "prog:stop") _help = UiLocaleText(row.Kind == ProgressRowKind.Queued ? "Remove this task from the queue." : "Stop this running task.");
        }
    }
}
