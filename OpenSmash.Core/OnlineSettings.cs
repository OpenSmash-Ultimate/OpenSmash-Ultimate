// SPDX-License-Identifier: GPL-3.0-or-later
// The Online settings' rules, the same in every launcher (WinForms, Avalonia; tools/weblauncher/launcher.py mirrors them):
// - the official lobby ("auto": the server region's official lobby) is the default: an online_server.txt that
//   is missing or has no line is made "auto" (EnsureLine). A line the player chose (offline, LAN, a private code, a server
//   of one's own) is kept as it is;
// - the official servers (the official lobby, and the private lobby: the official lobby with a code) have "Always use
//   the relay" instead of "Direct connections", which is hidden there and written "off": off, rooms and arenas
//   connect the players straight to each other where it goes; on, everything through our servers (online_rooms_relay.txt,
//   on until the player was asked (RoomsAsked: the launcher's message before the first online start, for SSBU Arena too),
//   runtime/net_relay.c; Quickplay and Ranked always do). It is the player's choice: no change of mode resets it; the official lobby has no lobby code and no server of one's
//   own: both are hidden AND reset (in the page and in launcher.ini's remembered copy), so no stale code or address can be
//   sent; the private lobby has no server of one's own (reset too);
// - leaving the official servers for a server of one's own or the LAN shows those rows again: the code and the server
//   empty, Direct connections back to the game's default ("on");
// - the server region is one of the official regions (Europe, North America East, South America): "auto" in server_region.txt (the
//   game's default: the closest) is shown as the region it picks and written only when the player picks one.
// - "Yuzu room" (the launchers' own choice, "yuzu"): a yuzu-compatible room joined through tools/yuzu_client.ps1, not
//   OpenSmash's netcode. It is never written to online_server.txt (the game would read it as a server address):
//   launcher.ini's [opensmash] online_mode remembers it, and online_server.txt keeps the game's own line. Its rows (the
//   room's address, nickname, password and format: config/yuzu_client.json, the password never saved) replace the
//   OpenSmash netplay rows, which do not apply to it.
// Keys of the values: "lobby" (auto, private, custom, host, lan, offline; yuzu in the launchers only), "code", "server",
// "direct" (on/off), "rooms_relay" (on/off), "max_ping" (off, 25 .. 200), "region", and the room's "room_server", "room_nickname", "room_password", "room_format".
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace OpenSmash.Core
{
    public static class OnlineSettings
    {
        public const string Official = "auto";
        public const string DirectDefault = "on";   // (online_direct.txt's default, runtime/net_relay.c)
        public const string RoomsRelayFile = "online_rooms_relay.txt", RoomsRelayDefault = "on";   // (runtime/net_relay.c: only "off" is direct)
        public const string YuzuRoom = "yuzu";       // (the launchers' Yuzu room choice: never in online_server.txt)
        public const string RoomModeKey = "online_mode";   // (launcher.ini [opensmash]: "yuzu" while Yuzu room is chosen)

        /// <summary>the Yuzu room's rows, in the order they show under Online mode</summary>
        public static readonly string[] RoomKeys = { "room_server", "room_nickname", "room_password", "room_format" };

        /// <summary>online_rooms_relay.txt's first line as the row's value: anything but "off" is the relay</summary>
        public static string RoomsRelay(string line) => (line ?? "").Trim().StartsWith("off", StringComparison.OrdinalIgnoreCase) ? "off" : "on";

        /// <summary>the player answered the message about direct rooms, or set the row, here or in the game: the file has a word.
        /// One that cannot be read is no answer (and the relay). Never throws.</summary>
        public static bool RoomsAsked(string relayFile)
        {
            try { return IniFile.FirstLine(relayFile) is { } line && (line.StartsWith("off", StringComparison.OrdinalIgnoreCase) || line.StartsWith("on", StringComparison.OrdinalIgnoreCase)); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return false; }
        }

        /// <summary>the lobby choices that play on an official server</summary>
        public static bool OfficialServer(string lobby) => lobby == Official || lobby == "private";

        /// <summary>a server of one's own as the game takes it: host:port, or a friend's room code (XXXXX-XXXXX,
        /// runtime/room_code.h)</summary>
        public static bool ValidServer(string host) => IsRoomCode(host) || Regex.IsMatch((host ?? "").Trim(), @"^[^\s:]+:\d{1,5}$");

        public static bool IsRoomCode(string text) => Regex.IsMatch((text ?? "").Trim(), @"^[0-7OILoil][0-9A-TV-Za-tv-z]{4}-?[0-9A-TV-Za-tv-z]{5}$");

        /// <summary>whether a row of the Online tab is shown for this lobby choice (regionOverride: an install that names its
        /// own official server has no regions)</summary>
        public static bool Shown(string key, string lobby, bool regionOverride = false) => key switch
        {
            "name" or "net_ping" or "online_delay" => lobby != "offline" && lobby != YuzuRoom,   // (nothing online to name, ping or delay: dimmed)
            "room_server" or "room_nickname" or "room_password" or "room_format" => lobby == YuzuRoom,
            "code" => lobby == "private" || lobby == "custom" || lobby == "host",
            "server" => lobby == "custom",
            "direct" => OwnRoom(lobby),
            "rooms_relay" or "max_ping" => OfficialServer(lobby),
            "region" => OfficialServer(lobby) && !regionOverride,
            _ => true,
        };

        /// <summary>whether a row of the Online tab is listed at all (Shown decides which of the listed rows are dimmed):
        /// the rows a choice does not use are left out; Your name, Show ping and Input delay stay listed (dimmed for Offline and
        /// a Yuzu room) so picking a mode never collapses the rest of the tab</summary>
        public static bool Listed(string key, string lobby, bool regionOverride = false) => key switch
        {
            "code" or "server" or "direct" or "rooms_relay" or "max_ping" or "region" or "room_server" or "room_nickname" or "room_password" or "room_format" => Shown(key, lobby, regionOverride),
            _ => true,
        };

        /// <summary>launcher.ini says Yuzu room is the Online mode. Never throws.</summary>
        public static bool RoomModeSaved(string launcherIni)
        {
            try
            {
                if (!File.Exists(launcherIni)) return false;
                bool inSection = false;
                foreach (string raw in File.ReadAllLines(launcherIni))
                {
                    string line = raw.Trim();
                    if (line.StartsWith("[")) { inSection = line.TrimEnd().Equals("[opensmash]", StringComparison.OrdinalIgnoreCase); continue; }
                    int eq = line.IndexOf('=');
                    if (inSection && eq > 0 && line.Substring(0, eq).Trim().Equals(RoomModeKey, StringComparison.OrdinalIgnoreCase))
                        return line.Substring(eq + 1).Trim().Equals(YuzuRoom, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            return false;
        }

        /// <summary>launcher.ini's [opensmash] online_mode: "yuzu" written when Yuzu room is chosen, the line taken out when
        /// another mode is (nothing written when it already says so; every other line kept as it is)</summary>
        public static void SaveRoomMode(string launcherIni, bool on)
        {
            string text = File.Exists(launcherIni) ? File.ReadAllText(launcherIni) : "";
            string nl = text.Contains("\r\n") ? "\r\n" : "\n";
            var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
            if (lines.Count > 0 && lines[^1] == "") lines.RemoveAt(lines.Count - 1);
            int section = -1, at = -1;
            bool inSection = false;
            for (int i = 0; i < lines.Count; i++)
            {
                string line = lines[i].Trim();
                if (line.StartsWith("[")) { inSection = line.Equals("[opensmash]", StringComparison.OrdinalIgnoreCase); if (inSection) section = i; continue; }
                int eq = line.IndexOf('=');
                if (inSection && eq > 0 && line.Substring(0, eq).Trim().Equals(RoomModeKey, StringComparison.OrdinalIgnoreCase)) { at = i; break; }
            }
            string row = RoomModeKey + " = " + YuzuRoom;
            if (on)
            {
                if (at >= 0 && lines[at].Trim() == row) return;
                if (at >= 0) lines[at] = row;
                else if (section >= 0) lines.Insert(section + 1, row);
                else
                {
                    if (lines.Count > 0 && lines[^1].Trim() != "") lines.Add("");
                    lines.Add("[opensmash]");
                    lines.Add(row);
                }
            }
            else
            {
                if (at < 0) return;
                lines.RemoveAt(at);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(launcherIni)));
            File.WriteAllText(launcherIni, string.Join(nl, lines) + (lines.Count > 0 ? nl : ""));
        }

        /// <summary>the choices with no official server: direct connections apply</summary>
        public static bool OwnRoom(string lobby) => lobby == "custom" || lobby == "lan" || lobby == "host";

        static bool Set(IDictionary<string, string> v, string key, string value, ICollection<string> changed)
        {
            if (v.TryGetValue(key, out var old) && old == value) return false;
            v[key] = value;
            if (!changed.Contains(key)) changed.Add(key);
            return true;
        }

        /// <summary>what the lobby choice makes unused, reset (see above); the keys that changed (to be written)</summary>
        public static List<string> Normalize(IDictionary<string, string> v)
        {
            var changed = new List<string>();
            string lobby = v.TryGetValue("lobby", out var l) ? l : Official;
            if (lobby == Official) Set(v, "code", "", changed);
            if (OfficialServer(lobby))
            {
                Set(v, "server", "", changed);
                Set(v, "direct", "off", changed);
            }
            return changed;
        }

        /// <summary>a new lobby choice: the value set and what it makes unused reset; leaving the official servers for a
        /// server of one's own or the LAN brings Direct connections back to its default. The keys that changed.</summary>
        public static List<string> Choose(IDictionary<string, string> v, string lobby, string before = null)
        {
            before ??= v.TryGetValue("lobby", out var l) ? l : Official;   // (the choice the page showed before, when the caller knows it)
            var changed = new List<string>();
            Set(v, "lobby", lobby, changed);
            if (!changed.Contains("lobby")) changed.Add("lobby");
            foreach (var k in Normalize(v)) if (!changed.Contains(k)) changed.Add(k);
            // (another lobby's code is not the hosted room's name: joiners with none would not see the room)
            if (lobby == "host" && before != "host") Set(v, "code", "", changed);
            if (OfficialServer(before) && !OfficialServer(lobby) && lobby != "offline") Set(v, "direct", DirectDefault, changed);
            return changed;
        }

        /// <summary>null when the choice can be written for the game; else what is missing ("code": a private lobby needs a
        /// code; "server": a server of one's own needs host:port)</summary>
        public static string Missing(string lobby, string code, string host)
        {
            if (lobby == "private" && string.IsNullOrWhiteSpace(code)) return "code";
            if (lobby == "custom" && !ValidServer(host)) return "server";
            return null;
        }

        /// <summary>the region the row shows: a region's id as saved, else (auto, nothing, an unknown word) the region Auto
        /// plays on (its last pick, else the first: Europe)</summary>
        public static string RegionShown(string root)
        {
            string saved = ServerRegion.Setting(root);
            if (saved != ServerRegion.Auto) return saved;
            return ServerRegion.AutoPick(root).Region?.Id ?? ServerRegion.All[0].Id;
        }

        /// <summary>the official lobby when online_server.txt is missing or has no line (comments kept); true when written.
        /// Never throws.</summary>
        public static bool EnsureLine(string serverFile)
        {
            try
            {
                var lines = File.Exists(serverFile) ? File.ReadAllLines(serverFile).ToList() : new List<string>();
                if (lines.Any(x => x.Trim() != "" && !x.TrimStart().StartsWith("#"))) return false;
                lines.Add(Official);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(serverFile)));
                File.WriteAllLines(serverFile, lines);
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is NotSupportedException) { return false; }
        }
    }
}
