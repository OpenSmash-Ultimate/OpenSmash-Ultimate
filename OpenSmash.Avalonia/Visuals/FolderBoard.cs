// The folders on the screen: a controller's way to choose one, where the mouse and the keys have the system's own window. Confirm
// opens the chosen folder, back goes up to the one it lies in, and the start button (or the yellow answer) takes the open one.
// Asked for files, it shows those that fit, the newest first: confirm takes one, or marks it where several can be taken at once.
using System.Drawing;
using Avalonia.Input;
using Avalonia.Threading;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    /// <param name="Fits">it holds what is looked for (its keys, say)</param>
    sealed record FolderRow(string Path, string Name, bool Fits, bool Hidden, bool File = false);
    sealed class FolderList
    {
        public string Title = "", At = "", Chosen = "folder:use", Trouble = "", FitText = "";
        public Func<string, bool>? Fits; public string[] Places = [];
        /// <summary>the endings of the files asked for (.zip); null for a folder</summary>
        public string[]? Files; public bool Many; public readonly List<string> Marked = [];
        /// <summary>the yellow answer can be given: a folder is open, or something is marked</summary>
        public bool Ready => Files != null ? Marked.Count > 0 : At != "" && Trouble == "";
        public List<FolderRow> Rows = []; public bool Reading, AtFits; public int First, Way = 1, Asked; public double MovedAt = -9;
        public readonly TaskCompletionSource<string[]> Done = new();
    }
    FolderList? _folders; double _foldersAt;
    const int FolderRows = 6;
    internal string? FolderAt => _folders?.At;

    /// <summary>a controller asked last: the folder is chosen here and not in the system's window</summary>
    public bool FoldersHere => _used == UsedLast.Pad || GameMode.On;

    /// <summary>asks for a folder; null when none was chosen</summary>
    /// <param name="start">where to begin: the folder chosen before, or "" for the places of this computer</param>
    /// <param name="file">a file the folder should hold, or endings such as "*.nsp|*.xci": the folders that do have a check mark</param>
    public async Task<string?> ChooseFolder(string title, string start = "", string file = "", string found = "", params string[] places)
        => (await OpenFolders(new() { Title = title, FitText = found, Fits = file == "" ? null : at => Holds(at, file), Places = places }, start)).FirstOrDefault();

    // (an emulator's game folder has each .nca as a folder of that name, Ryujinx' way)
    internal static bool Holds(string at, string file)
    {
        if (!file.StartsWith('*')) return File.Exists(Path.Combine(at, file));
        string[] endings = file.Split('|').Select(e => e[1..]).ToArray();
        try { return Directory.EnumerateFileSystemEntries(at).Take(2000).Any(e => endings.Contains(Path.GetExtension(e), StringComparer.OrdinalIgnoreCase)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    /// <summary>asks for files; none when nothing was chosen</summary>
    /// <param name="endings">those that are shown: .zip</param>
    public Task<string[]> ChooseFiles(string title, string[] endings, bool many, string start = "") => OpenFolders(new() { Title = title, Files = endings, Many = many }, start);

    Task<string[]> OpenFolders(FolderList list, string start)
    {
        _folders?.Done.TrySetResult([]);
        _folders = list; _foldersAt = Now; string from = ""; try { if (start != "" && Directory.Exists(start)) from = Path.GetFullPath(start); } catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { }
        var asked = _folders.Done.Task; OpenFolder(from); UpdateNativeControls(); return asked;
    }
    void CloseFolders(params string[] chosen)
    {
        if (_folders is not { } f) return;
        _folders = null; _hover = ""; UpdateNativeControls(); InvalidateVisual(); f.Done.TrySetResult(chosen);
    }

    // The places to begin at: those the asker knows, the person's own folders, and the drives.
    static List<FolderRow> FolderPlaces(FolderList f)
    {
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal); var rows = new List<FolderRow>();
        void Add(string at, string name = "") { if (at != "" && Directory.Exists(at) && seen.Add(Path.TrimEndingDirectorySeparator(at))) rows.Add(new(at, name != "" ? name : Path.GetFileName(Path.TrimEndingDirectorySeparator(at)), f.Fits?.Invoke(at) == true, false)); }
        foreach (string at in f.Places) Add(at, at);
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Add(home); Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)); Add(MainWindow.DownloadsFolder()); Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)); Add(Path.Combine(home, "Games"));
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                string at = drive.Name; if (!OperatingSystem.IsWindows() && at != "/" && !new[] { "/media/", "/run/media/", "/mnt/", "/Volumes/" }.Any(at.StartsWith)) continue;
                try { if (drive.IsReady) Add(at, OperatingSystem.IsWindows() && drive.VolumeLabel != "" ? $"{at}  {drive.VolumeLabel}" : at); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return rows;
    }
    static (List<FolderRow> Rows, bool Fits, string Trouble) ReadFolder(FolderList f, string at)
    {
        if (at == "") return (FolderPlaces(f), false, "");
        var rows = new List<FolderRow>();
        try
        {
            if (f.Files is { } endings)
                rows.AddRange(new DirectoryInfo(at).EnumerateFiles().Where(d => endings.Contains(d.Extension, StringComparer.OrdinalIgnoreCase) && !d.Name.StartsWith('.'))
                    .OrderByDescending(d => d.LastWriteTimeUtc).Select(d => new FolderRow(d.FullName, d.Name, false, false, true)));
            foreach (var d in new DirectoryInfo(at).EnumerateDirectories())
            {
                bool hidden = d.Name.StartsWith('.') || d.Attributes.HasFlag(FileAttributes.Hidden);
                if (d.Attributes.HasFlag(FileAttributes.System) && hidden) continue;   // (the recycle bin and the like)
                rows.Add(new(d.FullName, d.Name, f.Fits?.Invoke(d.FullName) == true, hidden));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return ([], false, "This folder can't be opened."); }
        return ([.. rows.Where(r => r.File), .. rows.Where(r => !r.File).OrderBy(r => r.Hidden).ThenBy(r => r.Name, StringComparer.Create(OpenSmash.Core.Region.Own, true))], f.Fits?.Invoke(at) == true, "");
    }

    /// <param name="from">the folder this one is reached from: its row is chosen on the way up</param>
    void OpenFolder(string at, string from = "")
    {
        if (_folders is not { } f) return;
        int asked = ++f.Asked; f.Reading = true;
        void Show((List<FolderRow> Rows, bool Fits, string Trouble) read)
        {
            if (_folders != f || f.Asked != asked) return;   // (closed, or already in another one)
            (f.At, f.Rows, f.AtFits, f.Trouble, f.Reading, f.Way, f.MovedAt) = (at, read.Rows, read.Fits, read.Trouble, false, from == "" ? 1 : -1, Now);
            int row = from == "" ? f.Rows.FindIndex(r => r.Fits) : f.Rows.FindIndex(r => r.Path == from);
            f.Chosen = f.Files == null && at != "" && (f.AtFits || f.Rows.Count == 0) ? "folder:use" : f.Rows.Count == 0 ? "folder:cancel" : "folder:row:" + Math.Max(0, row);
            f.First = 0; if (_keys) _hover = f.Chosen; FolderInSight(f); InvalidateVisual();
        }
        // (a sleeping disk or a network folder can take its time: read beside the window)
        if (FrozenTime != null) Show(ReadFolder(f, at)); else Task.Run(() => ReadFolder(f, at)).ContinueWith(t => { if (t.IsCompletedSuccessfully) Dispatcher.UIThread.Post(() => Show(t.Result)); }, TaskScheduler.Default);
        InvalidateVisual();
    }
    void FolderUp()
    {
        var f = _folders!; if (f.At == "") { CloseFolders(); return; }
        string? up = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(f.At)); Sound(MenuSound.Back); OpenFolder(up ?? "", f.At);
    }
    static int FolderRowAt(FolderList f) => f.Chosen.StartsWith("folder:row:") ? int.Parse(f.Chosen[11..]) : -1;
    static void FolderInSight(FolderList f)
    {
        if (FolderRowAt(f) is var at and >= 0) f.First = Math.Clamp(f.First, at - FolderRows + 1, at);
        f.First = Math.Clamp(f.First, 0, Math.Max(0, f.Rows.Count - FolderRows));
    }

    void FolderKeyDown(Key key)
    {
        var f = _folders!; _keys = true; int at = FolderRowAt(f), last = f.Rows.Count - 1; string to = f.Chosen;
        string down = f.Files != null ? f.Ready ? "folder:use" : "folder:cancel" : f.At != "" ? "folder:use" : "folder:cancel";   // (there is nothing to take among the places)
        switch (key)
        {
            case Key.Escape or Key.Back: FolderUp(); return;
            case Key.F10: ActivateFolder("folder:use"); return;
            case Key.Enter: ActivateFolder(f.Chosen); return;
            case Key.Up when at > 0: to = "folder:row:" + (at - 1); break;
            case Key.Up when at < 0 && last >= 0: to = "folder:row:" + Math.Min(last, f.First + FolderRows - 1); break;
            case Key.Down when at >= 0: to = at < last ? "folder:row:" + (at + 1) : down; break;
            case Key.PageUp when last >= 0: to = "folder:row:" + Math.Max(0, (at < 0 ? last + 1 : at) - FolderRows); break;
            case Key.PageDown when at >= 0: to = at == last ? down : "folder:row:" + Math.Min(last, at + FolderRows); break;
            case Key.Left when f.Chosen == "folder:use": to = "folder:cancel"; break;
            case Key.Right when at >= 0 || f.Chosen == "folder:cancel": to = down; break;
            case Key.Left when at < 0 && last >= 0: to = "folder:row:" + f.First; break;
        }
        if (key is Key.Up or Key.Down or Key.Left or Key.Right && to == f.Chosen) Bump(key);
        f.Chosen = _hover = to; FolderInSight(f); InvalidateVisual();
    }
    void ActivateFolder(string id)
    {
        var f = _folders!; if (!id.StartsWith("folder:") || id == "folder:block") return;
        if (id == "folder:cancel") { Sound(MenuSound.Back); CloseFolders(); return; }
        if (id == "folder:up") { FolderUp(); return; }
        if (id == "folder:use") { if (!f.Ready) { Refuse(Key.Right); return; } Sound(MenuSound.Choose); CloseFolders(f.Files != null ? [.. f.Marked] : [f.At]); return; }
        if (f.Reading || !int.TryParse(id[11..], out int row) || row < 0 || row >= f.Rows.Count) return;
        Sound(MenuSound.Choose); f.Chosen = id; var chosen = f.Rows[row];
        if (!chosen.File) OpenFolder(chosen.Path);
        else if (!f.Many) CloseFolders(chosen.Path);
        else if (!f.Marked.Remove(chosen.Path)) f.Marked.Add(chosen.Path);
        InvalidateVisual();
    }
    bool FolderWheel(double by)
    {
        if (_folders is not { } f) return false;
        f.First = Math.Clamp(f.First - Math.Sign(by) * 2, 0, Math.Max(0, f.Rows.Count - FolderRows)); InvalidateVisual(); return true;
    }

    // A path in the room it has: its end says the most.
    string FolderPath(Graphics g, string path, Font f, float room)
    {
        if (ArtworkTheme.TextWidth(g, path, f, 0, false) <= room) return path;
        while (path.Length > 1 && ArtworkTheme.TextWidth(g, "\u2026" + path, f, 0, false) > room) path = path[1..];
        return "\u2026" + path;
    }
    void PaintFolders(Graphics g, int W, int H)
    {
        if (_folders is not { } f) return;
        if (_keys && _hover == "") _hover = f.Chosen; else if (_hover.StartsWith("folder:") && _hover is not ("folder:up" or "folder:block")) f.Chosen = _hover;
        _hits.Clear(); AddHit("folder:block", 0, 0, W, H);
        float s = _s, k = Math.Min(1, (W / s - 32) / 860), e = Lively ? ArtworkTheme.Ease(Clamp01((float)(Now - _foldersAt) / .14f)) : 1;
        float w = 860 * k * s, rowH = 46 * s, pitch = 55 * s, pad = 30 * s, h = 60 * s + 66 * s + FolderRows * pitch + 86 * s, x = MathF.Round((W - w) / 2), y = MathF.Round((H - StatusH * s - h) / 2 + 10 * s);
        using (var veil = new SolidBrush(Color.FromArgb((int)(170 * e), 0, 0, 0))) g.FillRectangle(veil, 0, 0, W, H - StatusH * s);
        var st = PushFade(g, e, 24 * s);
        using (var b = new SolidBrush(A(Color.Black))) g.FillRectangle(b, x - 4 * s, y - 4 * s, w + 8 * s, h + 8 * s);
        using (var b = new SolidBrush(A(Color.FromArgb(255, 240, 243, 247)))) g.FillRectangle(b, x, y, w, h);
        PromptHead(g, f.Title, x, y, w, s);

        // where it is, and that it holds what is looked for
        float top = y + 60 * s, left = x + pad, inner = w - 2 * pad; var pf = FB(18 * s); string found = f.Marked.Count > 0 ? OpenSmash.Launcher.UiLocale.Format("{0} chosen", f.Marked.Count) : f.AtFits ? OpenSmash.Launcher.UiLocale.Text(f.FitText) : "";
        float said = found == "" ? 0 : ArtworkTheme.TextWidth(g, found, pf, 0, false) + 34 * s, z = 24 * s, line = top + 34 * s; Color good = Color.FromArgb(255, 24, 128, 62);
        DrawMarkIn(g, "folder", left, line - z / 2, z, A(OptSlate));
        string where = f.At == "" ? OpenSmash.Launcher.UiLocale.Text("This computer") : FolderPath(g, f.At, pf, inner - 40 * s - said);
        ArtworkTheme.DrawText(g, where, pf, A(OptInk), left + 38 * s, line - 20 * s, inner - 38 * s - said, 40 * s, localize: false);
        if (said > 0) { DrawMarkIn(g, "check", left + inner - said + 6 * s, line - 9 * s, 18 * s, A(good)); ArtworkTheme.DrawText(g, found, pf, A(good), left + inner - said + 32 * s, line - 20 * s, said, 40 * s, localize: false); }

        // the folders in it
        float list = top + 66 * s, slide = Lively ? ArtworkTheme.Ease(Clamp01((float)(Now - f.MovedAt) / .13f)) : 1, bar = f.Rows.Count > FolderRows ? 22 * s : 0, rw = inner - bar;
        var clip = g.Save(); g.SetClip(new RectangleF(x, list - 14 * s, w, FolderRows * pitch + 12 * s), CombineMode.Intersect); _alpha = e * slide; g.TranslateTransform(f.Way * 40 * s * (1 - slide), 0);
        var name = FB(20 * s, true); int chosen = -1; float first = Glide("folders:" + f.Asked, f.First, 30);   // (the list runs to where it goes)
        for (int pass = 0; pass < 2; pass++)   // (the chosen one last: its frame lies over its neighbours)
            for (int i = (int)first; i < Math.Min(f.Rows.Count, (int)MathF.Ceiling(first) + FolderRows); i++)
            {
                string id = "folder:row:" + i; bool on = _hover == id; if (on) chosen = i; if (on != (pass == 1)) continue;
                var row = f.Rows[i]; float ry = list + (i - first) * pitch; var lean = g.Save(); Sink(g, id, left, ry, rw, rowH, .985f); if (on) Lean(g);
                OptRow(g, left, ry, rw, rowH, left + rw - 70 * s, row.File ? "note" : "folder", [], 20 * s, on, OptSince(id));
                string shown = row.Name; float room = rw - 70 * s - rowH * 1.5f; while (shown.Length > 1 && ArtworkTheme.TextWidth(g, shown, name, 0, false) > room) shown = shown.TrimEnd('\u2026')[..^1].TrimEnd() + "\u2026";
                ArtworkTheme.DrawText(g, shown, name, A(on ? Color.White : ArtworkTheme.Fade(Color.FromArgb(255, 228, 234, 242), row.Hidden ? .62f : 1)), left + rowH * 1.24f, ry, room, rowH, localize: false);
                float mid = left + rw - 32 * s, cy = ry + rowH / 2;
                if (row.Fits || f.Marked.Contains(row.Path)) DrawMarkIn(g, "check", mid - 13 * s, cy - 13 * s, 26 * s, A(good));
                else if (!row.File) Poly(g, on ? OptInk : Color.FromArgb(255, 140, 150, 160), (mid - 5 * s, cy - 9 * s), (mid + 7 * s, cy), (mid - 5 * s, cy + 9 * s));
                g.Restore(lean); if (i >= f.First && i < f.First + FolderRows) AddHit(id, left, list + (i - f.First) * pitch, rw, rowH);
            }
        if (chosen < 0) OptSince("");
        if (f.Rows.Count == 0 && !f.Reading) ArtworkTheme.DrawText(g, f.Trouble != "" ? f.Trouble : f.Files != null ? "Nothing to choose in here." : f.AtFits ? "No more folders in here." : "No folders in here.", FB(19 * s), A(Color.FromArgb(255, 96, 106, 116)), left, list, inner, FolderRows * pitch - 20 * s, StringAlignment.Center);
        g.Restore(clip); _alpha = e;
        if (bar > 0)
        {   // how far down the list is
            float bx = left + inner - 8 * s, bh = FolderRows * pitch - (pitch - rowH), part = (float)FolderRows / f.Rows.Count, at = bh * (1 - part) * first / Math.Max(1, f.Rows.Count - FolderRows);
            using (var b = new SolidBrush(A(Color.FromArgb(255, 208, 214, 221)))) g.FillRectangle(b, bx, list, 8 * s, bh);
            using (var b = new SolidBrush(A(OptSlate))) g.FillRectangle(b, bx, list + at, 8 * s, bh * part);
        }

        // the answers
        float aw = Math.Min(250 * s, (inner - 16 * s) / 2), ah = 50 * s, ay = y + h - ah - 24 * s;
        bool alone = f.Files != null && !f.Many;   // (one file: confirm on it is the answer)
        PaintAnswer(g, new("folder:cancel", "Cancel"), left + inner - (alone ? aw : 2 * aw + 16 * s), ay, aw, ah, AnswerPx * s);
        if (!alone) PaintAnswer(g, new("folder:use", f.Files != null ? "Add" : "Use this folder", true, f.Ready), left + inner - aw, ay, aw, ah, AnswerPx * s);
        PopFade(g, st);
    }
}
