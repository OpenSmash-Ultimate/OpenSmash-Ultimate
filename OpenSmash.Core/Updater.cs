// SPDX-License-Identifier: GPL-3.0-or-later
// Updates from the release channel (Releases.cs), the way SSBU Arena's launcher does them:
// - a newer launcher: its file is downloaded, checked against its SHA-256 and put in place of the running one (renamed
//   to .old, which Windows allows), then started again with --updated. No .NET SDK needed on the player's PC;
// - another commit than the installed one (tools/source_version.txt, which the installer's updater writes): the
//   installer brings the sources to the release's commit (install_opensmash.ps1 -UpdateOnly -UpdateCommit <sha>) and
//   rebuilds what the change needs (-BuildAfterUpdate);
// - not installed yet: the release commit's sources are unpacked beside the launcher (FirstInstallAsync).
// A git checkout (a developer's copy) is never changed; OPENSMASH_UPDATE=off skips everything, =force checks a git checkout too.
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSmash.Core
{
    public static class Updater
    {
        static string Mode => (Environment.GetEnvironmentVariable("OPENSMASH_UPDATE") ?? "").Trim().ToLowerInvariant();
        public static bool Off => Mode == "off";

        /// <summary>this launcher's version (the release workflow builds it with -p:Version=X.Y.Z); 0.0.0 for a local build</summary>
        public static SemVer Current
        {
            get
            {
                if (TestCurrent != null) return TestCurrent;
                var a = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
                string info = a.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
                if (SemVer.TryParse(info, out var v)) return v;
                var n = a.GetName().Version;
                return n == null ? new SemVer() : new SemVer { Major = n.Major, Minor = n.Minor, Patch = Math.Max(n.Build, 0) };
            }
        }

        /// <summary>(tests) another version than this program's own</summary>
        public static SemVer TestCurrent;

        /// <summary>a pre-release of a version ("0.6.4-rc.2"); a local build (0.0.0-dev) is none</summary>
        public static bool IsPreRelease(SemVer v) => v != null && v.IsPreRelease && (v.Major | v.Minor | v.Patch) != 0;

        /// <summary>"TEST VERSION 0.6.4-rc.5" for a pre-release, null for any other: the top bar and the window's title</summary>
        public static string TestLabel => IsPreRelease(Current) ? "TEST VERSION " + Current : null;

        /// <summary>a window's title, with the test version's name behind it</summary>
        public static string WindowTitle(string name) => TestLabel == null ? name : name + " - " + TestLabel;

        /// <summary>(0.6.4) the commit this launcher was built from (release.yml: -p:OpenSmashCommit), null for another build. In
        /// a release it is also the commit of the files that belong to it (StaleGame: said when they are another version's)</summary>
        public static string OwnCommit
        {
            get
            {
                string c = (Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly()).GetCustomAttributes<AssemblyMetadataAttribute>()
                           .FirstOrDefault(x => x.Key == "OpenSmashCommit")?.Value?.Trim().ToLowerInvariant();
                return c != null && c.Length == 40 && c.All(Uri.IsHexDigit) ? c : null;
            }
        }

        public static string ExePath => Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule.FileName;

        /// <summary>a developer's git checkout: nothing is changed there unless OPENSMASH_UPDATE=force</summary>
        public static bool DevCopy(string root) => root != null && Directory.Exists(Path.Combine(root, ".git")) && Mode != "force";

        /// <summary>(OPENSMASH_RESUME_AFTER_SWAP, on unless 0) a launcher started by the one it replaced in the middle of an
        /// Update (--updated) goes on with the game's part once its check finds the release, whether or not the boot
        /// prompt is on: the player asked for the update already. It went on only with the prompt on, so "Don't show
        /// this again" ticked on that very prompt - saved before the swap - left the sources at the old release, and
        /// Play said the game was not updated (stale_game 75F96337, 7 PCs on 0.5.5's first day). 0: the prompt's
        /// setting decides, as before.</summary>
        public static bool ResumeUpdate(bool afterSwap, bool releaseMode, bool promptEnabled, string variable = null)
        {
            if (promptEnabled) return true;
            variable ??= Environment.GetEnvironmentVariable("OPENSMASH_RESUME_AFTER_SWAP");
            return afterSwap && releaseMode && (variable ?? "").Trim() != "0";
        }

        /// <summary>(OPENSMASH_BUILD_STOPS_SHADERS, on unless 0) the launcher's game build (an update's, a maintenance build)
        /// first stops its own Prepare Shaders: tools/shader_aot.py runs build\ssbu.exe with no window (the driver's warm
        /// start) and holds build\ssbu.exe and build\ssbu_game.dll, so the build could not link them - "The game is running
        /// from build\ssbu.exe" 30-60 s after the launcher replaced itself (it starts Prepare Shaders at every start), or a
        /// PermissionError on ssbu_game.dll. Prepare Shaders carries on where it stopped after the build. 0: not stopped, as
        /// before.</summary>
        public static bool BuildStopsShaders(string variable = null)
        {
            variable ??= Environment.GetEnvironmentVariable("OPENSMASH_BUILD_STOPS_SHADERS");
            return (variable ?? "").Trim() != "0";
        }

        /// <summary>the channel this install follows: config/update_channel.txt "testing"; else, in a pre-release's launcher,
        /// "prerelease" (its own version's pre-releases and every final version, Releases.Offered), whatever the file says: a
        /// stable release is older than it, and it would leave its files beside this launcher (0.6.4-rc.1: a first install
        /// fetched v0.6.3's). Else "stable": the final version's launcher is on it again by itself.</summary>
        public static string Channel(string root, SemVer current = null)
        {
            try
            {
                string f = Path.Combine(root ?? "", "config", "update_channel.txt");
                if (root != null && File.Exists(f) && File.ReadAllText(f).Trim().Equals("testing", StringComparison.OrdinalIgnoreCase)) return "testing";
            }
            catch { }
            return IsPreRelease(current ?? Current) ? "prerelease" : "stable";
        }

        public static void SetChannel(string root, string channel)
        {
            Directory.CreateDirectory(Path.Combine(root, "config"));
            File.WriteAllText(Path.Combine(root, "config", "update_channel.txt"), (channel == "testing" ? "testing" : "stable") + "\n");
        }

        /// <summary>the commit the sources are at: tools/source_version.txt "&lt;sha&gt; &lt;date&gt;" (the installer's updater and
        /// the source archives write it); null when unknown</summary>
        public static string InstalledCommit(string root)
        {
            try
            {
                string f = Path.Combine(root, "tools", "source_version.txt");
                if (!File.Exists(f)) return null;
                string w = File.ReadAllText(f).Trim().Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                return w != null && w.Length == 40 && w.All(Uri.IsHexDigit) ? w.ToLowerInvariant() : null;
            }
            catch { return null; }
        }

        /// <summary>what the installer is told of the release: OPENSMASH_RELEASE_TAG when this copy's sources are its commit (the
        /// game as a library of its own and the release's prebuilt runtime); nothing for another commit, a git checkout, updates off.
        /// (0.6.4) a pre-release's launcher: its own release first (its files are here after a first start), also when a newer one
        /// is out: files, runtime and launcher of one version, then the update. firstBuild: a folder of another version, never
        /// built, with this launcher put in it: OPENSMASH_UPDATE_COMMIT too, so the installer brings its files to the release
        /// first (Step-Update) and no old game is built under this version's number. The release's lobby is written here.
        /// Throws when GitHub cannot be reached.</summary>
        public static async Task<System.Collections.Generic.Dictionary<string, string>> ForInstallerAsync(string root, bool firstBuild)
        {
            var said = new System.Collections.Generic.Dictionary<string, string>();
            if (Off || Directory.Exists(Path.Combine(root, ".git"))) return said;
            bool pre = IsPreRelease(Current);
            string have = InstalledCommit(root);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(pre ? 30 : 15));
            Release r = null;
            if (pre) { try { r = await Releases.OwnAsync(limit.Token).ConfigureAwait(false); } catch (Exception e) when (e is System.Net.Http.HttpRequestException or IOException) { } }
            if (r == null || r.Commit != have) r = await Releases.LatestAsync(Channel(root), limit.Token).ConfigureAwait(false) ?? r;
            if (r == null || have == null) return said;
            if (r.Commit != have)
            {
                if (!firstBuild || !pre || Current > r.Version) return said;
                said["OPENSMASH_UPDATE_COMMIT"] = r.Commit;
            }
            said["OPENSMASH_RELEASE_TAG"] = r.Tag;
            WriteLobby(r, root);
            return said;
        }

        /// <summary>(0.6.4, Linux and macOS) the commit a pre-release's launcher has its folder brought to at every set-up: its own release's, or
        /// the newest it may have when that one was taken back; null: nothing to say (a final version's launcher, a build that is not
        /// published, a git checkout, updates off). Without it the installer took the latest stable release, or main (0.6.4-rc.5 on a
        /// folder of November: v0.6.3's files and installer). Throws when GitHub does not answer and the folder is another version's.</summary>
        public static async Task<string> OwnSourcesAsync(string root)
        {
            if (Off || !IsPreRelease(Current) || Directory.Exists(Path.Combine(root, ".git")) || File.Exists(Path.Combine(root, ".git")) || InstalledCommit(root) == null) return null;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                string have = InstalledCommit(root);
                var own = await Releases.OwnAsync(limit.Token).ConfigureAwait(false);
                if (own?.Commit == have) return have;
                Release newest = null;
                try { newest = await Releases.LatestAsync(Channel(root), limit.Token).ConfigureAwait(false); }
                catch (Exception e) when (own != null && (e is System.Net.Http.HttpRequestException or IOException or OperationCanceledException)) { }
                if (newest?.Commit == have) return null;   // (a newer test version's folder is not taken back)
                bool? newer = await Releases.NewerThanAsync(Current, have, limit.Token).ConfigureAwait(false);   // (nor one between this launcher's and the newest)
                if (newer == true || newer == null && SameVersion(root)) return null;
                var r = own ?? newest;
                return r == null || Current > r.Version ? null : r.Commit;
            }
            catch (Exception e) when (e is System.Net.Http.HttpRequestException or IOException or OperationCanceledException)
            {
                if (SameVersion(root)) return null;
                throw new InvalidOperationException(OlderFiles, e);
            }
        }
        const string OlderFiles = "This folder's files are an older version's, and GitHub did not answer. Check your internet connection, then press Resume.";

        /// <summary>(0.6.4, Linux) the commit an older folder is brought to before its set-up runs, for a final version's launcher too: the
        /// newest release's, as that set-up would take it itself, or this launcher's own where that one is older; null: nothing to
        /// say. Throws when GitHub does not answer.</summary>
        public static async Task<string> NewestSourcesAsync(string root)
        {
            string have = InstalledCommit(root);
            if (Off || (Current.Major | Current.Minor | Current.Patch) == 0 || have == null || Directory.Exists(Path.Combine(root, ".git")) || File.Exists(Path.Combine(root, ".git"))) return null;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                var r = await Releases.LatestAsync(Channel(root), limit.Token).ConfigureAwait(false);
                if (r == null || Current > r.Version) r = await Releases.OwnAsync(limit.Token).ConfigureAwait(false);
                return r == null || r.Commit == have ? null : r.Commit;
            }
            catch (Exception e) when (e is System.Net.Http.HttpRequestException or IOException or OperationCanceledException) { throw new InvalidOperationException(OlderFiles, e); }
        }

        static bool SameVersion(string root)
        {
            string f = Path.Combine(root, "tools", "release_version.txt");   // ("0.6.4", for its pre-releases too)
            return File.Exists(f) && Current.ToString().Split('-')[0] == File.ReadAllText(f).Trim();
        }

        /// <summary>(0.6.4) a pre-release's launcher started outside the OpenSmash folder (from Downloads) while that folder's own
        /// OpenSmash.exe is older: there is that launcher's version, "" or null when it says none. The game's files would go to
        /// the pre-release, and the older launcher, started from its shortcut the next time, would take them back.</summary>
        public static bool TakesOver(SemVer me, string there) => IsPreRelease(me) && (!SemVer.TryParse(there, out var old) || me > old);

        /// <summary>the version the OpenSmash.exe in folder says, null without one</summary>
        public static string LauncherVersion(string folder)
        {
            string exe = Path.Combine(folder, "OpenSmash.exe");
            try { return File.Exists(exe) ? FileVersionInfo.GetVersionInfo(exe).ProductVersion ?? "" : null; }
            catch { return ""; }
        }

        /// <summary>this launcher in the place of folder's OpenSmash.exe (the one of before: OpenSmash.exe.old, deleted at the
        /// next start); throws when it cannot, with the old one back in its place</summary>
        public static void PutLauncher(string folder, string self)
        {
            string exe = Path.Combine(folder, "OpenSmash.exe"), old = exe + ".old", fresh = exe + ".new";
            File.Copy(self, fresh, true);
            bool was = File.Exists(exe);
            try { if (was) File.Move(exe, old, true); }
            catch { try { File.Delete(fresh); } catch { } throw; }
            try { InstallFiles.Move(fresh, exe); }
            catch { if (was) File.Move(old, exe, true); throw; }
        }

        /// <summary>the PC's variables that send a Python to other modules or start it differently, off for this program and what
        /// it starts (the tools, the game's Mods menu); the installer does the same (install_opensmash.ps1, Clear-PythonVariables)</summary>
        public static void ClearPythonVariables()
        {
            foreach (string name in new[] { "PYTHONHOME", "PYTHONPATH", "PYTHONPLATLIBDIR", "PYTHONSAFEPATH", "PYTHONSTARTUP", "PYTHONEXECUTABLE",
                "PYTHONINSPECT", "PYTHONOPTIMIZE", "PYTHONCASEOK", "PYTHONWARNINGS", "PYTHONVERBOSE" })
                Environment.SetEnvironmentVariable(name, null);
        }

        /// <summary>an update of the game that began and did not end well (the launcher writes it, the installer's success removes it)</summary>
        public static string PendingMarker(string root) => Path.Combine(root, "config", "update-game-build.pending");

        public static bool LauncherOutdated(Release r) =>
            r != null && r.Launcher.ContainsKey(Releases.Platform) && r.Version > Current && !Off;

        public static bool GameOutdated(Release r, string root, SemVer current = null) =>
            r != null && root != null && !Off && !DevCopy(root) && !NewerThanRelease(r, root, current)
            && (InstalledCommit(root) != r.Commit || File.Exists(PendingMarker(root)));

        /// <summary>(0.6.0) never back to an older version: this copy's launcher (current: Current) is newer than the stable
        /// channel's latest release - a build not released yet, or a release taken back. No update then, automatic or not:
        /// the copy plays as it is and Settings > Update says it is newer. The testing channel goes by the commit, as before,
        /// but a pre-release's launcher (0.6.4) never goes back: with GitHub's API at its limit only the stable release is found.</summary>
        public static bool NewerThanRelease(Release r, string root, SemVer current = null) =>
            r != null && r.Version != null && (Channel(root, current) != "testing" || IsPreRelease(current ?? Current)) && (current ?? Current) > r.Version;

        /// <summary>what the update check found and did: build\launcher_update.log (appended; trimmed past 256 KB)</summary>
        public static void Log(string root, string s)
        {
            try
            {
                string dir = root != null ? Path.Combine(root, "build") : Path.GetDirectoryName(ExePath);
                Directory.CreateDirectory(dir);
                string f = Path.Combine(dir, "launcher_update.log");
                if (File.Exists(f) && new FileInfo(f).Length > 256 * 1024) File.Delete(f);
                File.AppendAllText(f, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ", System.Globalization.CultureInfo.InvariantCulture) + s + Environment.NewLine);
            }
            catch { }
        }

        /// <summary>leftovers of the last self-update</summary>
        public static void CleanUp()
        {
            foreach (var p in new[] { ExePath + ".old", ExePath + ".new", ExePath + ".next", ExePath + ".back" })
                try { if (File.Exists(p)) File.Delete(p); } catch { }
        }

        /// <summary>the release's launcher in place of this one (and of the copies listed); the caller then starts it again
        /// (StartUpdated) and exits</summary>
        public static async Task ReplaceLauncherAsync(Release r, CancellationToken cancel = default, IProgress<double> progress = null, params string[] otherCopies)
        {
            byte[] exe = await Releases.DownloadCheckedAsync(r.Launcher[Releases.Platform], cancel, progress);
            string me = ExePath;
            File.WriteAllBytes(me + ".new", exe);
            await SwapAsync(me, cancel);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(me, (UnixFileMode)0b111_101_101);
            foreach (var other in otherCopies.Where(o => o != null && File.Exists(o) && !string.Equals(Path.GetFullPath(o), Path.GetFullPath(me), StringComparison.OrdinalIgnoreCase)))
                try { File.WriteAllBytes(other, exe); } catch { }
        }

        /// <summary>(0.6.4) me.new in the place of me, and that one beside it as me.old. While another program has one of them open - an
        /// antivirus reading what is new - Windows refuses to rename it: tried again, with InstallFiles' growing waits, about 14 s in all.
        /// Any other error is thrown at once. Between two tries, and after the last, me is there and whole, the old one: a launcher that is
        /// closed meanwhile leaves nothing half done. The waits do not hold the window up.</summary>
        public static async Task SwapAsync(string me, CancellationToken cancel = default)
        {
            int wait = InstallFiles.FirstWaitMs;
            for (int i = 1; ; i++)
            {
                try { Swap(me); return; }
                catch (Exception e) when (i < InstallFiles.Attempts && InUse(e)) { }
                await Task.Delay(wait, cancel);
                wait = Math.Min(wait * 2, 2000);
            }
        }

        static void Swap(string me)
        {
            // the new one first, to a name of its own: refused here, me was not touched
            if (File.Exists(me + ".new")) File.Move(me + ".new", me + ".next", true);
            if (File.Exists(me + ".old")) File.Delete(me + ".old");
            File.Move(me, me + ".old");
            try { File.Move(me + ".next", me); }
            catch { PutBack(me); throw; }
        }

        static void PutBack(string me)
        {
            for (int i = 1; !File.Exists(me); i++)
                try { File.Move(me + ".old", me); }
                catch (Exception e) when (i < 100 && InUse(e))
                {   // (who reads it lets it be read: a copy, whole before it has the name)
                    try { File.Copy(me + ".old", me + ".back", true); File.Move(me + ".back", me); }
                    catch (Exception x) when (x is IOException or UnauthorizedAccessException) { Thread.Sleep(20); }
                }
            try { File.Delete(me + ".back"); } catch { }
        }

        /// <summary>Windows' refusals for a file another program has open: shared, locked, access denied</summary>
        static bool InUse(Exception e) => e.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021) or unchecked((int)0x80070005);

        public static void StartUpdated(string args = "--updated")
        {
            Process.Start(new ProcessStartInfo(ExePath, args) { UseShellExecute = false });
        }

        /// <summary>(0.6.2) the launcher of before the self-update back in place (ExePath.old), when the new one cannot be
        /// started: Smart App Control refused it (Windows error 4551) and OpenSmash.exe stayed the blocked one, so every
        /// later start failed too. The new one is kept as .new (CleanUp deletes it). true when the old one is back.</summary>
        public static bool RestoreOld(string exe = null)
        {
            string me = exe ?? ExePath;
            try
            {
                if (!File.Exists(me + ".old")) return false;
                if (File.Exists(me)) File.Move(me, me + ".new", true);
                File.Move(me + ".old", me);
                return true;
            }
            catch { return false; }
        }

        /// <summary>first start of a downloaded launcher: the release commit's sources unpacked into root (the installer then
        /// asks for the game files). Paths are checked: nothing outside root is written.</summary>
        public static async Task FirstInstallAsync(Release r, string root, Action<string> say, CancellationToken cancel = default, IProgress<double> progress = null)
        {
            say?.Invoke("Downloading OpenSmash " + r.Version + "...");
            byte[] zip = null;
            await Downloads.Tried(async () => zip = await Releases.GetAsync(r.SourceZipUrl, cancel, null, progress), cancel);
            say?.Invoke("Unpacking...");
            Unpack(zip, root);
            // (the commit, as the installer's own updater records it: the next update knows where the sources are)
            File.WriteAllText(Path.Combine(root, "tools", "source_version.txt"), r.Commit + " " + DateTime.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + "\n");
            WriteLobby(r, root);
        }

        /// <summary>a GitHub source archive (one top folder) into root</summary>
        public static void Unpack(byte[] zip, string root)
        {
            string full = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            using var z = new ZipArchive(new MemoryStream(zip));
            foreach (var e in z.Entries)
            {
                int cut = e.FullName.IndexOf('/');
                string rel = cut < 0 ? "" : e.FullName.Substring(cut + 1);
                if (rel == "" || rel.EndsWith("/")) continue;
                if (rel.Split('/').Any(p => p == ".." || p == "") || rel.Contains(':') || rel.Contains('\\'))
                    throw new InvalidDataException("unsafe path in the download: " + e.FullName);
                string dst = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (!dst.StartsWith(full, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("unsafe path in the download: " + e.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(dst));
                e.ExtractToFile(dst, true);
            }
        }

        /// <summary>the release's official lobby for the game (runtime/net_relay.c reads config/official_lobby.txt)</summary>
        public static void WriteLobby(Release r, string root)
        {
            if (r?.Lobby == null || r.Lobby.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || r.Lobby.Length > 200) return;
            try
            {
                Directory.CreateDirectory(Path.Combine(root, "config"));
                string f = Path.Combine(root, "config", "official_lobby.txt");
                if (!File.Exists(f) || File.ReadAllText(f).Trim() != r.Lobby) File.WriteAllText(f, r.Lobby + "\n");
            }
            catch { }
        }
    }
}
