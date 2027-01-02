using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenSmash.Launcher
{
    // What a row of the Settings page is: a list to pick from, a text box, a slider, a checkbox, or a button.
    enum SettingKind { Choice, Text, Slider, Check, Button }

    // Which launcher shows a row: OpenSmash.Launcher (WinForms, ships on Windows), OpenSmash.Avalonia (Linux and macOS), or both.
    [Flags]
    enum SettingLaunchers { WinForms = 1, Avalonia = 2, Both = WinForms | Avalonia }

    // One row of the launchers' Settings page.
    sealed class SettingSpec
    {
        public string Key = "";                     // the launcher's name for it (_iniValues, ReadSettings / WriteSettingsFiles)
        public string Tab = "";                     // the Settings tab it is on
        public string Section = "";                 // the heading it is listed under on its tab ("": none)
        public string Label = "";                   // its name on the row
        public string? GameLabel;                   // the in-game settings menu's (Esc) name for the same setting, if it has one (runtime/gpu_menu.c)
        public string Help = "";                    // the line under the name, only where it is needed ("": none)
        public SettingKind Kind = SettingKind.Choice;
        public string[] Values = Array.Empty<string>();   // what is written to the file, one a choice (empty: the launcher fills it)
        public string[]? Labels;                    // what each value shows as (null: the value itself)
        public SettingLaunchers In = SettingLaunchers.Both;
    }

    // Every setting both launchers show, in one place: its tab, its name, its help line and its choices. OpenSmash.Launcher
    // (LauncherForm.cs) and OpenSmash.Avalonia (Visuals/SettingsDefinitions.cs, which links this file) build their Settings
    // page from it, so a setting is named and explained the same way in both. Where the game's own menu (Esc) has the
    // setting too, GameLabel is its name there; tests/test_setting_catalog.py checks it against runtime/gpu_menu.c and that
    // the lists use SettingDefaults.Choices (checked against the runtime by tests/test_launcher_defaults.py).
    // What each launcher still does on its own: the tabs with no rows (Update, Storage, DLC, Yuzu rooms...), how the tabs group on the strip, the interface
    // languages and the lobby list (filled in code), and how a button or a color row is drawn.
    static class SettingCatalog
    {
        // The tabs with rows, in order. A launcher puts its own pages (Update, Storage...) between them.
        public static readonly string[] Tabs = { "Game", "Display & Graphics", "Controls", "Online", "Privacy" };   // (the five everyday tabs: LauncherForm.SettingsTabs.cs)

        static readonly string[] OnOff = { "on", "off" };
        static readonly string[] OnOffLabels = { "On", "Off" };

        public static readonly SettingSpec[] All =
        {
            // Wording: short and plain. A row has a help line only when it says something the name can't (a shortcut,
            // a catch, a format); no help line repeats its name or its choices.

            // A tab's rows are listed under short headings (Section), only to make a long tab easier to read: a section's rows
            // stay together here, in the order shown (tests/test_setting_catalog.py).

            // ---- Game (the complete save rows: 0.6.0, OpenSmash.Core CompleteSave.cs, written before each start with the game closed, after a copy in save_backups)
            new() { Key = "game_files", Tab = "Game", Section = "General", Label = "Change game files", Kind = SettingKind.Button, In = SettingLaunchers.Avalonia },
            new() { Key = "ui_language", Tab = "Game", Section = "General", Label = "Interface language", GameLabel = "Interface language" },
            // (display.ini language, as the in-game menu's Game language row: gpu_menu.c R_LANGUAGE)
            new() { Key = "language", Tab = "Game", Section = "General", Label = "Game language", GameLabel = "Game language",
                    Values = SettingDefaults.Choices["language"], Labels = SettingDefaults.LanguageLabels },
            new() { Key = "volume", Tab = "Game", Section = "General", Label = "Volume", GameLabel = "Volume", Kind = SettingKind.Slider,
                    Help = "Applies the next time you press Play." },
            new() { Key = "menu_sounds", Tab = "Game", Section = "General", Label = "Menu sounds", In = SettingLaunchers.Avalonia,   // (the launcher's own: Visuals/MenuSounds.cs)
                    Values = OnOff, Labels = OnOffLabels },
            new() { Key = "complete_save", Tab = "Game", Section = "Save data", Label = "Complete save",
                    Values = OnOff, Labels = OnOffLabels,
                    Help = "Your save is backed up first." },
            new() { Key = "unlock_fighters", Tab = "Game", Section = "Save data", Label = "Unlock all fighters",
                    Values = OnOff, Labels = OnOffLabels,
                    Help = "Base-game fighters only." },

            // ---- Display & Graphics
            new() { Key = "window", Tab = "Display & Graphics", Section = "Window", Label = "Window mode", GameLabel = "Window mode",
                    Values = SettingDefaults.Choices["window"], Labels = new[] { "Windowed", "Borderless", "Fullscreen" },
                    Help = "F11 switches while playing." },
            new() { Key = "window_size", Tab = "Display & Graphics", Section = "Window", Label = "Window size", GameLabel = "Window size",
                    Values = SettingDefaults.Choices["window_size"],
                    Labels = SettingDefaults.Choices["window_size"].Select(v => v.Replace("x", " × ")).ToArray() },   // ("1280 × 720": a capital X read oddly)
            // (display.ini aspect, as the in-game menu's Aspect ratio row: gpu_menu.c R_ASPECT; not on macOS yet)
            new() { Key = "aspect", Tab = "Display & Graphics", Section = "Window", Label = "Aspect ratio", GameLabel = "Aspect ratio",
                    Values = SettingDefaults.Choices["aspect"], Labels = new[] { "16:9", "Auto (match monitor)", "21:9", "32:9" } },
            new() { Key = "render_scale", Tab = "Display & Graphics", Section = "Graphics", Label = "Render scale", GameLabel = "Render scale",
                    Values = SettingDefaults.Choices["render_scale"], Labels = new[] { "0.25× (270p)", "0.5× (540p)", "1× (1080p)", "Auto (match window)", "1.5× (1620p)", "2× (4K)", "3× (6K)" } },
            new() { Key = "pacing", Tab = "Display & Graphics", Section = "Graphics", Label = "Frame pacing", GameLabel = "Frame pacing",
                    Values = SettingDefaults.Choices["pacing"], Labels = new[] { "Steady 60", "G-Sync / FreeSync", "Match monitor refresh" } },
            new() { Key = "renderer", Tab = "Display & Graphics", Section = "Graphics", Label = "Renderer", GameLabel = "Renderer",
                    Values = SettingDefaults.Choices["renderer"], Labels = new[] { "Auto", "Direct3D 11", "Vulkan" } },
            new() { Key = "gpu", Tab = "Display & Graphics", Section = "Graphics", Label = "Graphics card", GameLabel = "Graphics card",
                    Values = new[] { "auto", "warp" }, Labels = new[] { "Auto (fastest)", "WARP (no card, slow)" } },
            new() { Key = "preload_shaders", Tab = "Display & Graphics", Section = "Graphics", Label = "Preload shaders", Kind = SettingKind.Button, In = SettingLaunchers.Avalonia },
            new() { Key = "benchmark", Tab = "Display & Graphics", Section = "Graphics", Label = "60 FPS benchmark", Kind = SettingKind.Button, In = SettingLaunchers.Avalonia },
            // (not "Frame rate": that is the game menu's 60/120/240 row)
            new() { Key = "overlay", Tab = "Display & Graphics", Section = "Interface", Label = "Show FPS", GameLabel = "Show FPS",
                    Values = new[] { "1", "0" }, Labels = new[] { "On", "Off" },
                    Help = "F1 toggles it while playing." },
            new() { Key = "hide_cursor", Tab = "Display & Graphics", Section = "Interface", Label = "Hide mouse cursor", GameLabel = "Hide mouse cursor",
                    Values = new[] { "1", "0" }, Labels = new[] { "When idle", "Never" } },
            // (last: the launcher's own colors, not the game's;: one list of ThemePresets.BuiltIns(), filled by LauncherForm.Theme.cs; the Avalonia launcher has one look only)
            new() { Key = "theme_preset", Tab = "Display & Graphics", Section = "Interface", Label = "Theme", In = SettingLaunchers.WinForms,
                    Values = new[] { "builtin:OpenSmash" }, Labels = new[] { "OpenSmash" } },

            // ---- Online (the rows a lobby choice does not use are hidden: OpenSmash.Core.OnlineSettings.Shown)
            // (every choice; "host" is listed only while the game's menu has it set: the launchers filter it)
            new() { Key = "lobby", Tab = "Online", Section = "Connection", Label = "Online mode", GameLabel = "Online mode",
                    Values = SettingDefaults.Choices["lobby"],
                    Labels = new[] { "Official servers", "Private lobby", "Your own server", "Host a room", "LAN", "Offline" } },
            // (Online mode's launcher-only Yuzu room - Windows - lists these in place of the netplay rows: config/yuzu_client.json,
            // YuzuRoomSettings.cs; the password is kept for this run of the launcher only, never written)
            new() { Key = "room_server", Tab = "Online", Section = "Connection", Label = "Room address", Kind = SettingKind.Text },
            new() { Key = "room_nickname", Tab = "Online", Section = "Connection", Label = "Room nickname", Kind = SettingKind.Text },
            new() { Key = "room_password", Tab = "Online", Section = "Connection", Label = "Room password", Kind = SettingKind.Text },
            new() { Key = "room_format", Tab = "Online", Section = "Connection", Label = "Room format",
                    Values = new[] { "eden", "yuzu" }, Labels = new[] { "Eden / compatible", "Historical yuzu" } },
            // (the official lobbies, one a region: OpenSmash.Core.ServerRegion; config/server_region.txt, the game's menu writes it too)
            new() { Key = "region", Tab = "Online", Section = "Connection", Label = "Server region", GameLabel = "Server region",
                    Values = SettingDefaults.Choices["region"], Labels = SettingDefaults.RegionLabels,
                    Help = "Players on another region are not listed." },   // (the same sentence in every UI: test_launcher_defaults.py)
            new() { Key = "code", Tab = "Online", Section = "Connection", Label = "Lobby code", GameLabel = "Lobby code", Kind = SettingKind.Text,
                    Help = "Case-sensitive." },
            new() { Key = "server", Tab = "Online", Section = "Connection", Label = "Server address", GameLabel = "Server address", Kind = SettingKind.Text,
                    Help = "For example 192.168.1.20:39420." },
            new() { Key = "direct", Tab = "Online", Section = "Connection", Label = "Direct connections", GameLabel = "Direct connections",
                    Values = OnOff, Labels = OnOffLabels },
            // (0.6.4, the official servers: online_rooms_relay.txt, the in-game menu's row of the same name; runtime/net_relay.c)
            new() { Key = "rooms_relay", Tab = "Online", Section = "Connection", Label = "Always use the relay", GameLabel = "Always use the relay",
                    Values = OnOff, Labels = OnOffLabels,
                    Help = "Off: less delay, but other players can see your IP address." },
            new() { Key = "name", Tab = "Online", Section = "In game", Label = "Your name", GameLabel = "Your name", Kind = SettingKind.Text },   // (below Online mode and the rows it shows: Offline greys it out)
            // (display.ini net_ping, SSBU_NET_PING: each other player's ping and the input delay in an online rollback fight)
            new() { Key = "net_ping", Tab = "Online", Section = "In game", Label = "Show ping",
                    Values = new[] { "1", "0" }, Labels = new[] { "On", "Off" } },
            // (0.6.6, online_max_ping.txt, the in-game menu's row of the same name: runtime/net_maxping.h. The official servers alone)
            new() { Key = "max_ping", Tab = "Online", Section = "In game", Label = "Max ping in Quickplay", GameLabel = "Max ping in Quickplay",
                    Values = SettingDefaults.Choices["max_ping"], Labels = SettingDefaults.MaxPingLabels },
            // (online_delay.txt, as the in-game menu's Online > Input delay row: gpu_menu.c R_NET_DELAY, hle_online_delay.c)
            new() { Key = "online_delay", Tab = "Online", Section = "In game", Label = "Input delay", GameLabel = "Input delay",
                    Values = SettingDefaults.Choices["online_delay"], Labels = SettingDefaults.OnlineDelayLabels,
                    Help = "Only without rollback. With rollback on, the delay is automatic." },

            // ---- Privacy
            // (v0.5.0, signed-in players only) what the launcher sends after a game: OpenSmash.Core CrashReport.cs, PerfReport.cs
            new() { Key = "reports", Tab = "Privacy", Label = "Send crash reports",
                    Values = OnOff, Labels = OnOffLabels },
            // (v0.5.5) a failed install, update or build, the launcher's own crash: OpenSmash.Core SetupReport.cs
            new() { Key = "setup_reports", Tab = "Privacy", Label = "Send setup error reports",
                    Values = OnOff, Labels = OnOffLabels },
            // (Windows only, in both launchers: OpenSmash.Core PerfReport.cs)
            new() { Key = "telemetry", Tab = "Privacy", Label = "Send performance stats",
                    Values = OnOff, Labels = OnOffLabels },

            // ---- Controls
            new() { Key = "keyboard_player", Tab = "Controls", Section = "Keyboard", Label = "Keyboard player", GameLabel = "Keyboard player",
                    Values = new[] { "1", "2", "3", "4", "5", "6", "7", "8", "0" },
                    Labels = new[] { "Player 1", "Player 2", "Player 3", "Player 4", "Player 5", "Player 6", "Player 7", "Player 8", "None" } },
            new() { Key = "background", Tab = "Controls", Section = "Controllers", Label = "Controllers in background", GameLabel = "Controllers in background", In = SettingLaunchers.WinForms,   // (in Avalonia no row: the game's own menu has it)
                    Values = new[] { "1", "0" }, Labels = new[] { "On", "Off" } },
            new() { Key = "remap", Tab = "Controls", Section = "Controllers", Label = "Button layout", Kind = SettingKind.Button, In = SettingLaunchers.WinForms,   // (in Avalonia the Controls page is the controller itself: ControllerArtwork.cs)
                    Values = new[] { "open" }, Labels = new[] { "Remap" } },
            new() { Key = "sticks", Tab = "Controls", Section = "Controllers", Label = "Calibrate sticks", GameLabel = "Calibrate sticks", Kind = SettingKind.Button, In = SettingLaunchers.WinForms,   // (dead zone and outer zone for the pad: StickPage.cs; in Avalonia they are on the Controls page)
                    Values = new[] { "open" }, Labels = new[] { "Start" } },
            new() { Key = "pads", Tab = "Controls", Section = "Controllers", Label = "Controller file", GameLabel = "Open controllers.ini", Kind = SettingKind.Button, In = SettingLaunchers.WinForms,   // (a name, not a file name: the button names the file)
                    Values = new[] { "open" }, Labels = new[] { "Edit controllers.ini" } },
        };

        static readonly Dictionary<string, SettingSpec> ByKey = All.ToDictionary(s => s.Key);

        public static SettingSpec Get(string key) => ByKey.TryGetValue(key, out var spec) ? spec : throw new KeyNotFoundException(key);

        public static bool Has(string key) => ByKey.ContainsKey(key);

        // What an empty text row shows: a prompt for Your name (empty, the game picks one itself: net_relay.c Player-xxxx), an
        // example room address, or that nothing is set.
        public static string Placeholder(string key) => key switch
        {
            "name" => "Enter name",
            "room_server" => "room.example:24872",   // (as the room page's own field)
            _ => "Not set",
        };

        // The line under a row's name ("" for a row the catalog does not have: SSBU Arena's, a launcher's own).
        public static string Help(string key) => ByKey.TryGetValue(key, out var spec) ? spec.Help : "";

        // The rows one launcher shows on a tab, in order.
        public static string[] Keys(string tab, SettingLaunchers launcher) =>
            All.Where(s => s.Tab == tab && (s.In & launcher) != 0).Select(s => s.Key).ToArray();

        // The heading over each of a tab's listed rows ("": none): a section's name over its first row. A tab whose rows
        // are all in one section gets no heading, as a tab's own name over its rows was dropped (2026-12-19).
        public static string[] Headings(IReadOnlyList<string> keys)
        {
            var sections = keys.Select(k => ByKey.TryGetValue(k, out var spec) ? spec.Section : "").ToArray();
            var heads = new string[sections.Length];
            bool several = sections.Distinct().Count() > 1;
            for (int i = 0; i < sections.Length; i++)
                heads[i] = several && (i == 0 || sections[i] != sections[i - 1]) ? sections[i] : "";
            return heads;
        }

        // Every row one launcher shows.
        public static IEnumerable<SettingSpec> For(SettingLaunchers launcher) => All.Where(s => (s.In & launcher) != 0);
    }
}
