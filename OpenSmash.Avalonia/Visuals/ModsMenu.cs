// What the Mods tab opens on: a menu like the ones behind Play's panels, with a button for each page about mods and, under them,
// a strip that says what is downloading and opens that page (DownloadsArtwork.cs). It is a
// PlayMenu, laid out and painted as those are (PlayArtwork.cs), but a page of its own: no panel opens it, and nothing is above it.
using System.Drawing;
using OpenSmash.Launcher;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    const string ModsHome = "mods_home";   // (the page's name and the menu's; "mods" is the list, Your mods)
    static readonly Color ModsTeal = Color.FromArgb(255, 20, 142, 176), ModsBlue = Color.FromArgb(255, 24, 104, 206), ModsNavy = Color.FromArgb(255, 44, 72, 178);

    bool HomeShown => _view == ModsHome && !IsInstaller;
    // The open menu, wherever it is, and since when.
    string MenuShown => HomeShown ? ModsHome : _playOpen;
    string[] MenuChoices => HomeShown ? [.. ModsHomeMenu().Items.Select(i => i.Id)] : PlayChoices;
    double MenuShownAt => HomeShown ? _viewAt : _playOpenAt;

    PlayMenu ModsHomeMenu() => new(ModsHome, "Mods", "", "",
    [
        new("hub:mods", "Your mods", ModsHomeCount(), true, Icon: "list", Tint: ModsBlue),
        new("act:browse", "Browse mods", "Find new mods and install them.", Icon: "find", Tint: ModsTeal),
        new("act:presets", "Presets", "Keep sets of mods and choose which one to play.", Icon: "presets", Tint: ModsNavy),
        new("act:setup", "Plugins", "See and update the community plugins.", Icon: "plug", Tint: ModsNavy),
        new("act:share", "Share", "Send your mod list to a friend, or use theirs.", Icon: "share", Tint: ModsTeal),
        new(DownloadsId, DownloadsLabel, "See what is downloading and what is waiting.", Icon: "get", Tint: ModsTeal),
    ]);
    // (as the list counts them: a pack is one)
    string ModsHomeCount() => !_modsChecked && !HasMods ? "Turn mods on and off." : _modCounts[0] switch
    {
        0 => "No mods yet.",
        1 => _modCounts[1] > 0 ? "1 mod, on." : "1 mod, off.",
        var all => UiLocale.Format("{0} mods, {1} on.", all, _modCounts[1]),
    };

    // The button that was chosen last, or the one that the page being left was opened from.
    string _homeWas = "";
    void HomeLeft(string view)
    {
        if (view == DownloadsPage && _view != view) DownloadsEnter();
        if (view == ModsHome) _homeWas = _view switch { "mods" => "hub:mods", "mods_browser" => "act:browse", "presets" => "act:presets", "setup_modding" => "act:setup", DownloadsPage => DownloadsId, _ => _homeWas };
        else if (HomeShown) _homeWas = MenuChoices.ElementAtOrDefault(_sel) ?? "";
    }

    void PaintModsHome(Graphics g, int W, int H)
    {
        float s = _s, top = HeaderH * s, bottom = H - StatusH * s, t = (float)(Now - _viewAt);
        _playRows = W < 1050 * s; _playSpots.Clear();
        var menu = ModsHomeMenu(); float comes = ArtworkTheme.Ease(Clamp01(t / .3f));
        if (comes >= 1) { PaintPlayMenu(g, menu, W, top, bottom, true, 1); return; }
        // (coming in: the buttons from the right, then the picture)
        PaintMenuField(g, ModsHome, PanelColor(ModsHome), W, top, bottom);
        float seen = Clamp01((t - .1f) / .2f);
        PaintMenuPicture(g, ModsHome, PanelColor(ModsHome), W, top, bottom, seen);
        var st = g.Save(); g.SetClip(new RectangleF(0, top, W, bottom - top)); g.TranslateTransform(MathF.Round((1 - comes) * W * .6f), 0);
        PaintPlayMenu(g, menu, W, top, bottom, false, 0); g.Restore(st);
        PaintMenuName(g, menu, top, 1, 0);
    }

    // The large tile and the four beside it lie on one block, turned a little, and so does the piece that the picture is in: the
    // block's left side runs along the piece's right one. The strip lies close under the block, as wide as it.
    static MenuLook ModsHomeLook => new(_ =>
    {
        (float X, float Y)[] Tile(float l, float t, float r, float b) => [HomeAt(l, t), HomeAt(r, t), HomeAt(r, b), HomeAt(l, b)];
        const float x0 = 446, x1 = 752, x2 = 772, x3 = 996, x4 = 1016, x5 = 1240, y0 = 56, y1 = 260, y2 = 280, y3 = 484, y4 = 498, y5 = 556;
        return [Tile(x0, y0, x1, y3), Tile(x2, y0, x3, y1), Tile(x4, y0, x5, y1), Tile(x2, y2, x3, y3), Tile(x4, y2, x5, y3), Tile(x0, y4, x5, y5)];
    }, (36, 15), HomeAt(410, 168), (36, 47), HomeAt(410, 798), 0, new(0, 0, 470, 616), .42f, default, Shade: .3f, Pattern: "mods", Dark: .7f, Big: .62f, Behind: "mods:page",
        Narrow: (w, from, to) =>
        {
            const float x = 40, gap = 14, lean = 16; float h = (to - from - 3 * gap - 10) / 4.05f, y2 = from + 1.5f * h + gap + 10, y3 = y2 + h + gap, y4 = y3 + h + gap;
            return [new[] { (x + lean, from), (w - x + lean, from), (w - x, from + 1.5f * h), (x, from + 1.5f * h) },
                .. TileRow(2, x + lean, w - x + lean, (y2, y2), (y2 + h, y2 + h), lean, gap), .. TileRow(2, x + lean, w - x + lean, (y3, y3), (y3 + h, y3 + h), lean, gap),
                .. TileRow(1, x + lean * .55f, w - x + lean * .55f, (y4, y4), (y4 + .55f * h, y4 + .55f * h), lean * .55f, gap)];
        });
    static (float X, float Y) HomeAt(float x, float y)
    {
        const float turn = 4 * MathF.PI / 180, cx = 843, cy = 310; float dx = x - cx, dy = y - cy;
        return (cx + dx * MathF.Cos(turn) - dy * MathF.Sin(turn), cy + dx * MathF.Sin(turn) + dy * MathF.Cos(turn));
    }
}
