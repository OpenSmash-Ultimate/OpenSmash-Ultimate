// SPDX-License-Identifier: GPL-3.0-or-later
// The RANKED · SSBU ARENA panel of the Play page (drawn by LauncherForm.PlayMenu.cs PaintRankedHero) (docs/ARENA.md): SSBU Arena, the ranked 1v1 game of the same account, installed,
// updated and started from here through OpenSmash.Core.Arena.ArenaHandoff (SSBU-Arena.exe without its window). The card shows
// every state of the hand-off: Windows only, not installed, installing (progress, Cancel), not finished, update available or
// needed, ready, starting (progress, Cancel), running, an error with the button that fixes it.
// While SSBU Arena's game runs this launcher stays hidden but running: it renews the game's lobby ticket (a ticket of its own,
// never the OpenSmash game's) and comes back when the game closes. The two games never run together, and OpenSmash does not
// update itself meanwhile. The Settings > SSBU Arena tab is LauncherForm.ArenaSettings.cs.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using OpenSmash.Core;
using OpenSmash.Core.Arena;

namespace OpenSmash.Launcher
{
    public partial class LauncherForm
    {
        ArenaHandoff? _arena;
        ArenaState _arenaState = new ArenaState();   // (what the card and the tab show: the hand-off's last state)
        DateTime _arenaLookedAt = DateTime.MinValue;
        bool _arenaHidden;          // this window hidden while SSBU Arena's game runs
        bool _arenaLastOffline;     // the last PLAY (RETRY plays the same way)
        string _arenaNote = "";     // one line under the card's buttons: what the last action did

        /// <summary>a PLAY of SSBU Arena runs (from Starting until its process ended): OpenSmash's own Play waits</summary>
        bool ArenaPlayBusy => _arena?.PlayBusy == true || _arenaState.Kind is ArenaStateKind.Starting or ArenaStateKind.Playing;

        /// <summary>OpenSmash's game runs (or is starting): SSBU Arena's PLAY waits</summary>
        bool OpenSmashGameRunning => (_gameProcess != null && !_gameProcess.HasExited) || YuzuGameRunning() || _waitingForGame || _startingPlay;

        void ArenaInit()
        {
            if (!CompetitiveOn || _arena != null) return;
            // (OPENSMASH_ARENA_INSTALL_PATH_FILE: another install_path.txt than %LOCALAPPDATA%\SSBU Arena's - a test install;
            // SSBU_INSTALL_PATH_FILE=0 in the same environment keeps SSBU Arena from writing this PC's)
            string? pathFile = Environment.GetEnvironmentVariable("OPENSMASH_ARENA_INSTALL_PATH_FILE");
            var options = new ArenaOptions { InstallPathFile = string.IsNullOrWhiteSpace(pathFile) ? null : pathFile.Trim() };
            _arena = new ArenaHandoff(_repo, options) { Log = s => Updater.Log(_repo, s) };   // (made on the UI thread: its events come back here)
            _arena.StateChanged += (_, s) => ArenaShow(s);
            _ = ArenaLook(force: true);
        }

        /// <summary>the install looked at again (--os-status, about a second: at most every 30 s unless forced)</summary>
        async Task ArenaLook(bool force = false)
        {
            if (_arena == null || _arena.Busy) return;
            if (!force && DateTime.UtcNow - _arenaLookedAt < TimeSpan.FromSeconds(30)) return;
            _arenaLookedAt = DateTime.UtcNow;
            try { await _arena.RefreshAsync(); }
            catch (Exception e) { Updater.Log(_repo, "SSBU Arena: look failed: " + e.Message); }
        }

        void ArenaShow(ArenaState s)
        {
            var before = _arenaState;
            _arenaState = s;
            ArenaLifecycle(s);
            ArenaTabUpdate(before, s);   // (LauncherForm.ArenaSettings.cs)
            // (a cancelled install or update says nothing: the card's own line says it goes on where it stopped)
            if (before.Kind == ArenaStateKind.Installing && s.Kind != ArenaStateKind.Installing && s.Kind != ArenaStateKind.Error)
                _arenaNote = s.Cancelled ? "" : ArenaResultNote(before.Operation, s.Result);
            if (_view is "play" or "settings") Invalidate();
        }

        // ---- the launcher's life while SSBU Arena's game runs

        /// <summary>hidden while the game runs (still running: the ticket is renewed from here), back when it closes</summary>
        void ArenaLifecycle(ArenaState s)
        {
            bool game = s.Kind == ArenaStateKind.Playing && s.Play?.Exited != true;
            if (game && !_arenaHidden)
            {
                _arenaHidden = true;
                CommitEdit();
                CloseDropdown();
                Updater.Log(_repo, "SSBU Arena: the game runs: OpenSmash hidden until it closes");
                Hide();
                ShowInTaskbar = false;
            }
            else if (!game && _arenaHidden)
            {
                _arenaHidden = false;
                Updater.Log(_repo, "SSBU Arena: the game closed: OpenSmash back");
                ShowInTaskbar = true;
                Show();
                if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                Activate();
                if (_view != "play" && _view != "settings") GoView("play");
            }
        }

        /// <summary>the window closes: a PLAY still starting is stopped (a running setup goes on: the next launcher takes it over)</summary>
        void ArenaClosing()
        {
            if (_arena == null) return;
            if (_arenaState.Kind == ArenaStateKind.Starting) _arena.Cancel();
            _arena.Dispose();
        }

        // ---- the buttons

        IArenaAccount ArenaAccountNow() => new ArenaAccount(_account);

        bool ArenaCanPlay(out string why)
        {
            why = "";
            if (OpenSmashGameRunning) { why = "Close OpenSmash's game to play SSBU Arena."; return false; }
            if (Busy) { why = "OpenSmash is busy: wait for it to finish."; return false; }
            return true;
        }

        /// <summary>OpenSmash's game (build\ssbu.exe of this folder) started by an earlier launcher: Play Vanilla and Host close
        /// the launcher, so the next one has no _gameProcess for it. Read when PLAY is pressed (not at every paint).</summary>
        bool OpenSmashGameRunningElsewhere()
        {
            if (!OperatingSystem.IsWindows()) return false;
            string exe = Path.GetFullPath(Path.Combine(_repo, "build", "ssbu.exe"));
            foreach (var p in System.Diagnostics.Process.GetProcessesByName("ssbu"))
            {
                try { if (string.Equals(p.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase)) return true; }
                catch { }
                finally { p.Dispose(); }
            }
            return false;
        }

        /// <summary>SSBU Arena's game runs: the last status (read every 30 s at most) or, read now, a game process under its
        /// install folder (started by SSBU Arena's own launcher since the last status). For OpenSmash's Play and Host / Join.</summary>
        bool ArenaGameRunningNow()
        {
            if (_arenaState.GameRunning) return true;
            string dir = _arenaState.InstallDir;
            if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(dir)) return false;
            string under = Path.GetFullPath(dir).TrimEnd('\\') + "\\";
            foreach (var n in new[] { "ssbu_native", "ssbu_native_rb", "ssbu_ui_native" })
                foreach (var p in System.Diagnostics.Process.GetProcessesByName(n))
                {
                    try { if (p.MainModule?.FileName is string f && f.StartsWith(under, StringComparison.OrdinalIgnoreCase)) return true; }
                    catch { }
                    finally { p.Dispose(); }
                }
            return false;
        }

        void ArenaPlay(bool offline, bool originalMenu = false)
        {
            if (_arena == null) return;
            if (!ArenaCanPlay(out string why)) { _arenaNote = why; Invalidate(); return; }
            if (OpenSmashGameRunningElsewhere()) { _arenaNote = "Close OpenSmash's game to play SSBU Arena."; Invalidate(); return; }
            _arenaLastOffline = offline;
            _arenaNote = "";
            HdrRestoreNormalWorkspace();   // (Ranked is always vanilla: nothing of HDR's workspace left on - LauncherForm.Hdr.cs)
            SetLastMode("arena");
            var o = new ArenaPlayOptions
            {
                Offline = offline, AllowOriginalMenu = originalMenu,
                // (OpenSmash's "Send crash reports" is the same row as SSBU Arena's: off here, nothing is uploaded)
                UploadCrash = !FileSaysOff(Path.Combine(_repo, "config", "crash_reports.txt")),
            };
            _ = ArenaRun(async () =>
            {
                await ArenaFixedBeforePlay();
                return await _arena.PlayAsync(ArenaAccountNow(), o);
            });
        }

        /// <summary>(0.6.0) before a start: SSBU Arena's input delay is auto (ArenaShared.Fixed). Its settings are read (about a
        /// second) only when not known yet or not auto; a fixed value saved before is written back to auto. A failure does not
        /// stop the start.</summary>
        async Task ArenaFixedBeforePlay()
        {
            try
            {
                var set = _arenaSettings;
                if (set != null && (set.NeedsUpdate || !set.Ok)) return;   // (0.2.80: no settings here)
                if (set != null && ArenaShared.Fixed.All(f => set[f.ArenaId] is not { } row || row.ValueText == f.Value)) return;
                await ArenaLoadSettings();   // (LauncherForm.ArenaSettings.cs: the shared rows and ArenaShared.Fixed written)
            }
            catch (Exception e) { Updater.Log(_repo, "SSBU Arena: settings before PLAY: " + e.Message); }
        }

        async Task ArenaRun(Func<Task<ArenaState>> run)
        {
            try { await run(); }
            catch (Exception e) { Updater.Log(_repo, "SSBU Arena: " + e); _arenaNote = e.Message; }
            Invalidate();
        }

        void ArenaStartInstall()
        {
            if (_arena == null) return;
            _arenaNote = "";
            _ = ArenaRun(() => _arena.InstallAsync());
        }

        void ArenaUpdate()
        {
            if (_arena == null) return;
            if (_arenaState.GameRunning || ArenaPlayBusy) { _arenaNote = "Close SSBU Arena's game first."; Invalidate(); return; }
            _arenaNote = "";
            _ = ArenaRun(() => _arena.UpdateAsync());
        }

        /// <summary>an action of SSBU Arena (repair, codecs...): when it was asked by a PLAY's error, PLAY again after it</summary>
        async Task ArenaFix(string action, bool thenPlay)
        {
            if (_arena == null) return;
            _arenaNote = "";
            var end = await _arena.RunActionAsync(action);
            Invalidate();
            if (thenPlay && end.Kind is ArenaStateKind.Ready or ArenaStateKind.UpdateAvailable && !end.UpdateRequired) ArenaPlay(_arenaLastOffline);
        }

        /// <summary>RETRY: the last operation again</summary>
        void ArenaRetry()
        {
            if (_arena == null) return;
            string op = _arenaState.Operation ?? "";
            if (op == "install") ArenaStartInstall();
            else if (op == "update") ArenaUpdate();
            else if (op == "play") ArenaPlay(_arenaLastOffline);
            else if (op.StartsWith("action:", StringComparison.Ordinal)) _ = ArenaFix(op.Substring(7), false);
            else if (op == "uninstall") ArenaRemoveAsk();
            else _ = ArenaLook(force: true);
        }

        void ArenaChooseFolder()
        {
            using var d = new FolderBrowserDialog { Description = UiLocale.Text("Where SSBU Arena is installed (about 4 GB)"), UseDescriptionForTitle = true, ShowNewFolderButton = true };
            if (d.ShowDialog(this) != DialogResult.OK || string.IsNullOrEmpty(d.SelectedPath) || _arena == null) return;
            string dir = d.SelectedPath;
            _ = ArenaRun(() => _arena.InstallAsync(dir));
        }

        void ArenaDetails()
        {
            var s = _arenaState;
            var lines = new List<string>();
            if (!string.IsNullOrEmpty(s.Message)) lines.Add(s.Message);   // (SSBU Arena's own sentence, in English)
            if (s.ErrorCode != null) lines.Add(UiLocale.Format("Code {0} ({1})", s.ErrorCode, s.ErrorName ?? ""));
            if (!string.IsNullOrEmpty(s.ErrorStep)) lines.Add(UiLocale.Format("Step: {0}", s.ErrorStep));
            if (s.Problems is { Length: > 0 } p)
                lines.Add(UiLocale.Text("Files:") + "\n" + string.Join("\n", p.Take(12)) + (p.Length > 12 ? "\n..." : ""));
            if (s.Play?.HintMessage is string hm) lines.Add(hm);
            if (s.Version != null) lines.Add("SSBU Arena " + s.Version + (s.InstallDir != null ? " - " + s.InstallDir : ""));
            UiLocale.Message(this, string.Join("\n\n", lines), "SSBU Arena", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        /// <summary>SSBU Arena's window on one page (Controls, Replays, Benchmark, Help and logs); the settings read again after it</summary>
        async Task ArenaOpenPage(string page)
        {
            if (_arena == null) return;
            if (_arena.PageOpen) { _arenaSettingsNote = "An SSBU Arena page is already open."; Invalidate(); return; }
            var r = await _arena.OpenPageAsync(page, ArenaAccountNow());
            if (r.ErrorCode != null)
            {
                _arenaSettingsNote = r.ErrorCode == ArenaCodes.Busy ? "Close SSBU Arena's window first." : UiLocale.Text(ArenaErrorText(ArenaCodes.Name(r.ErrorCode.Value)));
                _arenaNote = _arenaSettingsNote;
                Updater.Log(_repo, "SSBU Arena: page " + page + ": " + r);
            }
            ArenaSettingsStale();
            Invalidate();
        }

        /// <summary>the PLAY page with the RANKED panel's main button chosen (the PROFILE page's and the news' SSBU Arena buttons)</summary>
        void ShowRankedCard()
        {
            if (!CompetitiveOn) return;
            OpenPlayPage();
            if (_view == "play") { _playFocus = ArenaButtons(_arenaState).FirstOrDefault(b => b.Primary && b.On).Id ?? ""; _keys = true; Invalidate(); }
        }

        /// <summary>the main button of the card's state (Enter on the card)</summary>
        void ArenaPrimary()
        {
            var b = ArenaButtons(_arenaState).FirstOrDefault(x => x.Primary && x.On);
            if (b.Id != null) ActivateArenaHit(b.Id);
        }

        bool ActivateArenaHit(string id)
        {
            if (!id.StartsWith("arena:", StringComparison.Ordinal)) return false;
            var s = _arenaState;
            switch (id)
            {
                case "arena:install": ArenaStartInstall(); break;
                case "arena:folder": ArenaChooseFolder(); break;
                case "arena:update": ArenaUpdate(); break;
                case "arena:cancel": _arena?.Cancel(); break;
                case "arena:play": ArenaPlay(offline: false); break;
                case "arena:offline": ArenaPlay(offline: true); break;
                case "arena:origmenu": ArenaPlay(_arenaLastOffline, originalMenu: true); break;
                case "arena:signin": AccountSignIn(); break;
                case "arena:retry": ArenaRetry(); break;
                case "arena:details": ArenaDetails(); break;
                case "arena:logs": _ = ArenaOpenPage("settings:help"); break;
                case "arena:settings": ArenaOpenSettingsTab(); break;
                case "arena:verify": _ = VerifyGameFilesAsync(); break;
                case "arena:setup": ArenaStartInstall(); break;
                case "arena:fix":
                    string action = s.ErrorAction ?? s.Offer switch
                    {
                        ArenaOffer.InstallCodecs => "install-codecs",
                        ArenaOffer.RepairCode => "repair-code",
                        _ => "repair-files",
                    };
                    _ = ArenaFix(action, thenPlay: s.Operation == "play");
                    break;
                default: return false;
            }
            Invalidate();
            return true;
        }

        // ---- what the card says

        /// <summary>the card's buttons for a state, left to right (On = can be pressed now)</summary>
        List<(string Id, string Label, bool Primary, bool On)> ArenaButtons(ArenaState s)
        {
            var list = new List<(string, string, bool, bool)>();
            bool canPlay = ArenaCanPlay(out _);
            bool signedIn = _account != null && _account.SignedIn;
            bool v2 = s.Protocol >= 2;
            switch (s.Kind)
            {
                case ArenaStateKind.NotInstalled:
                    list.Add(("arena:install", "INSTALL", true, !_updateApplying));
                    break;
                case ArenaStateKind.Incomplete:
                    list.Add(("arena:install", "RESUME INSTALL", true, true));
                    break;
                case ArenaStateKind.Installing:
                case ArenaStateKind.Starting:
                    list.Add(("arena:cancel", "CANCEL", false, true));
                    break;
                case ArenaStateKind.UpdateAvailable:
                    list.Add(("arena:update", "UPDATE", true, !ArenaPlayBusy));
                    if (!s.UpdateRequired && s.Ready) list.Add(("arena:play", "PLAY", false, canPlay && (signedIn || !AccountMode)));
                    break;
                case ArenaStateKind.Ready:
                    if (AccountMode && !signedIn) list.Add(("arena:signin", "SIGN IN TO PLAY RANKED", true, !_accountBusy));
                    else list.Add(("arena:play", "PLAY", true, canPlay));
                    // (0.2.80, protocol 1, has no offline play: its --play-ranked opens SSBU Arena's own window on Ranked)
                    if (v2) list.Add(("arena:offline", "PLAY OFFLINE", false, canPlay));
                    break;
                case ArenaStateKind.Error:
                    switch (s.Offer)
                    {
                        case ArenaOffer.Retry: case ArenaOffer.RetryLater: case ArenaOffer.CloseArena: case ArenaOffer.CloseGame:
                        case ArenaOffer.FreeSpace: case ArenaOffer.FinishOpenSmashSetup: case ArenaOffer.NewTicket:
                            list.Add(("arena:retry", "RETRY", true, true)); break;
                        case ArenaOffer.OtherFolder: list.Add(("arena:folder", "CHOOSE A FOLDER", true, true)); break;
                        case ArenaOffer.RepairOpenSmashFiles:
                            list.Add(("arena:verify", "VERIFY GAME FILES", true, !Busy));
                            list.Add(("arena:retry", "RETRY", false, true)); break;
                        case ArenaOffer.Install: list.Add(("arena:install", "INSTALL", true, true)); break;
                        case ArenaOffer.OpenSettings: list.Add(("arena:settings", "SSBU ARENA SETTINGS", true, true)); break;
                        case ArenaOffer.RepairFiles:
                            list.Add(("arena:fix", "REPAIR", true, true));
                            if (s.ErrorCode == ArenaCodes.ArenaMenu) list.Add(("arena:origmenu", "PLAY WITH THE ORIGINAL MENU", false, canPlay));
                            break;
                        case ArenaOffer.InstallCodecs: list.Add(("arena:fix", "INSTALL CODECS", true, true)); break;
                        case ArenaOffer.RepairCode: list.Add(("arena:fix", "REBUILD", true, true)); break;
                        case ArenaOffer.Setup: list.Add(("arena:setup", "LINK AGAIN", true, true)); break;
                        case ArenaOffer.SignIn:
                            list.Add(("arena:signin", "SIGN IN", true, !_accountBusy));
                            if (v2) list.Add(("arena:offline", "PLAY OFFLINE", false, canPlay));
                            break;
                    }
                    if (s.Installed && v2) list.Add(("arena:logs", "SEND LOGS", false, true));
                    if (!string.IsNullOrEmpty(s.Message)) list.Add(("arena:details", "DETAILS", false, true));
                    break;
            }
            return list;
        }

        static string ArenaPhaseText(string? phase, bool play) => phase switch
        {
            "download" => "Downloading SSBU Arena",
            "tools" => "Getting the build tools",
            "check" => play ? "Checking the game files" : "Checking your OpenSmash files",
            "install" => "Installing",
            "build" => "Compiling the game",
            "finish" => "Finishing",
            "relink" => "Linking OpenSmash's game files",
            "shaders" => "Preparing the shaders",
            "ticket" => "Getting your online pass",
            "launch" => "Starting the game",
            "launcher" => "SSBU Arena's window is getting ready",
            "sign_in" => "Sign in in SSBU Arena's window",
            "uninstall" => "Removing SSBU Arena",
            _ => play ? "Starting SSBU Arena" : "Preparing",
        };

        /// <summary>an error code's sentence for the player (English source, translated by the catalogs; SSBU Arena's own
        /// sentence is under DETAILS)</summary>
        static string ArenaErrorText(string? name) => name switch
        {
            "bad_arguments" => "OpenSmash asked SSBU Arena something it does not know. Update OpenSmash.",
            "busy" => "SSBU Arena is open or busy. Close its window, then retry.",
            "game_running" => "SSBU Arena's game is running. Close it, then retry.",
            "opensmash_not_found" => "SSBU Arena did not find a finished OpenSmash install. Finish OpenSmash's setup first.",
            "game_files_invalid" => "Some of OpenSmash's game files are missing or changed. Verify them, then retry.",
            "opensmash_data_damaged" => "OpenSmash's game data is damaged, so SSBU Arena cannot use it. Verify OpenSmash's game files (or dump the game again), then retry.",
            "game_version_unsupported" => "SSBU Arena does not support this game version yet.",
            "disk_space" => "There is not enough free space on the disk.",
            "install_dir_invalid" => "SSBU Arena cannot be installed in that folder. Choose another one.",
            "download_failed" => "GitHub did not answer. Try again in a few minutes.",
            "tools_failed" => "The build tools could not be prepared. Retry: it goes on where it stopped.",
            "install_failed" => "The install stopped. Retry: it goes on where it stopped.",
            "build_failed" => "Compiling the game failed. Retry: it goes on where it stopped.",
            "not_installed" => "SSBU Arena is not installed.",
            "launch_failed" => "SSBU Arena's game did not start. Retry, or send the logs.",
            "not_supported" => "SSBU Arena runs on Windows only (not under Wine, Proton or CrossOver).",
            "online_settings" => "SSBU Arena's online settings need a look before you play online.",
            "game_files" => "Some game files of SSBU Arena are damaged or missing. Repair them, then play.",
            "codecs" => "The video codecs of the opening movie are missing.",
            "arena_menu" => "SSBU Arena's menu is missing from its game files. Repair them, or play with the original menu.",
            "game_code" => "SSBU Arena's game code has to be built again (a few minutes).",
            "shared_data" => "OpenSmash's game files moved or changed: SSBU Arena has to link them again.",
            "no_pass" => "The online pass was refused. Retry; if it happens again, sign in again.",
            _ => "Something went wrong in SSBU Arena. Retry, or send the logs.",
        };

        static string ArenaResultNote(string? operation, string? result) => (operation, result) switch
        {
            ("install", _) => "SSBU Arena is installed.",
            ("update", "up_to_date") => "SSBU Arena is up to date.",
            ("update", _) => "SSBU Arena is updated.",
            ("uninstall", "dry_run") => "",
            ("uninstall", _) => "SSBU Arena was removed.",
            ({ } op, "up_to_date") when op.StartsWith("action:") => "Nothing to do: everything is in order.",
            ({ } op, _) when op.StartsWith("action:") => "Done.",
            _ => "",
        };

        /// <summary>(title, the line under it, a second line) for a state</summary>
        (string Title, string Line, string More) ArenaTexts(ArenaState s)
        {
            switch (s.Kind)
            {
                case ArenaStateKind.Checking:
                    return ("RANKED 1V1", "Looking for SSBU Arena on this PC…", "");
                case ArenaStateKind.NotSupported:
                    return ("RANKED 1V1", "SSBU Arena runs on Windows only.", "");
                case ArenaStateKind.NotInstalled:
                    return ("RANKED 1V1", "Official 1v1 ranked. It runs on SSBU Arena, built from your OpenSmash files: about 4 GB, 20-40 minutes in the background.",
                        "Same account as OpenSmash. You can keep playing while it installs.");
                case ArenaStateKind.Incomplete:
                    return ("INSTALL NOT FINISHED", s.Cancelled ? "The install was cancelled. It goes on where it stopped." : "The install of SSBU Arena did not finish. It goes on where it stopped.", "");
                case ArenaStateKind.Installing:
                {
                    string title = s.Operation switch
                    {
                        "update" => "UPDATING SSBU ARENA",
                        "uninstall" => "REMOVING SSBU ARENA",
                        { } op when op.StartsWith("action:") => "SSBU ARENA IS WORKING",
                        _ => "INSTALLING SSBU ARENA",
                    };
                    return (title, "", s.Operation is "install" or "update" ? "You can keep playing OpenSmash meanwhile. Cancel: it goes on where it stopped next time." : "");
                }
                case ArenaStateKind.UpdateAvailable:
                    return (s.UpdateRequired ? "UPDATE NEEDED" : "UPDATE AVAILABLE",
                        s.UpdateRequired ? "This version can no longer play online. Update it to play ranked." : "A new version of SSBU Arena: a few minutes.",
                        s.Protocol < 2 ? "Updated, it plays without SSBU Arena's own window." : "");
                case ArenaStateKind.Ready:
                {
                    string more = "";
                    if (OpenSmashGameRunning) more = "Close OpenSmash's game to play SSBU Arena.";
                    else if (s.Play?.Hint == "graphics") more = "SSBU Arena's game could not start its graphics: update the graphics driver.";
                    // (SSBU Arena 0.2.90, SmartAppControl.cs) the game ended with 0xC0E90002: Windows' Smart App Control blocked it
                    else if (s.Play?.Hint == "smart_app_control") more = "Windows Smart App Control blocked SSBU Arena's game. Windows Security > App & browser control > Smart App Control: Off.";
                    else if (s.Play?.Crash != null && s.Play.Crash.Kind == "crash") more = s.Play.CrashSent == true ? "The game closed with an error. The report was sent: thank you." : "The game closed with an error.";
                    else if (s.Protocol < 2) more = "This version opens SSBU Arena's own window first.";
                    else if (AccountMode && _account?.SignedIn != true) more = "Sign in to play online. Offline works without an account.";
                    return ("RANKED 1V1", "Same account as OpenSmash. The game opens on SSBU Arena's menu: Ranked is there.", more);
                }
                case ArenaStateKind.Starting:
                    return ("STARTING SSBU ARENA", "", s.Play?.Online == false ? "Offline: local matches and training." : "");
                case ArenaStateKind.Playing:
                    return ("SSBU ARENA IS RUNNING", "OpenSmash stays hidden and keeps you online. It comes back when the game closes.", "");
                case ArenaStateKind.Error:
                {
                    string title = s.Operation switch
                    {
                        "play" => "COULD NOT START",
                        "install" => "INSTALL STOPPED",
                        "update" => "UPDATE STOPPED",
                        "uninstall" => "NOT REMOVED",
                        { } op when op.StartsWith("action:") => "NOT DONE",
                        _ => "SSBU ARENA",
                    };
                    string line = s.Offer == ArenaOffer.SignIn ? "Sign in to OpenSmash to play SSBU Arena online. Offline works without an account."
                        : s.ErrorName == "disk_space" && s.NeedGb is double need && s.Drive != null ? UiLocale.Format("Not enough free space: SSBU Arena needs {0} GB free on {1}.", Math.Ceiling(need), s.Drive)
                        : ArenaErrorText(s.ErrorName);
                    return (title, line, "");
                }
            }
            return ("RANKED 1V1", "", "");
        }

        /// <summary>paragraphs one under the other in a box: the biggest size (from px down) at which they all fit whole</summary>
        void ArenaTextBlock(Graphics g, IList<(string Text, Color Color)> parts, float x, float y, float w, float h, float px)
        {
            float s = _s;
            var texts = parts.Select(t => UiLocale.Text(t.Text)).ToArray();
            float[] hs = new float[texts.Length];
            for (; ; px -= 0.5f * s)
            {
                var f = FB(px);
                float total = 0;
                for (int i = 0; i < texts.Length; i++) { hs[i] = g.MeasureString(texts[i], f, (int)Math.Max(1, w)).Height; total += hs[i] + (i > 0 ? 3 * s : 0); }
                if (total <= h || px <= 10.5f * s) break;
            }
            var font = FB(px);
            for (int i = 0; i < texts.Length; i++)
            {
                using var b = new SolidBrush(parts[i].Color);
                g.DrawString(texts[i], font, b, new RectangleF(x, y, Math.Max(1, w), hs[i] + 2 * s));
                y += hs[i] + 3 * s;
            }
        }
    }
}
