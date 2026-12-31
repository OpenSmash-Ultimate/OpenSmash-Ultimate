using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace OpenSmash.Core
{
    // The list of add-on content (DLC) the game reads, and what tools/nca.py says when it adds to it. Used by both launchers'
    // Settings > DLC page: LauncherForm.Dlc.cs (which tells how it works) and OpenSmash.Avalonia/MainWindow.Dlc.cs.
    public static class DlcList
    {
        public const string App = "01006A800016E000";
        public static readonly string[] Extensions = { ".nsp", ".xci", ".nsz", ".nca" };

        public sealed class Entry
        {
            public int Index, Version = -1;
            public string TitleId = "";
        }

        public static string File(string repo) => Path.Combine(repo, "dump", "modules", "aoc.cfg");

        // The entries of an aoc.cfg (the runtime takes a line's first number; anything else on it is for people).
        public static List<Entry> Parse(IEnumerable<string> lines)
        {
            var list = new Dictionary<int, Entry>();
            foreach (string raw in lines)
            {
                string[] w = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (w.Length == 0 || w[0].StartsWith("#") || !int.TryParse(w[0], out int index) || index <= 0) continue;
                var e = new Entry { Index = index };
                if (w.Length > 1 && Regex.IsMatch(w[1], "^[0-9A-Fa-f]{16}$")) e.TitleId = w[1].ToUpperInvariant();
                if (w.Length > 2 && w[2].StartsWith("v") && int.TryParse(w[2].Substring(1), out int v)) e.Version = v;
                list[index] = e;
            }
            return list.Values.OrderBy(e => e.Index).ToList();
        }

        public static List<Entry> Read(string path)
        {
            try { return System.IO.File.Exists(path) ? Parse(System.IO.File.ReadAllLines(path)) : new List<Entry>(); }
            catch (IOException) { return new List<Entry>(); }
            catch (UnauthorizedAccessException) { return new List<Entry>(); }
        }

        // "1-12, 15, 20-22": the indices, runs of consecutive ones as a-b.
        public static string Ranges(IEnumerable<int> indices)
        {
            var all = indices.Distinct().OrderBy(i => i).ToList();
            var parts = new List<string>();
            for (int i = 0; i < all.Count;)
            {
                int j = i;
                while (j + 1 < all.Count && all[j + 1] == all[j] + 1) j++;
                parts.Add(j > i ? $"{all[i]}-{all[j]}" : $"{all[i]}");
                i = j + 1;
            }
            return string.Join(", ", parts);
        }

        // The keys folder the install used (dump\build_folders.txt, "keys=<folder>"), when it still holds prod.keys; else null.
        public static string? SavedKeys(string repo)
        {
            try
            {
                string saved = Path.Combine(repo, "dump", "build_folders.txt");
                if (!System.IO.File.Exists(saved)) return null;
                foreach (string line in System.IO.File.ReadAllLines(saved))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0 || line.Substring(0, eq).Trim() != "keys") continue;
                    string dir = Environment.ExpandEnvironmentVariables(line.Substring(eq + 1).Trim());
                    return HasKeys(dir) ? dir : null;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
            return null;
        }

        public static bool HasKeys(string? dir)
        {
            try { return !string.IsNullOrEmpty(dir) && System.IO.File.Exists(Path.Combine(dir, "prod.keys")); }
            catch (ArgumentException) { return false; }
        }

        // What tools/nca.py aoc-cfg --merge said: (found in the files, now in the list, new), or null when it said neither.
        public static (int Found, int Total, int New)? Result(string output)
        {
            var m = Regex.Match(output, @"found (\d+) add-on contents; wrote .*: (\d+) add-on contents \((\d+) new\)");
            if (m.Success) return (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value));
            if (output.Contains("no add-on content (DLC) of")) return (0, -1, 0);
            return null;
        }
    }
}
