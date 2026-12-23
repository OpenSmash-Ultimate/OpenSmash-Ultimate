// SPDX-License-Identifier: GPL-3.0-or-later
// (v0.5.0) Updates from the release channel (OpenSmash.Core.Releases) instead of main's newest commit:
// a player's copy (not a git checkout) follows config/update_channel.txt (a pre-release's launcher: Updater.Channel): "stable" (default: GitHub's latest release,
// never a pre-release), "testing" (pre-releases too) or "main" (the old way: every commit of main, rebuilding the
// launcher with the .NET SDK). A newer launcher replaces this exe by itself (SHA-256 checked, no SDK needed); the game
// is brought to the release's commit by the installer (OPENSMASH_UPDATE_COMMIT) and rebuilt where it changed.
using System.Diagnostics;
using OpenSmash.Core;

namespace OpenSmash.Launcher
{
    partial class LauncherForm
    {
        Release? _release;
        static string? s_updateCommit;   // (RunPowerShellUpdate: the release's commit for the installer, null on main)
        static bool s_followMain;        // (the "main" channel: said to the installer too)
        static string? s_releaseTag;     // (...and its tag: the installer builds the game DLL and takes the release's runtime)

        /// <summary>(Program, before the installer's first build) OPENSMASH_RELEASE_TAG for the installer when this copy's
        /// sources are a release's (its commit): the game DLL and the release's prebuilt runtime</summary>
        public static void NameReleaseForInstaller(string repo)
        {
            try
            {
                if (Updater.Off || Directory.Exists(Path.Combine(repo, ".git"))) return;
                bool pre = Updater.IsPreRelease(Updater.Current);
                string? have = Updater.InstalledCommit(repo);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(pre ? 30 : 15));
                // (0.6.4) a pre-release's launcher: its own release first (its files are here after a first start), also
                // when a newer one is out: files, runtime and launcher of one version, then the update
                Release? r = null;
                // (Task.Run: this is the window thread, which waits: an answer that wants it back would never come)
                if (pre) { try { r = Task.Run(() => Releases.OwnAsync(cts.Token)).GetAwaiter().GetResult(); } catch (HttpRequestException) { } }
                if (r == null || r.Commit != have) r = Task.Run(() => Releases.LatestAsync(Updater.Channel(repo), cts.Token)).GetAwaiter().GetResult() ?? r;
                if (r != null && r.Commit == have)
                {
                    Environment.SetEnvironmentVariable("OPENSMASH_RELEASE_TAG", r.Tag);
                    Updater.WriteLobby(r, repo);
                }
                else if (pre && r != null && have != null && !(Updater.Current > r.Version))
                {   // (a folder of another version, never built, with this OpenSmash.exe put in it: the installer brings its files
                    // to the release first - Step-Update - so no old game is built under this version's number)
                    Environment.SetEnvironmentVariable("OPENSMASH_UPDATE_COMMIT", r.Commit);
                    Environment.SetEnvironmentVariable("OPENSMASH_RELEASE_TAG", r.Tag);
                    Updater.WriteLobby(r, repo);
                }
            }
            catch { }
        }

        string ChannelSetting()
        {
            try
            {
                // (the creator's opt-in to main, issue #329: the variable, or "main" in tools\update_channel.txt)
                string env = Environment.GetEnvironmentVariable("OPENSMASH_UPDATE_CHANNEL") ?? "";
                string old = Path.Combine(_repo, "tools", "update_channel.txt");
                if (env.Trim().Equals("main", StringComparison.OrdinalIgnoreCase)) return "main";
                if (env.Length == 0 && File.Exists(old) && File.ReadAllText(old).Trim().Equals("main", StringComparison.OrdinalIgnoreCase)) return "main";
                string f = Path.Combine(_repo, "config", "update_channel.txt");
                string v = File.Exists(f) ? File.ReadAllText(f).Trim().ToLowerInvariant() : "";
                return v == "main" ? v : Updater.Channel(_repo);
            }
            catch { return Updater.Channel(null); }
        }

        /// <summary>this copy follows releases: not a git checkout, not on the "main" channel, updates not turned off</summary>
        bool ReleaseMode => !Updater.Off && !Directory.Exists(Path.Combine(_repo, ".git")) && ChannelSetting() != "main";

        /// <summary>CheckForUpdatesAsync's release form: the same states and texts</summary>
        async Task CheckReleaseAsync()
        {
            string local = await Task.Run(() => Updater.InstalledCommit(_repo) ?? "");
            _updateLocal = local;
            string channel = ChannelSetting();
            _release = await LatestReleaseAsync(channel);
            if (_release == null)
            {
                _updateState = "uptodate";
                _updateBehind = 0;
                _updateMessage = "No OpenSmash release on this channel yet: nothing to update.";
                _updateDetail = "channel: " + channel;
                return;
            }
            _updateHead = _release.Commit;
            Updater.WriteLobby(_release, _repo);
            bool launcher = Updater.LauncherOutdated(_release), game = Updater.GameOutdated(_release, _repo);
            // (SSBU_BUILD_COMMIT_CHECK) the build is not the sources' commit and not current for it: an update whose build
            // was skipped or failed. Update (and Play's retry) build it again: the pending build's marker.
            string built = await Task.Run(() => BuildCommit.Read(_repo) ?? "");
            bool behind = !game && local.Length > 0 && Updater.InstalledCommit(_repo) == _release.Commit && !Updater.DevCopy(_repo)
                          && await Task.Run(() => BuildCommit.Behind(_repo, local));
            if (behind)
            {
                game = true;
                try { Directory.CreateDirectory(Path.Combine(_repo, "config")); File.WriteAllText(Updater.PendingMarker(_repo), local); } catch { }
            }
            Updater.Log(_repo, $"check ({channel}): release {_release.Version} {_release.Commit[..10]}, installed {(local.Length > 0 ? local[..Math.Min(10, local.Length)] : "?")}, " +
                               $"build {(built.Length > 0 ? built[..10] : "not recorded")}{(behind ? " (behind its sources: built again at Update)" : "")}, " +
                               $"launcher {Updater.Current}{(launcher ? " (older)" : "")}");
            if (Updater.NewerThanRelease(_release, _repo))
            {   // (0.6.0) never back to an older version: played as it is, no forced update
                Updater.Log(_repo, $"check ({channel}): launcher {Updater.Current} is newer than the release {_release.Version}: no update");
                _updateState = "uptodate";
                _updateBehind = 0;
                _updateMessage = UiLocale.Interpolate($"You have a newer build than the latest release (OpenSmash {_release.Version}).");
                _updateDetail = "launcher " + Updater.Current;
            }
            else if (launcher || game)
            {
                _updateState = "available";
                _updateBehind = 1;
                _updateMessage = UiLocale.Interpolate($"OpenSmash {_release.Version} is available.");
                _updateDetail = (channel == "stable" ? "stable channel" : "testing channel") + (_release.Page != null ? "   ·   " + _release.Page : "");
            }
            else
            {
                _updateState = "uptodate";
                _updateBehind = 0;
                _updateMessage = UiLocale.Interpolate($"OpenSmash {_release.Version} is up to date.");
                _updateDetail = channel == "stable" ? "" : "testing channel";
            }
        }

        static async Task<Release?> LatestReleaseAsync(string channel)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));   // (0.6.0: the API 12 s, then github.com's page twice)
            return await Releases.LatestAsync(channel, cts.Token);
        }

        /// <summary>a newer launcher first: downloaded, checked, put in place of this exe and started again. true when this
        /// launcher must close (the new one is starting).</summary>
        async Task<bool> SelfUpdateLauncherAsync()
        {
            if (_release == null || !Updater.LauncherOutdated(_release)) return false;
            SetLoad("UPDATING THE LAUNCHER", -1);
            try
            {
                string atRoot = Path.Combine(_repo, "OpenSmash.exe");
                await Updater.ReplaceLauncherAsync(_release, default, null, atRoot);
                Updater.Log(_repo, "launcher replaced by " + _release.Version);
                try { Updater.StartUpdated("--updated"); }
                catch (Exception blocked) when (SmartAppControl.Blocked(blocked))
                {
                    // (0.6.2, U1: Smart App Control refused the new launcher, 4551; the old one, which Windows lets run, is put
                    // back so OpenSmash still opens, and the player is told how to turn it off)
                    bool back = Updater.RestoreOld();
                    Updater.Log(_repo, "the new launcher was blocked by Smart App Control (" + blocked.Message + "); old one " + (back ? "put back" : "NOT put back"));
                    throw new InvalidOperationException(blocked.Message + "\n\n" + SmartAppControl.Advice, blocked);
                }
                return true;
            }
            catch (Exception ex)
            {
                Updater.Log(_repo, "launcher not replaced: " + ex.Message);
                // (v0.5.5) reported on its own: a file in use, access denied (an antivirus), a download that failed its check
                _reportLine = "";
                ReportUpdate("launcher replacement: " + ex.Message, ex, "");
                // (0.6.0, as SSBU Arena: on the start screen it is only written down, and the game's update goes on)
                if (!BootScreenOn) UiLocale.Message(UiLocale.Text("The new launcher could not be installed: ") + ex.Message + ReportSuffix(), "OpenSmash");
                return false;
            }
            finally { ClearLoad(); }
        }
    }
}
