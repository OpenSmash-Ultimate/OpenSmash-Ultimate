using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;

namespace OpenSmash.Launcher;

// Settings' list of tabs, down the left side of the page, and what its pages are drawn with. The everyday tabs come first
// (Game, Display & Graphics, Controls, Online, Privacy); Manage Install sits apart under them. Tabs that share a Group are
// one entry, with their own names listed under it while the group is open (Manage Install: Update, DLC, Storage).
// _settingsTabs stays one flat list, so Left / Right, "tab:N" and the panels found by a tab's Name work as before.
// (Same in OpenSmash.Avalonia's SettingsTabStrip.cs.)
public partial class LauncherForm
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

    /// <summary>where a settings page starts, right of the list, for a page x to x + cw wide. A window too narrow for the
    /// names (Windows Snap's halves) keeps only the list's icons.</summary>
    float SettingsNavWidth(float cw) => (cw < 640 * _s ? 56 : 216) * _s;
    float SettingsPageX(float x, float cw) => x + SettingsNavWidth(cw) + (cw < 640 * _s ? 32 : 48) * _s;

    // The list of tabs, from top to bottom at x; a line at its right side sets it apart from the page.
    void PaintSettingsNav(Graphics g, float x, float cw, int active, float top, float bottom)
    {
        float s = _s, w = SettingsNavWidth(cw), itemH = 44 * s, gap = 6 * s, icon = 20 * s;
        bool narrow = cw < 640 * s;
        string activeGroup = active < _settingsTabs.Length ? TabGroup(active) : "";
        using (var pen = new Pen(A(Theme.Fade(Theme.Text, 0.22f)), Math.Max(1, s)))
        {
            float lineX = x + w + (SettingsPageX(x, cw) - x - w) / 2;
            g.DrawLine(pen, lineX, top, lineX, bottom);
        }

        float y = top;
        bool side = false;
        foreach (int t in SettingsGroupStarts())
        {
            if (_settingsTabs[t].Side && !side)
            {   // (Manage Install: tools, not settings, so a gap and a short line before it)
                side = true;
                SettingsLine(g, x, x + w, y + 5 * s);
                y += 16 * s;
            }
            int[] members = SettingsGroupMembers(t);
            string id = members.Length > 1 ? $"tabg:{t}" : $"tab:{t}", name = TabGroup(t);
            bool on = name == activeGroup;
            float hv = Theme.Ease(Hov(id, _hover == id));
            using (var p = Theme.RoundRect(x, y, w, itemH, 5 * s))
            using (var b = new SolidBrush(A(on ? Theme.Accent : Theme.Fade(Theme.Text, 0.08f * hv)))) g.FillPath(b, p);
            Color ink = A(on ? OnAccent : Theme.Mix(Theme.Muted, Theme.Text, narrow ? hv : 1));
            SettingsIcon(g, name, narrow ? x + (w - icon) / 2 : x + 16 * s, y + (itemH - icon) / 2, icon, ink);
            if (!narrow)
            {
                var (font, text) = FitNav(g, name, 15 * s, w - 62 * s);
                Theme.Label(g, text, font, ink, x + 50 * s, y, itemH);
            }
            AddHit(id, x, y, w, itemH);
            y += itemH + gap;
            if (!on || members.Length < 2) continue;

            // the open group's own pages, under it
            foreach (int m in members)
            {
                float subH = 30 * s;
                string sub = $"tab:{m}";
                bool open = m == active;
                float sh = Theme.Ease(Hov(sub, _hover == sub));
                float tx = narrow ? x : x + 50 * s;
                var (font, text) = FitNav(g, TabLabel(m), (narrow ? 11 : 14) * s, x + w - tx, open);
                Color c = A(open ? Theme.Text : Theme.Mix(Theme.Muted, Theme.Text, sh));
                Theme.Label(g, text, font, c, tx, y, subH, 0, narrow ? StringAlignment.Center : StringAlignment.Near, w);
                if (open) using (var b = new SolidBrush(A(Theme.Accent))) g.FillRectangle(b, narrow ? x : x + 25 * s, y + 6 * s, Math.Max(2, 2 * s), subH - 12 * s);
                AddHit(sub, x, y, w, subH);
                y += subH;
            }
            y += gap;
        }
    }

    // A name in the list, or a row's value: smaller, down to 80%, when it is too long for its place, then cut with "…".
    (Font Font, string Text) FitNav(Graphics g, string name, float px, float room, bool bold = true)
    {
        Font font = FB(px, bold);
        float w = Theme.TextWidth(g, name, font);
        if (w > room) font = FB(px * Math.Max(0.8f, MathF.Floor(room / w * 20) / 20), bold);
        return (font, FitValue(g, name, font, 0, room));
    }

    // ---------------------------------------------------------------------------
    // What a settings page is drawn with: thin lines, rounded outlines and the body font in sentence case

    /// <summary>text and marks on the accent: white, or near-black where the theme's accent is a light one</summary>
    Color OnAccent => Luminance(Theme.Accent) > 0.3f ? Color.FromArgb(255, 16, 16, 18) : Color.White;

    static float Luminance(Color c)
    {
        static float L(byte v) { float f = v / 255f; return f <= 0.04045f ? f / 12.92f : MathF.Pow((f + 0.055f) / 1.055f, 2.4f); }
        return 0.2126f * L(c.R) + 0.7152f * L(c.G) + 0.0722f * L(c.B);
    }

    void SettingsLine(Graphics g, float x1, float x2, float y)
    {
        using var pen = new Pen(A(Theme.Fade(Theme.Text, 0.2f)), Math.Max(1, _s));
        g.DrawLine(pen, x1, y, x2, y);
    }

    // The page's name over its rows, with a line under it: the list starts at the returned height.
    float PaintSettingsTitle(Graphics g, string name, float x, float cw, float top)
    {
        float s = _s, h = 36 * s;
        Font font = FB(28 * s, true);
        float w = Theme.TextWidth(g, name, font);
        if (w > cw) font = FB(28 * s * Math.Max(0.6f, cw / w), true);
        Theme.Label(g, name, font, A(Theme.Text), x, top, h);
        SettingsLine(g, x, x + cw, top + h + 14 * s);
        return top + h + 15 * s;
    }

    // The outline of a list, a text box or a button (active: open or being typed in).
    void SettingsBox(Graphics g, float x, float y, float w, float h, float hover, bool active = false, bool enabled = true)
    {
        float s = _s;
        using var p = Theme.RoundRect(x, y, w, h, 5 * s);
        using (var b = new SolidBrush(A(Theme.Fade(Theme.Text, 0.03f + 0.05f * hover)))) g.FillPath(b, p);
        using var pen = new Pen(A(active ? Theme.Accent : Theme.Fade(Theme.Text, enabled ? 0.45f + 0.35f * hover : 0.2f)), Math.Max(1, s));
        g.DrawPath(pen, p);
    }

    // A button of a settings page: outlined, or filled with the accent for the page's main action.
    void SettingsButton(Graphics g, string label, float x, float y, float w, float h, bool primary, float hover, bool enabled, float px, float press = 0)
    {
        float s = _s, e = enabled ? Theme.Ease(hover) : 0;
        if (primary)
        {
            using var p = Theme.RoundRect(x, y, w, h, 5 * s);
            Color fill = Theme.Mix(Theme.Accent, OnAccent, 0.14f * e + 0.1f * (enabled ? press : 0));
            using var b = new SolidBrush(A(Theme.Fade(fill, enabled ? 1 : 0.4f)));
            g.FillPath(b, p);
        }
        else SettingsBox(g, x, y, w, h, Math.Min(1, e + press), enabled: enabled);
        Font font = FB(px, true);
        float room = w - 20 * s, tw = Theme.TextWidth(g, label, font);
        if (tw > room) font = FB(px * Math.Max(0.75f, MathF.Floor(room / tw * 20) / 20), true);
        Color ink = primary ? Theme.Fade(OnAccent, enabled ? 1 : 0.6f) : enabled ? Theme.Text : Theme.Dim;
        Theme.Label(g, FitValue(g, label, font, 0, room), font, A(ink), x, y, h, 0, StringAlignment.Center, w);
    }

    // An On / Off switch, its right end at right. (The knob sits on the saved value even when the row is dimmed, and only
    // the colour fades.)
    const float SwitchW = 46, SwitchH = 24;
    void SettingsSwitch(Graphics g, float right, float y, float h, bool on, float hover, bool enabled = true)
    {
        float s = _s, w = SwitchW * s, sh = SwitchH * s, x = right - w, sy = y + (h - sh) / 2, d = sh - 6 * s;
        Color track = on ? Theme.Fade(Theme.Accent, enabled ? 1 - 0.12f * hover : 0.4f) : Theme.Fade(Theme.Text, enabled ? 0.32f + 0.1f * hover : 0.14f);
        using (var p = Theme.RoundRect(x, sy, w, sh, sh / 2))
        using (var b = new SolidBrush(A(track))) g.FillPath(b, p);
        Color knob = on ? OnAccent : Luminance(Theme.Bg) > 0.5f ? Theme.Bg : Theme.Text;
        using (var b = new SolidBrush(A(Theme.Fade(knob, enabled ? 1 : 0.5f)))) g.FillEllipse(b, on ? right - d - 3 * s : x + 3 * s, sy + 3 * s, d, d);
    }

    // The list's icons, drawn as lines in a 20 x 20 box.
    void SettingsIcon(Graphics g, string tab, float x, float y, float size, Color color)
    {
        float u = size / 20;
        using var pen = new Pen(color, Math.Max(1.2f, 1.6f * u));
        using var fill = new SolidBrush(color);
        void Line(float x1, float y1, float x2, float y2) => g.DrawLine(pen, x + x1 * u, y + y1 * u, x + x2 * u, y + y2 * u);
        void Round(float bx, float by, float w, float h, float r) { using var p = Theme.RoundRect(x + bx * u, y + by * u, w * u, h * u, r * u); g.DrawPath(pen, p); }
        void Arc(float cx, float cy, float r, float from, float sweep) { using var p = new GraphicsPath(); p.AddArc(x + (cx - r) * u, y + (cy - r) * u, 2 * r * u, 2 * r * u, from, sweep); g.DrawPath(pen, p); }
        void Dot(float cx, float cy, float r) => g.FillEllipse(fill, x + (cx - r) * u, y + (cy - r) * u, 2 * r * u, 2 * r * u);
        switch (tab)
        {
            case "Game":   // a gear
                var teeth = new List<PointF>();
                for (int i = 0; i < 8; i++)
                    foreach (var (turn, r) in new[] { (-0.30f, 6.8f), (-0.19f, 9.2f), (0.19f, 9.2f), (0.30f, 6.8f) })
                    {
                        float a = MathF.PI / 4 * i + turn;
                        teeth.Add(new PointF(x + (10 + r * MathF.Sin(a)) * u, y + (10 - r * MathF.Cos(a)) * u));
                    }
                using (var p = new GraphicsPath()) { p.AddPolygon(teeth.ToArray()); g.DrawPath(pen, p); }
                Arc(10, 10, 2.9f, 0, 360);
                break;
            case "Display & Graphics":   // a monitor
                Round(1, 2.5f, 18, 12, 1.5f); Line(10, 14.5f, 10, 18); Line(5.5f, 18, 14.5f, 18);
                break;
            case "Controls":   // a gamepad
                Round(0.8f, 4.5f, 18.4f, 11, 5); Line(4, 10, 8, 10); Line(6, 8, 6, 12); Dot(12.6f, 11.4f, 1.2f); Dot(15.2f, 8.7f, 1.2f);
                break;
            case "Online":   // radio waves
                Arc(10, 16, 13, 226, 88); Arc(10, 16, 8.8f, 226, 88); Arc(10, 16, 4.6f, 226, 88); Dot(10, 16, 1.5f);
                break;
            case "Privacy":   // a lock
                Round(3, 8.8f, 14, 9.7f, 1.5f); Arc(10, 5.8f, 4, 180, 180); Line(6, 5.8f, 6, 8.8f); Line(14, 5.8f, 14, 8.8f); Dot(10, 13.6f, 1.4f);
                break;
            case ManageInstallGroup:   // an arrow into a tray
                Line(10, 1.5f, 10, 12.5f); Line(5.8f, 8.3f, 10, 12.5f); Line(14.2f, 8.3f, 10, 12.5f);
                Line(2, 12.5f, 2, 18); Line(2, 18, 18, 18); Line(18, 18, 18, 12.5f);
                break;
            default:   // (SSBU Arena, on Windows) crossed swords
                Line(2.5f, 2.5f, 14.5f, 14.5f); Line(17.5f, 2.5f, 5.5f, 14.5f); Line(11.8f, 17.2f, 17.2f, 11.8f); Line(8.2f, 17.2f, 2.8f, 11.8f);
                break;
        }
    }
}
