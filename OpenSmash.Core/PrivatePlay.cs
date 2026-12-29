// The launchers' Host / Join button: what a one-launch private game needs outside the game itself.
// The game makes and reads room codes (runtime/room_code.h, runtime/net_relay.c); here the code is only read to ask
// the host whether it answers, and the router is asked whether it opens ports (UPnP) before hosting.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace OpenSmash.Core
{
    public static class PrivatePlay
    {
        /// <summary>runtime/net.h's NET_DEFAULT_PORT: the port a hosted room listens on</summary>
        public const int Port = 39420;

        const string Digits = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

        /// <summary>the environment of one game start: this start only, the saved settings stay as they are. A host's code: the room
        /// is in an official lobby (NewLobbyRoom); none: this PC is the server</summary>
        public static Dictionary<string, string> Environment(bool host, string code) => new()
        {
            [Variable] = !host ? (code ?? "").Replace(" ", "") : IsLobbyRoom(code) ? "host:" + code : "host",
        };

        public const string Variable = "SSBU_PRIVATE_PLAY";

        /// <summary>a text with a Japanese or Chinese keyboard's full-width letters, digits and signs as the plain ones</summary>
        public static string PlainWidth(string text) => string.Concat((text ?? "").Select(c => c >= '\uFF01' && c <= '\uFF5E' ? (char)(c - 0xFEE0) : c == '\u3000' ? ' ' : c));

        /// <summary>a typed or pasted code without the spaces, line breaks and invisible characters a chat can add</summary>
        public static string CleanCode(string text) => string.Concat(PlainWidth(text)
            .Where(c => !char.IsWhiteSpace(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format)).ToUpperInvariant();

        /// <summary>the room code in a copied text, a whole chat message too, as XXXXX-XXXXX; null when there is none</summary>
        public static string FindCode(string text)
        {
            string plain = string.Concat(PlainWidth(text).Where(c => char.GetUnicodeCategory(c) != UnicodeCategory.Format));
            // (with its dash first, which a chat may have made a longer one: ten letters in a row can be a word)
            // (the dash of a phone's or a Japanese keyboard, and then one with spaces or a line's end beside it)
            const string dash = "[-\u2010-\u2015\u2212\u30FC\uFF70]";
            foreach (string between in new[] { dash, "", @"\s*" + dash + @"\s*", @"\s" })
                foreach (Match m in Regex.Matches(plain, "(?<![0-9A-Za-z])([0-9A-Za-z]{5})" + between + "([0-9A-Za-z]{5})(?![0-9A-Za-z])"))
                {
                    if (between == @"\s" && plain.Trim().Length != m.Length) continue;   // (two words of a sentence are no code)
                    string code = (m.Groups[1].Value + "-" + m.Groups[2].Value).ToUpperInvariant().Replace('O', '0').Replace('I', '1').Replace('L', '1');
                    if (ReadRoomCode(code, out _, out _) || IsLobbyRoom(code)) return code;
                }
            return null;
        }

        /// <summary>runtime/room_code.h's room_code_read</summary>
        public static bool ReadRoomCode(string text, out IPAddress address, out int port)
        {
            address = null;
            port = 0;
            ulong v = 0;
            int n = 0;
            foreach (char raw in text ?? "")
            {
                if (raw == '-' || raw == ' ') continue;
                char c = char.ToUpperInvariant(raw);
                if (c == 'O') c = '0';
                if (c == 'I' || c == 'L') c = '1';
                int d = Digits.IndexOf(c);
                if (d < 0 || ++n > 10) return false;
                v = v << 5 | (uint)d;
            }
            if (n != 10 || v >> 48 != 0 || (v & 0xFFFF) == 0) return false;
            uint ip = (uint)(v >> 16);
            address = new IPAddress(new[] { (byte)(ip >> 24), (byte)(ip >> 16), (byte)(ip >> 8), (byte)ip });
            port = (int)(v & 0xFFFF);
            return true;
        }

        public enum HostAnswer { Yes, Silent, NoNetwork }

        /// <summary>whether the host's game answers at the code's address</summary>
        public static async Task<bool> HostAnswersAsync(string code, int tries = 3, int waitMs = 1000) => await AskHostAsync(code, tries, waitMs) == HostAnswer.Yes;

        /// <summary>asks the host's game at the code's address. A JOIN of netplay version 0 is asked: the host's relay
        /// (net_relay.c) says "another version" and changes nothing. NoNetwork: this PC has no way to that address.</summary>
        public static async Task<HostAnswer> AskHostAsync(string code, int tries = 3, int waitMs = 1000)
        {
            if (!ReadRoomCode(code, out var address, out int port)) return HostAnswer.Silent;
            var join = new byte[4 + 8 + 32 + 32 + 40];
            join[0] = (byte)'S';
            join[1] = (byte)'N';
            join[3] = 1;   // (T_JOIN; byte 2, the version, stays 0)
            RandomNumberGenerator.Fill(join.AsSpan(4, 8));
            try
            {
                using var udp = new UdpClient(AddressFamily.InterNetwork);
                var to = new IPEndPoint(address, port);
                Task<UdpReceiveResult> receive = null;   // (one outstanding across the tries: a late answer is not lost)
                for (int i = 0; i < tries; i++)
                {
                    await udp.SendAsync(join, join.Length, to);
                    var wait = Task.Delay(waitMs);
                    while (true)
                    {
                        receive ??= udp.ReceiveAsync();
                        if (await Task.WhenAny(receive, wait) != receive) break;
                        var done = receive;
                        receive = null;
                        try
                        {
                            var got = await done;
                            if (got.Buffer.Length >= 4 && got.Buffer[0] == 'S' && got.Buffer[1] == 'N' && got.RemoteEndPoint.Equals(to)) return HostAnswer.Yes;
                        }
                        catch (SocketException) { await wait; break; }   // (Windows: "port unreachable" comes back so)
                    }
                }
                // (closing the socket ends the receive still waiting: its error is taken)
                _ = receive?.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.NetworkUnreachable or SocketError.NetworkDown or SocketError.HostUnreachable or SocketError.AddressNotAvailable) { return HostAnswer.NoNetwork; }
            catch (SocketException) { }
            return HostAnswer.Silent;
        }

        /// <summary>Opens: friends on the internet reach a hosted room. BehindAnother: the router opened the port, but its own address
        /// is not on the internet (the provider's box, or its shared addresses, in front of it). Refuses: no port opened</summary>
        public enum RouterAnswer { Opens, BehindAnother, Refuses }

        // A room in an official lobby, for a host whose router lets nobody in: a code typed where a room code goes, which holds the
        // lobby's region and no address (runtime/room_code.h lobby_room_read).
        static readonly Dictionary<char, string> LobbyLetters = new() { ['E'] = "eu", ['N'] = "na-east", ['S'] = "sa" };

        /// <summary>a new code of a room in that region's official lobby, XXXXX-XXXXX</summary>
        public static string NewLobbyRoom(ServerRegion region)
        {
            char first = LobbyLetters.FirstOrDefault(l => l.Value == region?.Id).Key;
            string code = (first == 0 ? 'E' : first) + "" + Digits[RandomNumberGenerator.GetInt32(2, 10)] + string.Concat(Enumerable.Range(0, 7).Select(_ => Digits[RandomNumberGenerator.GetInt32(32)]));
            code += LobbyCheck(code);
            return code[..5] + "-" + code[5..];
        }
        static char LobbyCheck(string nine) => Digits[nine.Select((c, i) => (2 * i + 1) * Digits.IndexOf(c)).Sum() & 31];
        /// <summary>whether a room code's first letter can be this one: an address's is 0 to 7, a lobby's its region's</summary>
        public static bool FirstLetter(char c) => c is >= '0' and <= '7' || LobbyLetters.ContainsKey(c);
        /// <summary>whether it is the code of a room in an official lobby</summary>
        public static bool IsLobbyRoom(string text)
        {
            string code = string.Concat((text ?? "").Where(c => c != '-' && c != ' ')).ToUpperInvariant().Replace('O', '0').Replace('I', '1').Replace('L', '1');
            return code.Length == 10 && code.All(c => Digits.Contains(c)) && LobbyLetters.ContainsKey(code[0]) && code[1] is >= '2' and <= '9' && code[9] == LobbyCheck(code[..9]);
        }

        /// <summary>whether the router opens the hosting port by UPnP and its own address is on the internet. Windows
        /// only (elsewhere: Opens, nothing to warn of). Slow (seconds): off the window's thread.</summary>
        public static RouterAnswer AskRouter()
        {
            if (!OperatingSystem.IsWindows()) return RouterAnswer.Opens;
            try
            {
                var type = Type.GetTypeFromProgID("HNetCfg.NATUPnP");
                if (type == null) return RouterAnswer.Refuses;
                object nat = Activator.CreateInstance(type);
                object maps = Get(nat, "StaticPortMappingCollection");
                if (maps == null) return RouterAnswer.Refuses;   // (no UPnP router)
                object map = null;
                bool ours = false;
                try { map = Get(maps, "Item", Port, "UDP"); } catch { }   // (none yet)
                if (map == null)
                {
                    string local = LocalAddress();
                    if (local == null) return RouterAnswer.Refuses;
                    map = maps.GetType().InvokeMember("Add", BindingFlags.InvokeMethod, null, maps,
                        new object[] { Port, "UDP", Port, local, true, "SSBU netplay relay" });
                    ours = true;
                }
                if (map == null) return RouterAnswer.Refuses;
                string outside = Get(map, "ExternalIPAddress") as string;
                if (ours)
                    maps.GetType().InvokeMember("Remove", BindingFlags.InvokeMethod, null, maps, new object[] { Port, "UDP" });
                return RouterSays(outside);
            }
            catch { return RouterAnswer.Refuses; }
        }

        /// <summary>the answer of a router that opened the port, by the address it says it has outside</summary>
        public static RouterAnswer RouterSays(string outside) => Reachable(outside) ? RouterAnswer.Opens
            : IPAddress.TryParse(outside ?? "", out var ip) && ip.AddressFamily == AddressFamily.InterNetwork && !ip.Equals(IPAddress.Any) ? RouterAnswer.BehindAnother : RouterAnswer.Refuses;

        static object Get(object target, string name, params object[] args) =>
            target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target, args);

        // The address this PC goes out on (no packet is sent).
        static string LocalAddress()
        {
            try
            {
                using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                s.Connect("8.8.8.8", 53);
                return ((IPEndPoint)s.LocalEndPoint).Address.ToString();
            }
            catch { return null; }
        }

        /// <summary>not private and not carrier-grade NAT (net_relay.c's unreachable_address)</summary>
        public static bool Reachable(string address)
        {
            if (!IPAddress.TryParse(address ?? "", out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return false;
            var b = ip.GetAddressBytes();
            return !(b[0] == 0 || b[0] == 10 || (b[0] == 172 && (b[1] & 0xF0) == 16) || (b[0] == 192 && b[1] == 168) || (b[0] == 100 && (b[1] & 0xC0) == 64));
        }
    }
}
