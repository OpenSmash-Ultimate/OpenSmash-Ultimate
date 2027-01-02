using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenSmash.Launcher
{
    // Every setting the launcher's Settings page shows: where the game keeps it, and the value the game itself uses when
    // the file or the key is missing (its default). The launcher shows a missing value as this default and writes only
    // what the player changes in it, so a fresh download shows what the game will do and writes nothing.
    // tests/test_launcher_defaults.py reads this table and the runtime's own defaults (runtime/gpu_display.c's
    // default display.ini, runtime/hle_pad.c's controllers.ini, runtime/gpu_menu.c's lists, runtime/ipc_audio.c) and
    // fails when they differ: change both together.
    static class SettingDefaults
    {
        // (file under config\, its [section] ("" none), key ("" the file's first line), the game's default)
        public static readonly (string File, string Section, string Key, string Default)[] Table =
        {
            ("display.ini", "", "ui_language", "auto"),
            ("display.ini", "", "window", "windowed"),
            ("display.ini", "", "width", "1280"),
            ("display.ini", "", "height", "720"),
            ("display.ini", "", "pacing", "clock"),
            ("display.ini", "", "render_scale", "1"),
            ("display.ini", "", "gpu", "auto"),
            ("display.ini", "", "renderer", "auto"),   // (Windows: Vulkan first on AMD, NVIDIA and Intel cards, else Direct3D 11)
            ("display.ini", "", "hide_cursor", "1"),
            ("display.ini", "", "overlay", "1"),
            ("display.ini", "", "net_ping", "1"),   // (runtime/net_ping.h: the ping in online rollback fights)
            ("display.ini", "", "aspect", "16:9"),   // (gpu_display.c cfg.aspect: the picture's shape; the in-game menu's Aspect ratio)
            ("display.ini", "", "volume", "100"),
            ("controllers.ini", "general", "keyboard_player", "1"),
            ("controllers.ini", "general", "background", "1"),
            ("online_server.txt", "", "", "off"),      // (no file: offline; the download comes with "auto")
            ("online_direct.txt", "", "", "on"),
            ("online_name.txt", "", "", ""),
            ("server_region.txt", "", "", "auto"),     // (runtime/net_region.c: the official lobby that answers soonest)
        };

        // Settings the game's own menu (Esc) has and its default display.ini leaves out: a missing key is the menu's
        // default. tests/test_launcher_defaults.py checks each against runtime/gpu_menu.c, gpu_display.c and
        // hle_online_delay.c. The launchers show them too, so a player need not start the game to change them.
        public static readonly (string File, string Section, string Key, string Default)[] MenuTable =
        {
            ("display.ini", "", "show_advanced", "0"),   // (gpu_menu.c R_ADVANCED: the Display page's switch, shared with the launchers)
            ("display.ini", "", "language", "auto"),     // (hle_env.c: the game's language; auto is the system's)
            ("online_rooms_relay.txt", "", "", "on"),    // (gpu_menu.c R_NET_ROOMS_RELAY: rooms and arenas through the official servers only, until the player says otherwise)
            ("online_max_ping.txt", "", "", "off"),      // (gpu_menu.c R_NET_MAX_PING, net_maxping.h: the ping accepted in the Quickplay search)
            ("online_delay.txt", "", "", "auto"),        // (hle_online_delay.c: the game's own netcode's input delay, auto or 0-25)
        };

        // The values each list offers, as the game's settings menu (Esc) cycles through them.
        public static readonly Dictionary<string, string[]> Choices = new()
        {
            ["window"] = new[] { "windowed", "borderless", "fullscreen" },
            ["window_size"] = new[] { "1280x720", "1600x900", "1920x1080", "2560x1440", "3840x2160" },
            ["pacing"] = new[] { "clock", "vrr", "display" },
            ["render_scale"] = new[] { "0.25", "0.5", "1", "auto", "1.5", "2", "3" },
            ["renderer"] = new[] { "auto", "direct3d11", "vulkan" },
            ["lobby"] = new[] { "auto", "private", "custom", "host", "lan", "offline" },   // (an older "eos" - Epic Online Services, gone in 0.5.0 - reads as "auto": LineFromLobby)
            // (our regions only: Europe, North America East, South America. "auto" - the game's default, the closest - is shown as the region
            // it plays on and written only when the player picks one: OpenSmash.Core.OnlineSettings.RegionShown)
            ["region"] = OpenSmash.Core.ServerRegion.All.Select(r => r.Id).ToArray(),
            ["aspect"] = new[] { "16:9", "auto", "21:9", "32:9" },   // (gpu_menu.c R_ASPECT's SHAPES)
            // (runtime/language.h LANGUAGE_CODES, after "auto")
            ["language"] = new[] { "auto", "ja", "en-US", "en-GB", "fr", "fr-CA", "de", "it", "es", "es-419", "zh-Hans", "zh-Hant", "ko", "nl", "ru" },
            ["online_delay"] = new[] { "auto" }.Concat(Enumerable.Range(0, OnlineDelayMax + 1).Select(d => d.ToString())).ToArray(),
            ["max_ping"] = new[] { "off" }.Concat(Enumerable.Range(1, MaxPingTop / MaxPingStep).Select(k => (k * MaxPingStep).ToString())).ToArray(),
            ["show_advanced"] = new[] { "0", "1" },
        };

        // The most frames the in-game menu offers for the online input delay (gpu_menu.c R_NET_DELAY, hle_online_delay.c DELAY_MAX).
        public const int OnlineDelayMax = 25;

        // The in-game menu's "Max ping" (runtime/net_maxping.h MAX_PING_STEP, MAX_PING_TOP): off, or a multiple of 25 up to 200.
        public const int MaxPingStep = 25, MaxPingTop = 200;

        public static readonly string[] MaxPingLabels =
            new[] { "Off" }.Concat(Enumerable.Range(1, MaxPingTop / MaxPingStep).Select(k => k * MaxPingStep + " ms")).ToArray();

        // online_max_ping.txt's first line as net_maxping.h's max_ping_parse reads it: the nearest multiple of 25, 200 at most; no number is off.
        public static string MaxPing(string? line)
        {
            line = (line ?? "").Trim();
            int n = 0, i = 0;
            while (i < line.Length && char.IsAsciiDigit(line[i]) && n < 100000) n = n * 10 + (line[i++] - '0');
            n = Math.Min((n + MaxPingStep / 2) / MaxPingStep * MaxPingStep, MaxPingTop);
            return n == 0 ? "off" : n.ToString();
        }

        public static readonly string[] LanguageLabels =
        {
            "System language", "Japanese", "English (US)", "English (UK)", "French", "French (Canada)", "German", "Italian",
            "Spanish (Spain)", "Spanish (Latin America)", "Chinese (Simplified)", "Chinese (Traditional)", "Korean", "Dutch", "Russian",
        };

        public static readonly string[] OnlineDelayLabels =
            new[] { "Auto" }.Concat(Enumerable.Range(0, OnlineDelayMax + 1).Select(d => d == 1 ? "1 frame" : d + " frames")).ToArray();

        // The rows behind "Show advanced settings", as the in-game Display page hides them (gpu_menu.c's "rare" rows that the
        // launchers have: Graphics card, Show FPS, Hide mouse cursor).
        public static readonly string[] AdvancedKeys = { "gpu", "overlay", "hide_cursor" };

        // display.ini's language line as the game reads it (runtime/language.h language_pick, simplified): a code the list has,
        // any case; "auto" or nothing is auto; anything else is kept as typed (shown as it is, written back only if changed).
        public static string Language(string? v)
        {
            v = (v ?? "").Trim();
            if (v == "") return "auto";
            foreach (var code in Choices["language"])
                if (code.Equals(v, StringComparison.OrdinalIgnoreCase)) return code;
            return v;
        }

        // online_delay.txt's first line as hle_online_delay.c reads it: a number (0 to 25, larger is 25), else auto.
        public static string OnlineDelay(string? line)
        {
            line = (line ?? "").Trim();
            if (line.Length == 0 || line[0] < '0' || line[0] > '9') return "auto";
            int n = 0, i = 0;
            while (i < line.Length && char.IsAsciiDigit(line[i]) && n <= OnlineDelayMax) n = n * 10 + (line[i++] - '0');
            return Math.Min(n, OnlineDelayMax).ToString();
        }

        // The server regions as the list shows them (OpenSmash.Core.ServerRegion: runtime/net.h's NET_REGION_TABLE).
        public static readonly string[] RegionLabels = OpenSmash.Core.ServerRegion.All.Select(r => r.Id switch { "eu" => "Europe", "na-east" => "North America East", "sa" => "South America", _ => r.Label }).ToArray();

        // The region row's value: an install's own official server when it names one; null: the list's own label (the row
        // holds a region's id: OpenSmash.Core.OnlineSettings.RegionShown).
        public static string? RegionShown(string? repo, string value) =>
            OpenSmash.Core.OfficialLobby.Override(repo) is { } other ? other : null;

        public static string Of(string key)
        {
            foreach (var row in Table.Concat(MenuTable))
                if (row.Key == key) return row.Default;
            throw new KeyNotFoundException(key);
        }

        public static string OfFile(string file)
        {
            foreach (var row in Table.Concat(MenuTable))
                if (row.File == file && row.Key == "") return row.Default;
            throw new KeyNotFoundException(file);
        }

        // The official lobby's DNS name (OpenSmash.Core.OfficialLobby, runtime/net.h's NET_OFFICIAL_LOBBY). The older public
        // lobbies are replaced by it: their lines mean it (OfficialLobby.Means, as runtime/net_relay.c reads them).
        public const string PublicLobby = OpenSmash.Core.OfficialLobby.Default;

        // online_server.txt's line read as the game's settings menu reads it (runtime/gpu_menu.c net_load):
        // the lobby choice, the lobby code and a server of your own. An "eos" line (Epic Online Services, gone in 0.5.0)
        // is the official lobby (OfficialLobby.Means).
        public static (string Lobby, string Code, string Server) LobbyFromLine(string line)
        {
            var words = (line ?? "").Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            string host = words.Length > 0 ? words[0] : "", code = words.Length > 1 ? words[1] : "";
            if (host == "" || host.Equals("off", StringComparison.OrdinalIgnoreCase)) return ("offline", code, "");
            if (host.Equals("lan", StringComparison.OrdinalIgnoreCase)) return ("lan", code, "");
            if (host.Equals("host", StringComparison.OrdinalIgnoreCase)) return ("host", code, "");
            if (OpenSmash.Core.OfficialLobby.Means(host))
                return (code == "" ? "auto" : "private", code, "");
            return ("custom", code, host);
        }

        // A server address that is the official lobby (a region's, or an older public lobby's - replaced - with or without
        // the port): "Your own server" with it is the Public lobby (issue #389: an older launcher.ini's custom server
        // smash.recomps.wtf:39421 was written back at Play).
        public static bool MeansPublicLobby(string? host)
        {
            host = (host ?? "").Trim();
            return host != "" && (IsOldLobby(host) || OpenSmash.Core.ServerRegion.OfLobby(host) != null);
        }

        static bool IsOldLobby(string host) => OpenSmash.Core.OfficialLobby.Older.Any(o => host.StartsWith(o, StringComparison.OrdinalIgnoreCase));

        // online_server.txt's line names a public lobby the official one replaced (smash.recomps.wtf, opensmash-lobby.duckdns.org): to
        // be written again as what it means, "auto" or the official lobby with its code.
        public static bool IsOldLobbyLine(string? line)
        {
            var words = (line ?? "").Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            return words.Length > 0 && IsOldLobby(words[0]);
        }

        // The line the game's settings menu writes for a choice (runtime/gpu_menu.c net_save_server).
        public static string LineFromLobby(string lobby, string code, string server)
        {
            code = (code ?? "").Replace(" ", "");
            server = (server ?? "").Trim();
            if (lobby == "custom" && MeansPublicLobby(server)) lobby = code == "" ? "auto" : "private";
            return lobby switch
            {
                "offline" => "off",
                "lan" => "lan",
                "host" => code == "" ? "host" : "host " + code,
                "private" => PublicLobby + " " + (code == "" ? "friends" : code),
                "custom" => (server == "" ? "127.0.0.1:39420" : server) + (code == "" ? "" : " " + code),
                _ => "auto",   // (the official lobby, the server region's: runtime/net_relay.c, net_region.c)
            };
        }

        // The renderer as the launcher shows it (runtime/renderer.h's renderer_parse on Windows).
        public static string Renderer(string? v) => (v ?? "").Trim().ToLowerInvariant() switch
        {
            "vulkan" or "vk" => "vulkan",
            "direct3d11" or "direct3d" or "dx11" => "direct3d11",
            _ => "auto",
        };

        // The renderer the game starts with, from display.ini's renderer and renderer_menu lines (runtime/gpu_display.c,
        // #429): "renderer = d3d11" is what the v0.3.0 alphas' launcher writes at every Play, so under it the in-game
        // menu's last choice (renderer_menu) stands. Any other renderer value is taken as it is.
        public static string RendererShown(string? renderer, string? rendererMenu) =>
            (renderer ?? "").Trim().Equals("d3d11", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(rendererMenu)
                ? Renderer(rendererMenu) : Renderer(renderer);
    }
}
