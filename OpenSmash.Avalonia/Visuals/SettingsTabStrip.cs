using System.Drawing;
using System.Linq;

namespace OpenSmash.Visuals;

// Settings' pages and their groups, and what boxes and switches are drawn with. Each page has a tile on Settings' first
// screen (SettingsMenu.cs); pages that share a Group have one tile, and tabs on the page itself (Manage Install: Update,
// DLC, Storage). _settingsTabs stays one flat list, so "tab:N" and the panels found by a page's Name work as before.
public sealed partial class ClassicSurface
{
    const string ManageInstallGroup = "Manage Install";

    string TabGroup(int t) => _settingsTabs[t].Group ?? _settingsTabs[t].Name;
    string TabLabel(int t) => _settingsTabs[t].Label ?? _settingsTabs[t].Name;

    /// <summary>the list's entries: each group's first tab, in order (a group's tabs are next to each other)</summary>
    int[] SettingsGroupStarts() =>
        Enumerable.Range(0, _settingsTabs.Length).Where(t => t == 0 || TabGroup(t) != TabGroup(t - 1)).ToArray();

    /// <summary>the tabs of tab's group, tab itself among them</summary>
    int[] SettingsGroupMembers(int tab)
    {
        if (tab < 0 || tab >= _settingsTabs.Length) return System.Array.Empty<int>();
        string g = TabGroup(tab);
        return Enumerable.Range(0, _settingsTabs.Length).Where(t => TabGroup(t) == g).ToArray();
    }

    // A name, or a value: smaller, down to 80%, when it is too long for its place, then cut with "…".
    (Font Font, string Text) FitNav(Graphics g, string name, float px, float room, bool bold = true)
    {
        Font font = FB(px, bold);
        float w = ArtworkTheme.TextWidth(g, name, font);
        if (w > room) font = FB(px * Math.Max(0.8f, MathF.Floor(room / w * 20) / 20), bold);
        return (font, FitValue(g, name, font, 0, room));
    }

    // ---------------------------------------------------------------------------
    // What a settings page is drawn with: thin lines, rounded outlines and the body font in sentence case

    Color OnAccent => ArtworkTheme.OnAccent;

    // A text box in such a field: only its letters. (While it has the focus or the pointer, the theme would draw a dark box of its own over it.)
    static void Bare(Avalonia.Controls.TextBox box)
    {
        box.Background = Avalonia.Media.Brushes.Transparent;
        foreach (string state in new[] { "PointerOver", "Focused" })
        {
            box.Resources["TextControlForeground" + state] = box.Foreground;
            foreach (string part in new[] { "TextControlBackground", "TextControlBorderBrush" }) box.Resources[part + state] = Avalonia.Media.Brushes.Transparent;
        }
        box.Resources["TextControlBorderThemeThicknessFocused"] = new Avalonia.Thickness(0);
    }
    // The outline of a list, a text box or a button (active: open or being typed in).
    void SettingsBox(Graphics g, float x, float y, float w, float h, float hover, bool active = false, bool enabled = true, bool round = false)   // (round: its corners as the choices' in the rows above and below)
    {
        float s = _s;
        float k = (active ? 3.5f : 2) * s, r = round ? 5 * s : 0;
        using (var b = new SolidBrush(A(active ? FrameOrange : ArtworkTheme.Fade(SlateEdge, enabled ? 1 : .4f)))) using (var p = ArtworkTheme.RoundRect(x - k, y - k, w + 2 * k, h + 2 * k, r > 0 ? r + k : 0)) g.FillPath(b, p);
        using (var b = new SolidBrush(A(ArtworkTheme.Mix(ArtworkTheme.Bg3, ArtworkTheme.Bg2, enabled ? 1 - .5f * hover : 0)))) using (var p = ArtworkTheme.RoundRect(x, y, w, h, r)) g.FillPath(b, p);
    }

    // An On / Off switch, its right end at right. (The knob sits on the saved value even when the row is dimmed, and only
    // the colour fades.)
    const float SwitchW = 58, SwitchH = 24;
}
