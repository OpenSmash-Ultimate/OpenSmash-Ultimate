using System.Drawing;
using System.Linq;

namespace OpenSmash.Visuals;

// Settings' tab strip. The everyday tabs sit at the left (Game, Display & Graphics, Controls, Online); Theme
// and Manage install sit apart at the right. Tabs that share a Group are one pill on the strip, and a smaller row of
// their own under it while the group is open (Manage install: Update, Storage; Online: Online play, Yuzu rooms).
// _settingsTabs stays one flat list, so Left / Right, "tab:N" and the panels found by a tab's Name work as before.
public sealed partial class ClassicSurface
{
    const string ManageInstallGroup = "Manage install";
    const string YuzuRoomsTabName = "Yuzu rooms";   // (was "Advanced": the optional yuzu-compatible rooms, RoomsArtwork.cs)

    string TabGroup(int t) => _settingsTabs[t].Group ?? _settingsTabs[t].Name;
    string TabLabel(int t) => _settingsTabs[t].Label ?? _settingsTabs[t].Name;

    /// <summary>the strip's pills: each group's first tab, in order (a group's tabs are next to each other)</summary>
    int[] SettingsGroupStarts() =>
        Enumerable.Range(0, _settingsTabs.Length).Where(t => t == 0 || TabGroup(t) != TabGroup(t - 1)).ToArray();

    /// <summary>the tabs of tab's group, tab itself among them</summary>
    int[] SettingsGroupMembers(int tab)
    {
        if (tab < 0 || tab >= _settingsTabs.Length) return System.Array.Empty<int>();
        string g = TabGroup(tab);
        return Enumerable.Range(0, _settingsTabs.Length).Where(t => TabGroup(t) == g).ToArray();
    }

    /// <summary>the height the group's row takes under the strip (none for a tab on its own)</summary>
    float SettingsSubRowH(int tab) => SettingsGroupMembers(tab).Length > 1 ? 34 * _s : 0;

    void PaintSettingsTabStrip(Graphics g, float x, float cw, int active)
    {
        float s = _s;
        float ty = ContentTop * s - 4 * s, th = 38 * s;
        float px = 12 * s, gap = 6 * s, pad = 28 * s, split = 28 * s;
        Font f = FM(px);
        int[] starts = SettingsGroupStarts();
        int[] main = starts.Where(t => !_settingsTabs[t].Side).ToArray();
        int[] side = starts.Where(t => _settingsTabs[t].Side).ToArray();
        float PillW(int t) => ArtworkTheme.TextWidth(g, TabGroup(t).ToUpperInvariant(), f, px * 0.1f) + pad;
        float total = starts.Sum(PillW) + gap * (starts.Length - 1) + (side.Length > 0 && main.Length > 0 ? split : 0);
        if (total > cw)
        {
            float k = cw / total;
            px *= k; pad *= k; gap *= k;
            f = FM(px);
        }

        string activeGroup = active < _settingsTabs.Length ? TabGroup(active) : "";
        float activeX = x, activeW = 0;
        int reveal = 0;
        float Pill(int t, float at)
        {
            int members = SettingsGroupMembers(t).Length;
            string id = members > 1 ? $"tabg:{t}" : $"tab:{t}", name = TabGroup(t).ToUpperInvariant();
            bool on = TabGroup(t) == activeGroup;
            var st = PushReveal(g, reveal++, repeat: false);
            float tw = PillW(t);
            float hv = Hov(id, _hover == id);
            using (var p = ArtworkTheme.Para(at, ty, tw, th, 6 * s))
            {
                if (on) using (var b = new SolidBrush(A(ArtworkTheme.Text))) g.FillPath(b, p);
                using (var pen = new Pen(A(on ? ArtworkTheme.Text : ArtworkTheme.Mix(ArtworkTheme.Line, ArtworkTheme.Text, hv)), Math.Max(1, s))) g.DrawPath(pen, p);
            }
            ArtworkTheme.Label(g, name, f, A(on ? ArtworkTheme.Bg : ArtworkTheme.Mix(ArtworkTheme.Muted, ArtworkTheme.Text, hv)), at, ty, th, px * 0.1f, StringAlignment.Center, tw);
            AddHit(id, at, ty, tw, th);
            PopFade(g, st);
            if (on) { activeX = at; activeW = tw; }
            return tw;
        }

        float tx = x;
        foreach (int t in main) tx += Pill(t, tx) + gap;
        float sx = x + cw - (side.Sum(PillW) + gap * Math.Max(0, side.Length - 1));
        foreach (int t in side) sx += Pill(t, sx) + gap;

        // the open group's own row: plain labels, the open one underlined in the accent
        int[] group = SettingsGroupMembers(active);
        if (group.Length < 2) return;
        float sy = ty + th + 4 * s, sh = 28 * s, spx = 11 * s, sgap = 22 * s;
        Font sf = FM(spx);
        float[] widths = group.Select(t => ArtworkTheme.TextWidth(g, TabLabel(t).ToUpperInvariant(), sf, spx * 0.1f)).ToArray();
        float rowW = widths.Sum() + sgap * (group.Length - 1);
        bool right = _settingsTabs[active].Side;
        float ux = right ? Math.Max(x, activeX + activeW - rowW) : Math.Min(activeX, x + cw - rowW);
        for (int i = 0; i < group.Length; i++)
        {
            int t = group[i];
            string id = $"tab:{t}", name = TabLabel(t).ToUpperInvariant();
            bool on = t == active;
            float hv = Hov(id, _hover == id);
            ArtworkTheme.Label(g, name, sf, A(on ? ArtworkTheme.Text : ArtworkTheme.Mix(ArtworkTheme.Muted, ArtworkTheme.Text, hv)), ux, sy, sh, spx * 0.1f);
            if (on) using (var b = new SolidBrush(A(ArtworkTheme.Accent))) g.FillRectangle(b, ux, sy + sh - 3 * s, widths[i], Math.Max(1.5f, 2 * s));
            AddHit(id, ux - sgap / 2, sy, widths[i] + sgap, sh);
            ux += widths[i] + sgap;
        }
    }
}
