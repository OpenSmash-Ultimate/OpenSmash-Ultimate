// Modded's menu, after the game's Games & More: rows of tiles in one long shape that is cut out round the picture at the
// left and rounded at its right end: Play, close under it a strip with the preset it starts, to switch it here, and then
// Private room beside Manage mods (the Mods page has all else about mods).
using System.Drawing;
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
    static readonly Color ModdedPurple = Color.FromArgb(255, 118, 28, 248), ModdedSky = Color.FromArgb(255, 74, 172, 240);

    PlayMenu ModdedMenu(string together) => new("mods", "Modded", "Play with your mods on.", "",
    [
        new("play:mods", "Play", ModdedPlayHelp, true, !Taken, Tint: ModdedBlue),
        new(ModdedPresetId, ModdedPreset, ModdedPresetHelp, Tint: ModdedBlue),
        new("play:mods:room", "Private room", together, On: !Taken, Tint: ModdedPurple),
        new("play:mods:list", "Manage mods", "Your mods, presets, plugins and new mods.", Tint: ModdedPurple),
    ]);

    string ModdedPlayHelp => _presets.Find(_presets.Default) is { } used ? used.Mods.Count == 0 ? "This preset has no mods yet. It plays like Vanilla." : OpenSmash.Launcher.UiLocale.Format("Start the game with the preset \"{0}\".", used.Name)
        : NoModsYet ? "No mods yet. This plays like Vanilla." : "Start the game with your mods on.";

    // What Play starts, on a strip right under it: the preset in use, or none (what is on in Your mods), and how many mods
    // that is. It is a value and looks like one: pale, with an arrow at each end (PaintMenuTile). Pressed, it goes on to the
    // next preset, and after the last to none. With no presets yet it opens their page.
    const string ModdedPresetId = "play:mods:presets";
    string ModdedPreset
    {
        get
        {
            const string dot = "  \u00B7  ";
            if (_presets.Find(_presets.Default) is { } used) return used.Name + dot + (used.Mods.Count == 1 ? UiLocaleText("1 mod") : OpenSmash.Launcher.UiLocale.Format("{0} mods", used.Mods.Count));
            string count = ModdedLine();
            return UiLocaleText("No preset") + (count == "" ? "" : dot + UiLocaleText(count));
        }
    }
    string ModdedPresetHelp => _presets.Presets.Count == 0 ? "No presets yet. Make one to switch sets of mods here."
        : _presets.Find(_presets.Default) is { } used ? OpenSmash.Launcher.UiLocale.Format("Preset {0} of {1}. Press to switch.", _presets.Presets.IndexOf(used) + 1, _presets.Presets.Count)
        : "Play starts what is on in Your mods. Press to switch to a preset.";
    // (the presets in their order and, after the last one, none: Left and Right on the strip step through them both ways, round)
    void NextModdedPreset(int way = 1)
    {
        var all = _presets.Presets; int at = all.FindIndex(p => p.Id == _presets.Default), to = at + way;
        _presets.Default = to >= 0 && to < all.Count ? all[to].Id : to < -1 ? all[^1].Id : null;
        PresetsSave(); InvalidateVisual();
    }

    bool ActivateModded(string id)
    {
        switch (id)
        {
            case "play:mods:list": OpenFromPlay("mods", id, ModsHome, () => Navigate(ModsHome)); return true;   // (PlayReturn.cs)
            case "play:mods:presets":
                if (_presets.Presets.Count == 0) OpenFromPlay("mods", id, "presets", () => Navigate("presets")); else NextModdedPreset();
                return true;
            default: return false;
        }
    }

    // As in the game's Games & More, the right ends of all rows lie on one half circle, as high as the rows together.
    // The picture is a disc, the knob of the mark behind the menu; every tile keeps the same distance from it.
    static float ModdedPlace(float wide) => ModdedDiscX * Math.Min(1, 1.4f / wide);
    const float ModdedDiscX = 110, ModdedDiscY = 318, ModdedDiscR = 262;
    // `wide` is how much wider the window is than 16:9. On a wider one the disc stays a circle while its place moves to the right: no
    // further than where the rest of the mark would show beside it, and the logo in the middle of what is seen of it.
    static MenuLook ModdedLook(float wide) => new(n =>
    {
        const float gap = 14, away = ModdedDiscR + 36;
        float Left(float y) => ModdedDiscX + MathF.Sqrt(Math.Max(0, away * away - (y - ModdedDiscY) * (y - ModdedDiscY)));
        // (the round side from the bottom up)
        (float X, float Y)[] Round(float top, float bottom) => Enumerable.Range(0, 33).Select(i => bottom + (top - bottom) * i / 32).Select(y => (Left(y), y)).ToArray();
        (float X, float Y)[] First(float top, float bottom, float right) => [(right, top), (right, bottom), .. Round(top, bottom)];
        const float a = 64, b = 256, c = b + 10, d = c + 70, e = d + 26, f = 522, turn = (f - a) / 2, turnY = a + turn, turnX = 1240 - turn;
        // (the half circle's part between two heights, from the top down)
        (float X, float Y)[] End(float top, float bottom)
        {
            float from = MathF.Asin((top - turnY) / turn), to = MathF.Asin((bottom - turnY) / turn);
            return Enumerable.Range(0, 49).Select(i => from + (to - from) * i / 48).Select(q => (turnX + turn * MathF.Cos(q), turnY + turn * MathF.Sin(q))).ToArray();
        }
        // (Play, close under it the strip that says with what, then Private room beside Manage mods)
        return
        [
            [.. End(a, b), .. Round(a, b)],
            [.. End(c, d), .. Round(c, d)],
            First(e, f, 786), [(786 + gap, e), .. End(e, f), (786 + gap, f)],
        ];
    }, (41, 25), (ModdedPlace(wide), ModdedDiscY - ModdedDiscR), (41, 38), (ModdedPlace(wide), ModdedDiscY + ModdedDiscR), 0, new(0, 64, 384, 552), wide <= 1 ? .46f : .46f * (ModdedPlace(wide) + ModdedDiscR / wide) / (ModdedDiscX + ModdedDiscR), new(334, 552, 800, 60), .05f, ModdedSky, Big: .7f, Narrow: (w, from, to) =>
    {
        const float x = 40, gap = 14, lean = 16; float h = (to - from - gap - 20) / 3.1f, y2 = from + 1.5f * h + 10, y3 = y2 + .6f * h + gap + 10;
        return [new[] { (x + lean, from), (w - x + lean, from), (w - x, from + 1.5f * h), (x, from + 1.5f * h) },
            .. TileRow(1, x + lean * .4f, w - x + lean * .4f, (y2, y2), (y2 + .6f * h, y2 + .6f * h), lean * .4f, gap), .. TileRow(2, x + lean, w - x + lean, (y3, y3), (y3 + h, y3 + h), lean, gap)];
    });
}
