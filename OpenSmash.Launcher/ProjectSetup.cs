using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OpenSmash.Launcher
{
    // ============================================================================
    // ProjectSetup: what OpenSmash.exe needs when it runs on its own (the release
    // download) instead of from a copy of the project. It finds the project folder
    // (the exe's own, or the one remembered from the first start) and gets a new
    // one: GitHub's ZIP of the latest release (main while there is none), as the Update button's installer step
    // makes (tools\install_opensmash.ps1, Update-FromZip), checked the same way,
    // unpacked into an empty folder. Its download is the one the mod browser uses.
    // ============================================================================
    static class ProjectSetup
    {
        public const string Repo = "OpenSmash-Ultimate/OpenSmash-Ultimate";
        public const string MainZipUrl = "https://codeload.github.com/" + Repo + "/zip/refs/heads/main";

        // The ZIP a new folder is made from: the latest release's (what Update follows on the release channel), or
        // main's while there is none or when OPENSMASH_UPDATE_CHANNEL=main asks for it. Before this, a new player got
        // main, newer than the release, and Update then had nothing to offer until the next release.
        public static string ReleaseZipUrl(string tag) => "https://codeload.github.com/" + Repo + "/zip/refs/tags/" + Uri.EscapeDataString(tag);

        public static async Task<string> ProjectZipUrlAsync(CancellationToken ct = default)
        {
            if (string.Equals(Environment.GetEnvironmentVariable("OPENSMASH_UPDATE_CHANNEL"), "main", StringComparison.OrdinalIgnoreCase)) return MainZipUrl;
            if (OpenSmash.Core.Updater.IsPreRelease(OpenSmash.Core.Updater.Current)) return await PreReleaseZipUrlAsync(ct);
            // (v0.5.0) the stable channel's release first: its manifest names the commit whose archive this is
            // (tools/source_version.txt in it), the one Update compares with (OpenSmash.Core.Releases)
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(20));
                var r = await OpenSmash.Core.Releases.LatestAsync("stable", limit.Token);
                if (r != null && !string.IsNullOrEmpty(r.SourceZipUrl)) return r.SourceZipUrl;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
            string? tag = (await LatestReleaseAsync(null, ct)).Tag;   // (none, or GitHub not reachable: main, whose download then says what is wrong)
            return tag == null ? MainZipUrl : ReleaseZipUrl(tag);
        }

        /// <summary>(0.6.4) a pre-release's launcher fetches its own release's files, so launcher and files are one version (a newer
        /// one is then an update like any other). Taken back since: the newest it may have, never an older one. 0.6.4-rc.1 asked
        /// the stable channel here and put v0.6.3's files beside itself. GitHub not answering: an error the player reads.</summary>
        static async Task<string> PreReleaseZipUrlAsync(CancellationToken ct)
        {
            var me = OpenSmash.Core.Updater.Current;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(60));
            OpenSmash.Core.Release? r = null;
            try
            {
                r = await OpenSmash.Core.Releases.OwnAsync(limit.Token)
                    ?? await OpenSmash.Core.Releases.LatestAsync(OpenSmash.Core.Updater.Channel(null), limit.Token);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
            {
                throw new InvalidOperationException("GitHub did not answer, so OpenSmash " + me + " could not be downloaded. Check the internet connection and try again later. No older version was installed.", e);
            }
            if (r == null || me > r.Version)
                throw new InvalidOperationException("OpenSmash " + me + " is no longer published. Download the current OpenSmash.exe from GitHub.");
            return r.SourceZipUrl;
        }

        // The latest release's tag, or null when there is none. The API first; when it does not answer (no network
        // to it, its hourly limit), github.com's own releases/latest page, which redirects to the release's tag.
        // What GitHub says the latest release is. Three answers, not two: its tag; no release at all (the API's 404, or the
        // releases/latest page landing on the release list), the only answer that means "follow main"; or unknown (no
        // network, the API's hourly limit and the page not answering either), which must never be read as main: a copy of
        // the release compared with main was told its finished update "did not finish" (Discord, 2026-11-18).
        public readonly record struct LatestRelease(string? Tag, bool NoRelease, string Problem)
        {
            public bool Known => Tag != null || NoRelease;
        }

        public static async Task<LatestRelease> LatestReleaseAsync(HttpClient? client = null, CancellationToken outer = default)
        {
            client ??= DownloadClient;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(outer);
            limit.CancelAfter(TimeSpan.FromSeconds(20));   // (the download client waits up to 30 minutes: not for this)
            var ct = limit.Token;
            string problem = "";
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/" + Repo + "/releases/latest");
                request.Headers.Add("User-Agent", "OpenSmash-Launcher/1.0");
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
                using var response = await client.SendAsync(request, ct);
                if (response.StatusCode == HttpStatusCode.NotFound) return new LatestRelease(null, true, "");   // no release yet
                if (response.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                    if (doc.RootElement.TryGetProperty("tag_name", out var t) && t.GetString() is string tag && tag.Trim().Length > 0)
                        return new LatestRelease(tag.Trim(), false, "");
                    problem = "GitHub's answer names no release";
                }
                else problem = "GitHub answered " + (int)response.StatusCode + " (" + response.ReasonPhrase + ")";
            }
            catch (OperationCanceledException) when (outer.IsCancellationRequested) { throw; }
            catch (Exception ex) { problem = ex is OperationCanceledException ? "GitHub did not answer in time" : ex.Message; }
            try
            {
                // (github.com's own page, outside the API's limit: it redirects to the release's tag)
                using var request = new HttpRequestMessage(HttpMethod.Head, "https://github.com/" + Repo + "/releases/latest");
                request.Headers.Add("User-Agent", "OpenSmash-Launcher/1.0");
                using var response = await client.SendAsync(request, ct);
                if (response.IsSuccessStatusCode)
                {
                    string path = response.RequestMessage?.RequestUri?.AbsolutePath ?? "";
                    if (ReleaseTagFromPath(path) is string tag) return new LatestRelease(tag, false, "");
                    if (path.TrimEnd('/').EndsWith("/" + Repo + "/releases", StringComparison.OrdinalIgnoreCase))
                        return new LatestRelease(null, true, "");   // (no release: GitHub shows the empty list instead)
                }
            }
            catch (OperationCanceledException) when (outer.IsCancellationRequested) { throw; }
            catch { }
            return new LatestRelease(null, false, problem.Length > 0 ? problem : "GitHub could not be reached");
        }

        // The tag of a github.com/<repo>/releases/tag/<tag> address, or null.
        internal static string? ReleaseTagFromPath(string path)
        {
            const string marker = "/releases/tag/";
            int at = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (at < 0 || path.Length <= at + marker.Length) return null;
            string tag = Uri.UnescapeDataString(path[(at + marker.Length)..]).Trim('/').Trim();
            return tag.Length > 0 ? tag : null;
        }
        const string WorkName = ".opensmash-download";   // inside the chosen folder while it is filled; removed after

        // Downloads can be hundreds of megabytes, so they get their own client with a
        // generous timeout instead of the 15s one used for small API calls.
        public static readonly HttpClient DownloadClient = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(30),
        };

        // GET url into destination; onProgress(bytes so far, total or -1 when the server does not say).
        // (0.6.4) One that stands still for a minute, or is cut, is tried again from its start (Core Downloads).
        public static Task DownloadAsync(string url, string destination, Func<long, long, Task> onProgress, CancellationToken ct = default) =>
            OpenSmash.Core.Downloads.Tried(() => DownloadOnceAsync(url, destination, onProgress, ct), ct);

        static async Task DownloadOnceAsync(string url, string destination, Func<long, long, Task> onProgress, CancellationToken ct)
        {
            using var response = await OpenSmash.Core.Downloads.Within(c => DownloadClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, c), ct);
            response.EnsureSuccessStatusCode();

            long total = response.Content.Headers.ContentLength ?? -1;
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using var target = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

            var buffer = new byte[81920];
            long received = 0;
            int read;

            while ((read = await OpenSmash.Core.Downloads.Within(c => source.ReadAsync(buffer, c).AsTask(), ct)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), ct);
                received += read;
                await onProgress(received, total);
            }
        }

        // ---------------------------------------------------------------------------
        // Where the project is
        public static bool IsProject(string dir)
        {
            try { return dir != "" && File.Exists(Path.Combine(dir, "tools", "install_opensmash.ps1")); }
            catch { return false; }
        }

        // The folder the exe counts as its own: where it lives, or the repo root above a build output folder.
        public static string ExeRoot(string baseDir)
        {
            string repo = Path.GetFullPath(baseDir).TrimEnd('\\');
            while (repo.EndsWith("OpenSmash.Launcher", StringComparison.OrdinalIgnoreCase) ||
                   repo.EndsWith("bin", StringComparison.OrdinalIgnoreCase) ||
                   repo.EndsWith("Debug", StringComparison.OrdinalIgnoreCase) ||
                   repo.EndsWith("Release", StringComparison.OrdinalIgnoreCase) ||
                   repo.EndsWith("publish", StringComparison.OrdinalIgnoreCase))
            {
                repo = Path.GetFullPath(Path.Combine(repo, ".."));
            }
            return repo;
        }

        // The exe's folder when it is a project, else the folder the first start set up (or chose), else null.
        public static string? FindProject(string baseDir)
        {
            string root = ExeRoot(baseDir);
            if (IsProject(root)) return root;
            string remembered = Remembered();
            return IsProject(remembered) ? remembered : null;
        }

        // %LOCALAPPDATA%\OpenSmash\project_folder.txt; OPENSMASH_SETTINGS_DIR moves it (tests).
        static string RememberFile()
        {
            string? dir = Environment.GetEnvironmentVariable("OPENSMASH_SETTINGS_DIR");
            if (string.IsNullOrEmpty(dir)) dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenSmash");
            return Path.Combine(dir, "project_folder.txt");
        }

        public static string Remembered()
        {
            try
            {
                string file = RememberFile();
                if (!File.Exists(file)) return "";
                return File.ReadLines(file, Encoding.UTF8).FirstOrDefault()?.Trim().Trim('"') ?? "";
            }
            catch { return ""; }
        }

        public static void Remember(string dir)
        {
            string file = RememberFile();
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, Path.GetFullPath(dir) + Environment.NewLine, new UTF8Encoding(false));
        }

        // ---------------------------------------------------------------------------
        // The folder a new copy goes into
        public enum FolderKind { Missing, Empty, Project, Other }

        // Empty also when it holds only this exe (or a download that stopped): the user put OpenSmash.exe in a
        // folder of its own. Anything else in it is the user's, and the folder is not used without asking.
        public static FolderKind Inspect(string dir)
        {
            try
            {
                if (File.Exists(dir)) return FolderKind.Other;
                if (!Directory.Exists(dir)) return FolderKind.Missing;
                if (IsProject(dir)) return FolderKind.Project;
                string self = Path.GetFileName(Environment.ProcessPath ?? "OpenSmash.exe");
                foreach (string entry in Directory.EnumerateFileSystemEntries(dir))
                {
                    string name = Path.GetFileName(entry);
                    bool mine = name.Equals(WorkName, StringComparison.OrdinalIgnoreCase)
                        || (File.Exists(entry) && (name.Equals(self, StringComparison.OrdinalIgnoreCase) || name.Equals("OpenSmash.exe", StringComparison.OrdinalIgnoreCase)));
                    if (!mine) return FolderKind.Other;
                }
                return FolderKind.Empty;
            }
            catch { return FolderKind.Other; }
        }

        // An exe alone in its folder installs there; otherwise into a new OpenSmash folder beside it.
        public static string DefaultFolder(string exeDir)
        {
            string here = Path.GetFullPath(exeDir).TrimEnd('\\');
            if (Inspect(here) == FolderKind.Empty) return here;
            string sub = Path.Combine(here, "OpenSmash");
            for (int i = 2; Inspect(sub) is FolderKind.Other; i++) sub = Path.Combine(here, "OpenSmash " + i);
            return sub;
        }

        // ---------------------------------------------------------------------------
        // Getting the project: source is a URL (GitHub's ZIP) or a ZIP already on disk.
        // onProgress(phase "download" | "extract", done, total or -1). Throws with a sentence for the user;
        // on any failure the folder is left as it was found (made by this, it is removed again).
        public static async Task InstallAsync(string folder, string source, Action<string, long, long> onProgress, CancellationToken ct)
        {
            folder = Path.GetFullPath(folder).TrimEnd('\\');
            var kind = Inspect(folder);
            if (kind == FolderKind.Other) throw new IOException("This folder has other files in it, so OpenSmash was not put there. Choose an empty folder or a new one.");
            if (kind == FolderKind.Project) { Remember(folder); return; }
            // (0.6.2, U3: C:\Program Files (x86) - "Access ... denied" after the whole download) checked before anything is fetched
            if (OpenSmash.Core.InstallFiles.CannotWrite(folder) is string cannot) throw new UnauthorizedAccessException(cannot);
            bool made = kind == FolderKind.Missing;
            string work = Path.Combine(folder, WorkName);
            try
            {
                Directory.CreateDirectory(folder);
                if (Directory.Exists(work)) Directory.Delete(work, true);
                Directory.CreateDirectory(work);

                string zip = source;
                if (!File.Exists(source))
                {
                    zip = Path.Combine(work, "OpenSmash-Ultimate.zip");
                    string partial = zip + ".partial";
                    await DownloadAsync(source, partial, (got, total) => { onProgress("download", got, total); return Task.CompletedTask; }, ct);
                    await Task.Run(() => OpenSmash.Core.InstallFiles.Move(partial, zip, null, ct), ct);   // (an antivirus reading it: tried again)
                }

                string extract = Path.Combine(work, "extract");
                await Task.Run(() => Extract(zip, extract, onProgress, ct), ct);

                // the same check as Update-FromZip: one top folder, and it is the project
                var top = Directory.GetDirectories(extract);
                if (top.Length != 1 || Directory.GetFiles(extract).Length != 0 || !File.Exists(Path.Combine(top[0], "tools", "recomp.py")) || !IsProject(top[0]))
                    throw new InvalidDataException("The download does not look complete, so nothing was set up. Try again.");

                // tools\ last: until it is in place the folder does not count as a project
                var entries = Directory.EnumerateFileSystemEntries(top[0])
                    .OrderBy(p => Path.GetFileName(p).Equals("tools", StringComparison.OrdinalIgnoreCase) ? 1 : 0).ToList();
                foreach (string from in entries)
                {
                    ct.ThrowIfCancellationRequested();
                    string to = Path.Combine(folder, Path.GetFileName(from));
                    if (File.Exists(to) || Directory.Exists(to)) continue;   // (only this exe can be there: kept)
                    // (0.6.2, U3: "Access to the path ... is denied" on 5 PCs - an antivirus scanning the files just
                    // unpacked: tried again for about 10 s, then copied and the unpacked one deleted)
                    try { OpenSmash.Core.InstallFiles.Move(from, to, null, ct); }
                    catch (Exception e) when ((e is IOException || e is UnauthorizedAccessException)
                                              && Path.GetFileName(from).Equals("tests", StringComparison.OrdinalIgnoreCase))
                    {
                        // (0.6.3) tests\ is no part of a player's copy (the update's $optional, install_opensmash.ps1): an
                        // antivirus holding one of its files (tests\desktop\NativeWindowChecks.cs, 11 PCs on 0.6.2) no
                        // longer stops the first start. What was copied of it stays; the rest is simply not there.
                    }
                }
                // (everything is in place: a work folder an antivirus still holds is left, the next start removes it)
                try { Directory.Delete(work, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            catch
            {
                try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch { }
                try { if (made && Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder); } catch { }
                throw;
            }

            CopyLauncher(folder);
            Remember(folder);
        }

        // The shortcuts, the installer's and Play SSBU.bat start <folder>\OpenSmash.exe: a copy of this one when
        // there is none (this may be "OpenSmash Setup.exe"). A failed copy is no error: the installer downloads it.
        public static void CopyLauncher(string folder)
        {
            try
            {
                string self = Environment.ProcessPath ?? "";
                string copy = Path.Combine(folder, "OpenSmash.exe");
                if (self.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(self) && !File.Exists(copy)) File.Copy(self, copy);
            }
            catch { }
        }

        /// <summary>(0.6.4) a pre-release's launcher started outside the OpenSmash folder (from Downloads) while that folder's own
        /// OpenSmash.exe is older: there is that launcher's version, "" or null when it says none. The game's files would go to
        /// the pre-release, and the older launcher, started from its shortcut the next time, would take them back.</summary>
        internal static bool TakesOver(OpenSmash.Core.SemVer me, string? there) =>
            OpenSmash.Core.Updater.IsPreRelease(me) && (!OpenSmash.Core.SemVer.TryParse(there, out var old) || me > old);

        /// <summary>the version the OpenSmash.exe in folder says, null without one</summary>
        internal static string? LauncherVersion(string folder)
        {
            string exe = Path.Combine(folder, "OpenSmash.exe");
            try { return File.Exists(exe) ? System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).ProductVersion ?? "" : null; }
            catch { return ""; }
        }

        /// <summary>this launcher in the place of folder's OpenSmash.exe (the one of before: OpenSmash.exe.old, deleted at the
        /// next start); throws when it cannot, with the old one back in its place</summary>
        internal static void PutLauncher(string folder, string self)
        {
            string exe = Path.Combine(folder, "OpenSmash.exe"), old = exe + ".old", fresh = exe + ".new";
            File.Copy(self, fresh, true);
            bool was = File.Exists(exe);
            try { if (was) File.Move(exe, old, true); }
            catch { try { File.Delete(fresh); } catch { } throw; }
            try { OpenSmash.Core.InstallFiles.Move(fresh, exe); }
            catch { if (was) File.Move(old, exe, true); throw; }
        }

        static void Extract(string zip, string destination, Action<string, long, long> onProgress, CancellationToken ct)
        {
            string root = Path.GetFullPath(destination).TrimEnd('\\') + "\\";
            Directory.CreateDirectory(root);
            using var archive = ZipFile.OpenRead(zip);
            long total = archive.Entries.Count, done = 0;
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                string path = Path.GetFullPath(Path.Combine(root, entry.FullName.Replace('/', '\\')));
                if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The download has a file that points outside its folder, so nothing was set up.");
                if (entry.FullName.EndsWith("/")) Directory.CreateDirectory(path);
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    entry.ExtractToFile(path, true);
                }
                done++;
                if (done % 25 == 0 || done == total) onProgress("extract", done, total);
            }
        }

        // ---------------------------------------------------------------------------
        // Shortcuts, both with OpenSmash's icon: OpenSmash-Launcher (the launcher) and OpenSmash-Ultimate
        // (OpenSmash.exe --play: the game straight away, or the installer while it is not built). Into the desktop
        // and a Start menu folder named OpenSmash, each left out when its folder is "". An older installer's
        // OpenSmash / Play SSBU shortcuts there that point at this folder's OpenSmash.exe are removed (Play SSBU
        // had OpenSmash's icon). Returns the files made.
        public static List<string> MakeShortcuts(string folder, string desktop, string startMenu)
        {
            folder = Path.GetFullPath(folder).TrimEnd('\\');
            string launcher = Path.Combine(folder, "OpenSmash.exe");
            string appIcon = File.Exists(launcher) ? launcher + ",0" : Path.Combine(folder, "media", "opensmash.ico");
            var made = new List<string>();
            var places = new List<string>();
            if (desktop != "") places.Add(desktop);
            if (startMenu != "") places.Add(Path.Combine(startMenu, "OpenSmash"));
            if (places.Count == 0) return made;
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            foreach (string dir in places)
            {
                Directory.CreateDirectory(dir);
                foreach (string oldName in new[] { "Play SSBU.lnk", "OpenSmash.lnk" })
                {
                    string old = Path.Combine(dir, oldName);
                    try
                    {
                        if (File.Exists(old))
                        {
                            dynamic o = shell.CreateShortcut(old);
                            if (string.Equals(Path.GetFullPath((string)o.TargetPath), launcher, StringComparison.OrdinalIgnoreCase))
                                File.Delete(old);
                        }
                    }
                    catch { }
                }
                foreach (var (name, args, what) in new[]
                {
                    ("OpenSmash-Launcher.lnk", "", "OpenSmash launcher: play, settings and mods"),
                    ("OpenSmash-Ultimate.lnk", "--play", "Super Smash Bros. Ultimate (OpenSmash), without the launcher"),
                })
                {
                    string lnk = Path.Combine(dir, name);
                    dynamic s = shell.CreateShortcut(lnk);
                    s.TargetPath = launcher;
                    s.Arguments = args;
                    s.WorkingDirectory = folder;
                    s.IconLocation = appIcon;
                    s.Description = what;
                    s.Save();
                    made.Add(lnk);
                }
            }
            return made;
        }

        public static string DesktopDir() => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        public static string StartMenuDir() => Environment.GetFolderPath(Environment.SpecialFolder.Programs);

        // ---------------------------------------------------------------------------
        // OpenSmash.exe --fetch-project <folder> [--from <zip or url>]: InstallAsync without a window, for tests.
        // Without --from it downloads what the first start does (ProjectZipUrlAsync) and says which first ("from <url>").
        // Prints "ok <folder>" (exit 0), "refused <why>" (exit 2) or "error <why>" (exit 1).
        // OpenSmash.exe --find-project: prints the folder Program would use, or nothing.
        // OpenSmash.exe --launcher-fingerprint <folder>: "fingerprint <hex>", or "none" without a launcher project.
        // OpenSmash.exe --make-shortcuts <folder> --desktop <dir> [--start-menu <dir>]: prints each shortcut made.
        public static bool IsHeadless(string[] args) =>
            args.Any(a => a.Equals("--fetch-project", StringComparison.OrdinalIgnoreCase) || a.Equals("--find-project", StringComparison.OrdinalIgnoreCase)
                       || a.Equals("--make-shortcuts", StringComparison.OrdinalIgnoreCase) || a.Equals("--launcher-fingerprint", StringComparison.OrdinalIgnoreCase));

        public static int RunHeadless(string[] args)
        {
            static string? After(string[] a, string flag)
            {
                int i = Array.FindIndex(a, x => x.Equals(flag, StringComparison.OrdinalIgnoreCase));
                return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
            }
            if (args.Contains("--find-project", StringComparer.OrdinalIgnoreCase))
            {
                Console.Out.WriteLine(FindProject(AppContext.BaseDirectory) ?? "");
                return 0;
            }
            if (After(args, "--launcher-fingerprint") is string fpFolder)
            {
                // what Update compares before and after (LauncherForm.LauncherBuildInputsFingerprint): "none" for a folder
                // without the launcher's project, such as a WindowSmash copy
                try { string fp = LauncherForm.LauncherBuildInputsFingerprint(fpFolder); Console.Out.WriteLine(fp.Length == 0 ? "none" : "fingerprint " + fp); return 0; }
                catch (Exception ex) { Console.Out.WriteLine("error " + ex.Message); return 1; }
            }
            if (After(args, "--make-shortcuts") is string target)
            {
                // (no default desktop here: a test must never write to the real one)
                string? desktop = After(args, "--desktop");
                if (string.IsNullOrEmpty(desktop)) { Console.Out.WriteLine("error --make-shortcuts needs --desktop <dir>"); return 1; }
                try
                {
                    foreach (string lnk in MakeShortcuts(target, desktop, After(args, "--start-menu") ?? "")) Console.Out.WriteLine("made " + lnk);
                    return 0;
                }
                catch (Exception ex) { Console.Out.WriteLine("error " + ex.Message); return 1; }
            }
            string folder = After(args, "--fetch-project") ?? "";
            if (folder == "") { Console.Out.WriteLine("error --fetch-project needs a folder"); return 1; }
            if (Inspect(folder) == FolderKind.Other) { Console.Out.WriteLine("refused the folder has other files"); return 2; }
            try
            {
                string last = "";
                string source = After(args, "--from") ?? ProjectZipUrlAsync().GetAwaiter().GetResult();
                if (!File.Exists(source)) Console.Out.WriteLine("from " + source);
                InstallAsync(folder, source, (phase, done, total) =>
                {
                    string line = phase + (total > 0 ? $" {done * 100 / total}%" : $" {done / 1048576} MB");
                    if (line != last) { last = line; Console.Out.WriteLine(line); }
                }, CancellationToken.None).GetAwaiter().GetResult();
                Console.Out.WriteLine("ok " + Path.GetFullPath(folder));
                return 0;
            }
            catch (Exception ex)
            {
                Console.Out.WriteLine("error " + ex.Message.Replace("\r", " ").Replace("\n", " "));
                return 1;
            }
        }
    }
}
