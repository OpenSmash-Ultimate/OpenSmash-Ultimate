// Original Windows launcher definitions, now maintained in the shared implementation.
#nullable disable
namespace OpenSmash.Visuals;
public sealed partial class ClassicSurface
{
        void BuildModLines()
        {
            var lines = new List<ModLine>();
            var seen = new HashSet<string>();
            _modsAt++;
            foreach (var m in ModsInOrder())   // (ModSort.cs)
            {
                if (string.IsNullOrEmpty(m.Group))
                {
                    lines.Add(DetailLine(m, string.IsNullOrEmpty(m.Title) ? m.Name : m.Title, m.Name));
                    continue;
                }
                if (!seen.Add(m.Group)) continue;
                var parts = _mods.Where(x => x.Group == m.Group).ToArray();
                int on = parts.Count(p => p.Enabled);
                // (what all its parts have in common, for the text under its picture)
                string Shared(Func<ModInfo, string> of) => parts.Select(of).Distinct().Count() == 1 ? of(parts[0]) ?? "" : "";
                string worst = parts.Select(p => p.Online).FirstOrDefault(o => o == "unsafe")
                    ?? parts.Select(p => p.Online).FirstOrDefault(o => o == "caution")
                    ?? parts.Select(p => p.Online).FirstOrDefault(o => o == "same")
                    ?? parts.Select(p => p.Online).FirstOrDefault(o => o == "safe")
                    ?? "";
                // UI color packs: one row + dropdown to pick the active variant (only one on).
                if (parts.Any(p => p.Pick))
                {
                    int active = Array.FindIndex(parts, p => p.Enabled);
                    if (active < 0) active = 0;
                    var activePart = parts[active];
                    var meta = new List<string>();
                    if (!string.IsNullOrEmpty(activePart.Category)) meta.Add(UiLocaleText(activePart.Category));
                    if (!string.IsNullOrEmpty(activePart.Author)) meta.Add(OpenSmash.Launcher.UiLocale.Format("By {0}", activePart.Author));
                    lines.Add(new ModLine
                    {
                        Pick = true,
                        Find = string.Join("\n", parts.SelectMany(p => new[] { p.GroupTitle, p.Group, p.Name, p.Variant, p.Part, p.Category, p.Author })),
                        GroupKey = m.Group,
                        Title = string.IsNullOrEmpty(m.GroupTitle) ? m.Group : m.GroupTitle,
                        Sub = OpenSmash.Launcher.UiLocale.Format("{0} colors", parts.Length),
                        Enabled = on > 0,
                        Thumb = "g:" + m.Group,
                        Names = parts.Select(p => p.Name).ToArray(),
                        Variants = parts.Select(p => string.IsNullOrEmpty(p.Variant)
                            ? (string.IsNullOrEmpty(p.Part) ? p.Name : p.Part)
                            : p.Variant).ToArray(),
                        Active = active,
                        Meta = string.Join("   ·   ", meta),
                        About = activePart.About ?? "",
                        Online = worst,
                        Code = parts.Any(p => p.Code == "waiting") ? "waiting" : parts.Any(p => p.Code == "built") ? "built" : "",
                        Skipped = parts.Sum(p => p.Skipped),
                    });
                    continue;
                }
                if (_knownGroups.Add(m.Group)) _openGroups.Add(m.Group);
                bool open = _openGroups.Contains(m.Group);
                lines.Add(new ModLine
                {
                    Header = true,
                    Find = string.Join("\n", parts.SelectMany(p => new[] { p.GroupTitle, p.Group, p.Name, p.Title, p.Part, p.Category, p.Author })),
                    Open = open,
                    Title = string.IsNullOrEmpty(m.GroupTitle) ? m.Group : m.GroupTitle,
                    Sub = OpenSmash.Launcher.UiLocale.Format("{0} parts", parts.Length) + (on == parts.Length ? "" : "  ·  " + OpenSmash.Launcher.UiLocale.Format("{0} on", on)),
                    Enabled = on == parts.Length,
                    Mixed = on > 0 && on < parts.Length,
                    Thumb = "g:" + m.Group,
                    Names = parts.Select(p => p.Name).ToArray(),
                    Meta = string.Join("   ·   ", new[] { Shared(p => !string.IsNullOrEmpty(p.Category) ? UiLocaleText(p.Category) : KindName(KindOf(p))), Shared(p => p.Author) is { Length: > 0 } by ? OpenSmash.Launcher.UiLocale.Format("By {0}", by) : "" }.Where(q => q != "")),
                    About = Shared(p => p.About),
                    Online = worst,
                    Code = parts.Any(p => p.Code == "waiting") ? "waiting" : parts.Any(p => p.Code == "built") ? "built" : "",
                });
                if (!open) continue;
                foreach (var p in parts)
                    lines.Add(DetailLine(p, string.IsNullOrEmpty(p.Part) ? p.Name : p.Part, null, child: true));
            }
            foreach (var line in lines) line.RowH = ModLineHeight(line);
            // (2026-12-20) the search text and ALL / ON / OFF / WARNINGS: a mod, a colors pick or a group stays with its parts
            // when its names hold the text and its state fits. The counts are of what the text finds.
            {
                string find = _modFind.Trim();
                var counts = new int[4];
                var kept = new List<ModLine>();
                bool keep = false;
                foreach (var line in lines)
                {
                    if (!line.Child)
                    {
                        bool found = find.Length == 0 || line.Find.Contains(find, StringComparison.OrdinalIgnoreCase);
                        bool patches = line.Names.Contains(OpenSmash.Core.LaunchPresets.CodePatchesName);   // (no mod: Play and Presets do not count it either)
                        bool warns = line.HasChips && !patches;
                        bool on = line.Enabled || line.Mixed, off = !line.Enabled || line.Mixed;
                        if (found && !patches) { counts[0]++; if (on) counts[1]++; if (off) counts[2]++; if (warns) counts[3]++; }
                        keep = found && (_modShow == "on" ? on : _modShow == "off" ? off : _modShow == "warn" ? warns : true);
                    }
                    if (keep) kept.Add(line);
                }
                _modCounts = counts;
                lines = kept;
            }
            _modLines = lines;
            if (_openDropdownKey != null && _openDropdownKey.StartsWith("modpick:")
                && !_modLines.Any(l => l.Pick && "modpick:" + l.GroupKey == _openDropdownKey))
                _openDropdownKey = null;
        }

        ModLine DetailLine(ModInfo m, string title, string thumb, bool child = false)
        {
            var meta = new List<string>();
            string kind = !string.IsNullOrEmpty(m.Category) ? UiLocaleText(m.Category) : KindName(KindOf(m));
            if (kind != "") meta.Add(kind);
            if (!string.IsNullOrEmpty(m.Author)) meta.Add(OpenSmash.Launcher.UiLocale.Format("By {0}", m.Author));
            return new ModLine
            {
                Child = child,
                Find = string.Join("\n", title, m.Name, m.Category, m.Author),
                Title = title,
                Enabled = m.Enabled,
                Thumb = thumb ?? "",
                Names = new[] { m.Name },
                Meta = string.Join("   ·   ", meta),
                About = m.About ?? "",
                Online = m.Online ?? "",
                Code = m.Code ?? "",
                Skipped = m.Skipped,
            };
        }

        // (2026-12-20) every mod is one line now (name, category and warnings side by side), so a long list fits
        static int ModLineHeight(ModLine m) => 38;
}
