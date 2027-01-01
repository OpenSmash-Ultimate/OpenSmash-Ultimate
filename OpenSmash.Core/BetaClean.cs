// SPDX-License-Identifier: GPL-3.0-or-later
// What a pre-release takes out of its logs before they are sent (BetaReport.cs), on top of SetupReport.Scrub (the player's folders,
// user and PC names, tickets, keys, e-mail and internet addresses) and BetaPaths (what is left of a folder's path, game files' names). play.log also names players: names, tags and room codes are free
// text, which no pattern finds. So the lines that can hold one are known by their form, and it works the other way round:
//  - a line of the online parts ([net], [online], [discord] ..., [rb] link) is kept only when it has a form listed here, with the
//    values in it that are free text hidden; any other becomes "[net] <hidden>". A line added to the game later is hidden, not sent.
//  - in the other parts the few lines with such a value have a rule of their own; a part not known at all is hidden whole.
//  - every name seen that way, and this player's own, is hidden in the whole log too (whatever line repeats it).
// tests/core: planted names in every such line; tests/test_beta_log_lines.py holds the runtime's sources against these lists.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenSmash.Core
{
    public static class BetaClean
    {
        const int MaxLine = 4000;
        const RegexOptions O = RegexOptions.CultureInvariant;
        static readonly TimeSpan T = TimeSpan.FromSeconds(2);

        /// <summary>the parts of the log whose lines are kept only in a form listed in Forms</summary>
        public static readonly string[] Closed = { "net", "online", "nex", "discord", "yuzu", "results", "swkbd", "keyboard", "mii", "guest", "share", "friends" };
        /// <summary>the game's other parts: kept, with Values' rules</summary>
        public static readonly string[] Open =
        {
            "rb", "gfx", "vulkan", "input", "display", "draw", "mods", "registry", "fight", "warm", "boot", "audio", "status", "news", "fs", "skyline", "kernel",
            "hitch", "settings", "zstd", "nvdec", "seq", "seq2", "fighter", "watchdog", "profile", "movie", "mem", "config", "stats", "nvdrv", "mastery", "gpu",
            "aspect", "mod", "menu", "rb-io", "gputime", "pl", "ipc", "frame rate", "bench", "ro", "gpu times", "framing", "find", "css", "album", "vic", "test",
            "ring", "plugins", "paramconfig", "overlay", "latency", "hunt", "host1x", "probe", "panes", "opus", "n12", "motion", "loop", "kept", "hid", "game", "cs",
            "clock", "capture", "vi", "shader", "rtld", "present", "icache", "hudcalls", "fiber", "env", "debug", "d3d debug", "camwide", "camtrace", "camobj", "aoc",
            "d3d11", "timing", "perf", "NRO hook", "host", "web", "live", "null page", "walk", "swap", "add", "select", "announcer", "modfile",
        };
        // (the mods' own loaders, by the start of their tag; another plugin's lines are hidden)
        static readonly string[] OpenStarts = { "arcropolis", "smashline", "skyline" };

        // A form: the line after its tag, whole. A group named n.. is a player's name, c.. a room or lobby code or an arena's number, a.. an
        // address or a host's name, t.. other text: each is hidden, and a name is looked for in the rest of the log.
        static readonly (string Tag, string[] Forms)[] Table =
        {
            ("net", new[]
            {
                // said with fixed words and numbers alone (addresses are hidden after, everywhere)
                @"(online step|online input delay|penalty|penalty test|penalty evaluator \([^)]*\)|rollback|rollback's Online match[^:]*|server region|nifm|STUN|UPnP|port mapping): .*",
                @"rollback's Online match over: .*", @"(ldn: )?rooms list(: up to| hook)? .*", @"ldn: (state|disconnected|no room list|scan found|cannot join \((not a station|network not seen)\)|test rooms: \d+).*",
                @"(socket|bind|connect|listen|close|sendto|recvfrom|poll|fcntl|getsockopt|setsockopt|getsockname|getpeername)\(.*",
                @"(error result|pia job failed|a load|direct connections off|direct paths stay off|no lobby ticket|your router|macOS keeps|  \(and) .*", @"a load: .*",
                @"\S+( \S+)?: the router forwards outside UDP port .*", @"a Discord join for another lobby was ignored .*",
                @"lan: (cannot listen|no room on this network|\d+ rooms? on this network).*", @"match: (cancelled|no opponent found in time)",
                @"hosting the relay on UDP port \d+, room (?<c>.*)", @"rooms of lobby code (?<c>.*): \d+ \(\d+ this game can join\)", @"match: searching for an opponent \(lobby code (?<c>.*)\)",
                @"lobby server set by hand( in online_server\.txt)?: (?<a>.*?) \((SSBU_OFFICIAL_LOBBY|not the official lobby).*", @"the lobby (?<a>.*) has not answered in \d+ s .*", @"lost the relay (?<a>.*); reconnecting",
                @"joined the lobby on (?<a>.*) as 10\.13\.\d+\.\d+ \(lobby code (?<c>.*)\)(, protocol 3)?", @"joined room (?<c>.*) on (?<a>.*) as 10\.13\.\d+\.\d+ \(\d+ players\)",
                @"room code for friends( \(through STUN\))?: (?<c>.*)", @"joining from Discord: lobby (?<a>.*), (the room of|Battle Arena) (?<n>.*)",
                @"online as (?<n>.*) \(change it in the settings: Esc\)", @"ping badge: \d+ players? \((?<n>.*): -?\d+ ms[a-z ,]{0,40}, quality -?\d+\)", @"the relay refused: (?<t>.*)",
                @"ldn: (?<n>.*) left the network", @"ldn: (?<n>.*) joined as node \d+", @"ldn: network created by (?<n>.*) \(\d+ players at most\)", @"ldn: joining (?<n>.*)'s network: (joined|refused|no answer)",
                @"relay: (?<n>.*) left room (?<c>.*)", @"relay: (?<n>.*) joined room (?<c>.*) as 10\.13\.\d+\.\d+", @"relay: refused (?<n>.*) in room (?<c>.*): (?<t>.*)",
                @"match: matched with (?<n>.*): (this game hosts \(Local Wireless > Create Room\)|this game joins their room \(Local Wireless > Rooms List: theirs comes first\))", @"match: (?<n>.*)'s room is open",
                @"match: the other player cancelled or left: (?<n>.*)",
                @"lan: room (?<c>.*) not announced on this network \(.*", @"lan: announcing room (?<c>.*) on this network \(UDP port \d+(, to 127\.0\.0\.1 only)?\)",
                @"lan: heard (?<n>.*)'s room (?<c>.*) \(\d+ players\) at (?<a>\S+)", @"lan: found (?<n>.*)'s room (?<c>.*) on this network at (?<a>\S+); joining",
                // the paths to the other players (net_relay.c note)
                @"(?<n>.*)'s hellos come from (?<a>\S+), not the address the lobby saw \(its router changes ports\): answering there", @"(?<n>.*)'s router hands out ports in turn: trying its next ones too",
                @"(?<n>.*): introduced, at (?<a>\S+)( \(or on this network\))?( \(its router hands out ports in turn: its next ones too\))?; punching through", @"direct path to (?<n>.*) went quiet; using the relay",
                @"no direct path to (?<n>.*): (both routers change ports \(symmetric NAT\).*|your router changes ports \(symmetric NAT, outside port \d+ for the lobby, \d+ for another\).*|a router or firewall blocks it" +
                    @"|(?<n2>.*)'s router changes ports \(symmetric NAT\) and yours lets in only what it sent to: UPnP or NAT-PMP on in (?<n3>.*)'s router lets it through); through the lobby's relay \(you -> the lobby -> (?<n4>.*): a longer ping\)", @"\(\d+ hellos to (?<n>.*)'s guessed ports\)",
                @"peer (?<n>.*): (direct -?\d+ ms|relayed( \([a-z ]+\))?); in \d+ direct \+ \d+ relayed, out \d+ direct \+ \d+ relayed, \d+ dropped",
                @"(?<n>.*): the direct path opened \(mid-match\): off the relay", @"(?<n>.*): direct, via [^:]{1,40} (?<a>\S+) \(-?\d+ ms\)",
            }),
            ("online", new[]
            {
                @"NEX login to (?<a>.*):\d+", @"(stream \d+|mods|Elite Smash)( to port \d+)?: .*", @"(Elite Smash is off|the game server is in the game).*", @"(NEX|Pia) resolves ""(?<a>.*)""( -> the online server)?",
                @"NEX server address left as the game's: no room for ""(?<a>.*)""",
            }),
            ("nex", new[] { @"Quickplay: \d+ far gathering\(s\) .*" }),
            ("discord", new[] { @"connection: status -?\d+, error -?\d+ \(-?\d+\)", @"connected( as (?<n>.*))?", @"(no application id|no discord_partner_sdk\.dll|discord_partner_sdk\.dll did not load|signing in|the SDK has no|a join that is not ours).*", @"Rich Presence not shown.*" }),
            ("yuzu", new[] { @"game UDP wire profile=(yuzu|eden) .*", @"this client build currently requires Windows" }),
            ("results", new[] { @"match played \((?<t>.*)\)( with the account's ticket)?: the lobby answered HTTP \d+(?<t2>.*)", @"a match not sent: the (game plays on no official lobby|official lobby's name) \((?<a>.*)\).*" }),
            ("swkbd", new[] { @"""(?<t>.*)"" \(\d+ to \d+ characters\): (typed on the on-screen keyboard|cancelled|[a-z' -]{1,60})", @"answered with SSBU_SWKBD's text \(\d+ bytes\)" }),
            ("keyboard", Array.Empty<string>()), ("guest", Array.Empty<string>()),
            // (a mod another player has: who picked it, and the questions, name players: hidden. runtime/hle_mod_share.c)
            ("share", new[]
            {
                @"\d+ mods? to compare with the room's players", @"answered: (yes|no)", @"the room closed: its player starts the game again with the mod", @"off here: in the public lobby .*",
                @"room of -?\d+, fight \d+, \d+ picked here, \d+ messages heard, download \d+", @"picked: (?<t>.*)", @"(?<t>.*) is ready to send: \d+ files, \d+ bytes",
                @"(?<t>.*) is here: \d+ bytes in [\d.]+ s", @"(?<t>.*): (what came is not what was sent|not the mod that was picked)",
            }),
            ("friends", new[] { @"in-game (invite|join request) from (?<n>.*): (accepted|declined)" }),
            ("mii", new[] { @"\d+ of your Miis, from .*" }),
            // [rb] link: the rollback's own connection (the rest of [rb] is open)
            ("rb link", new[]
            {
                @"UPnP: .*", @"through the netplay relay \(virtual port .*", @"player \d+('s messages come from \S+, not \S+ \(.*| found at \S+( \(the host\))?)", @"a joining game at \S+ is player \d+",
                @"(the room's players by address|an Online match's players): .*", @"UDP port \d+, (player 2 at|the host \(player 1\) at) (?<a>.*)", @"the other game's address ""(?<a>.*)"" is not one \(error \d+\)",
            }),
        };
        static readonly Dictionary<string, Regex[]> Forms = Table.ToDictionary(t => t.Tag, t => t.Forms.Select(f => new Regex("^(?:" + f + ")$", O, T)).ToArray());

        // the open parts' lines with such a value in them
        static readonly (string Tag, Regex Form)[] Values =
        {
            ("rb", new Regex(@"^name tags: .*tag ""(?<n>.*)""", O, T)),
            ("menu", new Regex(@"^keyboard \(test\): typed ""(?<t>.*)""", O, T)),
            ("input", new Regex(@", serial (?<t>[^,)]*)", O, T)), ("input", new Regex(@", path (?<t>[^,)]*)", O, T)),
            ("input", new Regex(@"^(?:Switch 2 controller|Switch 2 trace:) (?<t>[0-9A-F]{12})\b", O, T)), ("input", new Regex(@"^.{1,60}? (?<t>\S{8,14}) (?:connected over Bluetooth|disconnected$)", O, T)),
            // a setting written: the online ones' values (a name, a code, a server) and those of the one-line files
            ("settings", new Regex(@"^(?=.*(?:online|net|name|account|discord|lobby|room))(?:[^:]|:(?! )){1,400}: (?:\[[^\]]{0,60}\] )?(?:[\w.]{1,60} = )?(?<t>.*)$", O | RegexOptions.IgnoreCase, T)),
        };

        static readonly Regex TagRx = new Regex(@"^\[([^\]\r\n]{1,60})\] ?", O, T);

        /// <summary>a log of a pre-release, ready to send. root: the install; own: this player's names (the online name, the account's)</summary>
        public static string Log(string text, string root, IEnumerable<string> own = null)
        {
            try { return Log(text, root, own, true); } catch (Exception e) when (e is not OutOfMemoryException) { return BetaPaths.Dropped; }
        }

        static string Hide(string t, IEnumerable<string> names)
        {
            foreach (string n in names.OrderByDescending(n => n.Length))
                t = Regex.Replace(t, @"(?<![\p{L}\p{N}])" + Regex.Escape(n) + @"(?![\p{L}\p{N}])", "<name>", RegexOptions.IgnoreCase | O, T);
            return t;
        }

        /// <summary>a short text of a report's fields: this player's names, then addresses, folders and keys</summary>
        public static string Text(string t, string root, IEnumerable<string> own)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (string n in own ?? Array.Empty<string>()) Learn(names, n);
            try { return Clean(Hide(t ?? "", names), root); } catch (Exception e) when (e is not OutOfMemoryException) { return BetaPaths.Hidden; }
        }

        static string Log(string text, string root, IEnumerable<string> own, bool game)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (string n in own ?? Array.Empty<string>()) Learn(names, n);
            var b = new StringBuilder(text?.Length ?? 0);
            foreach (string raw in (text ?? "").Replace("\r\n", "\n").Split('\n'))
                {
                string l = raw.Length > MaxLine ? raw.Substring(0, MaxLine) + " <cut>" : raw;
                b.Append(game ? Line(l, names) : l).Append('\n');
            }
            string t = b.ToString(0, Math.Max(0, b.Length - 1));
            return Clean(Hide(t, names), root);
        }

        // the setup's lines with the player's own words: the online name, and the folders of the game, the keys and the firmware (a
        // folder's name can be anybody's; whose drive it is on is kept)
        static readonly Regex OnlineName = new Regex(@"^\s*online name: (?<n>.+)$", O, T), OwnFolder = new Regex(@"^(\s*(?:game|keys|firmware|update|dlc|game files|from|mods): ?""?(?:[A-Za-z]:)?[\\/])(?<t>.+)$", O | RegexOptions.IgnoreCase, T),
            Quoted = new Regex(@"(-(?:Game|Keys|Firmware|OnlineName|Dlc|Update) )(?:'(?:[^']|'')*'|""[^""]*"")", O | RegexOptions.IgnoreCase, T);

        /// <summary>an install's or an update's logs, ready to send</summary>
        public static string Install(string text, string root, IEnumerable<string> own = null)
        {
            var names = (own ?? Array.Empty<string>()).ToList();
            var b = new StringBuilder(text?.Length ?? 0);
            foreach (string raw in (text ?? "").Replace("\r\n", "\n").Split('\n'))
            {
                string l = raw.Length > MaxLine ? raw.Substring(0, MaxLine) + " <cut>" : raw;
                try
                {
                    var m = OnlineName.Match(l);
                    if (m.Success) { names.Add(m.Groups["n"].Value); l = l.Substring(0, m.Groups["n"].Index) + "<name>"; }
                    else if ((m = OwnFolder.Match(l)).Success && (root == null || l.IndexOf(root, StringComparison.OrdinalIgnoreCase) < 0)) l = m.Groups[1].Value + "<folder>";
                    l = Quoted.Replace(l, "$1<hidden>");
                }
                catch (RegexMatchTimeoutException) { l = "<hidden>"; }
                b.Append(l).Append('\n');
            }
            try { return Log(b.ToString(0, Math.Max(0, b.Length - 1)), root, names, false); } catch (Exception e) when (e is not OutOfMemoryException) { return BetaPaths.Dropped; }
        }

        static void Learn(HashSet<string> names, string n) { n = (n ?? "").Trim(); if (n.Length >= 3 && n != "<name>") names.Add(n); }

        static string Line(string line, HashSet<string> names)
        {
            var m = TagRx.Match(line);
            if (!m.Success) return line;
            string tag = m.Groups[1].Value, head = m.Value, rest = line.Substring(m.Length);
            try
            {
                if (tag == "rb" && rest.StartsWith("link: ", StringComparison.Ordinal)) { tag = "rb link"; head += "link: "; rest = rest.Substring(6); }
                if (Forms.TryGetValue(tag, out var forms))
                {
                    foreach (var f in forms) { var x = f.Match(rest); if (x.Success) return head + Hide(rest, x, names); }
                    return head + "<hidden>";
                }
                if (Array.IndexOf(Open, tag) < 0 && !OpenStarts.Any(s => tag.StartsWith(s, StringComparison.OrdinalIgnoreCase))) return "[<hidden>]";
                foreach (var v in Values) if (v.Tag == tag) { var x = v.Form.Match(rest); if (x.Success) rest = Hide(rest, x, names); }
                return head + rest;
            }
            catch (RegexMatchTimeoutException) { return head + "<hidden>"; }
        }

        static string Hide(string s, Match x, HashSet<string> names)
        {
            var hidden = new List<(int At, int Length, string To)>();
            foreach (Group g in x.Groups)
            {
                if (!g.Success || g.Length == 0 || g.Name.Length == 0 || !char.IsLetter(g.Name[0])) continue;
                string to = g.Name[0] switch { 'n' => "<name>", 'c' => "<code>", 'a' => "<address>", _ => "<text>" };
                hidden.Add((g.Index, g.Length, to));
                if (g.Name[0] == 'n') Learn(names, g.Value);
            }
            foreach (var h in hidden.OrderByDescending(h => h.At)) s = s.Substring(0, h.At) + h.To + s.Substring(h.At + h.Length);
            return s;
        }

        /// <summary>any text of a pre-release's data: SetupReport.Scrub, and every form of an internet address, but not a program's or a
        /// driver's version (which CrashReport.Clean alone would take for one); then the player's folders and game files (BetaPaths).
        /// It throws when a search takes too long: the callers then send no text, and the numbers all the same.</summary>
        public static string Clean(string t, string root)
        {
            if (string.IsNullOrEmpty(t)) return t ?? "";
            const char Dot = '\uE000';   // (a version's dots while Scrub looks for addresses)
            t = Addresses(t.Replace(Dot.ToString(), ""));
            t = Quad.Replace(t, m => m.Value.Replace('.', Dot));
            return BetaPaths.Hide(SetupReport.Scrub(t, root, true).Replace(Dot, '.'));
        }

        // ---- internet addresses: the same rules as the server's (beta-send schema.ts), held to the same examples
        static readonly Regex Mac = new Regex(@"(?<![0-9A-Za-z])[0-9a-f]{2}([:-])[0-9a-f]{2}(?:\1[0-9a-f]{2}){4}(?![0-9A-Za-z:-])", O | RegexOptions.IgnoreCase, T);
        static readonly Regex V6 = new Regex(@"(?<![0-9A-Za-z_.])[0-9a-f:]{2,45}(?:\.[0-9]{1,3}){0,3}(?:%[0-9A-Za-z]{1,16})?(?![0-9A-Za-z_])", O | RegexOptions.IgnoreCase, T);
        static readonly Regex V4 = new Regex(@"(?<![0-9.])([0-9]{1,3})\.([0-9]{1,3})\.([0-9]{1,3})\.([0-9]{1,3})(?![0-9]|\.[0-9])(:[0-9]{1,5})?", O, T);
        static readonly Regex Quad = new Regex(@"(?<![0-9.])[0-9]{1,3}(?:\.[0-9]{1,3}){3}(?![0-9]|\.[0-9])", O, T);
        static readonly Regex VersionWord = new Regex(@"(?:^|[^a-z])(?:version|driver|ver|v|clang|llvm|lld|python|nsz|dxvk|dll|exe)[\s:=(""'v.]{0,4}$", O | RegexOptions.IgnoreCase, T);

        /// <summary>IPv4 (with or without a port) and IPv6 addresses and MACs hidden. Kept: the rooms' own 10.x, 127.0.0.1, 0.0.0.0, and
        /// versions: a part over 255, or no port and a word such as "version" or "driver" right before</summary>
        public static string Addresses(string t)
        {
            t = Mac.Replace(t, "<device>");
            t = V6.Replace(t, m =>
            {
                string s = m.Value, end = s.EndsWith(':') && !s.EndsWith("::", StringComparison.Ordinal) ? ":" : "";
                return IsV6(end.Length > 0 ? s.Substring(0, s.Length - 1) : s) ? "<address>" + end : s;
            });
            return V4.Replace(t, m =>
            {
                for (int i = 1; i <= 4; i++) if (int.Parse(m.Groups[i].Value) > 255) return m.Value;
                string ip = m.Groups[5].Success ? m.Value.Substring(0, m.Groups[5].Index - m.Index) : m.Value;
                if (m.Groups[1].Value == "10" || ip == "127.0.0.1" || ip == "0.0.0.0" || ip == "255.255.255.255") return m.Value;
                int from = Math.Max(0, m.Index - 24);
                return !m.Groups[5].Success && VersionWord.IsMatch(t.Substring(from, m.Index - from)) ? m.Value : "<address>";
            });
        }

        static bool IsV6(string s)
        {
            int zone = s.IndexOf('%');
            if (zone >= 0) s = s.Substring(0, zone);
            if (s.Length < 3 || s == "::1" || s.Count(c => c == ':') < 2) return false;
            var v4 = Regex.Match(s, @"^(.*:)[0-9]{1,3}(\.[0-9]{1,3}){3}$");
            if (v4.Success) s = v4.Groups[1].Value + "0:0"; else if (s.Contains('.')) return false;
            var halves = s.Split("::");
            if (halves.Length > 2) return false;
            var groups = halves.Where(h => h.Length > 0).SelectMany(h => h.Split(':')).ToList();
            return groups.All(g => g.Length is >= 1 and <= 4 && g.All(Uri.IsHexDigit)) && (halves.Length == 2 ? groups.Count is >= 1 and <= 7 : groups.Count == 8);
        }
    }
}
