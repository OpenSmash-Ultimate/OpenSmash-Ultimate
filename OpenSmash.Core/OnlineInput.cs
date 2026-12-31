// SPDX-License-Identifier: GPL-3.0-or-later
// What a player types into Settings' Online rows, as the game can use it (runtime/net_relay.c resolve_relay, configure_from_files):
// a server is host:port or a room code, a lobby code is one word, and of a name or a code the game keeps 32 bytes.
using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenSmash.Core
{
    public static class OnlineInput
    {
        public const int NameBytes = 32;   // (net_relay.c NAME_LEN)

        /// <summary>an address without what a browser, a chat or a full-width keyboard puts around it (http://, a path, spaces);
        /// it need not be one</summary>
        public static string Address(string text)
        {
            string t = Bare(text);
            t = Regex.Replace(t, @"^[A-Za-z][A-Za-z0-9+.-]*://", "");
            int path = t.IndexOfAny(new[] { '/', '?', '#' });
            return Regex.Replace(path < 0 ? t : t.Substring(0, path), @"\s*:\s*", ":").Trim();
        }

        static string Bare(string text) => string.Concat(PrivatePlay.PlainWidth(text).Where(c => char.GetUnicodeCategory(c) != UnicodeCategory.Format)).Trim();

        /// <summary>a server of one's own as the game takes it: host:port (the port of a hosted room where none is typed), or a
        /// room code; null when the text holds neither. IPv4 or a name: the game has no IPv6.</summary>
        public static string Server(string text)
        {
            string whole = Bare(text), t = Address(text);
            if (PrivatePlay.ReadRoomCode(whole, out _, out _)) return Code(whole);
            if (t.Length < whole.Length && whole.Contains("://") && PrivatePlay.FindCode(whole) is { } linked) return linked;   // (a link that ends in a code)
            var m = Regex.Match(t, @"^([^\s:\[\]]+)(?::([0-9]{1,5}))?$");
            if (m.Success && m.Groups[2].Success)
                return int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) is >= 1 and <= 65535 ? t : null;
            if (m.Success && ServerRegion.OfLobby(t) is { } region) return region.Lobby;
            if (m.Success && (t.Trim('.').Contains('.') || t.Equals("localhost", StringComparison.OrdinalIgnoreCase))) return t + ":" + PrivatePlay.Port.ToString(CultureInfo.InvariantCulture);
            return PrivatePlay.FindCode(whole);
        }

        static string Code(string text)
        {
            string c = string.Concat(text.Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant().Replace('O', '0').Replace('I', '1').Replace('L', '1');
            return c.Substring(0, 5) + "-" + c.Substring(5);
        }

        /// <summary>a lobby code: one word (the game's line ends at a space)</summary>
        public static string LobbyCode(string text) => Fit(string.Concat((text ?? "").Where(c => !char.IsWhiteSpace(c))));

        /// <summary>a player's name: one line that is no comment (#)</summary>
        public static string Name(string text) => Fit(string.Concat((text ?? "").Select(c => char.IsControl(c) ? ' ' : c)).TrimStart('#', ' ').Trim()).Trim();

        /// <summary>as much as the game keeps, whole letters only: it cuts at a byte, in the middle of a Japanese letter or an emoji</summary>
        public static string Fit(string text)
        {
            if (Encoding.UTF8.GetByteCount(text ?? "") <= NameBytes) return text ?? "";
            var kept = new StringBuilder(); int bytes = 0;
            for (var letters = StringInfo.GetTextElementEnumerator(text); letters.MoveNext();)
            {
                string letter = letters.GetTextElement();
                if ((bytes += Encoding.UTF8.GetByteCount(letter)) > NameBytes) break;
                kept.Append(letter);
            }
            return kept.ToString();
        }
    }
}
