// Original Windows launcher definitions, now maintained in the shared implementation.
#nullable disable
#pragma warning disable CS0649 // Original view-model fields include optional mod variants.
using System.Text;
using OpenSmash.Core;
using OpenSmash.Launcher;
namespace OpenSmash.Visuals;
    class ModInfo
    {
        public string Name;
        public string Title;
        public bool Plugin;
        public bool Enabled = true;
        public string GamebananaId;
        public string FileId = "";   // (GameBanana's file that it came from)
        public string Group;
        public string Part;
        public string GroupTitle;
        public string Author = "";
        public string Category = "";
        public string Kind = "";   // (skins, stages...: from its files, tools/modmanager/describe.py)
        public string About = "";
        public string Online = "";
        public string Code = "";
        public bool Pick;
        public string Variant = "";
        public int Skipped;
    }

    class ModLine
    {
        public string Find = "";   // (what the Mods page's search looks in: its names, category and author, a group's parts too)
        public bool Header;
        public bool Child;
        public bool Open;
        public bool Pick;
        public bool Enabled;
        public bool Mixed;
        public string Title;
        public string Sub;
        public string Thumb;
        public string GroupKey = "";
        public string[] Names = Array.Empty<string>();
        public string[] Variants = Array.Empty<string>();
        public int Active;
        public string Meta = "";
        public string About = "";
        public string Online = "";
        public string Code = "";
        public int Skipped;
        public int RowH = 40;
        public bool HasChips => Online is "unsafe" or "same" or "caution" || Code == "waiting" || Skipped > 0;   // (2026-12-20: only what needs attention)
    }

    class SettingTab
    {
        public string Name;
        public string[] SettingKeys;
        public string Group;   // (tabs with the same Group share one entry of the list; null: the tab is its own)
        public string Label;   // (its name under its group, when that differs from Name)
    }

    class Setting
    {
        public string Key;
        public string Label;
        public string[] Values = Array.Empty<string>();
        public string[] Labels;
        public bool Text;
        public bool Slider;
        public int Min, Max = 100, Step = 1;   // (a slider's)
        public string Action;
    }


public sealed partial class ClassicSurface
{
void InitializeSettings() {
            // (the rows, their names, choices and help: OpenSmash.Launcher/SettingCatalog.cs, shared with the Windows launcher;
            // the tabs with no rows are this launcher's own pages)
            // The everyday tabs at the left; Manage Install (Update, DLC, Storage) set apart at the right. Tabs that
            // share a Group are one entry of the list, with their own names under it (SettingsTabStrip.cs). As the Windows launcher's.
            SettingTab Rows(string tab) => new SettingTab { Name = tab, SettingKeys = SettingCatalog.Keys(tab, SettingLaunchers.Avalonia) };
            var tabs = new List<SettingTab>
            {
                Rows("Game"),
                Rows("Display & Graphics"),
                Rows("Controls"),
                Rows("Online"),   // (Online mode's "Yuzu room" choice, Windows only, lists the room's rows: RoomsArtwork.cs; "region": v0.5.0; "net_ping": v0.5.4)
                Rows("Privacy"),   // (crash and setup error reports, as the Windows launcher's: OpenSmash.Core CrashReport.cs, SetupReport.cs)
            };
            tabs.Add(new SettingTab { Name = "Update", Group = ManageInstallGroup, SettingKeys = Array.Empty<string>() });
            tabs.Add(new SettingTab { Name = "DLC", Group = ManageInstallGroup, SettingKeys = Array.Empty<string>() });   // (DlcArtwork.cs)
            tabs.Add(new SettingTab { Name = "Storage", Group = ManageInstallGroup, SettingKeys = Array.Empty<string>() });
            _settingsTabs = tabs.ToArray();

            _settings = SettingCatalog.For(SettingLaunchers.Avalonia).Select(SettingRow).ToArray();
            AddArenaSettings();   // (Windows, while SSBU Arena is installed: its tab, ArenaSettingsArtwork.cs)
            // (filled here: the interface languages, and the lobby list - "host" only while the game's menu has it set)
            var language = _settings.First(s => s.Key == "ui_language");
            language.Values = UiLocale.Codes;
            language.Labels = UiLocale.Names;
            var lobbyList = _settings.First(s => s.Key == "lobby");
            lobbyList.Values = LobbyValues(false);
            lobbyList.Labels = LobbyLabels(false);
}

        // The system the graphics rows are for: what the game does not use there is not listed, and stays in the file as it is.
        internal static DesktopPlatform RowsOf = Project.CurrentPlatform;

        // A Settings row from SettingCatalog.cs, drawn this launcher's way: a button row runs its action
        static Setting SettingRow(SettingSpec spec)
        {
            var row = new Setting { Key = spec.Key, Label = spec.Label, Values = spec.Values, Labels = spec.Labels, Text = spec.Kind == SettingKind.Text, Slider = spec.Kind == SettingKind.Slider };
            switch (spec.Key)
            {
                case "preload_shaders": row.Action = "settings:shaders"; break;
                case "benchmark": row.Action = "settings:benchmark"; break;
                case "game_files": row.Action = "settings:game"; break;
                case "renderer" when RowsOf == DesktopPlatform.Linux: row.Labels = ["Auto", "DXVK (Direct3D 11)", "Vulkan"]; break;   // (Auto: Vulkan, and by itself DXVK where Vulkan cannot)
                case "region": (row.Values, row.Labels) = ([OpenSmash.Core.ServerRegion.Auto, .. spec.Values], ["Closest", .. spec.Labels]); break;   // (the measured one, as with no region chosen)
                case "overlay": (row.Values, row.Labels) = (["0", "1", "2"], ["Off", "FPS", "Details"]); break;   // (the frame rate and its graph; with F2's details: runtime/gpu_overlay.c hud)
                case "hide_cursor": row.Labels = new[] { "On", "Off" }; break;   // ("When idle" or "Never" is on or off, and its help line says when)
            }
            return row;
        }

        string SettingHelp(string key) => key.StartsWith("arena") ? ArenaSettingHelp(key) : key is "reports" or "telemetry" && Community is { SignedIn: false, Resuming: false, Unreachable: false } ? "Only sent while you are signed in."   // (CrashReport.cs SendIfAnyAsync; the row still counts: it stops the setup errors too, which need no account)
             : key == "menu_sounds" && SoundsOn && GetSetting("volume") == "0" ? "Silent while Volume is 0."   // (they are as loud as the game: MenuSounds.cs)
             : key == "renderer" && RowsOf == DesktopPlatform.Linux ? "Choose DXVK if the picture is wrong."
             : key == "hide_cursor" ? "When idle" : key == "aspect" && !_wideOnline ? "Online matches are always 16:9." : SettingCatalog.Help(key);
        bool _wideOnline;   // (the game menu's experimental "Ultrawide online", which is what keeps another shape there: runtime/gpu_display.c display_aspect_take)
        // An On / Off row: Off and On beside each other, like the other choices (DetailsArtwork.cs); a click beside them flips it
        static bool IsSwitch(Setting s) => !s.Text && !s.Slider && s.Action == null && s.Values.Length == 2 && s.Labels is { Length: 2 } l && l[0] == "On" && l[1] == "Off";
        bool SwitchedOn(Setting s) => _iniValues.GetValueOrDefault(s.Key, s.Values[0]) == s.Values[0];
        public Func<bool> ShadersPending {get;set;}=()=>false;
        /// <summary>(v0.5.0) the server region was saved here</summary>
        public event Action RegionChangedRequested;
        /// <summary>another renderer was saved here: its shaders are other ones (MainWindow.ShaderGate.cs)</summary>
        public event Action RendererChanged;
        /// <summary>(v0.5.0) the regions were measured: the row shows the pick ("Closest (Europe)")</summary>
        public void RegionMeasured() { _fileAnswers = null; InvalidateVisual(); }
        // (the Online rows a lobby choice does not use are not shown at all - OpenSmash.Core.OnlineSettings.Listed: the official
        // lobby has no code, no server of one's own, no Direct connections; a server of one's own has no region; a Yuzu room
        // has its own rows and none of the netplay ones)
        bool SettingVisible(string key)=>key is "code" or "server" or "direct" or "rooms_relay" or "max_ping" or "region" or "name" or "net_ping" or "online_delay" || key.StartsWith("room_")
            ? OpenSmash.Core.OnlineSettings.Listed(key, _iniValues.GetValueOrDefault("lobby", OpenSmash.Core.OnlineSettings.Official), OwnOfficial())
            : key=="aspect" ? RowsOf!=DesktopPlatform.MacOS   // (the wider shapes are not on macOS yet: gpu_display.c display_shape_locked)
            : key=="renderer" ? RowsOf!=DesktopPlatform.MacOS   // (macOS always draws through Metal)
            : key=="telemetry" ? RowsOf==DesktopPlatform.Windows   // (sent from Windows only, as ever: MainWindow.Account.cs)
            : key=="gpu" ? RowsOf==DesktopPlatform.Windows   // (picked there only; the game's own menu leaves the card out too)
            : key!="preload_shaders"||ShadersWanted();
        // What the rows ask of the files (the shaders' marker, the server an install names as its own official one, the closest region's name): looked up
        // again every few seconds or after a change here, not for every row of every frame, as Versions() (SettingsInstall.cs).
        (double At, bool Own, bool Shaders, string Closest)? _fileAnswers;
        (double At, bool Own, bool Shaders, string Closest) FileAnswers()
        {
            if (_fileAnswers is not { } a || Math.Abs(Now - a.At) > 3) _fileAnswers = a = (Now, Project == null || OpenSmash.Core.OfficialLobby.Override(Project.Root) != null, !_shaderUi && ShadersPending(), ClosestRegion());
            return a;
        }
        // (null: not measured yet)
        string ClosestRegion() => Project != null && OpenSmash.Core.ServerRegion.AutoPick(Project.Root).Region is { } r ? SettingDefaults.RegionLabels[Array.IndexOf(OpenSmash.Core.ServerRegion.All, r)] : null;
        bool OwnOfficial() => FileAnswers().Own;
        bool ShadersWanted() => FileAnswers().Shaders;

        bool SettingOn(Setting s)
        {
            if (s.Key.StartsWith("arena")) return ArenaSettingOn(s.Key);
            if (s.Key == "unlock_fighters") return _iniValues.GetValueOrDefault("complete_save", "on") == "off";   // (Complete save unlocks them: CompleteSave.cs CompleteIn)
            if (s.Key == "preload_shaders") return Project?.IsBuilt == true;
            if (s.Key == "window_size") return _iniValues.GetValueOrDefault("window", SettingDefaults.Of("window")) == "windowed";   // (as the game's own menu: gpu_menu.c R_SIZE)
            if (s.Key == "game_files") return Project?.IsBuilt == true && !Busy;
            if (s.Key == "name" && AccountName != "") return false;   // (the account's is used)
            if (s.Key == "setup_reports") return _iniValues.GetValueOrDefault("reports", "on") != "off";   // (that one stops both: SetupReport.cs Enabled)
            string lobby = _iniValues.GetValueOrDefault("lobby", OpenSmash.Core.OnlineSettings.Official);
            // (the Online rows: OpenSmash.Core.OnlineSettings, the same in every launcher. The official servers are relay
            // only: no Direct connections; the official lobby has no code and no server of one's own; the region is the
            // official lobby's - an install that names its own official server has none)
            if (s.Key is "name" or "net_ping" or "online_delay" or "direct" or "rooms_relay" or "max_ping" or "code" or "server" or "region" || s.Key.StartsWith("room_"))
                return OpenSmash.Core.OnlineSettings.Shown(s.Key, lobby, OwnOfficial());
            return true;
        }

        string ShownValue(Setting s)
        {
            if (s.Key == "preload_shaders") return "Compile shaders";
            if (s.Key == "game_files") return "Open setup";
            if (s.Key == "name" && AccountName != "") return AccountName;
            if (s.Key.StartsWith("arena_") || IsArenaRow(s.Key) && s.Action != null) return ArenaSettingButton(s.Key);
            string v = _iniValues.GetValueOrDefault(s.Key, s.Text || s.Slider || s.Values.Length == 0 ? "" : s.Values[0]);
            if (s.Key == "region" && Project != null && SettingDefaults.RegionShown(Project.Root, v) is { } region) return region;   // (an install's own official server)
            if (s.Key == "region" && v == OpenSmash.Core.ServerRegion.Auto && FileAnswers().Closest is { } closest) return UiLocale.Format("Closest ({0})", UiLocale.Text(closest));
            if (s.Slider) return v;
            if (s.Key == "room_password" && v != "") return "\u2022\u2022\u2022\u2022\u2022\u2022\u2022\u2022";   // (never shown, nor its length)
            if (s.Text) return v == "" ? SettingCatalog.Placeholder(s.Key) : v;
            if (s.Labels != null)
            {
                int i = Array.IndexOf(s.Values, v);
                if (i >= 0 && i < s.Labels.Length) return s.Labels[i];
            }
            return v;
        }

        int SectionStart(int tab)
        {
            int n = 0;
            for (int i = 0; i < tab && i < _settingsTabs.Length; i++)
                n += _settingsTabs[i].SettingKeys.Count(SettingVisible);
            return n;
        }

        Setting[] GetVisibleSettings()
        {
            var list = new List<Setting>();
            foreach (var tab in _settingsTabs)
                foreach (var key in tab.SettingKeys)
                {
                    var set = _settings.FirstOrDefault(s => s.Key == key);
                    if (set != null && SettingVisible(key)) list.Add(set);
                }
            return list.ToArray();
        }

        // Online mode's Yuzu room (Windows only): the launcher's own choice, kept in launcher.ini and never in online_server.txt,
        // which keeps the game's own line (_lobbyUnderRoom) - OpenSmash.Core.OnlineSettings.
        const string YuzuLobby = OpenSmash.Core.OnlineSettings.YuzuRoom;
        string _lobbyUnderRoom;
        public bool RoomMode => RoomsSupported && _iniValues.GetValueOrDefault("lobby") == YuzuLobby;
        // (the game's Online mode: what online_server.txt says, also while Yuzu room is chosen)
        string GameLobby() { string lobby = _iniValues.GetValueOrDefault("lobby", OpenSmash.Core.OnlineSettings.Official); return lobby == YuzuLobby ? _lobbyUnderRoom ?? OpenSmash.Core.OnlineSettings.Official : lobby; }
        static readonly string[] RoomFileKeys = { "room_server", "room_nickname", "room_format" };   // (room_password: never written)
        YuzuRoomSettings RoomRowSettings() => new() { Server = _iniValues.GetValueOrDefault("room_server", "").Trim(), Nickname = _iniValues.GetValueOrDefault("room_nickname", ""), Profile = _iniValues.GetValueOrDefault("room_format", "eden") };

        // The room's rows from config/yuzu_client.json, and Yuzu room as the Online mode when launcher.ini says so.
        void ReadRoomRows(string launcherIni)
        {
            YuzuRoomSettings saved;
            try { saved = YuzuRoomSettings.Load(Project.Root); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException) { saved = new YuzuRoomSettings(); }
            _iniValues["room_server"] = saved.Server; _iniValues["room_nickname"] = saved.Nickname; _iniValues["room_format"] = saved.Profile;
            _lobbyUnderRoom = null;
            if (RoomsSupported && OpenSmash.Core.OnlineSettings.RoomModeSaved(launcherIni)) { _lobbyUnderRoom = _iniValues["lobby"]; _iniValues["lobby"] = YuzuLobby; }
        }

        static string[] LobbyValues(bool hosting) => SettingDefaults.Choices["lobby"].Where(v => hosting || v != "host")
            .Concat(RoomsSupported ? new[] { YuzuLobby } : Array.Empty<string>()).ToArray();

        static string[] LobbyLabels(bool hosting)
        {
            var lobby = SettingCatalog.Get("lobby");   // (one label a value of SettingDefaults.Choices["lobby"])
            return lobby.Labels!.Where((_, i) => hosting || lobby.Values[i] != "host")
                .Concat(RoomsSupported ? new[] { "Yuzu room" } : Array.Empty<string>()).ToArray();
        }

        // (the settings files' reader and writer: OpenSmash.Core/IniFile.cs, shared with the Windows launcher)
        static string IniValue(string path, string section, string key) => OpenSmash.Core.IniFile.Value(path, section, key, last: section == "general");   // (controllers.ini: the last of two, as hle_pad.c)
        static string FirstLine(string path) => OpenSmash.Core.IniFile.FirstLine(path);
        static void SetIni(string path, string section, string key, string value) => OpenSmash.Core.IniFile.Set(path, section, key, value, every: true);
        static void SetFirstLine(string path, string value) => OpenSmash.Core.IniFile.SetFirstLine(path, value);

        // The files the Settings page shows, newest change first: the game's settings menu (Esc) writes the same ones.
        // (as the Windows launcher's SettingsFilesStamp; config/'s own files: the region, Auto's pick, the reports' switches)
        static readonly string[] SettingsFiles = { "display.ini", "controllers.ini", "online_server.txt", "online_direct.txt", "online_rooms_relay.txt", "online_name.txt", "online_delay.txt", "online_max_ping.txt", "launcher.ini" };
        int _settingsStamp;

        // (every file's date, not the newest one: an older copy put back or a file deleted is a change too)
        int SettingsFilesStamp()
        {
            var dates = new HashCode();
            var paths = SettingsFiles.Select(Project.ConfigFile)
                .Concat(new[] { "server_region.txt", "server_region_auto.txt", "crash_reports.txt", OpenSmash.Core.SetupReport.SettingFile, "yuzu_client.json",
                    OpenSmash.Core.CompleteSave.SettingFile, OpenSmash.Core.CompleteSave.UnlockSettingFile }.Select(n => Path.Combine(Project.Root, "config", n)));
            foreach (string path in paths)
            {
                try { dates.Add(File.GetLastWriteTimeUtc(path)); }   // (no file: 1601)
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            return dates.ToHashCode();
        }

        /// <summary>Back in front (after the game, whose settings menu writes the same files, or a text editor): the files
        /// are read again when they changed since the page read or wrote them, as the Windows launcher does on Activated.
        /// It read them only when Settings opened, so a page left open showed values the game had since changed. A change made here and not yet written (a private lobby still without its code) stays.</summary>
        internal void ReloadSettingsIfChanged()
        {
            if (Project == null || !_settingsLoaded || SettingsFilesStamp() == _settingsStamp) return;
            ReadSettingsAgain();
        }

        void KeepPending(Dictionary<string, string> pending) { foreach (var (key, value) in pending) { _iniValues[key] = value; _changedSettings.Add(key); } }

        // What is not written yet stays. A list or a text box that is open keeps what was typed or pointed at (closed without a
        // choice its row shows what the file says now); one whose row is gone goes with it.
        void ReadSettingsAgain()
        {
            var pending = _changedSettings.ToDictionary(k => k, k => _iniValues.GetValueOrDefault(k, ""));
            if (ReadSettingsOrKeep() != null) return;
            KeepPending(pending);
            if (pending.ContainsKey("window_size")) ListWindowSize();   // (a size typed here and not yet written)
            bool Gone(string row) => _settings.Any(s => s.Key == row) && (!SettingVisible(row) || !SettingOn(_settings.First(s => s.Key == row)));
            if (_editingKey != null && Gone(_editingKey)) { _editingKey = null; _settingEdit.IsVisible = false; }
            if (_openDropdownKey != null && Gone(_openDropdownKey)) _openDropdownKey = null;
            InvalidateVisual();
        }

        // A window size of the player's own stands first in its list.
        void ListWindowSize()
        {
            var size = _settings.First(s => s.Key == "window_size");
            // (only the one of now: at 21:9 the in-game menu writes a width of its own with every size, and they gathered here)
            size.Values = SettingDefaults.Choices["window_size"]; size.Labels = SettingCatalog.Get("window_size").Labels;
            if (size.Values.Contains(_iniValues["window_size"])) return;
            size.Values = new[] { _iniValues["window_size"] }.Concat(size.Values).ToArray();
            if (size.Labels != null) size.Labels = new[] { _iniValues["window_size"].Replace("x", " × ") }.Concat(size.Labels).ToArray();
        }

        bool PrivacyOff(string name)
        {
            try { string f = Path.Combine(Project.Root, "config", name); return File.Exists(f) && File.ReadAllText(f).Trim().StartsWith("off", StringComparison.OrdinalIgnoreCase); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        }

        void ReadSettings()
        {
            // (the room's password is this run's only, and a room row not yet complete enough to save is kept: read again, they stay)
            string roomPassword = _iniValues.GetValueOrDefault("room_password", "");
            var roomPending = RoomFileKeys.Where(_changedSettings.Contains).ToDictionary(k => k, k => _iniValues.GetValueOrDefault(k, ""));
            _iniValues.Clear();_changedSettings.Clear();_fileAnswers=null;
            _iniValues["room_password"] = roomPassword;
            string display = Project.ConfigFile("display.ini");
            string pads = Project.ConfigFile("controllers.ini");
            // A value the files don't have is the game's own default (SettingDefaults.cs, checked against the runtime); one the
            // game cannot use shows as what the game does instead, and stays in the file until the row is changed (SettingsAsGame.cs).
            string D(string key) => SettingsAsGame.Value(display, key);
            _iniValues["ui_language"] = D("ui_language");
            UiLocale.Select(_iniValues["ui_language"]);
            foreach (string key in new[] { "window", "width", "height", "pacing", "render_scale", "gpu", "hide_cursor", "overlay", "net_ping", "volume" })
                _iniValues[key] = D(key);
            // (typed by hand: shown as the game takes them. In any case, a word it does not know is its default, a size at least 320 x 180:
            // gpu_display.c parse_window, parse_pacing, load_once)
            foreach (string key in new[] { "window", "pacing" })
                if (Array.IndexOf(SettingDefaults.Choices[key], _iniValues[key] = _iniValues[key].ToLowerInvariant()) < 0) _iniValues[key] = SettingDefaults.Of(key);
            foreach (var (key, least) in new[] { ("width", 320), ("height", 180) })
                _iniValues[key] = Math.Max(least, int.TryParse(_iniValues[key], out int n) ? n : 0).ToString(System.Globalization.CultureInfo.InvariantCulture);
            string volume = OpenSmash.Core.IniFile.Value(display, null, "volume") ?? "";
            if (volume == "" && OpenSmash.Core.FirstVolume.Starts(Project)) _iniValues["volume"] = OpenSmash.Core.FirstVolume.Percent;   // (as Install will write it)
            _volumeUnset = volume == "" || _iniValues["volume"] == "100" && IniValue(Project.ConfigFile("launcher.ini"), "opensmash", "volume_set") != "1";   // (MenuSounds.cs)
            _iniValues["window_size"] = _iniValues["width"] + "x" + _iniValues["height"];
            _iniValues["renderer"] = SettingDefaults.RendererShown(D("renderer"), OpenSmash.Core.IniFile.Value(display, null, "renderer_menu", last: true));   // (#429)
            if (RowsOf == DesktopPlatform.MacOS && _iniValues["renderer"] == "direct3d11") _iniValues["renderer"] = "auto";   // (the same there)
            // (the in-game menu's own settings: SettingDefaults.MenuTable)
            _iniValues["language"] = SettingDefaults.Language(D("language"));
            _iniValues["aspect"] = D("aspect");
            _wideOnline = SettingsAsGame.Used("net_ping", OpenSmash.Core.IniFile.Value(display, null, "experimental_ultrawide_online", last: true) ?? "0") != "0";   // (a number that is not 0, as net_ping)
            string delayFile = Project.ConfigFile("online_delay.txt");
            _iniValues["online_delay"] = SettingDefaults.OnlineDelay(File.Exists(delayFile) ? FirstLine(delayFile) : SettingDefaults.OfFile("online_delay.txt"));
            string maxPingFile = Project.ConfigFile("online_max_ping.txt");
            _iniValues["max_ping"] = SettingDefaults.MaxPing(File.Exists(maxPingFile) ? FirstLine(maxPingFile) : SettingDefaults.OfFile("online_max_ping.txt"));
            _iniValues["keyboard_player"] = SettingsAsGame.Used("keyboard_player", IniValue(pads, "general", "keyboard_player") ?? SettingDefaults.Of("keyboard_player"));
            // (controllers in the background: no row here; what the game's menu or an earlier launcher saved stays as it is)
            _iniValues["menu_sounds"] = SoundsOn ? "on" : "off";   // (MenuSounds.cs)
            // online_server.txt is the truth (the game's settings menu writes it too); launcher.ini only remembers the
            // code and the server typed here, for when that choice is picked again.
            string serverFile = Project.ConfigFile("online_server.txt");
            // (no file, or no line: the official lobby, the launchers' default - OpenSmash.Core.OnlineSettings; written below)
            string line = File.Exists(serverFile) ? FirstLine(serverFile) : "";
            bool unset = string.IsNullOrWhiteSpace(line);
            if (unset) line = OpenSmash.Core.OnlineSettings.Official;
            // (HDR's Quickplay code is not a private lobby of the player's: after an HDR game it is in the file until the next other start)
            var (lobby, code, server) = SettingDefaults.LobbyFromLine(OpenSmash.Core.HdrQueue.PlayersLine(Project.Root, line));
            string launcherIni = Project.ConfigFile("launcher.ini");
            _iniValues["lobby"] = lobby;
            _iniValues["code"] = code != "" || lobby is "host" or "custom" ? code : IniValue(launcherIni, "opensmash", "code") ?? "";
            string savedServer = IniValue(launcherIni, "opensmash", "server") ?? "";
            if (SettingDefaults.MeansPublicLobby(savedServer)) savedServer = "";   // (issue #389: an old public lobby, not "your own server")
            _iniValues["server"] = server != "" ? server : savedServer;
            // (the gone North American lobby's address still in online_server.txt: written as what it means, so no launcher puts it back; issue #389)
            if (File.Exists(serverFile) && SettingDefaults.IsOldLobbyLine(line))
                try { SetFirstLine(serverFile, SettingDefaults.LineFromLobby(lobby, code, server)); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            string directFile = Project.ConfigFile("online_direct.txt");
            string direct = File.Exists(directFile) ? FirstLine(directFile) : SettingDefaults.OfFile("online_direct.txt");
            _iniValues["direct"] = direct.StartsWith("off", StringComparison.OrdinalIgnoreCase) ? "off" : "on";
            _iniValues["rooms_relay"] = OpenSmash.Core.OnlineSettings.RoomsRelay(FirstLine(Project.ConfigFile(OpenSmash.Core.OnlineSettings.RoomsRelayFile)));
            _iniValues["name"] = FirstLine(Project.ConfigFile("online_name.txt"));
            // ("auto", no file and a region that is none: Closest)
            _iniValues["region"] = OpenSmash.Core.ServerRegion.Setting(Project.Root);
            // (Privacy: config/crash_reports.txt and setup_reports.txt, "off" stops each; no file is on, as on Windows)
            _iniValues["reports"] = PrivacyOff(OpenSmash.Core.SetupReport.CrashSettingFile) ? "off" : "on";
            _iniValues["setup_reports"] = OpenSmash.Core.SetupReport.SettingOn(Project.Root) ? "on" : "off";
            _iniValues["telemetry"] = OpenSmash.Core.PerfReport.Enabled(Project.Root) ? "on" : "off";
            // (the save before each start: OpenSmash.Core CompleteSave.cs, on with no file)
            _iniValues["complete_save"] = OpenSmash.Core.CompleteSave.SettingOn(Project.Root) ? "on" : "off";
            _iniValues["unlock_fighters"] = OpenSmash.Core.CompleteSave.UnlockSettingOn(Project.Root) ? "on" : "off";
            // (what the lobby choice does not use, shown reset: an official lobby's leftover code, server or Direct
            // connections from an older launcher's files - the game's line has none of them; an unset line is written
            // below as the official lobby)
            OpenSmash.Core.OnlineSettings.Normalize(_iniValues);
            if (unset) _changedSettings.Add("lobby");
            ReadRoomRows(launcherIni);
            foreach (var (key, value) in roomPending) { _iniValues[key] = value; _changedSettings.Add(key); }
            // (hosting is the Host / Join button's: listed only while the game's menu has it set)
            var lobbyRow = _settings.First(s => s.Key == "lobby");
            lobbyRow.Values = LobbyValues(GameLobby() == "host");
            lobbyRow.Labels = LobbyLabels(GameLobby() == "host");
            foreach (string key in new[] { "gpu", "language", "aspect" })   // (a value typed by hand that the list lacks: shown as it is)
            {
                var row = _settings.First(s => s.Key == key);
                if (!row.Values.Contains(_iniValues[key]))
                {
                    row.Values = row.Values.Append(_iniValues[key]).ToArray();
                    row.Labels = row.Labels.Append(_iniValues[key]).ToArray();
                }
            }
            ArenaFillValues();   // (SSBU Arena's rows: not from a file of OpenSmash's)
            _settingsLoaded = true;
            _settingsStamp = SettingsFilesStamp();
            ListWindowSize();
            var scale = _settings.First(s => s.Key == "render_scale");
            if (!scale.Values.Contains(_iniValues["render_scale"]))
            {
                scale.Values = scale.Values.Append(_iniValues["render_scale"]).ToArray();
                scale.Labels = scale.Labels.Append(_iniValues["render_scale"]).ToArray();
            }
            if (_changedSettings.Count > 0)   // (the official lobby of an unset file, the stale values reset)
                try { WriteSettingsFiles(); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        void WriteSettingsFiles()
        {
            string lobby = GameLobby();   // (never Yuzu room: online_server.txt is the game's)
            string code = _iniValues.GetValueOrDefault("code", "").Replace(" ", "");
            string host = _iniValues.GetValueOrDefault("server", "").Trim();
            // (a private lobby needs its code, a server of one's own its host:port: until then the game's file keeps the
            // last complete choice - never a made-up address)
            bool serverReady = MissingOnline(lobby, code, host) == null;
            // Only what was changed here since the files were read: the game's own settings menu (Esc) writes these
            // files too, while the launcher waits for the game to close.
            string display = Project.ConfigFile("display.ini"), pads = Project.ConfigFile("controllers.ini");
            foreach (string key in new[] { "window", "width", "height", "pacing", "render_scale", "gpu", "renderer", "hide_cursor", "overlay", "net_ping", "volume", "language", "aspect" })
                if (_changedSettings.Contains(key)) SetIni(display, null, key, _iniValues.GetValueOrDefault(key, SettingDefaults.Of(key)));
            // (as the in-game menu writes it, so an older launcher's "renderer = d3d11" later still means this choice: runtime/gpu_display.c, #429)
            if (_changedSettings.Contains("volume")) { SetIni(Project.ConfigFile("launcher.ini"), "opensmash", "volume_set", "1"); _volumeUnset = false; }   // (MenuSounds.cs)
            if (_changedSettings.Contains("renderer")) SetIni(display, null, "renderer_menu", _iniValues.GetValueOrDefault("renderer", SettingDefaults.Of("renderer")));
            if (_changedSettings.Contains("online_delay")) SetFirstLine(Project.ConfigFile("online_delay.txt"), _iniValues.GetValueOrDefault("online_delay", SettingDefaults.OfFile("online_delay.txt")));
            if (_changedSettings.Contains("max_ping")) SetFirstLine(Project.ConfigFile("online_max_ping.txt"), _iniValues.GetValueOrDefault("max_ping", SettingDefaults.OfFile("online_max_ping.txt")));
            if (_changedSettings.Contains("keyboard_player")) SetIni(pads, "general", "keyboard_player", _iniValues.GetValueOrDefault("keyboard_player", SettingDefaults.Of("keyboard_player")));
            bool serverChanged = _changedSettings.Overlaps(["lobby", "code", "server"]);
            if (serverReady && serverChanged) SetFirstLine(Project.ConfigFile("online_server.txt"), SettingDefaults.LineFromLobby(lobby, code, host));
            if (_changedSettings.Contains("name")) SetFirstLine(Project.ConfigFile("online_name.txt"), _iniValues.GetValueOrDefault("name", "").Trim());
            if (_changedSettings.Contains("direct")) SetFirstLine(Project.ConfigFile("online_direct.txt"), _iniValues.GetValueOrDefault("direct", SettingDefaults.OfFile("online_direct.txt")));
            if (_changedSettings.Contains("rooms_relay")) SetFirstLine(Project.ConfigFile(OpenSmash.Core.OnlineSettings.RoomsRelayFile), _iniValues.GetValueOrDefault("rooms_relay", OpenSmash.Core.OnlineSettings.RoomsRelayDefault));
            if (_changedSettings.Contains("reports"))
            {
                Directory.CreateDirectory(Path.Combine(Project.Root, "config"));
                File.WriteAllText(Path.Combine(Project.Root, "config", OpenSmash.Core.SetupReport.CrashSettingFile), _iniValues.GetValueOrDefault("reports", "on") == "off" ? "off\n" : "on\n");
            }
            if (_changedSettings.Contains("setup_reports")) OpenSmash.Core.SetupReport.SetSetting(Project.Root, _iniValues.GetValueOrDefault("setup_reports", "on") != "off");
            if (_changedSettings.Contains("telemetry")) OpenSmash.Core.PerfReport.SetEnabled(Project.Root, _iniValues.GetValueOrDefault("telemetry", "on") != "off");
            if (_changedSettings.Contains("complete_save")) OpenSmash.Core.CompleteSave.SetSetting(Project.Root, _iniValues.GetValueOrDefault("complete_save", "on") != "off");
            if (_changedSettings.Contains("unlock_fighters")) OpenSmash.Core.CompleteSave.SetUnlockSetting(Project.Root, _iniValues.GetValueOrDefault("unlock_fighters", "on") != "off");
            bool regionChanged = _changedSettings.Contains("region"), rendererChanged = _changedSettings.Contains("renderer");
            if (regionChanged) OpenSmash.Core.ServerRegion.SetSetting(Project.Root, _iniValues.GetValueOrDefault("region", OpenSmash.Core.ServerRegion.Auto));
            string launcherIni = Project.ConfigFile("launcher.ini");
            // (the room's rows: config/yuzu_client.json once all three are valid - YuzuRoomSettings.Save; until then kept here,
            // as a half-typed server of one's own is, and Play says what is missing)
            bool roomPending = false;
            if (_changedSettings.Overlaps(RoomFileKeys))
            {
                var room = RoomRowSettings();
                roomPending = room.Validate() != null;
                if (!roomPending) room.Save(Project.Root);
            }
            _changedSettings.Clear();   // (written: the game's later changes stay)
            _settingsStamp = SettingsFilesStamp();   // (what was just written is what the page shows)
            if (roomPending) _changedSettings.UnionWith(RoomFileKeys);
            if (rendererChanged) RendererChanged?.Invoke();
            if (regionChanged) RegionChangedRequested?.Invoke();   // (MainWindow.Discord.cs: measured when Auto, the lobby asked again)
            if (serverChanged && !serverReady) _changedSettings.UnionWith(["lobby", "code", "server"]);
            // (only when changed here: a stale copy once hid the lobby the game's menu had picked)
            if (serverChanged)
            {
                // (a code or a server reset by the lobby choice is reset in the remembered copy too: none comes back stale)
                if (lobby != "host" && (code != "" || !string.IsNullOrEmpty(IniValue(launcherIni, "opensmash", "code")))) SetIni(launcherIni, "opensmash", "code", code);
                if (host != "" || !string.IsNullOrEmpty(IniValue(launcherIni, "opensmash", "server"))) SetIni(launcherIni, "opensmash", "server", host);
            }
        }
}
