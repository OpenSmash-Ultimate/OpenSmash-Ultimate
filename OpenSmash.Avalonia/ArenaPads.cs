// The Controls page's buttons, dead zones and keys, in SSBU Arena too (Ranked). Both games read a controllers.ini, and nearly the
// same one: a pad's section is [device <GUID>] in both, with SDL's names for what is pressed. Where they differ (its
// runtime/nnpad_sdl.c cfg_set and cfg_parse, read at 0.2.92): its buttons are "map.A", a stick's click is STICK_L / STICK_R, a pad
// has one dead zone for both sticks, as a fraction, and a button has one key. SSBU Arena's launcher writes [type ...], [general],
// [players] and [keyboard] of that file, never [device ...]; only its game's own F1 menu does.
// --settings-set has none of these, so the file is written directly (MainWindow.Arena.cs, before a start). What was sent last is
// kept, and only that is taken back out: what the player set in SSBU Arena itself stays until the same thing is set here.
using System.Globalization;
using OpenSmash.Launcher;
using OpenSmash.Visuals;
namespace OpenSmash;

internal static class ArenaPads
{
    static string Named(string button) => button switch { "LSTICK" => "STICK_L", "RSTICK" => "STICK_R", _ => button };

    /// <summary>what OpenSmash's controllers.ini says, as SSBU Arena's lines: (section, key) and value</summary>
    public static Dictionary<(string Section, string Key), string> Lines(string openSmash)
    {
        var lines = new Dictionary<(string, string), string>();
        var all = PadProfile.Sections(openSmash);
        foreach (var (section, keys) in all)
        {
            string guid = section.StartsWith("device ", StringComparison.OrdinalIgnoreCase) ? section[7..].ToLowerInvariant() : "";
            if (guid.Length != 32 || !guid.All(char.IsAsciiHexDigit)) continue;   // (a name's or a kind's section: the Controls page writes none)
            string to = PadProfile.SectionFor(guid);
            foreach (string b in PadProfile.Buttons)
                if (keys.TryGetValue(b, out string? on))
                {
                    var known = on.Split(',', StringSplitOptions.TrimEntries).Where(s => PadProfile.Sources.Contains(s, StringComparer.OrdinalIgnoreCase)).Take(4).ToArray();
                    if (known.Length > 0 || on.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)) lines[(to, "map." + Named(b))] = known.Length > 0 ? string.Join(", ", known) : "none";
                }
            // (the stick that needs more of it decides for both)
            void Zone(string key, Func<double, double, double> pick)
            {
                double? Of(string k) => keys.TryGetValue(k, out string? v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) && n is >= 0 and <= 100 ? n : null;
                double? left = Of(key), right = Of(key + "_right") ?? left;
                if ((left ?? right) is { } one) lines[(to, key)] = (pick(left ?? one, right ?? one) / 100).ToString("0.00", CultureInfo.InvariantCulture);
            }
            Zone("deadzone", Math.Max); Zone("outer_zone", Math.Min);
        }
        // The keyboard: once a key was changed, all of them as the page shows them (the two games' defaults are not the same keys).
        // (of the set OpenSmash uses; Walk and the modifiers are only its own)
        var (leverless, own) = KeyMap.InUse(all);
        if (KeyMap.Lines.Any(own.ContainsKey))
            foreach (var (button, key) in KeyMap.FirstKeys(own, leverless))
                lines[("keyboard", Named(button))] = key == 0 ? "none" : $"0x{key:X2}";
        return lines;
    }

    /// <summary>SSBU Arena's controllers.ini with OpenSmash's lines, and without the ones sent before that are gone</summary>
    public static string Merge(string arena, Dictionary<(string Section, string Key), string> lines, IEnumerable<(string Section, string Key)> before)
    {
        foreach (var (section, key) in before) if (!lines.ContainsKey((section, key))) arena = PadProfile.Set(arena, section, key, null);
        foreach (var ((section, key), value) in lines) arena = PadProfile.Set(arena, section, key, value, "from OpenSmash's Controls page");
        return arena;
    }

    /// <summary>the file written when the Controls page changed since the last time; true when it was</summary>
    public static bool Send(string openSmashIni, string arenaIni, string sentFile)
    {
        var lines = Lines(File.Exists(openSmashIni) ? File.ReadAllText(openSmashIni) : "");
        string now = arenaIni + "\n" + string.Concat(lines.OrderBy(l => l.Key).Select(l => $"{l.Key.Section}\t{l.Key.Key}\t{l.Value}\n"));
        string was = File.Exists(sentFile) ? File.ReadAllText(sentFile) : "";
        if (was == now || was == "" && lines.Count == 0) return false;
        // (sent to another install of it: nothing of that is in this one)
        var before = was.StartsWith(arenaIni + "\n") ? was.Split('\n').Skip(1).Select(l => l.Split('\t')).Where(l => l.Length == 3).Select(l => (l[0], l[1])).ToArray() : [];
        // (byte for byte: its other lines stay as they are, whatever their letters)
        var bytes = System.Text.Encoding.Latin1;
        string arena = File.Exists(arenaIni) ? File.ReadAllText(arenaIni, bytes) : "", merged = Merge(arena, lines, before);
        if (merged != arena)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(arenaIni)!);
            File.WriteAllText(arenaIni + ".tmp", merged, bytes); File.Move(arenaIni + ".tmp", arenaIni, true);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(sentFile)!); File.WriteAllText(sentFile, now);
        return merged != arena;
    }
}
