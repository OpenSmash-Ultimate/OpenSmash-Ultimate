// SPDX-License-Identifier: GPL-3.0-or-later
// (0.6.0) HDR's Quickplay queue, as the launcher's HDR card shows it: tools/hdr_queue.py writes it (HDR mode, through
// tools/hdr.py set_only), this only reads the same files. The official lobby matches Quickplay by game build and lobby
// code (netplay version 2: no mods), so HDR mode plays on HDR's own code - hdr1 North America, hdr2 Europe, hdr3 South
// America, the convention of HDR's community (zigzagulouszagger) - and every other start on the lobby from before.
using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace OpenSmash.Core
{
    public static class HdrQueue
    {
        /// <summary>queue: HDR's queue (set, or set at the next HDR start); own: a private code the player chose; none: not
        /// the official lobby (a server of their own, the LAN, offline); off: `hdr.py quickplay off`</summary>
        public enum Kind { Queue, Own, None, Off }

        public static string CodeOf(string regionId) => (regionId ?? "").ToLowerInvariant() switch
        {
            "na-east" => "hdr1",
            "sa" => "hdr3",
            _ => "hdr2",
        };

        public static string LabelOf(string regionId) => (regionId ?? "").ToLowerInvariant() switch
        {
            "na-east" => "NA",
            "sa" => "SA",
            _ => "EU",
        };

        /// <summary>the region (tools/hdr_queue.py region): server_region.txt's, else Auto's last pick, else EU</summary>
        public static string Region(string root)
        {
            foreach (string name in new[] { ServerRegion.SettingFile, ServerRegion.AutoFile })
            {
                var r = ServerRegion.ById(FirstLine(Path.Combine(root, "config", name)).Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "");
                if (r != null) return r.Id;
            }
            return ServerRegion.All[0].Id;
        }

        /// <summary>the game's online_server.txt (the launcher's GameFolder.ConfigFile)</summary>
        public static string ServerFile(string root)
        {
            string folder = Path.Combine(root, "config"), inFolder = Path.Combine(folder, "online_server.txt");
            return File.Exists(Path.Combine(folder, "version.ini")) && File.Exists(inFolder) ? inFolder : Path.Combine(root, "online_server.txt");
        }

        static string FirstLine(string path)
        {
            try
            {
                if (!File.Exists(path)) return "";
                return File.ReadLines(path).Select(l => l.Trim().TrimStart('﻿')).FirstOrDefault(l => l != "" && !l.StartsWith("#")) ?? "";
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return ""; }
        }

        static string MarkPath(string root) => Path.Combine(root, "dump", "hdr", "queue.json");

        /// <summary>HDR mode's code is in online_server.txt now (tools/hdr_queue.py's dump/hdr/queue.json): a start that
        /// isn't HDR's takes it back (os_mods.py hdr-only off)</summary>
        public static bool Set(string root) => File.Exists(MarkPath(root));

        /// <summary>online_server.txt's line as the player chose it: while HDR's code is in the file (it stays there after an
        /// HDR game, until a start that isn't HDR's), the line from before it, which that start puts back</summary>
        public static string PlayersLine(string root, string line)
        {
            try
            {
                if (!File.Exists(MarkPath(root))) return line;
                using var doc = JsonDocument.Parse(File.ReadAllText(MarkPath(root)));
                if (!doc.RootElement.TryGetProperty("set", out var set) || set.GetString() != line.Trim()) return line;   // (chosen since)
                return doc.RootElement.TryGetProperty("before", out var before) && before.GetString() is { } own && own.Trim() != "" ? own.Trim() : OnlineSettings.Official;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is JsonException || e is InvalidOperationException) { return line; }
        }

        /// <summary>what HDR's Quickplay plays on (tools/hdr_queue.py state)</summary>
        public static (Kind Kind, string Code, string Region) State(string root)
        {
            string region = Region(root);
            if (FirstLine(Path.Combine(root, "dump", "hdr", "quickplay.txt")).Equals("off", StringComparison.OrdinalIgnoreCase))
                return (Kind.Off, "", region);
            string line = FirstLine(ServerFile(root));
            var words = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            try
            {
                if (File.Exists(MarkPath(root)))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(MarkPath(root)));
                    if (doc.RootElement.TryGetProperty("set", out var set) && set.GetString() == line && words.Length > 1)
                        return (Kind.Queue, words[1], region);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is JsonException || e is InvalidOperationException) { }
            if (words.Length == 0 || !OfficialLobby.Means(words[0])) return (Kind.None, "", region);
            if (words.Length > 1) return (Kind.Own, words[1], region);
            return (Kind.Queue, CodeOf(region), region);
        }

        /// <summary>the HDR card's line</summary>
        public static string CardLine(string root)
        {
            var (kind, code, region) = State(root);
            return kind switch
            {
                Kind.Queue => "Quickplay: HDR queue (" + LabelOf(region) + ", code " + code + ")",
                Kind.Own => "Quickplay: your private code " + code,
                Kind.Off => "Quickplay: off (hdr.py quickplay off)",
                _ => "Quickplay: official lobby only (Settings > Online)",
            };
        }
    }
}
