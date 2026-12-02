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
using System.Threading.Tasks;

namespace OpenSmash.Core
{
    public static class PrivatePlay
    {
        /// <summary>runtime/net.h's NET_DEFAULT_PORT: the port a hosted room listens on</summary>
        public const int Port = 39420;

        const string Digits = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

        /// <summary>the environment of one game start: this start only, the saved settings stay as they are</summary>
        public static Dictionary<string, string> Environment(bool host, string code, string password = "") => new()
        {
            [Variable] = host ? "host" : (code ?? "").Replace(" ", ""),
            // (Join only; empty: none - and none a start before this one may have left)
            [PasswordVariable] = host ? "" : password ?? "",
        };

        public const string Variable = "SSBU_PRIVATE_PLAY";
        public const string PasswordVariable = "SSBU_PRIVATE_PLAY_PASSWORD";

        /// <summary>a password the game and the server compare byte for byte: printable ASCII, a room name's 32 at most</summary>
        public static bool PasswordOk(string password) =>
            (password ?? "").Length <= 32 && (password ?? "").All(c => c >= ' ' && c <= '~');

        /// <summary>a typed or pasted code without the spaces, line breaks and invisible characters a chat can add</summary>
        public static string CleanCode(string text) => string.Concat((text ?? "")
            .Where(c => !char.IsWhiteSpace(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format)).ToUpperInvariant();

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

        /// <summary>whether the host's game answers at the code's address. A JOIN of netplay version 0 is asked: the
        /// host's relay (net_relay.c) says "another version" and changes nothing.</summary>
        public static async Task<bool> HostAnswersAsync(string code, int tries = 3, int waitMs = 1000)
        {
            if (!ReadRoomCode(code, out var address, out int port)) return false;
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
                            if (got.Buffer.Length >= 4 && got.Buffer[0] == 'S' && got.Buffer[1] == 'N' && got.RemoteEndPoint.Equals(to)) return true;
                        }
                        catch (SocketException) { await wait; break; }   // (Windows: "port unreachable" comes back so)
                    }
                }
                // (closing the socket ends the receive still waiting: its error is taken)
                _ = receive?.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
            catch (SocketException) { }
            return false;
        }

        /// <summary>whether the router opens the hosting port by UPnP and its own address is on the internet. Windows
        /// only (elsewhere: true, nothing to warn of). Slow (seconds): off the window's thread.</summary>
        public static bool RouterOpensPorts()
        {
            if (!OperatingSystem.IsWindows()) return true;
            try
            {
                var type = Type.GetTypeFromProgID("HNetCfg.NATUPnP");
                if (type == null) return false;
                object nat = Activator.CreateInstance(type);
                object maps = Get(nat, "StaticPortMappingCollection");
                if (maps == null) return false;   // (no UPnP router)
                object map = null;
                bool ours = false;
                try { map = Get(maps, "Item", Port, "UDP"); } catch { }   // (none yet)
                if (map == null)
                {
                    string local = LocalAddress();
                    if (local == null) return false;
                    map = maps.GetType().InvokeMember("Add", BindingFlags.InvokeMethod, null, maps,
                        new object[] { Port, "UDP", Port, local, true, "SSBU netplay relay" });
                    ours = true;
                }
                if (map == null) return false;
                string outside = Get(map, "ExternalIPAddress") as string;
                if (ours)
                    maps.GetType().InvokeMember("Remove", BindingFlags.InvokeMethod, null, maps, new object[] { Port, "UDP" });
                return Reachable(outside);
            }
            catch { return false; }
        }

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
