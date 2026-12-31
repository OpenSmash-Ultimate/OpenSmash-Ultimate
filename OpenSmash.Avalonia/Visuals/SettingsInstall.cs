// Settings > Manage Install: Update and Storage. Each is a card with what is known, smaller buttons under it, and the page's
// main action in the corner.
using System.Drawing;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    // The card's place and what is in it from the top: the picture at the left where there is room, facts at the right, then a text.
    // It stays the same until one of them changes, so it is painted once (its height with it). Only the picture's mark is drawn every time: it floats.
    (string Key, float H) _installCard; (string Name, double At) _installArt = ("", -1);
    float PaintInstallCard(Graphics g, float x, float y, float w, string mark, string title, (string Label, string Value)[] facts, string text, Color? tone = null, string? art = null, string bad = "")
    {
        string key = $"install:{mark}|{title}|{string.Join('|', facts)}|{bad}|{text}|{tone?.ToArgb()}|{w}|{_s}|{OpenSmash.Launcher.UiLocale.Language}";
        if (_installCard.Key != key) _installCard = (key, PaintInstallCard(g, x, y, w, mark, title, facts, text, tone, bad, measure: true));
        Still(g, key, x, y, w, _installCard.H, 24 * _s, (d, l, t) => PaintInstallCard(d, l, t, w, mark, title, facts, text, tone, bad, measure: false));
        if (InstallPicture(w) is var pw && pw > 0)
        {
            art ??= mark; if (_installArt.Name != art && !_warming) _installArt = (art, Now);   // (a neighbour painted ahead does not make this one come in again)
            float cx = x + 28 * _s + pw / 2, cy = y + (50 * _s + _installCard.H) / 2, size = 92 * _s;
            if (art == "retry" && Lively)
            {   // (work going on: the arrow goes round)
                KeepsMoving(); float turn = (float)(Now % 1.6 / 1.6) * MathF.Tau, a = size / 48 * MathF.Cos(turn), b = size / 48 * MathF.Sin(turn);
                DrawMark(g, art, new Turn(a, b, cx - a * 24 + b * 25, cy - b * 24 - a * 25).At, Color.White);
            }
            else LivingMark(g, art, cx, cy, size, Color.White, (float)(Now - _installArt.At));
        }
        return y + _installCard.H;
    }
    float InstallPicture(float w) => w > 700 * _s ? 250 * _s : 0;
    float PaintInstallCard(Graphics g, float x, float y, float w, string mark, string title, (string Label, string Value)[] facts, string text, Color? tone, string bad, bool measure)
    {
        float s = _s, pad = 28 * s, head = 50 * s, factH = 38 * s;
        float pw = InstallPicture(w); bool picture = pw > 0;
        float ix = x + pad + (picture ? pw + 32 * s : 0), iw = x + w - pad - ix;
        Font tf = FB(16.5f * s);
        float th = text == "" ? 0 : Math.Min(132 * s, g.MeasureString(OpenSmash.Launcher.UiLocale.Text(text), tf, (int)iw).Height + 4 * s);
        float inner = facts.Length * factH + (facts.Length > 0 && th > 0 ? 18 * s : 0) + th, h = head + 2 * 26 * s + Math.Max(inner, picture ? 150 * s : 0);
        if (measure) return h;
        OptCard(g, x, y, w, h, mark, title, tone);
        float iy = y + head + 26 * s;
        if (picture)
        {
            float ph = h - head - 52 * s;
            using (var b = new SolidBrush(A(Vivid(tone ?? PageColor())))) g.FillRectangle(b, x + pad, iy, pw, ph);
            iy += (ph - inner) / 2;
        }
        foreach (var (label, value) in facts) { OptFact(g, label, value, ix, iy, iw, label == bad ? SetupRed : null); iy += factH; }
        if (th > 0) ArtworkTheme.DrawWrapped(g, text, tf, A(ArtworkTheme.Muted), ix - 2 * s, iy + (facts.Length > 0 ? 18 * s : 0), iw, th);
        return h;
    }

    // The versions of this copy and of its game, looked up in their files again every few seconds, not for every frame.
    (string Root, double At, string Copy, string Game) _versions = ("", -100, "", "");
    (string Copy, string Game) Versions()
    {
        if (Project == null) return ("", "");
        if (_versions.Root != Project.Root || Math.Abs(Now - _versions.At) > 3) _versions = (Project.Root, Now, OpenSmash.Core.VersionInfo.Source(Project.Root), OpenSmash.Core.VersionInfo.Game(Project.Root));
        return (_versions.Copy, _versions.Game);
    }

    // (macOS draws with Metal, which makes its own as it plays: there is nothing to prepare)
    internal bool ShaderRebuildSupported = !OperatingSystem.IsMacOS();
    void PaintStorageSettings(Graphics g, int W, float x, float cw)
    {
        float s = _s, top = SettingsSide ? SideTop(W) : (W < TabsNarrow * s ? 184 : 172) * s, w = Math.Min(cw, 900 * s); x += (cw - w) / 2;
        // (tools/data_location.py: "dump: D:\...", "build: ..."; on Linux the compiled game is "build-linux: ...", and build is not told)
        const string linux = "build-linux: "; bool own = _storageText.Contains(linux);
        var facts = new List<(string, string)>(); var rest = new List<string>();
        foreach (string line in _storageText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (line.StartsWith("dump: ")) facts.Add(("Game files", line[6..])); else if (line.StartsWith(linux)) facts.Add(("Compiled game", line[linux.Length..]));
            else if (line.StartsWith("build: ")) { if (!own) facts.Add(("Compiled game", line[7..])); } else rest.Add(line);
        LookAtSaveRow(); if (_ownFile != "") facts.Add((OpenSmash.Core.GameSource.CopyTitle, _ownFile));   // (ClassicDetails.cs)
        string text = rest.Count > 0 ? OpenSmash.Launcher.UiLocale.Message(string.Join("\n", rest)) : _ownFile != "" ? "The game needs the update file. Do not delete or move it." : "You can move these folders to another drive.";
        var st = PushIn(g, 0);
        float y = PaintInstallCard(g, x, top, w, "opt:drive", "Location", facts.ToArray(), text) + (W < TabsNarrow * s ? 24 : 30) * s;
        PopFade(g, st);
        bool can = !_storageBusy && !Busy && !RoomGameRunning && !_shaderUi;   // (a move is refused while any of these goes on, after the folder was chosen: Maintenance.cs)
        _corner = ("storage:move", _storageBusy ? "Working…" : "Move to another drive", "opt:drive", can);
        if (SaveDiskSupported && Project != null)
        {   // config/save_disk.txt (OpenSmash.Core DiskSpace.cs), read by the installer and every update's build. On by default since 0.6.4.
            const string id = "storage:save_disk";
            st = PushIn(g, 1);
            bool side = SettingsSide;   // (SettingsColumn.cs: as its other rows)
            float h = (side ? SideRow : 64) * s, ph = (side ? 31 : 38) * s, inset = (side ? 14 : 24) * s, px = (side ? 20 : 25) * s, ctl = side ? SideChoices(w) : Math.Min(330 * s, w * .4f), split = x + w - ctl - (side ? 38 : 64) * s;
            var (names, npx, _) = OptName("Save disk space", px, split - x - OptNameLeft(h, true) - 30 * s);
            bool over = _hover == id || _hover == "" && !InColumn;
            OptRow(g, x, y, w, h, split, RowMark("save_disk"), names, npx, over, OptSince(over ? id : ""));
            OptTwo(g, id, "Off", "On", x + w - inset - ctl, y + (h - ph) / 2, ctl, ph, (side ? 10 : 14) * s, side ? SideValue * s : 0);
            Says(id, "Save disk space"); AddHit(id, x, y, w, h);
            // (all of it always under the row: what it does here, and that the player's game files must stay)
            string note = OpenSmash.Launcher.UiLocale.Text(_saveText); Font nf = FB(15 * s); float nh = g.MeasureString(note, nf, (int)w).Height + 4 * s;
            ArtworkTheme.DrawWrapped(g, note, nf, A(ArtworkTheme.Muted), x, y + h + 8 * s, w, nh);
            PopFade(g, st);
            y += h + 8 * s + nh + 16 * s;
        }
        if (ShaderRebuildSupported)
        {   // (MainWindow's Shaders.cs: this install's compiled shaders deleted, then prepared again)
            st = PushIn(g, 2);
            float bw = Math.Min(290 * s, _ownFile != "" ? (w - 2 * EdgeIn * s - 22 * s) / 2 : w - 2 * EdgeIn * s);
            OptButton(g, "storage:shaders", "Rebuild shaders", "opt:spark", x + EdgeIn * s, y + 4 * s, bw, 46 * s, can && Project?.IsBuilt == true, beside: _ownFile != "" ? OwnCopyWords : "");
            if (_ownFile != "") PaintOwnCopy(g, x + EdgeIn * s + bw + 22 * s, y + 4 * s, bw, can);
            PopFade(g, st);
        }
        else if (_ownFile != "") { st = PushIn(g, 2); PaintOwnCopy(g, x + EdgeIn * s, y + 4 * s, Math.Min(290 * s, w - 2 * EdgeIn * s), can); PopFade(g, st); }
    }

    // The player's update file is read in place: a copy of its data here lets them delete it (MainWindow.GameSource.cs).
    const string OwnCopyWords = "Make my own copy";
    void PaintOwnCopy(Graphics g, float x, float y, float w, bool can)
    {
        OptButton(g, "storage:own_copy", OwnCopyWords, "opt:page", x, y, w, 46 * _s, can, beside: ShaderRebuildSupported ? "Rebuild shaders" : "");
        if (_hover == "storage:own_copy") _help = OpenSmash.Launcher.UiLocale.Format("With your own copy ({0:0.0} GB more) you can delete the update file.", OpenSmash.Core.GameSource.UpdateBytes(Project!.Root) / 1e9);
    }

    void PaintUpdateSettings(Graphics g, int W, float x, float cw)
    {
        float s = _s, top = SettingsSide ? SideTop(W) : (W < TabsNarrow * s ? 184 : 172) * s, w = Math.Min(cw, 900 * s), bh = 46 * s; x += (cw - w) / 2;
        string status = _updateState switch
        {
            "checking" => "Checking GitHub\u2026", "updating" => "Updating OpenSmash\u2026", "uptodate" => "Up to date", "error" => _updateMessage.StartsWith("Update did not finish") ? "Update did not finish" : "Could not check",
            "available" => "Update available", _ => "Not checked yet",
        };
        string message = _updateState == "updating" ? "" : _updateMessage.StartsWith("Update did not finish: ") ? _updateMessage["Update did not finish: ".Length..] : string.IsNullOrEmpty(_updateMessage) ? "Check GitHub for a newer version of OpenSmash. Play is paused while an update installs." : _updateMessage;
        message = OpenSmash.Launcher.UiLocale.Message(message);
        if (!string.IsNullOrEmpty(_updateDetail)) message += "\n" + _updateDetail;
        // (the three versions a report asks for: OpenSmash.Core.VersionInfo; the game's Esc menu shows them too)
        var facts = new List<(string, string)> { ("Launcher", OpenSmash.Core.VersionInfo.Launcher) };
        var (copy, game) = Versions(); if (_updateLocal.Length > 0) copy = ShortCommit(_updateLocal);
        if (copy != "") facts.Add(("Installed", copy));
        if (_updateHead.Length > 0) facts.Add(("Latest", ShortCommit(_updateHead)));
        if (game != "") facts.Add(("Game", game));
        var st = PushIn(g, 0);
        float y = PaintInstallCard(g, x, top, w, "opt:manage", status, facts.ToArray(), message, _updateState switch { "uptodate" => Color.FromArgb(255, 34, 142, 70), "error" => Color.FromArgb(255, 196, 40, 34), _ => null },
            _updateState switch { "uptodate" => "check", "error" => "opt:warn", "checking" or "updating" => "retry", _ => "opt:manage" }) + 34 * s;
        PopFade(g, st);
        bool canCheck = !_updateChecking && !_updateApplying, canBuild = !Busy && !RoomGameRunning && canCheck, showApply = _updateState == "available" || _updateApplying;
        string check = _updateState == "checking" ? "Checking\u2026" : "Check for updates";
        int across = showApply && w > 700 * s ? 3 : 2; float bw = Math.Min(290 * s, (w - (across - 1) * 22 * s - 2 * EdgeIn * s) / across);
        st = PushIn(g, 1);
        // Rebuild action (main's update:build, tools/rebuild-all.ps1): MainWindow.RebuildAll.
        OptButton(g, "update:build", "Rebuild OpenSmash", "opt:wrench", x + EdgeIn * s, y, bw, bh, canBuild, beside: showApply ? check : "");
        if (showApply) OptButton(g, "update:check", check, "retry", x + EdgeIn * s + bw + 22 * s, y, bw, bh, canCheck, beside: "Rebuild OpenSmash");
        // (the log's folder and the project's bug form: Maintenance.cs)
        int at = showApply ? 2 : 1;
        OptButton(g, "update:report", "Report a problem", "opt:warn", x + EdgeIn * s + at % across * (bw + 22 * s), y + at / across * (bh + 22 * s), bw, bh, Project != null, beside: "Rebuild OpenSmash");
        PopFade(g, st);
        _corner = showApply ? ("update:apply", _updateApplying ? "Updating\u2026" : "Update", "opt:manage", _updateState == "available" && canBuild) : ("update:check", check, "retry", canCheck);
    }
}
