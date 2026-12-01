// SPDX-License-Identifier: GPL-3.0-or-later
// The latency limit ("Max ping"): config/latency_limit.txt, as the game reads and writes it (runtime/net_latency.h,
// which says what it means). One line: "off" (the default), "<ms> strict [<step> <seconds>]", or "<ms> flexible
// [<step> [<seconds>]]"; blank lines and # comments around it are the player's, and kept.
// Here the limit is "off" or the milliseconds as text, the mode "flexible" or "strict"; the step and the seconds are
// the file's own (changed by hand) and are kept.
using System;
using System.Globalization;
using System.IO;

namespace OpenSmash.Core
{
    public static class LatencyLimit
    {
        public const string SettingFile = "latency_limit.txt";
        public const string Off = "off", Flexible = "flexible", Strict = "strict";
        public const int Min = 20, Max = 200, Step = 10;
        const int Positions = (Max - Min) / Step + 1;   // (the slider's places after Off)

        public static (string Limit, string Mode, int Widen, int Seconds) Parse(string line)
        {
            var word = (line ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            int Number(int i, int fallback, int lo, int hi) =>
                word.Length > i && int.TryParse(word[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? Math.Clamp(n, lo, hi) : fallback;
            string limit = Normalize(word.Length > 0 ? word[0] : "");
            string mode = limit != Off && word.Length > 1 && word[1] == Strict ? Strict : Flexible;
            return (limit, mode, Number(2, 30, 5, 200), Number(3, 60, 15, 600));
        }

        public static string Line(string limit, string mode, int widen, int seconds)
        {
            limit = Normalize(limit);
            if (limit == Off) return Off;
            if (mode == Strict && widen == 30 && seconds == 60) return limit + " " + Strict;
            return string.Create(CultureInfo.InvariantCulture, $"{limit} {(mode == Strict ? Strict : Flexible)} {widen} {seconds}");
        }

        /// <summary>what a player typed ("60", "60 ms", "off", nothing): "off" or the milliseconds, within Min..Max</summary>
        public static string Normalize(string typed)
        {
            string t = (typed ?? "").Trim().ToLowerInvariant();
            if (t.EndsWith("ms")) t = t[..^2].Trim();
            if (!int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ms) || ms <= 0) return Off;
            return Math.Clamp(ms, Min, Max).ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>the slider's value at a place along it (0 Off .. 1 Max), in steps of Step</summary>
        public static string At(float fraction) => Place((int)Math.Round(Math.Clamp(fraction, 0f, 1f) * Positions));

        public static float Fraction(string limit) => PlaceOf(limit) / (float)Positions;

        /// <summary>a step down (dir under 0) or up from limit, ending at Off and at Max</summary>
        public static string Next(string limit, int dir) => Place(Math.Clamp(PlaceOf(limit) + Math.Sign(dir), 0, Positions));

        static string Place(int i) => i <= 0 ? Off : (Min + (i - 1) * Step).ToString(CultureInfo.InvariantCulture);

        static int PlaceOf(string limit)
        {
            string l = Normalize(limit);
            return l == Off ? 0 : (int.Parse(l, CultureInfo.InvariantCulture) - Min + Step / 2) / Step + 1;
        }

        static string PathOf(string root) => Path.Combine(root, "config", SettingFile);

        // the setting's line, as the game finds it (runtime/hle_settings.c): -1 none
        static int LineAt(string[] lines) => Array.FindIndex(lines, l => l.Trim().Length > 0 && !l.TrimStart().StartsWith('#'));

        public static (string Limit, string Mode, int Widen, int Seconds) Read(string root)
        {
            try
            {
                var lines = File.Exists(PathOf(root)) ? File.ReadAllLines(PathOf(root)) : Array.Empty<string>();
                int i = LineAt(lines);
                return Parse(i < 0 ? "" : lines[i]);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return Parse(""); }
        }

        public static void Write(string root, string limit, string mode)
        {
            var kept = Read(root);
            Directory.CreateDirectory(Path.Combine(root, "config"));
            var lines = File.Exists(PathOf(root)) ? File.ReadAllLines(PathOf(root)) : Array.Empty<string>();
            int i = LineAt(lines);
            if (i < 0) { i = lines.Length; Array.Resize(ref lines, i + 1); }
            lines[i] = Line(limit, mode, kept.Widen, kept.Seconds);
            File.WriteAllText(PathOf(root), string.Join("\n", lines) + "\n");
        }
    }
}
