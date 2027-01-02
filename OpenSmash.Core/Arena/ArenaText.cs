// SPDX-License-Identifier: GPL-3.0-or-later
// What the launchers say about SSBU Arena and which buttons its card has, for each state of ArenaHandoff. One place for the
// Windows launcher (LauncherForm.Arena.cs) and the Avalonia one (Visuals/ArenaArtwork.cs). The texts are English, the ids of
// the catalogs in locales/: each launcher translates and draws them its own way (the Windows one in capitals).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace OpenSmash.Core.Arena
{
    /// <summary>what the buttons need to know of the launcher (the state says the rest)</summary>
    public sealed class ArenaButtonInputs
    {
        /// <summary>nothing of OpenSmash's is in the way of a start (its game, an install, a mod operation)</summary>
        public bool CanPlay = true;
        /// <summary>an install can start (no update of OpenSmash running)</summary>
        public bool CanInstall = true;
        /// <summary>this build has the accounts service: playing online needs a sign-in</summary>
        public bool AccountMode;
        public bool SignedIn, SignInBusy;
        /// <summary>a play of SSBU Arena runs</summary>
        public bool PlayBusy;
        /// <summary>OpenSmash's own files can be checked now</summary>
        public bool CanVerify = true;
    }

    public static class ArenaText
    {
        /// <summary>the card's buttons for a state, the most important first (On = can be pressed now)</summary>
        public static List<(string Id, string Label, bool Primary, bool On)> Buttons(ArenaState s, ArenaButtonInputs i)
        {
            var list = new List<(string, string, bool, bool)>();
            bool v2 = s.Protocol >= 2;
            switch (s.Kind)
            {
                case ArenaStateKind.NotInstalled:
                    list.Add(("arena:install", "Install", true, i.CanInstall));
                    break;
                case ArenaStateKind.Incomplete:
                    list.Add(("arena:install", "Resume install", true, true));
                    break;
                case ArenaStateKind.Installing:
                case ArenaStateKind.Starting:
                    list.Add(("arena:cancel", "Cancel", false, true));
                    break;
                case ArenaStateKind.UpdateAvailable:
                    list.Add(("arena:update", "Update", true, !i.PlayBusy));
                    if (s.NeedsShaders) list.Add(("arena:shaders", "Prepare shaders", false, i.CanPlay));   // (an update that cannot be had: the way to play)
                    else if (!s.UpdateRequired && s.Ready) list.Add(("arena:play", "Play", false, i.CanPlay && (i.SignedIn || !i.AccountMode)));
                    else if (s.PlaysOffline) list.Add(("arena:offline", "Play offline", false, i.CanPlay));
                    break;
                case ArenaStateKind.Ready:
                    if (s.NeedsShaders) { list.Add(("arena:shaders", "Prepare shaders", true, i.CanPlay)); break; }
                    if (i.AccountMode && !i.SignedIn) list.Add(("arena:signin", "Sign in to play ranked", true, !i.SignInBusy));
                    else list.Add(("arena:play", "Play", true, i.CanPlay));
                    // (0.2.80, protocol 1, has no offline play: its --play-ranked opens SSBU Arena's own window on Ranked)
                    if (v2) list.Add(("arena:offline", "Play offline", false, i.CanPlay));
                    if (s.Shaders == "failed") list.Add(("arena:shaders", "Try again", false, i.CanPlay));
                    break;
                case ArenaStateKind.Error:
                    switch (s.Offer)
                    {
                        case ArenaOffer.Retry: case ArenaOffer.RetryLater: case ArenaOffer.CloseArena: case ArenaOffer.CloseGame:
                        case ArenaOffer.FreeSpace: case ArenaOffer.FinishOpenSmashSetup: case ArenaOffer.NewTicket:
                            list.Add(("arena:retry", "Retry", true, true)); break;
                        case ArenaOffer.OtherFolder: list.Add(("arena:folder", "Choose a folder", true, true)); break;
                        case ArenaOffer.RepairOpenSmashFiles:
                            list.Add(("arena:verify", "Verify game files", true, i.CanVerify));
                            list.Add(("arena:retry", "Retry", false, true)); break;
                        case ArenaOffer.Install: list.Add(("arena:install", "Install", true, true)); break;
                        case ArenaOffer.OpenSettings: list.Add(("arena:settings", "SSBU Arena settings", true, true)); break;
                        case ArenaOffer.RepairFiles:
                            list.Add(("arena:fix", "Repair", true, true));
                            if (s.ErrorCode == ArenaCodes.ArenaMenu) list.Add(("arena:origmenu", "Play with the original menu", false, i.CanPlay));
                            break;
                        case ArenaOffer.InstallCodecs: list.Add(("arena:fix", "Install codecs", true, true)); break;
                        case ArenaOffer.RepairCode: list.Add(("arena:fix", "Rebuild", true, true)); break;
                        case ArenaOffer.Setup: list.Add(("arena:setup", "Link again", true, true)); break;
                        case ArenaOffer.RunBenchmark:
                            list.Add(("arena:benchmark", "Run Benchmark", true, i.CanPlay));
                            if (v2) list.Add(("arena:offline", "Play offline", false, i.CanPlay));
                            break;
                        case ArenaOffer.SignIn:
                            list.Add(("arena:signin", "Sign in", true, !i.SignInBusy));
                            if (v2) list.Add(("arena:offline", "Play offline", false, i.CanPlay));
                            break;
                    }
                    // (an update that did not come, no connection say, leaves the game that was there: it plays on offline)
                    if (s.PlaysOffline && s.Operation == "update" && s.Offer is not (ArenaOffer.CloseArena or ArenaOffer.CloseGame))
                        list.Add(s.NeedsShaders ? ("arena:shaders", "Prepare shaders", false, i.CanPlay) : ("arena:offline", "Play offline", false, i.CanPlay));
                    if (s.Installed && v2 && (s.Commands.Length == 0 || s.Has("page"))) list.Add(("arena:logs", "Send logs", false, true));
                    else if (s.InstallDir != null) list.Add(("arena:logfolder", "Open logs", false, true));   // (no help page there)
                    if (!string.IsNullOrEmpty(s.Message)) list.Add(("arena:details", "Details", false, true));
                    break;
            }
            return list;
        }

        /// <summary>the action SSBU Arena runs for "arena:fix"</summary>
        public static string FixAction(ArenaState s) => s.ErrorAction ?? s.Offer switch
        {
            ArenaOffer.InstallCodecs => "install-codecs",
            ArenaOffer.RepairCode => "repair-code",
            ArenaOffer.RunBenchmark => "benchmark",
            _ => "repair-files",
        };

        public static string Phase(string phase, bool play) => phase switch
        {
            "download" => "Downloading SSBU Arena",
            "tools" => "Getting the build tools",
            "check" => play ? "Checking the game files" : "Checking your OpenSmash files",
            "install" => "Installing",
            "build" => "Compiling the game",
            "finish" => "Finishing",
            "relink" => "Linking OpenSmash's game files",
            "shaders" => "Preparing shaders",
            "save" => "Preparing benchmark save",
            "stages" => "Preparing stage backgrounds",
            "bench" => "Running 60 FPS benchmark",
            "stopping" => "Stopping\u2026",
            "ticket" => "Getting your online pass",
            "launch" => "Starting the game",
            "launcher" => "SSBU Arena's window is getting ready",
            "sign_in" => "Sign in in SSBU Arena's window",
            "uninstall" => "Removing SSBU Arena",
            _ => play ? "Starting SSBU Arena" : "Preparing",
        };

        /// <summary>the time a job still takes, a text of the catalogs and its numbers; "" while it is not known</summary>
        public static (string Text, object[] Args) Left(ArenaProgress p) => p?.EtaSeconds switch
        {
            null or <= 0 => ("", Array.Empty<object>()),
            < 60 => ("less than a minute left", Array.Empty<object>()),
            var t => ("about {0} min left", new object[] { (int)Math.Ceiling(t.Value / 60) }),
        };

        /// <summary>what is said of the shaders while Play waits for them, or after they could not be prepared ("": nothing)</summary>
        public static string Shaders(ArenaState s) => s.NeedsShaders
            ? s.Cancelled ? "The preparation was stopped. It goes on where it stopped." : "The shaders are prepared once before you play."
            : s.Shaders == "failed" ? "The shaders could not be prepared. You can play, but it may stutter." : "";

        /// <summary>an error code's sentence for the player (SSBU Arena's own sentence is under Details)</summary>
        public static string Error(string name) => name switch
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
            "benchmark_required" => "Online Ranked requires a passing 60 FPS benchmark on your current graphics settings.",
            "no_pass" => PcDate.FarOff ? "The online pass was refused: this PC's date and time are wrong. Set them, then retry."
                                       : "The online pass was refused. Check this PC's date and time, then retry; if it happens again, sign in again.",
            _ => "Something went wrong in SSBU Arena. Retry, or send the logs.",
        };

        /// <summary>what a setup or an action did, once it ended ("": nothing to say)</summary>
        public static string Result(string operation, string result) => (operation, result) switch
        {
            ("install", _) => "SSBU Arena is installed.",
            ("update", "up_to_date") => "SSBU Arena is up to date.",
            ("update", _) => "SSBU Arena is updated.",
            ("uninstall", "dry_run") => "",
            ("uninstall", _) => "SSBU Arena was removed.",
            ("action:" + ArenaCard.PrepareShaders, _) => "",
            ("action:benchmark", _) => "",
            ({ } op, "up_to_date") when op.StartsWith("action:") => "Nothing to do: everything is in order.",
            ({ } op, _) when op.StartsWith("action:") => "Done.",
            _ => "",
        };

        /// <summary>what the last game of SSBU Arena ended with ("": nothing to say)</summary>
        public static string LastPlay(ArenaState s)
        {
            if (s.Play?.Hint == "graphics") return "SSBU Arena's game could not start its graphics: update the graphics driver.";
            // (SSBU Arena 0.2.90, SmartAppControl.cs) the game ended with 0xC0E90002: Windows' Smart App Control blocked it
            if (s.Play?.Hint == "smart_app_control") return "Windows Smart App Control blocked SSBU Arena's game. Windows Security > App & browser control > Smart App Control: Off.";
            if (s.Play?.Crash != null && s.Play.Crash.Kind == "crash") return s.Play.CrashSent == true ? "The game closed with an error. The report was sent: thank you." : "The game closed with an error.";
            return "";
        }

        /// <summary>the error's details: SSBU Arena's own sentence (English), its code, step and files. text: the launcher's
        /// translation of a catalog text</summary>
        public static string Details(ArenaState s, Func<string, string> text)
        {
            var lines = new List<string>();
            if (!string.IsNullOrEmpty(s.Message)) lines.Add(s.Message);
            if (s.ErrorCode != null) lines.Add(string.Format(text("Code {0} ({1})"), s.ErrorCode, s.ErrorName ?? ""));
            if (!string.IsNullOrEmpty(s.ErrorStep)) lines.Add(string.Format(text("Step: {0}"), s.ErrorStep));
            if (s.Problems is { Length: > 0 } p)
                lines.Add(text("Files:") + "\n" + string.Join("\n", p.Take(12)) + (p.Length > 12 ? "\n..." : ""));
            if (s.Play?.HintMessage is string hm) lines.Add(hm);
            if (s.Version != null) lines.Add("SSBU Arena " + s.Version + (s.InstallDir != null ? " - " + s.InstallDir : ""));
            return string.Join("\n\n", lines);
        }

        /// <summary>the folders of an uninstall, at most `most` a list: what goes, what is kept (the saves), what is left as not
        /// SSBU Arena's. text: the launcher's translation of a catalog text</summary>
        public static string Removal(string goesTitle, string[] goes, string[] kept, string[] left, Func<string, string> text, int most = 10)
        {
            var sb = new StringBuilder();
            void List(string title, string[] paths)
            {
                if (paths == null || paths.Length == 0) return;
                if (sb.Length > 0) sb.Append("\n\n");
                sb.Append(title);
                foreach (string p in paths.Take(most)) sb.Append("\n  ").Append(p);
                if (paths.Length > most) sb.Append("\n  ").Append(string.Format(text("... and {0} more"), paths.Length - most));
            }
            if (goesTitle != null) List(goesTitle, goes);
            List(text("Kept:"), kept);
            List(text("Left as they are (not SSBU Arena's files):"), left);
            return sb.ToString();
        }
    }

    /// <summary>which of the two games run (they never run together). Windows only: false elsewhere.</summary>
    public static class ArenaProcesses
    {
        /// <summary>OpenSmash's game (build\ssbu.exe of this folder) started by an earlier launcher. Read when Play is pressed
        /// (not at every paint).</summary>
        public static bool OpenSmashGame(string openSmashRoot) =>
            Any(new[] { "ssbu" }, f => string.Equals(f, Path.GetFullPath(Path.Combine(openSmashRoot, OpenSmashExe)), Paths));

        static string OpenSmashExe => OperatingSystem.IsMacOS() ? "build-mac/OpenSmash.app/Contents/MacOS/ssbu" : OperatingSystem.IsLinux() ? "build-linux/ssbu" : @"build\ssbu.exe";
        static StringComparison Paths => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        /// <summary>SSBU Arena's game: the last status (read every 30 s at most) or, read now, a game process under its install
        /// folder (started by SSBU Arena's own launcher since the last status)</summary>
        public static bool ArenaGame(ArenaState s)
        {
            if (s.GameRunning) return true;
            if (string.IsNullOrEmpty(s.InstallDir)) return false;
            string under = Path.GetFullPath(s.InstallDir).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            return Any(new[] { "ssbu_native", "ssbu_native_rb", "ssbu_ui_native" }, f => f.StartsWith(under, Paths));
        }

        static bool Any(string[] names, Func<string, bool> match)
        {
            if (!ArenaEdition.Here) return false;
            bool found = false;
            foreach (string n in names)
                foreach (var p in Process.GetProcessesByName(n))
                {
                    try { if (!found && p.MainModule?.FileName is string f && match(f)) found = true; }
                    catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is InvalidOperationException || e is NotSupportedException) { }
                    finally { p.Dispose(); }
                }
            return found;
        }
    }
}
