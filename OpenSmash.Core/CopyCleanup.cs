// SPDX-License-Identifier: GPL-3.0-or-later
// The 14 GB copy of the game's data that a set-up of 0.6.3 or older made, given back with "Save disk space" on: tools/free_copy.py does
// it, the launcher starts it when nothing else runs (OpenSmash.Avalonia MainWindow.UpdateBuild.cs FreeTheCopy), and this says what came of
// it: how much was freed and which file must stay now, or in one sentence why the copy stays (dump/free_copy.json).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenSmash.Core
{
    public static class CopyCleanup
    {
        public const string Tool = "free_copy.py", StateFile = "free_copy.json", ToldFile = "free_copy_told.txt";

        /// <summary>State: "done", "kept", "later", "nothing", or "" (no answer). Why: a word of Reasons. Detail: a file, a folder or a reason</summary>
        public sealed record Answer(string State, string Why, string Detail, long Freed, string File);
        static readonly Answer None = new("", "", "", 0, "");

        /// <summary>build_game.py decrypt_once's names (tools/free_copy.py COPY), and one cut short</summary>
        static readonly Regex Name = new(@"^(base|update)-01006a800016e[08]00\.nca(\.partial)?$", RegexOptions.CultureInvariant);

        static bool On => (Environment.GetEnvironmentVariable("OPENSMASH_FREE_COPY") ?? "").Trim() != "0";

        static string Dump(string root, string file) => Path.Combine(root, "dump", file);

        /// <summary>whether a copy (whole: a cut short one is not counted) is in dump/modules</summary>
        public static bool HasCopy(string root, bool whole = true)
        {
            try { return Directory.EnumerateFiles(Dump(root, "modules")).Select(Path.GetFileName).Any(n => Name.IsMatch(n) && !(whole && n.EndsWith(".partial", StringComparison.Ordinal))); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }

        /// <summary>whether the tool has something to do here; it looks at everything else itself</summary>
        public static bool Wanted(string root) =>
            On && DiskSpace.Saving(root) && File.Exists(Path.Combine(root, "tools", Tool)) && (HasCopy(root, whole: false) || Read(root).State == "deleting");

        /// <summary>one line of the tool, or its file</summary>
        public static Answer Parse(string json)
        {
            try
            {
                using var d = JsonDocument.Parse(json);
                string Text(string key) => d.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "";
                return new(Text("state"), Text("why"), Text("detail"), d.RootElement.TryGetProperty("freed", out var n) && n.TryGetInt64(out long freed) ? freed : 0, Text("file"));
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { return None; }
        }

        public static Answer Read(string root)
        {
            try { return Parse(File.ReadAllText(Dump(root, StateFile))); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return None; }
        }

        public const string DoneTitle = "Disk space freed";
        public const string Done = "{0:0.0} GB of disk space are free again. The game reads its data from your own game file now, and needs it to start. Do not delete, move or rename it:";
        public const string DoneAlone = "{0:0.0} GB of disk space are free again.";
        public const string Waits = "This install still has a 14 GB copy of the game data. OpenSmash removes it by itself while the launcher is open and no game runs: do not delete it by hand. Your own game files must stay where they are.";
        public const string TurnOn = "This install has a 14 GB copy of the game data. With this on, OpenSmash removes it and reads your own game files instead: they must stay where they are.";
        public const string Stays = "The 14 GB copy of the game data stays:";
        /// <summary>why the copy stays, by the tool's word; {0}: the file or folder</summary>
        public static readonly IReadOnlyDictionary<string, string> Reasons = new Dictionary<string, string>
        {
            ["no_file"] = "your game file (.xci or .nsp) was not found in this folder: {0}",
            ["keys"] = "your keys (prod.keys) were not found in this folder: {0}",
            ["compressed"] = "your game file is compressed, and the game can only read an .xci or .nsp directly: {0}",
            ["cut"] = "your game file is incomplete: {0}",
            ["drive"] = "your game file is not on a drive inside this computer: {0}",
            ["emulator"] = "your game file is in an emulator's folder: {0}",
            ["name"] = "the name of your game file is too long: {0}",
            ["different"] = "your game file does not hold the same data as the copy: {0}",
            ["start"] = "the game did not start with your own game file in a test.",
            ["arena_old"] = "SSBU Arena still needs it. Update SSBU Arena.",
            ["arena"] = "SSBU Arena needs it and could not be switched to your game file.",
            ["other"] = "something in OpenSmash's dump folder is not as OpenSmash made it.",
        };

        /// <summary>what the switch's row says in an install with a copy; "" without one. t: the player's language</summary>
        public static string About(string root, Func<string, string> t)
        {
            if (!On || !HasCopy(root)) return "";
            if (!DiskSpace.Saving(root)) return t(TurnOn);
            var last = Read(root);
            return last.State == "kept" && Reasons.TryGetValue(last.Why, out string why) ? t(Stays) + " " + t(why).Replace("{0}", last.Detail) : t(Waits);
        }

        /// <summary>what is said once, when the copy is gone; "" when there is nothing to say, or it was said</summary>
        public static string TellNow(string root, Func<string, string> t)
        {
            var last = Read(root);
            string told = Dump(root, ToldFile), now = last.Freed + "\t" + last.File;
            if (last.State != "done" || last.Freed <= 0) return "";
            try
            {
                if (File.Exists(told) && File.ReadAllText(told) == now) return "";
                File.WriteAllText(told, now);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }   // (else at every start)
            double gb = last.Freed / 1e9;
            return last.File == "" ? string.Format(System.Globalization.CultureInfo.CurrentCulture, t(DoneAlone), gb)
                : string.Format(System.Globalization.CultureInfo.CurrentCulture, t(Done), gb) + "\n" + last.File;
        }
    }
}
