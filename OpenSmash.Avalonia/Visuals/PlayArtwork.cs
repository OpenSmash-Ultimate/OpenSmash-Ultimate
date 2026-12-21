// The PLAY page, as main's LauncherForm.PlayMenu.cs: PLAY (the header's and the home page's) opens it, and its cards start
// the game without or with mods, hand over to SSBU Arena (Windows only), or host / join a private room.
using System.Drawing;
using Avalonia.Input;
using OpenSmash.Core;

namespace OpenSmash.Visuals;

public sealed partial class ClassicSurface
{
    internal bool ArenaSupported = OperatingSystem.IsWindows();   // (SSBU Arena has no Linux or macOS build)

    // (2026-12-20, as the Windows Play page) Every control the arrows reach, in reading order: the VANILLA and MODDED
    // cards' PRIVATE ROOM and PLAY buttons, then the COMPETITIVE card.
    string[] PlayChoices => CompetitiveOn
        ? ["play:vanilla:room", "play:vanilla", "play:mods:room", "play:mods", "play:arena"]
        : ["play:vanilla:room", "play:vanilla", "play:mods:room", "play:mods"];

    void OpenPlayPage()
    {
        if (!_built || Busy) return;
        if (ArenaSupported) Community.ArenaExe = ArenaEdition.Find();
        Navigate("play");
        _sel = Math.Max(0, Array.IndexOf(PlayChoices, "play:" + _launchMode));   // (the last of the two started)
    }

    bool ActivatePlayHit(string id)
    {
        switch (id)
        {
            case "play:vanilla":
            case "play:mods":
                if (!Busy) { SetLaunchMode(id == "play:vanilla" ? "vanilla" : "mods"); ActionRequested?.Invoke("play"); }
                return true;
            case "play:vanilla:room":
            case "play:mods:room":   // (MainWindow.HostJoin.cs: a private room by code, without mods or with them)
                if (!Busy) ActionRequested?.Invoke(id == "play:vanilla:room" ? "hostjoin:vanilla" : "hostjoin:mods");
                return true;
            case "play:arena": if (ArenaSupported) ActionRequested?.Invoke("community:arena"); return true;
            default: return false;
        }
    }

    // Remembered in build/launch_mode.txt.
    internal void SetLaunchMode(string mode)
    {
        if (PrivatePlay != null) return;   // (a private room's start leaves the choice as it was)
        _launchMode = mode;
        if (Project == null) return;
        try
        {
            Directory.CreateDirectory(Project.PathIn("build"));
            File.WriteAllText(Project.PathIn("build", "launch_mode.txt"), _launchMode + "\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // (not remembered; still plays)
    }

    bool HandlePlayKey(Key key)
    {
        var choices = PlayChoices;
        int n = choices.Length;
        switch (key)
        {
            case Key.Left: _sel = (_sel + n - 1) % n; break;
            case Key.Right: _sel = (_sel + 1) % n; break;
            case Key.Up: if (_sel >= 4) _sel = 1; break;   // (from COMPETITIVE to VANILLA's PLAY)
            case Key.Down: if (_sel < 4) _sel = Math.Min(n - 1, 4); break;
            case Key.Enter: Activate(_hover.StartsWith("play:") ? _hover : choices[Math.Min(_sel, n - 1)]); return true;
            case Key.Back: Navigate("home"); return true;
            default: return false;
        }
        _keys = true; _hover = "";
        return true;
    }

    // (2026-12-20) As the Windows Play page's cards (OpenSmash.Launcher LauncherForm.PlayMenu.cs): VANILLA and MODDED side by
    // side, each with its name at the top and a filled PLAY at the bottom right, PRIVATE ROOM an outlined, smaller button
    // left of it; COMPETITIVE below, the whole card a link as before.
    void PaintPlayPage(Graphics g, int W, int H)
    {
        float s = _s, x = Gutter * s, y = ContentTop * s + 16 * s;
        float gap = 18 * s, cw = (W - 2 * x - gap) / 2, ch = 180 * s;
        PaintSectionHead(g, "01 / PLAY", "PLAY");
        var choices = PlayChoices;
        string KeyHot() => _keys && !_hover.StartsWith("play:") && _sel < choices.Length ? choices[_sel] : "";
        int enabled = _mods.Count(m => m.Enabled);
        PaintModeCard(g, "vanilla", "VANILLA", "", x, y, cw, ch, 0, KeyHot());
        PaintModeCard(g, "mods", "MODDED", enabled == 0 ? "No mods on." : enabled == 1 ? "1 mod on." : OpenSmash.Launcher.UiLocale.Format("{0} mods on.", enabled), x + cw + gap, y, cw, ch, 1, KeyHot());
        if (!CompetitiveOn) return;
        string desc = !ArenaSupported ? "Ranked and tournament play. Windows only for now."
            : Community.ArenaExe != null ? "Ranked and tournament play. Opens SSBU Arena."
            : "Ranked and tournament play. Opens its download page.";
        PaintCard(g, ArenaSupported ? "play:arena" : "", x, y + ch + gap, W - 2 * x, 150 * s, 2, KeyHot() == "play:arena",
            "", Color.Empty, ArtworkTheme.Text, "COMPETITIVE", desc);
    }

    // A VANILLA or MODDED card: the card itself is not a button, its PLAY and PRIVATE ROOM are.
    void PaintModeCard(Graphics g, string mode, string title, string line, float x, float y, float w, float h, int reveal, string keyHot)
    {
        float s = _s, pad = 24 * s, cut = 22 * s;
        var st = PushReveal(g, reveal);
        bool live = !Busy;
        string play = "play:" + mode, room = play + ":room";
        using (var path = ArtworkTheme.CutCorner(x, y, w, h, cut))
        {
            using (var b = new SolidBrush(A(ArtworkTheme.Bg2))) g.FillPath(b, path);
            using (var pen = new Pen(A(ArtworkTheme.Line), Math.Max(1, s))) g.DrawPath(pen, path);
        }
        using (var pen = new Pen(A(ArtworkTheme.Dim), Math.Max(1, 1.5f * s))) g.DrawLine(pen, x + w - cut, y, x + w, y + cut);
        float titleY = y + 28 * s;
        ArtworkTheme.Label(g, title, FD(30 * s), A(ArtworkTheme.Text), x + pad, titleY, 26 * s, 0.3f * s);
        using (var b = new SolidBrush(A(ArtworkTheme.Accent))) g.FillRectangle(b, x + pad, titleY + 34 * s, 28 * s, 3 * s);
        if (line != "") ArtworkTheme.DrawText(g, line, FB(14 * s), A(ArtworkTheme.Muted), x + pad, y + 80 * s, w - pad * 2, 20 * s);
        // PLAY: the card's main button; PRIVATE ROOM a little lower and outlined, left out when the card is too narrow for both.
        float bh = 44 * s, bw = 130 * s, by = y + h - pad - bh;
        float bx = x + w - pad - bw;
        ArtworkTheme.ButtonAnimated(g, "PLAY", bx, by, bw, bh, s, true, Hov(play, live && (_hover == play || keyHot == play)), live, 14 * s, _alpha, press: Press(play));
        if (live) AddHit(play, bx, by, bw, bh);
        float rh = bh * 0.8f, rw = 160 * s, rx = bx - 10 * s - rw;
        if (rx >= x + pad)
        {
            ArtworkTheme.ButtonAnimated(g, "PRIVATE ROOM", rx, by + (bh - rh) / 2, rw, rh, s, false, Hov(room, live && (_hover == room || keyHot == room)), live, 11 * s, _alpha, press: Press(room));
            if (live) AddHit(room, rx, by + (bh - rh) / 2, rw, rh);
        }
        PopFade(g, st);
    }
}
