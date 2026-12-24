// The PLAY page, as main's LauncherForm.PlayMenu.cs: PLAY (the header's and the home page's) opens it, and its cards start
// the game without or with mods, hand over to SSBU Arena (Windows only), or host / join a private room.
using System.Drawing;
using Avalonia.Input;
using OpenSmash.Core;

namespace OpenSmash.Visuals;

public sealed partial class ClassicSurface
{
    internal bool ArenaSupported = OperatingSystem.IsWindows();   // (SSBU Arena has no Linux or macOS build)

    string[] PlayChoices => CompetitiveOn
        ? ["play:vanilla", "play:mods", "play:arena", "play:hostjoin"]
        : ["play:vanilla", "play:mods", "play:hostjoin"];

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
                if (StartShut()) return true;   // (ShaderProgress.cs)
                if (!Busy) { SetLaunchMode(id == "play:vanilla" ? "vanilla" : "mods"); ActionRequested?.Invoke("play"); }
                return true;
            case "play:arena": if (ArenaSupported) ActionRequested?.Invoke("community:arena"); return true;
            case "play:hostjoin": if (!StartShut() && !Busy) ActionRequested?.Invoke("hostjoin"); return true;
            default: return false;
        }
    }

    // Remembered in build/launch_mode.txt.
    internal void SetLaunchMode(string mode)
    {
        if (PrivatePlay != null) return;   // (Host / Join starts with the mods, and the choice stays)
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
            case Key.Up: if (_sel >= 2) _sel -= 2; break;
            case Key.Down: _sel = Math.Min(n - 1, _sel + 2); break;
            case Key.Enter: Activate(_hover.StartsWith("play:") ? _hover : choices[Math.Min(_sel, n - 1)]); return true;
            case Key.Back: Navigate("home"); return true;
            default: return false;
        }
        _keys = true; _hover = "";
        return true;
    }

    void PaintPlayPage(Graphics g, int W, int H)
    {
        float s = _s, x = Gutter * s, y = ContentTop * s;
        float gap = 18 * s, cw = (W - 2 * x - gap) / 2, ch = 160 * s;
        PaintSectionHead(g, "01 / PLAY", "PLAY");
        var choices = PlayChoices;
        for (int i = 0; i < choices.Length; i++)
        {
            string id = choices[i];
            var (badge, title, desc) = id switch
            {
                "play:vanilla" => ("VANILLA", "PLAY VANILLA", "The game as it is: your mods and their plugins stay off."),
                "play:mods" => ("MODS", "PLAY MODDED", "The game with your enabled mods."),
                "play:arena" => ("SSBU ARENA", "COMPETITIVE",
                    !ArenaSupported ? "Ranked and tournament play. Not available on this system yet."
                    : Community.ArenaExe != null ? "Ranked and tournament play. Opens SSBU Arena."
                    : "Ranked and tournament play. Opens its download page."),
                _ => ("FRIENDS", "HOST / JOIN", "A private room by code, with your mods."),
            };
            bool live = id == "play:arena" ? ArenaSupported : !Busy;
            if (id != "play:arena" && PlayShut)
            {   // (until every shader is prepared: ShaderProgress.cs)
                live &= ShadersFailed;
                if (ShutCard() is { } shut) (title, desc) = shut;
            }
            bool selected = _keys && i == _sel && !_hover.StartsWith("play:");
            PaintCard(g, live ? id : "", x + (i % 2) * (cw + gap), y + 16 * s + (i / 2) * (ch + gap), cw, ch, i, selected,
                badge, id == "play:mods" ? ArtworkTheme.Accent : Color.Empty, ArtworkTheme.Text, title, desc);
        }
    }
}
