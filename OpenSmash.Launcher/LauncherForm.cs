using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Web.WebView2.Core;

namespace OpenSmash.Launcher
{
    // ============================================================================
    // LauncherForm: Dusklight-style launcher with installer flow
    // ============================================================================
    public partial class LauncherForm : Form
    {
        // ---------------------------------------------------------------------------
        // Colours (shared with the installer, see Theme)
        static Color C_BG      => Theme.Bg;
        static Color C_TEXT    => Theme.Text;
        static Color C_MUTED   => Theme.Muted;
        static Color C_DIM     => Theme.Dim;
        static Color C_ACCENT  => Theme.Accent;
        static Color C_ACCENT2 => Theme.Accent2;
        static readonly Color C_READY   = Theme.Ready;
        static readonly Color C_BAD     = Theme.Bad;
        static readonly Color C_LINE    = Theme.Line;
        static readonly Color C_OK      = Theme.Ready;

        // Shared HttpClient for all network requests
        static readonly HttpClient _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        static LauncherForm() { _httpClient.DefaultRequestHeaders.Add("User-Agent", "OpenSmash-Launcher/1.0"); }

        const string UpdateRepo = "OpenSmash-Ultimate/OpenSmash-Ultimate";
        const string UpdateApi = "https://api.github.com/repos/" + UpdateRepo;

        // ---------------------------------------------------------------------------
        // Paths & state
        readonly string _workDir;
        readonly string _repo;
        readonly string _buildDir;
        readonly string _modsDir;
        readonly string _skylineDir;
        readonly string _pluginsDir;
        readonly string _iniPath;
        readonly string _statePath;
        readonly string _pluginsPath;
        string _pythonExe;
        string GameBuildPendingPath => Path.Combine(_repo, "config", "update-game-build.pending");
        string LauncherBuildPendingPath => Path.Combine(_repo, "config", "update-launcher-build.pending");

        readonly ResolutionSetting _resolutionSetting = new ResolutionSetting();

        string _version = "";
        bool _built = false;
        int _plugins = 0;
        string _rendererIni = "";   // display.ini's renderer, as RefreshInfo last read it
        List<ModInfo> _mods = new();
        bool _modsModded;
        bool _modsChecked;
        bool _modsBusy;
        bool _startingPlay;
        string _pluginBuildReason = "";
        string _vanillaBuildReason = "";   // (os_mods status: needs_build_vanilla, the link Play without mods needs)
        readonly Dictionary<string, Image> _modThumbs = new();
        readonly HashSet<string> _openGroups = new();
        readonly HashSet<string> _knownGroups = new();
        List<ModLine> _modLines = new();
        List<(string Name, string Version, bool Fetched, string Status, string Source)> _stdPlugins = new();
        string _view = "play"; // play (0.6.0: the first page), news, mods, mods_browser, setup_modding, presets, competitive (PROFILE), settings
        readonly Stack<string> _navBack = new();
        int _sel = 0;
        string _hover = "";
        string _pressed = "";
        bool _keys = false;
        int _modScroll = 0;
        Dictionary<string, string> _iniValues = new();
        readonly HashSet<string> _changed = new();   // settings changed here since ReadSettings: the only ones written

        // WebView2 for MOSAIC marketplace
        WebView2 _marketplaceWebView;
        bool _marketplaceInitialized = false;
        bool _marketplaceDetail = false;
        string _marketplaceError = "";
        
        // Modding setup
        bool _setupModding = false;
        int _setupProgress = 0;
        string _setupStep = "";
        string _setupLog = "";
        string _setupMode = ""; // "scratch" or "import"
        bool _maintenanceBuildUi;
        bool _maintenanceRestartRequested;
        float _maintenanceFrac = -1;
        string _maintenanceDetail = "";
        string _maintenanceEta = "";
        readonly List<string> _maintenanceLog = new();
        Process? _maintenanceProcess;

        // Play (mods) or Vanilla (the game's own data and no mods: mods.play_vanilla); both start build\ssbu.exe. Remembered in build\launch_mode.txt.
        string _launchMode = "mods";
        Task<bool> _prepInflight;   /* mod convert + hook install, shared by launcher startup and Play */
        bool _playQueued;

        // A mod dropped straight into mods\ while OpenSmash was closed: it is not in mods.json yet,
        // so its plugin has not been built. The boot prompt offers to do that.
        bool _newModsPrompt;
        bool _newModsPending;
        bool _newModsBusy;
        readonly List<string> _newMods = new();

        // A newer commit on GitHub's main. Checked when the window opens and from the Update tab.
        bool _updateChecking, _updateApplying, _updatePromptPending;
        string _updateState = "idle";   // idle, checking, uptodate, available, error, updating
        string _updateMessage = "";
        string _updateDetail = "";
        string _updateLocal = "";
        string _updateHead = "";
        string _updateRefName = "main";   // what the check compared with: the latest release's tag, or main
        bool _updateCheckUnavailable;     // the last check could not ask GitHub (no network, its hourly limit): nothing known
        int _updateBehind;

        // While any of these run, Play is greyed out so two jobs cannot overlap.
        bool Busy => _yuzuPage?.IsBusy == true || _modsBusy || _setupModding || _pluginBuildUi || _loadOn || _startingPlay || _newModsBusy
            || _updateApplying || _marketplaceInstalling.Count > 0 || _maintenanceBuildUi || _shaderClearing
            || ArenaPlayBusy;   // (SSBU Arena's PLAY: the two games never run together - LauncherForm.Arena.cs)

        bool _rebuildPrompt;
        bool _sharePrompt;
        string _shareKeyHot = "";   // (the mod list box's button chosen with the arrows)
        bool _checkModsPrompt;
        string _checkModsText = "";
        List<(string gb, string file, string title)> _checkModsUpdates = new();

        // Game overlay state
        Process _gameProcess;
        bool _loadOn;
        string _loadLabel = "";
        float _loadProgress = -1;          // 0..1, or -1 while the length is not known yet
        bool _pluginBuildUi;
        float _pluginFrac = -1;            // 0..1, or -1 before the build has a length
        string _pluginDetail = "";
        string _pluginEta = "";
        bool _shaderPrompt;
        double _shaderPromptAt;
        bool _shaderUi;
        float _shaderFrac = -1;
        string _shaderDetail = "";
        string _shaderEta = "";
        Process? _shaderProc;
        bool _gameLaunched = false;
        bool _gameReady = false;
        bool _waitingForGame = false;

        // Settings dropdown state
        string _openDropdownKey = null;
        int _dropdownHoverIndex = -1;
        int _lastClickX = 0;
        float _volTrackX, _volTrackW, _volTrackY, _volTrackH;
        bool _volTrackValid;
        bool _volDragging;
        TextBox _settingEdit;
        string _editingKey;
        bool _settingsLoaded;
        readonly Dictionary<string, Rectangle> _editRects = new();

        // No-mods setup prompt, and the same card for a plugin that still needs building.
        bool _showSetupPrompt = false;
        bool _pluginPrompt;
        string _pluginPromptKind = "update";   // "update": link the game. "refresh": rebuild a plugin DLL.
        string _pluginPromptText = "";
        string _pluginRefreshReason = "";
        TaskCompletionSource<string> _pluginPromptWait;

        // Emulator import state
        List<EmulatorInfo> _foundEmulators = new();
        int _importSel = 0;

        // Fonts
        Font _fDisplay, _fMenu, _fUI, _fSmall, _fMono;
        Image _logo;

        async void OnUiLanguageChanged()
        {
            ClearScaleCaches();
            Invalidate(true);
            if (_marketplaceWebView?.CoreWebView2 is { } core)
            {
                try { await core.ExecuteScriptAsync(UiLocale.WebScript + "window.__opensmashSetLocale && window.__opensmashSetLocale(window.__opensmashLocale);"); }
                catch (InvalidOperationException) { } // The pane may be closing while its script completes.
            }
        }

        // Hit-testing
        List<Hit> _hits = new();

        // ---------------------------------------------------------------------------
        public LauncherForm(string workDir, string repo, string buildDir, bool preview = false)
        {
            _workDir = workDir;
            _repo = repo;
            UiLocale.Initialize(repo);
            UiLocale.Changed += OnUiLanguageChanged;
            Disposed += (_, _) => UiLocale.Changed -= OnUiLanguageChanged;
            _buildDir = buildDir;
            _modsDir = Path.Combine(repo, "mods");
            LoadInstantMods();
            _skylineDir = Path.Combine(repo, "sd", "atmosphere", "contents", "01006A800016E000");
            _pluginsDir = Path.Combine(repo, "skyline", "plugins");
        // Migrate legacy subsdk9 location (sd/ultimate/skyline/exefs) to the
        // layered-fs exefs folder the game actually loads (sd/atmosphere/.../exefs).
        try
        {
            string legacy = Path.Combine(repo, "sd", "ultimate", "skyline", "exefs", "subsdk9");
            string target = Path.Combine(_skylineDir, "exefs", "subsdk9");
            if (File.Exists(legacy) && !File.Exists(target))
            {
                Directory.CreateDirectory(Path.Combine(_skylineDir, "exefs"));
                File.Copy(legacy, target, true);
            }
        }
        catch { }
            _iniPath = Path.Combine(buildDir, "config", "graphics.ini");
            _statePath = Path.Combine(buildDir, "state.json");
            _pluginsPath = Path.Combine(buildDir, "work", "plugin_bin", "plugins.txt");

            _pythonExe = ModManagerProcess.FindPython(repo, buildDir);

            // Window setup
            Text = "OpenSmash-Ultimate";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = C_BG;
            DoubleBuffered = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            MinimizeBox = true;
            MaximizeBox = false;
            ShowInTaskbar = true;

            // Load icon
            try
            {
                string icoPath = Path.Combine(workDir, "opensmash.ico");
                if (File.Exists(icoPath)) Icon = new Icon(icoPath);
            }
            catch { }

            ClientSize = Theme.WindowSize();
            // Resizable from its edges and corners (WndProc below), kept 16:9 - everything is drawn from the height.
            float minScale = Theme.MonitorScale(Screen.PrimaryScreen!);
            MinimumSize = new Size(Math.Min(ClientSize.Width, (int)(854 * minScale)), Math.Min(ClientSize.Height, (int)(480 * minScale)));
            // Moved to a monitor with other scaling: take the size Windows suggests; the drawing follows the height.
            DpiChanged += (s, e) => { Bounds = e.SuggestedRectangle; Invalidate(); };
            // Borderless forms sometimes skip the taskbar until clicked; APPWINDOW forces the button.
            // (CreateParams override below.)

            // Load logo
            try
            {
                string logoPath = Path.Combine(workDir, "emblem.png");
                if (File.Exists(logoPath)) _logo = Image.FromFile(logoPath);
            }
            catch { }

            // Fonts
            _fDisplay = NewFont("Bahnschrift SemiBold Condensed", 1);
            _fMenu = NewFont("Bahnschrift SemiBold Condensed", 1);
            _fUI = NewFont("Segoe UI", 1);
            _fSmall = NewFont("Segoe UI", 1);
            _fMono = NewFont("Consolas", 1);

            // Events
            Paint += PaintGuard.Wrap(OnPaint, "launcher");   // (a paint GDI+ refuses is skipped: PaintGuard.cs)
            MouseMove += OnMouseMove;
            MouseLeave += OnMouseLeave;
            MouseDown += OnMouseDown;
            MouseUp += OnMouseUp;
            MouseWheel += OnMouseWheel;
            KeyDown += OnKeyDown;
            KeyPress += OnModsKeyPress;
            FormClosing += (s, e) => 
            { 
                if (_yuzuPage?.IsBusy == true) { e.Cancel = true; return; }
                if (BootCloseRefused()) { e.Cancel = true; return; }   // (0.6.0: the start screen's update runs)
                _bootChoice?.TrySetResult(false);
                CommitEdit();
                PersistSettings();
                CommunityStop();
                ArenaClosing();   // (LauncherForm.Arena.cs: a PLAY of SSBU Arena still starting is stopped)
                // Only kill the game if the launcher is closing without having
                // launched it (Play sets _waitingForGame and lets it run on).
                if (!_waitingForGame && _gameProcess != null && !_gameProcess.HasExited)
                {
                    GameFolder.Close(_gameProcess);   // (WM_CLOSE first: a clean end, then Kill)
                }
                if (_shaderProc != null && !_shaderProc.HasExited)
                {
                    try { _shaderProc.Kill(entireProcessTree: true); } catch { }
                }
                if (!_maintenanceRestartRequested && _maintenanceProcess != null && !_maintenanceProcess.HasExited)
                {
                    try { _maintenanceProcess.Kill(entireProcessTree: true); } catch { }
                }
            };
            // Back in front (after the game, whose settings menu writes the same files, or a text editor): the files are
            // read again, so the page and the renderer chip show what the game will use.
            Activated += (s, e) =>
            {
                NewsReadReload();
                if (_view == "mods" && !Busy) UpdateMods();   // (2026-12-20: mods put in the folder by hand show up; there is no REFRESH any more)
                if (_settingsLoaded) { ReloadSettingsIfChanged(); return; }
                string before = _rendererIni;
                ReadRendererIni();
                if (before != _rendererIni) Invalidate();
            };
            Shown += async (s, e) =>
            {
                if (preview) return; // UI tests render without startup tasks or network access.
                if (TryResumePendingLauncherBuild()) return;
                // (0.6.0) a release copy: the forced update's start screen first (LauncherForm.ForcedUpdate.cs), the rest after it
                if (ForcedUpdate)
                {
                    await BootUpdateAsync();
                    if (IsDisposed || _closingForUpdate) return;
                }
                AskShadersIfNeeded();
                _ = EnsureOwnPythonAsync();   // (not awaited: the launcher does not wait for pip, nor stop if it fails)
                UpdateMods();
                ScanForNewMods();
                if (_updateState == "idle") _ = CheckUpdatesAtBootAsync();   // (the start screen made the check already)
                // (an online_server.txt without a line: the official lobby, the default - OpenSmash.Core.OnlineSettings)
                OpenSmash.Core.OnlineSettings.EnsureLine(GameFolder.ConfigFile(_repo, "online_server.txt"));
                DiscordInit();   // (LauncherForm.Discord.cs: the account, refreshed if it expired)
                CommunityInit();   // (LauncherForm.Community.cs: the home page's right column, and Rich Presence)
                ArenaInit();   // (LauncherForm.Arena.cs: the Play page's RANKED card, Settings > SSBU Arena)
                _ = NoticesInitAsync();   // (LauncherForm.Notices.cs: the news, and the NEWS page of the header)
            NewsPageWatchStart();     // (the same file: the game's news button asking for the RANKED card)
                // The marketplace browser is heavy. Let the boot animation finish before it starts.
                await Task.Delay(1100);
                await InitializeMarketplaceWebView();
            };

            // Initial data
            RefreshInfo();
            LoadLaunchMode();
            LoadLastMode();   // (LauncherForm.PlayMenu.cs: the card last played, marked)
            PresetsReload();   // (LauncherForm.Presets.cs)

            // (the rows, their names, choices and help: SettingCatalog.cs, shared with OpenSmash.Avalonia; the tabs with no rows are this launcher's own pages)
            // Five everyday tabs at the left; Manage install (Update, DLC, Storage) set apart at the right.
            // Tabs that share a Group are one pill on the strip, with their own row under it (LauncherForm.SettingsTabs.cs).
            SettingTab Rows(string tab) => new SettingTab { Name = tab, SettingKeys = SettingCatalog.Keys(tab, SettingLaunchers.WinForms) };
            SettingTab Page(string name) => new SettingTab { Name = name, SettingKeys = Array.Empty<string>() };
            SettingTab In(SettingTab t, string? group, bool side = false, string? label = null) { t.Group = group; t.Side = side; t.Label = label; return t; }
            _settingsTabs = new[]
            {
                Rows("Game"),   // (0.6.0: the complete save rows, OpenSmash.Core CompleteSave.cs)
                Rows("Display & Graphics"),
                Rows("Controls"),
                Rows("Online"),   // (Online mode's "Yuzu room" choice lists the room's rows, and Play opens the room page: LauncherForm.Yuzu.cs; "direct": This network (LAN) only - the official lobbies are relay only)
                Rows("Privacy"),
                In(Page("Update"), ManageInstallGroup, side: true),
                In(Page("DLC"), ManageInstallGroup, side: true),   // (LauncherForm.Dlc.cs: add DLC after the install)
                In(Page("Storage"), ManageInstallGroup, side: true),
            };

            _settings = SettingCatalog.For(SettingLaunchers.WinForms).Select(SettingRow).ToArray();
            // (filled here: the interface languages this launcher carries, and the lobby list - "host" only while the game's menu has it set)
            var language = _settings.First(s => s.Key == "ui_language");
            language.Values = UiLocale.Codes;
            language.Labels = UiLocale.Names;
            var lobbyList = _settings.First(s => s.Key == "lobby");
            lobbyList.Values = LobbyValues(false);
            lobbyList.Labels = LobbyLabels(false);
            _settingEdit = new TextBox
            {
                Visible = false,
                BorderStyle = BorderStyle.None,
                Multiline = true,
                WordWrap = false,
                AcceptsReturn = false,
                AutoSize = false,
                Font = new Font("Segoe UI", 15, FontStyle.Regular, GraphicsUnit.Pixel),
                BackColor = Color.FromArgb(18, 18, 20),
                ForeColor = Theme.Text,
                MaxLength = 64,
                Cursor = Cursors.IBeam,
            };
            _settingEdit.Leave += (s, e) => CommitEdit();
            _settingEdit.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Escape) { CommitEdit(); e.SuppressKeyPress = true; }
            };
            Controls.Add(_settingEdit);
            LoadTheme();   // (Settings > Theme's colors before the first paint: LauncherForm.Theme.cs)
        }
        
        // ---------------------------------------------------------------------------
        // Font helper
        Font NewFont(string name, float px)
        {
            var families = FontFamily.Families.Select(f => f.Name).ToHashSet();
            if (!families.Contains(name)) name = "Segoe UI";
            return new Font(name, px, FontStyle.Regular, GraphicsUnit.Pixel);
        }

        Font FDisplay(float px) => Theme.Display(px);
        Font FBody(float px, bool bold = false) => Theme.Body(px, bold);

        // ---------------------------------------------------------------------------
        // Data refresh
        void RefreshInfo()
        {
            _version = GameFolder.Version(_repo);
            _built = GameFolder.IsBuilt(_repo);
            _plugins = 0;
            if (Directory.Exists(_pluginsDir))
                _plugins = Directory.GetFiles(_pluginsDir, "*.nro").Length;
            ReadRendererIni();
        }

        // The renderer the game will start with, for the chip before the Settings page has read the files.
        void ReadRendererIni()
        {
            try
            {
                string display = GameFolder.ConfigFile(_repo, "display.ini");
                _rendererIni = SettingDefaults.RendererShown(IniValue(display, "", "renderer"), IniValue(display, "", "renderer_menu"));
            }
            catch { _rendererIni = ""; }
        }

        // The renderer the launcher starts with, from display.ini (the child clears environment overrides).
        string RendererAsked()
        {
            string v = _settingsLoaded ? _iniValues.GetValueOrDefault("renderer", "") : _rendererIni;
            return SettingDefaults.Renderer(v);
        }
        // (the old home page's chip, 0.6.0: in the status strip on PLAY)
        string RendererChip() => RendererAsked() switch { "vulkan" => "VULKAN RENDERER", "direct3d11" => "D3D11 RENDERER", _ => "AUTO RENDERER" };


        int _modsGen;

        void UpdateMods() { _ = RefreshMods(); }

        Task<bool> RefreshMods()
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int gen = System.Threading.Interlocked.Increment(ref _modsGen);
            Task.Run(() =>
            {
                int code = 1;
                string output = "";
                try { code = RunPython(new[] { Path.Combine(_repo, "tools", "os_mods.py"), "status" }, out output); }
                catch { done.TrySetResult(false); return; }
                try
                {
                    BeginInvoke(() =>
                    {
                        if (gen == _modsGen && !IsDisposed) ApplyModStatus(code, output);
                        done.TrySetResult(true);
                    });
                }
                catch (InvalidOperationException) { done.TrySetResult(false); }
            });
            return done.Task;
        }

        string ModStatusCachePath() => Path.Combine(_buildDir, "work", "modstatus.json");

        // The full status check walks every mod, so it arrives late. Paint the saved
        // list (or mods.json) before the window is shown, then let status refresh it.
        void LoadInstantMods()
        {
            string cache = ModStatusCachePath();
            string index = Path.Combine(_modsDir, "mods.json");
            try
            {
                bool cacheFresh = File.Exists(cache) &&
                    (!File.Exists(index) || File.GetLastWriteTimeUtc(cache) >= File.GetLastWriteTimeUtc(index));
                if (cacheFresh)
                {
                    ApplyModStatus(0, File.ReadAllText(cache), persist: false);
                    return;
                }
            }
            catch { }
            SeedModsFromIndex();
        }

        void SeedModsFromIndex()
        {
            string index = Path.Combine(_modsDir, "mods.json");
            if (!File.Exists(index)) return;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(index));
                var root = doc.RootElement;
                if (!root.TryGetProperty("mods", out var mods) || mods.ValueKind != JsonValueKind.Object) return;
                var order = new List<string>();
                if (root.TryGetProperty("order", out var ord) && ord.ValueKind == JsonValueKind.Array)
                {
                    foreach (var n in ord.EnumerateArray())
                        if (n.ValueKind == JsonValueKind.String) order.Add(n.GetString() ?? "");
                }
                foreach (var prop in mods.EnumerateObject())
                    if (!order.Contains(prop.Name)) order.Add(prop.Name);
                var list = new List<ModInfo>();
                foreach (string name in order)
                {
                    if (name.Length == 0 || !mods.TryGetProperty(name, out var m) || m.ValueKind != JsonValueKind.Object) continue;
                    string title = GetString(m, "title");
                    string gb = "";
                    if (m.TryGetProperty("gamebanana", out var g))
                        gb = g.ValueKind == JsonValueKind.Number ? g.GetInt64().ToString() : g.GetString() ?? "";
                    list.Add(new ModInfo
                    {
                        Name = name,
                        Title = title.Length > 0 ? title : name,
                        Enabled = !m.TryGetProperty("enabled", out var en) || en.ValueKind != JsonValueKind.False,
                        Author = GetString(m, "author"),
                        Category = GetString(m, "category"),
                        GamebananaId = gb,
                    });
                }
                _mods = list;
                BuildModLines();
                _modsChecked = true;
            }
            catch { }
        }

        // ---------------------------------------------------------------------------
        // Mods copied into mods\ by hand (Explorer, a ZIP, another PC).
        string KnownModsPath() => Path.Combine(_buildDir, "work", "known_mods.txt");

        void ScanForNewMods()
        {
            try
            {
                if (!Directory.Exists(_modsDir)) return;
                var present = Directory.GetDirectories(_modsDir)
                    .Select(Path.GetFileName)
                    .Where(n => !string.IsNullOrEmpty(n) && !n!.StartsWith(".")
                        && !n.EndsWith(".hdr-old", StringComparison.OrdinalIgnoreCase))   // (tools/hdr.py's copy while it swaps HDR)
                    .Select(n => n!)
                    .ToList();
                var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string listPath = KnownModsPath();
                bool seeded = File.Exists(listPath);
                if (seeded)
                {
                    foreach (string line in File.ReadAllLines(listPath))
                    {
                        string n = line.Trim();
                        if (n.Length > 0 && present.Contains(n, StringComparer.OrdinalIgnoreCase)) known.Add(n);
                    }
                }
                else
                {
                    known.UnionWith(present);
                }
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(listPath)!);
                    File.WriteAllLines(listPath, known.OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
                }
                catch { }
                if (!seeded) return;
                try
                {
                    string index = Path.Combine(_modsDir, "mods.json");
                    if (File.Exists(index))
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(index));
                        if (doc.RootElement.TryGetProperty("mods", out var mods) && mods.ValueKind == JsonValueKind.Object)
                            foreach (var prop in mods.EnumerateObject()) known.Add(prop.Name);
                    }
                }
                catch { }
                var found = present.Where(n => !known.Contains(n)).ToList();
                if (found.Count == 0) return;
                _newMods.Clear();
                _newMods.AddRange(found.OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
                _newModsPending = true;
                Invalidate();
            }
            catch { }
        }

        bool ModHasPlugin(string name)
        {
            try
            {
                string folder = Path.Combine(_modsDir, name);
                if (!Directory.Exists(folder)) return false;
                foreach (string file in Directory.EnumerateFiles(folder, "*.nro", SearchOption.AllDirectories))
                {
                    string rel = Path.GetRelativePath(folder, file).Replace('\\', '/');
                    if (!rel.StartsWith("prebuilt/", StringComparison.OrdinalIgnoreCase)) return true;
                }
            }
            catch { }
            return false;
        }

        void RememberNewMods(IEnumerable<string> names)
        {
            try
            {
                var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string listPath = KnownModsPath();
                if (File.Exists(listPath))
                    foreach (string line in File.ReadAllLines(listPath))
                        if (line.Trim().Length > 0) known.Add(line.Trim());
                known.UnionWith(names);
                Directory.CreateDirectory(Path.GetDirectoryName(listPath)!);
                File.WriteAllLines(listPath, known.OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
            }
            catch { }
        }

        async Task BuildNewModsAsync()
        {
            if (_newModsBusy) return;
            _newModsPrompt = false;
            _newModsPending = false;
            if (_newMods.Count == 0) return;
            string[] names = _newMods.ToArray();
            _newMods.Clear();
            _newModsBusy = true;
            _pluginBuildUi = true;
            _pluginFrac = -1;
            _pluginDetail = names.Length == 1 ? "Building the new mod's plugin" : "Building the new mods' plugins";
            _pluginEta = "";
            Invalidate();
            string why = "";
            try
            {
                var args = new List<string> { "enable" };
                args.AddRange(names);
                await Task.Run(() => OsMods(args.ToArray(), line =>
                {
                    if (!line.StartsWith("LOG ")) return;
                    string text = line.Substring(4).Trim();
                    BeginInvoke(() => NotePluginBuild(text));
                }));
                RememberNewMods(names);
            }
            catch (Exception ex) { why = ex.Message; }
            finally
            {
                _newModsBusy = false;
                _pluginBuildUi = false;
                UpdateMods();
                _ = PushInstalledState();
                Invalidate();
                PlayDone();
            }
            if (why.Length > 0) UiLocale.Message(why, "OpenSmash");
        }

        static bool s_afterSelfUpdate = Environment.GetCommandLineArgs().Contains("--updated", StringComparer.OrdinalIgnoreCase);
        void MaybeShowBootPrompts()
        {
            if (_shownAt < 0 || Now - _shownAt < 0.8 || BootScreenOn) return;
            if (_updatePromptPending && s_afterSelfUpdate && ReleaseMode && !_newModsPrompt && !_rebuildPrompt)
            {   // (v0.5.0: this launcher just replaced the older one in the middle of an update the player asked
                //  for: the game's part goes on by itself, once, before any other question)
                s_afterSelfUpdate = false;
                _updatePromptPending = false;
                _shaderPrompt = false;
                _ = ApplyUpdateAsync();
                return;
            }
            if (_newModsPrompt || _shaderPrompt || _pluginPrompt || _rebuildPrompt || _sharePrompt || _checkModsPrompt || _showSetupPrompt) return;
            if (_newModsPending)
            {
                _newModsPending = false;
                _newModsPrompt = true;
                PlayPopup();
                Invalidate();
                return;
            }
            // (0.6.0) no "update available" popup with "Remind later" / "Don't show this again" any more: a release copy updates
            // on its start screen (LauncherForm.ForcedUpdate.cs); without it (the main channel, OPENSMASH_FORCED_UPDATE=0) the
            // update is in Settings > Update.
            _updatePromptPending = false;
        }

        static bool FileSaysOff(string f)
        {
            try { return File.Exists(f) && File.ReadAllText(f).Trim().StartsWith("off", StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        static string ShortCommit(string sha) => string.IsNullOrEmpty(sha) ? "?" : (sha.Length > 7 ? sha.Substring(0, 7) : sha);
        static string ShortError(string text)
        {
            text = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            return text.Length <= 180 ? text : text.Substring(0, 177) + "\u2026";
        }

        // The tools' own Python (deps\venv): an install from before it has none, one whose venv's Python was
        // uninstalled has one that no longer runs, and one whose pip failed (offline) has no packages. The installer's
        // Python step makes it or adds them (tools\install_opensmash.ps1 -PythonOnly); a PC with deps\python (it had
        // no Python) keeps that.
        async Task EnsureOwnPythonAsync()
        {
            // (an install on a Python of the PC's keeps it until deps\venv has its packages: .opensmash-ready)
            try
            {
                string ready = Path.Combine(_repo, "deps", "venv", ".opensmash-ready");
                string bundled = Path.Combine(_repo, "deps", "python", "python.exe");
                bool ok = await Task.Run(() => File.Exists(ready) || (File.Exists(bundled) && PythonHasPackages(bundled)));
                if (!ok) await RunPythonStepAsync("SETTING UP PYTHON");
            }
            catch { }
        }

        async Task RunPythonStepAsync(string label)
        {
            string script = GameFolder.Installer(_repo);
            if (!File.Exists(script)) throw new FileNotFoundException("tools\\install_opensmash.ps1 is missing.");
            SetLoad(label, -1);
            try
            {
                var r = await Task.Run(() => RunPowerShellUpdate(script, "-PythonOnly"));
                if (r.Code != 0) throw new InvalidOperationException("Updating Python packages stopped (exit " + r.Code + "). " + Tail(r.Output));
            }
            finally { ClearLoad(); }
            _pythonExe = ModManagerProcess.FindPython(_repo, _buildDir);
        }

        // (pycryptodomex alone: pip installs requirements.txt all at once or not at all)
        static bool PythonHasPackages(string exe)
        {
            try
            {
                var psi = new ProcessStartInfo { FileName = exe, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("import Cryptodome");
                using var p = Process.Start(psi);
                if (p == null) return false;
                _ = p.StandardOutput.ReadToEndAsync(); _ = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } return false; }
                return p.ExitCode == 0;
            }
            catch { return false; }
        }

        async Task CheckUpdatesAtBootAsync()
        {
            await Task.Delay(1600);
            if (!IsDisposed) await CheckForUpdatesAsync(true);
        }

        // Update channel (issue #329): the newest versioned release by default; main commit by commit is opt-in for
        // testers (OPENSMASH_UPDATE_CHANNEL=main, or "main" in tools\update_channel.txt). No release yet: main.
        // On the release channel GitHub not answering is never main: the API, then github.com's releases/latest page, asked
        // twice; still nothing, and the check says it could not check (UpdateCheckUnavailableException) instead of comparing
        // a release copy with main and calling a finished update unfinished (Discord "Can't update", 2026-11-18).
        async Task<string> ResolveUpdateRefAsync()
        {
            string ch = "";
            try
            {
                if (ChannelSetting() == "main") return "main";   // (config\update_channel.txt too: LauncherForm.Release.cs)
                ch = Environment.GetEnvironmentVariable("OPENSMASH_UPDATE_CHANNEL") ?? "";
                if (ch.Length == 0)
                {
                    string f = System.IO.Path.Combine(AppContext.BaseDirectory, "tools", "update_channel.txt");
                    if (System.IO.File.Exists(f)) ch = System.IO.File.ReadAllText(f).Trim();
                }
            }
            catch { }
            _updateRefName = "main";
            if (ch.Equals("main", StringComparison.OrdinalIgnoreCase)) return "main";
            return UpdateRefFor(await LatestReleaseRetriedAsync(), out _updateRefName);
        }

        static async Task<ProjectSetup.LatestRelease> LatestReleaseRetriedAsync(HttpClient? client = null, int retryDelayMs = 2000)
        {
            var release = await ProjectSetup.LatestReleaseAsync(client);
            if (release.Known) return release;
            await Task.Delay(retryDelayMs);
            return await ProjectSetup.LatestReleaseAsync(client);
        }

        // The ref the check compares with, on the release channel: the release's tag, main only when there is no release.
        internal static string UpdateRefFor(ProjectSetup.LatestRelease release, out string name)
        {
            if (release.Tag != null) { name = release.Tag; return Uri.EscapeDataString(release.Tag); }
            name = "main";
            if (release.NoRelease) return "main";
            throw new UpdateCheckUnavailableException(UiLocale.Text("GitHub did not say which release is the latest: ") + release.Problem);
        }

        // GitHub could not be asked (no network, the API's hourly limit, its own trouble): the version is not known, which
        // is not a failed update.
        internal sealed class UpdateCheckUnavailableException : InvalidOperationException
        {
            public UpdateCheckUnavailableException(string message) : base(message) { }
        }

        internal static bool IsUnavailable(Exception ex) =>
            ex is UpdateCheckUnavailableException || ex is HttpRequestException || ex is TaskCanceledException || ex is TimeoutException;

        // After the updater ran: what it says it installed (its "__OPENSMASH_SOURCE__ <commit>" line, from the copy itself, no
        // network) or the check's answer. Unverified when neither can tell: the update is not called a failure then.
        internal enum UpdateVerdict { Done, NotFinished, Unverified }

        // releaseCommit (the release channel's commit the updater was asked for): a copy at that commit is done too (#599,
        // #639: the sources were the release's already and its game build was pending - an older installer said nothing,
        // the update was called "not finished" and the rebuild after it never ran, at every Update).
        // SSBU_UPDATE_SAY_CURRENT=0: not (as v0.5.4).
        internal static UpdateVerdict AfterUpdateVerdict(string checkState, bool checkUnavailable, string updaterOutput, string localCommit,
                                                         string releaseCommit = "")
        {
            if (checkState == "uptodate") return UpdateVerdict.Done;
            string installed = InstalledCommit(updaterOutput);
            if (installed.Length > 0 && installed.Equals(localCommit, StringComparison.OrdinalIgnoreCase)) return UpdateVerdict.Done;
            if (Environment.GetEnvironmentVariable("SSBU_UPDATE_SAY_CURRENT") != "0" && !string.IsNullOrEmpty(releaseCommit)
                && releaseCommit.Equals(localCommit ?? "", StringComparison.OrdinalIgnoreCase)) return UpdateVerdict.Done;
            return checkUnavailable ? UpdateVerdict.Unverified : UpdateVerdict.NotFinished;
        }

        internal static string InstalledCommit(string updaterOutput)
        {
            var all = Regex.Matches(updaterOutput ?? "", @"(?m)^__OPENSMASH_SOURCE__\s+([0-9a-fA-F]{40})\s*$");
            return all.Count > 0 ? all[^1].Groups[1].Value.ToLowerInvariant() : "";
        }

        // Commits only the old WindowSmash repository has (its README saying it moved), each with the last commit both
        // repositories share: GitHub does not know them here, so a copy on one is compared as the shared commit
        // (tools\install_opensmash.ps1 updates it the same way, $ForeignCommits).
        static readonly Dictionary<string, string> ForeignCommits = new(StringComparer.OrdinalIgnoreCase)
        {
            ["598d05240fc146f7184b3450653e2eec2ee97312"] = "8025b483b0443adb5668395eca31f9250e8c8efb",
            ["3d5ba9095bf4a2c0d146df31adec0d59b8337bbb"] = "8025b483b0443adb5668395eca31f9250e8c8efb",
        };

        internal static string ResolveForeignCommit(string commit) =>
            ForeignCommits.TryGetValue(commit, out string? shared) ? shared : commit;

        async Task CheckForUpdatesAsync(bool atBoot, bool allowDuringUpdate = false)
        {
            if (_updateChecking || (_updateApplying && !allowDuringUpdate)) return;
            _updateChecking = true;
            _updateCheckUnavailable = false;
            _updateState = "checking";
            _updateMessage = "Checking GitHub for a newer version\u2026";
            _updateDetail = "";
            Invalidate();
            try
            {
                if (ReleaseMode) { await CheckReleaseAsync(); return; }   // (v0.5.0: the release channel)
                string local = await Task.Run(FindLocalCommit);
                _updateLocal = local;
                string headBody = await GitHubGetAsync($"{UpdateApi}/commits/{await ResolveUpdateRefAsync()}");
                using var headDoc = JsonDocument.Parse(headBody);
                var head = headDoc.RootElement;
                string sha = GetString(head, "sha").Trim();
                string title = "";
                if (head.TryGetProperty("commit", out var commit) && commit.TryGetProperty("message", out var message))
                    title = (message.GetString() ?? "").Split('\n')[0].Trim();
                _updateHead = sha;
                if (sha.Length == 0) throw new InvalidOperationException("GitHub did not say which version main is.");
                if (local.Length == 0)
                {
                    _updateState = "error";
                    _updateMessage = "This copy doesn't say which version it is, so an update can't be checked.";
                    _updateDetail = "tools\\source_version.txt names no commit and this is not a git checkout.";
                    return;
                }
                if (local.Equals(sha, StringComparison.OrdinalIgnoreCase))
                {
                    _updateState = "uptodate";
                    _updateBehind = 0;
                    _updateMessage = UiLocale.Interpolate($"OpenSmash is up to date ({ShortCommit(local)}).");
                    _updateDetail = title;
                    return;
                }
                string cmpBody;
                try
                {
                    cmpBody = await GitHubGetAsync($"{UpdateApi}/compare/{ResolveForeignCommit(local)}...{sha}");
                }
                catch (Exception ex) when (!IsUnavailable(ex) && ex is not GitHubUnavailableException)
                {
                    _updateState = "error";
                    _updateMessage = "This copy's commit isn't on GitHub's main branch, so updates can't be checked. (Normal for a development checkout.)";
                    _updateDetail = ShortError(ex.Message);
                    return;
                }
                using var cmpDoc = JsonDocument.Parse(cmpBody);
                var cmp = cmpDoc.RootElement;
                string status = GetString(cmp, "status");
                int ahead = cmp.TryGetProperty("ahead_by", out var ab) && ab.TryGetInt32(out int n) ? n : 0;
                if (status == "ahead")
                {
                    _updateState = "available";
                    _updateBehind = ahead;
                    _updateMessage = ahead == 1 ? "A newer version is on GitHub: 1 new commit." : UiLocale.Interpolate($"A newer version is on GitHub: {ahead} new commits.");
                    var titles = new List<string>();
                    if (cmp.TryGetProperty("commits", out var commits) && commits.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var c in commits.EnumerateArray())
                        {
                            if (!c.TryGetProperty("commit", out var cm) || !cm.TryGetProperty("message", out var mm)) continue;
                            string line = (mm.GetString() ?? "").Split('\n')[0].Trim();
                            if (line.Length == 0 || line.StartsWith("Merge pull request", StringComparison.OrdinalIgnoreCase) || line.StartsWith("Merge branch", StringComparison.OrdinalIgnoreCase)) continue;
                            titles.Add(line);
                        }
                    }
                    _updateDetail = titles.Count > 0 ? string.Join("   \u00B7   ", titles.Take(3)) + (titles.Count > 3 ? "   \u00B7   \u2026" : "") : title;
                }
                else if (status == "identical") { _updateState = "uptodate"; _updateBehind = 0; _updateMessage = UiLocale.Interpolate($"OpenSmash is up to date ({ShortCommit(local)})."); _updateDetail = title; }
                else if (status == "behind")
                {
                    // (on the release channel: a copy made from main after the release, or updated before it; the next
                    // release brings it forward)
                    _updateState = "uptodate"; _updateBehind = 0; _updateDetail = "";
                    _updateMessage = _updateRefName == "main"
                        ? UiLocale.Interpolate($"This copy ({ShortCommit(local)}) is newer than GitHub's main branch.")
                        : UiLocale.Interpolate($"This copy ({ShortCommit(local)}) is newer than the latest release ({_updateRefName}): it updates with the next release.");
                }
                else if (status == "diverged") { _updateState = "error"; _updateMessage = "This copy comes from a different branch than GitHub's main, so it can't be updated automatically."; _updateDetail = ""; }
                else { _updateState = "error"; _updateMessage = "GitHub's answer was not understood."; _updateDetail = status; }
            }
            catch (Exception ex) { _updateCheckUnavailable = IsUnavailable(ex) || ex is GitHubUnavailableException; _updateState = "error"; _updateMessage = UiLocale.Text("Could not check for updates: ") + ShortError(ex.Message); _updateDetail = ""; try { System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "os_update.log"), ex.ToString() + "\n---\n"); } catch { } }
            finally
            {
                _updateChecking = false;
                if (atBoot && _updateState == "available" && OpenSmash.Core.Updater.ResumeUpdate(s_afterSelfUpdate, ReleaseMode, false)) _updatePromptPending = true;
                Invalidate();
            }
        }

        async Task<string> GitHubGetAsync(string url)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await _httpClient.SendAsync(request);
            string body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                string text = UiLocale.Interpolate($"GitHub answered {(int)response.StatusCode} ({response.ReasonPhrase}) for {url}.");
                // (403/429: the API's hourly limit for this address; 5xx: GitHub's own trouble. Neither says anything about this copy.)
                int code = (int)response.StatusCode;
                if (code == 403 || code == 429 || code >= 500) throw new GitHubUnavailableException(text);
                throw new InvalidOperationException(text);
            }
            return body;
        }

        sealed class GitHubUnavailableException : InvalidOperationException
        {
            public GitHubUnavailableException(string message) : base(message) { }
        }

        string FindLocalCommit()
        {
            try
            {
                string dotGit = Path.Combine(_repo, ".git");
                if (Directory.Exists(dotGit) || File.Exists(dotGit))
                {
                    // A git checkout is the commit it is on, changed or not: ApplyUpdate's script refuses a changed
                    // checkout itself ("changes of its own") instead of laying a download over it.
                    bool dirty = false;
                    if (!dirty)
                    {
                        var psi = new ProcessStartInfo { FileName = "git", WorkingDirectory = _repo, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                        psi.ArgumentList.Add("rev-parse"); psi.ArgumentList.Add("HEAD");
                        using var p = Process.Start(psi);
                        if (p != null)
                        {
                            var output = p.StandardOutput.ReadToEndAsync();
                            _ = p.StandardError.ReadToEndAsync();
                            if (p.WaitForExit(5000) && p.ExitCode == 0)
                            {
                                var m = Regex.Match(output.GetAwaiter().GetResult().Trim(), @"^[0-9a-fA-F]{40}$");
                                if (m.Success) return m.Value.ToLowerInvariant();
                            }
                            else { try { if (!p.HasExited) p.Kill(); } catch { } }
                        }
                    }
                }
            }
            catch { }
            try
            {
                string source = Path.Combine(_repo, "tools", "source_version.txt");
                if (File.Exists(source))
                {
                    var m = Regex.Match(File.ReadAllText(source), @"(?<![0-9a-fA-F])([0-9a-fA-F]{40})(?![0-9a-fA-F])");
                    if (m.Success) return m.Groups[1].Value.ToLowerInvariant();
                }
            }
            catch { }
            try
            {
                string version = Path.Combine(_repo, "version.txt");
                if (File.Exists(version))
                {
                    var m = Regex.Match(File.ReadAllText(version), @"(?m)^main\s+([0-9a-fA-F]{40})\b");
                    if (m.Success) return m.Groups[1].Value.ToLowerInvariant();
                }
            }
            catch { }
            return "";
        }

        // The launcher is rebuilt only where the .NET 8 SDK is (tools\build_launcher.ps1 needs it): most players have
        // the release's OpenSmash.exe and no SDK, and a rebuild that can never work would be offered at every start.
        static bool DotnetSdkAvailable()
        {
            try
            {
                var psi = new ProcessStartInfo { FileName = "dotnet", UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                psi.ArgumentList.Add("--list-sdks");
                using var p = Process.Start(psi);
                if (p == null) return false;
                var output = p.StandardOutput.ReadToEndAsync();
                _ = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(10000)) { try { p.Kill(); } catch { } return false; }
                return p.ExitCode == 0 && Regex.IsMatch(output.GetAwaiter().GetResult(), @"(?m)^\s*\d+\.");
            }
            catch { return false; }
        }

        // "" when the folder has no launcher project or no build script: a WindowSmash copy (from before the launcher
        // was in the repository) has neither, and updates like any other; nothing is rebuilt for it.
        internal static string LauncherBuildInputsFingerprint(string repo)
        {
            string project = Path.Combine(repo, "OpenSmash.Launcher");
            string projectFile = Path.Combine(project, "OpenSmash.Launcher.csproj");
            string buildScript = Path.Combine(repo, "tools", "build_launcher.ps1");
            if (!File.Exists(projectFile) || !File.Exists(buildScript)) return "";

            var files = Directory.EnumerateFiles(project, "*", SearchOption.AllDirectories)
                .Where(path => !Path.GetRelativePath(project, path).Split(Path.DirectorySeparatorChar)
                    .Any(part => part.Equals("bin", StringComparison.OrdinalIgnoreCase)
                        || part.Equals("obj", StringComparison.OrdinalIgnoreCase)))
                .Append(projectFile)
                .Append(buildScript)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => Path.GetRelativePath(repo, path), StringComparer.OrdinalIgnoreCase);

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (string path in files)
            {
                string relative = Path.GetRelativePath(repo, path).Replace('\\', '/') + "\0";
                hash.AppendData(Encoding.UTF8.GetBytes(relative));
                using var stream = File.OpenRead(path);
                byte[] buffer = new byte[81920];
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    hash.AppendData(buffer, 0, read);
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }

        void ScheduleLauncherBuildAndRestart()
        {
            string helper = Path.Combine(_repo, "tools", "rebuild_launcher_after_update.ps1");
            if (!File.Exists(helper)) throw new FileNotFoundException("tools\\rebuild_launcher_after_update.ps1 is missing.");
            Directory.CreateDirectory(Path.Combine(_repo, "config"));
            File.WriteAllText(LauncherBuildPendingPath, DateTime.UtcNow.ToString("O"));

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                WorkingDirectory = _repo,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (string arg in new[] {
                "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", helper,
                "-WaitForProcessId", Environment.ProcessId.ToString(),
                "-Repo", _repo, "-LauncherPath", Path.Combine(_repo, "OpenSmash.exe"),
                "-PendingMarker", LauncherBuildPendingPath
            })
                psi.ArgumentList.Add(arg);
            _ = Process.Start(psi) ?? throw new InvalidOperationException("Could not start the launcher update helper.");
        }

        bool TryResumePendingLauncherBuild()
        {
            if (!File.Exists(LauncherBuildPendingPath) || File.Exists(GameBuildPendingPath)) return false;
            if (!DotnetSdkAvailable()) { try { File.Delete(LauncherBuildPendingPath); } catch { } return false; }
            var choice = MessageBox.Show(this,
                "The launcher update could not be completed last time. Rebuild and restart OpenSmash now?",
                "OpenSmash update", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (choice != DialogResult.Yes) return false;
            try
            {
                ScheduleLauncherBuildAndRestart();
                Close();
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Could not restart the launcher update.\n\n" + ex.Message, "OpenSmash update",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        async Task<(int Code, string Output)> BuildGameAfterUpdateAsync()
        {
            string script = GameFolder.Installer(_repo);
            if (!File.Exists(script)) throw new FileNotFoundException("tools\\install_opensmash.ps1 is missing.");
            SetLoad("REBUILDING THE GAME", -1);
            _gameBuildRecompiles = false;
            _reportLine = "";   // (the message after it names this rebuild's report, not an older one)
            bool shadersStopped = StopShadersForBuild();   // (OPENSMASH_BUILD_STOPS_SHADERS)
            try
            {
                var folders = new List<string>();
                var built = await Task.Run(() => RunPowerShellUpdate(script, "-BuildAfterUpdate", NoteGameBuildLine));
                // (0.5.7's reports: the keys or the game files moved after the first build, and the update stopped on
                // "Nobody can answer here". The build names the folder it still needs - build_game.py need_folder -: it is
                // asked for here and the build runs again with it, twice at most: the keys, then the game files)
                for (int ask = 0; ask < 2 && built.Code != 0; ask++)
                {
                    string? need = NeededFolder(built.Output);
                    if (need == null) break;
                    string? chosen = AskBuildFolder(need);
                    if (chosen == null) break;
                    folders.Add(need == "keys" ? "-Keys" : "-Game");
                    folders.Add(chosen);
                    SetLoad("REBUILDING THE GAME", -1);
                    var args = folders.ToArray();
                    built = await Task.Run(() => RunPowerShellUpdate(script, "-BuildAfterUpdate", NoteGameBuildLine, args));
                }
                if (built.Code != 0) ReportRebuild(built.Code, built.Output);   // (v0.5.5: LauncherForm.SetupReports.cs)
                return built;
            }
            finally
            {
                ClearLoad();
                if (shadersStopped) AskShadersIfNeeded();   // (carries on where it stopped)
            }
        }

        /// <summary>The folder the update's build stopped for ("game" or "keys": tools\build_game.py need_folder), or null.</summary>
        internal static string? NeededFolder(string output)
        {
            var m = Regex.Matches(output ?? "", @"(?m)^\s*__OPENSMASH_NEED_FOLDER__ (game|keys)\s*$");
            return m.Count > 0 ? m[m.Count - 1].Groups[1].Value : null;
        }

        string? AskBuildFolder(string need)
        {
            string what = need == "keys" ? "the folder with your keys (prod.keys and title.keys)" : "the folder with your game files (the game and its 13.0.5 update)";
            var answer = MessageBox.Show(this, UiLocale.Text("The update's build needs " + what + ", and the folder used last time can no longer be read (moved or deleted?).\n\nChoose it now?"),
                "OpenSmash update", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (answer != DialogResult.Yes) return null;
            using var dialog = new FolderBrowserDialog { Description = UiLocale.Text("Choose " + what), UseDescriptionForTitle = true, ShowNewFolderButton = false };
            if (dialog.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath)) return null;
            if (need == "keys" && !File.Exists(Path.Combine(dialog.SelectedPath, "prod.keys")))
            {
                MessageBox.Show(this, UiLocale.Text("There is no prod.keys in that folder."), "OpenSmash update", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return null;
            }
            return dialog.SelectedPath;
        }

        // (0.5.10) An update that changes what the recompiler writes (0.5.10's mastery points in the game's own pages)
        // writes the C of all 106 modules again and compiles what changed: about 10 minutes on a 6-core PC (the whole
        // game, about 40, where the object cache cannot be used: a moved folder), against seconds for an update of the
        // runtime only. The label said "BUILDING THE GAME — 27%" and dropped the build's own estimate, so a long bar
        // looked stuck. Now the label keeps the time left (tools\progress.py time_left: "about 22 min left") and, once
        // the build says it writes the game's C again, it says the game is recompiled and the update's message how long
        // that takes.
        bool _gameBuildRecompiles;

        internal const string RecompileMessage =
            "This update writes the game's code again and compiles what changed: about 10 minutes on a 6-core PC, longer on slower ones. Leave OpenSmash open until it says the game is current.";

        /// <summary>The build writes the game's C again (tools\progress.py: "(writing the C code: main, 1 of 106 modules)").</summary>
        internal static bool GameBuildWritesC(string line) => line.Contains("(writing the C code: ", StringComparison.Ordinal);

        /// <summary>The load label for a build line with a percent: what is built, the percent and the build's time left.</summary>
        internal static string GameBuildLabel(int pct, string line, bool recompiles)
        {
            var left = Regex.Match(line ?? "", @"about (?:\d+ h )?\d+ min left");
            return (recompiles ? "Recompiling the game" : "Building the game") + " — " + pct + "%" + (left.Success ? " · " + left.Value : "");
        }

        void NoteGameBuildLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            string detail = line.Trim();
            float progress = -1;
            if (!_gameBuildRecompiles && GameBuildWritesC(detail))
            {
                _gameBuildRecompiles = true;
                try { BeginInvoke(new Action(() => { if (_updateApplying) { _updateMessage = RecompileMessage; Invalidate(); } })); }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
            }
            var percent = Regex.Match(detail, @"(?:^LOG percent (\d{1,3})$)|(?:\]\s+(\d{1,3})%)|(?: — (\d{1,3})%,)");
            if (percent.Success)
            {
                string value = percent.Groups.Cast<Group>().Skip(1).First(g => g.Success).Value;
                if (int.TryParse(value, out int pct))
                {
                    progress = Math.Clamp(pct / 100f, 0f, 1f);
                    detail = GameBuildLabel(pct, detail, _gameBuildRecompiles);
                }
            }
            if (detail.Length > 100) detail = detail.Substring(0, 100);
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed || Disposing) return;
                    _loadLabel = detail.ToUpperInvariant();
                    if (progress >= _loadProgress) _loadProgress = progress;
                    Invalidate();
                }));
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        async Task ApplyUpdateAsync()
        {
            if (_updateApplying || _updateChecking) return;
            if (ArenaPlayBusy || _arenaState.GameRunning || _arena?.Busy == true)
            {   // (never while SSBU Arena runs or installs: its game and its setup use OpenSmash's files and this launcher)
                string busy = _arena?.Busy == true && !ArenaPlayBusy ? "SSBU Arena is being set up. Update OpenSmash when it has finished."
                    : "Close SSBU Arena's game first: OpenSmash updates after it.";
                _lastUpdateFailed = true; _lastUpdateWhy = busy;
                if (!BootScreenOn) UiLocale.Message(busy, "OpenSmash update");
                return;
            }
            _lastUpdateFailed = false; _lastUpdateWhy = "";
            _updateApplying = true;
            _updateState = "updating";
            _updateMessage = "Updating OpenSmash\u2026";
            _updateDetail = "";
            SetLoad("UPDATING OPENSMASH", -1);
            Invalidate();
            string why = "";
            Exception? whyEx = null;   // (v0.5.5: the report's error, its type and HRESULT - a file in use, access denied)
            _setupReported = false; _reportLine = "";
            SetupReports.Where = "update";
            string output = "";
            string beforeCommit = "";
            string beforeLauncherFingerprint = "";
            bool launcherSwapped = false;
            try
            {
                s_updateCommit = s_releaseTag = null;
                s_followMain = ChannelSetting() == "main";
                if (ReleaseMode)   // (v0.5.0: the launcher first, by itself; then the sources to the release's commit)
                {
                    if (_release == null) await CheckReleaseAsync();
                    if (await SelfUpdateLauncherAsync()) { _updateApplying = false; CloseForNewLauncher(); return; }
                    if (_release == null) throw new InvalidOperationException("No release to update to.");
                    s_updateCommit = _release.Commit;
                    s_releaseTag = _release.Tag;
                }
                beforeCommit = await Task.Run(FindLocalCommit);
                if (beforeCommit.Length == 0) throw new InvalidOperationException("This copy does not identify its source version.");
                beforeLauncherFingerprint = ReleaseMode ? "" : await Task.Run(() => LauncherBuildInputsFingerprint(_repo));   // (a release brings its launcher built: no sources needed)
                string script = GameFolder.Installer(_repo);
                if (!File.Exists(script)) throw new FileNotFoundException("tools\\install_opensmash.ps1 is missing.");
                string installer = File.ReadAllText(script);
                if (!InstallerTakesUpdateOnly(installer)) await RefreshOldInstallerAsync(script);
                else await RefreshInstallerWithoutShortUnpackAsync(script, installer);
                var result = await Task.Run(() => RunPowerShellUpdate(script));
                output = result.Output;
                SaveUpdateOutput(_repo, result.Code, output);   // (0.6.2, A014D85F: "OPEN THE LOG" had nothing of this)
                launcherSwapped = output.Contains("The launcher was updated too");   // (the installer put the latest release's OpenSmash.exe here)
                if (result.Code != 0) throw new InvalidOperationException(UiLocale.Text("The updater stopped (exit ") + result.Code + ").");
                else await RunPythonStepAsync("UPDATING PYTHON PACKAGES");   // (an update can need a new package)
            }
            catch (Exception ex) { why = ex.Message; whyEx = ex; }
            finally
            {
                ClearLoad();
                Invalidate();
            }
            _updateState = "checking";
            _updateMessage = "Checking the update\u2026";
            Invalidate();
            await CheckForUpdatesAsync(false, allowDuringUpdate: true);
            string unverified = "";
            if (why.Length == 0)
            {
                switch (AfterUpdateVerdict(_updateState, _updateCheckUnavailable, output, _updateLocal, s_updateCommit ?? ""))
                {
                    case UpdateVerdict.NotFinished: why = UiLocale.Text("The update did not finish. ") + Tail(output); break;
                    case UpdateVerdict.Unverified: unverified = _updateMessage; break;   // (the updater finished; GitHub could not confirm the version)
                    case UpdateVerdict.Done:
                        if (_updateState != "uptodate") { _updateState = "uptodate"; _updateBehind = 0; _updateDetail = ""; }
                        break;
                }
            }

            bool sourceChanged = beforeCommit.Length > 0
                && !beforeCommit.Equals(_updateLocal, StringComparison.OrdinalIgnoreCase);
            bool launcherChanged = false;
            if (sourceChanged)
            {
                try
                {
                    Directory.CreateDirectory(Path.Combine(_repo, "config"));
                    File.WriteAllText(GameBuildPendingPath, _updateLocal);
                    string afterFingerprint = ReleaseMode ? "" : await Task.Run(() => LauncherBuildInputsFingerprint(_repo));
                    // (a release's launcher comes built: SelfUpdateLauncherAsync. No project before or after - a
                    // WindowSmash copy: nothing to compare, nothing rebuilt; this exe stays)
                    launcherChanged = !ReleaseMode && beforeLauncherFingerprint.Length > 0 && afterFingerprint.Length > 0
                        && !beforeLauncherFingerprint.Equals(afterFingerprint, StringComparison.Ordinal)
                        && await Task.Run(DotnetSdkAvailable);
                }
                catch (Exception ex)
                {
                    launcherChanged = true;
                    if (why.Length == 0) why = "Could not verify the updated launcher sources: " + ex.Message;
                }
                if (launcherChanged)
                {
                    try { File.WriteAllText(LauncherBuildPendingPath, _updateLocal); }
                    catch (Exception ex) { if (why.Length == 0) why = "Could not save the pending launcher rebuild: " + ex.Message; }
                }
            }

            if (why.Length == 0 && (sourceChanged || File.Exists(GameBuildPendingPath)))
            {
                _updateState = "updating";
                _updateMessage = "Rebuilding the game after the update\u2026";
                Invalidate();
                try
                {
                    var result = await BuildGameAfterUpdateAsync();
                    output = result.Output;
                    if (result.Code != 0)
                        throw new InvalidOperationException("The game rebuild stopped (exit " + result.Code + "). " + Tail(output));
                    if (File.Exists(GameBuildPendingPath)) File.Delete(GameBuildPendingPath);
                    if (File.Exists(LauncherBuildPendingPath))
                    {
                        ScheduleLauncherBuildAndRestart();
                        MessageBox.Show(this, "The game is current. OpenSmash will close briefly to rebuild the launcher, then reopen.",
                            "OpenSmash update", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        Close();
                        return;
                    }
                }
                catch (Exception ex) { why = ex.Message; whyEx ??= ex; }
                finally
                {
                    _updateApplying = false;
                    ClearLoad();
                    Invalidate();
                }
            }

            _updateApplying = false;
            _lastUpdateFailed = why.Length > 0; _lastUpdateWhy = why;
            bool quiet = BootScreenOn;   // (0.6.0: the start screen says it, no message box)
            if (why.Length > 0)
            {
                if (output.Contains("changes of its own")) why = "This copy has local changes, so it cannot be updated automatically. Update it with git, or use a clean download.";
                else ReportUpdate(why, whyEx, output);   // (v0.5.5: reported on its own, the code in the message)
                _updateState = "error";
                _updateMessage = UiLocale.Text("Update failed: ") + ShortError(why);
                _updateDetail = _reportLine;
                // (0.6.2) Smart App Control in the output (4551, 0xC0E90002): how to turn it off; and where the whole log is
                if (OpenSmash.Core.SmartAppControl.Mentions(output) || (whyEx != null && OpenSmash.Core.SmartAppControl.Blocked(whyEx)))
                    why += "\n\n" + UiLocale.Text(OpenSmash.Core.SmartAppControl.Advice);
                why += UpdateLogLine();
                if (!quiet) UiLocale.Message(UiLocale.Text("The update or rebuild could not be completed.\n\n") + why + ReportSuffix(), "OpenSmash");
            }
            else
            {
                _updateState = "uptodate";
                _updateMessage = sourceChanged ? "Update installed and the game is current." : "OpenSmash is already up to date.";
                _updateDetail = "";
                if (unverified.Length > 0)
                {
                    // (GitHub not answering is not a failed update: what the updater did stays, and the next check tells)
                    _updateState = "error";
                    _updateMessage = UiLocale.Text("The updater finished, but GitHub could not confirm the version just now. ") + unverified;
                    if (!quiet) UiLocale.Message(UiLocale.Text("The updater finished. GitHub could not be asked which version is the latest just now, so the update could not be confirmed; check again later.\n\n") + unverified, "OpenSmash");
                }
                else if (!quiet) UiLocale.Message(sourceChanged
                    ? "OpenSmash was updated. The game was rebuilt if its inputs changed."
                    : "OpenSmash is already up to date. No rebuild was needed.", "OpenSmash");
            }
            if (launcherSwapped && quiet && why.Length == 0)
            {   // (0.6.0: the installer put the release's launcher here: it is started, as after a self-update)
                OpenSmash.Core.Updater.Log(_repo, "the installer replaced the launcher: starting it");
                try { OpenSmash.Core.Updater.StartUpdated("--updated"); CloseForNewLauncher(); return; } catch { }
            }
            if (launcherSwapped && !_closingForUpdate)
                UiLocale.Message("The launcher was updated too: close OpenSmash and open it again to use the new one.", "OpenSmash");
            PlayDone();
            Invalidate();
        }

        /// <summary>(0.6.2) "Full log: <path>" for an update's error: the installer's transcript (install.log, every mode
        /// of tools\install_opensmash.ps1 writes it) and the launcher's own update log, as full paths, those that exist</summary>
        string UpdateLogLine() => UpdateLogLine(_repo);

        internal static string UpdateLogLine(string repo)
        {
            var logs = new[] { Path.Combine(repo, "install.log"), Path.Combine(repo, "build", "launcher_update.log") }
                .Where(File.Exists).Select(Path.GetFullPath).ToList();
            return logs.Count == 0 ? "" : "\n\n" + UiLocale.Text("Full log: ") + string.Join("\n", logs);
        }

        // A copy from before WindowSmash became OpenSmash-Ultimate (2026-10-26) has an installer without -UpdateOnly, which
        // PowerShell refuses before it runs a line ("The updater stopped (exit 1)", #418). Its installer is replaced first by
        // the one of the commit the update goes to; that one then updates the rest of the folder as for any other copy (the
        // game files, settings, saves and builds stay).
        internal static bool InstallerTakesUpdateOnly(string text) =>
            Regex.IsMatch(text, @"\[switch\]\s*\$UpdateOnly\b", RegexOptions.IgnoreCase);

        // (0.5.7's installer: -UpdateOnly, but the long unpack path - 0.5.8's Expand-ZipShort - not yet)
        internal static bool InstallerLacksShortUnpack(string text) =>
            !Regex.IsMatch(text, @"function\s+Expand-ZipShort\b", RegexOptions.IgnoreCase);

        // The installer's own revision ($InstallerRevision in tools\install_opensmash.ps1; 0 when it names none, as up
        // to 0.5.9's) and the one this launcher needs before it lets it run an update: 1 = the update leaves tests\ out.
        // A fix to how the installer updates a copy raises both: the launcher then replaces an older one first, as for
        // 0.5.7's, since a fix made in the installer otherwise only counts from the update after the one it came with.
        internal const int MinInstallerRevision = 2;   // (0.6.2: 2 = bootstrap.ps1 left out, optional files warn, a stale update.lock)

        internal static int InstallerRevision(string text)
        {
            var m = Regex.Match(text, @"^\s*\$InstallerRevision\s*=\s*(\d+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            return m.Success && int.TryParse(m.Groups[1].Value, out int n) ? n : 0;
        }

        // Whether the installer in place is older than this launcher needs: 0.5.7's (no Expand-ZipShort) or, since
        // 0.5.10, any below MinInstallerRevision - 0.5.8's and 0.5.9's, which unpack and compare tests\ (C3463E83,
        // C0E454BC: "Could not replace tests/desktop/NativeWindowChecks.cs (... denied)", an antivirus, with the
        // 0.5.9 launcher, whose test only looked for Expand-ZipShort, which 0.5.8's installer has).
        internal static bool InstallerIsOutdated(string text) =>
            InstallerLacksShortUnpack(text) || InstallerRevision(text) < MinInstallerRevision;

        // (0.5.7's installer unpacks the update into a path past Windows' 260 characters and stops there, every time:
        // copies stayed on 0.5.7 with the 0.5.8 launcher; 0.5.8's reads tests\ - see InstallerIsOutdated. Replaced
        // first by the one of the commit the update goes to, as RefreshOldInstallerAsync does; a git checkout is git's
        // to update. Not reachable - offline, GitHub down: the old one runs, as before. True when it was replaced.)
        async Task<bool> RefreshInstallerWithoutShortUnpackAsync(string script, string installer)
        {
            if (!InstallerIsOutdated(installer) || IsGitCheckout(_repo)) return false;
            try
            {
                await RefreshOldInstallerAsync(script);
                OpenSmash.Core.Updater.Log(_repo, "update: the older installer (revision " + InstallerRevision(installer)
                    + (InstallerLacksShortUnpack(installer) ? ", without Expand-ZipShort" : "") + ") was replaced first");
                return true;
            }
            catch (Exception e)
            {
                OpenSmash.Core.Updater.Log(_repo, "update: the old installer kept (" + e.Message + ")");
                return false;
            }
        }

        static bool IsGitCheckout(string repo)
        {
            string dotGit = Path.Combine(repo, ".git");
            return Directory.Exists(dotGit) || File.Exists(dotGit);
        }

        async Task RefreshOldInstallerAsync(string script)
        {
            if (IsGitCheckout(_repo))   // (git refuses a checkout with a changed file: git updates it)
                throw new InvalidOperationException("This folder is a git checkout from before WindowSmash became OpenSmash-Ultimate. Update it with git: "
                    + "git remote set-url origin https://github.com/OpenSmash-Ultimate/OpenSmash-Ultimate.git, git fetch origin, then git reset --hard origin/main "
                    + "(WindowSmash's last commits are not in OpenSmash-Ultimate, so git pull cannot fast-forward; files git does not track, such as your game files, builds and save, stay).");
            string at = Regex.IsMatch(_updateHead, "^[0-9a-fA-F]{40}$") ? _updateHead : "main";
            byte[] body = await _httpClient.GetByteArrayAsync($"https://raw.githubusercontent.com/{UpdateRepo}/{at}/tools/install_opensmash.ps1");
            string text = Encoding.UTF8.GetString(body);
            if (!InstallerTakesUpdateOnly(text) || !text.Contains("$RepoName = 'OpenSmash-Ultimate'"))
                throw new InvalidOperationException("The installer GitHub sent is not the one expected; nothing was changed.");
            string tmp = script + ".new";
            await File.WriteAllBytesAsync(tmp, body);
            File.Move(tmp, script, true);
        }

        /// <summary>(0.6.2, A014D85F) The updater's whole output, kept in build\logs\source_update.log (the report sends
        /// it; "OPEN THE LOG" opens it): "The updater stopped (exit 1)" came with build\launcher_update.log alone, which
        /// holds the update check's lines and not the updater's error. Never a reason to stop.</summary>
        internal static string UpdateOutputLog(string root) => Path.Combine(root, "build", "logs", "source_update.log");

        internal static void SaveUpdateOutput(string root, int code, string output)
        {
            try
            {
                string path = UpdateOutputLog(root);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "# tools\\install_opensmash.ps1 -UpdateOnly, " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") +
                                        ", exit " + code + "\r\n" + (output ?? ""));
                OpenSmash.Core.Updater.Log(root, "updater exit " + code + ": its output is in " + path);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
        }

        static (int Code, string Output) RunPowerShellUpdate(string script, string only = "-UpdateOnly", Action<string>? onLine = null,
            IReadOnlyList<string>? extra = null)
        {
            string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(script)!, ".."));
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                WorkingDirectory = root,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,   // (closed at once: nobody can answer a question here)
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(script);
            psi.ArgumentList.Add(only);
            if (extra != null) foreach (string arg in extra) psi.ArgumentList.Add(arg);
            // (BFDDE6B5: a name the pipe's code page cannot write - a DLC file's, a user folder's - stopped build_game.py's
            // log() with UnicodeEncodeError. The encoding stays; what it cannot write is replaced.)
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PYTHONIOENCODING"))) psi.Environment["PYTHONIOENCODING"] = ":replace";
            if (s_followMain) psi.Environment["OPENSMASH_UPDATE_CHANNEL"] = "main";   // (the installer's Get-UpdateRef: the same channel as this launcher's)
            if (s_updateCommit != null) psi.Environment["OPENSMASH_UPDATE_COMMIT"] = s_updateCommit;   // (a release's commit: LauncherForm.Release.cs)
            if (s_releaseTag != null) psi.Environment["OPENSMASH_RELEASE_TAG"] = s_releaseTag;          // (its game DLL + prebuilt runtime)
            // This launcher rebuilds OpenSmash.exe after an update where the .NET SDK is: the installer then leaves the
            // exe alone instead of putting the release's in its place (Update-LauncherExe).
            if (only == "-UpdateOnly" && DotnetSdkAvailable()) psi.Environment["OPENSMASH_LAUNCHER_REBUILDS"] = "1";
            // (a release channel's launcher replaced itself already, to its channel's release - SelfUpdateLauncherAsync:
            // the installer must not put the latest stable release's exe over a testing one)
            if (s_updateCommit != null) psi.Environment["OPENSMASH_LAUNCHER_REBUILDS"] = "1";
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start PowerShell.");
            try { p.StandardInput.Close(); } catch (IOException) { }
            var output = new StringBuilder();
            void Take(string? line)
            {
                if (line == null) return;
                lock (output) output.AppendLine(line);
                onLine?.Invoke(line);
            }
            p.OutputDataReceived += (_, e) => Take(e.Data);
            p.ErrorDataReceived += (_, e) => Take(e.Data);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            p.WaitForExit();
            p.WaitForExit();
            string text;
            lock (output) text = output.ToString().Trim();
            return (p.ExitCode, text);
        }

         void ApplyModStatus(int code, string output, bool persist = true)
        {
            var list = new List<ModInfo>();
            var keep = new HashSet<string>();
            var pluginsSeen = new List<(string name, string version, bool fetched, string status, string source)>();
            bool parsed = false;
            bool modded = _modsModded;
            string reason = _pluginBuildReason;
            string vanillaReason = _vanillaBuildReason;
            string refresh = _pluginRefreshReason;
            string json = "";
            try
            {
                json = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault(l => l.TrimStart().StartsWith("{")) ?? "";
                if (code == 0 && json.Length > 0)
                {
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    modded = root.TryGetProperty("modded", out var md) && md.ValueKind == JsonValueKind.True;
                    reason = root.TryGetProperty("needs_build", out var nb) ? nb.GetString() ?? "" : "";
                    vanillaReason = root.TryGetProperty("needs_build_vanilla", out var nv) ? nv.GetString() ?? "" : reason;   // (older tools: needs_build)
                    refresh = root.TryGetProperty("needs_refresh", out var nr) ? nr.GetString() ?? "" : "";
                    if (root.TryGetProperty("plugins", out var plugins) && plugins.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var p in plugins.EnumerateArray())
                        {
                            pluginsSeen.Add((
                                GetString(p, "name"),
                                GetString(p, "version"),
                                p.TryGetProperty("fetched", out var f) && f.ValueKind == JsonValueKind.True,
                                GetString(p, "status"),
                                GetString(p, "source")));
                        }
                    }
                    if (root.TryGetProperty("mods", out var mods) && mods.ValueKind == JsonValueKind.Array)
                    {
                        parsed = true;
                        foreach (var m in mods.EnumerateArray())
                        {
                            string name = GetString(m, "name");
                            string gb = "";
                            if (m.TryGetProperty("gamebanana", out var g))
                                gb = g.ValueKind == JsonValueKind.Number ? g.GetInt64().ToString() : g.GetString() ?? "";
                            string group = GetString(m, "group");
                            string groupThumb = GetString(m, "group_thumb");
                            string thumb = GetString(m, "thumb");
                            int files = m.TryGetProperty("files", out var fc) && fc.TryGetInt32(out int nfiles) ? nfiles : 0;
                            bool plugin = m.TryGetProperty("plugins", out var pl) && pl.ValueKind == JsonValueKind.Array && pl.GetArrayLength() > 0;
                            list.Add(new ModInfo
                            {
                                Name = name,
                                Title = GetString(m, "title"),
                                Files = files,
                                Plugin = plugin,
                                Enabled = m.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.True,
                                GamebananaId = gb,
                                Group = group,
                                Part = GetString(m, "part"),
                                GroupTitle = GetString(m, "group_title"),
                                Author = GetString(m, "author"),
                                Category = GetString(m, "category"),
                                About = GetString(m, "about"),
                                Online = GetString(m, "online"),
                                NewSlots = m.TryGetProperty("new_slots", out var ns) && ns.ValueKind == JsonValueKind.True,
                                Code = GetString(m, "code"),
                                Pick = m.TryGetProperty("pick", out var pk) && pk.ValueKind == JsonValueKind.True,
                                Variant = GetString(m, "variant"),
                                Added = JsonInt(m, "added"),
                                Merged = JsonInt(m, "merged"),
                                Skipped = JsonInt(m, "skipped"),
                                KeptShared = JsonInt(m, "kept_shared"),
                            });
                            void TakeThumb(string key, string path)
                            {
                                if (path.Length == 0 || !File.Exists(path)) return;
                                keep.Add(key);
                                if (_modThumbs.ContainsKey(key)) return;
                                try
                                {
                                    using var fs = File.OpenRead(path);
                                    using var img = Image.FromStream(fs);
                                    _modThumbs[key] = new Bitmap(img);
                                }
                                catch { }
                            }
                            TakeThumb(name, thumb);
                            if (group.Length > 0) TakeThumb("g:" + group, groupThumb);
                        }
                    }
                }
            }
            catch { parsed = false; }
            if (!parsed) return;
            _modsModded = modded;
            _pluginBuildReason = reason;
            _vanillaBuildReason = vanillaReason;
            _pluginRefreshReason = refresh;
            _stdPlugins = pluginsSeen;
            foreach (string old in _modThumbs.Keys.Where(k => !keep.Contains(k)).ToList())
            {
                _modThumbs[old].Dispose();
                _modThumbs.Remove(old);
            }
            _mods = list;
            BuildModLines();
            _modsChecked = true;
            if (persist && json.Length > 0)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(ModStatusCachePath())!);
                    File.WriteAllText(ModStatusCachePath(), json);
                }
                catch { }
            }
            if (_sel > ModActionCount + _modLines.Count - 1) _sel = Math.Max(0, ModActionCount + _modLines.Count - 1);
            Invalidate();
        }

        void BuildModLines()
        {
            var lines = new List<ModLine>();
            var seen = new HashSet<string>();
            foreach (var m in _mods)
            {
                if (string.IsNullOrEmpty(m.Group))
                {
                    lines.Add(DetailLine(m, string.IsNullOrEmpty(m.Title) ? m.Name : m.Title, m.Name));
                    continue;
                }
                if (!seen.Add(m.Group)) continue;
                var parts = _mods.Where(x => x.Group == m.Group).ToArray();
                int on = parts.Count(p => p.Enabled);
                string worst = parts.Select(p => p.Online).FirstOrDefault(o => o == "unsafe")
                    ?? parts.Select(p => p.Online).FirstOrDefault(o => o == "caution")
                    ?? parts.Select(p => p.Online).FirstOrDefault(o => o == "same")
                    ?? parts.Select(p => p.Online).FirstOrDefault(o => o == "safe")
                    ?? "";
                // UI color packs: one row + dropdown to pick the active variant (only one on).
                if (parts.Any(p => p.Pick))
                {
                    int active = Array.FindIndex(parts, p => p.Enabled);
                    if (active < 0) active = 0;
                    var activePart = parts[active];
                    var meta = new List<string>();
                    if (!string.IsNullOrEmpty(activePart.Category)) meta.Add(activePart.Category.ToUpperInvariant());
                    if (!string.IsNullOrEmpty(activePart.Author)) meta.Add("BY " + activePart.Author.ToUpperInvariant());
                    lines.Add(new ModLine
                    {
                        Pick = true,
                        Find = string.Join("\n", parts.SelectMany(p => new[] { p.GroupTitle, p.Group, p.Name, p.Variant, p.Part, p.Category, p.Author })),
                        GroupKey = m.Group,
                        Title = string.IsNullOrEmpty(m.GroupTitle) ? m.Group : m.GroupTitle,
                        Sub = parts.Length + " COLORS",
                        Files = activePart.Files,
                        Enabled = on > 0,
                        Thumb = "g:" + m.Group,
                        Names = parts.Select(p => p.Name).ToArray(),
                        Variants = parts.Select(p => string.IsNullOrEmpty(p.Variant)
                            ? (string.IsNullOrEmpty(p.Part) ? p.Name : p.Part)
                            : p.Variant).ToArray(),
                        Active = active,
                        Meta = string.Join("   ·   ", meta),
                        About = activePart.About ?? "",
                        Online = worst,
                        NewSlots = parts.Any(p => p.NewSlots),
                        Code = parts.Any(p => p.Code == "waiting") ? "waiting" : parts.Any(p => p.Code == "built") ? "built" : "",
                        Added = parts.Sum(p => p.Added),
                        Merged = parts.Sum(p => p.Merged),
                        Skipped = parts.Sum(p => p.Skipped),
                        KeptShared = parts.Sum(p => p.KeptShared),
                    });
                    continue;
                }
                if (_knownGroups.Add(m.Group)) _openGroups.Add(m.Group);
                bool open = _openGroups.Contains(m.Group);
                lines.Add(new ModLine
                {
                    Header = true,
                    Find = string.Join("\n", parts.SelectMany(p => new[] { p.GroupTitle, p.Group, p.Name, p.Title, p.Part, p.Category, p.Author })),
                    Open = open,
                    Title = string.IsNullOrEmpty(m.GroupTitle) ? m.Group : m.GroupTitle,
                    Sub = parts.Length + " PARTS" + (on == parts.Length ? "" : "  ·  " + on + " ON"),
                    Files = parts.Sum(p => p.Files),
                    Enabled = on == parts.Length,
                    Mixed = on > 0 && on < parts.Length,
                    Thumb = "g:" + m.Group,
                    Names = parts.Select(p => p.Name).ToArray(),
                    Online = worst,
                    NewSlots = parts.Any(p => p.NewSlots),
                    Code = parts.Any(p => p.Code == "waiting") ? "waiting" : parts.Any(p => p.Code == "built") ? "built" : "",
                });
                if (!open) continue;
                foreach (var p in parts)
                    lines.Add(DetailLine(p, string.IsNullOrEmpty(p.Part) ? p.Name : p.Part, null, child: true));
            }
            foreach (var line in lines) line.RowH = ModLineHeight(line);
            // (2026-12-20) the search text and ALL / ON / OFF / WARNINGS: a mod, a colors pick or a group stays with its parts
            // when its names hold the text and its state fits. The counts are of what the text finds.
            {
                string find = _modFind.Trim();
                var counts = new int[4];
                var kept = new List<ModLine>();
                bool keep = false;
                foreach (var line in lines)
                {
                    if (!line.Child)
                    {
                        bool found = find.Length == 0 || line.Find.Contains(find, StringComparison.OrdinalIgnoreCase);
                        bool on = line.Enabled || line.Mixed, off = !line.Enabled || line.Mixed;
                        if (found) { counts[0]++; if (on) counts[1]++; if (off) counts[2]++; if (line.HasChips) counts[3]++; }
                        keep = found && (_modShow == "on" ? on : _modShow == "off" ? off : _modShow == "warn" ? line.HasChips : true);
                    }
                    if (keep) kept.Add(line);
                }
                _modCounts = counts;
                lines = kept;
            }
            _modLines = lines;
            if (_openDropdownKey != null && _openDropdownKey.StartsWith("modpick:")
                && !_modLines.Any(l => l.Pick && "modpick:" + l.GroupKey == _openDropdownKey))
                _openDropdownKey = null;
        }

        static int JsonInt(JsonElement m, string key) =>
            m.TryGetProperty(key, out var v) && v.TryGetInt32(out int n) ? n : 0;

        ModLine DetailLine(ModInfo m, string title, string thumb, bool child = false)
        {
            var meta = new List<string>();
            if (!string.IsNullOrEmpty(m.Category)) meta.Add(m.Category.ToUpperInvariant());
            if (!string.IsNullOrEmpty(m.Author)) meta.Add("BY " + m.Author.ToUpperInvariant());
            return new ModLine
            {
                Child = child,
                Find = string.Join("\n", title, m.Name, m.Category, m.Author),
                Title = title,
                Files = m.Files,
                Enabled = m.Enabled,
                Thumb = thumb ?? "",
                Names = new[] { m.Name },
                Meta = string.Join("   ·   ", meta),
                About = m.About ?? "",
                Online = m.Online ?? "",
                NewSlots = m.NewSlots,
                Code = m.Code ?? "",
                Added = m.Added,
                Merged = m.Merged,
                Skipped = m.Skipped,
                KeptShared = m.KeptShared,
            };
        }

        // (2026-12-20) every mod is one line now (name, category and warnings side by side), so a long list fits
        static int ModLineHeight(ModLine m) => 34;   // (40 until the list got the room of the buttons under it)

        // ---- Storage: where dump\ and build\ live (tools/data_location.py), and moving them to another drive ----
        string _storageText = "";
        bool _storageBusy;
        async Task StorageStatusAsync()
        {
            if (_storageBusy) return;
            _storageBusy = true; _storageText = "Looking…"; Invalidate();
            string output = "";
            int code = await Task.Run(() => RunPython(new[] { Path.Combine(_repo, "tools", "data_location.py") }, out output));
            _storageText = code == 0 ? output.Trim() : UiLocale.Text("Could not read where the folders are:\n") + output.Trim();
            _storageBusy = false; Invalidate();
        }
        async Task StorageMoveAsync()
        {
            if (_storageBusy) return;
            string target;
            using (var dlg = new FolderBrowserDialog { Description = "The folder on another drive for the game's files (dump) and the compiled game (build): tens of GB", UseDescriptionForTitle = true })
            {
                if (dlg.ShowDialog(this) != DialogResult.OK || string.IsNullOrEmpty(dlg.SelectedPath)) return;
                target = dlg.SelectedPath;
            }
            if (UiLocale.Message(this, UiLocale.Interpolate($"Move dump\\ and build\\ into {target}?\n\nClose the game first. A link is left in their place, so everything finds them where they were. This can take a while."),
                                "OpenSmash", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            _storageBusy = true; _storageText = UiLocale.Text("Moving the folders to ") + target + UiLocale.Text("… (don't start the game)"); Invalidate();
            string output = "";
            int code = await Task.Run(() => RunPython(new[] { Path.Combine(_repo, "tools", "data_location.py"), "--move", target }, out output));
            _storageBusy = false;
            _storageText = (code == 0 ? "Moved.\n" : "The move stopped (what was moved was put back):\n") + output.Trim();
            Invalidate();
        }

        bool _shaderClearing;

        // Settings > Storage > REBUILD SHADERS: this install's compiled shader caches removed (ShaderCache), then
        // Prepare Shaders again with its bar.
        async Task RebuildShadersAsync()
        {
            if (_shaderClearing) return;
            string why = "";
            if (_shaderProc != null && !_shaderProc.HasExited) why = "Prepare Shaders is running. Wait for it to finish.";
            else if ((_gameProcess != null && !_gameProcess.HasExited) || YuzuGameRunning() || _waitingForGame) why = "Close the game before rebuilding the shaders.";
            else if (Busy || _storageBusy) why = "Wait for the current job to finish.";
            if (why.Length > 0) { UiLocale.Message(this, UiLocale.Text(why), "OpenSmash", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            if (UiLocale.Message(this, UiLocale.Text("Rebuild the shaders?\n\nThis install's compiled shaders and graphics caches are deleted and Prepare Shaders compiles them all again. That takes a while, and the first start after it is slower while the graphics driver fills its cache again. Game files, saves and mods are not touched."),
                                 "OpenSmash", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            _shaderClearing = true;
            _shaderUi = true;
            _shaderFrac = 0;
            _shaderDetail = "Deleting the old shaders";
            _shaderEta = "";
            Invalidate();
            List<string> failed;
            try { failed = await Task.Run(() => ShaderCache.Clear(_repo)); }
            finally { _shaderClearing = false; }
            if (failed.Count > 0)
            {
                _shaderUi = false;
                Invalidate();
                UiLocale.Message(this, UiLocale.Text("Some shader files could not be deleted (is the game running?). Close the game and try again.") + "\n\n" + string.Join("\n", failed.Take(8)),
                                 "OpenSmash", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            StartShaders("medium");
        }

        int OsMods(string[] args, Action<string> onLine = null)
        {
            var all = new List<string> { Path.Combine(_repo, "tools", "os_mods.py") };
            all.AddRange(args);
            int code = RunPython(all.ToArray(), out string output, onLine);
            ModManagerProcess.ValidateResult(code, output);
            return code;
        }

        // ---------------------------------------------------------------------------
        // Modding stack. Skyline + ARCropolis are the only things every mod needs,
        // so "setup modding" exists only while one of them is missing.
        bool ModdingInstalled =>
            (File.Exists(Path.Combine(_skylineDir, "exefs", "subsdk9")) ||
             File.Exists(Path.Combine(_repo, "sd", "ultimate", "skyline", "exefs", "subsdk9"))) &&
            File.Exists(Path.Combine(_pluginsDir, "libarcropolis.nro"));

        string[] PluginFileNames()
        {
            try
            {
                if (!Directory.Exists(_pluginsDir)) return Array.Empty<string>();
                return Directory.GetFiles(_pluginsDir, "*.nro")
                    .Select(Path.GetFileNameWithoutExtension)
                    .Where(n => !string.IsNullOrEmpty(n))
                    .ToArray()!;
            }
            catch { return Array.Empty<string>(); }
        }

        static string IniValue(string path, string section, string key)
        {
            if (!File.Exists(path)) return null;
            bool inSection = section == "";
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == ';' || line[0] == '#') continue;
                if (line[0] == '[')
                {
                    int end = line.IndexOf(']');
                    string name = end > 1 ? line.Substring(1, end - 1).Trim() : "";
                    inSection = section != "" && name.Equals(section, StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                if (!inSection) continue;
                int eq = line.IndexOf('=');
                if (eq < 1) continue;
                if (!line.Substring(0, eq).Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
                string v = line.Substring(eq + 1).Trim();
                int cut = v.Length;
                for (int i = 1; i < v.Length; i++)
                    if ((v[i] == ';' || v[i] == '#') && (v[i - 1] == ' ' || v[i - 1] == '\t')) { cut = i; break; }
                return v.Substring(0, cut).Trim();
            }
            return null;
        }

        static string FirstLine(string path)
        {
            if (!File.Exists(path)) return "";
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                if (line.Length > 0 && line[0] != '#') return line;
            }
            return "";
        }

        // The file's lines and its line end (CRLF or LF, kept as the game's writer keeps it: runtime/hle_settings.c).
        static (List<string> Lines, string NewLine, string? Before) ReadForEdit(string path)
        {
            string text = File.Exists(path) ? File.ReadAllText(path) : "";
            string nl = text.Contains("\r\n") ? "\r\n" : text.Contains('\n') ? "\n" : Environment.NewLine;
            var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
            if (lines.Count > 0 && lines[^1] == "") lines.RemoveAt(lines.Count - 1);
            return (lines, nl, File.Exists(path) ? string.Join("\n", lines) : null);
        }

        // Written only when it changed (the file's date then says who wrote last), through a .tmp file.
        static void WriteForEdit(string path, List<string> lines, string nl, string? before)
        {
            if (before != null && string.Join("\n", lines) == before) return;
            string text = lines.Count == 0 ? "" : string.Join(nl, lines) + nl;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            File.Move(tmp, path, true);
        }

        // key = value in the section ("": the keys before any section), as the game's settings menu writes it
        // (runtime/hle_settings.c settings_ini_set): the line changed in place with its comment kept, every other line
        // (comments, keys the launcher does not know) left as it is, nothing written when the value is already there.
        static void SetIni(string path, string section, string key, string value)
        {
            var (lines, nl, before) = ReadForEdit(path);
            bool inSection = section == "";
            int sectionAt = section == "" ? 0 : -1;
            int keyAt = -1, lastAt = -1;
            for (int i = 0; i < lines.Count; i++)
            {
                string line = lines[i].Trim();
                if (line.StartsWith("["))
                {
                    int end = line.IndexOf(']');
                    string name = end > 1 ? line.Substring(1, end - 1).Trim() : "";
                    inSection = section != "" && name.Equals(section, StringComparison.OrdinalIgnoreCase);
                    if (inSection) { sectionAt = i; lastAt = i; }
                    continue;
                }
                if (inSection && line.Length > 0) lastAt = i;
                if (!inSection || line.Length == 0 || line[0] == ';' || line[0] == '#') continue;
                int eq = line.IndexOf('=');
                if (eq > 0 && line.Substring(0, eq).Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) { keyAt = i; break; }
            }
            string row = key + " = " + value;
            if (keyAt >= 0)
            {
                // (as settings_ini_set: what is before the '=' kept, then " value", then the comment with its spaces)
                string raw = lines[keyAt];
                int eq = raw.IndexOf('=');
                string rest = raw.Substring(eq + 1).TrimStart(' ', '\t');
                int cut = rest.Length;
                for (int i = 1; i < rest.Length; i++)
                    if ((rest[i] == ';' || rest[i] == '#') && (rest[i - 1] == ' ' || rest[i - 1] == '\t')) { cut = i; break; }
                int ws = cut;
                if (cut < rest.Length) while (ws > 0 && (rest[ws - 1] == ' ' || rest[ws - 1] == '\t')) ws--;
                lines[keyAt] = raw.Substring(0, eq + 1) + " " + value + rest.Substring(ws);
            }
            else if (section == "")
            {
                int insertAt = lines.Count;
                for (int i = 0; i < lines.Count; i++)
                    if (lines[i].TrimStart().StartsWith("[")) { insertAt = i; break; }
                while (insertAt > 0 && lines[insertAt - 1].Trim() == "" && insertAt < lines.Count) insertAt--;   // (before the blank line above a section)
                lines.Insert(insertAt, row);
            }
            else if (sectionAt >= 0) lines.Insert(lastAt + 1, row);   // (after the section's last line, as the game adds)
            else
            {
                if (lines.Count > 0 && lines[lines.Count - 1].Trim() != "") lines.Add("");
                lines.Add("[" + section + "]");
                lines.Add(row);
            }
            WriteForEdit(path, lines, nl, before);
        }

        static void SetFirstLine(string path, string value)
        {
            var (lines, nl, before) = ReadForEdit(path);
            int at = -1;
            for (int i = 0; i < lines.Count; i++)
            {
                string t = lines[i].Trim();
                if (t.Length > 0 && t[0] != '#') { at = i; break; }
            }
            if (string.IsNullOrEmpty(value)) { if (at >= 0) lines.RemoveAt(at); }
            else if (at >= 0) lines[at] = value;
            else lines.Add(value);
            WriteForEdit(path, lines, nl, before);
        }

        void ReadSettings()
        {
            string roomPassword = _iniValues.GetValueOrDefault("room_password", "");   // (this run's only: read again, it stays)
            _iniValues.Clear();
            _changed.Clear();
            _iniValues["room_password"] = roomPassword;
            string display = GameFolder.ConfigFile(_repo, "display.ini");
            string pads = GameFolder.ConfigFile(_repo, "controllers.ini");
            // A value the files don't have is the game's own default (SettingDefaults.cs, checked against the runtime).
            string D(string key) => IniValue(display, "", key) ?? SettingDefaults.Of(key);
            _iniValues["ui_language"] = D("ui_language");
            UiLocale.Select(_iniValues["ui_language"]);
            foreach (string key in new[] { "window", "width", "height", "pacing", "render_scale", "gpu", "hide_cursor", "overlay", "net_ping", "volume" })
                _iniValues[key] = D(key);
            _iniValues["window_size"] = _iniValues["width"] + "x" + _iniValues["height"];
            _iniValues["renderer"] = SettingDefaults.RendererShown(D("renderer"), IniValue(display, "", "renderer_menu"));   // (#429)
            // (the in-game menu's own settings: SettingDefaults.MenuTable)
            _iniValues["language"] = SettingDefaults.Language(D("language"));
            _iniValues["aspect"] = D("aspect").Trim();
            string delayFile = GameFolder.ConfigFile(_repo, "online_delay.txt");
            _iniValues["online_delay"] = SettingDefaults.OnlineDelay(File.Exists(delayFile) ? FirstLine(delayFile) : SettingDefaults.OfFile("online_delay.txt"));
            _iniValues["keyboard_player"] = IniValue(pads, "general", "keyboard_player") ?? SettingDefaults.Of("keyboard_player");
            _iniValues["background"] = IniValue(pads, "general", "background") ?? SettingDefaults.Of("background");
            // online_server.txt is the truth (the game's settings menu writes it too); launcher.ini only remembers the
            // code and the server typed here, for when that choice is picked again.
            string serverFile = GameFolder.ConfigFile(_repo, "online_server.txt");
            // (no file, or no line: the official lobby, the launchers' default - OpenSmash.Core.OnlineSettings; written below)
            string line = File.Exists(serverFile) ? FirstLine(serverFile) : "";
            bool unset = string.IsNullOrWhiteSpace(line);
            if (unset) line = OpenSmash.Core.OnlineSettings.Official;
            var (lobby, code, server) = SettingDefaults.LobbyFromLine(line);
            string launcherIni = GameFolder.ConfigFile(_repo, "launcher.ini");
            _iniValues["lobby"] = lobby;
            _iniValues["code"] = code != "" || lobby == "host" ? code : IniValue(launcherIni, "opensmash", "code") ?? "";
            string savedServer = IniValue(launcherIni, "opensmash", "server") ?? "";
            if (SettingDefaults.MeansPublicLobby(savedServer)) savedServer = "";   // (issue #389: an old public lobby, not "your own server")
            _iniValues["server"] = server != "" ? server : savedServer;
            // (the gone North American lobby's address still in online_server.txt: written as what it means, the Public
            // lobby's "auto" - or the lobby code's line - so no launcher puts it back; issue #389)
            if (File.Exists(serverFile) && SettingDefaults.IsOldLobbyLine(line))
            {
                try { SetFirstLine(serverFile, SettingDefaults.LineFromLobby(lobby, code, server)); } catch { }
            }
            string directFile = GameFolder.ConfigFile(_repo, "online_direct.txt");
            string direct = File.Exists(directFile) ? FirstLine(directFile) : SettingDefaults.OfFile("online_direct.txt");
            _iniValues["direct"] = direct.StartsWith("off", StringComparison.OrdinalIgnoreCase) ? "off" : "on";
            _iniValues["name"] = FirstLine(GameFolder.ConfigFile(_repo, "online_name.txt"));
            // (Europe, North America East or South America: "auto" shows as the region it plays on, written only when one is picked)
            _iniValues["region"] = OpenSmash.Core.OnlineSettings.RegionShown(_repo);
            // (what the lobby choice does not use, shown reset: an official lobby's leftover code, server or Direct
            // connections from an older launcher's files - the game's line has none of them; an unset line is written
            // below as the official lobby)
            OpenSmash.Core.OnlineSettings.Normalize(_iniValues);
            if (unset) _changed.Add("lobby");
            ReadRoomRows(launcherIni);
            _lobbyShown = _iniValues["lobby"];
            RegionView();
            _iniValues["reports"] = FileSaysOff(Path.Combine(_repo, "config", "crash_reports.txt")) ? "off" : "on";
            _iniValues["telemetry"] = OpenSmash.Core.PerfReport.Enabled(_repo) ? "on" : "off";
            _iniValues["setup_reports"] = OpenSmash.Core.SetupReport.SettingOn(_repo) ? "on" : "off";
            _iniValues["complete_save"] = OpenSmash.Core.CompleteSave.SettingOn(_repo) ? "on" : "off";
            _iniValues["unlock_fighters"] = OpenSmash.Core.CompleteSave.UnlockSettingOn(_repo) ? "on" : "off";
            _saveDisk = OpenSmash.Core.DiskSpace.Saving(_repo);   // (Storage page: config\save_disk.txt)
            foreach (string key in new[] { "gpu", "language", "aspect" })   // (a value typed by hand that the list lacks: shown as it is)
            {
                var row = _settings.First(s => s.Key == key);
                if (!row.Values.Contains(_iniValues[key]))
                {
                    row.Values = row.Values.Append(_iniValues[key]).ToArray();
                    row.Labels = row.Labels.Append(_iniValues[key]).ToArray();
                }
            }
            // (hosting is the Host / Join button's: listed only while the game's menu has it set)
            var lobbyRow = _settings.First(s => s.Key == "lobby");
            lobbyRow.Values = LobbyValues(GameLobby() == "host");
            lobbyRow.Labels = LobbyLabels(GameLobby() == "host");
            _settingsLoaded = true;
            _settingsStamp = SettingsFilesStamp();
            var size = _settings.First(s => s.Key == "window_size");
            if (!size.Values.Contains(_iniValues["window_size"]))
            {
                size.Values = new[] { _iniValues["window_size"] }.Concat(size.Values).ToArray();
                if (size.Labels != null) size.Labels = new[] { _iniValues["window_size"].Replace("x", " × ") }.Concat(size.Labels).ToArray();
            }
            var scale = _settings.First(s => s.Key == "render_scale");
            if (!scale.Values.Contains(_iniValues["render_scale"]))
            {
                scale.Values = scale.Values.Append(_iniValues["render_scale"]).ToArray();
                scale.Labels = scale.Labels.Append(_iniValues["render_scale"]).ToArray();
            }
            LoadTheme();   // (launcher.ini [theme]: OpenSmash.Avalonia writes it too)
            ArenaFillValues();   // (Settings > SSBU Arena's rows: LauncherForm.ArenaSettings.cs)
            if (_changed.Count > 0) PersistSettings();   // (the official lobby of an unset file, the stale values reset)
        }

        // The files the Settings page shows, newest change first: the game's settings menu (Esc) writes the same ones.
        static readonly string[] SettingsFiles = { "display.ini", "controllers.ini", "online_server.txt", "online_direct.txt", "online_name.txt", "online_delay.txt", "launcher.ini" };
        DateTime _settingsStamp;

        DateTime SettingsFilesStamp()
        {
            var newest = DateTime.MinValue;
            foreach (string name in SettingsFiles)
            {
                try
                {
                    string path = GameFolder.ConfigFile(_repo, name);
                    if (File.Exists(path) && File.GetLastWriteTimeUtc(path) > newest) newest = File.GetLastWriteTimeUtc(path);
                }
                catch { }
            }
            // (the server region and Auto's pick - the game's menu writes them too - and the reports' switch: config's own)
            // (and the Yuzu room's rows: yuzu_client.json, which the room page saves too)
            foreach (string name in new[] { "server_region.txt", "server_region_auto.txt", "crash_reports.txt", OpenSmash.Core.SetupReport.SettingFile, OpenSmash.Core.DiskSpace.SettingFile, "yuzu_client.json" })
            {
                try
                {
                    string path = Path.Combine(_repo, "config", name);
                    if (File.Exists(path) && File.GetLastWriteTimeUtc(path) > newest) newest = File.GetLastWriteTimeUtc(path);
                }
                catch { }
            }
            return newest;
        }

        // The files read again when they changed since the page read (or wrote) them: the game's settings menu, a text
        // editor. A change made here and not yet written (a private lobby still without its code) stays as it is.
        void ReloadSettingsIfChanged()
        {
            if (!_settingsLoaded || _editingKey != null || _persisting || _volDragging) return;
            if (SettingsFilesStamp() == _settingsStamp) return;
            var pending = _changed.ToDictionary(k => k, k => _iniValues.GetValueOrDefault(k, ""));
            try { ReadSettings(); }
            catch { return; }
            foreach (var kv in pending) { _iniValues[kv.Key] = kv.Value; _changed.Add(kv.Key); }
            var sizeRow = _settings.First(s => s.Key == "window_size");
            if (pending.ContainsKey("window_size") && !sizeRow.Values.Contains(_iniValues["window_size"]))
            {
                sizeRow.Values = new[] { _iniValues["window_size"] }.Concat(sizeRow.Values).ToArray();
                if (sizeRow.Labels != null) sizeRow.Labels = new[] { _iniValues["window_size"].Replace("x", " × ") }.Concat(sizeRow.Labels).ToArray();
            }
            Invalidate();
        }

        bool SettingOn(Setting s)
        {
            if (IsArenaKey(s.Key)) return ArenaRowOn(s);
            string lobby = _iniValues.GetValueOrDefault("lobby", OpenSmash.Core.OnlineSettings.Official);
            // (the Online rows: OpenSmash.Core.OnlineSettings, the same in every launcher. The official servers are relay
            // only: no Direct connections; the official lobby has no code and no server of one's own; the region is the
            // official lobby's - an install that names its own official server has none)
            if (s.Key is "name" or "net_ping" or "online_delay" or "direct" or "code" or "server" or "region" || s.Key.StartsWith("room_")) return OpenSmash.Core.OnlineSettings.Shown(s.Key, lobby, _regionOverride);
            return true;
        }

        string ShownValue(Setting s)
        {
            string v = _iniValues.GetValueOrDefault(s.Key, s.Text || s.Slider || s.Values.Length == 0 ? "" : s.Values[0]);
            if (s.Slider) return v;
            if (s.Key == "room_password" && v != "") return "\u2022\u2022\u2022\u2022\u2022\u2022\u2022\u2022";   // (never shown, nor its length)
            if (s.Text) return v == "" ? SettingCatalog.Placeholder(s.Key) : v;
            if (s.Key == "region" && _regionOverride && _regionShown != null) return _regionShown;   // (an install's own official server)
            if (s.Labels != null)
            {
                int i = Array.IndexOf(s.Values, v);
                if (i >= 0 && i < s.Labels.Length) return s.Labels[i];
            }
            return v;
        }

        void CommitEdit()
        {
            if (_editingKey == null || _settingEdit == null || !_settingEdit.Visible) return;
            string typed = _editingKey == "room_password" ? _settingEdit.Text : _settingEdit.Text.Trim();   // (a password's spaces are its own)
            if (IsArenaKey(_editingKey))
            {   // (an SSBU Arena text row: sent to SSBU Arena, not written to OpenSmash's files)
                string key = _editingKey;
                _settingEdit.Visible = false;
                _editingKey = null;
                if (_iniValues.GetValueOrDefault(key, "") != typed) ArenaWrite(key, typed);
                Invalidate();
                return;
            }
            if (_iniValues.GetValueOrDefault(_editingKey, "") != typed && _editingKey != "room_password") _changed.Add(_editingKey);   // (the password: this run only, never written)
            _iniValues[_editingKey] = typed;
            _settingEdit.Visible = false;
            _settingEdit.UseSystemPasswordChar = false;
            _editingKey = null;
            Invalidate();
            PersistSettings();
        }

        void BeginEdit(Setting s)
        {
            if (!SettingOn(s) || !_editRects.TryGetValue(s.Key, out var r)) return;
            CommitEdit();
            _editingKey = s.Key;
            // (Room password: masked - a multi-line box shows no password characters, so it is one line while it is edited;
            // a room's address can be a long host name, its nickname 20 characters: YuzuRoomSettings)
            bool secret = s.Key == "room_password";
            if (_settingEdit.Multiline == secret) _settingEdit.Multiline = !secret;
            _settingEdit.UseSystemPasswordChar = secret;
            _settingEdit.MaxLength = s.Key switch { "room_server" => 255, "room_nickname" => 20, "room_password" => 128, _ => 64 };
            SendMessageStr(_settingEdit.Handle, 0x1501, (IntPtr)1, SettingCatalog.Placeholder(s.Key));   // (EM_SETCUEBANNER: shown while the box is empty)
            _settingEdit.Text = _iniValues.GetValueOrDefault(s.Key, "");
            _editPlaced = Rectangle.Empty;
            FitSettingEdit(r);
            _settingEdit.Visible = true;
            _settingEdit.BringToFront();
            _settingEdit.Focus();
            _settingEdit.SelectAll();
        }

        void OpenPadsFile()
        {
            string pads = GameFolder.ConfigFile(_repo, "controllers.ini");
            if (File.Exists(pads)) Process.Start(new ProcessStartInfo("notepad.exe", "\"" + pads + "\"") { UseShellExecute = true });
            else UiLocale.Message("controllers.ini is written the first time the game starts.", "OpenSmash");
        }

        // A change is written as soon as it is made, and again when the window closes.
        void WriteSetting(string key, string value)
        {
            if (IsArenaKey(key)) { ArenaWrite(key, value); return; }   // (Settings > SSBU Arena: LauncherForm.ArenaSettings.cs)
            if (key == "theme_preset") { ApplyThemePreset(value); return; }   // (launcher.ini [theme]: LauncherForm.Theme.cs)
            // Write only on a user change: closing after a game must not overwrite its language choice.
            if (key == "ui_language")
            {
                try { SetIni(GameFolder.ConfigFile(_repo, "display.ini"), "", key, value); }
                catch (Exception ex) { UiLocale.Message(UiLocale.Format("Could not save interface language: {0}", ex.Message), "OpenSmash"); return; }
                UiLocale.Select(value);
            }
            if (key == "lobby" && value == YuzuLobby)
            {
                // (Online mode's Yuzu room: launcher.ini remembers it; online_server.txt keeps the game's own line, untouched)
                if (_lobbyShown != YuzuLobby)
                {
                    try { OpenSmash.Core.OnlineSettings.SaveRoomMode(GameFolder.ConfigFile(_repo, "launcher.ini"), true); }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    { _iniValues["lobby"] = _lobbyShown ?? OpenSmash.Core.OnlineSettings.Official; UiLocale.Message(ex.Message, "OpenSmash"); return; }
                    _lobbyUnderRoom = _lobbyShown;
                }
                _iniValues["lobby"] = YuzuLobby;
                _lobbyShown = YuzuLobby;
                _settingsStamp = SettingsFilesStamp();   // (what was just written is what the page shows)
                if (_editingKey != null && !SettingVisible(_editingKey)) { _settingEdit.Visible = false; _editingKey = null; }
                Invalidate();
                return;
            }
            if (key is "room_server" or "room_nickname" or "room_format")
            {   // (config/yuzu_client.json once the three are valid: WriteSettingsFiles)
                _iniValues[key] = value;
                _changed.Add(key);
                PersistSettings();
                return;
            }
            if (key == "lobby")
            {
                // (OpenSmash.Core.OnlineSettings: what the new choice does not use is reset, and written with it)
                // (the lists set the value before calling here: the choice shown before is the one remembered)
                string before = _lobbyShown;
                if (before == YuzuLobby)
                {   // (leaving Yuzu room: launcher.ini forgets it, and the choice goes on from the game's own line)
                    try { OpenSmash.Core.OnlineSettings.SaveRoomMode(GameFolder.ConfigFile(_repo, "launcher.ini"), false); }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    { _iniValues["lobby"] = YuzuLobby; UiLocale.Message(ex.Message, "OpenSmash"); return; }
                    before = _lobbyUnderRoom ?? OpenSmash.Core.OnlineSettings.Official;
                    _lobbyUnderRoom = null;
                }
                foreach (var k in OpenSmash.Core.OnlineSettings.Choose(_iniValues, value, before)) _changed.Add(k);
                // (hosting keeps launcher.ini's remembered code: back to the private lobby with it)
                if (before == "host" && value == "private" && _iniValues.GetValueOrDefault("code", "") == "")
                { _iniValues["code"] = IniValue(GameFolder.ConfigFile(_repo, "launcher.ini"), "opensmash", "code") ?? ""; _changed.Add("code"); }
                _lobbyShown = value;
                if (_editingKey != null && !SettingVisible(_editingKey)) { _settingEdit.Visible = false; _editingKey = null; }
                PersistSettings();
                return;
            }
            _iniValues[key] = value;
            _changed.Add(key);
            if (key == "window_size" && value.Contains('x'))
            {
                var parts = value.Split('x');
                _iniValues["width"] = parts[0];
                _iniValues["height"] = parts[1];
                _changed.Add("width");
                _changed.Add("height");
            }
            PersistSettings();
            if (OpenSmash.Core.Arena.ArenaShared.ArenaIdOf(key) != null) ArenaSharedChanged(key);   // (region, ping, crash reports: SSBU Arena's too)
        }

        bool _persisting;

        // "Save disk space" (Settings > Storage): config\save_disk.txt, which the installer and tools\build_game.py read
        // at every build (OpenSmash.Core DiskSpace.cs). Off by default; written at once, like the other switches.
        bool _saveDisk;

        void ToggleSaveDisk()
        {
            if (!_settingsLoaded) ReadSettings();
            try
            {
                OpenSmash.Core.DiskSpace.SetSaving(_repo, !_saveDisk);
                _saveDisk = !_saveDisk;
                _settingsStamp = SettingsFilesStamp();   // (what was just written is what the page shows)
            }
            catch { }
            Invalidate();
        }

        void PersistSettings()
        {
            if (!_settingsLoaded || _persisting) return;
            _persisting = true;
            try { WriteSettingsFiles(); }
            catch { }
            finally { _persisting = false; }
        }

        void WriteSettingsFiles()
        {
            string lobby = GameLobby();   // (never Yuzu room: online_server.txt is the game's)
            string code = _iniValues.GetValueOrDefault("code", "").Replace(" ", "");
            string host = _iniValues.GetValueOrDefault("server", "").Trim();
            // (a private lobby needs its code, a server of one's own its host:port: until then the game's file keeps the
            // last complete choice - never a made-up address)
            bool serverReady = OpenSmash.Core.OnlineSettings.Missing(lobby, code, host) == null;
            string server = SettingDefaults.LineFromLobby(lobby, code, host);
            // Only what was changed here since the files were read: the game's own settings menu (Esc)
            // writes these files too, while this window waits hidden for the game to close - writing
            // every value back when it closed put the game's changes (the renderer, the window...) back
            // to what they were before the game started.
            string display = GameFolder.ConfigFile(_repo, "display.ini"), pads = GameFolder.ConfigFile(_repo, "controllers.ini");
            foreach (string key in new[] { "window", "width", "height", "pacing", "render_scale", "gpu", "renderer", "hide_cursor", "overlay", "net_ping", "volume", "language", "aspect" })
                if (_changed.Contains(key)) SetIni(display, "", key, _iniValues.GetValueOrDefault(key, SettingDefaults.Of(key)));
            if (_changed.Contains("online_delay"))
                SetFirstLine(GameFolder.ConfigFile(_repo, "online_delay.txt"), _iniValues.GetValueOrDefault("online_delay", SettingDefaults.OfFile("online_delay.txt")));
            // (the renderer as the in-game menu writes it: renderer_menu too, so an older launcher's "renderer = d3d11"
            // later still means this choice: runtime/gpu_display.c, #429)
            if (_changed.Contains("renderer")) SetIni(display, "", "renderer_menu", _iniValues.GetValueOrDefault("renderer", SettingDefaults.Of("renderer")));
            foreach (string key in new[] { "keyboard_player", "background" })
                if (_changed.Contains(key)) SetIni(pads, "general", key, _iniValues.GetValueOrDefault(key, SettingDefaults.Of(key)));
            bool serverChanged = _changed.Contains("lobby") || _changed.Contains("code") || _changed.Contains("server");
            if (serverReady && serverChanged)
                SetFirstLine(GameFolder.ConfigFile(_repo, "online_server.txt"), server);
            if (_changed.Contains("name"))
                SetFirstLine(GameFolder.ConfigFile(_repo, "online_name.txt"), _iniValues.GetValueOrDefault("name", "").Trim());
            if (_changed.Contains("direct"))
                SetFirstLine(GameFolder.ConfigFile(_repo, "online_direct.txt"), _iniValues.GetValueOrDefault("direct", "on"));
            try
            {
                if (_changed.Contains("reports"))
                {
                    Directory.CreateDirectory(Path.Combine(_repo, "config"));
                    File.WriteAllText(Path.Combine(_repo, "config", "crash_reports.txt"), _iniValues.GetValueOrDefault("reports", "on") == "off" ? "off" : "on");
                }
                if (_changed.Contains("telemetry")) OpenSmash.Core.PerfReport.SetEnabled(_repo, _iniValues.GetValueOrDefault("telemetry", "on") != "off");
                if (_changed.Contains("setup_reports")) OpenSmash.Core.SetupReport.SetSetting(_repo, _iniValues.GetValueOrDefault("setup_reports", "on") != "off");
                if (_changed.Contains("complete_save")) OpenSmash.Core.CompleteSave.SetSetting(_repo, _iniValues.GetValueOrDefault("complete_save", "on") != "off");
                if (_changed.Contains("unlock_fighters")) OpenSmash.Core.CompleteSave.SetUnlockSetting(_repo, _iniValues.GetValueOrDefault("unlock_fighters", "on") != "off");
                if (_changed.Contains("region"))
                {
                    OpenSmash.Core.ServerRegion.SetSetting(_repo, _iniValues.GetValueOrDefault("region", "auto"));
                    _ = RegionChanged();   // (LauncherForm.Community.cs: the players online and the leaderboard are that region's)
                }
            }
            catch { }
            // (the Yuzu room's rows: config/yuzu_client.json once all three are valid - YuzuRoomSettings.Save; until then kept
            // here, as a half-typed server of one's own is, and Play says what is missing)
            bool roomPending = false;
            if (RoomFileKeys.Any(_changed.Contains))
            {
                var room = RoomRowSettings();
                roomPending = room.Validate() != null;
                if (!roomPending) room.Save(_repo);
            }
            _changed.Clear();   // (written: the game's later changes stay)
            if (roomPending) foreach (string k in RoomFileKeys) _changed.Add(k);
            _settingsStamp = SettingsFilesStamp();   // (what was just written is what the page shows)
            if (serverChanged && !serverReady) { _changed.Add("lobby"); _changed.Add("code"); _changed.Add("server"); }
            // (only when changed here: written at every close, a stale copy once hid the lobby the game's menu had picked)
            if (serverChanged)
            {
                // (a code or a server reset by the lobby choice is reset in the remembered copy too: none comes back stale)
                string launcherIni = GameFolder.ConfigFile(_repo, "launcher.ini");
                if (lobby != "host" && (code != "" || !string.IsNullOrEmpty(IniValue(launcherIni, "opensmash", "code")))) SetIni(launcherIni, "opensmash", "code", code);
                if (host != "" || !string.IsNullOrEmpty(IniValue(launcherIni, "opensmash", "server"))) SetIni(launcherIni, "opensmash", "server", host);
            }
        }

        bool SaveGameSettings()
        {
            if (!_settingsLoaded) ReadSettings();
            CommitEdit();
            ReloadSettingsIfChanged();   // (Play checks and starts with what the files say now, plus what was changed here)
            string lobby = _iniValues.GetValueOrDefault("lobby", OpenSmash.Core.OnlineSettings.Official);
            string code = _iniValues.GetValueOrDefault("code", "").Replace(" ", "");
            string host = _iniValues.GetValueOrDefault("server", "").Trim();
            string missing = OpenSmash.Core.OnlineSettings.Missing(lobby, code, host);
            if (_privatePlay != null || lobby == YuzuLobby) missing = null;   // (Host / Join plays without the saved lobby; a Yuzu room, without OpenSmash's)
            if (missing == "code")
            {
                UiLocale.Message("Type a lobby code: a word your friends type too.", "OpenSmash");
                return false;
            }
            if (missing == "server")
            {
                UiLocale.Message("Type your friend's room code, or a server as host:port.", "OpenSmash");
                return false;
            }
            WriteSettingsFiles();
            PresenceStop();   // (the game starts next: its own Rich Presence takes over from the launcher's)
            return true;
        }

        // ---------------------------------------------------------------------------
        // View switching
        void GoView(string name, bool record = true)
        {
            if (name == "home") name = "play";   // (0.6.0: no home page; PLAY is the first page)
            if (name != "mods" && (_modFind.Length > 0 || _modFindOn || _modShow != "all"))
            {   // (the Mods page's search and filter do not outlive the page)
                _modFind = ""; _modFindOn = false; _modShow = "all";
                BuildModLines();
            }
            if (record && name != _view)
            {
                if (name == "play") _navBack.Clear();
                else _navBack.Push(_view);
            }
            if (_view == "settings" && name != "settings") CommitEdit();
            if (_view == "yuzu" && name != "yuzu") PullRoomFields();   // (the room page's fields back into Settings > Online's rows)
            if (_yuzuPage != null && name != "yuzu") _yuzuPage.Visible = false;
            if (name != "remap") LeaveRemap();
            if (name != "sticks") LeaveSticks();
            _view = name;
            KeyPreview = name == "yuzu";
            _sel = 0;
            _hover = "";
            // Hide the WebView when leaving the marketplace. Entering is handled by
            // PaintModsBrowser, which sizes it before making it visible (no flicker).
            if (_marketplaceWebView != null && name != "mods_browser")
            {
                _marketplaceWebView.Visible = false;
            }
            
            if (name == "mods" || name == "setup_modding") UpdateMods();
            if (name == "settings") { if (!_settingsLoaded) ReadSettings(); else ReloadSettingsIfChanged(); }
            _fighterPickOpen = false;   // (the PROFILE page's fighter list does not stay open over a change of page)
            if (name == "competitive") _ = RankedRefresh();   // (LauncherForm.Competitive.cs)
            if (name == "news") NewsEnter();   // (LauncherForm.Notices.cs)
            if (name == "play") PlayEnter();   // (LauncherForm.PlayMenu.cs)

            // The marketplace caches what is installed (plugins, loaders, mods) so its
            // requirement chips stay accurate; refresh it whenever it is opened.
            if (name == "mods_browser") _ = PushInstalledState();

            Invalidate();
        }

        void GoBack()
        {
            string prev = _navBack.Count > 0 ? _navBack.Pop() : "play";
            GoView(prev, record: false);
        }

        // ---------------------------------------------------------------------------
        // Hit-testing
        void AddHit(string id, float x, float y, float w, float h)
        {
            _hits.Add(new Hit { Id = id, X = x, Y = y, W = w, H = h });
        }

        string HitAt(int px, int py)
        {
            for (int i = _hits.Count - 1; i >= 0; i--)
            {
                var h = _hits[i];
                if (px >= h.X && px <= h.X + h.W && py >= h.Y && py <= h.Y + h.H) return h.Id;
            }
            return "";
        }

        // ---------------------------------------------------------------------------
        // Drawing helpers
        Brush Brush(Color c) => new SolidBrush(c);

        void DrawText(Graphics g, string text, Font font, Color color, float x, float y, float w, float h, StringAlignment align = StringAlignment.Near, StringAlignment valign = StringAlignment.Center)
            => Theme.DrawText(g, text, font, color, x, y, w, h, align, valign);

        void DrawTextSpaced(Graphics g, string text, Font font, Color color, float x, float y, float extra)
            => Theme.DrawTextSpaced(g, text, font, color, x, y, extra);

        GraphicsPath RoundRect(float x, float y, float w, float h, float r) => Theme.RoundRect(x, y, w, h, r);

        void FillAccentBar(Graphics g, float x, float y, float w, float h, float r, int alpha)
            => Theme.FillAccentBar(g, x, y, w, h, r, alpha);

        // ---------------------------------------------------------------------------
        // Size formatting
        string FormatSize(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1048576) return $"{(bytes / 1024.0):N0} KB";
            if (bytes < 1073741824) return $"{(bytes / 1048576.0):N0} MB";
            return $"{(bytes / 1073741824.0):N2} GB";
        }

        // ---------------------------------------------------------------------------
        // Mouse events
        void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (_settingsThumbDrag && _settingsMaxScroll > 0 && _settingsTrackH > _settingsThumbH)
            {
                float travel = _settingsTrackH - _settingsThumbH;
                float frac = (e.Y - _settingsThumbGrab - _settingsTrackTop) / travel;
                ScrollSettings(Math.Clamp(frac, 0f, 1f) * _settingsMaxScroll);
            }
            if (_fighterBarDrag) FighterBarTo(e.Y);   // (LauncherForm.Competitive.cs)
            if (_modThumbDrag && _modMaxScroll > 0 && _modTrackH > _modThumbH)
            {
                float travel = _modTrackH - _modThumbH;
                float frac = (e.Y - _modThumbGrab - _modTrackTop) / travel;
                _modScroll = (int)Math.Round(Math.Clamp(frac, 0f, 1f) * _modMaxScroll);
                Invalidate();
            }
            if (_volDragging && _volTrackValid && _volTrackW > 0)
            {
                float frac = (e.X - _volTrackX) / _volTrackW;
                frac = Math.Clamp(frac, 0f, 1f);
                int val = (int)Math.Round(frac * 100f);
                val = (int)(Math.Round(val / 5.0) * 5);
                _iniValues["volume"] = val.ToString();
                _changed.Add("volume");
                Invalidate();
            }
            string id = HitAt(e.X, e.Y);
            if (id != _hover)
            {
                _hover = id;
                _keys = false;
                bool beam = id != null && id.StartsWith("set:") && id.EndsWith(":dd")
                    && int.TryParse(id.Substring(4, id.Length - 7), out int beamIdx)
                    && beamIdx >= 0 && beamIdx < _settings.Length && _settings[beamIdx].Text;
                Cursor = string.IsNullOrEmpty(id) ? Cursors.Default : beam ? Cursors.IBeam : Cursors.Hand;

                // Track dropdown option hover
                if (id != null && id.StartsWith("set:") && id.Contains(":opt:"))
                {
                    var parts = id.Split(':');
                    _dropdownHoverIndex = parts.Length > 3 && int.TryParse(parts[3], out int hoverIdx) ? hoverIdx : -1;
                }
                else if (id != null && id.StartsWith("modpick:opt:"))
                    _dropdownHoverIndex = int.Parse(id.Substring("modpick:opt:".Length));
                else if (id == null || (!id.StartsWith("modpick:") && !(id.StartsWith("set:") && id.Contains(":opt:"))))
                    _dropdownHoverIndex = -1;
                Invalidate();
            }
            else if (!string.IsNullOrEmpty(id))
                _keys = false;
        }

        void OnMouseLeave(object sender, EventArgs e)
        {
            if (!string.IsNullOrEmpty(_hover) || _pressed != "")
            {
                _hover = "";
                _pressed = "";
                _keys = false;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        void OnMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                string id = HitAt(e.X, e.Y);
                if (!string.IsNullOrEmpty(id) && id != "setscroll" && id != "modscroll" && !id.StartsWith("vol:"))
                {
                    if (_pressed != id) { _pressed = id; Invalidate(); }
                }
                if (id == "comp:fighter:bar") FighterBarDown(e.Y);   // (LauncherForm.Competitive.cs: the fighter list's bar)
                // (a press anywhere outside the open fighter list closes it; what was pressed still gets its click)
                if (_fighterPickOpen && !id.StartsWith("comp:pick:") && !id.StartsWith("comp:fighter")) { _fighterPickOpen = false; Invalidate(); }
                if (id == "setscroll")
                {
                    Tag = id;
                    _settingsThumbDrag = true;
                    float thumbY = _settingsTrackTop;
                    if (_settingsMaxScroll > 0 && _settingsTrackH > _settingsThumbH)
                        thumbY += (_settingsTrackH - _settingsThumbH) * (_settingsScroll / _settingsMaxScroll);
                    if (e.Y < thumbY || e.Y > thumbY + _settingsThumbH)
                    {
                        float travel = Math.Max(1, _settingsTrackH - _settingsThumbH);
                        float frac = (e.Y - _settingsThumbH / 2f - _settingsTrackTop) / travel;
                        ScrollSettings(Math.Clamp(frac, 0f, 1f) * _settingsMaxScroll);
                        _settingsThumbGrab = _settingsThumbH / 2f;
                    }
                    else
                        _settingsThumbGrab = e.Y - thumbY;
                }
                else if (id == "modscroll")
                {
                    Tag = id;
                    _modThumbDrag = true;
                    float thumbY = _modTrackTop;
                    if (_modMaxScroll > 0 && _modTrackH > _modThumbH)
                        thumbY += (_modTrackH - _modThumbH) * _modScroll / _modMaxScroll;
                    if (e.Y < thumbY || e.Y > thumbY + _modThumbH)
                    {
                        float travel = Math.Max(1, _modTrackH - _modThumbH);
                        float frac = (e.Y - _modThumbH / 2f - _modTrackTop) / travel;
                        _modScroll = (int)Math.Round(Math.Clamp(frac, 0f, 1f) * _modMaxScroll);
                        _modThumbGrab = _modThumbH / 2f;
                        Invalidate();
                    }
                    else
                        _modThumbGrab = e.Y - thumbY;
                }
                else if (!string.IsNullOrEmpty(id))
                {
                    Tag = id;
                    if (id.StartsWith("vol:")) _volDragging = true;
                }
                else
                {
                    // Drag window
                    ReleaseCapture();
                    SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero);
                }
            }
            else if (e.Button == MouseButtons.Right && _view == "settings")
            {
                // A setting's row ("set:N") or its value box ("set:N:dd") steps back one value; an open list's options
                // ("set:N:opt:V") and one-value rows (buttons: theme colors, SSBU Arena's actions) are left alone.
                int idx = SettingRowIndex(HitAt(e.X, e.Y));
                if (idx >= 0 && idx < _settings.Length && _settings[idx].Values.Length > 1)
                {
                    CycleSetting(idx, -1);
                    Invalidate();
                }
            }
        }

        /// <summary>The setting index of a settings row's hit id: "set:N" or "set:N:dd" -> N; anything else -> -1.
        /// (A right click on a list's value box gave "set:N:dd" to int.Parse: the launcher closed.)</summary>
        internal static int SettingRowIndex(string? id)
        {
            if (id == null || !id.StartsWith("set:", StringComparison.Ordinal)) return -1;
            string rest = id.Substring(4);
            if (rest.EndsWith(":dd", StringComparison.Ordinal)) rest = rest.Substring(0, rest.Length - 3);
            return int.TryParse(rest, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int idx) ? idx : -1;
        }

        void OnMouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && Tag is string id && HitAt(e.X, e.Y) == id)
            {
                _lastClickX = e.X;
                ActivateHit(id);
            }
            if (_volDragging)
                WriteSetting("volume", _iniValues.GetValueOrDefault("volume", "100"));
            _volDragging = false;
            _settingsThumbDrag = false;
            _modThumbDrag = false;
            _fighterBarDrag = false;
            Tag = null;
            if (_pressed != "") { _pressed = ""; Invalidate(); }
        }

        void OnMouseWheel(object sender, MouseEventArgs e)
        {
            if (_view == "presets") { PresetEditorWheel(e.Delta); return; }
            if (_view == "competitive" && CompetitiveWheel(e.Delta)) return;   // (LauncherForm.Competitive.cs: the fighter list)
            if (_view == "mods")
            {
                if (_openDropdownKey != null && _openDropdownKey.StartsWith("modpick:"))
                {
                    _ddFirst -= Math.Sign(e.Delta);
                    Invalidate();
                    return;
                }
                float step = _modLines.Count > 0 ? _modLines[0].RowH : 68f;
                _modScroll = (int)Math.Clamp(_modScroll - Math.Sign(e.Delta) * step, 0, Math.Max(0, _modMaxScroll));
                Invalidate();
            }
        }

        // Borderless + ShowInTaskbar still needs APPWINDOW or the button can stay missing until click.
        protected override CreateParams CreateParams
        {
            get
            {
                const int WsExAppWindow = 0x00040000;
                var cp = base.CreateParams;
                cp.ExStyle |= WsExAppWindow;
                return cp;
            }
        }

        // The borderless window resizes from a thin band along its edges, and keeps 16:9 while it does.
        const int ResizeGripPx = 6;
        int ResizeGrip => Math.Max(4, (int)Math.Round(ResizeGripPx * Math.Max(1f, DeviceDpi / 96f)));

        protected override void WndProc(ref Message m)
        {
            const int WM_NCHITTEST = 0x84, WM_SIZING = 0x214, HTCLIENT = 1;
            if (m.Msg == WM_NCHITTEST && WindowState == FormWindowState.Normal)
            {
                base.WndProc(ref m);
                if ((int)m.Result != HTCLIENT) return;
                long lp = m.LParam.ToInt64();
                var p = PointToClient(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
                int grip = ResizeGrip, w = ClientSize.Width, h = ClientSize.Height;
                bool l = p.X < grip, r = p.X >= w - grip, t = p.Y < grip, b = p.Y >= h - grip;
                int hit = t && l ? 13 : t && r ? 14 : b && l ? 16 : b && r ? 17 : l ? 10 : r ? 11 : t ? 12 : b ? 15 : 0;
                if (hit != 0) m.Result = (IntPtr)hit;
                return;
            }
            if (m.Msg == WM_SIZING)
            {
                // wParam: the edge dragged (WMSZ_LEFT 1 .. WMSZ_BOTTOMRIGHT 8). The other dimension follows at 16:9.
                var rc = Marshal.PtrToStructure<RECT>(m.LParam);
                int edge = m.WParam.ToInt32();
                int width = Math.Max(MinimumSize.Width, rc.Right - rc.Left), height = Math.Max(MinimumSize.Height, rc.Bottom - rc.Top);
                if (edge is 3 or 6) width = (int)Math.Round(height * 16.0 / 9.0);   // (top, bottom: the height leads)
                else height = (int)Math.Round(width * 9.0 / 16.0);                   // (sides and corners: the width leads)
                if (edge is 1 or 4 or 7) rc.Left = rc.Right - width; else rc.Right = rc.Left + width;
                if (edge is 3 or 4 or 5) rc.Top = rc.Bottom - height; else rc.Bottom = rc.Top + height;
                Marshal.StructureToPtr(rc, m.LParam, false);
                m.Result = (IntPtr)1;
                return;
            }
            base.WndProc(ref m);
        }

        float Press(string id) => _pressed == id ? 1f : 0f;

        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")]
        static extern IntPtr SendMessageStr(IntPtr hWnd, int msg, IntPtr wParam, string lParam);
        [DllImport("user32.dll", EntryPoint = "SendMessageW")]
        static extern IntPtr SendMessageRect(IntPtr hWnd, int msg, IntPtr wParam, ref RECT lParam);
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

        Rectangle _editPlaced;
        float _editPlacedS;

        // The field is the same slanted box as the other settings. The text sits inside it.
        void FitSettingEdit(Rectangle r)
        {
            if (_settingEdit == null || r.Width < 4 || r.Height < 4) return;
            var font = FM(13 * _s);
            if (_settingEdit.Font != font) _settingEdit.Font = font;
            if (_settingEdit.Bounds != r) _settingEdit.Bounds = r;
            if (_editPlaced == r && _editPlacedS == _s && _settingEdit.Region != null) return;
            _editPlaced = r;
            _editPlacedS = _s;
            float cut = 8 * _s;
            float inset = Math.Max(1.5f, 1.5f * _s);
            _settingEdit.Region?.Dispose();
            _settingEdit.Region = new Region(Theme.Para(inset, inset, r.Width - inset * 2, r.Height - inset * 2, Math.Max(1, cut - inset)));
            int pad = (int)Math.Ceiling(cut + 8 * _s);
            int textH = TextRenderer.MeasureText("Ag", font, Size.Empty, TextFormatFlags.NoPadding).Height;
            int top = Math.Max(2, (r.Height - textH) / 2);
            var rc = new RECT { Left = pad, Top = top, Right = r.Width - pad, Bottom = top + textH + 2 };
            SendMessageRect(_settingEdit.Handle, 0xB4, IntPtr.Zero, ref rc);
        }

        // ---------------------------------------------------------------------------
        // Keyboard
        // (2026-12-20) Typing on the Mods page searches its list: no box to click first. Not under a prompt or an open list.
        void OnModsKeyPress(object? sender, KeyPressEventArgs e)
        {
            if (_view != "mods" || char.IsControl(e.KeyChar) || _padPressing || _openDropdownKey != null || BootScreenOn) return;
            if (_newModsPrompt || _rebuildPrompt || _sharePrompt || _checkModsPrompt || _shaderPrompt || _pluginPrompt || _showSetupPrompt) return;
            if (_modFind.Length >= 40 || (e.KeyChar == ' ' && _modFind.Length == 0)) return;
            _modFind += e.KeyChar;
            ModsRefilter(true);
            e.Handled = true;
        }

        void OnKeyDown(object sender, KeyEventArgs e)
        {
            var nav = new[] { Keys.Up, Keys.Down, Keys.Left, Keys.Right };
            if (nav.Contains(e.KeyCode)) { _keys = true; _hover = ""; }

            if (_newModsPrompt)
            {
                if (e.KeyCode == Keys.Enter) _ = BuildNewModsAsync();
                return;
            }

            if (BootScreenOn)
            {   // (0.6.0, the start screen: Enter = TRY AGAIN, Escape = CONTINUE when the update failed)
                if (e.KeyCode == Keys.Enter) _bootChoice?.TrySetResult(true);
                if (e.KeyCode == Keys.Escape) _bootChoice?.TrySetResult(false);
                return;
            }

            if (_rebuildPrompt)
            {
                if (e.KeyCode == Keys.Escape) { _rebuildPrompt = false; Invalidate(); }
                if (e.KeyCode == Keys.Enter) { _rebuildPrompt = false; Invalidate(); _ = RefreshPlugins(); }
                return;
            }

            if (_sharePrompt)
            {
                // (the arrows walk COPY CODE, SAVE FILE, PASTE CODE, OPEN FILE, CLOSE; Enter alone copies the code)
                string[] sb = { "share_prompt:copy", "share_prompt:share", "share_prompt:paste", "share_prompt:install", "share_prompt:cancel" };
                if (e.KeyCode is Keys.Left or Keys.Right or Keys.Up or Keys.Down)
                {
                    int i = Array.IndexOf(sb, _shareKeyHot);
                    i = i < 0 ? 0 : Math.Clamp(i + (e.KeyCode is Keys.Right or Keys.Down ? 1 : -1), 0, sb.Length - 1);
                    _shareKeyHot = _hover = sb[i];
                    Invalidate();
                }
                if (e.KeyCode == Keys.Escape) { _sharePrompt = false; _shareKeyHot = ""; Invalidate(); }
                if (e.KeyCode == Keys.Enter)
                {
                    string pick = _shareKeyHot;
                    _shareKeyHot = "";
                    if (Array.IndexOf(sb, pick) >= 0) ActivateHit(pick);
                    else { _sharePrompt = false; Invalidate(); CopyModCode(); }
                }
                return;
            }

            if (_checkModsPrompt)
            {
                if (e.KeyCode == Keys.Escape) { _checkModsPrompt = false; Invalidate(); }
                if (e.KeyCode == Keys.Enter)
                {
                    if (_checkModsUpdates.Count > 0) { _checkModsPrompt = false; Invalidate(); _ = InstallModUpdates(); }
                    else { _checkModsPrompt = false; Invalidate(); }
                }
                return;
            }

            if (_shaderPrompt)
            {
                if (e.KeyCode == Keys.Escape) { _shaderPrompt = false; Invalidate(); }
                return;
            }

            if (_pluginPrompt)
            {
                if (e.KeyCode == Keys.Escape) _pluginPromptWait?.TrySetResult("cancel");
                if (e.KeyCode == Keys.Enter) _pluginPromptWait?.TrySetResult(_pluginPromptKind == "refresh" ? "refresh" : "build");
                return;
            }

            if (_view == "yuzu" || _view == "remap" || _view == "sticks")
            {
                if (e.KeyCode == Keys.Escape) { if (_view != "sticks" || _stickPage?.CancelCalibration() != true) GoBack(); e.SuppressKeyPress = true; }
                else if (_view == "remap" && _remapPage != null && e.KeyCode is Keys.Up or Keys.Down or Keys.Left or Keys.Right)
                { _remapPage.MoveFocus(e.KeyCode); e.SuppressKeyPress = true; }   // (the page's buttons get the arrows: the first one is focused)
                else if (_view == "sticks" && _stickPage != null && e.KeyCode is Keys.Up or Keys.Down or Keys.Left or Keys.Right)
                { _stickPage.MoveFocus(e.KeyCode); e.SuppressKeyPress = true; }
                return;
            }
            if (_openDropdownKey == null && !(_view == "competitive" && _fighterPickOpen) && HeaderPageKey(e.KeyCode)) return;   // (PageUp / PageDown: the header's pages)
            if (_view == "play") PlayKey(e);
            else if (_view is "competitive" or "setup_modding") ProfileKey(e);   // (MODS > PLUGINS too)   // (LauncherForm.PlayMenu.cs: PROFILE's controls by the arrows)
            else if (_view == "news") NewsKey(e);   // (LauncherForm.Notices.cs)
            else if (_view == "presets") PresetEditorKey(e);   // (LauncherForm.PresetEditor.cs)
            else if (_view == "mods")
            {
                if (_showSetupPrompt)
                {
                    if (e.KeyCode == Keys.Escape)
                    {
                        _showSetupPrompt = false;
                        GoBack();
                        return;
                    }
                }
                else if (_openDropdownKey != null && _openDropdownKey.StartsWith("modpick:"))
                {
                    var line = _modLines.FirstOrDefault(l => l.Pick && "modpick:" + l.GroupKey == _openDropdownKey);
                    int n = line?.Variants?.Length ?? 0;
                    if (e.KeyCode == Keys.Up) { _dropdownHoverIndex = Math.Max(0, _dropdownHoverIndex - 1); Invalidate(); }
                    if (e.KeyCode == Keys.Down) { _dropdownHoverIndex = Math.Min(n - 1, Math.Max(0, _dropdownHoverIndex) + 1); Invalidate(); }
                    if (e.KeyCode == Keys.Enter && line != null && _dropdownHoverIndex >= 0)
                        SelectPickVariant(line, _dropdownHoverIndex);
                    if (e.KeyCode == Keys.Escape) { _openDropdownKey = null; Invalidate(); }
                }
                else
                {
                    int rows = ModActionCount + _modLines.Count;
                    if (e.KeyCode == Keys.Up && _sel > 0) { _sel--; EnsureModVisible(); Invalidate(); }
                    if (e.KeyCode == Keys.Down && _sel < rows - 1) { _sel++; EnsureModVisible(); Invalidate(); }
                    if (e.KeyCode is Keys.Left or Keys.Right && _sel < ModActionCount)
                    { _sel = Math.Clamp(_sel + (e.KeyCode == Keys.Right ? 1 : -1), 0, ModActionCount - 1); Invalidate(); }
                    else if (e.KeyCode is Keys.Left or Keys.Right && _mods.Count > 0) ModsShowStep(e.KeyCode == Keys.Right ? 1 : -1);   // (on the list: ALL / ON / OFF / WARNINGS)
                    if (e.KeyCode == Keys.Back && _modFind.Length > 0) { _modFind = _modFind.Substring(0, _modFind.Length - 1); ModsRefilter(true); }
                    if (e.KeyCode == Keys.Delete && _sel >= ModActionCount)
                    {
                        // (0.6.0, the pad's X: a pad cannot answer Windows' Yes / No box, so the remove asks for a second X
                        // on the same mod within 4 s instead - the status strip says so)
                        if (!_padPressing) RemoveMod();
                        else if (_padRemoveSel == _sel && Now - _padRemoveAt < 4) { _padRemoveSel = -1; RemoveMod(confirmed: true); }
                        else { _padRemoveSel = _sel; _padRemoveAt = Now; Invalidate(); }
                    }
                    if (e.KeyCode != Keys.Delete && _padRemoveSel >= 0) { _padRemoveSel = -1; Invalidate(); }
                    if (e.KeyCode == Keys.Enter && _sel < ModActionCount) ActivateHit(ModActionId(_sel));
                    else if (e.KeyCode == Keys.Enter && _sel - ModActionCount < _modLines.Count)
                    {   // (0.6.0: a mod's row by the keys / pad: a group opens or closes, a colors pick opens its list, a mod
                        // goes ON / OFF - what a click on its row and its switch do)
                        int index = _sel - ModActionCount;
                        var line = _modLines[index];
                        if (line.Header || line.Pick) ActivateHit("modrow:" + _sel);
                        else ActivateHit("modtoggle:" + index);
                    }
                    if (e.KeyCode == Keys.Escape && !ModsSearchOff()) GoBack();   // (Escape empties the search first)
                }
            }
            else if (_view == "settings")
            {
                if (e.KeyCode == Keys.Up) 
                { 
                    if (!string.IsNullOrEmpty(_openDropdownKey))
                    {
                        _dropdownHoverIndex = Math.Max(0, _dropdownHoverIndex - 1);
                        Invalidate();
                    }
                    else StepSettingRow(-1);
                }
                if (e.KeyCode == Keys.Down)
                {
                    if (!string.IsNullOrEmpty(_openDropdownKey))
                    {
                        var setting = OpenDropdownSetting();
                        if (setting != null)
                            _dropdownHoverIndex = Math.Min(setting.Values.Length - 1, _dropdownHoverIndex + 1);
                        Invalidate();
                    }
                    else StepSettingRow(1);
                }
                if (e.KeyCode == Keys.Enter)
                {
                    if (!string.IsNullOrEmpty(_openDropdownKey) && _dropdownHoverIndex >= 0)
                    {
                        ApplyDropdownSelection();
                    }
                    // (a tab without rows - Update - acts on its own button: _sel there is the next tab's first row)
                    else if (_sel < GetVisibleSettingsCount() && (_settingsTab >= _settingsTabs.Length || _settingsTabs[_settingsTab].SettingKeys.Any(SettingVisible)))
                    {
                        var set = GetVisibleSetting(_sel);
                        if (set != null && set.Key == "remap") OpenRemap();
                        else if (set != null && set.Key == "sticks") OpenSticks();
                        else if (set != null && set.Key == "pads") OpenPadsFile();
                        else if (set != null && ArenaSettingAction(set)) { }
                        else if (set != null && set.Text) BeginEdit(set);
                        else if (set != null && (set.Check || set.Switch)) { if (SettingOn(set)) CycleSetting(Array.IndexOf(_settings, set), 1); }
                        else if (set == null || !set.Slider) ToggleDropdown(_sel);
                    }
                    else if (_settingsTab < _settingsTabs.Length
                        && string.Equals(_settingsTabs[_settingsTab].Name, "Update", StringComparison.OrdinalIgnoreCase)
                        && !_updateChecking && !_updateApplying)
                    {
                        if (_updateState == "available") _ = ApplyUpdateAsync();
                        else _ = CheckForUpdatesAsync(false);
                    }
                }
                if (e.KeyCode == Keys.Escape)
                {
                    if (!string.IsNullOrEmpty(_openDropdownKey))
                        CloseDropdown();
                    else
                        GoBack();
                }
                bool ctrl = (Control.ModifierKeys & Keys.Control) == Keys.Control;
                if (e.KeyCode == Keys.Left)
                {
                    if (ctrl && _sel < GetVisibleSettingsCount()) { CycleSetting(GetVisibleSettingIndex(_sel), -1); Invalidate(); }
                    else ShowSettingsSection(_settingsTab - 1);
                }
                if (e.KeyCode == Keys.Right)
                {
                    if (ctrl && _sel < GetVisibleSettingsCount()) { CycleSetting(GetVisibleSettingIndex(_sel), 1); Invalidate(); }
                    else ShowSettingsSection(_settingsTab + 1);
                }
            }
            else if (e.KeyCode == Keys.Escape) GoBack();
        }

        // ---------------------------------------------------------------------------
        // Actions
        void ActivateHit(string id)
        {
            if (_openDropdownKey != null && _openDropdownKey.StartsWith("modpick:") && !id.StartsWith("modpick:"))
                _openDropdownKey = null;
            if (ActivateBootHit(id)) return;   // (0.6.0: the start screen takes every click: LauncherForm.ForcedUpdate.cs)
            if (ActivateNoticeHit(id)) return;   // (LauncherForm.Notices.cs)
            if (ActivateCommunityHit(id)) return;
            if (ActivateCompetitiveHit(id)) return;   // (LauncherForm.Competitive.cs)
            if (ActivateReportHit(id)) return;
            if (ActivateVerifyHit(id)) return;
            if (ActivateDiscordHit(id)) return;
            if (ActivatePlayHit(id)) return;   // (LauncherForm.PlayMenu.cs)
            if (ActivateArenaHit(id)) return;   // (LauncherForm.Arena.cs: the RANKED card's buttons)
            if (ActivateNavHit(id)) return;
            if (id == "back") GoBack();
            else if (id == "close") Close();
            else if (id == "act:browse") GoView("mods_browser");
            else if (id == "act:setup") GoView("setup_modding");
            else if (id == "act:check") _ = CheckMods();
            else if (id == "act:share") { _sharePrompt = true; PlayPopup(); Invalidate(); }
            else if (id == "act:presets") OpenPresetEditor(_presetSel);   // (LauncherForm.PresetEditor.cs)
            else if (id == "act:build") _ = BuildPlugins();
            else if (id == "act:open" && Directory.Exists(_modsDir))
                Process.Start("explorer.exe", $"\"{_modsDir}\"");
            else if (id == "act:add") AddMod();
            else if (id == "act:remove") RemoveMod();
            else if (id == "act:refresh") { UpdateMods(); _ = PushInstalledState(); Invalidate(); }
            else if (id == "act:rebuild") { _rebuildPrompt = true; PlayPopup(); Invalidate(); }
            else if (id == "setup_mode:scratch")
            {
                _setupMode = "scratch";
                _ = RunSetupModdingAsync();
            }
            else if (id == "setup_mode:import")
            {
                _setupMode = "import";
                _foundEmulators = FindEmulators();
                _importSel = 0;
                Invalidate();
            }
            else if (id.StartsWith("emu:"))
            {
                int i = int.Parse(id.Substring(4));
                if (i >= 0 && i < _foundEmulators.Count)
                    _importSel = i;
                Invalidate();
            }
            else if (id == "setup_start_import")
            {
                if (_importSel >= 0 && _importSel < _foundEmulators.Count)
                    _ = ImportFromEmulator(_foundEmulators[_importSel]);
            }
            else if (id == "setup_start") _ = FetchPlugins(false);
            else if (id == "setup_again") _ = FetchPlugins(true);
            else if (id == "setup_add")
            {
                using var d = new FolderBrowserDialog { Description = "Add plugins from a folder" };
                if (d.ShowDialog(this) != DialogResult.OK) return;
                string[] picked = new[] { d.SelectedPath };
                var result = OpenSmash.Core.PluginImport.Import(picked, Path.Combine(_repo, "skyline", "plugins"));
                _setupLog += OpenSmash.Core.PluginImport.Summary(result) + "\n";
                UpdateMods();
                _ = PushInstalledState();
                Invalidate();
            }
            else if (id.StartsWith("setup_import:"))
            {
                int ei = int.Parse(id.Substring("setup_import:".Length));
                var emus = FindEmulators();
                if (ei >= 0 && ei < emus.Count)
                {
                    _foundEmulators = emus;
                    _importSel = ei;
                    _ = ImportFromEmulator(emus[ei]);
                }
            }
            else if (id == "plugin_prompt:build") _pluginPromptWait?.TrySetResult(_pluginPromptKind == "refresh" ? "refresh" : "build");
            else if (id == "plugin_prompt:play") _pluginPromptWait?.TrySetResult("play");
            else if (id == "plugin_prompt:cancel") _pluginPromptWait?.TrySetResult("cancel");
            else if (id == "plugin_prompt:block") { }
            else if (id == "newmods:build") _ = BuildNewModsAsync();
            else if (id == "newmods:block") { }
            else if (id == "update:check") _ = CheckForUpdatesAsync(false);
            else if (id == "update:build") StartMaintenanceBuild();
            else if (id == "storage:refresh") _ = StorageStatusAsync();
            else if (id == "storage:save_disk") ToggleSaveDisk();
            else if (id == "storage:move") _ = StorageMoveAsync();
            else if (id == "storage:shaders") _ = RebuildShadersAsync();
            else if (id.StartsWith("dlc:")) ActivateDlcHit(id);   // (Settings > DLC: LauncherForm.Dlc.cs)
            else if (id == "update:apply") _ = ApplyUpdateAsync();
            else if (id == "rebuild_prompt:cancel") { _rebuildPrompt = false; Invalidate(); }
            else if (id == "rebuild_prompt:refresh") { _rebuildPrompt = false; Invalidate(); _ = RefreshPlugins(); }
            else if (id == "rebuild_prompt:update") { _rebuildPrompt = false; Invalidate(); _ = BuildPlugins(); }
            else if (id == "rebuild_prompt:block") { }
            else if (id == "share_prompt:cancel") { _sharePrompt = false; Invalidate(); }
            else if (id == "share_prompt:copy") { _sharePrompt = false; Invalidate(); CopyModCode(); }
            else if (id == "share_prompt:paste") { _sharePrompt = false; Invalidate(); PasteModCode(); }
            else if (id == "share_prompt:share") { _sharePrompt = false; Invalidate(); ShareModList(true); }
            else if (id == "share_prompt:install") { _sharePrompt = false; Invalidate(); ShareModList(false); }
            else if (id == "share_prompt:block") { }
            else if (id == "check_prompt:close") { _checkModsPrompt = false; Invalidate(); }
            else if (id == "check_prompt:install") { _checkModsPrompt = false; Invalidate(); _ = InstallModUpdates(); }
            else if (id == "check_prompt:block") { }
            else if (id == "shader_prompt:low") StartShaders("low");
            else if (id == "shader_prompt:medium") StartShaders("medium");
            else if (id == "shader_prompt:high") StartShaders("high");
            else if (id == "shader_prompt:later" || id == "shader_prompt:block") _shaderPrompt = false;
            else if (id == "setup_prompt:setup")
            {
                _showSetupPrompt = false;
                GoView("setup_modding");
            }
            else if (id == "setup_prompt:cancel")
            {
                _showSetupPrompt = false;
                GoView("play");
            }
            else if (id.StartsWith("modopen:"))
            {
                int index = int.Parse(id.Substring("modopen:".Length));
                if (index >= 0 && index < _modLines.Count && _modLines[index].Header)
                {
                    string key = _modLines[index].Thumb.StartsWith("g:") ? _modLines[index].Thumb.Substring(2) : "";
                    if (_openGroups.Contains(key)) _openGroups.Remove(key);
                    else _openGroups.Add(key);
                    BuildModLines();
                    Invalidate();
                }
            }
            else if (id.StartsWith("modpick:opt:"))
            {
                int vi = int.Parse(id.Substring("modpick:opt:".Length));
                var line = _modLines.FirstOrDefault(l => l.Pick && "modpick:" + l.GroupKey == _openDropdownKey);
                if (line != null) SelectPickVariant(line, vi);
            }
            else if (id.StartsWith("modpick:dd:"))
            {
                int index = int.Parse(id.Substring("modpick:dd:".Length));
                if (index >= 0 && index < _modLines.Count && _modLines[index].Pick)
                {
                    string key = "modpick:" + _modLines[index].GroupKey;
                    if (_openDropdownKey == key) { _openDropdownKey = null; }
                    else
                    {
                        _openDropdownKey = key;
                        _dropdownHoverIndex = _modLines[index].Active;
                        _ddFirst = -1;
                    }
                    Invalidate();
                }
            }
            else if (id == "modfind") { _modFindOn = true; Invalidate(); }
            else if (id == "modfind:clear") ModsSearchOff();
            else if (id.StartsWith("modshow:")) { _modShow = id.Substring("modshow:".Length); ModsRefilter(false); }
            else if (id.StartsWith("modremove:"))
            {   // (the x on a mod's row: that row is picked, then removed as DEL removes it - it asks first)
                int index = int.Parse(id.Substring("modremove:".Length));
                if (index >= 0 && index < _modLines.Count) { _sel = ModActionCount + index; Invalidate(); RemoveMod(); }
            }
            else if (id.StartsWith("modtoggle:"))
            {
                int index = int.Parse(id.Substring("modtoggle:".Length));
                if (index >= 0 && index < _modLines.Count)
                {
                    var line = _modLines[index];
                    if (line.Pick) TogglePickMod(line);
                    else ToggleMod(line.Names);
                }
            }
            else if (id.StartsWith("modrow:"))
            {
                int row = int.Parse(id.Substring(7));
                int index = row - ModActionCount;
                if (row == _sel && index >= 0 && index < _modLines.Count)
                {
                    var line = _modLines[index];
                    if (line.Header)
                    {
                        string key = line.Thumb.StartsWith("g:") ? line.Thumb.Substring(2) : "";
                        if (_openGroups.Contains(key)) _openGroups.Remove(key);
                        else _openGroups.Add(key);
                        BuildModLines();
                    }
                    else if (line.Pick)
                    {
                        string key = "modpick:" + line.GroupKey;
                        if (_openDropdownKey == key) _openDropdownKey = null;
                        else { _openDropdownKey = key; _dropdownHoverIndex = line.Active; _ddFirst = -1; }
                    }
                    else if (line.Names.Length > 0)
                        Process.Start("explorer.exe", $"\"{Path.Combine(_modsDir, line.Names[0])}\"");
                }
                _sel = row;
                Invalidate();
            }
            else if (id.StartsWith("set:"))
            {
                // set:{idx}           -> toggle dropdown
                // set:{idx}:dd        -> open dropdown
                // set:{idx}:opt:{vi}  -> select option
                string rest = id.Substring(4);
                if (rest.Contains(":opt:"))
                {
                    var parts = rest.Split(':');
                    int idx = int.Parse(parts[0]);
                    int vi = int.Parse(parts[2]);
                    var setting = _settings[idx];
                    _iniValues[setting.Key] = setting.Values[vi];
                    WriteSetting(setting.Key, setting.Values[vi]);
                    CloseDropdown();
                    Invalidate();
                }
                else if (rest.EndsWith(":dd"))
                {
                    int idx = int.Parse(rest.Substring(0, rest.Length - 3));
                    var set = _settings[idx];
                    if (set.Text) { BeginEdit(set); return; }
                    if (set.Key == "remap") { OpenRemap(); return; }
                    if (set.Key == "sticks") { OpenSticks(); return; }
                    if (ArenaSettingAction(set)) return;
                    if (set.Check || set.Switch) { if (SettingOn(set)) CycleSetting(idx, 1); Invalidate(); return; }
                    if (set.Key == "pads") { if (SettingOn(set)) OpenPadsFile(); return; }
                    if (set.Slider || !SettingOn(set)) return;
                    var visibleIdx = GetVisibleSettings().ToList().FindIndex(s => Array.IndexOf(_settings, s) == idx);
                    ToggleDropdown(visibleIdx);
                }
                else
                {
                    int idx = int.Parse(rest);
                    var set = _settings[idx];
                    if (!SettingOn(set)) return;
                    if (set.Key == "remap") { OpenRemap(); return; }
                    if (set.Key == "sticks") { OpenSticks(); return; }
                    if (set.Key == "pads") { OpenPadsFile(); return; }
                    if (ArenaSettingAction(set)) return;
                    if (set.Slider) return;
                    if (set.Check || set.Switch) { CycleSetting(idx, 1); Invalidate(); return; }
                    if (set.Text) { BeginEdit(set); return; }
                    var visibleIdx = GetVisibleSettings().ToList().FindIndex(s => Array.IndexOf(_settings, s) == idx);
                    ToggleDropdown(visibleIdx);
                }
            }
            else if (id.StartsWith("vol:"))
            {
                if (_volTrackValid && _volTrackW > 0)
                {
                    float frac = (_lastClickX - _volTrackX) / _volTrackW;
                    frac = Math.Clamp(frac, 0f, 1f);
                    int val = (int)Math.Round(frac * 100f);
                    // snap to 5
                    val = (int)(Math.Round(val / 5.0) * 5);
                    _iniValues["volume"] = val.ToString();
                    WriteSetting("volume", val.ToString());
                    Invalidate();
                }
            }
            else if (id.StartsWith("tab:"))
            {
                ShowSettingsSection(int.Parse(id.Substring(4)));
            }
            else if (id.StartsWith("tabg:"))   // (a group's pill: its first tab, unless the group is already open)
            {
                int first = int.Parse(id.Substring(5));
                if (first < _settingsTabs.Length && TabGroup(first) != TabGroup(_settingsTab)) ShowSettingsSection(first);
            }
            // Setup Modding hits
            else if (id == "setup_start") _ = FetchPlugins(false);
            else if (id == "setup_again") _ = FetchPlugins(true);
        }

        int GetVisibleSettingsCount() => GetVisibleSettings().Length;

        int GetVisibleSettingIndex(int visibleIdx)
        {
            var visibleSettings = GetVisibleSettings();
            if (visibleIdx >= 0 && visibleIdx < visibleSettings.Length)
                return Array.IndexOf(_settings, visibleSettings[visibleIdx]);
            return -1;
        }

        int SectionStart(int tab)
        {
            int n = 0;
            for (int i = 0; i < tab && i < _settingsTabs.Length; i++)
                n += _settingsTabs[i].SettingKeys.Count(SettingVisible);
            return n;
        }

        // The Online rows a lobby choice does not use are not shown at all (OpenSmash.Core.OnlineSettings): the official
        // lobby has no code, no server of one's own, no Direct connections; a server of one's own has no region.
        string? _lobbyShown;
        // (every other row is always shown: the launchers have no Show advanced settings switch, only the in-game menu does)
        // (a Yuzu room lists its own rows, and none of the netplay ones: OnlineSettings.Listed)
        bool SettingVisible(string key) => OpenSmash.Core.OnlineSettings.Listed(key, _iniValues.GetValueOrDefault("lobby", OpenSmash.Core.OnlineSettings.Official), _regionOverride);

        void ShowSettingsSection(int tab)
        {
            if (_settingsTabs.Length == 0) return;
            tab = (tab + _settingsTabs.Length) % _settingsTabs.Length;
            if (tab != _settingsTab) CommitEdit();
            _settingsTab = tab;
            _sel = SectionStart(tab);
            _openDropdownKey = null;
            _settingsScroll = 0;
            Invalidate();
        }

        void CycleSetting(int i, int dir)
        {
            var s = _settings[i];
            if (s.Text || s.Values.Length == 0 || !SettingOn(s)) return;
            var vals = s.Values;
            string cur = _iniValues.GetValueOrDefault(s.Key, vals[0]);
            int idx = Array.IndexOf(vals, cur);
            if (idx < 0) idx = 0;
            idx = (idx + dir + vals.Length) % vals.Length;
            _iniValues[s.Key] = vals[idx];
            WriteSetting(s.Key, vals[idx]);
        }

        Setting GetVisibleSetting(int visibleIdx)
        {
            var visibleSettings = GetVisibleSettings();
            if (visibleIdx >= 0 && visibleIdx < visibleSettings.Length)
                return visibleSettings[visibleIdx];
            return null;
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

        // Up / Down on the rows: the next row of the tab that is on, past the dimmed ones (Offline's Your name:
        // a dimmed row shows no highlight and does nothing, so the selection looked lost on it)
        void StepSettingRow(int dir)
        {
            int start = SectionStart(_settingsTab);
            int last = start + (_settingsTab < _settingsTabs.Length ? _settingsTabs[_settingsTab].SettingKeys.Count(SettingVisible) : 0) - 1;
            if (_sel < start || _sel > last) return;
            var visible = GetVisibleSettings();
            for (int n = _sel + dir; n >= start && n <= last; n += dir)
                if (SettingOn(visible[n])) { _sel = n; EnsureSettingsVisible(); Invalidate(); return; }
        }

        // The row whose list is open: the mouse opens a list without moving the keyboard's _sel, so _sel's row was the
        // wrong one (its own setting written, or an index past its shorter list)
        Setting? OpenDropdownSetting() => _openDropdownKey == null ? null : _settings.FirstOrDefault(s => s.Key == _openDropdownKey);

        void ToggleDropdown(int visibleIdx)
        {
            var setting = GetVisibleSetting(visibleIdx);
            if (setting == null || setting.Text || setting.Slider || setting.Check || setting.Values.Length == 0) return;
            if (!SettingOn(setting)) return;   // (a dimmed row opens no list from Enter either, as from a click)
            if (_openDropdownKey == setting.Key)
                CloseDropdown();
            else
            {
                _openDropdownKey = setting.Key;
                _dropdownHoverIndex = Array.IndexOf(setting.Values, _iniValues.GetValueOrDefault(setting.Key, setting.Values[0]));
                if (_dropdownHoverIndex < 0) _dropdownHoverIndex = 0;
            }
            Invalidate();
        }

        void CloseDropdown()
        {
            _openDropdownKey = null;
            _dropdownHoverIndex = -1;
            Invalidate();
        }

        void ApplyDropdownSelection()
        {
            var setting = OpenDropdownSetting();
            if (setting == null || _dropdownHoverIndex < 0 || _dropdownHoverIndex >= setting.Values.Length) return;
            string val = setting.Values[_dropdownHoverIndex];
            _iniValues[setting.Key] = val;
            WriteSetting(setting.Key, val);
            CloseDropdown();
            Invalidate();
        }

        // ---------------------------------------------------------------------------
        // Setup Modding - installs only the pieces every mod needs to load:
        // Skyline (the plugin loader) and ARCropolis (the mod manager).
        async Task RunSetupModdingAsync()
        {
            if (_setupModding) return;
            _setupModding = true;
            _setupProgress = 0;
            _setupLog = "";
            _setupStep = "Starting...";
            Invalidate();

            try
            {
                string arcDir = Path.Combine(_repo, "sd", "ultimate", "arcropolis");

                _setupLog += "[1/3] Preparing folders\n";
                Directory.CreateDirectory(_modsDir);
                Directory.CreateDirectory(_skylineDir);
                Directory.CreateDirectory(arcDir);
                Directory.CreateDirectory(_pluginsDir);
                _setupProgress = 10; Invalidate();

                // Skyline - the plugin loader itself.
                if (File.Exists(Path.Combine(_skylineDir, "exefs", "subsdk9")))
                {
                    _setupLog += "[2/3] Skyline already installed\n";
                    _setupProgress = 45;
                }
                else
                {
                    var skyline = Pinned("skyline");
                    _setupStep = UiLocale.Interpolate($"Downloading Skyline {skyline.Version}...");
                    _setupLog += "[2/3] Installing Skyline\n";
                    _setupLog += $"      Skyline {skyline.Version}\n";
                    await DownloadPinnedAndExtract(skyline, _skylineDir);

                    int plugins = ImportPlugins(_skylineDir);
                    if (plugins > 0) _setupLog += $"      imported {plugins} plugin(s)\n";
                    _setupProgress = 45;
                }
                Invalidate();

                // ARCropolis - the mod manager that every mod goes through.
                if (File.Exists(Path.Combine(_pluginsDir, "libarcropolis.nro")))
                {
                    _setupLog += "[3/3] ARCropolis already installed\n";
                    _setupProgress = 85;
                }
                else
                {
                    var arcropolis = Pinned("arcropolis");
                    _setupStep = UiLocale.Interpolate($"Downloading ARCropolis {arcropolis.Version}...");
                    _setupLog += "[3/3] Installing ARCropolis\n";
                    _setupLog += $"      ARCropolis {arcropolis.Version}\n";
                    await DownloadPinnedAndExtract(arcropolis, arcDir);

                    // ARCropolis ships as a Skyline plugin; it has to sit in the
                    // plugin folder (the layered-fs patch) to be loaded at boot.
                    _setupLog += $"      imported {ImportPlugins(arcDir)} plugin(s)\n";
                    _setupProgress = 85;
                }
                Invalidate();

                // Config files, only when missing - never overwrite a user's setup.
                string skylineConfig = Path.Combine(_skylineDir, "config.ini");
                if (!File.Exists(skylineConfig))
                    await File.WriteAllTextAsync(skylineConfig, "[skyline]\nlog_level = info\n");
                string arcConfig = Path.Combine(arcDir, "config.ini");
                if (!File.Exists(arcConfig))
                    await File.WriteAllTextAsync(arcConfig, "[arcropolis]\nmount_sd = true\n");

                // Releases unpack differently between versions; if a loader landed
                // somewhere else under sd:/, move it where the runtime looks for it.
                EnsureLoaderFile("subsdk9", Path.Combine(_skylineDir, "exefs", "subsdk9"));
                EnsureLoaderFile("libarcropolis.nro", Path.Combine(_pluginsDir, "libarcropolis.nro"));

                _setupStep = "Verifying installation...";
                _setupLog += ModdingInstalled
                    ? "[done] Modding stack ready\n"
                    : "[done] Finished, but the plugin folder still looks incomplete\n";
                _setupProgress = 100;
            }
            catch (Exception ex)
            {
                _setupLog += $"\nERROR: {ex.Message}";
                _setupStep = "Failed: " + ex.Message;
            }
            finally
            {
                _setupModding = false;
                UpdateMods();
                // The marketplace caches the installed plugin/loader list.
                _ = PushInstalledState();
                Invalidate();
            }
        }

        // Releases unpack differently between versions; if a loader landed somewhere
        // else under sd:/, copy it to the path the runtime actually loads.
        void EnsureLoaderFile(string fileName, string targetPath)
        {
            try
            {
                if (File.Exists(targetPath)) return;

                string sdRoot = Path.Combine(_repo, "sd");
                if (!Directory.Exists(sdRoot)) return;

                string? found = Directory
                    .GetFiles(sdRoot, fileName, SearchOption.AllDirectories)
                    .FirstOrDefault();

                if (found == null) return;

                string? dir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.Copy(found, targetPath, true);
            }
            catch { }
        }

        // Copies any Skyline plugins found under a freshly extracted release into
        // the layered-fs plugin folder the runtime actually loads from.
        int ImportPlugins(string root)
        {
            if (!Directory.Exists(root)) return 0;
            int imported = 0;
            try
            {
                Directory.CreateDirectory(_pluginsDir);
                foreach (string file in Directory.GetFiles(root, "*.nro", SearchOption.AllDirectories))
                {
                    string target = Path.Combine(_pluginsDir, Path.GetFileName(file));
                    if (File.Exists(target) && new FileInfo(target).Length == new FileInfo(file).Length) continue;
                    File.Copy(file, target, true);
                    imported++;
                }
            }
            catch (Exception ex)
            {
                _setupLog += UiLocale.Interpolate($"      plugin import failed: {ex.Message}\n");
            }
            return imported;
        }

        // Scan for known Switch emulators and their SD card locations.
        List<EmulatorInfo> FindEmulators()
        {
            var emus = new List<EmulatorInfo>();
            var roots = new[] { Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) };
            var known = new (string Name, string Folder)[]
            {
                ("Ryujinx", "Ryujinx"),
                ("yuzu", "yuzu"),
                ("Sudachi", "sudachi"),
                ("Suyu", "suyu"),
                ("Eden", "eden"),
                ("Citron", "citron"),
                ("Torzu", "torzu"),
            };
            foreach (string root in roots)
            {
                if (!Directory.Exists(root)) continue;
                foreach (var (name, folder) in known)
                {
                    string basePath = Path.Combine(root, folder);
                    if (!Directory.Exists(basePath)) continue;
                    // Common SD card locations
                    string[] sdCandidates = { "sdcard", "sdmc", "portable" };
                    foreach (string sd in sdCandidates)
                    {
                        string sdPath = Path.Combine(basePath, sd);
                        if (!Directory.Exists(sdPath)) continue;
                        string pluginsPath = Path.Combine(sdPath, "atmosphere", "contents", "01006A800016E000", "romfs", "skyline", "plugins");
                        string modsPath = Path.Combine(sdPath, "ultimate", "mods");
                        int pluginCount = Directory.Exists(pluginsPath) ? Directory.GetFiles(pluginsPath, "*.nro").Length : 0;
                        int modCount = Directory.Exists(modsPath) ? Directory.GetDirectories(modsPath).Length : 0;
                        if (pluginCount > 0 || modCount > 0)
                        {
                            emus.Add(new EmulatorInfo
                            {
                                Name = name,
                                Path = basePath,
                                SdPath = sdPath,
                                ModCount = modCount,
                                PluginCount = pluginCount
                            });
                        }
                    }
                }
            }
            return emus;
        }

        async Task ImportFromEmulator(EmulatorInfo emu)
        {
            _setupMode = "import";
            _setupModding = true;
            _setupProgress = 0;
            _setupLog = "";
            _setupStep = "Importing from " + emu.Name + "...";
            Invalidate();

            try
            {
                // Copy plugins
                string srcPlugins = Path.Combine(emu.SdPath, "atmosphere", "contents", "01006A800016E000", "romfs", "skyline", "plugins");
                if (Directory.Exists(srcPlugins))
                {
                    _setupLog += $"[1/3] Copying {Directory.GetFiles(srcPlugins, "*.nro").Length} plugins...\n";
                    int imported = ImportPlugins(srcPlugins);
                    _setupLog += $"      imported {imported} plugin(s)\n";
                }
                _setupProgress = 40; Invalidate();

                // Copy mods
                string srcMods = Path.Combine(emu.SdPath, "ultimate", "mods");
                if (Directory.Exists(srcMods))
                {
                    _setupLog += $"[2/3] Copying {Directory.GetDirectories(srcMods).Length} mods...\n";
                    Directory.CreateDirectory(_modsDir);
                    foreach (string modDir in Directory.GetDirectories(srcMods))
                    {
                        string name = Path.GetFileName(modDir);
                        string dst = Path.Combine(_modsDir, name);
                        if (!Directory.Exists(dst))
                        {
                            CopyDirectory(modDir, dst);
                            _setupLog += $"      {name}\n";
                        }
                    }
                }
                _setupProgress = 80; Invalidate();

                // Copy config if exists
                string srcConfig = Path.Combine(emu.SdPath, "ultimate", "skyline", "config.ini");
                string dstConfig = Path.Combine(_skylineDir, "config.ini");
                if (File.Exists(srcConfig) && !File.Exists(dstConfig))
                {
                    Directory.CreateDirectory(_skylineDir);
                    File.Copy(srcConfig, dstConfig);
                    _setupLog += "[3/3] Copied skyline config\n";
                }

                _setupLog += "[done] Import complete\n";
                _setupProgress = 100;
            }
            catch (Exception ex)
            {
                _setupLog += $"\nERROR: {ex.Message}";
                _setupStep = "Failed: " + ex.Message;
            }
            finally
            {
                _setupModding = false;
                UpdateMods();
                _ = PushInstalledState();
                Invalidate();
            }
        }

        // Every binary the launcher downloads by itself (the loader, the mod manager and
        // the community plugins mods list as requirements) is pinned here: one release,
        // one URL, its SHA-256 and a size cap. Nothing is resolved from "latest" or from
        // a URL the mod page supplies. The hashes are GitHub's recorded asset digests;
        // for the .nro plugins they match tools/std_plugins.py (NRO Hook's release has
        // no GitHub digest, so its hash is the one std_plugins.py recorded). To move to
        // a newer release, check it runs, then update its row.
        sealed record PinnedDownload(string Key, string Name, string Repo, string Version, string Url, string Sha256, long MaxBytes);

        static readonly PinnedDownload[] PinnedDownloads =
        {
            // skyline-dev/skyline publishes only the "beta" tag; the hash pins the asset
            // published 2026-04-12, so a re-published "beta" is refused, not installed.
            new("skyline", "Skyline", "skyline-dev/skyline", "beta (2026-04-12)",
                "https://github.com/skyline-dev/skyline/releases/download/beta/skyline.zip",
                "d677c5bbbfbf55674b047c8d5d11f8a4d71b6a42fbc7ee4bf70f462b077c4ab0", 1L << 20),
            new("arcropolis", "ARCropolis", "Raytwo/ARCropolis", "4.1.1",
                "https://github.com/Raytwo/ARCropolis/releases/download/v4.1.1/release.zip",
                "08b98371f069bc54a326660bc828288c05dd9a4ac0e3c7c00aca557796e032c6", 16L << 20),
            // (0.6.2: 2.0.0, tools/std_plugins.py's: a mod page's "install Smashline" put 1.6.8 over it, and HDR's plugin,
            // built for 2.0, stopped the game - "plugin probe failed code 3", Discord 15/12)
            new("smashline", "Smashline", "HDR-Development/smashline", "2.0.0",
                "https://github.com/HDR-Development/smashline/releases/download/v2.0.0/libsmashline_plugin.nro",
                "d57a437000d13a85192b79941880b4e3b671d0e4a0291951d426f0f6773e6b92", 8L << 20),
            new("nro_hook", "NRO Hook", "ultimate-research/nro-hook-plugin", "0.4.0",
                "https://github.com/ultimate-research/nro-hook-plugin/releases/download/v0.4.0/libnro_hook.nro",
                "ca7aec03aee49fea539dcb92569fea5bc5389f77377ba2a30e4d0b7ebd0255e6", 8L << 20),
        };

        // Plugins the runtime provides itself; the release copy is not installed
        // (tools/std_plugins.py: lib_paramconfig's main hangs here).
        static readonly string[] RuntimeProvidedPluginRepos = { "CSharpM7/lib_paramconfig" };

        static PinnedDownload Pinned(string key) =>
            PinnedDownloads.First(p => p.Key == key);

        static PinnedDownload? PinnedForRepo(string repo) =>
            PinnedDownloads.FirstOrDefault(p => p.Repo.Equals(repo, StringComparison.OrdinalIgnoreCase));

        // Downloads a pinned release (never more than its size cap), checks its SHA-256,
        // and only then writes the .nro or extracts the zip into destDir.
        async Task DownloadPinnedAndExtract(PinnedDownload pin, string destDir)
        {
            if (string.IsNullOrWhiteSpace(pin.Sha256))
                throw new InvalidOperationException(UiLocale.Interpolate($"{pin.Name} {pin.Version} has no SHA-256 recorded yet; refusing to install it."));

            byte[] bytes;
            using (var request = new HttpRequestMessage(HttpMethod.Get, pin.Url))
            {
                request.Headers.Add("User-Agent", "OpenSmash-Launcher/1.0");
                using var response = await _downloadClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is long declared && declared > pin.MaxBytes)
                    throw new InvalidDataException(UiLocale.Interpolate($"{pin.Name} download is {declared} bytes, over its {pin.MaxBytes}-byte cap."));

                using var stream = await response.Content.ReadAsStreamAsync();
                using var buffer = new MemoryStream();
                var chunk = new byte[81920];
                int read;
                while ((read = await stream.ReadAsync(chunk, 0, chunk.Length)) > 0)
                {
                    if (buffer.Length + read > pin.MaxBytes)
                        throw new InvalidDataException(UiLocale.Interpolate($"{pin.Name} download is over its {pin.MaxBytes}-byte cap."));
                    buffer.Write(chunk, 0, read);
                }
                bytes = buffer.ToArray();
            }

            string got = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            if (!got.Equals(pin.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    UiLocale.Interpolate($"{pin.Name} {pin.Version} is not the release checked here (SHA-256 {got[..16].ToLowerInvariant()}..., expected {pin.Sha256[..16]}...); not installed."));

            Directory.CreateDirectory(destDir);
            string fileName = Path.GetFileName(new Uri(pin.Url).AbsolutePath);

            // Some releases publish the .nro directly instead of an archive.
            if (fileName.EndsWith(".nro", StringComparison.OrdinalIgnoreCase))
            {
                await File.WriteAllBytesAsync(Path.Combine(destDir, fileName), bytes);
                return;
            }

            string zipPath = Path.Combine(Path.GetTempPath(), $"setup_{Guid.NewGuid():N}.zip");
            await File.WriteAllBytesAsync(zipPath, bytes);
            try
            {
                System.IO.Compression.ZipFile.ExtractToDirectory(zipPath, destDir, true);
            }
            finally
            {
                File.Delete(zipPath);
            }
        }

        // ---------------------------------------------------------------------------
        // Mod actions
        async void AddMod()
        {
            if (_modsBusy) return;
            if (!FolderPicker.Show(this, out string src, out bool asLink)) return;
            string name = Path.GetFileName(src.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string dst = Path.Combine(_modsDir, name);
            if (Directory.Exists(dst) || File.Exists(dst))
            {
                UiLocale.Message(UiLocale.Interpolate($"A mod called \"{name}\" is already installed."), "OpenSmash");
                return;
            }
            _modsBusy = true;
            Invalidate();
            try
            {
                Directory.CreateDirectory(_modsDir);
                if (asLink) Directory.CreateSymbolicLink(dst, src);
                else CopyDirectory(src, dst);
            }
            catch (Exception ex)
            {
                _modsBusy = false;
                Invalidate();
                UiLocale.Message(asLink ? UiLocale.Interpolate($"Could not add the link: {ex.Message}") : UiLocale.Interpolate($"Could not copy: {ex.Message}"), "OpenSmash-Ultimate");
                return;
            }
            _pluginBuildUi = true;
            _pluginFrac = -1;
            _pluginDetail = "Building the plugin";
            _pluginEta = "";
            Invalidate();
            string why = "";
            try
            {
                await Task.Run(() => OsMods(new[] { "enable", name }, line =>
                {
                    if (!line.StartsWith("LOG ")) return;
                    string text = line.Substring(4).Trim();
                    BeginInvoke(() => NotePluginBuild(text));
                }));
                RememberNewMods(new[] { name });
            }
            catch (Exception ex) { why = ex.Message; }
            _modsBusy = false;
            _pluginBuildUi = false;
            UpdateMods();
            await PushInstalledState();
            PlayDone();
            Invalidate();
            if (why.Length > 0) UiLocale.Message(why, "OpenSmash");
        }

        int _padRemoveSel = -1;     // (the pad's first X on a mod: its row, and when)
        double _padRemoveAt;

        void RemoveMod(bool confirmed = false)
        {
            // _sel indexes the whole mods view (action tiles first), so map it back.
            int index = _sel - ModActionCount;
            if (index < 0 || index >= _modLines.Count || _modsBusy) return;
            var line = _modLines[index];
            string label = line.Header || line.Pick ? line.Title + (line.Pick ? " and its colors" : " and its parts") : line.Title;
            if (!confirmed)
            {
                var r = UiLocale.Message(UiLocale.Format("Delete \"{0}\"?", label), "OpenSmash", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (r != DialogResult.Yes) return;
            }
            var args = new List<string> { "remove" };
            args.AddRange(line.Names);
            _modsBusy = true;
            SetLoad("REMOVING MOD", -1);
            Invalidate();
            _ = Task.Run(() =>
            {
                string why = "";
                try { OsMods(args.ToArray()); }
                catch (Exception ex) { why = ex.Message; }
                BeginInvoke(() =>
                {
                    _modsBusy = false;
                    ClearLoad();
                    UpdateMods();
                    _ = PushInstalledState();
                    Invalidate();
                    if (why.Length > 0) UiLocale.Message(UiLocale.Interpolate($"Could not remove: {why}"), "OpenSmash");
                });
            });
        }

        // Conflicts, updates and shared lists (tools/os_mods.py; TRLLZR's mod manager ideas, NOTICE.md).
        static JsonElement? OsModsResult(string output)
        {
            string line = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .LastOrDefault(l => l.StartsWith("RESULT ")) ?? "";
            if (line.Length == 0) return null;
            try { using var doc = JsonDocument.Parse(line.Substring("RESULT ".Length)); return doc.RootElement.Clone(); }
            catch { return null; }
        }

        async Task CheckMods()
        {
            if (_modsBusy) return;
            _modsBusy = true;
            SetLoad("CHECKING MODS", -1);
            Invalidate();
            string conflictsOut = "", updatesOut = "", why = "";
            await Task.Run(() =>
            {
                try
                {
                    RunPython(new[] { Path.Combine(_repo, "tools", "os_mods.py"), "conflicts" }, out conflictsOut);
                    RunPython(new[] { Path.Combine(_repo, "tools", "os_mods.py"), "updates" }, out updatesOut);
                }
                catch (Exception ex) { why = ex.Message; }
            });
            _modsBusy = false;
            ClearLoad();
            Invalidate();
            if (why.Length > 0) { UiLocale.Message(UiLocale.Interpolate($"Could not check the mods: {why}"), "OpenSmash"); return; }
            var text = new System.Text.StringBuilder();
            var c = OsModsResult(conflictsOut);
            if (c is JsonElement cr && cr.TryGetProperty("conflicts", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                int nc = list.GetArrayLength();
                text.AppendLine(nc == 0 ? "No file is changed by two turned-on mods."
                                        : UiLocale.Interpolate($"{nc} file(s) changed by more than one turned-on mod (the game reads the last one's):"));
                int shown = 0;
                foreach (var x in list.EnumerateArray())
                {
                    if (shown++ == 12) { text.AppendLine($"  ... and {nc - 12} more"); break; }
                    var ms = x.GetProperty("mods").EnumerateArray().Select(m => m.GetString()).ToArray();
                    text.AppendLine($"  {GetString(x, "path")}: {string.Join(", ", ms)} -> {GetString(x, "wins")}");
                }
            }
            else text.AppendLine("Conflicts: could not be read.");
            text.AppendLine();
            var u = OsModsResult(updatesOut);
            var updates = new List<(string gb, string file, string title)>();
            if (u is JsonElement ur && ur.TryGetProperty("updates", out var ul) && ul.ValueKind == JsonValueKind.Array)
            {
                foreach (var x in ul.EnumerateArray())
                    updates.Add((GetString(x, "gamebanana"), GetString(x, "file_id"), GetString(x, "title")));
                text.AppendLine(updates.Count == 0 ? "Every GameBanana mod is up to date." : UiLocale.Interpolate($"{updates.Count} mod(s) with a newer file on GameBanana:"));
                foreach (var x in updates) text.AppendLine($"  {x.title}");
            }
            else text.AppendLine("Updates: GameBanana could not be reached.");
            _checkModsText = text.ToString().Trim();
            _checkModsUpdates = updates;
            _checkModsPrompt = true;
            PlayPopup();
            Invalidate();
        }

        async Task InstallModUpdates()
        {
            if (_modsBusy || _checkModsUpdates.Count == 0) return;
            var updates = _checkModsUpdates;
            _checkModsPrompt = false;
            _modsBusy = true;
            Invalidate();
            string failed = "";
            foreach (var x in updates)
            {
                SetLoad("UPDATING " + x.title.ToUpperInvariant(), -1);
                try { await Task.Run(() => OsMods(new[] { "install", x.gb, x.file })); }
                catch (Exception ex) { failed += $"\n{x.title}: {ex.Message}"; }
            }
            _modsBusy = false;
            ClearLoad();
            UpdateMods();
            _ = PushInstalledState();
            Invalidate();
            SetLoad(failed.Length == 0 ? "CHECK DONE" : "SOME FAILED", 1);
            _ = Task.Delay(1800).ContinueWith(_ => BeginInvoke(ClearLoad));
            PlayDone();
        }

        // ---- Mods > Share mods: the list out (a code on the clipboard, or a file) and a friend's in (tools/os_mods.py) ----
        void RunModList(string label, string[] args, Action<JsonElement?, string> done)
        {
            _modsBusy = true;
            SetLoad(label, -1);
            Invalidate();
            _ = Task.Run(() =>
            {
                string why = "", output = "";
                try { RunPython(new[] { Path.Combine(_repo, "tools", "os_mods.py") }.Concat(args).ToArray(), out output); }
                catch (Exception ex) { why = ex.Message; }
                BeginInvoke(() =>
                {
                    _modsBusy = false;
                    ClearLoad();
                    var r = OsModsResult(output);
                    if (why.Length == 0 && r is JsonElement e && e.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
                        why = GetString(e, "error");
                    if (why.Length == 0 && r == null) why = UiLocale.Text("The mod tool gave no answer.");
                    done(r, why);
                    Invalidate();
                });
            });
        }

        static string[] ModListNames(JsonElement? r, string key) =>
            r is JsonElement j && j.TryGetProperty(key, out var a) && a.ValueKind == JsonValueKind.Array
                ? a.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : Array.Empty<string>();

        // (the mods a friend's launcher cannot download: said when the list goes out, so it is no surprise on the other side)
        static string ModListLocalNote(JsonElement? r)
        {
            var local = ModListNames(r, "local");
            return local.Length == 0 ? "" : "\n\n" + UiLocale.Format("Not from GameBanana, so a friend has to get these another way: {0}", string.Join(", ", local));
        }

        void ShareModList(bool export)
        {
            if (_modsBusy) return;
            if (!export)
            {
                using var d = new OpenFileDialog { Filter = "Mod list (*.json)|*.json|All files|*.*" };
                if (d.ShowDialog(this) == DialogResult.OK) InstallSharedList(d.FileName);
                return;
            }
            string path;
            using (var d = new SaveFileDialog { Filter = "Mod list (*.json)|*.json", FileName = "opensmash-mods.json" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                path = d.FileName;
            }
            RunModList("SAVING THE LIST", new[] { "export-list", path }, (r, why) =>
            {
                if (why.Length > 0) { UiLocale.Message(UiLocale.Format("Could not save the list: {0}", why), "OpenSmash"); return; }
                UiLocale.Message(UiLocale.Format("Saved: {0}", path) + ModListLocalNote(r), "OpenSmash - mod list");
            });
        }

        void CopyModCode()
        {
            if (_modsBusy) return;
            RunModList("MAKING THE CODE", new[] { "export-code" }, (r, why) =>
            {
                string code = r is JsonElement e ? GetString(e, "code") : "";
                if (why.Length == 0 && _mods.Count == 0) { UiLocale.Message("No mods to share yet.", "OpenSmash"); return; }
                if (why.Length == 0)
                    try { Clipboard.SetText(code); }
                    catch (System.Runtime.InteropServices.ExternalException ex) { why = ex.Message; }
                if (why.Length > 0) { UiLocale.Message(UiLocale.Format("Could not copy the code: {0}", why), "OpenSmash"); return; }
                UiLocale.Message(UiLocale.Text("Code copied. Send it to a friend: they pick Share mods, then Paste code.") + ModListLocalNote(r), "OpenSmash - mod list");
            });
        }

        void PasteModCode()
        {
            if (_modsBusy) return;
            string text = "";
            try { text = Clipboard.GetText(); } catch (System.Runtime.InteropServices.ExternalException) { }
            string code = OpenSmash.Core.ModListCode.Find(text);
            if (code == null) { UiLocale.Message("Copy a friend's mod list code first, then pick Paste code.", "OpenSmash"); return; }
            string path = Path.Combine(Path.GetTempPath(), "opensmash-pasted-mod-list.txt");
            try { File.WriteAllText(path, code); }
            catch (Exception ex) { UiLocale.Message(UiLocale.Format("Could not read the list: {0}", ex.Message), "OpenSmash"); return; }
            InstallSharedList(path);
        }

        // (a friend's list, from a file or a pasted code: what it would do is shown first, nothing downloads before a Yes)
        void InstallSharedList(string path)
        {
            if (_modsBusy) return;
            RunModList("READING THE LIST", new[] { "plan-list", path }, (plan, why) =>
            {
                if (why.Length > 0) { UiLocale.Message(UiLocale.Format("Could not read the list: {0}", why), "OpenSmash"); return; }
                string[] install = ModListNames(plan, "install"), already = ModListNames(plan, "already"), missing = ModListNames(plan, "missing");
                string notHere = missing.Length == 0 ? "" : "\n\n" + UiLocale.Format("Not on GameBanana (ask your friend for them): {0}", string.Join(", ", missing));
                if (install.Length + already.Length == 0)
                {
                    UiLocale.Message(UiLocale.Text("This list has no mods to install.") + notHere, "OpenSmash - mod list");
                    return;
                }
                string ask = UiLocale.Format("Download {0} mods from GameBanana? {1} are already here.", install.Length, already.Length)
                    + "\n\n" + UiLocale.Text("Your mods are turned on or off, and put in order, as the list has them.") + notHere;
                if (UiLocale.Message(ask, "OpenSmash - mod list", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                RunModList("INSTALLING THE LIST", new[] { "import-list", path }, (r, why2) =>
                {
                    UpdateMods();
                    _ = PushInstalledState();
                    if (why2.Length > 0) { UiLocale.Message(UiLocale.Format("Could not install the list: {0}", why2), "OpenSmash"); return; }
                    string[] failed = ModListNames(r, "failed"), left = ModListNames(r, "missing");
                    UiLocale.Message(UiLocale.Format("{0} installed, {1} already here.", ModListNames(r, "installed").Length, ModListNames(r, "already").Length)
                        + (failed.Length == 0 ? "" : "\n\n" + UiLocale.Format("Did not download (try again later): {0}", string.Join(", ", failed)))
                        + (left.Length == 0 ? "" : "\n\n" + UiLocale.Format("Not on GameBanana (ask your friend for them): {0}", string.Join(", ", left))),
                        "OpenSmash - mod list");
                });
            });
        }

        void CopyDirectory(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (string file in Directory.GetFiles(src))
                File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), true);
            foreach (string dir in Directory.GetDirectories(src))
                CopyDirectory(dir, Path.Combine(dst, Path.GetFileName(dir)));
        }

        static void PlayPopup() { try { System.Media.SystemSounds.Asterisk.Play(); } catch { } }
        static void PlayDone() { try { System.Media.SystemSounds.Exclamation.Play(); } catch { } }

        // ---------------------------------------------------------------------------
        // Play
        void SetLoad(string label, float progress)
        {
            if (InvokeRequired) { BeginInvoke(() => SetLoad(label, progress)); return; }
            _loadOn = true;
            _loadLabel = label;
            _loadProgress = progress;
        }

        void ClearLoad()
        {
            if (InvokeRequired) { BeginInvoke(ClearLoad); return; }
            _loadOn = false;
        }

        void NotePluginBuild(string text)
        {
            var step = Regex.Match(text, @"^(.*?)(\d+)\s*%\s*,?\s*(.*)$");
            if (step.Success && int.TryParse(step.Groups[2].Value, out int pct))
            {
                string detail = Regex.Replace(step.Groups[1].Value, @"[^A-Za-z0-9.)\]]+$", "").Trim();
                // The percent is the whole build's (tools\skyline.py run_logged), across every program it runs;
                // one that goes down (an older tools folder: a program's own bar starting over) is not shown.
                float frac = Math.Clamp(pct / 100f, 0f, 1f);
                if (frac >= _pluginFrac)
                {
                    _pluginDetail = detail.Length > 0 ? detail : text;
                    _pluginFrac = frac;
                    _pluginEta = step.Groups[3].Value.Trim().TrimStart(',', ' ');
                }
            }
            else if (!text.Contains("recomp.py") && text.Length < 240)
                _pluginDetail = text;
            Invalidate();
        }

        async Task<bool> PrepareModsForLaunch()
        {
            try
            {
                if (_launchMode == "vanilla")
                {
                    SetLoad("PLAY WITHOUT MODS", -1);
                    await Task.Run(() => OsMods(new[] { "vanilla" }));
                    _modsModded = false;
                }
                else if (_presetNeedsApply || (!_modsModded && _mods.Any(m => m.Enabled)))
                {
                    // (a launch preset switched mods.json: applied here, whatever the last apply says, about 5 s with
                    // ARCropolis; then the game's own apply at its start - os_mods.py switch's apply_pending - is not needed)
                    SetLoad(_presetNeedsApply && _presetApplyLabel != "" ? _presetApplyLabel : "APPLYING MODS", -1);
                    await Task.Run(() => OsMods(new[] { "apply" }));
                    if (_presetNeedsApply)
                        try { File.Delete(Path.Combine(_repo, "dump", "mods", "apply_pending")); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    _presetNeedsApply = false;
                    _presetApplyLabel = "";
                    _modsModded = true;
                }
                return true;
            }
            catch (Exception ex)
            {
                UiLocale.Message(ex.Message, "OpenSmash");
                return false;
            }
            finally { ClearLoad(); }
        }

        void ToggleMod(string[] names)
        {
            if (_modsBusy || names == null || names.Length == 0) return;
            bool allOn = names.All(n => _mods.FirstOrDefault(x => x.Name == n)?.Enabled == true);
            string cmd = allOn ? "disable" : "enable";
            SetLoad(allOn ? "TURNING THE MOD OFF" : "TURNING THE MOD ON", -1);
            var args = new List<string> { cmd };
            args.AddRange(names);
            RunModEnable(args.ToArray(), allOn);
        }

        void TogglePickMod(ModLine line)
        {
            if (_modsBusy || line.Names == null || line.Names.Length == 0) return;
            if (line.Enabled)
            {
                SetLoad("TURNING THE MOD OFF", -1);
                var args = new List<string> { "disable" };
                args.AddRange(line.Names);
                RunModEnable(args.ToArray(), true);
            }
            else
            {
                int i = Math.Clamp(line.Active, 0, line.Names.Length - 1);
                SetLoad("TURNING THE MOD ON", -1);
                RunModEnable(new[] { "enable", line.Names[i] }, false);
            }
        }

        void SelectPickVariant(ModLine line, int index)
        {
            if (_modsBusy || line.Names == null || index < 0 || index >= line.Names.Length) return;
            _openDropdownKey = null;
            if (line.Enabled && line.Active == index) return;
            SetLoad("SWITCHING COLOR", -1);
            RunModEnable(new[] { "enable", line.Names[index] }, false);
        }

        void RunModEnable(string[] args, bool turningOff)
        {
            _modsBusy = true;
            _ = Task.Run(() =>
            {
                string why = "";
                try { OsMods(args); }
                catch (Exception ex) { why = ex.Message; }
                BeginInvoke(() =>
                {
                    _modsBusy = false;
                    ClearLoad();
                    UpdateMods();
                    Invalidate();
                    if (why.Length > 0) UiLocale.Message(why, "OpenSmash");
                });
            });
        }

        async Task RefreshPlugins()
        {
            if (_modsBusy) return;
            _modsBusy = true;
            _pluginBuildUi = true;
            _pluginFrac = -1;
            _pluginDetail = "Refreshing the plugin";
            _pluginEta = "";
            Invalidate();
            string why = "";
            try
            {
                await Task.Run(() => OsMods(new[] { "refresh" }, line =>
                {
                    if (!line.StartsWith("LOG ")) return;
                    string text = line.Substring(4).Trim();
                    BeginInvoke(() => NotePluginBuild(text));
                }));
            }
            catch (Exception ex) { why = ex.Message; }
            _modsBusy = false;
            _pluginBuildUi = false;
            UpdateMods();
            PlayDone();
            Invalidate();
            if (why.Length > 0) UiLocale.Message(why, "OpenSmash");
        }

        async Task BuildPlugins()
        {
            if (_modsBusy) return;
            _modsBusy = true;
            _pluginBuildUi = true;
            _pluginFrac = -1;
            _pluginDetail = "Starting the plugin build";
            _pluginEta = "";
            Invalidate();
            string why = "";
            try
            {
                await Task.Run(() => OsMods(new[] { "build" }, line =>
                {
                    if (!line.StartsWith("LOG ")) return;
                    string text = line.Substring(4).Trim();
                    BeginInvoke(() => NotePluginBuild(text));
                }));
            }
            catch (Exception ex) { why = ex.Message; }
            _modsBusy = false;
            _pluginBuildUi = false;
            UpdateMods();
            PlayDone();
            Invalidate();
            if (why.Length > 0) UiLocale.Message(why, "OpenSmash");
        }

        void StartMaintenanceBuild()
        {
            if (Busy) return;
            if (_gameProcess != null && !_gameProcess.HasExited)
            {
                MessageBox.Show("Close the game before building again.", "OpenSmash");
                return;
            }

            string script = Path.Combine(_repo, "tools", "rebuild-all.ps1");
            if (!File.Exists(script))
            {
                MessageBox.Show($"Build script not found: {script}", "OpenSmash");
                return;
            }
            StopShadersForBuild();   // (OPENSMASH_BUILD_STOPS_SHADERS: its windowless build\ssbu.exe would hold the program)

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                WorkingDirectory = _repo,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                // (closed right after the start: a question the build asks reads end-of-input at once, instead of the
                // hidden console's keyboard that nobody can type in; "Press Enter to keep the folder", Discord 2026-11-18)
                RedirectStandardInput = true,
            };
            foreach (string arg in new[]
            {
                "-NoLogo", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
                "-LauncherPid", Environment.ProcessId.ToString()
            })
                psi.ArgumentList.Add(arg);

            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => QueueMaintenanceLine(e.Data);
            process.ErrorDataReceived += (_, e) => QueueMaintenanceLine(e.Data);
            process.Exited += (_, _) => FinishMaintenanceBuild(process);

            _maintenanceBuildUi = true;
            _maintenanceRestartRequested = false;
            _maintenanceFrac = -1;
            _maintenanceDetail = "Starting the incremental build";
            _maintenanceEta = "";
            _maintenanceLog.Clear();
            _maintenanceProcess = process;
            Invalidate();

            try
            {
                process.Start();
                try { process.StandardInput.Close(); } catch (IOException) { }
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception)
            {
                _maintenanceBuildUi = false;
                _maintenanceProcess = null;
                process.Dispose();
                Invalidate();
                MessageBox.Show($"Could not start the build: {ex.Message}", "OpenSmash");
            }
        }

        void QueueMaintenanceLine(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (line == "__OPENSMASH_RESTART__")
                    {
                        _maintenanceRestartRequested = true;
                        _maintenanceFrac = 1;
                        _maintenanceDetail = "Restarting OpenSmash";
                        Invalidate();
                        Close();
                        return;
                    }
                    NoteMaintenanceLine(line);
                }));
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        void NoteMaintenanceLine(string line)
        {
            if (line == "__OPENSMASH_PHASE__:game")
            {
                _maintenanceFrac = -1;
                _maintenanceDetail = "Building the game";
                _maintenanceEta = "";
                Invalidate();
                return;
            }
            if (line == "__OPENSMASH_PHASE__:launcher")
            {
                _maintenanceFrac = -1;
                _maintenanceDetail = "Publishing the launcher";
                _maintenanceEta = "";
                Invalidate();
                return;
            }

            _maintenanceLog.Add(line);
            if (_maintenanceLog.Count > 20) _maintenanceLog.RemoveAt(0);
            var percent = Regex.Match(line.Trim(), @"(?:^LOG percent (\d{1,3})$)|(?:\]\s+(\d{1,3})%)|(?: — (\d{1,3})%,)");
            if (percent.Success)
            {
                string value = percent.Groups.Cast<Group>().Skip(1).First(g => g.Success).Value;
                if (int.TryParse(value, out int pct))
                {
                    float frac = Math.Clamp(pct / 100f, 0f, 1f);
                    if (frac >= _maintenanceFrac)
                    {
                        _maintenanceFrac = frac;
                        _maintenanceDetail = "Building the game";
                    }
                }
                Invalidate();
                return;
            }

            if (line.StartsWith("LOG ", StringComparison.Ordinal)) line = line.Substring(4);
            if (line.Length > 180) line = line.Substring(0, 180);
            if (!string.IsNullOrWhiteSpace(line))
            {
                _maintenanceDetail = line.Trim();
                Invalidate();
            }
        }

        void FinishMaintenanceBuild(Process process)
        {
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (_maintenanceRestartRequested) return;
                    int exitCode;
                    try { exitCode = process.ExitCode; }
                    catch (InvalidOperationException) { exitCode = -1; }

                    if (ReferenceEquals(_maintenanceProcess, process)) _maintenanceProcess = null;
                    _maintenanceBuildUi = false;
                    process.Dispose();
                    RefreshInfo();
                    Invalidate();
                    if (exitCode == 0)
                        MessageBox.Show("The game and launcher builds completed.", "OpenSmash");
                    else
                    {
                        string log = string.Join(Environment.NewLine, _maintenanceLog);
                        _reportLine = "";
                        ReportSetup("build", "maintenance build", "exit " + exitCode + ": " + ErrorLine(log), exitCode, log);   // (v0.5.5)
                        if (log.Length > 1800) log = log.Substring(log.Length - 1800);
                        MessageBox.Show($"The build stopped (exit code {exitCode}).{Environment.NewLine}{Environment.NewLine}{log}{ReportSuffix()}", "OpenSmash");
                    }
                }));
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        async Task FetchPlugins(bool again)
        {
            if (_setupModding) return;
            _setupModding = true;
            _setupLog = "";
            _setupStep = again ? "Downloading the community plugins again" : "Downloading missing community plugins";
            Invalidate();
            string why = "";
            try
            {
                await Task.Run(() => OsMods(again ? new[] { "fetch", "--again" } : new[] { "fetch" }, line =>
                {
                    if (!line.StartsWith("LOG ")) return;
                    BeginInvoke(() => { _setupLog += line.Substring(4) + "\n"; _setupProgress = Math.Min(95, _setupProgress + 10); Invalidate(); });
                }));
                _setupProgress = 100;
                _setupStep = "Community plugins are ready";
            }
            catch (Exception ex) { why = ex.Message; _setupStep = "Download stopped"; }
            _setupModding = false;
            UpdateMods();
            PlayDone();
            Invalidate();
            if (why.Length > 0) UiLocale.Message(why, "OpenSmash");
        }

        async Task<string> UnbuiltPluginChoice()
        {
            // Without mods it is the same program (build\ssbu.exe, the community plugins loaded): a link it needs
            // (an update changed the runtime) is asked for as with mods. The mods' own plugins are not loaded then,
            // so one waiting, to be refreshed or not linked in yet is not (needs_build_vanilla).
            bool vanilla = _launchMode == "vanilla";
            await RefreshMods();
            if (_hdrLaunch && _hdrPluginsChecked) return "play";   // (HdrPluginsReadyAsync checked HDR's and built them)
            var waiting = vanilla || _hdrLaunch ? new List<string>() : _mods.Where(m => m.Enabled && m.Code == "waiting")   // (HDR: the user's mods aren't loaded)
                .Select(m => string.IsNullOrEmpty(m.Title) ? m.Name : m.Title)
                .Distinct()
                .ToList();
            string reason = vanilla ? _vanillaBuildReason : _pluginBuildReason;
            bool full = !string.IsNullOrEmpty(reason);
            if (vanilla && !full) return "play";
            string why = full ? PluginUpdateWhy(waiting, reason) : PluginRefreshWhy(waiting, _pluginRefreshReason);
            if (why.Length == 0) return "play";
            _pluginPromptKind = full ? "update" : "refresh";
            _pluginPromptText = why;
            _pluginPrompt = true;
            PlayPopup();
            _pluginPromptWait = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Invalidate();
            string choice = await _pluginPromptWait.Task;
            _pluginPrompt = false;
            Invalidate();
            return choice;
        }

        static string PluginRefreshWhy(List<string> waiting, string reason)
        {
            if (waiting.Count == 1)
                return waiting[0] + UiLocale.Text(" has a new plugin file. Refresh rebuilds just that plugin, not the game.");
            if (waiting.Count > 1)
                return UiLocale.Text("These mods have new plugin files. Refresh rebuilds just their plugins, not the game.\n\n") +
                    string.Join("\n", waiting.Take(8));
            if (!string.IsNullOrEmpty(reason))
                return UiLocale.Text("A moveset plugin needs rebuilding. Refresh rebuilds just the plugin, not the game.");
            return "";
        }

        static string PluginUpdateWhy(List<string> waiting, string reason)
        {
            var parts = new List<string>();
            if (waiting.Count == 1)
                parts.Add(waiting[0] + UiLocale.Text(" has a plugin that isn't ready. Until you update, matches use the vanilla fighter."));
            else if (waiting.Count > 1)
                parts.Add(UiLocale.Text("These mods have plugins that aren't ready. Until you update, matches use the vanilla fighters.\n\n") +
                    string.Join("\n", waiting.Take(8)));
            bool sameAsWaiting = reason.Contains("isn't translated") || reason.Contains("isn't recompiled");
            if (!string.IsNullOrEmpty(reason) && !(waiting.Count > 0 && sameAsWaiting))
            {
                if (reason.Contains("hooks a function"))
                    parts.Add(UiLocale.Text("A mod hooks the middle of a function. Update once so the hook can run."));
                else if (reason.StartsWith("the plugin "))
                    parts.Add(reason.Substring("the plugin ".Length).Replace(" isn't in the game", "") + UiLocale.Text(" was added. Update once so it can run."));
                else if (reason.Contains("an older release"))
                    parts.Add(UiLocale.Text("Smashline is out of date. HDR and new movesets need the current one, and UPDATE PLUGINS downloads and builds it."));
                else if (reason.Contains("isn't in the game") || reason.Contains("isn't fetched"))
                    parts.Add(UiLocale.Text("A community plugin your mods need isn't in the game yet."));
                else if (reason.Contains("patches.txt"))
                    parts.Add(UiLocale.Text("A mod patches the game's code. Update once to apply the patch."));
                else if (reason.Contains("newer than"))
                    parts.Add(UiLocale.Text("The game changed. Update once so Play runs the new code."));
                else if (sameAsWaiting)
                    parts.Add(UiLocale.Text("A moveset's plugin still needs building."));
                else if (reason.Contains("isn't built"))
                    parts.Add(UiLocale.Text("The game isn't built yet."));
                else
                    parts.Add(reason);
            }
            return string.Join("\n\n", parts);
        }

        void AskShadersIfNeeded()
        {
            if (!_built || ShadersDone()) return;
            // The shaders are always prepared, in the background at low priority (tools/shader_aot.py: the Vulkan
            // renderer's first, then the graphics driver's pipelines, then Direct3D 11's; it pauses while the game
            // runs and carries on where it stopped), so no first match compiles them: asking let a player answer
            // "later" and play with every shader made at its first draw. OPENSMASH_SHADERS_AUTO=0: asked, as before.
            if (Environment.GetEnvironmentVariable("OPENSMASH_SHADERS_AUTO") != "0")
            {
                StartShaders("low");
                return;
            }
            _shaderPrompt = true;
            _shaderPromptAt = Now;
            Invalidate();
        }

        bool ShadersDone()
        {
            string marker = Path.Combine(_repo, "dump", "shadercache", "complete.txt");
            if (!File.Exists(marker)) return false;
            // (ab5cd31e, 0.5.7: the header gone - an update that stopped half-way, or an antivirus - crashed the launcher
            // here: the shaders count as still to prepare, and the update or a file check puts the header back)
            string header;
            try { header = File.ReadAllText(Path.Combine(_repo, "runtime", "gpu_shader_cache.h")); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return false; }
            var ver = Regex.Match(header, @"#define SHADER_CACHE_VERSION (\d+)");
            if (!ver.Success) return false;
            string text = File.ReadAllText(marker);
            if (!text.Contains("version " + ver.Groups[1].Value)) return false;
            // Vulkan draws from SPIR-V, which a Prepare Shaders run without ssbu_glslang.dll (every run before
            // Vulkan was the default) did not make: without it each new shader and pipeline is made in play
            // (a minute of waits in a first session). Nor did a run before the SPIR-V version went up (#330: 1001 to 1002):
            // its files have the old names, so the warm start found 321 programs of 13,663 pipelines on an RTX 5060 and the
            // first match made 300 pipelines in play (2026-11-16). The names must be this version's ("spirv g<version>.");
            // a newer glslang's library part is not checked: the game makes those in play.
            var spv = Regex.Match(header, @"#define SHADER_CACHE_SPV_VERSION \(SHADER_CACHE_VERSION \* 100 \+ (\d+)\)");
            string want = spv.Success ? "\nspirv g" + (int.Parse(ver.Groups[1].Value) * 100 + int.Parse(spv.Groups[1].Value)) + "." : "\nspirv ";
            // Auto may fall back from Vulkan to Direct3D 11 (no Vulkan device, or one that fails): its programs must be this
            // DXBC revision's too (#567 raised it), so only an explicit Vulkan asks for the SPIR-V alone.
            string renderer = RendererAsked();
            if (renderer != "direct3d11" && File.Exists(Path.Combine(_repo, "build", "ssbu_glslang.dll")))
            {
                if (!text.Contains(want)) return false;
                if (renderer == "vulkan") return true;
            }
            var dxbc = Regex.Match(header, @"#define SHADER_CACHE_DXBC_VERSION \(SHADER_CACHE_VERSION \* 100 \+ (\d+)\)");
            return !dxbc.Success || Regex.IsMatch(text, @"(?m)^dxbc v" + (int.Parse(ver.Groups[1].Value) * 100 + int.Parse(dxbc.Groups[1].Value)) + @"\r?$");
        }

        // (OPENSMASH_BUILD_STOPS_SHADERS: Updater.BuildStopsShaders) Prepare Shaders runs build\ssbu.exe with no window and
        // holds it and build\ssbu_game.dll: a game build that links them stops it first. true when it was running.
        bool StopShadersForBuild()
        {
            if (!OpenSmash.Core.Updater.BuildStopsShaders() || _shaderProc == null || _shaderProc.HasExited) return false;
            try { _shaderProc.Kill(entireProcessTree: true); _shaderProc.WaitForExit(10000); } catch { }
            _shaderUi = false;
            OpenSmash.Core.Updater.Log(_repo, "Prepare Shaders stopped for the game build (it carries on after it)");
            Invalidate();
            return true;
        }

        void StartShaders(string priority)
        {
            _shaderPrompt = false;
            if (_shaderProc != null && !_shaderProc.HasExited) return;
            _shaderUi = true;
            _shaderFrac = 0;
            _shaderDetail = "Listing shader files";
            _shaderEta = "";
            var psi = new ProcessStartInfo
            {
                FileName = _pythonExe,
                WorkingDirectory = _repo,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
            psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";
            psi.ArgumentList.Add(Path.Combine(_repo, "tools", "shader_aot.py"));
            psi.ArgumentList.Add("--priority");
            psi.ArgumentList.Add(priority);
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) => { if (e.Data != null) try { BeginInvoke(() => NoteShaderLine(e.Data)); } catch (InvalidOperationException) { } };
            proc.ErrorDataReceived += (_, e) => { if (e.Data != null) try { BeginInvoke(() => NoteShaderLine(e.Data)); } catch (InvalidOperationException) { } };
            proc.Exited += (_, _) =>
            {
                try { BeginInvoke(() => { _shaderUi = false; Invalidate(); }); } catch (InvalidOperationException) { }
            };
            try
            {
                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                _shaderProc = proc;
            }
            catch (Exception ex)
            {
                _shaderUi = true;
                _shaderFrac = 0;
                _shaderDetail = UiLocale.Text("Could not start the shader compile: ") + ex.Message;
            }
            Invalidate();
        }

        void NoteShaderLine(string line)
        {
            var files = Regex.Match(line, @"(listing|reading) shader files:\s*([\d,]+)\s+of\s+([\d,]+)", RegexOptions.IgnoreCase);
            if (files.Success
                && double.TryParse(files.Groups[2].Value.Replace(",", ""), out double read)
                && double.TryParse(files.Groups[3].Value.Replace(",", ""), out double filesTotal)
                && filesTotal > 0)
            {
                _shaderFrac = (float)(read / filesTotal);
                string phase = files.Groups[1].Value.Equals("listing", StringComparison.OrdinalIgnoreCase)
                    ? "Listing shader files" : "Reading shader files";
                _shaderDetail = $"{phase}  {read:N0} / {filesTotal:N0}";
                _shaderEta = "";
                Invalidate();
                return;
            }
            var pipes = Regex.Match(line, @"^([\d,]+)\s+of\s+([\d,]+)\s+pipelines$", RegexOptions.IgnoreCase);
            if (pipes.Success
                && double.TryParse(pipes.Groups[1].Value.Replace(",", ""), out double pipesDone)
                && double.TryParse(pipes.Groups[2].Value.Replace(",", ""), out double pipesTotal)
                && pipesTotal > 0)
            {
                _shaderFrac = (float)(pipesDone / pipesTotal);
                _shaderDetail = UiLocale.Interpolate($"Preparing the graphics driver  {pipesDone:N0} / {pipesTotal:N0}");
                _shaderEta = "";
                Invalidate();
                return;
            }
            var count = Regex.Match(line, @"([\d,]+)\s+of\s+([\d,]+)\s+shaders(?:,\s*(.+))?$", RegexOptions.IgnoreCase);
            if (count.Success
                && double.TryParse(count.Groups[1].Value.Replace(",", ""), out double done)
                && double.TryParse(count.Groups[2].Value.Replace(",", ""), out double total)
                && total > 0)
            {
                _shaderFrac = (float)(done / total);
                _shaderDetail = UiLocale.Interpolate($"Compiling shaders  {done:N0} / {total:N0}");
                _shaderEta = count.Groups[3].Success ? count.Groups[3].Value.Trim() : "";
            }
            else if (line.StartsWith("another shader preparation is running", StringComparison.OrdinalIgnoreCase))
            {
                // (tools/shader_aot.py PrepareLock: a game started first and is preparing the Vulkan shaders itself, with
                // its own progress on its loading screen; this run goes on from what that one made)
                _shaderFrac = 0;
                _shaderDetail = "The game is preparing its shaders";
                _shaderEta = "";
            }
            else if (line.StartsWith("getting ready", StringComparison.OrdinalIgnoreCase))
            {
                _shaderFrac = 0;
                _shaderDetail = "Translating vertex programs";
                _shaderEta = "";
            }
            else if (line.StartsWith("compiling with", StringComparison.OrdinalIgnoreCase))
            {
                _shaderFrac = 0;
                _shaderDetail = "Compiling shaders";
                _shaderEta = "";
            }
            Invalidate();
        }

        // prepare (0.6.0, LauncherForm.Presets.cs): the MODDED card's preset switched on first; false: no start.
        async void StartPlay(Func<Task<bool>>? prepare = null)
        {
            if (Busy) return;
            if (YuzuGameRunning()) { OpenYuzuRoom(); return; }
            // (the two games never run together: SSBU Arena's game started by its own launcher too - LauncherForm.Arena.cs)
            if (ArenaGameRunningNow()) { UiLocale.Message("Close SSBU Arena's game first.", "OpenSmash"); _ = ArenaLook(force: true); return; }
            if (RoomMode) { PlayYuzuRoom(); return; }   // (Online mode's Yuzu room: the room page connects and starts the game, LauncherForm.Yuzu.cs)
            _startingPlay = true;
            Invalidate();
            try { if (prepare == null || await prepare()) await StartPlayCore(); }
            finally
            {
                _startingPlay = false;
                Invalidate();
            }
        }

        async Task StartPlayCore()
        {
            if (_prepInflight != null && !_prepInflight.IsCompleted)
            {
                if (_playQueued) return;
                _playQueued = true;
                bool ready = await _prepInflight;
                _playQueued = false;
                if (!ready) return;
            }
            else if (_loadOn) return;
            if (File.Exists(GameBuildPendingPath))
            {
                var retry = MessageBox.Show(this,
                    "The game rebuild after the update did not finish. Retry it before starting the game?",
                    "OpenSmash update", MessageBoxButtons.RetryCancel, MessageBoxIcon.Warning);
                if (retry != DialogResult.Retry) return;
                try
                {
                    var result = await BuildGameAfterUpdateAsync();
                    if (result.Code != 0)
                        throw new InvalidOperationException("The game rebuild stopped (exit " + result.Code + "). " + Tail(result.Output));
                    File.Delete(GameBuildPendingPath);
                    RefreshInfo();
                    if (File.Exists(LauncherBuildPendingPath))
                    {
                        ScheduleLauncherBuildAndRestart();
                        MessageBox.Show(this, "The game is current. OpenSmash will close briefly to rebuild the launcher, then reopen.",
                            "OpenSmash update", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        Close();
                        return;
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "The game is still out of date and cannot be started.\n\n" + ex.Message + ReportSuffix(),
                        "OpenSmash update", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
            }
            if (!_built)
            {
                UiLocale.Message("The game is not built yet. Run the installer first.", "OpenSmash");
                return;
            }
            // (the HDR card's start: ARCropolis' HDR workspace made active; every other start: the workspace from before HDR's
            // back first, so nothing of HDR is in it - LauncherForm.Hdr.cs. Before the plugin check, which reads what's on)
            if (!await (_hdrLaunch ? HdrEnterAsync() : HdrLeaveAsync())) return;
            if (_hdrLaunch && !await HdrPluginsReadyAsync()) return;   // (0.6.2: HDR's plugins checked and updated first)
            string unbuilt = await UnbuiltPluginChoice();
            if (unbuilt == "cancel") return;
            if (unbuilt == "build")
            {
                await BuildPlugins();
                return;
            }
            if (unbuilt == "refresh")
            {
                await RefreshPlugins();
                return;
            }
            if (!await PrepareModsForLaunch()) return;
            try
            {
                if (!SaveGameSettings()) return;
            }
            catch (Exception ex)
            {
                UiLocale.Message(UiLocale.Text("Could not save the settings.\n\n") + ex.Message, "OpenSmash");
                return;
            }

            CheckStaleGame();   // (v0.5.5: a game not rebuilt after an update said and reported; LauncherForm.SetupReports.cs)
            bool shown = false;
            if (_gameProcess != null && !_gameProcess.HasExited)
            {
                // Game already running in background - bring to front
                for (int i = 0; i < 20 && !shown; i++)
                {
                    BringGameToFront();
                    if (_gameReady) { shown = true; break; }
                    await Task.Delay(100);
                }
                if (!shown)
                {
                    GameFolder.Close(_gameProcess);   // (WM_CLOSE first: a clean end, then Kill)
                    _gameProcess = null;
                    await LaunchGameNow();
                    shown = _gameProcess != null;
                }
            }
            else
            {
                await LaunchGameNow();
                shown = _gameProcess != null;
            }

            if (_gameProcess != null && _gameProcess.HasExited)
            {
                string log = Path.Combine(_buildDir, "play.log");
                string why = File.Exists(log) ? Tail(File.ReadAllText(log)) : "The game exited before its window opened.";
                int? startExit = null;
                try { startExit = _gameProcess.ExitCode; } catch (InvalidOperationException) { }
                // (0.6.2, U1: 0xC0E90002 - Smart App Control stopped it in the loader, play.log empty: say how to turn it off)
                if (OpenSmash.Core.SmartAppControl.BlockedExit(startExit)) why = UiLocale.Text(OpenSmash.Core.SmartAppControl.Advice);
                UiLocale.Message(UiLocale.Text("The game stopped as it was starting.\n\n") + why + ReportGameStart(_gameProcess), "OpenSmash");
                return;
            }
            if (!shown)
            {
                UiLocale.Message("Could not start the game. build\\ssbu.exe was not found.", "OpenSmash");
                return;
            }
            _waitingForGame = true;
            // (vanilla too, 2026-12-04: the launcher is what writes build\play.log - the game's output comes through its pipe -
            // and closing it as a vanilla game started cut the log off at its first 77 KB, before any match)
            if (_gameProcess != null)
            {
                var proc = _gameProcess;
                Hide();
                ShowInTaskbar = false;
                await GameFolder.Ended(proc);   // (and a game started again from its settings)
                if (_shownForNews)
                {   // (the game's news brought the launcher back on RANKED: it stays open for SSBU Arena)
                    _shownForNews = false;
                    _waitingForGame = false;
                    OpenSmash.Core.Updater.Log(_repo, "news: the game closed; the launcher stays open (shown by the game's news)");
                    Invalidate();
                    return;
                }
                // (the report and the summary on their way: closing ends the launcher's process, and an upload with it)
                await Task.WhenAny(_afterGame, Task.Delay(30000));
            }
            Close();
        }

        // A Settings row from SettingCatalog.cs (a button row: its one value, clicked; the theme's color rows show their hex)
        static Setting SettingRow(SettingSpec spec) => new Setting
        {
            Key = spec.Key,
            Label = spec.Label,
            Values = spec.Values,
            Labels = spec.Labels,
            Text = spec.Kind == SettingKind.Text,
            Slider = spec.Kind == SettingKind.Slider,
            Check = spec.Kind == SettingKind.Check,
            Button = spec.Kind == SettingKind.Button,
        };

        // Online mode's list, and last "Yuzu room": the launcher's own choice, kept in launcher.ini and never in
        // online_server.txt, which keeps the game's own line (_lobbyUnderRoom) - OpenSmash.Core.OnlineSettings. It lists the
        // room's rows, and Play opens the yuzu-compatible room page (LauncherForm.Yuzu.cs), which connects.
        const string YuzuLobby = OpenSmash.Core.OnlineSettings.YuzuRoom;
        string? _lobbyUnderRoom;
        bool RoomMode => _iniValues.GetValueOrDefault("lobby") == YuzuLobby;
        // (the game's Online mode: what online_server.txt says, also while Yuzu room is chosen)
        string GameLobby()
        {
            string lobby = _iniValues.GetValueOrDefault("lobby", OpenSmash.Core.OnlineSettings.Official);
            return lobby == YuzuLobby ? _lobbyUnderRoom ?? OpenSmash.Core.OnlineSettings.Official : lobby;
        }
        static readonly string[] RoomFileKeys = { "room_server", "room_nickname", "room_format" };   // (room_password: never written)
        YuzuRoomSettings RoomRowSettings() => new() { Server = _iniValues.GetValueOrDefault("room_server", "").Trim(), Nickname = _iniValues.GetValueOrDefault("room_nickname", ""), Profile = _iniValues.GetValueOrDefault("room_format", "eden") };

        // The room's rows from config/yuzu_client.json, and Yuzu room as the Online mode when launcher.ini says so.
        void ReadRoomRows(string launcherIni)
        {
            YuzuRoomSettings saved;
            try { saved = YuzuRoomSettings.Load(_repo); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is System.Text.Json.JsonException || e is InvalidDataException) { saved = new YuzuRoomSettings(); }
            _iniValues["room_server"] = saved.Server;
            _iniValues["room_nickname"] = saved.Nickname;
            _iniValues["room_format"] = saved.Profile;
            _lobbyUnderRoom = null;
            if (OpenSmash.Core.OnlineSettings.RoomModeSaved(launcherIni)) { _lobbyUnderRoom = _iniValues["lobby"]; _iniValues["lobby"] = YuzuLobby; }
        }
        static string[] LobbyValues(bool hosting) => SettingDefaults.Choices["lobby"].Where(v => hosting || v != "host").Append(YuzuLobby).ToArray();

        static string[] LobbyLabels(bool hosting)
        {
            var lobby = SettingCatalog.Get("lobby");   // (one label a value of SettingDefaults.Choices["lobby"])
            return lobby.Labels!.Where((_, i) => hosting || lobby.Values[i] != "host").Append("Yuzu room").ToArray();
        }

        void LoadLaunchMode()
        {
            _launchMode = "mods";
            try
            {
                string path = Path.Combine(_buildDir, "launch_mode.txt");
                if (File.Exists(path) && File.ReadAllText(path).Trim().Equals("vanilla", StringComparison.OrdinalIgnoreCase))
                    _launchMode = "vanilla";
            }
            catch { }
        }

        static string Tail(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Length <= 1200 ? text : text.Substring(text.Length - 1200);
        }

        int RunPython(string[] args, out string output) => RunPython(args, out output, null);

        int RunPython(string[] args, out string output, Action<string> onLine)
        {
            var sb = new StringBuilder();
            var psi = new ProcessStartInfo
            {
                FileName = _pythonExe,
                WorkingDirectory = _repo,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
            foreach (string a in args) psi.ArgumentList.Add(a);
            using (var p = Process.Start(psi))
            {
                if (p == null) { output = "python did not start"; return 1; }
                void Take(string line)
                {
                    if (line == null) return;
                    lock (sb) sb.AppendLine(line);
                    if (onLine != null) { try { onLine(line); } catch { } }
                }
                p.OutputDataReceived += (_, e) => Take(e.Data);
                p.ErrorDataReceived += (_, e) => Take(e.Data);
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                p.WaitForExit();
                lock (sb) output = sb.ToString();
                return p.ExitCode;
            }
        }

        // Discord's files beside the program (tools\online_files.py: nothing downloaded when
        // they are current; Epic Online Services' too before 0.5.0, issue #389). Play puts them back. Never stops the start.
        void EnsureOnlineFiles()
        {
            try
            {
                string script = Path.Combine(_repo, "tools", "online_files.py");
                if (string.IsNullOrEmpty(_pythonExe) || !File.Exists(script)) return;
                RunPython(new[] { script, GameFolder.BuildDir(_repo) }, out _);
            }
            catch { }
        }

        async Task LaunchGameNow()
        {
            try
            {
                if (!GameFolder.IsBuilt(_repo))
                {
                    UiLocale.Message("The game isn't built here yet.", "OpenSmash");
                    return;
                }
                SetLoad("STARTING THE GAME", -1);
                await Task.Run(EnsureOnlineFiles);
                // Same start as Play SSBU.bat: build\ssbu.exe dump\modules --status 30 --online
                string? pass = await AccountPassForGame();   // (v0.5.0: the lobby ticket, LauncherForm.Account.cs)
                // (0.6.2) PLAY HDR asks for netplay version 2 whatever the settings or the user's environment say: HDR's queue
                // (hdr1/2/3) is a version 2 one, and a version 3 game met nobody there (Discord 15/12, E5; tools/hdr_queue.py
                // protocol_enter writes online_protocol.txt for the game's own menu too)
                var env = _hdrLaunch && _privatePlay == null ? new Dictionary<string, string> { ["SSBU_NET_PROTOCOL"] = "2" } : _privatePlay;
                _gameProcess = GameFolder.StartGame(_repo, pass, env);
                AccountWatchGame(_gameProcess);
                _gameLaunched = true;
                if (_gameProcess != null)
                {
                    SetLoad("STARTING THE GAME", 0.05f);
                    for (int i = 0; i < 450 && !_gameProcess.HasExited; i++)
                    {
                        if (FindVisibleGameWindow() != IntPtr.Zero)
                        {
                            SetLoad("STARTING THE GAME", 1);
                            _gameReady = true;
                            break;
                        }
                        SetLoad("STARTING THE GAME", Math.Min(0.92f, 0.08f + i / 450f));
                        await Task.Delay(100);
                    }
                }
            }
            catch (Exception ex)
            {
                UiLocale.Message(UiLocale.Text("Could not start the game.\n\n") + ex.Message
                    + (OpenSmash.Core.SmartAppControl.Blocked(ex) ? "\n\n" + UiLocale.Text(OpenSmash.Core.SmartAppControl.Advice) : ""), "OpenSmash-Ultimate");
            }
            finally
            {
                ClearLoad();
            }
        }

        static void DropEnvPrefix(ProcessStartInfo psi, string prefix)
        {
            var drop = new List<string>();
            foreach (System.Collections.DictionaryEntry e in psi.EnvironmentVariables)
            {
                string key = (string)e.Key;
                if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) drop.Add(key);
            }
            foreach (string key in drop) psi.EnvironmentVariables.Remove(key);
        }

        void BringGameToFront()
        {
            if (_gameProcess == null || _gameProcess.HasExited) return;

            try
            {
                IntPtr hwnd = FindGameWindow();
                if (hwnd != IntPtr.Zero)
                {
                    // Restore and raise once — never leave HWND_TOPMOST pinned.
                    ShowWindow(hwnd, 9); // SW_RESTORE
                    SetWindowPos(hwnd, new IntPtr(0), 0, 0, 0, 0, 0x0001 | 0x0002); // HWND_TOP, SWP_NOMOVE | SWP_NOSIZE
                    SetForegroundWindow(hwnd);
                    _gameReady = true;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(UiLocale.Interpolate($"Bring to front failed: {ex.Message}"));
            }
        }

        IntPtr FindGameWindow() => FindGameWindow(false);

        IntPtr FindVisibleGameWindow() => FindGameWindow(true);

        IntPtr FindGameWindow(bool visibleOnly)
        {
            if (_gameProcess == null) return IntPtr.Zero;
            var finder = new WindowFinder { TargetProcessId = _gameProcess.Id, VisibleOnly = visibleOnly };
            EnumWindows(finder.Callback, IntPtr.Zero);
            return finder.FoundHandle;
        }

        // Helper class for EnumWindows callback
        class WindowFinder
        {
            public int TargetProcessId;
            public bool VisibleOnly;
            public IntPtr FoundHandle = IntPtr.Zero;

            public bool Callback(IntPtr hWnd, IntPtr lParam)
            {
                GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid == (uint)TargetProcessId && (!VisibleOnly || IsWindowVisible(hWnd)))
                {
                    FoundHandle = hWnd;
                    return false;
                }
                return true;
            }
        }

        // P/Invoke for window management
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool IsWindowVisible(IntPtr hWnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr hWnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
        // ---------------------------------------------------------------------------
        // Fade-in animation
        async Task FadeIn()
        {
            Opacity = 0;
            for (int i = 1; i <= 12; i++)
            {
                Opacity = i / 12.0;
                await Task.Delay(12);
            }
            Opacity = 1;
        }

        // ---------------------------------------------------------------------------
        // WebView2 Marketplace (MOSAIC-style)
        // ---------------------------------------------------------------------------
        // WebView2 marketplace: host side of the JS bridge
        // ---------------------------------------------------------------------------
        readonly HashSet<string> _marketplaceInstalling = new();

        // Downloads get their own client with a long timeout (ProjectSetup's, which the first start uses too).
        static HttpClient _downloadClient => ProjectSetup.DownloadClient;

        async Task InitializeMarketplaceWebView()
        {
            if (_marketplaceInitialized || _marketplaceWebView != null) return;

            var view = new WebView2
            {
                Dock = DockStyle.None,   // the form positions it manually in PaintModsBrowser
                BackColor = C_BG,
                DefaultBackgroundColor = Color.Transparent,
                Visible = false,
            };
            Controls.Add(view);

            try
            {
                // A stable profile keeps the HTTP cache (thumbnails, CDN assets) across
                // launches; the old throwaway temp profile re-downloaded everything.
                string userDataFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "OpenSmash", "WebView2");
                Directory.CreateDirectory(userDataFolder);

                var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
                await view.EnsureCoreWebView2Async(env);

                var core = view.CoreWebView2;
                core.Settings.AreDefaultContextMenusEnabled = false;
#if DEBUG
                core.Settings.AreDevToolsEnabled = true;
#else
                core.Settings.AreDevToolsEnabled = false;
#endif
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.AreHostObjectsAllowed = false;
                core.Settings.IsZoomControlEnabled = false;

                // The pane only ever shows the injected marketplace page; anything that
                // tries to navigate away opens in the user's real browser instead.
                core.NavigationStarting += (_, args) =>
                {
                    if (args.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return;
                    if (args.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return;
                    args.Cancel = true;
                    OpenExternal(args.Uri);
                };

                core.WebMessageReceived += OnMarketplaceMessage;

                _marketplaceWebView = view;
                _marketplaceInitialized = true;
                _marketplaceError = "";

                core.NavigateToString(GetMarketplaceHtml());
            }
            catch (Exception ex)
            {
                _marketplaceError = UiLocale.Text("Mod browser unavailable: ") + ex.Message +
                                    UiLocale.Text("\nInstall the Microsoft Edge WebView2 Runtime, then restart OpenSmash.");
                try { Controls.Remove(view); view.Dispose(); } catch { }
                _marketplaceWebView = null;
            }

            Invalidate();
        }

        void OnMarketplaceMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            try
            {
                using var doc = JsonDocument.Parse(e.WebMessageAsJson);
                var root = doc.RootElement;

                string type = GetString(root, "type");
                string modId = GetString(root, "modId");
                string name = GetString(root, "name");
                string url = GetString(root, "url");

                switch (type)
                {
                    case "ready":
                        _ = PushInstalledState();
                        break;
                    case "install":
                        if (!string.IsNullOrEmpty(modId))
                        {
                            // The detail view resolves the exact file the user clicked, so
                            // pass it through. Anything that isn't a GameBanana URL is
                            // ignored and the file is looked up server-side instead.
                            _ = InstallMarketplaceMod(
                                modId,
                                GetString(root, "model"),
                                name,
                                GetString(root, "url"),
                                GetString(root, "fileName"),
                                GetString(root, "fileId"));
                        }
                        break;
                    case "remove":
                        if (!string.IsNullOrEmpty(modId)) _ = RemoveMarketplaceMod(modId, name);
                        break;
                    case "install_component":
                        // Requirements that are not mods (Skyline, ARCropolis) are
                        // installed by the host from their own release feeds.
                        _ = InstallComponentAsync(GetString(root, "component"));
                        break;
                    case "install_plugin":
                        // Skyline plugins are GitHub releases containing .nro files.
                        _ = InstallPluginAsync(GetString(root, "name"), GetString(root, "url"));
                        break;
                    case "open_external":
                        OpenExternal(url);
                        break;
                    case "detail":
                        // The page shows a mod's details; it has its own back link to
                        // the grid, so the host's back link is hidden while it is open.
                        bool detailOpen = root.TryGetProperty("open", out var openElement) &&
                                          openElement.ValueKind == JsonValueKind.True;
                        if (_marketplaceDetail != detailOpen)
                        {
                            _marketplaceDetail = detailOpen;
                            Invalidate();
                        }
                        break;
                    case "escape":
                        // The page owns the keyboard while focused, so it asks the host
                        // to return to the previous screen when the user presses Esc.
                        GoBack();
                        break;
                }
            }
            catch
            {
                // A malformed message from the page must never take the launcher down.
            }
        }

        // Hands a URL to the user's browser, but only a plain http(s) one: the page and
        // the mods it shows are not trusted to start programs or open local files.
        static bool OpenExternal(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return false;
            try
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                return true;
            }
            catch { return false; }
        }

        static string GetString(JsonElement root, string property)
        {
            if (!root.TryGetProperty(property, out var value)) return "";
            return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ToString();
        }

        // ---------------------------------------------------------------------------
        // Install / remove
        // ---------------------------------------------------------------------------
        async Task InstallMarketplaceMod(string modId, string model, string name, string url, string fileName, string fileId)
        {
            if (string.IsNullOrWhiteSpace(name)) name = "mod " + modId;

            if (!_marketplaceInstalling.Add(modId))
            {
                await SendStatus(modId, "downloading", UiLocale.Text("Already installing ") + name + "…", 0);
                return;
            }

            try
            {
                await SendStatus(modId, "downloading", UiLocale.Text("Installing ") + name, 0);
                string why = "";
                await Task.Run(() =>
                {
                    try
                    {
                        var args = string.IsNullOrEmpty(fileId) ? new[] { "install", modId } : new[] { "install", modId, fileId };
                        OsMods(args, line =>
                        {
                            if (!line.StartsWith("LOG ")) return;
                            string msg = line.Substring(4).Trim();
                            var pct = Regex.Match(msg, @"^percent (\d+)$");
                            if (pct.Success && int.TryParse(pct.Groups[1].Value, out int n))
                                _ = SendStatus(modId, n >= 100 ? "installing" : "downloading", UiLocale.Text("Installing ") + name, Math.Clamp(n, 0, 100));
                            else if (msg.Length > 0 && msg.Length < 180)
                                _ = SendStatus(modId, "installing", msg, 92);
                        });
                    }
                    catch (Exception ex) { why = ex.Message; }
                });
                if (why.Length > 0)
                {
                    await SendStatus(modId, "error", why, 0);
                    return;
                }
                await PushInstalledState();
                await SendStatus(modId, "done", name + " installed and turned on.", 100);
            }
            catch (Exception ex)
            {
                await SendStatus(modId, "error", UiLocale.Text("Install failed: ") + ex.Message, 0);
            }
            finally
            {
                _marketplaceInstalling.Remove(modId);
            }
        }

        // Skyline / ARCropolis cannot be installed as normal mod folders, so the
        // marketplace asks for them by component name instead.
        async Task InstallComponentAsync(string component)
        {
            component = (component ?? "").Trim().ToLowerInvariant();
            if (component != "skyline" && component != "arcropolis") return;

            string id = "component:" + component;
            if (!_marketplaceInstalling.Add(id)) return;

            string name = component == "arcropolis" ? "ARCropolis" : "Skyline";
            var pin = Pinned(component);
            string target = component == "arcropolis"
                ? Path.Combine(_repo, "sd", "ultimate", "arcropolis")
                : _skylineDir;

            try
            {
                await SendStatus(id, "downloading", $"Downloading {name} {pin.Version}…", 10);
                Directory.CreateDirectory(target);
                await DownloadPinnedAndExtract(pin, target);
                ImportPlugins(target);

                await SendStatus(id, "done", name + " installed.", 100);
                await PushInstalledState();
                Invalidate();
            }
            catch (Exception ex)
            {
                await SendStatus(id, "error", name + " install failed: " + ex.Message, 0);
            }
            finally
            {
                _marketplaceInstalling.Remove(id);
            }
        }

        // Skyline plugins (NRO Hook, Smashline, paramconfig...) ship as GitHub
        // releases with .nro files; they live in the layered-fs plugin folder.
        async Task InstallPluginAsync(string name, string url)
        {
            name = string.IsNullOrWhiteSpace(name) ? "Plugin" : name.Trim();
            string id = "plugin:" + name;
            if (!_marketplaceInstalling.Add(id)) return;

            string temp = Path.Combine(Path.GetTempPath(), "OpenSmash_plugin_" + Guid.NewGuid().ToString("N")[..8]);

            try
            {
                await SendStatus(id, "downloading", UiLocale.Text("Fetching ") + name + "…", 0);

                // Only the plugins pinned in PinnedDownloads are downloaded; the page's
                // URL only tells which one it means. Anything else opens in the user's
                // browser for them to judge.
                var match = Regex.Match(url ?? "", @"^https?://(?:www\.)?github\.com/([^/?#]+)/([^/?#]+)", RegexOptions.IgnoreCase);
                string repo = match.Success ? match.Groups[1].Value + "/" + match.Groups[2].Value.TrimEnd('/') : "";
                if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) repo = repo[..^4];

                if (RuntimeProvidedPluginRepos.Any(r => r.Equals(repo, StringComparison.OrdinalIgnoreCase)))
                {
                    await SendStatus(id, "done", name + UiLocale.Text(" is built into OpenSmash; nothing to install."), 100);
                    return;
                }

                var pin = repo.Length > 0 ? PinnedForRepo(repo) : null;
                if (pin == null || pin.Key == "skyline" || pin.Key == "arcropolis")
                {
                    OpenExternal(url);
                    await SendStatus(id, "error", name + UiLocale.Text(" is not one of the plugins OpenSmash installs; opened its page."), 0);
                    return;
                }

                await SendStatus(id, "downloading", $"Downloading {pin.Name} {pin.Version}…", 15);
                Directory.CreateDirectory(temp);
                await DownloadPinnedAndExtract(pin, temp);

                ImportPlugins(temp);
                if (!File.Exists(Path.Combine(_pluginsDir, Path.GetFileName(new Uri(pin.Url).AbsolutePath))))
                {
                    await SendStatus(id, "error", name + " has no plugin files.", 0);
                    return;
                }

                await SendStatus(id, "done", name + " installed.", 100);
                await PushInstalledState();
                Invalidate();
            }
            catch (Exception ex)
            {
                await SendStatus(id, "error", name + " install failed: " + ex.Message, 0);
            }
            finally
            {
                _marketplaceInstalling.Remove(id);
                try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { }
            }
        }

        async Task RemoveMarketplaceMod(string modId, string name)
        {
            try
            {
                await Task.Run(() => OsMods(new[] { "remove-id", modId }));
                UpdateMods();
                await PushInstalledState();
                await SendStatus(modId, "done", (string.IsNullOrEmpty(name) ? "Mod" : name) + " removed.", 0);
            }
            catch (Exception ex)
            {
                await SendStatus(modId, "error", UiLocale.Text("Remove failed: ") + ex.Message, 0);
            }
        }

        // ---------------------------------------------------------------------------
        // GameBanana file resolution + download
        // ---------------------------------------------------------------------------
        static bool IsGameBananaUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return false;

            string host = uri.Host;
            return host.Equals("gamebanana.com", StringComparison.OrdinalIgnoreCase) ||
                   host.EndsWith(".gamebanana.com", StringComparison.OrdinalIgnoreCase);
        }

        static string NormalizeModel(string model)
        {
            if (string.IsNullOrWhiteSpace(model)) return "Mod";
            foreach (char c in model)
                if (!char.IsLetter(c)) return "Mod";
            return model;
        }

        async Task<(string Url, string FileName)?> ResolveModFile(string modId, string model)
        {
            string route = NormalizeModel(model);
            string json = await _httpClient.GetStringAsync($"https://gamebanana.com/apiv12/{route}/{modId}/ProfilePage");

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("_aFiles", out var files) || files.ValueKind != JsonValueKind.Array)
                return null;

            bool found = false;
            (string Url, string FileName, long Added) best = ("", "", long.MinValue);

            foreach (var file in files.EnumerateArray())
            {
                // Archived files are superseded by a newer upload.
                if (file.TryGetProperty("_bIsArchived", out var archived) && archived.ValueKind == JsonValueKind.True)
                    continue;

                string url = GetString(file, "_sDownloadUrl");
                if (string.IsNullOrEmpty(url)) continue;

                long added = 0;
                if (file.TryGetProperty("_tsDateAdded", out var ts) && ts.TryGetInt64(out long parsed)) added = parsed;

                if (!found || added >= best.Added)
                {
                    best = (url, GetString(file, "_sFile"), added);
                    found = true;
                }
            }

            return found ? (best.Url, best.FileName) : null;
        }

        async Task DownloadWithProgressAsync(string url, string destination, Func<int, Task> onProgress)
        {
            await ProjectSetup.DownloadAsync(url, destination, async (received, total) =>
            {
                if (total > 0) await onProgress((int)(received * 100 / total));
            });
            await onProgress(100);
        }

        // ---------------------------------------------------------------------------
        // Archive extraction
        // ---------------------------------------------------------------------------
        async Task ExtractArchiveAsync(string archive, string destination)
        {
            string extension = Path.GetExtension(archive).ToLowerInvariant();

            if (extension == ".zip")
            {
                System.IO.Compression.ZipFile.ExtractToDirectory(archive, destination, true);
                return;
            }

            // GameBanana mods are frequently .7z or .rar, which ZipFile cannot read.
            string? sevenZip = FindSevenZip();
            if (sevenZip != null)
            {
                await RunToolAsync(sevenZip, $"x -y -o\"{destination}\" \"{archive}\"");
                return;
            }

            // bsdtar ships with Windows 10 1803+ and reads 7z/rar/tar natively.
            await RunToolAsync("tar.exe", $"-xf \"{archive}\" -C \"{destination}\"");
        }

        static string? FindSevenZip()
        {
            var candidates = new List<string>
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip", "7z.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "7-Zip", "7z.exe"),
            };

            foreach (string candidate in candidates)
                if (File.Exists(candidate)) return candidate;

            // Fall back to PATH lookup via the Windows shell.
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "where.exe",
                    Arguments = "7z.exe",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var process = Process.Start(psi);
                if (process != null)
                {
                    string output = process.StandardOutput.ReadToEnd().Trim();
                    process.WaitForExit(3000);
                    string first = output.Split('\n').FirstOrDefault()?.Trim() ?? "";
                    if (first.Length > 0 && File.Exists(first)) return first;
                }
            }
            catch { }

            return null;
        }

        static async Task RunToolAsync(string fileName, string arguments)
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException(UiLocale.Interpolate($"Could not start {fileName}."));

            string stderr = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();

            if (process.ExitCode != 0)
                throw new InvalidOperationException(
                    $"{Path.GetFileName(fileName)} failed (exit {process.ExitCode}): {stderr.Trim()}");
        }

        // Smart installer: scan an extracted archive and route files based on their
        // structure instead of blindly copying everything into one mod folder.
        // Returns the primary mod folder that received files (for marker writing),
        // or null when only plugins/configs were installed.
        string SmartInstallExtracted(string extracted, string modId, string name, string archiveName)
        {
            Directory.CreateDirectory(_modsDir);
            Directory.CreateDirectory(_pluginsDir);
            Directory.CreateDirectory(_skylineDir);

            var allFiles = Directory.GetFiles(extracted, "*", SearchOption.AllDirectories);
            bool hasModsTree = allFiles.Any(f => ContainsSegment(f, extracted, "ultimate", "mods"));
            bool hasPlugins = allFiles.Any(f => f.EndsWith(".nro", StringComparison.OrdinalIgnoreCase));
            bool hasAtmospherePlugins = allFiles.Any(f => ContainsSegment(f, extracted, "skyline", "plugins"));

            string primaryTarget = null;

            // 1. Structured mods: ultimate/mods/<modname>/... -> sd:/ultimate/mods/<modname>/
            if (hasModsTree)
            {
                foreach (string file in allFiles)
                {
                    string rel = Path.GetRelativePath(extracted, file);
                    string[] parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    // find "ultimate/mods" segment pair
                    int idx = -1;
                    for (int i = 0; i + 1 < parts.Length; i++)
                    {
                        if (parts[i].Equals("ultimate", StringComparison.OrdinalIgnoreCase) &&
                            parts[i + 1].Equals("mods", StringComparison.OrdinalIgnoreCase))
                        { idx = i + 2; break; }
                    }
                    if (idx < 0 || idx >= parts.Length) continue;
                    // tail = modname\...
                    string tail = string.Join(Path.DirectorySeparatorChar.ToString(), parts, idx, parts.Length - idx);
                    if (string.IsNullOrWhiteSpace(tail)) continue;
                    string dest = Path.Combine(_modsDir, tail);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Copy(file, dest, true);
                    string modFolder = Path.Combine(_modsDir, parts[idx]);
                    if (primaryTarget == null) primaryTarget = modFolder;
                }
            }

            // 2. Plugins: *.nro -> plugin dir. Prefer atmosphere/.../plugins/*.nro name.
            if (hasPlugins)
            {
                foreach (string file in allFiles.Where(f => f.EndsWith(".nro", StringComparison.OrdinalIgnoreCase)))
                {
                    string dest = Path.Combine(_pluginsDir, Path.GetFileName(file));
                    File.Copy(file, dest, true);
                }
            }

            // 3. Config files -> skyline dir (and atmosphere plugin dir if present)
            foreach (string file in allFiles)
            {
                string fn = Path.GetFileName(file);
                if (fn.Equals("config.ini", StringComparison.OrdinalIgnoreCase) ||
                    fn.Equals("config.json", StringComparison.OrdinalIgnoreCase))
                {
                    string dest = Path.Combine(_skylineDir, fn);
                    Directory.CreateDirectory(_skylineDir);
                    File.Copy(file, dest, true);
                }
            }

            // 4. Fallback: simple mod (no mods tree, no plugins) -> copy whole content root
            //    into a single mod folder, preserving previous behaviour.
            if (!hasModsTree && !hasPlugins)
            {
                string contentRoot = FindContentRoot(extracted);
                bool unwrapped = !string.Equals(contentRoot, extracted, StringComparison.OrdinalIgnoreCase);
                string folderName = unwrapped
                    ? SafeFolderName(Path.GetFileName(contentRoot), modId)
                    : SafeFolderName(name, modId);
                string target = Path.Combine(_modsDir, folderName);
                Directory.CreateDirectory(_modsDir);
                if (Directory.Exists(target)) Directory.Delete(target, true);
                Directory.CreateDirectory(target);
                CopyDirectory(contentRoot, target);
                primaryTarget = target;
            }

            return primaryTarget;
        }

        static bool ContainsSegment(string file, string extracted, params string[] segments)
        {
            string rel = Path.GetRelativePath(extracted, file);
            string[] parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            for (int i = 0; i + segments.Length <= parts.Length; i++)
            {
                bool ok = true;
                for (int j = 0; j < segments.Length; j++)
                {
                    if (!parts[i + j].Equals(segments[j], StringComparison.OrdinalIgnoreCase)) { ok = false; break; }
                }
                if (ok) return true;
            }
            return false;
        }

        static string FindContentRoot(string extracted)
        {
            try
            {
                var entries = Directory.GetFileSystemEntries(extracted);
                if (entries.Length == 1 && Directory.Exists(entries[0])) return entries[0];
            }
            catch { }
            return extracted;
        }

        static string SafeFileName(string suggested, string url)
        {
            string name = string.IsNullOrWhiteSpace(suggested)
                ? Path.GetFileName(new Uri(url).AbsolutePath)
                : suggested;

            name = Path.GetFileName(name);
            foreach (char invalid in Path.GetInvalidFileNameChars())
                name = name.Replace(invalid, '_');

            return string.IsNullOrWhiteSpace(name) ? "mod_download.zip" : name;
        }

        static string SafeFolderName(string name, string modId)
        {
            var builder = new StringBuilder();
            foreach (char c in name.Trim())
            {
                if (Path.GetInvalidFileNameChars().Contains(c)) builder.Append('_');
                else builder.Append(c);
            }

            string cleaned = builder.ToString().Trim().TrimEnd('.');
            if (cleaned.Length > 64) cleaned = cleaned[..64].Trim();
            return cleaned.Length == 0 ? "mod_" + modId : cleaned;
        }

        // ---------------------------------------------------------------------------
        // Installed-state sync (persisted as a marker file inside each mod folder)
        // ---------------------------------------------------------------------------
        const string ModMarkerName = ".opensmash.json";

        string? FindInstalledModFolder(string modId)
        {
            if (!Directory.Exists(_modsDir)) return null;

            foreach (string directory in Directory.GetDirectories(_modsDir))
            {
                string marker = Path.Combine(directory, ModMarkerName);
                if (!File.Exists(marker)) continue;

                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(marker));
                    if (GetString(doc.RootElement, "gamebananaId") == modId) return directory;
                }
                catch { }
            }

            // Folders created by the older installer build.
            string legacy = Path.Combine(_modsDir, "mod_" + modId);
            return Directory.Exists(legacy) ? legacy : null;
        }

        List<string> GetInstalledModIds()
        {
            var ids = new List<string>();
            foreach (var m in _mods)
                if (!string.IsNullOrEmpty(m.GamebananaId)) ids.Add(m.GamebananaId);
            return ids;
        }

        async Task PushInstalledState()
        {
            // Read status before publishing installed IDs, including after a local import.
            await RefreshMods();
            var core = _marketplaceWebView?.CoreWebView2;
            if (core == null) return;

            string installed = JsonSerializer.Serialize(GetInstalledModIds());
            string inventory = JsonSerializer.Serialize(new
            {
                moddingReady = ModdingInstalled,
                plugins = PluginFileNames().Append("libparam_config").Distinct().ToArray(),
                mods = Directory.Exists(_modsDir)
                    ? Directory.GetDirectories(_modsDir).Select(Path.GetFileName).ToArray()
                    : Array.Empty<string>(),
                loaders = new
                {
                    skyline = _built || File.Exists(Path.Combine(_repo, "build", "ssbu.exe")),
                    arcropolis = File.Exists(Path.Combine(_pluginsDir, "libarcropolis.nro"))
                }
            });

            try
            {
                await core.ExecuteScriptAsync(
                    ThemeScript() + $"window.__osm && (window.__osm.setInstalled({installed}), window.__osm.setInventory({inventory}));");
            }
            catch { }
        }

        async Task SendStatus(string modId, string state, string message, double percent)
        {
            // Download progress arrives on the python reader's thread. WebView2 only
            // accepts script from the window thread, so those updates were dropped
            // and the bar stayed at 0.
            if (InvokeRequired)
            {
                var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    BeginInvoke(new Action(() => _ = FinishStatus(modId, state, message, percent, done)));
                }
                catch (InvalidOperationException)
                {
                    return;
                }
                try { await done.Task; } catch { }
                return;
            }
            await FinishStatus(modId, state, message, percent, null);
        }

        async Task FinishStatus(string modId, string state, string message, double percent, TaskCompletionSource<bool> done)
        {
            try
            {
                var core = _marketplaceWebView?.CoreWebView2;
                if (core != null)
                {
                    string payload = JsonSerializer.Serialize(new { modId, state, message, percent });
                    await core.ExecuteScriptAsync($"window.__osm && window.__osm.status({payload});");
                }
                done?.TrySetResult(true);
            }
            catch
            {
                done?.TrySetResult(true);
            }
        }

        // ---------------------------------------------------------------------------
        // The marketplace UI ships as MarketplaceHtml.html (embedded resource) so the
        // markup and JavaScript stay plain UTF-8 instead of an escaped C# string.
        static string GetMarketplaceHtml()
        {
            var assembly = System.Reflection.Assembly.GetExecutingAssembly();
            using var stream = assembly.GetManifestResourceStream("MarketplaceHtml.html");

            if (stream == null)
            {
                const string fallback = "<html><body style='font-family:Segoe UI;background:#08090b;color:#f2f3f5;padding:40px'>" +
                                        "<h2>Marketplace UI missing</h2>" +
                                        "<p>The embedded resource <code>MarketplaceHtml.html</code> was not found in this build.</p>" +
                                        "</body></html>";
                return fallback;
            }

            using var reader = new StreamReader(stream, Encoding.UTF8);
            string html = reader.ReadToEnd();
            using var scriptStream = assembly.GetManifestResourceStream("UiLocale.Web.js")!;
            using var scriptReader = new StreamReader(scriptStream, Encoding.UTF8);
            return html.Replace("<head>", "<head><script>" + UiLocale.WebScript + scriptReader.ReadToEnd() + "</script>");
        }
    }

    // ---------------------------------------------------------------------------
    // Helpers
    // P/Invoke delegate for EnumWindows
        delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        class Hit { public string Id; public float X, Y, W, H; }

    class ModInfo
    {
        public string Name;
        public string Title;
        public long Size;
        public int Files;
        public bool Plugin;
        public bool Enabled = true;
        public string GamebananaId;
        public string Group;
        public string Part;
        public string GroupTitle;
        public string Author = "";
        public string Category = "";
        public string About = "";
        public string Online = "";
        public bool NewSlots;
        public string Code = "";
        public bool Pick;
        public string Variant = "";
        public int Added, Merged, Skipped, KeptShared;
    }

    class ModLine
    {
        public bool Header;
        public bool Child;
        public bool Open;
        public bool Pick;
        public bool Enabled;
        public bool Mixed;
        public string Title;
        public string Sub;
        public int Files;
        public string Thumb;
        public string GroupKey = "";
        public string[] Names = Array.Empty<string>();
        public string[] Variants = Array.Empty<string>();
        public int Active;
        public string Meta = "";
        public string About = "";
        public string Online = "";
        public bool NewSlots;
        public string Code = "";
        public int Added, Merged, Skipped, KeptShared;
        public int RowH = 40;
        public string Find = "";   // (what the Mods page's search looks in: its names, category and author, a group's parts too)
        /// <summary>(2026-12-20) only what needs the player's attention is a chip in the list: online trouble, an unbuilt plugin,
        /// files not loaded. ONLINE SAFE, new slots, file and patch counts are left out.</summary>
        public bool HasChips => Online is "unsafe" or "same" or "caution" || Code == "waiting" || Skipped > 0;
    }

    class SettingTab
    {
        public string Name;
        public string[] SettingKeys;
        public string? Group;   // (tabs with the same Group share one pill on the strip; null: the tab is its own)
        public string? Label;   // (its name in its group's row, when that differs from Name)
        public bool Side;       // (at the right of the strip, apart from the everyday tabs: Manage install)
    }

    class Setting
    {
        public string Key;
        public string Label;
        public string[] Values = Array.Empty<string>();
        public string[] Labels;
        public bool Text;
        public bool Slider;
        public bool Check;   // (a checkbox: Values "off" / "on", a click or Enter flips it)
        public bool Switch => !Text && !Slider && !Check && !Button && Values.Length == 2 && Labels is { Length: 2 } l && l[0] == "On" && l[1] == "Off";   // (an On / Off row: a switch, flipped by a click)
        public bool Button;  // (a button: its one label, clicked - Remap controller, controllers.ini)
        public bool IsResolution = false; // when true, value is "WxH" from Values
    }

    class ResolutionSetting
    {
        public string Key = "resolution";
        public string Label = "Resolution";
        public string[] Values = new[]
        {
            "1920x1080", "2560x1440", "3840x2160",
            "1280x720", "1600x900", "2048x1152", "2880x1620"
        };
    }

    class EmulatorInfo
    {
        public string Name;
        public string Path;
        public string SdPath;
        public int ModCount = 0;
        public int PluginCount = 0;
    }
}


